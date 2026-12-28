using Kiln;

namespace CityPlanner;

/// <summary>Choosing a style and its variant: two fields that look and work the same, and the list that each of them opens.</summary>
internal sealed partial class PlannerMode
{
    private enum Picker : byte { None, Style, Variant, BridgeStyle, BridgeVariant, Interior, InteriorVariant }

    /// <param name="Section">The heading above it, for the first one of each kind.</param>
    private readonly record struct PickerRow(StyleChoice Choice, string Section, int InSection, bool Favorite);

    private const float PickerHeight = 60; // of a field with its caption

    private Picker _picker;                                    // whose list is open
    private (float X, float Y, float W, float H) _pickerField; // of that one
    private bool _pickerOpened;                                // just now: the list starts at the one in hand
    private string _trashAsked = "";                           // whose bin was clicked once

    private PlannerTool PickerTool => ToolOf(_picker);

    private bool PicksStyle => IsForStyle(_picker);

    private PlannerTool ToolOf(Picker which) => which switch
    {
        Picker.BridgeStyle or Picker.BridgeVariant => PlannerTool.Bridges,
        Picker.Interior or Picker.InteriorVariant => PlannerTool.Interiors,
        _ => _tool,
    };

    private static bool IsForStyle(Picker which) => which is Picker.Style or Picker.BridgeStyle or Picker.Interior;

    private void OpenPicker(Picker which)
    {
        _picker = which;
        _pickerOpened = true;
        _trashAsked = "";
        _rowNaming = null;
    }

    // ---- the fields ----

    /// <summary>A field with its name over it, and something about it at the right.</summary>
    private void DrawPicker(PlannerClientConfig s, Picker which, StyleChoice? from, float x, float y, float w, string note, bool gold)
    {
        var g = _g;
        var (name, id) = which switch
        {
            Picker.Style => ("STYLE", "L.style"),
            Picker.Interior => ("INTERIOR", "L.interior"),
            Picker.InteriorVariant => ("INTERIOR VARIANT", "L.insidevariant"),
            _ => ("VARIANT", "L.variant"),
        };
        var label = g.Text(name, x, y + 9, 15.5f, GameLook.Caption, bold: true);
        g.Text(note, x + w, y + 9, 15.5f, gold ? GameLook.Gold : GameLook.Sub, align: 1, maxW: w - label - 14);
        DrawPickerField(s, which, id, from, x, y + 19, w, 37);
    }

    private void DrawPickerField(PlannerClientConfig s, Picker which, string id, StyleChoice? from, float x, float y, float w, float h)
    {
        var g = _g;
        var style = IsForStyle(which);
        var tool = ToolOf(which);
        var value = from is null ? style ? StyleLabel(s, tool) : "Your own" : style ? from.Name : from.Variant.Name;
        if (_picker == which) _pickerField = (x, y, w, h);
        var did = g.Picker(id, x, y, w, h, value, open: _picker == which, enabled: style || from is not null);
        if (did == 2) OpenPicker(which);
        else if (did != 0 && style) StepStyle(s, tool, did);
        else if (did != 0) StepVariant(s, tool, did);
        // What it is made of shows beside the panel while the pointer or the focus is on it.
        if (!style && from is not null && (g.HasFocus(id) || (!g.Inert && !g.Pad && PointerIn(x, y, w, h)))) _madeOfCard = (DraftOf(s, tool), from, 424, y);
    }

    // ---- the list ----

    private List<PickerRow> PickerRows(PlannerClientConfig s, StyleChoice? from)
    {
        List<PickerRow> rows = [];
        void Add(string section, IEnumerable<StyleChoice> choices, bool favorite = false)
        {
            var first = rows.Count;
            foreach (var c in choices) rows.Add(new(c, rows.Count == first ? section : "", 0, favorite));
            if (rows.Count > first) rows[first] = rows[first] with { InSection = rows.Count - first };
        }

        var tool = PickerTool;
        if (PicksStyle)
        {
            var styles = StylesFor(s, tool);
            Add("Favorites", styles.Where(o => o.Favorite), favorite: true);
            Add(tool == PlannerTool.Interiors ? "Your interiors" : "Your styles", styles.Where(o => o is { Favorite: false, Saved: true }));
            var builtIn = styles.Where(o => o is { Favorite: false, Saved: false });
            if (tool is not (PlannerTool.Plots or PlannerTool.Interiors)) Add("Built in", builtIn);
            else foreach (var group in Enum.GetValues<PlotGroup>()) Add(GroupName(group), builtIn.Where(o => o.Style is PlotStyle style && style.Group == group));
        }
        else if (from is not null)
        {
            var variants = VariantsOf(s, tool, from.Style).Select(v => ChoiceOf(s, tool, from.Style, v)).ToList();
            var marked = variants.Where(o => IsFavoriteVariant(s, tool, o.Style, o.Variant)).ToList();
            variants.RemoveAll(marked.Contains);
            Add("Favorites", marked, favorite: true);
            var own = from.Style as PlayerStyle;
            Add("From the plot", variants.Where(o => o.Variant.IsSame));
            if (own is not null) Add("As you saved it", variants.Where(o => o.Variant == own.Variants[0]));
            Add(own?.Parent is { } parent ? $"From {parent.Name}" : $"Made for this {(tool == PlannerTool.Interiors ? "interior" : "style")}",
                variants.Where(o => o.Variant is { Own: null, IsBiome: false, IsSame: false }));
            Add("Your variants", variants.Where(o => o.Variant.Own is not null && o.Variant != own?.Variants[0]));
            Add("Biomes", variants.Where(o => o.Variant.IsBiome));
        }
        return rows;
    }

