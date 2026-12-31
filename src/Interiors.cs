using static CityPlanner.Use;

namespace CityPlanner;

/// <summary>What lies in a plot: a floor, a flower border or a pond. It is chosen like a style, has variants of its own, and is kept with
/// the plot. On a plot without an edge a pond is the plot itself. In any other it lies inside, with some room around it.</summary>
internal sealed partial class PlannerMode
{
    /// <summary>A style in one of its variants, whatever blocks that gives it here.</summary>
    private readonly record struct Look(PlanStyle Style, StyleVariant Variant);

    /// <summary>What an interior needs to know about its plot: what the floor there is for, and whether the plot has no edge.</summary>
    private readonly record struct PlotFloor(Use Use, bool Plain);

    private static readonly StyleVariant SameAsUnknown = StyleVariant.SameAs(new StyleVariant(""));
    private readonly Dictionary<Look, StyleVariant> _same = [];
    private object? _sameFrom;
    private (StyleChoice Edge, StyleChoice Inside, StyleChoice Both)? _together;

    private static bool IsPlain(PlanStyle style) => style is PlotStyle { HasVariants: false };

    private static bool IsPlain(Look? edge) => edge is { } look && IsPlain(look.Style);

    /// <summary>The plot is only what lies in it. With a covered walk around that it has an edge, whatever its style.</summary>
    private static bool IsBare(PlotProfile plot, Look? edge) => plot.Walk is null && IsPlain(edge);

    /// <summary>An interior that is a floor, with whatever is laid out on it. The others are ponds.</summary>
    private static bool IsFloor(PlanStyle interior) => interior is PlotStyle { IsPond: false } or PlayerStyle { HasLayout: true };

    private Look? EdgeInHand(PlannerClientConfig s) => EdgeNamed(s, s.ActivePlotPreset);

    private Look? EdgeNamed(PlannerClientConfig s, string name) =>
        Named(s, PlannerTool.Plots, name) is { } found ? new(found.Style, found.Variant) : null;

    /// <summary>What the name of an interior stands for. "Same as Style" goes by the plot that it lies in.</summary>
    private (PlanStyle Style, StyleVariant Variant, int Length)? InsideNamed(PlannerClientConfig s, string name, Look? edge)
    {
        var same = IsPlain(edge) ? null : SameFor(edge);
        IReadOnlyList<StyleVariant> Saved(PlanStyle style) => SavedVariantsOf(s, PlannerTool.Interiors, style);
        return PlanStyle.Named(OwnStyles(s, PlannerTool.Interiors).Concat(BuiltInStyles(PlannerTool.Interiors)), name,
            style => same is null ? Saved(style) : [same, .. Saved(style)]);
    }

    /// <summary>The materials of a plot's style, for what lies in it.</summary>
    private StyleVariant SameFor(Look? edge)
    {
        if (edge is not { } look) return SameAsUnknown;
        if (!ReferenceEquals(_sameFrom, _materials) || _same.Count > 200) _same.Clear();
        _sameFrom = _materials;
        if (!_same.TryGetValue(look, out var same)) _same[look] = same = StyleVariant.SameAs(ByUse(look));
        return same;
    }

    /// <summary>Which block a style has for each use, also in a variant that the player saved.</summary>
    private StyleVariant ByUse(Look look)
    {
        if (look.Variant.Own is not { } own) return look.Variant;
        var made = new StyleVariant(look.Variant.Name);
        if (look.Style is PlayerStyle mine)
        {
            foreach (var (use, block) in mine.Made(own, BlockName)) Take(use, block);
        }
        else if (look.Style is PlotStyle plot)
        {
            if (plot.Walk is { } walk)
                foreach (var fill in walk.Used) Take(walk.UseOf(fill), own.Of(PartBlocks.NameOfWalk(fill)));
            Take(plot.Foundation, own.Of(PartBlocks.Foundation));
            for (var i = 0; i < plot.AllParts.Length; i++) Take(plot.AllParts[i].Use, own.Of(plot.AllParts[i].Name, i));
            Take(plot.Pad, own.Of(PartBlocks.Pad));
        }
        return made;

        void Take(Use use, byte? block)
        {
            if (block is > 0 and var id && BlockName(id) is { } name) made[use] = name;
        }
    }

