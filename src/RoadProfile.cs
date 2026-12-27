using System.Globalization;
using Kiln;

namespace CityPlanner;

public enum RoadBoxKind : byte
{
    Roadway = 0,
    Median = 1,
    Curb = 2,
    Sidewalk = 3,
    Foundation = 4,
    Wall = 5,
    Custom = 6,
    Water = 7,
    Carve = 8,
}

public enum RoadZone : byte
{
    Roadway = 0,
    Water = 1,
    Median = 2,
    Curb = 3,
    Sidewalk = 4,
    Wall = 5,
    Foundation = 6,
    Carve = 7,
    PlotPad = 8,
    PlotGate = 9,
}

/// <summary>
/// One editable rectangular block in a road's 2D cross-section, measured in 0.5 m voxel cells relative to the road's
/// centerline (X = 0; negative = left, positive = right) and ground reference elevation (Y = 0).
/// </summary>
public sealed record CrossSectionBox(
    string Name,
    RoadBoxKind Kind,
    int MinX,
    int MaxX,
    int MinY,
    int MaxY,
    byte MaterialId,
    bool Mirror,
    bool FillToGround,
    bool CarveAbove)
{
    public const int MinCoordX = -24;
    public const int MaxCoordX = 24;
    public const int MinCoordY = -12;
    public const int MaxCoordY = 18;
    public const int MinEveryCells = 3;
    public const int MaxEveryCells = 24;
    public const int MaxPostCells = 6;

    public PartRun Run { get; init; }
    /// <summary>From one post to the next. It gives a little, so that they come out even.</summary>
    public int EveryCells { get; init; } = 8;
    public int PostCells { get; init; } = 2;

    /// <summary>Lanes, water and what carries them are always solid.</summary>
    public bool CanHaveSpans => Kind is not (RoadBoxKind.Roadway or RoadBoxKind.Water or RoadBoxKind.Carve or RoadBoxKind.Foundation);

    public int WidthCells => Math.Max(1, MaxX - MinX);
    public int HeightCells => Math.Max(1, MaxY - MinY);
    public float WidthMetres => WidthCells * 0.5f;
    public float HeightMetres => HeightCells * 0.5f;

    public bool HasDistinctMirror => Mirror && (MinX != -MaxX);

    public CrossSectionBox Clamped()
    {
        var x0 = Math.Clamp(Math.Min(MinX, MaxX), MinCoordX, MaxCoordX - 1);
        var x1 = Math.Clamp(Math.Max(MinX, MaxX), x0 + 1, MaxCoordX);
        var y0 = Math.Clamp(Math.Min(MinY, MaxY), MinCoordY, MaxCoordY - 1);
        var y1 = Math.Clamp(Math.Max(MinY, MaxY), y0 + 1, MaxCoordY);
        var safeName = string.IsNullOrWhiteSpace(Name) ? DefaultName(Kind) : Name.Trim();
        var every = Math.Clamp(EveryCells, MinEveryCells, MaxEveryCells);
        var spans = CanHaveSpans && Run is PartRun.Posts or PartRun.Arches;
        return this with
        {
            Name = safeName, MinX = x0, MaxX = x1, MinY = y0, MaxY = y1,
            Run = spans ? Run : PartRun.Solid, EveryCells = spans ? every : 8, PostCells = spans ? Math.Clamp(PostCells, 1, Math.Min(MaxPostCells, every - 2)) : 2,
        };
    }

    /// <summary>Where the part begins at a place along the road: at its foot in a post, higher up in an arch. Null: nothing is there.</summary>
    /// <param name="along">How far the place is from where the stretch begins.</param>
    /// <param name="length">The length of the stretch, with a post at both ends.</param>
    /// <param name="slant">See <see cref="PartPlace"/>. A thin beam across the road is a little thicker there, or its blocks would only touch at their corners.</param>
    public int? BottomAt(float along, float length, float slant = 1)
    {
        if (Run == PartRun.Solid) return MinY;
        var free = length - PostCells; // the last post is at the end of it
        var bays = Math.Max(1, (int)MathF.Round(free / EveryCells));
        var bay = free / bays;
        var open = bay - PostCells;
        var thicker = PostCells == 1 && MaxX - MinX > 2 ? slant - 1 : 0;
        if (open < 1.9f || along >= free - thicker) return MinY;
        // The bays differ by one cell where the length doesn't divide evenly. That way each arch is the same left and right.
        var nr = Math.Clamp((int)(along / bay), 0, bays - 1);
        if (along < MathF.Round(nr * bay)) nr--;
        else if (nr < bays - 1 && along >= MathF.Round((nr + 1) * bay)) nr++;
        float from = MathF.Round(nr * bay), into = along - from - PostCells;
        open = MathF.Round((nr + 1) * bay) - from - PostCells;
        if (into < thicker) return MinY;
        if (Run == PartRun.Posts) return null;
        var crown = HeightCells - 1f;
        var rise = MathF.Min(open / 2, crown);
        var u = into / open * 2 - 1;
        return MinY + Math.Clamp((int)MathF.Round(crown - rise + rise * MathF.Sqrt(MathF.Max(0, 1 - u * u))), 0, HeightCells - 1);
    }

    public bool CoversLateral(float signedLateralCells)
    {
        if (signedLateralCells >= MinX && signedLateralCells <= MaxX)
            return true;
        if (HasDistinctMirror && signedLateralCells >= -MaxX && signedLateralCells <= -MinX)
            return true;
        return false;
    }

    /// <summary>Like <see cref="CoversLateral"/>, without the column on the inner edge.</summary>
    public bool OwnsLateral(float lateral) =>
        Owns(MinX, MaxX, lateral) || (HasDistinctMirror && Owns(-MaxX, -MinX, lateral));

    private static bool Owns(int min, int max, float lateral)
    {
        const float slack = 0.01f; // so rounding on curves can't move a column from one part to the next
        if (min > 0) return lateral > min + slack && lateral <= max + slack;
        if (max < 0) return lateral < max - slack && lateral >= min - slack;
        return lateral >= min - slack && lateral <= max + slack;
    }

    /// <summary>Whether a column of a plot's edge is the wall beside this moat.</summary>
    public bool IsLining(float lateral) =>
        Kind == RoadBoxKind.Water && !OwnsLateral(lateral) && lateral >= MinX - 1.01f && lateral <= MaxX + 1.01f;

    public bool IsFluidOrAir => Kind is RoadBoxKind.Water or RoadBoxKind.Carve;

    public RoadZone ToPreviewZone() => Kind switch
    {
        RoadBoxKind.Roadway => RoadZone.Roadway,
        RoadBoxKind.Water => RoadZone.Water,
        RoadBoxKind.Median => RoadZone.Median,
        RoadBoxKind.Curb => RoadZone.Curb,
        RoadBoxKind.Sidewalk => RoadZone.Sidewalk,
        RoadBoxKind.Wall => RoadZone.Wall,
        RoadBoxKind.Foundation => RoadZone.Foundation,
        RoadBoxKind.Carve => RoadZone.Carve,
        _ => RoadZone.Sidewalk,
    };

    public static string DefaultName(RoadBoxKind kind) => kind switch
    {
        RoadBoxKind.Roadway => "Roadway",
        RoadBoxKind.Water => "Water",
        RoadBoxKind.Carve => "Carve",
        RoadBoxKind.Median => "Median",
        RoadBoxKind.Curb => "Curb",
        RoadBoxKind.Sidewalk => "Sidewalk",
        RoadBoxKind.Foundation => "Foundation",
        RoadBoxKind.Wall => "Wall",
        _ => "Trim",
    };

    public string Format()
    {
        var safe = Name.Replace('|', '/').Replace(';', ',').Trim();
        if (safe.Length == 0) safe = DefaultName(Kind);
        return string.Join("|",
            safe,
            ((int)Kind).ToString(CultureInfo.InvariantCulture),
            MinX.ToString(CultureInfo.InvariantCulture),
            MaxX.ToString(CultureInfo.InvariantCulture),
            MinY.ToString(CultureInfo.InvariantCulture),
            MaxY.ToString(CultureInfo.InvariantCulture),
            MaterialId.ToString(CultureInfo.InvariantCulture),
            Mirror ? "1" : "0",
            FillToGround ? "1" : "0",
            CarveAbove ? "1" : "0") + (Run == PartRun.Solid ? "" : string.Create(CultureInfo.InvariantCulture, $"|{(int)Run}|{EveryCells}|{PostCells}"));
    }

    public static bool TryParse(string raw, out CrossSectionBox? box)
    {
        box = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var p = raw.Split('|');
        if (p.Length < 10) return false;
        if (!int.TryParse(p[1], CultureInfo.InvariantCulture, out var kind)) return false;
        if (!int.TryParse(p[2], CultureInfo.InvariantCulture, out var x0)) return false;
        if (!int.TryParse(p[3], CultureInfo.InvariantCulture, out var x1)) return false;
        if (!int.TryParse(p[4], CultureInfo.InvariantCulture, out var y0)) return false;
        if (!int.TryParse(p[5], CultureInfo.InvariantCulture, out var y1)) return false;
        if (!byte.TryParse(p[6], CultureInfo.InvariantCulture, out var mat)) return false;

        box = new CrossSectionBox(
            p[0],
            (RoadBoxKind)Math.Clamp(kind, 0, (int)RoadBoxKind.Carve),
            x0, x1, y0, y1, mat,
            p[7] == "1",
            p[8] == "1",
            p[9] == "1")
        {
            Run = p.Length > 10 && int.TryParse(p[10], CultureInfo.InvariantCulture, out var run) ? (PartRun)run : PartRun.Solid,
            EveryCells = p.Length > 11 && int.TryParse(p[11], CultureInfo.InvariantCulture, out var every) ? every : 8,
            PostCells = p.Length > 12 && int.TryParse(p[12], CultureInfo.InvariantCulture, out var post) ? post : 2,
        }.Clamped();
        return true;
    }
}

