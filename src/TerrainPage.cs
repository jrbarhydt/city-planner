using System.Numerics;
using Kiln;

namespace CityPlanner;

/// <summary>What the Terrain tool shows: its options at the side or in a bar on the map, the brush under the pointer, and the plan
/// on the right.</summary>
internal sealed partial class PlannerMode
{
    private static readonly Color TerrainColor = new(222, 196, 142);
    private static readonly string[] BrushNames = ["Raise", "Level", "Smooth", "Restore"];
    private static readonly ArtPiece[] BrushIcons = [Icon.Raise, Icon.Level, Icon.Smooth, Icon.Restore];
    private static readonly string[] BrushTips = ["Raise or lower the ground", "Bring the ground to one height", "Even out bumps and steps", "Take back what is planned where you brush"];
    private static readonly string[] Smoothings = ["Light", "Medium", "Strong"];

    /// <summary>One setting of the brush: a few choices, or a value to step.</summary>
    /// <param name="Do">Gets the choice, or -1 and 1 for a step.</param>
    private sealed record TerrainOption(string Id, ArtPiece Icon, string Label, Action<int> Do)
    {
        public string[] Choices { get; init; } = [];
        public string[] Each { get; init; } = [];
        public int Chosen { get; init; }
        public string Value { get; init; } = "";
        public bool Less { get; init; } = true;
        public bool More { get; init; } = true;
        public string Tip { get; init; } = "";
        public bool Picks { get; init; }
    }

    private List<TerrainOption> BrushOptions(PlannerClientConfig s)
    {
        void Set(Action set)
        {
            EndStroke();
            set();
            SaveConfigLater();
        }
        var list = new List<TerrainOption>();
        switch (Brush)
        {
            case TerrainTool.Raise:
                list.Add(new("T.way", s.TerrainLowers ? Icon.Lower : Icon.Raise, "Direction", i => Set(() => s.TerrainLowers = i == 1))
                    { Choices = ["Raise", "Lower"], Each = ["Adds ground", "Takes ground away"], Chosen = s.TerrainLowers ? 1 : 0 });
                list.Add(new("T.stroke", Icon.Height, "Each stroke", i => StepStroke(s, i))
                    { Value = $"{s.TerrainStrokeMetres:0.##} m", Less = s.TerrainStrokeMetres > StrokeSteps[0], More = s.TerrainStrokeMetres < StrokeSteps[^1], Tip = "How far one stroke goes" });
                break;
            case TerrainTool.Level:
                var height = LevelHeight;
                list.Add(new("T.height", Icon.Height, "Height", StepLevelHeight)
                {
                    Value = height is { } h ? HeightText(h) : "-", Less = height > _terrain?.Lowest, More = height < _terrain?.Highest, Picks = true,
                    Tip = height is null ? "Not set yet: it is the height where you begin" : _levelTo is null ? "The build level, until you set another" : "What the ground comes to",
                });
                list.Add(new("T.change", Icon.Ground, "Change", i => Set(() => s.TerrainLevelChange = i))
                    { Choices = ["Both", "Only dig", "Only fill"], Each = ["Digs and fills", "Only takes ground away", "Only adds ground"], Chosen = Math.Clamp(s.TerrainLevelChange, 0, 2) });
                break;
            case TerrainTool.Smooth:
                list.Add(new("T.strength", Icon.Strength, "Strength", i => Set(() => s.TerrainSmoothing = i))
                    { Choices = Smoothings, Each = ["A little", "More", "The most"], Chosen = Math.Clamp(s.TerrainSmoothing, 0, 2) });
                break;
        }
        return list;
    }