    private PlotFloor FloorIn(Look? edge) => new(edge?.Style switch
    {
        PlotStyle plot => plot.Pad,
        PlayerStyle own => own.Floor(BlockName),
        _ => Soil,
    }, IsPlain(edge));

    /// <summary>The variant that something starts with when it comes into a plot: the materials of the plot's style, or a biome that is in
    /// hand. A plot without an edge has none to take over.</summary>
    private StyleVariant FirstInside(PlannerClientConfig s, PlanStyle interior, Look? edge, StyleVariant? before)
    {
        if (interior is PlayerStyle) return interior.Variants[0];
        if (BiomeOf(interior, before) is { } biome) return biome;
        return IsPlain(edge) ? LastUsed(s, PlannerTool.Interiors, interior) ?? interior.Variants[0] : SameFor(edge);
    }

    // ---- taking a plot apart, and putting it together ----

    /// <summary>Which of a plot's parts belong to what lies in it: those of a flower border.</summary>
    private static bool[] InsideParts(PlotProfile plot)
    {
        var parts = plot.PerimeterBoxes;
        var inside = new bool[parts.Count];
        if (plot.IsPond || plot.Pond is not null || plot.Layout is not null || PlotPreset.FloorParts(plot.Interior) is not { Length: > 0 } known) return inside;
        var origins = OriginsOf(parts, [.. known.Select(k => k.Box(_ => 1))]);
        for (var i = 0; i < inside.Length; i++) inside[i] = origins[i] >= 0 && parts[i].MaxX <= 0;
        return inside;
    }

    private static List<CrossSectionBox> PartsWhere(PlotProfile plot, bool inside)
    {
        var isInside = InsideParts(plot);
        return [.. plot.PerimeterBoxes.Where((_, i) => isInside[i] == inside)];
    }

    /// <summary>What lies in a plot, by itself: the pond, or the floor with what is on it.</summary>
    private static PlotProfile InsideOf(PlotProfile plot, bool plain)
    {
        if (plot.IsPond) return plot;
        if (plot.Pond is { } pond) return pond;
        var floor = plot.With(plot.FallbackMaterial, plot.PadMaterial, plot.PadFoundationMaterial, 0, PartsWhere(plot, inside: true), null, plot.Layout?.Clone());
        floor.FillPadToGround = plain; // under the floor is the plot's, if that has more than a floor
        if (!plain) floor.FoundationCells = 0;
        floor.Walk = null;
        return floor;
    }

    /// <summary>The same plot after a change to what lies in it.</summary>
    private static PlotProfile WithInside(PlotProfile plot, PlotProfile inside, bool plain)
    {
        var next = plot.IsPond ? inside.Clone() : plot.Clone();
        next.Interior = plot.Interior;
        if (plot.IsPond)
        {
            next.RoomCells = PlotProfile.NoRoom;
        }
        else if (plot.Pond is { } pond)
        {
            next.Pond = inside.Clone();
            next.Pond.RoomCells = pond.RoomCells;
        }
        else
        {
            next.Layout = inside.Layout?.Clone();
            next.PadMaterial = inside.PadMaterial;
            if (plain) next.PadFoundationMaterial = inside.PadFoundationMaterial;
            var isInside = InsideParts(plot);
            for (int i = 0, k = 0; i < isInside.Length && k < inside.PerimeterBoxes.Count; i++)
                if (isInside[i]) next.PerimeterBoxes[i] = inside.PerimeterBoxes[k++];
        }
        return next;
    }

