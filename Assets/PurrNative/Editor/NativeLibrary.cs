using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;

namespace PurrNative.Editor
{
    /// <summary>
    /// The contents of a <c>purrnative.json</c> file. The folder that holds it is the library's source
    /// folder: every .c/.cpp under it is compiled (by Zig in the editor and for Mono players, by IL2CPP
    /// for IL2CPP players). Every field is optional; <c>{}</c> is a valid manifest.
    /// </summary>
    [Serializable]
    public class NativeLibraryManifest
    {
        /// <summary>Library name: the DLL is &lt;name&gt;.dll / lib&lt;name&gt;.so / lib&lt;name&gt;.dylib. Default: the folder name in snake_case.</summary>
        public string name;
        /// <summary>Headers (relative to the manifest) scanned for exported functions and structs. Default: every header in the folder.</summary>
        public string[] headers = Array.Empty<string>();
        public string exportMacro = "PN_API";
        public string structMacro = "PN_STRUCT";
        /// <summary>Prefix removed from C names before PascalCasing them for C#. Default: "&lt;name&gt;_".</summary>
        public string stripPrefix = "";
        /// <summary>Default: none (global namespace).</summary>
        public string @namespace = "";
        /// <summary>Default: the name in PascalCase.</summary>
        public string className = "";
        /// <summary>Generated C# file, relative to the manifest. Default: "&lt;ClassName&gt;.g.cs" next to the manifest.</summary>
        public string bindingsPath = "";
        /// <summary>Folder for prebuilt Mono/editor-fallback binaries, relative to the manifest. Default: "Plugins".</summary>
        public string pluginsPath = "";
        /// <summary>Extra compiler flags for the Zig builds (IL2CPP builds use IL2CPP's own flags).</summary>
        public string[] flags = Array.Empty<string>();

        /// <summary>Fills every empty field with its default; <paramref name="folderName"/> is the manifest's folder.</summary>
        public NativeLibraryManifest WithDefaults(string folderName)
        {
            var m = (NativeLibraryManifest)MemberwiseClone();
            if (string.IsNullOrWhiteSpace(m.name)) m.name = NativeLibrary.ToLibraryName(folderName);
            if (string.IsNullOrEmpty(m.exportMacro)) m.exportMacro = "PN_API";
            if (string.IsNullOrEmpty(m.structMacro)) m.structMacro = "PN_STRUCT";
            if (string.IsNullOrEmpty(m.stripPrefix)) m.stripPrefix = m.name + "_";
            if (string.IsNullOrEmpty(m.className)) m.className = NativeLibrary.ToClassName(m.name);
            if (string.IsNullOrEmpty(m.bindingsPath)) m.bindingsPath = m.className + ".g.cs";
            if (string.IsNullOrEmpty(m.pluginsPath)) m.pluginsPath = "Plugins";
            m.headers ??= Array.Empty<string>();
            m.flags ??= Array.Empty<string>();
            m.@namespace ??= "";
            return m;
        }
    }

    public sealed class NativeLibrary
    {
        public const string ManifestFileName = "purrnative.json";
        static readonly string[] SourceExtensions = { ".c", ".cc", ".cpp", ".cxx" };
        static readonly string[] HeaderExtensions = { ".h", ".hh", ".hpp", ".hxx", ".inl" };

        public NativeLibraryManifest Manifest { get; }
        public string Name => Manifest.name;
        /// <summary>Absolute path of the manifest file.</summary>
        public string ManifestPath { get; }
        /// <summary>Absolute path of the source folder (the manifest's folder).</summary>
        public string SourceDirectory { get; }
        public string BindingsPath => Resolve(Manifest.bindingsPath);
        public string PluginsDirectory => Resolve(Manifest.pluginsPath);
        /// <summary>False for packages installed from git/registry (read-only PackageCache): those always use the prebuilt binaries.</summary>
        public bool IsEditable { get; }

        /// <summary>Where the editor's hot-reload (debug, host-only) build is installed.</summary>
        public string DevOutputDirectory => Path.GetFullPath(Path.Combine("Library/PurrNative/dev", Name));
        public string DevBinaryPath => Path.Combine(DevOutputDirectory, Platforms.HostFileName(Name));
        public string PrebuiltHostBinaryPath =>
            string.IsNullOrEmpty(Manifest.pluginsPath) || Platforms.HostRelease == null ? null :
            Path.Combine(PluginsDirectory, Platforms.HostRelease.Folder, Platforms.HostRelease.FileName(Name));

