using System.Numerics;
using Kiln;

namespace CityPlanner;

/// <summary>The Interior page: what lies inside a plot, put together from pieces. The interiors and saving one on the left, the plot from
/// above in the middle, and the pieces with their options on the right. Sizes are in <see cref="GameLook"/>'s units.</summary>
internal sealed partial class PlannerMode
{
    /// <summary>The plot that the page shows the interior on.</summary>
    private enum TryShape : byte { ThisPlot, Rectangle, LShape, CutCorners }

    /// <param name="Number">What the dragging changes. Null: the place of the piece.</param>
    /// <param name="From">Where it was pressed, in cells.</param>
    /// <param name="Anchor">What stays where it is, and how far it is from there to the edge.</param>
    private sealed record PieceDrag(int Piece, PieceNumber? Number, int Start, Vector2 From, Vector2 Anchor, Vector2 Half, bool Again)
    {
        public bool Moved { get; set; }
    }

    private const int FloorPiece = -1, NoPiece = -2;

    private readonly PlotPictures _pictures = new();
    private PlotPicture? _shownPicture; // the last one that was on the screen for sure
    private int _piece = FloorPiece; // the one that is selected
    private PieceDrag? _pieceDrag;
    private (Vector2 At, int Piece) _pieceClicked = (new(float.NaN), NoPiece); // the last click, and what it chose
    private bool _showsOtherPlots;   // instead of the materials
    private bool _hidesRoofs;        // in the picture
    private TryShape _tryShape;
    private int _tryWidth = 26, _tryDepth = 18; // in metres
    private int _tryGates = 0b0101;  // one bit for each side: south, east, north, west
    private float _piecesHeight;     // of what the right side holds, in the last frame
    private float _thumbsWidth;      // of the pictures on the left, less when they have a scroll bar
    private readonly List<(PlotPicture Of, int Piece, List<Vector4> Lines)> _outlines = [];

    /// <summary>The pieces to add: a name that fits its button, and what it is.</summary>
    private static readonly (PieceKind Kind, string Label, string Tip)[] AddablePieces =
    [
        (PieceKind.Gates, "Gate Paths", "Paths from every gate to the middle, or to the building site"),
        (PieceKind.Cross, "Cross", "Two paths or ditches that cross in the middle"),
        (PieceKind.Ring, "Ring", "A path or a ditch all the way round"),
        (PieceKind.Border, "Border", "Along the edge: a hedge, a bed, a low wall or a path"),
        (PieceKind.Plaza, "Plaza", "An open place in the middle, square or round"),
        (PieceKind.Beds, "Beds", "Fills what is left between the paths"),
        (PieceKind.Rows, "Rows", "Rows of farm soil, flowers or hedges between the paths"),
        (PieceKind.Edging, "Edging", "A low edge around all beds"),
        (PieceKind.Corners, "Corners", "A bed in every corner"),
        (PieceKind.Water, "Water", "A pond, a bathing pool or a basin"),
        (PieceKind.Planter, "Raised Bed", "A bed with an edge that stands on the floor"),
        (PieceKind.Graves, "Graves", "Rows of graves, each with a stone"),
        (PieceKind.Roof, "Building", "A roof on posts, arches or walls. Other pieces can lie under it."),
        (PieceKind.Pergola, "Pergola", "Beams with leaves over the paths"),
        (PieceKind.Site, "Site", "Level ground for your own building. Everything else goes around it."),
    ];

    private static string GroupName(PlotGroup group) => group == PlotGroup.Castles ? "Castles and temples" : group.ToString();

    private void DrawInteriorPage(PlannerClientConfig s, bool creative)
    {
        if (_tool != PlannerTool.Plots)
        {
            // Another tool was chosen, and roads have nothing inside.
            OpenTab(DetailsTabOf(_tool));
            DrawDetailsPage(s, creative);
            return;
        }
        KeepForUndo(s);
        const float midX = 428;
        var rightX = _w - 24 - RightW - 36;
        var midW = rightX - 12 - midX;
        var lowH = Math.Clamp((_bottom - PanelTop) * 0.33f, 306, 380) + BiomeRowH;
        DrawInteriorsPanel(s);

        var plot = PlotProfile.FromConfig(s);
        var isPond = plot.IsPond || plot.Pond is not null;
        var layout = LayoutIn(s, plot);
        if (_piece >= layout.Pieces.Count) _piece = layout.Pieces.Count - 1;
        if (isPond) _piece = 0;
        _piece = Math.Max(FloorPiece, _piece);
        var d = DraftOf(s, PlannerTool.Interiors);
        FollowPiece(d, layout, isPond);

        var midH = _bottom - PanelTop - lowH - 12;
        var picture = DrawFromAbovePanel(s, plot, layout, isPond, midX, PanelTop, midW, midH);
        DrawPiecesPanel(s, d, layout, isPond, picture, rightX, PanelTop, RightW + 48, _bottom - PanelTop);

        string[] both = ["Materials", "Other Plots"];
        float lowY = _bottom - lowH, bothW = _g.SegmentWidth(both);
        if (_showsOtherPlots) DrawOtherPlots(plot, layout, isPond, midX, lowY, midW, lowH);
        else DrawMaterialsPanel(s, d, midX, lowY, midW, lowH, creative, lead: bothW + 18);
        _g.Group = (int)PadPanel.Materials;
        var show = _g.Segment("I.low", midX + 24, lowY + 22, 36, both, _showsOtherPlots ? 1 : 0, tip: "Its materials, or how it looks on other plots");
        if (show >= 0) _showsOtherPlots = show == 1;
    }

    /// <summary>The selected part, whose material is shown, is one of the selected piece.</summary>
    private void FollowPiece(Draft d, InteriorLayout layout, bool isPond)
    {
        _alsoParts.Clear();
        _partTool = PlannerTool.Interiors;
        var parts = PartsOfPiece(d, layout, isPond, _piece);
        if (!parts.Contains(_part)) ChoosePart(parts[0], add: false);
    }

    // ---- what lies in the plot, as pieces ----

    private static Fill FillFor(Use use) => use switch
    {
        Use.Road => Fill.Path,
        Use.Soil => Fill.Soil,
        Use.Grass => Fill.Lawn,
        Use.Flowers => Fill.Bed,
        Use.Field => Fill.Crop,
        Use.Moss => Fill.Moss,
        _ => Fill.Tiles,
    };

    /// <summary>The block that a look has for each fill, also one that has only a floor.</summary>
    /// <param name="made">The interior in that look.</param>
    /// <param name="floor">What the floor is now.</param>
    private Func<Fill, byte> FillsOf(PlannerClientConfig s, Look look, Look? edge, PlotProfile made, Fill floor, Func<byte, bool>? isAllowed = null)
    {
        if (made.Layout is { } its) return fill => its[fill];
        // A lawn or a wooden floor says nothing about paths and hedges: they are those of a garden.
        var garden = BuiltInStyle(PlannerTool.Interiors, UsualGarden)!;
        var variant = look.Variant.IsSame ? look.Variant : Array.Find(garden.Variants, v => v.Name == look.Variant.Name) ?? garden.Variants[0];
        var laid = Resolved(PlannerTool.Interiors, garden, variant, isAllowed ?? IsMaterialAllowed, (byte)Math.Clamp(s.SelectedMaterial, 0, 255), FloorIn(edge)).Plot!.Layout!;
        var isUsual = look.Variant is { IsSame: false, IsBiome: false } || FillFor(FloorIn(edge).Use) == floor;
        var block = made.EffectivePadMaterial;
        return fill => fill == floor && isUsual ? block : laid[fill];
    }

    private const string UsualGarden = "Cross Garden";

    /// <summary>The plain floor, in the materials that come nearest to those of what lies in a plot.</summary>
    private Look PlainFloor(PlannerClientConfig s, PlotProfile plot, Look? edge)
    {
        var plain = BuiltInStyle(PlannerTool.Interiors, PlotProfile.Plain)!;
        var now = InsideNamed(s, plot.Interior, edge);
        if (now is { } its && ReferenceEquals(its.Style, plain)) return new(plain, its.Variant);
        return new(plain, now is { Variant: { IsSame: true } same } ? same : BiomeOf(plain, now?.Variant) ?? (plot.IsPond || IsPlain(edge) ? plain.Variants[0] : SameFor(edge)));
    }

