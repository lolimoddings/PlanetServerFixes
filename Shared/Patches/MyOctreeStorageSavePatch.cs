using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using Sandbox.Engine.Voxels;
using Shared.Fixes;
using Shared.Tools;

namespace Shared.Patches;

// Every save and every copy of the voxel data sent to a client goes through SaveInternal: it writes the trees OctreeSave
// splits in place of the storage's own (see OctreeSave)
[HarmonyPatch(typeof(MyOctreeStorage), "SaveInternal")] // Not nameof: Pulsar does not publicize virtual methods
internal static class MyOctreeStorageSavePatch
{
    [HarmonyPrefix]
    private static void SaveInternalPrefix(MyOctreeStorage __instance) => OctreeSave.Begin(__instance);

    [HarmonyFinalizer]
    private static void SaveInternalFinalizer() => OctreeSave.End();

    // "this.m_contentNodes" becomes "OctreeSave.ContentNodes(this)", the same for the other three trees
    [HarmonyTranspiler]
    private static List<CodeInstruction> SaveInternalTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var il = instructions.ToList();
        Replace(il, nameof(MyOctreeStorage.m_contentNodes), nameof(OctreeSave.ContentNodes));
        Replace(il, nameof(MyOctreeStorage.m_materialNodes), nameof(OctreeSave.MaterialNodes));
        Replace(il, nameof(MyOctreeStorage.m_contentLeaves), nameof(OctreeSave.ContentLeaves));
        Replace(il, nameof(MyOctreeStorage.m_materialLeaves), nameof(OctreeSave.MaterialLeaves));
        return il;
    }

    // The storage is on the stack for the field load, the static getter takes it as its argument
    private static void Replace(List<CodeInstruction> il, string field, string getter)
    {
        var info = AccessTools.Field(typeof(MyOctreeStorage), field);
        var loads = il.FindAllIndex(ci => ci.LoadsField(info));
        if (loads.Count != 1)
            throw new CodeInstructionNotFound($"Expected one load of {nameof(MyOctreeStorage)}.{field} in {nameof(MyOctreeStorage)}.SaveInternal, found {loads.Count}");

        il[loads[0]].opcode = OpCodes.Call;
        il[loads[0]].operand = AccessTools.Method(typeof(OctreeSave), getter);
    }
}
