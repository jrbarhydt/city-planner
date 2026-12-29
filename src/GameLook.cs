using Kiln;

namespace CityPlanner;

/// <summary>
/// Draws the planner's own look: frames, buttons, switches, rows and icons from art/ui-sheet.png. Everything here is
/// measured in units, 1080 to a 16:9 screen's height; <see cref="Begin"/> sets how many pixels a unit is.
/// </summary>
internal sealed partial class GameLook : IDisposable
{
    /// <param name="Double">The second click of a double click.</param>
    /// <param name="Right">The right button went down on it.</param>
    public readonly record struct HitState(bool Clicked, bool Hovered, bool Focused, bool Held, bool Double = false, bool Right = false);

    public enum Look : byte { Main, Plain, Danger }

    public static readonly Color Ink = Rgb(0xfffbec), Sub = Rgb(0xc0cdd5), Muted = Rgb(0xa8b2c2), Dark = Rgb(0x252531);
    public static readonly Color PanelTop = Rgb(0x2e3042), PanelBottom = Rgb(0x262b3a), Panel = Rgb(0x313146);
    public static readonly Color Field = Rgb(0x202431), Bar = Rgb(0x1b202d), Page = Rgb(0x151925), Edge = Rgb(0x565a69);
    public static readonly Color FieldEdge = Rgb(0x636575), Rule = Rgb(0x5c5d6a), RowLine = Rgb(0x4a4d5c), Hover = Rgb(0x393e50);
    public static readonly Color On = Rgb(0x464756), SelBar = Rgb(0xcfb481), Trim = Rgb(0xffcb8b), Gold = Rgb(0xf5c558);
    public static readonly Color TabRule = Rgb(0xdfbd7c), FocusFill = Rgb(0xd6d5c6), FocusInk = Rgb(0x222635), FocusSub = Rgb(0x3d4550);
    public static readonly Color Ok = Rgb(0xa1d59d), Info = Rgb(0xa7d5ed), Warn = Rgb(0xffe09b), Bad = Rgb(0xff9c99);
    public static readonly Color ButtonInk = Rgb(0xfff1ba), DangerInk = Rgb(0xffaeae), Caption = Rgb(0xd9bc8a), Divider = Rgb(0x84806e);
    public static readonly Color Tip = Rgb(0x191e2d), TipEdge = Rgb(0xad9671), Key = Rgb(0xdadbd6), KeyShade = Rgb(0xa7a9a9), KeyInk = Rgb(0x222634);
    public static readonly Color MapEdge = new(16, 19, 27, 225), MapWater = Rgb(0xb4dcf5), MapPlot = Rgb(0xdcebb9);
    public static readonly Color StepTop = Rgb(0x50515f), StepBottom = Rgb(0x3c3d4c), StepEdge = Rgb(0x858270);

    private readonly Dictionary<(ArtPiece Piece, float Edge), UiNineSliceOptions> _slices = [];
    private UiImage? _sheet;
    private bool _sheetTried;
    private UiDraw _ui = null!;
    private UiLayer _layer = UiLayer.Window;
    private string _lastId = "";     // the control drawn last; empty when it took no input
    private string _clicked = "";    // for a double click
    private long _clickedAt;

    public UiDraw Ui => _ui;

    /// <summary>Pixels per unit.</summary>
    public float K { get; private set; } = 1f;

    /// <summary>The last input was a controller: keys show as its buttons.</summary>
    public bool Pad { get; private set; }

    /// <summary>Show which control the arrow keys or the controller are on.</summary>
    public bool ShowFocus { get; private set; }

    /// <summary>Controls draw but take no pointer: something lies over them.</summary>
    public bool Inert { get => _inert || Behind; set => _inert = value; }

    /// <summary>Another screen lies over the whole page.</summary>
    public bool Behind { get; set; }

    private bool _inert;

    private bool _mouseClicks;
    private bool _rightPressed;
    private float _clipTop = float.MinValue;
    private float _clipBottom = float.MaxValue;

    private static Color Rgb(int v) => new((byte)(v >> 16), (byte)(v >> 8), (byte)v);

    /// <param name="mouseClicks">The left button is down or was let go in this frame. Kiln's own button focus also clicks,
    /// and that one isn't used here.</param>
    public void Begin(UiDraw ui, float k, bool pad, bool showFocus, bool mouseClicks, bool rightPressed, Logger log)
    {
        Use(ui, k, UiLayer.Window);
        Pad = pad;
        ShowFocus = showFocus;
        Inert = false;
        _mouseClicks = mouseClicks;
        _rightPressed = rightPressed;
        BeginFocus();
        LoadSheet(log);
    }

