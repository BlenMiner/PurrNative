using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace PurrNative.Editor
{
    /// <summary>
    /// Player builds:
    ///  - IL2CPP: nothing to do. The .c/.cpp files sit in the project, IL2CPP compiles them into
    ///    GameAssembly and the bindings use DllImport("__Internal"). Prebuilt binaries are left out.
    ///  - Mono (desktop only): the prebuilt binary for the target ships. If it is stale it is rebuilt
    ///    (when Zig is available) or the build fails, so old native code never ships silently.
    /// </summary>
    public sealed class BuildIntegration : IPreprocessBuildWithReport, IPostprocessBuildWithReport
    {
        public int callbackOrder => -100;

        /// <summary>Scripting backend of the build in progress; null outside builds.</summary>
        internal static ScriptingImplementation? CurrentBackend;

        public void OnPreprocessBuild(BuildReport report)
        {
            var target = report.summary.platform;
            var named = NamedTarget(report);
            CurrentBackend = PlayerSettings.GetScriptingBackend(named);
            PluginConfigurator.ApplyIncludeDelegates();

            if (CurrentBackend == ScriptingImplementation.IL2CPP && NativeLibrary.All.Count > 0)
            {
                var clash = PluginConfigurator.FindFileNameClashes();
                if (clash != null) throw new BuildFailedException("[PurrNative] " + clash);
            }

            if (CurrentBackend != ScriptingImplementation.Mono2x) return;

            bool desktop = Platforms.Release.Any(p => p.BuildTarget == target);
            foreach (var lib in NativeLibrary.All)
            {
                if (!desktop)
                    throw new BuildFailedException($"[PurrNative] {lib.Name}: Mono builds for {target} are not supported; switch the scripting backend to IL2CPP.");

                if (ReleaseBuilder.IsUpToDate(lib, out var reason)) continue;

                if (!lib.IsEditable)
                    throw new BuildFailedException($"[PurrNative] {lib.Name}: the package's prebuilt binaries are stale ({reason}); its author needs to rebuild them.");
                if (!ZigInstaller.EnsureInstalled())
                    throw new BuildFailedException($"[PurrNative] {lib.Name}: prebuilt binaries are stale ({reason}) and Zig could not be installed to rebuild them.");

                Debug.Log($"[PurrNative] {lib.Name}: prebuilt binaries are stale ({reason}); rebuilding.");
                if (!ReleaseBuilder.Build(lib))
                    throw new BuildFailedException($"[PurrNative] {lib.Name}: release build failed (see the console).");
            }
        }

        public void OnPostprocessBuild(BuildReport report) => CurrentBackend = null;

        static NamedBuildTarget NamedTarget(BuildReport report)
        {
            var group = BuildPipeline.GetBuildTargetGroup(report.summary.platform);
            if (group == BuildTargetGroup.Standalone &&
                report.summary.GetSubtarget<StandaloneBuildSubtarget>() == StandaloneBuildSubtarget.Server)
                return NamedBuildTarget.Server;
            return NamedBuildTarget.FromBuildTargetGroup(group);
        }
    }

    /// <summary>
    /// Configures the prebuilt binaries' import settings from their folder name (win-x64, macos, ...):
    /// player-only, never the editor (the editor loads its own copy so it can hot reload), and only
    /// included in Mono builds.
    /// </summary>
    public sealed class PluginConfigurator : AssetPostprocessor
    {
        static readonly BuildTarget[] Desktop =
            { BuildTarget.StandaloneWindows, BuildTarget.StandaloneWindows64, BuildTarget.StandaloneLinux64, BuildTarget.StandaloneOSX };

        void OnPreprocessAsset()
        {
            if (assetImporter is not PluginImporter plugin) return;
            if (IsLibrarySource(assetPath))
            {
                plugin.SetIncludeInBuildDelegate(IncludeSourceInBuild);
                return;
            }
            var platform = PlatformFor(assetPath);
            if (platform == null) return;
            Apply(plugin, platform);
        }

        /// <summary>A .c/.cpp/.h inside a library folder, or the package's purrnative.h.</summary>
        static bool IsLibrarySource(string assetPath)
        {
            if (!NativeLibrary.IsSourceOrHeader(assetPath)) return false;
            var full = NativeLibrary.AssetPathToFullPath(assetPath);
            if (string.Equals(full, Path.GetFullPath(ZigToolchain.SharedHeader), System.StringComparison.OrdinalIgnoreCase)) return true;
            return NativeLibrary.All.Any(l => full.StartsWith(l.SourceDirectory + Path.DirectorySeparatorChar, System.StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Sources and headers go to IL2CPP builds only (it copies them all into one folder and compiles
        /// them). Mono builds would otherwise copy them into the player's Plugins folder for nothing.
        /// </summary>
        static bool IncludeSourceInBuild(string path) => CurrentBackendFor() == ScriptingImplementation.IL2CPP;

        /// <summary>
        /// IL2CPP flattens every native file into one folder, so two with the same file name (in
        /// different libraries or subfolders) would overwrite each other. Returns a message, or null.
        /// </summary>
        public static string FindFileNameClashes()
        {
            var files = NativeLibrary.All.SelectMany(l => l.SourceFiles.Concat(l.HeaderFiles)).ToList();
            var clashes = files
                .Append(Path.GetFullPath(ZigToolchain.SharedHeader))
                .GroupBy(f => Path.GetFileName(f).ToLowerInvariant())
                .Where(g => g.Count() > 1)
                .Select(g => "rename one of " + string.Join(" and ", g.Select(ToAssetPath)))
                .Concat(files.Where(f => NativeLibrary.ShadowsStandardHeader(Path.GetFileName(f)))
                    .Select(f => $"rename {ToAssetPath(f)}, it would replace the system <{Path.GetFileName(f)}>"))
                .ToList();
            return clashes.Count == 0 ? null
                : "IL2CPP copies all native files into one folder, so their names must be unique: " + string.Join("; ", clashes);
        }

        /// <summary>True when the importer already has the settings <paramref name="platform"/> needs.</summary>
        static bool IsConfigured(PluginImporter plugin, ReleasePlatform platform) =>
            !plugin.GetCompatibleWithAnyPlatform() &&
            !plugin.GetCompatibleWithEditor() &&
            Desktop.All(t => plugin.GetCompatibleWithPlatform(t) == (t == platform.BuildTarget)) &&
            plugin.GetPlatformData(platform.BuildTarget, "CPU") == platform.Cpu;

        static void Apply(PluginImporter plugin, ReleasePlatform platform)
        {
            plugin.SetCompatibleWithAnyPlatform(false);
            plugin.SetCompatibleWithEditor(false);
            foreach (var t in Desktop) plugin.SetCompatibleWithPlatform(t, t == platform.BuildTarget);
            plugin.SetPlatformData(platform.BuildTarget, "CPU", platform.Cpu);
            plugin.SetIncludeInBuildDelegate(IncludeInBuild);
        }

        /// <summary>Makes sure every prebuilt binary's .meta carries the right settings (persisted, not just in memory).</summary>
        public static void ConfigureAll()
        {
            foreach (var (file, platform) in PrebuiltBinaries())
            {
                if (AssetImporter.GetAtPath(ToAssetPath(file)) is not PluginImporter plugin) continue;
                if (IsConfigured(plugin, platform)) continue;
                Apply(plugin, platform);
                plugin.SaveAndReimport();
            }
        }

        static System.Collections.Generic.IEnumerable<(string file, ReleasePlatform platform)> PrebuiltBinaries()
        {
            foreach (var lib in NativeLibrary.All)
            {
                if (string.IsNullOrEmpty(lib.Manifest.pluginsPath) || !Directory.Exists(lib.PluginsDirectory)) continue;
                foreach (var file in Directory.EnumerateFiles(lib.PluginsDirectory, "*", SearchOption.AllDirectories))
                {
                    if (file.EndsWith(".meta")) continue;
                    var platform = PlatformFor(file);
                    if (platform != null) yield return (file, platform);
                }
            }
        }

        static ReleasePlatform PlatformFor(string assetPath)
        {
            var full = NativeLibrary.AssetPathToFullPath(assetPath);
            foreach (var lib in NativeLibrary.All)
            {
                if (string.IsNullOrEmpty(lib.Manifest.pluginsPath)) continue;
                var root = lib.PluginsDirectory + Path.DirectorySeparatorChar;
                if (!full.StartsWith(root, System.StringComparison.OrdinalIgnoreCase)) continue;
                var folder = full.Substring(root.Length).Split(Path.DirectorySeparatorChar)[0];
                return Platforms.Release.FirstOrDefault(p => p.Folder == folder);
            }
            return null;
        }

        static bool IncludeInBuild(string path) => CurrentBackendFor() == ScriptingImplementation.Mono2x;

        static ScriptingImplementation CurrentBackendFor() =>
            BuildIntegration.CurrentBackend ??
            PlayerSettings.GetScriptingBackend(NamedBuildTarget.FromBuildTargetGroup(
                BuildPipeline.GetBuildTargetGroup(EditorUserBuildSettings.activeBuildTarget)));

        /// <summary>The delegates live in memory only, so they are re-applied on every domain reload and build.</summary>
        [InitializeOnLoadMethod]
        internal static void ApplyIncludeDelegates()
        {
            foreach (var (file, _) in PrebuiltBinaries())
                if (AssetImporter.GetAtPath(ToAssetPath(file)) is PluginImporter plugin)
                    plugin.SetIncludeInBuildDelegate(IncludeInBuild);

            foreach (var file in NativeLibrary.All.SelectMany(l => l.SourceFiles.Concat(l.HeaderFiles)).Append(ZigToolchain.SharedHeader))
                if (AssetImporter.GetAtPath(ToAssetPath(Path.GetFullPath(file))) is PluginImporter plugin)
                    plugin.SetIncludeInBuildDelegate(IncludeSourceInBuild);
        }

        static string ToAssetPath(string fullPath)
        {
            // Packages first: Library/PackageCache is inside the project folder, but its files are "Packages/<name>/...".
            var info = UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages()
                .FirstOrDefault(p => !string.IsNullOrEmpty(p.resolvedPath) &&
                                     fullPath.StartsWith(Path.GetFullPath(p.resolvedPath) + Path.DirectorySeparatorChar, System.StringComparison.OrdinalIgnoreCase));
            if (info != null)
                return info.assetPath + "/" + fullPath.Substring(Path.GetFullPath(info.resolvedPath).Length + 1).Replace('\\', '/');

            var project = Path.GetFullPath(".") + Path.DirectorySeparatorChar;
            return fullPath.StartsWith(project, System.StringComparison.OrdinalIgnoreCase)
                ? fullPath.Substring(project.Length).Replace('\\', '/')
                : fullPath;
        }
    }
}
