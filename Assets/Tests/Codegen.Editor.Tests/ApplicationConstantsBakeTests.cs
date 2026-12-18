using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Mono.Cecil;
using NUnit.Framework;
using MethodAttributes = Mono.Cecil.MethodAttributes;
using OpCodes = Mono.Cecil.Cil.OpCodes;
using TypeAttributes = Mono.Cecil.TypeAttributes;

namespace PurrNet.Codegen.Tests
{
    /// <summary>
    /// A build carries the tag of the machine that compiled it, which is how PurrTransport's Local
    /// Discovery pairs a build with its builder's editor. The post-processor is run here on a
    /// stand-in for the player's PurrNet.Essentials.Runtime.
    /// </summary>
    public sealed class ApplicationConstantsBakeTests
    {
        const string AssemblyName = "PurrNet.Essentials.Runtime";
        const string Key = "PurrNet.LocalDiscovery";

        // Unity gives its compilation pipeline's types to assemblies named Unity.*.CodeGen only, so this
        // one reaches them through the post-processor it tests.
        static readonly Type Processor =
            Type.GetType("PurrNet.Essentials.Codegen.ApplicationConstantsPostProcessor, Unity.PurrNet.Essentials.Codegen", true);

        static Type Pipeline(string name) =>
            Processor.BaseType.Assembly.GetType("Unity.CompilationPipeline.Common.ILPostProcessing." + name, true);

        static Type _compiled;

        /// <summary>An ICompiledAssembly that answers what its fields hold, one field a property.</summary>
        static object Compiled(byte[] assembly, string[] defines)
        {
            var contract = Pipeline("ICompiledAssembly");
            if (_compiled == null)
            {
                var module = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("ApplicationConstantsBakeTests.Compiled"),
                    AssemblyBuilderAccess.Run).DefineDynamicModule("Compiled");
                var type = module.DefineType("Compiled", System.Reflection.TypeAttributes.Public | System.Reflection.TypeAttributes.Sealed);
                type.AddInterfaceImplementation(contract);
                foreach (var property in contract.GetProperties())
                {
                    var field = type.DefineField(property.Name, property.PropertyType, System.Reflection.FieldAttributes.Public);
                    var getter = type.DefineMethod("get_" + property.Name,
                        System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Virtual |
                        System.Reflection.MethodAttributes.Final | System.Reflection.MethodAttributes.HideBySig |
                        System.Reflection.MethodAttributes.NewSlot | System.Reflection.MethodAttributes.SpecialName,
                        property.PropertyType, Type.EmptyTypes);
                    var code = getter.GetILGenerator();
                    code.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
                    code.Emit(System.Reflection.Emit.OpCodes.Ldfld, field);
                    code.Emit(System.Reflection.Emit.OpCodes.Ret);
                    type.DefineMethodOverride(getter, property.GetGetMethod());
                }

                _compiled = type.CreateType();
            }

            var compiled = Activator.CreateInstance(_compiled);
            _compiled.GetField("InMemoryAssembly").SetValue(compiled,
                Activator.CreateInstance(Pipeline("InMemoryAssembly"), assembly, Array.Empty<byte>()));
            _compiled.GetField("Name").SetValue(compiled, AssemblyName);
            _compiled.GetField("References").SetValue(compiled, Array.Empty<string>());
            _compiled.GetField("Defines").SetValue(compiled, defines);
            return compiled;
        }

        static byte[] PlayerAssembly()
        {
            using var assembly = AssemblyDefinition.CreateAssembly(
                new AssemblyNameDefinition(AssemblyName, new Version(1, 0)), AssemblyName, ModuleKind.Dll);
            var module = assembly.MainModule;
            var type = new TypeDefinition("PurrNet.Essentials", "ApplicationConstants",
                TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed, module.TypeSystem.Object);
            module.Types.Add(type);

            var set = new MethodDefinition("Set", MethodAttributes.Public | MethodAttributes.Static, module.TypeSystem.Void);
            set.Parameters.Add(new ParameterDefinition("key", Mono.Cecil.ParameterAttributes.None, module.TypeSystem.String));
            set.Parameters.Add(new ParameterDefinition("value", Mono.Cecil.ParameterAttributes.None, module.TypeSystem.String));
            set.Body.GetILProcessor().Emit(OpCodes.Ret);
            type.Methods.Add(set);

            var init = new MethodDefinition("Init", MethodAttributes.Private | MethodAttributes.Static, module.TypeSystem.Void);
            init.Body.GetILProcessor().Emit(OpCodes.Ret);
            type.Methods.Add(init);

            using var stream = new MemoryStream();
            assembly.Write(stream);
            return stream.ToArray();
        }

        /// <summary>The assembly the post-processor made of the player's, or null where it made none.</summary>
        static byte[] Process(params string[] defines)
        {
            var result = Processor.GetMethod("Process").Invoke(Activator.CreateInstance(Processor),
                new[] { Compiled(PlayerAssembly(), defines) });
            if (result == null)
                return null;

            var said = ((IEnumerable)result.GetType().GetProperty("Diagnostics").GetValue(result)).Cast<object>()
                .Select(d => (string)d.GetType().GetField("MessageData").GetValue(d));
            Assert.IsEmpty(said);

            var made = result.GetType().GetProperty("InMemoryAssembly").GetValue(result);
            return (byte[])made.GetType().GetProperty("PeData").GetValue(made);
        }

        static string MachineTag()
        {
            var machine = Type.GetType("PurrNet.Utils.PurrLocalMachine, " + AssemblyName);
            Assert.NotNull(machine);
            return (string)machine.GetMethod("Tag", BindingFlags.Public | BindingFlags.Static).Invoke(null, null);
        }

        [Test]
        public void ABuildCarriesTheTagOfTheMachineThatMadeIt()
        {
            string tag = MachineTag();
            Assert.NotNull(tag, "the user's folder could not be read or written");

            var made = Process("UNITY_STANDALONE");
            Assert.NotNull(made, "the player's assembly was left as it was");

            using var baked = AssemblyDefinition.ReadAssembly(new MemoryStream(made));
            var init = baked.MainModule.GetType("PurrNet.Essentials.ApplicationConstants").Methods.Single(m => m.Name == "Init");
            var code = init.Body.Instructions;

            // Init sets each constant with: ldstr key, ldstr value, call Set.
            string value = null;
            for (int i = 0; i + 2 < code.Count; i++)
            {
                if (code[i].OpCode == OpCodes.Ldstr && (string)code[i].Operand == Key)
                {
                    Assert.AreEqual(OpCodes.Ldstr, code[i + 1].OpCode);
                    Assert.AreEqual("Set", ((MethodReference)code[i + 2].Operand).Name);
                    value = (string)code[i + 1].Operand;
                }
            }

            Assert.AreEqual(tag, value, "the build does not look for this machine's rooms");
        }

        [Test]
        public void TheEditorsAssemblyIsLeftAsItIs()
        {
            Assert.IsNull(Process("UNITY_EDITOR"));
        }
    }
}
