using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using UnityEditor;
using Debug = UnityEngine.Debug;

namespace PurrNative.Editor
{
    /// <summary>Finds the Zig toolchain and the package's build.zig.</summary>
    public static class ZigToolchain
    {
        const string PrefKey = "PurrNative.ZigPath";

        /// <summary>Absolute path of this package's root folder (the one holding package.json).</summary>
        public static string PackageRoot
        {
            get
            {
                var info = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(ZigToolchain).Assembly);
                if (info != null) return info.resolvedPath;

                var guid = AssetDatabase.FindAssets("PurrNative.Editor t:AssemblyDefinitionAsset").FirstOrDefault();
                var asmdef = guid == null ? null : AssetDatabase.GUIDToAssetPath(guid);
                if (asmdef == null) throw new InvalidOperationException("[PurrNative] cannot locate the package folder");
                return Path.GetFullPath(Path.Combine(Path.GetDirectoryName(asmdef)!, ".."));
            }
        }

        public static string BuildScript => Path.Combine(PackageRoot, "Editor", "Toolchain", "build.zig");

        /// <summary>Holds purrnative.h; on the include path of every Zig build. IL2CPP gets it as a plugin asset.</summary>
        public static string IncludeDirectory => Path.Combine(PackageRoot, "Include");

        public static string SharedHeader => Path.Combine(IncludeDirectory, NativeLibrary.SharedHeaderName);

        static string _pinned;

        public static string PinnedVersion => _pinned ??= File.ReadAllText(Path.Combine(PackageRoot, "Editor", "Toolchain", "zig-version.txt")).Trim();

        public static string ExeName => System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(
            System.Runtime.InteropServices.OSPlatform.Windows) ? "zig.exe" : "zig";

        /// <summary>User override (Tools > PurrNative > Set Zig Path...). Empty = auto-detect.</summary>
        public static string OverridePath
        {
            get => EditorPrefs.GetString(PrefKey, "");
            set
            {
                EditorPrefs.SetString(PrefKey, value ?? "");
                Invalidate();
            }
        }

        static string _resolved;

        /// <summary>
        /// Resolution order: editor pref, PURRNATIVE_ZIG env var, the pinned version installed by
        /// <see cref="ZigInstaller"/>, then a zig on PATH if it is the pinned version. Null when none.
        /// </summary>
        public static string Executable
        {
            get
            {
                if (_resolved != null && File.Exists(_resolved)) return _resolved;
                return _resolved = Resolve();
            }
        }

        static string Resolve()
        {
            if (File.Exists(OverridePath)) return OverridePath;

            var env = Environment.GetEnvironmentVariable("PURRNATIVE_ZIG");
            if (!string.IsNullOrEmpty(env) && File.Exists(env)) return env;

            var managed = ZigInstaller.ExecutableFor(PinnedVersion);
            if (File.Exists(managed)) return managed;

            foreach (var p in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                try
                {
                    var candidate = Path.Combine(p.Trim(), ExeName);
                    if (File.Exists(candidate) && VersionOf(candidate) == PinnedVersion) return candidate;
                }
                catch (ArgumentException) { /* malformed PATH entry */ }
            }

            return null;
        }

        /// <summary>Forget the resolved path (after an install or a settings change).</summary>
        public static void Invalidate() => _resolved = null;

        public static bool IsAvailable => Executable != null;

        public static string InstalledVersion => Executable == null ? null : VersionOf(Executable);

        static readonly Dictionary<string, string> Versions = new();

        static string VersionOf(string exe)
        {
            lock (Versions)
                if (Versions.TryGetValue(exe, out var cached)) return cached;
            var result = ZigProcess.Run(exe, new[] { "version" }, null);
            var version = result.ExitCode == 0 ? result.Output.Trim() : null;
            lock (Versions) Versions[exe] = version;
            return version;
        }

        static bool _warnedVersion;