/// <summary>
/// Longitudinal bridge structure settings attached to a <see cref="RoadProfile"/> when it represents a Bridge.
/// Controls deck clearance, parabolic arch rise, vaulted underside arches, and support piers dropping to terrain/bed.
/// </summary>
public sealed record BridgeSpec(
    int DeckClearanceCells = 2,
    int ArchRiseCells = 4,
    int PierSpacingCells = 16,
    int PierWidthCells = 2,
    byte PierMaterialId = 0,
    bool VaultedUnderside = true)
{
    public const int MinClearanceCells = 0;
    public const int MaxClearanceCells = 16;
    public const int MinArchCells = 0;
    public const int MaxArchCells = 8;
    public const int MinPierSpacingCells = 6;
    public const int MaxPierSpacingCells = 24;
    public const int MinPierWidthCells = 1;
    public const int MaxPierWidthCells = 4;

    public float DeckClearanceMetres => DeckClearanceCells * 0.5f;
    public float ArchRiseMetres => ArchRiseCells * 0.5f;
    public float PierSpacingMetres => PierSpacingCells * 0.5f;
    public float PierWidthMetres => PierWidthCells * 0.5f;

    public BridgeSpec Clamped() => new(
        Math.Clamp(DeckClearanceCells, MinClearanceCells, MaxClearanceCells),
        Math.Clamp(ArchRiseCells, MinArchCells, MaxArchCells),
        PierSpacingCells <= 0 ? 0 : Math.Clamp(PierSpacingCells, MinPierSpacingCells, MaxPierSpacingCells),
        Math.Clamp(PierWidthCells, MinPierWidthCells, MaxPierWidthCells),
        PierMaterialId,
        VaultedUnderside);

    public string Format()
    {
        var c = Clamped();
        return string.Join("|",
            "BRIDGE",
            c.DeckClearanceCells.ToString(CultureInfo.InvariantCulture),
            c.ArchRiseCells.ToString(CultureInfo.InvariantCulture),
            c.PierSpacingCells.ToString(CultureInfo.InvariantCulture),
            c.PierWidthCells.ToString(CultureInfo.InvariantCulture),
            c.PierMaterialId.ToString(CultureInfo.InvariantCulture),
            c.VaultedUnderside ? "1" : "0");
    }

    public static bool TryParse(string raw, out BridgeSpec? spec)
    {
        spec = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var p = raw.Split('|');
        if (p.Length < 7 || !p[0].Equals("BRIDGE", StringComparison.OrdinalIgnoreCase)) return false;
        if (!int.TryParse(p[1], CultureInfo.InvariantCulture, out var clr)) return false;
        if (!int.TryParse(p[2], CultureInfo.InvariantCulture, out var arch)) return false;
        if (!int.TryParse(p[3], CultureInfo.InvariantCulture, out var sp)) return false;
        if (!int.TryParse(p[4], CultureInfo.InvariantCulture, out var pw)) return false;
        if (!byte.TryParse(p[5], CultureInfo.InvariantCulture, out var pm)) return false;
        spec = new BridgeSpec(clr, arch, sp, pw, pm, p[6] == "1").Clamped();
        return true;
    }

    public static BridgeSpec FromConfig(PlannerClientConfig s) => new BridgeSpec(
        s.BridgeDeckClearanceCells,
        s.BridgeArchRiseCells,
        s.BridgePierSpacingCells,
        s.BridgePierWidthCells,
        (byte)Math.Clamp(s.BridgePierMaterialId, 0, 255),
        s.BridgeVaultedUnderside).Clamped();

    public void SaveToConfig(PlannerClientConfig s)
    {
        var c = Clamped();
        s.BridgeDeckClearanceCells = c.DeckClearanceCells;
        s.BridgeArchRiseCells = c.ArchRiseCells;
        s.BridgePierSpacingCells = c.PierSpacingCells;
        s.BridgePierWidthCells = c.PierWidthCells;
        s.BridgePierMaterialId = c.PierMaterialId;
        s.BridgeVaultedUnderside = c.VaultedUnderside;
    }
}

