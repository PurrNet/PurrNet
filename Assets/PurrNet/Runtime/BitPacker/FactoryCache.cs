using System;
using System.Runtime.CompilerServices;
#if !UNITY_7000_0_OR_NEWER
using System.Runtime.Serialization;
#endif

namespace PurrNet.Packing
{
    public static class FactoryCache<T>
    {
        public static readonly Func<T> Create = BuildFactory();

        private static Func<T> BuildFactory()
        {
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>())
                return () => default;

            var ctor = typeof(T).GetConstructor(Type.EmptyTypes);
            if (ctor != null)
                return Activator.CreateInstance<T>;
#if UNITY_7000_0_OR_NEWER
            return () => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
#else
            return () => (T)FormatterServices.GetUninitializedObject(typeof(T));
#endif
        }
    }
}
