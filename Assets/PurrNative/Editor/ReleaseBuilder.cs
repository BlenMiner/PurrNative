using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace PurrNative.Editor
{
    /// <summary>
    /// Builds the prebuilt binaries (Mono players + editor fallback) for every desktop platform from
    /// this machine, writes them into the library's pluginsPath, and stamps them with a hash of
    /// everything that went into them so stale binaries are caught before they ship.
    /// </summary>
    public static class ReleaseBuilder
    {
        public const string StampFileName = ".purrnative-stamp"; // dot-file: Unity doesn't import it

        public static string StampPath(NativeLibrary lib) => Path.Combine(lib.PluginsDirectory, StampFileName);

        /// <summary>Hash of sources, headers, manifest, build script, Zig version and platform list.</summary>
        public static string ComputeHash(NativeLibrary lib)
        {
            using var sha = SHA256.Create();
            using var stream = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write);
            void Add(string s)
            {
                var bytes = Encoding.UTF8.GetBytes(s + "\n");
                stream.Write(bytes, 0, bytes.Length);
            }

            Add("purrnative-stamp-v1");
            Add(ZigToolchain.PinnedVersion);
            Add(File.ReadAllText(ZigToolchain.BuildScript).Replace("\r\n", "\n"));
            Add(File.ReadAllText(lib.ManifestPath).Replace("\r\n", "\n"));
            Add(File.ReadAllText(ZigToolchain.SharedHeader).Replace("\r\n", "\n"));
            foreach (var p in Platforms.Release) Add(p.Folder + "=" + string.Join("+", p.Triples));

            foreach (var file in lib.SourceFiles.Concat(lib.HeaderFiles).OrderBy(f => f, StringComparer.Ordinal))
            {
                Add(file.Substring(lib.SourceDirectory.Length).Replace('\\', '/'));
                // Normalize line endings so a git autocrlf checkout doesn't look "stale".
                Add(File.ReadAllText(file).Replace("\r\n", "\n"));
            }

            stream.FlushFinalBlock();
            return BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
        }

        public static bool IsUpToDate(NativeLibrary lib, out string reason)
        {
            reason = null;
            if (string.IsNullOrEmpty(lib.Manifest.pluginsPath))
            {
                reason = "no \"pluginsPath\" in purrnative.json";
                return false;
            }

            foreach (var p in Platforms.Release)
            {
                var file = Path.Combine(lib.PluginsDirectory, p.Folder, p.FileName(lib.Name));
                if (!File.Exists(file))
                {
                    reason = $"missing {p.Folder}/{p.FileName(lib.Name)}";
                    return false;
                }
            }

            var stamp = File.Exists(StampPath(lib)) ? File.ReadAllText(StampPath(lib)).Trim() : "";
            if (stamp != ComputeHash(lib))
            {
                reason = "sources changed since the binaries were built";
                return false;
            }

            return true;
        }

        /// <summary>Builds every release platform. Synchronous; a cold build takes ~40s, a warm one a second or two.</summary>
        public static bool Build(NativeLibrary lib)
        {
            if (string.IsNullOrEmpty(lib.Manifest.pluginsPath))
            {
                Debug.LogError($"[PurrNative] {lib.Name}: set \"pluginsPath\" in purrnative.json to build release binaries");
                return false;
            }

            var staging = Path.GetFullPath(Path.Combine("Library/PurrNative/release", lib.Name));
            var targets = new List<(string triple, string folder)>();
            foreach (var p in Platforms.Release)
            {
                if (p.Triples.Length == 1) targets.Add((p.Triples[0], p.Folder));
                else targets.AddRange(p.Triples.Select(t => (t, p.Folder + "-" + t.Split('-')[0])));
            }

            using (new ProgressScope($"Building {lib.Name} for {Platforms.Release.Length} platforms"))
            {
                var result = ZigBuild.RunAsync(lib, release: true, staging, targets).GetAwaiter().GetResult();
                ZigBuild.Report(lib, result);
                if (!result.Success) return false;

                int changed = 0;
                foreach (var p in Platforms.Release)
                {
                    var dest = Path.Combine(lib.PluginsDirectory, p.Folder, p.FileName(lib.Name));
                    byte[] bytes = p.Triples.Length == 1
                        ? File.ReadAllBytes(Path.Combine(staging, p.Folder, p.FileName(lib.Name)))
                        : MachO.CreateUniversal(p.Triples.Select(t => File.ReadAllBytes(
                            Path.Combine(staging, p.Folder + "-" + t.Split('-')[0], p.FileName(lib.Name)))).ToArray());

                    if (File.Exists(dest) && File.ReadAllBytes(dest).AsSpan().SequenceEqual(bytes)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    File.WriteAllBytes(dest, bytes);
                    changed++;
                }

                File.WriteAllText(StampPath(lib), ComputeHash(lib) + "\n");
                Debug.Log($"[PurrNative] {lib.Name}: release binaries built in {result.Duration.TotalSeconds:0.0}s " +
                          $"({changed} changed) -> {lib.PluginsDirectory}");
                if (changed > 0) AssetDatabase.Refresh();
                PluginConfigurator.ConfigureAll();
                return true;
            }
        }

        readonly struct ProgressScope : IDisposable
        {
            public ProgressScope(string title)
            {
                if (!Application.isBatchMode) EditorUtility.DisplayProgressBar("PurrNative", title, 0.5f);
            }

            public void Dispose()
            {
                if (!Application.isBatchMode) EditorUtility.ClearProgressBar();
            }
        }
    }

    /// <summary>Writes a Mach-O universal ("fat") binary; Zig builds one architecture at a time and has no lipo.</summary>
    public static class MachO
    {
        const int Align = 14; // 16 KiB slices, what Apple's lipo uses for arm64

        public static byte[] CreateUniversal(params byte[][] slices)
        {
            using var ms = new MemoryStream();
            void BE(uint v)
            {
                ms.WriteByte((byte)(v >> 24));
                ms.WriteByte((byte)(v >> 16));
                ms.WriteByte((byte)(v >> 8));
                ms.WriteByte((byte)v);
            }

            BE(0xCAFEBABE);
            BE((uint)slices.Length);

            long offset = 1 << Align;
            var offsets = new long[slices.Length];
            for (int i = 0; i < slices.Length; i++)
            {
                var s = slices[i];
                if (BitConverter.ToUInt32(s, 0) != 0xFEEDFACF) throw new InvalidDataException("not a 64-bit Mach-O slice");
                offsets[i] = offset;
                BE(BitConverter.ToUInt32(s, 4)); // cputype
                BE(BitConverter.ToUInt32(s, 8)); // cpusubtype
                BE((uint)offset);
                BE((uint)s.Length);
                BE(Align);
                offset = (offset + s.Length + (1 << Align) - 1) & ~((1L << Align) - 1);
            }

            for (int i = 0; i < slices.Length; i++)
            {
                ms.SetLength(offsets[i]);
                ms.Position = offsets[i];
                ms.Write(slices[i], 0, slices[i].Length);
            }

            return ms.ToArray();
        }
    }
}
