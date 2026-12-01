using System;
using System.Collections;
using System.IO;
using NUnit.Framework;
using PurrNative.Editor;
using UnityEngine;
using UnityEngine.TestTools;

namespace PurrNative.Tests.Editor
{
    /// <summary>The generated bindings, called through the editor's hot-reload path.</summary>
    public class BindingTests
    {
        [Test]
        public void TestLibraryIsLoaded()
        {
            Assert.IsTrue(HotReload.IsLoaded(TestNative.LibraryName), "purrnative_tests is not loaded");
        }

        [Test]
        public void AllBindingShapesWork()
        {
            var failures = NativeSelfCheck.Run();
            Assert.IsEmpty(failures, string.Join("\n", failures));
        }

        [Test]
        public void NativeFileNamesAreUniqueForIl2cpp()
        {
            Assert.IsNull(PluginConfigurator.FindFileNameClashes());
        }

        [Test]
        public void GeneratedFileIsUpToDate()
        {
            var lib = NativeLibrary.Find(TestNative.LibraryName);
            Assert.NotNull(lib);
            Assert.AreEqual(BindingGenerator.Generate(lib), File.ReadAllText(lib.BindingsPath),
                "TestNative.g.cs is stale: run Tools > PurrNative > Regenerate Bindings");
        }
    }

    /// <summary>
    /// The real workflow end to end: save the .cpp, the watcher notices, Zig rebuilds, the library is
    /// swapped, and the generated binding returns the new value, with no domain reload.
    /// </summary>
    public class WatcherTests
    {
        string _path, _original;

        [SetUp]
        public void SetUp()
        {
            if (!ZigToolchain.IsAvailable || !HotReloadController.AutoHotReload) Assert.Ignore("needs Zig and auto hot reload");
            _path = Path.Combine(NativeLibrary.Find(TestNative.LibraryName).SourceDirectory, "test_native.cpp");
            _original = File.ReadAllText(_path);
        }

        [TearDown]
        public void TearDown()
        {
            if (_original != null) File.WriteAllText(_path, _original);
        }

        [UnityTest]
        public IEnumerator SavingTheSourceSwapsTheCode()
        {
            const string from = "int32_t tn_version(void) { return 1; }";
            StringAssert.Contains(from, _original);
            int before = HotReload.Generation(TestNative.LibraryName);

            File.WriteAllText(_path, _original.Replace(from, "int32_t tn_version(void) { return 1337; }"));
            yield return WaitFor(() => TestNative.Version() == 1337, 30);
            Assert.AreEqual(1337, TestNative.Version(), "edit was not hot reloaded");
            Assert.Greater(HotReload.Generation(TestNative.LibraryName), before);

            File.WriteAllText(_path, _original);
            yield return WaitFor(() => TestNative.Version() == 1, 30);
            Assert.AreEqual(1, TestNative.Version(), "revert was not hot reloaded");
        }

        static IEnumerator WaitFor(Func<bool> condition, double seconds)
        {
            var end = DateTime.UtcNow.AddSeconds(seconds);
            while (!condition() && DateTime.UtcNow < end) yield return null;
        }
    }

    public class GeneratorTests
    {
        static string Gen(string header) =>
            BindingGenerator.Generate(new NativeLibraryManifest { name = "x", className = "X", stripPrefix = "x_" },
                new[] { ("x.h", header) });

        [Test]
        public void MapsTypesAndNames()
        {
            var code = Gen(@"
                PN_STRUCT typedef struct x_body { float pos[3]; int32_t id; bool awake; } x_body;
                /* a comment PN_API void hidden(void); */
                PN_API bool x_step_world(x_body* bodies, size_t count, float dt);
                PN_API uint64_t x_hash(const uint8_t*, size_t);");

            StringAssert.Contains("public unsafe partial struct Body", code);
            StringAssert.Contains("public fixed float pos[3];", code);
            StringAssert.Contains("public static bool StepWorld(Body* bodies, nuint count, float dt)", code);
            StringAssert.Contains("return __x_step_world(bodies, count, dt) != 0;", code);
            StringAssert.Contains("delegate* unmanaged[Cdecl]<Body*, nuint, float, byte>", code);
            StringAssert.Contains("public static ulong Hash(byte* arg0, nuint arg1)", code);
            StringAssert.DoesNotContain("hidden", code);
        }

        [Test]
        public void BoolParametersAreMarshalledAsBytes()
        {
            var code = Gen("PN_API void x_set(bool on);");
            StringAssert.Contains("__x_set((byte)(on ? 1 : 0));", code);
        }

        [Test]
        public void RejectsPlatformDependentLong()
        {
            var e = Assert.Throws<BindingGenerator.GeneratorException>(() => Gen("PN_API long x_bad(void);"));
            StringAssert.Contains("x.h:1", e.Message);
            StringAssert.Contains("int64_t", e.Message);
        }

        [Test]
        public void RejectsUnknownTypes()
        {
            var e = Assert.Throws<BindingGenerator.GeneratorException>(() => Gen("PN_API void x_bad(std::string s);"));
            StringAssert.Contains("unsupported type", e.Message);
        }
    }

