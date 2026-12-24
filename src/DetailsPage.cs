using System.Numerics;
using Kiln;

namespace CityPlanner;

/// <summary>The Details page: the styles on the left, the cross-section and its materials in the middle, the parts and all
/// options on the right. Sizes are in <see cref="GameLook"/>'s units.</summary>
internal sealed partial class PlannerMode
{
    private enum PlannerTab : byte { Map = 0, RoadDetails = 1, CanalDetails = 2, BridgeDetails = 3, PlotDetails = 4 }
    private enum DetailsKind : byte { Road = 0, Canal = 1, Bridge = 2 }

    private PlannerTab _tab = PlannerTab.Map;
    private PlannerTool _partTool; // the tool that the selected part belongs to
    private int _partNames;
    private float _partsHeight;   // of what the right side holds, in the last frame
    private string _trashAsked = ""; // the saved style whose bin was clicked once
    private readonly List<RoadMaterial> _shownMaterials = [];
    private (byte Material, long At, Vector2 Where) _quickUsed; // clicked last in the row above the list
    private bool _quickTwice;     // and now once more

    private void DrawDetailsPage(PlannerClientConfig s, bool creative)
    {
        KeepForUndo(s);
        var d = DraftOf(s, _tool);
        if (_partTool != _tool || !HasPart(d, _part)) ChoosePart(FirstPart(d), add: false);
        _partTool = _tool;
        // Another style, or parts that were added or taken away: the numbers of the others stand for something else now.
        var names = new HashCode();
        foreach (var b in d.Parts) names.Add(b.Name);
        if (names.ToHashCode() is var now && now != _partNames) _alsoParts.Clear();
        _partNames = now;
        _alsoParts.RemoveWhere(part => !HasPart(d, part));

        const float midX = 428;
        var rightX = _w - 24 - RightW - 36;
        var midW = rightX - 12 - midX;
        var materialsH = Math.Clamp((_bottom - PanelTop) * 0.33f, 306, 380);
        if (!DrawStylesPanel(s, d)) return;
        DrawCrossSectionPanel(s, d, midX, PanelTop, midW, _bottom - PanelTop - materialsH - 12);
        DrawMaterialsPanel(s, d, midX, _bottom - materialsH, midW, materialsH, creative);
        DrawPartsPanel(s, d, rightX, PanelTop, RightW + 48, _bottom - PanelTop);
    }

    // ---- left: styles ----

    /// <summary>False when another tool was chosen: its page starts in the next frame.</summary>
    private bool DrawStylesPanel(PlannerClientConfig s, Draft d)
    {
        var g = _g;
        g.Group = (int)PadPanel.Left;
        g.Frame(12, PanelTop, 404, _bottom - PanelTop, IsLit(PadPanel.Left, 12, PanelTop, 404, _bottom - PanelTop));
        DrawToolTabs();
        if (_tab != DetailsTabOf(_tool))
        {
            _tab = DetailsTabOf(_tool);
            return false;
        }
        var y = DrawSaveCard(s, d, 186) + 22;
        var end = _bottom - 22;
        if (_stylesOpen == StylesOpen.AutoBridge)
        {
            DrawStyleList(s, y, end);
            return true;
        }

        var styles = StylesFor(s, _tool);
        var active = ActiveName(s, _tool);
        var from = StyleBehind(s, _tool, active)?.Name ?? "";
        // Favorites, the player's own, and the ones that come with the mod.
        int favorites = styles.Count(o => o.Favorite), own = styles.Count(o => o is { Favorite: false, Saved: true }), builtIn = styles.Count - favorites - own;
        var ownNote = !styles.Exists(o => o.Saved);

        const float rowH = 57;
        var height = styles.Count * rowH + (favorites > 0 ? 36 : 0) + (own > 0 ? 36 : ownNote ? 82 : 0) + (builtIn > 0 ? 36 : 0);
        y -= 14;
        var rowW = height > end - y ? LeftW - 14 : LeftW;
        var at = g.BeginScroll("L.styles", LeftX - 4, y, LeftW + 8, end - y);
        var top = at;
        StyleChoice? chosen = null;
        var delete = "";
        var mark = "";
        void Section(string title, int count)
        {
            at += at > top ? 20 : 16;
            g.Heading(title, LeftX, at, rowW, $"{count}");
            at += 16;
        }
        for (var i = 0; i < styles.Count; i++)
        {
            if (i == 0 && favorites > 0) Section("Favorites", favorites);
            if (i == favorites && own > 0) Section("Your styles", own);
            if (i == favorites && ownNote)
            {
                Section("Your styles", 0);
                g.Wrapped("Change something and press Save to keep it here.", LeftX, at + 3, rowW - 12, 16, GameLook.Sub);
                at += 46;
            }
            if (i == favorites + own) Section("Built in", builtIn);
            var style = styles[i];
            var asked = style.Saved && style.Name == _trashAsked;
            var hitW = !style.Saved ? rowW : asked ? rowW - 166 : rowW - 44;
            var star = StarHit($"L.styles.{i}.star", LeftX + 9, at + 6);
            var hit = g.Hit($"L.styles.{i}", LeftX, at, hitW, rowH - 1);
            if (hit.Clicked) chosen = style;
            if (star || (_favoritePressed && (hit.Hovered || hit.Focused))) mark = style.Name;
            if (g.InView(at, rowH))
            {
                var on = style.Name.Equals(from, StringComparison.OrdinalIgnoreCase);
                if (hit.Hovered) g.Rect(LeftX, at, rowW, rowH - 1, GameLook.Hover);
                if (on)
                {
                    g.Rect(LeftX, at, rowW, rowH - 1, GameLook.SelBar.WithAlpha(46));
                    g.Rect(LeftX, at, 4, rowH - 1, GameLook.SelBar);
                }
                g.Line(LeftX, at + rowH - 1, rowW, GameLook.RowLine);
                DrawCutaway(LeftX + 9, at + 6, 84, 44, style.Road, style.Plot, person: false);
                g.Outline(LeftX + 9, at + 6, 84, 44, GameLook.Divider);
                DrawStar(LeftX + 9, at + 6, style.Favorite, hit.Hovered || hit.Focused);
                g.Text(style.Name, LeftX + 104, at + 18, 18, GameLook.Ink, bold: true, maxW: hitW - 112);
                if (!asked) g.Text(AcrossText(style.Road, style.Plot), LeftX + 104, at + 39, 15.5f, GameLook.Sub, maxW: hitW - 112);
                if (hit.Focused) g.Outline(LeftX, at, rowW, rowH - 1, GameLook.Gold, 2);
            }
            if (asked)
            {
                if (g.Button($"L.styles.{i}.yes", LeftX + rowW - 162, at + 10, 82, 36, "Delete", GameLook.Look.Danger, size: 16)) delete = style.Name;
                if (g.Button($"L.styles.{i}.no", LeftX + rowW - 76, at + 10, 72, 36, "Keep", size: 16)) _trashAsked = "";
            }
            else if (style.Saved)
            {
                var bin = g.Hit($"L.styles.{i}.bin", LeftX + rowW - 42, at, 42, rowH - 1);
                g.Tooltip($"Delete {style.Name}");
                g.Icon(Icon.Trash, LeftX + rowW - 21, at + rowH / 2 - 1, 20, bin.Hovered ? GameLook.Bad : GameLook.Muted);
                if (bin.Focused) g.Outline(LeftX + rowW - 40, at + 6, 38, 44, GameLook.Gold, 2);
                if (bin.Clicked) _trashAsked = style.Name;
            }
            at += rowH;
        }
        g.EndScroll(Math.Max(at, top + height));
        if (mark.Length > 0) ToggleFavorite(s, _tool, mark);

        if (delete.Length > 0)
        {
            DeleteSavedStyle(s, _tool, delete);
            _trashAsked = "";
        }
        if (chosen is null) return true;
        _trashAsked = "";
        _nameTyped = false;
        chosen.Choose(s);
        return true;
    }

