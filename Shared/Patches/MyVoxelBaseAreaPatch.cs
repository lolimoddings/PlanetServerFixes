using System;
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
    // Storage coordinates .NET Framework and .NET convert to the same int: past the int range and for NaN the former gives
    // int.MinValue, the latter the nearest int and 0
    private const double MaxCoordinate = 1 << 30;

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

    // Whether the voxels a client writes for the box reach the corner. MyVoxelGenerator rounds the box out to voxels of the
    // storage and clamps them into it (WorldAABBToVoxelStorageMinMax): a box past a low face of the storage writes the
    // voxels on that face, a paint even where it changes nothing. A cut writes one voxel more around each cell (CutOutShape).
    private static bool ReachesCorner(MyVoxelBase voxel, BoundingBoxD box)
    {
        // No corner below the height where the keys lose bits, the requests stay the game's
        if (voxel.Storage is not MyOctreeStorage octree || octree.m_treeHeight < Octree.FirstTruncatedLod)
            return false;

        // The box in voxels of the storage before rounding, as WorldAABBToVoxelStorageMinMax computes it. Clients round a
        // box past MaxCoordinate to voxels the server cannot tell.
        var local = box.TransformFast(voxel.PositionComp.WorldMatrixNormalizedInv);
        local.Translate(voxel.StorageMin + voxel.SizeInMetresHalf);
        if (!WithinIntRange(local.Min) || !WithinIntRange(local.Max))
            return true;

        MyVoxelGenerator.WorldAABBToVoxelStorageMinMax(voxel, ref box, out var min, out var max);
        return Octree.ReachesCorner(octree, min - 1, max);
    }

    // NaN fails the comparisons
    private static bool WithinIntRange(Vector3D v) => Math.Abs(v.X) < MaxCoordinate && Math.Abs(v.Y) < MaxCoordinate && Math.Abs(v.Z) < MaxCoordinate;
}
