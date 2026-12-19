using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
#if UNITY_6000_5_OR_NEWER
using UnityEngine.Assemblies;
#endif

namespace PurrNet
{
    /// <summary>
    ///     Helper for loading assemblies, no matter the Unity version.
    /// </summary>
    internal static class AssemblyLoader
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static IReadOnlyList<Assembly> GetLoadedAssemblies()
        {
#if UNITY_6000_5_OR_NEWER
            return CurrentAssemblies.GetLoadedAssemblies();
#else
            return AppDomain.CurrentDomain.GetAssemblies();
#endif
        }
    }
}