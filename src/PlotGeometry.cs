namespace CityPlanner;

/// <summary>One rasterized column in a planned building plot footprint.</summary>
public readonly record struct PlotColumnEntry(
    float SurfaceY,
    float SignedEdgeDistCells,
    bool InsidePlot,
    bool InGate,
    RoadZone Zone,
    int PlotIndex = 0,
    PlotPart Part = PlotPart.None,
    int PartTop = 0); // the highest cell of a step's side wall or a post

public enum PlotPart : byte { None = 0, Step = 1, StepWall = 2, Post = 3 }

/// <summary>
/// Pure 2D/3D building plot geometry shared between client map preview and server builder.
/// Supports axis-aligned rectangles and arbitrary closed polygons (convex or concave) with signed perimeter distance,
/// automatic ground-level sampling + terrace offset, and configurable entrance gate openings on any edge.
/// </summary>
internal static class PlotGeometry
{
    public const int PlotHeadroomCells = 10; // 5.0 m clear sky headroom above leveled plots

    /// <summary>What gets cleared above a pad, measured from the pad: a sunken one has the ground it was cut into above it.</summary>
    public static int HeadroomCells(PlotProfile profile) => PlotHeadroomCells + Math.Max(0, -profile.ElevationOffsetCells);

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
            var margin = (int)MathF.Ceiling(pp.Profile.MaxOuterCells) + 3 + StepReach(pp.Profile);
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

