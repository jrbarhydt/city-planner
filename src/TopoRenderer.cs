using System.Diagnostics;
using Kiln;

namespace CityPlanner;

/// <summary>Decoded topographic map data kept on the client for fast cursor lookups and PNG rendering.</summary>
internal sealed class DecodedMap
{
    public MapSnapshot Snapshot { get; }
    public ushort[] HeightsQ { get; }   // 0 = void; otherwise 1 + (cellY - OriginCellY) * 4 + sub(1..4) -> 0.125 m steps
    public byte[] Materials { get; }
    public TopoFlags[] Flags { get; }
    private readonly byte[]? _fills; // how full the highest cell of the ground is
    public float MinElevMetres { get; }
    public float MaxElevMetres { get; }

    public int Width => Snapshot.Width;
    public int Depth => Snapshot.Depth;

    public DecodedMap(MapSnapshot snapshot)
    {
        Snapshot = snapshot;
        var count = snapshot.Width * snapshot.Depth;
        HeightsQ = new ushort[count];
        Materials = new byte[count];
        Flags = new TopoFlags[count];
        if (count == 0 || snapshot.CompressedColumns.Length == 0) return;

        var raw = BaseScanner.Decompress(snapshot.CompressedColumns, count * 4);
        var minQ = int.MaxValue;
        var maxQ = int.MinValue;
        for (var i = 0; i < count; i++)
        {
            var off = i * 4;
            var hq = (ushort)(raw[off] | (raw[off + 1] << 8));
            HeightsQ[i] = hq;
            Materials[i] = raw[off + 2];
            Flags[i] = (TopoFlags)raw[off + 3];
            if (hq > 0)
            {
                if (hq < minQ) minQ = hq;
                if (hq > maxQ) maxQ = hq;
            }
        }
        if (minQ <= maxQ)
        {
            MinElevMetres = ElevMetresFromQ(minQ);
            MaxElevMetres = ElevMetresFromQ(maxQ);
        }
        if (snapshot.CompressedFills is { Length: > 0 } fills) _fills = BaseScanner.Decompress(fills, count);
    }

    /// <summary>The same map with other ground. Colours that go by the elevation keep their range.</summary>
    private DecodedMap(DecodedMap map, ushort[] heights)
    {
        (Snapshot, HeightsQ, Materials, Flags, _fills) = (map.Snapshot, heights, map.Materials, map.Flags, map._fills);
        (MinElevMetres, MaxElevMetres) = (map.MinElevMetres, map.MaxElevMetres);
    }

    /// <summary>The map as it will be with the ground that is planned.</summary>
    public DecodedMap With(PlannedGround planned)
    {
        var heights = (ushort[])HeightsQ.Clone();
        for (var i = 0; i < heights.Length; i++)
            if (heights[i] != 0 && !float.IsNaN(planned.Heights[i]))
                heights[i] = (ushort)Math.Clamp(1 + (int)MathF.Round((planned.Heights[i] - Snapshot.OriginCellY) * 4), 2, ushort.MaxValue);
        return new DecodedMap(this, heights);
    }

    /// <summary>The exact height of the ground at a place in the arrays, in world cells. NaN where there is none.</summary>
    public float GroundAt(int i)
    {
        var hq = HeightsQ[i];
        if (hq == 0) return float.NaN;
        return _fills is null || hq < 2 ? Snapshot.OriginCellY + (hq - 1) * 0.25f : TerrainPlan.HeightOf(Snapshot.OriginCellY + (hq - 2) / 4, _fills[i]);
    }

    public float ElevMetresFromQ(int hq) => (float)(Snapshot.GridOriginY + (Snapshot.OriginCellY + (hq - 1) * 0.25) * Snapshot.CellSize);

    public float? SampleWorldSurfaceCellY(int worldCellX, int worldCellZ)
    {
        var lx = worldCellX - Snapshot.OriginCellX;
        var lz = worldCellZ - Snapshot.OriginCellZ;
        if (lx < 0 || lz < 0 || lx >= Width || lz >= Depth) return null;
        var hq = HeightsQ[lz * Width + lx];
        if (hq == 0) return null;
        return Snapshot.OriginCellY + (hq - 1) * 0.25f;
    }

