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
    int PartTop = 0,    // the highest cell of a step's side wall or a post
    int PadY = 0,       // the pad's top cell, which the wall's parts are measured from
    int GroundY = 0,    // the ground's top cell, which a moat is measured from
    int NaturalY = 0,   // a pond: the top cell of the ground that was there
    bool AsItWas = false, // a pond: as high as that ground, so that nothing sticks out at its edge
    bool Inner = false, // of the pond that lies in the plot, or of what is around that pond
    Fill Lay = Fill.None, // from here on: what a layout makes of the floor
    byte Piece = 0,     // which of its pieces, from 1
    int Low = 0,        // the lowest cell that is made watertight
    int Level = int.MinValue, // the water ends below this cell
    OverPart[]? Over = null, // what stands over it, measured from the pad
    byte Roof = 0,      // which of the pieces that is, from 1, or WalkRoof
    int Shift = 0)      // how far inner parts of the edge have moved in here, behind a covered walk
{
    /// <summary>Instead of the number of a piece: what is over the covered walk.</summary>
    public const byte WalkRoof = byte.MaxValue;

    /// <summary>Whether the layout has water here.</summary>
    public bool IsLaidWater => Lay == Fill.Water && PartTop + 1 < Level;

    /// <summary>The highest cell under what stands over it, measured from the pad.</summary>
    public int FloorTop => Part == PlotPart.Laid || (Over is not null && Part != PlotPart.Walk) ? PartTop - PadY : 0;

    /// <summary>What this column is built by: its plot, or the pond in it.</summary>
    public PlotProfile ProfileIn(IReadOnlyList<PlannedPlot> planned) => planned[PlotIndex].Profile is var p && Inner ? p.Pond ?? p : p;
}

/// <summary>Pond: a column inside a pond's outline. <see cref="PlotColumnEntry.PadY"/> is its highest cell of ground,
/// PartTop the lowest one that is made watertight, and the water ends below GroundY. Laid: a part of the interior's layout,
/// with PartTop as the highest cell of what is there. Walk: the covered walk behind the edge. What the edge itself has over it, such as
/// the wall up to that roof, begins over PartTop.</summary>
public enum PlotPart : byte { None = 0, Step = 1, StepWall = 2, Post = 3, Pond = 4, Laid = 5, Walk = 6 }

/// <summary>
/// Pure 2D/3D building plot geometry shared between client map preview and server builder.
/// Supports axis-aligned rectangles and arbitrary closed polygons (convex or concave) with signed perimeter distance,
/// automatic ground-level sampling + terrace offset, and configurable entrance gate openings on any edge.
/// </summary>
internal static class PlotGeometry
{
    public const int PlotHeadroomCells = 10; // 5.0 m clear sky headroom above leveled plots

    /// <summary>How much further than its sides a square corner around a plot can reach. A sharper one than about 74 degrees is cut off there.</summary>
    public const float FurthestCorner = 5f / 3f;

    /// <summary>What gets cleared above a pad, measured from the pad: a sunken one has the ground it was cut into above it.</summary>
    public static int HeadroomCells(PlotProfile profile) => PlotHeadroomCells + Math.Max(0, -profile.ElevationOffsetCells);

    public readonly record struct PlotFootprint(
        Dictionary<(int X, int Z), PlotColumnEntry> Columns,
        int PlotCount,
        float TotalAreaSqMetres,
        float TotalPerimeterMetres)
    {
        /// <summary>What a plot has where a pond and what is around it go into it. The pond is built on top of that.</summary>
        public Dictionary<(int X, int Z), PlotColumnEntry>? UnderPonds { get; init; }

        /// <summary>How the layouts came out, by the number of the plot.</summary>
        internal Dictionary<int, InteriorPlan>? Interiors { get; init; }

        /// <summary>How wide the covered walks are that didn't fit as they should be, by the number of the plot. 0: there is none.</summary>
        internal Dictionary<int, int>? SmallerWalks { get; init; }
    }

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
            var margin = (int)MathF.Ceiling(pp.Profile.MaxOuterCells * (pp.Profile.SquareOutside ? FurthestCorner : 1f)) + 3 + StepReach(pp.Profile, pp.Level is not null);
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

