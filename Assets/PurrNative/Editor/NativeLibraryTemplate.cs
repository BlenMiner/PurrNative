using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.ProjectWindowCallback;
using UnityEngine;

namespace PurrNative.Editor
{
    /// <summary>
    /// Assets > Create > PurrNative > Native Library: a folder that works immediately.
    ///   purrnative.json         marks the folder as a library (all fields optional)
    ///   &lt;name&gt;.h / &lt;name&gt;.cpp   an example function (the header includes the package's purrnative.h)
    ///   PurrNative.&lt;Class&gt;.asmdef  unsafe code on, so the generated bindings compile
    ///   &lt;Class&gt;.g.cs            the generated bindings
    /// </summary>
    public static class NativeLibraryTemplate
    {
        [MenuItem("Assets/Create/PurrNative/Native Library (C++)", priority = 81)]
        static void CreateFromMenu()
        {
            var icon = EditorGUIUtility.IconContent("Folder Icon").image as Texture2D;
            // Not "NativeLibrary": that would become a global class shadowing other NativeLibrary types.
            ProjectWindowUtil.StartNameEditingIfProjectWindowExists(0, ScriptableObject.CreateInstance<CreateAction>(),
                SelectedFolder() + "/MyNativeLib", icon, null);
        }

        /// <summary>The folder selected in the Project window (or the folder of the selected asset); "Assets" if none.</summary>
        static string SelectedFolder()
        {
            foreach (var obj in Selection.GetFiltered<UnityEngine.Object>(SelectionMode.Assets))
            {
                var path = AssetDatabase.GetAssetPath(obj);
                if (string.IsNullOrEmpty(path)) continue;
                if (AssetDatabase.IsValidFolder(path)) return path;
                var dir = Path.GetDirectoryName(path)!.Replace('\\', '/');
                if (AssetDatabase.IsValidFolder(dir)) return dir;
            }
            return "Assets";
        }

        sealed class CreateAction : EndNameEditAction
        {
#pragma warning disable CS0618, CS0672 // the int overload is the one every 2022.3+/6000.x editor calls
            public override void Action(int instanceId, string pathName, string resourceFile) => CreateInProject(pathName);
#pragma warning restore CS0618, CS0672
        }

        /// <summary>
        /// Generated classes live in the global namespace, so a name like Physics or Math would shadow
        /// UnityEngine.Physics / System.Math in every script. Such names get a "Native" suffix.
        /// </summary>
        public static bool IsTypeNameTaken(string name) =>
            AppDomain.CurrentDomain.GetAssemblies().Any(a =>
            {
                if (a.IsDynamic) return false;
                try
                {
                    return a.GetExportedTypes().Any(t => t.Name == name && !t.IsNested);
                }
                catch (Exception)
                {
                    return false;
                }
            });

        /// <summary>Creates the library at an asset path (e.g. "Assets/Physics") and imports it.</summary>
        public static string CreateInProject(string assetPath)
        {
            assetPath = AssetDatabase.GenerateUniqueAssetPath(assetPath.TrimEnd('/'));

            // Created inside someone's assembly? Their code can only see the new class if it references it.
            var parent = Path.GetDirectoryName(assetPath)!.Replace('\\', '/');
            var owner = UnityEditor.Compilation.CompilationPipeline.GetAssemblyDefinitionFilePathFromScriptPath(parent + "/_.cs");

            var lib = Write(NativeLibrary.AssetPathToFullPath(assetPath), Path.GetFileName(assetPath));
            var assembly = "PurrNative." + lib.Manifest.className;
            if (owner != null && AddReference(NativeLibrary.AssetPathToFullPath(owner), assembly))
                Debug.Log($"[PurrNative] added a reference to {assembly} in {owner} so its code can call {lib.Manifest.className}.");
            AssetDatabase.Refresh();

            var cpp = $"{assetPath}/{lib.Name}.cpp";
            var asset = AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(cpp);
            if (asset != null) ProjectWindowUtil.ShowCreatedAsset(asset);
            Debug.Log($"[PurrNative] created {assetPath}. Call it from C# as {lib.Manifest.className}.Add(2, 3); " +
                      $"edit {lib.Name}.cpp and save to hot reload.");
            return assetPath;
        }