    public double? SampleWorldSurfaceMetres(int worldCellX, int worldCellZ)
    {
        if (SampleWorldSurfaceCellY(worldCellX, worldCellZ) is not { } cy) return null;
        return Snapshot.GridOriginY + cy * Snapshot.CellSize;
    }

    public WorldPosition CellSurfaceWorldPos(int worldCellX, int worldCellZ, double yOffsetMetres = 0.0)
    {
        var cs = (double)Snapshot.CellSize;
        var surfY = SampleWorldSurfaceMetres(worldCellX, worldCellZ)
            ?? (Snapshot.GridOriginY + Snapshot.PlayerCellY * cs);
        return new WorldPosition(
            Snapshot.GridOriginX + (worldCellX + 0.5) * cs,
            surfY + yOffsetMetres,
            Snapshot.GridOriginZ + (worldCellZ + 0.5) * cs);
    }

    public WorldPosition CellWorldPos(int worldCellX, double surfaceCellY, int worldCellZ, double yOffsetMetres = 0.0)
    {
        var cs = (double)Snapshot.CellSize;
        return new WorldPosition(
            Snapshot.GridOriginX + (worldCellX + 0.5) * cs,
            Snapshot.GridOriginY + surfaceCellY * cs + yOffsetMetres,
            Snapshot.GridOriginZ + (worldCellZ + 0.5) * cs);
    }

    public bool TrySample(int wx, int wz, out float elevMetres, out byte material, out TopoFlags flags)
    {
        if (wx < 0 || wz < 0 || wx >= Width || wz >= Depth)
        {
            elevMetres = 0;
            material = 0;
            flags = TopoFlags.None;
            return false;
        }
        var idx = wz * Width + wx;
        var hq = HeightsQ[idx];
        material = Materials[idx];
        flags = Flags[idx];
        elevMetres = hq > 0 ? ElevMetresFromQ(hq) : 0;
        return hq > 0;
    }
}

/// <summary>The heights that a terrain plan gives the ground of a map, in world cells: NaN where it stays. Never changed once made.</summary>
internal sealed record PlannedGround(int OriginX, int OriginZ, int Width, int Depth, float[] Heights)
{
    public bool Fits(DecodedMap map) =>
        OriginX == map.Snapshot.OriginCellX && OriginZ == map.Snapshot.OriginCellZ && Width == map.Width && Depth == map.Depth;
}

/// <summary>Cities: Skylines style color lenses for the top-down map.</summary>
internal enum MapInfoView : byte
{
    Topographic = 0,
    Slope = 1,
    Elevation = 2,
    Resources = 3,
}

/// <summary>Resource/hazard classification used by the Resources Info View and Hazard highlight.</summary>
internal enum SurfaceResourceKind : byte
{
    None = 0,
    OreOrMineral = 1,
    FertileSoil = 2,
    Luminous = 3,
    HazardLava = 4,
    Bedrock = 5,
}

/// <summary>
/// Renders a <see cref="DecodedMap"/> into a shaded-relief topographic PNG (North = +Z at top, East = +X at right):
/// directional hillshade, optional 2 m / 10 m contour lines, Cities: Skylines style Info Views (Topographic, Slope,
/// Elevation, Resources), hazard highlights, altar border, and planned road/canal/plot footprint overlay.
/// </summary>
internal static class TopoRenderer
{
    // Contour spacing in 0.125 m quarter-cells: 16 = 2.0 m minor, 80 = 10.0 m major index.
    private const int MinorContourQ = 16;
    private const int MajorContourQ = 80;

