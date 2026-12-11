using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Sandbox.Engine.Voxels.Planet;
using VRageMath;

namespace Shared.Fixes;

// Bounds of the terrain of a heightmap face, kept by its heightmap (see TerrainCull). The game builds its pruning tree only at
// 8 * 4^k pixels (512, 2048, 8192); other sizes (1024 and 4096 are common on modded planets) get none, the log says "Cannot
// build prunning tree", and the terrain queries take every box and line within the hill range for touching the terrain.
// With a tree they go by the pixels: QueryHeight takes the pixels around a small box, widened above and below by one and a
// half times their spread, and on wide pixels takes boxes hundreds of meters above the ground for touching the terrain.
// Where the game builds no tree, none is built here either: vanilla clients have none, and a tree would switch on these
// approximate queries (the Catmull-Rom patches overshoot the pixels, QueryLine walks the pixels the same way, GetBounds reads
// the tree), so the server would no longer build and query the terrain the way the clients do.
// The bounds are the lowest and highest Bezier control points of the cell patches, which a patch lies within. They are the
// bounds the native terrain function culls each voxel by (MyPlanetShapeProvider.CalculateCacheCell computes them in float),
// here as exact integers.
internal sealed class HeightmapBounds
{
    // Control points are kept 36 times larger than the pixels, as exact integers (see Patches): one 0..1 heightmap value is
    // this many units
    public const double Unit = 36 * 65535.0;

    // Ranges of up to this many cells are bounded cell by cell, larger ones by blocks
    private const int MaxCells = 64;

    // Block rows one worker sweeps in a run. A run computes again the cell row it shares with the run before, and the pixel
    // rows above it.
    private const int BlockRowsPerRun = 8;

    // The heightmaps planets use and the bounds of their faces: written when planets load and unload, read by the terrain
    // queries of many threads. Readers scan it without a lock, writers replace the whole array, which is never changed once
    // published, so a lookup is a few reference comparisons, one per planet type loaded. A ConditionalWeakTable keyed by face
    // takes one lock shared by all threads on .NET Framework, which capped the terrain queries of all threads together, and on
    // .NET it reads the face's hash code and a GC handle through calls into the runtime.
    private static volatile Entry[] _maps = [];

    // One build at a time: a heightmap shared by planets loading in parallel is built once, and a build uses all cores
    private static readonly object BuildLock = new();

    // Replacing the array is brief, removals do not wait for a build
    private static readonly object WriteLock = new();

    private readonly MyHeightmapFace face;

    // Cells per axis of a block of level 0, which has at most 1024 blocks per axis (8 MiB per face, 10.7 MiB with the coarser levels)
    private readonly int blockSize;

    // Level 0 holds the blocks, every level up merges 2x2 blocks of the one below, up to a single block. Block j of a level
    // covers the blocks j << level to ((j + 1) << level) - 1 of level 0.
    private readonly Bounds[][] levels;

    // Blocks per axis of each level
    private readonly int[] sizes;

    private HeightmapBounds(MyHeightmapFace face)
    {
        this.face = face;
        blockSize = Math.Max(8, (face.Resolution + 1023) / 1024);

        var levelList = new List<Bounds[]>();
        var sizeList = new List<int>();
        var size = Math.Max(1, (face.Resolution - 1 + blockSize - 2) / blockSize);
        var level = Blocks(face, blockSize, size);
        while (true)
        {
            levelList.Add(level);
            sizeList.Add(size);
            if (size == 1)
                break;

            var coarse = (size + 1) / 2;
            level = Merge(level, size, coarse);
            size = coarse;
        }

        levels = levelList.ToArray();
        sizes = sizeList.ToArray();
    }

