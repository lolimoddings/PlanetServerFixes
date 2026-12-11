using HarmonyLib;
using Sandbox.Engine.Voxels.Planet;
using Shared.Fixes;

namespace Shared.Patches;

// The terrain bounds of a heightmap go when it is disposed with its faces (see HeightmapBounds): they are kept apart from the
// faces, which free only their own buffers. Built when a planet takes the heightmap (see MyPlanetShapeProviderPatch).
[HarmonyPatch(typeof(MyHeightmapFace), nameof(MyHeightmapFace.Dispose))]
internal static class MyHeightmapFacePatch
{
    [HarmonyPostfix]
    private static void DisposePostfix(MyHeightmapFace __instance) => HeightmapBounds.Remove(__instance);
}
