using System.Numerics;
using Kiln;

namespace CityPlanner;

/// <summary>The Details page: the style and saving it on the left, the cross-section and its materials in the middle, the parts and all
/// options on the right. Sizes are in <see cref="GameLook"/>'s units.</summary>
internal sealed partial class PlannerMode
{
    private enum PlannerTab : byte { Map = 0, RoadDetails = 1, CanalDetails = 2, BridgeDetails = 3, PlotDetails = 4, Interior = 5 }
    private enum DetailsKind : byte { Road = 0, Canal = 1, Bridge = 2 }

    private PlannerTab _tab = PlannerTab.Map;
    private PlannerTool _partTool; // the tool that the selected part belongs to
    private int _partNames;
    private float _partsHeight;   // of what the right side holds, in the last frame
    private readonly List<RoadMaterial> _shownMaterials = [];
    private (byte Material, long At, Vector2 Where) _quickUsed; // clicked last in the row above the list
    private bool _quickTwice;     // and now once more

    private void DrawDetailsPage(PlannerClientConfig s, bool creative)
    {
        KeepForUndo(s);
        var tool = EditTool(s);
        var d = DraftOf(s, tool);
        if (_partTool != tool || !HasPart(d, _part)) ChoosePart(FirstPart(d), add: false);
        _partTool = tool;
        // Another style, or parts that were added or taken away: the numbers of the others stand for something else now.
        if (NamesOf(d) is var now && now != _partNames) _alsoParts.Clear();
        _partNames = now;
        _alsoParts.RemoveWhere(part => !HasPart(d, part));

        const float midX = 428;
        var rightX = _w - 24 - RightW - 36;
        var midW = rightX - 12 - midX;
        var materialsH = Math.Clamp((_bottom - PanelTop) * 0.33f, 306, 380) + BiomeRowH;
        if (!DrawStylePanel(s, d)) return;
        DrawCrossSectionPanel(s, d, midX, PanelTop, midW, _bottom - PanelTop - materialsH - 12);
        DrawMaterialsPanel(s, d, midX, _bottom - materialsH, midW, materialsH, creative);
        DrawPartsPanel(s, d, rightX, PanelTop, RightW + 48, _bottom - PanelTop);
    }

    // ---- left: the style, what it is made of, and saving it ----