    // When a planet takes its heightmap, before its terrain queries: the faces are finished then, with their borders and
    // corners, and with the trees of the game and of other plugins. None for MyHeightmapFace.Default, the flat face every
    // face of a heightmap that failed to load is, shared by all of those: the game's test of a flat face is as tight as
    // bounds would be.
    public static void Build(MyHeightCubemap map)
    {
        lock (BuildLock)
        {
            if (Array.Exists(_maps, entry => entry.Map == map))
                return;

            var faces = map.Faces;
            var bounds = new HeightmapBounds[faces.Length];
            var any = false;
            for (var i = 0; i < faces.Length; i++)
            {
                if (faces[i].IsPersistent)
                    continue;

                bounds[i] = new HeightmapBounds(faces[i]);
                any = true;
            }

            if (!any)
                return;

            lock (WriteLock)
                _maps = [.. _maps, new Entry(map, bounds)];
        }
    }

    // A face is disposed with its heightmap: the last planet using it closed, the session unloaded, or the heightmap lost a
    // load of it running in parallel. The heightmap leaves with its first face, the array would keep it alive otherwise.
    public static void Remove(MyHeightmapFace face)
    {
        // ReSharper disable once InconsistentlySynchronizedField
        if (!Array.Exists(_maps, entry => Holds(entry, face)))
            return;

        lock (WriteLock)
            _maps = Array.FindAll(_maps, entry => !Holds(entry, face));
    }

    // The bounds of a face of the heightmap, at every terrain query
    public static bool TryGet(MyHeightCubemap map, int face, out HeightmapBounds bounds)
    {
        // ReSharper disable once InconsistentlySynchronizedField
        foreach (var entry in _maps)
        {
            if (entry.Map != map) continue;
            bounds = entry.Faces[face];
            return bounds != null;
        }

        bounds = null;
        return false;
    }

    // A face belongs to one heightmap, MyHeightmapFace.Default has no bounds
    private static bool Holds(Entry entry, MyHeightmapFace face) => Array.Exists(entry.Faces, bounds => bounds?.face == face);

    // Whether the patches of the cells x0 to x1, y0 to y1 all lie below ceiling (Disjoint), all above floor (Contains), or
    // neither (Intersects), both in control point units. Large ranges are checked by the blocks of the finest level that
    // spans them with at most 4x4.
    public ContainmentType Classify(int x0, int y0, int x1, int y1, double ceiling, double floor)
    {
        var limits = new Limits(ceiling, floor);
        if ((x1 - x0 + 1) * (y1 - y0 + 1) <= MaxCells)
        {
            for (var y = y0; y <= y1 && limits.Open; y++)
            {
                for (var x = x0; x <= x1 && limits.Open; x++)
                    limits.Check(Cell(x, y));
            }

            return limits.Result;
        }

        // Cell x is in block x / blockSize, the last cell also in the last block when the blocks end on it
        var last = sizes[0] - 1;
        int bx0 = Math.Min(x0 / blockSize, last), bx1 = Math.Min(x1 / blockSize, last);
        int by0 = Math.Min(y0 / blockSize, last), by1 = Math.Min(y1 / blockSize, last);
        var level = 0;
        for (; bx1 - bx0 > 3 || by1 - by0 > 3; level++)
        {
            bx0 >>= 1;
            bx1 >>= 1;
            by0 >>= 1;
            by1 >>= 1;
        }

        var blocks = levels[level];
        var size = sizes[level];
        for (var y = by0; y <= by1 && limits.Open; y++)
        {
            for (var x = bx0; x <= bx1 && limits.Open; x++)
                limits.Check(blocks[y * size + x]);
        }

        return limits.Result;
    }

