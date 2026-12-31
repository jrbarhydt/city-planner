using System.Numerics;
using Kiln;

namespace CityPlanner;

/// <summary>What the Terrain tool shows: its options at the side or in a bar on the map, the brush under the pointer, and the plan
/// on the right.</summary>
internal sealed partial class PlannerMode
{
    private static readonly Color TerrainColor = new(222, 196, 142);
    private static readonly string[] BrushNames = ["Raise", "Level", "Smooth", "Restore", "Slope", "Area"];
    private static readonly ArtPiece[] BrushIcons = [Icon.Raise, Icon.Level, Icon.Smooth, Icon.Restore, Icon.Ramp, Icon.Area];
    private static readonly TerrainTool[] BrushOrder = [TerrainTool.Raise, TerrainTool.Level, TerrainTool.Smooth, TerrainTool.Slope, TerrainTool.Area, TerrainTool.Restore];
    private static readonly string[] BrushTips = ["Raise or lower the ground", "Bring the ground to one height", "Even out bumps and steps", "Take back what is planned where you brush", "An even slope between two points", "Bring a whole area to one height"];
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
        public bool Balances { get; init; }
        /// <summary>Takes a value that was typed, in metres.</summary>
        public Action<double>? Type { get; init; }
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
                    { Value = $"{s.TerrainStrokeMetres:0.##} m", Less = s.TerrainStrokeMetres > StrokeSteps[0], More = s.TerrainStrokeMetres < StrokeSteps[^1], Tip = "How far one stroke goes",
                        Type = v => ChangeBrush(() => s.TerrainStrokeMetres = Math.Clamp((float)v, StrokeSteps[0], StrokeSteps[^1])) });
                break;
            case TerrainTool.Level:
                Height();
                Change();
                break;
            case TerrainTool.Slope:
                list.Add(new("T.width", Icon.Width, "Width", i => SetSlopeWidth(s, NextOf(BrushSizes, s.TerrainSlopeMetres, i)))
                    { Value = $"{s.TerrainSlopeMetres:0.##} m", Less = s.TerrainSlopeMetres > BrushSizes[0], More = s.TerrainSlopeMetres < BrushSizes[^1], Tip = "How wide the slope is", Type = v => SetSlopeWidth(s, (float)v) });
                Bank();
                break;
            case TerrainTool.Area:
                list.Add(new("T.corners", Icon.Area, "Shape", i => Set(() =>
                    {
                        if (IsPlacing) CancelStroke();
                        s.TerrainPolygon = i == 1;
                    }))
                    { Choices = ["Rectangle", "Polygon"], Each = ["From corner to corner", "As many corners as you click"], Chosen = s.TerrainPolygon ? 1 : 0 });
                Height();
                if (!s.TerrainBalanced) Change();
                Bank();
                break;
            case TerrainTool.Smooth:
                list.Add(new("T.strength", Icon.Strength, "Strength", i => Set(() => s.TerrainSmoothing = i))
                    { Choices = Smoothings, Each = ["A little", "More", "The most"], Chosen = Math.Clamp(s.TerrainSmoothing, 0, 2) });
                break;
        }
        return list;

        void Height()
        {
            var height = LevelHeight;
            var balanced = Balances(s);
            list.Add(new("T.height", Icon.Height, "Height", StepLevelHeight)
            {
                Value = balanced ? "Balanced" : height is { } h ? HeightText(h) : "-", Less = balanced || height > _terrain?.Lowest, More = balanced || height < _terrain?.Highest,
                Picks = true, Balances = Brush == TerrainTool.Area, Type = TypeLevelHeight,
                Tip = balanced ? "As much is dug as filled" : height is null ? "Not set yet: it is the height where you begin" : _levelTo is null ? "The build level, until you set another" : "What the ground comes to",
            });
        }
        void Change() =>
            list.Add(new("T.change", Icon.Ground, "Change", i => Set(() => s.TerrainLevelChange = i))
                { Choices = ["Both", "Only dig", "Only fill"], Each = ["Digs and fills", "Only takes ground away", "Only adds ground"], Chosen = Math.Clamp(s.TerrainLevelChange, 0, 2) });
        void Bank() =>
            list.Add(new("T.bank", Icon.Bank, "Bank", i => SetBank(s, NextOf(BankSizes, s.TerrainBankMetres, i)))
                { Value = s.TerrainBankMetres == 0 ? "None" : $"{s.TerrainBankMetres:0.##} m", Less = s.TerrainBankMetres > 0, More = s.TerrainBankMetres < BankSizes[^1], Tip = "How far the ground around it slopes to meet it", Type = v => SetBank(s, (float)v) });
    }

    private List<TerrainOption> BrushShape(PlannerClientConfig s) => PlacesPoints ? [] :
    [
        new("T.size", Icon.Size, "Size", i => StepBrushSize(s, i))
            { Value = $"{s.TerrainSizeMetres:0.#} m", Less = s.TerrainSizeMetres > BrushSizes[0], More = s.TerrainSizeMetres < BrushSizes[^1], Tip = _g.Pad ? "Left and right on the D-pad change it on the map" : "Ctrl and the mouse wheel change it on the map",
                Type = v => ChangeBrush(() => s.TerrainSizeMetres = Math.Clamp((float)v, BrushSizes[0], BrushSizes[^1])) },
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
        const float each = (LeftW - 12) / 3;
        var y = 204f;
        g.Heading("Shape the ground", LeftX, y, LeftW);
        y += 17;
        for (var at = 0; at < BrushOrder.Length; at++)
        {
            var i = (int)BrushOrder[at];
            var x = LeftX + at % 3 * (each + 6);
            if (at == 3) y += 72 + 6;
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
        if (BrushShape(s) is { Count: > 0 } brush)
        {
            g.Heading("Brush", LeftX, y, LeftW);
            y += 13;
            foreach (var option in brush) DrawTerrainRow(s, option, ref y);
            y += 24;
        }
        if (s.ShowGroundCut && last - y > 13 + 80 + 16)
        {
            g.Heading("Cross-section", LeftX, y, LeftW);
            y += 15;
            DrawGroundCut(s, LeftX, y, LeftW, Math.Min(150, last - y - 16));
        }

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
        const float right = LeftX + LeftW - 8;
        var wide = o.Balances ? 156 : 146;
        _g.Row(o.Id, LeftX, y, LeftW, o.Icon, o.Label);
        if (o.Balances) DrawBalanceButton(s, right - wide - 42 - 42, y + 5, 36);
        if (o.Picks) DrawPickButton(s, right - wide - 42, y + 5, 36);
        var (at, less, more) = (y, o.Less, o.More);
        y += GameLook.RowHeight;
        DrawTypedStepper(o, right - wide, at + 5, wide, 36);
        _g.RowTip(o.Id, LeftX, at, LeftW, o.Label, o.Tip, !more ? "This is the most" : !less ? "This is the least" : _g.Pad ? "" : "Click the value to type it");
    }

    private void DrawBalanceButton(PlannerClientConfig s, float x, float y, float h)
    {
        if (_g.Toggle("T.balance", x, y, 36, h, Icon.Balance, "", s.TerrainBalanced)) SetBalanced(s, !s.TerrainBalanced);
        _g.Tooltip("Balanced: as much is dug as filled");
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
        const float high = 54, pad = 8;
        var each = mapW < 1000 ? 98 : 112;
        var middle = mapX + RulerLeft + (mapW - RulerLeft) / 2;

        var toolsW = pad * 2 + (each + 6) * BrushOrder.Length + 40;
        float x = middle - toolsW / 2, y = _bottom - 46 - 12 - high;
        CoverMap(x, y, toolsW, high);
        g.Box(x, y, toolsW, high, GameLook.Tip.WithAlpha(244), lit ? GameLook.Gold : GameLook.TipEdge);
        x += pad;
        foreach (var tool in BrushOrder)
        {
            var i = (int)tool;
            if (g.Toggle($"T.tool.{i}", x, y + pad, each, high - pad * 2, BrushIcons[i], BrushNames[i], (int)Brush == i)) TakeBrush(s, (TerrainTool)i);
            g.Tooltip(BrushTips[i]);
            x += each + 6;
        }
        if (g.IconButton("T.layout", x, y + pad, 40, high - pad * 2, Icon.Shrink)) SwitchOptions(s, MapSize.Default);
        g.Tooltip("Default View");

        List<TerrainOption> options = [.. BrushOptions(s), .. BrushShape(s)];
        float WidthOf(TerrainOption o) => g.Measure(o.Label, 16.5f) + 8 + (o.Choices.Length > 0 ? g.SegmentWidth(o.Choices) : (o.Balances ? 150 : 140) + (o.Picks ? 42 : 0) + (o.Balances ? 42 : 0));
        if (options.Count == 0) return;
        var own = pad * 2 + 12 + options.Sum(WidthOf);
        // Closer together where the map is narrow.
        var gap = options.Count < 2 ? 0 : Math.Clamp((mapW - RulerLeft - 16 - own) / (options.Count - 1), 8, 22);
        var wide = own + gap * (options.Count - 1);
        x = middle - wide / 2;
        y -= high + 6;
        CoverMap(x, y, wide, high);
        g.Box(x, y, wide, high, GameLook.Tip.WithAlpha(244), lit ? GameLook.Gold : GameLook.TipEdge);
        x += pad + 6;
        foreach (var o in options)
        {
            var end = x + WidthOf(o);
            x += g.Text(o.Label, x, y + high / 2 - 1, 16.5f, GameLook.Sub) + 8;
            if (o.Balances)
            {
                DrawBalanceButton(s, x, y + pad, high - pad * 2);
                x += 42;
            }
            if (o.Picks)
            {
                DrawPickButton(s, x, y + pad, high - pad * 2);
                x += 42;
            }
            if (o.Choices.Length > 0)
            {
                if (g.Segment(o.Id, x, y + pad, high - pad * 2, o.Choices, o.Chosen) is >= 0 and var picked) o.Do(picked);
            }
            else
            {
                DrawTypedStepper(o, x, y + pad, o.Balances ? 150 : 140, high - pad * 2, o.Tip);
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
        if (_building) return;
        if (_brushAt is not { } at)
        {
            if (IsPlacing) DrawPlacing(ui, s, _spots[^1]);
            return;
        }
        var ink = new Color(255, 246, 214, 235);
        var rim = new Color(12, 14, 20, 150);
        if (_pickingHeight)
        {
            if (ScreenOf(map, f, at) is { } spot) Cross(spot, 9);
            return;
        }
        if (PlacesPoints)
        {
            DrawPlacing(ui, s, at);
            if (ScreenOf(map, f, at) is { } on) Cross(on, 9);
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
        var placing = IsPlacing && !_pickingHeight && PlacingTag(config.Value) is { Text.Length: > 0 };
        if (placing) (text, note) = PlacingTag(config.Value);
        var tw = g.Measure(text, size);
        var wide = tw + 22 + (note.Length > 0 ? g.Measure(note, size) + 10 : 0);
        var bx = Math.Clamp(p.X / g.K + 16, x + 6, Math.Max(x + 6, x + w - wide - 6));
        var top = Math.Clamp(p.Y / g.K - high - 14, y + 6, y + h - high - 6);
        g.Box(bx, top, wide, high, GameLook.Tip.WithAlpha(240), GameLook.TipEdge);
        g.Text(text, bx + 11, top + high / 2, size, GameLook.Ink);
        g.Text(note, bx + 21 + tw, top + high / 2, size, placing ? GameLook.Sub : stays ? GameLook.Muted : by < 0 ? TopoRenderer.Dug : TopoRenderer.Filled);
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
        if (g.Button("R.undo", x, row, 123, 39, IsPlacing ? "Undo Point" : undoClear ? "Undo Clear" : "Undo Step", key: "Z", pad: UiPadButton.FaceLeft, enabled: idle && CanUndoTerrain, size: 15.5f)) UndoTerrain();
        g.Tooltip(IsPlacing ? "Takes back the point you placed last" : undoClear ? "Brings back the plan you cleared" : "Takes back your last step");
        var undos = _undoCount;
        if (g.Button("R.unbuild", x + 129, row, 175, 39, undos > 0 ? $"Undo Build ({undos})" : "Undo Build", key: "Ctrl+Z", enabled: idle && undos > 0, size: 15.5f)) TriggerUndoBuild();
        g.Tooltip("Puts the world back to before the last build");
        if (g.Button("R.clear", x + 310, row, 82, 39, "Clear", key: "C", enabled: idle && (IsPlacing || steps.Count > 0), size: 15.5f)) ClearTerrain();
        g.Tooltip("Empties the plan. What is built stays");
        var label = _building ? "Working..." : free || _terrainPreview?.AnyNeedsCraft != true || !_terrainPreview.AllAffordable ? "Build Terrain" : "Craft & Build Terrain";
        if (g.Button("R.build", x, _bottom - 75, RightW, 52, label, GameLook.Look.Main, Icon.Hammer, "Space", UiPadButton.Menu, CanBuildTerrain)) TriggerBuildTerrain();

        g.Heading("Terrain plan", x, 163, RightW, steps.Count == 0 ? "" : steps.Count == 1 ? "1 step" : $"{steps.Count} steps");
        if (plan is null || (steps.Count == 0 && plan.IsEmpty))
        {
            g.Text("Nothing planned yet", x, 191, 19, GameLook.Ink);
            var h = g.Wrapped(PlacesPoints ? Tell("Click the map. What it takes shows here before anything is built.") : "Brush over the map. What it takes shows here before anything is built.", x, 208, RightW, 17, GameLook.Sub);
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
        if (Brush == TerrainTool.Slope) return Tell(IsPlacing ? "Click where the slope ends" : "Click where the slope begins");
        if (Brush == TerrainTool.Area && s.TerrainPolygon)
            return !IsPlacing ? Tell("Click each corner of the area") : _spots.Count < 3 ? Tell("Click the next corner") : Tell("Click the first corner again, or right-click, to close it");
        if (Brush == TerrainTool.Area) return Tell(IsPlacing ? "Click the opposite corner" : "Click one corner of the area");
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
        if (PlacesPoints) return PlacingKeyHints(s, in3D);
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

    private List<Hint> PlacingKeyHints(PlannerClientConfig s, bool in3D)
    {
        static Hint Key(string key, string label, int rank) => new(null, [key], null, label, rank);
        Hint Mouse(UiImage? icon, string label, int rank) => new(icon, icon is null ? ["Mouse"] : [], null, label, rank);
        var slope = Brush == TerrainTool.Slope;
        var closes = DrawsPolygon(s) && _spots.Count >= 3;
        var list = new List<Hint>
        {
            Mouse(_icons.MouseLeft, slope ? IsPlacing ? "End" : "Start" : "Corner", 0),
            Mouse(_icons.MouseRight, closes ? "Finish, drag to pan" : IsPlacing ? "Give it up, drag to pan" : slope || s.TerrainBalanced ? "Drag to pan" : "Take a height, drag to pan", 2),
        };
        if (IsPlacing) list.Add(Key("Shift", slope || s.TerrainPolygon ? "Straight" : "Square", 1));
        list.Add(new Hint(null, ["Ctrl", "Wheel"], null, slope ? "Width" : "Bank", 3));
        list.Add(Mouse(_icons.MouseWheel, in3D ? "Zoom, hold to turn" : "Zoom", 4));
        if (CanUndoTerrain) list.Add(Key("Z", IsPlacing ? "Undo point" : TerrainSteps > 0 ? "Undo step" : "Undo clear", 2));
        if (IsPlacing)
        {
            list.Add(Key("Esc", "Give it up", 0));
            return list;
        }
        list.Add(new Hint(null, ["W", "A", "S", "D"], null, "Pan", 8));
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
        if (PlacesPoints && !_pickingHeight)
        {
            var slope = Brush == TerrainTool.Slope;
            list.Add(Pad(UiPadButton.FaceBottom, slope ? IsPlacing ? "End" : "Start" : "Corner", 0));
            list.Add(Pad(UiPadButton.DpadHorizontal, slope ? "Width" : "Bank", 1));
            list.Add(Pad(UiPadButton.DpadVertical, slope ? "Bank" : "Height", 2));
            if (!slope) list.Add(Pad(UiPadButton.FaceTop, "Take the height", 3));
            if (CanUndoTerrain) list.Add(Pad(UiPadButton.FaceLeft, IsPlacing ? "Undo point" : TerrainSteps > 0 ? "Undo step" : "Undo clear", 3));
            list.Add(Pad(UiPadButton.FaceRight, !IsPlacing ? "Close" : DrawsPolygon(s) && _spots.Count >= 3 ? "Finish" : "Give it up", 0));
            return;
        }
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
    private bool StopTerrain(bool pad)
    {
        if (IsPlacing && !_pickingHeight)
        {
            // B closes a polygon, as it does for plots.
            if (pad && _terrain is { } plan) FinishOrGiveUp(config.Value, plan);
            else CancelStroke();
            return true;
        }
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
        if (PlacesPoints)
        {
            var slope = Brush == TerrainTool.Slope;
            if (padY && !slope) TakeHeight();
            if (_dpad.X != 0 && slope) SetSlopeWidth(s, NextOf(BrushSizes, s.TerrainSlopeMetres, _dpad.X));
            if ((slope ? _dpad.Y : _dpad.X) is not 0 and var bank) SetBank(s, NextOf(BankSizes, s.TerrainBankMetres, bank));
            if (_dpad.Y != 0 && !slope) StepLevelHeight(_dpad.Y);
            _dpad = default;
            return;
        }
        if (padY && Brush == TerrainTool.Raise) Flip(s.TerrainLowers, v => s.TerrainLowers = v);
        else if (padY && Brush == TerrainTool.Level) TakeHeight();
        if (_dpad.X != 0) StepBrushSize(s, _dpad.X);
        if (_dpad.Y != 0 && Brush == TerrainTool.Raise) StepStroke(s, _dpad.Y);
        if (_dpad.Y != 0 && Brush == TerrainTool.Level) StepLevelHeight(_dpad.Y);
        _dpad = default;
    }
}