    /// <summary>What lies in a plot as pieces on a floor, whatever it is kept as.</summary>
    private InteriorLayout LayoutIn(PlannerClientConfig s, PlotProfile plot)
    {
        if (plot.Layout is { } laid) return laid;
        var edge = EdgeInHand(s);
        var look = PlainFloor(s, plot, edge);
        var floor = look.Variant is { IsSame: false, IsBiome: false } own ? own.Name switch { "Paved" => Fill.Path, "Timber" => Fill.Tiles, _ => Fill.Lawn } : FillFor(FloorIn(edge).Use);
        var on = plot.IsPond ? ChoiceOf(s, PlannerTool.Interiors, look.Style, look.Variant).Plot! : plot;
        var made = new InteriorLayout(floor, []).In(FillsOf(s, look, edge, on, floor));
        if ((plot.Pond ?? plot) is { IsPond: true } pond)
        {
            made.Pieces.Add(PieceFrom(pond, made));
            return made;
        }
        foreach (var part in PartsWhere(plot, inside: true))
        {
            var border = new InteriorPiece(PieceKind.Border) { Fill = Fill.Bed, [PieceNumber.Edge] = -part.MaxX, [PieceNumber.Width] = part.WidthCells };
            made[Fill.Bed] = plot.EffectivePerimeterMaterial(part);
            made.Pieces.Add(border);
        }
        return made;
    }

    /// <summary>A pond as a piece that fills the plot, and its blocks.</summary>
    private static InteriorPiece PieceFrom(PlotProfile pond, InteriorLayout into)
    {
        var made = new InteriorPiece(PieceKind.Water)
        {
            Water = pond.IsLevelPool ? WaterKind.Pool : pond.PerimeterBoxes.Count > 0 ? WaterKind.Garden : WaterKind.Natural,
            [PieceNumber.Size] = 100, [PieceNumber.Depth] = pond.PondDepthCells, [PieceNumber.Uneven] = pond.Uneven,
            [PieceNumber.Around] = Math.Max(0, (int)MathF.Ceiling(pond.MaxOuterCells) - 1),
        };
        into[Fill.PondBed] = pond.EffectivePadMaterial;
        into[Fill.Shore] = pond.EffectiveFoundationMaterial;
        foreach (var part in pond.PerimeterBoxes)
            if (!part.IsFluidOrAir)
                into[part.Kind switch { RoadBoxKind.Curb => Fill.Edging, RoadBoxKind.Sidewalk => Fill.Path, RoadBoxKind.Wall => Fill.Wall, RoadBoxKind.Median => Fill.Hedge, _ => Fill.Bed }] = pond.EffectivePerimeterMaterial(part);
        return made;
    }

    /// <summary>Whether the pieces in a plot are the player's own, and not those that its style comes with.</summary>
    private bool HasOwnLayout(PlannerClientConfig s, Look? edge, PlotProfile plot) => plot.Layout is { } layout &&
        LayoutDifference(layout, edge is { } look ? ChoiceOf(s, PlannerTool.Plots, look.Style, look.Variant).Plot?.Layout : null) is not null;

    /// <summary>Puts these pieces into the plot in hand. A flower border or a pond becomes a plain floor with pieces on it.</summary>
    private void ApplyLayout(PlannerClientConfig s, InteriorLayout layout, bool immediate = true)
    {
        var plot = PlotProfile.FromConfig(s);
        if (plot.Layout is null)
        {
            var edge = EdgeInHand(s);
            var look = PlainFloor(s, plot, edge);
            var floor = ChoiceOf(s, PlannerTool.Interiors, look.Style, look.Variant).Plot!;
            var isPlain = plot.IsPond || IsBare(plot, edge);
            if (plot.IsPond)
            {
                var none = BuiltInStyle(PlannerTool.Plots, PlotProfile.Plain)!;
                plot = ChoiceOf(s, PlannerTool.Plots, none, none.Variants[0]).Plot!;
                s.ActivePlotPreset = none.Name;
            }
            plot = Together(isPlain, plot, look, floor);
            plot.SaveToConfig(s);
        }
        var inside = InsideOf(plot, IsBare(plot, EdgeInHand(s)));
        inside.Layout = layout;
        // Nothing is left on a floor that had nothing on it: then it is only that floor again.
        if (layout.Pieces.Count == 0 && StyleBehind(s, PlannerTool.Interiors, plot.Interior) is { Plot.Layout: null })
        {
            var bare = plot.Clone();
            bare.Layout = null;
            if (LayoutIn(s, bare).Floor == layout.Floor)
            {
                inside.Layout = null;
                inside.PadMaterial = layout[layout.Floor];
            }
        }
        ApplyDraft(s, new(PlannerTool.Interiors, null, inside), immediate);
    }

    /// <summary>The parts with a material that belong to a piece, or to the floor.</summary>
    private static List<int> PartsOfPiece(Draft d, InteriorLayout layout, bool isPond, int piece)
    {
        if (isPond) return [.. PartsOf(d).Where(part => MaterialOfPart(d, part) is not null)];
        if (d.Plot!.Layout is null) return [piece < 0 ? PartPad : Math.Min(piece, d.Parts.Count - 1)];
        if (piece < 0) return [PartFills - (int)layout.Floor];
        return [.. layout.Pieces[piece].Uses.Where(fill => fill is not (Fill.None or Fill.Water)).Distinct().Select(fill => PartFills - (int)fill)];
    }

    // ---- adding and changing pieces ----

    /// <summary>Where a new piece goes among the others: paths over the borders, beds beside the paths, and water on top.</summary>
    private static int RankOf(PieceKind kind) => kind switch
    {
        PieceKind.Site => 0,
        PieceKind.Border => 1,
        PieceKind.Gates or PieceKind.Cross or PieceKind.Ring => 2,
        PieceKind.Corners => 3,
        PieceKind.Beds or PieceKind.Rows or PieceKind.Graves => 4,
        PieceKind.Edging => 5,
        PieceKind.Plaza => 6,
        PieceKind.Roof => 8,
        PieceKind.Pergola => 9,
        _ => 7,
    };

    private void AddPiece(PlannerClientConfig s, InteriorLayout layout, PieceKind kind)
    {
        var made = new InteriorPiece(kind);
        // As wide as the paths that are there.
        if (kind is PieceKind.Gates or PieceKind.Cross or PieceKind.Ring && layout.Pieces.Find(p => p.Kind is PieceKind.Gates or PieceKind.Cross && p.Fill != Fill.Water) is { } path)
        {
            made[PieceNumber.Width] = path[PieceNumber.Width];
            made.Fill = path.Fill;
        }
        // The middle is taken.
        if (kind is PieceKind.Water or PieceKind.Planter && layout.Pieces.Exists(p => !p.Hidden && p.Rules.HasPlace && p.Place == PiecePlace.Middle))
        {
            made.Place = PiecePlace.Corners;
            made[PieceNumber.Size] = 20;
        }
        // A pond or a raised bed that is selected gets the roof, and so does a path the pergola.
        if (made.IsOverhead && _piece >= 0 && layout.CanStandOver(made, _piece)) made[PieceNumber.Over] = _piece + 1;
        var at = layout.Pieces.FindLastIndex(p => RankOf(p.Kind) <= RankOf(kind)) + 1;
        layout.Insert(at, made);
        FillBlocks(s, layout, made);
        _piece = at;
        ApplyLayout(s, layout);
    }

    /// <summary>One that was kept by a version without this piece has no blocks for it.</summary>
    private void FillBlocks(PlannerClientConfig s, InteriorLayout layout, InteriorPiece piece)
    {
        if (!piece.Uses.Any(fill => fill != Fill.Water && layout[fill] == 0)) return;
        var plot = PlotProfile.FromConfig(s);
        var edge = EdgeInHand(s);
        var look = PlainFloor(s, plot, edge);
        var fills = FillsOf(s, look, edge, ChoiceOf(s, PlannerTool.Interiors, look.Style, look.Variant).Plot!, layout.Floor);
        foreach (var fill in piece.Uses)
            if (fill != Fill.Water && layout[fill] == 0) layout[fill] = fills(fill);
    }

