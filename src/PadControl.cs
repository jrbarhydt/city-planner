using System.Numerics;
using Kiln;

namespace CityPlanner;

/// <summary>The controller in the menu: LB and RB go from panel to panel, holding View opens a wheel with the tools, and in
/// the middle the sticks and the D-pad work the map or the cross-section.</summary>
internal sealed partial class PlannerMode
{
    /// <summary>Middle is the map or the cross-section itself. Bar is the buttons around it, and those at the very top. What
    /// comes after it lies over the page and keeps the controller to itself.</summary>
    private enum PadPanel : byte { Left, Middle, Materials, Right, Bar, ViewList, PartMenu, Letters }

    private static readonly PadPanel[] MapPanels = [PadPanel.Left, PadPanel.Bar, PadPanel.Middle, PadPanel.Right];
    private static readonly PadPanel[] DetailsPanels = [PadPanel.Left, PadPanel.Middle, PadPanel.Bar, PadPanel.Materials, PadPanel.Right];

    private PadPanel _padPanel = PadPanel.Middle;
    private readonly string[] _padSpots = ["", "", "", "", "", "", "", ""]; // the control last used in each panel

    private PadState _pad;                // in this frame; empty while the wheel has it
    private PadButtons _padPressed;       // went down in this frame
    private PadButtons _padBefore;
    private PadButtons _padStale;         // held since before the menu opened: they count once they were let go
    private (int X, int Y) _dpad;         // steps of the D-pad in this frame, up is +1
    private (int X, int Y) _step;         // the same, also from the left stick: for the panels
    private long _dpadNext;
    private (int X, int Y) _stepBefore;
    private Vector2? _padAt;              // where its cursor is on the map, in pixels
    private float _padReach;              // half a step of the grid there, in pixels
    private bool _padDragging;            // A holds something on the map
    private bool _stickTilted;
    private bool _savePressed;

    private (bool View, Picker Picker) _listsBefore;
    private string _listOpener = "";

    private void ReadPad(bool gamepad, bool opening)
    {
        _pad = default;
        if (gamepad && PadInput.Available)
            for (var i = 0; i < PadInput.Controllers && !_pad.Connected; i++) _pad = PadInput.Read(i);
        if (!_pad.Connected) _pad = default;

        // Another device took over, or a text field did, while View was down.
        if (!gamepad || UiWidgets.Input.TextActive) CloseWheel();
        if (opening)
        {
            _padStale = ~PadButtons.None;
            _padPanel = PadPanel.Middle;
            _padDragging = false;
            CloseWheel();
        }
        _padStale &= _pad.Buttons;
        var held = _pad.Buttons & ~_padStale;
        _pad = _pad with
        {
            Buttons = held,
            LeftTrigger = (_padStale & PadButtons.LT) != 0 ? 0 : _pad.LeftTrigger,
            RightTrigger = (_padStale & PadButtons.RT) != 0 ? 0 : _pad.RightTrigger,
        };
        _padPressed = held & ~_padBefore;
        _padBefore = held;

        // One step for a press, and more while it is held.
        int One(PadButtons b) => (held & b) != 0 ? 1 : 0;
        (int X, int Y) cross = (One(PadButtons.Right) - One(PadButtons.Left), One(PadButtons.Up) - One(PadButtons.Down));
        var way = cross;
        if (way == default)
        {
            // It takes less to stay tilted than to get there, so the stick doesn't stutter at the edge.
            var stick = _pad.LeftStick;
            var least = _stepBefore == default ? 0.55f : 0.4f;
            if (Math.Max(Math.Abs(stick.X), Math.Abs(stick.Y)) > least)
                way = Math.Abs(stick.X) > Math.Abs(stick.Y) ? (Math.Sign(stick.X), 0) : (0, Math.Sign(stick.Y));
        }
        else if (way.X != 0 && way.Y != 0)
        {
            way = (0, way.Y); // one direction at a time in the panels
        }
        var fresh = way != default && way != _stepBefore;
        _stepBefore = way;
        (_dpad, _step) = (default, default);
        var now = Environment.TickCount64;
        if (way == default || (!fresh && now < _dpadNext)) return;
        _dpadNext = now + (fresh ? 380 : 95);
        (_dpad, _step) = (cross, way);
    }

