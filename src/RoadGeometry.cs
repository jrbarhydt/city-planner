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

/// <summary>One planned road, canal, or bridge chain paired with its own profile snapshot so mixed styles intersect cleanly.</summary>
public sealed class PlannedChain(RoadProfile profile, bool hugTerrain, RoadChain chain, string styleName = "", long replacingEntryId = 0,
    int heightCells = 0, bool levelEnds = false, int? level = null)
{
    public const int MinHeightCells = -12;
    public const int MaxHeightCells = 16;

    /// <summary>For <see cref="Reach"/>: all of it, or nothing yet.</summary>
    public const int Whole = 0, NotYet = -1;

    public RoadProfile Profile { get; set; } = profile;
    public bool HugTerrain { get; set; } = hugTerrain;
    public RoadChain Chain { get; } = chain;
    public string StyleName { get; set; } = styleName;
    /// <summary>The name that a player gave it, or nothing.</summary>
    public string Name { get; set; } = "";
    /// <summary>When non-zero, building this chain updates/replaces an existing built Network entry cleanly.</summary>
    public long ReplacingEntryId { get; set; } = replacingEntryId;

    /// <summary>How far a road, or a canal's water, is above or below the ground. Bridges have it in their own settings.</summary>
    public int HeightCells { get; set; } = Math.Clamp(heightCells, MinHeightCells, MaxHeightCells);

    /// <summary>A raised or sunken road stays at its height up to the ends, instead of leading to the ground there.</summary>
    public bool LevelEnds { get; set; } = levelEnds;

    /// <summary>The elevation it is built at, as if the ground were flat there: the cell over that ground. Its height counts from
    /// there. Null: it follows the ground.</summary>
    public int? Level { get; set; } = level;

    /// <summary>It stays at its elevation over its whole length, up to both ends.</summary>
    public bool IsFlat => LevelEnds && Level is not null;

    /// <summary>It isn't simply on the ground: raised, sunken or at an elevation of its own.</summary>
    public bool IsRaised => HeightCells != 0 || Level is not null;

    /// <summary>How far from its first point it is built, in cells along it: <see cref="Whole"/> unless it is built in parts.</summary>
    public int Reach { get; set; }

    public bool FollowsGround => HugTerrain && !IsRaised && !Profile.HasDetails;

    public PlannedChain Clone() => new(Profile.Clone(), HugTerrain, Chain.Clone(), StyleName, ReplacingEntryId, HeightCells, LevelEnds, Level) { Reach = Reach, Name = Name };
}

/// <summary>One rasterized horizontal column belonging to a planned road, canal, or bridge cross-section.</summary>
public readonly record struct RoadCell(
    float SurfaceY,
    float SignedLateralCells,
    RoadZone Zone,
    bool IntersectedByRoadway,
    int ChainIndex = 0,
    bool IsBridgePier = false,
    bool IsBridgeAbutment = false,
    int BridgeVaultDrop = 0,
    bool IsBridgeDeck = false,
    bool OnBuilt = false) // lies on something City Planner built, which may be cut or replaced
{
    /// <summary>Its place in the parts that have posts or arches.</summary>
    internal PartPlace[]? Places { get; init; }

    /// <summary>Another road of the plan will come through here: no roof, posts or arches.</summary>
    internal bool OpenAbove { get; init; }
}

/// <summary>A column in a multi-style blueprint that can hold both a surface/overpass layer and an underpass channel (e.g. bridge over canal).</summary>
public readonly record struct MultiRoadCell(
    RoadCell Primary,
    RoadCell? Underpass = null);

/// <summary>
/// Deterministic road geometry (straight segments and quadratic Bezier curves with freeform cross-section profiles)
/// shared by the client map overlay and the server cost preview / builder. Works in world voxel cell coordinates
/// (1 cell = 0.5 m).
/// </summary>
internal static class RoadGeometry
{
    public const int DeepestFillCells = 64; // the same for what is built at an elevation of its own
    public const int MaxEmbankmentCells = 16; // up to 8.0 m fill beneath a raised road/foundation
    public const int HeadroomCells = 6;       // 3.0 m clear walking/riding height above road surface
    public const int CanalHeadroomCells = 24; // 12.0 m clear sky opening above canal trenches so hillsides never leave floating grass shelves
    public const int TerrainCellsPerItem = 16;
    private const float CrossingSine = 0.42f; // about 25 degrees: roads that meet at less run along each other
    private const float TouchCells = 1.5f;    // ends this close to each other are joined
    private const float EndPlaneSlack = 0.15f, EndRounding = 0.01f;
    private const float ToCorner = 1.4143f;   // from the last point of a canal to the corners of its end, by its half width

    /// <summary>Result of rasterizing mixed-style chains (roads, canals, bridges) together.</summary>
    public readonly record struct MultiFootprint(
        Dictionary<(int X, int Z), MultiRoadCell> Columns,
        int RoadSegments,
        int CanalSegments,
        int BridgeSegments,
        float TotalLengthMetres,
        float MaxSlopePercent);

    private readonly record struct MultiRasterEntry(MultiRoadCell Multi, float AbsDist, bool IsFloating, bool IsCanal);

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

    /// <summary>Whether it passes over what is below it.</summary>
    public static bool IsFloatingProfile(RoadProfile p)
    {
        if (p.IsBridge) return true;
        if (p.Boxes.Count == 0 || p.HasWater) return false;
        var minBoxY = int.MaxValue;
        for (var i = 0; i < p.Boxes.Count; i++)
        {
            if (p.Boxes[i].FillToGround) return false;
            if (p.Boxes[i].MinY < minBoxY) minBoxY = p.Boxes[i].MinY;
        }
        return minBoxY >= 2;
    }

    /// <summary>
    /// Computes longitudinal bridge elevation offset, pier placement, and underside vault drop along a bridge span.
    /// Strictly bounds the deck slope to &lt;= 0.42 vertical cells per horizontal cell (at most 1 voxel step per ~2.4
    /// tiles) so every bridge is smoothly walkable in Enshrouded without jumping or hitting 2-block cliffs.
    /// </summary>
    public static (float ExtraY, bool IsPier, bool IsAbutment, int VaultDrop) EvalBridgeLongitudinal(
        BridgeSpec spec, float spanT, float totalSpanCells, float baseGradeSlope = 0f)
    {
        const float maxTotalWalkableSlope = 0.44f; // <= 1 vertical tile per ~2.3 horizontal tiles (guaranteed walkable even diagonally)
        var archSlopeBudget = MathF.Max(0.08f, maxTotalWalkableSlope - MathF.Min(0.36f, MathF.Abs(baseGradeSlope)));

        var t = Math.Clamp(spanT, 0f, 1f);
        var arcPos = t * totalSpanCells;
        var distFromEndCells = MathF.Min(arcPos, totalSpanCells - arcPos);

        // Cap total mid-span crown height by what the span length can comfortably climb within the walkable slope budget.
        var halfSpan = totalSpanCells * 0.5f;
        var maxCrown = MathF.Max(0f, (halfSpan - 1.5f) * archSlopeBudget);
        var requestedPeak = spec.DeckClearanceCells + spec.ArchRiseCells;
        var effectivePeak = MathF.Min(requestedPeak, maxCrown);

        float extraY = 0f;
        if (effectivePeak > 0.01f && totalSpanCells > 2f)
        {
            var effClearance = MathF.Min(spec.DeckClearanceCells, effectivePeak);
            var effArch = MathF.Max(0f, effectivePeak - effClearance);

            // Linear gentle ramp up to DeckClearanceCells + gentle parabolic arch, strictly clamped by distFromEndCells * archSlopeBudget
            // so adjacent horizontal tiles NEVER step up by more than 1 voxel block anywhere on the bridge.
            var clrRamp = effClearance > 0f ? MathF.Min(effClearance, distFromEndCells * (archSlopeBudget * 0.90f)) : 0f;
            var archTerm = 4f * t * (1f - t) * effArch;
            extraY = MathF.Min(clrRamp + archTerm, distFromEndCells * archSlopeBudget);
        }

        var isAbutment = arcPos <= 1.0f || (totalSpanCells - arcPos) <= 1.0f;

        var numBays = 1;
        var isPier = isAbutment;
        if (spec.PierSpacingCells > 0 && totalSpanCells >= spec.PierSpacingCells * 1.15f)
        {
            numBays = Math.Max(2, (int)MathF.Round(totalSpanCells / spec.PierSpacingCells));
            var halfPier = MathF.Max(0.5f, spec.PierWidthCells * 0.5f);
            for (var k = 1; k < numBays; k++)
            {
                var center = totalSpanCells * (k / (float)numBays);
                if (MathF.Abs(arcPos - center) <= halfPier)
                {
                    isPier = true;
                    break;
                }
            }
        }

        var vaultDrop = 0;
        if (spec.VaultedUnderside && !isAbutment)
        {
            var bayPos = t * numBays;
            var bayT = bayPos - MathF.Floor(bayPos);
            if (t >= 0.9999f) bayT = 1f;
            var u = 2f * bayT - 1f;
            var maxVault = Math.Clamp((int)MathF.Ceiling(effectivePeak) + 1, 1, 6);
            vaultDrop = (int)MathF.Round(u * u * maxVault);
        }

        return (extraY, isPier, isAbutment, vaultDrop);
    }