/// <summary>
/// Freeform road, canal, or bridge cross-section composed of 1..16 editable <see cref="CrossSectionBox"/> rectangles.
/// Shared by client cutaway editor, map preview, and server multi-material builder.
/// </summary>
public sealed class RoadProfile
{
    public const int MaxBoxes = 16;

    public byte FallbackMaterial { get; }
    public List<CrossSectionBox> Boxes { get; }
    public bool LevelElevation { get; }
    public bool SealEnds { get; }
    public BridgeSpec? Bridge { get; }

    public RoadProfile(byte fallbackMaterial, List<CrossSectionBox> boxes, bool levelElevation = false, bool sealEnds = true, BridgeSpec? bridge = null)
    {
        FallbackMaterial = fallbackMaterial;
        Boxes = boxes;
        LevelElevation = levelElevation;
        SealEnds = sealEnds;
        Bridge = bridge?.Clamped();
    }

    public bool IsBridge => Bridge is not null;

    public bool HasWater
    {
        get
        {
            for (var i = 0; i < Boxes.Count; i++)
                if (Boxes[i].Kind == RoadBoxKind.Water) return true;
            return false;
        }
    }

    public bool HasDetails
    {
        get
        {
            if (LevelElevation || HasWater || IsBridge) return true;
            if (Boxes.Count == 0) return false;
            if (Boxes.Count > 1) return true;
            var b = Boxes[0];
            return b.Kind != RoadBoxKind.Roadway || b.MinY != 0 || b.MaxY != 1 || !b.FillToGround || b.MinX != -b.MaxX;
        }
    }