    /// <param name="levels">The surface is that of the world, so what has an elevation of its own is built there. Else all of it is on
    /// the surface that is given.</param>
    public static PlotFootprint RasterizeMulti(
        IReadOnlyList<PlannedPlot> planned,
        Func<int, int, float?> sampleSurfaceY,
        bool levels = false)
    {
        var cols = new Dictionary<(int X, int Z), PlotColumnEntry>(512);
        var validPlots = 0;
        var totalArea = 0f;
        var totalPerim = 0f;
        var profiles = new PlotProfile[planned.Count]; // with the covered walk that fits
        var smaller = new Dictionary<int, int>();

        for (var pi = 0; pi < planned.Count; pi++)
        {
            var profile = profiles[pi] = planned[pi].Profile;
            var plot = planned[pi].Shape;
            var pts = plot.Points;
            var n = pts.Count;
            if (n < 3 || profile.IsPond) continue;

            var areaCells = PolygonAreaCells(pts);
            if (areaCells < 1f) continue;

            validPlots++;
            totalArea += areaCells * 0.25f;
            profiles[pi] = profile = WalkGeometry.Fitted(plot, profile);
            if (planned[pi].Profile.Walk is { } walk && walk.WidthCells != (profile.Walk?.WidthCells ?? 0)) smaller[pi] = profile.Walk?.WidthCells ?? 0;

            var outerMargin = MathF.Ceiling(profile.MaxOuterCells) + 1f;
            var square = profile.SquareOutside;
            var outerCeil = (int)MathF.Ceiling(square ? outerMargin * FurthestCorner : outerMargin);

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

            var level = levels ? planned[pi].Level : null;
            float baseGroundY;
            if (level is { } own)
            {
                baseGroundY = own - 1;
            }
            else if (samples.Count > 0)
            {
                samples.Sort();
                baseGroundY = MathF.Floor(samples[samples.Count / 2]);
            }
            else
            {
                baseGroundY = 0f;
            }
            var targetY = baseGroundY + profile.ElevationOffsetCells;
            int padY = (int)MathF.Floor(targetY), groundY = (int)baseGroundY;

            var gates = GateSpots(plot, profile);
            var minPerimX = profile.MinInnerCells;
            var maxPerimX = profile.MaxOuterCells;
            var shift = profile.WalkShift;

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
                    // A walk has square corners where the plot has one that points inwards.
                    if (inside ? shift > 0 : square) dist = SquareDistance(cx, cz, pts);
                    if (!inside && dist > outerMargin) continue;

                    var signedDist = inside ? -dist : dist;
                    var inGate = false;
                    foreach (var gate in gates)
                        inGate |= nearestEdge == gate.Edge && MathF.Abs(projAlong - gate.Along) <= gate.Half + 0.01f;
                    inGate = inGate
                        && signedDist >= minPerimX - 0.01f
                        && signedDist <= maxPerimX + 0.01f;

                    var hasPerimeter = profile.TryClassifyPerimeterPreview(signedDist, inGate, out var perimZone);
                    if (!inside && !hasPerimeter) continue;

                    var zone = hasPerimeter ? perimZone : RoadZone.PlotPad;
                    var entry = new PlotColumnEntry(targetY, signedDist, inside, inGate, zone, PlotIndex: pi, PadY: padY, GroundY: groundY, Shift: shift);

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
            AddSteps(cols, pi, plot, profile, gates, padY, groundY, sampleSurfaceY, StepReach(profile, level is not null));
            if (profile.Posts) AddPosts(cols, pi, plot, profile, gates, padY, groundY);
            WalkGeometry.Lay(cols, pi, plot, profile, gates, padY);
        }

        var interiors = new Dictionary<int, InteriorPlan>();
        for (var pi = 0; pi < planned.Count; pi++)
            if (planned[pi] is { Profile.Layout: not null, Shape.Points.Count: >= 3 } plot && PolygonAreaCells(plot.Shape.Points) >= 1f &&
                InteriorGeometry.Lay(cols, pi, plot.Shape, profiles[pi]) is { } laid) interiors[pi] = laid;

        var underPonds = new Dictionary<(int X, int Z), PlotColumnEntry>();
        for (var pi = 0; pi < planned.Count; pi++)
            if (planned[pi] is { Profile.Pond: { } inside, Shape.Points.Count: >= 3 } around && PolygonAreaCells(around.Shape.Points) >= 1f)
                PondGeometry.Rasterize(cols, underPonds, pi, around.Shape, inside, sampleSurfaceY, RoomTaken(cols, pi, profiles[pi]));
        for (var pi = 0; pi < planned.Count; pi++)
        {
            if (planned[pi] is not { Profile.IsPond: true, Shape.Points.Count: >= 3 } pond || PolygonAreaCells(pond.Shape.Points) < 1f) continue;
            var (area, around) = PondGeometry.Rasterize(cols, underPonds, pi, pond.Shape, pond.Profile, sampleSurfaceY, own: levels ? pond.Level : null);
            validPlots++;
            totalArea += area * 0.25f;
            totalPerim += around * 0.5f;
        }

        return new PlotFootprint(cols, validPlots, totalArea, totalPerim) { UnderPonds = underPonds, Interiors = interiors, SmallerWalks = smaller };
    }

