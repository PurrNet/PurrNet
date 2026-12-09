using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;

namespace PurrNet.Editor
{
    [InitializeOnLoad]
    static class PurrNetSettingsDefines
    {
        const string STRIP_PREFIX = "PURRNET_STRIP_CODE_";
        const string GUARD_PREFIX = "PURRNET_GUARD_FAILURE_";

        static PurrNetSettingsDefines()
        {
            PurrNetSettings.onSettingsChanged += Sync;
            EditorApplication.delayCall += () => Sync(File.Exists("ProjectSettings/PurrNetSettings.asset")
                ? PurrNetSettings.GetOrCreateSettings()
                : new PurrNetSettings());
        }

        static void Sync(PurrNetSettings settings)
        {
            var wanted = new List<string>();

            if (settings.stripCodeMode != StripCodeMode.DoNotStrip)
                wanted.Add(STRIP_PREFIX + settings.stripCodeMode.ToString().ToUpperInvariant());

            if (settings.guardFailureAction != GuardFailureAction.ReturnDefault)
                wanted.Add(GUARD_PREFIX + settings.guardFailureAction.ToString().ToUpperInvariant());

            bool changed = false;

            foreach (var target in ClientOnlyBuilds.GetClientTargets().Append(NamedBuildTarget.Server))
            {
                PlayerSettings.GetScriptingDefineSymbols(target, out var defines);
                var updated = defines
                    .Where(d => !d.StartsWith(STRIP_PREFIX) && !d.StartsWith(GUARD_PREFIX))
                    .Concat(wanted)
                    .ToArray();

                if (new HashSet<string>(defines).SetEquals(updated))
                    continue;

                PlayerSettings.SetScriptingDefineSymbols(target, updated);
                changed = true;
            }

            if (changed)
                AssetDatabase.SaveAssets();
        }
    }
}