    public float LeftOuterCells
    {
        get
        {
            var minX = 0f;
            foreach (var b in Boxes)
            {
                if (b.MinX < minX) minX = b.MinX;
                if (b.HasDistinctMirror && -b.MaxX < minX) minX = -b.MaxX;
            }
            return MathF.Max(1f, -minX);
        }
    }

    public float RightOuterCells
    {
        get
        {
            var maxX = 0f;
            foreach (var b in Boxes)
            {
                if (b.MaxX > maxX) maxX = b.MaxX;
                if (b.HasDistinctMirror && -b.MinX > maxX) maxX = -b.MinX;
            }
            return MathF.Max(1f, maxX);
        }
    }

    public float MaxOuterCells => MathF.Max(LeftOuterCells, RightOuterCells);

    public float TotalWidthMetres
    {
        get
        {
            if (Boxes.Count == 0) return 0f;
            var lo = int.MaxValue;
            var hi = int.MinValue;
            foreach (var b in Boxes)
            {
                if (b.MinX < lo) lo = b.MinX;
                if (b.MaxX > hi) hi = b.MaxX;
                if (b.HasDistinctMirror)
                {
                    if (-b.MaxX < lo) lo = -b.MaxX;
                    if (-b.MinX > hi) hi = -b.MinX;
                }
            }
            return lo < hi ? (hi - lo) * 0.5f : 0f;
        }
    }

    public byte EffectiveMaterial(CrossSectionBox box) => box.MaterialId != 0 ? box.MaterialId : FallbackMaterial;

    /// <summary>Effective voxel material for bridge support piers and underside vault arches.</summary>
    public byte EffectivePierMaterial()
    {
        if (Bridge is { PierMaterialId: not 0 } b) return b.PierMaterialId;
        for (var i = 0; i < Boxes.Count; i++)
            if (Boxes[i].Kind is RoadBoxKind.Foundation or RoadBoxKind.Wall && Boxes[i].MaterialId != 0)
                return Boxes[i].MaterialId;
        for (var i = 0; i < Boxes.Count; i++)
            if (!Boxes[i].IsFluidOrAir && Boxes[i].MaterialId != 0)
                return Boxes[i].MaterialId;
        return FallbackMaterial;
    }

    /// <summary>Half-width of the primary channel (Water for canals, Roadway for roads &amp; bridges) in 0.5 m cells.</summary>
    public int ChannelHalfCells()
    {
        var targetKind = HasWater ? RoadBoxKind.Water : RoadBoxKind.Roadway;
        var maxHalf = 0;
        for (var i = 0; i < Boxes.Count; i++)
        {
            var b = Boxes[i];
            if (b.Kind != targetKind) continue;
            var h = Math.Max(Math.Abs(b.MinX), Math.Abs(b.MaxX));
            if (h > maxHalf) maxHalf = h;
        }
        return maxHalf > 0 ? maxHalf : Math.Max(1, (int)MathF.Round(MaxOuterCells));
    }

    public float ChannelWidthMetres => ChannelHalfCells(); // 2 * halfCells * 0.5 m == halfCells metres

    /// <summary>
    /// Symmetrically widens or narrows the main channel (Roadway for roads/bridges, Water for canals) by
    /// <paramref name="deltaHalfCells"/> cells per side (1 cell/side = 1.0 m total width change), shifting all outer
    /// curbs, sidewalks, quay walls, coping, and parapets outward/inward cleanly while keeping the style &amp; materials intact.
    /// </summary>
    public bool AdjustChannelWidthCells(int deltaHalfCells)
    {
        if (deltaHalfCells == 0 || Boxes.Count == 0) return false;
        var oldHalf = ChannelHalfCells();
        var newHalf = Math.Clamp(oldHalf + deltaHalfCells, 1, 14);
        var delta = newHalf - oldHalf;
        if (delta == 0) return false;

        // Ensure widening won't clip outer boxes past MaxCoordX.
        if (delta > 0 && MaxOuterCells + delta > CrossSectionBox.MaxCoordX)
            return false;

        for (var i = 0; i < Boxes.Count; i++)
        {
            var b = Boxes[i];
            if (b.MinX < 0 && b.MaxX > 0)
            {
                // Keep narrow center medians / dividers fixed in width while expanding roadways, water, decks, and foundations.
                if (b.Kind == RoadBoxKind.Median && (b.MaxX - b.MinX) <= 4)
                    continue;
                var nextMin = Math.Min(-1, b.MinX - delta);
                var nextMax = Math.Max(1, b.MaxX + delta);
                Boxes[i] = (b with { MinX = nextMin, MaxX = nextMax }).Clamped();
            }
            else if (b.MinX >= 0)
            {
                var nextMin = Math.Max(0, b.MinX + delta);
                var w = Math.Max(1, b.MaxX - b.MinX);
                Boxes[i] = (b with { MinX = nextMin, MaxX = nextMin + w }).Clamped();
            }
            else if (b.MaxX <= 0)
            {
                var nextMax = Math.Min(0, b.MaxX - delta);
                var w = Math.Max(1, b.MaxX - b.MinX);
                Boxes[i] = (b with { MinX = nextMax - w, MaxX = nextMax }).Clamped();
            }
        }
        return true;
    }

