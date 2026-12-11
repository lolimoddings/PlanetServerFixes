using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Sandbox.Engine.Voxels;
using Sandbox.Game.Entities;
using Shared.Fixes;
using Shared.Tools;
using VRageMath;

namespace Shared.Patches;

// Camera blocks raycast planets without physics through MyVoxelGeometry.Intersect with a float line, then compute the hit
// from that line in float storage space. Both are replaced, so hit or miss and the hit come from one raycast on the camera's
// double ray (see VoxelRaycast). The interface overloads (pitch and yaw, target position) call this one.
[HarmonyPatch(typeof(MyCameraBlock), nameof(MyCameraBlock.Raycast), typeof(double), typeof(Vector3D))]
internal static class MyCameraBlockPatch
{
    // "geometry.Intersect(ref localLine, out result, flags)" becomes "VoxelRaycast.IntersectCamera(geometry, ref localLine,
    // out result, flags, planet, ref ray, out distance)", and the hit stored after it "VoxelRaycast.CameraHit(ref ray,
    // distance)", distance being a local added for it: the distance of the result is only float.
    [HarmonyTranspiler]
    private static List<CodeInstruction> RaycastTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase original, ILGenerator generator)
    {
        var il = instructions.ToList();
        var locals = original.GetMethodBody()!.LocalVariables;
        var ray = SingleLocal(locals, typeof(LineD));
        var planet = SingleLocal(locals, typeof(MyPlanet));

        var intersect = AccessTools.Method(typeof(MyVoxelGeometry), nameof(MyVoxelGeometry.Intersect));
        var calls = il.FindAllIndex(ci => ci.Calls(intersect));
        var call = calls.Count == 1 ? calls[0] : -1;
        var store = call < 0 ? -1 : il.FindIndex(call, ci => StoresLocal(ci, locals, typeof(Vector3D)));
        if (store < 0 || ray < 0 || planet < 0)
            throw new CodeInstructionNotFound($"Expected one {nameof(MyVoxelGeometry)}.{nameof(MyVoxelGeometry.Intersect)} call followed by a {nameof(Vector3D)} store, and one {nameof(LineD)} and one {nameof(MyPlanet)} local in {nameof(MyCameraBlock)}.{nameof(MyCameraBlock.Raycast)}");

        var distance = generator.DeclareLocal(typeof(double));

        // The store comes after the call, so it is edited first. The float hit the game computed is dropped.
        il.InsertRange(store, [
            new CodeInstruction(OpCodes.Pop),
            CodeInstruction.LoadLocal(ray, useAddress: true),
            new CodeInstruction(OpCodes.Ldloc, distance),
            new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(VoxelRaycast), nameof(VoxelRaycast.CameraHit))),
        ]);

        // The arguments of the call are on the stack, the planet, the double ray and the distance go on top of them
        il[call].opcode = OpCodes.Call;
        il[call].operand = AccessTools.Method(typeof(VoxelRaycast), nameof(VoxelRaycast.IntersectCamera));
        il.InsertRange(call, [
            CodeInstruction.LoadLocal(planet).MoveLabelsFrom(il[call]),
            CodeInstruction.LoadLocal(ray, useAddress: true),
            new CodeInstruction(OpCodes.Ldloca, distance),
        ]);

        return il;
    }

    // Index of the one local of the type, -1 when there is none or more than one
    private static int SingleLocal(IList<LocalVariableInfo> locals, Type type)
    {
        var matches = locals.Where(local => local.LocalType == type).ToList();
        return matches.Count == 1 ? matches[0].LocalIndex : -1;
    }

    // Whether the instruction stores to one of the method's own locals of the type. Harmony declares those first, so the
    // locals other transpilers add have higher indices, and the game never stores its hit to one of them.
    private static bool StoresLocal(CodeInstruction ci, IList<LocalVariableInfo> locals, Type type)
    {
        if (!ci.IsStloc())
            return false;

        var index = ci.LocalIndex();
        return index < locals.Count && locals[index].LocalType == type;
    }
}
