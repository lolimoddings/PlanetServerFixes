using System.Reflection;
using HarmonyLib;
using Sandbox.Engine.Voxels;
using Shared.Fixes;
using VRageMath;

namespace Shared.Patches;

// The storage corner of the octree keys (see Octree). In an octree of height 16+ the cells of LOD 16 and up, the top of the
// tree, share their keys with the cells 16 LODs down at the same coordinates. Coordinates that small are all in the corner at
// the storage origin, in deep space and not at the planet center, and no cell is there until a write reaches it. A write
// splits every cell it enters into all 8 children, so one within 2^(height - 11) voxels of the origin (512 at 2^24) creates
// such a cell: the one at the origin 16 LODs below the root has the root's key, every read takes it for the root and returns
// the untouched terrain of the data provider, so all edits of the planet vanish. Further in, the write throws on a duplicate
// key halfway through and leaves the tree broken. Explosions do it as well, they cut every voxel map whose box holds them,
// also where there is nothing to cut.
// The keys are saved, and computed in traversals generic over value types, so they stay as they are and writes reaching
// that corner are dropped. Around a planet it is empty space, at least 0.73 R above the highest ground. Clients replay the
// voxel hand operations and the cuts the server broadcasts, so those reaching the corner are not sent (see
// MyVoxelBaseAreaPatch and MyVoxelBaseCutoutPatch, which lists the cuts still sent).
// Every write goes through ExecuteOperationFast, with the game's two voxel operators (WriteRange for voxel hands, drills and
// mining, CutOutSphereFast for explosions) or with those mods and other plugins pass to IMyStorage.ExecuteOperationFast. The
// traversal splits the cells it enters whatever the operator does, so operators that only read reach the corner too. Each
// value type instantiation has code of its own and Harmony patches only those it is given, so the preloader adds a check to
// the generic definition, which every instantiation calls (see Preloader). This patch gives that check its answer.
[HarmonyPatch]
internal static class MyStorageBasePatch
{
    // Added by the preloader, so not in the referenced assembly
    private static MethodBase TargetMethod() => AccessTools.Method(typeof(MyStorageBase), Preloader.WriteHook);

    [HarmonyPostfix]
    private static void SkipsWritePostfix(MyStorageBase storage, ref Vector3I voxelRangeMin, ref Vector3I voxelRangeMax, ref bool __result) =>
        __result = storage is MyOctreeStorage octree && Octree.ReachesCorner(octree, voxelRangeMin, voxelRangeMax);
}