    /// <summary>The zero-config path: defaults, the Create menu template, the Zig installer's index parsing.</summary>
    public unsafe class SimpleSetupTests
    {
        string _dir;
        delegate* unmanaged[Cdecl]<int, int, int> _add;

        [SetUp]
        public void SetUp() => _dir = Path.GetFullPath($"Library/PurrNative/test-tmp/setup_{Guid.NewGuid():N}");

        [TearDown]
        public void TearDown()
        {
            HotReload.Unload("purr_sim_world");
            try { Directory.Delete(_dir, true); } catch { /* best effort */ }
        }

        [Test]
        public void EmptyManifestGetsDefaultsFromTheFolderName()
        {
            var folder = Path.Combine(_dir, "PhysicsWorld");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, NativeLibrary.ManifestFileName), "{}");
            File.WriteAllText(Path.Combine(folder, NativeLibrary.SharedHeaderName), "// shared");
            File.WriteAllText(Path.Combine(folder, "world.h"), "// api");

            var lib = NativeLibrary.FromManifest(Path.Combine(folder, NativeLibrary.ManifestFileName));
            Assert.AreEqual("physics_world", lib.Name);
            Assert.AreEqual("PhysicsWorld", lib.Manifest.className);
            Assert.AreEqual("physics_world_", lib.Manifest.stripPrefix);
            Assert.AreEqual(Path.Combine(folder, "PhysicsWorld.g.cs"), lib.BindingsPath);
            Assert.AreEqual(Path.Combine(folder, "Plugins"), lib.PluginsDirectory);
            CollectionAssert.AreEqual(new[] { Path.Combine(folder, "world.h") }, lib.HeadersForBindings);
        }

        [Test]
        public void TemplateBuildsAndRuns()
        {
            if (!ZigToolchain.IsAvailable) Assert.Ignore("Zig not installed");
            var lib = NativeLibraryTemplate.Write(Path.Combine(_dir, "Purr Sim World"), "Purr Sim World"); // spaces on purpose
            Assert.AreEqual("purr_sim_world", lib.Name);

            var code = File.ReadAllText(lib.BindingsPath);
            StringAssert.Contains("public static unsafe partial class PurrSimWorld", code);
            StringAssert.Contains("public static int Add(int a, int b)", code);
            StringAssert.Contains("\"allowUnsafeCode\": true", File.ReadAllText(Path.Combine(lib.SourceDirectory, "PurrNative.PurrSimWorld.asmdef")));

            HotReload.Register(lib.Name, resolve => _add = (delegate* unmanaged[Cdecl]<int, int, int>)resolve("purr_sim_world_add"));
            var result = ZigBuild.RunAsync(lib, false, lib.DevOutputDirectory, new[] { (Platforms.HostTriple, ".") }).GetAwaiter().GetResult();
            Assert.IsTrue(result.Success, result.Output);
            Assert.IsTrue(HotReload.Load(lib.Name, lib.DevBinaryPath, out var error), error);
            Assert.AreEqual(5, _add(2, 3));
        }

        [Test]
        public void SharedHeaderDefinesAreNotMistakenForFunctions()
        {
            var header = File.ReadAllText(ZigToolchain.SharedHeader) + "\nPN_API int32_t x_one(void);\n";
            var code = BindingGenerator.Generate(new NativeLibraryManifest { name = "x", className = "X", stripPrefix = "x_" },
                new[] { ("purrnative.h", header) });
            StringAssert.Contains("public static int One()", code);
            StringAssert.DoesNotContain("__declspec", code);
            StringAssert.DoesNotContain("__attribute__", code);
        }

