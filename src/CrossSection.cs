using System.Numerics;
using Kiln;

namespace CityPlanner;

/// <summary>The large cross-section on the Details page: its parts are chosen, moved and resized with the pointer.</summary>
internal sealed partial class PlannerMode
{
    private enum CutDragMode : byte
    {
        None = 0,
        Move = 1,
        ResizeLeft = 2,
        ResizeRight = 3,
        ResizeTop = 4,
        ResizeBottom = 5,
        ScaleTL = 6,
        ScaleTR = 7,
        ScaleBL = 8,
        ScaleBR = 9,
    }

    private int _part;          // the part that is chosen: a box of the style, or one of the Part… numbers
    private readonly HashSet<int> _alsoParts = []; // more parts, chosen with Shift
    private readonly List<(int Part, CrossSectionBox From)> _cutDragGroup = []; // where the chosen parts were when their drag began
    private bool _cutDragMoved;
    private bool _partMirrored; // the selected part was clicked on its mirrored side
    private float _cutZoom = 1f;
    private Vector2 _cutPan;    // in units
    private bool _cutPanning;
    private bool _cutPanMoved;  // a right-click without a drag opens the part's menu
    private Vector2 _cutPanLast;
    private int _pressedPart = PartNone; // for a double click
    private long _pressedPartAt;
    private (float Scale, float X, float Y) _cutView; // units per cell, and where cell 0,0 is; still during a drag

    private CutDragMode _cutDragMode;
    private int _cutDragPart = PartNone;
    private bool _cutDragMirroredSide;
    private Vector2 _cutDragStart; // in cells
    private CrossSectionBox? _cutDragOriginBox;
    private int _padDragFrom;      // the pad's height, or its thickness, when its drag began
    private int _foundationDragFrom; // and how thick the foundation was
    private PlotProfile? _pondDragFrom;

    private readonly List<CutBox> _editBoxes = [];

    private static readonly Color CutawayBg = new(11, 15, 24, 255);
    private static readonly Color CutawayGrid = new(255, 255, 255, 13);
    private static readonly Color CutawayGridMajor = new(255, 255, 255, 28);
    private static readonly Color GroundFill = new(29, 38, 32, 255);
    private static readonly Color GroundGrass = new(104, 148, 84, 235);
    private static readonly Color ZoneRoadFill = new(152, 126, 74, 255);
    private static readonly Color ZoneCurbFill = new(182, 178, 166, 255);
    private static readonly Color ZoneWalkFill = new(112, 138, 172, 255);
    private static readonly Color ZoneMedianFill = new(104, 154, 94, 255);
    private static readonly Color ZoneFoundFill = new(86, 92, 108, 255);
    private static readonly Color ZoneWallFill = new(146, 122, 164, 255);
    private static readonly Color ZoneCustomFill = new(116, 148, 152, 255);
    private static readonly Color ZoneWaterFill = new(38, 158, 226, 255);
    private static readonly Color ZoneWaterTop = new(152, 232, 255, 245);
    private static readonly Color ZoneCarveFill = new(60, 70, 92, 255);
    private static readonly Color ZonePlotPadFill = new(96, 152, 96, 255);
    private static readonly Color ZonePlotFoundFill = new(80, 88, 104, 255);
    private static readonly Color ZoneStepFill = new(204, 150, 100, 255);

    private static Color BoxKindColor(RoadBoxKind kind) => kind switch
    {
        RoadBoxKind.Roadway => ZoneRoadFill,
        RoadBoxKind.Water => ZoneWaterFill,
        RoadBoxKind.Carve => ZoneCarveFill,
        RoadBoxKind.Curb => ZoneCurbFill,
        RoadBoxKind.Sidewalk => ZoneWalkFill,
        RoadBoxKind.Median => ZoneMedianFill,
        RoadBoxKind.Foundation => ZoneFoundFill,
        RoadBoxKind.Wall => ZoneWallFill,
        _ => ZoneCustomFill,
    };

    private void CancelCutawayDrag()
    {
        _cutDragMode = CutDragMode.None;
        _cutDragPart = PartNone;
        _cutDragOriginBox = null;
        _cutDragMirroredSide = false;
        _cutDragGroup.Clear();
        _cutPanning = false;
        _pieceDrag = null;
    }

    private bool IsChosen(int part) => part == _part || _alsoParts.Contains(part);

    /// <summary>Selects a part. With Shift it is added to the ones that are selected, or taken out again.</summary>
    private void ChoosePart(int part, bool add, bool mirrored = false)
    {
        _partMirrored = mirrored;
        if (!add)
        {
            _part = part;
            _alsoParts.Clear();
        }
        else if (part == _part)
        {
            if (_alsoParts.Count == 0) return;
            _part = _alsoParts.First();
            _alsoParts.Remove(_part);
        }
        else if (!_alsoParts.Remove(part))
        {
            _alsoParts.Add(_part);
            _part = part;
        }
    }

    private void FitCrossSection()
    {
        _cutZoom = 1f;
        _cutPan = default;
    }

