namespace CityPlanner;

/// <summary>One rasterized column in a planned building plot footprint.</summary>
public readonly record struct PlotColumnEntry(
    float SurfaceY,
    float SignedEdgeDistCells,
    bool InsidePlot,
    bool InGate,
    RoadZone Zone,
    int PlotIndex = 0);

/// <summary>
/// Pure 2D/3D building plot geometry shared between client map preview and server builder.
/// Supports axis-aligned rectangles and arbitrary closed polygons (convex or concave) with signed perimeter distance,
/// automatic ground-level sampling + terrace offset, and configurable entrance gate openings on any edge.
/// </summary>
internal static class PlotGeometry
{
    public const int PlotHeadroomCells = 10; // 5.0 m clear sky headroom above leveled plots

    public readonly record struct PlotFootprint(
        Dictionary<(int X, int Z), PlotColumnEntry> Columns,
        int PlotCount,
        float TotalAreaSqMetres,
        float TotalPerimeterMetres);

    public static bool TryBoundsMulti(IReadOnlyList<PlannedPlot> planned, out int minX, out int maxX, out int minZ, out int maxZ)
    {
        minX = int.MaxValue;
        maxX = int.MinValue;
        minZ = int.MaxValue;
        maxZ = int.MinValue;
        var any = false;

        for (var i = 0; i < planned.Count; i++)
        {
            var pp = planned[i];
            if (pp.Shape.Points.Count < 3) continue;
            var margin = (int)MathF.Ceiling(pp.Profile.MaxOuterCells) + 2;
            for (var j = 0; j < pp.Shape.Points.Count; j++)
            {
                var p = pp.Shape.Points[j];
                if (p.CellX - margin < minX) minX = p.CellX - margin;
                if (p.CellX + margin > maxX) maxX = p.CellX + margin;
                if (p.CellZ - margin < minZ) minZ = p.CellZ - margin;
                if (p.CellZ + margin > maxZ) maxZ = p.CellZ + margin;
                any = true;
            }
        }
        return any;
    }