    /// <summary>Computes horizontal cell bounds enclosing all mixed-style chains expanded by each chain's own profile width.</summary>
    public static bool TryBoundsMulti(IReadOnlyList<PlannedChain> planned,
        out int minX, out int maxX, out int minZ, out int maxZ)
    {
        minX = int.MaxValue;
        maxX = int.MinValue;
        minZ = int.MaxValue;
        maxZ = int.MinValue;
        var any = false;

        for (var i = 0; i < planned.Count; i++)
        {
            var pc = planned[i];
            if (pc.Chain.Points.Count < 2 || pc.Profile.Boxes.Count == 0) continue;
            var pad = (int)MathF.Ceiling(pc.Profile.MaxOuterCells * (pc.Profile.HasFlatEnds ? ToCorner : 1f)) + 1;
            foreach (var pt in pc.Chain.Points)
            {
                if (pt.CellX - pad < minX) minX = pt.CellX - pad;
                if (pt.CellX + pad > maxX) maxX = pt.CellX + pad;
                if (pt.CellZ - pad < minZ) minZ = pt.CellZ - pad;
                if (pt.CellZ + pad > maxZ) maxZ = pt.CellZ + pad;
                any = true;
            }
            foreach (var ctrl in pc.Chain.Controls)
            {
                if (ctrl is not { } c) continue;
                if (c.CellX - pad < minX) minX = c.CellX - pad;
                if (c.CellX + pad > maxX) maxX = c.CellX + pad;
                if (c.CellZ - pad < minZ) minZ = c.CellZ - pad;
                if (c.CellZ + pad > maxZ) maxZ = c.CellZ + pad;
            }
        }
        return any;
    }