    private List<TerrainOption> BrushShape(PlannerClientConfig s) =>
    [
        new("T.size", Icon.Size, "Size", i => StepBrushSize(s, i))
            { Value = $"{s.TerrainSizeMetres:0.#} m", Less = s.TerrainSizeMetres > BrushSizes[0], More = s.TerrainSizeMetres < BrushSizes[^1], Tip = _g.Pad ? "Left and right on the D-pad change it on the map" : "Ctrl and the mouse wheel change it on the map" },
        new("T.edge", Icon.Edge, "Edge", i => ChangeBrush(() => s.TerrainEdge = i))
            { Choices = ["Hard", "Medium", "Soft"], Each = ["Runs out at the rim", "Runs out halfway", "Runs out from the middle"], Chosen = Math.Clamp(s.TerrainEdge, 0, 2) },
        new("T.shape", Icon.Shape, "Shape", i => ChangeBrush(() => s.TerrainSquare = i == 1))
            { Choices = ["Round", "Square"], Each = ["A circle", "A square"], Chosen = s.TerrainSquare ? 1 : 0 },
    ];

    private void ChangeBrush(Action set)
    {
        EndStroke();
        set();
        SaveConfigLater();
    }

    private void PickHeight(PlannerClientConfig s)
    {
        _pickingHeight = !_pickingHeight;
        if (_pickingHeight && _menuPad) UsePanel(s, PadPanel.Middle);
    }

    // ---- how large the map is ----

    /// <summary>Large leaves out the left side, which only the Terrain tool can do without: its options lie on the map then.</summary>
    private enum MapSize { Default, Large, Fullscreen }

    private static readonly string[] MapSizeNames = ["Default View", "Large Map View", "Fullscreen Map"];

    private MapSize Size => _panelsHidden ? MapSize.Fullscreen : TerrainBarShown ? MapSize.Large : MapSize.Default;

    private MapSize NextSize => Size switch
    {
        MapSize.Fullscreen => MapSize.Default,
        MapSize.Default when _terrainMode => MapSize.Large,
        _ => MapSize.Fullscreen,
    };

    private void SetMapSize(PlannerClientConfig s, MapSize size)
    {
        _panelsHidden = size == MapSize.Fullscreen;
        if (_terrainMode && !_panelsHidden && s.TerrainBar != (size == MapSize.Large))
        {
            s.TerrainBar = !s.TerrainBar;
            SaveConfigLater();
        }
        log.Info($"map: {MapSizeNames[(int)size]}");
    }

    private void SwitchOptions(PlannerClientConfig s, MapSize size)
    {
        SetMapSize(s, size);
        if (_menuPad) UsePanel(s, PadPanel.Left);
    }

    // ---- at the side ----

    private void DrawTerrainSide(PlannerClientConfig s, float last)
    {
        var g = _g;
        const float each = (LeftW - 18) / 4;
        var y = 204f;
        g.Heading("Shape the ground", LeftX, y, LeftW);
        y += 17;
        for (var i = 0; i < 4; i++)
        {
            var x = LeftX + i * (each + 6);
            var on = (int)Brush == i;
            var hit = g.Hit($"T.tool.{i}", x, y, each, 72);
            g.Tooltip(BrushTips[i], title: BrushNames[i]);
            g.Rect(x, y, each, 72, on ? GameLook.On : hit.Hovered ? GameLook.Hover : GameLook.Field);
            g.Outline(x, y, each, 72, on ? GameLook.SelBar : GameLook.FieldEdge, on ? 2 : 1);
            g.Icon(BrushIcons[i], x + each / 2, y + 27, 30, on || hit.Hovered ? TerrainColor : GameLook.Muted);
            g.Text(BrushNames[i], x + each / 2, y + 56, 16.5f, on ? GameLook.Ink : GameLook.Sub, bold: on, align: 0.5f);
            if (hit.Focused) g.FocusRing(x, y, each, 72);
            if (hit.Clicked) TakeBrush(s, (TerrainTool)i);
        }
        y += 72 + 26;

        if (BrushOptions(s) is { Count: > 0 } own)
        {
            g.Heading(BrushNames[(int)Brush], LeftX, y, LeftW);
            y += 13;
            foreach (var option in own) DrawTerrainRow(s, option, ref y);
            y += 24;
        }
        g.Heading("Brush", LeftX, y, LeftW);
        y += 13;
        foreach (var option in BrushShape(s)) DrawTerrainRow(s, option, ref y);

        if (g.Button("T.layout", LeftX, last, LeftW, 44, "Large Map View", icon: Icon.Fullscreen)) SwitchOptions(s, MapSize.Large);
        g.Tooltip("Moves these options onto the map");
    }

