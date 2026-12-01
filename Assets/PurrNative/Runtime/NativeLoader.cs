#if UNITY_EDITOR
using System;
using System.Runtime.InteropServices;

namespace PurrNative
{
    /// <summary>
    /// Thin LoadLibrary/dlopen wrapper. Editor only: players bind through DllImport instead,
    /// so nothing here ships.
    /// </summary>
    public static class NativeLoader
    {
        static bool IsWindows => Environment.OSVersion.Platform == PlatformID.Win32NT;
        static bool IsMac => UnityEngine.Application.platform == UnityEngine.RuntimePlatform.OSXEditor;

        public static IntPtr Load(string path, out string error)
        {
            error = null;
            IntPtr handle;
            if (IsWindows)
            {
                handle = Win.LoadLibraryW(path);
                if (handle == IntPtr.Zero)
                    error = $"LoadLibrary failed (win32 error {Marshal.GetLastWin32Error()})";
                return handle;
            }

            handle = IsMac ? Mac.dlopen(path, RTLD_NOW | RTLD_LOCAL) : Linux.dlopen(path, RTLD_NOW | RTLD_LOCAL);
            if (handle == IntPtr.Zero)
                error = Marshal.PtrToStringAnsi(IsMac ? Mac.dlerror() : Linux.dlerror());
            return handle;
        }

        public static IntPtr GetSymbol(IntPtr handle, string name)
        {
            if (handle == IntPtr.Zero) return IntPtr.Zero;
            if (IsWindows) return Win.GetProcAddress(handle, name);
            return IsMac ? Mac.dlsym(handle, name) : Linux.dlsym(handle, name);
        }

        public static void Free(IntPtr handle)
        {
            if (handle == IntPtr.Zero) return;
            if (IsWindows) Win.FreeLibrary(handle);
            else if (IsMac) Mac.dlclose(handle);
            else Linux.dlclose(handle);
        }

        const int RTLD_NOW = 2;
        const int RTLD_LOCAL = 0;

        static class Win
        {
            [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern IntPtr LoadLibraryW(string path);

            [DllImport("kernel32", CharSet = CharSet.Ansi, ExactSpelling = true)]
            public static extern IntPtr GetProcAddress(IntPtr module, string name);

            [DllImport("kernel32", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool FreeLibrary(IntPtr module);
        }

        static class Mac
        {
            const string Lib = "/usr/lib/libSystem.dylib";
            [DllImport(Lib)] public static extern IntPtr dlopen(string path, int mode);
            [DllImport(Lib)] public static extern IntPtr dlsym(IntPtr handle, string name);
            [DllImport(Lib)] public static extern int dlclose(IntPtr handle);
            [DllImport(Lib)] public static extern IntPtr dlerror();
        }

        static class Linux
        {
            const string Lib = "libdl.so.2";
            [DllImport(Lib)] public static extern IntPtr dlopen(string path, int mode);
            [DllImport(Lib)] public static extern IntPtr dlsym(IntPtr handle, string name);
            [DllImport(Lib)] public static extern int dlclose(IntPtr handle);
            [DllImport(Lib)] public static extern IntPtr dlerror();
        }
    }
}
#endif