        static bool PathsEqual(string a, string b) =>
            string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

        /// <summary>Adds <paramref name="reference"/> to an .asmdef's "references" (text edit, keeps everything else). False if already there or read-only.</summary>
        public static bool AddReference(string asmdefPath, string reference)
        {
            try
            {
                var text = File.ReadAllText(asmdefPath);
                if (text.Contains($"\"{reference}\"")) return false;
                var m = System.Text.RegularExpressions.Regex.Match(text, "\"references\"\\s*:\\s*\\[");
                if (m.Success)
                {
                    int at = m.Index + m.Length;
                    bool empty = System.Text.RegularExpressions.Regex.IsMatch(text.Substring(at), @"^\s*\]");
                    text = text.Insert(at, empty ? $"\n        \"{reference}\"\n    " : $"\n        \"{reference}\",");
                }
                else
                {
                    text = text.Insert(text.IndexOf('{') + 1, $"\n    \"references\": [\"{reference}\"],");
                }
                File.WriteAllText(asmdefPath, text);
                return true;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                Debug.LogWarning($"[PurrNative] could not add {reference} to {asmdefPath}: {e.Message}");
                return false;
            }
        }

        /// <summary>Writes the template into <paramref name="directory"/> (plain file IO, no import). Returns the library.</summary>
        public static NativeLibrary Write(string directory, string folderName)
        {
            // The name becomes file names (IL2CPP puts every native file in one include folder, so
            // "math.h" would shadow <math.h>) and must be unique among libraries.
            string name = NativeLibrary.ToLibraryName(folderName);
            if (NativeLibrary.ShadowsStandardHeader(name + ".h")) name += "_lib";
            for (int i = 2; NativeLibrary.All.Any(l => l.Name == name && !PathsEqual(l.SourceDirectory, directory)); i++)
                name = NativeLibrary.ToLibraryName(folderName) + "_" + i;

            // The class lands in the global namespace; don't shadow UnityEngine.Physics, System.Math, ...
            string cls = NativeLibrary.ToClassName(name);
            if (IsTypeNameTaken(cls)) cls += "Native";
            Directory.CreateDirectory(directory);

            void New(string file, string text)
            {
                var path = Path.Combine(directory, file);
                if (File.Exists(path)) throw new IOException($"{path} already exists");
                File.WriteAllText(path, text.Replace("\r\n", "\n"));
            }

            New(NativeLibrary.ManifestFileName, cls == NativeLibrary.ToClassName(name)
                ? $"{{\n    \"name\": \"{name}\"\n}}\n"
                : $"{{\n    \"name\": \"{name}\",\n    \"className\": \"{cls}\"\n}}\n");

            New($"{name}.h", $@"#pragma once
#include ""purrnative.h""

// Every PN_API function is callable from C#: {name}_add -> {cls}.Add.
// Save the .cpp and the editor rebuilds and swaps it in (about a second), even in play mode.
PN_API int32_t {name}_add(int32_t a, int32_t b);
");

            New($"{name}.cpp", $@"#include ""{name}.h""

int32_t {name}_add(int32_t a, int32_t b)
{{
    return a + b;
}}
");

            New($"PurrNative.{cls}.asmdef", $@"{{
    ""name"": ""PurrNative.{cls}"",
    ""references"": [""PurrNative""],
    ""allowUnsafeCode"": true,
    ""autoReferenced"": true
}}
");

            var lib = NativeLibrary.FromManifest(Path.Combine(directory, NativeLibrary.ManifestFileName));
            File.WriteAllText(lib.BindingsPath, BindingGenerator.Generate(lib));
            return lib;
        }
    }
}