    private static bool CanAddPiece(InteriorLayout layout, PieceKind kind) =>
        layout.Pieces.Count < InteriorLayout.MaxPieces && !(PieceRules.For(kind).Once && layout.Pieces.Exists(p => p.Kind == kind));

    private void DeletePiece(PlannerClientConfig s)
    {
        _pieceDrag = null;
        var plot = PlotProfile.FromConfig(s);
        var layout = LayoutIn(s, plot);
        if (plot.IsPond || plot.Pond is not null) _piece = 0;
        if (_piece < 0 || _piece >= layout.Pieces.Count)
        {
            Say("The floor is always there. Choose a piece to delete it.");
            return;
        }
        layout.RemoveAt(_piece);
        _piece = Math.Min(_piece, layout.Pieces.Count - 1);
        ApplyLayout(s, layout);
    }

    // ---- left: the interiors ----

    private void DrawInteriorsPanel(PlannerClientConfig s)
    {
        var g = _g;
        g.Group = (int)PadPanel.Left;
        g.Frame(12, PanelTop, 404, _bottom - PanelTop, IsLit(PadPanel.Left, 12, PanelTop, 404, _bottom - PanelTop));
        var d = DraftOf(s, PlannerTool.Interiors);
        var from = StyleBehind(s, PlannerTool.Interiors, ActiveName(s, PlannerTool.Interiors));
        var edge = EdgeInHand(s);
        bool newShape = from is null || ShapeDifference(d, from) is not null, newMaterials = from is not null && MaterialDifference(d, from) is not null;
        var y = PanelTop + 20;
        DrawPicker(s, Picker.Interior, from, LeftX, y, LeftW, newShape ? "Changed" : InsideText(d.Plot!), gold: newShape);
        y += PickerHeight + 2;
        var note = newMaterials ? "Changed" : MissingBlocks(s, PlannerTool.Interiors, from) is > 0 and var missing ? $"{missing} not learned yet" : "";
        var same = note.Length == 0 && from is { Variant.IsSame: true } && edge is not null;
        DrawPicker(s, Picker.InteriorVariant, from, LeftX, y, LeftW, same ? edge!.Value.Variant.Name : note, gold: !same);
        y += PickerHeight + 6;

        var end = DrawSaveBox(s, _bottom - 22) - 12;
        var styles = StylesFor(s, PlannerTool.Interiors);
        var chosen = -1;
        const float gap = 10, headH = 30, nameH = 26;
        if (_thumbsWidth == 0) _thumbsWidth = LeftW - 14;
        float each = (_thumbsWidth - gap) / 2, picH = MathF.Round(each * 0.62f);
        var top = g.BeginScroll("L.interiors", LeftX - 4, y, LeftW + 8, end - y);
        var at = top;

        void Section(string name, Predicate<StyleChoice> isIn)
        {
            var shown = 0;
            for (var i = 0; i < styles.Count; i++)
            {
                var choice = styles[i];
                if (!isIn(choice)) continue;
                if (shown == 0)
                {
                    g.Heading(name, LeftX, at + headH / 2, _thumbsWidth);
                    at += headH;
                }
                var x = LeftX + shown % 2 * (each + gap);
                var ty = at + shown / 2 * (picH + nameH);
                shown++;
                var hit = g.Hit($"L.thumb.{i}", x, ty, each, picH + nameH - 4);
                if (hit.Clicked) chosen = i;
                if (!g.InView(ty, picH + nameH)) continue;
                var on = from is not null && ReferenceEquals(choice.Style, from.Style);
                DrawThumb(s, choice.Plot!, x, ty, each, picH);
                g.Outline(x, ty, each, picH, hit.Focused || on ? GameLook.Gold : hit.Hovered ? GameLook.Ink : GameLook.Divider, on || hit.Focused ? 2 : 1);
                g.Text(choice.Name, x + 2, ty + picH + 11, 16, on ? GameLook.Gold : hit.Hovered ? GameLook.Ink : GameLook.Sub, bold: on, maxW: each - 4);
            }
            at += (shown + 1) / 2 * (picH + nameH);
        }
        Section("Your interiors", c => c.Saved);
        foreach (var group in Enum.GetValues<PlotGroup>()) Section(GroupName(group), c => c.Style is PlotStyle style && style.Group == group);
        _thumbsWidth = at - top > end - y ? LeftW - 14 : LeftW;
        g.EndScroll(at);
        if (chosen >= 0)
        {
            _piece = FloorPiece;
            UseStyle(s, PlannerTool.Interiors, styles[chosen]);
        }
    }

    /// <summary>What an interior depends on for its picture: not its materials.</summary>
    private static string ShapeOf(PlotProfile inside)
    {
        var parts = string.Join(' ', inside.PerimeterBoxes.Select(b => $"{(int)b.Kind},{b.MinX},{b.MaxX},{b.MinY},{b.MaxY}"));
        return inside.Layout is { } layout ? $"{(int)layout.Floor}/{string.Join('+', layout.Pieces.Select(p => p.Format()))}"
            : $"{inside.ElevationOffsetCells} {inside.ShoreCells} {inside.WaterDownCells} {inside.Uneven} {inside.Straight} {parts}";
    }

    /// <summary>An interior from above, on a plot without an edge that has a gate on each side.</summary>
    private void DrawThumb(PlannerClientConfig s, PlotProfile inside, float x, float y, float w, float h)
    {
        var g = _g;
        const float aspect = 1.6f, wide = 170;
        PlannedPlot Plot()
        {
            var none = BuiltInStyle(PlannerTool.Plots, PlotProfile.Plain)!;
            var plain = ChoiceOf(s, PlannerTool.Plots, none, none.Variants[0]).Plot!.Clone();
            plain.GateWidthCells = 4;
            var both = Together(plain: false, plain, new(none, SameAsUnknown), inside);
            return OnTrial(both, TryShape.Rectangle, 26, 16, 0b1111);
        }
        g.Rect(x, y, w, h, GameLook.Page);
        if (_pictures.Get(g.Ui, $"small {MathF.Round(wide * g.K)} {ShapeOf(inside)}", Plot, wide * g.K, aspect, small: true, RoofView.Solid) is not { Image: { } image } made) return;
        // As much of it as fits the place, from its middle.
        var has = made.Width / (float)made.Depth;
        float cutX = has > w / h ? (1 - w / h / has) / 2 : 0, cutY = has < w / h ? (1 - has / (w / h)) / 2 : 0;
        g.Picture(image, x, y, w, h, (cutX, cutY, 1 - cutX, 1 - cutY));
    }

    // ---- middle: the plot from above ----

    /// <summary>A plot to try an interior on.</summary>
    /// <param name="gates">One bit for each side: south, east, north, west.</param>
    private static PlannedPlot OnTrial(PlotProfile profile, TryShape kind, int widthMetres, int depthMetres, int gates)
    {
        int w = widthMetres * 2, h = depthMetres * 2, c = Math.Min(w, h) / 4;
        List<RoadPoint> points = kind switch
        {
            TryShape.LShape => [new(0, 0), new(w, 0), new(w, h / 2), new(w / 2, h / 2), new(w / 2, h), new(0, h)],
            TryShape.CutCorners => [new(c, 0), new(w - c, 0), new(w, c), new(w, h - c), new(w - c, h), new(c, h), new(0, h - c), new(0, c)],
            _ => [new(0, 0), new(w, 0), new(w, h), new(0, h)],
        };
        List<PlotGate> at = [];
        for (var side = 0; side < 4; side++)
            if ((gates >> side & 1) != 0) at.Add(new PlotGate(EdgeOf(kind, side), 0.5f));
        return new PlannedPlot(profile, new PlotShape(kind == TryShape.Rectangle, points, at));
    }

    /// <summary>The edge of a trial plot that is its south, east, north or west side.</summary>
    private static int EdgeOf(TryShape kind, int side) => kind switch
    {
        TryShape.LShape => side < 2 ? side : side + 2,
        TryShape.CutCorners => side * 2,
        _ => side,
    };

