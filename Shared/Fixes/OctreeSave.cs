using System;
using System.Collections.Generic;
using Sandbox.Engine.Voxels;
using VRage.Voxels;
using VRageMath;

namespace Shared.Fixes;

// Octrees written so that vanilla loaders read them back right: the saves of the server and the voxel data every vanilla
// client gets when it joins. MyOctreeStorage.LoadInternal rebuilds each provider leaf from its key (see Octree): one of LOD
// 16+ gets the LOD of a cell 16 levels down, so it reads the region next to the storage origin instead of its own. Once a
// planet of over 1049 km outer diameter is edited its root is split into such leaves, so after a restart and for every
// vanilla client joining, the untouched parts of the planet are gone.
// Here a saved octree holds none: each such leaf is written as a node over 8 provider leaves one LOD down, until they are
// LOD 15, the split MyOctreeStorage itself does before it writes into a leaf. Leaves at the storage origin stay, they read
// from offset 0 whatever LOD they get, so an unedited planet is written as vanilla writes it. Only the levels of LOD 16+ are
// split: nodes further down at the storage origin would make the vanilla ReadRange fill whole reads with one value.
// A loaded octree is split in place before anyone else can reach it (see MyStorageBaseLoadPatch), so its saves write it as
// it is. The game makes new such leaves while it runs, when a write enters a provider leaf of LOD 17+ or a revert merges a
// cell back. SaveInternal only reads the octree, under the shared storage lock, so those are split on a copy at every save
// until the next load.
internal static class OctreeSave
{
    // The storage SaveInternal is writing and the trees it writes for it, set around each call (see
    // MyOctreeStorageSavePatch). No storage where neither tree has misplaced leaves, the storage's own trees then.
    [ThreadStatic]
    private static MyOctreeStorage _storage;

    [ThreadStatic]
    private static Octree _content, _material;

    public static void Begin(MyOctreeStorage storage)
    {
        var content = Octree.Content(storage);
        var material = Octree.Material(storage);
        var splitContent = Split(content, storage.DataProvider, MyStorageDataTypeEnum.Content);
        var splitMaterial = Split(material, storage.DataProvider, MyStorageDataTypeEnum.Material);
        if (splitContent == null && splitMaterial == null)
            return;

        _storage = storage;
        _content = splitContent ?? content;
        _material = splitMaterial ?? material;
    }

    public static void End()
    {
        _storage = null;
        _content = _material = default;
    }

    // The dictionaries SaveInternal writes in place of the storage's own
    public static Nodes ContentNodes(MyOctreeStorage storage) => storage == _storage ? _content.Nodes : storage.m_contentNodes;

    public static Nodes MaterialNodes(MyOctreeStorage storage) => storage == _storage ? _material.Nodes : storage.m_materialNodes;

    public static Leaves ContentLeaves(MyOctreeStorage storage) => storage == _storage ? _content.Leaves : storage.m_contentLeaves;

    public static Leaves MaterialLeaves(MyOctreeStorage storage) => storage == _storage ? _material.Leaves : storage.m_materialLeaves;

    // A storage just loaded, which no one else can reach yet: its misplaced leaves are split in place, those at the storage
    // origin stay and get their true cell. Both are found by the tree structure, the keys lost their high LOD bits. True
    // where leaves were split, the loaded bytes then no longer match the octree.
    public static bool SplitLoaded(MyOctreeStorage storage)
    {
        var content = SplitLoaded(Octree.Content(storage), storage.DataProvider, MyStorageDataTypeEnum.Content);
        var material = SplitLoaded(Octree.Material(storage), storage.DataProvider, MyStorageDataTypeEnum.Material);
        return content || material;
    }

    private static bool SplitLoaded(Octree tree, IMyStorageDataProvider provider, MyStorageDataTypeEnum type)
    {
        var misplaced = new List<MyCellCoord>();
        foreach (var cell in tree.TruncatedLeaves())
        {
            if (cell.CoordInLod != Vector3I.Zero)
                misplaced.Add(cell);
            else
                ((MyProviderLeaf)tree.Leaves[cell.PackId64()]).m_cell = new MyCellCoord(cell.Lod + 4, cell.CoordInLod);
        }

        SplitCells(tree, misplaced, provider, type);
        return misplaced.Count > 0;
    }

    // The provider leaves of LOD 16+ but those at the storage origin
    private static List<MyCellCoord> Misplaced(Octree tree) => tree.TruncatedLeaves().FindAll(cell => cell.CoordInLod != Vector3I.Zero);

    // A copy of the tree with its misplaced leaves split, null where it has none
    private static Octree? Split(Octree tree, IMyStorageDataProvider provider, MyStorageDataTypeEnum type)
    {
        var misplaced = Misplaced(tree);
        if (misplaced.Count == 0)
            return null;

        var split = tree.Copy();
        SplitCells(split, misplaced, provider, type);
        return split;
    }

    // Each cell, a provider leaf of the tree, replaced by its split
    private static void SplitCells(Octree tree, List<MyCellCoord> cells, IMyStorageDataProvider provider, MyStorageDataTypeEnum type)
    {
        foreach (var cell in cells)
        {
            tree.Leaves.Remove(cell.PackId64());
            SplitCell(tree, cell, provider, type);
        }
    }

    // The cell, a provider leaf, as a node over 8 provider leaves, those of LOD 16+ split again. Keys as MyOctreeStorage
    // makes them: a leaf by its own LOD, a node by the LOD of its children.
    private static void SplitCell(Octree tree, MyCellCoord cell, IMyStorageDataProvider provider, MyStorageDataTypeEnum type)
    {
        MyOctreeNode node = default;
        for (var i = 0; i < 8; i++)
        {
            MyOctreeStorage.ComputeChildCoord(i, out var offset);
            var child = new MyCellCoord(cell.Lod - 1, cell.CoordInLod * 2 + offset);

            // A provider leaf takes its cell in voxel LODs, 4 above the leaf LOD of the key
            var voxelCell = new MyCellCoord(child.Lod + 4, child.CoordInLod);
            IMyOctreeLeafNode leaf = new MyProviderLeaf(provider, type, ref voxelCell);
            node.SetData(i, leaf.GetFilteredValue());

            if (child.Lod >= Octree.FirstTruncatedLod)
                SplitCell(tree, child, provider, type);
            else
                tree.Leaves[child.PackId64()] = leaf;
        }

        node.SetChildren();
        tree.Nodes[new MyCellCoord(cell.Lod - 1, cell.CoordInLod).PackId64()] = node;
    }
}
