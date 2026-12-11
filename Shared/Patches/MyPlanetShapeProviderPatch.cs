using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Sandbox.Definitions;
using Sandbox.Engine.Voxels.Planet;
using Shared.Fixes;
using Shared.Tools;
using VRage.Voxels;
using VRageMath;

namespace Shared.Patches;

// The terrain bounds of a planet's heightmap (see HeightmapBounds) and the box test ReadContentRange runs before it computes
// the voxels one by one (see TerrainCull)
[HarmonyPatch(typeof(MyPlanetShapeProvider))]
internal static class MyPlanetShapeProviderPatch
{
    // Built when a planet takes its heightmap (the constructor without one measures planets). Not at the heightmap's own
    // constructor: that one is small enough for the JIT to inline into a caller compiled before the patch, like the game's
    // GetHeightMap, which MyPlanetTextureMapProviderPatch patches; this one is not.
    [HarmonyPostfix]
    [HarmonyPatch(MethodType.Constructor, typeof(Vector3), typeof(float), typeof(MyPlanetGeneratorDefinition), typeof(MyHeightCubemap), typeof(MyPlanetTextureMapProvider))]
    private static void ConstructorPostfix(MyPlanetShapeProvider __instance) => HeightmapBounds.Build(__instance.m_heightmap);

    // "IntersectBoundingBoxInternal(ref box, num, out boxFace)" becomes
    // "TerrainCull.ReadContentBox(this, ref box, num, out boxFace, ref req, detectOnly)". Redirected at its call there: the
    // provider's storage intersection calls the same method, for other boxes.
    [HarmonyTranspiler]
    [HarmonyPatch(nameof(MyPlanetShapeProvider.ReadContentRange))]
    private static List<CodeInstruction> ReadContentRangeTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var il = instructions.ToList();
        var test = AccessTools.Method(typeof(MyPlanetShapeProvider), nameof(MyPlanetShapeProvider.IntersectBoundingBoxInternal));
        var calls = il.FindAllIndex(ci => ci.Calls(test));
        var parameters = original.GetParameters();
        if (calls.Count != 1 || parameters.Length != 2 || parameters[0].ParameterType != typeof(MyVoxelDataRequest).MakeByRefType() || parameters[1].ParameterType != typeof(bool))
            throw new CodeInstructionNotFound($"Expected one call to {nameof(MyPlanetShapeProvider.IntersectBoundingBoxInternal)} and the parameters (ref {nameof(MyVoxelDataRequest)}, bool) in {nameof(MyPlanetShapeProvider)}.{nameof(MyPlanetShapeProvider.ReadContentRange)}");

        // The arguments of the call are on the stack, the request and detectOnly go on top of them
        var i = calls[0];
        il[i].opcode = OpCodes.Call;
        il[i].operand = AccessTools.Method(typeof(TerrainCull), nameof(TerrainCull.ReadContentBox));
        il.InsertRange(i, [
            CodeInstruction.LoadArgument(1).MoveLabelsFrom(il[i]),
            CodeInstruction.LoadArgument(2),
        ]);

        return il;
    }
}