    // ---- panels ----

    /// <summary>Whether a panel gets the gold frame: the controller or the pointer is in it.</summary>
    private bool IsLit(PadPanel panel, float x, float y, float w, float h)
    {
        if (_g.Pad) return _padPanel == panel;
        return PointerIn(x, y, w, h) || _g.FocusGroup == (int)panel;
    }

    /// <summary>Something is open that keeps the focus to itself.</summary>
    private bool IsListOver => _typing is not null || IsMenuOver || _viewMenuOpen || _picker != Picker.None;

    /// <summary>Whether the button focus may go to a control now: a controller stays in its panel until LB or RB.</summary>
    private bool FocusMayBeOn(GameLook.Spot control)
    {
        var over = _typing is not null ? PadPanel.Letters : IsMenuOver ? PadPanel.PartMenu : _viewMenuOpen || _picker != Picker.None ? PadPanel.ViewList : (PadPanel?)null;
        if (over is null && !_menuPad) return control.Group <= (int)PadPanel.Bar;
        return control.Group == (int)(over ?? _padPanel);
    }

    private bool FocusShows(bool gamepad) => gamepad ? _padPanel != PadPanel.Middle || IsListOver : _arrowFocus;

    /// <summary>In a panel or a list: the D-pad or the left stick goes from control to control, A presses, the right stick
    /// scrolls.</summary>
    private void MoveWithPad(bool gamepad)
    {
        if (!gamepad || !FocusShows(true)) return;
        _g.SettleFocus(FocusMayBeOn);
        if (_step != default) _g.MoveFocus(_step.X, -_step.Y, FocusMayBeOn);
        if (!IsListOver && _g.At.Length > 0) _padSpots[(int)_padPanel] = _g.At;
        if ((_padPressed & PadButtons.A) != 0) _g.Press();
        if (Math.Abs(_pad.RightStick.Y) > 0.12f)
            _g.ScrollFocused(-_pad.RightStick.Y * 1300 * (float)Math.Clamp(_g.Ui.DeltaSeconds, 0.001, 0.1), FocusMayBeOn);
    }

    /// <summary>The same with the arrow keys, over the whole page. In 3D they turn the camera.</summary>
    private void MoveWithArrows(UiDraw ui, PlannerClientConfig s, bool space)
    {
        if (_menuPad) return;
        var enter = ui.KeyPressed(UiKey.Enter, claim: true);
        if (_tab == PlannerTab.Map && Is3DViewActive(s) && !IsListOver) return;
        int dx = 0, dy = 0;
        if (ui.KeyPressed(UiKey.Left, repeat: true, claim: true)) dx = -1;
        if (ui.KeyPressed(UiKey.Right, repeat: true, claim: true)) dx = 1;
        if (ui.KeyPressed(UiKey.Up, repeat: true, claim: true)) dy = -1;
        if (ui.KeyPressed(UiKey.Down, repeat: true, claim: true)) dy = 1;
        if (!_arrowFocus) return;
        var shown = _g.At.Length > 0;
        if (!shown && !IsListOver) _g.WantFocus($"L.tool.{(int)_tool}");
        _g.SettleFocus(FocusMayBeOn);
        if (shown && (dx != 0 || dy != 0)) _g.MoveFocus(dx, dx != 0 ? 0 : dy, FocusMayBeOn);
        if (enter || space) _g.Press();
    }

    private void StepPanel(PlannerClientConfig s, int step)
    {
        _picker = Picker.None;
        _viewMenuOpen = false;
        var order = _tab == PlannerTab.Map ? MapPanels : DetailsPanels;
        var at = Array.IndexOf(order, _padPanel) + step + order.Length;
        if (order[at % order.Length] == PadPanel.Materials && !ChosenHasMaterial(s)) at += step;
        var next = order[at % order.Length];
        if (next == PadPanel.Right || (next == PadPanel.Left && !TerrainBarShown)) _panelsHidden = false;
        UsePanel(s, next);
    }