    private void DrawTerrainRow(PlannerClientConfig s, TerrainOption o, ref float y)
    {
        if (o.Choices.Length > 0)
        {
            if (ChoiceRow(o.Id, LeftX, ref y, LeftW, o.Icon, o.Label, o.Choices, o.Chosen, o.Each) is >= 0 and var picked) o.Do(picked);
            return;
        }
        if (!o.Picks)
        {
            if (StepRow(o.Id, LeftX, ref y, LeftW, o.Icon, o.Label, o.Value, o.Less, o.More, o.Tip) is not 0 and var by) o.Do(by);
            return;
        }
        _g.Row(o.Id, LeftX, y, LeftW, o.Icon, o.Label);
        DrawPickButton(s, LeftX + LeftW - 8 - 146 - 42, y + 5, 36);
        var step = _g.Stepper(o.Id, LeftX + LeftW - 8 - 146, y + 5, 146, 36, o.Value, o.Less, o.More);
        _g.RowTip(o.Id, LeftX, y, LeftW, o.Label, o.Tip);
        y += GameLook.RowHeight;
        if (step != 0) o.Do(step);
    }

    private void DrawPickButton(PlannerClientConfig s, float x, float y, float h)
    {
        if (_g.Toggle("T.pick", x, y, 36, h, Icon.Pick, "", _pickingHeight)) PickHeight(s);
        _g.Tooltip(_g.Pad ? "Take the height from the map. Y does it there too." : "Take the height from the map. A right-click does it too.");
    }

    // ---- in a bar on the map ----

    private void DrawTerrainBar(PlannerClientConfig s, float mapX, float mapW)
    {
        var g = _g;
        g.Group = (int)PadPanel.Left;
        var lit = g.Pad && _padPanel == PadPanel.Left;
        const float high = 54, each = 112, pad = 8, gap = 22;
        var middle = mapX + RulerLeft + (mapW - RulerLeft) / 2;

        const float toolsW = pad * 2 + each * 4 + 6 * 4 + 40;
        float x = middle - toolsW / 2, y = _bottom - 46 - 12 - high;
        CoverMap(x, y, toolsW, high);
        g.Box(x, y, toolsW, high, GameLook.Tip.WithAlpha(244), lit ? GameLook.Gold : GameLook.TipEdge);
        x += pad;
        for (var i = 0; i < 4; i++, x += each + 6)
        {
            if (g.Toggle($"T.tool.{i}", x, y + pad, each, high - pad * 2, BrushIcons[i], BrushNames[i], (int)Brush == i)) TakeBrush(s, (TerrainTool)i);
            g.Tooltip(BrushTips[i]);
        }
        if (g.IconButton("T.layout", x, y + pad, 40, high - pad * 2, Icon.Shrink)) SwitchOptions(s, MapSize.Default);
        g.Tooltip("Default View");

        List<TerrainOption> options = [.. BrushOptions(s), .. BrushShape(s)];
        float WidthOf(TerrainOption o) => g.Measure(o.Label, 16.5f) + 8 + (o.Choices.Length > 0 ? g.SegmentWidth(o.Choices) : 140 + (o.Picks ? 42 : 0));
        var wide = pad * 2 + 12 + options.Sum(WidthOf) + gap * (options.Count - 1);
        x = middle - wide / 2;
        y -= high + 6;
        CoverMap(x, y, wide, high);
        g.Box(x, y, wide, high, GameLook.Tip.WithAlpha(244), lit ? GameLook.Gold : GameLook.TipEdge);
        x += pad + 6;
        foreach (var o in options)
        {
            var end = x + WidthOf(o);
            x += g.Text(o.Label, x, y + high / 2 - 1, 16.5f, GameLook.Sub) + 8;
            if (o.Picks)
            {
                DrawPickButton(s, x, y + pad, high - pad * 2);
                x += 42;
            }
            if (o.Choices.Length > 0)
            {
                if (g.Segment(o.Id, x, y + pad, high - pad * 2, o.Choices, o.Chosen) is >= 0 and var picked) o.Do(picked);
            }
            else if (g.Stepper(o.Id, x, y + pad, 140, high - pad * 2, o.Value, o.Less, o.More, tip: o.Tip) is not 0 and var by)
            {
                o.Do(by);
            }
            x = end + gap;
        }
    }