    /// <summary>
    /// Rasterizes mixed-style road &amp; canal chains together so different presets form crisp cross-style intersections
    /// (side street cuts cleanly through boulevard curbs/sidewalks; branch canal opens through main quay wall) and
    /// floating bridges pass cleanly overhead above canals.
    /// </summary>
    /// <param name="meet">Roads that are already built. Planned ones take their height where they cross.</param>
    /// <param name="levels">The surface is that of the world, so what has an elevation of its own is built there. Else all of it is on
    /// the surface that is given.</param>
    /// <param name="plots">Plots of the same plan: a road at their height stays level up to them.</param>
    public static MultiFootprint RasterizeMulti(
        IReadOnlyList<PlannedChain> planned,
        Func<int, int, float?> sampleSurfaceCellY,
        float? lockedCanalSurfaceY = null,
        Func<RoadPoint, bool>? isOpenCanalEnd = null,
        Func<int, int, float?>? sampleGroundCellY = null,
        IReadOnlyList<PlannedChain>? meet = null,
        bool levels = false,
        IReadOnlyList<PlannedPlot>? plots = null)
    {
        var working = new Dictionary<(int X, int Z), MultiRasterEntry>();
        var lines = LineUpRoads(planned, meet, sampleSurfaceCellY, levels, plots);

        // Share one flat horizontal waterline across all level-elevation (canal) chains in the blueprint.
        // If connecting into an existing flooded canal/water body, lock directly onto its exact waterline!
        float? flatCanalY = lockedCanalSurfaceY;
        if (!flatCanalY.HasValue)
        {
            var minCanalY = float.MaxValue;
            // One with an elevation of its own sets it for all of them.
            foreach (var pc in planned)
                if (levels && pc is { Level: { } itsLevel, Profile.LevelElevation: true, Chain.Points.Count: >= 2 }) minCanalY = MathF.Min(minCanalY, itsLevel + pc.HeightCells);
            var isSet = minCanalY < float.MaxValue;
            for (var i = 0; i < planned.Count && !isSet; i++)
            {
                var pc = planned[i];
                if (!pc.Profile.LevelElevation || pc.Chain.Points.Count < 2) continue;
                foreach (var pt in pc.Chain.Points)
                    if (sampleSurfaceCellY(pt.CellX, pt.CellZ) is { } sy && sy + pc.HeightCells < minCanalY)
                        minCanalY = sy + pc.HeightCells;
            }
            if (minCanalY < float.MaxValue)
                flatCanalY = minCanalY;
        }
        if (flatCanalY is { } water && planned.Any(p => p.Profile.LevelElevation && (p.HeightCells > 0 || (levels && p.Level is not null)))) ClimbToBridges(planned, lines, water);

        var roadSegs = 0;
        var canalSegs = 0;
        var bridgeSegs = 0;
        var totalLengthM = 0f;
        var maxSlope = 0f;

        for (var chainIdx = 0; chainIdx < planned.Count; chainIdx++)
        {
            var pc = planned[chainIdx];
            var profile = pc.Profile;
            var chain = pc.Chain;
            if (profile.Boxes.Count == 0 || chain.Points.Count < 2) continue;

            // The pieces of one road are put together first. Otherwise the round end of one piece could win a column from
            // another road, where the road's own next piece belongs.
            var own = new Dictionary<(int X, int Z), MultiRasterEntry>();
            var effectiveHug = pc.FollowsGround;
            var maxRadius = profile.MaxOuterCells;
            var maxRadiusSq = maxRadius * maxRadius;
            var pad = (int)MathF.Ceiling(maxRadius);
            var isFloating = IsFloatingProfile(profile);
            var pts = chain.Points;

            var isCanalProfile = profile.HasWater || profile.LevelElevation;
            var wpY = new float?[pts.Count];
            for (var i = 0; i < pts.Count; i++)
            {
                if (profile.LevelElevation)
                {
                    wpY[i] = flatCanalY;
                }
                else if (levels && pc.Level is { } itsOwn)
                {
                    float y = itsOwn;
                    if (profile.IsBridge && (i == 0 || i == pts.Count - 1)) y = RaisedEndAt(lines, pts[i], levels) ?? y;
                    wpY[i] = profile.IsBridge && flatCanalY is { } canalY ? MathF.Max(y, canalY) : y;
                }
                else
                {
                    var y = sampleSurfaceCellY(pts[i].CellX, pts[i].CellZ);
                    // For bridges, if an endpoint sits inside a sunken water trench, lift it to the nearby dry bank
                    // (and never below a planned canal waterline) so bridges always arch OVER water, never dip down into it!
                    if (profile.IsBridge)
                    {
                        var bankY = y;
                        var highSides = 0;
                        ReadOnlySpan<(int dx, int dz)> ring = [(-3, 0), (3, 0), (0, -3), (0, 3)];
                        foreach (var (rdx, rdz) in ring)
                        {
                            if (sampleSurfaceCellY(pts[i].CellX + rdx, pts[i].CellZ + rdz) is { } ny)
                            {
                                if (y.HasValue && ny > y.Value + 1.5f)
                                {
                                    highSides++;
                                    if (bankY is null || ny > bankY.Value)
                                        bankY = ny;
                                }
                            }
                        }
                        // Only lift out of a sunken trench/canal (high banks on >=2 sides or below canal waterline),
                        // never yank a ground endpoint up onto an adjacent 1-sided house wall!
                        if (bankY.HasValue && y.HasValue && (highSides >= 2 || (flatCanalY.HasValue && y.Value < flatCanalY.Value)))
                            y = bankY;
                        if (i == 0 || i == pts.Count - 1) y = RaisedEndAt(lines, pts[i], levels) ?? y;
                        if (flatCanalY.HasValue && (!y.HasValue || y.Value < flatCanalY.Value))
                            y = flatCanalY.Value;
                    }
                    wpY[i] = y;
                }
            }

            // For multi-segment bridges, compute total chain arc length so arch & piers span the whole bridge smoothly.
            float totalChainArc = 0f;
            float[]? segStartArc = null;
            if (profile.IsBridge)
            {
                segStartArc = new float[pts.Count];
                for (var si = 0; si < pts.Count - 1; si++)
                {
                    segStartArc[si] = totalChainArc;
                    var pa = pts[si];
                    var pb = pts[si + 1];
                    if (chain.ControlAt(si) is { } cc)
                    {
                        var st = CurveSubdivisions(pa, cc, pb);
                        float px0 = pa.CellX, pz0 = pa.CellZ;
                        for (var k = 1; k <= st; k++)
                        {
                            var (nx, nz) = EvalQuad(pa, cc, pb, k / (float)st);
                            totalChainArc += Hypot(nx - px0, nz - pz0);
                            px0 = nx;
                            pz0 = nz;
                        }
                    }
                    else
                    {
                        totalChainArc += Hypot(pb.CellX - pa.CellX, pb.CellZ - pa.CellZ);
                    }
                }
                segStartArc[pts.Count - 1] = totalChainArc;
            }

            for (var i = 0; i < pts.Count - 1; i++)
            {
                var a = pts[i];
                var b = pts[i + 1];
                var ctrl = chain.ControlAt(i);
                var yA = wpY[i] ?? wpY[i + 1];
                var yB = wpY[i + 1] ?? wpY[i];
                // Roads and Bridges ALWAYS clip flat at their ends so wide road endcaps never spill into canals or bridge entrances.
                // Canals honor SealEnds, EXCEPT any end that joins an existing canal/water body auto-opens so water flows freely!
                var openStart = isCanalProfile && isOpenCanalEnd is not null && isOpenCanalEnd(a);
                var openEnd = isCanalProfile && isOpenCanalEnd is not null && isOpenCanalEnd(b);
                var clipStart = (!isCanalProfile || !profile.SealEnds || openStart) && i == 0;
                var clipEnd = (!isCanalProfile || !profile.SealEnds || openEnd) && i == pts.Count - 2;
                var flatStart = !clipStart && i == 0 && !EndsInSide(planned, chainIdx, a);
                var flatEnd = !clipEnd && i == pts.Count - 2 && !EndsInSide(planned, chainIdx, b);
                var chainArcBase = segStartArc is not null ? segStartArc[i] : 0f;
                var line = lines[chainIdx];
                var extendStart = line is not null && clipStart ? line.ExtendStart : 0f;
                var extendEnd = line is not null && clipEnd ? line.ExtendEnd : 0f;
                if (line is not null && line.Heights.Count > 0)
                {
                    yA = line.HeightAt(line.PointArcs[i]);
                    yB = line.HeightAt(line.PointArcs[i + 1]);
                }

                if (ctrl is { } c)
                {
                    var steps = CurveSubdivisions(a, c, b);
                    var subX = new float[steps + 1];
                    var subZ = new float[steps + 1];
                    var cumLen = new float[steps + 1];
                    subX[0] = a.CellX;
                    subZ[0] = a.CellZ;
                    for (var s = 1; s <= steps; s++)
                    {
                        var (px, pz) = EvalQuad(a, c, b, s / (float)steps);
                        subX[s] = px;
                        subZ[s] = pz;
                        cumLen[s] = cumLen[s - 1] + Hypot(px - subX[s - 1], pz - subZ[s - 1]);
                    }
                    var arcCells = cumLen[steps];
                    if (arcCells < 0.01f) continue;

                    if (profile.IsBridge) bridgeSegs++;
                    else if (isCanalProfile) canalSegs++;
                    else roadSegs++;
                    var lenM = arcCells * 0.5f;
                    totalLengthM += lenM;
                    if (yA is null || yB is null) continue;

                    var slope = MathF.Abs((yB.Value - yA.Value) * 0.5f) / MathF.Max(0.5f, lenM) * 100f;
                    if (!profile.LevelElevation && slope > maxSlope) maxSlope = slope;

                    // Compute exact end half-planes from the Bezier start/end tangents and apply them across ALL sub-capsules
                    // so interior sub-capsule rounded endcaps NEVER bleed backward past the bridge/road start or end!
                    (float Ox, float Oz, float Dx, float Dz)? startPlane = null;
                    (float Ox, float Oz, float Dx, float Dz)? endPlane = null;
                    if (clipStart)
                    {
                        var tx = c.CellX - a.CellX;
                        var tz = c.CellZ - a.CellZ;
                        if (tx == 0 && tz == 0) { tx = b.CellX - a.CellX; tz = b.CellZ - a.CellZ; }
                        var tl = Hypot(tx, tz);
                        if (tl > 1e-4f) startPlane = (a.CellX - tx / tl * extendStart, a.CellZ - tz / tl * extendStart, tx / tl, tz / tl);
                    }
                    if (clipEnd)
                    {
                        var tx = b.CellX - c.CellX;
                        var tz = b.CellZ - c.CellZ;
                        if (tx == 0 && tz == 0) { tx = b.CellX - a.CellX; tz = b.CellZ - a.CellZ; }
                        var tl = Hypot(tx, tz);
                        if (tl > 1e-4f) endPlane = (b.CellX + tx / tl * extendEnd, b.CellZ + tz / tl * extendEnd, tx / tl, tz / tl);
                    }

                    for (var s = 0; s < steps; s++)
                    {
                        var sy0 = yA.Value + (yB.Value - yA.Value) * (cumLen[s] / arcCells);
                        var sy1 = yA.Value + (yB.Value - yA.Value) * (cumLen[s + 1] / arcCells);
                        if (line is not null && line.Heights.Count > 0)
                        {
                            sy0 = line.HeightAt(line.PointArcs[i] + cumLen[s]);
                            sy1 = line.HeightAt(line.PointArcs[i] + cumLen[s + 1]);
                            if (Raised(pc, levels))
                                maxSlope = MathF.Max(maxSlope, MathF.Abs(sy1 - sy0) / MathF.Max(1f, cumLen[s + 1] - cumLen[s]) * 100f);
                        }
                        var spanT0 = totalChainArc > 0.01f ? (chainArcBase + cumLen[s]) / totalChainArc : 0f;
                        var spanT1 = totalChainArc > 0.01f ? (chainArcBase + cumLen[s + 1]) / totalChainArc : 1f;
                        RasterizeCapsuleMulti(own, chainIdx, subX[s], subZ[s], sy0, subX[s + 1], subZ[s + 1], sy1,
                            profile, maxRadiusSq, pad, effectiveHug, isFloating,
                            clipStart && s == 0, clipEnd && s == steps - 1,
                            startPlane, endPlane,
                            spanT0, spanT1, totalChainArc, sampleGroundCellY ?? sampleSurfaceCellY, extendStart, extendEnd,
                            flatStart && s == 0, flatEnd && s == steps - 1);
                    }
                }
                else
                {
                    var lenCells = Hypot(b.CellX - a.CellX, b.CellZ - a.CellZ);
                    if (lenCells < 0.01f) continue;

                    if (profile.IsBridge) bridgeSegs++;
                    else if (isCanalProfile) canalSegs++;
                    else roadSegs++;
                    var lenM = lenCells * 0.5f;
                    totalLengthM += lenM;
                    if (yA is null || yB is null) continue;

                    var slope = MathF.Abs((yB.Value - yA.Value) * 0.5f) / MathF.Max(0.5f, lenM) * 100f;
                    if (!profile.LevelElevation && slope > maxSlope) maxSlope = slope;

                    // Where it meets other roads along the way, the road bends to their height.
                    if (line?.Between(line.PointArcs[i], line.PointArcs[i + 1]) is { Count: > 0 } stops)
                    {
                        float ux = (b.CellX - a.CellX) / lenCells, uz = (b.CellZ - a.CellZ) / lenCells;
                        // Exactly where the first and the last piece end: a column that only a middle one reached would get its height.
                        const float exact = EndPlaneSlack - EndRounding;
                        float fromStart = exact - extendStart, fromEnd = extendEnd - exact;
                        (float, float, float, float)? startAt = clipStart ? (a.CellX + ux * fromStart, a.CellZ + uz * fromStart, ux, uz) : null;
                        (float, float, float, float)? endAt = clipEnd ? (b.CellX + ux * fromEnd, b.CellZ + uz * fromEnd, ux, uz) : null;
                        stops.Add((lenCells, yB.Value));
                        var from = (Along: 0f, Y: yA.Value);
                        for (var k = 0; k < stops.Count; k++)
                        {
                            var to = stops[k];
                            var pieceSlope = MathF.Abs(to.Y - from.Y) / MathF.Max(1f, to.Along - from.Along) * 100f;
                            if (pieceSlope > maxSlope) maxSlope = pieceSlope;
                            RasterizeCapsuleMulti(own, chainIdx,
                                a.CellX + ux * from.Along, a.CellZ + uz * from.Along, from.Y,
                                a.CellX + ux * to.Along, a.CellZ + uz * to.Along, to.Y,
                                profile, maxRadiusSq, pad, effectiveHug, isFloating, clipStart && k == 0, clipEnd && k == stops.Count - 1,
                                startAt, endAt, 0f, 1f, totalChainArc, sampleGroundCellY ?? sampleSurfaceCellY, extendStart, extendEnd,
                                flatStart && k == 0, flatEnd && k == stops.Count - 1);
                            from = to;
                        }
                        continue;
                    }

                    var spanT0 = totalChainArc > 0.01f ? chainArcBase / totalChainArc : 0f;
                    var spanT1 = totalChainArc > 0.01f ? (chainArcBase + lenCells) / totalChainArc : 1f;
                    RasterizeCapsuleMulti(own, chainIdx, a.CellX, a.CellZ, yA.Value, b.CellX, b.CellZ, yB.Value,
                        profile, maxRadiusSq, pad, effectiveHug, isFloating, clipStart, clipEnd,
                        null, null,
                        spanT0, spanT1, totalChainArc, sampleGroundCellY ?? sampleSurfaceCellY, extendStart, extendEnd, flatStart, flatEnd);
                }
            }

            // Its line is worked out in full, so that a part of it lies exactly where it will in the end.
            if (pc.Reach == PlannedChain.NotYet) continue;
            var along = pc.Reach == PlannedChain.Whole ? null : AlongOf(pc);
            foreach (var (key, entry) in own)
            {
                if (along is not null && along.GetValueOrDefault(key, float.MaxValue) > pc.Reach) continue;
                if (!working.TryGetValue(key, out var other)) working[key] = entry;
                // The wall of a canal stays closed to one that isn't finished, or its water would run out there.
                else if (entry.IsCanal && other.IsCanal && planned[other.Multi.Primary.ChainIndex].Reach > 0 != along is not null)
                    working[key] = along is null ? entry : other;
                else working[key] = MergeMultiEntries(other, entry);
            }
        }

        var cols = new Dictionary<(int X, int Z), MultiRoadCell>(working.Count);
        foreach (var (key, entry) in working)
            cols[key] = entry.Multi;
        return new MultiFootprint(cols, roadSegs, canalSegs, bridgeSegs, totalLengthM, maxSlope);
    }