    /// <summary>The plot in hand with these pieces in it, for a picture.</summary>
    private static PlotProfile Shown(PlotProfile plot, InteriorLayout layout, bool isPond)
    {
        if (plot.IsPond) return plot;
        if (!isPond) return plot.With(plot.FallbackMaterial, plot.PadMaterial, plot.PadFoundationMaterial, plot.StepMaterial, plot.Layout is null ? PartsWhere(plot, inside: false) : plot.PerimeterBoxes, null, layout);
        return plot;
    }

    private PlotPicture PictureOf(PlannedPlot plot, float w, float h, bool rough)
    {
        var wide = w * _g.K * (rough ? 0.5f : 1);
        var key = $"{(int)wide} {(int)(h * _g.K)} {string.Join(' ', plot.Shape.Points.Select(p => $"{p.CellX},{p.CellZ}"))} {plot.Shape.FormatGates()} {plot.Profile.FormatData(named: false)}";
        return _pictures.Get(_g.Ui, key, () => plot, wide, w / h, small: false, _hidesRoofs ? RoofView.Hidden : RoofView.Through)!;
    }

    private PlotPicture DrawFromAbovePanel(PlannerClientConfig s, PlotProfile plot, InteriorLayout layout, bool isPond, float x, float y, float w, float h)
    {
        var g = _g;
        g.Group = (int)PadPanel.Bar;
        g.Frame(x, y, w, h, IsLit(PadPanel.Middle, x, y, w, h));
        float ix = x + 24, iw = w - 48;
        var at = ix + g.Text("FROM ABOVE", ix, y + 41, 27, GameLook.Ink, bold: true) + 18;

        // ---- the plot it is shown on ----
        var here = _edited as PlannedPlot;
        if (here is null && _tryShape == TryShape.ThisPlot) _tryShape = TryShape.Rectangle;
        string[] shapes = here is null ? ["Rectangle", "L-Shape", "Cut Corners"] : ["This Plot", "Rectangle", "L-Shape", "Cut Corners"];
        var first = here is null ? 1 : 0;
        var shape = g.Segment("I.shape", at, y + 24, 36, shapes, (int)_tryShape - first, tip: "The plot it is shown on");
        if (shape >= 0) _tryShape = (TryShape)(shape + first);
        var isTrial = _tryShape != TryShape.ThisPlot || here is null;
        if (isTrial)
        {
            const float each = 146;
            var deep = g.Stepper("I.depth", ix + iw - each, y + 24, each, 36, $"{_tryDepth} m", _tryDepth > MinTry, _tryDepth < MaxTry, tip: "From south to north");
            var wide = g.Stepper("I.width", ix + iw - each * 2 - 26, y + 24, each, 36, $"{_tryWidth} m", _tryWidth > MinTry, _tryWidth < MaxTry, tip: "From west to east");
            g.Text("\u00d7", ix + iw - each - 13, y + 41, 20, GameLook.Sub, align: 0.5f);
            _tryDepth = TryStep(_tryDepth, deep);
            _tryWidth = TryStep(_tryWidth, wide);
        }

        const float addH = 40, addGap = 7;
        var addY = y + h - 20 - addH * 2 - addGap;
        float picY = y + 74, picH = addY - 42 - picY;
        var profile = Shown(plot, layout, isPond);
        var shown = isTrial ? OnTrial(profile, _tryShape, _tryWidth, _tryDepth, _tryGates) : new PlannedPlot(profile, here!.Shape.Clone());
        var picture = PictureOf(shown, iw, picH, rough: _pieceDrag is { Moved: true });
        DrawFromAbove(s, shown, picture, layout, isPond, isTrial, ix, picY, iw, picH);

        // ---- what found no room ----
        var pts = shown.Shape.Points;
        var size = isTrial ? "" : $"{(pts.Max(p => p.CellX) - pts.Min(p => p.CellX)) * 0.5f:0.#} \u00d7 {(pts.Max(p => p.CellZ) - pts.Min(p => p.CellZ)) * 0.5f:0.#} m. ";
        var noteY = picY + picH + 21;
        if (picture.Plan is { Notes.Count: > 0 } plan) g.Text($"{size}Left out here: {string.Join(", ", plan.Notes.Select(n => NoteText(layout, n)))}", ix, noteY, 17, GameLook.Gold, maxW: iw);
        else if (layout.Pieces.Count == 0) g.Text($"{size}Only the floor so far. Put something on it, or start with an interior from the left.", ix, noteY, 17, GameLook.Sub, maxW: iw);
        else g.Text(isPond && plot.Pond is not null && !picture.Made.Columns.Values.Any(c => c.Inner) ? $"{size}The plot is too small for this pond." : $"{size}Everything fits.", ix, noteY, 17, GameLook.Sub, maxW: iw);

        // ---- adding a piece ----
        const int columns = 8;
        var addW = (iw - (columns - 1) * addGap) / columns;
        for (var i = 0; i < AddablePieces.Length; i++)
        {
            var (kind, label, tip) = AddablePieces[i];
            var can = CanAddPiece(layout, kind);
            float bx = ix + i % columns * (addW + addGap), by = addY + i / columns * (addH + addGap);
            var hit = g.Hit($"I.add.{i}", bx, by, addW, addH, can);
            g.FadeBox(bx, by, addW, addH, GameLook.StepTop, GameLook.StepBottom);
            if (hit.Hovered) g.Rect(bx, by, addW, addH, GameLook.Ink.WithAlpha(hit.Held ? (byte)12 : (byte)32));
            g.Outline(bx, by, addW, addH, GameLook.StepEdge);
            if (hit.Focused) g.FocusRing(bx, by, addW, addH);
            var color = InteriorPicture.Shown(kind == PieceKind.Roof ? Fill.Roof : PieceRules.For(kind).Fills[0]);
            var lw = Math.Min(addW - 30, g.Measure(label, 17));
            var sx = bx + (addW - lw - 21) / 2;
            g.Box(sx, by + 12, 15, 15, can ? color : color.WithAlpha(90), new Color(255, 255, 255, can ? (byte)120 : (byte)50));
            g.Text(label, sx + 21, by + 19, 17, can ? GameLook.ButtonInk : GameLook.ButtonInk.WithAlpha(80), maxW: addW - 30);
            g.Tooltip(can ? tip : layout.Pieces.Count >= InteriorLayout.MaxPieces ? $"An interior can have {InteriorLayout.MaxPieces} pieces" : "There is one already");
            if (hit.Clicked) AddPiece(s, layout, kind);
        }
        if (g.Pad && _padPanel == PadPanel.Bar) g.Outline(ix - 7, addY - 7, iw + 14, addH * 2 + addGap + 14, GameLook.Gold, 2);
        return picture;
    }

    private const int MinTry = 6, MaxTry = 80; // metres

    private static int TryStep(int metres, int by) => Math.Clamp(metres + by * (metres + Math.Min(by, 0) < 40 ? 2 : 4), MinTry, MaxTry);

    /// <summary>"Crop Rows (no room)".</summary>
    private static string NoteText(InteriorLayout layout, (int Piece, string Text) note) =>
        note.Piece < 0 || note.Piece >= layout.Pieces.Count ? note.Text : $"{layout.Pieces[note.Piece].Name} ({note.Text})";

    /// <summary>Which piece shows at a cell.</summary>
    /// <param name="roofs">Whether a roof does.</param>
    private static int PieceAt(PlotPicture picture, int x, int z, bool isPond, bool roofs)
    {
        if (!picture.Made.Columns.TryGetValue((x, z), out var c)) return NoPiece;
        if (isPond) return c.Part == PlotPart.Pond || c.Inner ? 0 : NoPiece;
        if (c.Part == PlotPart.Laid) return (roofs && c.Roof > 0 ? c.Roof : c.Piece) - 1;
        return c is { Part: PlotPart.None, Zone: RoadZone.PlotPad } ? FloorPiece : NoPiece;
    }