    /// <summary>Renders the base RGBA buffer once per (map, contours, infoView, hazards) so plan edits composite cheaply.</summary>
    public static byte[] RenderBasePixels(
        DecodedMap map,
        bool showContours,
        MapInfoView infoView = MapInfoView.Topographic,
        bool showHazards = true,
        Func<byte, SurfaceResourceKind>? classifyResource = null,
        float? elevRangeMin = null,
        float? elevRangeMax = null,
        int? buildLevel = null,
        PlannedGround? planned = null)
    {
        var ground = map;
        if (planned is not null && planned.Fits(map)) map = map.With(planned);
        else planned = null;
        var w = map.Width;
        var d = map.Depth;
        var pixels = new byte[w * d * 4];
        var heights = map.HeightsQ;
        var mats = map.Materials;
        var flags = map.Flags;

        var elevMin = elevRangeMin ?? map.MinElevMetres;
        var elevMax = elevRangeMax ?? map.MaxElevMetres;
        var elevSpan = Math.Max(1f, elevMax - elevMin);
        var bMinX = map.Snapshot.BaseMinCellX - map.Snapshot.OriginCellX;
        var bMaxX = map.Snapshot.BaseMaxCellX - map.Snapshot.OriginCellX;
        var bMinZ = map.Snapshot.BaseMinCellZ - map.Snapshot.OriginCellZ;
        var bMaxZ = map.Snapshot.BaseMaxCellZ - map.Snapshot.OriginCellZ;

        // NW sun direction (normalized): (-0.58, +0.58 in Z-north, +0.57 up).
        const float lx = -0.58f;
        const float lz = 0.58f;
        const float ly = 0.57f;

        for (var wz = 0; wz < d; wz++)
        {
            var py = d - 1 - wz; // +Z is North -> top of image
            for (var wx = 0; wx < w; wx++)
            {
                var idx = wz * w + wx;
                var hq = heights[idx];
                var pOff = (py * w + wx) * 4;

                if (hq == 0)
                {
                    pixels[pOff] = 18;
                    pixels[pOff + 1] = 22;
                    pixels[pOff + 2] = 32;
                    pixels[pOff + 3] = 255;
                    continue;
                }

                var f = flags[idx];
                var mat = mats[idx];

                var elevNorm = Math.Clamp((map.ElevMetresFromQ(hq) - elevMin) / elevSpan, 0f, 1f);
                var hypso = 0.88f + Math.Clamp((map.ElevMetresFromQ(hq) - map.MinElevMetres) / Math.Max(4f, map.MaxElevMetres - map.MinElevMetres), 0f, 1f) * 0.24f;

                var hL = SampleQ(heights, w, d, wx - 1, wz, hq);
                var hR = SampleQ(heights, w, d, wx + 1, wz, hq);
                var hS = SampleQ(heights, w, d, wx, wz - 1, hq);
                var hN = SampleQ(heights, w, d, wx, wz + 1, hq);
                var dzdx = (hR - hL) * 0.125f / 1.0f;
                var dzdz = (hN - hS) * 0.125f / 1.0f;

                var invLen = 1f / MathF.Sqrt(dzdx * dzdx + dzdz * dzdz + 1f);
                var nx = -dzdx * invLen;
                var ny = invLen;
                var nz = -dzdz * invLen;
                var ndotl = Math.Clamp(nx * lx + ny * ly + nz * lz, 0f, 1f);
                var shade = (0.58f + ndotl * 0.62f) * hypso;

                var resKind = classifyResource is not null ? classifyResource(mat) : DefaultClassifyResource(mat);
                byte r, g, b;

                if (showHazards && resKind == SurfaceResourceKind.HazardLava)
                {
                    // Lava & Shroud Lava always pop clearly in crimson-orange when Hazards are enabled.
                    var isShroudLava = mat == 16;
                    r = isShroudLava ? (byte)228 : (byte)246;
                    g = isShroudLava ? (byte)64 : (byte)96;
                    b = isShroudLava ? (byte)164 : (byte)42;
                }
                else if (infoView == MapInfoView.Slope)
                {
                    if (f.HasFlag(TopoFlags.Water))
                    {
                        r = 56; g = 132; b = 196;
                    }
                    else if (f.HasFlag(TopoFlags.Building))
                    {
                        r = 212; g = 216; b = 224;
                    }
                    else
                    {
                        var slopePct = MathF.Sqrt(dzdx * dzdx + dzdz * dzdz) * 100f;
                        var (sr, sg, sb) = SlopeColor(slopePct);
                        var mildShade = 0.78f + ndotl * 0.34f;
                        r = ClampByte(sr * mildShade);
                        g = ClampByte(sg * mildShade);
                        b = ClampByte(sb * mildShade);
                    }
                }
                else if (infoView == MapInfoView.Elevation)
                {
                    if (f.HasFlag(TopoFlags.Water))
                    {
                        r = 46; g = 114; b = 178;
                    }
                    else
                    {
                        var (er, eg, eb) = ElevationRamp(elevNorm);
                        var mildShade = 0.76f + ndotl * 0.36f;
                        r = ClampByte(er * mildShade);
                        g = ClampByte(eg * mildShade);
                        b = ClampByte(eb * mildShade);
                        if (f.HasFlag(TopoFlags.Building))
                        {
                            r = Blend(r, 240, 0.35f);
                            g = Blend(g, 240, 0.35f);
                            b = Blend(b, 244, 0.35f);
                        }
                    }
                }
                else if (infoView == MapInfoView.Resources)
                {
                    var mildShade = 0.72f + ndotl * 0.38f;
                    if (resKind == SurfaceResourceKind.OreOrMineral)
                    {
                        r = 248; g = 184; b = 54;
                    }
                    else if (resKind == SurfaceResourceKind.Luminous)
                    {
                        r = 68; g = 232; b = 244;
                    }
                    else if (resKind == SurfaceResourceKind.FertileSoil)
                    {
                        r = ClampByte(118 * mildShade); g = ClampByte(214 * mildShade); b = ClampByte(88 * mildShade);
                    }
                    else if (resKind == SurfaceResourceKind.Bedrock)
                    {
                        r = 38; g = 40; b = 48;
                    }
                    else if (f.HasFlag(TopoFlags.Water))
                    {
                        r = 46; g = 96; b = 140;
                    }
                    else if (f.HasFlag(TopoFlags.Building))
                    {
                        r = ClampByte(118 * mildShade); g = ClampByte(124 * mildShade); b = ClampByte(138 * mildShade);
                    }
                    else
                    {
                        r = ClampByte(64 * mildShade); g = ClampByte(70 * mildShade); b = ClampByte(82 * mildShade);
                    }
                }
                else
                {
                    var (br, bg, bb) = BaseColor(mat, f);
                    r = ClampByte(br * shade);
                    g = ClampByte(bg * shade);
                    b = ClampByte(bb * shade);
                }

                if (f.HasFlag(TopoFlags.Building))
                {
                    if (IsDifferentBuildingEdge(flags, w, d, wx, wz))
                    {
                        r = ClampByte(r * 0.55f);
                        g = ClampByte(g * 0.55f);
                        b = ClampByte(b * 0.55f);
                    }
                }
                else if (showContours && !f.HasFlag(TopoFlags.Water))
                {
                    var band = hq / MinorContourQ;
                    var lowerNeighbour =
                        (hL > 0 && hL / MinorContourQ < band) ||
                        (hR > 0 && hR / MinorContourQ < band) ||
                        (hS > 0 && hS / MinorContourQ < band) ||
                        (hN > 0 && hN / MinorContourQ < band);
                    if (lowerNeighbour)
                    {
                        var major = (hq / MajorContourQ) > Math.Min(
                            Math.Min(hL > 0 ? hL / MajorContourQ : int.MaxValue, hR > 0 ? hR / MajorContourQ : int.MaxValue),
                            Math.Min(hS > 0 ? hS / MajorContourQ : int.MaxValue, hN > 0 ? hN / MajorContourQ : int.MaxValue));
                        var mix = major ? 0.52f : 0.25f;
                        r = Blend(r, 14, mix);
                        g = Blend(g, 16, mix);
                        b = Blend(b, 20, mix);
                    }
                }

                if (planned is not null && planned.Heights[idx] - ground.GroundAt(idx) is var by && MathF.Abs(by) > ShownChange)
                {
                    var to = by < 0 ? Dug : Filled;
                    var mix = 0.3f + 0.3f * Math.Min(1f, MathF.Abs(by) / 8f);
                    r = Blend(r, to.R, mix);
                    g = Blend(g, to.G, mix);
                    b = Blend(b, to.B, mix);
                }

                if (buildLevel is { } level && IsOnLevelLine(map, level, wx, wz))
                {
                    r = Blend(r, LevelLine.R, 0.88f);
                    g = Blend(g, LevelLine.G, 0.88f);
                    b = Blend(b, LevelLine.B, 0.88f);
                }

                if (wx == bMinX || wx == bMaxX || wz == bMinZ || wz == bMaxZ)
                {
                    r = Blend(r, 226, 0.75f);
                    g = Blend(g, 196, 0.75f);
                    b = Blend(b, 116, 0.75f);
                }

                pixels[pOff] = r;
                pixels[pOff + 1] = g;
                pixels[pOff + 2] = b;
                pixels[pOff + 3] = 255;
            }
        }

        return pixels;
    }

