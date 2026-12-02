using UnityEditor;
using UnityEditor.PackageManager;

namespace PurrNet.Editor
{
    public static class InstallCompatiblePackages
    {
        const string PACKAGES = "Tools/PurrNet/Packages";

#if UNITASK_PURRNET_SUPPORT
        [MenuItem(PACKAGES + "/Uninstall UniTask", priority = 101)]
        public static void UninstallUniTask()
        {
            if (EditorUtility.DisplayDialog("Uninstall UniTask", "This will remove UniTask from the package manager. Do you want to continue?", "Yes", "No"))
            {
                Client.Remove("com.cysharp.unitask");
                Client.Resolve();
            }
        }
#else
        [MenuItem(PACKAGES + "/Install UniTask", priority = 104)]
        public static void InstallUniTask()
        {
            if (!GitHelper.CheckGit())
                return;

            if (EditorUtility.DisplayDialog("Install UniTask",
                    "This will install UniTask from the package manager. Do you want to continue?", "Yes", "No"))
            {
                Client.Add("https://github.com/Cysharp/UniTask.git?path=src/UniTask/Assets/Plugins/UniTask");
                Client.Resolve();
            }
        }
#endif
    }
}
