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
public sealed class PlannedChain(RoadProfile profile, bool hugTerrain, RoadChain chain, string styleName = "", long replacingEntryId = 0)
{
    public RoadProfile Profile { get; set; } = profile;
    public bool HugTerrain { get; set; } = hugTerrain;
    public RoadChain Chain { get; } = chain;
    public string StyleName { get; set; } = styleName;
    /// <summary>When non-zero, building this chain updates/replaces an existing built Network entry cleanly.</summary>
    public long ReplacingEntryId { get; set; } = replacingEntryId;

    public PlannedChain Clone() => new(Profile.Clone(), HugTerrain, Chain.Clone(), StyleName, ReplacingEntryId);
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
    bool OnBuilt = false); // lies on something City Planner built, which may be cut or replaced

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
    public const int MaxEmbankmentCells = 16; // up to 8.0 m fill beneath a raised road/foundation
    public const int HeadroomCells = 6;       // 3.0 m clear walking/riding height above road surface
    public const int CanalHeadroomCells = 24; // 12.0 m clear sky opening above canal trenches so hillsides never leave floating grass shelves
    public const int TerrainCellsPerItem = 16;
    private const float CrossingSine = 0.42f; // about 25 degrees: roads that meet at less run along each other

    /// <summary>Result of rasterizing all road chains into unique horizontal columns with zone classification.</summary>
    public readonly record struct Footprint(
        Dictionary<(int X, int Z), RoadCell> Columns,
        int SegmentCount,
        float TotalLengthMetres,
        float MaxSlopePercent);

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

    private readonly record struct RasterEntry(RoadCell Cell, float AbsDist, int ChainIdx);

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
    /// Rasterizes every straight and curved segment of every chain into unique (CellX, CellZ) columns carrying
    /// signed lateral distance from the road centerline and preview zone classification. Detailed roads always use
    /// graded slopes so multi-box cross-sections stay crisp and level across hills.
    /// </summary>
    public static Footprint Rasterize(
        IReadOnlyList<RoadChain> chains,
        RoadProfile profile,
        bool hugTerrain,
        Func<int, int, float?> sampleSurfaceCellY)
    {
        if (profile.Boxes.Count == 0)
            return new Footprint([], 0, 0f, 0f);

        var effectiveHug = hugTerrain && !profile.HasDetails;
        var working = new Dictionary<(int X, int Z), RasterEntry>();
        var maxRadius = profile.MaxOuterCells;
        var maxRadiusSq = maxRadius * maxRadius;
        var pad = (int)MathF.Ceiling(maxRadius);

        // When LevelElevation is set (canals), lock every chain to one flat waterline (the lowest sampled waypoint)
        // so simulated water never spills over a lower end.
        float? flatSurfaceY = null;
        if (profile.LevelElevation)
        {
            var minY = float.MaxValue;
            foreach (var ch in chains)
            {
                if (ch.Points.Count < 2) continue;
                foreach (var pt in ch.Points)
                {
                    if (sampleSurfaceCellY(pt.CellX, pt.CellZ) is { } sy && sy < minY)
                        minY = sy;
                }
            }
            if (minY < float.MaxValue)
                flatSurfaceY = minY;
        }

        var segments = 0;
        var totalLengthM = 0f;
        var maxSlope = 0f;

        for (var chainIdx = 0; chainIdx < chains.Count; chainIdx++)
        {
            var chain = chains[chainIdx];
            var pts = chain.Points;
            if (pts.Count < 2) continue;

            var wpY = new float?[pts.Count];
            for (var i = 0; i < pts.Count; i++)
                wpY[i] = flatSurfaceY ?? sampleSurfaceCellY(pts[i].CellX, pts[i].CellZ);

            for (var i = 0; i < pts.Count - 1; i++)
            {
                var a = pts[i];
                var b = pts[i + 1];
                var ctrl = chain.ControlAt(i);
                var yA = wpY[i] ?? wpY[i + 1];
                var yB = wpY[i + 1] ?? wpY[i];
                var isFirstSeg = i == 0;
                var isLastSeg = i == pts.Count - 2;
                var clipStart = !profile.SealEnds && isFirstSeg;
                var clipEnd = !profile.SealEnds && isLastSeg;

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
                        RasterizeCapsule(working, chainIdx, subX[s], subZ[s], sy0, subX[s + 1], subZ[s + 1], sy1,
                            profile, maxRadiusSq, pad, effectiveHug, clipStart && s == 0, clipEnd && s == steps - 1, sampleSurfaceCellY);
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

                    RasterizeCapsule(working, chainIdx, a.CellX, a.CellZ, yA.Value, b.CellX, b.CellZ, yB.Value,
                        profile, maxRadiusSq, pad, effectiveHug, clipStart, clipEnd, sampleSurfaceCellY);
                }
            }
        }

        var columns = new Dictionary<(int X, int Z), RoadCell>(working.Count);
        foreach (var (key, entry) in working)
            columns[key] = entry.Cell;

        return new Footprint(columns, segments, totalLengthM, maxSlope);
    }

    private static void RasterizeCapsule(
        Dictionary<(int X, int Z), RasterEntry> working,
        int chainIdx,
        float ax, float az, float yA,
        float bx, float bz, float yB,
        RoadProfile profile,
        float maxRadiusSq, int pad, bool hugTerrain,
        bool clipStart, bool clipEnd,
        Func<int, int, float?> sampleSurfaceCellY)
    {
        var abx = bx - ax;
        var abz = bz - az;
        var lenSq = abx * abx + abz * abz;
        if (lenSq < 1e-6f) return;

        var invLen = 1f / MathF.Sqrt(lenSq);
        // Right normal when looking from A -> B in Enshrouded world coords (+X East, +Z North): (abz, -abx) / len.
        var rx = abz * invLen;
        var rz = -abx * invLen;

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
                var rawT = (apx * abx + apz * abz) / lenSq;
                // When SealEnds is OFF (open canal ends for lake/river joins), clip flat at the start/end plane.
                if (clipStart && rawT < 0f) continue;
                if (clipEnd && rawT > 1f) continue;
                var t = Math.Clamp(rawT, 0f, 1f);
                var projX = ax + abx * t;
                var projZ = az + abz * t;
                var dx = cx - projX;
                var dz = cz - projZ;
                var distSq = dx * dx + dz * dz;
                if (distSq > maxRadiusSq) continue;

                var dist = MathF.Sqrt(distSq);
                var side = dx * rx + dz * rz;
                var signedLat = side < 0f ? -dist : dist;

                if (!profile.TryClassifyPreview(signedLat, out var zone))
                    continue;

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

                var candidate = new RasterEntry(new RoadCell(targetY, signedLat, zone, IntersectedByRoadway: false), dist, chainIdx);
                var key = (cx, cz);
                if (!working.TryGetValue(key, out var existing))
                {
                    working[key] = candidate;
                }
                else
                {
                    working[key] = MergeEntries(existing, candidate);
                }
            }
        }
    }

    private static RasterEntry MergeEntries(RasterEntry existing, RasterEntry candidate)
    {
        var ez = existing.Cell.Zone;
        var cz = candidate.Cell.Zone;

        // Cross-chain intersection: roadway/water always cut cleanly through another chain's curbs, sidewalks, medians, and walls.
        if (existing.ChainIdx != candidate.ChainIdx)
        {
            var crossChannel = ez is RoadZone.Roadway or RoadZone.Water || cz is RoadZone.Roadway or RoadZone.Water;
            if (cz != ez)
            {
                var pick = (int)cz < (int)ez ? candidate : existing;
                return crossChannel ? pick with { Cell = pick.Cell with { IntersectedByRoadway = true } } : pick;
            }
            var higher = candidate.Cell.SurfaceY > existing.Cell.SurfaceY ? candidate : existing;
            return crossChannel ? higher with { Cell = higher.Cell with { IntersectedByRoadway = true } } : higher;
        }

        // Same chain: carriageway/water/median beat outer layers; within same group keep closest to centerline so curves stay smooth.
        var eOuter = ez is RoadZone.Curb or RoadZone.Sidewalk or RoadZone.Wall or RoadZone.Foundation or RoadZone.Carve;
        var cOuter = cz is RoadZone.Curb or RoadZone.Sidewalk or RoadZone.Wall or RoadZone.Foundation or RoadZone.Carve;
        if (eOuter != cOuter)
            return cOuter ? existing : candidate;

        if (MathF.Abs(candidate.AbsDist - existing.AbsDist) > 0.05f)
            return candidate.AbsDist < existing.AbsDist ? candidate : existing;

        return candidate.Cell.SurfaceY > existing.Cell.SurfaceY ? candidate : existing;
    }

    /// <summary>Computes horizontal cell bounds enclosing all anchors and Bezier control hulls expanded by full profile width.</summary>
    public static bool TryBounds(IReadOnlyList<RoadChain> chains, RoadProfile profile,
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
        var pad = (int)MathF.Ceiling(profile.MaxOuterCells) + 1;
        minX -= pad;
        maxX += pad;
        minZ -= pad;
        maxZ += pad;
        return true;
    }

    private static bool IsFloatingProfile(RoadProfile p)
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
            var pad = (int)MathF.Ceiling(pc.Profile.MaxOuterCells) + 1;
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
    public static MultiFootprint RasterizeMulti(
        IReadOnlyList<PlannedChain> planned,
        Func<int, int, float?> sampleSurfaceCellY,
        float? lockedCanalSurfaceY = null,
        Func<RoadPoint, bool>? isOpenCanalEnd = null,
        Func<int, int, float?>? sampleGroundCellY = null,
        IReadOnlyList<PlannedChain>? meet = null)
    {
        var working = new Dictionary<(int X, int Z), MultiRasterEntry>();
        var lines = LineUpRoads(planned, meet, sampleSurfaceCellY);

        // Share one flat horizontal waterline across all level-elevation (canal) chains in the blueprint.
        // If connecting into an existing flooded canal/water body, lock directly onto its exact waterline!
        float? flatCanalY = lockedCanalSurfaceY;
        if (!flatCanalY.HasValue)
        {
            var minCanalY = float.MaxValue;
            for (var i = 0; i < planned.Count; i++)
            {
                var pc = planned[i];
                if (!pc.Profile.LevelElevation || pc.Chain.Points.Count < 2) continue;
                foreach (var pt in pc.Chain.Points)
                    if (sampleSurfaceCellY(pt.CellX, pt.CellZ) is { } sy && sy < minCanalY)
                        minCanalY = sy;
            }
            if (minCanalY < float.MaxValue)
                flatCanalY = minCanalY;
        }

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

            var effectiveHug = pc.HugTerrain && !profile.HasDetails;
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
                        }
                        var spanT0 = totalChainArc > 0.01f ? (chainArcBase + cumLen[s]) / totalChainArc : 0f;
                        var spanT1 = totalChainArc > 0.01f ? (chainArcBase + cumLen[s + 1]) / totalChainArc : 1f;
                        RasterizeCapsuleMulti(working, chainIdx, subX[s], subZ[s], sy0, subX[s + 1], subZ[s + 1], sy1,
                            profile, maxRadiusSq, pad, effectiveHug, isFloating,
                            clipStart && s == 0, clipEnd && s == steps - 1,
                            startPlane, endPlane,
                            spanT0, spanT1, totalChainArc, sampleGroundCellY ?? sampleSurfaceCellY, extendStart, extendEnd);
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
                        (float, float, float, float)? startAt = clipStart ? (a.CellX - ux * extendStart, a.CellZ - uz * extendStart, ux, uz) : null;
                        (float, float, float, float)? endAt = clipEnd ? (b.CellX + ux * extendEnd, b.CellZ + uz * extendEnd, ux, uz) : null;
                        stops.Add((lenCells, yB.Value));
                        var from = (Along: 0f, Y: yA.Value);
                        for (var k = 0; k < stops.Count; k++)
                        {
                            var to = stops[k];
                            var pieceSlope = MathF.Abs(to.Y - from.Y) / MathF.Max(1f, to.Along - from.Along) * 100f;
                            if (pieceSlope > maxSlope) maxSlope = pieceSlope;
                            RasterizeCapsuleMulti(working, chainIdx,
                                a.CellX + ux * from.Along, a.CellZ + uz * from.Along, from.Y,
                                a.CellX + ux * to.Along, a.CellZ + uz * to.Along, to.Y,
                                profile, maxRadiusSq, pad, effectiveHug, isFloating, clipStart && k == 0, clipEnd && k == stops.Count - 1,
                                startAt, endAt, 0f, 1f, totalChainArc, sampleGroundCellY ?? sampleSurfaceCellY, extendStart, extendEnd);
                            from = to;
                        }
                        continue;
                    }

                    var spanT0 = totalChainArc > 0.01f ? chainArcBase / totalChainArc : 0f;
                    var spanT1 = totalChainArc > 0.01f ? (chainArcBase + lenCells) / totalChainArc : 1f;
                    RasterizeCapsuleMulti(working, chainIdx, a.CellX, a.CellZ, yA.Value, b.CellX, b.CellZ, yB.Value,
                        profile, maxRadiusSq, pad, effectiveHug, isFloating, clipStart, clipEnd,
                        null, null,
                        spanT0, spanT1, totalChainArc, sampleGroundCellY ?? sampleSurfaceCellY, extendStart, extendEnd);
                }
            }
        }

        var cols = new Dictionary<(int X, int Z), MultiRoadCell>(working.Count);
        foreach (var (key, entry) in working)
            cols[key] = entry.Multi;
        return new MultiFootprint(cols, roadSegs, canalSegs, bridgeSegs, totalLengthM, maxSlope);
    }

    /// <summary>
    /// Lets a planned road meet the roads that are already built as it would if they were in the same plan: where they cross,
    /// the lanes of either stay open and only curbs, sidewalks, medians and walls give way. A road that runs along a built
    /// one covers it instead.
    /// </summary>
    /// <param name="left">Gets the columns that are left as they are built.</param>
    public static MultiFootprint JoinBuiltRoads(
        MultiFootprint planned, IReadOnlyList<PlannedChain> chains, IReadOnlyList<PlannedChain> built,
        Func<int, int, float?> sampleSurfaceCellY, HashSet<(int X, int Z)>? left = null)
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
                left?.Add(key);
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
        public readonly List<(float X0, float Z0, float X1, float Z1, float Arc0, float Arc1)> Pieces = [];
        public readonly List<float> PointArcs = [0f];
        public readonly List<(float Arc, float Y)> Heights = [];
        public float ExtendStart, ExtendEnd;
        public float Length => PointArcs[^1];

        public float HeightAt(float arc)
        {
            if (arc <= Heights[0].Arc) return Heights[0].Y;
            for (var i = 1; i < Heights.Count; i++)
            {
                if (arc > Heights[i].Arc) continue;
                var (a0, y0) = Heights[i - 1];
                var (a1, y1) = Heights[i];
                return a1 - a0 < 1e-3f ? y1 : y0 + (y1 - y0) * (arc - a0) / (a1 - a0);
            }
            return Heights[^1].Y;
        }

        /// <summary>The places between two waypoints where the height is set by another road, measured from the first.</summary>
        public List<(float Along, float Y)> Between(float from, float to)
        {
            var list = new List<(float Along, float Y)>();
            foreach (var (arc, y) in Heights)
                if (arc > from + 0.5f && arc < to - 0.5f) list.Add((arc - from, y));
            return list;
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
    /// Gives roads that meet the same height there: a road takes the height of the ones built or drawn before it. A road that
    /// ends at another's centre line also reaches across its median. Bridges and canals have no entry.
    /// </summary>
    private static RoadLine?[] LineUpRoads(
        IReadOnlyList<PlannedChain> planned, IReadOnlyList<PlannedChain>? meet, Func<int, int, float?> sampleSurfaceCellY)
    {
        var lines = new RoadLine?[planned.Count];
        for (var i = 0; i < planned.Count; i++)
        {
            if (LineOf(planned[i], sampleSurfaceCellY) is not { } line) continue;
            for (var j = 0; j < i; j++)
                if (lines[j] is { } earlier) MeetRoad(line, earlier, false, sampleSurfaceCellY);
            for (var j = 0; meet is not null && j < meet.Count; j++)
                if (LineOf(meet[j], sampleSurfaceCellY) is { } there) MeetRoad(line, there, true, sampleSurfaceCellY);
            lines[i] = line;
        }
        return lines;
    }

    private static RoadLine? LineOf(PlannedChain road, Func<int, int, float?> sampleSurfaceCellY)
    {
        var pts = road.Chain.Points;
        if (pts.Count < 2 || road.Profile.Boxes.Count == 0 || !IsPlainRoad(road.Profile)) return null;
        var line = new RoadLine(road);
        var arc = 0f;
        for (var i = 0; i < pts.Count; i++)
        {
            if (sampleSurfaceCellY(pts[i].CellX, pts[i].CellZ) is { } y) line.Heights.Add((arc, y));
            if (i == pts.Count - 1) break;
            var control = road.Chain.ControlAt(i);
            var steps = control is { } c0 ? CurveSubdivisions(pts[i], c0, pts[i + 1]) : 1;
            float px = pts[i].CellX, pz = pts[i].CellZ;
            for (var s = 1; s <= steps; s++)
            {
                var (nx, nz) = control is { } c ? EvalQuad(pts[i], c, pts[i + 1], s / (float)steps) : (pts[i + 1].CellX, pts[i + 1].CellZ);
                var len = Hypot(nx - px, nz - pz);
                if (len > 1e-3f) line.Pieces.Add((px, pz, nx, nz, arc, arc + len));
                arc += len;
                px = nx;
                pz = nz;
            }
            line.PointArcs.Add(arc);
        }
        return line;
    }

    private static void MeetRoad(RoadLine road, RoadLine other, bool otherIsBuilt, Func<int, int, float?> sampleSurfaceCellY)
    {
        const float touchCells = 1.5f;
        const float maxStepCells = 8f; // 4 m: anything more is a road passing over the other, not joining it
        var hugs = road.Road.HugTerrain && !road.Road.Profile.HasDetails;
        var otherHugs = other.Road.HugTerrain && !other.Road.Profile.HasDetails;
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
                if (y is not { } height || MathF.Abs(height - road.HeightAt(arc)) > maxStepCells) continue;
                last = arc;
                road.SetHeight(arc, height);
            }
        }
    }

    private static int MedianHalfCells(RoadProfile p)
    {
        var half = 0;
        foreach (var b in p.Boxes)
            if (b.Kind == RoadBoxKind.Median && b.MinX < 0 && b.MaxX > 0)
                half = Math.Max(half, Math.Max(-b.MinX, b.MaxX));
        return half;
    }

    /// <summary>A road on the ground: not a bridge and not a canal.</summary>
    public static bool IsPlainRoad(RoadProfile p) => !p.IsBridge && !p.HasWater && !p.LevelElevation;

    /// <summary>How far the highest part in a column stands above the road surface.</summary>
    private static int TopCells(RoadProfile profile, RoadCell cell)
    {
        var top = int.MinValue;
        foreach (var box in profile.Boxes)
            if (!box.IsFluidOrAir && profile.Builds(box, cell)) top = Math.Max(top, box.MaxY);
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
        float extendStart, float extendEnd)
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

        var minX = (int)MathF.Floor(MathF.Min(ax, bx)) - pad;
        var maxX = (int)MathF.Ceiling(MathF.Max(ax, bx)) + pad;
        var minZ = (int)MathF.Floor(MathF.Min(az, bz)) - pad;
        var maxZ = (int)MathF.Ceiling(MathF.Max(az, bz)) + pad;

        for (var cz = minZ; cz <= maxZ; cz++)
        {
            for (var cx = minX; cx <= maxX; cx++)
            {
                if (startPlane is { } sp && ((cx - sp.Ox) * sp.Dx + (cz - sp.Oz) * sp.Dz) < -0.15f)
                    continue;
                if (endPlane is { } ep && ((cx - ep.Ox) * ep.Dx + (cz - ep.Oz) * ep.Dz) > 0.15f)
                    continue;

                var apx = cx - ax;
                var apz = cz - az;
                var rawT = (apx * abx + apz * abz) / lenSq;
                if (clipStart && rawT < tStart) continue;
                if (clipEnd && rawT > tEnd) continue;

                var t = Math.Clamp(rawT, tStart, tEnd);
                var projX = ax + abx * t;
                var projZ = az + abz * t;
                var dx = cx - projX;
                var dz = cz - projZ;
                var distSq = dx * dx + dz * dz;
                if (distSq > maxRadiusSq) continue;

                var dist = MathF.Sqrt(distSq);
                var side = dx * rx + dz * rz;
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

        // Same chain: keep closest-to-centerline / inner channel priority, preserving any underpass already paired.
        var ez2 = eCell.Zone;
        var cz2 = cCell.Zone;
        var eOuter = ez2 is RoadZone.Curb or RoadZone.Sidewalk or RoadZone.Wall or RoadZone.Foundation or RoadZone.Carve;
        var cOuter = cz2 is RoadZone.Curb or RoadZone.Sidewalk or RoadZone.Wall or RoadZone.Foundation or RoadZone.Carve;
        MultiRasterEntry chosen;
        if (eOuter != cOuter)
            chosen = cOuter ? existing : candidate;
        else if (MathF.Abs(candidate.AbsDist - existing.AbsDist) > 0.05f)
            chosen = candidate.AbsDist < existing.AbsDist ? candidate : existing;
        else
            chosen = cCell.SurfaceY > eCell.SurfaceY ? candidate : existing;
        if (eCell.IntersectedByRoadway && !chosen.Multi.Primary.IntersectedByRoadway && chosen.Multi.Primary.Zone == ez2)
            chosen = chosen with { Multi = chosen.Multi with { Primary = chosen.Multi.Primary with { IntersectedByRoadway = true } } };

        var under = existing.Multi.Underpass ?? candidate.Multi.Underpass;
        return under.HasValue && !chosen.Multi.Underpass.HasValue
            ? chosen with { Multi = chosen.Multi with { Underpass = under } }
            : chosen;
    }
}