    private static int RowInHand(List<PickerRow> rows, StyleChoice? from, bool styles) => from is null ? -1
        : rows.FindIndex(r => ReferenceEquals(r.Choice.Style, from.Style) && (styles || ReferenceEquals(r.Choice.Variant, from.Variant)));

    /// <summary>The list of the field that is open, over everything else.</summary>
    private void DrawPickerList(PlannerClientConfig s)
    {
        if (_picker == Picker.None) return;
        var g = _g;
        var tool = PickerTool;
        var styles = PicksStyle;
        var from = StyleBehind(s, tool, ActiveName(s, tool));
        var rows = PickerRows(s, from);
        if (rows.Count == 0)
        {
            _picker = Picker.None;
            return;
        }
        var inHand = RowInHand(rows, from, styles);

        const float w = 452, sectionH = 31;
        var sections = rows.Count(r => r.Section.Length > 0);
        // The variants of a style move a little closer together where that saves scrolling.
        var room = _bottom - _pickerField.Y - _pickerField.H - 4 - sections * sectionH - 8;
        var rowH = styles ? 57f : Math.Clamp(MathF.Floor(room / rows.Count), 38f, 44f);
        var all = rows.Count * rowH + sections * sectionH + 8;

        // Under the field, or beside the panel where there is too little room for that.
        var (fx, fy, fw, fh) = _pickerField;
        float x = fx, y = fy + fh + 4, h = Math.Min(all, _bottom - y);
        if (h < Math.Min(all, 400))
        {
            x = 424;
            h = Math.Min(all, _bottom - PanelTop - 16);
            y = Math.Clamp(fy + fh / 2 - h / 2, PanelTop + 8, _bottom - 8 - h);
        }
        CoverMap(0, 0, _w, _h);
        g.Group = (int)PadPanel.ViewList;
        // A part of its own, or the cross-section would lie over it.
        g.Place(g.Px(x), g.Px(y));
        g.Ui.BeginChild("S", g.Px(w), g.Px(h), UiChildFlags.None, UiWindowFlags.NoScrollbar | UiWindowFlags.NoScrollWithMouse);
        g.Box(x, y, w, h, GameLook.Tip, GameLook.TipEdge);
        var at = g.BeginScroll("S.list", x + 4, y + 4, w - 8, h - 8);
        float rx = x + 6, rw = all > h ? w - 24 : w - 12;
        int chosen = -1, mark = -1, delete = -1;
        var named = false;
        for (var i = 0; i < rows.Count; i++)
        {
            var (choice, section, count, favorite) = rows[i];
            if (section.Length > 0)
            {
                g.Heading(section, rx + 6, at + sectionH / 2 + 2, rw - 12, $"{count}");
                at += sectionH;
            }
            if (_pickerOpened && i == inHand) g.ScrollTo(at, rowH);
            // The bin is only for what can go by itself: not for how a style was saved, which has a name all the same.
            var own = styles ? choice.Saved : choice.Variant.Own is not null;
            var goes = own && (styles || !choice.Saved || choice.Variant != choice.Style.Variants[0]);
            var asked = goes && _trashAsked == choice.FullName;
            var naming = _rowNaming is { } row && row.IsOf(choice) ? row : null;
            var toolsW = (own ? 38 : 0) + (goes ? 38 : 0);
            var hitW = asked ? rw - 166 : rw - toolsW;
            var starY = at + (styles ? 6 : (rowH - 27) / 2);
            var star = naming is null && StarHit($"S.{i}.star", rx + (styles ? 8 : 6), starY);
            var hit = naming is null ? g.Hit($"S.{i}", rx, at, hitW, rowH - 1) : default;
            if (hit.Clicked) chosen = i;
            if (star || (_favoritePressed && (hit.Hovered || hit.Focused))) mark = i;
            if (!styles && (hit.Hovered || hit.Focused)) _madeOfCard = (new(tool, choice.Road, choice.Plot), choice, x + w + 8, at);
            if (g.InView(at, rowH))
            {
                var on = i == inHand;
                if (hit.Hovered || hit.Focused) g.Rect(rx, at, rw, rowH - 1, GameLook.Hover);
                if (on)
                {
                    g.Rect(rx, at, rw, rowH - 1, GameLook.SelBar.WithAlpha(46));
                    g.Rect(rx, at, 4, rowH - 1, GameLook.SelBar);
                }
                g.Line(rx, at + rowH - 1, rw, GameLook.RowLine);
                var right = rx + hitW - (own ? 4 : 12);
                if (styles)
                {
                    if (tool == PlannerTool.Interiors) DrawThumb(s, choice.Plot!, rx + 8, at + 6, 84, 44);
                    else DrawCutaway(rx + 8, at + 6, 84, 44, choice.Road, choice.Plot, person: false);
                    g.Outline(rx + 8, at + 6, 84, 44, GameLook.Divider);
                    DrawStar(rx + 8, starY, favorite, hit.Hovered || hit.Focused);
                    if (on && !asked && naming is null) g.Icon(Icon.Check, right - 9, at + 19, 18, GameLook.Trim);
                    if (naming is null) g.Text(choice.Name, rx + 104, at + 18, 18, GameLook.Ink, bold: true, maxW: right - 26 - rx - 104);
                    if (naming is null) g.Text(tool == PlannerTool.Interiors ? InsideText(choice.Plot!) : AcrossText(choice.Road, choice.Plot), rx + 104, at + 39, 15.5f, GameLook.Sub, maxW: right - rx - 104);
                }
                else if (naming is null)
                {
                    var icons = asked ? right : right - DrawBlocks(new(tool, choice.Road, choice.Plot), right, at + rowH / 2 - 1);
                    if (on && !favorite && !hit.Hovered && !hit.Focused) g.Icon(Icon.Check, rx + 19, at + rowH / 2 - 1, 17, GameLook.Trim);
                    DrawStar(rx + 6, starY, favorite, hit.Hovered || hit.Focused);
                    g.Text(choice.Variant.Name, rx + 36, at + rowH / 2 - 1, 18, GameLook.Ink, bold: true, maxW: icons - rx - 44);
                }
                if (hit.Focused) g.Outline(rx, at, rw, rowH - 1, GameLook.Gold, 2);
            }
            if (naming is not null)
            {
                var nx = rx + (styles ? 100 : 30);
                named = DrawRowNaming(naming, nx, at + (rowH - 35) / 2, rx + rw - 6 - nx);
                if (named && g.ShowFocus) g.WantFocus($"S.{i}.name", $"S.{i}");
            }
            else if (asked)
            {
                var by = at + (rowH - 37) / 2;
                if (g.Button($"S.{i}.yes", rx + rw - 162, by, 82, 36, "Delete", GameLook.Look.Danger, size: 16)) delete = i;
                if (g.Button($"S.{i}.no", rx + rw - 76, by, 72, 36, "Keep", size: 16)) _trashAsked = "";
            }
            else if (own)
            {
                var pencil = g.Hit($"S.{i}.name", rx + rw - toolsW, at, 38, rowH - 1);
                g.Tooltip($"Rename {(styles ? choice.Name : choice.Variant.Name)}");
                g.Icon(Icon.Edit, rx + rw - toolsW + 19, at + rowH / 2 - 1, 18, pencil.Hovered ? GameLook.Ink : GameLook.Muted);
                if (pencil.Focused) g.Outline(rx + rw - toolsW + 1, at + 4, 36, rowH - 9, GameLook.Gold, 2);
                if (pencil.Clicked) StartNaming(choice, styles);
            }
            if (goes && !asked && naming is null)
            {
                var bin = g.Hit($"S.{i}.bin", rx + rw - 38, at, 38, rowH - 1);
                g.Tooltip($"Delete {(styles ? choice.Name : choice.Variant.Name)}");
                g.Icon(Icon.Trash, rx + rw - 20, at + rowH / 2 - 1, 20, bin.Hovered ? GameLook.Bad : GameLook.Muted);
                if (bin.Focused) g.Outline(rx + rw - 38, at + 4, 36, rowH - 9, GameLook.Gold, 2);
                if (bin.Clicked) _trashAsked = choice.FullName;
            }
            at += rowH;
        }
        g.EndScroll(at);
        g.Ui.EndChild();
        _pickerOpened = false;

        if (_typing is not null) return; // the letters lie over it
        if (named) TakeRowName(s, tool);
        if (mark >= 0)
        {
            if (styles) ToggleFavorite(s, tool, rows[mark].Choice.Name);
            else ToggleFavoriteVariant(s, tool, rows[mark].Choice);
        }
        if (delete >= 0)
        {
            var gone = rows[delete].Choice;
            if (styles) DeleteSavedStyle(s, tool, gone.Name);
            else DeleteSavedVariant(s, tool, gone.Name, gone.Variant.Name);
            _trashAsked = "";
        }
        else if (chosen >= 0)
        {
            _picker = Picker.None;
            if (styles) UseStyle(s, tool, rows[chosen].Choice);
            else UseVariant(s, tool, rows[chosen].Choice);
        }
        else if (_pressed && !PointerIn(x, y, w, h))
        {
            TakeRowName(s, tool);
            _picker = Picker.None;
        }
    }

