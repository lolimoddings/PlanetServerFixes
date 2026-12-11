using HarmonyLib;
using Sandbox.Engine.Voxels;
using Shared.Fixes;
using VRageMath;

namespace Shared.Patches;

// Storage intersections a planet's data provider answers with Intersects (see TerrainCull). Patched here and not on the
// provider: this method is too large to be inlined, and only here are the LOD and the rest of the octree known.
[HarmonyPatch(typeof(MyOctreeStorage), "IntersectInternal", [typeof(BoundingBoxI), typeof(int), typeof(bool)], [ArgumentType.Ref, ArgumentType.Normal, ArgumentType.Normal])] // Not nameof: Pulsar does not publicize virtual methods
internal static class MyOctreeStorageIntersectPatch
{
    [HarmonyPostfix]
    private static void IntersectInternalPostfix(MyOctreeStorage __instance, ref BoundingBoxI box, int lod, bool exhaustiveContainmentCheck, ref ContainmentType __result)
    {
        if (__result == ContainmentType.Intersects)
            __result = TerrainCull.Intersect(__instance, box, lod, exhaustiveContainmentCheck);
    }
}