    /// <summary>For something on the game screen, outside a menu: shapes, art and text, but no controls and no pictures of items.</summary>
    public void BeginHud(UiDraw ui, float k, Logger log)
    {
        Use(ui, k, UiLayer.Background);
        LoadSheet(log);
    }

    private void Use(UiDraw ui, float k, UiLayer layer)
    {
        _ui = ui;
        _layer = layer;
        if (MathF.Abs(k - K) <= 0.0001f) return;
        K = k;
        _slices.Clear();
    }

    private void LoadSheet(Logger log)
    {
        if (_sheetTried) return;
        _sheetTried = true;
        using var stream = typeof(GameLook).Assembly.GetManifestResourceStream("ui-sheet.png");
        if (stream is null)
        {
            log.Warn("menu art: ui-sheet.png is missing from the mod");
            return;
        }
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        _sheet = Kiln.Ui.LoadImage(copy.ToArray());
        if (_sheet is null) log.Warn("menu art: ui-sheet.png didn't load");
    }

    public void Dispose()
    {
        _sheet?.Dispose();
        _sheet = null;
        _sheetTried = false;
    }

    public float Px(float v) => MathF.Round(v * K);

    // ---- shapes ----

    public void Rect(float x, float y, float w, float h, Color color, float round = 0) =>
        _ui.DrawRect(_layer, Px(x), Px(y), Px(x + w), Px(y + h), color, round * K, 0);

    public void Line(float x, float y, float w, Color color) =>
        _ui.DrawRect(_layer, Px(x), Px(y), Px(x + w), Px(y) + Math.Max(1f, Px(1)), color, 0, 0);

    public void Outline(float x, float y, float w, float h, Color color, float thick = 1f)
    {
        var t = Math.Max(1f, Px(thick));
        float x0 = Px(x), y0 = Px(y), x1 = Px(x + w), y1 = Px(y + h);
        _ui.DrawRect(_layer, x0, y0, x1, y0 + t, color, 0, 0);
        _ui.DrawRect(_layer, x0, y1 - t, x1, y1, color, 0, 0);
        _ui.DrawRect(_layer, x0, y0 + t, x0 + t, y1 - t, color, 0, 0);
        _ui.DrawRect(_layer, x1 - t, y0 + t, x1, y1 - t, color, 0, 0);
    }

    public void Box(float x, float y, float w, float h, Color fill, Color edge)
    {
        Rect(x, y, w, h, fill);
        Outline(x, y, w, h, edge);
    }

    public void FadeBox(float x, float y, float w, float h, Color top, Color bottom)
    {
        Rect(x, y, w, h, top);
        Piece(ArtSheet.FadeDown, x, y, w, h, bottom);
    }

    // ---- art ----

    public void Piece(ArtPiece p, float x, float y, float w, float h, Color? tint = null)
    {
        if (_sheet is null) return;
        _ui.NineSliceImage(_sheet, Px(x), Px(y), Px(x + w), Px(y + h), Slice(p, 0, 0), tint, _layer);
    }

    private static readonly UiNineSliceOptions WholePicture = new() { Stretch = true, Source = (0, 0, 1, 1) };

    /// <summary>A picture that the mod drew itself.</summary>
    /// <param name="part">Which part of it, from 0 to 1.</param>
    public void Picture(UiImage image, float x, float y, float w, float h, (float X0, float Y0, float X1, float Y1)? part = null) =>
        _ui.NineSliceImage(image, Px(x), Px(y), Px(x + w), Px(y + h), part is { } p ? new UiNineSliceOptions { Stretch = true, Source = p } : WholePicture, null, _layer);

    private void Nine(ArtPiece p, float x, float y, float w, float h, float border, float edge, bool allSides, Color? tint = null)
    {
        if (_sheet is null) return;
        _ui.NineSliceImage(_sheet, Px(x), Px(y), Px(x + w), Px(y + h), Slice(p, border, edge, allSides), tint, _layer);
    }