        [Test]
        public void WithoutZigTheEditorRunsThePrebuiltBinary()
        {
            // What a teammate without Zig, or a user of a package with native code, gets.
            var dev = NativeLibrary.Find(TestNative.LibraryName);
            var shipped = NativeLibrary.FromManifest(dev.ManifestPath, editable: false);
            try
            {
                HotReloadController.EnsureLoaded(shipped);
                StringAssert.Contains(Path.Combine("Plugins", Platforms.HostRelease.Folder), HotReload.LoadedFrom(dev.Name));
                var failures = NativeSelfCheck.Run();
                Assert.IsEmpty(failures, string.Join("\n", failures));
            }
            finally
            {
                HotReloadController.EnsureLoaded(dev);
            }
            StringAssert.Contains(Path.Combine("Library", "PurrNative", "dev"), HotReload.LoadedFrom(dev.Name));
        }

        [Test]
        public void TemplateNeverShadowsTypesHeadersOrOtherLibraries()
        {
            // "Physics" would shadow UnityEngine.Physics for every script in the project.
            var physics = NativeLibraryTemplate.Write(Path.Combine(_dir, "Physics"), "Physics");
            Assert.AreEqual("physics", physics.Name);
            Assert.AreEqual("PhysicsNative", physics.Manifest.className);
            StringAssert.Contains("class PhysicsNative", File.ReadAllText(physics.BindingsPath));
            Assert.IsTrue(File.Exists(Path.Combine(physics.SourceDirectory, "PurrNative.PhysicsNative.asmdef")));

            // "math.h" would replace <math.h> in IL2CPP's single include folder.
            var math = NativeLibraryTemplate.Write(Path.Combine(_dir, "Math"), "Math");
            Assert.AreEqual("math_lib", math.Name);
            Assert.IsTrue(File.Exists(Path.Combine(math.SourceDirectory, "math_lib.h")));

            // A second "PurrHello" folder somewhere else must not reuse the existing library's name.
            var hello = NativeLibraryTemplate.Write(Path.Combine(_dir, "PurrHello"), "PurrHello");
            Assert.AreEqual("purr_hello_2", hello.Name);
            Assert.AreEqual("PurrHello2", hello.Manifest.className);
        }

        [TestCase("math.h", true)]
        [TestCase("Windows.h", true)]
        [TestCase("math.cpp", false)]
        [TestCase("mathx.h", false)]
        [TestCase("vector.h", false)] // C++'s <vector> has no extension, so vector.h is fine
        public void KnowsWhichHeadersShadowTheSystemOnes(string file, bool shadows) =>
            Assert.AreEqual(shadows, NativeLibrary.ShadowsStandardHeader(file));

        [Test]
        public void NestedLibraryIsNotCompiledIntoItsParent()
        {
            var outer = Path.Combine(_dir, "Outer");
            Directory.CreateDirectory(Path.Combine(outer, "Inner"));
            Directory.CreateDirectory(Path.Combine(outer, "Detail"));
            File.WriteAllText(Path.Combine(outer, NativeLibrary.ManifestFileName), "{}");
            File.WriteAllText(Path.Combine(outer, "outer.cpp"), "");
            File.WriteAllText(Path.Combine(outer, "Detail", "detail.cpp"), "");
            File.WriteAllText(Path.Combine(outer, "Inner", NativeLibrary.ManifestFileName), "{}");
            File.WriteAllText(Path.Combine(outer, "Inner", "inner.cpp"), "");

            var lib = NativeLibrary.FromManifest(Path.Combine(outer, NativeLibrary.ManifestFileName));
            CollectionAssert.AreEquivalent(new[] { "Detail/detail.cpp", "outer.cpp" }, lib.RelativeSourceFiles);
        }

        [TestCase("{\n    \"name\": \"Game\",\n    \"references\": []\n}", "\"references\": [\n        \"PurrNative.X\"\n    ]")]
        [TestCase("{\n    \"name\": \"Game\",\n    \"references\": [\"GUID:abc\"]\n}", "\"references\": [\n        \"PurrNative.X\",\"GUID:abc\"]")]
        [TestCase("{\n    \"name\": \"Game\"\n}", "\"references\": [\"PurrNative.X\"],")]
        public void AddsTheLibraryToTheUsersAsmdef(string before, string expected)
        {
            Directory.CreateDirectory(_dir);
            var path = Path.Combine(_dir, "Game.asmdef");
            File.WriteAllText(path, before);
            Assert.IsTrue(NativeLibraryTemplate.AddReference(path, "PurrNative.X"));
            var after = File.ReadAllText(path);
            StringAssert.Contains(expected, after);
            StringAssert.Contains("\"name\": \"Game\"", after);
            Assert.IsFalse(NativeLibraryTemplate.AddReference(path, "PurrNative.X"), "added twice");
            Assert.DoesNotThrow(() => JsonUtility.FromJson<AsmdefProbe>(after));
            CollectionAssert.Contains(JsonUtility.FromJson<AsmdefProbe>(after).references, "PurrNative.X");
        }