    /// <summary>The tools, for when the panel that has them isn't there. Returns how wide they are.</summary>
    private float DrawToolsInBar(PlannerClientConfig s, float x, float y, float h)
    {
        string[] names = ["Select", .. ToolNames, "Terrain"];
        var picked = _g.Segment("B.tools", x, y, h, names, names.Length - 1);
        if (picked == 0) SetSelectMode(s, true);
        else if (picked is > 0 and <= 4) SetActiveTool((PlannerTool)(picked - 1));
        return _g.SegmentWidth(names);
    }

    // ---- the brush on the map ----

    /// <summary>The place of a pointer on the flat map, in world cells with fractions.</summary>
    private static Vector2 SpotOf(DecodedMap map, in MapFrame f, Vector2 p)
    {
        var u = f.U0 + (p.X - f.X) / f.W * (f.U1 - f.U0);
        var v = f.V0 + (p.Y - f.Y) / f.H * (f.V1 - f.V0);
        return new(map.Snapshot.OriginCellX + u * map.Width, map.Snapshot.OriginCellZ + (1 - v) * map.Depth);
    }

    private void DrawBrush(UiDraw ui, PlannerClientConfig s, DecodedMap map, in MapFrame f)
    {
        if (_brushAt is not { } at || _building) return;
        var ink = new Color(255, 246, 214, 235);
        var rim = new Color(12, 14, 20, 150);
        if (_pickingHeight)
        {
            if (ScreenOf(map, f, at) is { } spot) Cross(spot, 9);
            return;
        }
        var radius = s.TerrainSizeMetres; // in cells: half of it, and two cells to a metre
        var edge = new TerrainBrush(Brush, radius, (BrushEdge)Math.Clamp(s.TerrainEdge, 0, 2), s.TerrainSquare, 0);
        var inner = radius * (1 - edge.Falloff);
        if (_active3DView is null)
        {
            // The ring itself, with a dark one around it so that it shows on light ground too.
            var c = ScreenOf(map, f, at)!.Value;
            var r = radius * f.W / ((f.U1 - f.U0) * map.Width);
            void Ring(float by, Color color, float thick) =>
                ui.DrawRect(UiLayer.Window, c.X - r - by, c.Y - r - by, c.X + r + by, c.Y + r + by, color, s.TerrainSquare ? 0 : r + by, thick);
            Ring(1.5f, rim, 1.5f);
            Ring(-1.5f, rim, 1.5f);
            Ring(0, ink, 2f);
            Dots(inner, Math.Clamp((int)(inner / radius * r * MathF.Tau / 11), 8, 90), 1.2f);
            Cross(c, 6);
        }
        else
        {
            Dots(radius, 72, 1.8f);
            Dots(inner, 36, 1.2f);
            if (ScreenOf(map, f, at) is { } c) Cross(c, 6);
        }

        void Cross(Vector2 c, float arm)
        {
            ui.DrawRect(UiLayer.Window, c.X - arm - 1, c.Y - 2, c.X + arm + 1, c.Y + 2, rim, 0, 0);
            ui.DrawRect(UiLayer.Window, c.X - 2, c.Y - arm - 1, c.X + 2, c.Y + arm + 1, rim, 0, 0);
            ui.DrawRect(UiLayer.Window, c.X - arm, c.Y - 1, c.X + arm, c.Y + 1, ink, 0, 0);
            ui.DrawRect(UiLayer.Window, c.X - 1, c.Y - arm, c.X + 1, c.Y + arm, ink, 0, 0);
        }

        // Along a circle, or along a square's four sides.
        void Dots(float reach, int count, float size)
        {
            if (reach < 0.5f) return;
            for (var i = 0; i < count; i++)
            {
                var turn = i * MathF.Tau / count;
                float dx = MathF.Cos(turn), dz = MathF.Sin(turn);
                if (s.TerrainSquare)
                {
                    var part = i * 4f / count;
                    var along = part % 1 * 2 - 1;
                    (dx, dz) = (int)part switch { 0 => (along, 1f), 1 => (1f, -along), 2 => (-along, -1f), _ => (-1f, along) };
                }
                if (ScreenOf(map, _shownFrame, new(at.X + dx * reach, at.Y + dz * reach)) is not { } p) continue;
                ui.DrawRect(UiLayer.Window, p.X - size - 1, p.Y - size - 1, p.X + size + 1, p.Y + size + 1, rim, size + 1, 0);
                ui.DrawRect(UiLayer.Window, p.X - size, p.Y - size, p.X + size, p.Y + size, ink, size, 0);
            }
        }
    }