    private UiNineSliceOptions Slice(ArtPiece p, float border, float edge, bool allSides = false)
    {
        if (_slices.TryGetValue((p, edge), out var had)) return had;
        // Half a pixel in, so a stretched piece never picks up its neighbour's edge.
        var source = ((p.X + 0.5f) / ArtSheet.Width, (p.Y + 0.5f) / ArtSheet.Height, (p.X + p.W - 0.5f) / ArtSheet.Width, (p.Y + p.H - 0.5f) / ArtSheet.Height);
        var e = MathF.Max(1f, Px(edge));
        var made = edge <= 0
            ? new UiNineSliceOptions { Stretch = true, Source = source }
            : new UiNineSliceOptions
            {
                Source = source,
                Border = (border, allSides ? border : 0, border, allSides ? border : 0),
                Edge = (e, allSides ? e : 0, e, allSides ? e : 0),
            };
        _slices[(p, edge)] = made;
        return made;
    }

    public void Icon(ArtPiece icon, float cx, float cy, float size, Color color) =>
        Piece(icon, cx - size / 2, cy - size / 2, size, size, color);

    public void Frame(float x, float y, float w, float h, bool lit)
    {
        Rect(x, y, w, h, Bar);
        FadeBox(x + 5, y + 5, w - 10, h - 10, PanelTop, PanelBottom);
        Nine(lit ? ArtSheet.Frame : ArtSheet.FrameQuiet, x, y, w, h, 0.4f, 40f, true, lit ? Trim : Divider);
    }

    public void ItemIcon(uint itemId, float cx, float cy, float size)
    {
        if (itemId == 0 || Kiln.Ui.ItemImage(new ItemId(itemId)) is not { } img) return;
        var side = Px(size);
        Place(cx * K - side / 2, cy * K - side / 2);
        _ui.ImageTrimmed(img, side, side);
    }

    // ---- text ----

    /// <summary>Text with its middle at <paramref name="cy"/>; <paramref name="align"/> 0 = from x, 0.5 = around x, 1 = up to x.
    /// Longer than <paramref name="maxW"/> it ends in "…". Returns its width.</summary>
    public float Text(string text, float x, float cy, float size, Color color, bool bold = false, float align = 0, float maxW = 0)
    {
        if (text.Length == 0) return 0;
        using var font = bold ? _ui.Font(UiFont.GameBold) : default;
        var px = size * 1.2f * K;
        var (w, h) = _ui.MeasureText(text, px);
        if (maxW > 0 && w > maxW * K)
        {
            int lo = 0, hi = text.Length - 1;
            while (lo < hi)
            {
                var mid = (lo + hi + 1) / 2;
                if (_ui.MeasureText(text[..mid].TrimEnd() + "\u2026", px).Width <= maxW * K) lo = mid;
                else hi = mid - 1;
            }
            text = text[..lo].TrimEnd() + "\u2026";
            w = _ui.MeasureText(text, px).Width;
        }
        _ui.DrawText(_layer, MathF.Round(x * K - w * align), MathF.Round(cy * K - h / 2), text, color, px);
        return w / K;
    }

    public float Measure(string text, float size, bool bold = false)
    {
        if (text.Length == 0) return 0;
        using var font = bold ? _ui.Font(UiFont.GameBold) : default;
        return _ui.MeasureText(text, size * 1.2f * K).Width / K;
    }

    /// <summary>Text over several lines from its top. Returns its height.</summary>
    public float Wrapped(string text, float x, float y, float w, float size, Color color)
    {
        if (text.Length == 0) return 0;
        var px = size * 1.2f * K;
        _ui.DrawText(_layer, Px(x), Px(y), text, color, px, w * K);
        return WrappedHeight(text, w, size);
    }

    public float WrappedHeight(string text, float w, float size) => _ui.MeasureText(text, size * 1.2f * K, w * K).Height / K;

    /// <summary>A heading with a line and two diamonds after it, and something at its right end.</summary>
    public void Heading(string text, float x, float cy, float w, string right = "", Color? rightColor = null)
    {
        var tw = Text(text.ToUpperInvariant(), x, cy, 16, Caption, bold: true);
        var rw = right.Length > 0 ? Text(right, x + w, cy, 17, rightColor ?? Muted, align: 1) + 10 : 0;
        float x0 = x + tw + 12, x1 = x + w - rw;
        if (x1 - x0 < 24) return;
        Line(x0 + 4, cy, x1 - x0 - 8, Divider);
        Piece(ArtSheet.Diamond, x0 - 1, cy - 4.5f, 9, 9, Caption);
        Piece(ArtSheet.Diamond, x1 - 8, cy - 4.5f, 9, 9, Caption);
    }

    // ---- keys ----

    private float KeyWidth(string key, float h) => Math.Max(h, Measure(key, h * 0.6f, bold: true) + h * 0.52f);