    /// <summary>The colours of ground that is taken away, and added.</summary>
    public static readonly Color Dug = new(77, 159, 232), Filled = new(255, 157, 77);

    /// <summary>In cells: less than this isn't shown as a change.</summary>
    public const float ShownChange = 0.06f;

    /// <summary>The colour of the line along which the ground has the build level.</summary>
    public static readonly Color LevelLine = new(255, 206, 40);

    /// <summary>Whether the ground crosses the build level at a cell of the map: both cells beside the line count, so it is thicker
    /// than a contour. Around buildings and over water there is none, as with contours.</summary>
    public static bool IsOnLevelLine(DecodedMap map, int level, int x, int z)
    {
        const TopoFlags covered = TopoFlags.Building | TopoFlags.Water;
        int w = map.Width, at = z * w + x;
        if (map.HeightsQ[at] == 0 || (map.Flags[at] & covered) != 0) return false;
        var from = (level - 1 - map.Snapshot.OriginCellY) * 4 + 1; // more than that is the build level, or above it
        var above = map.HeightsQ[at] > from;
        return (x > 0 && Differs(at - 1)) || (x < w - 1 && Differs(at + 1)) || (z > 0 && Differs(at - w)) || (z < map.Depth - 1 && Differs(at + w));

        bool Differs(int there) => map.HeightsQ[there] is > 0 and var q && (map.Flags[there] & covered) == 0 && q > from != above;
    }

