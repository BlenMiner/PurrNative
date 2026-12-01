using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace PurrNative.Editor
{
    /// <summary>
    /// Generates C# bindings from C headers. Deliberately a small, predictable parser rather than a
    /// full C front end: it understands
    ///   PN_API &lt;type&gt; name(&lt;type&gt; arg, ...);
    ///   PN_STRUCT [typedef] struct name { &lt;type&gt; a, b; &lt;type&gt; c[4]; } [name];
    /// with fixed-width integers, float/double, bool, size_t, POD structs and pointers to them.
    /// Anything else is reported as an error with the header line, instead of guessing.
    ///
    /// The output picks the call path per context:
    ///   editor      → function pointers resolved from the hot-reloaded library
    ///   IL2CPP      → DllImport("__Internal"), sources compiled into GameAssembly
    ///   Mono player → DllImport(&lt;name&gt;), the prebuilt binary in pluginsPath
    /// </summary>
    public static class BindingGenerator
    {
        public sealed class GeneratorException : Exception
        {
            public GeneratorException(string message) : base(message) { }
        }

        sealed class CType
        {
            public string CSharp;      // type used in the public wrapper
            public string Abi;         // type used at the native boundary
            public bool IsBool;        // by-value bool: byte at the boundary
        }

        sealed class Param
        {
            public string Name;
            public CType Type;
        }

        sealed class Function
        {
            public string Symbol, CSharpName;
            public CType Return;
            public List<Param> Params = new();
        }

        sealed class Field
        {
            public string Name;
            public string CSharpType;
            public int ArrayLength; // 0 = not an array
        }

        sealed class Struct
        {
            public string CName, CSharpName;
            public List<Field> Fields = new();
            public bool HasFixedBuffer => Fields.Any(f => f.ArrayLength > 0);
        }

        static readonly Dictionary<string, string> Primitives = new()
        {
            ["void"] = "void",
            ["bool"] = "bool", ["_Bool"] = "bool",
            ["char"] = "byte", ["signed char"] = "sbyte", ["unsigned char"] = "byte",
            ["int8_t"] = "sbyte", ["uint8_t"] = "byte",
            ["short"] = "short", ["int16_t"] = "short", ["unsigned short"] = "ushort", ["uint16_t"] = "ushort",
            ["int"] = "int", ["signed"] = "int", ["signed int"] = "int", ["int32_t"] = "int",
            ["unsigned"] = "uint", ["unsigned int"] = "uint", ["uint32_t"] = "uint",
            ["long long"] = "long", ["int64_t"] = "long", ["unsigned long long"] = "ulong", ["uint64_t"] = "ulong",
            ["float"] = "float", ["double"] = "double",
            ["size_t"] = "nuint", ["uintptr_t"] = "nuint", ["intptr_t"] = "nint", ["ptrdiff_t"] = "nint",
        };

        static readonly HashSet<string> Keywords = new()
        {
            "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class", "const",
            "continue", "decimal", "default", "delegate", "do", "double", "else", "enum", "event", "explicit", "extern",
            "false", "finally", "fixed", "float", "for", "foreach", "goto", "if", "implicit", "in", "int", "interface",
            "internal", "is", "lock", "long", "namespace", "new", "null", "object", "operator", "out", "override",
            "params", "private", "protected", "public", "readonly", "ref", "return", "sbyte", "sealed", "short",
            "sizeof", "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true", "try", "typeof",
            "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "virtual", "void", "volatile", "while",
        };

        /// <summary>Generates the bindings for <paramref name="lib"/>. Throws GeneratorException on unsupported input.</summary>
        public static string Generate(NativeLibrary lib)
        {
            var m = lib.Manifest;
            var headers = lib.HeadersForBindings
                .Select(path => (path, text: File.Exists(path) ? File.ReadAllText(path) : throw new GeneratorException($"header not found: {path}")))
                .ToList();
            return Generate(m, headers);
        }

        /// <summary>Pure function over header text; used directly by the tests.</summary>
        public static string Generate(NativeLibraryManifest m, IReadOnlyList<(string path, string text)> headers)
        {
            if (string.IsNullOrEmpty(m.className)) throw new GeneratorException("purrnative.json: \"className\" is required for bindings");

            var structs = new List<Struct>();
            var functions = new List<Function>();
            var cleaned = headers.Select(h => (h.path, text: StripComments(h.text))).ToList();

            // Structs first, so functions can refer to them.
            foreach (var (path, text) in cleaned)
                ParseStructs(m, path, text, structs);
            foreach (var (path, text) in cleaned)
                functions.AddRange(ParseFunctions(m, path, text, structs));

            var dupe = functions.GroupBy(f => f.CSharpName).FirstOrDefault(g => g.Count() > 1);
            if (dupe != null) throw new GeneratorException($"two functions map to the C# name '{dupe.Key}'");

            return Emit(m, headers.Select(h => Path.GetFileName(h.path)), structs, functions);
        }

        // --- parsing --------------------------------------------------------------------------------

        static string StripComments(string text)
        {
            // Keep newlines so line numbers in errors stay right.
            text = Regex.Replace(text, @"/\*.*?\*/", c => new string(c.Value.Where(ch => ch == '\n').ToArray()), RegexOptions.Singleline);
            text = Regex.Replace(text, @"//[^\n]*", "");
            return Regex.Replace(text, @"^[ \t]*#[^\n]*", "", RegexOptions.Multiline); // #define PN_API ... etc.
        }

        static int LineOf(string text, int index) => text.Take(index).Count(c => c == '\n') + 1;

        /// <summary>Appends the header's structs to <paramref name="known"/> (in order, so later ones can use earlier ones).</summary>
        static void ParseStructs(NativeLibraryManifest m, string path, string text, List<Struct> known)
        {
            var macro = Regex.Escape(m.structMacro);
            var pattern = new Regex($@"\b{macro}\s+(?:typedef\s+)?struct\s+(?<name>\w+)\s*\{{(?<body>[^}}]*)\}}\s*(?<alias>\w+)?\s*;");
            foreach (Match match in pattern.Matches(text))
            {
                string where = $"{Path.GetFileName(path)}:{LineOf(text, match.Index)}";
                var s = new Struct { CName = match.Groups["name"].Value };
                s.CSharpName = PascalCase(s.CName, m.stripPrefix);

                foreach (var raw in match.Groups["body"].Value.Split(';'))
                {
                    var decl = Regex.Replace(raw, @"\s+", " ").Trim();
                    if (decl.Length == 0) continue;

                    var parts = decl.Split(',');
                    var first = Regex.Match(parts[0].Trim(), @"^(?<type>.+?)\s*(?<ptr>\**)\s*(?<name>\w+)\s*(?:\[\s*(?<len>\d+)\s*\])?$");
                    if (!first.Success) throw new GeneratorException($"{where}: cannot parse field '{decl}' in struct {s.CName}");
                    string baseType = first.Groups["type"].Value;

                    for (int i = 0; i < parts.Length; i++)
                    {
                        var d = i == 0 ? first : Regex.Match(parts[i].Trim(), @"^(?<ptr>\**)\s*(?<name>\w+)\s*(?:\[\s*(?<len>\d+)\s*\])?$");
                        if (!d.Success) throw new GeneratorException($"{where}: cannot parse field '{parts[i].Trim()}' in struct {s.CName}");

                        var type = MapType(baseType + d.Groups["ptr"].Value, known.Concat(new[] { s }), where);
                        if (type.CSharp == "void") throw new GeneratorException($"{where}: field '{d.Groups["name"].Value}' cannot be void");
                        int len = d.Groups["len"].Success ? int.Parse(d.Groups["len"].Value) : 0;
                        if (len > 0 && !IsFixedBufferType(type.CSharp))
                            throw new GeneratorException($"{where}: arrays of '{type.CSharp}' are not supported (C# fixed buffers need a primitive element type)");

                        s.Fields.Add(new Field { Name = Identifier(d.Groups["name"].Value), CSharpType = type.CSharp, ArrayLength = len });
                    }
                }

                known.Add(s);
            }
        }

        static IEnumerable<Function> ParseFunctions(NativeLibraryManifest m, string path, string text, List<Struct> structs)
        {
            var macro = Regex.Escape(m.exportMacro);
            var pattern = new Regex($@"\b{macro}\s+(?<ret>[\w\s\*]+?)\s*\b(?<name>\w+)\s*\((?<params>[^)]*)\)\s*;");
            foreach (Match match in pattern.Matches(text))
            {
                string where = $"{Path.GetFileName(path)}:{LineOf(text, match.Index)}";
                var f = new Function
                {
                    Symbol = match.Groups["name"].Value,
                    Return = MapType(match.Groups["ret"].Value, structs, where),
                };
                f.CSharpName = PascalCase(f.Symbol, m.stripPrefix);

                var paramText = Regex.Replace(match.Groups["params"].Value, @"\s+", " ").Trim();
                if (paramText.Length > 0 && paramText != "void")
                {
                    int index = 0;
                    foreach (var raw in paramText.Split(','))
                    {
                        var p = raw.Trim();
                        if (p == "...") throw new GeneratorException($"{where}: variadic functions are not supported ({f.Symbol})");

                        // "<type> <name>" when the leading part is a valid type on its own; otherwise unnamed.
                        var named = Regex.Match(p, @"^(?<type>.*[\w\*])\s*\b(?<name>\w+)$");
                        CType type = null;
                        string name = null;
                        if (named.Success && TryMapType(named.Groups["type"].Value, structs, out type))
                            name = named.Groups["name"].Value;
                        else
                            type = MapType(p, structs, where);

                        if (type.CSharp == "void") throw new GeneratorException($"{where}: parameter of type void in {f.Symbol}");
                        f.Params.Add(new Param { Name = Identifier(name ?? $"arg{index}"), Type = type });
                        index++;
                    }
                }

                yield return f;
            }
        }

        static CType MapType(string ctype, IEnumerable<Struct> structs, string where)
        {
            if (TryMapType(ctype, structs, out var type)) return type;
            var hint = Regex.IsMatch(ctype, @"\blong\b") && !ctype.Contains("long long")
                ? " ('long' is 32-bit on Windows and 64-bit elsewhere; use int32_t/int64_t)"
                : " (use fixed-width integers, float/double, bool, size_t, PN_STRUCT structs, or pointers to them)";
            throw new GeneratorException($"{where}: unsupported type '{ctype.Trim()}'{hint}");
        }

        static bool TryMapType(string ctype, IEnumerable<Struct> structs, out CType result)
        {
            result = null;
            int pointers = ctype.Count(c => c == '*');
            var words = Regex.Matches(ctype.Replace("*", " "), @"\w+").Cast<Match>().Select(w => w.Value)
                .Where(w => w != "const" && w != "volatile" && w != "struct" && w != "restrict" && w != "__restrict")
                .ToList();
            if (words.Count == 0) return false;
            var baseName = string.Join(" ", words);

            string cs;
            if (Primitives.TryGetValue(baseName, out var prim)) cs = prim;
            else
            {
                var s = structs.FirstOrDefault(x => x.CName == baseName);
                if (s == null) return false;
                cs = s.CSharpName;
            }

            if (pointers > 0)
            {
                result = new CType { CSharp = cs + new string('*', pointers), Abi = cs + new string('*', pointers) };
                return true;
            }

            result = cs == "bool"
                ? new CType { CSharp = "bool", Abi = "byte", IsBool = true }
                : new CType { CSharp = cs, Abi = cs };
            return true;
        }

        static bool IsFixedBufferType(string cs) =>
            cs is "bool" or "byte" or "sbyte" or "short" or "ushort" or "int" or "uint" or "long" or "ulong" or "float" or "double";

        static string PascalCase(string cName, string stripPrefix)
        {
            var name = !string.IsNullOrEmpty(stripPrefix) && cName.StartsWith(stripPrefix, StringComparison.Ordinal) && cName.Length > stripPrefix.Length
                ? cName.Substring(stripPrefix.Length)
                : cName;
            var result = string.Concat(name.Split('_').Where(p => p.Length > 0).Select(p => char.ToUpperInvariant(p[0]) + p.Substring(1)));
            return char.IsDigit(result[0]) ? "_" + result : result;
        }

        static string Identifier(string name) => Keywords.Contains(name) ? "@" + name : name;

        // --- emitting -------------------------------------------------------------------------------

        static string Emit(NativeLibraryManifest m, IEnumerable<string> headerNames, List<Struct> structs, List<Function> functions)
        {
            var sb = new StringBuilder();
            void Line(int indent, string s = "") => sb.Append(new string(' ', indent * 4)).Append(s).Append('\n');

            Line(0, "// <auto-generated>");
            Line(0, $"// Generated by PurrNative from {string.Join(", ", headerNames)}. Do not edit: change the header instead.");
            Line(0, "// </auto-generated>");
            Line(0, "#pragma warning disable");
            Line(0, "using System.Runtime.CompilerServices;");
            Line(0, "using System.Runtime.InteropServices;");
            Line(0);

            int ns = 0;
            if (!string.IsNullOrEmpty(m.@namespace))
            {
                Line(0, $"namespace {m.@namespace}");
                Line(0, "{");
                ns = 1;
            }

            foreach (var s in structs)
            {
                Line(ns, "[StructLayout(LayoutKind.Sequential)]");
                Line(ns, $"public {(s.HasFixedBuffer ? "unsafe " : "")}partial struct {s.CSharpName}");
                Line(ns, "{");
                foreach (var f in s.Fields)
                {
                    if (f.ArrayLength > 0) Line(ns + 1, $"public fixed {f.CSharpType} {f.Name}[{f.ArrayLength}];");
                    else if (f.CSharpType == "bool") Line(ns + 1, $"[MarshalAs(UnmanagedType.U1)] public bool {f.Name};");
                    else Line(ns + 1, $"public {f.CSharpType} {f.Name};");
                }
                Line(ns, "}");
                Line(ns);
            }

            Line(ns, $"public static unsafe partial class {m.className}");
            Line(ns, "{");
            Line(ns + 1, $"public const string LibraryName = \"{m.name}\";");
            Line(ns);

            // Editor: function pointers, re-pointed on every hot reload.
            Line(0, "#if UNITY_EDITOR");
            foreach (var f in functions)
                Line(ns + 1, $"static {FnPtrType(f)} __{f.Symbol};");
            Line(ns);
            Line(ns + 1, "[UnityEditor.InitializeOnLoadMethod]");
            Line(ns + 1, "static void __PurrNativeRegister() => global::PurrNative.HotReload.Register(LibraryName, __PurrNativeBind);");
            Line(ns);
            Line(ns + 1, "static void __PurrNativeBind(global::PurrNative.HotReload.SymbolResolver resolve)");
            Line(ns + 1, "{");
            foreach (var f in functions)
                Line(ns + 2, $"__{f.Symbol} = ({FnPtrType(f)})resolve(\"{f.Symbol}\");");
            Line(ns + 1, "}");

            // Players: static extern declarations; IL2CPP links the sources in, Mono loads the prebuilt binary.
            Line(0, "#else");
            Line(0, "#if ENABLE_IL2CPP");
            Line(ns + 1, "const string __Lib = \"__Internal\";");
            Line(0, "#else");
            Line(ns + 1, "const string __Lib = LibraryName;");
            Line(0, "#endif");
            foreach (var f in functions)
            {
                var ps = string.Join(", ", f.Params.Select(p => $"{p.Type.Abi} {p.Name}"));
                Line(ns + 1, $"[DllImport(__Lib, EntryPoint = \"{f.Symbol}\", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]");
                Line(ns + 1, $"static extern {f.Return.Abi} __{f.Symbol}({ps});");
            }
            Line(0, "#endif");

            // Public wrappers, identical in every context.
            foreach (var f in functions)
            {
                Line(ns);
                var ps = string.Join(", ", f.Params.Select(p => $"{p.Type.CSharp} {p.Name}"));
                var args = string.Join(", ", f.Params.Select(p => p.Type.IsBool ? $"(byte)({p.Name} ? 1 : 0)" : p.Name));
                var call = $"__{f.Symbol}({args})";

                Line(ns + 1, "[MethodImpl(MethodImplOptions.AggressiveInlining)]");
                Line(ns + 1, $"public static {f.Return.CSharp} {f.CSharpName}({ps})");
                Line(ns + 1, "{");
                Line(0, "#if UNITY_EDITOR");
                Line(ns + 2, $"if (__{f.Symbol} == null) global::PurrNative.HotReload.ThrowNotLoaded(LibraryName, \"{f.Symbol}\");");
                Line(0, "#endif");
                if (f.Return.CSharp == "void") Line(ns + 2, call + ";");
                else if (f.Return.IsBool) Line(ns + 2, $"return {call} != 0;");
                else Line(ns + 2, $"return {call};");
                Line(ns + 1, "}");
            }

            Line(ns, "}");
            if (ns > 0) Line(0, "}");
            return sb.ToString();
        }

        static string FnPtrType(Function f) =>
            $"delegate* unmanaged[Cdecl]<{string.Join(", ", f.Params.Select(p => p.Type.Abi).Append(f.Return.Abi))}>";

        /// <summary>Writes the bindings file only when its content changed (no needless recompiles).</summary>
        public static bool WriteIfChanged(NativeLibrary lib, out string error)
        {
            error = null;
            if (string.IsNullOrEmpty(lib.Manifest.bindingsPath)) return false;
            string code;
            try
            {
                code = Generate(lib);
            }
            catch (GeneratorException e)
            {
                error = e.Message;
                return false;
            }

            var path = lib.BindingsPath;
            if (File.Exists(path) && File.ReadAllText(path) == code) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, code);
            WarnIfAssemblyCannotCompile(path);
            return true;
        }

        /// <summary>The bindings use function pointers, so their assembly needs "Allow unsafe code".</summary>
        static void WarnIfAssemblyCannotCompile(string bindingsPath)
        {
            var project = Path.GetFullPath(".") + Path.DirectorySeparatorChar;
            if (!bindingsPath.StartsWith(project, StringComparison.OrdinalIgnoreCase)) return;
            var assetPath = bindingsPath.Substring(project.Length).Replace('\\', '/');

            var asmdef = UnityEditor.Compilation.CompilationPipeline.GetAssemblyDefinitionFilePathFromScriptPath(assetPath);
            bool unsafeOk = asmdef == null
                ? UnityEditor.PlayerSettings.allowUnsafeCode
                : Regex.IsMatch(File.ReadAllText(asmdef), "\"allowUnsafeCode\"\\s*:\\s*true");
            if (unsafeOk) return;

            UnityEngine.Debug.LogWarning($"[PurrNative] {assetPath} needs unsafe code, but " +
                (asmdef == null
                    ? "it is in Assembly-CSharp and Player Settings > Allow 'unsafe' Code is off. Turn that on, or put the library in its own folder with an .asmdef (Create > PurrNative > Native Library does this)."
                    : $"{asmdef} doesn't allow it. Tick 'Allow unsafe Code' on that assembly definition."));
        }
    }
}