    private MapFrame _shownFrame;

    /// <summary>Where a place in world cells with fractions shows. In 3D only where it can be seen.</summary>
    private Vector2? ScreenOf(DecodedMap map, in MapFrame f, Vector2 at)
    {
        if (_active3DView is null)
        {
            var u = (at.X - map.Snapshot.OriginCellX) / map.Width;
            var v = 1 - (at.Y - map.Snapshot.OriginCellZ) / map.Depth;
            return new(f.X + (u - f.U0) / (f.U1 - f.U0) * f.W, f.Y + (v - f.V0) / (f.V1 - f.V0) * f.H);
        }
        return WorldCellToScreen(map, (int)MathF.Floor(at.X), (int)MathF.Floor(at.Y), f.X, f.Y, f.W, f.H, f.U0, f.V0, f.U1, f.V1, out var x, out var y) ? new(x, y) : null;
    }

    /// <summary>The height of the ground at a place, planned and as it is. Null outside, and where there is none.</summary>
    private (float Now, float Before, bool Stays)? GroundUnder(Vector2? spot)
    {
        if (spot is not { } at || _terrain is not { } plan || _map is not { } map) return null;
        var i = plan.At((int)MathF.Floor(at.X), (int)MathF.Floor(at.Y));
        return i < 0 || i >= map.HeightsQ.Length || map.HeightsQ[i] == 0 ? null : (plan.Now[i], plan.Ground[i], plan.Keep[i]);
    }

    private static string ByMetres(float cells) => $"{(cells < 0 ? "-" : "+")}{MathF.Abs(cells) * 0.5f:0.0} m";

    /// <summary>Beside the pointer: how high the ground will be, and how much that changes.</summary>
    private void DrawBrushTag(float x, float y, float w, float h)
    {
        if (_building || GroundUnder(_brushAt) is not var (now, before, stays) || (PadOnMap ? _padAt : PointerOf(_g.Ui)) is not { } p) return;
        var g = _g;
        const float size = 18, high = 32;
        var by = now - before;
        var changed = MathF.Abs(by) > TopoRenderer.ShownChange;
        var text = HeightText(now);
        var note = _pickingHeight ? "" : stays ? "stays" : changed ? ByMetres(by) : "";
        var tw = g.Measure(text, size);
        var wide = tw + 22 + (note.Length > 0 ? g.Measure(note, size) + 10 : 0);
        var bx = Math.Clamp(p.X / g.K + 16, x + 6, Math.Max(x + 6, x + w - wide - 6));
        var top = Math.Clamp(p.Y / g.K - high - 14, y + 6, y + h - high - 6);
        g.Box(bx, top, wide, high, GameLook.Tip.WithAlpha(240), GameLook.TipEdge);
        g.Text(text, bx + 11, top + high / 2, size, GameLook.Ink);
        g.Text(note, bx + 21 + tw, top + high / 2, size, stays ? GameLook.Muted : by < 0 ? TopoRenderer.Dug : TopoRenderer.Filled);
    }