    /// <summary>Composites the optional planned-road footprint onto a copy of <paramref name="basePixels"/> and encodes PNG.</summary>
    public static byte[] EncodeWithOverlay(DecodedMap map, byte[] basePixels, IReadOnlyDictionary<(int X, int Z), RoadCell>? roadColumns, Logger log, bool logTiming = false)
    {
        var sw = logTiming ? Stopwatch.StartNew() : null;
        var w = map.Width;
        var d = map.Depth;
        byte[] pixels;
        if (roadColumns is null || roadColumns.Count == 0)
        {
            pixels = basePixels;
        }
        else
        {
            pixels = new byte[basePixels.Length];
            Buffer.BlockCopy(basePixels, 0, pixels, 0, basePixels.Length);

            var ox = map.Snapshot.OriginCellX;
            var oz = map.Snapshot.OriginCellZ;
            var bMinX = map.Snapshot.BaseMinCellX;
            var bMaxX = map.Snapshot.BaseMaxCellX;
            var bMinZ = map.Snapshot.BaseMinCellZ;
            var bMaxZ = map.Snapshot.BaseMaxCellZ;

            foreach (var ((cx, cz), cell) in roadColumns)
            {
                var wx = cx - ox;
                var wz = cz - oz;
                if (wx < 0 || wz < 0 || wx >= w || wz >= d) continue;

                var py = d - 1 - wz;
                var pOff = (py * w + wx) * 4;
                var f = map.Flags[wz * w + wx];
                var outside = cx < bMinX || cx > bMaxX || cz < bMinZ || cz > bMaxZ;

                var isEdge =
                    !roadColumns.ContainsKey((cx - 1, cz)) ||
                    !roadColumns.ContainsKey((cx + 1, cz)) ||
                    !roadColumns.ContainsKey((cx, cz - 1)) ||
                    !roadColumns.ContainsKey((cx, cz + 1));

                byte tr, tg, tb;
                float mix;
                if (outside)
                {
                    tr = 210; tg = 86; tb = 86;
                    mix = isEdge ? 0.85f : 0.45f;
                }
                else if (f.HasFlag(TopoFlags.Building) && !cell.OnBuilt)
                {
                    // Building conflict warning (buildings are preserved when building).
                    tr = 242; tg = 94; tb = 74;
                    mix = isEdge ? 0.90f : 0.65f;
                }
                else if (cell.IsBridgeDeck)
                {
                    if (cell.IsBridgePier)
                    {
                        tr = 248; tg = 216; tb = 152;
                        mix = 0.88f;
                    }
                    else if (cell.Zone == RoadZone.Wall)
                    {
                        tr = 232; tg = 164; tb = 112;
                        mix = isEdge ? 0.94f : 0.82f;
                    }
                    else
                    {
                        tr = 224; tg = 148; tb = 92;
                        mix = isEdge ? 0.92f : 0.72f;
                    }
                }
                else if (f.HasFlag(TopoFlags.Water))
                {
                    tr = 112; tg = 214; tb = 244;
                    mix = isEdge ? 0.88f : 0.58f;
                }
                else
                {
                    (tr, tg, tb, mix) = cell.Zone switch
                    {
                        RoadZone.Water => ((byte)56, (byte)186, (byte)242, isEdge ? 0.90f : 0.78f),
                        RoadZone.Curb => ((byte)246, (byte)242, (byte)230, isEdge ? 0.90f : 0.78f),
                        RoadZone.Sidewalk => ((byte)176, (byte)204, (byte)236, isEdge ? 0.86f : 0.64f),
                        RoadZone.Median => ((byte)154, (byte)222, (byte)138, 0.78f),
                        RoadZone.Wall => ((byte)216, (byte)184, (byte)236, isEdge ? 0.92f : 0.80f),
                        RoadZone.Foundation => ((byte)156, (byte)164, (byte)180, 0.62f),
                        RoadZone.Carve => ((byte)120, (byte)130, (byte)146, 0.55f),
                        RoadZone.PlotPad => isEdge
                            ? ((byte)168, (byte)236, (byte)176, 0.86f)
                            : ((byte)112, (byte)204, (byte)142, 0.56f),
                        RoadZone.PlotGate => ((byte)118, (byte)236, (byte)255, 0.94f),
                        _ => isEdge
                            ? ((byte)255, (byte)242, (byte)188, 0.88f)
                            : ((byte)232, (byte)196, (byte)104, 0.62f),
                    };
                }

                pixels[pOff] = Blend(pixels[pOff], tr, mix);
                pixels[pOff + 1] = Blend(pixels[pOff + 1], tg, mix);
                pixels[pOff + 2] = Blend(pixels[pOff + 2], tb, mix);
            }
        }

        var png = PngEncoder.EncodeRgba(w, d, pixels);
        if (sw is not null)
        {
            sw.Stop();
            log.Info($"topo render: {w}x{d} px, {roadColumns?.Count ?? 0} planned road cols, {png.Length / 1024.0:0.0} KiB PNG in {sw.Elapsed.TotalMilliseconds:0.0} ms");
        }
        return png;
    }

