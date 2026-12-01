using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace PurrNative.Editor
{
    /// <summary>
    /// Everything here is also automatic (builds on save, bindings after builds, release binaries
    /// before Mono builds, Zig on first use); the menu is for forcing it or looking at the state.
    /// </summary>
    static class PurrNativeMenu
    {
        const string Root = "Tools/PurrNative/";

        [MenuItem(Root + "Rebuild All", priority = 0)]
        static void RebuildAll()
        {
            if (!ZigToolchain.IsAvailable)
            {
                HotReloadController.OfferZigInstall(true);
                return;
            }
            NativeLibrary.InvalidateCache();
            foreach (var lib in NativeLibrary.All.Where(HotReloadController.CanBuild))
                HotReloadController.BuildAndReloadNow(lib);
            HotReloadController.Refresh();
        }

        [MenuItem(Root + "Build Release Binaries (for Mono builds)", priority = 1)]
        static void BuildRelease()
        {
            if (!ZigInstaller.EnsureInstalled()) return;
            foreach (var lib in NativeLibrary.All.Where(l => l.IsEditable))
                ReleaseBuilder.Build(lib);
        }

        [MenuItem(Root + "Install Zig", priority = 20)]
        static void InstallZig()
        {
            if (ZigToolchain.IsAvailable)
                Debug.Log($"[PurrNative] Zig {ZigToolchain.InstalledVersion} is installed at {ZigToolchain.Executable}");
            else
                HotReloadController.OfferZigInstall(true);
        }

        [MenuItem(Root + "Set Zig Path...", priority = 21)]
        static void SetZigPath()
        {
            var path = EditorUtility.OpenFilePanel("Zig executable (cancel to go back to the automatic one)", "",
                Application.platform == RuntimePlatform.WindowsEditor ? "exe" : "");
            ZigToolchain.OverridePath = path; // empty = automatic
            Debug.Log($"[PurrNative] Zig: {ZigToolchain.Executable ?? "not installed"}");
        }

        [MenuItem(Root + "Auto Hot Reload", priority = 22)]
        static void ToggleAuto()
        {
            HotReloadController.AutoHotReload = !HotReloadController.AutoHotReload;
            HotReloadController.Refresh();
        }

        [MenuItem(Root + "Auto Hot Reload", true)]
        static bool ToggleAutoValidate()
        {
            Menu.SetChecked(Root + "Auto Hot Reload", HotReloadController.AutoHotReload);
            return true;
        }

        [MenuItem(Root + "Status", priority = 40)]
        static void Status()
        {
            var sb = new StringBuilder("[PurrNative] status\n");
            sb.AppendLine($"Zig: {ZigToolchain.Executable ?? "not installed"} (version {ZigToolchain.InstalledVersion ?? "-"}, pinned {ZigToolchain.PinnedVersion})");
            foreach (var lib in NativeLibrary.All)
            {
                bool fresh = ReleaseBuilder.IsUpToDate(lib, out var reason);
                sb.AppendLine($"- {lib.Name} ({lib.Manifest.className}): {(HotReload.IsLoaded(lib.Name) ? $"loaded #{HotReload.Generation(lib.Name)} from {HotReload.LoadedFrom(lib.Name)}" : "NOT LOADED")}");
                sb.AppendLine($"    editable: {lib.IsEditable}, release binaries: {(fresh ? "up to date" : reason)}");
            }
            Debug.Log(sb.ToString());
        }
    }
}