    /// <summary>The lines around a piece, in cells: from where to where.</summary>
    private List<Vector4> OutlineOf(PlotPicture picture, int piece, bool isPond)
    {
        var known = _outlines.FindIndex(o => ReferenceEquals(o.Of, picture) && o.Piece == piece);
        if (known >= 0) return _outlines[known].Lines;
        int w = picture.Width, h = picture.Depth;
        var isIn = new bool[(w + 2) * (h + 2)];
        for (var z = 0; z < h; z++)
            for (var x = 0; x < w; x++) isIn[(z + 1) * (w + 2) + x + 1] = PieceAt(picture, picture.X0 + x, picture.Z0 + z, isPond, roofs: !_hidesRoofs) == piece;
        var lines = new List<Vector4>();
        for (var z = 1; z <= h + 1; z++)
            for (int x = 1, from = -1; x <= w + 1; x++)
            {
                var edge = x <= w && isIn[z * (w + 2) + x] != isIn[(z - 1) * (w + 2) + x];
                if (edge && from < 0) from = x;
                if (edge || from < 0) continue;
                lines.Add(new(from - 1, z - 1, x - 1, z - 1));
                from = -1;
            }
        for (var x = 1; x <= w + 1; x++)
            for (int z = 1, from = -1; z <= h + 1; z++)
            {
                var edge = z <= h && isIn[z * (w + 2) + x] != isIn[z * (w + 2) + x - 1];
                if (edge && from < 0) from = z;
                if (edge || from < 0) continue;
                lines.Add(new(x - 1, from - 1, x - 1, z - 1));
                from = -1;
            }
        if (_outlines.Count > 6) _outlines.RemoveAt(0);
        _outlines.Add((picture, piece, lines));
        return lines;
    }

    private void DrawFromAbove(PlannerClientConfig s, PlannedPlot shown, PlotPicture picture, InteriorLayout layout, bool isPond, bool isTrial, float x, float y, float w, float h)
    {
        var g = _g;
        g.Rect(x, y, w, h, GameLook.Page);
        var cell = Math.Min(w / picture.Width, h / picture.Depth);
        float left = x + (w - cell * picture.Width) / 2, bottom = y + (h + cell * picture.Depth) / 2;
        // A new picture shows a frame or more after it is made. Until then the one before it stays, so that a change doesn't blink.
        void Put(PlotPicture it)
        {
            if (it.Image is not { } image) return;
            var each = Math.Min(w / it.Width, h / it.Depth);
            g.Picture(image, x + (w - each * it.Width) / 2, y + (h - each * it.Depth) / 2, each * it.Width, each * it.Depth);
        }
        if (_shownPicture is { } before && before != picture && g.Ui.FrameNumber - before.UsedAt < 8) Put(before);
        if (g.Ui.FrameNumber - picture.MadeAt > 4) _shownPicture = picture;
        Put(picture);
        g.Outline(x, y, w, h, GameLook.Divider);
        Vector2 At(float cx, float cz) => new(left + (cx - picture.X0) * cell, bottom - (cz - picture.Z0) * cell);

        // ---- the gates of a trial plot ----
        var onGate = false;
        for (var side = 0; side < 4; side++)
        {
            var edge = EdgeOf(_tryShape, side);
            if (!isTrial || PlotGeometry.SpotOf(shown.Shape, new PlotGate(edge, 0.5f), shown.Profile) is not { Half: > 0 } spot) continue;
            var p = At(spot.X + 0.5f, spot.Z + 0.5f);
            var hit = g.Hit($"I.gate.{side}", p.X - 15, p.Y - 15, 30, 30);
            var on = (_tryGates >> side & 1) != 0;
            g.Tooltip(on ? "Take this gate away" : "Put a gate here");
            onGate |= hit.Hovered;
            g.Piece(ArtSheet.Diamond, p.X - 11, p.Y - 11, 22, 22, GameLook.FocusInk);
            g.Piece(ArtSheet.Diamond, p.X - 8, p.Y - 8, 16, 16, hit.Hovered || hit.Focused ? GameLook.Gold : on ? GameLook.Info : GameLook.Muted);
            if (hit.Focused) g.FocusRing(p.X - 13, p.Y - 13, 26, 26);
            if (hit.Clicked) _tryGates ^= 1 << side;
        }

        if (!isPond && layout.Pieces.Exists(p => p is { IsOverhead: true, Hidden: false }))
        {
            const float bw = 128, bh = 34;
            float bx = x + w - bw - 8, by = y + 8;
            if (g.Button("I.roofs", bx, by, bw, bh, _hidesRoofs ? "Show Roofs" : "Hide Roofs", size: 16)) _hidesRoofs = !_hidesRoofs;
            g.Tooltip(_hidesRoofs ? "Draws the roofs again" : "Only in this picture, to see what is under them");
            onGate |= PointerIn(bx, by, bw, bh);
        }

        // ---- choosing and dragging ----
        PadOnInterior(s, layout, isPond);
        var hover = NoPiece;
        var over = !g.Inert && !g.Pad && !onGate && PointerIn(x, y, w, h);
        Vector2 pointer = default;
        if (PointerOf(g.Ui) is { } ptr) pointer = new(picture.X0 + (ptr.X / g.K - left) / cell, picture.Z0 + (bottom - ptr.Y / g.K) / cell);
        if (over) hover = PieceAt(picture, (int)MathF.Floor(pointer.X), (int)MathF.Floor(pointer.Y), isPond, roofs: !_hidesRoofs);
        var onEdge = over && !isPond && _pieceDrag is null && _piece >= 0 && DragNumber(layout.Pieces[_piece]) is not null &&
            OutlineOf(picture, _piece, isPond).Exists(line => Distance(pointer - new Vector2(picture.X0, picture.Z0), line) * cell < 7);
        if (over && _pressed && (onEdge || hover != NoPiece))
        {
            // At the same spot as before it stays with what was chosen there, which can lie under something else.
            var again = !isPond && _piece == _pieceClicked.Piece && Vector2.Distance(pointer, _pieceClicked.At) < 1.5f;
            var piece = onEdge || again ? _piece : hover;
            _pieceDrag = StartDrag(layout, picture, piece, onEdge, pointer, again);
            _piece = piece;
        }
        if (_pieceDrag is { } drag)
        {
            if (Vector2.Distance(pointer, drag.From) * cell > 6) drag.Moved = true;
            var held = IsHeld(g.Ui, UiMouseButton.Left);
            if (drag.Moved && !isPond && drag.Piece >= 0 && drag.Piece < layout.Pieces.Count) DragPiece(s, shown, picture, layout, drag, pointer, last: !held);
            if (!held)
            {
                // Once more at the same spot: what is under it, and after the floor what is on top again.
                if (!drag.Moved && drag.Again) _piece = drag.Piece >= 0 ? Under(shown, layout, drag.Piece, pointer) : hover == NoPiece ? drag.Piece : hover;
                _pieceClicked = (drag.Moved ? new(float.NaN) : pointer, _piece);
                _pieceDrag = null;
            }
        }

        void Around(int piece, Color color, float thick)
        {
            foreach (var line in OutlineOf(picture, piece, isPond))
            {
                Vector2 a = At(picture.X0 + line.X, picture.Z0 + line.Y), b = At(picture.X0 + line.Z, picture.Z0 + line.W);
                g.Rect(Math.Min(a.X, b.X) - thick / 2, Math.Min(a.Y, b.Y) - thick / 2, Math.Abs(b.X - a.X) + thick, Math.Abs(b.Y - a.Y) + thick, color);
            }
        }
        if (hover >= 0 && hover != _piece && _pieceDrag is null) Around(hover, GameLook.Ink.WithAlpha(150), 1.5f);
        if (_piece >= 0)
        {
            Around(_piece, GameLook.FocusInk.WithAlpha(190), 5);
            Around(_piece, GameLook.Gold, 2.5f);
        }

        // ---- what it is ----
        var told = _pieceDrag is { Moved: true } moving ? moving.Piece : hover;
        if (told == NoPiece || told >= layout.Pieces.Count || PointerOf(g.Ui) is not { } tip) return;
        var name = told < 0 ? $"Floor, {InteriorLayout.NameOf(layout.Floor)}" : isPond ? "Pond" : PieceText(layout.Pieces[told]) is { Length: > 0 } text ? $"{layout.Pieces[told].Name}, {text}" : layout.Pieces[told].Name;
        var tw = g.Measure(name, 17) + 22;
        float tx = Math.Min(tip.X / g.K + 18, x + w - tw - 6), ty = Math.Min(tip.Y / g.K + 20, y + h - 36);
        g.Note(tx, ty, tw, 30);
        g.Text(name, tx + 11, ty + 14, 17, GameLook.Ink);
    }

