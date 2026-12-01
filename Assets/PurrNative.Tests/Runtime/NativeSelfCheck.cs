using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace PurrNative.Tests
{
    /// <summary>
    /// Exercises every binding shape (ints, floats, bool, structs by value and by pointer, arrays,
    /// size_t, C and C++ sources). Runs in editor tests and inside built players:
    ///   Player.exe -batchmode -nographics -purrnative-selftest result.txt
    /// </summary>
    public static unsafe class NativeSelfCheck
    {
        public static string Backend =>
#if UNITY_EDITOR
            "editor (hot reload)";
#elif ENABLE_IL2CPP
            "il2cpp (sources compiled into GameAssembly)";
#else
            "mono (prebuilt binary)";
#endif

        public static List<string> Run()
        {
            var failures = new List<string>();
            void Check(string name, bool ok, object got)
            {
                if (!ok) failures.Add($"{name}: got {got}");
            }

            Check("Version", TestNative.Version() >= 1, TestNative.Version());
            Check("Add", TestNative.Add(2, 3) == 5, TestNative.Add(2, 3));
            // PurrHello is untouched output of Create > PurrNative > Native Library.
            Check("PurrHello.Add", PurrHello.Add(40, 2) == 42, PurrHello.Add(40, 2));

            var values = new[] { 3f, 1f, 4f, 1.5f };
            fixed (float* p = values)
            {
                Check("Sum", TestNative.Sum(p, values.Length) == 9.5f, TestNative.Sum(p, values.Length));

                var stats = TestNative.ComputeStats(p, values.Length);
                Check("ComputeStats", stats.min == 1f && stats.max == 4f && stats.mean == 2.375f && stats.count == 4,
                    $"{stats.min} {stats.max} {stats.mean} {stats.count}");

                TestNative.Sort(p, values.Length);
            }
            Check("Sort", values[0] == 1f && values[1] == 1.5f && values[2] == 3f && values[3] == 4f, string.Join(",", values));

            Check("IsPositive(1)", TestNative.IsPositive(1f), false);
            Check("IsPositive(-1)", !TestNative.IsPositive(-1f), true);

            var z = TestNative.Cross(new Vec3 { x = 1 }, new Vec3 { y = 1 });
            Check("Cross", z.x == 0 && z.y == 0 && z.z == 1, $"{z.x},{z.y},{z.z}");

            var v = new Vec3 { x = 1, y = 2, z = 3 };
            TestNative.Scale(&v, 2f);
            Check("Scale", v.x == 2 && v.y == 4 && v.z == 6, $"{v.x},{v.y},{v.z}");

            var bytes = Encoding.ASCII.GetBytes("purr");
            fixed (byte* b = bytes)
            {
                ulong hash = TestNative.Fnv1a(b, (nuint)bytes.Length);
                Check("Fnv1a", hash == 0x6c7c070e275e6392UL, hash.ToString("x"));
            }

            return failures;
        }

#if !UNITY_EDITOR
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void RunFromCommandLine()
        {
            var args = Environment.GetCommandLineArgs();
            int i = Array.IndexOf(args, "-purrnative-selftest");
            if (i < 0 || i + 1 >= args.Length) return;

            var sb = new StringBuilder($"backend: {Backend}\n");
            int code;
            try
            {
                var failures = Run();
                foreach (var f in failures) sb.AppendLine("FAIL " + f);
                sb.AppendLine(failures.Count == 0 ? "PASS" : $"FAILED {failures.Count}");
                code = failures.Count == 0 ? 0 : 1;
            }
            catch (Exception e)
            {
                sb.AppendLine("EXCEPTION " + e);
                code = 2;
            }

            File.WriteAllText(args[i + 1], sb.ToString());
            Application.Quit(code);
        }
#endif
    }
}