    public static PlotFootprint RasterizeMulti(
        IReadOnlyList<PlannedPlot> planned,
        Func<int, int, float?> sampleSurfaceY)
    {
        var cols = new Dictionary<(int X, int Z), PlotColumnEntry>(512);
        var validPlots = 0;
        var totalArea = 0f;
        var totalPerim = 0f;

        for (var pi = 0; pi < planned.Count; pi++)
        {
            var profile = planned[pi].Profile;
            var plot = planned[pi].Shape;
            var pts = plot.Points;
            var n = pts.Count;
            if (n < 3) continue;

            var areaCells = PolygonAreaCells(pts);
            if (areaCells < 1f) continue;

            validPlots++;
            totalArea += areaCells * 0.25f;

            var outerMargin = MathF.Ceiling(profile.MaxOuterCells) + 1f;
            var outerCeil = (int)outerMargin;

            var perimCells = 0f;
            int minX = int.MaxValue, maxX = int.MinValue, minZ = int.MaxValue, maxZ = int.MinValue;
            double sumX = 0, sumZ = 0;
            for (var i = 0; i < n; i++)
            {
                var a = pts[i];
                var b = pts[(i + 1) % n];
                var dx = b.CellX - a.CellX;
                var dz = b.CellZ - a.CellZ;
                perimCells += MathF.Sqrt(dx * dx + dz * dz);
                if (a.CellX < minX) minX = a.CellX;
                if (a.CellX > maxX) maxX = a.CellX;
                if (a.CellZ < minZ) minZ = a.CellZ;
                if (a.CellZ > maxZ) maxZ = a.CellZ;
                sumX += a.CellX;
                sumZ += a.CellZ;
            }
            totalPerim += perimCells * 0.5f;

            var samples = new List<float>(n * 2 + 1);
            var centX = (int)MathF.Round((float)(sumX / n));
            var centZ = (int)MathF.Round((float)(sumZ / n));
            if (sampleSurfaceY(centX, centZ) is { } ch) samples.Add(ch);
            for (var i = 0; i < n; i++)
            {
                var a = pts[i];
                var b = pts[(i + 1) % n];
                if (sampleSurfaceY(a.CellX, a.CellZ) is { } vh) samples.Add(vh);
                if (sampleSurfaceY((a.CellX + b.CellX) / 2, (a.CellZ + b.CellZ) / 2) is { } mh) samples.Add(mh);
            }

            float baseGroundY;
            if (samples.Count > 0)
            {
                samples.Sort();
                baseGroundY = MathF.Floor(samples[samples.Count / 2]);
            }
            else
            {
                baseGroundY = 0f;
            }
            var targetY = baseGroundY + profile.ElevationOffsetCells;

            var gateEdge = ((plot.GateEdgeIndex % n) + n) % n;
            var gateHalf = profile.GateWidthCells * 0.5f;
            var minPerimX = profile.MinInnerCells;
            var maxPerimX = profile.MaxOuterCells;

            var x0 = minX - outerCeil;
            var x1 = maxX + outerCeil;
            var z0 = minZ - outerCeil;
            var z1 = maxZ + outerCeil;

            for (var cz = z0; cz <= z1; cz++)
            {
                for (var cx = x0; cx <= x1; cx++)
                {
                    var inside = PointInPolygon(cx, cz, pts);
                    var (dist, nearestEdge, projAlong, edgeLen) = NearestEdge(cx, cz, pts);
                    if (!inside && dist > outerMargin) continue;

                    var signedDist = inside ? -dist : dist;
                    var inGate = profile.GateWidthCells > 0
                        && nearestEdge == gateEdge
                        && edgeLen >= 2f
                        && MathF.Abs(projAlong - edgeLen * 0.5f) <= gateHalf
                        && signedDist >= minPerimX - 0.5f
                        && signedDist <= maxPerimX + 0.5f;

                    var hasPerimeter = profile.TryClassifyPerimeterPreview(signedDist, inGate, out var perimZone);
                    if (!inside && !hasPerimeter) continue;

                    var zone = hasPerimeter ? perimZone : RoadZone.PlotPad;
                    var entry = new PlotColumnEntry(targetY, signedDist, inside, inGate, zone, PlotIndex: pi);

                    var key = (cx, cz);
                    if (cols.TryGetValue(key, out var prev))
                    {
                        var keepNew = zone is RoadZone.PlotGate or RoadZone.Water
                            || (prev.Zone == RoadZone.PlotPad && zone != RoadZone.PlotPad)
                            || (entry.InsidePlot && !prev.InsidePlot && prev.Zone == RoadZone.Foundation);
                        if (keepNew)
                            cols[key] = entry;
                    }
                    else
                    {
                        cols[key] = entry;
                    }
                }
            }
        }

        return new PlotFootprint(cols, validPlots, totalArea, totalPerim);
    }

    public static bool TryBounds(IReadOnlyList<PlotShape> plots, PlotProfile profile, out int minX, out int maxX, out int minZ, out int maxZ)
    {
        minX = int.MaxValue;
        maxX = int.MinValue;
        minZ = int.MaxValue;
        maxZ = int.MinValue;
        var any = false;

        foreach (var plot in plots)
        {
            if (plot.Points.Count < 3) continue;
            for (var i = 0; i < plot.Points.Count; i++)
            {
                var p = plot.Points[i];
                if (p.CellX < minX) minX = p.CellX;
                if (p.CellX > maxX) maxX = p.CellX;
                if (p.CellZ < minZ) minZ = p.CellZ;
                if (p.CellZ > maxZ) maxZ = p.CellZ;
                any = true;
            }
        }

        if (!any) return false;
        var margin = (int)MathF.Ceiling(profile.MaxOuterCells) + 2;
        minX -= margin;
        maxX += margin;
        minZ -= margin;
        maxZ += margin;
        return true;
    }

