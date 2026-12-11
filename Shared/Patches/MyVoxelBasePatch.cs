using HarmonyLib;
using Sandbox.Game.Entities;
using Shared.Fixes;
using VRage.Game.Components;
using VRage.Game.Models;
using VRageMath;

namespace Shared.Patches;

// Raycasts of voxel maps (bullets, missiles, jump drive and weather checks) with the line in double up to the hit (see VoxelRaycast)
[HarmonyPatch(typeof(MyVoxelBase), nameof(MyVoxelBase.GetIntersectionWithLine), [typeof(LineD), typeof(MyIntersectionResultLineTriangleEx?), typeof(IntersectionFlags)], [ArgumentType.Ref, ArgumentType.Out, ArgumentType.Normal])]
internal static class MyVoxelBasePatch
{
    // The overload returning only the point calls this one
    [HarmonyPrefix]
    private static bool GetIntersectionWithLinePrefix(MyVoxelBase __instance, ref LineD worldLine, out MyIntersectionResultLineTriangleEx? t, IntersectionFlags flags, ref bool __result)
    {
        __result = VoxelRaycast.IntersectWorld(__instance, ref worldLine, flags, out t);
        return false;
    }
}