    /// <summary>A key cap, or the controller's button when the player holds one. Returns the width; none: 0.</summary>
    public float KeyCap(string key, UiPadButton? pad, float x, float cy, float h = 24, bool draw = true)
    {
        if (Pad)
            return pad is { } button ? PadHints.DrawGlyph(_ui, Px(x), cy * K, (h + 2) * K, button, draw) / K : 0;
        if (key.Length == 0) return 0;
        var w = KeyWidth(key, h);
        if (!draw) return w;
        Rect(x, cy - h / 2, w, h, KeyShade, 3);
        Rect(x, cy - h / 2, w, h - 2.5f, Key, 3);
        Text(key, x + w / 2, cy - 1.5f, h * 0.6f, KeyInk, bold: true, align: 0.5f);
        return w;
    }

    /// <summary>Text on the map without a box: a dark edge around the letters keeps it readable on any ground.</summary>
    public void MapText(string text, float x, float cy, float size, Color color)
    {
        var o = MathF.Max(1f, MathF.Round(1.6f * K)) / K;
        for (var dx = -1; dx <= 1; dx++)
            for (var dy = -1; dy <= 1; dy++)
                if (dx != 0 || dy != 0) Text(text, x + dx * o, cy + dy * o, size, MapEdge, bold: true);
        Text(text, x, cy, size, color, bold: true);
    }

    // ---- controls ----

    public void Place(float px, float py)
    {
        var c = _ui.Cursor;
        _ui.SetCursor(px - c.WindowX, py - c.WindowY + c.ScrollY);
    }

    /// <summary>A part of the screen that takes the pointer and the focus.</summary>
    /// <param name="adjusts">Left and right change its value.</param>
    public HitState Hit(string id, float x, float y, float w, float h, bool enabled = true, bool adjusts = false)
    {
        _lastId = Inert ? "" : id;
        if (Inert) return default;
        Place(Px(x), Px(y));
        var clicked = _ui.Selectable("##" + id, false, Math.Max(1f, Px(w)), Math.Max(1f, Px(h))) && _mouseClicks && enabled;
        var r = _ui.LastItem;
        // What is in an option's row belongs to that row.
        if (_row.Length == 0 || !IsPartOf(id, _row)) AddSpot(id, x, y, w, h, enabled, adjusts);
        var twice = false;
        if (clicked)
        {
            var now = Environment.TickCount64;
            twice = _clicked == id && now - _clickedAt < 400;
            _clicked = twice ? "" : id;
            _clickedAt = now;
        }
        var hovered = r.Hovered && enabled && !Pad;
        return new HitState(clicked || (TakePress(id) && enabled), hovered, ShowFocus && At == id, r.Active && enabled, twice, hovered && _rightPressed);
    }

    private static bool IsPartOf(string id, string row) =>
        id.StartsWith(row, StringComparison.Ordinal) && (id.Length == row.Length || id[row.Length] == '.');

    /// <summary>What the control drawn last is for.</summary>
    /// <param name="key">Its key on the keyboard, left out with a controller.</param>
    public void Tooltip(string text, string key) => Tooltip(Pad ? text : $"{text} ({key})");

    public void Tooltip(string text)
    {
        if (_lastId.Length == 0) return;
        if (Pad)
        {
            if (At.Length > 0 && IsPartOf(_lastId, At)) _tip = text;
            return;
        }
        using (_ui.FontSize(Px(19)))
            _ui.Tooltip(text);
    }

    /// <summary>What something of more than one part is for: shows wherever the pointer is on it. After its parts, which would lose
    /// the pointer to it.</summary>
    /// <param name="id">What has the focus with a controller.</param>
    public void TipArea(string id, float x, float y, float w, float h, string text)
    {
        if (Inert || text.Length == 0) return;
        if (!Pad)
        {
            Place(Px(x), Px(y));
            _ui.Selectable("##" + id + ".tip", false, Math.Max(1f, Px(w)), Math.Max(1f, Px(h)));
        }
        _lastId = id;
        Tooltip(text);
    }

    /// <summary>The focus is on this control.</summary>
    public bool HasFocus(string id) => ShowFocus && At == id;

    public void FocusRing(float x, float y, float w, float h) => Outline(x - 3, y - 3, w + 6, h + 6, Gold, 2);