        [Serializable]
        class AsmdefProbe
        {
            public string name;
            public string[] references;
        }

        [Test]
        public void FindsTheRightReleaseInTheIndex()
        {
            const string index = @"{
              ""master"": { ""version"": ""0.18.0-dev"", ""x86_64-windows"": { ""tarball"": ""https://x/master.zip"", ""shasum"": ""aa"" } },
              ""0.17.1"": { ""date"": ""2026-01-01"", ""docs"": ""{not a brace}"",
                ""x86_64-linux"": { ""tarball"": ""https://x/linux.tar.xz"", ""shasum"": ""bb"", ""size"": ""1"" },
                ""x86_64-windows"": { ""tarball"": ""https://x/win.zip"", ""shasum"": ""cc"", ""size"": ""2"" } },
              ""0.16.0"": { ""aarch64-macos"": { ""tarball"": ""https://x/old.tar.xz"", ""shasum"": ""dd"" } }
            }";
            Assert.IsTrue(ZigInstaller.TryFindRelease(index, "0.17.1", "x86_64-windows", out var url, out var sha));
            Assert.AreEqual("https://x/win.zip", url);
            Assert.AreEqual("cc", sha);
            Assert.IsFalse(ZigInstaller.TryFindRelease(index, "0.17.1", "aarch64-macos", out _, out _), "must not read into the next version");
        }
    }

    /// <summary>
    /// The full loop on a throwaway library: build, load, change the source, rebuild, swap, and check
    /// the old copy was really released (its shadow file can be deleted).
    /// </summary>
    public unsafe class HotReloadTests
    {
        string _dir;
        NativeLibrary _lib;
        delegate* unmanaged[Cdecl]<int> _value;

        [SetUp]
        public void SetUp()
        {
            if (!ZigToolchain.IsAvailable) Assert.Ignore("Zig not installed");
            _dir = Path.GetFullPath($"Library/PurrNative/test-tmp/hotlib_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_dir);
            File.WriteAllText(Path.Combine(_dir, NativeLibrary.ManifestFileName), "{ \"name\": \"pn_hotlib_test\" }");
            WriteSource(1);
            _lib = NativeLibrary.FromManifest(Path.Combine(_dir, NativeLibrary.ManifestFileName));
            HotReload.Register(_lib.Name, resolve => _value = (delegate* unmanaged[Cdecl]<int>)resolve("hl_value"));
        }

        [TearDown]
        public void TearDown()
        {
            if (_lib != null) HotReload.Unload(_lib.Name);
            try { Directory.Delete(_dir, true); } catch { /* best effort */ }
        }

        void WriteSource(int value) => File.WriteAllText(Path.Combine(_dir, "hot.cpp"),
            "#include <stdint.h>\n" +
            "extern \"C\" __attribute__((visibility(\"default\"))) " +
            (Path.DirectorySeparatorChar == '\\' ? "__declspec(dllexport) " : "") +
            $"int32_t hl_value(void) {{ return {value}; }}\n");

        void BuildAndLoad()
        {
            var result = ZigBuild.RunAsync(_lib, false, _lib.DevOutputDirectory, new[] { (Platforms.HostTriple, ".") })
                .GetAwaiter().GetResult();
            Assert.IsTrue(result.Success, result.Output);
            Assert.IsTrue(HotReload.Load(_lib.Name, _lib.DevBinaryPath, out var error), error);
        }

        [Test]
        public void SwapsCodeAndReleasesOldCopy()
        {
            BuildAndLoad();
            Assert.AreEqual(1, _value());
            int firstGen = HotReload.Generation(_lib.Name);
            var shadowDir = HotReload.ShadowDirectory;
            var firstCopies = Directory.GetFiles(shadowDir, _lib.Name + "_*");

            WriteSource(42);
            BuildAndLoad();
            Assert.AreEqual(42, _value(), "new code not swapped in");
            Assert.AreEqual(firstGen + 1, HotReload.Generation(_lib.Name));

            foreach (var old in firstCopies)
                if (old.EndsWith(".dll") || old.EndsWith(".so") || old.EndsWith(".dylib"))
                    Assert.IsFalse(File.Exists(old), $"old copy still on disk (not unloaded?): {old}");
        }

        [Test]
        public void UnloadNullsTheBindings()
        {
            BuildAndLoad();
            Assert.IsTrue(_value != null);
            HotReload.Unload(_lib.Name);
            Assert.IsTrue(_value == null);
        }
    }
}