    /// <summary>Half-width of the roadway (or deck) in 0.5 m cells, used for auto-matching bridge width to roads.</summary>
    public int RoadwayHalfCells() => ChannelHalfCells();

    /// <summary>
    /// Returns a cloned bridge profile whose deck/roadway half-width is adjusted to match <paramref name="targetRoadHalfCells"/>
    /// while preserving parapet, railing, sidewalk, and underside trim thicknesses.
    /// </summary>
    public RoadProfile WithAutoWidth(int targetRoadHalfCells)
    {
        var clampedTarget = Math.Clamp(targetRoadHalfCells, 1, 14);
        var origHalf = RoadwayHalfCells();
        var delta = clampedTarget - origHalf;
        if (delta == 0) return Clone();

        var adjusted = new List<CrossSectionBox>(Boxes.Count);
        for (var i = 0; i < Boxes.Count; i++)
        {
            var b = Boxes[i];
            if (b.Kind == RoadBoxKind.Median && b.MaxX - b.MinX <= 4 && b.MaxX < clampedTarget)
            {
                adjusted.Add(b with { });
            }
            else if (b.MinX < 0 && b.MaxX > 0)
            {
                // Symmetric deck / roadway / underside beam spanning across centerline.
                var nextMin = Math.Min(-1, b.MinX - delta);
                var nextMax = Math.Max(1, b.MaxX + delta);
                adjusted.Add((b with { MinX = nextMin, MaxX = nextMax }).Clamped());
            }
            else if (b.MinX >= 0)
            {
                // Right-side (usually mirrored) sidewalk, curb, parapet, or railing.
                var nextMin = Math.Max(0, b.MinX + delta);
                var width = Math.Max(1, b.MaxX - b.MinX);
                adjusted.Add((b with { MinX = nextMin, MaxX = nextMin + width }).Clamped());
            }
            else if (b.MaxX <= 0)
            {
                // Left-only asymmetric trim.
                var nextMax = Math.Min(0, b.MaxX - delta);
                var width = Math.Max(1, b.MaxX - b.MinX);
                adjusted.Add((b with { MinX = nextMax - width, MaxX = nextMax }).Clamped());
            }
            else
            {
                adjusted.Add(b with { });
            }
        }
        return new RoadProfile(FallbackMaterial, adjusted, LevelElevation, SealEnds, Bridge);
    }

    /// <summary>Primary roadway box index (or 0 if none explicitly marked Roadway).</summary>
    public int PrimaryRoadIndex()
    {
        for (var i = 0; i < Boxes.Count; i++)
            if (Boxes[i].Kind == RoadBoxKind.Roadway) return i;
        return Boxes.Count > 0 ? 0 : -1;
    }

    internal bool IsCanal => LevelElevation || HasWater;

    /// <summary>Its ends are closed with a straight wall across: they reach as far past the last point as the canal is wide beside it.</summary>
    internal bool HasFlatEnds => IsCanal && SealEnds;

    /// <summary>
    /// Whether a part is in the column this far from the centre line. The column on the line between two parts belongs to the
    /// inner one, so lanes get their full width. In canals it belongs to both, which keeps their walls two columns thick.
    /// </summary>
    public bool Covers(CrossSectionBox box, float signedLateralCells) => Covers(box, signedLateralCells, IsCanal);

    private static bool Covers(CrossSectionBox box, float signedLateralCells, bool canal) =>
        canal ? box.CoversLateral(signedLateralCells) : box.OwnsLateral(signedLateralCells);

    /// <summary>Whether a part gets built in a column. Where another road's lanes run through, only lanes and what's under them do.</summary>
    public bool Builds(CrossSectionBox box, RoadCell cell) =>
        Covers(box, cell.SignedLateralCells) &&
        (!cell.IntersectedByRoadway || box.Kind is RoadBoxKind.Roadway or RoadBoxKind.Water or RoadBoxKind.Carve or RoadBoxKind.Foundation);

    /// <summary>Whether a part gets built in a column, and where it begins there. Under an arch that is higher than at a post.</summary>
    internal bool Builds(CrossSectionBox box, RoadCell cell, out int minY)
    {
        minY = box.MinY;
        if (!Builds(box, cell)) return false;
        if (cell.OpenAbove && (box.Run != PartRun.Solid || IsOverhead(box))) return false;
        if (box.Run == PartRun.Solid || cell.Places is not { } places) return true;
        foreach (var place in places)
        {
            if (!ReferenceEquals(place.Box, box)) continue;
            if (box.BottomAt(place.Along, place.Length, place.Slant) is not { } bottom) return false;
            minY = bottom;
            break;
        }
        return true;
    }