    private void DrawCrossSection(PlannerClientConfig s, Draft d, float x, float y, float w, float h)
    {
        var g = _g;
        var ui = g.Ui;
        PadOnPicture(s, d, w, h);
        var stand = CutAcross(_editBoxes, d.Road, d.Plot, 60);
        var plot = d.Plot;
        var groundAt = plot is null ? 0f : 1f;

        // The pointer, in units. The picture in the corner keeps it to itself.
        var ptr = !g.Inert && !g.Pad && PointerOf(ui) is { } at ? new Vector2(at.X / g.K, at.Y / g.K) : (Vector2?)null;
        var over = ptr is { } o && o.X >= x && o.X <= x + w && o.Y >= y && o.Y <= y + h && !(InsetSize(d) is var (iw, ih) && iw > 0 && o.X > x + w - iw && o.Y < y + ih);
        bool left = IsHeld(ui, UiMouseButton.Left), right = IsHeld(ui, UiMouseButton.Right), middle = IsHeld(ui, UiMouseButton.Middle);
        var pressed = left && !_leftButtonWasDown;
        var panPressed = (right && !_rightButtonWasDown) || (middle && !_middleButtonWasDown);
        (_leftButtonWasDown, _rightButtonWasDown, _middleButtonWasDown) = (left, right, middle);

        var menuAsked = false;
        if (_cutDragMode == CutDragMode.None)
        {
            if (panPressed && over)
            {
                _cutPanning = true;
                _cutPanMoved = middle;
                _cutPanLast = ptr!.Value;
            }
            if (!right && !middle)
            {
                menuAsked = _cutPanning && !_cutPanMoved && over;
                _cutPanning = false;
            }
            if (_cutPanning && ptr is { } now && (_cutPanMoved |= Vector2.Distance(now, _cutPanLast) > 5))
            {
                _cutPan += now - _cutPanLast;
                _cutPan = Vector2.Clamp(_cutPan, new(-w, -h), new(w, h));
                _cutPanLast = now;
            }
            var fit = ViewOf(stand, plot, x, y, w, h, InsetSize(d));
            if (_wheel != 0 && over)
            {
                // The spot under the pointer stays there.
                var (cx, cy) = ((ptr!.Value.X - fit.X) / fit.Scale, (fit.Y - ptr.Value.Y) / fit.Scale);
                _cutZoom = Math.Clamp(_cutZoom * MathF.Pow(1.16f, _wheel), 0.5f, 4f);
                fit = ViewOf(stand, plot, x, y, w, h, InsetSize(d));
                _cutPan += new Vector2(ptr.Value.X - (fit.X + cx * fit.Scale), ptr.Value.Y - (fit.Y - cy * fit.Scale));
                fit = ViewOf(stand, plot, x, y, w, h, InsetSize(d));
            }
            _cutView = fit;
        }

        var (scale, x0, y0) = _cutView;
        float ToX(float cell) => x0 + cell * scale;
        float ToY(float cell) => y0 - cell * scale;
        Vector2 ToCell(Vector2 p) => new((p.X - x0) / scale, (y0 - p.Y) / scale);

        if (_cutDragMode != CutDragMode.None)
        {
            if (left && ptr is { } to) DragPart(s, d, ToCell(to));
            if (!left)
            {
                // A click on one of several, without a drag, selects only that one.
                if (_cutDragGroup.Count > 0 && !_cutDragMoved && !ui.HeldMods.HasFlag(KeyMods.Shift)) ChoosePart(_cutDragPart, add: false, _cutDragMirroredSide);
                CancelCutawayDrag();
                OnPlanEdited(immediatePreview: true);
            }
            // What was dragged shows at its new place in this frame.
            stand = CutAcross(_editBoxes, d.Road, d.Plot, 60);
        }

        var hover = PartNone;
        var hoverMode = CutDragMode.None;
        var hoverMirrored = false;
        _emptySpotX = null;
        if (_cutDragMode == CutDragMode.None && !_cutPanning && over && ptr is { } p)
        {
            (hover, hoverMode, hoverMirrored) = PartAt(d, p, ToX, ToY);
            if (hover == PartNone) _emptySpotX = ToCell(p).X;
            if (menuAsked) OpenPartMenu(hover, hoverMirrored, p, ToCell(p).X);
            if (pressed && hover != PartNone)
            {
                // A double click goes to its material in the list.
                var clock = Environment.TickCount64;
                if (_pressedPart == hover && clock - _pressedPartAt < 400 && MaterialOfPart(d, hover) is { } made) ShowInList(s, made);
                (_pressedPart, _pressedPartAt) = (hover, clock);
            }
            var several = _alsoParts.Count > 0 && hover >= 0 && IsChosen(hover);
            if (several) hoverMode = CutDragMode.Move;
            var shift = ui.HeldMods.HasFlag(KeyMods.Shift);
            if (pressed && hover != PartNone && (shift || !several)) ChoosePart(hover, shift, hoverMirrored);
            else if (pressed && hover != PartNone) _partMirrored = hoverMirrored;
            // Shift that takes a part out doesn't drag it.
            if (pressed && hover != PartNone && IsChosen(hover))
            {
                _cutDragMoved = false;
                _cutDragGroup.Clear();
                if (_alsoParts.Count > 0 && hover >= 0)
                {
                    hoverMode = CutDragMode.Move;
                    for (var i = 0; i < d.Parts.Count; i++)
                        if (IsChosen(i)) _cutDragGroup.Add((i, d.Parts[i]));
                }
                _cutDragPart = hover;
                _cutDragMode = hoverMode;
                _cutDragMirroredSide = hoverMirrored;
                _cutDragStart = ToCell(p);
                _cutDragOriginBox = hover >= 0 ? d.Parts[hover] : null;
                _pondDragFrom = plot is { IsPond: true } ? plot.Clone() : null;
                _walkDragFrom = IsWalkPart(hover) ? plot?.Walk?.Clone() : null;
                _padDragFrom = plot is null ? 0 : plot.IsPond && hover == PartFoundation ? plot.ShoreCells : hoverMode == CutDragMode.Move ? plot.ElevationOffsetCells : plot.PadThicknessCells;
                _foundationDragFrom = plot is null ? 0 : FoundationShown(plot);
            }
        }

        // ---- the picture ----

        g.Rect(x, y, w, h, CutawayBg);
        g.Place(MathF.Round(x * g.K), MathF.Round(y * g.K));
        ui.BeginChild("D.cut", MathF.Round(w * g.K), MathF.Round(h * g.K), UiChildFlags.NavFlattened, UiWindowFlags.NoScrollbar | UiWindowFlags.NoScrollWithMouse);

        var ground = ToY(groundAt);
        if (ground < y + h)
        {
            var from = Math.Max(y, ground);
            g.Rect(x, from, w, y + h - from, GroundFill);
            if (ground > y) g.Rect(x, ground - 1, w, 2.5f, GroundGrass);
        }
        for (var cx = (int)MathF.Ceiling((x - x0) / scale); ToX(cx) < x + w; cx++)
            g.Rect(ToX(cx), y, 1, h, (cx & 1) == 0 ? CutawayGridMajor : CutawayGrid);
        for (var cy = (int)MathF.Ceiling((y0 - y - h) / scale); ToY(cy) > y; cy++)
            g.Rect(x, ToY(cy), w, 1, ((cy - (int)groundAt) & 1) == 0 ? CutawayGridMajor : CutawayGrid);

        var tall = 3.6f * scale;
        foreach (var b in _editBoxes)
        {
            float bx = Math.Max(x - 4, ToX(b.X0)), by = Math.Max(y - 4, ToY(b.Y1));
            float bw = Math.Min(x + w + 4, ToX(b.X1)) - bx, bh = Math.Min(y + h + 4, ToY(b.Y0)) - by;
            if (bw <= 0 || bh <= 0) continue;
            FillCutBox(b, bx, by, bw, bh, b.Part != PartNone && b.Part == (_cutDragMode != CutDragMode.None ? _cutDragPart : hover));
            if (b.Look == CutLook.Support)
            {
                for (var hx = bx + scale / 2; hx < bx + bw; hx += scale) g.Rect(hx, by, 1, bh, new Color(180, 192, 210, 60));
                continue;
            }
            if (b.Look is CutLook.Post or CutLook.Slice || b.Part == PartNone) continue;
            g.Outline(bx, by, bw, bh, new Color(255, 255, 255, 80), 1.2f);
        }
        g.Piece(ArtSheet.Person, ToX(stand.X) - tall / 6, ToY(stand.Y) - tall, tall / 3, tall, GameLook.Ink.WithAlpha(215));
        _taken.Clear();
        _taken.Add(new(ToX(stand.X) - tall / 6, ToY(stand.Y) - tall, ToX(stand.X) + tall / 6, ToY(stand.Y)));
        var (insetW, insetH) = InsetSize(d);
        if (insetW > 0) _taken.Add(new(x + w - insetW, y, x + w, y + insetH));

        // Heights at the left edge, in metres.
        var every = scale >= 26 ? 2 : 4;
        for (var cy = (int)groundAt - 24; cy <= 40; cy += 2)
        {
            var above = cy - (int)groundAt;
            var sy = ToY(cy);
            if (above % every != 0 || sy < y + 22 || sy > y + h - 26) continue;
            var wide = Label(above == 0 ? "Ground" : $"{above * 0.5f:+0.#;-0.#} m", x + 11, sy - 11, 15, above == 0 ? GameLook.Ok : GameLook.Sub);
            _taken.Add(new(x, sy - 21, x + 15 + wide, sy - 1));
        }

        // And how far it is from the middle, or from the plot's edge.
        for (var cx = -80; cx <= 80; cx += 2)
        {
            var sx = ToX(cx);
            if (cx % every != 0 || sx < x + 70 || sx > x + w - 26) continue;
            g.Rect(sx, y + h - 7, 1.5f, 7, GameLook.Sub);
            var far = plot is null ? Math.Abs(cx) : cx;
            Label(cx != 0 ? $"{far * 0.5f:0.#} m" : plot is null ? "Middle" : "Edge", sx, y + h - 17, 15, cx == 0 ? GameLook.Ok : GameLook.Sub, align: 0.5f);
        }

        _taken.Add(new(x, y + h - 28, x + w, y + h));

        if (plot is not null) DrawPadHeight(plot, x, w, ToX, ToY);
        else DrawTotalWidth(d.Road!, y, h, ToX, ToY);
        DrawPartNames(d, new(x, y, x + w, y + h), ToX, ToY);
        foreach (var b in _editBoxes)
            if (b.Part != PartNone && IsChosen(b.Part) && b.Look is not (CutLook.Lining or CutLook.Support))
                DrawChosen(b, x, y, w, h, ToX, ToY, hover == _part && hoverMirrored == b.Mirrored ? hoverMode : _cutDragMode, OtherSide(b));

        // In the same layer as the picture, or it would lie over these.
        DrawInset(d, x + w, y);
        var acting = _cutDragMode != CutDragMode.None;
        if ((acting ? _cutDragPart : hover) is var told and not PartNone && ptr is { } tip)
        {
            var text = _alsoParts.Count > 0 && told >= 0 && IsChosen(told)
                ? acting ? $"{_alsoParts.Count + 1} parts" : $"{_alsoParts.Count + 1} parts, drag to move them"
                : TellPart(d, told, acting ? _cutDragMode : hoverMode, acting);
            DrawPartTip(text, tip, x, y, w, h, acting);
        }

        ui.EndChild();
        g.Outline(x, y, w, h, GameLook.Divider);
    }