    /// <summary>The line of a road, canal or bridge as straight pieces, each with how far along the line it starts and ends.</summary>
    /// <param name="pointArcs">Gets how far along each point after the first is.</param>
    internal static List<(float X0, float Z0, float X1, float Z1, float Arc0, float Arc1)> PiecesOf(RoadChain chain, List<float>? pointArcs = null)
    {
        var pieces = new List<(float X0, float Z0, float X1, float Z1, float Arc0, float Arc1)>();
        var arc = 0f;
        for (var i = 0; i < chain.SegmentCount; i++)
        {
            RoadPoint a = chain.Points[i], b = chain.Points[i + 1];
            var control = chain.ControlAt(i);
            var steps = control is { } c0 ? CurveSubdivisions(a, c0, b) : 1;
            float px = a.CellX, pz = a.CellZ;
            for (var s = 1; s <= steps; s++)
            {
                var (nx, nz) = control is { } c ? EvalQuad(a, c, b, s / (float)steps) : (b.CellX, b.CellZ);
                var len = Hypot(nx - px, nz - pz);
                if (len > 1e-3f) pieces.Add((px, pz, nx, nz, arc, arc + len));
                arc += len;
                px = nx;
                pz = nz;
            }
            pointArcs?.Add(arc);
        }
        return pieces;
    }

    /// <summary>How long a road, canal or bridge is, in cells along it.</summary>
    public static float LengthOf(RoadChain chain) => PiecesOf(chain) is { Count: > 0 } pieces ? pieces[^1].Arc1 : 0f;

    /// <summary>The place that is so many cells along a line, and which way the line runs there.</summary>
    public static (float X, float Z, float DirX, float DirZ)? PlaceAt(RoadChain chain, float arc)
    {
        var pieces = PiecesOf(chain);
        if (pieces.Count == 0) return null;
        var at = pieces.FindIndex(p => arc <= p.Arc1);
        var (x0, z0, x1, z1, a0, a1) = pieces[at < 0 ? pieces.Count - 1 : at];
        float dx = (x1 - x0) / (a1 - a0), dz = (z1 - z0) / (a1 - a0), t = Math.Clamp(arc, a0, a1) - a0;
        return (x0 + dx * t, z0 + dz * t, dx, dz);
    }

    /// <summary>A line in two, for drawing: up to so many cells along it, and what comes after. Where it is cut is on whole cells.</summary>
    public static (RoadChain Before, RoadChain After) Split(RoadChain chain, float arc)
    {
        RoadChain first = new(), rest = new();
        static void Add(RoadChain to, RoadPoint a, RoadPoint? control, RoadPoint b)
        {
            if (to.Points.Count == 0) to.Points.Add(a);
            to.Points.Add(b);
            to.Controls.Add(control);
        }
        static RoadPoint Between(RoadPoint a, RoadPoint b, float t) =>
            new((int)MathF.Round(a.CellX + (b.CellX - a.CellX) * t), (int)MathF.Round(a.CellZ + (b.CellZ - a.CellZ) * t));
        List<float> arcs = [0f];
        PiecesOf(chain, arcs);
        for (var i = 0; i < chain.SegmentCount; i++)
        {
            RoadPoint a = chain.Points[i], b = chain.Points[i + 1];
            var control = chain.ControlAt(i);
            if (arcs[i + 1] <= arc)
            {
                Add(first, a, control, b);
            }
            else if (arcs[i] >= arc)
            {
                Add(rest, a, control, b);
            }
            else if (control is not { } c)
            {
                var cut = Between(a, b, (arc - arcs[i]) / (arcs[i + 1] - arcs[i]));
                Add(first, a, null, cut);
                Add(rest, cut, null, b);
            }
            else
            {
                var steps = CurveSubdivisions(a, c, b);
                var (t, at) = (0f, arcs[i]);
                float px = a.CellX, pz = a.CellZ;
                for (var s = 1; s <= steps; s++)
                {
                    var (nx, nz) = EvalQuad(a, c, b, s / (float)steps);
                    var len = Hypot(nx - px, nz - pz);
                    if (at + len >= arc)
                    {
                        t = (s - 1 + (len > 0 ? (arc - at) / len : 0f)) / steps;
                        break;
                    }
                    (px, pz, at) = (nx, nz, at + len);
                }
                var (x, z) = EvalQuad(a, c, b, t);
                var cut = new RoadPoint((int)MathF.Round(x), (int)MathF.Round(z));
                Add(first, a, Between(a, c, t), cut);
                Add(rest, cut, Between(c, b, t), b);
            }
        }
        return (first, rest);
    }

    /// <summary>
    /// For every column of a road, canal or bridge how far along the line it lies, in cells. Where the line comes by
    /// twice, the first time counts.
    /// </summary>
    public static Dictionary<(int X, int Z), float> AlongOf(PlannedChain road)
    {
        var width = road.Profile.MaxOuterCells + 0.5f;
        var pad = (int)MathF.Ceiling(width);
        var again = 3f * width + 4f; // further along than this it isn't a bend but another time
        var near = new Dictionary<(int X, int Z), (float Along, float Dist)>();
        var pieces = PiecesOf(road.Chain);
        if (road.Profile.HasFlatEnds) pad = (int)MathF.Ceiling(width * ToCorner);
        for (var i = 0; i < pieces.Count; i++)
        {
            var p = pieces[i];
            float dx = p.X1 - p.X0, dz = p.Z1 - p.Z0, len = p.Arc1 - p.Arc0;
            bool flatStart = road.Profile.HasFlatEnds && i == 0, flatEnd = road.Profile.HasFlatEnds && i == pieces.Count - 1;
            int x0 = (int)MathF.Floor(MathF.Min(p.X0, p.X1)) - pad, x1 = (int)MathF.Ceiling(MathF.Max(p.X0, p.X1)) + pad;
            int z0 = (int)MathF.Floor(MathF.Min(p.Z0, p.Z1)) - pad, z1 = (int)MathF.Ceiling(MathF.Max(p.Z0, p.Z1)) + pad;
            for (var z = z0; z <= z1; z++)
                for (var x = x0; x <= x1; x++)
                {
                    var far = ((x - p.X0) * dx + (z - p.Z0) * dz) / (len * len);
                    var t = Math.Clamp(far, 0f, 1f);
                    var dist = (far < 0f && flatStart) || (far > 1f && flatEnd)
                        ? MathF.Max(MathF.Abs(far - t) * len, MathF.Abs((x - p.X0) * dz - (z - p.Z0) * dx) / len)
                        : Hypot(x - p.X0 - dx * t, z - p.Z0 - dz * t);
                    if (dist > width) continue;
                    var along = p.Arc0 + len * t;
                    if (near.TryGetValue((x, z), out var had) && (along - had.Along > again || dist >= had.Dist - 1e-3f)) continue;
                    near[(x, z)] = (along, dist);
                }
        }
        return near.ToDictionary(n => n.Key, n => n.Value.Along);
    }

    /// <summary>
    /// Lets a planned road meet the roads that are already built as it would if they were in the same plan: where they cross,
    /// the lanes of either stay open and only curbs, sidewalks, medians and walls give way. A road that runs along a built
    /// one covers it instead.
    /// </summary>
    /// <param name="left">Gets the columns that are left as they are built, with the road they belong to.</param>
    public static MultiFootprint JoinBuiltRoads(
        MultiFootprint planned, IReadOnlyList<PlannedChain> chains, IReadOnlyList<PlannedChain> built,
        Func<int, int, float?> sampleSurfaceCellY, Dictionary<(int X, int Z), PlannedChain>? left = null)
    {
        const float sameLevelCells = 3f;
        if (planned.Columns is null || planned.Columns.Count == 0 || built.Count == 0) return planned;
        if (!TryBoundsMulti(chains, out var minX, out var maxX, out var minZ, out var maxZ)) return planned;
        built = built.Where(b => TryBoundsMulti([b], out var x0, out var x1, out var z0, out var z1) &&
                                 x0 <= maxX && x1 >= minX && z0 <= maxZ && z1 >= minZ).ToList();
        // Only where the built roads run matters here. Their heights are read below, column by column: their ends can lie
        // outside the ground that is loaded for this build.
        if (built.Count == 0 || RasterizeMulti(built, (_, _) => 0f, meet: chains).Columns is not { Count: > 0 } there) return planned;

        var cols = new Dictionary<(int X, int Z), MultiRoadCell>(planned.Columns.Count);
        foreach (var (key, col) in planned.Columns)
        {
            var cell = col.Primary;
            if (col.Underpass is not null || !IsPlainRoad(chains[cell.ChainIndex].Profile) ||
                !there.TryGetValue(key, out var other) || sampleSurfaceCellY(key.X, key.Z) is not { } top ||
                MathF.Abs(top - TopCells(built[other.Primary.ChainIndex].Profile, other.Primary) - cell.SurfaceY) > sameLevelCells ||
                !Crosses(chains[cell.ChainIndex].Chain, built[other.Primary.ChainIndex].Chain, key.X, key.Z, CrossingSine))
            {
                cols[key] = col;
                continue;
            }
            if ((int)other.Primary.Zone < (int)cell.Zone)
            {
                left?.Add(key, built[other.Primary.ChainIndex]);
                continue;
            }
            cols[key] = other.Primary.Zone == RoadZone.Roadway ? col with { Primary = cell with { IntersectedByRoadway = true } } : col;
        }
        return planned with { Columns = cols };
    }

