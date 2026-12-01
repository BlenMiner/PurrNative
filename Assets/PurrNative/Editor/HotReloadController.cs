using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace PurrNative.Editor
{
    /// <summary>
    /// The editor workflow: on load, every library gets a binary loaded (its dev build, or the prebuilt
    /// host binary when the library isn't editable / Zig isn't installed). Saving a source file triggers
    /// a debug build of the host target only, which is swapped in live. Bindings are regenerated after a
    /// successful build and written only if the API actually changed, so body-only edits never cause a
    /// C# recompile.
    /// </summary>
    [InitializeOnLoad]
    public static class HotReloadController
    {
        const string AutoPref = "PurrNative.AutoHotReload";
        const double DebounceSeconds = 0.15;

        public static bool AutoHotReload
        {
            get => EditorPrefs.GetBool(AutoPref, true);
            set => EditorPrefs.SetBool(AutoPref, value);
        }

        static readonly List<FileSystemWatcher> Watchers = new();
        static readonly ConcurrentDictionary<string, DateTime> Dirty = new();
        static readonly Dictionary<string, Task<ZigResult>> Running = new();
        static readonly HashSet<string> Requeue = new();

        static HotReloadController()
        {
            HotReload.ShadowDirectory = Path.GetFullPath("Library/PurrNative/loaded");
            AssemblyReloadEvents.beforeAssemblyReload += DisposeWatchers;
            EditorApplication.quitting += DisposeWatchers;
            EditorApplication.update += Update;

            try
            {
                foreach (var lib in NativeLibrary.All)
                    EnsureLoaded(lib);
                HotReload.CleanShadowDirectory();
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }

            // Watchers and the first build of the session start once the editor is idle.
            EditorApplication.delayCall += StartSession;
        }

        static void StartSession()
        {
            ZigToolchain.WarnIfVersionMismatch();
            var clash = PluginConfigurator.FindFileNameClashes();
            if (clash != null) Debug.LogWarning("[PurrNative] " + clash);
            if (!ZigToolchain.IsAvailable && NativeLibrary.All.Any(l => l.IsEditable))
            {
                OfferZigInstall(false);
                return; // Refresh() starts the session once the install finishes
            }

            foreach (var lib in NativeLibrary.All)
            {
                if (!CanBuild(lib)) continue;
                StartWatcher(lib);

                // Once per editor session, make sure the dev build matches the sources (a no-op when the
                // Zig cache is warm). Domain reloads afterwards don't rebuild.
                string key = "PurrNative.SessionBuilt." + lib.Name;
                if (!SessionState.GetBool(key, false) || !File.Exists(lib.DevBinaryPath))
                {
                    SessionState.SetBool(key, true);
                    RequestBuild(lib);
                }
            }
        }

        public static bool CanBuild(NativeLibrary lib) => lib.IsEditable && ZigToolchain.IsAvailable;

        static Task<bool> _install;

        /// <summary>
        /// Asks once per session (always when <paramref name="force"/>) and downloads Zig in the
        /// background; libraries build as soon as it lands. Batch mode installs without asking.
        /// </summary>
        public static void OfferZigInstall(bool force)
        {
            if (ZigInstaller.IsInstalling) return;
            const string declined = "PurrNative.ZigDeclined";
            if (!force && SessionState.GetBool(declined, false)) return;

            if (Application.isBatchMode)
            {
                if (ZigInstaller.EnsureInstalled()) Refresh();
                return;
            }

            bool yes = EditorUtility.DisplayDialog("PurrNative",
                $"Your project has C/C++ code. PurrNative compiles it with Zig {ZigToolchain.PinnedVersion}, which isn't installed yet.\n\n" +
                $"Download it now? (about 50 MB, once per machine, into {ZigInstaller.InstallRoot})",
                "Download", "Not now");
            if (!yes)
            {
                SessionState.SetBool(declined, true);
                Debug.Log("[PurrNative] Zig not installed, so C/C++ changes won't build. Tools > PurrNative > Install Zig when you want it.");
                return;
            }

            _install = ZigInstaller.InstallAsync();
        }

        /// <summary>Loads the best available binary, unless the right one is already loaded.</summary>
        public static void EnsureLoaded(NativeLibrary lib)
        {
            string want = lib.IsEditable && File.Exists(lib.DevBinaryPath) ? lib.DevBinaryPath
                : lib.PrebuiltHostBinaryPath != null && File.Exists(lib.PrebuiltHostBinaryPath) ? lib.PrebuiltHostBinaryPath
                : null;

            if (want == null)
            {
                if (!lib.IsEditable)
                    Debug.LogWarning($"[PurrNative] {lib.Name}: the package has no prebuilt binary for this editor platform. " +
                                     "Its author needs to run Tools > PurrNative > Build Release Binaries.");
                return;
            }

            string stampKey = "PurrNative.LoadedStamp." + lib.Name;
            string stamp = want + "@" + File.GetLastWriteTimeUtc(want).Ticks;
            if (HotReload.IsLoaded(lib.Name) && SessionState.GetString(stampKey, "") == stamp)
                return; // survived the domain reload, still current

            if (HotReload.Load(lib.Name, want, out var error))
                SessionState.SetString(stampKey, stamp);
            else
                Debug.LogError($"[PurrNative] {lib.Name}: {error}");
        }

        /// <summary>Queues a debug build of the host target; it is swapped in when it finishes.</summary>
        public static void RequestBuild(NativeLibrary lib) => Dirty[lib.Name] = DateTime.MinValue;

        /// <summary>Synchronous build + reload, for tests and menu commands. Returns true on success.</summary>
        public static bool BuildAndReloadNow(NativeLibrary lib)
        {
            var result = StartBuild(lib).GetAwaiter().GetResult();
            return Complete(lib, result);
        }

        static Task<ZigResult> StartBuild(NativeLibrary lib) =>
            ZigBuild.RunAsync(lib, release: false, lib.DevOutputDirectory, new[] { (Platforms.HostTriple, ".") });

        static void Update()
        {
            if (_install != null && _install.IsCompleted)
            {
                bool ok = _install.Result;
                _install = null;
                if (ok) Refresh();
            }

            // Finished builds.
            if (Running.Count > 0)
            {
                foreach (var name in new List<string>(Running.Keys))
                {
                    var task = Running[name];
                    if (!task.IsCompleted) continue;
                    Running.Remove(name);
                    var lib = NativeLibrary.Find(name);
                    if (lib != null) Complete(lib, task.Result);
                    if (Requeue.Remove(name)) Dirty[name] = DateTime.MinValue;
                }
            }

            // Debounced new builds.
            if (Dirty.IsEmpty) return;
            var now = DateTime.UtcNow;
            foreach (var pair in Dirty)
            {
                if ((now - pair.Value).TotalSeconds < DebounceSeconds) continue;
                Dirty.TryRemove(pair.Key, out _);

                if (Running.ContainsKey(pair.Key))
                {
                    Requeue.Add(pair.Key); // changed again mid-build: build once more afterwards
                    continue;
                }

                var lib = NativeLibrary.Find(pair.Key);
                if (lib == null || !CanBuild(lib)) continue;
                Running[pair.Key] = StartBuild(lib);
            }
        }

        static bool Complete(NativeLibrary lib, ZigResult result)
        {
            if (!result.Success)
            {
                ZigBuild.Report(lib, result);
                Debug.LogError($"[PurrNative] {lib.Name}: build failed, keeping the previously loaded version.");
                return false;
            }

            ZigBuild.Report(lib, result); // warnings

            int before = HotReload.Generation(lib.Name);
            EnsureLoaded(lib);
            if (HotReload.Generation(lib.Name) != before)
                Debug.Log($"[PurrNative] {lib.Name} reloaded (#{HotReload.Generation(lib.Name)}, built in {result.Duration.TotalSeconds:0.00}s)");

            if (BindingGenerator.WriteIfChanged(lib, out var error))
            {
                Debug.Log($"[PurrNative] {lib.Name}: API changed, regenerated {Path.GetFileName(lib.BindingsPath)}");
                AssetDatabase.Refresh();
            }
            else if (error != null)
            {
                Debug.LogError($"[PurrNative] {lib.Name}: bindings not generated: {error}");
            }

            return true;
        }

        static void StartWatcher(NativeLibrary lib)
        {
            if (!AutoHotReload) return;
            var watcher = new FileSystemWatcher(lib.SourceDirectory)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            };
            string name = lib.Name;
            FileSystemEventHandler onChange = (_, e) =>
            {
                if (NativeLibrary.IsSourceOrHeader(e.FullPath) ||
                    Path.GetFileName(e.FullPath) == NativeLibrary.ManifestFileName)
                    Dirty[name] = DateTime.UtcNow;
            };
            watcher.Changed += onChange;
            watcher.Created += onChange;
            watcher.Deleted += onChange;
            watcher.Renamed += (s, e) => onChange(s, e);
            watcher.EnableRaisingEvents = true;
            Watchers.Add(watcher);
        }

        static void DisposeWatchers()
        {
            foreach (var w in Watchers) w.Dispose();
            Watchers.Clear();
        }

        /// <summary>Re-reads manifests and restarts watchers (after adding or editing a purrnative.json).</summary>
        public static void Refresh()
        {
            DisposeWatchers();
            NativeLibrary.InvalidateCache();
            foreach (var lib in NativeLibrary.All)
            {
                EnsureLoaded(lib);
                if (CanBuild(lib))
                {
                    StartWatcher(lib);
                    RequestBuild(lib);
                }
            }
        }
    }

    /// <summary>A purrnative.json was added, edited, moved or deleted: pick it up without a menu click.</summary>
    sealed class ManifestWatcher : AssetPostprocessor
    {
        static bool _queued;

        static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom)
        {
            bool IsManifest(string p) => Path.GetFileName(p) == NativeLibrary.ManifestFileName;
            if (_queued || !(imported.Any(IsManifest) || deleted.Any(IsManifest) || moved.Any(IsManifest) || movedFrom.Any(IsManifest)))
                return;
            _queued = true;
            EditorApplication.delayCall += () =>
            {
                _queued = false;
                HotReloadController.Refresh();
            };
        }
    }
}