    /// <summary>The selected part also lies on the other side of the road, and this isn't the side that was clicked.</summary>
    private bool OtherSide(CutBox b) =>
        b.Mirrored != _partMirrored && _editBoxes.Exists(o => o.Part == b.Part && o.Mirrored != b.Mirrored && o.Look == b.Look);

    /// <summary>Text that can lie over anything.</summary>
    private float Label(string text, float x, float cy, float size, Color color, bool bold = false, float align = 0)
    {
        for (var i = 0; i < 4; i++)
            _g.Text(text, x + (i % 2 * 2 - 1) * 1.2f, cy + (i / 2 * 2 - 1) * 1.2f, size, CutawayBg.WithAlpha(210), bold, align);
        return _g.Text(text, x, cy, size, color, bold, align);
    }

    private (float Scale, float X, float Y) ViewOf((float X, float Y) stand, PlotProfile? plot, float x, float y, float w, float h, (float W, float H) inset)
    {
        var end = LeftEnd(plot);
        float x0 = plot is null ? stand.X - 1 : end, x1 = stand.X + 1, y0 = -2, y1 = stand.Y + 4.2f;
        foreach (var b in _editBoxes)
        {
            x0 = Math.Min(x0, plot is null || b.Part == PartSteps ? b.X0 : Math.Max(b.X0, end));
            x1 = Math.Max(x1, b.X1);
            y0 = Math.Min(y0, b.Y0);
            y1 = Math.Max(y1, b.Y1);
        }
        x0 -= plot is null ? 2.5f : 3;
        x1 += plot is null ? 2.5f : 6;
        y0 -= 2.6f; // room for the numbers below
        y1 += 1.2f;
        // Not so large that a plain road fills the picture.
        var fits = Math.Clamp(Math.Min(w / (x1 - x0), h / (y1 - y0)), 7, 46);
        // What is tall goes beside the small picture in the corner, not behind it.
        if (inset.W > 0 && _editBoxes.Exists(b => w / 2 + (b.X1 - (x0 + x1) / 2) * fits > w - inset.W - 6 && h / 2 - (b.Y1 - (y0 + y1) / 2) * fits < inset.H + 6))
        {
            w -= inset.W;
            fits = Math.Clamp(Math.Min(w / (x1 - x0), h / (y1 - y0)), 7, 46);
        }
        var scale = fits * _cutZoom;
        return (scale, x + w / 2 - (x0 + x1) / 2 * scale + _cutPan.X, y + h / 2 + (y0 + y1) / 2 * scale + _cutPan.Y);
    }

