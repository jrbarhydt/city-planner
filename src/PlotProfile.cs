using System.Globalization;
using Kiln;

namespace CityPlanner;

/// <summary>An opening in a plot's wall: which side it is on, and how far along it (0 to 1).</summary>
public readonly record struct PlotGate(int Edge, float At);

public enum GateSteps : byte { None = 0, Stairs = 1, Ramp = 2 }

/// <summary>One planned building plot on the map (axis-aligned rectangle or freeform polygon).</summary>
public sealed class PlotShape
{
    public bool IsRectangle { get; set; }
    public List<RoadPoint> Points { get; }
    public List<PlotGate> Gates { get; }

    public const int MaxGates = 8;

    /// <param name="gates">Left out: one gate in the middle of the first side.</param>
    public PlotShape(bool isRectangle, List<RoadPoint>? points = null, List<PlotGate>? gates = null)
    {
        IsRectangle = isRectangle;
        Points = points ?? [];
        Gates = gates ?? [new PlotGate(0, 0.5f)];
    }

    public static PlotShape FromRectangle(RoadPoint a, RoadPoint b)
    {
        var x0 = Math.Min(a.CellX, b.CellX);
        var x1 = Math.Max(a.CellX, b.CellX);
        var z0 = Math.Min(a.CellZ, b.CellZ);
        var z1 = Math.Max(a.CellZ, b.CellZ);
        return new PlotShape(true,
        [
            new(x0, z0),
            new(x1, z0),
            new(x1, z1),
            new(x0, z1),
        ]);
    }

    public PlotShape Clone() => new(IsRectangle, [.. Points], [.. Gates]);

    public string FormatGates() => string.Join(",", Gates.Take(MaxGates).Select(g =>
        g.Edge.ToString(CultureInfo.InvariantCulture) + ":" + g.At.ToString("0.####", CultureInfo.InvariantCulture)));

    /// <summary>Also reads the single side number that was kept before a plot could have more gates.</summary>
    public static List<PlotGate>? ParseGates(string raw)
    {
        var gates = new List<PlotGate>();
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split(':');
            var at = 0.5f;
            if (!int.TryParse(pair[0], CultureInfo.InvariantCulture, out var edge)) return null;
            if (pair.Length > 1 && !float.TryParse(pair[1], CultureInfo.InvariantCulture, out at)) return null;
            if (gates.Count < MaxGates) gates.Add(new PlotGate(edge, float.IsFinite(at) ? Math.Clamp(at, 0f, 1f) : 0.5f));
        }
        return gates;
    }
}

/// <summary>One planned building plot paired with its own profile snapshot so mixed plot styles can coexist in one blueprint.</summary>
public sealed class PlannedPlot(PlotProfile profile, PlotShape shape, string styleName = "", long replacingEntryId = 0)
{
    public PlotProfile Profile { get; set; } = profile;
    public PlotShape Shape { get; } = shape;
    public string StyleName { get; set; } = styleName;
    /// <summary>When non-zero, building this plot updates/replaces an existing built Network entry cleanly.</summary>
    public long ReplacingEntryId { get; set; } = replacingEntryId;

    public PlannedPlot Clone() => new(Profile.Clone(), Shape.Clone(), StyleName, ReplacingEntryId);
}

/// <summary>
/// Full specification of a building plot: interior leveled pad, optional retaining foundation underneath,
/// terrace elevation offset, perimeter cross-section boxes (walls, hedges, curbs, walkways, moats), and entrance gate width.
/// </summary>
public sealed class PlotProfile
{
    public const int MaxPerimeterBoxes = 12;
    public const int MinOffsetCells = -12;
    public const int MaxOffsetCells = 16;
    public const int MaxGateCells = 12;
    public const int NoPond = -1; // instead of the width of a shore
    public const int MinShoreCells = 0; // straight down at the edge
    public const int MaxShoreCells = 16;
    public const int MinPondCells = 2; // how deep its water is
    public const int MinWaterCells = -1; // up to the brim
    public const int MaxWaterCells = 8;
    public const int MostUneven = 10;
    public const int UsualUneven = 5;