    private static int SampleQ(ushort[] heights, int w, int d, int x, int z, int fallback)
    {
        if (x < 0 || z < 0 || x >= w || z >= d) return fallback;
        var v = heights[z * w + x];
        return v > 0 ? v : fallback;
    }

    private static bool IsDifferentBuildingEdge(TopoFlags[] flags, int w, int d, int x, int z) =>
        !IsBuildingAt(flags, w, d, x - 1, z) ||
        !IsBuildingAt(flags, w, d, x + 1, z) ||
        !IsBuildingAt(flags, w, d, x, z - 1) ||
        !IsBuildingAt(flags, w, d, x, z + 1);

    private static bool IsBuildingAt(TopoFlags[] flags, int w, int d, int x, int z) =>
        x >= 0 && z >= 0 && x < w && z < d && flags[z * w + x].HasFlag(TopoFlags.Building);

    private static (byte R, byte G, byte B) BaseColor(byte mat, TopoFlags flags)
    {
        if (flags.HasFlag(TopoFlags.Water)) return (58, 122, 178);
        if (flags.HasFlag(TopoFlags.Building)) return (186, 148, 118);
        if (flags.HasFlag(TopoFlags.Road)) return (196, 178, 146);

        return mat switch
        {
            1 or 10 or 12 or 52 or 59 or 70 or 79 or 80 or 88 or 103 or 105 or 110 => (98, 126, 86),
            39 or 41 or 45 or 77 or 111 => (108, 92, 72),
            9 or 28 or 46 or 74 or 75 or 95 or 108 => (178, 158, 118),
            56 or 57 => (196, 210, 224),
            2 or 8 or 13 or 40 or 42 or 66 or 67 or 69 or 81 or 86 or 87 or 100 or 102 or 106 or 107 or 109 => (126, 128, 132),
            32 or 93 => (84, 156, 172),
            _ => (116, 114, 94),
        };
    }

