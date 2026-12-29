using System.Runtime.CompilerServices;
using Kiln;

namespace CityPlanner;

/// <summary>The styles of each tool, and the picture of what a style looks like cut across.</summary>
internal sealed partial class PlannerMode
{
    /// <summary>A style in one of its variants, in blocks that the player may use.</summary>
    private sealed record StyleChoice(PlanStyle Style, StyleVariant Variant, RoadProfile? Road, PlotProfile? Plot)
    {
        public bool Favorite { get; init; }

        /// <summary>For what lies in a plot: the floor there.</summary>
        public PlotFloor Floor { get; init; }

        /// <summary>For a plot in hand: what lies in it. Its profile has that too.</summary>
        public StyleChoice? Inside { get; init; }

        /// <summary>The player saved it.</summary>
        public bool Saved => Style is PlayerStyle;

        public string Name => Style.Name;

        /// <summary>What settings and roads call it: "Street, Cobble".</summary>
        public string FullName => Style.NameWith(Variant);

        public bool IsIn(string name) => name.Equals(FullName, StringComparison.OrdinalIgnoreCase);
    }

    private enum CutLook : byte { Solid, Water, Lining, Opening, Support, Post, Slice }

    /// <summary>A rectangle of the picture, in cells. A plot's ground is at 1, since its pad takes the place of the top layer;
    /// a road's is at 0.</summary>
    private readonly record struct CutBox(int Part, float X0, float X1, float Y0, float Y1, Color Color, byte Material = 0,
        CutLook Look = CutLook.Solid, bool Mirrored = false, string Name = "");

    // Parts that aren't one of the boxes of a style.
    private const int PartPad = -2, PartFoundation = -1, PartSteps = -3, PartPiers = -4, PartNone = int.MinValue;
    private const int PartFills = -100; // the fills of a layout count down from here

    private sealed class StyleList
    {
        public object? Materials;
        public object? Learned;
        public bool Creative;
        public int Kept;
        public List<StyleChoice> Choices = [];
        public readonly Dictionary<(PlanStyle, StyleVariant, PlotFloor), StyleChoice> Made = []; // the ones shown so far
        public readonly Dictionary<(string Style, string Origin), PlayerStyle?> Own = []; // by how they are kept in the settings
    }

    private readonly StyleList[] _styleLists = [new(), new(), new(), new(), new()];
    private readonly List<CutBox> _cutBoxes = [];

    private static readonly Color CutLine = new(255, 255, 255, 70);

    private static DetailsKind KindOf(PlannerTool tool) => tool switch
    {
        PlannerTool.Canals => DetailsKind.Canal,
        PlannerTool.Bridges => DetailsKind.Bridge,
        _ => DetailsKind.Road,
    };

    /// <summary>What was made of a tool's styles so far, in the blocks that the player may use now.</summary>
    private StyleList ListOf(PlannerTool tool)
    {
        var list = _styleLists[(int)tool];
        var creative = _state?.Creative == true;
        if (ReferenceEquals(list.Materials, _materials) && ReferenceEquals(list.Learned, _learnedMaterials) && list.Creative == creative) return list;
        list.Made.Clear();
        list.Choices = [];
        (list.Materials, list.Learned, list.Creative) = (_materials, _learnedMaterials, creative);
        return list;
    }