    private void DrawChosen(CutBox b, float x, float y, float w, float h, Func<float, float> toX, Func<float, float> toY, CutDragMode active, bool otherSide)
    {
        var g = _g;
        float bx0 = Math.Max(x + 1, toX(b.X0)), bx1 = Math.Min(x + w - 1, toX(b.X1)), by0 = toY(b.Y1), by1 = toY(b.Y0);
        if (bx1 - bx0 < 1) return;
        if (_editBoxes.Exists(o => o.Part == b.Part && o.Look == CutLook.Slice)) Around();
        else g.Outline(bx0, by0, bx1 - bx0, by1 - by0, otherSide ? GameLook.Gold.WithAlpha(150) : GameLook.Gold, 2.4f);
        if (b.Part == PartSteps || IsWalkPart(b.Part) || b.Look == CutLook.Slice || _alsoParts.Count > 0) return;

        // A slope is drawn as slices: the line goes around all of them, not around each.
        void Around()
        {
            const float t = 2.4f;
            bool Same(CutBox o) => o != b && o.Part == b.Part;
            if (!_editBoxes.Exists(o => Same(o) && o.Y0 == b.Y1 && o.X0 < b.X1 && o.X1 > b.X0)) g.Rect(bx0, by0, bx1 - bx0, t, GameLook.Gold);
            if (!_editBoxes.Exists(o => Same(o) && o.Y1 == b.Y0 && o.X0 < b.X1 && o.X1 > b.X0)) g.Rect(bx0, by1 - t, bx1 - bx0, t, GameLook.Gold);
            for (var side = 0; side < 2; side++)
            {
                var from = b.Y0; // where the slice beside it ends
                foreach (var o in _editBoxes)
                    if (Same(o) && (side == 0 ? o.X1 == b.X0 : o.X0 == b.X1)) from = Math.Max(from, o.Y1);
                if (from < b.Y1) g.Rect(side == 0 ? bx0 : bx1 - t, by0, t, toY(from) - by0, GameLook.Gold);
            }
        }

        void Handle(float hx, float hy, params ReadOnlySpan<CutDragMode> of)
        {
            var on = of.Contains(active);
            var r = on ? 7 : 5.5f;
            g.Box(hx - r, hy - r, r * 2, r * 2, on ? GameLook.Gold : GameLook.Ink, GameLook.FocusInk);
        }
        float mx = (bx0 + bx1) / 2, my = (by0 + by1) / 2;
        if (b.Part == PartPad)
        {
            Handle(mx, by0, CutDragMode.Move);
            if (b.Look != CutLook.Slice && _editBoxes.Find(o => o.Look == CutLook.Water) is { X1: > float.MinValue } water && water.X1 > water.X0)
                Handle(mx, toY(water.Y1), CutDragMode.ResizeTop);
            if (_editBoxes.TrueForAll(o => o.Look != CutLook.Slice || o.Part != PartPad)) Handle(mx, by1, CutDragMode.ResizeBottom);
            return;
        }
        if (b.Part == PartFoundation)
        {
            // A pond's shore is dragged as a whole.
            if (_editBoxes.Exists(o => o.Part == PartFoundation && o.Look == CutLook.Slice)) return;
            Handle(mx, by0, CutDragMode.ResizeTop);
            Handle(mx, by1, CutDragMode.ResizeBottom);
            return;
        }
        if (otherSide) return;
        Handle(bx0, by0, CutDragMode.ScaleTL);
        Handle(bx1, by0, CutDragMode.ScaleTR);
        Handle(bx0, by1, CutDragMode.ScaleBL);
        Handle(bx1, by1, CutDragMode.ScaleBR);
        if (bx1 - bx0 >= 40)
        {
            Handle(mx, by0, CutDragMode.ResizeTop);
            Handle(mx, by1, CutDragMode.ResizeBottom);
        }
        if (by1 - by0 >= 40)
        {
            Handle(bx0, my, CutDragMode.ResizeLeft);
            Handle(bx1, my, CutDragMode.ResizeRight);
        }
    }

