using UnityEngine;

namespace PurrNative.Tests
{
    /// <summary>
    /// Drop on any GameObject and enter play mode, then edit tn_version() in test_native.cpp and save:
    /// the number changes without leaving play mode.
    /// </summary>
    public class HotReloadSample : MonoBehaviour
    {
        void OnGUI()
        {
            GUI.Label(new Rect(10, 10, 600, 25), $"tn_version() = {TestNative.Version()}");
            GUI.Label(new Rect(10, 35, 600, 25), $"backend: {NativeSelfCheck.Backend}");
#if UNITY_EDITOR
            GUI.Label(new Rect(10, 60, 600, 25), $"reload #{HotReload.Generation(TestNative.LibraryName)}");
#endif
        }
    }
}