    /// <summary>Favorites first, then saved styles, then the ones that come with the mod, each in the variant it starts with.</summary>
    private List<StyleChoice> StylesFor(PlannerClientConfig s, PlannerTool tool)
    {
        var list = ListOf(tool);
        var inHand = Named(s, tool, ActiveName(s, tool));
        var hash = new HashCode();
        hash.Add(inHand?.Variant);
        hash.Add(inHand?.Style);
        // A plot without an edge has the materials of what lies in it, and that goes by the plot.
        if (tool == PlannerTool.Plots) hash.Add(ActiveName(s, PlannerTool.Interiors));
        if (tool == PlannerTool.Interiors) hash.Add(EdgeInHand(s));
        foreach (var kept in s.StyleVariants) hash.Add(kept);
        foreach (var kept in SavedStyles(s, tool)) hash.Add(RuntimeHelpers.GetHashCode(kept));
        foreach (var kept in s.CustomVariants) hash.Add(RuntimeHelpers.GetHashCode(kept));
        foreach (var kept in s.StyleOrigins) hash.Add(RuntimeHelpers.GetHashCode(kept));
        foreach (var kept in s.FavoriteStyles) hash.Add(kept);
        var now = hash.ToHashCode();
        if (list.Choices.Count > 0 && list.Kept == now) return list.Choices;

        list.Kept = now;
        list.Choices = [.. OwnStyles(s, tool).Concat<PlanStyle>(BuiltInStyles(tool))
            .Select(style => ChoiceOf(s, tool, style, FirstVariant(s, tool, style, inHand)) with { Favorite = IsFavorite(s, tool, style.Name) })
            .OrderBy(c => c.Favorite ? 0 : 1)];
        return list.Choices;
    }

    /// <summary>The styles that the player saved.</summary>
    private List<PlayerStyle> OwnStyles(PlannerClientConfig s, PlannerTool tool)
    {
        var known = _styleLists[(int)tool].Own;
        var saved = SavedStyles(s, tool);
        if (known.Count > saved.Count + 40) known.Clear();
        var styles = new List<PlayerStyle>(saved.Count);
        foreach (var raw in saved)
        {
            var key = (raw, OriginKept(s, tool, raw.AsSpan(0, Math.Max(0, raw.IndexOf("::", StringComparison.Ordinal))).Trim()));
            if (!known.TryGetValue(key, out var style)) known[key] = style = ReadStyle(raw, tool, (byte)Math.Clamp(s.SelectedMaterial, 0, 255), key.Item2);
            if (style is not null) styles.Add(style);
        }
        return styles;
    }

    private static PlayerStyle? ReadStyle(string raw, PlannerTool tool, byte fallback, string originKept)
    {
        var origin = StyleOrigin.Parse(originKept);
        var parent = BuiltInStyle(tool, origin.From);
        if (tool is PlannerTool.Plots or PlannerTool.Interiors)
            return PlotPreset.TryParse(raw, fallback, out var plot) && plot is not null && (tool == PlannerTool.Interiors ? plot.Profile.IsPond || plot.Profile.Layout is not null : !plot.Profile.IsPond)
                ? new(plot.Name, tool, null, plot.Profile, origin, parent) : null;
        return RoadPreset.TryParse(raw, out var road) && road is not null
            ? new(road.Name, tool, StyleProfile(KindOf(tool), road.Boxes, road.Bridge, fallback), null, origin, parent) : null;
    }

    private static RoadProfile StyleProfile(DetailsKind kind, List<CrossSectionBox> boxes, BridgeSpec? bridge, byte fallback) => new(
        boxes.FirstOrDefault(b => !b.IsFluidOrAir && b.MaterialId != 0)?.MaterialId ?? fallback, boxes,
        levelElevation: kind == DetailsKind.Canal, bridge: kind == DetailsKind.Bridge ? bridge ?? new BridgeSpec() : null);

    private StyleChoice ChoiceOf(PlannerClientConfig s, PlannerTool tool, PlanStyle style, StyleVariant variant)
    {
        var made = ListOf(tool).Made;
        var edge = tool == PlannerTool.Interiors ? EdgeInHand(s) : null;
        var floor = tool == PlannerTool.Interiors ? FloorIn(edge) : default;
        if (made.TryGetValue((style, variant, floor), out var had)) return had;
        if (made.Count > 400) made.Clear();
        var (road, plot) = Resolved(tool, style, variant, IsMaterialAllowed, (byte)Math.Clamp(s.SelectedMaterial, 0, 255), floor);
        if (variant.IsSame && plot is { IsPond: false, Layout: null } && edge is { } look) plot.PadMaterial = ChoiceOf(s, PlannerTool.Plots, look.Style, look.Variant).Plot!.PadMaterial;
        return made[(style, variant, floor)] = new(style, variant, road, plot) { Floor = floor };
    }