    private void DrawPadHeight(PlotProfile p, float x, float w, Func<float, float> toX, Func<float, float> toY)
    {
        if (p.ElevationOffsetCells == 0 || p.IsPond) return;
        var g = _g;
        float ax = Math.Max(x + 90, toX(-9.5f)), y0 = toY(Math.Max(1, p.ElevationOffsetCells + 1)), y1 = toY(Math.Min(1, p.ElevationOffsetCells + 1));
        g.Rect(ax - 1, y0, 2.5f, y1 - y0, GameLook.Trim);
        g.Rect(ax - 8, y0 - 1, 17, 2.5f, GameLook.Trim);
        g.Rect(ax - 8, y1 - 1, 17, 2.5f, GameLook.Trim);
        for (var dash = x; dash < toX(0) && p.ElevationOffsetCells > 0; dash += 16) g.Rect(dash, y1, 9, 1.5f, GroundGrass);
        var text = PadHeightText(p);
        var tw = g.Measure(text, 17, bold: true);
        g.Box(ax + 12, (y0 + y1) / 2 - 15, tw + 22, 30, GameLook.Page.WithAlpha(235), GameLook.Trim);
        g.Text(text, ax + 23, (y0 + y1) / 2 - 1, 17, GameLook.Ink, bold: true);
        _taken.Add(new(ax - 9, Math.Min(y0, (y0 + y1) / 2 - 16), ax + tw + 36, Math.Max(y1, (y0 + y1) / 2 + 16)));
    }

    private void DrawTotalWidth(RoadProfile road, float y, float h, Func<float, float> toX, Func<float, float> toY)
    {
        float x0 = float.MaxValue, x1 = float.MinValue, low = 0;
        foreach (var b in _editBoxes)
        {
            x0 = Math.Min(x0, b.X0);
            x1 = Math.Max(x1, b.X1);
            low = Math.Min(low, b.Y0);
        }
        if (x0 >= x1) return;
        var g = _g;
        var at = Math.Min(toY(low) + 27, y + h - 46);
        float sx = toX(x0), ex = toX(x1);
        g.Rect(sx, at - 1, ex - sx, 2.5f, GameLook.Trim);
        g.Rect(sx - 1, at - 8, 2.5f, 17, GameLook.Trim);
        g.Rect(ex - 1, at - 8, 2.5f, 17, GameLook.Trim);
        var text = $"{road.TotalWidthMetres:0.#} m";
        var tw = g.Measure(text, 17, bold: true) + 40;
        g.Box((sx + ex - tw) / 2, at - 15, tw, 30, GameLook.Page, GameLook.Trim);
        g.Text(text, (sx + ex) / 2, at - 1, 17, GameLook.Ink, bold: true, align: 0.5f);
        _taken.Add(new(sx - 2, at - 16, ex + 2, at + 16));
    }

    private static string PadHeightText(PlotProfile p) => p.IsPond ? $"{p.PondDepthCells * 0.5f:0.#} m deep" : p.ElevationOffsetCells switch
    {
        0 => "Level with the ground",
        > 0 => $"Raised {p.ElevationOffsetMetres:0.#} m",
        _ => $"Lowered {-p.ElevationOffsetMetres:0.#} m",
    };

