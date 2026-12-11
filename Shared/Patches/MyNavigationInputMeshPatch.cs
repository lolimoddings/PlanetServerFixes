using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Sandbox.Game.AI.Pathfinding.RecastDetour;
using Sandbox.Game.Entities;
using Shared.Fixes;
using Shared.Tools;
using VRageMath;

namespace Shared.Patches;

// Bot navmesh terrain (see NavmeshTerrain): its vertices taken to the navmesh center in double, its ground cut to the heights
// Recast keeps. The two methods replaced only get part of what they need, so their calls in their only callers get the voxel
// map, the border and the navmesh center added.
[HarmonyPatch(typeof(MyNavigationInputMesh))]
internal static class MyNavigationInputMeshPatch
{
    // "AddMeshTriangles(mesh, offset, rotation, ownRotation, worldVertices)" becomes
    // "NavmeshTerrain.AddMeshTriangles(mesh, offset, rotation, ownRotation, worldVertices, voxelBase, originPosition)"
    [HarmonyTranspiler]
    [HarmonyPatch(nameof(MyNavigationInputMesh.AddVoxelMesh))]
    private static List<CodeInstruction> AddVoxelMeshTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var il = instructions.ToList();
        var voxel = SingleParameter(original, typeof(MyVoxelBase));
        var center = SingleParameter(original, typeof(Vector3D));
        var add = AccessTools.Method(typeof(MyNavigationInputMesh), nameof(MyNavigationInputMesh.AddMeshTriangles));
        var calls = il.FindAllIndex(ci => ci.Calls(add));
        if (calls.Count != 2 || voxel < 0 || center < 0)
            throw new CodeInstructionNotFound($"Expected two calls to {nameof(MyNavigationInputMesh.AddMeshTriangles)}, and one {nameof(MyVoxelBase)} and one {nameof(Vector3D)} parameter in {nameof(MyNavigationInputMesh)}.{nameof(MyNavigationInputMesh.AddVoxelMesh)}");

        // The voxel map and the center go on top of the arguments of each call, from the last one so the indices stay valid
        foreach (var i in Enumerable.Reverse(calls))
        {
            il[i].operand = AccessTools.Method(typeof(NavmeshTerrain), nameof(NavmeshTerrain.AddMeshTriangles));
            il.InsertRange(i, [
                CodeInstruction.LoadArgument(voxel).MoveLabelsFrom(il[i]),
                CodeInstruction.LoadArgument(center),
            ]);
        }

        return il;
    }

    // "SetTerrainLimits(ref obb)" becomes "NavmeshTerrain.TerrainLimits(this, ref obb, border, originPosition)"
    [HarmonyTranspiler]
    [HarmonyPatch(nameof(MyNavigationInputMesh.AddGround))]
    private static List<CodeInstruction> AddGroundTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var il = instructions.ToList();
        var border = SingleParameter(original, typeof(float));
        var center = SingleParameter(original, typeof(Vector3D));
        var limits = AccessTools.Method(typeof(MyNavigationInputMesh), nameof(MyNavigationInputMesh.SetTerrainLimits));
        var calls = il.FindAllIndex(ci => ci.Calls(limits));
        if (calls.Count != 1 || border < 0 || center < 0)
            throw new CodeInstructionNotFound($"Expected one call to {nameof(MyNavigationInputMesh.SetTerrainLimits)}, and one float and one {nameof(Vector3D)} parameter in {nameof(MyNavigationInputMesh)}.{nameof(MyNavigationInputMesh.AddGround)}");

        // The border and the center go on top of the instance and the tile address
        var i = calls[0];
        il[i].operand = AccessTools.Method(typeof(NavmeshTerrain), nameof(NavmeshTerrain.TerrainLimits));
        il.InsertRange(i, [
            CodeInstruction.LoadArgument(border).MoveLabelsFrom(il[i]),
            CodeInstruction.LoadArgument(center),
        ]);

        return il;
    }

    // Argument index of the one parameter of the type, -1 when there is none or more than one
    private static int SingleParameter(MethodBase method, Type type)
    {
        var matches = method.GetParameters().Where(p => p.ParameterType == type).ToList();
        return matches.Count == 1 ? matches[0].Position + (method.IsStatic ? 0 : 1) : -1;
    }
}