            var gates = GateSpots(plot, profile);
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
                    var inGate = false;
                    foreach (var gate in gates)
                        inGate |= nearestEdge == gate.Edge && MathF.Abs(projAlong - gate.Along) <= gate.Half + 0.01f;
                    inGate = inGate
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
            AddSteps(cols, pi, plot, profile, gates, targetY, sampleSurfaceY);
            if (profile.Posts) AddPosts(cols, pi, plot, profile, gates, targetY);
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
        var margin = (int)MathF.Ceiling(profile.MaxOuterCells) + 3 + StepReach(profile);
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
        return RasterizeMulti(plots.Select(p => new PlannedPlot(profile, p)).ToList(), sampleSurfaceY);
    }

    /// <summary>Where a gate ends up: its side, the middle measured along that side, and half its width, in cells.</summary>
    public readonly record struct GateSpot(int Edge, float Along, float Half, float X, float Z, float Ux, float Uz);

    public static List<GateSpot> GateSpots(PlotShape plot, PlotProfile profile)
    {
        var spots = new List<GateSpot>();
        for (var i = 0; profile.GateWidthCells > 0 && i < plot.Gates.Count; i++)
            if (SpotOf(plot, plot.Gates[i], profile) is { } spot) spots.Add(spot);
        return spots;
    }

    /// <summary>Keeps the opening, and the posts beside it, between the two corners.</summary>
    public static GateSpot? SpotOf(PlotShape plot, PlotGate gate, PlotProfile profile)
    {
        var n = plot.Points.Count;
        if (n < 3) return null;
        var edge = ((gate.Edge % n) + n) % n;
        RoadPoint a = plot.Points[edge], b = plot.Points[(edge + 1) % n];
        float dx = b.CellX - a.CellX, dz = b.CellZ - a.CellZ;
        var len = MathF.Sqrt(dx * dx + dz * dz);
        if (len < 2f) return null;
        var half = MathF.Min(profile.GateWidthCells * 0.5f, len * 0.5f);
        var room = MathF.Min(half + (profile.Posts ? 5f : 1f), len * 0.5f);
        var along = Math.Clamp(MathF.Round(gate.At * len), room, len - room);
        return new GateSpot(edge, along, half, a.CellX + dx / len * along, a.CellZ + dz / len * along, dx / len, dz / len);
    }

    private static int StepRun(PlotProfile profile) => profile.Steps == GateSteps.Ramp ? 3 : 2;

    /// <summary>The furthest that stairs or a ramp can reach from the plot.</summary>
    private static int StepReach(PlotProfile profile) => profile.Steps == GateSteps.None || profile.GateWidthCells <= 0
        ? 0
        : Math.Min(48, (Math.Abs(profile.ElevationOffsetCells) + 8) * StepRun(profile));

    /// <summary>Stairs or a ramp from each gate to the ground outside: down from a raised plot, up from a sunken one.</summary>
    private static void AddSteps(
        Dictionary<(int X, int Z), PlotColumnEntry> cols, int plotIndex, PlotShape plot, PlotProfile profile,
        List<GateSpot> gates, float targetY, Func<int, int, float?> sampleSurfaceY)
    {
        var reach = StepReach(profile);
        if (reach == 0) return;
        var run = StepRun(profile);
        var ramp = profile.Steps == GateSteps.Ramp;
        var outer = MathF.Max(profile.MaxOuterCells, 0f);
        var pad = (int)MathF.Floor(targetY);
        foreach (var gate in gates)
        {
            float nx = gate.Uz, nz = -gate.Ux;
            if (PointInPolygon(gate.X + nx, gate.Z + nz, plot.Points)) (nx, nz) = (-nx, -nz);

            int? Ground(float x, float z) =>
                sampleSurfaceY((int)MathF.Round(x), (int)MathF.Round(z)) is { } y ? (int)MathF.Ceiling(y - 0.001f) - 1 : null;
            int? GroundAt(float distance) => Ground(gate.X + nx * (outer + distance), gate.Z + nz * (outer + distance));

            if (GroundAt(1) is not { } first || Math.Abs(pad - first) < 2) continue;
            var way = pad > first ? -1 : 1;
            var steps = 0;
            while ((steps + 1) * run <= reach)
            {
                var level = pad + way * (steps + 1);
                if (GroundAt(steps * run + 1) is not { } ground || (way < 0 ? level <= ground : level >= ground)) break;
                steps++;
            }
            if (steps == 0) continue;
            if (ramp) steps++; // stairs end with a step onto the ground, a ramp runs out on it

            var length = steps * run;
            var side = gate.Half + 1f;
            float ex = gate.X + nx * (outer + length), ez = gate.Z + nz * (outer + length);
            var x0 = (int)MathF.Floor(MathF.Min(gate.X, ex) - side - 1);
            var x1 = (int)MathF.Ceiling(MathF.Max(gate.X, ex) + side + 1);
            var z0 = (int)MathF.Floor(MathF.Min(gate.Z, ez) - side - 1);
            var z1 = (int)MathF.Ceiling(MathF.Max(gate.Z, ez) + side + 1);
            for (var cz = z0; cz <= z1; cz++)
            {
                for (var cx = x0; cx <= x1; cx++)
                {
                    float dx = cx - gate.X, dz = cz - gate.Z;
                    var away = dx * nx + dz * nz - outer;
                    var beside = MathF.Abs(dx * gate.Ux + dz * gate.Uz);
                    if (away <= 0.01f || away > length + 0.01f || beside > side + 0.01f || cols.ContainsKey((cx, cz))) continue;
                    var step = Math.Clamp((int)MathF.Ceiling((away - 0.01f) / run), 1, steps);
                    var level = pad + way * step;
                    if (beside > gate.Half + 0.01f)
                    {
                        // The cut that leads down to a sunken plot gets walls at its sides.
                        if (way > 0 && Ground(cx, cz) is { } bank && bank > level)
                            cols[(cx, cz)] = new PlotColumnEntry(level, outer + away, false, false, RoadZone.Wall, plotIndex, PlotPart.StepWall, bank);
                        continue;
                    }
                    var top = (float)level;
                    if (ramp)
                    {
                        // The surface runs evenly from the pad to the ground; a cell holds the part of it above its floor.
                        var height = pad + 1 + way * (away - 0.5f) / run;
                        var cell = (int)MathF.Ceiling(height) - 1;
                        top = cell + MathF.Min(height - cell, 0.99f);
                    }
                    cols[(cx, cz)] = new PlotColumnEntry(top, outer + away, false, false, RoadZone.PlotGate, plotIndex, PlotPart.Step);
                }
            }
        }
    }

    /// <summary>A post of 3 by 3 blocks on each corner and on both sides of each gate, one block higher than the wall.</summary>
    private static void AddPosts(
        Dictionary<(int X, int Z), PlotColumnEntry> cols, int plotIndex, PlotShape plot, PlotProfile profile,
        List<GateSpot> gates, float targetY)
    {
        if (profile.HighestPart is not { } highest) return;
        var top = (int)MathF.Floor(targetY) + Math.Max(highest.MaxY, 2);

        void Post(float x, float z)
        {
            int px = (int)MathF.Round(x), pz = (int)MathF.Round(z);
            for (var cz = pz - 1; cz <= pz + 1; cz++)
            {
                for (var cx = px - 1; cx <= px + 1; cx++)
                {
                    if (cols.TryGetValue((cx, cz), out var there))
                    {
                        if (!there.InGate && there.Part == PlotPart.None && there.PlotIndex == plotIndex)
                            cols[(cx, cz)] = there with { Zone = RoadZone.Wall, Part = PlotPart.Post, PartTop = top };
                    }
                    else
                    {
                        cols[(cx, cz)] = new PlotColumnEntry(targetY, profile.MaxOuterCells + 1f, false, false, RoadZone.Wall, plotIndex, PlotPart.Post, top);
                    }
                }
            }
        }

        foreach (var corner in plot.Points) Post(corner.CellX, corner.CellZ);
        foreach (var gate in gates)
        {
            var len = Distance(plot.Points[gate.Edge], plot.Points[(gate.Edge + 1) % plot.Points.Count]);
            var beside = gate.Half + 2f;
            if (gate.Along - beside > 1f) Post(gate.X - gate.Ux * beside, gate.Z - gate.Uz * beside);
            if (gate.Along + beside < len - 1f) Post(gate.X + gate.Ux * beside, gate.Z + gate.Uz * beside);
        }
    }

    private static float Distance(RoadPoint a, RoadPoint b)
    {
        float dx = b.CellX - a.CellX, dz = b.CellZ - a.CellZ;
        return MathF.Sqrt(dx * dx + dz * dz);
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

    internal static (float Dist, int EdgeIdx, float ProjAlong, float EdgeLen) NearestEdge(float px, float pz, IReadOnlyList<RoadPoint> pts)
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