    public bool Button(string id, float x, float y, float w, float h, string label, Look look = Look.Plain, ArtPiece? icon = null,
        string key = "", UiPadButton? pad = null, bool enabled = true, float size = 20)
    {
        var hit = Hit(id, x, y, w, h, enabled);
        var art = look == Look.Main ? ArtSheet.ButtonMain : look == Look.Danger ? ArtSheet.ButtonDanger : ArtSheet.Button;
        var tint = !enabled ? new Color(150, 150, 160, 130) : hit.Held ? new Color(200, 200, 200) : Color.White;
        Nine(art, x, y, w, h, 0.24f, look == Look.Main || h >= 42 ? 24 : 9, false, tint);
        if (hit.Hovered && !hit.Held)
        {
            var inset = look == Look.Main ? 24 : 3;
            Rect(x + inset, y + 3, w - inset * 2, h - 6, Ink.WithAlpha(26));
        }
        if (hit.Focused) FocusRing(x, y, w, h);

        var ink = look == Look.Danger ? DangerInk : ButtonInk;
        if (!enabled) ink = ink.WithAlpha(100);
        var cy = y + h / 2 - 1;
        var iconW = icon is null ? 0 : size * 1.15f;
        var keyW = KeyCap(key, pad, 0, 0, size * 1.15f, draw: false);
        var gap = h >= 42 ? 9f : 6f;
        var room = w - (h >= 42 ? 24 : 12) - (iconW > 0 ? iconW + gap : 0) - (keyW > 0 ? keyW + gap : 0);
        var textW = Math.Min(room, Measure(label, size, bold: true));
        var at = x + (w - textW - (iconW > 0 ? iconW + gap : 0) - (keyW > 0 ? keyW + gap : 0)) / 2;
        if (icon is { } i)
        {
            Icon(i, at + iconW / 2, cy, iconW, ink);
            at += iconW + gap;
        }
        Text(label, at, cy, size, ink, bold: true, maxW: room);
        if (keyW > 0) KeyCap(key, pad, at + textW + gap, cy, size * 1.15f);
        return hit.Clicked;
    }

    /// <summary>A small stone button with an icon, or with <paramref name="label"/> after it.</summary>
    public bool IconButton(string id, float x, float y, float w, float h, ArtPiece icon, string label = "", bool enabled = true, float size = 20)
    {
        var hit = Hit(id, x, y, w, h, enabled);
        FadeBox(x, y, w, h, StepTop, StepBottom);
        if (hit.Hovered) Rect(x, y, w, h, Ink.WithAlpha(hit.Held ? (byte)12 : (byte)32));
        Outline(x, y, w, h, StepEdge);
        if (hit.Focused) FocusRing(x, y, w, h);
        var ink = enabled ? ButtonInk : ButtonInk.WithAlpha(80);
        if (label.Length == 0)
        {
            Icon(icon, x + w / 2, y + h / 2, size, ink);
        }
        else
        {
            var tw = Measure(label, 17);
            var at = x + (w - tw - size - 7) / 2;
            Icon(icon, at + size / 2, y + h / 2, size, ink);
            Text(label, at + size + 7, y + h / 2, 17, ink);
        }
        return hit.Clicked;
    }

    /// <summary>A button that stays on: lit, with a gold line under it.</summary>
    public bool Toggle(string id, float x, float y, float w, float h, ArtPiece icon, string label, bool on, bool enabled = true)
    {
        var hit = Hit(id, x, y, w, h, enabled);
        on &= enabled;
        Rect(x, y, w, h, on ? On : hit.Hovered ? Hover : Field);
        Outline(x, y, w, h, FieldEdge);
        if (on) Rect(x, y + h - 3, w, 3, TabRule);
        if (hit.Focused) FocusRing(x, y, w, h);
        var ink = !enabled ? Muted.WithAlpha(110) : on ? Ink : hit.Hovered ? Sub : Muted;
        var tw = label.Length > 0 ? Measure(label, 17) + 7 : 0;
        var at = x + (w - tw - 20) / 2;
        Icon(icon, at + 10, y + h / 2 - 1, 20, ink);
        if (label.Length > 0) Text(label, at + 27, y + h / 2 - 1, 17, ink);
        return hit.Clicked;
    }

    public float SegmentWidth(string[] labels, ArtPiece[]? icons = null)
    {
        var w = 0f;
        for (var i = 0; i < labels.Length; i++)
            w += PartWidth(labels[i], icons is not null);
        return w;
    }

    private float PartWidth(string label, bool icon) => MathF.Ceiling(Measure(label, 17, bold: true)) + 18 + (icon ? 26 : 0);

