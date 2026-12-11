using HarmonyLib;
using RecastDetour;
using Sandbox.Game.AI.Pathfinding;
using Sandbox.Game.AI.Pathfinding.RecastDetour;
using VRageMath;

namespace Shared.Patches;

// The height range of a planet navmesh manager. Recast keeps the geometry of its tiles within half a tile height of the
// manager center, the bounds the manager passes to MyRDWrapper.Init. Whether a position belongs to the manager goes by a
// slab (ContainsPosition) that the game centers on the bottom of the tiles with the whole tile height as half height, so
// it reaches a tile height (70 m) further down than the navmesh. A path target there is within the manager, so no manager
// is made for it, and Detour finds no path to a point off the navmesh: the bot stands still. A bot there gets no path at
// all, and its own path requests keep the manager alive. Here the slab spans the height range of the navmesh, so such a
// position gets a manager of its own, like one above the navmesh does. Grid managers keep the game's slab: it also
// decides whether one covers a grid already.
[HarmonyPatch(typeof(MyNavmeshManager), MethodType.Constructor, typeof(IMyNavigationArea), typeof(Vector3D), typeof(MatrixD?), typeof(int), typeof(int), typeof(int), typeof(int), typeof(MyRecastOptions), typeof(bool))]
internal static class MyNavmeshManagerPatch
{
    [HarmonyPostfix]
    private static void ConstructorPostfix(MyNavmeshManager __instance)
    {
        if (__instance.NavigationArea is not MyPlanetNavigationArea)
            return;

        // The game's slab moved along its up to the height of the manager center, the up of the navmesh frame
        var slab = __instance.m_extendedBaseOBB;
        Vector3D up = slab.Orientation.Up;
        slab.Center += up * Vector3D.Dot(__instance.Center - slab.Center, up);
        slab.HalfExtent.Y = __instance.m_tileHeight * 0.5;
        __instance.m_extendedBaseOBB = slab;
    }
}