    public static PlotFootprint Rasterize(
        IReadOnlyList<PlotShape> plots,
        PlotProfile profile,
        Func<int, int, float?> sampleSurfaceY)
    {
        var cols = new Dictionary<(int X, int Z), PlotColumnEntry>(512);
        var validPlots = 0;
        var totalArea = 0f;
        var totalPerim = 0f;
        var outerMargin = MathF.Ceiling(profile.MaxOuterCells) + 1f;
        var outerCeil = (int)outerMargin;

        for (var pi = 0; pi < plots.Count; pi++)
        {
            var plot = plots[pi];
            var pts = plot.Points;
            var n = pts.Count;
            if (n < 3) continue;

            var areaCells = PolygonAreaCells(pts);
            if (areaCells < 1f) continue;

            validPlots++;
            totalArea += areaCells * 0.25f; // 1 cell^2 = 0.25 m^2

            var perimCells = 0f;
            int minX = int.MaxValue, maxX = int.MinValue, minZ = int.MaxValue, maxZ = int.MinValue;
            double sumX = 0, sumZ = 0;
            for (var i = 0; i < n; i++)
            {
                var a = pts[i];
                var b = pts[(i + 1) % n];
                var dx = b.CellX - a.CellX;
                var dz = b.CellZ - a.CellZ;
                perimCells += MathF.Sqrt(dx * dx + dz * dz);
                if (a.CellX < minX) minX = a.CellX;
                if (a.CellX > maxX) maxX = a.CellX;
                if (a.CellZ < minZ) minZ = a.CellZ;
                if (a.CellZ > maxZ) maxZ = a.CellZ;
                sumX += a.CellX;
                sumZ += a.CellZ;
            }
            totalPerim += perimCells * 0.5f;

            // Compute robust ground reference elevation from centroid, vertices, and edge midpoints.
            var samples = new List<float>(n * 2 + 1);
            var centX = (int)MathF.Round((float)(sumX / n));
            var centZ = (int)MathF.Round((float)(sumZ / n));
            if (sampleSurfaceY(centX, centZ) is { } ch) samples.Add(ch);
            for (var i = 0; i < n; i++)
            {
                var a = pts[i];
                var b = pts[(i + 1) % n];
                if (sampleSurfaceY(a.CellX, a.CellZ) is { } vh) samples.Add(vh);
                if (sampleSurfaceY((a.CellX + b.CellX) / 2, (a.CellZ + b.CellZ) / 2) is { } mh) samples.Add(mh);
            }

            float baseGroundY;
            if (samples.Count > 0)
            {
                samples.Sort();
                baseGroundY = MathF.Floor(samples[samples.Count / 2]);
            }
            else
            {
                baseGroundY = 0f;
            }
            var targetY = baseGroundY + profile.ElevationOffsetCells;

            var gateEdge = ((plot.GateEdgeIndex % n) + n) % n;
            var gateHalf = profile.GateWidthCells * 0.5f;
            var minPerimX = profile.MinInnerCells;
            var maxPerimX = profile.MaxOuterCells;

            var x0 = minX - outerCeil;
            var x1 = maxX + outerCeil;
            var z0 = minZ - outerCeil;
            var z1 = maxZ + outerCeil;

            for (var cz = z0; cz <= z1; cz++)
            {
                for (var cx = x0; cx <= x1; cx++)
                {
                    var inside = PointInPolygon(cx, cz, pts);
                    var (dist, nearestEdge, projAlong, edgeLen) = NearestEdge(cx, cz, pts);
                    if (!inside && dist > outerMargin) continue;

                    var signedDist = inside ? -dist : dist;
                    var inGate = profile.GateWidthCells > 0
                        && nearestEdge == gateEdge
                        && edgeLen >= 2f
                        && MathF.Abs(projAlong - edgeLen * 0.5f) <= gateHalf
                        && signedDist >= minPerimX - 0.5f
                        && signedDist <= maxPerimX + 0.5f;

                    var hasPerimeter = profile.TryClassifyPerimeterPreview(signedDist, inGate, out var perimZone);
                    if (!inside && !hasPerimeter) continue;

                    var zone = hasPerimeter ? perimZone : RoadZone.PlotPad;
                    var entry = new PlotColumnEntry(targetY, signedDist, inside, inGate, zone);

                    var key = (cx, cz);
                    if (cols.TryGetValue(key, out var prev))
                    {
                        // Prefer perimeter walls / gates / water over interior pads when plots touch.
                        var keepNew = zone is RoadZone.PlotGate or RoadZone.Water
                            || (prev.Zone == RoadZone.PlotPad && zone != RoadZone.PlotPad)
                            || (entry.InsidePlot && !prev.InsidePlot && prev.Zone == RoadZone.Foundation);
                        if (keepNew)
                            cols[key] = entry;
                    }
                    else
                    {
                        cols[key] = entry;
                    }
                }
            }
        }

        return new PlotFootprint(cols, validPlots, totalArea, totalPerim);
    }