    private bool ChosenHasMaterial(PlannerClientConfig s)
    {
        var d = DraftOf(s, EditTool(s));
        return PartsOf(d).Any(p => IsChosen(p) && MaterialOfPart(d, p) is not null);
    }

    private void UsePanel(PlannerClientConfig s, PadPanel panel)
    {
        _padPanel = panel;
        log.Info($"controller: {panel} panel");
        var onMap = _tab == PlannerTab.Map;
        var last = _padSpots[(int)panel];
        switch (panel)
        {
            case PadPanel.Left when onMap:
                _g.WantFocus(last, _terrainMode ? $"T.tool.{(int)Brush}" : _selectMode ? "L.select" : $"L.tool.{(int)_tool}");
                break;
            case PadPanel.Left:
                _g.WantFocus(last, _tab == PlannerTab.Interior ? "L.interior" : "L.style", $"L.tool.{(int)_tool}");
                break;
            case PadPanel.Materials when _tab == PlannerTab.Interior && _showsOtherPlots:
                _g.WantFocus(last, "I.other.0");
                break;
            case PadPanel.Materials:
                // The material that the part has now.
                var d = DraftOf(s, EditTool(s));
                var has = PartsOf(d).Where(IsChosen).Select(p => MaterialOfPart(d, p)).FirstOrDefault(m => m is not null);
                _g.WantFocus($"D.material.{has}", $"D.tab.{(_filter == MaterialFilter.All ? 0 : _filter == MaterialFilter.Favorites ? 4 : (int)_filter + 1)}");
                break;
            case PadPanel.Right when onMap:
                _g.WantFocus(last, _mapOptionsTab ? $"R.view.{Math.Clamp(s.MapInfoView, 0, 3)}" : "R.build");
                break;
            case PadPanel.Right:
                _g.WantFocus(_tab == PlannerTab.Interior ? $"I.piece.{_piece}" : last, $"D.part.{_part}");
                break;
            case PadPanel.Bar:
                _g.WantFocus(last, onMap ? s.View3D ? "B.view.1" : "B.view.0" : _tab == PlannerTab.Interior ? "I.add.0" : "D.add.0");
                break;
            default:
                _g.WantFocus();
                break;
        }
    }

    /// <summary>Puts the button focus into a list that has just opened, and back to where it was when it closes.</summary>
    private void FollowLists(PlannerClientConfig s)
    {
        var now = (_viewMenuOpen, _picker);
        if (now == _listsBefore) return;
        _listsBefore = now;
        if (!FocusShows(_menuPad)) return;
        if (_viewMenuOpen)
        {
            _listOpener = _g.At;
            _g.WantFocus($"V.{Math.Clamp(s.MapInfoView, 0, 3)}");
        }
        else if (_picker != Picker.None)
        {
            _listOpener = _g.At;
            var from = StyleBehind(s, PickerTool, ActiveName(s, PickerTool));
            _g.WantFocus($"S.{RowInHand(PickerRows(s, from), from, PicksStyle)}", "S.0");
        }
        else
        {
            _g.WantFocus(_listOpener);
        }
    }

    // ---- the wheel ----

    private readonly record struct WheelEntry(string Name, string Note, ArtPiece Icon, Color Color, bool InUse, Action? Do);

    private const int WheelHoldMs = 220;
    private long _viewSince; // when View went down; 0 while it is up
    private bool _wheelOpen;
    private bool _wheelOff;  // closed with B while View is still down
    private int _wheelAt = -1;

    private void CloseWheel()
    {
        _viewSince = 0;
        _wheelOpen = false;
        _wheelOff = false;
        _wheelAt = -1;
    }