    /// <summary>One choice of a few, side by side. Returns the one clicked, or -1.</summary>
    public int Segment(string id, float x, float y, float h, string[] labels, int chosen, ArtPiece[]? icons = null, int disabled = -1, string tip = "")
    {
        var w = SegmentWidth(labels, icons);
        Rect(x, y, w, h, Field);
        var at = x;
        var clicked = -1;
        // On an option's row: left and right stop at the end, a press goes round.
        var by = TakeNudge(id);
        var round = by == 0 && TakePress(id);
        if (by != 0 || round)
        {
            var next = chosen;
            do next += round ? 1 : by;
            while (next == disabled);
            if (round && next >= labels.Length) next = disabled == 0 ? 1 : 0;
            if (next >= 0 && next < labels.Length && next != chosen) clicked = next;
        }
        for (var i = 0; i < labels.Length; i++)
        {
            var pw = PartWidth(labels[i], icons is not null);
            var hit = Hit($"{id}.{i}", at, y, pw, h, i != disabled);
            if (tip.Length > 0) Tooltip(tip);
            var on = i == chosen;
            if (on || hit.Hovered) Rect(at, y, pw, h, on ? On : Hover);
            if (on) Rect(at, y + h - 3, pw, 3, TabRule);
            var ink = i == disabled ? Muted.WithAlpha(90) : on ? Ink : hit.Hovered ? Sub : Muted;
            var tx = at + pw / 2;
            if (icons is not null)
            {
                Icon(icons[i], at + 22, y + h / 2 - 1, 20, ink);
                tx += 13;
            }
            Text(labels[i], tx, y + h / 2 - 1, 17, ink, bold: on, align: 0.5f);
            if (hit.Focused) FocusRing(at, y, pw, h);
            if (hit.Clicked && !on) clicked = i;
            at += pw;
        }
        Outline(x, y, w, h, FieldEdge);
        return clicked;
    }

    /// <summary>Minus, a value, plus. Returns -1, 0 or 1.</summary>
    /// <param name="arrows">For a choice out of a list: left and right.</param>
    public int Stepper(string id, float x, float y, float w, float h, string value, bool canLess, bool canMore, bool arrows = false, string tip = "")
    {
        var result = TakeNudge(id);
        if (TakePress(id)) result = 1;
        if (result < 0 ? !canLess : !canMore) result = 0;
        if (IconButton($"{id}.less", x, y, 36, h, arrows ? CityPlanner.Icon.Left : CityPlanner.Icon.Minus, enabled: canLess, size: arrows ? 16 : 20)) result = -1;
        if (tip.Length > 0) Tooltip(tip);
        Rect(x + 36, y, w - 72, h, Field);
        Line(x + 36, y, w - 72, FieldEdge);
        Line(x + 36, y + h - 1, w - 72, FieldEdge);
        Text(value, x + w / 2, y + h / 2 - 1, 18, Ink, align: 0.5f, maxW: w - 76);
        if (IconButton($"{id}.more", x + w - 36, y, 36, h, arrows ? CityPlanner.Icon.Right : CityPlanner.Icon.Plus, enabled: canMore, size: arrows ? 16 : 20)) result = 1;
        if (tip.Length > 0) Tooltip(tip);
        TipArea(id, x + 36, y, w - 72, h, tip);
        return result;
    }

    /// <summary>A bar to drag, with its value beside it. Returns the value it has then.</summary>
    public int Slider(string id, float x, float y, float w, float h, int value, int most, string text, string tip = "")
    {
        const float textW = 50;
        var bar = w - textW;
        var next = Math.Clamp(value + TakeNudge(id), 0, most);
        if (TakePress(id)) next = value < most ? value + 1 : 0;
        var hit = Hit($"{id}.bar", x, y, bar, h);
        if (tip.Length > 0) Tooltip(tip);
        if (hit.Held && _ui.Pointer is { } p) next = Math.Clamp((int)MathF.Round((p.X / K - x - 8) / (bar - 16) * most), 0, most);
        float cy = y + h / 2 - 1, at = x + 8 + (bar - 16) * next / most;
        Box(x, cy - 4, bar, 8, Field, FieldEdge);
        Rect(x + 1, cy - 3, at - x - 1, 6, SelBar);
        Box(at - 7, cy - 12, 14, 24, hit.Held || hit.Hovered ? Gold : Ink, FocusInk);
        Text(text, x + w, cy, 18, HasFocus(id) ? FocusInk : Ink, align: 1);
        return next;
    }

    public void Switch(float right, float cy, bool on, bool enabled = true) =>
        Piece(on ? ArtSheet.SwitchOn : ArtSheet.SwitchOff, right - 56, cy - 13, 56, 26, enabled ? Color.White : new Color(255, 255, 255, 110));