    public byte FallbackMaterial { get; }
    public byte PadMaterial { get; set; }
    public byte PadFoundationMaterial { get; set; }
    public int PadThicknessCells { get; set; }
    public bool FillPadToGround { get; set; }
    public bool CarvePadAbove { get; set; }
    public int ElevationOffsetCells { get; set; }
    public int GateWidthCells { get; set; }
    /// <summary>What leads from a gate to the ground when the pad is higher or lower.</summary>
    public GateSteps Steps { get; set; }
    /// <summary>0: taken from the pad or its foundation.</summary>
    public byte StepMaterial { get; set; }
    /// <summary>Posts on the corners and beside the gates.</summary>
    public bool Posts { get; set; }
    /// <summary>The stairs or ramp take room inside the plot instead of outside it, and the gate is level with the ground.</summary>
    public bool StepsInside { get; set; }
    /// <summary>From 0 it's a pond: how far its shore slopes from the edge to the bed. The pad is its bed, as deep under
    /// the water as the plot is lowered, and the foundation its shore. Else <see cref="NoPond"/>.</summary>
    public int ShoreCells { get; set; }
    /// <summary>How far a pond's water is lowered. At 0 it lies half a metre below the lowest place of the shore.</summary>
    public int WaterDownCells { get; private set; }
    /// <summary>How uneven a pond's edge and shore are, from 0 to <see cref="MostUneven"/>.</summary>
    public int Uneven { get; set; }
    /// <summary>A pond's edge runs straight from corner to corner, as it was drawn. Around a moat the corners are square.</summary>
    public bool Straight { get; set; }
    public List<CrossSectionBox> PerimeterBoxes { get; }

    public PlotProfile(
        byte fallbackMaterial,
        byte padMaterial,
        byte padFoundationMaterial,
        int padThicknessCells,
        bool fillPadToGround,
        bool carvePadAbove,
        int elevationOffsetCells,
        int gateWidthCells,
        List<CrossSectionBox> perimeterBoxes,
        GateSteps steps = GateSteps.Stairs,
        byte stepMaterial = 0,
        bool posts = false,
        bool stepsInside = false,
        int shoreCells = NoPond,
        int waterDownCells = 0,
        int uneven = UsualUneven,
        bool straight = false)
    {
        FallbackMaterial = fallbackMaterial;
        PadMaterial = padMaterial;
        PadFoundationMaterial = padFoundationMaterial;
        PadThicknessCells = Math.Clamp(padThicknessCells, 1, 4);
        FillPadToGround = fillPadToGround;
        CarvePadAbove = carvePadAbove;
        ElevationOffsetCells = Math.Clamp(elevationOffsetCells, MinOffsetCells, MaxOffsetCells);
        GateWidthCells = Math.Clamp(gateWidthCells, 0, MaxGateCells);
        PerimeterBoxes = perimeterBoxes;
        Steps = steps;
        StepMaterial = stepMaterial;
        Posts = posts;
        StepsInside = stepsInside;
        ShoreCells = shoreCells < 0 ? NoPond : Math.Clamp(shoreCells, MinShoreCells, MaxShoreCells);
        WaterDownCells = IsPond ? Math.Clamp(waterDownCells, MinWaterCells, MaxWaterCells) : 0;
        Uneven = IsPond ? Math.Clamp(uneven, 0, MostUneven) : 0;
        Straight = straight;
    }