    // The 16 control points of the patch of cell (x, y), which reads pixel columns x - 1 to x + 2 of pixel rows y - 1 to
    // y + 2. Each pixel row gives its segment's 4 control points 6 times larger (see Patches), each column of those the 4
    // control points of the patch, 36 times larger.
    private unsafe Bounds Cell(int x, int y)
    {
        // Pixel (x, y) is at (y + 1) * stride + x + 1
        var stride = face.RowStride;
        var pixel = face.Data + y * stride + x;
        var rows = stackalloc int[16];
        for (var j = 0; j < 16; j += 4, pixel += stride)
        {
            int p0 = pixel[0], p1 = pixel[1], p2 = pixel[2], p3 = pixel[3];
            rows[j] = 6 * p1;
            rows[j + 1] = 6 * p1 + p2 - p0;
            rows[j + 2] = 6 * p2 + p1 - p3;
            rows[j + 3] = 6 * p2;
        }

        var bounds = Bounds.Empty;
        for (var k = 0; k < 4; k++)
        {
            int q0 = rows[k], q1 = rows[k + 4], q2 = rows[k + 8], q3 = rows[k + 12];
            bounds.Add(6 * q1);
            bounds.Add(6 * q1 + q2 - q0);
            bounds.Add(6 * q2 + q1 - q3);
            bounds.Add(6 * q2);
        }

        return bounds;
    }

    // Block i spans the cells i * blockSize to (i + 1) * blockSize, the cell it ends on being the first of the next one,
    // the last block ends on the last cell. There are enough blocks for that last one to span two cells at least.
    private static Bounds[] Blocks(MyHeightmapFace face, int blockSize, int size)
    {
        var cells = face.Resolution - 1;
        var first = new int[size];
        var last = new int[size];
        for (var i = 0; i < size; i++)
        {
            first[i] = i * blockSize;
            last[i] = Math.Min((i + 1) * blockSize, cells - 1);
        }

        // Out of memory is the only way the build can fail, and this is its one big allocation. Not caught, the game's
        // planet loading lets out of memory through as well.
        var blocks = new Bounds[size * size];

        // Runs of block rows, each swept from top to bottom by one worker, which writes only their blocks
        var runs = (size + BlockRowsPerRun - 1) / BlockRowsPerRun;
        Parallel.For(0, runs, () => new Patches(face, first, last, blocks), (run, _, patches) =>
        {
            patches.Sweep(run * BlockRowsPerRun, Math.Min((run + 1) * BlockRowsPerRun, size));
            return patches;
        }, _ => { });

        return blocks;
    }

    // Each block of the next level up covers 2x2 blocks of this one
    private static Bounds[] Merge(Bounds[] fine, int size, int coarseSize)
    {
        var coarse = new Bounds[coarseSize * coarseSize];
        for (var i = 0; i < coarse.Length; i++)
            coarse[i] = Bounds.Empty;

        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
                coarse[(y >> 1) * coarseSize + (x >> 1)].Add(fine[y * size + x]);
        }

