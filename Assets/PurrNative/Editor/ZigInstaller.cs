using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using UnityEditor;
using Debug = UnityEngine.Debug;

namespace PurrNative.Editor
{
    /// <summary>
    /// Downloads the pinned Zig into a per-user folder shared by every project, so nobody has to install
    /// anything by hand. Verified against the SHA-256 from ziglang.org's release index.
    /// </summary>
    public static class ZigInstaller
    {
        const string IndexUrl = "https://ziglang.org/download/index.json";

        /// <summary>%LOCALAPPDATA%\PurrNative\zig, ~/Library/Caches/PurrNative/zig or ~/.cache/PurrNative/zig.</summary>
        public static string InstallRoot
        {
            get
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string baseDir =
                    RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) :
                    RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? Path.Combine(home, "Library", "Caches") :
                    Environment.GetEnvironmentVariable("XDG_CACHE_HOME") is { Length: > 0 } xdg ? xdg : Path.Combine(home, ".cache");
                return Path.Combine(baseDir, "PurrNative", "zig");
            }
        }

        public static string ExecutableFor(string version) => Path.Combine(InstallRoot, version, ZigToolchain.ExeName);

        static Task<bool> _task;

        public static bool IsInstalling => _task != null && !_task.IsCompleted;

        /// <summary>Starts (or joins) a background install of the pinned version, with a progress bar in the status bar.</summary>
        public static Task<bool> InstallAsync()
        {
            if (IsInstalling) return _task;
            string version = ZigToolchain.PinnedVersion; // Unity API: read on the main thread
            int progress = Progress.Start($"Installing Zig {version}", "PurrNative compiles your C/C++ with it");
            _task = Task.Run(() =>
            {
                try
                {
                    Install(version, (p, msg) => Progress.Report(progress, p, msg));
                    Progress.Finish(progress);
                    return true;
                }
                catch (Exception e)
                {
                    Debug.LogError($"[PurrNative] could not install Zig {version}: {e.Message}\n" +
                                   "Install it yourself and point Tools > PurrNative > Set Zig Path... at it.");
                    Progress.Finish(progress, Progress.Status.Failed);
                    return false;
                }
                finally
                {
                    ZigToolchain.Invalidate();
                }
            });
            return _task;
        }

        /// <summary>Installs synchronously if needed (builds, batch mode). Returns true when Zig is available afterwards.</summary>
        public static bool EnsureInstalled()
        {
            if (ZigToolchain.IsAvailable) return true;
            Debug.Log($"[PurrNative] Zig not found; downloading Zig {ZigToolchain.PinnedVersion} to {InstallRoot}");
            return InstallAsync().GetAwaiter().GetResult() && ZigToolchain.IsAvailable;
        }

        static void Install(string version, Action<float, string> report)
        {
            string key = HostKey();
            report(0, "fetching release index");
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("PurrNative");
            var index = http.GetStringAsync(IndexUrl).GetAwaiter().GetResult();
            if (!TryFindRelease(index, version, key, out var url, out var sha))
                throw new Exception($"ziglang.org has no Zig {version} build for {key}");

            var dest = Path.Combine(InstallRoot, version);
            Directory.CreateDirectory(InstallRoot);
            var archive = Path.Combine(InstallRoot, Path.GetFileName(new Uri(url).AbsolutePath) + ".download");
            var staging = dest + ".extracting";
            try
            {
                using (var response = http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult())
                {
                    response.EnsureSuccessStatusCode();
                    long total = response.Content.Headers.ContentLength ?? 0;
                    using var input = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
                    using var output = File.Create(archive);
                    var buffer = new byte[1 << 16];
                    long done = 0;
                    int read;
                    while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        output.Write(buffer, 0, read);
                        done += read;
                        if (total > 0) report(0.9f * done / total, $"downloading {done >> 20} / {total >> 20} MB");
                    }
                }

                report(0.9f, "verifying");
                using (var sha256 = SHA256.Create())
                using (var file = File.OpenRead(archive))
                {
                    var got = BitConverter.ToString(sha256.ComputeHash(file)).Replace("-", "").ToLowerInvariant();
                    if (got != sha.ToLowerInvariant()) throw new Exception($"checksum mismatch for {url} (got {got}, expected {sha})");
                }

                report(0.95f, "extracting");
                if (Directory.Exists(staging)) Directory.Delete(staging, true);
                Directory.CreateDirectory(staging);
                if (url.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    ZipFile.ExtractToDirectory(archive, staging);
                else
                    RunTar(archive, staging);

                // Archives hold a single top-level folder (zig-<arch>-<os>-<version>/).
                var top = Directory.GetDirectories(staging);
                var root = top.Length == 1 && !File.Exists(Path.Combine(staging, ZigToolchain.ExeName)) ? top[0] : staging;
                if (Directory.Exists(dest)) Directory.Delete(dest, true);
                Directory.Move(root, dest);
                Debug.Log($"[PurrNative] installed Zig {version} to {dest}");
            }
            finally
            {
                try { File.Delete(archive); } catch { /* best effort */ }
                try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { /* best effort */ }
            }
        }

        static void RunTar(string archive, string into)
        {
            using var p = Process.Start(new ProcessStartInfo("tar", $"-xf \"{archive}\" -C \"{into}\"")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
            });
            var err = p!.StandardError.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode != 0) throw new Exception("tar failed: " + err);
        }

        /// <summary>ziglang.org's key for this machine, e.g. "x86_64-windows" or "aarch64-macos".</summary>
        public static string HostKey()
        {
            var arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "aarch64" : "x86_64";
            var os = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "windows"
                : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "macos" : "linux";
            return arch + "-" + os;
        }

        /// <summary>Reads index.json: { "&lt;version&gt;": { "&lt;arch-os&gt;": { "tarball": ..., "shasum": ... } } }.</summary>
        public static bool TryFindRelease(string indexJson, string version, string key, out string url, out string sha)
        {
            url = sha = null;
            var v = Regex.Match(indexJson, "\"" + Regex.Escape(version) + "\"\\s*:\\s*\\{");
            if (!v.Success) return false;
            var block = Object(indexJson, v.Index + v.Length - 1);
            var p = Regex.Match(block, "\"" + Regex.Escape(key) + "\"\\s*:\\s*\\{(?<body>[^}]*)\\}");
            if (!p.Success) return false;
            var body = p.Groups["body"].Value;
            url = Regex.Match(body, "\"tarball\"\\s*:\\s*\"(?<v>[^\"]+)\"").Groups["v"].Value;
            sha = Regex.Match(body, "\"shasum\"\\s*:\\s*\"(?<v>[^\"]+)\"").Groups["v"].Value;
            return url.Length > 0 && sha.Length > 0;
        }

        /// <summary>The JSON object starting at <paramref name="open"/> (a '{'), braces inside strings ignored.</summary>
        static string Object(string s, int open)
        {
            int depth = 0;
            bool inString = false;
            for (int i = open; i < s.Length; i++)
            {
                char c = s[i];
                if (inString)
                {
                    if (c == '\\') i++;
                    else if (c == '"') inString = false;
                }
                else if (c == '"') inString = true;
                else if (c == '{') depth++;
                else if (c == '}' && --depth == 0) return s.Substring(open, i - open + 1);
            }
            return s.Substring(open);
        }
    }
}