    /// <summary>The style in hand, its name, and keeping it. Returns where the card ends.</summary>
    private float DrawSaveCard(PlannerClientConfig s, Draft d, float y)
    {
        var g = _g;
        const float inX = LeftX + 12, inW = LeftW - 24;
        var active = ActiveName(s, _tool);
        var from = StyleBehind(s, _tool, active);
        var what = from is null ? "New" : Difference(d, from);
        var changed = what is not null;
        var noun = ToolNoun(_tool).ToLowerInvariant();

        // A name the player wrote stays until another style or item is in hand.
        var writtenFor = $"{_tool} {from?.Name} {_edited?.GetHashCode()}";
        if (writtenFor != _nameFieldFor) _nameTyped = false;
        _nameFieldFor = writtenFor;
        var given = from is null ? (active.Length > 0 && !active.StartsWith("Custom ", StringComparison.Ordinal) ? active : $"My {ToolNoun(_tool)}")
            : !changed || from.Saved ? from.Name
            : NewName(s, _tool, from, what!);
        if (!_nameTyped) _nameField = given;
        var name = _nameField.Replace("::", ":").Trim();
        var isBuiltIn = StylesFor(s, _tool).Exists(o => !o.Saved && o.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        var renamed = from is not null && !name.Equals(from.Name, StringComparison.OrdinalIgnoreCase);
        var canSave = name.Length > 0 && !isBuiltIn && (changed || renamed);

        var end = y + 316;
        var editing = _edited is not null;
        g.Box(LeftX, y, LeftW, end - y, GameLook.Dark, editing ? GameLook.Gold : GameLook.Edge);
        if (_edited is { } item)
        {
            g.Rect(LeftX, y, LeftW, 37, GameLook.Gold);
            g.Icon(Icon.Edit, LeftX + 24, y + 18, 21, GameLook.FocusInk);
            g.Text($"Editing {ItemName(item)}", LeftX + 43, y + 18, 19, GameLook.FocusInk, bold: true);
            g.Text(ReplacingId(item) != 0 ? "Built" : IsJustDrawn ? "Just drawn" : "Planned", LeftX + LeftW - 13, y + 18, 16, GameLook.FocusInk, align: 1);
        }
        else
        {
            g.Heading(changed ? "Changed" : "Now placing", inX, y + 18, inW, changed ? $"For new {noun}s" : from!.Saved ? "Your style" : "Built in");
        }

        var at = y + 45;
        DrawCutaway(inX, at, inW, 132, d.Road, d.Plot);
        g.Outline(inX, at, inW, 132, GameLook.Divider);
        at += 141;
        if (g.TextField("L.name", inX, at, inW, 40, ref _nameField, "Name", 19, lit: canSave, MaxStyleName, end: Icon.Edit)) _nameTyped = true;
        at += 54;
        var note = isBuiltIn && changed ? "A built-in style has that name"
            : changed && from is null ? "Not saved"
            : changed && from!.Saved ? renamed ? "Saves as a new style" : "Changed since you saved it"
            : changed ? $"Not saved. Based on {from!.Name}"
            : renamed && canSave ? "Saves under the new name"
            : from!.Saved ? "Saved in Your Styles" : "No changes";
        g.Icon(changed || canSave ? Icon.Info : Icon.Check, inX + 10, at, 18, changed || canSave ? GameLook.Gold : GameLook.Sub);
        g.Text(note, inX + 26, at, 16.5f, changed || canSave ? GameLook.Gold : GameLook.Sub, maxW: inW - 28);
        at += 21;
        if (g.Button("L.save", inX, at, 188, 44, "Save", canSave ? GameLook.Look.Main : GameLook.Look.Plain, Icon.Save, pad: UiPadButton.Menu, enabled: canSave) || (_savePressed && canSave))
            SaveStyle(s, d, name);
        _savePressed = false;
        g.Tooltip(canSave ? $"Keeps {name} in Your Styles. You can also build with it without saving." : "Lights up when you change something.");
        if (g.Button("L.unchange", inX + 196, at, inW - 196, 44, "Undo Changes", enabled: changed && (from is not null || _styleBefore.Count > 0), size: 16))
        {
            _nameTyped = false;
            if (from is not null) from.Choose(s);
            else UndoStyleChange(s, all: true);
        }
        g.Tooltip(from is not null ? $"Back to {from.Name} as it was" : "Back to how it was");
        return end;
    }

    // ---- middle: the cross-section ----

    private void DrawCrossSectionPanel(PlannerClientConfig s, Draft d, float x, float y, float w, float h)
    {
        var g = _g;
        g.Group = (int)PadPanel.Bar;
        g.Frame(x, y, w, h, IsLit(PadPanel.Middle, x, y, w, h));
        float ix = x + 24, iw = w - 48;
        var tw = g.Text("CROSS-SECTION", ix, y + 41, 27, GameLook.Ink, bold: true);
        g.Text(_tool == PlannerTool.Plots ? "The edge of the plot" : $"Seen along the {ToolNoun(_tool).ToLowerInvariant()}", ix + tw + 16, y + 42, 17.5f, GameLook.Sub);
        if (g.IconButton("D.fit", ix + iw - 68, y + 24, 68, 36, Icon.Fit, "Fit", size: 17)) FitCrossSection();
        var zoom = g.Stepper("D.zoom", ix + iw - 220, y + 24, 140, 36, $"{_cutZoom * 100:0}%", _cutZoom > 0.51f, _cutZoom < 3.99f);
        if (zoom != 0) _cutZoom = Math.Clamp(_cutZoom * (zoom > 0 ? 1.25f : 0.8f), 0.5f, 4f);

        var picY = y + 72;
        var picH = h - 72 - 68;
        DrawCrossSection(s, d, ix, picY, iw, picH);

        // ---- adding a part ----
        var adds = AddableParts(_tool);
        var ay = picY + picH + 12;
        var from = ix + g.Text("ADD PART", ix, ay + 20, 16, GameLook.Caption, bold: true) + 14;
        var each = (ix + iw - from - (adds.Length - 1) * 8) / adds.Length;
        for (var i = 0; i < adds.Length; i++)
        {
            var (label, kind) = adds[i];
            var steps = d.Plot is not null && kind is null;
            var can = CanAdd(d, kind);
            var bx = from + i * (each + 8);
            var hit = g.Hit($"D.add.{i}", bx, ay, each, 40, can);
            g.FadeBox(bx, ay, each, 40, GameLook.StepTop, GameLook.StepBottom);
            if (hit.Hovered) g.Rect(bx, ay, each, 40, GameLook.Ink.WithAlpha(hit.Held ? (byte)12 : (byte)32));
            g.Outline(bx, ay, each, 40, GameLook.StepEdge);
            if (hit.Focused) g.FocusRing(bx, ay, each, 40);
            var lw = g.Measure(label, 17);
            var sx = bx + (each - lw - 23) / 2;
            var color = AddColor(d, kind);
            g.Box(sx, ay + 12, 15, 15, can ? color : color.WithAlpha(90), new Color(255, 255, 255, can ? (byte)120 : (byte)50));
            g.Text(label, sx + 23, ay + 19, 17, can ? GameLook.ButtonInk : GameLook.ButtonInk.WithAlpha(80), maxW: each - 30);
            if (steps) g.Tooltip("Stairs from the gate to the ground, on a raised or lowered plot");
            if (hit.Clicked) AddPart(s, d, kind);
        }
        if (g.Pad && _padPanel == PadPanel.Bar) g.Outline(ix - 7, ay - 7, iw + 14, 54, GameLook.Gold, 2);
    }

    private static (string Label, RoadBoxKind? Kind)[] AddableParts(PlannerTool tool) => tool switch
    {
        PlannerTool.Canals => [("Water", RoadBoxKind.Water), ("Dig Out", RoadBoxKind.Carve), ("Canal Wall", RoadBoxKind.Wall), ("Wall Cap", RoadBoxKind.Curb),
            ("Walkway", RoadBoxKind.Sidewalk), ("Canal Bed", RoadBoxKind.Foundation)],
        PlannerTool.Bridges => [("Deck", RoadBoxKind.Roadway), ("Beam", RoadBoxKind.Foundation), ("Curb", RoadBoxKind.Curb), ("Walkway", RoadBoxKind.Sidewalk),
            ("Railing", RoadBoxKind.Wall), ("Median", RoadBoxKind.Median), ("Piers", null)],
        PlannerTool.Plots => [("Wall", RoadBoxKind.Wall), ("Wall Top", RoadBoxKind.Curb), ("Hedge", RoadBoxKind.Median), ("Path", RoadBoxKind.Sidewalk),
            ("Base", RoadBoxKind.Foundation), ("Moat", RoadBoxKind.Water), ("Stairs", null)],
        _ => [("Road", RoadBoxKind.Roadway), ("Curb", RoadBoxKind.Curb), ("Sidewalk", RoadBoxKind.Sidewalk), ("Median", RoadBoxKind.Median),
            ("Wall", RoadBoxKind.Wall), ("Foundation", RoadBoxKind.Foundation)],
    };

    private static bool CanAdd(Draft d, RoadBoxKind? kind) =>
        kind is not null ? CanAddBox(d)
        : d.Plot is { } plot ? plot.Steps == GateSteps.None || plot.GateWidthCells == 0
        : d.Road!.Bridge?.PierSpacingCells == 0;

    private static Color AddColor(Draft d, RoadBoxKind? kind) => kind is { } k ? BoxKindColor(k) : d.Plot is not null ? ZoneStepFill : ZoneFoundFill;

    /// <param name="cellX">Where to put it, if it doesn't lie in the middle. A road's side parts go to both sides.</param>
    private void AddPart(PlannerClientConfig s, Draft d, RoadBoxKind? kind, float? cellX = null)
    {
        if (kind is { } k)
        {
            var part = NewPart(d, k);
            if (cellX is { } x && part.MinX != -part.MaxX)
            {
                if (d.Plot is null) x = Math.Abs(x);
                var wide = part.MaxX - part.MinX;
                var from = Math.Clamp((int)MathF.Round(x - wide / 2f), d.Plot is null ? 0 : CrossSectionBox.MinCoordX, CrossSectionBox.MaxCoordX - wide);
                part = part with { MinX = from, MaxX = from + wide };
            }
            d.Parts.Add(part);
            ChoosePart(d.Parts.Count - 1, add: false);
            ApplyDraft(s, d);
        }
        else if (d.Plot is { } plot)
        {
            if (plot.Steps == GateSteps.None) plot.Steps = GateSteps.Stairs;
            if (plot.GateWidthCells == 0) plot.GateWidthCells = 4;
            ChoosePart(PartSteps, add: false);
            ApplyDraft(s, d);
        }
        else if (d.Road?.Bridge is { } bridge)
        {
            ChoosePart(PartPiers, add: false);
            ApplyBridge(s, d.Road, bridge with { PierSpacingCells = 16 }, "");
        }
    }

    private void ApplyBridge(PlannerClientConfig s, RoadProfile road, BridgeSpec spec, string? name) =>
        ApplyProfileChange(s, new RoadProfile(road.FallbackMaterial, road.Boxes, sealEnds: false, bridge: spec), immediatePreview: true, name, DetailsKind.Bridge);

    private static CrossSectionBox NewPart(Draft d, RoadBoxKind kind)
    {
        CrossSectionBox Make(string name, int x0, int x1, int y0, int y1, bool mirror, bool fill, bool clear, byte material = 0) =>
            new CrossSectionBox(name, kind, x0, x1, y0, y1, material, mirror, fill, clear).Clamped();

        if (d.Plot is { } plot)
        {
            var outside = Math.Max(0, (int)MathF.Ceiling(plot.MaxOuterCells));
            var wallTop = 5;
            foreach (var b in plot.PerimeterBoxes)
                if (b.Kind == RoadBoxKind.Wall) wallTop = b.MaxY;
            return kind switch
            {
                RoadBoxKind.Wall => Make("Wall", 0, 1, 1, 5, false, false, true),
                RoadBoxKind.Curb => Make("Wall Top", 0, 1, wallTop, wallTop + 1, false, false, false),
                RoadBoxKind.Median => Make("Hedge", 0, 1, 1, 3, false, false, true),
                RoadBoxKind.Sidewalk => Make("Path", outside, outside + 2, 0, 1, false, true, true),
                RoadBoxKind.Water => Make("Moat", outside, outside + 4, -3, 0, false, false, true),
                _ => Make("Base", 0, 1, -3, 1, false, true, false),
            };
        }

        var road = d.Road!;
        var outer = (int)MathF.Ceiling(road.RightOuterCells);
        var lane = road.FallbackMaterial;
        return d.Tool switch
        {
            PlannerTool.Canals => kind switch
            {
                RoadBoxKind.Water => Make("Water", -4, 4, -4, 0, false, false, true),
                RoadBoxKind.Carve => Make("Dig Out", -4, 4, 0, 4, false, false, false),
                RoadBoxKind.Wall => Make("Canal Wall", outer, outer + 1, -5, 1, true, true, false),
                RoadBoxKind.Curb => Make("Wall Cap", Math.Max(1, outer - 1), outer, 1, 2, true, false, true),
                RoadBoxKind.Sidewalk => Make("Walkway", outer, outer + 3, 0, 1, true, true, true),
                _ => Make("Canal Bed", -outer, outer, -5, -4, false, true, false),
            },
            PlannerTool.Bridges => kind switch
            {
                RoadBoxKind.Roadway => Make("Deck", -3, 3, 0, 1, false, false, true, lane),
                RoadBoxKind.Curb => Make("Curb", outer, outer + 1, 0, 1, true, false, true),
                RoadBoxKind.Sidewalk => Make("Walkway", outer, outer + 2, 0, 1, true, false, true),
                RoadBoxKind.Wall => Make("Railing", outer, outer + 1, 0, 3, true, false, false),
                RoadBoxKind.Median => Make("Median", -1, 1, 0, 2, false, false, true),
                _ => Make("Beam", -outer, outer, -1, 0, false, false, false),
            },
            _ => kind switch
            {
                RoadBoxKind.Roadway => Make("Roadway", -4, 4, 0, 1, false, true, true, lane),
                RoadBoxKind.Curb => Make("Curb", outer, outer + 1, 0, 2, true, false, true),
                RoadBoxKind.Sidewalk => Make("Sidewalk", outer, outer + 3, 0, 2, true, false, true),
                RoadBoxKind.Median => Make("Median", -1, 1, 0, 2, false, false, true),
                RoadBoxKind.Wall => Make("Wall", outer, outer + 1, 0, 4, true, false, false),
                _ => Make("Foundation", -outer, outer, -2, 0, false, true, false),
            },
        };
    }

    // ---- the small picture in the corner ----

    private (float W, float H) InsetSize(Draft d) =>
        d.Road is { IsBridge: true } ? (330, 146) : _edited is PlannedPlot ? (226, 172) : default;

    private void DrawInset(Draft d, float right, float y)
    {
        var (w, h) = InsetSize(d);
        if (w == 0) return;
        var x = right - w;
        _g.Box(x, y, w, h, GameLook.Page, GameLook.Trim);
        if (d.Road is { } bridge) DrawBridgeFromSide(bridge, x + 1, y + 1, w - 2, h - 2);
        else if (_edited is PlannedPlot plot) DrawPlotFromAbove(plot, x, y, w, h);
    }

    /// <summary>A made-up 16 m crossing, for the arch, the clearance and the piers.</summary>
    private void DrawBridgeFromSide(RoadProfile p, float x, float y, float w, float h)
    {
        var g = _g;
        var spec = p.Bridge ?? new BridgeSpec();
        const float span = 32;
        float cell = Math.Min(w / 40, h / 23), ground = y + h - cell * 6.5f, bed = ground + cell * 4.5f;
        float x0 = x + (w - span * cell) / 2, bankL = x0 + cell * 2.5f, bankR = x0 + (span - 2.5f) * cell;
        g.Rect(x, ground, w, y + h - ground, GroundFill);
        g.Rect(x, ground, w, 2, GroundGrass);
        g.Rect(bankL, ground, bankR - bankL, bed - ground, GameLook.Page);
        g.Rect(bankL, ground + cell * 0.6f, bankR - bankL, bed - ground - cell * 0.6f, ZoneWaterFill.WithAlpha(190));

        var deck = Math.Max(1, 1 - (p.Boxes.Count > 0 ? p.Boxes.Min(b => b.MinY) : 0));
        var rail = Math.Max(0, (p.Boxes.Count > 0 ? p.Boxes.Max(b => b.MaxY) : 1) - 1);
        for (var i = 0; i < 64; i++)
        {
            var (rise, pier, _, vault) = RoadGeometry.EvalBridgeLongitudinal(spec, (i + 0.5f) / 64, span);
            float sx = x0 + i * span * cell / 64, sw = span * cell / 64 + 0.4f;
            float top = ground - (rise + 1) * cell, under = top + deck * cell;
            if (pier) g.Rect(sx, under, sw, Math.Max(0, bed - under), ZoneFoundFill);
            else if (vault > 0) g.Rect(sx, under, sw, Math.Min(vault * cell, bed - under), ZoneFoundFill);
            if (rail > 0) g.Rect(sx, top - rail * cell, sw, rail * cell, ZoneWallFill);
            g.Rect(sx, top, sw, deck * cell, ZoneRoadFill);
        }
        g.Text("From the side", x + 10, y + 15, 15, GameLook.Sub);
    }

    private void DrawPlotFromAbove(PlannedPlot plot, float x, float y, float w, float h)
    {
        var points = plot.Shape.Points;
        if (points.Count < 3) return;
        var g = _g;
        int x0 = points.Min(p => p.CellX), x1 = points.Max(p => p.CellX), z0 = points.Min(p => p.CellZ), z1 = points.Max(p => p.CellZ);
        var scale = Math.Min((w - 50) / Math.Max(1, x1 - x0), (h - 78) / Math.Max(1, z1 - z0));
        float left = x + (w - (x1 - x0) * scale) / 2, bottom = y + 36 + (h - 78 + (z1 - z0) * scale) / 2;
        Vector2 At(float cx, float cz) => new(left + (cx - x0) * scale, bottom - (cz - z0) * scale);

        if (plot.Shape.IsRectangle)
        {
            var corner = At(x0, z1);
            g.Rect(corner.X, corner.Y, (x1 - x0) * scale, (z1 - z0) * scale, ZonePlotPadFill.WithAlpha(90));
        }
        for (var i = 0; i < points.Count; i++)
        {
            Vector2 a = At(points[i].CellX, points[i].CellZ), b = At(points[(i + 1) % points.Count].CellX, points[(i + 1) % points.Count].CellZ);
            var dots = Math.Max(1, (int)(Vector2.Distance(a, b) / 2.5f));
            for (var k = 0; k <= dots; k++)
            {
                var p = Vector2.Lerp(a, b, k / (float)dots);
                g.Rect(p.X - 2, p.Y - 2, 4, 4, ZoneWallFill);
            }
        }
        if (plot.Profile.GateWidthCells > 0)
            foreach (var gate in PlotGeometry.GateSpots(plot.Shape, plot.Profile))
            {
                var p = At(gate.X, gate.Z);
                g.Box(p.X - 6, p.Y - 6, 12, 12, GameLook.Info, GameLook.FocusInk);
            }
        g.Text($"{(x1 - x0) * 0.5f:0.#} \u00d7 {(z1 - z0) * 0.5f:0.#} m", x + w / 2, y + 16, 15.5f, GameLook.Ink, align: 0.5f);
        g.Text("Move gates on the map", x + w / 2, y + h - 17, 14.5f, GameLook.Info, align: 0.5f);
    }

    // ---- middle: materials ----

    private void DrawMaterialsPanel(PlannerClientConfig s, Draft d, float x, float y, float w, float h, bool creative)
    {
        var g = _g;
        g.Group = (int)PadPanel.Materials;
        g.Frame(x, y, w, h, IsLit(PadPanel.Materials, x, y, w, h));
        float ix = x + 24, iw = w - 48;
        var several = _alsoParts.Count > 0;
        // Of several parts, the first one that has a material.
        var lead = several && MaterialOfPart(d, _part) is null ? PartsOf(d).FirstOrDefault(p => IsChosen(p) && MaterialOfPart(d, p) is not null, _part) : _part;
        var name = several ? $"{_alsoParts.Count + 1} Parts" : PartName(d, _part);
        var at = ix + g.Text($"Material for {name}", ix, y + 40, 20, GameLook.Ink, bold: true, maxW: iw * 0.36f) + 16;
        if (MaterialOfPart(d, lead) is not { } has)
        {
            g.Wrapped(d.Parts[lead].Kind == RoadBoxKind.Water
                    ? "Water needs no material. Choose a wall, the bed or a path to change what it is made of. Blocks keep the water in."
                    : "This part is dug out, so it needs no material. Choose another part to change what it is made of.",
                ix, y + 72, iw, 18, GameLook.Sub);
            return;
        }
        // Different materials: none of them is marked, so that any of them can be clicked.
        if (several && PartsOf(d).Any(p => IsChosen(p) && MaterialOfPart(d, p) is { } other && other != has)) has = 0;

        (string Label, MaterialFilter Filter)[] tabs = [("ALL", MaterialFilter.All), ("ROADS", MaterialFilter.Roads), ("BLOCKS", MaterialFilter.Blocks), ("TERRAIN", MaterialFilter.Terrain)];
        for (var i = 0; i < tabs.Length; i++)
        {
            var tw = g.Measure(tabs[i].Label, 16, bold: true) + 28;
            var hit = g.Hit($"D.tab.{i}", at, y + 20, tw, 42);
            var on = _filter == tabs[i].Filter;
            g.Text(tabs[i].Label, at + tw / 2, y + 40, 16, on ? GameLook.Ink : hit.Hovered ? GameLook.Sub : GameLook.Muted, bold: true, align: 0.5f);
            if (on) g.Rect(at, y + 59, tw, 3, GameLook.TabRule);
            if (hit.Focused) g.FocusRing(at + 3, y + 23, tw - 6, 36);
            if (hit.Clicked) _filter = tabs[i].Filter;
            at += tw;
        }
        {
            var hit = g.Hit("D.tab.4", at, y + 20, 46, 42);
            g.Tooltip("Favorites");
            var on = _filter == MaterialFilter.Favorites;
            g.Icon(on ? Icon.Starfull : Icon.Star, at + 23, y + 39, 21, on ? GameLook.Gold : hit.Hovered ? GameLook.Sub : GameLook.Muted);
            if (on) g.Rect(at, y + 59, 46, 3, GameLook.TabRule);
            if (hit.Focused) g.FocusRing(at + 3, y + 23, 40, 36);
            if (hit.Clicked) _filter = MaterialFilter.Favorites;
            at += 46;
        }
        var searchW = Math.Min(230, ix + iw - at - 12);
        g.TextField("D.search", ix + iw - searchW, y + 22, searchW, 38, ref _search, "Search", 17, lit: false, 64, start: Icon.Search);
        if (_search.Length > 0 && g.IconButton("D.search.clear", ix + iw - 38, y + 26, 30, 30, Icon.Close, size: 14)) _search = "";

        // ---- short ways ----
        var rowY = y + 72;
        at = ix;
        var (follows, own) = Follows(d, _part);
        if (follows.Length > 0 && !several)
        {
            var bw = g.Measure(follows, 16, bold: true) + 58;
            if (g.Button("D.follow", at, rowY, bw, 42, follows, icon: Icon.Refresh, enabled: own, size: 16)) SetMaterials(s, d, 0);
            g.Tooltip(own ? "Follows that part again when its material changes" : "It follows that part now");
            at += bw + 16;
        }
        at += g.Text("IN THIS STYLE", at, rowY + 21, 16, GameLook.Caption, bold: true) + 12;
        byte use = 0, marked = 0, show = 0;
        // The first click of a double click may already have moved these along: the second one counts for the same material.
        var pointer = g.Ui.Pointer is { } pt ? new Vector2(pt.X, pt.Y) : default;
        if (_pressed && Environment.TickCount64 - _quickUsed.At < 400 && Vector2.Distance(pointer, _quickUsed.Where) < 6)
        {
            show = _quickUsed.Material;
            _quickTwice = true;
        }
        void Quick(string id, byte m)
        {
            var hit = g.Hit($"{id}.{m}", at, rowY, 42, 42);
            g.Rect(at, rowY, 42, 42, hit.Hovered ? GameLook.Hover : GameLook.Field);
            g.Outline(at, rowY, 42, 42, m == has ? GameLook.Gold : GameLook.FieldEdge, m == has ? 2 : 1);
            g.ItemIcon(FindMaterialItemId(m), at + 21, rowY + 21, 32);
            if (hit.Focused) g.FocusRing(at, rowY, 42, 42);
            g.Tooltip(ResolveMaterialName(m));
            if (hit.Clicked && !_quickTwice)
            {
                if (m != has) use = m;
                _quickUsed = (m, Environment.TickCount64, pointer);
            }
            if (_favoritePressed && (hit.Hovered || hit.Focused)) marked = m;
            at += 50;
        }
        var inStyle = MaterialsInStyle(d);
        foreach (var m in inStyle)
            if (at + 44 <= ix + iw) Quick("D.quick", m);
        // The ones used last, but for those that are there already, and the favorites. Favorites that don't fit are on their tab.
        var recent = Usable(s.RecentMaterials, creative);
        recent.RemoveAll(inStyle.Contains);
        var favorites = Usable(s.FavoriteMaterials, creative);
        var recentW = g.Measure("RECENT", 16, bold: true) + 26;
        const float starW = 44;
        var slots = (int)((ix + iw - at - (recent.Count > 0 ? recentW : 0) - (favorites.Count > 0 ? starW : 0)) / 50);
        var showRecent = Math.Min(recent.Count, Math.Max(Math.Min(3, slots), slots - favorites.Count));
        var showFavorites = Math.Min(favorites.Count, slots - showRecent);
        if (showRecent > 0)
        {
            at += 14;
            g.Text("RECENT", at, rowY + 21, 16, GameLook.Caption, bold: true);
            at += recentW - 14;
            for (var i = 0; i < showRecent; i++) Quick("D.recent", recent[i]);
        }
        if (showFavorites > 0)
        {
            at += 6;
            g.Icon(Icon.Starfull, at + 14, rowY + 20, 21, GameLook.Gold);
            at += starW - 6;
            for (var i = 0; i < showFavorites; i++) Quick("D.favorite", favorites[i]);
        }

        if (!g.Ui.ButtonHeld(UiMouseButton.Left)) _quickTwice = false;

        // ---- all of them ----
        _shownMaterials.Clear();
        var query = _search.Trim();
        if (_materials is { } all)
        {
            foreach (var m in all)
            {
                if (!IsOnTab(s, m, _filter)) continue;
                if (!creative && !IsMaterialAllowed(m.MaterialId)) continue;
                if (query.Length > 0 && !ResolveMaterialName(m.MaterialId).Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
                _shownMaterials.Add(m);
            }
        }
        var gridY = rowY + 52;
        var gridH = y + h - 20 - gridY;
        if (_shownMaterials.Count == 0)
        {
            g.Wrapped(_materials is null ? "Loading materials..."
                    : query.Length > 0 ? $"Nothing is called \"{query}\"."
                    : _filter == MaterialFilter.Favorites ? g.Pad ? "No favorites yet. Choose a material on another tab and press Y to mark it."
                        : "No favorites yet. Point at a material and click its star, or press F."
                    : "You haven't learned any of these yet. In Creative you can use them all.",
                ix, gridY + 8, iw, 18, GameLook.Sub);
            FinishQuick();
            return;
        }
        void FinishQuick()
        {
            if (marked != 0) ToggleFavorite(s, marked);
            if (use != 0) SetMaterials(s, d, use);
            if (show != 0) ShowInList(s, show);
        }
        const float cellH = 50, gap = 6;
        var columns = Math.Max(3, (int)((iw - 14 + gap) / 190));
        var cellW = (iw - 14 - (columns - 1) * gap) / columns;
        var rows = (_shownMaterials.Count + columns - 1) / columns;
        var top = g.BeginScroll("D.materials", ix - 3, gridY - 3, iw + 6, gridH + 3) + 3;
        for (var i = 0; i < _shownMaterials.Count; i++)
        {
            var m = _shownMaterials[i];
            float cx = ix + i % columns * (cellW + gap), cy = top + i / columns * (cellH + gap);
            var star = StarHit($"D.material.{m.MaterialId}.star", cx + cellW - 27, cy + 1);
            var hit = g.Hit($"D.material.{m.MaterialId}", cx, cy, cellW, cellH);
            if (hit.Clicked && m.MaterialId != has) use = m.MaterialId;
            if (star || (_favoritePressed && (hit.Hovered || hit.Focused))) marked = m.MaterialId;
            var shown = m.MaterialId == _shownMaterial;
            if (shown && _showMaterial)
            {
                _showMaterial = false;
                g.ScrollTo(cy, cellH);
            }
            if (!g.InView(cy, cellH)) continue;
            var favorite = s.FavoriteMaterials.Contains(m.MaterialId);
            var on = m.MaterialId == has;
            g.Rect(cx, cy, cellW, cellH, on ? GameLook.FocusFill : hit.Hovered ? GameLook.Hover : GameLook.Field);
            g.Outline(cx, cy, cellW, cellH, on || hit.Focused ? GameLook.Gold : GameLook.Edge, on || hit.Focused ? 2 : 1);
            g.ItemIcon(m.ItemId, cx + 27, cy + cellH / 2, 34);
            var label = ResolveMaterialName(m.MaterialId);
            var ink = on ? GameLook.FocusInk : GameLook.Ink;
            var room = cellW - (favorite ? 78 : 58);
            if (g.Measure(label, 16.5f, bold: on) <= room || g.WrappedHeight(label, room, 16) > 44) g.Text(label, cx + 51, cy + cellH / 2 - 1, 16.5f, ink, bold: on, maxW: room);
            else g.Wrapped(label, cx + 51, cy + (cellH - g.WrappedHeight(label, room, 16)) / 2 - 1, room, 16, ink);
            DrawStar(cx + cellW - 27, cy + 1, favorite, hit.Hovered || hit.Focused);
            // Two flashes, so the eye finds it.
            if (shown && Environment.TickCount64 - _shownAt is var since and < 1200)
                g.Outline(cx, cy, cellW, cellH, GameLook.Gold.WithAlpha((byte)(255 * MathF.Abs(MathF.Cos(since * MathF.PI / 600)))), 5);
        }
        _showMaterial = false;
        g.EndScroll(top + rows * (cellH + gap));
        FinishQuick();
    }

    /// <summary>Gives the selected parts this material, those that have one.</summary>
    private void SetMaterials(PlannerClientConfig s, Draft d, byte material)
    {
        RememberMaterial(s, material);
        foreach (var part in PartsOf(d).ToList())
        {
            if (!IsChosen(part) || MaterialOfPart(d, part) is null) continue;
            if (part == PartPad) d.Plot!.PadMaterial = material;
            else if (part == PartFoundation) d.Plot!.PadFoundationMaterial = material;
            else if (part == PartSteps) d.Plot!.StepMaterial = material;
            else if (part >= 0) d.Parts[part] = d.Parts[part] with { MaterialId = material };
        }
        if (IsChosen(PartPiers) && d.Road?.Bridge is { } bridge) ApplyBridge(s, d.Road, bridge with { PierMaterialId = material }, "");
        else ApplyDraft(s, d);
    }

    /// <summary>Null for a part that has no material.</summary>
    private static byte? MaterialOfPart(Draft d, int part) => part switch
    {
        PartPad => d.Plot!.EffectivePadMaterial,
        PartFoundation => d.Plot!.EffectiveFoundationMaterial,
        PartSteps => d.Plot!.EffectiveStepMaterial,
        PartPiers => d.Road!.EffectivePierMaterial(),
        _ => d.Parts[part] is { IsFluidOrAir: true } b && (d.Plot is null || b.Kind != RoadBoxKind.Water) ? null : d.MaterialOf(d.Parts[part]),
    };

    /// <summary>What a part without a material of its own takes it from, and whether it has one of its own now.</summary>
    private static (string Label, bool Own) Follows(Draft d, int part)
    {
        if (d.Plot is { } plot)
            return part switch
            {
                PartPad => ("", false),
                PartFoundation => ("Same as Pad", plot.PadFoundationMaterial != 0),
                PartSteps => ("Automatic", plot.StepMaterial != 0),
                _ => (d.Parts[part].Kind == RoadBoxKind.Water ? "Automatic" : "Same as Foundation", d.Parts[part].MaterialId != 0),
            };
        if (part == PartPiers) return ("Automatic", d.Road!.Bridge?.PierMaterialId > 0);
        return d.Tool == PlannerTool.Roads && part != d.Road!.PrimaryRoadIndex() ? ("Same as Road", d.Parts[part].MaterialId != 0) : ("", false);
    }

    // ---- right: parts and options ----

    private static bool HasPart(Draft d, int part) => part switch
    {
        PartPad or PartFoundation => d.Plot is not null,
        PartSteps => d.Plot is { GateWidthCells: > 0, Steps: not GateSteps.None },
        PartPiers => d.Road?.Bridge is { PierSpacingCells: > 0 },
        _ => part >= 0 && part < d.Parts.Count,
    };

    /// <summary>The part that is selected at first: the pad, the road or deck, or a canal's wall.</summary>
    private static int FirstPart(Draft d)
    {
        if (d.Plot is not null) return PartPad;
        var at = d.Tool == PlannerTool.Canals ? d.Parts.FindIndex(b => b.Kind == RoadBoxKind.Wall) : d.Road!.PrimaryRoadIndex();
        return Math.Max(0, at);
    }

    /// <summary>From the topmost down.</summary>
    private static IEnumerable<int> PartsOf(Draft d)
    {
        for (var i = d.Parts.Count - 1; i >= 0; i--) yield return i;
        foreach (var part in (int[])[PartSteps, PartPad, PartFoundation, PartPiers])
            if (HasPart(d, part)) yield return part;
    }

    private static string PartName(Draft d, int part) => part switch
    {
        PartPad => "Pad",
        PartFoundation => "Foundation",
        PartSteps => d.Plot!.Steps == GateSteps.Ramp ? "Ramp" : "Stairs",
        PartPiers => "Piers",
        _ => d.Parts[part].Name,
    };

    private static string PartSize(Draft d, int part)
    {
        switch (part)
        {
            case PartPad: return d.Plot!.ElevationOffsetCells == 0 ? "Level" : PadHeightText(d.Plot);
            case PartFoundation: return d.Plot!.FillPadToGround ? "To the ground" : "Off";
            case PartSteps: return StepCount(d.Plot!) == 0 ? "Nothing to build" : d.Plot!.StepsGoInside ? "Inside" : "Outside";
            case PartPiers: return $"Every {d.Road!.Bridge!.PierSpacingMetres:0.#} m";
        }
        var b = d.Parts[part];
        if (d.Plot is not null && b.Kind is not (RoadBoxKind.Water or RoadBoxKind.Carve or RoadBoxKind.Sidewalk))
            return $"{b.HeightMetres:0.#} m high";
        return b.HasDistinctMirror ? $"{b.WidthMetres:0.#} m, both sides" : $"{b.WidthMetres:0.#} m";
    }

    private static Color PartColor(Draft d, int part) => part switch
    {
        PartPad => ZonePlotPadFill,
        PartFoundation => ZonePlotFoundFill,
        PartSteps => ZoneStepFill,
        PartPiers => ZoneFoundFill,
        _ => BoxKindColor(d.Parts[part].Kind),
    };

    private void DrawPartsPanel(PlannerClientConfig s, Draft d, float x, float y, float w, float h)
    {
        var g = _g;
        g.Group = (int)PadPanel.Right;
        g.Frame(x, y, w, h, IsLit(PadPanel.Right, x, y, w, h));
        var ix = x + 24;
        var room = h - 40;
        var iw = _partsHeight > room ? w - 48 - 14 : w - 48;
        var top = g.BeginScroll("D.right", ix - 4, y + 20, w - 40, room);
        var at = top + 14;

        g.Heading("Parts", ix, at, iw, $"{PartsOf(d).Count()}");
        at += 14;
        const float rowH = 42;
        var clicked = PartNone;
        foreach (var part in PartsOf(d))
        {
            var hit = g.Hit($"D.part.{part}", ix, at, iw, rowH - 1);
            if (hit.Clicked) clicked = part;
            if (hit.Double && MaterialOfPart(d, part) is { } made) ShowInList(s, made);
            if (hit.Right && g.Ui.Pointer is { } p) OpenPartMenu(part, false, new(p.X / g.K, p.Y / g.K), 0);
            var on = IsChosen(part);
            if (g.InView(at, rowH))
            {
                if (on) g.Rect(ix, at, iw, rowH - 1, GameLook.SelBar.WithAlpha(58));
                else if (hit.Hovered) g.Rect(ix, at, iw, rowH - 1, GameLook.Hover);
                g.Rect(ix, at, 6, rowH - 1, PartColor(d, part));
                if (on || hit.Focused) g.Outline(ix, at, iw, rowH - 1, hit.Focused ? GameLook.Gold : GameLook.SelBar, hit.Focused ? 2 : 1);
                else g.Line(ix, at + rowH - 1, iw, GameLook.RowLine);
                if (MaterialOfPart(d, part) is { } m) g.ItemIcon(FindMaterialItemId(m), ix + 32, at + rowH / 2, 28);
                else g.Box(ix + 21, at + 10, 21, 21, PartColor(d, part), new Color(255, 255, 255, 110));
                var size = PartSize(d, part);
                var sw = g.Text(size, ix + iw - 8, at + rowH / 2 - 1, 16, on ? GameLook.Ink : GameLook.Sub, align: 1);
                g.Text(PartName(d, part), ix + 56, at + rowH / 2 - 1, 18.5f, GameLook.Ink, bold: on, maxW: iw - 56 - sw - 20);
            }
            at += rowH;
        }

        at += 22;
        g.Heading(_alsoParts.Count > 0 ? $"{_alsoParts.Count + 1} Parts" : PartName(d, _part), ix, at, iw, "Selected");
        at += 13;
        at = _alsoParts.Count > 0 ? DrawSeveralOptions(s, d, ix, at, iw) : _part switch
        {
            PartPad or PartFoundation => DrawPadOptions(s, d, ix, at, iw),
            PartSteps => DrawStepOptions(s, d, ix, at, iw),
            PartPiers => DrawPierOptions(s, d, ix, at, iw),
            _ => DrawBoxOptions(s, d, ix, at, iw),
        };

        at += 24;
        at = DrawOptions(s, ix, iw, at, $"Whole {ToolNoun(_tool).ToLowerInvariant()}");
        if (_edited is PlannedPlot plot)
        {
            at += 12;
            var half = (iw - 8) / 2;
            if (g.Button("D.turn", ix, at, half, 44, "Turn 90\u00b0", icon: Icon.Refresh, size: 17)) TurnPlot(plot);
            g.Tooltip("Turns the plot and its gates a quarter round");
            if (g.Button("D.again", ix + half + 8, at, half, 44, "Duplicate Plot", icon: Icon.Copy, size: 17)) DuplicatePlot(s, plot);
            g.Tooltip("Puts the same plot beside it, for you to drag where you want it");
            at += 44;
        }
        at += 10;
        _partsHeight = at - top;
        g.EndScroll(at);
        if (HasPart(d, clicked)) ChoosePart(clicked, g.Ui.HeldMods.HasFlag(KeyMods.Shift));
    }

    private int StepRow(string id, float x, ref float y, float w, ArtPiece icon, string label, string value, bool less, bool more)
    {
        _g.Row(id, x, y, w, icon, label);
        var by = _g.Stepper(id, x + w - 8 - 146, y + 5, 146, 36, value, less, more);
        y += GameLook.RowHeight;
        return by;
    }

    private bool SwitchedRow(string id, float x, ref float y, float w, ArtPiece icon, string label, bool on, string tip)
    {
        var hit = _g.SwitchRow(id, x, y, w, icon, label, on, on ? "On" : "Off");
        _g.Tooltip(tip);
        y += GameLook.RowHeight;
        return hit;
    }

    private int ChoiceRow(string id, float x, ref float y, float w, ArtPiece icon, string label, string[] labels, int chosen, int disabled = -1)
    {
        _g.Row(id, x, y, w, icon, label);
        var picked = _g.Segment(id, x + w - 8 - _g.SegmentWidth(labels), y + 5, 36, labels, chosen, disabled: disabled);
        y += GameLook.RowHeight;
        return picked;
    }

    private float DrawPadOptions(PlannerClientConfig s, Draft d, float x, float y, float w)
    {
        var p = d.Plot!;
        if (_part == PartPad)
        {
            var thick = StepRow("D.thick", x, ref y, w, Icon.Layers, "Thickness", $"{p.PadThicknessCells * 0.5f:0.#} m", p.PadThicknessCells > 1, p.PadThicknessCells < 4);
            if (thick != 0)
            {
                p.PadThicknessCells += thick;
                ApplyDraft(s, d);
            }
        }
        if (SwitchedRow("D.fill", x, ref y, w, Icon.Fill, "Down to the ground", p.FillPadToGround, "Fills the space under the pad. Off, a raised pad hangs in the air."))
        {
            p.FillPadToGround = !p.FillPadToGround;
            ApplyDraft(s, d);
        }
        if (_part == PartPad && SwitchedRow("D.space", x, ref y, w, Icon.Space, "Clear space above", p.CarvePadAbove, "Takes away the ground that is higher than the pad."))
        {
            p.CarvePadAbove = !p.CarvePadAbove;
            ApplyDraft(s, d);
        }
        return y;
    }

    private float DrawStepOptions(PlannerClientConfig s, Draft d, float x, float y, float w)
    {
        var p = d.Plot!;
        var note = StepCount(p) == 0
            ? "The plot is level with the ground, so there is nothing to build. Raise or lower it by 1 m or more."
            : _g.Pad ? "In the picture, press left or right on the D-pad to put them inside or outside."
            : "Drag them across the edge in the picture to put them inside or outside.";
        y += 8;
        y += _g.Wrapped(note, x, y, w, 16.5f, GameLook.Sub) + 10;
        if (_g.Button("D.delete", x, y, w, 42, $"Remove {PartName(d, PartSteps)}", GameLook.Look.Danger, Icon.Trash, "Del", size: 17)) DeletePart(s, d);
        return y + 42;
    }

    private float DrawSeveralOptions(PlannerClientConfig s, Draft d, float x, float y, float w)
    {
        var g = _g;
        y += 8;
        y += g.Wrapped("Drag them in the picture, or choose one material for all of them. Shift-click adds a part or takes it out.", x, y, w, 16.5f, GameLook.Sub) + 10;
        List<(int Part, CrossSectionBox From)> boxes = [];
        for (var i = 0; i < d.Parts.Count; i++)
            if (IsChosen(i)) boxes.Add((i, d.Parts[i]));
        var outwards = d.Plot is not null || boxes.Exists(b => b.From.HasDistinctMirror);
        var half = (w - 8) / 2;
        int dx = 0, dy = 0;
        if (g.Button("D.inward", x, y, half, 40, outwards ? "Inward" : "Left", enabled: boxes.Count > 0, size: 16.5f)) dx = -1;
        if (g.Button("D.outward", x + half + 8, y, half, 40, outwards ? "Outward" : "Right", enabled: boxes.Count > 0, size: 16.5f)) dx = 1;
        y += 46;
        if (g.Button("D.up", x, y, half, 40, "Up", enabled: boxes.Count > 0, size: 16.5f)) dy = 1;
        if (g.Button("D.down", x + half + 8, y, half, 40, "Down", enabled: boxes.Count > 0, size: 16.5f)) dy = -1;
        y += 46;
        if ((dx != 0 || dy != 0) && MoveParts(d, boxes, dx, dy, rightSide: true)) ApplyDraft(s, d);
        if (g.Button("D.delete", x, y, w, 42, $"Delete {_alsoParts.Count + 1} Parts", GameLook.Look.Danger, Icon.Trash, "Del", size: 17)) DeletePart(s, d);
        return y + 42;
    }

    private float DrawPierOptions(PlannerClientConfig s, Draft d, float x, float y, float w)
    {
        var road = d.Road!;
        var b = road.Bridge!;
        var thick = StepRow("D.pier", x, ref y, w, Icon.Width, "Thickness", $"{b.PierWidthMetres:0.#} m", b.PierWidthCells > BridgeSpec.MinPierWidthCells, b.PierWidthCells < BridgeSpec.MaxPierWidthCells);
        if (thick != 0) ApplyBridge(s, road, b with { PierWidthCells = b.PierWidthCells + thick }, "");
        y += 12;
        if (_g.Button("D.delete", x, y, w, 42, "Remove Piers", GameLook.Look.Danger, Icon.Trash, "Del", size: 17)) DeletePart(s, d);
        return y + 42;
    }

    private float DrawBoxOptions(PlannerClientConfig s, Draft d, float x, float y, float w)
    {
        var g = _g;
        var b = d.Parts[_part];
        var next = b;
        var plot = d.Plot is not null;
        var centred = !plot && b.MinX == -b.MaxX;
        var low = b.IsFluidOrAir || (b.Kind == RoadBoxKind.Foundation && b.MaxY <= 1); // these grow downwards

        var wide = StepRow("D.width", x, ref y, w, Icon.Width, "Width", $"{b.WidthMetres:0.#} m", b.WidthCells > (centred ? 2 : 1), b.MaxX < CrossSectionBox.MaxCoordX && b.MinX > CrossSectionBox.MinCoordX);
        if (wide != 0)
            next = centred ? b with { MinX = b.MinX - wide, MaxX = b.MaxX + wide } : b.MaxX <= 0 ? b with { MinX = b.MinX - wide } : b with { MaxX = b.MaxX + wide };
        var high = StepRow("D.high", x, ref y, w, Icon.Depth, low ? "Depth" : "Height", $"{b.HeightMetres:0.#} m", b.HeightCells > 1,
            low ? b.MinY > CrossSectionBox.MinCoordY : b.MaxY < CrossSectionBox.MaxCoordY);
        if (high != 0) next = low ? b with { MinY = b.MinY - high } : b with { MaxY = b.MaxY + high };

        if (!centred)
        {
            // Further out is always more, also for a part that lies on the left.
            var side = b.MaxX <= 0 ? -1 : 1;
            var away = side < 0 ? -b.MaxX : b.MinX;
            var move = StepRow("D.away", x, ref y, w, Icon.Center, plot ? "From the edge" : "From the middle", $"{away * 0.5f:0.#} m",
                plot ? b.MinX > CrossSectionBox.MinCoordX : away > 0, side < 0 ? b.MinX > CrossSectionBox.MinCoordX : b.MaxX < CrossSectionBox.MaxCoordX);
            if (move != 0) next = b with { MinX = b.MinX + move * side, MaxX = b.MaxX + move * side };
        }
        // A plot's walls are measured from the top of its pad, and its moat from the ground around it.
        var sunk = plot && b.IsFluidOrAir;
        var level = sunk ? 1 - b.MaxY : plot ? b.MinY - 1 : b.MinY;
        var lift = StepRow("D.above", x, ref y, w, Icon.Offset, sunk ? "Below the ground" : plot ? "Above the pad" : "Above ground", $"{level * 0.5f:0.#} m",
            sunk ? b.MaxY < CrossSectionBox.MaxCoordY : b.MinY > CrossSectionBox.MinCoordY, sunk ? b.MinY > CrossSectionBox.MinCoordY : b.MaxY < CrossSectionBox.MaxCoordY);
        if (lift != 0)
        {
            if (sunk) lift = -lift;
            next = b with { MinY = b.MinY + lift, MaxY = b.MaxY + lift };
        }

        if (!plot && !centred && SwitchedRow("D.both", x, ref y, w, Icon.Mirror, "On both sides", b.Mirror, "Puts the same part on the other side too."))
            next = b with { Mirror = !b.Mirror };
        if (!b.IsFluidOrAir && SwitchedRow("D.fill", x, ref y, w, Icon.Fill, "Down to the ground", b.FillToGround, "Fills the space under this part. Off, it hangs in the air where the ground is lower."))
            next = b with { FillToGround = !b.FillToGround };
        if (SwitchedRow("D.space", x, ref y, w, Icon.Space, "Clear space above", b.CarveAbove, "Takes away what is above this part, such as higher ground."))
            next = b with { CarveAbove = !b.CarveAbove };

        y += 10;
        var half = (w - 8) / 2;
        if (g.Button("D.center", x, y, half, 40, plot ? "Set on Edge" : "Center", icon: Icon.Center, enabled: !centred && (!plot || b.MinX != 0), size: 16.5f))
        {
            var from = plot ? 0 : -(b.WidthCells / 2);
            next = b with { MinX = from, MaxX = from + b.WidthCells };
        }
        var rest = sunk ? 1 - b.HeightCells : plot ? 1 : 0;
        if (g.Button("D.ground", x + half + 8, y, half, 40, sunk ? "Fill to the Brim" : plot ? "Set on Pad" : "Set on Ground", icon: Icon.Ground, enabled: b.MinY != rest, size: 16.5f))
            next = b with { MinY = rest, MaxY = rest + b.HeightCells };
        y += 46;
        var order = 0;
        if (g.Button("D.front", x, y, half, 40, "To the Front", icon: Icon.Offset, enabled: _part + 1 < d.Parts.Count, size: 16.5f)) order = 1;
        g.Tooltip("Where two parts overlap, the one in front is built.");
        if (g.Button("D.back", x + half + 8, y, half, 40, "To the Back", icon: Icon.Topdown, enabled: _part > 0, size: 16.5f)) order = -1;
        g.Tooltip("Where two parts overlap, the one in front is built.");
        y += 46;
        var copy = g.Button("D.copy", x, y, half, 40, "Duplicate", icon: Icon.Copy, enabled: CanAddBox(d), size: 16.5f);
        var delete = g.Button("D.delete", x + half + 8, y, half, 40, "Delete", GameLook.Look.Danger, Icon.Trash, enabled: plot || d.Parts.Count > 1, size: 16.5f);
        y += 40;

        if (delete)
        {
            DeletePart(s, d);
        }
        else if (copy)
        {
            DuplicatePart(s, d);
        }
        else if (order != 0)
        {
            OrderPart(s, d, order);
        }
        else if (next != b)
        {
            d.Parts[_part] = next.Clamped();
            ApplyDraft(s, d);
        }
        return y;
    }

    private void DeletePart(PlannerClientConfig s, Draft d)
    {
        CancelCutawayDrag();
        if (_alsoParts.Count > 0)
        {
            DeleteParts(s, d);
            return;
        }
        if (_part == PartPiers && d.Road?.Bridge is { } bridge)
        {
            _part = 0;
            ApplyBridge(s, d.Road, bridge with { PierSpacingCells = 0 }, "");
        }
        else if (_part == PartSteps)
        {
            d.Plot!.Steps = GateSteps.None;
            _part = PartPad;
            ApplyDraft(s, d);
        }
        else if (_part >= 0 && _part < d.Parts.Count && (d.Plot is not null || d.Parts.Count > 1))
        {
            d.Parts.RemoveAt(_part);
            _part = d.Parts.Count == 0 ? PartPad : Math.Min(_part, d.Parts.Count - 1);
            ApplyDraft(s, d);
        }
    }

    /// <summary>All that are selected. A pad and its foundation can't go, and a road keeps at least one part.</summary>
    private void DeleteParts(PlannerClientConfig s, Draft d)
    {
        var gone = PartsOf(d).Where(IsChosen).ToList();
        if (d.Plot is null && gone.Count(part => part >= 0) == d.Parts.Count) gone.Remove(FirstPart(d));
        var piers = gone.Contains(PartPiers) ? d.Road?.Bridge : null;
        if (gone.Contains(PartSteps)) d.Plot!.Steps = GateSteps.None;
        foreach (var part in gone.Where(part => part >= 0).OrderDescending()) d.Parts.RemoveAt(part);
        ChoosePart(PartNone, add: false); // the page picks another one
        if (piers is not null) ApplyBridge(s, d.Road!, piers with { PierSpacingCells = 0 }, "");
        else ApplyDraft(s, d);
    }

    // ---- the plot being edited ----

    private void TurnPlot(PlannedPlot plot)
    {
        var points = plot.Shape.Points;
        if (points.Count < 3) return;
        int x2 = points.Min(p => p.CellX) + points.Max(p => p.CellX), z2 = points.Min(p => p.CellZ) + points.Max(p => p.CellZ);
        // All corners round the same way, so the shape stays exactly the same.
        RoadPoint Turned(RoadPoint p) => new((x2 + z2 - 2 * p.CellZ) >> 1, (z2 - x2 + 2 * p.CellX) >> 1);
        if (plot.Shape.IsRectangle && points.Count == 4)
        {
            var turned = PlotShape.FromRectangle(Turned(points[0]), Turned(points[2]));
            points.Clear();
            points.AddRange(turned.Points);
            for (var i = 0; i < plot.Shape.Gates.Count; i++)
                plot.Shape.Gates[i] = plot.Shape.Gates[i] with { Edge = (plot.Shape.Gates[i].Edge + 1) % 4 };
        }
        else
        {
            for (var i = 0; i < points.Count; i++) points[i] = Turned(points[i]);
        }
        MarkSelectedEditTouched();
        OnPlanEdited(immediatePreview: true);
    }

    private void DuplicatePlot(PlannerClientConfig s, PlannedPlot plot)
    {
        var copy = plot.Clone();
        copy.ReplacingEntryId = 0;
        var points = copy.Shape.Points;
        var over = points.Max(p => p.CellX) - points.Min(p => p.CellX) + (int)MathF.Ceiling(plot.Profile.MaxOuterCells) * 2 + 4;
        // To the east, or to the west where the base ends there.
        if (_map is { } map && points.Max(p => p.CellX) + over >= map.Snapshot.OriginCellX + map.Width) over = -over;
        for (var i = 0; i < points.Count; i++) points[i] = new RoadPoint(points[i].CellX + over, points[i].CellZ);
        EndEditing(s);
        _plots.Add(copy);
        SelectPlanItem(SelectedPlanKind.Plot, _plots.Count - 1);
        SyncEditing(s);
        OpenTab(PlannerTab.Map);
        OnPlanEdited(immediatePreview: true);
    }

    // ---- using a style ----

    private void ApplyBuiltInPreset(PlannerClientConfig s, RoadPreset.BuiltInSpec spec, bool creative, DetailsKind kind = DetailsKind.Road)
    {
        var isCanal = kind == DetailsKind.Canal;
        var selected = (byte)Math.Clamp(s.SelectedMaterial, 0, 255);
        var boxes = RoadPreset.ResolveBuiltIn(spec, _materials, mat => creative || IsMaterialAllowed(mat), selected);
        var fallback = boxes.FirstOrDefault(b => !b.IsFluidOrAir && b.MaterialId != 0)?.MaterialId ?? selected;
        CancelCutawayDrag();
        ApplyProfileChange(s, new RoadProfile(fallback, boxes, levelElevation: isCanal, sealEnds: !isCanal || s.SealCanalEnds,
            bridge: kind == DetailsKind.Bridge ? spec.Bridge ?? new BridgeSpec() : null), immediatePreview: true, presetName: spec.Name, kind: kind);
    }

    private void ApplyCustomPreset(PlannerClientConfig s, RoadPreset cp, DetailsKind kind = DetailsKind.Road)
    {
        var isCanal = kind == DetailsKind.Canal;
        var fallback = cp.Boxes.FirstOrDefault(b => !b.IsFluidOrAir && b.MaterialId != 0)?.MaterialId ?? (byte)Math.Clamp(s.SelectedMaterial, 0, 255);
        CancelCutawayDrag();
        ApplyProfileChange(s, new RoadProfile(fallback, cp.Boxes.Select(b => b with { }).ToList(), levelElevation: isCanal, sealEnds: !isCanal || s.SealCanalEnds,
            bridge: kind == DetailsKind.Bridge ? cp.Bridge ?? BridgeSpec.FromConfig(s) : null), immediatePreview: true, presetName: cp.Name, kind: kind);
        EnsureSelectedMaterialAllowed();
    }

    private void ApplyBuiltInPlotPreset(PlannerClientConfig s, PlotPreset.BuiltInSpec spec, bool creative)
    {
        CancelCutawayDrag();
        ApplyPlotProfileChange(s, PlotPreset.ResolveBuiltIn(spec, _materials, mat => creative || IsMaterialAllowed(mat), (byte)Math.Clamp(s.SelectedMaterial, 0, 255)),
            immediatePreview: true, presetName: spec.Name);
    }

    private void ApplyCustomPlotPreset(PlannerClientConfig s, PlotPreset cp)
    {
        CancelCutawayDrag();
        ApplyPlotProfileChange(s, cp.Profile.Clone(), immediatePreview: true, presetName: cp.Name);
        EnsureSelectedMaterialAllowed();
    }

    /// <param name="presetName">Null: the style keeps its name. Empty: it is named after what changed.</param>
    private void ApplyProfileChange(PlannerClientConfig s, RoadProfile profile, bool immediatePreview, string? presetName = "", DetailsKind kind = DetailsKind.Road)
    {
        var tool = kind == DetailsKind.Canal ? PlannerTool.Canals : kind == DetailsKind.Bridge ? PlannerTool.Bridges : PlannerTool.Roads;
        if (presetName is not null) SetActiveName(s, tool, presetName.Length > 0 ? presetName : NameAfterChange(s, new(tool, profile, null)));
        profile.SaveToConfig(s);
        StyleChanged(immediatePreview);
    }

    private void ApplyPlotProfileChange(PlannerClientConfig s, PlotProfile profile, bool immediatePreview, string? presetName = "")
    {
        if (presetName is not null) s.ActivePlotPreset = presetName.Length > 0 ? presetName : NameAfterChange(s, new(PlannerTool.Plots, null, profile));
        profile.SaveToConfig(s);
        StyleChanged(immediatePreview);
    }

    private void StyleChanged(bool immediatePreview)
    {
        _styleEditedSinceSelect = true;
        SaveConfigLater();
        OnPlanEdited(immediatePreview: immediatePreview);
    }

    private uint FindMaterialItemId(byte materialId)
    {
        var all = _materials;
        if (all is null || materialId == 0) return 0;
        for (var i = 0; i < all.Count; i++)
            if (all[i].MaterialId == materialId) return all[i].ItemId;
        return 0;
    }
}