    public bool IsPond => ShoreCells >= 0;
    /// <summary>How uneven a pond gets built: a straight edge has no bays.</summary>
    public int EdgeUneven => Straight ? 0 : Uneven;
    /// <summary>A pool, straight or with upright walls, has one level all the way around, as a plot does. Else a pond's edge follows the ground.</summary>
    public bool IsLevelPool => IsPond && (Straight || ShoreCells == 0);
    /// <summary>What lies around the plot has square corners, instead of ones that are as far from the plot everywhere.</summary>
    public bool SquareOutside => Straight && HasWater;
    public int PondDepthCells => Math.Clamp(-ElevationOffsetCells, MinPondCells, -MinOffsetCells);
    public string WaterLevelText => $"{-(WaterDownCells + 1) * 0.5f:0.#} m";
    /// <summary>Raises or lowers a pond's water. Its bed stays where it is, unless the water would get too shallow or too deep.</summary>
    public void SetWater(int downCells)
    {
        var bed = WaterDownCells + PondDepthCells;
        WaterDownCells = Math.Clamp(downCells, MinWaterCells, MaxWaterCells);
        ElevationOffsetCells = ClampOffset(WaterDownCells - bed);
    }
    /// <summary>How far down or up the pad can go.</summary>
    public int ClampOffset(int cells) => Math.Clamp(cells, MinOffsetCells, IsPond ? -MinPondCells : MaxOffsetCells);

    public byte EffectivePadMaterial => PadMaterial != 0 ? PadMaterial : FallbackMaterial;
    public byte EffectiveFoundationMaterial => PadFoundationMaterial != 0 ? PadFoundationMaterial : EffectivePadMaterial;
    public byte EffectivePerimeterMaterial(CrossSectionBox box) => box.MaterialId != 0 ? box.MaterialId : EffectiveFoundationMaterial;

    /// <summary>Stairs are made of blocks and ramps of ground, which can slope, where the plot has them.</summary>
    public byte EffectiveStepMaterial
    {
        get
        {
            if (StepMaterial != 0) return StepMaterial;
            var ground = Steps == GateSteps.Ramp;
            foreach (var m in (ReadOnlySpan<byte>)[EffectivePadMaterial, EffectiveFoundationMaterial])
                if (m != 0 && m < 128 == ground) return m;
            if (!ground)
                foreach (var b in PerimeterBoxes)
                    if (!b.IsFluidOrAir && EffectivePerimeterMaterial(b) >= 128) return EffectivePerimeterMaterial(b);
            return EffectivePadMaterial;
        }
    }

    /// <summary>Outside a lowered plot, stairs would have to come up through the moat.</summary>
    public bool StepsGoInside => StepsInside || (HasWater && !IsPond && ElevationOffsetCells < 0);

    /// <summary>Cells from one step to the next.</summary>
    public int StepRun => Steps == GateSteps.Ramp ? 3 : 2;

    /// <summary>The walls and bed of a moat: its own material, or a block that the plot already has.</summary>
    public byte LiningMaterial(CrossSectionBox moat)
    {
        if (moat.MaterialId != 0) return moat.MaterialId;
        if (EffectiveFoundationMaterial >= 128) return EffectiveFoundationMaterial;
        foreach (var b in PerimeterBoxes)
            if (!b.IsFluidOrAir && EffectivePerimeterMaterial(b) >= 128) return EffectivePerimeterMaterial(b);
        return EffectiveFoundationMaterial;
    }

    /// <summary>The highest part around the plot, whose height and material the posts follow.</summary>
    public CrossSectionBox? HighestPart
    {
        get
        {
            CrossSectionBox? top = null;
            foreach (var b in PerimeterBoxes)
                if (!b.IsFluidOrAir && (top is null || b.MaxY > top.MaxY)) top = b;
            return top;
        }
    }

    public bool HasWater
    {
        get
        {
            if (IsPond) return true;
            for (var i = 0; i < PerimeterBoxes.Count; i++)
                if (PerimeterBoxes[i].Kind == RoadBoxKind.Water) return true;
            return false;
        }
    }

    public float MaxOuterCells
    {
        get
        {
            var max = 1f;
            foreach (var b in PerimeterBoxes)
                max = MathF.Max(max, b.Kind == RoadBoxKind.Water ? b.MaxX + 1 : b.MaxX);
            return max;
        }
    }

    public float MinInnerCells
    {
        get
        {
            var min = 0f;
            foreach (var b in PerimeterBoxes)
                min = MathF.Min(min, b.Kind == RoadBoxKind.Water && b.MinX <= 0 ? b.MinX - 1 : b.MinX);
            return min;
        }
    }