    /// <summary>Clockwise from the top.</summary>
    private WheelEntry[] WheelEntries(PlannerClientConfig s)
    {
        var onMap = _tab == PlannerTab.Map;
        bool InUse(PlannerTool tool) => _tool == tool && !(onMap && (_selectMode || _terrainMode));
        WheelEntry Tool(PlannerTool tool) => new(ToolNames[(int)tool], InUse(tool) ? "In use now" : onMap ? $"Draw {ToolNames[(int)tool].ToLowerInvariant()}" : "Their styles and parts",
            ToolIcons[(int)tool], ToolColors[(int)tool], InUse(tool), () =>
            {
                SetActiveTool(tool);
                _padPanel = PadPanel.Middle;
            });
        return
        [
            Tool(PlannerTool.Roads), Tool(PlannerTool.Canals), Tool(PlannerTool.Bridges), Tool(PlannerTool.Plots),
            onMap ? new("Select", _selectMode ? "In use now" : "Select and change what is there", Icon.Pointer, GameLook.Ink, _selectMode, () =>
                {
                    SetSelectMode(s, true);
                    _padPanel = PadPanel.Middle;
                })
                : new("Map", "Back to the map", Icon.Map2d, GameLook.Trim, false, () => OpenTab(PlannerTab.Map)),
            !onMap && _tool == PlannerTool.Plots ? _tab == PlannerTab.Interior ? new("Details", "Its edge and materials", Icon.Details, GameLook.Trim, false, () => OpenTab(PlannerTab.PlotDetails))
                    : new("Interior", "What lies inside the plot", Icon.House, GameLook.Trim, false, () => OpenTab(PlannerTab.Interior))
                : s.View3D ? new("2D Map", "The drawn map", Icon.Map2d, GameLook.Trim, false, onMap ? () => Set3DView(s, false) : null)
                : new("3D View", "Your base from above", Icon.View3d, GameLook.Trim, false, onMap && BirdsEyeCamera.Available ? () => Set3DView(s, true) : null),
            new(MapSizeNames[(int)NextSize], NextSize switch { MapSize.Large => "Hides the left side", MapSize.Fullscreen => "Hides the sides", _ => "Brings the sides back" }, _panelsHidden ? Icon.Shrink : Icon.Fullscreen, GameLook.Trim, false, onMap ? () =>
            {
                SetMapSize(s, NextSize);
                _padPanel = PadPanel.Middle;
            } : null),
            new("Terrain", onMap && _terrainMode ? "In use now" : "Shape the ground", Icon.Terrain, TerrainColor, onMap && _terrainMode, () =>
            {
                if (!onMap) OpenTab(PlannerTab.Map);
                TakeTerrain(s);
                _padPanel = PadPanel.Middle;
            }),
        ];
    }

    /// <summary>A tap of View goes to the next page, and holding it opens the wheel. True while View has the controller.</summary>
    private bool HandleView(PlannerClientConfig s, bool back)
    {
        var now = Environment.TickCount64;
        if ((_padPressed & PadButtons.Back) != 0 && !_padDragging)
        {
            CloseWheel();
            _viewSince = Math.Max(1, now);
        }
        if (_viewSince == 0) return false;

        var stick = _pad.LeftStick.LengthSquared() >= _pad.RightStick.LengthSquared() ? _pad.LeftStick : _pad.RightStick;
        var tilted = stick.LengthSquared() > 0.25f;
        if (_pad.IsDown(PadButtons.Back))
        {
            _wheelOff |= back;
            _wheelOpen = !_wheelOff && (_wheelOpen || tilted || now - _viewSince > WheelHoldMs);
            if (_wheelOpen && tilted)
            {
                var at = ((int)MathF.Round(MathF.Atan2(stick.X, stick.Y) / (MathF.PI / 4)) + 8) % 8;
                if (WheelEntries(s)[at].Do is not null) _wheelAt = at;
            }
            return true;
        }

        var (open, off, chosen) = (_wheelOpen, _wheelOff, _wheelAt);
        CloseWheel();
        if (off) return true;
        if (!open)
        {
            if (NextTab != _tab) OpenTab(NextTab);
        }
        else if (chosen >= 0)
        {
            var entry = WheelEntries(s)[chosen];
            log.Info($"controller: chose {entry.Name} on the wheel");
            entry.Do?.Invoke();
        }
        return true;
    }

