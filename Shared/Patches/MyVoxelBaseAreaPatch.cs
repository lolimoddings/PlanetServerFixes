using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Sandbox.Engine.Voxels;
using Sandbox.Game.Entities;
using Shared.Fixes;
using Shared.Tools;
using VRageMath;

namespace Shared.Patches;

// Voxel hand operations reaching the storage corner of the voxel map (see MyStorageBasePatch), from players and from mods
// through IMyVoxelMaps (PaintInShape, CutOutShape, FillInShape, RevertShape). The server checks each request with
// CanPlaceInArea, broadcasts it, then runs it. Its own write is dropped, but vanilla clients would still run the
// broadcast one, so the check refuses it first and nothing is sent. Redirected at the call sites, which the JIT may have
// inlined CanPlaceInArea into.
[HarmonyPatch]
internal static class MyVoxelBaseAreaPatch
{
    // The server side request handlers, one per shape, each with the entity id of the voxel map first
    private static IEnumerable<MethodBase> TargetMethods() =>
        new[]
            {
                nameof(MyVoxelBase.VoxelOperationCapsule_Implementation),
                nameof(MyVoxelBase.VoxelOperationSphere_Implementation),
                nameof(MyVoxelBase.VoxelOperationBox_Implementation),
                nameof(MyVoxelBase.VoxelOperationRamp_Implementation),
                nameof(MyVoxelBase.VoxelOperationElipsoid_Implementation),
            }
            .Select(name => AccessTools.Method(typeof(MyVoxelBase), name));

    // "CanPlaceInArea(type, shape)" becomes "MyVoxelBaseAreaPatch.CanPlaceInArea(type, shape, entityId)"
    [HarmonyTranspiler]
    private static List<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var il = instructions.ToList();
        var check = AccessTools.Method(typeof(MyVoxelBase), nameof(MyVoxelBase.CanPlaceInArea));
        var calls = il.FindAllIndex(ci => ci.Calls(check));
        if (calls.Count != 1 || original.GetParameters().FirstOrDefault()?.ParameterType != typeof(long))
            throw new CodeInstructionNotFound($"Expected one call to {nameof(MyVoxelBase.CanPlaceInArea)} and the entity id first in {nameof(MyVoxelBase)}.{original.Name}");

        var i = calls[0];
        il[i].operand = AccessTools.Method(typeof(MyVoxelBaseAreaPatch), nameof(CanPlaceInArea));
        il.Insert(i, CodeInstruction.LoadArgument(0).MoveLabelsFrom(il[i]));
        return il;
    }

    // Clients run the broadcast operation on the root voxel map of the entity
    private static bool CanPlaceInArea(MyVoxelBase.OperationType type, MyShape shape, long entityId) =>
        MyVoxelBase.CanPlaceInArea(type, shape) && !(MyEntities.TryGetEntityById(entityId, out MyVoxelBase voxel) && ReachesCorner(voxel.RootVoxel, shape.GetWorldBoundaries()));

    // Whether the voxels a client writes for the box reach the corner, with the box taken to voxels of the storage as
    // WorldAABBToVoxelStorageMinMax takes it for voxel hands (GetVoxelShapeDimensions). A paint writes the voxels of the box
    // even where it changes nothing.
    private static bool ReachesCorner(MyVoxelBase voxel, BoundingBoxD box)
    {
        var local = box.TransformFast(voxel.PositionComp.WorldMatrixNormalizedInv);
        local.Translate(voxel.StorageMin + voxel.SizeInMetresHalf);
        return Octree.ReachesCorner(voxel, local);
    }
}