    /// <summary>False when another tool was chosen: its page starts in the next frame.</summary>
    private bool DrawStylePanel(PlannerClientConfig s, Draft d)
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
        var y = DrawStyleCard(s, 186) + 24;
        DrawMadeOf(d, y, DrawSaveBox(s, _bottom - 22) - 12);
        return true;
    }

    /// <summary>The blocks of the style. One that is clicked selects the parts that have it.</summary>
    private void DrawMadeOf(Draft d, float y, float end)
    {
        var g = _g;
        const float rowH = 47;
        var made = MadeOf(d);
        g.Heading("Made of", LeftX, y, LeftW, made.Count == 1 ? "1 block" : $"{made.Count} blocks");
        y += 14;
        var at = g.BeginScroll("L.made", LeftX - 4, y, LeftW + 8, end - y);
        var w = made.Count * rowH > end - y ? LeftW - 14 : LeftW;
        for (var i = 0; i < made.Count; i++)
        {
            var (material, parts) = made[i];
            var hit = g.Hit($"L.made.{i}", LeftX, at, w, rowH - 1);
            if (hit.Clicked) SelectParts(parts);
            if (g.InView(at, rowH))
            {
                if (hit.Hovered || hit.Focused) g.Rect(LeftX, at, w, rowH - 1, GameLook.Hover);
                if (parts.TrueForAll(IsChosen) && parts.Count == _alsoParts.Count + 1)
                {
                    g.Rect(LeftX, at, w, rowH - 1, GameLook.SelBar.WithAlpha(46));
                    g.Rect(LeftX, at, 4, rowH - 1, GameLook.SelBar);
                }
                g.Line(LeftX, at + rowH - 1, w, GameLook.RowLine);
                g.ItemIcon(FindMaterialItemId(material), LeftX + 28, at + rowH / 2 - 1, 36);
                g.Text(ResolveMaterialName(material), LeftX + 56, at + 14, 17.5f, GameLook.Ink, bold: true, maxW: w - 62);
                g.Text(PartNames(d, parts), LeftX + 56, at + 33, 15.5f, GameLook.Sub, maxW: w - 62);
                if (hit.Focused) g.Outline(LeftX, at, w, rowH - 1, GameLook.Gold, 2);
            }
            at += rowH;
        }
        g.EndScroll(at);
    }

    /// <summary>Saves what is changed: as a variant when it is only the materials, as a style when the shape is another.
    /// Returns where the box starts.</summary>
    private float DrawSaveBox(PlannerClientConfig s, float bottom)
    {
        var g = _g;
        const float inX = LeftX + 13, inW = LeftW - 26;
        var tool = EditTool(s);
        var d = DraftOf(s, tool); // the style card may just have changed it
        var from = StyleBehind(s, tool, ActiveName(s, tool));
        string? shape = from is null ? "New" : ShapeDifference(d, from), materials = from is null ? null : MaterialDifference(d, from);
        var both = false; // the style isn't changed, but something else lies in it than it comes with
        string? changedInside = null;
        if (tool == PlannerTool.Plots && shape is null && materials is null && from!.Inside is { } lies)
        {
            var floor = DraftOf(s, PlannerTool.Interiors);
            if (IsFloor(lies.Style) && MaterialDifference(floor, lies) is { } other) (tool, d, from, materials) = (PlannerTool.Interiors, floor, lies, other);
            else
            {
                changedInside = LayoutDifference(floor.Plot!.Layout, from.Plot!.Layout);
                both = changedInside is not null || !IsUsual(s, new(from.Style, from.Variant), new(lies.Style, lies.Variant));
            }
        }
        var active = ActiveName(s, tool);
        var save = _savePressed;
        _savePressed = false;

        // A name the player wrote stays until another style or item is in hand.
        var writtenFor = $"{tool} {from?.FullName} {from?.Inside?.FullName} {_edited?.GetHashCode()}";
        if (writtenFor != _nameFieldFor)
        {
            _nameTyped = false;
            _saveAsStyle = null;
        }
        _nameFieldFor = writtenFor;

        if (both && _saveAsStyle != true)
        {
            const string with = "Save the plot with what lies in it as a style of your own, to choose both at once.";
            var textH = g.WrappedHeight(with, inW, 16);
            var top = bottom - textH - 100;
            g.Box(LeftX, top, LeftW, bottom - top, GameLook.Dark, GameLook.Edge);
            g.Heading("Save", inX, top + 19, inW, "No changes");
            g.Wrapped(with, inX, top + 36, inW, 16, GameLook.Sub);
            if (g.Button("L.saveboth", inX, bottom - 55, inW, 42, "Save Both as a Style", icon: Icon.Save, size: 17)) _saveAsStyle = true;
            return top;
        }
        if (both) shape = changedInside ?? $"with {from!.Inside!.Name}";

        if (shape is null && materials is null)
        {
            _nameTyped = false;
            _saveAsStyle = null;
            var how = _tab == PlannerTab.Interior ? "Change a material to save a variant of your own, or a piece to save an interior of your own."
                : "Change a material to save a variant of your own, or a part's size to save a style of your own.";
            var textH = g.WrappedHeight(how, inW, 16);
            var small = bottom - textH - 48;
            g.Box(LeftX, small, LeftW, bottom - small, GameLook.Dark, GameLook.Edge);
            g.Heading("Save", inX, small + 19, inW, "No changes");
            g.Wrapped(how, inX, small + 36, inW, 16, GameLook.Sub);
            return small;
        }

        var y = bottom - 246;
        g.Box(LeftX, y, LeftW, bottom - y, GameLook.Dark, GameLook.Gold);
        g.Heading("Save", inX, y + 19, inW, "Not saved", GameLook.Gold);

        var asStyle = shape is not null || _saveAsStyle == true;
        g.Text("As a", inX, y + 54, 18, GameLook.Ink);
        var kindOf = tool == PlannerTool.Interiors ? "interior" : "style";
        string[] kinds = ["Variant", tool == PlannerTool.Interiors ? "Interior" : "Style"];
        var kind = g.Segment("L.saveas", inX + inW - g.SegmentWidth(kinds), y + 36, 36, kinds, asStyle ? 1 : 0, disabled: shape is not null ? 0 : d is { Tool: PlannerTool.Interiors, Plot: { IsPond: false, Layout: null } } ? 1 : -1);
        if (kind >= 0)
        {
            _saveAsStyle = asStyle = kind == 1;
            _nameTyped = false;
        }

        var isOwn = asStyle ? from is { Saved: true } : from!.Variant.Own is not null && !(from.Saved && from.Variant == from.Style.Variants[0]);
        if (!_nameTyped)
            _nameField = from is null ? (active.Length > 0 && !active.StartsWith("Custom ", StringComparison.Ordinal) ? active : FreeName(s, tool, $"My {NounFor(d)}"))
                : asStyle ? isOwn ? from.Name : NewName(s, tool, from.Name, shape ?? materials!)
                : isOwn ? from.Variant.Name : NewName(s, tool, from.Name, materials!)[(from.Name.Length + 2)..];
        var name = Names.Clean(_nameField);
        var taken = WhoHas(s, tool, asStyle ? name : $"{from!.Name}, {name}");
        var replaces = taken is { } t && (asStyle ? t is { Style: PlayerStyle, Variant: null }
            : ReferenceEquals(t.Style, from!.Style) && t.Variant is { Own: not null } v && !(from.Saved && v == from.Style.Variants[0]));
        var isFree = taken is null || replaces;
        var noun = NounFor(d).ToLowerInvariant();
        var note = !isFree ? asStyle ? tool == PlannerTool.Interiors ? $"There is an interior called {name} already." : $"There is a {noun} style called {name} already." : $"{from!.Name} has a variant called {name} already."
            : replaces ? asStyle ? $"Replaces your {kindOf} {name}." : $"Replaces your variant {name}."
            : !asStyle ? $"Only materials are changed, so it is a variant of {from!.Name}."
            : from is null ? $"Saves as {(tool == PlannerTool.Interiors ? "an interior" : "a style")} of your own."
            : d is { Tool: PlannerTool.Interiors, Plot.Layout: not null } ? shape is not null ? "Its pieces are changed, so it is a new interior." : "The same pieces, as an interior of its own."
            : both ? "The same style, with what lies in it."
            : shape is not null ? RenamedPart(d, from) is null ? "Its shape is changed, so it is a new style." : "A part has a new name, so it is a new style."
            : "The same shape, as a style of its own.";
        g.Wrapped(note, inX, y + 80, inW, 16, isFree ? GameLook.Sub : GameLook.Bad);

        var canSave = name.Length > 0 && isFree;
        var most = asStyle ? MaxNameTyped : MostForVariant(from!.Name);
        if (g.TextField("L.name", inX, y + 130, inW, 42, ref _nameField, "Name", 19, lit: canSave, most, end: Icon.Edit)) _nameTyped = true;
        if (g.Button("L.save", inX, y + 187, 178, 44, "Save", canSave ? GameLook.Look.Main : GameLook.Look.Plain, Icon.Save, pad: UiPadButton.Menu, enabled: canSave) || (save && canSave))
        {
            if (asStyle) SaveStyle(s, d, name);
            else SaveVariant(s, d, from!.Style, name);
        }
        if (both)
        {
            if (g.Button("L.unchange", inX + 186, y + 187, inW - 186, 44, "Don\u2019t Save", size: 16)) _saveAsStyle = null;
            return y;
        }
        if (g.Button("L.unchange", inX + 186, y + 187, inW - 186, 44, "Undo Changes", enabled: from is not null || _styleBefore.Count > 0, size: 16))
        {
            if (from is not null) TakeAsItCame(s, tool, from);
            else UndoStyleChange(s, all: true);
        }
        g.Tooltip(from is not null ? $"Back to {from.FullName} as it was" : "Back to how it was");
        return y;
    }

    // ---- middle: the cross-section ----

    private void DrawCrossSectionPanel(PlannerClientConfig s, Draft d, float x, float y, float w, float h)
    {
        var g = _g;
        g.Group = (int)PadPanel.Bar;
        g.Frame(x, y, w, h, IsLit(PadPanel.Middle, x, y, w, h));
        float ix = x + 24, iw = w - 48;
        var tw = g.Text("CROSS-SECTION", ix, y + 41, 27, GameLook.Ink, bold: true);
        if (_tool == PlannerTool.Plots && PlotProfile.FromConfig(s).Pond is not null)
        {
            var show = g.Segment("D.show", ix + tw + 18, y + 24, 36, ["Plot", "Pond"], _showsPond ? 1 : 0, tip: "The plot, or the pond in it");
            if (show >= 0) _showsPond = show == 1;
        }
        else
        {
            g.Text(d.Plot is null ? $"Seen along the {ToolNoun(_tool).ToLowerInvariant()}" : d.Plot.IsPond ? "The edge of the pond" : "The edge of the plot", ix + tw + 16, y + 42, 17.5f, GameLook.Sub);
        }
        if (g.IconButton("D.fit", ix + iw - 68, y + 24, 68, 36, Icon.Fit, "Fit", size: 17)) FitCrossSection();
        var zoom = g.Stepper("D.zoom", ix + iw - 220, y + 24, 140, 36, $"{_cutZoom * 100:0}%", _cutZoom > 0.51f, _cutZoom < 3.99f, tip: "Zoom");
        if (zoom != 0) _cutZoom = Math.Clamp(_cutZoom * (zoom > 0 ? 1.25f : 0.8f), 0.5f, 4f);

        var picY = y + 72;
        var picH = h - 72 - 68;
        DrawCrossSection(s, d, ix, picY, iw, picH);

        // ---- adding a part ----
        var adds = AddableParts(d.Tool);
        var ay = picY + picH + 12;
        var from = ix + g.Text("ADD PART", ix, ay + 20, 16, GameLook.Caption, bold: true) + 14;
        var room = ix + iw - from - (adds.Length - 1) * 8;
        var bx = from;
        foreach (var (i, each) in WidthsFor([.. adds.Select(a => g.Measure(a.Label, 17) + 23)], room).Index())
        {
            var (label, kind, isWalk) = adds[i];
            var steps = d.Plot is not null && kind is null && !isWalk;
            var can = CanAdd(d, adds[i]);
            var hit = g.Hit($"D.add.{i}", bx, ay, each, 40, can);
            g.FadeBox(bx, ay, each, 40, GameLook.StepTop, GameLook.StepBottom);
            if (hit.Hovered) g.Rect(bx, ay, each, 40, GameLook.Ink.WithAlpha(hit.Held ? (byte)12 : (byte)32));
            g.Outline(bx, ay, each, 40, GameLook.StepEdge);
            if (hit.Focused) g.FocusRing(bx, ay, each, 40);
            var lw = g.Measure(label, 17);
            var sx = bx + (each - lw - 23) / 2;
            var color = AddColor(d, adds[i]);
            g.Box(sx, ay + 12, 15, 15, can ? color : color.WithAlpha(90), new Color(255, 255, 255, can ? (byte)120 : (byte)50));
            g.Text(label, sx + 23, ay + 19, 17, can ? GameLook.ButtonInk : GameLook.ButtonInk.WithAlpha(80), maxW: each - 30);
            if (steps) g.Tooltip("Stairs from the gate to the ground, on a raised or lowered plot");
            else if (isWalk) g.Tooltip("A covered walk around the inside, as in a cloister");
            else if (label == "Arcade") g.Tooltip("Arches and a roof over the sidewalk");
            if (hit.Clicked) AddPart(s, d, adds[i]);
            bx += each + 8;
        }
        if (g.Pad && _padPanel == PadPanel.Bar) g.Outline(ix - 7, ay - 7, iw + 14, 54, GameLook.Gold, 2);
    }

    /// <summary>Buttons of the same width, or if a name is too long for that, each as wide as its name needs.</summary>
    private static float[] WidthsFor(float[] names, float room)
    {
        var each = room / names.Length;
        if (names.All(n => n + 12 <= each)) return [.. names.Select(_ => each)];
        var beside = Math.Max((room - names.Sum()) / names.Length, 4);
        return [.. names.Select(n => Math.Min(n + beside, room))];
    }

    /// <param name="Kind">Null: something that isn't one of the boxes of a style.</param>
    private readonly record struct NewPartOf(string Label, RoadBoxKind? Kind, bool IsWalk = false)
    {
        public static implicit operator NewPartOf((string Label, RoadBoxKind? Kind) of) => new(of.Label, of.Kind);
    }

    private static readonly NewPartOf[] PondParts =
        [("Edge", RoadBoxKind.Curb), ("Path", RoadBoxKind.Sidewalk), ("Flower Bed", RoadBoxKind.Custom), ("Hedge", RoadBoxKind.Median), ("Wall", RoadBoxKind.Wall)];

    private static NewPartOf[] AddableParts(PlannerTool tool) => tool switch
    {
        PlannerTool.Canals => [("Water", RoadBoxKind.Water), ("Dig Out", RoadBoxKind.Carve), ("Canal Wall", RoadBoxKind.Wall), ("Wall Cap", RoadBoxKind.Curb),
            ("Walkway", RoadBoxKind.Sidewalk), ("Canal Bed", RoadBoxKind.Foundation), ("Arcade", null)],
        PlannerTool.Bridges => [("Deck", RoadBoxKind.Roadway), ("Beam", RoadBoxKind.Foundation), ("Curb", RoadBoxKind.Curb), ("Walkway", RoadBoxKind.Sidewalk),
            ("Railing", RoadBoxKind.Wall), ("Median", RoadBoxKind.Median), ("Piers", null)],
        PlannerTool.Interiors => PondParts,
        PlannerTool.Plots => [("Wall", RoadBoxKind.Wall), ("Wall Top", RoadBoxKind.Curb), ("Hedge", RoadBoxKind.Median), ("Path", RoadBoxKind.Sidewalk),
            ("Base", RoadBoxKind.Foundation), ("Moat", RoadBoxKind.Water), ("Stairs", null), new("Covered Walk", null, IsWalk: true)],
        _ => [("Road", RoadBoxKind.Roadway), ("Curb", RoadBoxKind.Curb), ("Sidewalk", RoadBoxKind.Sidewalk), ("Median", RoadBoxKind.Median),
            ("Wall", RoadBoxKind.Wall), ("Foundation", RoadBoxKind.Foundation), ("Arcade", null)],
    };

    private static bool CanAdd(Draft d, NewPartOf part) =>
        part.Kind is not null ? CanAddBoxes(d)
        : part.IsWalk ? d.Plot is { Walk: null }
        : d.Plot is { } plot ? plot.Steps == GateSteps.None || plot.GateWidthCells == 0
        : d.Road!.Bridge is { } bridge ? bridge.PierSpacingCells == 0 : CanAddBoxes(d, 3);

    private static Color AddColor(Draft d, NewPartOf part) => part.Kind is { } k ? BoxKindColor(k) : part.IsWalk ? InteriorPicture.Shown(Fill.Roof) : d.Plot is not null ? ZoneStepFill : d.Road!.IsBridge ? ZoneFoundFill : ZoneWallFill;

    /// <param name="cellX">Where to put it, if it doesn't lie in the middle. A road's side parts go to both sides.</param>
    private void AddPart(PlannerClientConfig s, Draft d, NewPartOf add, float? cellX = null)
    {
        if (add.IsWalk)
        {
            AddWalk(s, d);
        }
        else if (add.Kind is { } k)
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
        else
        {
            AddArcade(d);
            ApplyDraft(s, d);
        }
    }

    /// <summary>Arches and a roof over the sidewalk that lies furthest out, or over a new one.</summary>
    private void AddArcade(Draft d)
    {
        var walk = d.Parts.Where(b => b.Kind == RoadBoxKind.Sidewalk && b.MinX > 0 && b.WidthCells >= 3 && !d.Parts.Exists(o => o.MinY >= b.MaxY + 3 && o.CoversLateral(b.MaxX - 0.5f)))
            .MaxBy(b => b.MaxX);
        if (walk is null)
        {
            var side = NewPart(d, RoadBoxKind.Sidewalk);
            walk = side with { MaxX = Math.Min(CrossSectionBox.MaxCoordX, side.MinX + 5) };
            d.Parts.Add(walk);
        }
        // On the curb beside it where there is one, so that the sidewalk keeps its width.
        var curb = d.Parts.Find(b => b.Kind is RoadBoxKind.Curb or RoadBoxKind.Wall && b.MaxX == walk.MinX && b.WidthCells <= 2 && b.MaxY <= walk.MaxY + 2);
        var at = curb?.MinX ?? walk.MinX;
        var foot = curb?.MaxY ?? walk.MaxY;
        var top = Math.Min(walk.MaxY + 7, CrossSectionBox.MaxCoordY - 1);
        var stone = curb?.MaterialId is > 0 and var c ? c : walk.MaterialId;
        d.Parts.Add(new CrossSectionBox("Arcade", RoadBoxKind.Wall, at, at + 1, foot, top, stone, walk.Mirror, false, false) { Run = PartRun.Arches }.Clamped());
        d.Parts.Add(new CrossSectionBox("Arcade Roof", RoadBoxKind.Curb, at, walk.MaxX, top, top + 1, stone, walk.Mirror, false, false).Clamped());
        ChoosePart(d.Parts.Count - 2, add: false);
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
            if (plot.IsPond)
            {
                var from = plot.PerimeterBoxes.Count == 0 ? 0 : outside;
                return kind switch
                {
                    RoadBoxKind.Curb => Make("Edge", from, from + 1, 0, 1, false, true, true),
                    RoadBoxKind.Sidewalk => Make("Path", from, from + 3, 0, 1, false, true, true),
                    RoadBoxKind.Median => Make("Hedge", from, from + 1, 1, 3, false, false, true),
                    RoadBoxKind.Wall => Make("Wall", from, from + 1, 1, 4, false, false, true),
                    _ => Make("Flower Bed", from, from + 2, 0, 1, false, true, true),
                };
            }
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
        d.Road is { } road && (road.IsBridge || PartSpans.HasAny(road)) ? (330, 146) : _edited is PlannedPlot || d.Plot is { IsPond: true } ? (226, 172) : default;

    private void DrawInset(Draft d, float right, float y)
    {
        var (w, h) = InsetSize(d);
        if (w == 0) return;
        var x = right - w;
        _g.Box(x, y, w, h, GameLook.Page, GameLook.Trim);
        if (d.Road is { IsBridge: true } bridge) DrawBridgeFromSide(bridge, x + 1, y + 1, w - 2, h - 2);
        else if (d.Road is { } road) DrawRoadFromSide(road, x + 1, y + 1, w - 2, h - 2);
        else if (d.Plot is { IsPond: true } pond) DrawPondFromAbove((_edited as PlannedPlot)?.Shape.Points, pond, x, y, w, h);
        else if (_edited is PlannedPlot plot) DrawPlotFromAbove(plot, x, y, w, h);
    }

    /// <summary>One side of 16 m of road, as it looks from the middle.</summary>
    private void DrawRoadFromSide(RoadProfile p, float x, float y, float w, float h)
    {
        const int span = 32;
        var parts = p.Boxes.Where(b => !b.IsFluidOrAir && b.MaxX > 0 && b.MaxY > 0 && !(b.MinX == -b.MaxX && b.Kind is RoadBoxKind.Roadway or RoadBoxKind.Foundation)).ToList();
        var high = parts.Count > 0 ? parts.Max(b => b.MaxY) : 1;
        float cell = Math.Min(w / (span + 4), (h - 44) / (high + 1)), ground = y + h - 14;
        _g.Rect(x, ground, w, y + h - ground, GroundFill);
        DrawPartsFromSide(parts, span, x + (w - span * cell) / 2, cell, _ => ground);
        _g.Rect(x, ground, w, 2, GroundGrass);
        _g.Text("From the side", x + 10, y + 15, 15, GameLook.Sub);
    }

    /// <summary>Parts seen along the road, the furthest first.</summary>
    private void DrawPartsFromSide(List<CrossSectionBox> parts, int span, float x, float cell, Func<int, float> groundAt)
    {
        foreach (var b in parts.OrderByDescending(b => Math.Abs(b.MinX + b.MaxX)))
        {
            var color = BoxKindColor(b.Kind);
            for (var i = 0; i < span; i++)
                if (b.BottomAt(i + 0.5f, span) is { } from && b.MaxY > Math.Max(0, from))
                    _g.Rect(x + i * cell, groundAt(i) - b.MaxY * cell, cell + 0.4f, (b.MaxY - Math.Max(0, from)) * cell, color);
        }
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
        // A roof and what carries it are drawn as they are. Without one, what stands on the deck looks like a railing.
        var above = PartSpans.HasAny(p) ? p.Boxes.Where(b => b.CanHaveSpans && b.MaxX > 0 && b.MaxY > 1).ToList() : [];
        var rail = above.Count > 0 ? 0 : Math.Max(0, (p.Boxes.Count > 0 ? p.Boxes.Max(b => b.MaxY) : 1) - 1);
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
        if (above.Count > 0)
            DrawPartsFromSide(above, (int)span, x0, cell, i => ground - RoadGeometry.EvalBridgeLongitudinal(spec, (i + 0.5f) / span, span).ExtraY * cell);
        g.Text("From the side", x + 10, y + 15, 15, GameLook.Sub);
    }

    /// <summary>The pond as it gets built on level ground, seen from above. One that isn't drawn yet has a made-up shape.</summary>
    private void DrawPondFromAbove(IReadOnlyList<RoadPoint>? drawn, PlotProfile p, float x, float y, float w, float h)
    {
        var points = drawn is { Count: >= 3 } ? drawn : PondGeometry.Example;
        var g = _g;
        const float dot = 2;
        if (drawn is null && p.RoomCells >= 0)
        {
            // The example is the pond's own shape, not that of a plot around it.
            p = p.Clone();
            p.RoomCells = PlotProfile.NoRoom;
        }
        int x0 = points.Min(c => c.CellX), x1 = points.Max(c => c.CellX), z0 = points.Min(c => c.CellZ), z1 = points.Max(c => c.CellZ);
        var scale = Math.Min((w - 26) / Math.Max(1, x1 - x0), (h - 66) / Math.Max(1, z1 - z0));
        int across = Math.Max(1, (int)((x1 - x0) * scale / dot)), rows = Math.Max(1, (int)((z1 - z0) * scale / dot));
        var key = string.Join(',', points.Select(c => $"{c.CellX - x0} {c.CellZ - z0}")) + $"|{p.InsetCells} {p.ShoreCells} {p.PondDepthCells} {p.WaterDownCells} {p.EdgeUneven} {p.Straight}|{across}";
        if (key != _fromAbove.Key) _fromAbove = (key, PondGeometry.FromAbove(points, p, x0, z1, dot / scale, across, rows));

        float left = x + (w - across * dot) / 2, top = y + 31 + (h - 66 - rows * dot) / 2;
        foreach (var (row, from, to, water) in _fromAbove.Runs)
            g.Rect(left + from * dot, top + row * dot, (to - from) * dot, dot, water == 0 ? ZoneFoundFill : WaterByDepth[water - 1]);
        if (p.RoomCells >= 0) DrawEdgeFromAbove(points, (cx, cz) => new(left + (cx - x0) * scale, top + (z1 - cz) * scale));
        g.Text($"{(x1 - x0) * 0.5f:0.#} \u00d7 {(z1 - z0) * 0.5f:0.#} m", x + w / 2, y + 16, 15.5f, GameLook.Ink, align: 0.5f);
        g.Text(drawn is null ? "An example" : "Reshape it on the map", x + w / 2, y + h - 17, 14.5f, GameLook.Info, align: 0.5f);
    }
    private (string Key, List<(int Row, int From, int To, int Water)> Runs) _fromAbove = ("", []);
    private static readonly Color[] WaterByDepth = [new(74, 178, 232, 255), ZoneWaterFill, new(28, 128, 190, 255), new(20, 100, 154, 255)];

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
        DrawEdgeFromAbove(points, At);
        if (plot.Profile.GateWidthCells > 0)
            foreach (var gate in PlotGeometry.GateSpots(plot.Shape, plot.Profile))
            {
                var p = At(gate.X, gate.Z);
                g.Box(p.X - 6, p.Y - 6, 12, 12, GameLook.Info, GameLook.FocusInk);
            }
        g.Text($"{(x1 - x0) * 0.5f:0.#} \u00d7 {(z1 - z0) * 0.5f:0.#} m", x + w / 2, y + 16, 15.5f, GameLook.Ink, align: 0.5f);
        g.Text("Move gates on the map", x + w / 2, y + h - 17, 14.5f, GameLook.Info, align: 0.5f);
    }

    private void DrawEdgeFromAbove(IReadOnlyList<RoadPoint> points, Func<float, float, Vector2> at)
    {
        for (var i = 0; i < points.Count; i++)
        {
            RoadPoint from = points[i], to = points[(i + 1) % points.Count];
            Vector2 a = at(from.CellX, from.CellZ), b = at(to.CellX, to.CellZ);
            var dots = Math.Max(1, (int)(Vector2.Distance(a, b) / 2.5f));
            for (var k = 0; k <= dots; k++)
            {
                var p = Vector2.Lerp(a, b, k / (float)dots);
                _g.Rect(p.X - 2, p.Y - 2, 4, 4, ZoneWallFill);
            }
        }
    }

    // ---- middle: materials ----

    /// <param name="lead">Room for something else in front of its title.</param>
    private void DrawMaterialsPanel(PlannerClientConfig s, Draft d, float x, float y, float w, float h, bool creative, float lead = 0)
    {
        var g = _g;
        g.Group = (int)PadPanel.Materials;
        g.Frame(x, y, w, h, IsLit(PadPanel.Materials, x, y, w, h));
        float ix = x + 24, iw = w - 48;
        var several = _alsoParts.Count > 0;
        // Of several parts, the first one that has a material.
        var first = several && MaterialOfPart(d, _part) is null ? PartsOf(d).FirstOrDefault(p => IsChosen(p) && MaterialOfPart(d, p) is not null, _part) : _part;
        var name = several ? $"{_alsoParts.Count + 1} Parts" : PartName(d, _part);
        var at = ix + lead + g.Text(lead > 0 ? name : $"Material for {name}", ix + lead, y + 40, 20, GameLook.Ink, bold: true, maxW: iw * (lead > 0 ? 0.2f : 0.36f)) + 16;
        if (MaterialOfPart(d, first) is not { } has)
        {
            g.Wrapped(d.Parts[first].Kind == RoadBoxKind.Water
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
        at += g.Text(lead > 0 ? "IN THIS INTERIOR" : "IN THIS STYLE", at, rowY + 21, 16, GameLook.Caption, bold: true) + 12;
        byte use = 0, marked = 0, show = 0;
        // The first click of a double click may already have moved these along: the second one counts for the same material.
        var pointer = PointerOf(g.Ui) is { } pt ? new Vector2(pt.X, pt.Y) : default;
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
            TellMaterial(m);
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

        if (!IsHeld(g.Ui, UiMouseButton.Left)) _quickTwice = false;

        // ---- all of them ----
        _shownMaterials.Clear();
        var query = _search.Trim();
        var biome = BiomeShown(s);
        if (_materials is { } all)
        {
            foreach (var m in all)
            {
                if (!IsOnTab(s, m, _filter)) continue;
                if (!creative && !IsMaterialAllowed(m.MaterialId)) continue;
                if (biome.Length > 0 && BiomeRank(m.MaterialId, biome) == 2) continue;
                if (query.Length > 0 && !ResolveMaterialName(m.MaterialId).Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
                _shownMaterials.Add(m);
            }
        }
        if (biome.Length > 0) OwnFirst(_shownMaterials, biome);
        if (_blockBiomes is not null) DrawBiomeRow(s, ix, rowY + 50, iw);
        var gridY = rowY + 52 + BiomeRowH;
        var gridH = y + h - 20 - gridY;
        if (_shownMaterials.Count == 0)
        {
            g.Wrapped(_materials is null ? "Loading materials..."
                    : query.Length > 0 ? $"Nothing is called \"{query}\"."
                    : biome.Length > 0 ? $"There are none of {biome} here."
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
            if (_blockBiomes is not null) TellMaterial(m.MaterialId);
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
            else if (IsWalkPart(part) && d.Plot?.Walk is { } walk) walk[WalkFillOf(part)] = material;
            else if (part <= PartFills && d.Plot?.Layout is { } layout) layout[FillOf(part)] = material;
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
        <= PartFills => d.Plot!.Layout![FillOf(part)],
        < PartWalk => d.Plot!.EffectiveWalkMaterial(WalkFillOf(part)),
        _ => d.Parts[part] is { IsFluidOrAir: true } b && (d.Plot is null || b.Kind != RoadBoxKind.Water) ? null : d.MaterialOf(d.Parts[part]),
    };

    // ---- right: parts and options ----

    private static Fill FillOf(int part) => (Fill)(PartFills - part);

    private static bool HasPart(Draft d, int part) => part switch
    {
        // Of an interior that is laid out, the floor is one of the fills.
        <= PartFills => d is { Tool: PlannerTool.Interiors, Plot.Layout: { } layout } && PartFills - part < InteriorLayout.Fills && layout[FillOf(part)] != 0,
        < PartWalk => d is { Tool: PlannerTool.Plots, Plot.Walk: { } walk } && walk.Uses(WalkFillOf(part)),
        PartPad => d.Plot is not null && d is not { Tool: PlannerTool.Interiors, Plot.Layout: not null },
        // Under a floor that lies in a plot is that of the plot.
        PartFoundation => d.Plot is { } plot && (d.Tool == PlannerTool.Plots || plot.IsPond || plot.FillPadToGround),
        PartSteps => d.Plot is { GateWidthCells: > 0, Steps: not GateSteps.None },
        PartPiers => d.Road?.Bridge is { PierSpacingCells: > 0 },
        _ => part >= 0 && part < d.Parts.Count,
    };

    /// <summary>The part that is selected at first: the pad, the road or deck, or a canal's wall.</summary>
    private static int FirstPart(Draft d)
    {
        if (d is { Tool: PlannerTool.Interiors, Plot.Layout: { } layout }) return PartFills - (int)layout.Floor;
        if (d.Plot is not null) return PartPad;
        var at = d.Tool == PlannerTool.Canals ? d.Parts.FindIndex(b => b.Kind == RoadBoxKind.Wall) : d.Road!.PrimaryRoadIndex();
        return Math.Max(0, at);
    }

    /// <summary>From the topmost down.</summary>
    private static IEnumerable<int> PartsOf(Draft d)
    {
        for (var i = d.Parts.Count - 1; i >= 0; i--) yield return i;
        if (d is { Tool: PlannerTool.Interiors, Plot.Layout: { } layout })
            foreach (var fill in layout.Used)
                if (layout[fill] != 0) yield return PartFills - (int)fill;
        if (d is { Tool: PlannerTool.Plots, Plot.Walk: { } walk })
            foreach (var fill in walk.Used) yield return WalkPart(fill);
        foreach (var part in (int[])[PartSteps, PartPad, PartFoundation, PartPiers])
            if (HasPart(d, part)) yield return part;
    }

    private static string PartName(Draft d, int part) => part switch
    {
        PartPad => d.Plot!.IsPond ? "Pond Bed" : d.Tool == PlannerTool.Interiors ? "Floor" : "Pad",
        PartFoundation => d.Plot!.IsPond ? "Shore" : "Foundation",
        PartSteps => d.Plot!.Steps == GateSteps.Ramp ? "Ramp" : "Stairs",
        PartPiers => "Piers",
        <= PartFills => InteriorLayout.NameOf(FillOf(part)),
        < PartWalk => d.Plot!.Walk!.NameOf(WalkFillOf(part)),
        _ => d.Parts[part].Name,
    };

    private static string PartSize(Draft d, int part)
    {
        switch (part)
        {
            case PartFoundation when d.Plot!.IsPond: return $"{d.Plot.ShoreCells * 0.5f:0.#} m";
            case PartPad: return d.Plot!.ElevationOffsetCells == 0 ? "Level" : PadHeightText(d.Plot);
            case PartFoundation: return d.Plot!.FoundationCells > 0 ? $"{d.Plot.FoundationCells * 0.5f:0.#} m thick" : d.Plot.FillPadToGround ? "To the ground" : "Off";
            case PartSteps: return StepCount(d.Plot!) == 0 ? "Nothing to build" : d.Plot!.StepsGoInside ? "Inside" : "Outside";
            case PartPiers: return $"Every {d.Road!.Bridge!.PierSpacingMetres:0.#} m";
            case <= PartFills: return "";
            case < PartWalk: return WalkPartSize(d.Plot!.Walk!, WalkFillOf(part));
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
        <= PartFills => InteriorPicture.Shown(FillOf(part)),
        < PartWalk => InteriorPicture.Shown(WalkFillOf(part)),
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
            if (hit.Right && PointerOf(g.Ui) is { } p) OpenPartMenu(part, false, new(p.X / g.K, p.Y / g.K), 0);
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
            < PartWalk and > PartFills => DrawWalkOptions(s, d, ix, at, iw),
            _ => DrawBoxOptions(s, d, ix, at, iw),
        };

        at += 24;
        at = DrawOptions(s, ix, iw, at, $"Whole {NounFor(d).ToLowerInvariant()}");
        if (_edited is PlannedPlot plot)
        {
            at += 12;
            var half = (iw - 8) / 2;
            if (g.Button("D.turn", ix, at, half, 44, "Turn 90\u00b0", icon: Icon.Refresh, size: 17)) TurnPlot(plot);
            g.Tooltip(plot.Profile.IsPond ? "Turns the pond a quarter round" : "Turns the plot and its gates a quarter round");
            if (g.Button("D.again", ix + half + 8, at, half, 44, "Duplicate Plot", icon: Icon.Copy, size: 17)) DuplicatePlot(s, plot);
            g.Tooltip("Puts the same plot beside it, for you to drag where you want it");
            at += 44;
        }
        at += 10;
        _partsHeight = at - top;
        g.EndScroll(at);
        if (HasPart(d, clicked)) ChoosePart(clicked, g.Ui.HeldMods.HasFlag(KeyMods.Shift));
    }

    private int StepRow(string id, float x, ref float y, float w, ArtPiece icon, string label, string value, bool less, bool more, string tip)
    {
        _g.Row(id, x, y, w, icon, label);
        var by = _g.Stepper(id, x + w - 8 - 146, y + 5, 146, 36, value, less, more);
        _g.RowTip(id, x, y, w, label, tip, !more ? "This is the most" : !less ? "This is the least" : "");
        y += GameLook.RowHeight;
        return by;
    }

    private bool SwitchedRow(string id, float x, ref float y, float w, ArtPiece icon, string label, bool on, string tip)
    {
        var hit = _g.SwitchRow(id, x, y, w, icon, label, on, on ? "On" : "Off");
        _g.Tooltip(tip, title: label);
        y += GameLook.RowHeight;
        return hit;
    }

    private int ChoiceRow(string id, float x, ref float y, float w, ArtPiece icon, string label, string[] labels, int chosen, string[] each, int disabled = -1)
    {
        _g.Row(id, x, y, w, icon, label);
        var picked = _g.Segment(id, x + w - 8 - _g.SegmentWidth(labels), y + 5, 36, labels, chosen, disabled: disabled);
        _g.RowTip(id, x, y, w, label, labels, each, chosen, disabled);
        y += GameLook.RowHeight;
        return picked;
    }

    private float DrawPadOptions(PlannerClientConfig s, Draft d, float x, float y, float w)
    {
        var p = d.Plot!;
        if (p.IsPond)
        {
            // Its depth and its shore's width are below, with what goes for the whole pond.
            DrawReset(s, d, x, y + 10, w);
            return y + 50;
        }
        if (_part == PartPad)
        {
            var thick = StepRow("D.thick", x, ref y, w, Icon.Layers, "Thickness", $"{p.PadThicknessCells * 0.5f:0.#} m", p.PadThicknessCells > 1, p.PadThicknessCells < 4,
                "How thick the pad is");
            if (thick != 0)
            {
                p.PadThicknessCells += thick;
                ApplyDraft(s, d);
            }
        }
        if (_part == PartFoundation)
        {
            var under = StepRow("D.under", x, ref y, w, Icon.Layers, "Thickness", p.FoundationCells > 0 ? $"{p.FoundationCells * 0.5f:0.#} m" : p.FillPadToGround ? "Auto" : "None",
                p.FoundationCells > 0, p.FoundationCells < PlotProfile.MaxFoundationCells,
                "How far the foundation goes down. Auto is down to the ground.");
            if (under != 0)
            {
                p.FoundationCells += under;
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
        DrawReset(s, d, x, y + 10, w);
        return y + 50;
    }

    private float DrawStepOptions(PlannerClientConfig s, Draft d, float x, float y, float w)
    {
        var p = d.Plot!;
        var note = StepCount(p) == 0
            ? "The plot is level with the ground, so there is nothing to build. Raise or lower it by 1 m or more."
            : p.Walk is not null ? p.StepsGoInside ? "They are inside, since outside they would have to come up through the moat." : "They are outside, since there is a covered walk inside."
            : _g.Pad ? "In the picture, press left or right on the D-pad to put them inside or outside."
            : "Drag them across the edge in the picture to put them inside or outside.";
        y += 8;
        y += _g.Wrapped(note, x, y, w, 16.5f, GameLook.Sub) + 10;
        DrawReset(s, d, x, y, w);
        y += 46;
        if (_g.Button("D.delete", x, y, w, 42, $"Remove {PartName(d, PartSteps)}", GameLook.Look.Danger, Icon.Trash, "Del", size: 17)) DeletePart(s, d);
        return y + 42;
    }

    private string DuplicateTip => _g.Pad ? "Puts a copy on top" : "Puts a copy on top. Ctrl+C and Ctrl+V put one at the mouse, also in another style.";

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
        var copy = g.Button("D.copy", x, y, half, 40, "Duplicate", icon: Icon.Copy, enabled: CanAddBoxes(d, boxes.Count), size: 16.5f);
        g.Tooltip(DuplicateTip);
        var delete = g.Button("D.delete", x + half + 8, y, half, 40, $"Delete {_alsoParts.Count + 1} Parts", GameLook.Look.Danger, Icon.Trash, size: 16.5f);
        DrawReset(s, d, x, y + 46, w);
        if (delete) DeletePart(s, d);
        else if (copy) DuplicateParts(s, d);
        return y + 86;
    }

    private float DrawPierOptions(PlannerClientConfig s, Draft d, float x, float y, float w)
    {
        var road = d.Road!;
        var b = road.Bridge!;
        var thick = StepRow("D.pier", x, ref y, w, Icon.Width, "Thickness", $"{b.PierWidthMetres:0.#} m", b.PierWidthCells > BridgeSpec.MinPierWidthCells, b.PierWidthCells < BridgeSpec.MaxPierWidthCells,
            "How thick each pier is");
        if (thick != 0) ApplyBridge(s, road, b with { PierWidthCells = b.PierWidthCells + thick }, "");
        y += 10;
        DrawReset(s, d, x, y, w);
        y += 46;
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

        var wide = StepRow("D.width", x, ref y, w, Icon.Width, "Width", $"{b.WidthMetres:0.#} m", b.WidthCells > (centred ? 2 : 1), b.MaxX < CrossSectionBox.MaxCoordX && b.MinX > CrossSectionBox.MinCoordX,
            centred ? "Grows to both sides" : "Grows outward");
        if (wide != 0)
            next = centred ? b with { MinX = b.MinX - wide, MaxX = b.MaxX + wide } : b.MaxX <= 0 ? b with { MinX = b.MinX - wide } : b with { MaxX = b.MaxX + wide };
        var high = StepRow("D.high", x, ref y, w, Icon.Depth, low ? "Depth" : "Height", $"{b.HeightMetres:0.#} m", b.HeightCells > 1,
            low ? b.MinY > CrossSectionBox.MinCoordY : b.MaxY < CrossSectionBox.MaxCoordY, low ? "Grows downward" : "Grows upward");
        if (high != 0) next = low ? b with { MinY = b.MinY - high } : b with { MaxY = b.MaxY + high };

        if (!centred)
        {
            // Further out is always more, also for a part that lies on the left.
            var side = b.MaxX <= 0 ? -1 : 1;
            var away = side < 0 ? -b.MaxX : b.MinX;
            var move = StepRow("D.away", x, ref y, w, Icon.Center, plot ? "From the edge" : "From the middle", $"{away * 0.5f:0.#} m",
                plot ? b.MinX > CrossSectionBox.MinCoordX : away > 0, side < 0 ? b.MinX > CrossSectionBox.MinCoordX : b.MaxX < CrossSectionBox.MaxCoordX,
                plot ? "From the drawn line outward. Below 0 it begins inside." : "From the middle line to this part");
            if (move != 0) next = b with { MinX = b.MinX + move * side, MaxX = b.MaxX + move * side };
        }
        // A plot's walls are measured from the top of its pad, and its moat from the ground around it.
        var sunk = plot && b.IsFluidOrAir;
        var pond = d.Plot is { IsPond: true };
        var level = sunk ? 1 - b.MaxY : plot ? b.MinY - 1 : b.MinY;
        var lift = StepRow("D.above", x, ref y, w, Icon.Offset, sunk ? "Below the ground" : "Bottom at", $"{level * 0.5f:0.#} m",
            sunk ? b.MaxY < CrossSectionBox.MaxCoordY : b.MinY > CrossSectionBox.MinCoordY, sunk ? b.MinY > CrossSectionBox.MinCoordY : b.MaxY < CrossSectionBox.MaxCoordY,
            sunk ? "How far below the ground its top is" : $"From the top of the {(plot && !pond ? "plot's pad" : "ground")} to the bottom of this part");
        if (lift != 0)
        {
            if (sunk) lift = -lift;
            next = b with { MinY = b.MinY + lift, MaxY = b.MaxY + lift };
        }

        if (!plot && b.CanHaveSpans)
        {
            var run = ChoiceRow("D.run", x, ref y, w, Icon.Arch, "Form", ["Solid", "Posts", "Arches"], (int)b.Run, ["One piece from end to end", "Posts, open between them", "Arches from post to post"]);
            if (run >= 0) next = b with { Run = (PartRun)run };
            if (b.Run != PartRun.Solid)
            {
                var every = StepRow("D.every", x, ref y, w, Icon.Piers, "Distance", $"{b.EveryCells * 0.5f:0.#} m", b.EveryCells > Math.Max(CrossSectionBox.MinEveryCells, b.PostCells + 2), b.EveryCells < CrossSectionBox.MaxEveryCells,
                    "From one post to the next");
                if (every != 0) next = b with { EveryCells = b.EveryCells + every };
                var post = StepRow("D.post", x, ref y, w, Icon.Width, "Post width", $"{b.PostCells * 0.5f:0.#} m", b.PostCells > 1, b.PostCells < Math.Min(CrossSectionBox.MaxPostCells, b.EveryCells - 2),
                    "How wide each post is");
                if (post != 0) next = b with { PostCells = b.PostCells + post };
            }
        }
        if (!plot && !centred && SwitchedRow("D.both", x, ref y, w, Icon.Mirror, "On both sides", b.Mirror, "The same part on the other side too"))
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
        if (g.Button("D.ground", x + half + 8, y, half, 40, sunk ? "Fill to the Brim" : plot && !pond ? "Set on Pad" : "Set on Ground", icon: Icon.Ground, enabled: b.MinY != rest, size: 16.5f))
            next = b with { MinY = rest, MaxY = rest + b.HeightCells };
        y += 46;
        var order = 0;
        if (g.Button("D.front", x, y, half, 40, "To the Front", icon: Icon.Offset, enabled: _part + 1 < d.Parts.Count, size: 16.5f)) order = 1;
        g.Tooltip("Where two parts overlap, the one in front is built");
        if (g.Button("D.back", x + half + 8, y, half, 40, "To the Back", icon: Icon.Topdown, enabled: _part > 0, size: 16.5f)) order = -1;
        g.Tooltip("Where two parts overlap, the one in front is built");
        y += 46;
        var copy = g.Button("D.copy", x, y, half, 40, "Duplicate", icon: Icon.Copy, enabled: CanAddBoxes(d), size: 16.5f);
        g.Tooltip(DuplicateTip);
        var delete = g.Button("D.delete", x + half + 8, y, half, 40, "Delete", GameLook.Look.Danger, Icon.Trash, enabled: plot || d.Parts.Count > 1, size: 16.5f);
        y += 46;
        DrawReset(s, d, x, y, w);
        y += 40;

        if (delete)
        {
            DeletePart(s, d);
        }
        else if (copy)
        {
            DuplicateParts(s, d);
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
        else if (IsWalkPart(_part))
        {
            d.Plot!.Walk = null;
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
        if (gone.Exists(IsWalkPart)) d.Plot!.Walk = null;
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

    // ---- changing a style ----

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
        if (presetName is not null)
        {
            var name = presetName.Length > 0 ? presetName : NameAfterChange(s, new(PlannerTool.Plots, null, profile));
            // A floor with materials of its own goes by its own name.
            if (presetName.Length == 0 && profile is { IsPond: false, Pond: null } && StyleBehind(s, PlannerTool.Interiors, profile.Interior) is { Variant.IsSame: false } lies && IsFloor(lies.Style))
                profile.Interior = NameAfterChange(s, new(PlannerTool.Interiors, null, InsideOf(profile, IsBare(profile, EdgeInHand(s)))));
            s.ActivePlotPreset = name;
        }
        profile.SaveToConfig(s);
        StyleChanged(immediatePreview);
    }

    /// <summary>Takes back what was changed about a style. For a plot, what lies in it isn't part of that.</summary>
    private void TakeAsItCame(PlannerClientConfig s, PlannerTool tool, StyleChoice from)
    {
        if (tool is not (PlannerTool.Plots or PlannerTool.Interiors))
        {
            UseStyle(s, tool, from);
            return;
        }
        CancelCutawayDrag();
        var plot = from.Plot!.Clone();
        // What lies in the plot is changed on its own page, so it stays.
        var now = PlotProfile.FromConfig(s);
        if (tool == PlannerTool.Plots && now.Pond is { } pond) (plot.Pond, plot.Interior) = (pond, now.Interior);
        if (tool == PlannerTool.Plots && now.Layout is { } layout) (plot.Pond, plot.Layout, plot.PadMaterial, plot.Interior) = (null, layout.Clone(), now.PadMaterial, now.Interior);
        ApplyDraft(s, new(tool, null, plot), name: from.FullName);
        if (from.Variant.Own is not null) EnsureSelectedMaterialAllowed();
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
