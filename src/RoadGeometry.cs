namespace CityPlanner;

/// <summary>
/// One connected chain of road anchor points with an optional quadratic Bezier bend handle per segment
/// (<c>Controls.Count == Math.Max(0, Points.Count - 1)</c>; null entry = straight segment).
/// </summary>
public sealed class RoadChain
{
    public List<RoadPoint> Points { get; }
    public List<RoadPoint?> Controls { get; }

    public RoadChain()
    {
        Points = [];
        Controls = [];
    }

    public RoadChain(List<RoadPoint> points, List<RoadPoint?> controls)
    {
        Points = points;
        Controls = controls;
    }

    public int SegmentCount => Math.Max(0, Points.Count - 1);

    public RoadPoint? ControlAt(int segmentIndex) =>
        segmentIndex >= 0 && segmentIndex < Controls.Count ? Controls[segmentIndex] : null;

    public RoadChain Clone() => new([.. Points], [.. Controls]);
}

/// <summary>
/// Deterministic road geometry (straight segments and quadratic Bezier curves) shared by the client map overlay and the
/// server cost preview / builder. Works in world voxel cell coordinates (each cell is 0.5 m).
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

    /// <summary>Stats for a single straight or curved segment used for live hover readouts.</summary>
    public readonly record struct SegmentStats(
        float LengthMetres,
        float DeltaElevMetres,
        float SlopePercent);

    /// <summary>Evaluates a quadratic Bezier curve at parameter <paramref name="t"/> in [0, 1].</summary>
    public static (float X, float Z) EvalQuad(RoadPoint a, RoadPoint control, RoadPoint b, float t)
    {
        var u = 1f - t;
        var uu = u * u;
        var tt = t * t;
        var twoUt = 2f * u * t;
        return (
            uu * a.CellX + twoUt * control.CellX + tt * b.CellX,
            uu * a.CellZ + twoUt * control.CellZ + tt * b.CellZ);
    }

    private static float Hypot(float dx, float dy) => MathF.Sqrt(dx * dx + dy * dy);

    /// <summary>Computes adaptive polyline subdivision count for a quadratic Bezier curve in cell units.</summary>
    public static int CurveSubdivisions(RoadPoint a, RoadPoint control, RoadPoint b)
    {
        var d1 = Hypot(control.CellX - a.CellX, control.CellZ - a.CellZ);
        var d2 = Hypot(b.CellX - control.CellX, b.CellZ - control.CellZ);
        return Math.Clamp((int)MathF.Ceiling((d1 + d2) / 1.5f), 8, 96);
    }

    /// <summary>Computes arc length, elevation delta and grade % for one straight or curved segment.</summary>
    public static SegmentStats MeasureSegment(RoadPoint a, RoadPoint? control, RoadPoint b, Func<int, int, float?> sampleSurfaceCellY)
    {
        float lengthCells;
        if (control is { } c)
        {
            var steps = CurveSubdivisions(a, c, b);
            lengthCells = 0f;
            var prevX = (float)a.CellX;
            var prevZ = (float)a.CellZ;
            for (var s = 1; s <= steps; s++)
            {
                var (nx, nz) = EvalQuad(a, c, b, s / (float)steps);
                lengthCells += Hypot(nx - prevX, nz - prevZ);
                prevX = nx;
                prevZ = nz;
            }
        }
        else
        {
            lengthCells = Hypot(b.CellX - a.CellX, b.CellZ - a.CellZ);
        }

        var lengthM = lengthCells * 0.5f;
        var yA = sampleSurfaceCellY(a.CellX, a.CellZ);
        var yB = sampleSurfaceCellY(b.CellX, b.CellZ);
        if (yA is null || yB is null || lengthM < 0.01f)
            return new SegmentStats(lengthM, 0f, 0f);

        var deltaM = (yB.Value - yA.Value) * 0.5f;
        var slope = MathF.Abs(deltaM) / MathF.Max(0.5f, lengthM) * 100f;
        return new SegmentStats(lengthM, deltaM, slope);
    }

    /// <summary>
    /// Rasterizes every straight and curved segment of every chain into unique (CellX, CellZ) columns and their target
    /// road top surface height in cell-Y units. Uses capsule distance for smooth edges and rounded joints, and
    /// arc-length elevation interpolation along curves so hills grade evenly around bends.
    /// </summary>
    public static Footprint Rasterize(
        IReadOnlyList<RoadChain> chains,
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
            var pts = chain.Points;
            if (pts.Count < 2) continue;

            var wpY = new float?[pts.Count];
            for (var i = 0; i < pts.Count; i++)
                wpY[i] = sampleSurfaceCellY(pts[i].CellX, pts[i].CellZ);

            for (var i = 0; i < pts.Count - 1; i++)
            {
                var a = pts[i];
                var b = pts[i + 1];
                var ctrl = chain.ControlAt(i);
                var yA = wpY[i] ?? wpY[i + 1];
                var yB = wpY[i + 1] ?? wpY[i];

                if (ctrl is { } c)
                {
                    var steps = CurveSubdivisions(a, c, b);
                    var subX = new float[steps + 1];
                    var subZ = new float[steps + 1];
                    var cumLen = new float[steps + 1];
                    subX[0] = a.CellX;
                    subZ[0] = a.CellZ;
                    cumLen[0] = 0f;

                    for (var s = 1; s <= steps; s++)
                    {
                        var (px, pz) = EvalQuad(a, c, b, s / (float)steps);
                        subX[s] = px;
                        subZ[s] = pz;
                        cumLen[s] = cumLen[s - 1] + Hypot(px - subX[s - 1], pz - subZ[s - 1]);
                    }

                    var arcCells = cumLen[steps];
                    if (arcCells < 0.01f) continue;

                    segments++;
                    var lenM = arcCells * 0.5f;
                    totalLengthM += lenM;
                    if (yA is null || yB is null) continue;

                    var slope = MathF.Abs((yB.Value - yA.Value) * 0.5f) / MathF.Max(0.5f, lenM) * 100f;
                    if (slope > maxSlope) maxSlope = slope;

                    for (var s = 0; s < steps; s++)
                    {
                        var frac0 = cumLen[s] / arcCells;
                        var frac1 = cumLen[s + 1] / arcCells;
                        var sy0 = yA.Value + (yB.Value - yA.Value) * frac0;
                        var sy1 = yA.Value + (yB.Value - yA.Value) * frac1;
                        RasterizeCapsule(columns, subX[s], subZ[s], sy0, subX[s + 1], subZ[s + 1], sy1,
                            radiusSq, pad, hugTerrain, sampleSurfaceCellY);
                    }
                }
                else
                {
                    var lenCells = Hypot(b.CellX - a.CellX, b.CellZ - a.CellZ);
                    if (lenCells < 0.01f) continue;

                    segments++;
                    var lenM = lenCells * 0.5f;
                    totalLengthM += lenM;
                    if (yA is null || yB is null) continue;

                    var slope = MathF.Abs((yB.Value - yA.Value) * 0.5f) / MathF.Max(0.5f, lenM) * 100f;
                    if (slope > maxSlope) maxSlope = slope;

                    RasterizeCapsule(columns, a.CellX, a.CellZ, yA.Value, b.CellX, b.CellZ, yB.Value,
                        radiusSq, pad, hugTerrain, sampleSurfaceCellY);
                }
            }
        }

        return new Footprint(columns, segments, totalLengthM, maxSlope);
    }

    private static void RasterizeCapsule(
        Dictionary<(int X, int Z), float> columns,
        float ax, float az, float yA,
        float bx, float bz, float yB,
        float radiusSq, int pad, bool hugTerrain,
        Func<int, int, float?> sampleSurfaceCellY)
    {
        var abx = bx - ax;
        var abz = bz - az;
        var lenSq = abx * abx + abz * abz;
        if (lenSq < 1e-6f) return;

        var minX = (int)MathF.Floor(MathF.Min(ax, bx)) - pad;
        var maxX = (int)MathF.Ceiling(MathF.Max(ax, bx)) + pad;
        var minZ = (int)MathF.Floor(MathF.Min(az, bz)) - pad;
        var maxZ = (int)MathF.Ceiling(MathF.Max(az, bz)) + pad;

        for (var cz = minZ; cz <= maxZ; cz++)
        {
            for (var cx = minX; cx <= maxX; cx++)
            {
                var apx = cx - ax;
                var apz = cz - az;
                var t = Math.Clamp((apx * abx + apz * abz) / lenSq, 0f, 1f);
                var projX = ax + abx * t;
                var projZ = az + abz * t;
                var dx = cx - projX;
                var dz = cz - projZ;
                if (dx * dx + dz * dz > radiusSq) continue;

                float targetY;
                if (hugTerrain)
                {
                    var local = sampleSurfaceCellY(cx, cz);
                    targetY = local ?? (yA + (yB - yA) * t);
                }
                else
                {
                    targetY = yA + (yB - yA) * t;
                }

                var key = (cx, cz);
                if (!columns.TryGetValue(key, out var existing) || targetY > existing)
                    columns[key] = targetY;
            }
        }
    }

    /// <summary>Computes horizontal cell bounds enclosing all anchors and Bezier control hulls expanded by road radius.</summary>
    public static bool TryBounds(IReadOnlyList<RoadChain> chains, int widthMetres,
        out int minX, out int maxX, out int minZ, out int maxZ)
    {
        minX = int.MaxValue;
        maxX = int.MinValue;
        minZ = int.MaxValue;
        maxZ = int.MinValue;
        var any = false;
        foreach (var chain in chains)
        {
            if (chain.Points.Count < 2) continue;
            foreach (var pt in chain.Points)
            {
                if (pt.CellX < minX) minX = pt.CellX;
                if (pt.CellX > maxX) maxX = pt.CellX;
                if (pt.CellZ < minZ) minZ = pt.CellZ;
                if (pt.CellZ > maxZ) maxZ = pt.CellZ;
                any = true;
            }
            // A quadratic Bezier always lies strictly inside the convex hull of (P0, C, P1).
            foreach (var ctrl in chain.Controls)
            {
                if (ctrl is not { } c) continue;
                if (c.CellX < minX) minX = c.CellX;
                if (c.CellX > maxX) maxX = c.CellX;
                if (c.CellZ < minZ) minZ = c.CellZ;
                if (c.CellZ > maxZ) maxZ = c.CellZ;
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