    private static float Distance(Vector2 p, Vector4 line)
    {
        Vector2 a = new(line.X, line.Y), b = new(line.Z, line.W);
        return Vector2.Distance(p, Vector2.Clamp(p, Vector2.Min(a, b), Vector2.Max(a, b)));
    }

    /// <summary>The first number of a piece that says something about its size.</summary>
    private static string PieceText(InteriorPiece piece)
    {
        foreach (var setting in piece.SettingsNow)
            if (setting.Number is not PieceNumber.Edge || piece.Kind == PieceKind.Beds) return setting.Text(piece[setting.Number]);
        return "";
    }

    // ---- dragging a piece ----

    /// <summary>What changes when the edge of a piece is dragged.</summary>
    private static PieceNumber? DragNumber(InteriorPiece piece) => piece.Kind switch
    {
        PieceKind.Roof when piece[PieceNumber.Over] > 0 => PieceNumber.Around,
        PieceKind.Plaza or PieceKind.Water or PieceKind.Planter or PieceKind.Site or PieceKind.Roof => PieceNumber.Size,
        PieceKind.Ring => PieceNumber.Edge,
        PieceKind.Border or PieceKind.Cross or PieceKind.Gates => PieceNumber.Width,
        _ => null,
    };

    private PieceDrag StartDrag(InteriorLayout layout, PlotPicture picture, int piece, bool onEdge, Vector2 at, bool again)
    {
        if (piece < 0 || !onEdge || DragNumber(layout.Pieces[piece]) is not { } number || picture.Plan is not { } plan) return new(piece, null, 0, at, default, default, again);
        var p = layout.Pieces[piece];
        Vector2 anchor = new(plan.X0 + plan.MiddleX, plan.Z0 + plan.MiddleZ), half = Vector2.One;
        var boxes = plan.Boxes.FindAll(b => b.Piece == piece);
        if (number is PieceNumber.Size or PieceNumber.Around && boxes.Count > 0)
        {
            Vector2 Middle(FloorBox b) => new(plan.X0 + b.X + b.Width / 2f, plan.Z0 + b.Z + b.Depth / 2f);
            var box = boxes.MinBy(b => Vector2.Distance(Middle(b.Box), at)).Box;
            (anchor, half) = (Middle(box), new(box.Width / 2f, box.Depth / 2f));
            // At a side of the plot it stays there, and gets larger towards the middle.
            var (byX, byZ) = number == PieceNumber.Around ? (0, 0) : p.Place switch { PiecePlace.Top => (0, 1), PiecePlace.Bottom => (0, -1), PiecePlace.Left => (-1, 0), PiecePlace.Right => (1, 0), _ => (0, 0) };
            anchor += new Vector2(byX, byZ) * half;
            half *= new Vector2(1 + Math.Abs(byX), 1 + Math.Abs(byZ));
        }
        return new(piece, number, p[number], at, anchor, half, again);
    }

    private void DragPiece(PlannerClientConfig s, PlannedPlot shown, PlotPicture picture, InteriorLayout layout, PieceDrag drag, Vector2 to, bool last)
    {
        var piece = layout.Pieces[drag.Piece];
        var points = shown.Shape.Points;
        float FromEdge(Vector2 p) => PlotGeometry.NearestEdge(p.X - 0.5f, p.Y - 0.5f, points).Dist;
        float FromAnchor(Vector2 p) => Math.Max(Math.Abs(p.X - drag.Anchor.X) / drag.Half.X, Math.Abs(p.Y - drag.Anchor.Y) / drag.Half.Y);
        float FromLines(Vector2 p) => Math.Min(Math.Abs(p.X - drag.Anchor.X), Math.Abs(p.Y - drag.Anchor.Y));

        var (place, number) = (piece.Place, drag.Number is { } n ? piece[n] : 0);
        if (drag.Number is not { } what)
        {
            if (!piece.Rules.HasPlace || piece[PieceNumber.Over] > 0) return;
            int x0 = points.Min(p => p.CellX), x1 = points.Max(p => p.CellX), z0 = points.Min(p => p.CellZ), z1 = points.Max(p => p.CellZ);
            float u = (to.X - x0) / Math.Max(1, x1 - x0) - 0.5f, v = (to.Y - z0) / Math.Max(1, z1 - z0) - 0.5f;
            piece.Place = Math.Max(Math.Abs(u), Math.Abs(v)) < 0.17f ? PiecePlace.Middle : Math.Abs(u) > Math.Abs(v) ? u < 0 ? PiecePlace.Left : PiecePlace.Right : v > 0 ? PiecePlace.Top : PiecePlace.Bottom;
        }
        else if (what == PieceNumber.Size)
        {
            piece[what] = (int)MathF.Round(drag.Start * FromAnchor(to) / Math.Max(0.2f, FromAnchor(drag.From)) / 5) * 5;
        }
        else if (what == PieceNumber.Around)
        {
            piece[what] = drag.Start + (int)MathF.Round(Math.Max(Math.Abs(to.X - drag.Anchor.X), Math.Abs(to.Y - drag.Anchor.Y)) - Math.Max(Math.Abs(drag.From.X - drag.Anchor.X), Math.Abs(drag.From.Y - drag.Anchor.Y)));
        }
        else if (piece.Kind is PieceKind.Ring or PieceKind.Border)
        {
            piece[what] = drag.Start + (int)MathF.Round(FromEdge(to) - FromEdge(drag.From));
        }
        else
        {
            piece[what] = drag.Start + (int)MathF.Round((FromLines(to) - FromLines(drag.From)) * 2);
        }
        // The last time also when nothing changed, so that the map follows.
        if (last || place != piece.Place || (drag.Number is { } m && number != piece[m])) ApplyLayout(s, layout, immediate: last);
    }

    /// <summary>What shows at a spot when a piece and all that lie over it are taken away.</summary>
    private static int Under(PlannedPlot shown, InteriorLayout layout, int piece, Vector2 at)
    {
        var bare = layout.Clone();
        var roof = layout.Pieces[piece].IsOverhead;
        for (var i = 0; i < bare.Pieces.Count; i++)
            if (bare.Pieces[i].IsOverhead || (!roof && i >= piece)) bare.Pieces[i].Hidden = true;
        var profile = shown.Profile.Clone();
        profile.Layout = bare;
        var made = PlotGeometry.RasterizeMulti([new PlannedPlot(profile, shown.Shape)], (_, _) => 40f);
        return Math.Max(FloorPiece, PieceAt(new PlotPicture(made, null, 0, 0, 0, 0), (int)MathF.Floor(at.X), (int)MathF.Floor(at.Y), isPond: false, roofs: false));
    }

    /// <summary>With a controller: the stick or up and down go from piece to piece, left and right change its size.</summary>
    private void PadOnInterior(PlannerClientConfig s, InteriorLayout layout, bool isPond)
    {
        if (!_g.Pad || _padPanel != PadPanel.Middle || !_pad.Connected || _g.Inert || isPond) return;
        if (_step.Y != 0)
        {
            var count = layout.Pieces.Count + 1;
            _piece = (_piece + 1 + _step.Y + count) % count - 1;
        }
        else if (_dpad.X != 0 && _piece >= 0 && DragNumber(layout.Pieces[_piece]) is { } number && layout.Pieces[_piece].Rules.Of(number) is { } setting)
        {
            layout.Pieces[_piece][number] += _dpad.X * setting.Step;
            ApplyLayout(s, layout);
        }
    }

    // ---- below: the same interior on other plots ----

    private static readonly (string Name, TryShape Shape, int Width, int Depth)[] OtherPlots =
        [("Small", TryShape.Rectangle, 10, 10), ("Long", TryShape.Rectangle, 34, 12), ("Large", TryShape.Rectangle, 44, 32), ("L-Shape", TryShape.LShape, 28, 26)];