    // ---- the plan on the right ----

    private void DrawTerrainPlan(PlannerClientConfig s, float x, bool creative)
    {
        var g = _g;
        var plan = _terrain;
        var steps = plan?.Steps ?? [];
        var free = creative || _terrainPreview?.Creative == true;
        var idle = !_building && _terrainBuiltAt == 0;

        var row = _bottom - 125;
        var undoClear = steps.Count == 0 && _clearedTerrain is not null;
        if (g.Button("R.undo", x, row, 123, 39, undoClear ? "Undo Clear" : "Undo Step", key: "Z", pad: UiPadButton.FaceLeft, enabled: idle && CanUndoTerrain, size: 15.5f)) UndoTerrain();
        g.Tooltip(undoClear ? "Brings back the plan you cleared" : "Takes back your last stroke");
        var undos = _undoCount;
        if (g.Button("R.unbuild", x + 129, row, 175, 39, undos > 0 ? $"Undo Build ({undos})" : "Undo Build", key: "Ctrl+Z", enabled: idle && undos > 0, size: 15.5f)) TriggerUndoBuild();
        g.Tooltip("Puts the world back to before the last build");
        if (g.Button("R.clear", x + 310, row, 82, 39, "Clear", key: "C", enabled: idle && steps.Count > 0, size: 15.5f)) ClearTerrain();
        g.Tooltip("Empties the plan. What is built stays");
        var label = _building ? "Working..." : free || _terrainPreview?.AnyNeedsCraft != true || !_terrainPreview.AllAffordable ? "Build Terrain" : "Craft & Build Terrain";
        if (g.Button("R.build", x, _bottom - 75, RightW, 52, label, GameLook.Look.Main, Icon.Hammer, "Space", UiPadButton.Menu, CanBuildTerrain)) TriggerBuildTerrain();

        g.Heading("Terrain plan", x, 163, RightW, steps.Count == 0 ? "" : steps.Count == 1 ? "1 step" : $"{steps.Count} steps");
        if (plan is null || (steps.Count == 0 && plan.IsEmpty))
        {
            g.Text("Nothing planned yet", x, 191, 19, GameLook.Ink);
            var h = g.Wrapped("Brush over the map. What it takes shows here before anything is built.", x, 208, RightW, 17, GameLook.Sub);
            DrawLastBuild(x, 208 + h + 30);
            return;
        }

        var y = 180f;
        const float stepH = 31;
        const int shown = 5;
        if (steps.Count > 0)
        {
            var listH = Math.Min(steps.Count, shown) * stepH;
            var top = g.BeginScroll("R.steps", x, y, RightW, listH);
            var wide = RightW - (steps.Count > shown ? 14 : 0);
            var at = top;
            for (var i = steps.Count - 1; i >= 0; i--, at += stepH)
            {
                if (!g.InView(at, stepH)) continue;
                var step = steps[i];
                var icon = step.Name == "Lower" ? Icon.Lower : BrushIcons[(int)step.Tool];
                g.Icon(icon, x + 15, at + stepH / 2, 20, TerrainColor);
                g.Text(step.Name, x + 36, at + stepH / 2 - 1, 17, GameLook.Ink);
                g.Text(step.Note, x + wide - 6, at + stepH / 2 - 1, 17, GameLook.Sub, align: 1);
                g.Line(x, at + stepH - 1, wide, GameLook.RowLine);
            }
            g.EndScroll(at);
            y += listH;
        }

        y += 27;
        g.Heading("Earth", x, y, RightW);
        y += 28;
        void Fact(float fx, string name, float cubicMetres, Color color)
        {
            g.Box(fx, y - 7, 14, 14, color, GameLook.Edge);
            g.Text(name, fx + 22, y, 17, GameLook.Sub);
            g.Text($"{cubicMetres:N1} m\u00b3", fx + 185, y, 17, GameLook.Ink, bold: true, align: 1);
        }
        Fact(x, "Dug", plan.DugCubicMetres, TopoRenderer.Dug);
        Fact(x + 207, "Filled", plan.FilledCubicMetres, TopoRenderer.Filled);
        y += 17;
        if (plan.DugCubicMetres + plan.FilledCubicMetres is > 0 and var moved)
        {
            var part = RightW * plan.DugCubicMetres / moved;
            g.Rect(x, y, part, 6, TopoRenderer.Dug);
            g.Rect(x + part, y, RightW - part, 6, TopoRenderer.Filled);
        }
        y += 32;

        var end = row - 14;
        if (_terrainPreview is not { Ok: true } preview)
        {
            if (_terrainPreview is { } refused && !_terrainAsking) y += g.Wrapped(refused.Message, x, y - 10, RightW, 17, GameLook.Bad);
            else if (!plan.IsEmpty && !plan.InStroke) g.Text("Working out what it takes...", x, y, 17, GameLook.Sub);
            y += 36;
        }
        else
        {
            var lastH = LastBuildHeight();
            const string stays = "Where something is built, the ground stays as it is.";
            var staysH = preview.BuildingConflicts > 0 ? g.WrappedHeight(stays, RightW - 29, 17) + 14 : 0;
            if (preview.Materials.Count > 0) y = DrawMaterials(s, preview, x, y, end - lastH - staysH - 8, free);
            else g.Text("Digging takes no materials.", x, y - 4, 17, GameLook.Sub);
            y += 30;
            if (staysH > 0)
            {
                g.Icon(Icon.Info, x + 10, y - 5, 19, GameLook.Info);
                y += g.Wrapped(stays, x + 29, y - 16, RightW - 29, 17, GameLook.Sub) + 14;
            }
        }
        if (y + LastBuildHeight() - 24 <= end + 12) DrawLastBuild(x, y);
    }

