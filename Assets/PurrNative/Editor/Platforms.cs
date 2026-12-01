using System.Linq;
using System.Runtime.InteropServices;
using UnityEditor;

namespace PurrNative.Editor
{
    /// <summary>A target that gets a prebuilt binary (Mono players, and the editor fallback).</summary>
    public sealed class ReleasePlatform
    {
        /// <summary>Folder under the library's pluginsPath, e.g. "win-x64".</summary>
        public string Folder { get; }
        /// <summary>Zig target triples built for this folder. Two triples = macOS universal binary.</summary>
        public string[] Triples { get; }
        public BuildTarget BuildTarget { get; }
        /// <summary>PluginImporter "CPU" value for this binary.</summary>
        public string Cpu { get; }

        public ReleasePlatform(string folder, BuildTarget target, string cpu, params string[] triples)
        {
            Folder = folder;
            BuildTarget = target;
            Cpu = cpu;
            Triples = triples;
        }

        public string FileName(string library) => BuildTarget switch
        {
            BuildTarget.StandaloneWindows64 => library + ".dll",
            BuildTarget.StandaloneOSX => "lib" + library + ".dylib",
            _ => "lib" + library + ".so",
        };
    }

    public static class Platforms
    {
        /// <summary>
        /// Every platform where a Unity player can run on Mono. Everything else (iOS, Android 64-bit,
        /// WebGL, consoles) is IL2CPP-only and compiles the sources directly.
        /// Linux targets pin glibc 2.17 so the binaries load on old server distros.
        /// </summary>
        public static readonly ReleasePlatform[] Release =
        {
            new("win-x64", BuildTarget.StandaloneWindows64, "x86_64", "x86_64-windows-gnu"),
            new("win-arm64", BuildTarget.StandaloneWindows64, "ARM64", "aarch64-windows-gnu"),
            new("linux-x64", BuildTarget.StandaloneLinux64, "x86_64", "x86_64-linux-gnu.2.17"),
            new("linux-arm64", BuildTarget.StandaloneLinux64, "ARM64", "aarch64-linux-gnu.2.17"),
            new("macos", BuildTarget.StandaloneOSX, "AnyCPU", "aarch64-macos", "x86_64-macos"),
        };

        static bool IsArm => RuntimeInformation.OSArchitecture == Architecture.Arm64;

        /// <summary>The release platform matching the machine the editor runs on.</summary>
        public static ReleasePlatform HostRelease => Application switch
        {
            HostOS.Windows => Release.First(p => p.Folder == (IsArm ? "win-arm64" : "win-x64")),
            HostOS.Mac => Release.First(p => p.Folder == "macos"),
            _ => Release.First(p => p.Folder == (IsArm ? "linux-arm64" : "linux-x64")),
        };

        /// <summary>Zig triple for the editor's own (debug, hot-reload) build.</summary>
        public static string HostTriple => Application switch
        {
            HostOS.Windows => IsArm ? "aarch64-windows-gnu" : "x86_64-windows-gnu",
            _ => "native",
        };

        public static string HostFileName(string library) => Application switch
        {
            HostOS.Windows => library + ".dll",
            HostOS.Mac => "lib" + library + ".dylib",
            _ => "lib" + library + ".so",
        };

        enum HostOS { Windows, Mac, Linux }

        static HostOS Application => UnityEngine.Application.platform switch
        {
            UnityEngine.RuntimePlatform.WindowsEditor => HostOS.Windows,
            UnityEngine.RuntimePlatform.OSXEditor => HostOS.Mac,
            _ => HostOS.Linux,
        };
    }
}