    private void DrawOtherPlots(PlotProfile plot, InteriorLayout layout, bool isPond, float x, float y, float w, float h)
    {
        var g = _g;
        g.Group = (int)PadPanel.Materials;
        g.Frame(x, y, w, h, IsLit(PadPanel.Materials, x, y, w, h));
        const float gap = 14;
        float ix = x + 24, iw = w - 48, top = y + 72, each = (iw - (OtherPlots.Length - 1) * gap) / OtherPlots.Length, picH = h - 72 - 20 - 50;
        var profile = Shown(plot, layout, isPond);
        for (var i = 0; i < OtherPlots.Length; i++)
        {
            var (name, shape, width, depth) = OtherPlots[i];
            var px = ix + i * (each + gap);
            var hit = g.Hit($"I.other.{i}", px, top, each, picH + 50);
            var on = _tryShape == shape && _tryWidth == width && _tryDepth == depth;
            var shown = OnTrial(profile, shape, width, depth, _tryGates);
            var key = $"other {i} {(int)(each * g.K)} {_tryGates} {profile.FormatData(named: false)}";
            var picture = _pictures.Get(g.Ui, key, () => shown, each * g.K, each / picH, small: true);
            g.Rect(px, top, each, picH, GameLook.Page);
            if (picture?.Image is { } image)
            {
                var cell = Math.Min(each / picture.Width, picH / picture.Depth);
                g.Picture(image, px + (each - cell * picture.Width) / 2, top + (picH - cell * picture.Depth) / 2, cell * picture.Width, cell * picture.Depth);
            }
            g.Outline(px, top, each, picH, on || hit.Focused ? GameLook.Gold : hit.Hovered ? GameLook.Ink : GameLook.Divider, on || hit.Focused ? 2 : 1);
            g.Text($"{name}, {width} \u00d7 {depth} m", px + 2, top + picH + 15, 17, GameLook.Ink, bold: true, maxW: each - 4);
            var notes = picture?.Plan?.Notes;
            if (notes is { Count: > 0 }) g.Text($"Without {string.Join(", ", notes.Select(n => n.Piece < 0 ? "anything" : layout.Pieces[n.Piece].Name).Distinct())}", px + 2, top + picH + 36, 15.5f, GameLook.Gold, maxW: each - 4);
            else if (picture is not null) g.Text("Everything fits", px + 2, top + picH + 36, 15.5f, GameLook.Sub, maxW: each - 4);
            if (hit.Clicked) (_tryShape, _tryWidth, _tryDepth) = (shape, width, depth);
        }
    }

    // ---- right: the pieces and their options ----

    private void DrawPiecesPanel(PlannerClientConfig s, Draft d, InteriorLayout layout, bool isPond, PlotPicture picture, float x, float y, float w, float h)
    {
        var g = _g;
        g.Group = (int)PadPanel.Right;
        g.Frame(x, y, w, h, IsLit(PadPanel.Right, x, y, w, h));
        float ix = x + 24, room = h - 40, iw = _piecesHeight > room ? w - 48 - 14 : w - 48;
        var top = g.BeginScroll("I.right", ix - 4, y + 20, w - 40, room);
        var at = top + 14;

        g.Heading("Pieces", ix, at, iw, layout.Pieces.Count == 0 ? "" : $"{layout.Pieces.Count}");
        at += 14;
        const float rowH = 42;
        var clicked = NoPiece;
        // What lies on top comes first. Under a pond the floor is that of the style.
        for (var i = layout.Pieces.Count - 1; i >= (isPond ? 0 : FloorPiece); i--)
        {
            var piece = i < 0 ? null : layout.Pieces[i];
            var hit = g.Hit($"I.piece.{i}", ix, at, iw, rowH - 1);
            if (hit.Clicked) clicked = i;
            if (g.InView(at, rowH))
            {
                var on = i == _piece;
                var fill = piece?.Shows ?? layout.Floor;
                if (on) g.Rect(ix, at, iw, rowH - 1, GameLook.SelBar.WithAlpha(58));
                else if (hit.Hovered) g.Rect(ix, at, iw, rowH - 1, GameLook.Hover);
                if (on || hit.Focused) g.Outline(ix, at, iw, rowH - 1, hit.Focused ? GameLook.Gold : GameLook.SelBar, hit.Focused ? 2 : 1);
                else g.Line(ix, at + rowH - 1, iw, GameLook.RowLine);
                var faint = piece is { Hidden: true };
                var color = InteriorPicture.Shown(fill);
                g.Box(ix + 14, at + 10, 21, 21, faint ? color.WithAlpha(80) : color, new Color(255, 255, 255, faint ? (byte)50 : (byte)110));
                var note = picture.Plan?.Notes.Find(n => n.Piece == i) is { Text.Length: > 0 } left && piece is not null ? left.Text : "";
                var size = piece is null ? InteriorLayout.NameOf(fill) : faint ? "Hidden" : note.Length > 0 ? char.ToUpperInvariant(note[0]) + note[1..] : isPond ? InsideText(d.Plot!) : PieceText(piece);
                var sw = g.Text(size, ix + iw - 8, at + rowH / 2 - 1, 16, note.Length > 0 && !faint ? GameLook.Gold : on ? GameLook.Ink : GameLook.Sub, align: 1, maxW: iw * 0.5f);
                g.Text(piece?.Name ?? "Floor", ix + 48, at + rowH / 2 - 1, 18.5f, faint ? GameLook.Muted : GameLook.Ink, bold: on, maxW: iw - 48 - sw - 20);
            }
            at += rowH;
        }

        at += 22;
        var chosen = _piece < 0 ? null : layout.Pieces[_piece];
        g.Heading(chosen?.Name ?? "Floor", ix, at, iw, "Selected");
        at += 13;
        if (isPond)
        {
            at = DrawPondOptions(s, d.Plot!, ix, iw, at);
            at = DrawPieceMaterials(d, PartsOfPiece(d, layout, isPond, 0), ix, at, iw) + 10;
            if (g.Button("I.delete", ix, at, iw, 42, "Delete", GameLook.Look.Danger, Icon.Trash, "Del", size: 17)) DeletePiece(s);
            at += 42;
        }
        else
        {
            at = DrawPieceOptions(s, d, layout, chosen, picture, ix, at, iw);
        }
        at += 10;
        _piecesHeight = at - top;
        g.EndScroll(at);
        if (clicked != NoPiece) _piece = clicked;
    }

    private static readonly string[] PlaceNames = ["In the Middle", "In the North", "In the South", "In the West", "In the East", "In the Corners"];
    private static readonly WaterKind[] WaterKinds = [WaterKind.Natural, WaterKind.Garden, WaterKind.Pool, WaterKind.Basin];

    /// <summary>A row to choose one of many: its arrows go to the one before and the one after.</summary>
    private int ArrowsRow(string id, float x, ref float y, float w, ArtPiece icon, string label, string value, string tip)
    {
        const float wide = 214;
        _g.Row(id, x, y, w, icon, label);
        var by = _g.Stepper(id, x + w - 8 - wide, y + 5, wide, 36, value, canLess: true, canMore: true, arrows: true);
        _g.RowTip(id, x, y, w, label, tip);
        y += GameLook.RowHeight;
        return by;
    }

    private static T Next<T>(T[] all, T now, int by) => all[(Array.IndexOf(all, now) + by + all.Length) % all.Length];

    private static ArtPiece IconOf(PieceNumber number) => number switch
    {
        PieceNumber.Edge or PieceNumber.Around => Icon.Space,
        PieceNumber.Size => Icon.Fit,
        PieceNumber.Row or PieceNumber.Depth => Icon.Depth,
        PieceNumber.Uneven => Icon.Polygon,
        PieceNumber.Height => Icon.Clearance,
        PieceNumber.Every => Icon.Piers,
        _ => Icon.Width,
    };

    private static string TipOf(InteriorPiece piece, PieceSetting setting) => setting.Number switch
    {
        PieceNumber.Edge => piece.Rules.Once ? "How far it stays away from the other pieces" : "How far from the edge of the plot",
        PieceNumber.Around => piece.Kind == PieceKind.Roof ? "How much stays free around it" : "How wide the bed or path around it is",
        PieceNumber.Size => "How much of the plot it takes",
        PieceNumber.Depth => "How deep the water is",
        PieceNumber.Uneven => "How much its edge bends in and out",
        PieceNumber.Height => "How high it is under the roof",
        PieceNumber.Every => "From one post to the next",
        PieceNumber.Gap => piece.Kind == PieceKind.Graves ? "How much is free between two in a row" : "How much is free between the rows",
        PieceNumber.Row => "How much is free between the rows",
        _ => "How wide it is",
    };

