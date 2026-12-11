using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Sandbox.Engine.Voxels;

// DO NOT USE A NAMESPACE HERE!
// CRITICAL: Using a namespace here will prevent Pulsar from finding the Preloader class.
// INTENTIONALLY COMMENTED OUT: namespace Shared;

// Runs before the game loads its assemblies, so nothing here may use a game type at run time (nameof is fine, typeof is not):
// that would load the assembly unpatched, and the loader refuses to patch an assembly already loaded.
public static class Preloader
{
    // The check added to MyStorageBase, which MyStorageBasePatch patches
    public const string WriteHook = "PlanetServerFixesSkipsWrite";

    // Full filenames of the game DLLs to patch (not full path)
    public static IEnumerable<string> TargetDLLs { get; } = ["Sandbox.Game.dll"];

    // Runs for each of the assemblies listed in TargetDLLs
    // CRITICAL: This is the AssemblyDefinition class from Mono.Cecil!
    public static void Patch(AssemblyDefinition assembly) => AddWriteHook(assembly.MainModule);

    // "if (PlanetServerFixesSkipsWrite(this, ref voxelRangeMin, ref voxelRangeMax)) return;" at the start of
    // MyStorageBase.ExecuteOperationFast<TVoxelOperator>, with a hook that returns false. This changes the generic definition,
    // so every instantiation calls it, also those of the operators mods and other plugins define.
    private static void AddWriteHook(ModuleDefinition module)
    {
        var storage = module.GetType("Sandbox.Engine.Voxels." + nameof(MyStorageBase));
        var execute = storage.Methods.Single(m => m.Name == nameof(MyStorageBase.ExecuteOperationFast));
        var min = execute.Parameters.Single(p => p.Name == "voxelRangeMin");
        var max = execute.Parameters.Single(p => p.Name == "voxelRangeMax");

        // Not inlined, or patching it would miss the instantiations compiled with it
        var hook = new MethodDefinition(WriteHook, MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig, module.TypeSystem.Boolean)
        {
            ImplAttributes = MethodImplAttributes.NoInlining,
        };
        hook.Parameters.Add(new ParameterDefinition("storage", ParameterAttributes.None, storage));
        hook.Parameters.Add(new ParameterDefinition(min.Name, ParameterAttributes.None, min.ParameterType));
        hook.Parameters.Add(new ParameterDefinition(max.Name, ParameterAttributes.None, max.ParameterType));
        hook.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        hook.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        storage.Methods.Add(hook);

        // Before everything, outside the try block the method starts with: an early return runs neither the write nor the
        // range change notification of its finally block
        var il = execute.Body.GetILProcessor();
        var start = execute.Body.Instructions[0];
        il.InsertBefore(start, Instruction.Create(OpCodes.Ldarg_0));
        il.InsertBefore(start, Instruction.Create(OpCodes.Ldarg, min));
        il.InsertBefore(start, Instruction.Create(OpCodes.Ldarg, max));
        il.InsertBefore(start, Instruction.Create(OpCodes.Call, hook));
        il.InsertBefore(start, Instruction.Create(OpCodes.Brfalse, start));
        il.InsertBefore(start, Instruction.Create(OpCodes.Ret));
    }
}
