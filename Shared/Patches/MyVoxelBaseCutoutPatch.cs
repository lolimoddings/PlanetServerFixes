using HarmonyLib;
using Sandbox.Engine.Voxels;
using Sandbox.Game.Entities;
using Shared.Fixes;
using VRageMath;

namespace Shared.Patches;

// Explosions (MyExplosion: warheads, missiles, mods) and hand drills breaking the voxel map of vanilla clients by cutting
// next to its storage corner (see MyStorageBasePatch). The server cuts the sphere (MyVoxelGenerator.CutOutShapeWithProperties),
// then has every client cut it again on its own copy (VoxelCutoutSphere_Implementation), where it writes the same voxel
// range: the box of the sphere rounded out to voxels, one voxel more around. When that range reaches the corner the server
// drops its own write, all of it, also the voxels cut outside the corner. Vanilla clients have no such check and write it:
// their tree gets the cell with the root's key, so their copy of the voxel map loses all its edits or breaks, until they
// join again and get the server's.
// Both sides write only when the cut removes voxels, and the corner is empty space, so it takes voxels right next to it
// (voxel hands may fill up to it, see MyVoxelBaseAreaPatch, mods may write there) and a cut whose range reaches both. The
// request is not sent when the range clients would write reaches the corner: the server's write and each client's are one
// range, dropped or written whole, so then no side cuts and the voxels stay everywhere.
// The other cuts the server has clients replay:
// - Grid collisions (MyCubeGrid.PerformCutouts) are sent only when the server's cut changed voxels, which a dropped write
//   does not.
// - Ship drills (MyShipMiningSystem, PerformShipCutout) are not covered. The server writes their cut by chunks of 16^3
//   voxels and drops only the chunks reaching the corner, vanilla clients write every chunk the drill spheres reach, also
//   those the server did not write. Not sending it would leave every client with voxels the server removed: the cut has to
//   be dropped whole on the server, before it writes anything.
// - Cluster plugins journaling this request in a postfix (WorldAuthority, ClusterNode) still relay it to the clients of
//   other nodes, a prefix skipping the original does not skip postfixes.
[HarmonyPatch(typeof(MyVoxelBase), nameof(MyVoxelBase.RequestVoxelCutoutSphere))]
internal static class MyVoxelBaseCutoutPatch
{
    // Clients cut the sphere in the root voxel map, the one the request goes to. Its box is taken to voxels of the storage as
    // CutOutShapeWithProperties takes it, with the same matrix: the transformation of the new sphere a client cuts is the
    // identity, which times this matrix is this matrix exactly.
    [HarmonyPrefix]
    private static bool RequestVoxelCutoutSpherePrefix(MyVoxelBase __instance, Vector3D center, float radius)
    {
        var voxel = __instance.RootVoxel;
        var toStorage = voxel.PositionComp.WorldMatrixInvScaled;
        toStorage.Translation += voxel.SizeInMetresHalf;
        return !Octree.ReachesCorner(voxel, new MyShapeSphere(center, radius) { Transformation = toStorage }.GetWorldBoundaries());
    }
}