    /// <summary>The line of one road on the ground: its height along the way, and how far each end reaches into the road it joins.</summary>
    private sealed class RoadLine(PlannedChain road)
    {
        public readonly PlannedChain Road = road;
        public List<(float X0, float Z0, float X1, float Z1, float Arc0, float Arc1)> Pieces = [];
        public readonly List<float> PointArcs = [0f];
        public readonly List<(float Arc, float Y)> Heights = [];
        public readonly List<(float From, float To, float Y)> Meets = []; // where other roads set the height of a raised one
        public float ExtendStart, ExtendEnd;
        public float Length => PointArcs[^1];

        /// <summary>Takes away what lies further along: the part of a built road that isn't there yet.</summary>
        public void CutAt(float arc)
        {
            Pieces.RemoveAll(p => p.Arc0 >= arc);
            if (Pieces.Count == 0 || Pieces[^1].Arc1 <= arc) return;
            var last = Pieces[^1];
            var t = (arc - last.Arc0) / (last.Arc1 - last.Arc0);
            Pieces[^1] = last with { X1 = last.X0 + (last.X1 - last.X0) * t, Z1 = last.Z0 + (last.Z1 - last.Z0) * t, Arc1 = arc };
        }

        public (int X, int Z) CellAt(float arc)
        {
            foreach (var p in Pieces)
            {
                if (arc > p.Arc1) continue;
                var t = Math.Clamp((arc - p.Arc0) / (p.Arc1 - p.Arc0), 0f, 1f);
                return ((int)MathF.Round(p.X0 + (p.X1 - p.X0) * t), (int)MathF.Round(p.Z0 + (p.Z1 - p.Z0) * t));
            }
            return (Road.Chain.Points[^1].CellX, Road.Chain.Points[^1].CellZ);
        }

        public bool Touches(RoadPoint at)
        {
            foreach (var p in Pieces)
            {
                float dx = p.X1 - p.X0, dz = p.Z1 - p.Z0;
                var t = Math.Clamp(((at.CellX - p.X0) * dx + (at.CellZ - p.Z0) * dz) / (dx * dx + dz * dz), 0f, 1f);
                if (Hypot(p.X0 + dx * t - at.CellX, p.Z0 + dz * t - at.CellZ) <= TouchCells) return true;
            }
            return false;
        }

        public float HeightAt(float arc) => Along(Heights, arc);

        /// <summary>The places between two waypoints where the height is set by another road, measured from the first.</summary>
        public List<(float Along, float Y)> Between(float from, float to)
        {
            var list = new List<(float Along, float Y)>();
            foreach (var (arc, y) in Heights)
                if (arc > from + 0.5f && arc < to - 0.5f) list.Add((arc - from, y));
            return list;
        }

        public void SetLevel(float from, float to, float y)
        {
            Heights.RemoveAll(h => h.Arc >= from - 0.5f && h.Arc <= to + 0.5f);
            var at = Heights.FindIndex(h => h.Arc > to);
            Heights.InsertRange(at < 0 ? Heights.Count : at, [(from, y), (to, y)]);
        }

        public void SetHeight(float arc, float y)
        {
            const float nearCells = 1.5f;
            for (var i = 0; i < Heights.Count; i++)
            {
                if (MathF.Abs(Heights[i].Arc - arc) > nearCells) continue;
                Heights[i] = (Heights[i].Arc, y);
                return;
            }
            var at = Heights.FindIndex(h => h.Arc > arc);
            Heights.Insert(at < 0 ? Heights.Count : at, (arc, y));
        }
    }

    /// <summary>
    /// Gives roads that meet the same height there: a road takes the height of the ones built or drawn before it, and of flat ones. A road that
    /// ends at another's centre line also reaches across its median. Bridges and canals have no entry.
    /// </summary>
    private static RoadLine?[] LineUpRoads(
        IReadOnlyList<PlannedChain> planned, IReadOnlyList<PlannedChain>? meet, Func<int, int, float?> sampleSurfaceCellY, bool levels, IReadOnlyList<PlannedPlot>? plots)
    {
        var lines = new RoadLine?[planned.Count];
        for (var i = 0; i < planned.Count; i++) lines[i] = LineOf(planned[i], sampleSurfaceCellY, levels);
        // Flat ones keep their height, and the others come to them.
        var order = Enumerable.Range(0, planned.Count).OrderBy(i => levels && planned[i].IsFlat ? 0 : 1).ToArray();
        for (var at = 0; at < order.Length; at++)
        {
            var i = order[at];
            if (lines[i] is not { } line) continue;
            for (var j = 0; j < at; j++)
                if (lines[order[j]] is { } earlier) MeetRoad(line, earlier, false, sampleSurfaceCellY, levels);
            for (var j = 0; meet is not null && j < meet.Count; j++)
                if (LineOf(meet[j], sampleSurfaceCellY, levels: false) is { } there)
                {
                    if (meet[j].Reach > 0) there.CutAt(meet[j].Reach);
                    MeetRoad(line, there, true, sampleSurfaceCellY, levels);
                }
            if (Raised(planned[i], levels)) Raise(planned, lines, order, at, sampleSurfaceCellY, levels, plots);
        }
        return lines;
    }

    private static bool Raised(PlannedChain road, bool levels) => road.HeightCells != 0 || (levels && road.Level is not null);