    /// <summary>Puts something into a plot, instead of what lies there.</summary>
    /// <param name="plain">The plot has no edge. A pond is all there is of it then.</param>
    private static PlotProfile Together(bool plain, PlotProfile plot, Look look, PlotProfile inside)
    {
        PlotProfile next;
        if (plain && inside.IsPond)
        {
            next = inside.Clone();
            next.RoomCells = PlotProfile.NoRoom;
        }
        else if (inside.IsPond)
        {
            var pond = inside.Clone();
            pond.RoomCells = plot.Pond?.RoomCells ?? PlotProfile.UsualRoomCells;
            next = plot.With(plot.FallbackMaterial, plot.PadMaterial, plot.PadFoundationMaterial, plot.StepMaterial, PartsWhere(plot, inside: false), pond, null);
        }
        else
        {
            next = plot.With(plain ? inside.FallbackMaterial : plot.FallbackMaterial, look.Variant.IsSame ? plot.PadMaterial : inside.EffectivePadMaterial,
                plain ? inside.PadFoundationMaterial : plot.PadFoundationMaterial, plot.StepMaterial, [.. inside.PerimeterBoxes, .. PartsWhere(plot, inside: false)], null,
                inside.Layout?.Clone());
        }
        next.Interior = look.Style.NameWith(look.Variant);
        return next;
    }

    /// <summary>A plot as its style and what lies in it come, or as the player saved them.</summary>
    private PlotProfile AsItComes(PlannerClientConfig s, Look edge, Look inside, Func<byte, bool> isAllowed)
    {
        var fallback = (byte)Math.Clamp(s.SelectedMaterial, 0, 255);
        return Together(s, edge, Resolved(PlannerTool.Plots, edge.Style, edge.Variant, isAllowed, fallback).Plot!,
            inside, Resolved(PlannerTool.Interiors, inside.Style, inside.Variant, isAllowed, fallback, FloorIn(edge)).Plot!);
    }

    private PlotProfile Together(PlannerClientConfig s, Look edge, PlotProfile plot, Look inside, PlotProfile lies)
    {
        if (IsPlain(edge) || InsideNamed(s, plot.Interior, edge) is not { } own || new Look(own.Style, own.Variant) != inside) return Together(IsPlain(edge), plot, inside, lies);
        // It is what the style comes with: the sizes that it was saved with stay.
        var made = plot.Clone();
        if (made.Pond is { } pond && inside.Variant.IsSame) made.Pond = InMaterials(pond, lies);
        if (made.Layout is { } layout && lies.Layout is { } its && inside.Variant.IsSame) made.Layout = layout.In(fill => its[fill]);
        return made;
    }

    /// <summary>The style of a plot with what lies in the one in hand.</summary>
    private StyleChoice WithInside(PlannerClientConfig s, StyleChoice edge)
    {
        var look = new Look(edge.Style, edge.Variant);
        if (InsideNamed(s, ActiveName(s, PlannerTool.Interiors), look) is not { } found) return edge;
        var inside = ChoiceOf(s, PlannerTool.Interiors, found.Style, found.Variant);
        if (_together is { } had && ReferenceEquals(had.Edge, edge) && ReferenceEquals(had.Inside, inside)) return had.Both;
        var both = edge with { Plot = Together(s, look, edge.Plot!, new(found.Style, found.Variant), inside.Plot!), Inside = inside };
        _together = (edge, inside, both);
        return both;
    }

    /// <summary>The same parts and sizes in the blocks of another plot. A part that the other one doesn't have goes by its kind.</summary>
    /// <param name="edge">What belongs to the style gets them.</param>
    /// <param name="inside">What lies in it gets them: the floor and what is on it, or the pond.</param>
    /// <param name="fills">The blocks for what is laid out, where the other plot has only a floor.</param>
    private PlotProfile InMaterials(PlotProfile plot, PlotProfile other, bool edge = true, bool inside = true, Func<Fill, byte>? fills = null)
    {
        var parts = InMaterials(plot.PerimeterBoxes, other.PerimeterBoxes);
        var isInside = InsideParts(plot);
        for (var i = 0; i < parts.Count; i++)
            if (!(isInside[i] ? inside : edge)) parts[i] = plot.PerimeterBoxes[i];
        var pond = plot.Pond is { } lies ? inside && other.Pond is { } its ? InMaterials(lies, its) : lies.Clone() : null;
        if (other.Layout is { } blocks) fills = fill => blocks[fill];
        var layout = plot.Layout is { } laid ? inside && fills is not null ? laid.In(fills) : laid.Clone() : null;
        var floor = plot.IsPond || plot.Pond is not null ? edge : inside;
        var made = plot.With(edge ? other.FallbackMaterial : plot.FallbackMaterial, floor ? other.PadMaterial : edge ? plot.EffectivePadMaterial : plot.PadMaterial,
            edge ? other.PadFoundationMaterial : plot.PadFoundationMaterial, edge ? other.StepMaterial : plot.StepMaterial, parts, pond, layout);
        if (NeedsRampMaterial(made)) made.StepMaterial = RampMaterial();
        return made;
    }