    /// <summary>How far the plot's own parts and its stairs come in from its edge, in cells: a pond in it starts after them.</summary>
    private static int RoomTaken(Dictionary<(int X, int Z), PlotColumnEntry> cols, int plotIndex, PlotProfile profile)
    {
        var most = -profile.MinInnerCells;
        if (profile.StepsGoInside && profile.Steps != GateSteps.None)
            foreach (var col in cols.Values)
                if (col.PlotIndex == plotIndex && col is { InsidePlot: true, Part: PlotPart.Step or PlotPart.StepWall }) most = MathF.Max(most, 1 - col.SignedEdgeDistCells);
        return (int)MathF.Ceiling(MathF.Max(0f, most));
    }

    /// <summary>The columns of a plot that have water, or lie at it: what lies in it with water, and its moat.</summary>
    public static IEnumerable<(int X, int Z)> AtWater(IReadOnlyList<PlannedPlot> planned, PlotFootprint of) =>
        of.Columns is null ? [] : of.Columns.Where(c => planned[c.Value.PlotIndex].Profile is var p && (c.Value.Inner || p.IsPond || p.HasMoat || (c.Value.Part == PlotPart.Laid && p.Layout!.HasWater))).Select(c => c.Key);

    /// <summary>The line around everything that lies outside a plot or pond, to show while it's drawn.</summary>
    /// <param name="line">Its edge, either way around.</param>
    /// <param name="square">Right-angled at the corners, instead of round.</param>
    public static List<(float X, float Z)> OutsideLine(IReadOnlyList<(float X, float Z)> line, float margin, bool square)
    {
        var around = new List<(float X, float Z)>();
        var n = line.Count;
        var twice = 0f;
        for (var i = 0; i < n; i++) twice += line[i].X * line[(i + 1) % n].Z - line[(i + 1) % n].X * line[i].Z;
        var way = twice < 0 ? -1 : 1;
        (float X, float Z) Out(int i)
        {
            var (a, b) = (line[i], line[(i + 1) % n]);
            float dx = b.X - a.X, dz = b.Z - a.Z, length = float.Hypot(dx, dz);
            return length < 1e-4f ? default : (dz / length * way, -dx / length * way);
        }
        for (var i = 0; i < n; i++)
        {
            var at = line[i];
            var (before, after) = (Out((i + n - 1) % n), Out(i));
            if (before == default || after == default) continue;
            float cos = before.X * after.X + before.Z * after.Z, turn = (before.X * after.Z - before.Z * after.X) * way;
            // To where the two sides meet, but not far out at a sharp corner.
            var reach = MathF.Sqrt(2f / MathF.Max(0.01f, 1f + cos));
            if (turn <= 0 || cos > 0.9f || (square && reach <= FurthestCorner))
            {
                float mx = before.X + after.X, mz = before.Z + after.Z, m = float.Hypot(mx, mz);
                if (m > 1e-3f) around.Add((at.X + mx / m * margin * MathF.Min(reach, FurthestCorner), at.Z + mz / m * margin * MathF.Min(reach, FurthestCorner)));
                continue;
            }
            float from = MathF.Atan2(before.Z, before.X), by = MathF.Atan2(turn, cos) * way;
            const int steps = 6;
            for (var k = 0; k <= steps; k++)
            {
                var (sin, c) = MathF.SinCos(from + by * k / steps);
                around.Add((at.X + c * margin, at.Z + sin * margin));
            }
        }
        return around;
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

    /// <summary>The furthest that stairs or a ramp can reach from the plot.</summary>
    /// <param name="own">The plot has an elevation of its own, and the ground can be anywhere.</param>
    private static int StepReach(PlotProfile profile, bool own) => profile.Steps == GateSteps.None || profile.GateWidthCells <= 0
        ? 0
        : own ? 48
        : Math.Min(48, (Math.Abs(profile.ElevationOffsetCells) + 8) * profile.StepRun);

    /// <summary>Stairs or a ramp at each gate, between the pad and the ground outside. Outside the plot they start at the pad;
    /// inside it the gate is level with the ground and they start behind it.</summary>
    private static void AddSteps(
        Dictionary<(int X, int Z), PlotColumnEntry> cols, int plotIndex, PlotShape plot, PlotProfile profile,
        List<GateSpot> gates, int pad, int groundY, Func<int, int, float?> sampleSurfaceY, int reach)
    {
        if (reach == 0) return;
        var run = profile.StepRun;
        var ramp = profile.Steps == GateSteps.Ramp;
        float outer = MathF.Max(profile.MaxOuterCells, 0f), inner = MathF.Max(-profile.MinEdgeCells, 0f);
        foreach (var gate in gates)
        {
            float nx = gate.Uz, nz = -gate.Ux;
            if (PointInPolygon(gate.X + nx, gate.Z + nz, plot.Points)) (nx, nz) = (-nx, -nz);

            int? Ground(float x, float z) =>
                sampleSurfaceY((int)MathF.Round(x), (int)MathF.Round(z)) is { } y ? (int)MathF.Ceiling(y - 0.001f) - 1 : null;
            int? GroundAt(float distance) => Ground(gate.X + nx * (outer + distance), gate.Z + nz * (outer + distance));

            if (GroundAt(1) is not { } first || Math.Abs(pad - first) < 2) continue;

            // Inside when there is room for them; a small plot gets them outside after all.
            var steps = Math.Abs(pad - first) - (ramp ? 0 : 1);
            var inside = profile.StepsGoInside && Fits(inner + steps * run + 1);
            bool Fits(float depth)
            {
                foreach (var across in (ReadOnlySpan<float>)[-gate.Half, 0, gate.Half])
                    if (!PointInPolygon(gate.X - nx * depth + gate.Ux * across + 0.01f, gate.Z - nz * depth + gate.Uz * across + 0.01f, plot.Points)) return false;
                return true;
            }

            int from = inside ? first : pad, way;
            if (inside)
            {
                way = pad > first ? 1 : -1;
            }
            else
            {
                way = pad > first ? -1 : 1;
                steps = 0;
                while ((steps + 1) * run <= reach)
                {
                    var level = pad + way * (steps + 1);
                    if (GroundAt(steps * run + 1) is not { } ground || (way < 0 ? level <= ground : level >= ground)) break;
                    steps++;
                }
                if (steps == 0) continue;
                if (ramp) steps++; // stairs end with a step onto the ground, a ramp runs out on it
            }

            var length = steps * run;
            var side = gate.Half + 1f;
            float start = inside ? inner : outer, near = inside ? -outer : 0f, turn = inside ? -1f : 1f;
            float ex = gate.X + nx * turn * (start + length), ez = gate.Z + nz * turn * (start + length);
            float sx = gate.X + nx * turn * near, sz = gate.Z + nz * turn * near;
            var x0 = (int)MathF.Floor(MathF.Min(sx, ex) - side - 1);
            var x1 = (int)MathF.Ceiling(MathF.Max(sx, ex) + side + 1);
            var z0 = (int)MathF.Floor(MathF.Min(sz, ez) - side - 1);
            var z1 = (int)MathF.Ceiling(MathF.Max(sz, ez) + side + 1);
            for (var cz = z0; cz <= z1; cz++)
            {
                for (var cx = x0; cx <= x1; cx++)
                {
                    float dx = cx - gate.X, dz = cz - gate.Z;
                    var away = (dx * nx + dz * nz) * turn - start;
                    var beside = MathF.Abs(dx * gate.Ux + dz * gate.Uz);
                    if (away > length + 0.01f || beside > side + 0.01f) continue;
                    var had = cols.TryGetValue((cx, cz), out var there);
                    if (inside ? !had || there.PlotIndex != plotIndex || there.Part != PlotPart.None : had) continue;

                    if (away <= 0.01f)
                    {
                        // The way through the wall, and over a moat, at the height of the ground outside.
                        if (inside && there.InGate)
                            cols[(cx, cz)] = there with { SurfaceY = first, Zone = RoadZone.PlotGate, Part = PlotPart.Step };
                        continue;
                    }

                    var step = Math.Clamp((int)MathF.Ceiling((away - 0.01f) / run), 1, steps);
                    var level = from + way * step;
                    var entry = new PlotColumnEntry(level, inside ? there.SignedEdgeDistCells : outer + away, false, false, RoadZone.PlotGate,
                        plotIndex, PlotPart.Step, 0, pad, groundY);
                    if (beside > gate.Half + 0.01f)
                    {
                        // Stairs that lie in a cut get walls at their sides: up to the pad inside, up to the ground outside.
                        if (way > 0 && (inside ? pad : Ground(cx, cz)) is { } bank && bank > level)
                            cols[(cx, cz)] = entry with { Zone = RoadZone.Wall, Part = PlotPart.StepWall, PartTop = bank };
                        continue;
                    }
                    if (ramp)
                    {
                        // The surface runs evenly from one height to the other; a cell holds the part of it above its floor.
                        var height = from + 1 + way * (away - 0.5f) / run;
                        var cell = (int)MathF.Ceiling(height) - 1;
                        entry = entry with { SurfaceY = cell + MathF.Min(height - cell, 0.99f) };
                    }
                    cols[(cx, cz)] = entry;
                }
            }
        }
    }

    /// <summary>A post of 3 by 3 blocks on each corner and on both sides of each gate, one block higher than the wall.</summary>
    private static void AddPosts(
        Dictionary<(int X, int Z), PlotColumnEntry> cols, int plotIndex, PlotShape plot, PlotProfile profile,
        List<GateSpot> gates, int padY, int groundY)
    {
        if (profile.HighestPart is not { } highest) return;
        var top = padY + Math.Max(highest.MaxY, 2);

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
                        cols[(cx, cz)] = new PlotColumnEntry(padY, profile.MaxOuterCells + 1f, false, false, RoadZone.Wall, plotIndex, PlotPart.Post, top, padY, groundY);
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

    /// <summary>How far a place outside is from an outline whose corners stay square further out: next to a corner, how far
    /// it is from the lines of both its sides, whichever is more.</summary>
    internal static float SquareDistance(float px, float pz, IReadOnlyList<RoadPoint> pts)
    {
        var (dist, edge, along, length) = NearestEdge(px, pz, pts);
        const float near = 1e-3f;
        if (along > near && along < length - near) return dist;
        var n = pts.Count;
        var corner = along <= near ? edge : (edge + 1) % n;
        var far = 0f;
        var at = pts[corner];
        foreach (var step in (ReadOnlySpan<int>)[1, n - 1])
        {
            var to = (corner + step) % n;
            while (to != corner && pts[to] == at) to = (to + step) % n;
            float dx = pts[to].CellX - at.CellX, dz = pts[to].CellZ - at.CellZ, len = MathF.Sqrt(dx * dx + dz * dz);
            if (len > 0f) far = MathF.Max(far, MathF.Abs((px - at.CellX) * dz - (pz - at.CellZ) * dx) / len);
        }
        return MathF.Max(far, dist / FurthestCorner);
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
