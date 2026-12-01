using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using PurrNative.Editor;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace PurrNative.Tests.Journey
{
    /// <summary>
    /// What a new user does, start to finish, in one editor session: create a library from the menu
    /// inside their own assembly, call it, edit it, add a function, make a typo, use it in play mode.
    ///
    /// Domain reloads happen in the middle (the test framework restores only the step, not locals), so
    /// every step re-derives its state from disk and constants. Self-contained: copied as-is into the
    /// fresh consumer project the smoke test creates.
    /// </summary>
    public class NewUserJourney
    {
        const string Root = "Assets/PurrNativeJourney";
        const string Game = Root + "/Game";              // the user's code, with its own .asmdef
        const string LibDir = Game + "/Journey Physics";  // space in the name on purpose
        const string Name = "journey_physics";
        const string Cpp = LibDir + "/journey_physics.cpp";
        const string Header = LibDir + "/journey_physics.h";
        const string Bindings = LibDir + "/JourneyPhysics.g.cs";

        static readonly List<string> Logs = new();

        static Type FindType(string name) => AppDomain.CurrentDomain.GetAssemblies()
            .Select(a => a.GetType(name)).FirstOrDefault(t => t != null);

        static object Call(string type, string method, params object[] args)
        {
            var t = FindType(type) ?? throw new AssertionException($"type {type} not compiled");
            try
            {
                return t.GetMethod(method)!.Invoke(null, args);
            }
            catch (System.Reflection.TargetInvocationException e)
            {
                throw e.InnerException!;
            }
        }

        // The user's own code, compiled in their own assembly.
        static int GameRun() => (int)Call("JourneyGameCode", "Run");

        static void Replace(string path, string from, string to)
        {
            var text = File.ReadAllText(path);
            StringAssert.Contains(from, text);
            File.WriteAllText(path, text.Replace(from, to));
        }

        static IEnumerator WaitFor(Func<bool> condition, double seconds)
        {
            var end = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < end)
            {
                bool done;
                try { done = condition(); }
                catch (Exception) { done = false; }
                if (done) yield break;
                yield return null;
            }
        }

        static void Capture(string message, string stack, LogType type) => Logs.Add(type + ": " + message);

        [UnityTest]
        public IEnumerator FromCreateMenuToPlayMode()
        {
            if (!ZigToolchain.IsAvailable) Assert.Ignore("needs Zig");

            // 0. The user's project: a folder with its own assembly definition.
            if (AssetDatabase.IsValidFolder(Root)) AssetDatabase.DeleteAsset(Root);
            Directory.CreateDirectory(Game);
            File.WriteAllText(Game + "/JourneyGame.asmdef", "{\n    \"name\": \"JourneyGame\",\n    \"references\": []\n}\n");
            File.WriteAllText(Game + "/JourneyGameMarker.cs", "static class JourneyGameMarker { }\n");
            yield return new RecompileScripts(false);

            // 1. Create > PurrNative > Native Library inside it, and the user's code calling it.
            NativeLibraryTemplate.CreateInProject(LibDir);
            StringAssert.Contains("PurrNative.JourneyPhysics", File.ReadAllText(Game + "/JourneyGame.asmdef"),
                "the user's asmdef should have been given a reference to the new library");
            File.WriteAllText(Game + "/JourneyGameCode.cs",
                "public static class JourneyGameCode { public static int Run() => JourneyPhysics.Add(2, 3); }\n");
            yield return new RecompileScripts(false); // fails the test on compile errors

            // 2. It builds and loads on its own.
            yield return WaitFor(() => HotReload.IsLoaded(Name), 180);
            Assert.IsTrue(HotReload.IsLoaded(Name), "the new library was never built and loaded");
            Assert.AreEqual(5, GameRun());

            // 3. Edit the body and save: swapped in, no domain reload.
            int gen = HotReload.Generation(Name);
            Replace(Cpp, "return a + b;", "return a * b + 100;");
            yield return WaitFor(() => GameRun() == 106, 60);
            Assert.AreEqual(106, GameRun(), "edit was not hot reloaded");
            Assert.Greater(HotReload.Generation(Name), gen);

            // 4. Add a function: bindings are regenerated, C# recompiles, it's callable.
            File.AppendAllText(Header, "PN_API float journey_physics_scale(float v, float s);\n");
            File.AppendAllText(Cpp, "\nfloat journey_physics_scale(float v, float s)\n{\n    return v * s;\n}\n");
            yield return WaitFor(() => File.ReadAllText(Bindings).Contains("public static float Scale(float v, float s)"), 60);
            StringAssert.Contains("public static float Scale(float v, float s)", File.ReadAllText(Bindings), "bindings not regenerated");
            yield return new RecompileScripts(false);
            yield return WaitFor(() => HotReload.IsLoaded(Name), 60);
            Assert.AreEqual(6f, (float)Call("JourneyPhysics", "Scale", 2f, 3f));
            Assert.AreEqual(106, GameRun(), "native code changed by a C# recompile");

            // 5. A typo: a clickable error in the console, and the last good version keeps running.
            Logs.Clear();
            Application.logMessageReceived += Capture;
            LogAssert.ignoreFailingMessages = true;
            try
            {
                Replace(Cpp, "return a * b + 100;", "return a * b + 100 +;");
                yield return WaitFor(() => Logs.Any(l => l.Contains("keeping the previously loaded version")), 60);
                Assert.IsTrue(Logs.Any(l => l.StartsWith("Error") && l.Contains("journey_physics.cpp(") && l.Contains("error:")),
                    "no file(line,col) compiler error in the console:\n" + string.Join("\n", Logs));
                Assert.AreEqual(106, GameRun(), "a failed build must keep the old code");

                Replace(Cpp, "return a * b + 100 +;", "return a - b;");
                yield return WaitFor(() => GameRun() == -1, 60);
                Assert.AreEqual(-1, GameRun(), "fixing the typo did not reload");
            }
            finally
            {
                Application.logMessageReceived -= Capture;
                LogAssert.ignoreFailingMessages = false;
            }

            // 6. Play mode: the domain reload doesn't reload native code, and saving still hot reloads.
            SessionState.SetInt("PurrNative.Journey.Gen", HotReload.Generation(Name));
            yield return new EnterPlayMode();
            Assert.IsTrue(Application.isPlaying);
            Assert.AreEqual(SessionState.GetInt("PurrNative.Journey.Gen", -1), HotReload.Generation(Name),
                "entering play mode reloaded the native library");
            Assert.AreEqual(-1, GameRun());

            Replace(Cpp, "return a - b;", "return a + b;");
            yield return WaitFor(() => GameRun() == 5, 60);
            Assert.AreEqual(5, GameRun(), "no hot reload in play mode");
            yield return new ExitPlayMode();
            Assert.AreEqual(5, GameRun());
        }

        [UnityTearDown]
        public IEnumerator CleanUp()
        {
            if (Application.isPlaying) yield return new ExitPlayMode();
            HotReload.Unload(Name);
            if (AssetDatabase.IsValidFolder(Root))
            {
                AssetDatabase.DeleteAsset(Root);
                yield return new RecompileScripts(false);
            }
        }
    }
}