    /// <summary>
    /// Brings a road to its height above or below the ground. It keeps the height of the roads it meets, and leads to the
    /// ground at its ends, unless they are to stay level or something raised goes on there.
    /// </summary>
    private static void Raise(IReadOnlyList<PlannedChain> planned, RoadLine?[] lines, int[] order, int place, Func<int, int, float?> sampleSurfaceCellY, bool levels, IReadOnlyList<PlannedPlot>? plots)
    {
        var index = order[place];
        const float nearCells = 12f;   // past what an end may stand on, like the edge of a plot
        const float slopeCells = 2f;   // more than that between the end and there isn't the slope of the ground
        var line = lines[index]!;
        if (line.Heights.Count == 0 || line.Pieces.Count == 0) return;
        float lift = line.Road.HeightCells, length = line.Length, near = MathF.Min(nearCells, length / 2f);
        var level = levels ? line.Road.Level : null;
        float? Natural(float arc) => line.CellAt(arc) is var (x, z) ? sampleSurfaceCellY(x, z) : null;
        // At an elevation of its own the ground doesn't matter between the ends.
        float? Surface(float arc) => level ?? Natural(arc);

        // ---- where the height is given ----
        var meets = new List<(float From, float To, float Y)>();
        foreach (var m in line.Meets.OrderBy(m => m.From))
        {
            var from = meets.Count > 0 ? MathF.Max(m.From, meets[^1].To + 0.5f) : m.From;
            if (from <= m.To) meets.Add((from, m.To, m.Y));
        }
        for (var end = 0; end < 2; end++)
        {
            var arc = end == 0 ? 0f : length;
            if (meets.Exists(m => arc >= m.From - TouchCells && arc <= m.To + TouchCells)) continue;
            var at = line.Road.Chain.Points[end == 0 ? 0 : ^1];
            float? y = null;
            for (var j = 0; j < place && y is null; j++)
                if (Raised(planned[order[j]], levels) && lines[order[j]] is { } earlier) y = EndHeightAt(earlier, at);
            if (y is null && !line.Road.LevelEnds && !GoesOn(planned, lines, index, at, levels) && !(level is { } own && IsLevelAt(at, line.CellAt(end == 0 ? MathF.Min(6f, length) : MathF.Max(0f, length - 6f)), own + lift, sampleSurfaceCellY, plots))) y = Natural(arc);
            if (y is { } height) meets.Insert(end == 0 ? 0 : meets.Count, (arc, arc, height));
        }

        // Gentle, but a short road gets steeper ramps rather than never reaching its height.
        var most = MathF.Abs(lift);
        if (level is { } flat)
            foreach (var m in meets) most = MathF.Max(most, MathF.Abs(m.Y - flat - lift));
        var slope = Math.Clamp(most / MathF.Max(1f, length * 0.4f), 0.25f, 0.5f);

        // ---- the ground between the points, without what the road stands on where it meets something ----
        var ground = new List<(float Arc, float Y)>();
        void AddGround(float arc, float? y)
        {
            if (y is { } g && !ground.Exists(o => MathF.Abs(o.Arc - arc) < 1f)) ground.Add((arc, g));
        }
        bool IsMet(float arc) => meets.Exists(m => arc >= m.From - 0.5f && arc <= m.To + 0.5f);
        float? first = Surface(near), last = Surface(length - near);
        foreach (var (arc, y) in line.Heights)
        {
            if (IsMet(arc)) continue;
            if (arc < 0.5f && first is { } a && MathF.Abs(a - y) > slopeCells) continue;
            if (arc > length - 0.5f && last is { } b && MathF.Abs(b - y) > slopeCells) continue;
            AddGround(arc, y);
        }
        if (!IsMet(near)) AddGround(near, first);
        if (!IsMet(length - near)) AddGround(length - near, last);
        foreach (var m in meets)
        {
            if (m.To - m.From < 0.5f) continue;
            if (m.From - 2f > 0f && !IsMet(m.From - 2f)) AddGround(m.From - 2f, Surface(m.From - 2f));
            if (m.To + 2f < length && !IsMet(m.To + 2f)) AddGround(m.To + 2f, Surface(m.To + 2f));
        }
        if (ground.Count == 0) AddGround(line.Heights[0].Arc, line.Heights[0].Y);
        ground.Sort((p, q) => p.Arc.CompareTo(q.Arc));

        // ---- the road above it ----
        float HeightAt(float arc)
        {
            var before = meets.FindLastIndex(m => m.From <= arc);
            if (before >= 0 && arc <= meets[before].To) return meets[before].Y;
            var g = Along(ground, arc);
            float lo = float.MinValue, hi = float.MaxValue;
            if (before >= 0)
            {
                var off = meets[before].Y - Along(ground, meets[before].To);
                var way = slope * (arc - meets[before].To);
                (lo, hi) = (off - way, off + way);
            }
            if (before + 1 < meets.Count)
            {
                var next = meets[before + 1];
                var off = next.Y - Along(ground, next.From);
                var way = slope * (next.From - arc);
                (lo, hi) = (MathF.Max(lo, off - way), MathF.Min(hi, off + way));
                if (lo > hi) // too close to each other for a gentle ramp
                {
                    var (from, y) = (meets[before].To, meets[before].Y);
                    return y + (next.Y - y) * (arc - from) / (next.From - from);
                }
            }
            return g + Math.Clamp(lift, lo, hi);
        }

        var bends = new List<float> { 0f, length };
        foreach (var (arc, _) in ground) bends.Add(arc);
        for (var i = 0; i < meets.Count; i++)
        {
            bends.Add(meets[i].From);
            bends.Add(meets[i].To);
            float offFrom = meets[i].Y - Along(ground, meets[i].From), offTo = meets[i].Y - Along(ground, meets[i].To);
            bends.Add(meets[i].From - MathF.Abs(lift - offFrom) / slope);
            bends.Add(meets[i].To + MathF.Abs(lift - offTo) / slope);
            if (i + 1 == meets.Count) break;
            // Where the ramps of two of them meet before they reach the height.
            var (from, gap) = (meets[i].To, meets[i + 1].From - meets[i].To);
            var apart = (meets[i + 1].Y - Along(ground, meets[i + 1].From) - offTo) / slope;
            bends.Add(from + (gap + apart) / 2f);
            bends.Add(from + (gap - apart) / 2f);
        }
        bends.Sort();
        var heights = new List<(float Arc, float Y)>();
        foreach (var arc in bends)
            if (arc >= 0f && arc <= length && (heights.Count == 0 || arc - heights[^1].Arc > 0.05f)) heights.Add((arc, HeightAt(arc)));
        line.Heights.Clear();
        line.Heights.AddRange(heights);
    }

    /// <summary>A bridge over a raised canal starts at least as high as the water. A road that ends there climbs to it.</summary>
    private static void ClimbToBridges(IReadOnlyList<PlannedChain> planned, RoadLine?[] lines, float waterY)
    {
        foreach (var line in lines)
        {
            if (line is null || line.Heights.Count == 0) continue;
            foreach (var arc in (ReadOnlySpan<float>)[0f, line.Length])
            {
                var at = line.Road.Chain.Points[arc == 0f ? 0 : ^1];
                if (line.HeightAt(arc) >= waterY) continue;
                foreach (var bridge in planned)
                    if (bridge.Profile.IsBridge && bridge.Chain.Points.Count > 1 && (AreNear(bridge.Chain.Points[0], at) || AreNear(bridge.Chain.Points[^1], at)))
                        line.SetHeight(arc, waterY);
            }
        }
    }

    private static float Along(List<(float Arc, float Y)> knots, float arc)
    {
        if (arc <= knots[0].Arc) return knots[0].Y;
        for (var i = 1; i < knots.Count; i++)
        {
            if (arc > knots[i].Arc) continue;
            var (a0, y0) = knots[i - 1];
            var (a1, y1) = knots[i];
            return a1 - a0 < 1e-3f ? y1 : y0 + (y1 - y0) * (arc - a0) / (a1 - a0);
        }
        return knots[^1].Y;
    }

    /// <summary>Whether two lines cross, or one ends on the other.</summary>
    public static bool Touch(RoadChain a, RoadChain b)
    {
        var others = PiecesOf(b);
        foreach (var p in PiecesOf(a))
            foreach (var q in others)
            {
                if (MathF.Max(p.X0, p.X1) + TouchCells < MathF.Min(q.X0, q.X1) || MathF.Max(q.X0, q.X1) + TouchCells < MathF.Min(p.X0, p.X1) ||
                    MathF.Max(p.Z0, p.Z1) + TouchCells < MathF.Min(q.Z0, q.Z1) || MathF.Max(q.Z0, q.Z1) + TouchCells < MathF.Min(p.Z0, p.Z1)) continue;
                static float Side(float x0, float z0, float x1, float z1, float x, float z) => (x1 - x0) * (z - z0) - (z1 - z0) * (x - x0);
                if (Side(p.X0, p.Z0, p.X1, p.Z1, q.X0, q.Z0) * Side(p.X0, p.Z0, p.X1, p.Z1, q.X1, q.Z1) <= 0 &&
                    Side(q.X0, q.Z0, q.X1, q.Z1, p.X0, p.Z0) * Side(q.X0, q.Z0, q.X1, q.Z1, p.X1, p.Z1) <= 0) return true;
                static float From(float x, float z, float x0, float z0, float x1, float z1)
                {
                    float dx = x1 - x0, dz = z1 - z0, all = dx * dx + dz * dz;
                    var t = all > 0 ? Math.Clamp(((x - x0) * dx + (z - z0) * dz) / all, 0f, 1f) : 0f;
                    return Hypot(x0 + dx * t - x, z0 + dz * t - z);
                }
                if (MathF.Min(MathF.Min(From(p.X0, p.Z0, q.X0, q.Z0, q.X1, q.Z1), From(p.X1, p.Z1, q.X0, q.Z0, q.X1, q.Z1)),
                    MathF.Min(From(q.X0, q.Z0, p.X0, p.Z0, p.X1, p.Z1), From(q.X1, q.Z1, p.X0, p.Z0, p.X1, p.Z1))) <= TouchCells) return true;
            }
        return false;
    }

    private static bool AreNear(RoadPoint a, RoadPoint b) => Hypot(a.CellX - b.CellX, a.CellZ - b.CellZ) <= TouchCells;

    /// <summary>The height of a road that starts or ends at a place, or null.</summary>
    private static float? EndHeightAt(RoadLine line, RoadPoint at)
    {
        if (line.Heights.Count == 0) return null;
        return AreNear(line.Road.Chain.Points[0], at) ? line.HeightAt(0f) : AreNear(line.Road.Chain.Points[^1], at) ? line.HeightAt(line.Length) : null;
    }

    /// <summary>The height of a raised or sunken road that ends where a bridge does.</summary>
    private static float? RaisedEndAt(RoadLine?[] lines, RoadPoint at, bool levels)
    {
        foreach (var line in lines)
            if (line is not null && Raised(line.Road, levels) && EndHeightAt(line, at) is { } y) return y;
        return null;
    }