    private void DrawWheel(PlannerClientConfig s)
    {
        if (!_wheelOpen) return;
        var g = _g;
        var ui = g.Ui;
        // A part of its own, drawn last: the lists would lie over it.
        g.Place(0, 0);
        ui.BeginChild("W", ui.Width, ui.Height, UiChildFlags.None, UiWindowFlags.NoScrollbar | UiWindowFlags.NoScrollWithMouse);
        g.Rect(0, 0, _w, _h, new Color(8, 11, 18, 150));

        const float w = 800, h = 572, cardW = 184, cardH = 96;
        float cx = _w / 2, cy = (64 + _h - 46) / 2;
        g.Frame(cx - w / 2, cy - h / 2, w, h, lit: true);
        var entries = WheelEntries(s);
        for (var i = 0; i < entries.Length; i++)
        {
            var e = entries[i];
            var angle = i * MathF.PI / 4;
            float x = cx + MathF.Sin(angle) * 278 - cardW / 2, y = cy - MathF.Cos(angle) * 210 - cardH / 2;
            var on = i == _wheelAt;
            var faint = e.Do is null;
            if (on) g.FadeBox(x, y, cardW, cardH, GameLook.FocusFill, new Color(190, 186, 166));
            else g.Rect(x, y, cardW, cardH, faint ? GameLook.Field.WithAlpha(120) : GameLook.Field);
            g.Outline(x, y, cardW, cardH, on ? GameLook.Gold : faint ? GameLook.Edge.WithAlpha(110) : GameLook.Edge, on ? 3 : 1);
            if (e.InUse) g.Rect(x, y + cardH - 4, cardW, 4, e.Color);
            var ink = on ? GameLook.FocusInk : GameLook.Ink;
            g.Icon(e.Icon, x + cardW / 2, y + 36, 38, faint ? e.Color.WithAlpha(70) : on ? GameLook.FocusInk : e.Color);
            g.Text(e.Name, x + cardW / 2, y + 73, 19, faint ? ink.WithAlpha(80) : ink, bold: true, align: 0.5f, maxW: cardW - 12);
        }
        var (name, note) = _wheelAt >= 0 ? (entries[_wheelAt].Name, entries[_wheelAt].Note) : ("Point a stick", "Let go of the button to choose");
        g.Text(name, cx, cy - 15, 26, GameLook.Ink, bold: true, align: 0.5f, maxW: 330);
        g.Text(note, cx, cy + 17, 17, GameLook.Sub, align: 0.5f, maxW: 330);
        ui.EndChild();
    }

    // ---- words ----

    /// <summary>What to do, in the words for the device in use.</summary>
    private string Tell(string text) => !_g.Pad ? text : text
        .Replace("Right-click", "Press B").Replace("right-click", "press B")
        .Replace("Click the map to", "Press A to").Replace("Click to", "Press A to").Replace("Click again to", "Press A to")
        .Replace("Click where", "Press A where").Replace("click where", "press A where")
        .Replace("Click ", "Press A on ").Replace("click ", "press A on ")
        .Replace("Drag to", "Hold A to").Replace("Drag ", "Hold A to drag ");

    // ---- the map ----

    private bool PadOnMap => _g.Pad && _padPanel == PadPanel.Middle && _tab == PlannerTab.Map;

    /// <summary>The map cell under the controller's cursor: in 3D the one in the middle of the view.</summary>
    private (int X, int Z)? PadCell(DecodedMap map, in MapFrame f)
    {
        if (_active3DView is { } view)
            return _cam3D.PickGroundCell(view, new Vector2(f.X + f.W * 0.5f, f.Y + f.H * 0.5f), _viewOrigin3D, _viewSize3D, map) is { } hit ? (hit.WorldX, hit.WorldZ) : null;
        return (map.Snapshot.OriginCellX + (int)MathF.Floor(_padCursorX * map.Width), map.Snapshot.OriginCellZ + (int)MathF.Floor((1f - _padCursorY) * map.Depth));
    }