        return coarse;
    }

    // Without branches: which control point is the lowest is close to a coin toss, and Math.Min branches in loops.
    // Both values stay within +-2^29 (see Bounds.Empty), the difference does not overflow.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Min(int a, int b)
    {
        var d = a - b;
        return b + (d & (d >> 31));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Max(int a, int b)
    {
        var d = a - b;
        return a - (d & (d >> 31));
    }

    // Lowest and highest control point of some patches
    private struct Bounds
    {
        // Past every control point, which stay within +-4 million, and close enough for Min and Max not to overflow
        public static readonly Bounds Empty = new() { Low = 1 << 29, High = -(1 << 29) };

        public int Low;
        public int High;

        public void Add(int point)
        {
            Low = Min(Low, point);
            High = Max(High, point);
        }

        public void Add(Bounds other)
        {
            Low = Min(Low, other.Low);
            High = Max(High, other.High);
        }
    }

    // A classification in progress: whether all patches so far are below the ceiling, and whether all are above the floor
    private struct Limits(double ceiling, double floor)
    {
        private bool below = true;
        private bool above = true;

        public bool Open => below || above;

        public ContainmentType Result => below ? ContainmentType.Disjoint : above ? ContainmentType.Contains : ContainmentType.Intersects;

        public void Check(Bounds bounds)
        {
            below &= bounds.High < ceiling;
            above &= bounds.Low > floor;
        }
    }

    // A heightmap and the bounds of its faces by face index
    private readonly struct Entry(MyHeightCubemap map, HeightmapBounds[] faces)
    {
        public readonly MyHeightCubemap Map = map;
        public readonly HeightmapBounds[] Faces = faces;
    }

    // Bezier control points of the cell patches, for one worker thread. The Catmull-Rom segment through p0 to p3, with the
    // game's tension of 0.5, has the control points p1, p1 + (p2 - p0) / 6, p2 - (p3 - p1) / 6 and p2, and a patch has those
    // of the columns through the control points of its rows. Every step is kept 6 times larger, as exact integers.
    // The ends of a column segment are on pixel rows, so the bottom ends of a cell row are the top ends of the next one:
    // a cell row adds the top ends and the inner points of its segments, the last cell row of a block row the bottom ends too.
    private sealed unsafe class Patches
    {
        private readonly MyHeightmapFace face;
        private readonly int[] first;
        private readonly int[] last;
        private readonly Bounds[] blocks;
        private readonly int cells;
        private readonly int width;

        // The 4 pixel rows the patches of a cell row read, at row & 3, each as 3 runs of width values: 6 times every
        // pixel, then the row control points 6 p1 + p2 - p0 and 6 p2 + p1 - p3 of every cell
        private readonly int[] rows;

        // The block row being swept, and the cell row it shares with the next one
        private Extremes current;
        private Extremes shared;

        public Patches(MyHeightmapFace face, int[] first, int[] last, Bounds[] blocks)
        {
            this.face = face;
            this.first = first;
            this.last = last;
            this.blocks = blocks;
            width = face.Resolution;
            cells = width - 1;
            rows = new int[4 * 3 * width];
            current = new Extremes(width);
            shared = new Extremes(width);
        }

        // Block rows start to end - 1, whose patches read pixel rows first[start] - 1 to last[end - 1] + 2 and columns -1
        // to size. Data holds exactly those rows and columns (the borders are the edges of the neighbouring faces), so
        // every read is inside it.
        public void Sweep(int start, int end)
        {
            var y = first[start];
            Row(y - 1);
            Row(y);
            Row(y + 1);
            current.Reset();
            for (var blockRow = start; blockRow < end; blockRow++)
            {
                for (; y < last[blockRow]; y++)
                {
                    Row(y + 2);
                    Fold(y, current);
                }

                // The last cell row with the bottom ends, on its own: the next block row starts from it
                Row(y + 2);
                shared.Reset();
                Fold(y, shared);
                FoldEnds(y + 1, shared);
                current.Merge(shared);
                for (var x = 0; x < first.Length; x++)
                    blocks[blockRow * first.Length + x] = current.Block(first[x], last[x]);

                (current, shared) = (shared, current);
                y++;
            }
        }

        // Pixel row y, from -1 to size. Pixel (x, y) is at (y + 1) * stride + x + 1.
        private void Row(int y)
        {
            var row = face.Data + (y + 1) * face.RowStride + 1;
            fixed (int* pixel = &rows[(y & 3) * 3 * width])
            {
                int* inner1 = pixel + width, inner2 = inner1 + width;
                for (var x = 0; x <= cells; x++)
                    pixel[x] = 6 * row[x];

                for (var x = 0; x < cells; x++)
                {
                    inner1[x] = pixel[x] + row[x + 1] - row[x - 1];
                    inner2[x] = pixel[x + 1] + row[x] - row[x + 2];
                }
            }
        }

        // Folds cell row y, between pixel rows y and y + 1, into e: its column segments but their bottom ends
        private void Fold(int y, Extremes e)
        {
            fixed (int* all = rows, pixelLow = e.PixelMin, pixelHigh = e.PixelMax, innerLow = e.InnerMin, innerHigh = e.InnerMax)
            {
                int* r0 = all + ((y - 1) & 3) * 3 * width, r1 = all + (y & 3) * 3 * width;
                int* r2 = all + ((y + 1) & 3) * 3 * width, r3 = all + ((y + 2) & 3) * 3 * width;
                for (var x = 0; x < width; x++)
                    Segment(r0[x], r1[x], r2[x], r3[x], ref pixelLow[x], ref pixelHigh[x]);

                for (var x = 0; x < cells; x++)
                {
                    int i = x + width, j = i + width;
                    int low = innerLow[x], high = innerHigh[x];
                    Segment(r0[i], r1[i], r2[i], r3[i], ref low, ref high);
                    Segment(r0[j], r1[j], r2[j], r3[j], ref low, ref high);
                    innerLow[x] = low;
                    innerHigh[x] = high;
                }
            }
        }

        // Folds the ends of the column segments on pixel row y into e
        private void FoldEnds(int y, Extremes e)
        {
            fixed (int* pixel = &rows[(y & 3) * 3 * width], pixelLow = e.PixelMin, pixelHigh = e.PixelMax, innerLow = e.InnerMin, innerHigh = e.InnerMax)
            {
                int* inner1 = pixel + width, inner2 = inner1 + width;
                for (var x = 0; x < width; x++)
                {
                    var end = 6 * pixel[x];
                    pixelLow[x] = Min(pixelLow[x], end);
                    pixelHigh[x] = Max(pixelHigh[x], end);
                }

                for (var x = 0; x < cells; x++)
                {
                    int a = 6 * inner1[x], b = 6 * inner2[x];
                    innerLow[x] = Min(innerLow[x], Min(a, b));
                    innerHigh[x] = Max(innerHigh[x], Max(a, b));
                }
            }
        }

        // Folds the control points of the segment through p0 to p3 but its bottom end, 6 times larger, into low and high
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Segment(int p0, int p1, int p2, int p3, ref int low, ref int high)
        {
            var c0 = 6 * p1;
            int c1 = c0 + p2 - p0, c2 = 6 * p2 + p1 - p3;
            low = Min(low, Min(c0, Min(c1, c2)));
            high = Max(high, Max(c0, Max(c1, c2)));
        }
    }

    // Lowest and highest control point over some cell rows, of the segments down every pixel column, which the cells on
    // both sides of it share, and of the two inner segments of every cell
    private sealed class Extremes(int width)
    {
        public readonly int[] PixelMin = new int[width];
        public readonly int[] PixelMax = new int[width];
        public readonly int[] InnerMin = new int[width - 1];
        public readonly int[] InnerMax = new int[width - 1];

        public void Reset()
        {
            Reset(PixelMin, PixelMax);
            Reset(InnerMin, InnerMax);
        }

        public void Merge(Extremes other)
        {
            Merge(PixelMin, PixelMax, other.PixelMin, other.PixelMax);
            Merge(InnerMin, InnerMax, other.InnerMin, other.InnerMax);
        }

        // The block of the cells from first to last: they read pixel columns first to last + 1
        public Bounds Block(int first, int last)
        {
            var bounds = Bounds.Empty;
            for (var x = first; x <= last + 1; x++)
                bounds.Add(new Bounds { Low = PixelMin[x], High = PixelMax[x] });

            for (var x = first; x <= last; x++)
                bounds.Add(new Bounds { Low = InnerMin[x], High = InnerMax[x] });

            return bounds;
        }

        private static void Reset(int[] min, int[] max)
        {
            for (var i = 0; i < min.Length; i++)
            {
                min[i] = Bounds.Empty.Low;
                max[i] = Bounds.Empty.High;
            }
        }

        private static void Merge(int[] min, int[] max, int[] otherMin, int[] otherMax)
        {
            for (var i = 0; i < min.Length; i++)
            {
                min[i] = Min(min[i], otherMin[i]);
                max[i] = Max(max[i], otherMax[i]);
            }
        }
    }
}