    // ---- choosing ----

    /// <summary>Whether what lies in a plot is only what its style comes with, so that another style brings its own.</summary>
    private bool IsUsual(PlannerClientConfig s, Look? edge, Look inside)
    {
        if (edge is not { } look) return inside.Variant.IsSame && inside.Style.Name == PlotProfile.Plain;
        if (IsPlain(look.Style)) return IsFloor(inside.Style) && inside.Style.Name == PlotProfile.Plain;
        return ChoiceOf(s, PlannerTool.Plots, look.Style, look.Variant).Plot is { } plot && InsideNamed(s, plot.Interior, look) is { } own &&
            new Look(own.Style, own.Variant) == inside;
    }

    /// <summary>Gives a plot another style. A pond that the player put into it stays, with its sizes.</summary>
    private void UsePlotStyle(PlannerClientConfig s, StyleChoice to)
    {
        var now = PlotProfile.FromConfig(s);
        var was = EdgeInHand(s);
        var edge = new Look(to.Style, to.Variant);
        var plain = IsPlain(edge);
        var own = InsideNamed(s, to.Plot!.Interior, edge);
        // A saved style has what lay in it when it was saved, unless that was only its floor.
        var brings = to.Style is PlayerStyle && !(own is { } o && o.Style.Name == PlotProfile.Plain && IsFloor(o.Style) && o.Variant.IsSame);

        PlotProfile Made(Look inside, out PlotProfile lies)
        {
            lies = Resolved(PlannerTool.Interiors, inside.Style, inside.Variant, IsMaterialAllowed, (byte)Math.Clamp(s.SelectedMaterial, 0, 255), FloorIn(edge)).Plot!;
            return Together(s, edge, to.Plot, inside, lies);
        }

        PlotProfile made;
        if (!brings && InsideNamed(s, now.Interior, was) is { } had && (!IsUsual(s, was, new(had.Style, had.Variant)) || HasOwnLayout(s, was, now)))
        {
            // The style may take the biome of the pond over, or the pond that of the style.
            var variant = had.Variant;
            if (plain) variant = variant.IsSame ? FirstInside(s, had.Style, edge, was?.Variant) : variant;
            else if (variant.IsSame || (IsPlain(was) && variant.IsBiome)) variant = SameFor(edge);
            made = Made(new(had.Style, variant), out var lies);
            if (InsideOf(now, plain: false) is var before && (lies.IsPond ? before.IsPond : before.Layout is not null))
            {
                var stays = ReferenceEquals(variant, had.Variant);
                if (!stays) before = InMaterials(before, lies, fills: lies.IsPond ? null : FillsOf(s, new(had.Style, variant), edge, lies, before.Layout!.Floor));
                if (lies.IsPond) made = WithInside(made, before, plain);
                else made.Layout = before.Layout!.Clone();
                if (made.Pond is { } inIt && now.Pond is { } its) inIt.RoomCells = its.RoomCells;
                if (stays || now.Interior.Length == had.Length) made.Interior += now.Interior[had.Length..];
                else if (Difference(new(PlannerTool.Interiors, null, before), new(had.Style, variant, null, lies)) is { } what)
                    made.Interior = Names.Cut($"{made.Interior}, {what}", MaxFullName);
            }
        }
        else if (plain && BuiltInStyle(PlannerTool.Interiors, PlotProfile.Plain) is { } floor)
        {
            made = Made(new(floor, FirstInside(s, floor, edge, was?.Variant)), out _);
        }
        else
        {
            made = own is { } comes ? Made(new(comes.Style, comes.Variant), out _) : to.Plot.Clone();
        }
        ApplyPlotProfileChange(s, made, immediatePreview: true, presetName: to.FullName);
    }

