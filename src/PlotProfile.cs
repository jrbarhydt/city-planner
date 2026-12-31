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
public sealed class PlannedPlot(PlotProfile profile, PlotShape shape, string styleName = "", long replacingEntryId = 0, int? level = null)
{
    public PlotProfile Profile { get; set; } = profile;
    public PlotShape Shape { get; } = shape;
    /// <summary>The style of its edge. What lies inside is in the profile.</summary>
    public string StyleName { get; set; } = profile.TakeInteriorFrom(styleName);

    /// <summary>The name that a player gave it, or nothing.</summary>
    public string Name { get; set; } = "";

    /// <summary>What it is called in lists: a pond by itself, a plot by its style and by what is special inside it.</summary>
    public string Label => Profile.IsPond ? Profile.Interior : Profile.Pond is null && Profile.Layout is null ? StyleName : $"{StyleName}, with {Profile.Interior.Replace($", {StyleVariant.SameName}", "")}";

    /// <summary>When non-zero, building this plot updates/replaces an existing built Network entry cleanly.</summary>
    public long ReplacingEntryId { get; set; } = replacingEntryId;

    /// <summary>The elevation it is built at, as if the ground were flat there: the cell over that ground. Its height counts from
    /// there. Null: it follows the ground.</summary>
    public int? Level { get; set; } = level;

    public PlannedPlot Clone() => new(Profile.Clone(), Shape.Clone(), StyleName, ReplacingEntryId, Level) { Name = Name };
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
    public const int MaxFoundationCells = 12;
    public const int NoPond = -1; // instead of the width of a shore
    public const int MinShoreCells = 0; // straight down at the edge
    public const int MaxShoreCells = 16;
    public const int MinPondCells = 1; // how deep its water is
    public const int MinWaterCells = -1; // up to the brim
    public const int MaxWaterCells = 8;
    public const int MostUneven = 10;
    public const int UsualUneven = 5;
    public const int NoRoom = -1; // a pond that fills its plot
    public const int MinRoomCells = 2; // between the edge of the plot and what lies in it
    public const int MaxRoomCells = 30;
    public const int UsualRoomCells = 4;

    /// <summary>The style without an edge, and the interior that is only a floor.</summary>
    public const string Plain = "Plain";
    public const string FlowerBorder = "Flower Border";

    private byte _padMaterial;