    /// <summary>Where the controller's cursor shows on the screen: on the grid.</summary>
    private Vector2? PadPointer(PlannerClientConfig s, DecodedMap map, in MapFrame f)
    {
        _padReach = 0;
        if (PadCell(map, f) is not var (x, z)) return null;
        var step = s.GridEnabled ? GridStepCells(s.GridSizeMetres) : 1;
        x = (int)MathF.Round(x / (float)step) * step;
        z = (int)MathF.Round(z / (float)step) * step;
        var p = WorldCellToUnclampedScreen(map, x, z, f.X, f.Y, f.W, f.H, f.U0, f.V0, f.U1, f.V1);
        if (p.X < -9e4f) return null;
        var beside = WorldCellToUnclampedScreen(map, x + step, z, f.X, f.Y, f.W, f.H, f.U0, f.V0, f.U1, f.V1);
        if (beside.X > -9e4f) _padReach = Vector2.Distance(p, beside) / 2;
        return p;
    }

    /// <summary>What A does on the map: as the left mouse button, also holding it to move something.</summary>
    private MapClickAction PadPress(PlannerClientConfig s, DecodedMap map, in MapFrame f, bool pressed)
    {
        if (_terrainMode && _padDragging) return MapClickAction.None; // see ShapeGround
        if (_padDragging && !_pad.IsDown(PadButtons.A))
        {
            _padDragging = false;
            return IsDraggingHandle ? MapClickAction.EndDrag : MapClickAction.None;
        }
        if (!pressed || IsDraggingHandle || PadPointer(s, map, f) is not { } at) return MapClickAction.None;
        var action = PressMap(at);
        if (action == MapClickAction.Shape) return action;
        _dragPressed = null;
        _padDragging = IsDraggingHandle;
        return action;
    }

    // ---- the cross-section ----

    /// <summary>The left stick goes to the part beside, the D-pad moves it, the right stick and the triggers move the picture.</summary>
    private void PadOnPicture(PlannerClientConfig s, Draft d, float w, float h)
    {
        if (!_g.Pad || _padPanel != PadPanel.Middle || !_pad.Connected) return;
        var dt = (float)Math.Clamp(_g.Ui.DeltaSeconds, 0.001, 0.1);
        _cutPan += new Vector2(-_pad.RightStick.X, _pad.RightStick.Y) * 620 * dt;
        if (_pad.RightTrigger - _pad.LeftTrigger is var pull and not 0)
        {
            var before = _cutZoom;
            _cutZoom = Math.Clamp(_cutZoom * MathF.Exp(pull * 1.4f * dt), 0.5f, 4f);
            _cutPan *= _cutZoom / before;
        }
        _cutPan = Vector2.Clamp(_cutPan, new(-w, -h), new(w, h));

        var tilt = _pad.LeftStick.LengthSquared();
        if (tilt < 0.12f) _stickTilted = false;
        else if (tilt > 0.36f && !_stickTilted)
        {
            _stickTilted = true;
            ChoosePartBeside(_pad.LeftStick);
        }
        if (_dpad != default) StepParts(s, d, _dpad.X, _dpad.Y);
    }

    private void ChoosePartBeside(Vector2 stick)
    {
        var (wayX, wayY) = Math.Abs(stick.X) > Math.Abs(stick.Y) ? (Math.Sign(stick.X), 0) : (0, Math.Sign(stick.Y));
        CutBox? from = null;
        foreach (var b in _editBoxes)
            if (IsPicked(b) && b.Part == _part && (from is null || b.Mirrored == _partMirrored)) from = b;
        if (from is not { } at) return;

        CutBox? best = null;
        var least = float.MaxValue;
        foreach (var b in _editBoxes)
        {
            if (!IsPicked(b) || (b.Part == at.Part && b.Mirrored == at.Mirrored)) continue;
            float dx = (b.X0 + b.X1 - at.X0 - at.X1) / 2, dy = (b.Y0 + b.Y1 - at.Y0 - at.Y1) / 2;
            var along = dx * wayX + dy * wayY;
            if (along < 0.1f) continue;
            // How far it lies off to the side: the gap counts most, then its middle.
            var gap = wayX != 0 ? Math.Max(b.Y0 - at.Y1, at.Y0 - b.Y1) : Math.Max(b.X0 - at.X1, at.X0 - b.X1);
            var far = along + Math.Max(0, gap) * 2 + Math.Abs(wayX != 0 ? dy : dx) * 0.2f;
            if (far >= least) continue;
            least = far;
            best = b;
        }
        if (best is { } next) ChoosePart(next.Part, add: false, next.Mirrored);

        static bool IsPicked(CutBox b) => b.Part != PartNone && b.Look is not (CutLook.Lining or CutLook.Support or CutLook.Post);
    }