    /// <param name="floor">For what lies in a plot: a plain floor is for the same as that of the plot's style.</param>
    private (RoadProfile? Road, PlotProfile? Plot) Resolved(PlannerTool tool, PlanStyle style, StyleVariant variant, Func<byte, bool> isAllowed, byte fallback,
        PlotFloor floor = default)
    {
        if (style is PlayerStyle own)
        {
            var saved = own.In(variant, use => StyleBlocks.Pick(variant, use, _materials, isAllowed, fallback), BlockName, isAllowed);
            if (saved.Plot is { } its && variant.Own is null) its.Walk = Walk(its.Walk, variant);
            return saved;
        }
        // One that the player saved has the blocks of its own on the style as it comes.
        var made = variant.Own is null ? variant : style.Variants[0];
        var road = style is RoadStyle r ? StyleProfile(KindOf(tool), RoadPreset.ResolveBuiltIn(r, made, _materials, isAllowed, fallback), r.Bridge, fallback) : null;
        var isFloor = tool == PlannerTool.Interiors && IsFloor(style);
        CoveredWalk? Walk(CoveredWalk? walk, StyleVariant of) => walk is null ? null
            : SameFor(new Look(style, of)) is var blocks ? walk.In(fill => StyleBlocks.Pick(blocks, walk.UseOf(fill), _materials, isAllowed, fallback)) : null;
        var plot = style is PlotStyle p ? p.Build(use => StyleBlocks.Pick(made, isFloor && p.Layout is null && use == Use.Soil ? floor.Use : use, _materials, isAllowed, fallback)) : null;
        if (isFloor) plot!.FillPadToGround = floor.Plain;
        if (plot is not null) plot.Walk = Walk(plot.Walk, made);
        return variant.Own is { } blocks ? (road is null ? null : blocks.On(road, isAllowed), plot is null ? null : blocks.On(plot, isAllowed)) : (road, plot);
    }

    /// <summary>The English name of a block.</summary>
    private string? BlockName(byte material)
    {
        if (_materials is { } all)
            foreach (var m in all)
                if (m.MaterialId == material) return StyleBlocks.NameOf(m.ItemId);
        return null;
    }

    /// <summary>The entry of a style, whatever variant it is in.</summary>
    private static int IndexOfStyle(List<StyleChoice> styles, StyleChoice? style) =>
        style is null ? -1 : styles.FindIndex(o => ReferenceEquals(o.Style, style.Style));