    /// <summary>What the note at the pointer says about a part.</summary>
    private static string TellPart(Draft d, int part, CutDragMode mode, bool dragging)
    {
        if (d.Plot is { } p)
        {
            switch (part)
            {
                case PartPad when p.IsPond && mode == CutDragMode.ResizeTop:
                    return (p.WaterDownCells < 0 ? "Water up to the brim" : $"Water {(p.WaterDownCells + 1) * 0.5f:0.#} m below the shore") + (dragging ? "" : ", drag up or down");
                case PartFoundation when p.IsPond:
                    return (p.ShoreCells == 0 ? "No shore" : $"Shore {p.ShoreCells * 0.5f:0.#} m wide") + (dragging ? "" : ", drag left or right");
                case PartPad when mode == CutDragMode.ResizeBottom:
                    return $"Pad {p.PadThicknessCells * 0.5f:0.#} m thick" + (dragging ? "" : ", drag for a thicker pad");
                case PartFoundation when mode != CutDragMode.Move:
                    return p.FoundationCells == 0 ? "Foundation down to the ground" + (dragging ? "" : ", drag for a set thickness")
                        : $"Foundation {p.FoundationCells * 0.5f:0.#} m thick" + (dragging ? "" : ", drag to change it");
                case PartPad or PartFoundation when mode == CutDragMode.Move:
                    return PadHeightText(p) + (dragging ? "" : ", drag up or down");
                case PartSteps:
                    var what = p.Steps == GateSteps.Ramp ? "Ramp" : "Stairs";
                    return dragging || p.Walk is not null ? $"{what} {(p.StepsGoInside ? "inside" : "outside")}"
                        : p.StepsGoInside ? $"{what}, drag outside" : $"{what}, drag inside";
            }
        }
        if (IsWalkPart(part)) return $"{PartName(d, part)}. {TellWalk(d.Plot!.Walk!, part, dragging)}";
        if (part < 0 || part >= d.Parts.Count) return "";
        var b = d.Parts[part];
        return $"{b.Name}, {b.WidthMetres:0.#} m wide, {b.HeightMetres:0.#} m high";
    }

    private void DrawPartTip(string text, Vector2 at, float x, float y, float w, float h, bool acting)
    {
        if (text.Length == 0) return;
        var tw = _g.Measure(text, 17) + 22;
        float tx = Math.Clamp(at.X + 16, x + 6, x + w - tw - 6), ty = Math.Clamp(at.Y - 46, y + 6, y + h - 40);
        _g.Box(tx, ty, tw, 32, GameLook.Tip.WithAlpha(246), acting ? GameLook.Gold : GameLook.TipEdge);
        _g.Text(text, tx + 11, ty + 15, 17, GameLook.Ink);
    }

    /// <summary>The part under the pointer, and what a drag from there does. The chosen part's edges come first.</summary>
    private (int Part, CutDragMode Mode, bool Mirrored) PartAt(Draft d, Vector2 p, Func<float, float> toX, Func<float, float> toY)
    {
        // The top of a pond's water.
        if (d.Plot is { IsPond: true } && _editBoxes.Find(b => b.Look == CutLook.Water) is { X1: > float.MinValue } water && water.X1 > water.X0
            && p.X >= toX(water.X0) && p.X <= toX(water.X1) && MathF.Abs(p.Y - toY(water.Y1)) <= 7
            && !_editBoxes.Exists(b => b.Look != CutLook.Water && b.Part != PartNone && p.X >= toX(b.X0) && p.X <= toX(b.X1) && p.Y >= toY(b.Y1) && p.Y <= toY(b.Y0)))
            return (PartPad, CutDragMode.ResizeTop, false);

        foreach (var chosenOnly in (ReadOnlySpan<bool>)[true, false])
        {
            for (var i = _editBoxes.Count - 1; i >= 0; i--)
            {
                var b = _editBoxes[i];
                if (b.Part == PartNone || b.Look is CutLook.Support or CutLook.Post || (chosenOnly && (b.Part != _part || _alsoParts.Count > 0))) continue;
                float x0 = toX(b.X0), x1 = toX(b.X1), y0 = toY(b.Y1), y1 = toY(b.Y0);
                if (b.Part >= 0 && b.Look != CutLook.Lining)
                {
                    var mode = GrabAt(p, x0, y0, x1, y1);
                    if (mode != CutDragMode.None && !(chosenOnly && mode == CutDragMode.Move)) return (b.Part, mode, b.Mirrored);
                    continue;
                }
                if (p.X < x0 || p.X > x1) continue;
                if (b.Part == PartFoundation && d.Plot is { IsPond: false })
                {
                    // Of the edge between them, the one that is selected gets it.
                    var edge = Math.Clamp((y1 - y0) * 0.28f, 3, 9);
                    if (chosenOnly && MathF.Abs(p.Y - y0) <= 5) return (PartFoundation, CutDragMode.ResizeTop, false);
                    if (p.Y >= y1 - edge && p.Y <= y1 + 6) return (PartFoundation, CutDragMode.ResizeBottom, false);
                }
                if (chosenOnly) continue;
                if (b.Part == PartPad)
                {
                    // A thin pad is only a few pixels high, so there is room to grab it above and below too.
                    var edge = Math.Min(8, (y1 - y0) * 0.3f);
                    if (p.Y >= y0 - 5 && p.Y <= y1 + 6) return (PartPad, p.Y >= y1 - edge && d.Plot is not { IsPond: true } ? CutDragMode.ResizeBottom : CutDragMode.Move, false);
                }
                else if (p.Y >= y0 && p.Y <= y1)
                {
                    return (b.Part, CutDragMode.Move, false);
                }
            }
        }
        return (PartNone, CutDragMode.None, false);
    }