    /// <summary>A roof over something to walk or drive on. What is below it counts, as for a street without a roof.</summary>
    public bool IsOverhead(CrossSectionBox box)
    {
        if (box.MinY < 4 || box.FillToGround || !box.CanHaveSpans) return false;
        bool IsOver(int minX, int maxX) => Math.Max(minX, box.MinX) < Math.Min(maxX, box.MaxX);
        foreach (var b in Boxes)
            if (b.Kind is RoadBoxKind.Roadway or RoadBoxKind.Sidewalk or RoadBoxKind.Water && b.MaxY <= box.MinY - 3 &&
                (IsOver(b.MinX, b.MaxX) || ((b.HasDistinctMirror || box.HasDistinctMirror) && IsOver(-b.MaxX, -b.MinX))))
                return true;
        return false;
    }

    /// <summary>Posts, arches and roofs. The road without them is what other roads meet.</summary>
    public bool StandsOnRoad(CrossSectionBox box) => box.Run != PartRun.Solid || IsOverhead(box);

    /// <summary>Classifies a column's signed lateral distance for map preview coloring and intersection priority.</summary>
    public bool TryClassifyPreview(float signedLateralCells, out RoadZone zone)
    {
        var found = false;
        var bestZone = RoadZone.Foundation;
        var bestTop = int.MinValue;
        var canal = IsCanal;
        var roofed = false;

        for (var i = 0; i < Boxes.Count; i++)
        {
            var b = Boxes[i];
            if (!Covers(b, signedLateralCells, canal)) continue;
            if (IsOverhead(b))
            {
                roofed = true;
                continue;
            }
            var z = b.ToPreviewZone();
            if (!found)
            {
                found = true;
                bestZone = z;
                bestTop = b.MaxY;
            }
            else if (z is RoadZone.Roadway or RoadZone.Water && bestZone is not (RoadZone.Roadway or RoadZone.Water) && b.MaxY >= bestTop - 2)
            {
                bestZone = z;
                bestTop = b.MaxY;
            }
            else if (b.MaxY > bestTop && bestZone is not (RoadZone.Roadway or RoadZone.Water))
            {
                bestZone = z;
                bestTop = b.MaxY;
            }
            else if (b.MaxY == bestTop && (int)z < (int)bestZone)
            {
                bestZone = z;
            }
        }

        zone = found ? bestZone : RoadZone.Wall;
        return found || roofed;
    }

    public string ShortSummary()
    {
        if (!HasDetails)
            return $"Plain · {TotalWidthMetres:0.#} m";
        var floating = true;
        foreach (var b in Boxes)
            if (b.FillToGround) { floating = false; break; }
        return floating
            ? $"Floating · {TotalWidthMetres:0.#} m · {Boxes.Count} box{(Boxes.Count == 1 ? "" : "es")}"
            : $"{TotalWidthMetres:0.#} m · {Boxes.Count} box{(Boxes.Count == 1 ? "" : "es")}";
    }

    public bool ContentEquals(RoadProfile other)
    {
        if (FallbackMaterial != other.FallbackMaterial ||
            LevelElevation != other.LevelElevation ||
            SealEnds != other.SealEnds ||
            Bridge != other.Bridge ||
            Boxes.Count != other.Boxes.Count)
            return false;
        for (var i = 0; i < Boxes.Count; i++)
            if (Boxes[i] != other.Boxes[i]) return false;
        return true;
    }

    public RoadProfile Clone() => new(FallbackMaterial, Boxes.Select(b => b with { }).ToList(), LevelElevation, SealEnds, Bridge is not null ? Bridge with { } : null);

    public static RoadProfile BridgeFromConfig(PlannerClientConfig s)
    {
        var fallback = (byte)Math.Clamp(s.SelectedMaterial, 0, 255);
        var boxes = new List<CrossSectionBox>();
        if (s.CurrentBridgeBoxes is { Count: > 0 })
        {
            foreach (var raw in s.CurrentBridgeBoxes)
                if (CrossSectionBox.TryParse(raw, out var b) && b is not null && boxes.Count < MaxBoxes)
                    boxes.Add(b);
        }

        if (boxes.Count == 0)
        {
            boxes.Add(new CrossSectionBox("Bridge Deck", RoadBoxKind.Roadway, -3, 3, 0, 1, fallback, Mirror: false, FillToGround: false, CarveAbove: true));
            boxes.Add(new CrossSectionBox("Deck Beam", RoadBoxKind.Foundation, -4, 4, -1, 0, fallback, Mirror: false, FillToGround: false, CarveAbove: false));
            boxes.Add(new CrossSectionBox("Walkway", RoadBoxKind.Sidewalk, 3, 4, 0, 1, fallback, Mirror: true, FillToGround: false, CarveAbove: true));
            boxes.Add(new CrossSectionBox("Parapet", RoadBoxKind.Wall, 4, 5, 0, 3, fallback, Mirror: true, FillToGround: false, CarveAbove: false));
        }

        return new RoadProfile(fallback, boxes, levelElevation: false, sealEnds: false, bridge: BridgeSpec.FromConfig(s));
    }