    /// <summary>Moves what is selected by half metres.</summary>
    private void StepParts(PlannerClientConfig s, Draft d, int dx, int dy)
    {
        List<(int Part, CrossSectionBox From)> boxes = [];
        for (var i = 0; i < d.Parts.Count; i++)
            if (IsChosen(i)) boxes.Add((i, d.Parts[i]));
        if (boxes.Count > 0)
        {
            // Left and right are those of the side that is selected.
            var right = _part < 0 || d.Parts[_part].MinX + d.Parts[_part].MaxX >= 0 != _partMirrored;
            if (MoveParts(d, boxes, dx, dy, right)) ApplyDraft(s, d);
            return;
        }
        if (d.Plot is not { } plot) return;
        var was = (plot.StepsInside, plot.ElevationOffsetCells, plot.FoundationCells, plot.ShoreCells);
        if (_part == PartSteps && dx != 0 && plot.StepsGoInside != dx < 0) plot.StepsInside = dx < 0;
        else if (IsWalkPart(_part) && plot.Walk is { } walk)
        {
            if (ResizeWalk(walk, walk.Clone(), _part, dx, dy)) ApplyDraft(s, d);
            return;
        }
        else if (_part == PartPad) plot.ElevationOffsetCells = plot.ClampOffset(plot.ElevationOffsetCells + dy);
        else if (_part == PartFoundation && plot.IsPond) plot.ShoreCells = Math.Clamp(plot.ShoreCells - dx, PlotProfile.MinShoreCells, PlotProfile.MaxShoreCells);
        else if (_part == PartFoundation && dy != 0) plot.FoundationCells = Math.Clamp(FoundationShown(plot) - dy, 1, PlotProfile.MaxFoundationCells);
        if ((plot.StepsInside, plot.ElevationOffsetCells, plot.FoundationCells, plot.ShoreCells) != was) ApplyDraft(s, d, name: null);
    }

    // ---- hints ----

