#if UNITY_EDITOR
using System.Collections.Generic;
using System.IO;

namespace PurrNet.Utils
{
    /// <summary>
    /// Resolves the Unity project root without trusting the process working directory.
    /// Unity 7's MSBuild based unity.sdk runs IL post processors with the working directory set
    /// to the folder of the assembly being compiled (e.g. Assets/ or a package folder).
    /// </summary>
    internal static class PurrProjectPaths
    {
        /// <summary>
        /// The folder holding both Assets and ProjectSettings. Checked first is the parent of a
        /// Library folder in any hint path (for example an ICompiledAssembly's references, which
        /// include build outputs under the project's Library), then the working directory and its
        /// parents, then each hint path's parents. Falls back to the working directory.
        /// </summary>
        public static string GetRoot(IEnumerable<string> hintPaths = null)
        {
            string root;

            if (hintPaths != null)
            {
                foreach (var hint in hintPaths)
                {
                    root = FindRootAboveLibrary(hint);
                    if (root != null)
                        return root;
                }
            }

            var cwd = Directory.GetCurrentDirectory();
            root = FindRootAbove(cwd);

            if (root != null)
                return root;

            if (hintPaths != null)
            {
                foreach (var hint in hintPaths)
                {
                    if (string.IsNullOrEmpty(hint))
                        continue;

                    root = FindRootAbove(Path.GetDirectoryName(hint));
                    if (root != null)
                        return root;
                }
            }

            return cwd;
        }

        /// <summary>Combines a project-relative path such as "ProjectSettings/X.asset" with the project root.</summary>
        public static string Resolve(string projectRelativePath, IEnumerable<string> hintPaths = null)
        {
            return Path.Combine(GetRoot(hintPaths), projectRelativePath);
        }

        static string FindRootAboveLibrary(string path)
        {
            if (string.IsNullOrEmpty(path))
                return null;

            try
            {
                var normalized = path.Replace('\\', '/');
                const string segment = "/Library/";

                for (int idx = normalized.IndexOf(segment, System.StringComparison.Ordinal);
                     idx > 0;
                     idx = normalized.IndexOf(segment, idx + 1, System.StringComparison.Ordinal))
                {
                    var candidate = path.Substring(0, idx);
                    if (IsProjectRoot(candidate))
                        return Path.GetFullPath(candidate);
                }
            }
            catch
            {
                // Malformed path: treat as not found.
            }

            return null;
        }

        static bool IsProjectRoot(string dir)
        {
            return Directory.Exists(Path.Combine(dir, "Assets")) &&
                   Directory.Exists(Path.Combine(dir, "ProjectSettings"));
        }

        static string FindRootAbove(string start)
        {
            try
            {
                for (var dir = string.IsNullOrEmpty(start) ? null : new DirectoryInfo(start);
                     dir != null;
                     dir = dir.Parent)
                {
                    if (IsProjectRoot(dir.FullName))
                        return dir.FullName;
                }
            }
            catch
            {
                // Unreadable or malformed path: treat as not found.
            }

            return null;
        }
    }
}
#endif