    public static RoadProfile FromConfig(PlannerClientConfig s)
    {
        var fallback = (byte)Math.Clamp(s.SelectedMaterial, 0, 255);
        var boxes = new List<CrossSectionBox>();
        if (s.CurrentBoxes is { Count: > 0 })
        {
            foreach (var raw in s.CurrentBoxes)
                if (CrossSectionBox.TryParse(raw, out var b) && b is not null && boxes.Count < MaxBoxes)
                    boxes.Add(b);
        }

        if (boxes.Count == 0)
        {
            var half = Math.Clamp(s.RoadWidthMetres, 1, 8);
            boxes.Add(new CrossSectionBox("Roadway", RoadBoxKind.Roadway, -half, half, 0, 1, fallback,
                Mirror: false, FillToGround: true, CarveAbove: true));
        }

        return new RoadProfile(fallback, boxes, levelElevation: false, sealEnds: true);
    }

    public static RoadProfile CanalFromConfig(PlannerClientConfig s)
    {
        var fallback = (byte)Math.Clamp(s.SelectedMaterial, 0, 255);
        var boxes = new List<CrossSectionBox>();
        if (s.CurrentCanalBoxes is { Count: > 0 })
        {
            foreach (var raw in s.CurrentCanalBoxes)
                if (CrossSectionBox.TryParse(raw, out var b) && b is not null && boxes.Count < MaxBoxes)
                    boxes.Add(b);
        }

        if (boxes.Count == 0)
        {
            // Default Venetian Quay canal profile (resolved materials update cleanly when a preset is clicked).
            boxes.Add(new CrossSectionBox("Canal Bed", RoadBoxKind.Foundation, -5, 5, -5, -4, fallback, Mirror: false, FillToGround: true, CarveAbove: false));
            boxes.Add(new CrossSectionBox("Water", RoadBoxKind.Water, -4, 4, -4, 0, 0, Mirror: false, FillToGround: false, CarveAbove: true));
            boxes.Add(new CrossSectionBox("Quay Wall", RoadBoxKind.Wall, 4, 5, -5, 1, fallback, Mirror: true, FillToGround: true, CarveAbove: false));
            boxes.Add(new CrossSectionBox("Coping", RoadBoxKind.Curb, 4, 5, 1, 2, fallback, Mirror: true, FillToGround: false, CarveAbove: true));
            boxes.Add(new CrossSectionBox("Walkway", RoadBoxKind.Sidewalk, 5, 9, 0, 1, fallback, Mirror: true, FillToGround: true, CarveAbove: true));
        }

        return new RoadProfile(fallback, boxes, levelElevation: true, sealEnds: s.SealCanalEnds);
    }

    public void SaveToConfig(PlannerClientConfig s)
    {
        if (IsBridge)
        {
            s.CurrentBridgeBoxes.Clear();
            for (var i = 0; i < Math.Min(Boxes.Count, MaxBoxes); i++)
                s.CurrentBridgeBoxes.Add(Boxes[i].Clamped().Format());
            Bridge!.SaveToConfig(s);
            return;
        }

        if (LevelElevation)
        {
            s.CurrentCanalBoxes.Clear();
            for (var i = 0; i < Math.Min(Boxes.Count, MaxBoxes); i++)
                s.CurrentCanalBoxes.Add(Boxes[i].Clamped().Format());
            s.SealCanalEnds = SealEnds;
            return;
        }

        s.CurrentBoxes.Clear();
        for (var i = 0; i < Math.Min(Boxes.Count, MaxBoxes); i++)
            s.CurrentBoxes.Add(Boxes[i].Clamped().Format());

        var primaryIdx = PrimaryRoadIndex();
        if (primaryIdx >= 0)
        {
            var primary = Boxes[primaryIdx];
            s.RoadWidthMetres = Math.Clamp((int)MathF.Round(primary.WidthMetres), 1, 8);
            if (primary.MaterialId != 0)
                s.SelectedMaterial = primary.MaterialId;
        }
    }
}

/// <summary>Named road, canal, or bridge cross-section preset (built-in or player-saved custom preset).</summary>
internal sealed partial record RoadPreset(string Name, List<CrossSectionBox> Boxes, bool BuiltIn, BridgeSpec? Bridge = null)
{
    // Left and right edge of each part in the built-in styles before they were widened, and the first settings that have the
    // new size. The names are the styles' new ones.
    private static readonly (int Until, string Name, int[] Edges)[] NarrowSizes =
    [
        (1, "Plain Road", [-3, 3]),
        (1, "Street", [-7, 7, -3, 3, 3, 4, 4, 7]),
        (4, "Street", [-9, 9, -4, 4, 4, 5, 5, 9]),
        (1, "City Avenue", [-9, 9, -4, 4, 4, 5, 5, 9]),
        (4, "City Avenue", [-11, 11, -6, 6, 6, 7, 7, 11]),
        (1, "Grand Boulevard", [-11, 11, -6, 6, -1, 1, 6, 7, 7, 11]),
        (1, "Elevated Bridge", [-4, 4, 4, 5]),
        (1, "Footbridge", [-2, 2, 2, 3]),
        (1, "Venetian Canal Bridge", [-3, 3, -3, 3, 3, 4]),
        (1, "Arch Bridge", [-3, 3, -4, 4, 3, 4, 4, 5]),
        (1, "Grand Viaduct", [-4, 4, -5, 5, 4, 5, 5, 6]),
        (3, "Footbridge", [-2, 2, 2, 4]),
        (3, "Venetian Canal Bridge", [-3, 3, -4, 4, 3, 5]),
        (3, "Arch Bridge", [-3, 3, -5, 5, 3, 4, 4, 6]),
        (3, "Grand Viaduct", [-4, 4, -6, 6, 4, 5, 5, 7]),
    ];