    public static SurfaceResourceKind DefaultClassifyResource(byte mat) => mat switch
    {
        16 or 34 => SurfaceResourceKind.HazardLava,
        5 => SurfaceResourceKind.Bedrock,
        32 or 93 => SurfaceResourceKind.Luminous,
        39 or 41 or 45 or 70 or 75 or 77 or 79 or 80 or 88 or 103 or 105 or 110 or 111 => SurfaceResourceKind.FertileSoil,
        90 => SurfaceResourceKind.OreOrMineral,
        _ => SurfaceResourceKind.None,
    };

    internal static (byte R, byte G, byte B) SlopeColor(float slopePct)
    {
        // 0..10% = flat buildable green; 10..26% = smooth ramp amber; 26%+ = steep cliff coral-red.
        if (slopePct <= 10f)
        {
            var t = slopePct / 10f;
            return (Blend(68, 128, t), Blend(176, 194, t), Blend(96, 84, t));
        }
        if (slopePct <= 26f)
        {
            var t = (slopePct - 10f) / 16f;
            return (Blend(196, 232, t), Blend(196, 152, t), Blend(74, 62, t));
        }
        var steepT = Math.Clamp((slopePct - 26f) / 28f, 0f, 1f);
        return (Blend(224, 188, steepT), Blend(92, 46, steepT), Blend(74, 52, steepT));
    }

    internal static (byte R, byte G, byte B) ElevationRamp(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        if (t < 0.25f)
        {
            var k = t / 0.25f;
            return (Blend(48, 72, k), Blend(98, 154, k), Blend(146, 112, k));
        }
        if (t < 0.50f)
        {
            var k = (t - 0.25f) / 0.25f;
            return (Blend(72, 164, k), Blend(154, 192, k), Blend(112, 92, k));
        }
        if (t < 0.75f)
        {
            var k = (t - 0.50f) / 0.25f;
            return (Blend(164, 214, k), Blend(192, 140, k), Blend(92, 86, k));
        }
        var topK = (t - 0.75f) / 0.25f;
        return (Blend(214, 238, topK), Blend(140, 232, topK), Blend(86, 224, topK));
    }

    private static byte ClampByte(float v) => (byte)Math.Clamp((int)MathF.Round(v), 0, 255);
    private static byte Blend(byte a, byte b, float t) => ClampByte(a + (b - a) * t);
}