    private static string AcrossText(RoadProfile? road, PlotProfile? plot)
    {
        if (plot is not null)
        {
            int wall = 0, hedge = 0;
            foreach (var b in plot.PerimeterBoxes)
            {
                if (b.Kind == RoadBoxKind.Wall) wall = Math.Max(wall, b.MaxY - 1);
                if (b.Kind == RoadBoxKind.Median) hedge = Math.Max(hedge, b.MaxY - 1);
            }
            if (plot.IsPond) return $"{plot.PondDepthCells * 0.5f:0.#} m deep, {(plot.ShoreCells == 0 ? "no shore" : $"{plot.ShoreCells * 0.5f:0.#} m of shore")}";
            var walk = plot.Walk is not null;
            if (plot.HasMoat) return walk ? "With a moat and a covered walk" : "With a moat around it";
            var lift = plot.ElevationOffsetMetres;
            if (lift < 0) return $"Sunken {-lift:0.#} m{(walk ? ", with a covered walk" : "")}";
            var around = walk ? $"covered walk {plot.Walk!.WidthCells * 0.5f:0.#} m wide" : wall > 0 ? $"wall {wall * 0.5f:0.#} m high" : hedge > 0 ? $"hedge {hedge * 0.5f:0.#} m high" : plot.PerimeterBoxes.Exists(b => b.MaxX > 0) ? "no wall" : "nothing around it";
            return lift > 0 ? $"Raised {lift:0.#} m, {around}" : char.ToUpperInvariant(around[0]) + around[1..];
        }
        if (road is null) return "";
        var across = $"{road.TotalWidthMetres:0.#} m across";
        if (road.HasWater) return $"{across}, {road.ChannelWidthMetres:0.#} m of water";
        foreach (var b in road.Boxes)
            if (b.Kind == RoadBoxKind.Sidewalk) return across + " with sidewalks";
        return across;
    }

    /// <summary>How many steps a plot's stairs or ramp have on even ground; none on a level plot.</summary>
    private static int StepCount(PlotProfile p) =>
        p.Steps == GateSteps.None || p.GateWidthCells <= 0 || Math.Abs(p.ElevationOffsetCells) < 2 ? 0
            : Math.Abs(p.ElevationOffsetCells) - (p.Steps == GateSteps.Ramp ? 0 : 1);

    /// <summary>Fills <paramref name="into"/> with what a style looks like cut across, back to front, and returns where a
    /// person would stand in it.</summary>
    /// <param name="padReach">How far the plot goes on inside its edge.</param>
    private static (float X, float Y) CutAcross(List<CutBox> into, RoadProfile? road, PlotProfile? plot, float padReach)
    {
        into.Clear();
        if (plot is not null) return CutPlot(into, plot, padReach);
        if (road is null) return default;

        float standX = 0, standY = 0;
        var standOn = false;
        for (var i = 0; i < road.Boxes.Count; i++)
        {
            var b = road.Boxes[i];
            if (b.FillToGround && !b.IsFluidOrAir && b.MinY > 0)
            {
                into.Add(new(i, b.MinX, b.MaxX, 0, b.MinY, default, Look: CutLook.Support));
                if (b.HasDistinctMirror) into.Add(new(i, -b.MaxX, -b.MinX, 0, b.MinY, default, Look: CutLook.Support));
            }
        }
        for (var i = 0; i < road.Boxes.Count; i++)
        {
            var b = road.Boxes[i];
            var material = b.IsFluidOrAir ? (byte)0 : road.EffectiveMaterial(b);
            var look = b.Kind == RoadBoxKind.Water ? CutLook.Water : b.Kind == RoadBoxKind.Carve ? CutLook.Opening : CutLook.Solid;
            into.Add(new(i, b.MinX, b.MaxX, b.MinY, b.MaxY, BoxKindColor(b.Kind), material, look, Name: b.Name));
            if (b.HasDistinctMirror) into.Add(new(i, -b.MaxX, -b.MinX, b.MinY, b.MaxY, BoxKindColor(b.Kind), material, look, true, b.Name));
            if (standOn || b.Kind != RoadBoxKind.Roadway || b.MinX > 0 || b.MaxX < 0) continue;
            standOn = true;
            standY = b.MaxY;
            standX = ClearSpotOn(road, b);
        }
        if (standOn) return (standX, standY);
        // On a canal the person stands on the bank's path, or beside the water.
        foreach (var b in road.Boxes)
            if (b.Kind == RoadBoxKind.Sidewalk && b.MaxX > standX) { standX = (b.MinX + b.MaxX) / 2f; standY = b.MaxY; }
        return standX == 0 ? (road.RightOuterCells + 1.5f, 0) : (standX, standY);
    }

    /// <summary>Where a person fits on the roadway: the middle, or beside what stands there.</summary>
    private static float ClearSpotOn(RoadProfile road, CrossSectionBox lane)
    {
        const float room = 0.8f;
        bool Clear(float at) => at - room >= lane.MinX && at + room <= lane.MaxX && !road.Boxes.Exists(b =>
            !b.IsFluidOrAir && b.MaxY > lane.MaxY && b.MinY < lane.MaxY + 4 &&
            ((b.MinX < at + room && b.MaxX > at - room) || (b.HasDistinctMirror && -b.MaxX < at + room && -b.MinX > at - room)));
        if (Clear(0)) return 0;
        // The middle of the first open piece on the right.
        for (var from = 0.5f; from < lane.MaxX; from += 0.5f)
        {
            if (!Clear(from)) continue;
            var to = from;
            while (Clear(to + 0.5f)) to += 0.5f;
            return (from + to) / 2;
        }
        return 0;
    }

    /// <summary>A pond from its shore to the middle, on level ground.</summary>
    private static (float X, float Y) CutPond(List<CutBox> into, PlotProfile p, float reach)
    {
        const int ground = 1;
        const float slice = 0.5f;
        var level = -p.WaterDownCells;
        float Height(float inside) => PondGeometry.HeightAt(PondGeometry.Sloped(inside, inside, 0, p), ground, level, p);
        float bed = level - p.PondDepthCells, under = bed - 2;
        var foot = p.ShoreCells + 1f; // where the bed begins to be level
        while (foot < p.ShoreCells + 6 && Height(foot + 0.25f) > bed + 0.01f) foot++;
        into.Add(new(PartNone, -reach, 0, bed, ground, default, Look: CutLook.Opening));
        into.Add(new(PartNone, -reach, 0, bed, level, ZoneWaterFill, 0, CutLook.Water));
        for (var at = foot - slice; at >= 0; at -= slice)
        {
            var height = Height(at + slice / 2);
            into.Add(new(height > level ? PartFoundation : PartPad, -at - slice, -at, under, Math.Min(height, level), height > level ? ZonePlotFoundFill : ZonePlotPadFill,
                p.EffectivePadMaterial, CutLook.Slice, Name: "Pond Bed"));
            if (height > level)
                into.Add(new(PartFoundation, -at - slice, -at, level, height, ZonePlotFoundFill, p.EffectiveFoundationMaterial, CutLook.Slice, Name: "Shore"));
        }
        into.Add(new(PartPad, -reach, -foot, under, bed, ZonePlotPadFill, p.EffectivePadMaterial, Name: "Pond Bed"));
        for (var i = 0; i < p.PerimeterBoxes.Count; i++)
        {
            var b = p.PerimeterBoxes[i];
            if (b.IsFluidOrAir) continue;
            // What stands in the pond stands on its bed.
            var on = b.MaxX <= 0 ? PondGeometry.TopCell(Height(-(b.MinX + b.MaxX) / 2f)) : 0;
            into.Add(new(i, b.MinX, b.MaxX, b.MinY + on, b.MaxY + on, BoxKindColor(b.Kind), p.EffectivePerimeterMaterial(b), Name: b.Name));
        }
        return (Math.Max(p.MaxOuterCells, 0) + 1.5f, ground);
    }

    private static (float X, float Y) CutPlot(List<CutBox> into, PlotProfile p, float padReach)
    {
        if (p.IsPond) return CutPond(into, p, padReach);
        const float ground = 1;
        var lift = p.ElevationOffsetCells;
        float top = lift + 1, under = top - Math.Max(1, p.PadThicknessCells);
        padReach = Math.Max(padReach, 8 - LeftEnd(p));
        if (FoundationShown(p) is > 0 and var thick)
        {
            if (p.FillPadToGround && under - thick > ground) into.Add(new(PartFoundation, -padReach, 0, ground, under - thick, default, Look: CutLook.Support));
            into.Add(new(PartFoundation, -padReach, 0, under - thick, under, ZonePlotFoundFill, p.EffectiveFoundationMaterial, Name: "Foundation"));
        }
        into.Add(new(PartPad, -padReach, 0, under, top, ZonePlotPadFill, p.EffectivePadMaterial, Name: "Pad"));
        if (top < ground && p.CarvePadAbove) into.Add(new(PartNone, -padReach, 0, top, ground, default, Look: CutLook.Opening));

        // A moat lies in the ground, whatever the height of the pad, with walls and a bed of its own.
        var outerWall = 0;
        for (var i = 0; i < p.PerimeterBoxes.Count; i++)
        {
            var b = p.PerimeterBoxes[i];
            if (!b.IsFluidOrAir)
            {
                outerWall = Math.Max(outerWall, b.MaxX);
                continue;
            }
            if (b.MaxY < ground) into.Add(new(PartNone, b.MinX, b.MaxX, b.MaxY, ground, default, Look: CutLook.Opening));
            if (b.Kind != RoadBoxKind.Water)
            {
                into.Add(new(i, b.MinX, b.MaxX, b.MinY, b.MaxY, BoxKindColor(b.Kind), 0, CutLook.Opening, Name: b.Name));
                continue;
            }
            var lining = p.LiningMaterial(b);
            var rim = Math.Max(b.MaxY, ground);
            into.Add(new(i, b.MinX - 1, b.MinX, b.MinY, rim, ZoneFoundFill, lining, CutLook.Lining));
            into.Add(new(i, b.MaxX, b.MaxX + 1, b.MinY, rim, ZoneFoundFill, lining, CutLook.Lining));
            into.Add(new(i, b.MinX - 1, b.MaxX + 1, b.MinY - 1, b.MinY, ZoneFoundFill, lining, CutLook.Lining));
            into.Add(new(i, b.MinX, b.MaxX, b.MinY, b.MaxY, BoxKindColor(b.Kind), 0, CutLook.Water, Name: b.Name));
        }

        var walkway = p.Walk is null ? 0 : CutWalk(into, p, top);
        if (p.Posts && p.HighestPart is { } highest)
            into.Add(new(PartNone, -1, 2, top, lift + Math.Max(Math.Max(highest.MaxY, 2), p.WalkWall is null ? 0 : WalkGeometry.CapOf(p) + 1) + 1, default, Look: CutLook.Post));
        for (var i = 0; i < p.PerimeterBoxes.Count; i++)
        {
            var b = p.PerimeterBoxes[i];
            if (b.IsFluidOrAir) continue;
            if (b.FillToGround && b.MinY + lift > ground)
                into.Add(new(i, b.MinX, b.MaxX, ground, b.MinY + lift, default, Look: CutLook.Support));
            // What lies flat inside is in the garden behind the walk.
            var behind = p.Walk is not null && PlotProfile.IsBehindWalk(b) ? WalkReach(p) : 0;
            into.Add(new(i, b.MinX - behind, b.MaxX - behind, b.MinY + lift, b.MaxY + lift, BoxKindColor(b.Kind), p.EffectivePerimeterMaterial(b), Name: b.Name));
        }

        float stand = -5;
        if (p.Pond is { } pond)
        {
            var from = into.Count;
            float taken = InsideTaken(p), at = taken + pond.InsetCells;
            CutPond(into, pond, padReach - at);
            for (var i = from; i < into.Count; i++)
                into[i] = into[i] with { Part = PartNone, X0 = into[i].X0 - at, X1 = into[i].X1 - at, Y0 = into[i].Y0 + lift, Y1 = into[i].Y1 + lift };
            stand = -(taken + pond.RoomCells / 2f);
        }
        // Under the roof one sees how high it is.
        if (p.Walk is not null) stand = walkway;
        var steps = StepCount(p);
        var inside = steps > 0 && p.StepsGoInside;
        float outer = MathF.Max(p.MaxOuterCells, 0), inner = MathF.Max(-p.MinEdgeCells, 0);
        if (p.HasMoat && p.GateWidthCells > 0 && outer > outerWall)
        {
            var deck = MathF.Max(inside ? ground : top, ground);
            var crossing = p.EffectiveFoundationMaterial >= 128 ? p.EffectiveFoundationMaterial : p.EffectiveStepMaterial;
            into.Add(new(PartNone, outerWall, outer, deck - 1, deck, ZoneStepFill.WithAlpha(150), crossing));
        }
        if (steps == 0) return (stand, top);

        var up = inside == lift > 0; // the way they lead from their first step
        for (var i = 1; i <= (p.Steps == GateSteps.Ramp ? steps * p.StepRun : steps); i++)
        {
            // A ramp runs evenly, so it is drawn in thin slices.
            var ramp = p.Steps == GateSteps.Ramp;
            var risen = ramp ? (i - 0.5f) / p.StepRun : i;
            var height = (inside ? ground : top) + (up ? risen : -risen);
            float wide = ramp ? 1 : p.StepRun, near = (inside ? inner : outer) + (i - 1) * wide, far = near + wide;
            var (x0, x1) = inside ? (-far, -near) : (near, far);
            if (height < Math.Max(ground, inside ? top : ground))
                into.Add(new(PartNone, x0, x1, height, Math.Max(ground, inside ? top : ground), default, Look: CutLook.Opening));
            into.Add(new(PartSteps, x0, x1, Math.Min(ground, height) - 1, height, ZoneStepFill, p.EffectiveStepMaterial,
                Name: p.Steps == GateSteps.Ramp ? "Ramp" : "Stairs"));
        }
        if (inside && p.Pond is null && p.Walk is null) stand = -(inner + steps * p.StepRun + 2.5f);
        return (stand, top);
    }

    /// <summary>How thick a plot's foundation is in the picture. One that only fills the space down to the ground goes a little into it.</summary>
    private static int FoundationShown(PlotProfile p) => p.FoundationCells > 0 ? p.FoundationCells
        : p.FillPadToGround ? p.ElevationOffsetCells + 1 - Math.Max(1, p.PadThicknessCells) - Math.Min(-2, p.ElevationOffsetCells - 3) : 0;

    /// <summary>How far a plot's parts and its stairs come in from its edge in the picture.</summary>
    private static float InsideTaken(PlotProfile p) => p.Walk is not null ? MathF.Max(-p.MinInnerCells, WalkReach(p)) : MathF.Max(-p.MinInnerCells, 0) + (p.StepsGoInside ? StepCount(p) * p.StepRun : 0);

    /// <summary>How much of the inside of a plot a picture shows: enough for the water of a pond that lies there.</summary>
    private static float LeftEnd(PlotProfile? p) => p?.Pond is { } pond ? -(InsideTaken(p) + pond.InsetCells + pond.ShoreCells + 5) : p?.Walk is not null ? -(InsideTaken(p) + 5) : -10;

    /// <summary>A small picture of a style cut across, with a person for size. The parts have the same colours as on the
    /// Details pages, and show their block where there is room.</summary>
    /// <param name="lift">How far a road or canal is above or below the ground, in cells.</param>
    private void DrawCutaway(float x, float y, float w, float h, RoadProfile? road, PlotProfile? plot, bool person = true, int lift = 0)
    {
        var g = _g;
        g.Rect(x, y, w, h, CutawayBg);
        var stand = CutAcross(_cutBoxes, road, plot, 40);
        if (_cutBoxes.Count == 0) return;
        if (road is not null && lift != 0)
        {
            var parts = _cutBoxes.ToArray();
            _cutBoxes.Clear();
            if (lift < 0) _cutBoxes.Add(new(PartNone, parts.Min(b => b.X0), parts.Max(b => b.X1), 0, -lift, default, Look: CutLook.Opening));
            foreach (var b in parts)
                if (lift > 0 && b.Part >= 0 && b.Part < road.Boxes.Count && road.Boxes[b.Part].FillToGround && b.Look != CutLook.Support && b.Y0 > -lift)
                    _cutBoxes.Add(new(b.Part, b.X0, b.X1, -lift, b.Y0, default, Look: CutLook.Support));
            _cutBoxes.AddRange(parts);
        }

        var end = LeftEnd(plot);
        float x0 = plot is null ? stand.X - 1 : end, x1 = stand.X + 1, y0 = -2, y1 = person ? stand.Y + 3.8f : 1;
        foreach (var b in _cutBoxes)
        {
            // Long stairs go on past the picture.
            x0 = Math.Min(x0, plot is null ? b.X0 : Math.Max(b.X0, b.Part == PartSteps ? Math.Min(end, -16) : end));
            x1 = Math.Max(x1, b.Part == PartSteps ? Math.Min(b.X1, 14) : b.X1);
            y0 = Math.Min(y0, b.Y0);
            y1 = Math.Max(y1, b.Y1);
        }
        if (road is not null) y0 = Math.Min(y0, -lift - 1);
        x0 -= 2;
        x1 += plot is not null ? 5 : 2;
        y0 -= 1;
        y1 += 1;
        var scale = Math.Min(w / (x1 - x0), h / (y1 - y0));
        var left = x + (w - scale * (x1 - x0)) / 2 - x0 * scale;
        var bottom = y + h - (h - scale * (y1 - y0)) / 2 + y0 * scale;

        var ground = plot is null ? bottom + lift * scale : bottom - scale;
        g.Rect(x, ground, w, y + h - ground, GroundFill);
        g.Rect(x, ground, w, 2, GroundGrass);
        foreach (var b in _cutBoxes)
        {
            float bx = Math.Max(x, left + b.X0 * scale), by = Math.Max(y, bottom - b.Y1 * scale);
            float bw = Math.Min(x + w, left + b.X1 * scale) - bx, bh = Math.Min(y + h, bottom - b.Y0 * scale) - by;
            if (bh <= 0 || bw <= 0) continue;
            FillCutBox(b, bx, by, bw, bh);
            if (b.Look is CutLook.Opening or CutLook.Support or CutLook.Post or CutLook.Slice) continue;
            if (b.Part != PartSteps || bw > 5) g.Outline(bx, by, bw, bh, CutLine);
            var icon = Math.Min(22, bh - 2);
            if (b.Material != 0 && b.Look == CutLook.Solid && icon >= 11 && bw >= icon + 4) g.ItemIcon(FindMaterialItemId(b.Material), bx + bw / 2, by + bh / 2, icon);
        }
        var tall = 3.6f * scale;
        float px = left + stand.X * scale, py = bottom - stand.Y * scale;
        if (person && px - tall / 6 > x && px + tall / 6 < x + w && py - tall > y)
            g.Piece(ArtSheet.Person, px - tall / 6, py - tall, tall / 3, tall, GameLook.Ink.WithAlpha(220));
    }

    private void FillCutBox(CutBox b, float x, float y, float w, float h, bool lit = false)
    {
        var g = _g;
        switch (b.Look)
        {
            case CutLook.Opening:
                g.Rect(x, y, w, h, CutawayBg);
                break;
            case CutLook.Support:
                g.Rect(x, y, w, h, new Color(110, 120, 140, 70));
                break;
            case CutLook.Post:
                g.Rect(x, y, w, h, new Color(214, 206, 188, 58));
                g.Outline(x, y, w, h, new Color(214, 206, 188, 90));
                break;
            default:
                g.Rect(x, y, w, h, b.Mirrored ? b.Color.WithAlpha((byte)(b.Color.A * 0.85f)) : b.Color);
                if (lit) g.Rect(x, y, w, h, GameLook.Ink.WithAlpha(26));
                if (b.Look == CutLook.Water) g.Rect(x, y, w, Math.Min(2, h), ZoneWaterTop);
                break;
        }
    }
}