    private List<Hint> PadHintsNow()
    {
        static Hint Pad(UiPadButton button, string label, int rank, UiPadButton? also = null) => new(null, [], button, label, rank, also);
        if (_typing is not null)
            return [Pad(UiPadButton.Dpad, "Choose a letter", 1), Pad(UiPadButton.FaceBottom, "Type", 0), Pad(UiPadButton.FaceRight, "Cancel", 0)];
        if (IsMenuOver)
            return [Pad(UiPadButton.Dpad, "Choose", 1), Pad(UiPadButton.FaceBottom, "Use", 0), Pad(UiPadButton.FaceRight, "Close", 0)];
        if (_wheelOpen) return [Pad(UiPadButton.LeftStick, "Point", 0, UiPadButton.RightStick), Pad(UiPadButton.FaceRight, "Cancel", 0)];

        var onMap = _tab == PlannerTab.Map;
        var middle = _padPanel == PadPanel.Middle;
        var list = new List<Hint>();
        if (onMap && middle)
        {
            if (InStroke) return [Pad(UiPadButton.LeftStick, "Move", 1), Pad(UiPadButton.FaceRight, "Give this stroke up", 0)];
            if (_padDragging) return [Pad(UiPadButton.LeftStick, "Move it", 0), Pad(UiPadButton.FaceBottom, "Let go to put it down", 0)];
            if (_pickingLevel) return [Pad(UiPadButton.LeftStick, "Move", 1), Pad(UiPadButton.FaceBottom, "Take this elevation", 0), Pad(UiPadButton.FaceRight, "Stop", 0)];
        }
        if (onMap && middle && _terrainMode)
        {
            TerrainPadHints(config.Value, list);
        }
        else if (onMap && middle)
        {
            var drawing = _activeChain is not null || _activePlotPoints.Count > 0;
            var over = _hoverKind != DragKind.None || _hoverPlanEdgeKind != SelectedPlanKind.None || _hoverNetworkEntryId != 0;
            list.Add(Pad(UiPadButton.LeftStick, "Move", 5));
            list.Add(Pad(UiPadButton.RightStick, Is3DViewActive(config.Value) ? "Turn" : "Pan", 7));
            list.Add(Pad(UiPadButton.TriggerLeft, "Zoom", 6, UiPadButton.TriggerRight));
            list.Add(Pad(UiPadButton.FaceBottom, IsChoosing ? _hoverKind != DragKind.None ? "Select, hold to move" : "Select" : _connectNode is not null ? "Join" : over ? "Edit, hold to move" : "Place", 0));
            list.Add(Pad(UiPadButton.FaceRight, drawing ? "Finish" : IsEditing ? "Done" : "Close", 0));
            list.Add(Pad(UiPadButton.FaceLeft, _hoverKind == DragKind.PlotGate ? "Remove gate" : TotalWaypointCount() > 0 && !UndoesPart ? "Undo point" : _undoCount > 0 ? "Undo build" : "Refresh", 3));
            list.Add(IsChoosing ? Pad(UiPadButton.FaceTop, "List what is there", 1) : Pad(UiPadButton.FaceTop, "Grid", 8));
            if (BirdsEyeCamera.Available) list.Add(Pad(UiPadButton.RightStickPress, config.Value.View3D ? "2D map" : "3D view", 2));
        }
        else if (middle && _tab == PlannerTab.Interior)
        {
            list.Add(Pad(UiPadButton.LeftStick, "Choose a piece", 0));
            list.Add(Pad(UiPadButton.Dpad, "Left and right change its size", 1));
            list.Add(Pad(UiPadButton.FaceBottom, "Its options", 0));
            list.Add(Pad(UiPadButton.FaceLeft, "Undo", 3));
            list.Add(Pad(UiPadButton.FaceRight, "Back to the map", 4));
        }
        else if (middle)
        {
            list.Add(Pad(UiPadButton.LeftStick, "Choose a part", 0));
            list.Add(Pad(UiPadButton.Dpad, "Move it", 0));
            list.Add(Pad(UiPadButton.FaceBottom, "Material and more", 0));
            list.Add(Pad(UiPadButton.RightStick, "Move the picture", 7));
            list.Add(Pad(UiPadButton.TriggerLeft, "Zoom", 6, UiPadButton.TriggerRight));
            list.Add(Pad(UiPadButton.FaceTop, "Fit", 8));
            list.Add(Pad(UiPadButton.FaceLeft, "Undo", 3));
            list.Add(Pad(UiPadButton.FaceRight, "Back to the map", 4));
        }
        else
        {
            list.Add(Pad(UiPadButton.Dpad, "Choose, left and right change", 5));
            list.Add(Pad(UiPadButton.RightStick, "Scroll", 8));
            list.Add(Pad(UiPadButton.FaceBottom, "Press", 0));
            if (PadMarksFavorite()) list.Add(Pad(UiPadButton.FaceTop, "Favorite", 3));
            if (IsOnPartRow) list.Add(Pad(UiPadButton.FaceTop, "Material and more", 3));
            if (!onMap) list.Add(Pad(UiPadButton.FaceLeft, "Undo", 6));
            list.Add(Pad(UiPadButton.FaceRight, IsListOver ? "Close the list" : "Back to the map", 0));
        }
        list.Add(Pad(UiPadButton.ShoulderLeft, "Other panels", 0, UiPadButton.ShoulderRight));
        list.Add(Pad(UiPadButton.View, NextTab switch { _ when OnlyMap => "Hold for tools", PlannerTab.Map => "Map, hold for tools", PlannerTab.Interior => "Interior, hold for tools", _ => "Details, hold for tools" }, 1));
        list.Add(Pad(UiPadButton.Menu, onMap ? "Build" : "Save", 0));
        return list;
    }

    private bool IsOnPartRow => _padPanel == PadPanel.Right && _tab != PlannerTab.Map && _g.At.StartsWith("D.part.", StringComparison.Ordinal);

    /// <summary>On a list of styles or materials Y marks a favorite.</summary>
    private bool PadMarksFavorite() => _picker != Picker.None || (_tab != PlannerTab.Map && _padPanel == PadPanel.Materials);
}