    public static Dictionary<(int X, int Z), RoadCell> ToOverlayColumns(PlotFootprint fp)
    {
        var map = new Dictionary<(int X, int Z), RoadCell>(fp.Columns.Count);
        foreach (var (key, col) in fp.Columns)
            map[key] = new RoadCell(col.SurfaceY, col.SignedEdgeDistCells, col.Zone, false);
        return map;
    }

    public static float PolygonAreaCells(IReadOnlyList<RoadPoint> pts)
    {
        var n = pts.Count;
        if (n < 3) return 0f;
        double twice = 0;
        for (var i = 0; i < n; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % n];
            twice += (double)a.CellX * b.CellZ - (double)b.CellX * a.CellZ;
        }
        return (float)(Math.Abs(twice) * 0.5);
    }

    public static bool PointInPolygon(float px, float pz, IReadOnlyList<RoadPoint> pts)
    {
        var inside = false;
        var n = pts.Count;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            var xi = (float)pts[i].CellX;
            var zi = (float)pts[i].CellZ;
            var xj = (float)pts[j].CellX;
            var zj = (float)pts[j].CellZ;

            var intersect = ((zi > pz) != (zj > pz)) &&
                            (px < (xj - xi) * (pz - zi) / (zj - zi + 1e-6f) + xi);
            if (intersect) inside = !inside;
        }
        return inside;
    }

    private static (float Dist, int EdgeIdx, float ProjAlong, float EdgeLen) NearestEdge(float px, float pz, IReadOnlyList<RoadPoint> pts)
    {
        var bestDistSq = float.MaxValue;
        var bestEdge = 0;
        var bestProj = 0f;
        var bestLen = 0f;
        var n = pts.Count;

        for (var i = 0; i < n; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % n];
            var abx = (float)(b.CellX - a.CellX);
            var abz = (float)(b.CellZ - a.CellZ);
            var lenSq = abx * abx + abz * abz;
            if (lenSq < 1e-5f) continue;

            var t = Math.Clamp(((px - a.CellX) * abx + (pz - a.CellZ) * abz) / lenSq, 0f, 1f);
            var cx = a.CellX + abx * t;
            var cz = a.CellZ + abz * t;
            var dx = px - cx;
            var dz = pz - cz;
            var dSq = dx * dx + dz * dz;
            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                bestEdge = i;
                var len = MathF.Sqrt(lenSq);
                bestProj = t * len;
                bestLen = len;
            }
        }

        return (bestDistSq < float.MaxValue ? MathF.Sqrt(bestDistSq) : float.MaxValue, bestEdge, bestProj, bestLen);
    }
}
