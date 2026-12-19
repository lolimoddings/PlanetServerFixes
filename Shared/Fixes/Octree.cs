global using Leaves = System.Collections.Generic.Dictionary<ulong, Sandbox.Engine.Voxels.IMyOctreeLeafNode>;
global using Nodes = System.Collections.Generic.Dictionary<ulong, Sandbox.Engine.Voxels.MyOctreeNode>;
using System;
using System.Collections.Generic;
using Sandbox.Engine.Voxels;
using Sandbox.Game.Entities;
using VRage.Voxels;
using VRageMath;

namespace Shared.Fixes;

// One of the two trees of a MyOctreeStorage, content or material: its nodes and leaves by the keys of MyCellCoord.PackId64.
// That keeps 4 bits of the LOD, so the keys of cells of leaf LOD 16 and up, the top of the octree of a storage of 2^20+
// voxels, drop their high LOD bits. Lookups use the same keys, so apart from the storage corner (see MyStorageBasePatch)
// only what rebuilds a cell from its key goes wrong.
internal readonly struct Octree(Nodes nodes, Leaves leaves, int height)
{
    // Leaf LODs whose keys lose bits
    public const int FirstTruncatedLod = 16;

    // Storage coordinates .NET Framework and .NET convert to the same int: past the int range and for NaN the former gives
    // int.MinValue, the latter the nearest int and 0
    private const double MaxCoordinate = 1 << 30;

    // The cells Untouched has yet to visit, a stack per thread (see Untouched)
    [ThreadStatic]
    private static Stack<MyCellCoord> _cellsToVisit;

    public Nodes Nodes => nodes;

    public Leaves Leaves => leaves;

    public static Octree Content(MyOctreeStorage storage) => new(storage.m_contentNodes, storage.m_contentLeaves, storage.m_treeHeight);

    public static Octree Material(MyOctreeStorage storage) => new(storage.m_materialNodes, storage.m_materialLeaves, storage.m_treeHeight);

    public Octree Copy() => new(new Nodes(nodes), new Leaves(leaves), height);

    // Whether a voxel range of the storage reaches the corner where writes create cells sharing their keys with the top of the
    // tree (see MyStorageBasePatch). A write creates those cells when it enters their parents, the cells of leaf LOD
    // height - 15 at the storage origin, 16 << (height - 15) voxels wide.
    public static bool ReachesCorner(MyOctreeStorage storage, Vector3I min, Vector3I max)
    {
        var height = storage.m_treeHeight;
        if (height < FirstTruncatedLod)
            return false;

        var corner = 16 << (height - FirstTruncatedLod + 1);
        return min.X < corner && min.Y < corner && min.Z < corner && max is { X: >= 0, Y: >= 0, Z: >= 0 };
    }

    // Whether the voxels a client writes for a box of the voxel map reach the corner, for the requests the server has clients
    // replay (see MyVoxelBaseAreaPatch and MyVoxelBaseCutoutPatch). The box is in voxels of the storage before rounding, as
    // MyVoxelGenerator computes it for the operation. It rounds it out to voxels and clamps them into the storage, the same
    // in LocalAABBToVoxelStorageMinMax and WorldAABBToVoxelStorageMinMax for a root voxel map, which has no storage offset
    // (only MyVoxelPhysics has one): a box past a low face of the storage writes the voxels on that face. Cuts write one voxel
    // more around (CutOutShape, CutOutShapeWithProperties).
    public static bool ReachesCorner(MyVoxelBase voxel, BoundingBoxD box)
    {
        // No corner below the height where the keys lose bits, the requests stay the game's
        if (voxel.Storage is not MyOctreeStorage storage || storage.m_treeHeight < FirstTruncatedLod)
            return false;

        // Clients round a box out of the int range to voxels the server cannot tell
        if (!WithinIntRange(box.Min) || !WithinIntRange(box.Max))
            return true;

        MyVoxelGenerator.LocalAABBToVoxelStorageMinMax(voxel, ref box, out var min, out var max);
        return ReachesCorner(storage, min - 1, max + 1);
    }

    // NaN fails the comparisons
    private static bool WithinIntRange(Vector3D v) => Math.Abs(v.X) < MaxCoordinate && Math.Abs(v.Y) < MaxCoordinate && Math.Abs(v.Z) < MaxCoordinate;

    // The provider leaves of LOD 16+ (cells the data provider fills, untouched terrain) with their true LOD, found from the
    // root like MyOctreeStorage.ReadRange finds cells: a leaf first, otherwise a node with its children. The walk ends at
    // LOD 16, the keys further down keep all their bits.
    public List<MyCellCoord> TruncatedLeaves()
    {
        var truncated = new List<MyCellCoord>();
        var stack = new Stack<MyCellCoord>();
        stack.Push(new MyCellCoord(height, Vector3I.Zero));
        while (stack.Count > 0)
        {
            var cell = stack.Pop();
            if (leaves.TryGetValue(cell.PackId64(), out var leaf))
            {
                if (cell.Lod >= FirstTruncatedLod && leaf is MyProviderLeaf)
                    truncated.Add(cell);
                continue;
            }

            if (cell.Lod <= FirstTruncatedLod || !nodes.TryGetValue(new MyCellCoord(cell.Lod - 1, cell.CoordInLod).PackId64(), out var node))
                continue;

            for (var i = 0; i < 8; i++)
            {
                if (!node.HasChild(i))
                    continue;

                MyOctreeStorage.ComputeChildCoord(i, out var offset);
                stack.Push(new MyCellCoord(cell.Lod - 1, cell.CoordInLod * 2 + offset));
            }
        }

        return truncated;
    }

    // Whether the voxel range (LOD 0, ends included, within the storage) holds untouched terrain only: every cell of the tree
    // it reaches a provider leaf, the cells MyOctreeStorage.IntersectInternal finds walking down from the root. Edits leave
    // other leaves there, or nodes holding the value of a child instead of the child.
    public bool Untouched(Vector3I min, Vector3I max) => Untouched(nodes, leaves, height, min, max);

    // Several threads query a storage at once (MyStorageBase.Intersect takes its lock shared): the game thread, the render
    // thread of clients, mods. So the stack of cells to visit is one per thread, which is faster than one on the stack of the
    // call like the game's (stackalloc, zeroed on every call, and the loop compiles slower even without that). The walk is
    // static, so the trees stay in registers: as an instance method of this struct it reads them through this at every cell.
    private static bool Untouched(Nodes nodes, Leaves leaves, int height, Vector3I min, Vector3I max)
    {
        var cells = _cellsToVisit ??= new Stack<MyCellCoord>();
        cells.Clear();
        cells.Push(new MyCellCoord(height, Vector3I.Zero));
        while (cells.Count > 0)
        {
            var cell = cells.Pop();

            // A node first: most cells on the way are, the chains from the root down to the edits. The game looks for a leaf
            // first, which misses at every node, a cache miss each once other work has run. In a storage with a data
            // provider (planets) a cell is never both: MyOctreeStorage removes the leaf before it makes the cell a node
            // (WriteRangeOps.Init) and the node before it makes the cell a leaf again (Traverse), SweepRangeOps.Init adds a
            // leaf only where there is no node. So this finds what the game finds. A cell of LOD 0 is a leaf, the key of a
            // node of it would have LOD -1, which packs as 15.
            if (cell.Lod == 0 || !nodes.TryGetValue(new MyCellCoord(cell.Lod - 1, cell.CoordInLod).PackId64(), out var node))
            {
                if (!leaves.TryGetValue(cell.PackId64(), out var leaf) || leaf is not MyProviderLeaf)
                    return false;

                continue;
            }

            // The children are cells of 8 << cell.Lod voxels. The range reaches those from max(first, 0) to min(last, 1) on
            // each axis, mostly one or two of the 8; child i is at (i & 1, i >> 1 & 1, i >> 2) (MyOctreeStorage.ComputeChildCoord).
            var shift = cell.Lod + 3;
            var origin = cell.CoordInLod * 2;
            var first = (min >> shift) - origin;
            var last = (max >> shift) - origin;
            int x0 = Math.Max(first.X, 0), x1 = Math.Min(last.X, 1);
            int y0 = Math.Max(first.Y, 0), y1 = Math.Min(last.Y, 1);
            int z0 = Math.Max(first.Z, 0), z1 = Math.Min(last.Z, 1);
            for (var z = z0; z <= z1; z++)
            {
                for (var y = y0; y <= y1; y++)
                {
                    for (var x = x0; x <= x1; x++)
                    {
                        if (!node.HasChild(x | y << 1 | z << 2))
                            return false;

                        cells.Push(new MyCellCoord(cell.Lod - 1, new Vector3I(origin.X + x, origin.Y + y, origin.Z + z)));
                    }
                }
            }
        }

        return true;
    }
}