    /// <summary>One out of a list. The field opens the list, and the arrows at its ends go to the one before and the one after.
    /// Returns -1 or 1 for the arrows, 2 for the field.</summary>
    public int Picker(string id, float x, float y, float w, float h, string value, bool open, bool enabled = true)
    {
        var alone = _row != id; // not in an option's row
        if (alone && !Inert) AddSpot(id, x, y, w, h, enabled, adjusts: true);
        _row = id;
        var result = TakeNudge(id);
        if (TakePress(id)) result = 2;
        const float arrow = 36;
        if (IconButton($"{id}.less", x, y, arrow, h, CityPlanner.Icon.Left, enabled: enabled, size: 16)) result = -1;
        if (IconButton($"{id}.more", x + w - arrow, y, arrow, h, CityPlanner.Icon.Right, enabled: enabled, size: 16)) result = 1;
        float fx = x + arrow, fw = w - arrow * 2;
        var hit = Hit($"{id}.list", fx, y, fw, h, enabled);
        Rect(fx, y, fw, h, open ? On : hit.Hovered ? Hover : Field);
        Line(fx, y, fw, open ? SelBar : FieldEdge);
        Line(fx, y + h - 1, fw, open ? SelBar : FieldEdge);
        Text(value, fx + 12, y + h / 2 - 1, 18.5f, enabled ? Ink : Muted, bold: true, maxW: fw - 44);
        if (enabled) Icon(CityPlanner.Icon.Down, fx + fw - 17, y + h / 2, 16, Caption);
        if (hit.Clicked) result = 2;
        if (alone && HasFocus(id)) FocusRing(x, y, w, h);
        return enabled ? result : 0;
    }

    /// <summary>A field that opens a list.</summary>
    public bool Dropdown(string id, float x, float y, float w, float h, string label, bool open, ArtPiece? icon = null)
    {
        var hit = Hit(id, x, y, w, h);
        Rect(x, y, w, h, open ? On : hit.Hovered ? Hover : Field);
        Outline(x, y, w, h, open ? SelBar : FieldEdge);
        if (hit.Focused) FocusRing(x, y, w, h);
        var at = x + 11;
        if (icon is { } i)
        {
            Icon(i, at + 10, y + h / 2, 21, Caption);
            at += 28;
        }
        Text(label, at, y + h / 2 - 1, 17, Ink, maxW: x + w - 32 - at);
        Icon(CityPlanner.Icon.Down, x + w - 18, y + h / 2, 16, Caption);
        return hit.Clicked;
    }

    public const float RowHeight = 46;

    /// <summary>The start of an option's row: its icon and name. The control goes at its right end, 8 in.</summary>
    public void Row(string id, float x, float y, float w, ArtPiece icon, string label, bool dim = false)
    {
        if (_row != id && !Inert) AddSpot(id, x, y, w, RowHeight, enabled: true, adjusts: true);
        _row = id;
        var focus = HasFocus(id);
        if (focus)
        {
            Rect(x, y + 1, w, RowHeight - 2, FocusFill);
            Rect(x, y + 1, 4, RowHeight - 2, Rgb(0xb98a2a));
            Outline(x - 3, y - 2, w + 6, RowHeight + 4, Gold, 2);
        }
        else
        {
            Line(x, y + RowHeight - 1, w, RowLine);
        }
        var cy = y + RowHeight / 2 - 1;
        Icon(icon, x + 21, cy, 23, focus ? FocusInk : dim ? Caption.WithAlpha(110) : Caption);
        Text(label, x + 44, cy, 19, focus ? FocusInk : dim ? Muted : Ink);
    }

    /// <summary>An on/off row; the whole row takes the click. True when it was switched.</summary>
    public bool SwitchRow(string id, float x, float y, float w, ArtPiece icon, string label, bool on, string note = "", bool dimOff = false)
    {
        var by = TakeNudge(id);
        var hit = Hit(id, x, y, w, RowHeight, adjusts: true);
        if (hit.Hovered && !HasFocus(id)) Rect(x, y, w, RowHeight - 1, Hover);
        _row = id;
        Row(id, x, y, w, icon, label, dimOff && !on);
        var cy = y + RowHeight / 2 - 1;
        Switch(x + w - 8, cy, on);
        Text(note, x + w - 73, cy, 16, HasFocus(id) ? FocusSub : Sub, align: 1);
        return hit.Clicked || (by != 0 && by > 0 != on);
    }