    /// <summary>Puts something else into the plot in hand. Its edge stays as it is.</summary>
    private void UseInside(PlannerClientConfig s, StyleChoice to)
    {
        var now = PlotProfile.FromConfig(s);
        var edge = EdgeInHand(s);
        var plain = now.IsPond || IsBare(now, edge);
        var plot = now;
        if (now.IsPond)
        {
            var none = BuiltInStyle(PlannerTool.Plots, PlotProfile.Plain)!;
            plot = ChoiceOf(s, PlannerTool.Plots, none, none.Variants[0]).Plot!;
        }
        else if (!plain && now.Pond is null && edge is { } look && (now.Layout is not null || InsideNamed(s, now.Interior, edge) is { Variant.IsSame: false }))
        {
            // The floor goes with what lay there.
            plot = now.Clone();
            plot.Layout = null;
            plot.PadMaterial = ChoiceOf(s, PlannerTool.Plots, look.Style, look.Variant).Plot!.PadMaterial;
        }
        var made = Together(plain, plot, new(to.Style, to.Variant), to.Plot!);
        ApplyPlotProfileChange(s, made, immediatePreview: true, presetName: made.IsPond || now.IsPond ? PlotProfile.Plain : null);
    }

    /// <summary>What the plot in hand is made of in another variant of its style. What lies in it follows if it is the same as the style.</summary>
    private PlotProfile InVariant(PlannerClientConfig s, PlotProfile now, StyleChoice to)
    {
        var edge = new Look(to.Style, to.Variant);
        var next = Made();
        if (now.Walk is { } walk) next.Walk = WalkIn(s, walk, edge, to.Plot);
        return next;

        PlotProfile Made()
        {
            if (InsideNamed(s, now.Interior, EdgeInHand(s)) is not { } lies) return InMaterials(now, to.Plot!, inside: false);
            var same = lies.Variant.IsSame;
            var look = new Look(lies.Style, same ? SameFor(edge) : lies.Variant);
            var made = AsItComes(s, edge, look, IsMaterialAllowed);
            return InMaterials(now, made, edge: true, inside: same, fills: now.Layout is { } laid ? FillsOf(s, look, edge, made, laid.Floor) : null);
        }
    }

    // ---- the Details page ----

    private bool _showsPond; // of a plot with a pond in it, the pond

    /// <summary>What the Details page works on. A pond in a plot has a cross-section and parts of its own.</summary>
    private PlannerTool EditTool(PlannerClientConfig s) =>
        _tool == PlannerTool.Plots && (_tab == PlannerTab.Interior || (PlotProfile.FromConfig(s) is var plot && (plot.IsPond || (plot.Pond is not null && _showsPond)))) ? PlannerTool.Interiors : _tool;

    /// <summary>What it is called that the page works on.</summary>
    private static string NounFor(Draft d) => d.Tool != PlannerTool.Interiors ? ToolNoun(d.Tool) : d.Plot is { IsPond: true } ? "Pond" : d.Plot is { Layout: not null } ? "Interior" : "Floor";

    /// <summary>What lies in a plot, in a few words for the lists.</summary>
    private static string InsideText(PlotProfile inside)
    {
        if (inside.IsPond) return AcrossText(null, inside);
        if (inside.Layout is { } layout) return layout.InWords();
        return inside.PerimeterBoxes is [var first, ..] ? $"{first.Name}, {first.WidthMetres:0.#} m wide" : "Only the floor";
    }

    /// <summary>The pond doesn't fit into the plot that is being changed.</summary>
    private bool PondHasNoRoom() =>
        _edited is PlannedPlot { Profile.Pond: not null } plot && _plots.IndexOf(plot) is >= 0 and var at && _plotFootprint.Columns is { Count: > 0 } columns &&
        columns.Values.Any(c => c.PlotIndex == at) && !columns.Values.Any(c => c.PlotIndex == at && c.Inner);
}
