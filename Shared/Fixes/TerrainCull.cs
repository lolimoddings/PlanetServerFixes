using System;
using Sandbox.Engine.Voxels;
using Sandbox.Engine.Voxels.Planet;
using Sandbox.Game.Entities;
using VRage.Voxels;
using VRageMath;

namespace Shared.Fixes;

// Terrain culls where the game's box tests answer Intersects for boxes past the terrain (see HeightmapBounds): there the
// voxel physics computes every cell around ships flying over the terrain and sets up physics sectors in the air, raycasts
// and edits compute every voxel they read. Only those answers change; the game's others stay, also where its tree misjudges
// the terrain, so the terrain stays as the clients build it.
// The native terrain function (VrPlanetShape.ReadContentRange) culls each voxel by the patch of its heightmap cell: a voxel
// more than its own size above the highest Bezier control point of the patch is air, more than that below the lowest is
// solid, before the detail map and the slope are applied. Here a box is air or solid only where every voxel in it is past
// those bounds, so filling it at once gives the bytes the voxels would get one by one.
internal static class TerrainCull
{
    // The per-voxel cull is float math, these keep the culls here on its safe side. Its texture coordinates are a few float
    // steps of 1 off (2^-20 of the face here); its distances from the planet center a few float steps of themselves (2^-20 of
    // the outer radius here, 8 steps); its control points a few float steps of 1 (one heightmap unit here).
    private const double TexcoordError = 1.0 / (1 << 20);
    private const double DistanceError = 1.0 / (1 << 20);
    private const double ControlPointError = HeightmapBounds.Unit / 65535;

    // MyPlanetShapeProvider.ReadContentRange tests the box of the voxels it reads, inflated by the voxel size, and fills it
    // with air or solid unless the test answers Intersects. Then it computes every voxel, projected to boxFace. Requests with
    // ContentChecked get flags instead of voxels from a fill, detectOnly ones no voxels at all: those stay the game's.
    public static ContainmentType ReadContentBox(MyPlanetShapeProvider shape, ref BoundingBox box, float lodVoxelSize, out int boxFace, ref MyVoxelDataRequest req, bool detectOnly)
    {
        var result = shape.IntersectBoundingBoxInternal(ref box, lodVoxelSize, out boxFace);
        if (result != ContainmentType.Intersects || boxFace < 0 || detectOnly || req.RequestFlags.HasFlags(MyVoxelRequestFlags.ContentChecked))
            return result;

        // The voxels as ReadContentRange places them, relative to the planet center
        Vector3D translation = shape.m_translation;
        var min = new Vector3D(req.MinInLod) * lodVoxelSize - translation;
        var max = new Vector3D(req.MaxInLod) * lodVoxelSize - translation;
        return Classify(shape, boxFace, min, max, lodVoxelSize);
    }

    // MyOctreeStorage.IntersectInternal answered Intersects, passed on from a planet's data provider wherever the box reaches
    // untouched terrain. Most callers only skip work on the other answers; spawn placement goes by it, on the server only:
    // MyPlanet.CorrectSpawnLocation2 finds clear space where the game finds none or only higher up, CorrectSpawnLocation keeps
    // clear positions the game moves down to the ground.
    // The callers read the box at the LOD they pass, or for overlap tests at the coarsest LOD keeping it within 512 voxels
    // per axis (MyVoxelBase.OverlapsSphereLocal), which also covers the physics of a planet sector (1024 voxels, LOD 0 and
    // 1). The voxel physics reads a cell from one voxel before it to two after it, so the voxels up to two around the box
    // have to be past the bounds as well, and untouched: edits next to the box show in the cells reading them.
    public static ContainmentType Intersect(MyOctreeStorage storage, BoundingBoxI box, int lod, bool exhaustiveContainmentCheck)
    {
        if (storage.DataProvider is not MyPlanetStorageProvider { Shape: { } shape })
            return ContainmentType.Intersects;

        var readLod = Math.Max(lod, MyVoxelBase.GetOverlapTestLod(box.Max - box.Min + 1));
        if (readLod > 20 || 1 << readLod >= shape.m_pixelSize)
            return ContainmentType.Intersects;

        var voxel = 1 << readLod;
        var voxelMin = box.Min - 2 * voxel;
        var voxelMax = box.Max + 2 * voxel;
        Vector3D translation = shape.m_translation;
        var min = new Vector3D(voxelMin) - translation;
        var max = new Vector3D(voxelMax) - translation;
        var face = Face(min, max);
        if (face < 0)
            return ContainmentType.Intersects;

        var result = Classify(shape, face, min, max, voxel);
        var limit = storage.Size - 1;
        if (result == ContainmentType.Intersects || !Octree.Content(storage).Untouched(Vector3I.Clamp(voxelMin, Vector3I.Zero, limit), Vector3I.Clamp(voxelMax, Vector3I.Zero, limit)))
            return ContainmentType.Intersects;

        // The storage answers Intersects for solid boxes to exhaustive checks
        return result == ContainmentType.Contains && exhaustiveContainmentCheck ? ContainmentType.Intersects : result;
    }