        public const string SharedHeaderName = "purrnative.h";

        NativeLibrary(NativeLibraryManifest manifest, string manifestPath, bool editable)
        {
            ManifestPath = manifestPath;
            SourceDirectory = Path.GetDirectoryName(manifestPath);
            Manifest = (manifest ?? new NativeLibraryManifest()).WithDefaults(Path.GetFileName(SourceDirectory));
            IsEditable = editable;
        }

        /// <summary>Reads one manifest directly (discovery normally does this).</summary>
        public static NativeLibrary FromManifest(string manifestPath, bool editable = true)
        {
            var manifest = JsonUtility.FromJson<NativeLibraryManifest>(File.ReadAllText(manifestPath));
            return new NativeLibrary(manifest, Path.GetFullPath(manifestPath), editable);
        }

        /// <summary>
        /// Disk path of an asset path. "Packages/x/..." lives in Library/PackageCache (or wherever the
        /// package resolves to), not in a "Packages" folder, so Path.GetFullPath alone gets it wrong.
        /// </summary>
        public static string AssetPathToFullPath(string assetPath)
        {
            var p = assetPath.Replace(Path.DirectorySeparatorChar, '/');
            if (p.StartsWith("Packages/", StringComparison.Ordinal))
            {
                var info = UnityEditor.PackageManager.PackageInfo.FindForAssetPath(p);
                if (info != null && !string.IsNullOrEmpty(info.resolvedPath))
                    return Path.GetFullPath(Path.Combine(info.resolvedPath, p.Substring(info.assetPath.Length).TrimStart('/')));
            }
            return Path.GetFullPath(assetPath);
        }

        /// <summary>purrnative.json files under <paramref name="root"/>, skipping folders Unity ignores ("Foo~", ".foo").</summary>
        static IEnumerable<string> FindManifests(string root)
        {
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                var dir = pending.Pop();
                var manifest = Path.Combine(dir, ManifestFileName);
                if (File.Exists(manifest)) yield return manifest;

                string[] subdirs;
                try
                {
                    subdirs = Directory.GetDirectories(dir);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    continue;
                }

                foreach (var sub in subdirs)
                {
                    var name = Path.GetFileName(sub);
                    if (name.EndsWith("~") || name.StartsWith(".")) continue;
                    pending.Push(sub);
                }
            }
        }

        static readonly HashSet<string> StandardHeaders = new(StringComparer.OrdinalIgnoreCase)
        {
            // C standard library
            "assert", "complex", "ctype", "errno", "fenv", "float", "inttypes", "iso646", "limits", "locale", "math",
            "setjmp", "signal", "stdalign", "stdarg", "stdatomic", "stdbit", "stdbool", "stdckdint", "stddef", "stdint",
            "stdio", "stdlib", "stdnoreturn", "string", "tgmath", "threads", "time", "uchar", "wchar", "wctype",
            // common platform headers
            "windows", "winsock2", "intrin", "malloc", "memory", "alloca", "unistd", "pthread", "dlfcn", "fcntl",
            "strings", "sched", "semaphore", "dirent", "emmintrin", "immintrin", "xmmintrin", "arm_neon",
        };

        /// <summary>True for e.g. "math.h": in IL2CPP's single include folder it would replace the system header.</summary>
        public static bool ShadowsStandardHeader(string fileName) =>
            Path.GetExtension(fileName).Equals(".h", StringComparison.OrdinalIgnoreCase) &&
            StandardHeaders.Contains(Path.GetFileNameWithoutExtension(fileName));

        /// <summary>"Physics World" / "PhysicsWorld" -> "physics_world": a valid C identifier and file name.</summary>
        public static string ToLibraryName(string folderName)
        {
            var s = System.Text.RegularExpressions.Regex.Replace(folderName ?? "", @"(?<=[a-z0-9])(?=[A-Z])", "_");
            s = System.Text.RegularExpressions.Regex.Replace(s.ToLowerInvariant(), @"[^a-z0-9]+", "_").Trim('_');
            if (s.Length == 0) s = "native";
            return char.IsDigit(s[0]) ? "lib_" + s : s;
        }