    /// <summary>
    /// Gives a style kept from an earlier version the new size of the built-in one it came from, with its own materials.
    /// Styles whose size was changed are left alone.
    /// </summary>
    /// <param name="sizes">Which sizes the settings had.</param>
    public static bool WidenKeptStyle(RoadProfile kept, int sizes)
    {
        foreach (var (until, name, edges) in NarrowSizes)
        {
            if (sizes >= until || edges.Length != kept.Boxes.Count * 2) continue;
            var specs = kept.IsBridge ? BridgeBuiltInSpecs : BuiltInSpecs;
            var at = Array.FindIndex(specs, s => s.Name == name);
            if (at < 0) continue;
            var wide = specs[at].Build(_ => 0);
            var same = wide.Count == kept.Boxes.Count;
            for (var i = 0; same && i < wide.Count; i++)
            {
                var b = kept.Boxes[i];
                same = b.Kind == wide[i].Kind && b.MinX == edges[i * 2] && b.MaxX == edges[i * 2 + 1] &&
                       b.MinY == wide[i].MinY && b.MaxY == wide[i].MaxY && b.Mirror == wide[i].Mirror;
            }
            if (!same) continue;
            for (var i = 0; i < wide.Count; i++)
                kept.Boxes[i] = kept.Boxes[i] with { MinX = wide[i].MinX, MaxX = wide[i].MaxX };
            return true;
        }
        return false;
    }

    /// <summary>The parts of a style that comes with the mod, in blocks that the player may use.</summary>
    public static List<CrossSectionBox> ResolveBuiltIn(
        RoadStyle spec,
        StyleVariant variant,
        IReadOnlyList<RoadMaterial>? catalog,
        Func<byte, bool> isAllowed,
        byte fallbackMaterial)
    {
        var boxes = spec.Build(use => StyleBlocks.Pick(variant, use, catalog, isAllowed, fallbackMaterial));

        // With few materials unlocked, curb and sidewalk can end up the same. Then the sidewalk takes another stone.
        var curb = boxes.Find(b => b.Kind == RoadBoxKind.Curb);
        for (var i = 0; curb is not null && catalog is not null && i < boxes.Count; i++)
        {
            if (boxes[i].Kind != RoadBoxKind.Sidewalk || boxes[i].MaterialId != curb.MaterialId) continue;
            foreach (var wanted in OtherWalks)
            {
                if (StyleBlocks.Find(wanted, catalog, isAllowed) is not { } other || other == curb.MaterialId) continue;
                boxes[i] = boxes[i] with { MaterialId = other };
                break;
            }
        }
        return boxes;
    }

    private static readonly string[] OtherWalks =
    [
        "Weathered Stone Block", "Rough Stone Block", "Refined Stone Block", "Roughly Cut Stone Block",
        "Rough Flintstone Block", "Rough Sandstone Block", "Limestone Block", "Granite Block", "Fired Bricks", "Castle Wall", "Citywall",
        "Stone Block", "Refined Wood Block", "Rough Wood Block",
    ];

    public string Format()
    {
        var safeName = Names.Clean(Name);
        var serializedBoxes = string.Join(";", Boxes.Take(RoadProfile.MaxBoxes).Select(b => b.Clamped().Format()));
        return Bridge is not null
            ? $"{safeName}::{serializedBoxes}::{Bridge.Format()}"
            : $"{safeName}::{serializedBoxes}";
    }

    public static bool TryParse(string raw, out RoadPreset? preset)
    {
        preset = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var sep = raw.IndexOf("::", StringComparison.Ordinal);
        if (sep <= 0) return false;
        var name = raw[..sep].Trim();
        if (name.Length == 0) return false;

        var rest = raw[(sep + 2)..];
        BridgeSpec? bridge = null;
        var bridgeSep = rest.IndexOf("::", StringComparison.Ordinal);
        if (bridgeSep > 0)
        {
            var bridgeRaw = rest[(bridgeSep + 2)..];
            if (BridgeSpec.TryParse(bridgeRaw, out var parsedBridge))
                bridge = parsedBridge;
            rest = rest[..bridgeSep];
        }

        var boxTokens = rest.Split(';', StringSplitOptions.RemoveEmptyEntries);
        var boxes = new List<CrossSectionBox>(boxTokens.Length);
        foreach (var tok in boxTokens)
        {
            if (CrossSectionBox.TryParse(tok, out var b) && b is not null && boxes.Count < RoadProfile.MaxBoxes)
                boxes.Add(b);
        }
        if (boxes.Count == 0) return false;

        preset = new RoadPreset(name, boxes, BuiltIn: false, Bridge: bridge);
        return true;
    }
}