    private float DrawPieceOptions(PlannerClientConfig s, Draft d, InteriorLayout layout, InteriorPiece? piece, PlotPicture picture, float x, float y, float w)
    {
        var g = _g;
        var changed = false;
        if (piece is null)
        {
            var floor = ArrowsRow("I.floor", x, ref y, w, Icon.Layers, "Floor", InteriorLayout.NameOf(layout.Floor), "What is everywhere else");
            if (floor != 0)
            {
                layout.Floor = Next(InteriorLayout.Floors, layout.Floor, floor);
                changed = true;
            }
        }
        else
        {
            if (picture.Plan?.Notes.Find(n => n.Piece == _piece) is { Text.Length: > 0 } note && !piece.Hidden)
            {
                y += 6;
                y += g.Wrapped($"Left out on this plot: {note.Text}.", x, y, w, 16.5f, GameLook.Gold) + 6;
            }
            if (piece.Kind == PieceKind.Water && ArrowsRow("I.water", x, ref y, w, Icon.Canal, "Kind", piece.Name, "What kind of water") is var kind and not 0)
            {
                piece.Water = Next(WaterKinds, piece.Water, kind);
                changed = true;
            }
            if (piece.Kind == PieceKind.Roof)
            {
                if (ArrowsRow("I.roof", x, ref y, w, Icon.House, "Roof", piece.Name, "What kind of roof") is var roof and not 0)
                {
                    piece.Roof = Next(Enum.GetValues<RoofKind>(), piece.Roof, roof);
                    changed = true;
                }
                if (ChoiceRow("I.sides", x, ref y, w, Icon.Arch, "Sides", ["Posts", "Arches", "Walls"], (int)piece.Sides, ["Open on all sides, with posts", "Open on all sides, with arches", "Closed, with ways in"]) is var sides and >= 0)
                {
                    piece.Sides = (RoofSides)sides;
                    changed = true;
                }
            }
            if (piece.IsOverhead)
            {
                // A place of its own, or over one of the others.
                List<int> places = [0, .. Enumerable.Range(1, layout.Pieces.Count).Where(n => layout.CanStandOver(piece, n - 1))];
                var over = Math.Max(0, places.IndexOf(piece[PieceNumber.Over]));
                var own = piece.Kind == PieceKind.Roof ? "Its own place" : "All paths";
                if (places.Count > 1 && ArrowsRow("I.above", x, ref y, w, Icon.Topdown, "Stands over", over == 0 ? own : layout.Pieces[places[over] - 1].Name, "Where it stands, or what it covers") is var by and not 0)
                {
                    piece[PieceNumber.Over] = places[(over + by + places.Count) % places.Count];
                    changed = true;
                }
            }
            if (piece.Rules.Fills.Length > 1 && ArrowsRow("I.fill", x, ref y, w, Icon.Layers, piece.Kind == PieceKind.Roof ? "Floor" : "Made of", InteriorLayout.NameOf(piece.Fill), piece.Kind == PieceKind.Roof ? "What is under the roof" : "What it is made of") is var fill and not 0)
            {
                piece.Fill = Next(piece.Rules.Fills, piece.Fill, fill);
                changed = true;
            }
            if (piece.Rules.HasPlace && piece[PieceNumber.Over] == 0 && ArrowsRow("I.place", x, ref y, w, Icon.Center, "Place", PlaceNames[(int)piece.Place], "Where it goes in the plot") is var place and not 0)
            {
                piece.Place = (PiecePlace)(((int)piece.Place + place + PlaceNames.Length) % PlaceNames.Length);
                changed = true;
            }
            if (piece.Kind == PieceKind.Plaza || (piece.Kind == PieceKind.Water && piece.Water is WaterKind.Pool or WaterKind.Basin))
            {
                var round = ChoiceRow("I.round", x, ref y, w, piece.Round ? Icon.Curved : Icon.Rect, "Shape", ["Square", "Round"], piece.Round ? 1 : 0, ["Straight sides and corners", "No corners"]);
                if (round >= 0)
                {
                    piece.Round = round == 1;
                    changed = true;
                }
            }
            foreach (var setting in piece.SettingsNow.ToList())
            {
                var value = piece[setting.Number];
                var by = StepRow($"I.n{(int)setting.Number}", x, ref y, w, IconOf(setting.Number), setting.Label, setting.Text(value), value > setting.Min, value < setting.Max, TipOf(piece, setting));
                if (by == 0) continue;
                piece[setting.Number] = value + by * setting.Step;
                changed = true;
            }
        }
        y = DrawPieceMaterials(d, PartsOfPiece(d, layout, isPond: false, _piece), x, y, w);
        if (piece is null)
        {
            if (changed) ApplyLayout(s, layout);
            return y;
        }

        y += 10;
        var half = (w - 8) / 2;
        var order = 0;
        if (g.Button("I.over", x, y, half, 40, "Move Up", icon: Icon.Offset, enabled: _piece + 1 < layout.Pieces.Count, size: 16.5f)) order = 1;
        g.Tooltip("Where two pieces overlap, the upper one is built");
        if (g.Button("I.below", x + half + 8, y, half, 40, "Move Down", icon: Icon.Topdown, enabled: _piece > 0, size: 16.5f)) order = -1;
        g.Tooltip("Where two pieces overlap, the upper one is built");
        y += 46;
        if (g.Button("I.hide", x, y, half, 40, piece.Hidden ? "Show" : "Hide", size: 16.5f))
        {
            piece.Hidden = !piece.Hidden;
            changed = true;
        }
        g.Tooltip(piece.Hidden ? "It is built again" : "It stays in the list, but isn't built");
        var copy = g.Button("I.copy", x + half + 8, y, half, 40, "Duplicate", icon: Icon.Copy, enabled: CanAddPiece(layout, piece.Kind), size: 16.5f);
        y += 46;
        var delete = g.Button("I.delete", x, y, w, 42, "Delete", GameLook.Look.Danger, Icon.Trash, "Del", size: 17);
        y += 42;

        if (delete)
        {
            DeletePiece(s);
        }
        else if (copy)
        {
            layout.Insert(_piece + 1, piece.Clone());
            _piece++;
            ApplyLayout(s, layout);
        }
        else if (order != 0)
        {
            layout.Swap(_piece, _piece + order);
            _piece += order;
            ApplyLayout(s, layout);
        }
        else if (changed)
        {
            ApplyLayout(s, layout);
        }
        return y;
    }

    /// <summary>The blocks of a piece. The one that is selected gets the material that is chosen in the list below the picture.</summary>
    private float DrawPieceMaterials(Draft d, List<int> parts, float x, float y, float w)
    {
        var g = _g;
        const float rowH = 46;
        foreach (var part in parts)
        {
            if (!HasPart(d, part) || MaterialOfPart(d, part) is not { } material) continue;
            var hit = g.Hit($"I.block.{part}", x, y, w, rowH - 1);
            var on = part == _part && !_showsOtherPlots;
            if (on) g.Rect(x, y, w, rowH - 1, GameLook.SelBar.WithAlpha(46));
            else if (hit.Hovered) g.Rect(x, y, w, rowH - 1, GameLook.Hover);
            if (on) g.Rect(x, y, 4, rowH - 1, GameLook.SelBar);
            g.Line(x, y + rowH - 1, w, GameLook.RowLine);
            g.ItemIcon(FindMaterialItemId(material), x + 24, y + rowH / 2 - 1, 32);
            var name = PartName(d, part);
            var nw = g.Text(name, x + w - 8, y + rowH / 2 - 1, 16, GameLook.Sub, align: 1);
            g.Text(ResolveMaterialName(material), x + 48, y + rowH / 2 - 1, 17.5f, GameLook.Ink, bold: on, maxW: w - 48 - nw - 20);
            if (hit.Focused) g.Outline(x, y, w, rowH - 1, GameLook.Gold, 2);
            y += rowH;
            if (!hit.Clicked && !hit.Double) continue;
            ChoosePart(part, add: false);
            _showsOtherPlots = false;
            ShowInList(config.Value, material);
        }
        return y;
    }
}