    private static CutDragMode GrabAt(Vector2 p, float x0, float y0, float x1, float y1)
    {
        // Edges leave room to grab the middle of a small part.
        float rx = Math.Clamp((x1 - x0) * 0.28f, 3, 9), ry = Math.Clamp((y1 - y0) * 0.28f, 3, 9);
        if (p.X < x0 - 5 || p.X > x1 + 5 || p.Y < y0 - 5 || p.Y > y1 + 5) return CutDragMode.None;
        bool l = p.X <= x0 + rx, r = p.X >= x1 - rx, t = p.Y <= y0 + ry, b = p.Y >= y1 - ry;
        if (t && l) return CutDragMode.ScaleTL;
        if (t && r) return CutDragMode.ScaleTR;
        if (b && l) return CutDragMode.ScaleBL;
        if (b && r) return CutDragMode.ScaleBR;
        if (l) return CutDragMode.ResizeLeft;
        if (r) return CutDragMode.ResizeRight;
        if (t) return CutDragMode.ResizeTop;
        return b ? CutDragMode.ResizeBottom : CutDragMode.Move;
    }

    private void DragPart(PlannerClientConfig s, Draft d, Vector2 to)
    {
        int dx = (int)MathF.Round(to.X - _cutDragStart.X), dy = (int)MathF.Round(to.Y - _cutDragStart.Y);
        if (dx != 0 || dy != 0) _cutDragMoved = true;
        if (_cutDragGroup.Count > 0)
        {
            if (_cutDragMoved && MoveParts(d, _cutDragGroup, dx, dy, rightSide: _cutDragStart.X >= 0)) ApplyDraft(s, d, immediate: false);
            return;
        }
        if (_cutDragPart >= 0)
        {
            if (_cutDragPart >= d.Parts.Count || _cutDragOriginBox is not { } from) return;
            var next = ApplyCutawayDrag(from, _cutDragMode, _cutDragMirroredSide, dx, dy);
            if (next == d.Parts[_cutDragPart]) return;
            d.Parts[_cutDragPart] = next;
            ApplyDraft(s, d, immediate: false);
            return;
        }
        if (d.Plot is not { } p) return;
        if (IsWalkPart(_cutDragPart))
        {
            if (_walkDragFrom is { } walk && p.Walk is { } its && ResizeWalk(its, walk, _cutDragPart, dx, dy)) ApplyDraft(s, d, immediate: false);
            return;
        }
        if (_cutDragPart == PartSteps)
        {
            if (p.Walk is not null || p.StepsGoInside == to.X < 0) return;
            p.StepsInside = to.X < 0;
            ApplyDraft(s, d, immediate: false, name: null);
            return;
        }
        if (p.IsPond && _cutDragPart == PartFoundation)
        {
            var shore = Math.Clamp(_padDragFrom - dx, PlotProfile.MinShoreCells, PlotProfile.MaxShoreCells);
            if (shore == p.ShoreCells) return;
            p.ShoreCells = shore;
            ApplyDraft(s, d, immediate: false, name: null);
            return;
        }
        if (_cutDragMode == CutDragMode.ResizeTop && _pondDragFrom is { } was)
        {
            var next = was.Clone();
            next.SetWater(was.WaterDownCells - dy);
            if (next.WaterDownCells == p.WaterDownCells) return;
            p.SetWater(next.WaterDownCells);
            p.ElevationOffsetCells = next.ElevationOffsetCells;
            ApplyDraft(s, d, immediate: false, name: null);
            return;
        }
        int height = p.ElevationOffsetCells, thick = p.PadThicknessCells, under = p.FoundationCells;
        if (_cutDragMode == CutDragMode.Move) height = p.ClampOffset(_padDragFrom + dy);
        else if (_cutDragPart == PartFoundation && _cutDragMode == CutDragMode.ResizeBottom) under = dy == 0 && under == 0 ? 0 : Math.Clamp(_foundationDragFrom - dy, 1, PlotProfile.MaxFoundationCells);
        else thick = Math.Clamp(_padDragFrom - dy, 1, 4);
        // Its top is the bottom of the pad: what one gains the other loses.
        if (_cutDragPart == PartFoundation && _cutDragMode == CutDragMode.ResizeTop && thick != p.PadThicknessCells)
            under = Math.Clamp(_foundationDragFrom + _padDragFrom - thick, 1, PlotProfile.MaxFoundationCells);
        if ((height, thick, under) == (p.ElevationOffsetCells, p.PadThicknessCells, p.FoundationCells)) return;
        p.ElevationOffsetCells = height;
        p.PadThicknessCells = thick;
        p.FoundationCells = under;
        ApplyDraft(s, d, immediate: false, name: _cutDragPart == PartFoundation && _cutDragMode != CutDragMode.Move ? "" : null);
    }

