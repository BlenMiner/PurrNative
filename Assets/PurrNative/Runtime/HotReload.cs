using System;

namespace PurrNative
{
    /// <summary>
    /// Editor-side registry that generated bindings plug into. Each native library is loaded from a
    /// private copy ("shadow") so the build output never gets locked, and can be swapped while the
    /// editor runs: new copy loaded, every binder re-pointed, old copy freed.
    ///
    /// The loaded handle survives C# domain reloads (kept in SessionState), so recompiling scripts
    /// does not reset native state. In players this class is an empty shell.
    /// </summary>
    public static class HotReload
    {
        public delegate IntPtr SymbolResolver(string symbol);

        /// <summary>Called by generated code when a binding is used before its library was loaded.</summary>
        public static void ThrowNotLoaded(string library, string symbol)
        {
            throw new InvalidOperationException(
                $"[PurrNative] '{symbol}' is not available: native library '{library}' is not loaded in the editor " +
                "(build failed, no Zig toolchain and no prebuilt binary, or the symbol was removed). See Tools > PurrNative.");
        }

#if UNITY_EDITOR
        sealed class Library
        {
            public string name;
            public IntPtr handle;
            public string source;   // path we copied from (dev build or prebuilt)
            public string shadow;   // the copy actually loaded
            public int generation;
            public readonly System.Collections.Generic.List<Action<SymbolResolver>> binders = new();
        }

        static readonly System.Collections.Generic.Dictionary<string, Library> Libraries = new();

        /// <summary>Fired on the main thread after a library is (re)loaded. Argument: library name.</summary>
        public static event Action<string> Reloaded;

        /// <summary>Where shadow copies go. Set by the editor tooling; defaults to Library/PurrNative/loaded.</summary>
        public static string ShadowDirectory = System.IO.Path.GetFullPath("Library/PurrNative/loaded");

        public static void Register(string library, Action<SymbolResolver> binder)
        {
            var lib = Get(library);
            lib.binders.Add(binder);
            binder(Resolver(lib));
        }

        public static bool IsLoaded(string library) => Get(library).handle != IntPtr.Zero;
        public static string LoadedFrom(string library) => Get(library).source;
        public static int Generation(string library) => Get(library).generation;

        /// <summary>Loads (or swaps to) a fresh copy of <paramref name="sourcePath"/>. Main thread only.</summary>
        public static bool Load(string library, string sourcePath, out string error)
        {
            var lib = Get(library);
            error = null;

            System.IO.Directory.CreateDirectory(ShadowDirectory);
            int generation = lib.generation + 1;
            string shadow = System.IO.Path.Combine(ShadowDirectory,
                $"{library}_{DateTime.Now.Ticks:x}_{generation}{System.IO.Path.GetExtension(sourcePath)}");

            try
            {
                System.IO.File.Copy(sourcePath, shadow, true);
            }
            catch (Exception e)
            {
                error = $"could not copy {sourcePath}: {e.Message}";
                return false;
            }

            var handle = NativeLoader.Load(shadow, out var loadError);
            if (handle == IntPtr.Zero)
            {
                error = $"could not load {sourcePath}: {loadError}";
                TryDelete(shadow);
                return false;
            }

            var old = (lib.handle, lib.shadow);
            lib.handle = handle;
            lib.source = sourcePath;
            lib.shadow = shadow;
            lib.generation = generation;
            Rebind(lib);
            Persist(lib);

            if (old.handle != IntPtr.Zero)
            {
                NativeLoader.Free(old.handle);
                TryDelete(old.shadow);
            }

            Reloaded?.Invoke(library);
            return true;
        }

        public static void Unload(string library)
        {
            var lib = Get(library);
            if (lib.handle == IntPtr.Zero) return;
            var old = (lib.handle, lib.shadow);
            lib.handle = IntPtr.Zero;
            lib.source = lib.shadow = null;
            Rebind(lib);
            Persist(lib);
            NativeLoader.Free(old.handle);
            TryDelete(old.shadow);
        }

        /// <summary>Deletes leftover shadow copies that no library currently holds.</summary>
        public static void CleanShadowDirectory()
        {
            if (!System.IO.Directory.Exists(ShadowDirectory)) return;
            foreach (var file in System.IO.Directory.GetFiles(ShadowDirectory))
            {
                bool inUse = false;
                foreach (var lib in Libraries.Values)
                    if (string.Equals(lib.shadow, file, StringComparison.OrdinalIgnoreCase)) inUse = true;
                if (!inUse) TryDelete(file); // files still mapped by the OS just fail to delete
            }
        }

        static Library Get(string library)
        {
            if (Libraries.TryGetValue(library, out var lib)) return lib;
            lib = new Library { name = library };
            Libraries[library] = lib;
            Restore(lib);
            return lib;
        }

        static SymbolResolver Resolver(Library lib)
        {
            var handle = lib.handle;
            return symbol => NativeLoader.GetSymbol(handle, symbol);
        }

        static void Rebind(Library lib)
        {
            var resolver = Resolver(lib);
            foreach (var binder in lib.binders)
            {
                try { binder(resolver); }
                catch (Exception e) { UnityEngine.Debug.LogException(e); }
            }
        }

        // --- surviving domain reloads -------------------------------------------------------------

        static string Key(Library lib) => "PurrNative.HotReload." + lib.name;

        static void Persist(Library lib)
        {
            string value = lib.handle == IntPtr.Zero
                ? ""
                : string.Join("|", lib.handle.ToInt64().ToString(), lib.generation.ToString(), lib.source, lib.shadow);
            UnityEditor.SessionState.SetString(Key(lib), value);
        }

        static void Restore(Library lib)
        {
            var parts = UnityEditor.SessionState.GetString(Key(lib), "").Split('|');
            if (parts.Length != 4 || !long.TryParse(parts[0], out long raw) || !int.TryParse(parts[1], out int gen))
                return;
            if (!System.IO.File.Exists(parts[3]))
                return;
            lib.handle = new IntPtr(raw);
            lib.generation = gen;
            lib.source = parts[2];
            lib.shadow = parts[3];
        }

        static void TryDelete(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            try { System.IO.File.Delete(path); } catch { /* still mapped; cleaned up next session */ }
            try { System.IO.File.Delete(System.IO.Path.ChangeExtension(path, ".pdb")); } catch { }
        }
#endif
    }
}