        /// <summary>"physics_world" -> "PhysicsWorld".</summary>
        public static string ToClassName(string libraryName) =>
            string.Concat(libraryName.Split('_').Where(p => p.Length > 0).Select(p => char.ToUpperInvariant(p[0]) + p.Substring(1)));

        string Resolve(string relative) => string.IsNullOrEmpty(relative)
            ? null
            : Path.GetFullPath(Path.Combine(SourceDirectory, relative));

        public IEnumerable<string> SourceFiles => EnumerateFiles(SourceExtensions);
        public IEnumerable<string> HeaderFiles => EnumerateFiles(HeaderExtensions);
        public IEnumerable<string> HeadersForBindings => Manifest.headers.Length > 0
            ? Manifest.headers.Select(h => Path.GetFullPath(Path.Combine(SourceDirectory, h)))
            : HeaderFiles.Where(h => !string.Equals(Path.GetFileName(h), SharedHeaderName, StringComparison.OrdinalIgnoreCase));

        public static bool IsSourceOrHeader(string path)
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            return SourceExtensions.Contains(ext) || HeaderExtensions.Contains(ext);
        }

        IEnumerable<string> EnumerateFiles(string[] extensions) =>
            Directory.EnumerateFiles(SourceDirectory, "*", SearchOption.AllDirectories)
                .Where(f => extensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
                .Where(f => !IsInHiddenFolder(f))
                .OrderBy(f => f, StringComparer.Ordinal);

        bool IsInHiddenFolder(string file)
        {
            // Unity ignores "Foo~" and ".foo" folders; so do we. A subfolder with its own
            // purrnative.json is a separate library, not part of this one.
            var rel = file.Substring(SourceDirectory.Length).Replace('\\', '/');
            if (rel.Split('/').Any(part => part.EndsWith("~") || part.StartsWith("."))) return true;
            for (var dir = Path.GetDirectoryName(file); dir != null && dir.Length > SourceDirectory.Length; dir = Path.GetDirectoryName(dir))
                if (File.Exists(Path.Combine(dir, ManifestFileName))) return true;
            return false;
        }

        /// <summary>Source paths relative to <see cref="SourceDirectory"/>, forward slashes.</summary>
        public IEnumerable<string> RelativeSourceFiles =>
            SourceFiles.Select(f => f.Substring(SourceDirectory.Length + 1).Replace('\\', '/'));

        // --- discovery --------------------------------------------------------------------------------

        static List<NativeLibrary> _cache;

        public static IReadOnlyList<NativeLibrary> All => _cache ??= Discover();

        public static void InvalidateCache() => _cache = null;

        public static NativeLibrary Find(string name) => All.FirstOrDefault(l => l.Name == name);

        static List<NativeLibrary> Discover()
        {
            var result = new List<NativeLibrary>();
            var roots = new List<(string path, bool editable)> { (Path.GetFullPath("Assets"), true) };

            foreach (var package in UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages())
            {
                if (package.source == UnityEditor.PackageManager.PackageSource.BuiltIn ||
                    package.name.StartsWith("com.unity.", StringComparison.Ordinal))
                    continue;

                bool editable = package.source == UnityEditor.PackageManager.PackageSource.Embedded ||
                                package.source == UnityEditor.PackageManager.PackageSource.Local;
                if (!string.IsNullOrEmpty(package.resolvedPath) && Directory.Exists(package.resolvedPath))
                    roots.Add((package.resolvedPath, editable));
            }

            foreach (var (root, editable) in roots)
            {
                foreach (var file in FindManifests(root))
                {
                    try
                    {
                        var lib = FromManifest(file, editable);
                        if (result.Any(l => l.Name == lib.Name))
                        {
                            Debug.LogError($"[PurrNative] {file}: another library is already named '{lib.Name}'");
                            continue;
                        }

                        result.Add(lib);
                    }
                    catch (Exception e)
                    {
                        Debug.LogError($"[PurrNative] could not read {file}: {e.Message}");
                    }
                }
            }

            return result;
        }
    }
}
