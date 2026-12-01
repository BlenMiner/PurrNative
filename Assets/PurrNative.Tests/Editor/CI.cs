using System;
using System.IO;
using System.Linq;
using PurrNative.Editor;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace PurrNative.Tests.Editor
{
    /// <summary>Batch-mode entry points: -executeMethod PurrNative.Tests.Editor.CI.&lt;Method&gt;</summary>
    public static class CI
    {
        /// <summary>Runs what Assets > Create > PurrNative > Native Library does, into Assets/PurrNative.Tests/PurrHello.</summary>
        public static void CreateSample()
        {
            int code = 0;
            try
            {
                NativeLibraryTemplate.CreateInProject("Assets/PurrNative.Tests/PurrHello");
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                code = 1;
            }
            EditorApplication.Exit(code);
        }

        /// <summary>Zig (downloaded if missing) + dev build + bindings + release binaries for every library.</summary>
        public static void Prepare()
        {
            int code = 0;
            try
            {
                if (!ZigInstaller.EnsureInstalled()) throw new Exception("Zig could not be installed");
                NativeLibrary.InvalidateCache();
                foreach (var lib in NativeLibrary.All.Where(l => l.IsEditable))
                {
                    if (!HotReloadController.BuildAndReloadNow(lib)) code = 1;
                    if (BindingGenerator.WriteIfChanged(lib, out var error)) Debug.Log($"[CI] wrote {lib.BindingsPath}");
                    if (error != null)
                    {
                        Debug.LogError(error);
                        code = 1;
                    }
                    if (!ReleaseBuilder.Build(lib)) code = 1;
                }
                AssetDatabase.Refresh();
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                code = 1;
            }
            EditorApplication.Exit(code);
        }

        public static void BuildWindowsMono() => BuildWindows(ScriptingImplementation.Mono2x, "mono");
        public static void BuildWindowsIl2cpp() => BuildWindows(ScriptingImplementation.IL2CPP, "il2cpp");

        static void BuildWindows(ScriptingImplementation backend, string folder)
        {
            var named = NamedBuildTarget.Standalone;
            var previous = PlayerSettings.GetScriptingBackend(named);
            PlayerSettings.SetScriptingBackend(named, backend);
            int code = 1;
            try
            {
                var options = new BuildPlayerOptions
                {
                    scenes = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path)
                        .DefaultIfEmpty("Assets/Scenes/SampleScene.unity").ToArray(),
                    locationPathName = Path.GetFullPath($"Builds/{folder}/PurrNative.exe"),
                    target = BuildTarget.StandaloneWindows64,
                    options = BuildOptions.None,
                };
                var report = BuildPipeline.BuildPlayer(options);
                Debug.Log($"[CI] {folder} build: {report.summary.result}, {report.summary.totalErrors} errors");
                if (report.summary.result == BuildResult.Succeeded) code = 0;
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
            finally
            {
                PlayerSettings.SetScriptingBackend(named, previous);
            }
            EditorApplication.Exit(code);
        }
    }
}
