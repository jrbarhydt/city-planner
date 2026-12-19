namespace CityPlanner;

/// <summary>
/// Deterministic road geometry shared by the client map overlay and the server cost preview / builder.
/// Works in world voxel cell coordinates (each cell is 0.5 m horizontally and vertically).
/// </summary>
internal static class RoadGeometry
{
    public const int MaxEmbankmentCells = 12; // up to 6.0 m fill beneath a raised road deck
    public const int HeadroomCells = 6;       // 3.0 m clear walking/riding height above road surface
    public const int TerrainCellsPerItem = 16;

    /// <summary>Result of rasterizing all road chains into unique horizontal columns.</summary>
    public readonly record struct Footprint(
        Dictionary<(int X, int Z), float> Columns,
        int SegmentCount,
        float TotalLengthMetres,
        float MaxSlopePercent);

    /// <summary>Stats for a single segment (A -> B) used for live hover readouts.</summary>
    public readonly record struct SegmentStats(
        float LengthMetres,
        float DeltaElevMetres,
        float SlopePercent);

    /// <summary>Computes length, elevation delta and grade % for one segment between two world cells.</summary>
    public static SegmentStats MeasureSegment(RoadPoint a, RoadPoint b, Func<int, int, float?> sampleSurfaceCellY)
    {
        var dx = b.CellX - a.CellX;
        var dz = b.CellZ - a.CellZ;
        var lengthM = MathF.Sqrt(dx * dx + dz * dz) * 0.5f;
        var yA = sampleSurfaceCellY(a.CellX, a.CellZ);
        var yB = sampleSurfaceCellY(b.CellX, b.CellZ);
        if (yA is null || yB is null || lengthM < 0.01f)
            return new SegmentStats(lengthM, 0f, 0f);
        var deltaM = (yB.Value - yA.Value) * 0.5f;
        var slope = MathF.Abs(deltaM) / MathF.Max(0.5f, lengthM) * 100f;
        return new SegmentStats(lengthM, deltaM, slope);
    }

    /// <summary>
    /// Rasterizes every segment of every chain into a set of unique (CellX, CellZ) columns and their target road top
    /// surface height in cell-Y units. Capsule distance produces smooth diagonal ribbons and rounded corners/joints.
    /// </summary>
    public static Footprint Rasterize(
        IReadOnlyList<IReadOnlyList<RoadPoint>> chains,
        int widthMetres,
        bool hugTerrain,
        Func<int, int, float?> sampleSurfaceCellY)
    {
        var columns = new Dictionary<(int X, int Z), float>();
        var halfRadius = Math.Clamp(widthMetres, 1, 8) * 1.0f; // widthMetres * 2 cells / 2 = widthMetres cells
        var radiusSq = halfRadius * halfRadius;
        var pad = (int)MathF.Ceiling(halfRadius);

        var segments = 0;
        var totalLengthM = 0f;
        var maxSlope = 0f;

        foreach (var chain in chains)
        {
            if (chain.Count < 2) continue;

            // Sample endpoint ground heights once per waypoint so adjacent segments share an exact joint elevation.
            var wpY = new float?[chain.Count];
            for (var i = 0; i < chain.Count; i++)
                wpY[i] = sampleSurfaceCellY(chain[i].CellX, chain[i].CellZ);

            for (var i = 0; i < chain.Count - 1; i++)
            {
                var a = chain[i];
                var b = chain[i + 1];
                var abx = (float)(b.CellX - a.CellX);
                var abz = (float)(b.CellZ - a.CellZ);
                var lenSq = abx * abx + abz * abz;
                if (lenSq < 0.0001f) continue;

                segments++;
                var lenCells = MathF.Sqrt(lenSq);
                var lenM = lenCells * 0.5f;
                totalLengthM += lenM;

                var yA = wpY[i] ?? wpY[i + 1];
                var yB = wpY[i + 1] ?? wpY[i];
                if (yA is null || yB is null) continue;

                var slope = MathF.Abs((yB.Value - yA.Value) * 0.5f) / MathF.Max(0.5f, lenM) * 100f;
                if (slope > maxSlope) maxSlope = slope;

                var minX = Math.Min(a.CellX, b.CellX) - pad;
                var maxX = Math.Max(a.CellX, b.CellX) + pad;
                var minZ = Math.Min(a.CellZ, b.CellZ) - pad;
                var maxZ = Math.Max(a.CellZ, b.CellZ) + pad;

                for (var cz = minZ; cz <= maxZ; cz++)
                {
                    for (var cx = minX; cx <= maxX; cx++)
                    {
                        var apx = cx - a.CellX;
                        var apz = cz - a.CellZ;
                        var t = Math.Clamp((apx * abx + apz * abz) / lenSq, 0f, 1f);
                        var projX = a.CellX + abx * t;
                        var projZ = a.CellZ + abz * t;
                        var dx = cx - projX;
                        var dz = cz - projZ;
                        if (dx * dx + dz * dz > radiusSq) continue;

                        float targetY;
                        if (hugTerrain)
                        {
                            var local = sampleSurfaceCellY(cx, cz);
                            targetY = local ?? (yA.Value + (yB.Value - yA.Value) * t);
                        }
                        else
                        {
                            targetY = yA.Value + (yB.Value - yA.Value) * t;
                        }

                        var key = (cx, cz);
                        if (!columns.TryGetValue(key, out var existing) || targetY > existing)
                            columns[key] = targetY;
                    }
                }
            }
        }

        return new Footprint(columns, segments, totalLengthM, maxSlope);
    }

    /// <summary>Computes the horizontal cell bounds enclosing all chains expanded by the road radius.</summary>
    public static bool TryBounds(IReadOnlyList<IReadOnlyList<RoadPoint>> chains, int widthMetres,
        out int minX, out int maxX, out int minZ, out int maxZ)
    {
        minX = int.MaxValue;
        maxX = int.MinValue;
        minZ = int.MaxValue;
        maxZ = int.MinValue;
        var any = false;
        foreach (var chain in chains)
        {
            if (chain.Count < 2) continue;
            foreach (var pt in chain)
            {
                if (pt.CellX < minX) minX = pt.CellX;
                if (pt.CellX > maxX) maxX = pt.CellX;
                if (pt.CellZ < minZ) minZ = pt.CellZ;
                if (pt.CellZ > maxZ) maxZ = pt.CellZ;
                any = true;
            }
        }
        if (!any) return false;
        var pad = Math.Clamp(widthMetres, 1, 8) + 1;
        minX -= pad;
        maxX += pad;
        minZ -= pad;
        maxZ += pad;
        return true;
    }
}