    private float _fieldHeight = 30; // of a text field, as the game last drew one

    /// <summary>The field that was pressed with a controller: it is typed in with letters on the screen.</summary>
    public (string Id, string Text, string Hint, int Max)? WantsLetters { get; set; }

    /// <summary>What was typed that way, for the field to take.</summary>
    public (string Id, string Text)? Letters { get; set; }

    /// <summary>Whether the field drawn last is being typed in.</summary>
    public bool FieldActive { get; private set; }

    /// <summary>A field to type in. True when the text changed.</summary>
    /// <param name="max">How many characters can be typed.</param>
    /// <param name="focus">Starts typing in it, without a click.</param>
    public bool TextField(string id, float x, float y, float w, float h, ref string value, string hint, float size, bool lit, int max,
        ArtPiece? start = null, ArtPiece? end = null, bool focus = false)
    {
        FieldActive = false;
        Rect(x, y, w, h, Field);
        Outline(x, y, w, h, lit ? Gold : FieldEdge);
        var from = x + (start is null ? 5 : 36);
        var to = x + w - (end is null ? 4 : 36);
        if (start is { } s) Icon(s, x + 21, y + h / 2, 20, Muted);
        if (end is { } e) Icon(e, x + w - 20, y + h / 2, 18, Muted);
        var typed = false;
        if (Letters is { } letters && letters.Id == id)
        {
            typed = value != letters.Text;
            value = letters.Text;
            Letters = null;
        }
        var pressed = false;
        if (!Inert)
        {
            AddSpot(id, x, y, w, h, enabled: true, adjusts: false);
            pressed = TakePress(id);
        }
        if (Inert || Pad)
        {
            Text(value.Length > 0 ? value : hint, from + 6, y + h / 2 - 1, size, value.Length > 0 ? Ink : Muted, maxW: to - from - 8);
            if (pressed) WantsLetters = (id, value, hint, max);
            if (HasFocus(id)) FocusRing(x, y, w, h);
            return typed;
        }
        bool changed;
        using (_ui.FontSize(size * 1.2f * K))
        using (_ui.PushColor(UiColorSlot.FrameBg, new Color(0, 0, 0, 0)))
        using (_ui.PushColor(UiColorSlot.Text, Ink))
        {
            Place(Px(from), Px(y + (h - _fieldHeight) / 2));
            _ui.NextItemWidth(Px(to - from));
            if (pressed || focus) _ui.FocusKeyboardHere();
            // The field counts bytes and can't be typed in when there are more. A longer text can be made shorter.
            changed = _ui.InputText("##" + id, ref value, Math.Max(value.Length, max) + System.Text.Encoding.UTF8.GetByteCount(value) - value.Length);
        }
        var r = _ui.LastItem;
        if (r.MaxY - r.MinY > 4) _fieldHeight = (r.MaxY - r.MinY) / K;
        FieldActive = r.Active;
        if (r.Active || HasFocus(id)) Outline(x, y, w, h, Gold, 2);
        if (!r.Active && value.Length == 0) Text(hint, from + 6, y + h / 2 - 1, size, Muted);
        return changed || typed;
    }

    // ---- lists ----

    /// <summary>A part that scrolls. Draw its rows with their top at the returned value; call <see cref="EndScroll"/> after.</summary>
    public float BeginScroll(string id, float x, float y, float w, float h)
    {
        Place(Px(x), Px(y));
        _ui.BeginChild(id, Px(w), Px(h), UiChildFlags.NavFlattened);
        _clipTop = y;
        _clipBottom = y + h;
        _areas.Add(new ScrollArea(id, y, h));
        _area = _areas.Count - 1;
        return y - _ui.Cursor.ScrollY / K;
    }

    /// <summary>Whether a row at <paramref name="y"/> can be seen in the list it is in.</summary>
    public bool InView(float y, float h) => y + h > _clipTop && y < _clipBottom;

    /// <param name="bottom">Where the last row ends.</param>
    public void EndScroll(float bottom)
    {
        // Something at the end tells the list how far it can scroll.
        Place(_ui.Cursor.WindowX, Px(bottom));
        _ui.Spacing();
        ScrollToFocus();
        _area = -1;
        _ui.EndChild();
        _clipTop = float.MinValue;
        _clipBottom = float.MaxValue;
    }

    /// <summary>A small framed note, as the game's tooltips.</summary>
    public void Note(float x, float y, float w, float h) => Box(x, y, w, h, Tip.WithAlpha(244), TipEdge);
}
