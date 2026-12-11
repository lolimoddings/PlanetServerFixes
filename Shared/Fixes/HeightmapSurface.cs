using System;
using Sandbox.Engine.Voxels.Planet;
using Sandbox.Game.Entities;
using VRageMath;

namespace Shared.Fixes;

// The heightmap surface of a planet (without the detail map), which the game's surface queries return: Surface elevation of
// scripts, AI blocks, drones, autopilot, sensors, and where respawn ships, stations, encounters, cargo drops and contracts
// are placed. All of these run on the server. The game converts the position relative to the planet center to float before
// it projects it, so near the ground of huge planets the height steps by the float spacing at the radius (0.125 m at 2000 km,
// 0.5 m at 6371 km), and by up to 4 m on slopes, where the float texture coordinates sample the heightmap off to the side.
// Here the positions, texture coordinates and pixel are double, the heightmap patch is the game's own. The terrain itself
// stays the game's: clients build it themselves.
internal static class HeightmapSurface
{
    // MyPlanet.GetClosestSurfacePointGlobal: the surface on the line from the planet center through position
    public static Vector3D ClosestPoint(MyPlanet planet, Vector3D position)
    {
        var center = planet.WorldMatrix.Translation;
        var local = position - center;
        var distance = local.Length();
        var shape = planet.Provider?.Shape;

        // The game returns the planet center as well without a provider, for an invalid position and for the center
        if (shape == null || !(distance > 0) || !local.IsValid())
            return center;

        return center + local * (Radius(shape, local) / distance);
    }

    // MyPlanetShapeProvider.GetDistanceToSurfaceCacheless with the position relative to the planet center in double
    public static double Distance(MyPlanetShapeProvider shape, Vector3D local)
    {
        var distance = local.Length();
        return distance > 0 && local.IsValid() ? distance - Radius(shape, local) : 0;
    }

    // Distance of the surface from the planet center in the direction of local
    private static double Radius(MyPlanetShapeProvider shape, Vector3D local)
    {
        // The shapes the game builds to measure planets have no heightmap, its queries return the radius there
        if (shape.m_heightmap == null)
            return shape.m_radius;

        var face = FaceOf(local.X, local.Y, local.Z);
        ProjectToFace(local.X, local.Y, local.Z, face, out var u, out var v);
        return shape.m_radius + (double)Height(shape, face, u, v);
    }

    // Height of the heightmap patch above the radius at a position on a face
    private static unsafe float Height(MyPlanetShapeProvider shape, int face, double u, double v)
    {
        Pixel(shape, u, v, out var x, out var y, out var s, out var t);

        // A cell of its own like GetValueForPositionCacheless: the coefficient cache is per thread, the queries come from
        // any thread. The patch is in heightmap units, float has the precision for that.
        MyPlanetShapeProvider.Cache.Cell cell = default;
        cell.Coord = new Vector3I(x, y, face);
        shape.CalculateCacheCell(shape.m_heightmap.Faces[face], &cell);
        return shape.SampleHeightBicubic(s, t, ref cell.Gz, out _) * shape.m_heightRatio + shape.m_minHillHeight;
    }

    // The face MyCubemapHelpers.CalculateSampleTexcoord picks, ties included
    internal static int FaceOf(double x, double y, double z)
    {
        double ax = Math.Abs(x), ay = Math.Abs(y), az = Math.Abs(z);
        if (ax > ay && ax > az)
            return x > 0 ? 2 : 3;

        if (ax <= ay && ay > az)
            return y > 0 ? 4 : 5;

        return z > 0 ? 1 : 0;
    }

    // MyCubemapHelpers.CalculateTexcoordForFace in double: the position on the face, 0..1 on both axes
    internal static void ProjectToFace(double x, double y, double z, int face, out double u, out double v)
    {
        double scale;
        switch (face)
        {
            case 2:
                scale = 1 / Math.Abs(x);
                u = -z * scale;
                v = -y * scale;
                break;
            case 3:
                scale = 1 / Math.Abs(x);
                u = z * scale;
                v = -y * scale;
                break;
            case 4:
                scale = 1 / Math.Abs(y);
                u = -x * scale;
                v = -z * scale;
                break;
            case 5:
                scale = 1 / Math.Abs(y);
                u = x * scale;
                v = -z * scale;
                break;
            case 1:
                scale = 1 / Math.Abs(z);
                u = x * scale;
                v = -y * scale;
                break;
            default: // 0
                scale = 1 / Math.Abs(z);
                u = -x * scale;
                v = -y * scale;
                break;
        }

        u = (u + 1) * 0.5;
        v = (v + 1) * 0.5;
    }

    // The heightmap patch at a position on the face (x, y) and the position within it (s, t). The last patch of a row or
    // column ends at the face edge (u or v of 1), where the game clamps the texture coordinate to 0.999999 instead. On
    // huge planets that moves the sample meters into the face (2 m at 2000 km, 6.5 m at 6371 km).
    private static void Pixel(MyPlanetShapeProvider shape, double u, double v, out int x, out int y, out float s, out float t)
    {
        var last = shape.m_mapResolutionMinusOne;
        var mapX = u * last;
        var mapY = v * last;
        x = Math.Min((int)mapX, last - 1);
        y = Math.Min((int)mapY, last - 1);
        s = (float)(mapX - x);
        t = (float)(mapY - y);
    }
}