    // The voxels of the given size at the positions from min to max (relative to the planet center), projected to the face
    private static ContainmentType Classify(MyPlanetShapeProvider shape, int face, Vector3D min, Vector3D max, double voxel)
    {
        // Voxels of a heightmap pixel and larger sample it bilinearly, without the cull
        if (voxel >= shape.m_pixelSize || !(shape.m_heightRatio > 0) || shape.m_heightmap is not { } map || !HeightmapBounds.TryGet(map, face, out var bounds))
            return ContainmentType.Intersects;

        // A voxel samples the patch of cell floor(texcoord * (size - 1)). Over a box within the face a texture coordinate is a
        // ratio of linear functions with a positive denominator, so its extremes are at the corners.
        double u0 = double.MaxValue, u1 = double.MinValue, v0 = double.MaxValue, v1 = double.MinValue;
        for (var i = 0; i < 8; i++)
        {
            var x = (i & 1) == 0 ? min.X : max.X;
            var y = (i & 2) == 0 ? min.Y : max.Y;
            var z = (i & 4) == 0 ? min.Z : max.Z;
            HeightmapSurface.ProjectToFace(x, y, z, face, out var u, out var v);
            u0 = Math.Min(u0, u);
            u1 = Math.Max(u1, u);
            v0 = Math.Min(v0, v);
            v1 = Math.Max(v1, v);
        }

        // Cells from 0 to size - 2, the last one of a row or column ends at the face edge
        var scale = (double)shape.m_mapResolutionMinusOne;
        var slack = scale * TexcoordError;
        var x0 = (int)Math.Floor(u0 * scale - slack);
        var x1 = (int)Math.Floor(u1 * scale + slack);
        var y0 = (int)Math.Floor(v0 * scale - slack);
        var y1 = (int)Math.Floor(v1 * scale + slack);
        if (x0 < 0 || y0 < 0 || x1 >= shape.m_mapResolutionMinusOne || y1 >= shape.m_mapResolutionMinusOne)
            return ContainmentType.Intersects;

        // The patches are heights above InnerRadius, a voxel is culled more than its size away from them
        var near = Vector3D.Clamp(Vector3D.Zero, min, max).Length();
        var far = Vector3D.Max(Vector3D.Abs(min), Vector3D.Abs(max)).Length();
        var units = HeightmapBounds.Unit / shape.m_heightRatio;
        var margin = voxel + shape.OuterRadius * DistanceError;
        var ceiling = (near - shape.InnerRadius - margin) * units - ControlPointError;
        var floor = (far - shape.InnerRadius + margin) * units + ControlPointError;
        return bounds.Classify(x0, y0, x1, y1, ceiling, floor);
    }

    // The face whose region holds the box with room on every side, -1 where none does. Every voxel within it is on that
    // face then, whether it is projected to the face a read passes or to its own one.
    private static int Face(Vector3D min, Vector3D max)
    {
        var center = (min + max) * 0.5;
        var face = HeightmapSurface.FaceOf(center.X, center.Y, center.Z);
        for (var i = 0; i < 8; i++)
        {
            var corner = new Vector3D((i & 1) == 0 ? min.X : max.X, (i & 2) == 0 ? min.Y : max.Y, (i & 4) == 0 ? min.Z : max.Z);
            if (!OnFace(corner, face))
                return -1;
        }

        return face;
    }

    // Whether the point is within the region of the face, off its edges: the coordinate along the face normal is larger than
    // the other two
    private static bool OnFace(Vector3D p, int face) =>
        face switch
        {
            2 => p.X > Math.Abs(p.Y) && p.X > Math.Abs(p.Z),
            3 => -p.X > Math.Abs(p.Y) && -p.X > Math.Abs(p.Z),
            4 => p.Y > Math.Abs(p.X) && p.Y > Math.Abs(p.Z),
            5 => -p.Y > Math.Abs(p.X) && -p.Y > Math.Abs(p.Z),
            1 => p.Z > Math.Abs(p.X) && p.Z > Math.Abs(p.Y),
            _ => -p.Z > Math.Abs(p.X) && -p.Z > Math.Abs(p.Y),
        };
}