    // ---- words and hints ----

    private string TerrainDoing(PlannerClientConfig s)
    {
        if (_pickingHeight) return "Click the map to take the height there";
        var hold = _g.Pad ? "Hold A and move" : "Hold and move";
        return Brush switch
        {
            TerrainTool.Raise => $"{hold} to {(s.TerrainLowers ? "lower" : "raise")} the ground by {s.TerrainStrokeMetres:0.##} m",
            TerrainTool.Level => LevelHeight is { } height ? $"{hold} to bring the ground to {HeightText(height)}" : $"{hold} to bring the ground to the height where you begin",
            TerrainTool.Smooth => $"{hold} to smooth the ground",
            _ => $"{hold} to take back what is planned there",
        };
    }

    private Hint SizeHint(int rank) => new(null, ["H"], null, NextSize switch { MapSize.Large => "Large map", MapSize.Fullscreen => "Fullscreen map", _ => "Default view" }, rank);

    private List<Hint> TerrainKeyHints(PlannerClientConfig s, bool in3D)
    {
        static Hint Key(string key, string label, int rank) => new(null, [key], null, label, rank);
        Hint Mouse(UiImage? icon, string label, int rank) => new(icon, icon is null ? ["Mouse"] : [], null, label, rank);
        if (_pickingHeight) return [Mouse(_icons.MouseLeft, "Take this height", 0), Mouse(_icons.MouseRight, "Stop, drag to pan", 1), Key("Esc", "Stop", 0)];
        if (InStroke) return [Key("Esc", "Give this stroke up", 0)];
        var list = new List<Hint>
        {
            Mouse(_icons.MouseLeft, Brush == TerrainTool.Raise && s.TerrainLowers ? "Lower" : BrushNames[(int)Brush], 0),
            Mouse(_icons.MouseRight, Brush == TerrainTool.Level ? "Take a height, drag to pan" : "Drag to pan", 2),
        };
        if (Brush == TerrainTool.Raise) list.Insert(1, Key("Shift", s.TerrainLowers ? "Raise" : "Lower", 1));
        list.Add(new Hint(null, ["Ctrl", "Wheel"], null, "Brush size", 1));
        list.Add(Mouse(_icons.MouseWheel, in3D ? "Zoom, hold to turn" : "Zoom", 4));
        list.Add(new Hint(null, ["W", "A", "S", "D"], null, "Pan", 8));
        if (CanUndoTerrain) list.Add(Key("Z", TerrainSteps > 0 ? "Undo step" : "Undo clear", 2));
        list.Add(Key("M", in3D ? "2D" : "3D", 5));
        list.Add(SizeHint(6));
        list.Add(Key("Space", "Build", 1));
        list.Add(CloseHint());
        return list;
    }