    public byte FallbackMaterial { get; }
    /// <summary>With a layout it is that of its floor.</summary>
    public byte PadMaterial
    {
        get => Layout is { } layout && layout[layout.Floor] is not 0 and var floor ? floor : _padMaterial;
        set
        {
            _padMaterial = value;
            if (Layout is { } layout) layout[layout.Floor] = value;
        }
    }
    public byte PadFoundationMaterial { get; set; }
    public int PadThicknessCells { get; set; }
    public bool FillPadToGround { get; set; }
    /// <summary>How thick the foundation under the pad is, also in the ground. 0: there is only what <see cref="FillPadToGround"/> needs.</summary>
    public int FoundationCells { get; set; }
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
    /// <summary>What lies inside, by name: "Flower Border", "Natural Pond, Mossy". Without a variant it has the materials of the style.</summary>
    public string Interior { get; set; }
    /// <summary>The pond that lies in the plot. On a plot without an edge the plot is the pond itself.</summary>
    public PlotProfile? Pond { get; set; }
    /// <summary>What is laid out on the floor: paths, beds, water. A plot has this or a pond.</summary>
    public InteriorLayout? Layout { get; set; }
    /// <summary>A pond that lies in a plot: how much room there is around it, up to the edge of the plot. Else <see cref="NoRoom"/>.</summary>
    public int RoomCells { get; set; }
    /// <summary>The covered walk behind the plot's edge. A pond has none.</summary>
    public CoveredWalk? Walk { get; set; }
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
        bool straight = false,
        string interior = "",
        PlotProfile? pond = null,
        int roomCells = NoRoom,
        InteriorLayout? layout = null,
        CoveredWalk? walk = null,
        int foundationCells = 0)
    {
        FallbackMaterial = fallbackMaterial;
        _padMaterial = padMaterial;
        PadFoundationMaterial = padFoundationMaterial;
        PadThicknessCells = Math.Clamp(padThicknessCells, 1, 4);
        FillPadToGround = fillPadToGround;
        FoundationCells = shoreCells < 0 ? Math.Clamp(foundationCells, 0, MaxFoundationCells) : 0;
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
        Layout = IsPond ? null : layout;
        Walk = IsPond ? null : walk;
        Pond = IsPond || Layout is not null || pond is not { IsPond: true } ? null : pond;
        if (Pond is { RoomCells: < MinRoomCells }) Pond.RoomCells = UsualRoomCells;
        RoomCells = IsPond && roomCells >= 0 ? Math.Clamp(roomCells, MinRoomCells, MaxRoomCells) : NoRoom;
        // Before there were interiors, a pond was a style, and its name is the plot's.
        Interior = interior.Length > 0 || IsPond ? interior : $"{(perimeterBoxes.Exists(IsFlowerBed) ? FlowerBorder : Plain)}, {StyleVariant.SameName}";
    }

    private static bool IsFlowerBed(CrossSectionBox b) => b is { Kind: RoadBoxKind.Custom, Name: "Flower Bed", MaxX: <= 0 };

    /// <summary>A pond from before there were interiors: the name of its style is that of what lies inside, and the plot has no edge.</summary>
    /// <returns>The name of the plot's style.</returns>
    public string TakeInteriorFrom(string styleName)
    {
        if (!IsPond || Interior.Length > 0) return styleName;
        Interior = styleName;
        return Plain;
    }

    public bool IsPond => ShoreCells >= 0;
    /// <summary>How far a pond's outline lies inside the line that was drawn: what lies around it has to fit in too.</summary>
    public int InsetCells => RoomCells < 0 ? 0 : RoomCells + (int)MathF.Ceiling(OutsideCells);
    private float OutsideCells
    {
        get
        {
            var most = 0f;
            foreach (var b in PerimeterBoxes)
                if (!b.IsFluidOrAir) most = MathF.Max(most, b.MaxX);
            return most;
        }
    }
    /// <summary>How uneven a pond gets built: a straight edge has no bays.</summary>
    public int EdgeUneven => Straight ? 0 : Uneven;
    /// <summary>A pool, straight or with upright walls, has one level all the way around, as a plot does. Else a pond's edge follows the ground.</summary>
    public bool IsLevelPool => IsPond && (Straight || ShoreCells == 0);
    /// <summary>What lies around the plot has square corners, instead of ones that are as far from the plot everywhere.</summary>
    public bool SquareOutside => Straight && (IsPond || HasMoat);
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
    public byte EffectiveWalkMaterial(Fill fill) => Walk?[fill] is > 0 and var own ? own : EffectiveFoundationMaterial;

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

    /// <summary>Outside a lowered plot, stairs would have to come up through the moat. Else a covered walk leaves no room for them inside.</summary>
    public bool StepsGoInside => (StepsInside && Walk is null) || (HasMoat && ElevationOffsetCells < 0);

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

    // ---- the covered walk: its rows count from the edge to the garden ----

    /// <summary>The wall that a walk's roof comes down from. Without one it stands on posts at both sides, as a pergola always does.</summary>
    public CrossSectionBox? WalkWall
    {
        get
        {
            CrossSectionBox? wall = null;
            if (Walk is not null and not { Roof: WalkRoof.Beams })
                foreach (var b in PerimeterBoxes)
                    if (b is { Kind: RoadBoxKind.Wall, MaxY: >= LeastWallCells } && b.OwnsLateral(0) && (wall is null || b.MaxY > wall.MaxY)) wall = b;
            return wall;
        }
    }

    /// <summary>A lower one is only a fence beside a walk.</summary>
    private const int LeastWallCells = 4;

    /// <summary>What lies flat inside the edge, such as a flower border, is in the garden.</summary>
    internal static bool IsBehindWalk(CrossSectionBox b) => b.MaxX <= 0 && (b.IsFluidOrAir || b.MaxY <= 1);

    /// <summary>Its first row: behind all that belongs to the edge.</summary>
    public int WalkFrom
    {
        get
        {
            var from = 0;
            foreach (var b in PerimeterBoxes)
                if (b.MinX <= 0 && !IsBehindWalk(b)) from = Math.Max(from, 1 - b.MinX);
            return from;
        }
    }

    /// <summary>The row of its posts at the garden. One more is under the eave.</summary>
    public int WalkPosts => Walk is null ? 0 : WalkFrom + Walk.WidthCells + (WalkWall is null ? 2 : 0);

    /// <summary>How far that has moved in which lies behind the walk: its last row. 0: there is no walk.</summary>
    public int WalkShift => Walk is null ? 0 : WalkPosts + 1;

    public bool HasRoofs => Walk is not null || Layout is { HasRoofs: true };

    /// <summary>Whether a part is what a column of the edge has.</summary>
    /// <param name="shift">See <see cref="PlotColumnEntry.Shift"/>.</param>
    public static bool Owns(CrossSectionBox b, float signedEdgeDistCells, int shift) =>
        b.OwnsLateral(shift > 0 && IsBehindWalk(b) ? signedEdgeDistCells + shift : signedEdgeDistCells);

    public static bool IsLining(CrossSectionBox b, float signedEdgeDistCells, int shift) =>
        b.IsLining(shift > 0 && IsBehindWalk(b) ? signedEdgeDistCells + shift : signedEdgeDistCells);

    /// <summary>The row of a column behind the edge. A place on it is in row 0.</summary>
    public static int RowOf(float signedEdgeDistCells) => (int)MathF.Ceiling(-signedEdgeDistCells - 0.01f);

    public bool IsWalkRow(float signedEdgeDistCells) => Walk is not null && IsWalkRow(signedEdgeDistCells, WalkShift);

    private bool IsWalkRow(float signedEdgeDistCells, int last) => signedEdgeDistCells < 0.01f && RowOf(signedEdgeDistCells) is var row && row <= last && row >= WalkFrom;

    public bool HasWater => IsPond || Pond is not null || HasMoat || Layout is { HasWater: true };

    /// <summary>Water around the plot.</summary>
    public bool HasMoat
    {
        get
        {
            if (IsPond) return false;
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

    public float MinInnerCells => MathF.Min(-WalkShift, MinWithoutWalk(WalkShift));

    /// <summary>How far the parts come in that a walk lies behind.</summary>
    public float MinEdgeCells => Walk is null ? MinInnerCells : MinWithoutWalk(0, behind: false);

    private float MinWithoutWalk(int shift, bool behind = true)
    {
        var min = 0f;
        foreach (var b in PerimeterBoxes)
            if (behind || !IsBehindWalk(b))
                min = MathF.Min(min, (b.Kind == RoadBoxKind.Water && b.MinX <= 0 ? b.MinX - 1 : b.MinX) - (IsBehindWalk(b) ? shift : 0));
        return min;
    }

    public float ElevationOffsetMetres => ElevationOffsetCells * 0.5f;
    public float GateWidthMetres => GateWidthCells * 0.5f;

    public bool TryClassifyPerimeterPreview(float signedEdgeDistCells, bool inGate, out RoadZone zone)
    {
        var found = false;
        var bestZone = RoadZone.Foundation;
        var bestTop = int.MinValue;
        var shift = WalkShift;
        if (shift > 0 && IsWalkRow(signedEdgeDistCells, shift))
        {
            zone = inGate ? RoadZone.PlotGate : RoadZone.Sidewalk;
            return true;
        }

        for (var i = 0; i < PerimeterBoxes.Count; i++)
        {
            var b = PerimeterBoxes[i];
            if (IsLining(b, signedEdgeDistCells, shift))
            {
                if (!found) bestZone = RoadZone.Foundation;
                found = true;
                continue;
            }
            if (!Owns(b, signedEdgeDistCells, shift)) continue;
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

    /// <summary>The same plot with other parts and materials.</summary>
    public PlotProfile With(byte fallback, byte pad, byte foundation, byte steps, List<CrossSectionBox> parts, PlotProfile? pond, InteriorLayout? layout) => new(
        fallback, pad, foundation, PadThicknessCells, FillPadToGround, CarvePadAbove, ElevationOffsetCells, GateWidthCells, parts,
        Steps, steps, Posts, StepsInside, ShoreCells, WaterDownCells, Uneven, Straight, Interior, pond, RoomCells, layout, Walk?.Clone(), FoundationCells);

    public PlotProfile Clone() =>
        With(FallbackMaterial, PadMaterial, PadFoundationMaterial, StepMaterial, PerimeterBoxes.Select(b => b with { }).ToList(), Pond?.Clone(), Layout?.Clone());

    /// <param name="named">With the name of what lies inside. Without it, two plots that get built the same have the same text.</param>
    public string FormatData(bool named = true)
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
            Straight ? "1" : "0",
            // In signs that nothing else here is divided by.
            named ? Uri.EscapeDataString(Interior) : "",
            Pond is null ? "" : Uri.EscapeDataString($"{Pond.FallbackMaterial.ToString(CultureInfo.InvariantCulture)}/{Pond.FormatData(named)}"),
            RoomCells.ToString(CultureInfo.InvariantCulture),
            Layout is null ? "" : Uri.EscapeDataString(Layout.Format())) +
            (Walk is null && FoundationCells == 0 ? "" : $",{Uri.EscapeDataString(Walk?.Format() ?? "")}") +
            (FoundationCells == 0 ? "" : $",{FoundationCells.ToString(CultureInfo.InvariantCulture)}");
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

        PlotProfile? pond = null;
        if (h.Length >= 17 && Uri.UnescapeDataString(h[16]) is { Length: > 0 } inner && inner.IndexOf('/') is > 0 and var end &&
            byte.TryParse(inner.AsSpan(0, end), CultureInfo.InvariantCulture, out var its)) TryParseData(inner[(end + 1)..], its, out pond);

        // Before a shore could be 0 wide, 0 stood for no pond.
        var shore = h.Length >= 12 && int.TryParse(h[11], CultureInfo.InvariantCulture, out var wide) && (wide > 0 || h.Length >= 15) ? wide : NoPond;
        profile = new PlotProfile(fallbackMaterial, padMat, foundMat, padThick, fillGround, carveAbove, elevOff, gateW, boxes, steps, stepMat, h.Length >= 10 && h[9] == "1",
            h.Length >= 11 && h[10] == "1", shore,
            h.Length >= 13 && int.TryParse(h[12], CultureInfo.InvariantCulture, out var down) ? down : 0,
            h.Length >= 14 && int.TryParse(h[13], CultureInfo.InvariantCulture, out var uneven) ? uneven : UsualUneven,
            h.Length >= 15 && h[14] == "1",
            h.Length >= 16 ? Uri.UnescapeDataString(h[15]) : "",
            pond,
            h.Length >= 18 && int.TryParse(h[17], CultureInfo.InvariantCulture, out var room) ? room : NoRoom,
            h.Length >= 19 && h[18].Length > 0 ? InteriorLayout.Parse(Uri.UnescapeDataString(h[18])) : null,
            h.Length >= 20 && h[19].Length > 0 ? CoveredWalk.Parse(Uri.UnescapeDataString(h[19])) : null,
            h.Length >= 21 && int.TryParse(h[20], CultureInfo.InvariantCulture, out var under) ? under : 0);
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