    public float ElevationOffsetMetres => ElevationOffsetCells * 0.5f;
    public float GateWidthMetres => GateWidthCells * 0.5f;

    public bool TryClassifyPerimeterPreview(float signedEdgeDistCells, bool inGate, out RoadZone zone)
    {
        var found = false;
        var bestZone = RoadZone.Foundation;
        var bestTop = int.MinValue;

        for (var i = 0; i < PerimeterBoxes.Count; i++)
        {
            var b = PerimeterBoxes[i];
            if (b.IsLining(signedEdgeDistCells))
            {
                if (!found) bestZone = RoadZone.Foundation;
                found = true;
                continue;
            }
            if (!b.OwnsLateral(signedEdgeDistCells)) continue;
            if (inGate && !b.IsFluidOrAir && b.MaxY > 1) continue;

            var z = b.ToPreviewZone();
            if (!found || b.MaxY > bestTop || (b.MaxY == bestTop && (int)z < (int)bestZone))
            {
                found = true;
                bestZone = z;
                bestTop = b.MaxY;
            }
        }

        if (inGate)
        {
            zone = RoadZone.PlotGate;
            return true;
        }

        zone = bestZone;
        return found;
    }

    public bool ContentEquals(PlotProfile other) =>
        FallbackMaterial == other.FallbackMaterial && FormatData() == other.FormatData();

    public PlotProfile Clone() => new(
        FallbackMaterial,
        PadMaterial,
        PadFoundationMaterial,
        PadThicknessCells,
        FillPadToGround,
        CarvePadAbove,
        ElevationOffsetCells,
        GateWidthCells,
        PerimeterBoxes.Select(b => b with { }).ToList(),
        Steps, StepMaterial, Posts, StepsInside, ShoreCells, WaterDownCells, Uneven, Straight);

    public string FormatData()
    {
        var header = string.Join(",",
            PadMaterial.ToString(CultureInfo.InvariantCulture),
            PadFoundationMaterial.ToString(CultureInfo.InvariantCulture),
            PadThicknessCells.ToString(CultureInfo.InvariantCulture),
            FillPadToGround ? "1" : "0",
            CarvePadAbove ? "1" : "0",
            ElevationOffsetCells.ToString(CultureInfo.InvariantCulture),
            GateWidthCells.ToString(CultureInfo.InvariantCulture),
            ((int)Steps).ToString(CultureInfo.InvariantCulture),
            StepMaterial.ToString(CultureInfo.InvariantCulture),
            Posts ? "1" : "0",
            StepsInside ? "1" : "0",
            ShoreCells.ToString(CultureInfo.InvariantCulture),
            WaterDownCells.ToString(CultureInfo.InvariantCulture),
            Uneven.ToString(CultureInfo.InvariantCulture),
            Straight ? "1" : "0");
        var boxes = string.Join(";", PerimeterBoxes.Take(MaxPerimeterBoxes).Select(b => b.Clamped().Format()));
        return $"{header}##{boxes}";
    }