        public static void WarnIfVersionMismatch()
        {
            if (_warnedVersion || !IsAvailable) return;
            var have = InstalledVersion;
            if (have != PinnedVersion)
            {
                _warnedVersion = true;
                Debug.LogWarning($"[PurrNative] using Zig {have} from {Executable}, but PurrNative is pinned to {PinnedVersion}, " +
                                 "so builds may fail. Clear Tools > PurrNative > Set Zig Path... to use the pinned one.");
            }
        }
    }

    public sealed class ZigResult
    {
        public int ExitCode;
        public string Output;
        public TimeSpan Duration;
        public bool Success => ExitCode == 0;
    }

    /// <summary>Runs Zig as a child process. Compiler crashes stay out of the editor process.</summary>
    public static class ZigProcess
    {
        public static ZigResult Run(string exe, IEnumerable<string> args, string workingDirectory) =>
            RunAsync(exe, args, workingDirectory).GetAwaiter().GetResult();

        public static Task<ZigResult> RunAsync(string exe, IEnumerable<string> args, string workingDirectory)
        {
            var output = new StringBuilder();
            var watch = Stopwatch.StartNew();
            var tcs = new TaskCompletionSource<ZigResult>();

            var process = new Process
            {
                StartInfo = new ProcessStartInfo(exe, string.Join(" ", args.Select(Quote)))
                {
                    WorkingDirectory = workingDirectory ?? Directory.GetCurrentDirectory(),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                },
                EnableRaisingEvents = true,
            };

            DataReceivedEventHandler append = (_, e) =>
            {
                if (e.Data == null) return;
                lock (output) output.AppendLine(e.Data);
            };
            process.OutputDataReceived += append;
            process.ErrorDataReceived += append;
            process.Exited += (_, _) =>
            {
                process.WaitForExit(); // flushes the async output readers
                string text;
                lock (output) text = output.ToString();
                tcs.TrySetResult(new ZigResult { ExitCode = process.ExitCode, Output = text, Duration = watch.Elapsed });
                process.Dispose();
            };

            try
            {
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
            }
            catch (Exception e)
            {
                tcs.TrySetResult(new ZigResult { ExitCode = -1, Output = $"failed to start {exe}: {e.Message}", Duration = watch.Elapsed });
            }

            return tcs.Task;
        }

        /// <summary>Windows command-line quoting (CommandLineToArgvW rules); also fine for Mono on Unix.</summary>
        static string Quote(string arg)
        {
            if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return arg;
            var sb = new StringBuilder("\"");
            int backslashes = 0;
            foreach (char c in arg)
            {
                if (c == '\\') { backslashes++; continue; }
                if (c == '"') sb.Append('\\', backslashes * 2 + 1);
                else sb.Append('\\', backslashes);
                backslashes = 0;
                sb.Append(c);
            }
            sb.Append('\\', backslashes * 2);
            return sb.Append('"').ToString();
        }
    }

    /// <summary>Builds a library with the package's build.zig.</summary>
    public static class ZigBuild
    {
        public static string CacheDirectory => Path.GetFullPath("Library/PurrNative/zig-cache");

        /// <param name="platforms">Pairs of (zig triple, output subfolder relative to <paramref name="prefix"/>).</param>
        public static Task<ZigResult> RunAsync(NativeLibrary lib, bool release, string prefix, IEnumerable<(string triple, string folder)> platforms)
        {
            var exe = ZigToolchain.Executable;
            if (exe == null)
                return Task.FromResult(new ZigResult { ExitCode = -1, Output = "Zig is not installed (Tools > PurrNative > Install Zig)" });

            var sources = lib.RelativeSourceFiles.ToList();
            if (sources.Count == 0)
                return Task.FromResult(new ZigResult { ExitCode = -1, Output = $"no .c/.cpp files under {lib.SourceDirectory}" });

            var args = new List<string>
            {
                "build",
                "--build-file", ZigToolchain.BuildScript,
                "--prefix", prefix,
                "--cache-dir", CacheDirectory,
                "--summary", "none",
                "--color", "off",
                "-Doptimize=" + (release ? "fast" : "debug"),
                "-Dname=" + lib.Name,
                "-Droot=" + lib.SourceDirectory,
                "-Dinclude=" + ZigToolchain.IncludeDirectory,
            };
            args.AddRange(sources.Select(s => "-Dsrc=" + s));
            args.AddRange(platforms.Select(p => $"-Dplatform={p.triple}@{p.folder}"));
            args.AddRange((lib.Manifest.flags ?? Array.Empty<string>()).Select(f => "-Dflag=" + f));

            return ZigProcess.RunAsync(exe, args, Path.GetDirectoryName(ZigToolchain.BuildScript));
        }

        static readonly Regex DiagnosticLine = new(@"^(?<file>.+?):(?<line>\d+):(?<col>\d+): (?<kind>error|warning|note): (?<msg>.*)$", RegexOptions.Multiline);

        /// <summary>Sends compiler output to the console: one entry per distinct error/warning.</summary>
        public static void Report(NativeLibrary lib, ZigResult result)
        {
            var seen = new HashSet<string>();
            bool any = false;
            foreach (Match m in DiagnosticLine.Matches(result.Output))
            {
                var kind = m.Groups["kind"].Value;
                if (kind == "note") continue;
                var file = m.Groups["file"].Value.Trim();
                var text = $"{ToProjectPath(file)}({m.Groups["line"].Value},{m.Groups["col"].Value}): {kind}: {m.Groups["msg"].Value}";
                if (!seen.Add(text)) continue; // the same diagnostic repeats once per target
                any = true;
                if (kind == "error") Debug.LogError($"[PurrNative] {lib.Name}: {text}");
                else Debug.LogWarning($"[PurrNative] {lib.Name}: {text}");
            }

            if (!result.Success && !any)
                Debug.LogError($"[PurrNative] {lib.Name}: build failed\n{result.Output}");
        }

        static string ToProjectPath(string file)
        {
            try
            {
                var full = Path.GetFullPath(file).Replace('\\', '/');
                var project = Path.GetFullPath(".").Replace('\\', '/') + "/";
                return full.StartsWith(project, StringComparison.OrdinalIgnoreCase) ? full.Substring(project.Length) : full;
            }
            catch
            {
                return file;
            }
        }
    }
}