    /// <summary>Whether a raised or sunken road that ends at a place leads on from there: over a bridge, or into another road
    /// like it.</summary>
    private static bool GoesOn(IReadOnlyList<PlannedChain> planned, RoadLine?[] lines, int index, RoadPoint at, bool levels)
    {
        // With an elevation of its own a road can be above the ground and below it, so any other that isn't on the ground will do.
        bool IsAlike(PlannedChain a, PlannedChain b) =>
            levels && (a.Level ?? b.Level) is not null ? Raised(a, levels) && Raised(b, levels) : Math.Sign(a.HeightCells) == Math.Sign(b.HeightCells);
        var own = planned[index].Chain.Points;
        if (own.Count > 3 && AreNear(own[0], own[^1])) return true; // a ring
        for (var j = 0; j < planned.Count; j++)
        {
            if (j == index || planned[j].Chain.Points.Count < 2) continue;
            if (planned[j].Profile.IsBridge)
            {
                if (AreNear(planned[j].Chain.Points[0], at) || AreNear(planned[j].Chain.Points[^1], at)) return true;
            }
            else if (IsAlike(planned[j], planned[index]) && lines[j] is { } other && other.Touches(at))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Whether something that a road ends at is as high as the road already: the floor of a plot, or what lies ahead of it.</summary>
    /// <param name="before">A place on the road a little before the end.</param>
    private static bool IsLevelAt(RoadPoint at, (int X, int Z)? before, float y, Func<int, int, float?> sampleSurfaceCellY, IReadOnlyList<PlannedPlot>? plots)
    {
        const int nearCells = 3;
        const float sameCells = 0.8f; // the highest cell of the ground is only partly full
        foreach (var plot in plots ?? [])
        {
            if (plot is not { Level: { } level, Profile.IsPond: false } || plot.Shape.Points.Count < 3 || MathF.Abs(level + plot.Profile.ElevationOffsetCells - y) > sameCells) continue;
            if (PlotGeometry.PointInPolygon(at.CellX, at.CellZ, plot.Shape.Points) ||
                PlotGeometry.NearestEdge(at.CellX, at.CellZ, plot.Shape.Points).Dist <= plot.Profile.MaxOuterCells + nearCells) return true;
        }
        if (before is not var (x, z) || (x == at.CellX && z == at.CellZ)) return false;
        float dx = at.CellX - x, dz = at.CellZ - z, far = MathF.Sqrt(dx * dx + dz * dz);
        for (var step = 1; step <= nearCells; step++)
            if (sampleSurfaceCellY(at.CellX + (int)MathF.Round(dx / far * step), at.CellZ + (int)MathF.Round(dz / far * step)) is { } there && MathF.Abs(there - y) <= sameCells) return true;
        return false;
    }

    private static RoadLine? LineOf(PlannedChain road, Func<int, int, float?> sampleSurfaceCellY, bool levels)
    {
        var pts = road.Chain.Points;
        if (pts.Count < 2 || road.Profile.Boxes.Count == 0 || !IsPlainRoad(road.Profile)) return null;
        var line = new RoadLine(road);
        line.Pieces = PiecesOf(road.Chain, line.PointArcs);
        for (var i = 0; i < pts.Count; i++)
            if (((levels ? road.Level : null) ?? sampleSurfaceCellY(pts[i].CellX, pts[i].CellZ)) is { } y) line.Heights.Add((line.PointArcs[i], y));
        return line;
    }

    private static void MeetRoad(RoadLine road, RoadLine other, bool otherIsBuilt, Func<int, int, float?> sampleSurfaceCellY, bool levels)
    {
        const float touchCells = TouchCells;
        // 4 m: anything more is a road passing over the other, not joining it. A raised one is that much higher.
        var maxStepCells = 8f + Math.Abs(other.Road.HeightCells);
        var hugs = road.Road.FollowsGround;
        var otherHugs = other.Road.FollowsGround;
        var otherMedian = MedianHalfCells(other.Road.Profile);
        var last = float.MinValue;
        foreach (var p in road.Pieces)
        {
            foreach (var q in other.Pieces)
            {
                if (MathF.Max(p.X0, p.X1) + touchCells < MathF.Min(q.X0, q.X1) || MathF.Max(q.X0, q.X1) + touchCells < MathF.Min(p.X0, p.X1) ||
                    MathF.Max(p.Z0, p.Z1) + touchCells < MathF.Min(q.Z0, q.Z1) || MathF.Max(q.Z0, q.Z1) + touchCells < MathF.Min(p.Z0, p.Z1))
                    continue;
                float lenP = p.Arc1 - p.Arc0, lenQ = q.Arc1 - q.Arc0;
                float ux = (p.X1 - p.X0) / lenP, uz = (p.Z1 - p.Z0) / lenP, vx = (q.X1 - q.X0) / lenQ, vz = (q.Z1 - q.Z0) / lenQ;
                var sine = ux * vz - uz * vx;
                if (MathF.Abs(sine) <= CrossingSine) continue;
                // Where the two lines cross, kept on both pieces; they meet if the two places are then still next to each other.
                float wx = q.X0 - p.X0, wz = q.Z0 - p.Z0;
                var onP = Math.Clamp((wx * vz - wz * vx) / sine, 0f, lenP);
                var onQ = Math.Clamp((wx * uz - wz * ux) / sine, 0f, lenQ);
                float x = p.X0 + ux * onP, z = p.Z0 + uz * onP;
                if (Hypot(q.X0 + vx * onQ - x, q.Z0 + vz * onQ - z) > touchCells) continue;

                float arc = p.Arc0 + onP, otherArc = q.Arc0 + onQ, reach = 0.1f + otherMedian / MathF.Abs(sine);
                if (otherMedian > 0 && arc <= touchCells) road.ExtendStart = MathF.Max(road.ExtendStart, reach);
                if (otherMedian > 0 && arc >= road.Length - touchCells) road.ExtendEnd = MathF.Max(road.ExtendEnd, reach);
                if (MedianHalfCells(road.Road.Profile) is > 0 and var median)
                {
                    reach = 0.1f + median / MathF.Abs(sine);
                    if (otherArc <= touchCells) other.ExtendStart = MathF.Max(other.ExtendStart, reach);
                    if (otherArc >= other.Length - touchCells) other.ExtendEnd = MathF.Max(other.ExtendEnd, reach);
                }

                if (hugs || road.Heights.Count == 0 || MathF.Abs(arc - last) < 3f) continue;
                float? y;
                if (!otherIsBuilt && !otherHugs) y = other.Heights.Count > 0 ? other.HeightAt(otherArc) : null;
                else
                {
                    // Beside the median rather than on top of it.
                    var aside = otherMedian > 0 ? otherMedian + 1 : 0;
                    var y0 = sampleSurfaceCellY((int)MathF.Round(x - ux * aside), (int)MathF.Round(z - uz * aside));
                    var y1 = sampleSurfaceCellY((int)MathF.Round(x + ux * aside), (int)MathF.Round(z + uz * aside));
                    y = y0 is { } a && y1 is { } b ? MathF.Min(a, b) : y0 ?? y1;
                }
                if (y is not { } height) continue;
                var step = height - road.HeightAt(arc);
                if (MathF.Abs(step) > maxStepCells && MathF.Abs(step - road.Road.HeightCells) > maxStepCells) continue;
                last = arc;
                if (!Raised(road.Road, levels) && !Raised(other.Road, levels))
                {
                    road.SetHeight(arc, height);
                    continue;
                }
                // Level as far as the other one is wide, so that neither stands out of the other.
                var half = other.Road.Profile.MaxOuterCells / MathF.Abs(sine) + 1f;
                float from = MathF.Max(0f, arc - half), to = MathF.Min(road.Length, arc + half);
                if (Raised(road.Road, levels)) road.Meets.Add((from, to, height));
                else road.SetLevel(from, to, height);
            }
        }
    }

    private static int MedianHalfCells(RoadProfile p)
    {
        var half = 0;
        foreach (var b in p.Boxes)
            if (b.Kind == RoadBoxKind.Median && b.MinX < 0 && b.MaxX > 0 && !p.IsOverhead(b))
                half = Math.Max(half, Math.Max(-b.MinX, b.MaxX));
        return half;
    }

    /// <summary>A road on the ground: not a bridge and not a canal.</summary>
    public static bool IsPlainRoad(RoadProfile p) => !p.IsBridge && !p.HasWater && !p.LevelElevation;

    /// <summary>How far the highest part in a column stands above the road surface, without posts, arches and roofs.</summary>
    internal static int TopCells(RoadProfile profile, RoadCell cell)
    {
        var top = int.MinValue;
        foreach (var box in profile.Boxes)
            if (!box.IsFluidOrAir && !profile.StandsOnRoad(box) && profile.Builds(box, cell)) top = Math.Max(top, box.MaxY);
        return top == int.MinValue ? 0 : top - 1;
    }

    private static bool Crosses(RoadChain a, RoadChain b, int x, int z, float sine)
    {
        var (ax, az) = DirectionNear(a, x, z);
        var (bx, bz) = DirectionNear(b, x, z);
        return MathF.Abs(ax * bz - az * bx) > sine;
    }

    /// <summary>Which way the line runs where it is nearest to a cell.</summary>
    private static (float X, float Z) DirectionNear(RoadChain chain, int x, int z)
    {
        var best = float.MaxValue;
        (float X, float Z) way = (0f, 0f);
        for (var i = 0; i < chain.SegmentCount; i++)
        {
            var a = chain.Points[i];
            var b = chain.Points[i + 1];
            var control = chain.ControlAt(i);
            var steps = control is null ? 1 : 12;
            float px = a.CellX, pz = a.CellZ;
            for (var k = 1; k <= steps; k++)
            {
                var (nx, nz) = control is { } c ? EvalQuad(a, c, b, k / (float)steps) : (b.CellX, b.CellZ);
                float dx = nx - px, dz = nz - pz;
                var len = Hypot(dx, dz);
                if (len > 1e-3f)
                {
                    var t = Math.Clamp(((x - px) * dx + (z - pz) * dz) / (len * len), 0f, 1f);
                    var d = Hypot(x - px - dx * t, z - pz - dz * t);
                    if (d < best)
                    {
                        best = d;
                        way = (dx / len, dz / len);
                    }
                }
                px = nx;
                pz = nz;
            }
        }
        return way;
    }

    /// <summary>Whether a canal ends in the side of another one of the plan. The corners of a straight end would stick out on
    /// that one's far side, so it's round there.</summary>
    private static bool EndsInSide(IReadOnlyList<PlannedChain> planned, int index, RoadPoint end)
    {
        for (var i = 0; i < planned.Count; i++)
        {
            if (i == index || !planned[i].Profile.IsCanal) continue;
            var pieces = PiecesOf(planned[i].Chain);
            float half = planned[i].Profile.ChannelHalfCells();
            foreach (var p in pieces)
            {
                float dx = p.X1 - p.X0, dz = p.Z1 - p.Z0, len = p.Arc1 - p.Arc0;
                var t = Math.Clamp(((end.CellX - p.X0) * dx + (end.CellZ - p.Z0) * dz) / (len * len), 0f, 1f);
                var along = p.Arc0 + t * len;
                if (along > half && along < pieces[^1].Arc1 - half && Hypot(p.X0 + dx * t - end.CellX, p.Z0 + dz * t - end.CellZ) <= half) return true;
            }
        }
        return false;
    }

    /// <param name="flatStart">The start of a canal that is closed there: as wide as further on, and as far past the point.</param>
    private static void RasterizeCapsuleMulti(
        Dictionary<(int X, int Z), MultiRasterEntry> working,
        int chainIdx,
        float ax, float az, float yA,
        float bx, float bz, float yB,
        RoadProfile profile,
        float maxRadiusSq, int pad, bool hugTerrain, bool isFloating,
        bool clipStart, bool clipEnd,
        (float Ox, float Oz, float Dx, float Dz)? startPlane,
        (float Ox, float Oz, float Dx, float Dz)? endPlane,
        float spanT0, float spanT1, float totalSpanCells,
        Func<int, int, float?> sampleHugCellY,
        float extendStart, float extendEnd,
        bool flatStart, bool flatEnd)
    {
        var abx = bx - ax;
        var abz = bz - az;
        var lenSq = abx * abx + abz * abz;
        if (lenSq < 1e-6f) return;

        var invLen = 1f / MathF.Sqrt(lenSq);
        var rx = abz * invLen;
        var rz = -abx * invLen;
        var bridgeSpec = profile.Bridge;
        var tStart = clipStart ? -extendStart * invLen : 0f;
        var tEnd = clipEnd ? 1f + extendEnd * invLen : 1f;
        if (flatStart || flatEnd) pad = (int)MathF.Ceiling(MathF.Sqrt(maxRadiusSq) * ToCorner);

        var minX = (int)MathF.Floor(MathF.Min(ax, bx)) - pad;
        var maxX = (int)MathF.Ceiling(MathF.Max(ax, bx)) + pad;
        var minZ = (int)MathF.Floor(MathF.Min(az, bz)) - pad;
        var maxZ = (int)MathF.Ceiling(MathF.Max(az, bz)) + pad;

        for (var cz = minZ; cz <= maxZ; cz++)
        {
            for (var cx = minX; cx <= maxX; cx++)
            {
                if (startPlane is { } sp && ((cx - sp.Ox) * sp.Dx + (cz - sp.Oz) * sp.Dz) < -EndPlaneSlack)
                    continue;
                if (endPlane is { } ep && ((cx - ep.Ox) * ep.Dx + (cz - ep.Oz) * ep.Dz) > EndPlaneSlack)
                    continue;

                var apx = cx - ax;
                var apz = cz - az;
                var rawT = (apx * abx + apz * abz) / lenSq;
                // The last piece of a curve isn't quite square to its end: there the planes above decide.
                if (clipStart && startPlane is null && rawT < tStart - 1e-4f) continue;
                if (clipEnd && endPlane is null && rawT > tEnd + 1e-4f) continue;

                var t = Math.Clamp(rawT, tStart, tEnd);
                var projX = ax + abx * t;
                var projZ = az + abz * t;
                var dx = cx - projX;
                var dz = cz - projZ;
                var side = dx * rx + dz * rz;
                var distSq = dx * dx + dz * dz;
                if ((flatStart && rawT < 0f) || (flatEnd && rawT > 1f))
                    distSq = MathF.Max(side * side, distSq - side * side);
                if (distSq > maxRadiusSq) continue;

                var dist = MathF.Sqrt(distSq);
                var signedLat = side < 0f ? -dist : dist;

                if (!profile.TryClassifyPreview(signedLat, out var zone))
                    continue;

                var targetY = hugTerrain ? (sampleHugCellY(cx, cz) ?? (yA + (yB - yA) * t)) : (yA + (yB - yA) * t);
                var isPier = false;
                var isAbutment = false;
                var vaultDrop = 0;
                if (bridgeSpec is not null)
                {
                    var spanT = spanT0 + (spanT1 - spanT0) * t;
                    var segLen = MathF.Sqrt(lenSq);
                    var baseGrade = segLen > 0.1f ? MathF.Abs(yB - yA) / segLen : 0f;
                    var (extraY, pier, abut, vault) = EvalBridgeLongitudinal(bridgeSpec, spanT, totalSpanCells, baseGrade);
                    targetY += extraY;
                    isPier = pier;
                    isAbutment = abut;
                    vaultDrop = vault;
                }

                var candCell = new RoadCell(
                    targetY, signedLat, zone,
                    IntersectedByRoadway: false,
                    ChainIndex: chainIdx,
                    IsBridgePier: isPier,
                    IsBridgeAbutment: isAbutment,
                    BridgeVaultDrop: vaultDrop,
                    IsBridgeDeck: bridgeSpec is not null);
                var isCanalChain = profile.HasWater || profile.LevelElevation;
                var candidate = new MultiRasterEntry(new MultiRoadCell(candCell), dist, isFloating, isCanalChain);
                var key = (cx, cz);

                if (!working.TryGetValue(key, out var existing))
                    working[key] = candidate;
                else
                    working[key] = MergeMultiEntries(existing, candidate);
            }
        }
    }

    private static MultiRasterEntry MergeMultiEntries(MultiRasterEntry existing, MultiRasterEntry candidate)
    {
        var eCell = existing.Multi.Primary;
        var cCell = candidate.Multi.Primary;

        // Different chains: pair a floating bridge OVER a canal channel as Primary + Underpass, while merging
        // bridge-to-road junctions with normal intersection rules so parapets NEVER block a curved or straight roadway!
        if (eCell.ChainIndex != cCell.ChainIndex)
        {
            if (existing.IsFloating != candidate.IsFloating && (existing.IsCanal || candidate.IsCanal))
            {
                return candidate.IsFloating
                    ? new MultiRasterEntry(new MultiRoadCell(cCell, Underpass: eCell), candidate.AbsDist, IsFloating: true, IsCanal: false)
                    : new MultiRasterEntry(new MultiRoadCell(eCell, Underpass: cCell), existing.AbsDist, IsFloating: true, IsCanal: false);
            }

            var ez = eCell.Zone;
            var cz = cCell.Zone;
            var plain = !existing.IsCanal && !candidate.IsCanal && !eCell.IsBridgeDeck && !cCell.IsBridgeDeck;
            // Of two road surfaces the first stays, unless the other would stand a whole step above it.
            var pickCandidate = cz != ez ? (int)cz < (int)ez : cCell.SurfaceY - eCell.SurfaceY > (plain ? 0.99f : 0f);
            var pick = pickCandidate ? candidate : existing;
            var otherZone = pickCandidate ? ez : cz;
            // A road's median only gives way to the lanes of the other road, not to its curbs and sidewalks.
            var crossChannel = otherZone is RoadZone.Roadway or RoadZone.Water ||
                (!plain && pick.Multi.Primary.Zone is RoadZone.Roadway or RoadZone.Water);
            return crossChannel
                ? pick with { Multi = pick.Multi with { Primary = pick.Multi.Primary with { IntersectedByRoadway = true } } }
                : pick;
        }

        // Same chain: keep closest-to-centerline / inner channel priority.
        var ez2 = eCell.Zone;
        var cz2 = cCell.Zone;
        var eOuter = ez2 is RoadZone.Curb or RoadZone.Sidewalk or RoadZone.Wall or RoadZone.Foundation or RoadZone.Carve;
        var cOuter = cz2 is RoadZone.Curb or RoadZone.Sidewalk or RoadZone.Wall or RoadZone.Foundation or RoadZone.Carve;
        if (eOuter != cOuter)
            return cOuter ? existing : candidate;
        var closer = candidate.AbsDist < existing.AbsDist ? candidate : existing;
        if (MathF.Abs(candidate.AbsDist - existing.AbsDist) > 0.05f) return closer;
        // About as close to both: the higher of the two, but at the smaller distance. Otherwise a thin wall gets holes in a curve.
        var pickHigher = cCell.SurfaceY > eCell.SurfaceY ? candidate : existing;
        return pickHigher with
        {
            AbsDist = closer.AbsDist,
            Multi = pickHigher.Multi with
            {
                Primary = pickHigher.Multi.Primary with { SignedLateralCells = closer.Multi.Primary.SignedLateralCells, Zone = closer.Multi.Primary.Zone },
            },
        };
    }
}