    /// <summary>Moves several parts together, as far as all of them can go. False when nothing changes.</summary>
    /// <param name="from">The parts, and where they were.</param>
    /// <param name="rightSide">Which side the move is for. Parts that lie on both sides move the other way on the other one.</param>
    private static bool MoveParts(Draft d, List<(int Part, CrossSectionBox From)> from, int dx, int dy, bool rightSide)
    {
        var bothSides = from.Exists(g => g.From.HasDistinctMirror);
        int Way(CrossSectionBox b)
        {
            if (b.HasDistinctMirror) return b.MinX + b.MaxX >= 0 == rightSide ? 1 : -1;
            // Outwards on both sides: what lies in the middle stays there.
            return bothSides && b.MinX == -b.MaxX ? 0 : 1;
        }

        foreach (var (_, b) in from)
        {
            dy = Math.Clamp(dy, CrossSectionBox.MinCoordY - b.MinY, CrossSectionBox.MaxCoordY - b.MaxY);
            var way = Way(b);
            if (way != 0) dx = way * Math.Clamp(dx * way, CrossSectionBox.MinCoordX - b.MinX, CrossSectionBox.MaxCoordX - b.MaxX);
        }
        var changed = false;
        foreach (var (part, b) in from)
        {
            if (part >= d.Parts.Count) continue;
            var x = dx * Way(b);
            var next = b with { MinX = b.MinX + x, MaxX = b.MaxX + x, MinY = b.MinY + dy, MaxY = b.MaxY + dy };
            changed |= next != d.Parts[part];
            d.Parts[part] = next;
        }
        return changed;
    }

    private static CrossSectionBox ApplyCutawayDrag(CrossSectionBox orig, CutDragMode mode, bool mirroredSide, int dx, int dy)
    {
        var effDx = mirroredSide ? -dx : dx;
        var effMode = mirroredSide
            ? mode switch
            {
                CutDragMode.ResizeLeft => CutDragMode.ResizeRight,
                CutDragMode.ResizeRight => CutDragMode.ResizeLeft,
                CutDragMode.ScaleTL => CutDragMode.ScaleTR,
                CutDragMode.ScaleTR => CutDragMode.ScaleTL,
                CutDragMode.ScaleBL => CutDragMode.ScaleBR,
                CutDragMode.ScaleBR => CutDragMode.ScaleBL,
                _ => mode,
            }
            : mode;

        int x0 = orig.MinX, x1 = orig.MaxX, y0 = orig.MinY, y1 = orig.MaxY;
        var centeredSymmetric = orig.Mirror && orig.MinX == -orig.MaxX;

        switch (effMode)
        {
            case CutDragMode.Move:
            {
                var w = orig.MaxX - orig.MinX;
                var h = orig.MaxY - orig.MinY;
                x0 = Math.Clamp(orig.MinX + effDx, CrossSectionBox.MinCoordX, CrossSectionBox.MaxCoordX - w);
                x1 = x0 + w;
                y0 = Math.Clamp(orig.MinY + dy, CrossSectionBox.MinCoordY, CrossSectionBox.MaxCoordY - h);
                y1 = y0 + h;
                break;
            }
            case CutDragMode.ResizeLeft:
                x0 = Math.Clamp(orig.MinX + effDx, CrossSectionBox.MinCoordX, x1 - 1);
                if (centeredSymmetric) x1 = Math.Clamp(-x0, 1, CrossSectionBox.MaxCoordX);
                break;
            case CutDragMode.ResizeRight:
                x1 = Math.Clamp(orig.MaxX + effDx, x0 + 1, CrossSectionBox.MaxCoordX);
                if (centeredSymmetric) x0 = Math.Clamp(-x1, CrossSectionBox.MinCoordX, -1);
                break;
            case CutDragMode.ResizeTop:
                y1 = Math.Clamp(orig.MaxY + dy, y0 + 1, CrossSectionBox.MaxCoordY);
                break;
            case CutDragMode.ResizeBottom:
                y0 = Math.Clamp(orig.MinY + dy, CrossSectionBox.MinCoordY, y1 - 1);
                break;
            case CutDragMode.ScaleTL:
                x0 = Math.Clamp(orig.MinX + effDx, CrossSectionBox.MinCoordX, x1 - 1);
                if (centeredSymmetric) x1 = Math.Clamp(-x0, 1, CrossSectionBox.MaxCoordX);
                y1 = Math.Clamp(orig.MaxY + dy, y0 + 1, CrossSectionBox.MaxCoordY);
                break;
            case CutDragMode.ScaleTR:
                x1 = Math.Clamp(orig.MaxX + effDx, x0 + 1, CrossSectionBox.MaxCoordX);
                if (centeredSymmetric) x0 = Math.Clamp(-x1, CrossSectionBox.MinCoordX, -1);
                y1 = Math.Clamp(orig.MaxY + dy, y0 + 1, CrossSectionBox.MaxCoordY);
                break;
            case CutDragMode.ScaleBL:
                x0 = Math.Clamp(orig.MinX + effDx, CrossSectionBox.MinCoordX, x1 - 1);
                if (centeredSymmetric) x1 = Math.Clamp(-x0, 1, CrossSectionBox.MaxCoordX);
                y0 = Math.Clamp(orig.MinY + dy, CrossSectionBox.MinCoordY, y1 - 1);
                break;
            case CutDragMode.ScaleBR:
                x1 = Math.Clamp(orig.MaxX + effDx, x0 + 1, CrossSectionBox.MaxCoordX);
                if (centeredSymmetric) x0 = Math.Clamp(-x1, CrossSectionBox.MinCoordX, -1);
                y0 = Math.Clamp(orig.MinY + dy, CrossSectionBox.MinCoordY, y1 - 1);
                break;
        }

        return (orig with { MinX = x0, MaxX = x1, MinY = y0, MaxY = y1 }).Clamped();
    }
}