    public static bool TryParseData(string raw, byte fallbackMaterial, out PlotProfile? profile)
    {
        profile = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var sep = raw.IndexOf("##", StringComparison.Ordinal);
        if (sep <= 0) return false;

        var h = raw[..sep].Split(',');
        if (h.Length < 7) return false;
        if (!byte.TryParse(h[0], CultureInfo.InvariantCulture, out var padMat)) return false;
        if (!byte.TryParse(h[1], CultureInfo.InvariantCulture, out var foundMat)) return false;
        if (!int.TryParse(h[2], CultureInfo.InvariantCulture, out var padThick)) return false;
        var fillGround = h[3] == "1";
        var carveAbove = h[4] == "1";
        if (!int.TryParse(h[5], CultureInfo.InvariantCulture, out var elevOff)) return false;
        if (!int.TryParse(h[6], CultureInfo.InvariantCulture, out var gateW)) return false;

        // Plots from before there were steps have none.
        var steps = GateSteps.None;
        byte stepMat = 0;
        if (h.Length >= 10)
        {
            if (byte.TryParse(h[7], CultureInfo.InvariantCulture, out var kind) && kind <= (byte)GateSteps.Ramp) steps = (GateSteps)kind;
            byte.TryParse(h[8], CultureInfo.InvariantCulture, out stepMat);
        }

        var boxes = new List<CrossSectionBox>();
        var boxPart = raw[(sep + 2)..];
        if (!string.IsNullOrWhiteSpace(boxPart))
        {
            foreach (var tok in boxPart.Split(';', StringSplitOptions.RemoveEmptyEntries))
                if (CrossSectionBox.TryParse(tok, out var b) && b is not null && boxes.Count < MaxPerimeterBoxes)
                    boxes.Add(b with { Mirror = false });
        }

        // Before a shore could be 0 wide, 0 stood for no pond.
        var shore = h.Length >= 12 && int.TryParse(h[11], CultureInfo.InvariantCulture, out var wide) && (wide > 0 || h.Length >= 15) ? wide : NoPond;
        profile = new PlotProfile(fallbackMaterial, padMat, foundMat, padThick, fillGround, carveAbove, elevOff, gateW, boxes, steps, stepMat, h.Length >= 10 && h[9] == "1",
            h.Length >= 11 && h[10] == "1", shore,
            h.Length >= 13 && int.TryParse(h[12], CultureInfo.InvariantCulture, out var down) ? down : 0,
            h.Length >= 14 && int.TryParse(h[13], CultureInfo.InvariantCulture, out var uneven) ? uneven : UsualUneven,
            h.Length >= 15 && h[14] == "1");
        return true;
    }

    public static PlotProfile FromConfig(PlannerClientConfig s)
    {
        var fallback = (byte)Math.Clamp(s.SelectedMaterial, 0, 255);
        if (TryParseData(s.CurrentPlotProfile, fallback, out var parsed) && parsed is not null)
            return parsed;

        return new PlotProfile(
            fallback,
            padMaterial: fallback,
            padFoundationMaterial: fallback,
            padThicknessCells: 1,
            fillPadToGround: true,
            carvePadAbove: true,
            elevationOffsetCells: 0,
            gateWidthCells: 4,
            perimeterBoxes:
            [
                new("Base Wall", RoadBoxKind.Foundation, 0, 1, -2, 1, fallback, Mirror: false, FillToGround: true, CarveAbove: false),
                new("Perimeter Wall", RoadBoxKind.Wall, 0, 1, 1, 5, fallback, Mirror: false, FillToGround: false, CarveAbove: true),
                new("Coping", RoadBoxKind.Curb, 0, 1, 5, 6, fallback, Mirror: false, FillToGround: false, CarveAbove: false),
            ]);
    }

    public void SaveToConfig(PlannerClientConfig s)
    {
        s.CurrentPlotProfile = FormatData();
    }
}

/// <summary>Named building plot preset (built-in curated material presets or player-saved custom plot presets).</summary>
internal sealed partial record PlotPreset(string Name, PlotProfile Profile, bool BuiltIn)
{
    /// <summary>A plot that comes with the mod, in blocks that the player may use.</summary>
    public static PlotProfile ResolveBuiltIn(
        PlotStyle spec,
        StyleVariant variant,
        IReadOnlyList<RoadMaterial>? catalog,
        Func<byte, bool> isAllowed,
        byte fallbackMaterial) =>
        spec.Build(use => StyleBlocks.Pick(variant, use, catalog, isAllowed, fallbackMaterial));

    public string Format()
    {
        var safeName = Names.Clean(Name);
        return $"{safeName}::{Profile.FormatData()}";
    }

    public static bool TryParse(string raw, byte fallbackMaterial, out PlotPreset? preset)
    {
        preset = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var sep = raw.IndexOf("::", StringComparison.Ordinal);
        if (sep <= 0) return false;
        var name = raw[..sep].Trim();
        if (name.Length == 0) return false;
        if (!PlotProfile.TryParseData(raw[(sep + 2)..], fallbackMaterial, out var prof) || prof is null)
            return false;

        preset = new PlotPreset(name, prof, BuiltIn: false);
        return true;
    }
}