    private void TerrainPadHints(PlannerClientConfig s, List<Hint> list)
    {
        static Hint Pad(UiPadButton button, string label, int rank, UiPadButton? also = null) => new(null, [], button, label, rank, also);
        list.Add(Pad(UiPadButton.LeftStick, "Move", 6));
        list.Add(Pad(UiPadButton.TriggerLeft, "Zoom", 7, UiPadButton.TriggerRight));
        list.Add(Pad(UiPadButton.FaceBottom, _pickingHeight ? "Take this height" : Brush == TerrainTool.Raise && s.TerrainLowers ? "Lower" : BrushNames[(int)Brush], 0));
        list.Add(Pad(UiPadButton.DpadHorizontal, "Brush size", 1));
        if (Brush == TerrainTool.Raise) list.Add(Pad(UiPadButton.FaceTop, s.TerrainLowers ? "Raise instead" : "Lower instead", 2));
        if (Brush == TerrainTool.Level) list.Add(Pad(UiPadButton.FaceTop, "Take the height", 2));
        if (Brush is TerrainTool.Raise or TerrainTool.Level) list.Add(Pad(UiPadButton.DpadVertical, Brush == TerrainTool.Raise ? "Each stroke" : "Height", 3));
        if (CanUndoTerrain) list.Add(Pad(UiPadButton.FaceLeft, TerrainSteps > 0 ? "Undo step" : "Undo clear", 3));
        else if (_undoCount > 0) list.Add(Pad(UiPadButton.FaceLeft, "Undo build", 3));
        list.Add(Pad(UiPadButton.FaceRight, _pickingHeight ? "Stop" : "Close", 0));
    }

    // ---- keys ----

    /// <summary>Esc and B while the tool is in the middle of something.</summary>
    private bool StopTerrain()
    {
        if (InStroke)
        {
            CancelStroke();
            return true;
        }
        if (!_pickingHeight) return false;
        _pickingHeight = false;
        return true;
    }

    /// <summary>On the map: Y turns the brush or takes a height, and the D-pad changes its size and how far it goes.</summary>
    private void BrushWithPad(PlannerClientConfig s, bool padY)
    {
        if (padY && Brush == TerrainTool.Raise) Flip(s.TerrainLowers, v => s.TerrainLowers = v);
        else if (padY && Brush == TerrainTool.Level) TakeHeight();
        if (_dpad.X != 0) StepBrushSize(s, _dpad.X);
        if (_dpad.Y != 0 && Brush == TerrainTool.Raise) StepStroke(s, _dpad.Y);
        if (_dpad.Y != 0 && Brush == TerrainTool.Level) StepLevelHeight(_dpad.Y);
        _dpad = default;
    }
}
