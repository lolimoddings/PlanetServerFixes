using HarmonyLib;
using Sandbox.Engine.Voxels;
using Shared.Fixes;

namespace Shared.Patches;

// Every load of voxel data ends here, before anyone else can reach the storage. In a save written by vanilla,
// MyOctreeStorage.LoadInternal rebuilds the provider leaves of LOD 16+ from their truncated keys (see Octree), so they read
// the region next to the storage origin. They are split in place here, by their true LOD the tree structure gives (see
// OctreeSave); saves written by this plugin hold none. The loaded bytes are kept as the storage's saved data, which Save
// returns as they are until the next change: where leaves were split those still hold them, so the cache goes and the next
// save writes the split octree.
[HarmonyPatch(typeof(MyStorageBase), nameof(MyStorageBase.Load), [typeof(byte[]), typeof(bool)], [ArgumentType.Normal, ArgumentType.Out])]
internal static class MyStorageBaseLoadPatch
{
    [HarmonyPostfix]
    private static void LoadPostfix(MyStorageBase __result)
    {
        if (__result is MyOctreeStorage octree && OctreeSave.SplitLoaded(octree))
            octree.ResetDataCache();
    }
}