    /// <summary>The blocks of a style side by side, up to <paramref name="right"/>. Returns how wide they are.</summary>
    private float DrawBlocks(Draft d, float right, float cy)
    {
        const float each = 33;
        var blocks = MaterialsInStyle(d);
        var shown = Math.Min(blocks.Count, 6);
        for (var i = 0; i < shown; i++) _g.ItemIcon(FindMaterialItemId(blocks[i]), right - (shown - i - 0.5f) * each, cy, 30);
        return shown * each;
    }

    // ---- what it is made of ----

    private (Draft Of, StyleChoice From, float X, float Y)? _madeOfCard; // to show in this frame, and beside what

    /// <summary>The blocks of a style, and which parts have each one.</summary>
    private static List<(byte Material, List<int> Parts)> MadeOf(Draft d)
    {
        List<(byte Material, List<int> Parts)> made = [];
        foreach (var part in PartsOf(d))
        {
            if (MaterialOfPart(d, part) is not { } material || (part == PartSteps && StepCount(d.Plot!) == 0)) continue;
            var had = made.FindIndex(o => o.Material == material);
            if (had < 0) made.Add((material, [part]));
            else made[had].Parts.Add(part);
        }
        return made;
    }

    private static string PartNames(Draft d, List<int> parts) => string.Join(", ", parts.Select(p => PartName(d, p)).Distinct());

