using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;
using PurrNet.Utils;

namespace PurrNet.Codegen
{
    internal class CodegenSettings
    {
        const string PATH = "ProjectSettings/PurrNetSettings.asset";

        public StripCodeMode stripCodeMode = StripCodeMode.DoNotStrip;
        public GuardFailureAction guardFailureAction = GuardFailureAction.ReturnDefault;

        public bool stripServerCode => stripCodeMode != StripCodeMode.DoNotStrip;

        public static CodegenSettings Read(IEnumerable<string> hintPaths)
        {
            var path = PurrProjectPaths.Resolve(PATH, hintPaths);

            if (!File.Exists(path))
                return new CodegenSettings();

            return JsonConvert.DeserializeObject<CodegenSettings>(File.ReadAllText(path)) ?? new CodegenSettings();
        }
    }
}
