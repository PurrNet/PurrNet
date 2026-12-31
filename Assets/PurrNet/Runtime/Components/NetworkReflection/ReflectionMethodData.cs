using System;
using System.Reflection;

namespace PurrNet
{
    [Serializable]
    public struct ReflectionMethodData
    {
        public string name;
        public ReflectionRPCType rpcType;

        /// <summary>
        /// Only the owner of the object, or the server, may call the method. Off: every player may.
        /// Network rules that ignore the ownership of RPCs ignore this too.
        /// </summary>
        public bool requireOwnership;

        public MethodInfo GetMethod(Type reflectionType)
        {
            var methods = reflectionType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

            for (var i = 0; i < methods.Length; i++)
            {
                if (methods[i].Name == name)
                    return methods[i];
            }

            return null;
        }
    }
}