    private void DrawMadeOfCard(PlannerClientConfig s)
    {
        if (_madeOfCard is not { } card) return;
        _madeOfCard = null;
        var g = _g;
        var made = MadeOf(card.Of);
        var note = MissingBlocks(s, card.Of.Tool, card.From) switch
        {
            0 => "",
            1 => "One block isn't learned yet, so another is used for now.",
            var n => $"{n} blocks aren't learned yet, so others are used for now.",
        };
        const float w = 330, rowH = 47;
        var noteH = note.Length > 0 ? g.WrappedHeight(note, w - 28, 16) + 14 : 0;
        var h = 42 + made.Count * rowH + 6 + noteH;
        var x = card.X;
        var y = Math.Clamp(card.Y - 8, PanelTop + 8, Math.Max(PanelTop + 8, _bottom - h - 8));
        g.Place(g.Px(x), g.Px(y));
        g.Ui.BeginChild("V", g.Px(w) + 2, g.Px(h) + 2, UiChildFlags.None, UiWindowFlags.NoScrollbar | UiWindowFlags.NoScrollWithMouse);
        g.Note(x, y, w, h);
        g.Heading("Made of", x + 14, y + 22, w - 28);
        var row = y + 42;
        foreach (var (material, parts) in made)
        {
            g.ItemIcon(FindMaterialItemId(material), x + 34, row + rowH / 2 - 2, 38);
            g.Text(ResolveMaterialName(material), x + 62, row + 13, 17.5f, GameLook.Ink, bold: true, maxW: w - 76);
            g.Text(PartNames(card.Of, parts), x + 62, row + 33, 15.5f, GameLook.Sub, maxW: w - 76);
            row += rowH;
        }
        if (note.Length > 0) g.Wrapped(note, x + 14, row + 4, w - 28, 16, GameLook.Gold);
        g.Ui.EndChild();
    }
}
