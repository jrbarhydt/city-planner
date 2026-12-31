using System.Numerics;
using Kiln;

namespace CityPlanner;

/// <summary>The menu's main screen: header, the drawing panel on the left, the view bar over the map, the plan and map
/// options on the right, and the key hints. The map itself is in PlannerMenu.cs. Sizes are in <see cref="GameLook"/>'s units.</summary>
internal sealed partial class PlannerMode
{
    private readonly record struct Hint(UiImage? Mouse, string[] Keys, UiPadButton? Pad, string Label, int Rank, UiPadButton? Also = null);

    private const float PanelTop = 76;
    private const float LeftX = 36, LeftW = 356;
    private const float RightW = 392;

    private readonly GameLook _g = new();
    private float _w = 1920, _h = 1080; // the screen in units
    private float _bottom = 1022;       // where the panels end
    private bool _panelsHidden;
    private bool _mapOptionsTab;
    private bool _viewMenuOpen;
    private bool _pressed;              // the left button went down in this frame
    private bool _pressedBefore;
    private bool _rightBefore;
    private UiInputDevice _deviceBefore;

    // Buttons and boxes lying over the map, in pixels: the map leaves the pointer to them. The last frame's are used,
    // for the map takes its input before they are drawn.
    private List<Vector4> _overMap = [];
    private List<Vector4> _overMapBefore = [];

    private static readonly Color[] ToolColors = [new(245, 197, 88), new(92, 196, 242), new(237, 160, 102), new(143, 214, 160)];
    private static readonly ArtPiece[] ToolIcons = [Icon.Road, Icon.Canal, Icon.Bridge, Icon.Plot];
    private static readonly string[] ToolNames = ["Roads", "Canals", "Bridges", "Plots"];
    private static readonly string[] ViewNames = ["Topographic", "Slope", "Elevation", "Resources"];
    private static readonly ArtPiece[] ViewIcons = [Icon.Topo, Icon.Slope, Icon.Elevation, Icon.Resources];
    private static readonly ArtPiece[] ViewPictures = [ArtSheet.ViewTopo, ArtSheet.ViewSlope, ArtSheet.ViewElevation, ArtSheet.ViewResources];

    private void CoverMap(float x, float y, float w, float h) =>
        _overMap.Add(new Vector4(x * _g.K, y * _g.K, (x + w) * _g.K, (y + h) * _g.K));

    private bool IsOverMapControls(Vector2 p)
    {
        foreach (var r in _overMapBefore)
            if (p.X >= r.X && p.X <= r.Z && p.Y >= r.Y && p.Y <= r.W) return true;
        return false;
    }

    private bool PointerIn(float x, float y, float w, float h) =>
        PointerOf(_g.Ui) is { } p && p.X >= x * _g.K && p.X <= (x + w) * _g.K && p.Y >= y * _g.K && p.Y <= (y + h) * _g.K;

    private void DrawMenu(UiDraw ui)
    {
        PumpDebouncedPreview();
        PumpTerrain();
        UploadMapImage(ui);
        LookForOtherScreens(ui);

        // As the menu opens, also what opened it counts; from then on whatever is used in it.
        var device = UiWidgets.Input.Device;
        var gamepad = device != _deviceBefore ? device == UiInputDevice.Gamepad : _menuPad;
        _deviceBefore = device;
        if (gamepad != _menuPad)
        {
            _menuPad = gamepad;
            log.Info($"menu input: {(gamepad ? "controller" : "keyboard and mouse")}");
        }

        var s = config.Value;
        FollowAllowedMaterials(s);
        SyncEditing(s);
        FollowLists(s);
        _altDown = !gamepad && !_behind && !_terrainMode && _tab == PlannerTab.Map && ui.HeldMods.HasFlag(KeyMods.Alt);
        var padPlace = false;
        if (!_behind && !HandleMenuKeys(ui, s, gamepad, out padPlace)) return;

        float w = ui.Width, h = ui.Height;
        var k = Math.Min(h / 1080f, w / 1920f);
        var u = 1080f * k;
        _w = w / k;
        _h = h / k;
        _bottom = _h - 58;

        var left = IsHeld(ui, UiMouseButton.Left);
        _pressed = left && !_pressedBefore;
        var mouseClicks = left || _pressedBefore;
        _pressedBefore = left;
        var right = IsHeld(ui, UiMouseButton.Right);
        var rightPressed = right && !_rightBefore;
        _rightBefore = right;
        if (rightPressed) CloseMenuAt(ui, k);
        _g.Begin(ui, k, gamepad, FocusShows(gamepad), mouseClicks, rightPressed, log);
        // Kiln's own outline for the button focus: the menu has its own.
        using var noOutline = ui.PushColor(UiColorSlot.NavCursor, Clear);
        (_overMap, _overMapBefore) = (_overMapBefore, _overMap);
        _overMap.Clear();

        var view3D = Is3DViewActive(s);
        if (view3D && !_awaitingOpenScan && _map is { } map3D)
        {
            _cam3D.Activate(map3D);
            _cam3D.TickActive(map3D);
            HideGameHud(true);
        }
        else
        {
            _cam3D.Release();
            HideGameHud(false);
            _active3DView = null;
            _cursor3D = null;
        }

        var creative = _state?.Creative == true;
        var onMap = _tab == PlannerTab.Map;
        // With its options on the map, the Terrain tool leaves the left to the map.
        var mapX = _panelsHidden || TerrainBarShown ? 12f : 428f;
        var mapW = (_panelsHidden ? _w - 12 : _w - 464) - mapX;
        var mapY = PanelTop + 54;
        var mapH = _bottom - 46 - mapY;

        if (view3D)
        {
            // The live world shows through where the map is.
            _g.Rect(0, 0, _w, mapY, GameLook.Page);
            _g.Rect(0, mapY + mapH, _w, _h - mapY - mapH, GameLook.Page);
            _g.Rect(0, mapY, mapX, mapH, GameLook.Page);
            _g.Rect(mapX + mapW, mapY, _w - mapX - mapW, mapH, GameLook.Page);
        }
        else
        {
            ui.DrawRect(UiLayer.Window, 0, 0, w, h, GameLook.Page, 0, 0);
        }
        FillScreenEdge(ui, w, h, GameLook.Page);

        var covered = IsMenuOver || _typing is not null || _picker != Picker.None; // something lies over the whole page
        if (onMap)
        {
            _g.Inert = covered || _viewMenuOpen;
            _g.Group = (int)PadPanel.Bar; // the buttons lying over the map
            DrawMapArea(ui, s, mapX, mapY, mapW, mapH, u, gamepad, padPlace);
            SyncEditing(s);
            _g.Outline(mapX, PanelTop, mapW, _bottom - PanelTop, PadOnMap ? GameLook.Gold : GameLook.Edge, PadOnMap ? 2 : 1);
            var viewMenuX = DrawViewBar(s, mapX, mapW, view3D);
            if (!_panelsHidden)
            {
                if (!TerrainBarShown) DrawLeftPanel(s, creative);
                DrawRightPanel(s, creative);
            }
            if (TerrainBarShown) DrawTerrainBar(s, mapX, mapW);
            _g.Inert = covered;
            if (_viewMenuOpen) DrawViewMenu(s, viewMenuX, PanelTop + 48);
        }
        else
        {
            _g.Inert = covered;
            _viewMenuOpen = false;
            if (_tab == PlannerTab.Interior) DrawInteriorPage(s, creative);
            else DrawDetailsPage(s, creative);
        }

        DrawHeader(s, creative);
        DrawHints(s, gamepad);
        _g.Inert = false;
        _g.Inert = _typing is not null;
        if (_partMenu is not null && !onMap) DrawPartMenu(s, creative);
        if (onMap) DrawLayerMenu(s);
        _g.Inert = false;
        DrawPickerList(s);
        DrawMadeOfCard(s);
        DrawLetters();
        DrawWheel(s);
        _g.DrawHoverNote(_w, _h - 50);
        _g.EndFocus();
        CloseOtherScreen(ui);
    }

    private const ulong RetiredShownFrames = 16; // how long an old map picture lies under the new one

    /// <summary>Takes a newly drawn map picture. Old ones go a few frames later, when the screen no longer shows them.</summary>
    private void UploadMapImage(UiDraw ui)
    {
        while (_retiredImages.Count > 0 && _retiredImages.Peek().Since + RetiredShownFrames + 6 <= ui.FrameNumber)
            _retiredImages.Dequeue().Image.Dispose();
        if (IsDraggingHandle) return;
        if (Interlocked.Exchange(ref _pendingPng, null) is not { } png) return;
        if (Ui.LoadImage(png) is not { } next)
        {
            log.Warn("topo render: Ui.LoadImage returned null");
            _plainPixels = null;
            return;
        }
        if (_mapImage is { } old) _retiredImages.Enqueue((old, _mapImageOf, ui.FrameNumber));
        _mapImage = next;
        _mapImageOf = _map is { } map ? (map.Snapshot.OriginCellX, map.Snapshot.OriginCellZ, map.Width, map.Depth) : default;
    }

    /// <summary>False when the menu closed.</summary>
    private bool HandleMenuKeys(UiDraw ui, PlannerClientConfig s, bool gamepad, out bool padPlace)
    {
        var canClose = Environment.TickCount64 - Interlocked.Read(ref _openedAt) > 250;
        padPlace = false;
        ReadPad(gamepad, opening: !canClose);

        // Claim controller buttons used by the planner so ImGui navigation doesn't fight them.
        var padB = ui.KeyPressed(UiKey.GamepadB, claim: true);
        var padX = ui.KeyPressed(UiKey.GamepadX, claim: true);
        var padY = ui.KeyPressed(UiKey.GamepadY, claim: true);
        var padLB = ui.KeyPressed(UiKey.GamepadLB, claim: true);
        var padRB = ui.KeyPressed(UiKey.GamepadRB, claim: true);
        var padStart = ui.KeyPressed(UiKey.GamepadStart, claim: true);
        ui.KeyPressed(UiKey.GamepadBack, claim: true);
        // The left stick counts as the D-pad here.
        ui.KeyPressed(UiKey.GamepadDpadLeft, claim: true);
        ui.KeyPressed(UiKey.GamepadDpadRight, claim: true);
        ui.KeyPressed(UiKey.GamepadDpadUp, claim: true);
        ui.KeyPressed(UiKey.GamepadDpadDown, claim: true);

        var close = _closeRequested;
        _closeRequested = false;
        var buildKey = _buildKeyPressed;
        _buildKeyPressed = false;
        var back = _backKeyPressed | padB;
        _backKeyPressed = false;
        // From the key listener, as Space and Del are. Claimed here so that it doesn't move the button focus as well.
        ui.KeyPressed(UiKey.Escape, claim: true);
        var esc = _escPressed;
        _escPressed = false;
        var tab = ui.KeyPressed(UiKey.Tab, claim: true) && MenuKey == "Tab";
        var delete = _deleteKeyPressed;
        _deleteKeyPressed = false;
        // A click hides the button focus again, and in 3D the arrow keys turn the camera instead of moving it.
        if (ui.ButtonHeld(UiMouseButton.Left) || Is3DViewActive(s)) _arrowFocus = false;

        var typing = UiWidgets.Input.TextActive;
        if (typing) Interlocked.Exchange(ref _panKeys, 0);
        if (esc && _naming is { Typing: true })
        {
            _naming = null; // the part keeps its name
            return true;
        }
        if (esc && _picker != Picker.None && _rowNaming is { Typing: true })
        {
            _rowNaming = null; // and so does the style
            return true;
        }
        if (esc && _pieceNaming is { Typing: true })
        {
            _pieceNaming = null;
            return true;
        }
        if (esc && _valueTyping is { Typing: true })
        {
            _valueTyping = null; // and the value
            return true;
        }
        if (!canClose || typing) return true;
        if (close)
        {
            ui.CloseScreen();
            return false;
        }
        if (HandleLetters(padB || esc, padX, padY, padStart))
        {
            MoveWithPad(gamepad);
            _pad = default;
            _dpad = default;
            return true;
        }
        if (HandleView(s, padB))
        {
            // Nothing else hears the controller while View is held.
            _pad = default;
            _dpad = default;
            return true;
        }
        if (_padDragging && _terrainMode && padB)
        {
            CancelStroke();
            return true;
        }
        if (_padDragging) padB = padX = padY = padLB = padRB = padStart = back = false;

        if ((esc || padB) && CloseList()) return true;
        // C and V alone are the map's.
        var ctrl = ui.HeldMods.HasFlag(KeyMods.Ctrl);
        bool keyC = ui.KeyPressed(UiKey.C, claim: true), keyV = ui.KeyPressed(UiKey.V, claim: true);
        if (_partMenu is { } menu)
        {
            // Only the menu hears the controller while it is open.
            if (delete || (ctrl && (keyC || keyV)))
            {
                _partMenu = null;
                var d = DraftOf(s, EditTool(s));
                if (delete) DeletePart(s, d);
                else if (keyC) CopyParts(d);
                else PasteParts(s, d, menu.OnPart ? null : menu.CellX);
            }
            MoveWithPad(gamepad);
            MoveWithArrows(ui, s, buildKey);
            _pad = default;
            _dpad = default;
            return true;
        }
        if (_layerMenu is not null)
        {
            MoveWithPad(gamepad);
            MoveWithArrows(ui, s, buildKey);
            _pad = default;
            _dpad = default;
            return true;
        }
        if (_terrainMode && (esc || padB) && StopTerrain(pad: padB)) return true;
        if (_pickingLevel && (esc || padB))
        {
            _pickingLevel = false;
            return true;
        }
        if (padB && _padPanel != PadPanel.Middle && _tab == PlannerTab.Map)
        {
            UsePanel(s, PadPanel.Middle);
            return true;
        }
        if (esc || tab || (back && !GoBack(s)))
        {
            if (esc) log.Info("planner menu: closed with Esc");
            ui.CloseScreen();
            return false;
        }

        var onMap = _tab == PlannerTab.Map;
        if (padLB || padRB) StepPanel(s, padLB ? -1 : 1);
        if (gamepad && _padPanel == PadPanel.Middle && !padLB && !padRB && (_padPressed & PadButtons.A) != 0)
        {
            padPlace = onMap && !IsListOpen;
            if (_tab == PlannerTab.Interior) UsePanel(s, PadPanel.Right);
            else if (!onMap) OpenPartMenuAtPart();
        }
        if (gamepad && onMap && _padPanel == PadPanel.Middle && (_padPressed & PadButtons.RightStick) != 0) Set3DView(s, !s.View3D);
        MoveWithPad(gamepad);
        MoveWithArrows(ui, s, buildKey);
        _savePressed = padStart && !onMap;
        if (onMap && !IsListOpen && (padStart || (buildKey && !_arrowFocus && !IsDraggingHandle)))
        {
            if (_terrainMode) TriggerBuildTerrain();
            else TriggerBuildRoad();
        }
        var brushes = onMap && ShapesGround && gamepad && _padPanel == PadPanel.Middle;
        if (brushes) BrushWithPad(s, padY);
        _favoritePressed = ui.KeyPressed(UiKey.F, claim: true) | (padY && PadMarksFavorite());
        if (padY && !onMap && _tab != PlannerTab.Interior && _padPanel == PadPanel.Middle) FitCrossSection();
        if (padY && IsOnPartRow && int.TryParse(_g.At["D.part.".Length..], out var row) && HasPart(DraftOf(s, EditTool(s)), row))
        {
            if (!IsChosen(row)) ChoosePart(row, add: false);
            OpenPartMenuAtPart(_g.At);
        }
        if (padY && onMap && IsChoosing && _padPanel == PadPanel.Middle) _layersWanted = true;
        else if (padY && onMap && !brushes && !PadMarksFavorite()) Flip(s.GridEnabled, v => s.GridEnabled = v);
        if (ui.KeyPressed(UiKey.G, claim: true)) Flip(s.GridEnabled, v => s.GridEnabled = v);
        if (ui.KeyPressed(UiKey.L, claim: true) && onMap && !IsListOpen && !_building && !IsDraggingHandle) ToggleBuildLevel(s);
        if (ui.KeyPressed(UiKey.T, claim: true) && onMap && !IsDraggingHandle) SetSelectMode(s, !_selectMode);
        if (padX && !onMap)
        {
            UndoStyleChange(s);
        }
        else if (padX && gamepad && _padPanel == PadPanel.Middle && _hoverKind == DragKind.PlotGate && !_building && _hoverChainIdx < _plots.Count)
        {
            RemoveGate(_hoverChainIdx, _hoverIndex);
        }
        else if (padX && _terrainMode && CanUndoTerrain)
        {
            UndoTerrain();
        }
        else if (padX)
        {
            if (!_terrainMode && (CanUndoClear || (TotalWaypointCount() > 0 && !UndoesPart))) UndoLastPoint();
            else if (_undoCount > 0) TriggerUndoBuild();
            else if (!_scanning) RequestFreshMap();
        }
        if (IsListOpen) delete = false;
        if (delete && _tab == PlannerTab.Interior) DeletePiece(s);
        else if (delete && !onMap) DeletePart(s, DraftOf(s, EditTool(s)));
        else if (delete && !_building && IsEditing) DeleteSelectedPlanItem();
        if (ui.KeyPressed(UiKey.R, claim: true) && !_scanning) RequestFreshMap();
        bool keyZ = ui.KeyPressed(UiKey.Z, claim: true), backspace = ui.KeyPressed(UiKey.Backspace, claim: true);
        if (keyZ || backspace)
        {
            if (!onMap) UndoStyleChange(s);
            else if (_terrainMode && (CanUndoTerrain || !(keyZ && ctrl))) UndoTerrain();
            else if (_terrainMode) TriggerUndoBuild();
            else if (keyZ && ctrl && !HasPlanToUndo()) TriggerUndoBuild();
            else UndoLastPoint();
        }
        if (ctrl && !onMap && _tab != PlannerTab.Interior && _cutDragMode == CutDragMode.None)
        {
            if (keyC) CopyParts(DraftOf(s, EditTool(s)));
            else if (keyV) PasteParts(s, DraftOf(s, EditTool(s)), _emptySpotX);
        }
        if (!ctrl && keyC && onMap && _terrainMode) ClearTerrain();
        else if (!ctrl && keyC && onMap) ClearRoadPlan();
        if (!ctrl && keyV && onMap && !_selectMode && !_terrainMode) SetSecondShape(s, _tool == PlannerTool.Plots ? !s.PolygonPlots : !s.CurvedRoads);
        if (ui.KeyPressed(UiKey.O, claim: true) && onMap)
        {
            _mapOptionsTab = _panelsHidden || !_mapOptionsTab;
            _panelsHidden = false;
        }
        if (ui.KeyPressed(UiKey.H, claim: true) && onMap) SetMapSize(s, NextSize);
        if (ui.KeyPressed(UiKey.M, claim: true) && onMap) Set3DView(s, !s.View3D);
        if (ui.KeyPressed(UiKey.Q, claim: true) && Is3DViewActive(s)) _cam3D.ToggleTopDownTilt();
        if (ui.KeyPressed(UiKey.E, claim: true) && NextTab != _tab) OpenTab(NextTab);
        return true;
    }

    private static readonly GameHudPart[] HudOver3D =
        [GameHudPart.Vitals, GameHudPart.Hotbar, GameHudPart.Compass, GameHudPart.Quests, GameHudPart.Oxygen, GameHudPart.Boss, GameHudPart.Crosshair];
    private readonly List<IDisposable> _hiddenHud = [];
    private bool _hudHidden;

    /// <summary>The game's health bars, hotbar and compass would lie over the 3D view. Chat and notices stay.</summary>
    private void HideGameHud(bool hide)
    {
        if (hide == _hudHidden) return;
        _hudHidden = hide;
        foreach (var part in _hiddenHud) part.Dispose();
        _hiddenHud.Clear();
        if (!hide || !Ui.GameHud.PartsAvailable) return;
        try
        {
            foreach (var part in HudOver3D) _hiddenHud.Add(Ui.GameHud.Hide(part));
        }
        catch (KilnUnavailableException e)
        {
            log.Warn($"the game's HUD stays over the 3D view: {e.Message}");
        }
    }

    /// <summary>One step back. False when there is nothing left to go back from but the menu.</summary>
    private bool GoBack(PlannerClientConfig s)
    {
        if (CloseList()) return true;
        if (_tab != PlannerTab.Map)
        {
            OpenTab(PlannerTab.Map);
            return true;
        }
        if (_activeChain is not null) return FinishActiveChain(edit: true);
        if (_activePlotPoints.Count > 0 && FinishActivePlot(edit: true)) return true;
        if (!IsEditing) return false;
        EndEditing(s);
        return true;
    }

    /// <summary>Closes a list that is open over the page.</summary>
    private bool CloseList()
    {
        // The menu lies over a list that may be open too.
        if (_partMenu is { } menu)
        {
            _partMenu = null;
            if (menu.Opener.Length > 0) _g.WantFocus(menu.Opener);
            return true;
        }
        if (_layerMenu is not null)
        {
            CloseLayerMenu();
            return true;
        }
        var open = _viewMenuOpen || _picker != Picker.None;
        _viewMenuOpen = false;
        _picker = Picker.None;
        _rowNaming = null;
        return open;
    }

    /// <summary>The key that opens and closes the menu, as the player has set it. Empty when it has none.</summary>
    private string MenuKey => _openKey is { KeyboardKey: { IsNone: false } key } ? key.ToString() : "";

    private static PlannerTab DetailsTabOf(PlannerTool tool) => tool switch
    {
        PlannerTool.Canals => PlannerTab.CanalDetails,
        PlannerTool.Bridges => PlannerTab.BridgeDetails,
        PlannerTool.Plots => PlannerTab.PlotDetails,
        _ => PlannerTab.RoadDetails,
    };

    /// <summary>A list or a menu that is open over the page: keys and buttons for the page behind it wait.</summary>
    private bool IsListOpen => _picker != Picker.None || _viewMenuOpen || _layerMenu is not null;

    /// <summary>A menu of a part, or the list of what is at a spot.</summary>
    private bool IsMenuOver => _partMenu is not null || _layerMenu is not null;

    /// <summary>Where E and a tap of View go: from the map to the details, with a plot on to its interior, and back to the map.</summary>
    /// <summary>The ground has no parts, so the Terrain tool has only the map.</summary>
    private bool OnlyMap => _terrainMode && _tab == PlannerTab.Map;

    private PlannerTab NextTab => OnlyMap ? PlannerTab.Map : _tab == PlannerTab.Map ? DetailsTabOf(_tool) : _tab != PlannerTab.Interior && _tool == PlannerTool.Plots ? PlannerTab.Interior : PlannerTab.Map;

    private void OpenTab(PlannerTab tab)
    {
        _tab = tab;
        _pickingLevel = _pickingHeight = false;
        EndStroke();
        _pieceDrag = null;
        _piece = FloorPiece;
        _tryShape = TryShape.ThisPlot;
        _styleNow = null; // changes from before aren't taken back there
        _padPanel = PadPanel.Middle;
        Array.Fill(_padSpots, "");
        _g.WantFocus();
        _listsBefore = default;
        Interlocked.Exchange(ref _panKeys, 0);
        StopNodeDrag();
        CancelCutawayDrag();
        _picker = Picker.None;
        _viewMenuOpen = false;
        _partMenu = null;
        CloseLayerMenu();
    }

    private void Flip(bool on, Action<bool> set)
    {
        set(!on);
        SaveConfigLater();
    }

    private void Set3DView(PlannerClientConfig s, bool on)
    {
        if (!BirdsEyeCamera.Available || s.View3D == on) return;
        s.View3D = on;
        SaveConfigLater();
        StopNodeDrag();
    }

    /// <summary>Lets go of a point that is being moved. It stays where it is now, so the picture has to follow.</summary>
    private void StopNodeDrag()
    {
        var moved = IsDraggingHandle;
        CancelNodeDrag();
        if (moved) OnPlanEdited(immediatePreview: true);
    }

    /// <summary>Curved instead of straight, or a polygon instead of a rectangle.</summary>
    private void SetSecondShape(PlannerClientConfig s, bool on)
    {
        if (_tool == PlannerTool.Plots)
        {
            s.PolygonPlots = on;
            _activePlotPoints.Clear();
        }
        else
        {
            s.CurvedRoads = on;
            if (!on) _pendingBend = null;
        }
        SaveConfigLater();
    }

    private void StepGridSize(PlannerClientConfig s, int step)
    {
        var at = 0;
        for (var i = 0; i < GridSizes.Length; i++)
            if (MathF.Abs(GridSizes[i] - s.GridSizeMetres) < 0.05f) at = i;
        at += step;
        s.GridSizeMetres = GridSizes[Math.Clamp(at, 0, GridSizes.Length - 1)];
        SaveConfigLater();
    }

    // ---- header ----

    private void DrawHeader(PlannerClientConfig s, bool creative)
    {
        var g = _g;
        g.Group = (int)PadPanel.Bar;
        g.Rect(0, 0, _w, 64, GameLook.Bar);
        g.Line(0, 63, _w, GameLook.Edge);
        g.Piece(ArtSheet.Logo, 26, 10, 44, 44);
        g.Text("CITY PLANNER", 88, 31, 33, GameLook.Ink, bold: true);

        var onMap = _tab == PlannerTab.Map;
        var x = 428f;
        // The key is on the one that it opens next.
        string KeyOf(bool isNext) => isNext ? "E" : "";
        x += HeaderTab("H.map", x, "MAP", Icon.Map2d, onMap, KeyOf(!onMap && NextTab == PlannerTab.Map), out var openMap);
        if (openMap) OpenTab(PlannerTab.Map);
        if (!OnlyMap)
        {
            x += HeaderTab("H.details", x, $"{ToolNoun(_tool).ToUpperInvariant()} DETAILS", Icon.Details, !onMap && _tab != PlannerTab.Interior, KeyOf(NextTab == DetailsTabOf(_tool)), out var openDetails);
            if (openDetails) OpenTab(DetailsTabOf(_tool));
        }
        // Only plots have something inside.
        if (_tool == PlannerTool.Plots && !OnlyMap)
        {
            x += HeaderTab("H.interior", x, "PLOT INTERIOR", Icon.House, _tab == PlannerTab.Interior, KeyOf(NextTab == PlannerTab.Interior), out var openInterior);
            if (openInterior) OpenTab(PlannerTab.Interior);
        }

        var close = g.IconButton("H.close", _w - 66, 12, 40, 40, Icon.Close);
        g.Tooltip("Close", "Esc");
        if (close) g.Ui.CloseScreen();

        var right = _w - 84;
        var mode = creative ? "Creative" : "Survival";
        var mw = g.Measure(mode, 17) + 20;
        g.Box(right - mw, 17, mw, 30, GameLook.Panel, GameLook.Edge);
        g.Text(mode, right - mw / 2, 31, 17, creative ? GameLook.Ok : GameLook.Ink, align: 0.5f);
        right -= mw + 18;

        var room = right - x - 24;
        if (_map is not { } map || room < 120) return;
        var size = $"{map.Width * 0.5f:0.#} \u00d7 {map.Depth * 0.5f:0.#} m";
        var sw = g.Measure(size, 17);
        if (room > sw + 160)
        {
            g.Text(size, right, 32, 17, GameLook.Sub, align: 1);
            right -= sw + 9;
            room -= sw + 9;
        }
        var name = map.Snapshot.BaseName;
        var nw = Math.Min(room - 32, g.Measure(name, 20, bold: true));
        g.Text(name, right - nw, 31, 20, GameLook.Ink, bold: true, maxW: nw + 1);
        g.Icon(Icon.Flame, right - nw - 20, 31, 25, GameLook.Trim);
    }

    private float HeaderTab(string id, float x, string label, ArtPiece icon, bool on, string key, out bool clicked)
    {
        var g = _g;
        var tw = g.Measure(label, 19, bold: true);
        UiPadButton? pad = key.Length > 0 ? UiPadButton.View : null;
        var kw = g.KeyCap(key, pad, 0, 0, draw: false);
        var w = 62 + tw + 30 + (kw > 0 ? kw + 10 : 0);
        var hit = g.Hit(id, x, 0, w, 62);
        clicked = hit.Clicked && !on;
        var ink = on ? GameLook.Ink : hit.Hovered ? GameLook.Sub : GameLook.Muted;
        if (on) g.Rect(x, 59, w, 4, GameLook.TabRule);
        g.Icon(icon, x + 41, 32, 23, on ? GameLook.Trim : ink);
        g.Text(label, x + 62, 32, 19, ink, bold: true);
        if (kw > 0) g.KeyCap(key, pad, x + 72 + tw, 32);
        if (hit.Focused) g.FocusRing(x + 4, 6, w - 8, 50);
        return w;
    }

    // ---- left panel ----

    private void DrawToolTabs()
    {
        var g = _g;
        // The Details page has the styles, and there is nothing to select.
        var onMap = _tab == PlannerTab.Map;
        // Each as wide as its name needs, with the same room between them.
        var size = onMap ? 13.2f : 15.5f;
        float WidthOf(string name) => g.Measure(name.ToUpperInvariant(), size, bold: true);
        const string selectName = "Select", terrainName = "Terrain";
        var room = (LeftW - (onMap ? WidthOf(selectName) + WidthOf(terrainName) : 0) - ToolNames.Sum(WidthOf)) / (onMap ? 6 : 4);
        var tx = LeftX;
        bool Tab(string id, ArtPiece icon, string name, Color color, bool on)
        {
            var tw = WidthOf(name) + room;
            var hit = g.Hit(id, tx, 97, tw, 74);
            if (on) g.Piece(ArtSheet.FadeDown, tx, 97, tw, 74, color.WithAlpha(56));
            else if (hit.Hovered) g.Rect(tx, 97, tw, 74, GameLook.Hover);
            if (on) g.Rect(tx, 170, tw, 4, color);
            g.Icon(icon, tx + tw / 2, 122, 32, on || hit.Hovered ? color : color.WithAlpha(190));
            g.Text(name.ToUpperInvariant(), tx + tw / 2, 151, size, on ? GameLook.Ink : GameLook.Muted, bold: true, align: 0.5f);
            if (hit.Focused) g.FocusRing(tx + 3, 100, tw - 6, 68);
            tx += tw;
            return hit.Clicked;
        }
        var chosen = -1;
        var select = onMap && Tab("L.select", Icon.Pointer, selectName, GameLook.Ink, _selectMode);
        if (onMap) g.Tooltip("Select and change what is there", "T");
        for (var i = 0; i < 4; i++)
        {
            if (Tab($"L.tool.{i}", ToolIcons[i], ToolNames[i], ToolColors[i], (int)_tool == i && !(onMap && (_selectMode || _terrainMode)))) chosen = i;
            g.Tooltip($"{(onMap ? "Draw" : "The styles of")} {ToolNames[i].ToLowerInvariant()}");
        }
        var terrain = onMap && Tab("L.terrain", Icon.Terrain, terrainName, TerrainColor, _terrainMode);
        if (onMap) g.Tooltip("Shape the ground");
        g.Line(LeftX, 173, LeftW, GameLook.Rule);
        if (terrain) TakeTerrain(config.Value);
        else if (select) SetSelectMode(config.Value, true);
        else if (chosen >= 0) SetActiveTool((PlannerTool)chosen);
    }

    private void DrawLeftPanel(PlannerClientConfig s, bool creative)
    {
        var g = _g;
        g.Group = (int)PadPanel.Left;
        g.Frame(12, PanelTop, 404, _bottom - PanelTop, IsLit(PadPanel.Left, 12, PanelTop, 404, _bottom - PanelTop));

        DrawToolTabs();
        var last = _bottom - 67; // the button at the foot
        if (_terrainMode)
        {
            DrawTerrainSide(s, last);
            return;
        }
        if (_selectMode && !IsEditing)
        {
            DrawSelectSide(s, last);
            return;
        }

        var y = DrawStyleCard(s, 186) + 24;
        var editedName = _edited is { } edited ? ItemName(edited) : "";

        var from = y - 14;
        var room = last - 8 - from - (!IsEditing ? 0 : _tool == PlannerTool.Plots ? 120 : 70);
        var shown = Math.Min(room, _optionsHeight > 0 ? _optionsHeight : room);
        var top = g.BeginScroll("L.options", LeftX - 4, from, LeftW + 8, shown);
        y = DrawOptions(s, LeftX, _optionsHeight > room ? LeftW - 14 : LeftW, top + 14, IsEditing ? $"{editedName} options" : $"{ToolNoun(_tool)} options");
        _optionsHeight = y + 4 - top;
        g.EndScroll(y);
        y = Math.Min(y, from + shown);
        if (!IsEditing)
        {
            var isPlot = _tool == PlannerTool.Plots;
            const float each = (LeftW - 8) / 2;
            if (g.Button("L.details", LeftX, last, isPlot ? each : LeftW, 44, isPlot ? "Details" : $"{ToolNoun(_tool)} Details", icon: Icon.Details, key: "E"))
                OpenTab(DetailsTabOf(_tool));
            if (isPlot && g.Button("L.inside", LeftX + each + 8, last, each, 44, "Interior", icon: Icon.House)) OpenTab(PlannerTab.Interior);
        }
        else
        {
            y += 14;
            const float half = (LeftW - 8) / 2;
            if (_tool == PlannerTool.Plots)
            {
                if (g.Button("L.inside", LeftX, y, LeftW, 44, "Interior", icon: Icon.House)) OpenTab(PlannerTab.Interior);
                y += 50;
            }
            if (g.Button("L.details", LeftX, y, half, 44, "Details", icon: Icon.Details, key: "E", size: 17))
                OpenTab(DetailsTabOf(_tool));
            var built = ReplacingId(_edited) != 0;
            if (g.Button("L.delete", LeftX + half + 8, y, half, 44, built ? "Remove" : "Delete", GameLook.Look.Danger, Icon.Trash, "Del", enabled: !_building, size: 17))
                DeleteSelectedPlanItem();
            g.Tooltip(built ? $"Takes {editedName} out of the world" : $"Takes {editedName} out of the plan");
            y += 56;

            var help = built
                ? "Drag its points on the map to move it. The world changes when you press Rebuild."
                : IsJustDrawn
                    ? $"What you change here also goes for the next {ToolNoun(_tool).ToLowerInvariant()}. Click the map to start it."
                    : _tool == PlannerTool.Plots
                        ? "Drag it on the map to move it, or its corners to reshape it. A new style shows straight away."
                        : "Drag its points on the map to reshape it. A new style or width shows straight away.";
            help = Tell(help);
            var hh = g.WrappedHeight(help, LeftW, 17);
            if (last - 14 - hh > y) g.Wrapped(help, LeftX, last - 14 - hh, LeftW, 17, GameLook.Sub);
        }

        if (!IsEditing) return;
        if (ReplacingId(_edited) != 0)
        {
            if (g.Button("L.revert", LeftX, last, 199, 44, "Undo changes", icon: Icon.Undo, enabled: !_building && !IsOnlyUntouched(_edited)))
                CancelSelectedPlanItem();
            g.Tooltip($"Leaves {editedName} as it is built");
            if (g.Button("L.done", LeftX + 207, last, LeftW - 207, 44, "Done", pad: UiPadButton.FaceRight))
                EndEditing(s);
        }
        else if (g.Button("L.done", LeftX, last, LeftW, 44, _selectMode ? "Done" : $"Done, draw a new {ToolNoun(_drawTool ?? _tool).ToLowerInvariant()}", icon: Icon.Check,
                     pad: UiPadButton.FaceRight, size: 19))
        {
            EndEditing(s);
        }
    }

    private float _optionsHeight;

    private bool IsOnlyUntouched(object? item) => _loadedUntouchedEntryId != 0 && ReplacingId(item) == _loadedUntouchedEntryId;

    /// <summary>What is being placed or edited: its picture, its style and its variant, and for a plot the same two for what lies in it.
    /// Also on the Details page. Returns where it ends.</summary>
    private float DrawStyleCard(PlannerClientConfig s, float y)
    {
        var g = _g;
        const float inX = LeftX + 13, inW = LeftW - 26, picH = 108;
        var d = DraftOf(s, _tool);
        var from = StyleBehind(s, _tool, ActiveName(s, _tool));
        bool newShape = from is null || ShapeDifference(d, from) is not null, newMaterials = from is not null && MaterialDifference(d, from) is not null;

        var isPlot = _tool == PlannerTool.Plots;
        var lies = isPlot ? DraftOf(s, PlannerTool.Interiors) : null;
        var inside = isPlot ? StyleBehind(s, PlannerTool.Interiors, ActiveName(s, PlannerTool.Interiors)) : null;
        bool newInside = isPlot && (inside is null || ShapeDifference(lies!, inside) is not null), newFloor = inside is not null && MaterialDifference(lies!, inside) is not null;
        // A plot without an edge has nothing to make of something else.
        var hasVariant = from is null || !IsPlain(from.Style);

        var editing = _edited is not null;
        var pic = editing ? y + 50 : y + 37;
        var end = pic + picH + 10 + PickerHeight * ((hasVariant ? 2 : 1) + (isPlot ? 2 : 0)) + 9;
        g.Box(LeftX, y, LeftW, end - y, GameLook.Dark, editing ? GameLook.Gold : GameLook.Edge);
        if (_edited is { } item)
        {
            g.Rect(LeftX, y, LeftW, 39, GameLook.Gold);
            var right = LeftX + LeftW - 13;
            if (_tab == PlannerTab.Map && IsOnlyUntouched(item) && !_building)
            {
                right -= 27;
                var hit = g.Hit("L.lock", right - 6, y + 2, 36, 35);
                g.Tooltip("Lock it, so that it can't be selected, changed or undone");
                g.Icon(Icon.Unlock, right + 13, y + 19, 21, hit.Hovered || hit.Focused ? GameLook.FocusInk : GameLook.FocusInk.WithAlpha(170));
                if (hit.Focused) g.Outline(right - 6, y + 2, 36, 35, GameLook.FocusInk, 2);
                if (hit.Clicked) SetLocked(ReplacingId(item), true);
                right -= 12;
            }
            right -= g.Text(ReplacingId(item) != 0 ? "Built" : IsJustDrawn ? "Just drawn" : "Planned", right, y + 19, 16, GameLook.FocusInk, align: 1) + 12;
            DrawEditedName(item, y, right);
        }
        else
        {
            g.Heading("Now placing", inX, y + 19, inW, newShape || newMaterials || newInside || newFloor ? "Not saved"
                : IsByPlayer(from!) || (inside is not null && IsByPlayer(inside)) ? "Saved by you" : "Built in");
        }
        // With something laid out inside, that is beside the edge.
        var cutW = d.Plot?.Layout is null ? inW : 150;
        DrawCutaway(inX, pic, cutW, picH, d.Road, d.Plot, lift: HeightFor(s, _tool));
        g.Outline(inX, pic, cutW, picH, GameLook.Divider);
        if (cutW < inW)
        {
            DrawThumb(s, lies!.Plot!, inX + cutW + 8, pic, inW - cutW - 8, picH);
            g.Outline(inX + cutW + 8, pic, inW - cutW - 8, picH, GameLook.Divider);
        }

        var size = _edited is PlannedChain chain ? $"{d.Road!.TotalWidthMetres:0.#} m across, {LengthMetres(chain.Chain):0} m long" : AcrossText(d.Road, d.Plot);
        if (d.Plot is { IsPond: true }) size = "Nothing around it";
        var at = pic + picH + 10;
        DrawPicker(s, Picker.Style, from, inX, at, inW, newShape ? "Changed" : size, gold: newShape);
        at += PickerHeight;
        string Materials(PlannerTool tool, StyleChoice? of, bool changed) =>
            changed ? "Changed" : MissingBlocks(s, tool, of) is > 0 and var missing ? $"{missing} not learned yet" : "";
        if (hasVariant)
        {
            DrawPicker(s, Picker.Variant, from, inX, at, inW, Materials(_tool, from, newMaterials), gold: true);
            at += PickerHeight;
        }
        if (isPlot)
        {
            DrawPicker(s, Picker.Interior, inside, inX, at, inW, newInside ? "Changed" : InsideText(lies!.Plot!), gold: newInside);
            var note = Materials(PlannerTool.Interiors, inside, newFloor);
            var same = note.Length == 0 && inside is { Variant.IsSame: true } && from is not null;
            DrawPicker(s, Picker.InteriorVariant, inside, inX, at + PickerHeight, inW, same ? from!.Variant.Name : note, gold: !same);
        }
        return end;
    }

    private static bool IsByPlayer(StyleChoice choice) => choice.Saved || choice.Variant.Own is not null;

    private static float LengthMetres(RoadChain chain)
    {
        var total = 0f;
        for (var i = 0; i < chain.SegmentCount; i++)
        {
            var a = chain.Points[i];
            var b = chain.Points[i + 1];
            if (chain.ControlAt(i) is not { } c)
            {
                total += float.Hypot(b.CellX - a.CellX, b.CellZ - a.CellZ);
                continue;
            }
            var before = (X: (float)a.CellX, Z: (float)a.CellZ);
            for (var k = 1; k <= 12; k++)
            {
                var (x, z) = RoadGeometry.EvalQuad(a, c, b, k / 12f);
                total += float.Hypot(x - before.X, z - before.Z);
                before = (x, z);
            }
        }
        return total * 0.5f;
    }

    /// <summary>The sizes of a pond, by itself or in a plot. Returns where they end.</summary>
    private float DrawPondOptions(PlannerClientConfig s, PlotProfile pond, float x, float w, float y)
    {
        var g = _g;
        var higher = StepRow("L.water", x, ref y, w, Icon.Canal, "Water level", pond.WaterLevelText, pond.WaterDownCells < PlotProfile.MaxWaterCells, pond.WaterDownCells > PlotProfile.MinWaterCells,
            pond.IsLevelPool ? "How high the water stands, from the edge" : "How high the water stands, from the lowest point of the shore");
        var deeper = StepRow("L.depth", x, ref y, w, Icon.Depth, "Depth", $"{pond.PondDepthCells * 0.5f:0.#} m", pond.PondDepthCells > PlotProfile.MinPondCells, pond.PondDepthCells < -PlotProfile.MinOffsetCells,
            "How deep it is dug");
        var shore = StepRow("L.shore", x, ref y, w, Icon.Width, "Shore", $"{pond.ShoreCells * 0.5f:0.#} m", pond.ShoreCells > PlotProfile.MinShoreCells, pond.ShoreCells < PlotProfile.MaxShoreCells,
            "How far it slopes from the edge down to the bed. At 0 it goes straight down.");
        var room = 0;
        if (pond.RoomCells >= 0)
        {
            room = StepRow("L.room", x, ref y, w, Icon.Space, "Room around it", $"{pond.RoomCells * 0.5f:0.#} m", pond.RoomCells > PlotProfile.MinRoomCells, pond.RoomCells < PlotProfile.MaxRoomCells,
                "How far it stays away from the edge of the plot");
        }
        var edge = ChoiceRow("L.edge", x, ref y, w, pond.Straight ? Icon.Straight : Icon.Curved, "Edge", ["Rounded", "Straight"], pond.Straight ? 1 : 0, ["The corners you draw are smoothed", "The corners stay as you draw them"]);
        var uneven = pond.Uneven;
        if (!pond.Straight)
        {
            const string unevenTip = "How much the shore bends in and out";
            g.Row("L.uneven", x, y, w, Icon.Polygon, "Uneven edge");
            uneven = g.Slider("L.uneven", x + w - 8 - 146, y + 5, 146, 36, pond.Uneven, PlotProfile.MostUneven, $"{pond.Uneven * 100 / PlotProfile.MostUneven}%");
            g.RowTip("L.uneven", x, y, w, "Uneven edge", unevenTip);
            y += GameLook.RowHeight;
        }
        if (PondHasNoRoom())
        {
            y += 8;
            y += g.Wrapped("The plot is too small for this pond, so it gets none.", x, y, w, 16.5f, GameLook.Gold);
        }
        if (room != 0)
        {
            var plot = PlotProfile.FromConfig(s);
            plot.Pond!.RoomCells = pond.RoomCells + room;
            ApplyPlotProfileChange(s, plot, immediatePreview: true, presetName: null);
        }
        else if (higher != 0 || deeper != 0 || shore != 0 || edge >= 0 || uneven != pond.Uneven)
        {
            var sliding = uneven != pond.Uneven;
            if (higher != 0) pond.SetWater(pond.WaterDownCells - higher);
            pond.Uneven = uneven;
            if (edge >= 0) pond.Straight = edge == 1;
            pond.ElevationOffsetCells = pond.ClampOffset(pond.ElevationOffsetCells - deeper);
            pond.ShoreCells += shore;
            ApplyDraft(s, new(PlannerTool.Interiors, null, pond), immediate: !sliding, name: null);
        }
        return y;
    }

    /// <summary>The options of the tool in hand or the item being edited. Also on the Details page. Returns where
    /// they end.</summary>
    private float DrawOptions(PlannerClientConfig s, float x, float w, float y, string title)
    {
        var g = _g;
        var right = x + w - 8;
        g.Heading(title, x, y, w);
        y += 13;

        int Choice(string id, ArtPiece icon, string label, string[] labels, int chosen, string[] each, int disabled = -1) =>
            ChoiceRow(id, x, ref y, w, icon, label, labels, chosen, each, disabled);
        int Step(string id, ArtPiece icon, string label, string value, bool canLess, bool canMore, string tip) =>
            StepRow(id, x, ref y, w, icon, label, value, canLess, canMore, tip);
        bool Switched(string id, ArtPiece icon, string label, bool on, string tip) =>
            SwitchedRow(id, x, ref y, w, icon, label, on, tip);
        var fromWhere = HasLevel ? "the build level" : "the ground";

        if (_tool == PlannerTool.Plots)
        {
            var plot = PlotProfile.FromConfig(s);
            if (!IsEditing && !(_tab != PlannerTab.Map && plot.Pond is not null && _showsPond))
            {
                var shape = Choice("L.shape", s.PolygonPlots ? Icon.Polygon : Icon.Rect, "Shape", ["Rectangle", "Polygon"], s.PolygonPlots ? 1 : 0, ["From corner to corner", "A point for each corner"]);
                if (shape >= 0) SetSecondShape(s, shape == 1);
            }
            if (plot.IsPond) return DrawPondOptions(s, plot, x, w, y);
            // The Details page shows either the plot or the pond in it.
            var pond = _tab == PlannerTab.Map || _showsPond ? plot.Pond : null;
            if (pond is not null && _tab != PlannerTab.Map) return DrawPondOptions(s, pond, x, w, y);
            var raise = Step("L.height", Icon.Offset, "Height", $"{plot.ElevationOffsetMetres:+0.#;-0.#;0} m",
                plot.ElevationOffsetCells > PlotProfile.MinOffsetCells, plot.ElevationOffsetCells < PlotProfile.MaxOffsetCells,
                $"How far above or below {fromWhere} it is");
            var gate = Step("L.gate", Icon.Gate, "Gate width", plot.GateWidthCells > 0 ? $"{plot.GateWidthMetres:0.#} m" : "None",
                plot.GateWidthCells > 0, plot.GateWidthCells < PlotProfile.MaxGateCells,
                "The same for all gates, from 2 m");
            int steps = -1, side = -1;
            var posts = false;
            if (plot.GateWidthCells > 0)
            {
                steps = Choice("L.steps", Icon.Slope, "At the gate", ["None", "Stairs", "Ramp"], (int)plot.Steps, ["Only the opening", "Steps to the ground", "A slope to the ground"]);
                if (plot.Steps != GateSteps.None)
                {
                    var moat = plot.HasMoat && plot.ElevationOffsetCells < 0;
                    side = Choice("L.side", Icon.Stairs, plot.Steps == GateSteps.Ramp ? "Ramp goes" : "Stairs go", ["Outside", "Inside"], plot.StepsGoInside ? 1 : 0,
                        [moat ? "Not possible here: that is where the moat is" : "Takes no room from the plot",
                            plot.Walk is not null ? "Not possible here: that is where the covered walk is" : "Takes room from the plot. A small plot gets it outside."], moat ? 0 : plot.Walk is not null ? 1 : -1);
                }
            }
            if (plot.HighestPart is not null)
                posts = Switched("L.posts", Icon.Elevation, "Posts", plot.Posts, "On the corners and beside each gate, a little higher than the wall");
            var corners = -1;
            if (plot.HasMoat)
            {
                corners = Choice("L.corners", plot.Straight ? Icon.Straight : Icon.Curved, "Moat corners", ["Rounded", "Straight"], plot.Straight ? 1 : 0, ["The moat goes round in a curve", "The moat has corners too"]);
            }
            if (raise != 0 || gate != 0 || steps >= 0 || side >= 0 || posts || corners >= 0)
            {
                if (corners >= 0) plot.Straight = corners == 1;
                if (posts) plot.Posts = !plot.Posts;
                if (side >= 0) plot.StepsInside = side == 1;
                if (steps >= 0)
                {
                    plot.Steps = (GateSteps)steps;
                    plot.StepMaterial = 0;
                    if (NeedsRampMaterial(plot)) plot.StepMaterial = RampMaterial();
                }
                plot.ElevationOffsetCells += raise;
                if (gate != 0)
                {
                    // Narrower than 2 m nobody gets through.
                    var next = plot.GateWidthCells + gate * 2;
                    plot.GateWidthCells = next < 4 ? (gate > 0 ? 4 : 0) : Math.Min(next, PlotProfile.MaxGateCells);
                }
                ApplyPlotProfileChange(s, plot, immediatePreview: true, presetName: null);
            }
            if (pond is null) return y;
            y += 24;
            g.Heading("Pond options", x, y, w);
            return DrawPondOptions(s, pond, x, w, y + 13);
        }

        if (!IsEditing)
        {
            var shape = Choice("L.shape", s.CurvedRoads ? Icon.Curved : Icon.Straight, "Shape", ["Straight", "Curved"], s.CurvedRoads ? 1 : 0, ["Straight from point to point", "In bends from point to point"]);
            if (shape >= 0) SetSecondShape(s, shape == 1);
        }

        var kind = KindOf(_tool);
        var road = ActiveProfile(s);
        var half = road.ChannelHalfCells();
        var wider = Step("L.width", Icon.Width, kind switch { DetailsKind.Canal => "Water width", DetailsKind.Bridge => "Deck width", _ => "Lane width" },
            $"{road.ChannelWidthMetres:0.#} m", half > 1, half < 14 && road.MaxOuterCells + 1 <= CrossSectionBox.MaxCoordX,
            kind switch { DetailsKind.Canal => "How wide the water is", DetailsKind.Bridge => "How much there is to walk on", _ => "How wide it is without its edges" });
        if (wider != 0 && road.AdjustChannelWidthCells(wider))
            ApplyProfileChange(s, road, immediatePreview: true, presetName: null, kind: kind);

        if (kind is DetailsKind.Road or DetailsKind.Canal)
        {
            var height = HeightFor(s, _tool);
            var raise = Step("L.height", Icon.Offset, "Height", $"{height * 0.5f:+0.#;-0.#;0} m", height > PlannedChain.MinHeightCells, height < PlannedChain.MaxHeightCells,
                $"How far above or below {fromWhere} it is");
            var stay = -1;
            if (kind == DetailsKind.Road && height != 0 && !s.RoadFlat && !HasLevel)
            {
                stay = Choice("L.levelends", Icon.Slope, "Ends", ["Ramp", "Level"], s.RoadLevelEnds ? 1 : 0, ["Leads to the ground", "Stays at the height, to go on from there"]);
            }
            if (raise != 0 || stay >= 0)
            {
                if (kind == DetailsKind.Canal) s.CanalHeightCells = height + raise;
                else s.RoadHeightCells = height + raise;
                if (stay >= 0) s.RoadLevelEnds = stay == 1;
                _styleEditedSinceSelect = true;
                SaveConfigLater();
            }
        }

        if (kind == DetailsKind.Canal)
        {
            var ends = Choice("L.ends", road.SealEnds ? Icon.Sealed : Icon.Open, "Ends", ["Sealed", "Open"], road.SealEnds ? 0 : 1,
                ["Keeps the water in", "Joins a lake, river or canal"]);
            if (ends >= 0)
                ApplyProfileChange(s, new RoadProfile(road.FallbackMaterial, road.Boxes, levelElevation: true, sealEnds: ends == 0),
                    immediatePreview: true, presetName: null, kind: kind);
            return y;
        }

        if (kind == DetailsKind.Bridge)
        {
            var b = road.Bridge ?? new BridgeSpec();
            var next = b;
            var clear = Step("L.height", Icon.Offset, "Height", $"{b.DeckClearanceMetres:+0.#;-0.#;0} m",
                b.DeckClearanceCells > BridgeSpec.MinClearanceCells, b.DeckClearanceCells < BridgeSpec.MaxClearanceCells,
                "How far the deck rises above the banks. A short bridge rises less.");
            var arch = Step("L.arch", Icon.Arch, "Arch rise", b.ArchRiseCells > 0 ? $"{b.ArchRiseMetres:+0.#;-0.#;0} m" : "Flat",
                b.ArchRiseCells > BridgeSpec.MinArchCells, b.ArchRiseCells < BridgeSpec.MaxArchCells,
                "How much higher the middle is than the ends");
            var pier = Step("L.pier", Icon.Piers, "Pier every", b.PierSpacingCells > 0 ? $"{b.PierSpacingMetres:0.#} m" : "None",
                b.PierSpacingCells > 0, b.PierSpacingCells < BridgeSpec.MaxPierSpacingCells,
                "From one pier to the next");
            if (clear != 0) next = next with { DeckClearanceCells = b.DeckClearanceCells + clear };
            if (arch != 0) next = next with { ArchRiseCells = b.ArchRiseCells + arch };
            if (pier != 0)
            {
                var cells = b.PierSpacingCells + pier * 2;
                next = next with { PierSpacingCells = cells < BridgeSpec.MinPierSpacingCells ? (pier > 0 ? BridgeSpec.MinPierSpacingCells : 0) : cells };
            }
            if (Switched("L.vault", Icon.Vault, "Arch vault", b.VaultedUnderside, "Rounds the underside between the piers"))
                next = next with { VaultedUnderside = !b.VaultedUnderside };
            if (next != b)
                ApplyProfileChange(s, new RoadProfile(road.FallbackMaterial, road.Boxes, sealEnds: false, bridge: next),
                    immediatePreview: true, presetName: null, kind: kind);
            return y;
        }

        var notAlong = road.HasDetails || s.RoadHeightCells != 0;
        var lies = s.RoadFlat ? 2 : s.HugTerrain && !notAlong ? 1 : 0;
        var ground = Choice("L.ground", lies switch { 1 => Icon.Hug, 2 => Icon.Elevation, _ => Icon.Graded }, "Ground", ["Slope", "Contour", "Flat"], lies,
            ["Even from point to point", !notAlong ? "Follows the ground" : s.RoadHeightCells == 0 ? "Only for plain roads" : road.HasDetails ? "Only plain roads at height 0 m" : "Only at height 0 m", "All at one elevation"], notAlong ? 1 : -1);
        if (ground >= 0)
        {
            (s.HugTerrain, s.RoadFlat) = (ground == 1, ground == 2);
            _styleEditedSinceSelect = true;
            SaveConfigLater();
        }
        if (IsEditing) return y;

        y += 24;
        g.Heading("Bridges on this road", x, y, w);
        y += 13;
        if (Switched("L.auto", Icon.Autobridge, "Auto-Bridge", s.AutoBridgeEnabled, "Where a road crosses water it gets a bridge by itself"))
            Flip(s.AutoBridgeEnabled, v => s.AutoBridgeEnabled = v);
        if (!s.AutoBridgeEnabled) return y;

        var bridge = StyleBehind(s, PlannerTool.Bridges, ActiveName(s, PlannerTool.Bridges));
        g.Row("L.bridge", x, y, w, Icon.Bridge, "Style");
        DrawPickerField(s, Picker.BridgeStyle, "L.bridge", bridge, x + 112, y + 4, right - x - 112, 37);
        y += GameLook.RowHeight;
        g.Row("L.bridgevariant", x, y, w, Icon.Variant, "Variant");
        DrawPickerField(s, Picker.BridgeVariant, "L.bridgevariant", bridge, x + 112, y + 4, right - x - 112, 37);
        y += GameLook.RowHeight;
        if (Switched("L.match", Icon.Autowidth, "As wide as road", s.AutoBridgeMatchWidth, "Makes the bridge as wide as the road that crosses it"))
            Flip(s.AutoBridgeMatchWidth, v => s.AutoBridgeMatchWidth = v);
        if (Switched("L.ravine", Icon.Ravine, "Bridge Ravines", s.AutoBridgeRavines, "Also bridges deep dips in dry ground"))
            Flip(s.AutoBridgeRavines, v => s.AutoBridgeRavines = v);
        if (s.AutoBridgeRavines)
        {
            var deeper = Step("L.depth", Icon.Depth, "Deeper than", $"{s.AutoBridgeRavineDepthMetres:0.#} m",
                s.AutoBridgeRavineDepthMetres > 1.5f, s.AutoBridgeRavineDepthMetres < 12f,
                "A dip that is less deep gets no bridge");
            if (deeper != 0)
            {
                s.AutoBridgeRavineDepthMetres = Math.Clamp(s.AutoBridgeRavineDepthMetres + deeper * 0.5f, 1.5f, 12f);
                SaveConfigLater();
            }
        }
        return y;
    }

    // ---- the bar over the map ----

    /// <summary>Returns where the info view's list opens.</summary>
    private float DrawViewBar(PlannerClientConfig s, float mapX, float mapW, bool view3D)
    {
        var g = _g;
        g.Group = (int)PadPanel.Bar;
        const float y = PanelTop + 8, h = 38;
        g.Rect(mapX, PanelTop, mapW, 54, GameLook.Bar);
        g.Line(mapX, PanelTop + 53, mapW, GameLook.Edge);

        var right = mapX + mapW - 8;
        right -= h;
        if (g.IconButton("B.big", right, y, h, h, _panelsHidden ? Icon.Shrink : Icon.Fullscreen)) SetMapSize(s, NextSize);
        g.Tooltip(MapSizeNames[(int)NextSize], "H");
        right -= h + 8;
        if (g.IconButton("B.refresh", right, y, h, h, Icon.Refresh, enabled: !_scanning)) RequestFreshMap();
        g.Tooltip("Look at the base again", "R");
        var fit = view3D ? "Reset" : "Fit";
        var fw = g.Measure(fit, 17) + 45;
        right -= fw + 8;
        if (g.IconButton("B.fit", right, y, fw, h, view3D ? Icon.Camera : Icon.Fit, fit) && _map is { } map) ResetViewToMap(map);
        g.Tooltip(view3D ? "Puts the camera back over the base" : "Shows the whole base");
        right -= 132 + 8;
        var zoom = g.Stepper("B.zoom", right, y, 132, h, view3D ? $"{_cam3D.DistanceMetres:0} m" : $"{_zoom * 100f:0}%",
            view3D || _zoom > MinZoom + 0.001f, view3D || _zoom < MaxZoom - 0.001f, tip: view3D ? "How far away the camera is" : "Zoom");
        if (zoom != 0) AdjustZoom(zoom > 0 ? 1.35f : 1f / 1.35f);

        var x = mapX + 8;
        string[] views = ["2D Map", "3D View"];
        ArtPiece[] viewIcons = [Icon.Map2d, Icon.View3d];
        var picked = g.Segment("B.view", x, y, h, views, view3D ? 1 : 0, viewIcons, BirdsEyeCamera.Available ? -1 : 1, !BirdsEyeCamera.Available ? "The 3D view isn't available in this version of the game"
            : g.Pad ? "On the map, press the right stick to switch" : "Switch between the two", BirdsEyeCamera.Available ? "M" : "");
        if (picked >= 0) Set3DView(s, picked == 1);
        x += g.SegmentWidth(views, viewIcons) + 8;

        if (TerrainBarShown && !_panelsHidden) x += DrawToolsInBar(s, x, y, h) + 8;

        var menuX = x;
        var view = Math.Clamp(s.MapInfoView, 0, 3);
        if (g.Dropdown("B.info", x, y, 172, h, ViewNames[view], _viewMenuOpen, ViewIcons[view])) _viewMenuOpen = true;
        x += 172 + 8;

        // A brush doesn't snap to it, and there is no room with the tools here.
        if (!TerrainBarShown || _panelsHidden)
        {
            if (g.Toggle("B.grid", x, y, 78, h, Icon.Grid, "Grid", s.GridEnabled)) Flip(s.GridEnabled, v => s.GridEnabled = v);
            g.Tooltip("Points snap to the grid", "G");
            x += 78;
            var size = g.Stepper("B.size", x, y, 122, h, $"{s.GridSizeMetres:0.#} m", s.GridSizeMetres > GridSizes[0] + 0.05f, s.GridSizeMetres < GridSizes[^1] - 0.05f, tip: "How far apart the lines of the grid are");
            if (size != 0) StepGridSize(s, size);
            x += 122 + 8;
        }

        var full = g.Measure("Contours", 17) + 45;
        var wide = x + full + 10 <= right;
        if (g.Toggle("B.contours", x, y, wide ? full : h, h, Icon.Contours, wide ? "Contours" : "", s.ShowContours, enabled: !view3D))
        {
            Flip(s.ShowContours, v => s.ShowContours = v);
            RequestBaseMapRerender();
        }
        g.Tooltip(view3D ? "Only on the 2D map" : "Lines of equal height");
        if (g.Pad && _padPanel == PadPanel.Bar) g.Outline(mapX, PanelTop, mapW, 54, GameLook.Gold, 2);
        return menuX;
    }

    private void DrawViewMenu(PlannerClientConfig s, float x, float y)
    {
        var g = _g;
        g.Group = (int)PadPanel.ViewList;
        const float w = 232, rowH = 44;
        CoverMap(0, 0, _w, _h);
        g.Note(x, y, w, rowH * 4 + 8);
        for (var i = 0; i < 4; i++)
        {
            var ry = y + 4 + i * rowH;
            var on = s.MapInfoView == i;
            var hit = g.Hit($"V.{i}", x + 4, ry, w - 8, rowH);
            if (on || hit.Hovered || hit.Focused) g.Rect(x + 4, ry, w - 8, rowH, on ? GameLook.On : GameLook.Hover);
            g.Icon(ViewIcons[i], x + 26, ry + rowH / 2, 22, GameLook.Caption);
            g.Text(ViewNames[i], x + 48, ry + rowH / 2 - 1, 18, on ? GameLook.Ink : GameLook.Sub);
            if (on) g.Icon(Icon.Check, x + w - 24, ry + rowH / 2, 18, GameLook.Trim);
            if (hit.Focused) g.Outline(x + 4, ry, w - 8, rowH, GameLook.Gold, 2);
            if (!hit.Clicked) continue;
            SetInfoView(s, i);
            _viewMenuOpen = false;
        }
        if (_pressed && !PointerIn(x, y, w, rowH * 4 + 8)) _viewMenuOpen = false;
    }

    private void SetInfoView(PlannerClientConfig s, int view)
    {
        if (s.MapInfoView == view) return;
        s.MapInfoView = view;
        SaveConfigLater();
        RequestBaseMapRerender();
    }

    // ---- right panel ----

    private float RightX => _w - 428;

    private void DrawRightPanel(PlannerClientConfig s, bool creative)
    {
        var g = _g;
        var x = _w - 452;
        g.Group = (int)PadPanel.Right;
        g.Frame(x, PanelTop, 440, _bottom - PanelTop, IsLit(PadPanel.Right, x, PanelTop, 440, _bottom - PanelTop));

        x = RightX;
        var tab = PanelTab("R.plan", x, "PLAN", Icon.Plan, !_mapOptionsTab, "", out var plan);
        PanelTab("R.map", x + tab + 4, "MAP OPTIONS", Icon.Layers, _mapOptionsTab, "O", out var options);
        g.Line(x, 139, RightW, GameLook.Rule);
        if (plan) _mapOptionsTab = false;
        if (options) _mapOptionsTab = true;

        if (_mapOptionsTab) DrawMapOptions(s, x);
        else if (_terrainMode) DrawTerrainPlan(s, x, creative);
        else DrawPlan(s, x, creative);
    }

    private float PanelTab(string id, float x, string label, ArtPiece icon, bool on, string key, out bool clicked)
    {
        var g = _g;
        var tw = g.Measure(label, 16.5f, bold: true);
        var kw = g.KeyCap(key, null, 0, 0, 22, draw: false);
        var w = 42 + tw + 14 + (kw > 0 ? kw + 8 : 0);
        var hit = g.Hit(id, x, 97, w, 42);
        clicked = hit.Clicked && !on;
        var ink = on ? GameLook.Ink : hit.Hovered ? GameLook.Sub : GameLook.Muted;
        g.Icon(icon, x + 24, 116, 20, on ? GameLook.Trim : ink);
        g.Text(label, x + 42, 116, 16.5f, ink, bold: true);
        if (kw > 0) g.KeyCap(key, null, x + 51 + tw, 116, 22);
        if (on) g.Rect(x, 137, w, 3, GameLook.TabRule);
        if (hit.Focused) g.FocusRing(x + 2, 99, w - 4, 36);
        return w;
    }

    private (int Roads, int Canals, int Bridges, int Plots, int Changed) CountPlan()
    {
        int roads = 0, canals = 0, bridges = 0, plots = 0, changed = 0;
        foreach (var pc in _chains)
        {
            if (pc.Chain.Points.Count < 2) continue;
            if (IsChange(pc)) changed++;
            switch (ToolOf(pc.Profile))
            {
                case PlannerTool.Canals: canals++; break;
                case PlannerTool.Bridges: bridges++; break;
                default: roads++; break;
            }
        }
        foreach (var pp in _plots)
        {
            if (pp.Shape.Points.Count < 3) continue;
            if (IsChange(pp)) changed++;
            plots++;
        }
        return (roads, canals, bridges, plots, changed);
    }

    private void DrawPlan(PlannerClientConfig s, float x, bool creative)
    {
        var g = _g;
        var right = x + RightW;
        var (roads, canals, bridges, plots, changed) = CountPlan();
        var total = roads + canals + bridges + plots;
        var preview = _preview;
        var free = creative || preview?.Creative == true;

        // The foot: undo and clear, then the build button.
        var points = TotalWaypointCount();
        var row = _bottom - 125;
        if (g.Button("R.undo", x, row, 123, 39, CanUndoClear ? "Undo Clear" : "Undo Point", key: "Z", pad: UiPadButton.FaceLeft, enabled: !_building && (points > 0 || CanUndoClear), size: 15.5f))
            UndoLastPoint();
        g.Tooltip(CanUndoClear ? "Brings back the plan you cleared" : "Takes back the last point you placed");
        var undos = _undoCount;
        if (g.Button("R.unbuild", x + 129, row, 175, 39, undos > 0 ? $"Undo Build ({undos})" : "Undo Build", key: "Ctrl+Z", enabled: !_building && undos > 0, size: 15.5f))
            TriggerUndoBuild();
        g.Tooltip(_g.Pad ? "Puts the world back to before the last build" : "Puts the world back to before the last build. With a plan on the map, Ctrl+Z takes back its points first.");
        if (g.Button("R.clear", x + 310, row, 82, 39, "Clear", key: "C", enabled: !_building && points > 0, size: 15.5f))
            ClearRoadPlan();
        g.Tooltip("Empties the plan. What is built stays");
        var label = BuildLabel(total, changed);
        if (g.Button("R.build", x, _bottom - 75, RightW, 52, label, GameLook.Look.Main, Icon.Hammer, "Space", UiPadButton.Menu, CanBuildNow(), label.Length > 23 ? 18 : 22))
            TriggerBuildRoad();

        var end = row - 14;
        var area = _plotFootprint.TotalAreaSqMetres;
        var long_ = _footprint.TotalLengthMetres;
        g.Heading("City plan", x, 163, RightW, total == 0 ? "" : long_ > 0 ? $"{long_:0.#} m" : $"{area:0.#} m\u00b2");
        if (total == 0)
        {
            g.Text("Nothing planned yet", x, 191, 19, GameLook.Ink);
            var h = g.Wrapped("Draw on the map. What it takes shows here before anything is built.", x, 208, RightW, 17, GameLook.Sub);
            DrawLastBuild(x, 208 + h + 30);
            return;
        }

        string counted;
        if (IsOnlyUntouchedBuiltEdit())
        {
            counted = _edited is not { } item ? "Nothing changed yet"
                : item is PlannedChain c && PartInWords(c, BuiltPart(c)) is { } part ? $"{ItemName(item)}, {part} built"
                : $"{ItemName(item)}, not changed yet";
        }
        else
        {
            var parts = new List<string>(4);
            void Count(int n, string noun)
            {
                if (n > 0) parts.Add(n == 1 ? $"1 {noun}" : $"{n} {noun}s");
            }
            Count(roads, "road");
            Count(canals, "canal");
            Count(bridges, "bridge");
            Count(plots, "plot");
            counted = string.Join(", ", parts);
            if (BuiltInWords() is { Length: > 0 } built) counted += $", {built} built";
            else if (changed > 0) counted += changed == total ? (total == 1 ? ", changing a built one" : ", changing built ones") : $", {changed} already built";
        }
        g.Text(counted, x, 191, 19, GameLook.Ink, maxW: RightW);

        if (preview is null || !preview.Ok)
        {
            if (_previewLoading || preview is null)
                g.Text("Working out what it takes...", x, 222, 17, GameLook.Sub);
            else
                g.Wrapped(preview.Message, x, 212, RightW, 17, GameLook.Bad);
            DrawLastBuild(x, 300);
            return;
        }

        void Fact(float fx, float fy, string label, string value, Color color)
        {
            g.Text(label, fx, fy, 17, GameLook.Sub);
            g.Text(value, fx + 185, fy, 17, color, bold: true, align: 1);
            g.Line(fx, fy + 15, 185, GameLook.RowLine);
        }
        var onlyPlots = plots == total;
        if (onlyPlots) Fact(x, 222, "Around it", $"{preview.MaxSlopePercent:0.#} m", GameLook.Ink);
        else Fact(x, 222, "Max slope", $"{preview.MaxSlopePercent:0.#}%", preview.MaxSlopePercent > 30f ? GameLook.Bad : preview.MaxSlopePercent > 15f ? GameLook.Warn : GameLook.Ink);
        Fact(x + 207, 222, "To place", $"{preview.CellsToPlace:N0}", GameLook.Ink);
        Fact(x, 252, "Water", $"{preview.WaterCellsToFill:N0}", GameLook.Ink);
        Fact(x + 207, 252, "To cut", $"{preview.CellsToCarve:N0}", GameLook.Ink);

        // Warnings and the last build keep their room; the materials scroll in what is left.
        var warnings = new List<string>(3);
        if (preview.BuildingConflicts > 0) warnings.Add(preview.InTheWay is { Count: > 0 }
            ? $"Blocks in the way at {preview.BuildingConflicts:N0} {(preview.BuildingConflicts == 1 ? "place" : "places")}, marked red. They stay."
            : $"{preview.BuildingConflicts:N0} cells overlap buildings (preserved)");
        if (preview.OutsideBaseColumns > 0) warnings.Add($"{preview.OutsideBaseColumns:N0} cells outside Flame Altar (skipped)");
        if (preview.WaterWarning.Length > 0) warnings.Add(preview.WaterWarning);
        var warnH = 0f;
        foreach (var warning in warnings) warnH += Math.Max(26, g.WrappedHeight(warning, RightW - 29, 17) + 4);
        if (warnings.Count > 0) warnH += 40;
        var lastH = LastBuildHeight();

        var y = 297f;
        if (preview.Materials.Count > 0) y = DrawMaterials(s, preview, x, y, end - warnH - lastH - 8, free) + 30;

        if (warnings.Count > 0)
        {
            g.Heading("Warnings", x, y, RightW, $"{warnings.Count}");
            y += 17;
            foreach (var warning in warnings)
            {
                g.Icon(Icon.Warnt, x + 10, y + 13, 20, GameLook.Warn);
                y += Math.Max(26, g.Wrapped(warning, x + 29, y + 2, RightW - 29, 17, GameLook.Warn) + 4);
            }
            y += 23;
        }
        if (y + lastH - 24 <= end + 12) DrawLastBuild(x, y);
    }

    /// <summary>What a plan takes and what of it is there, and the switch that pins the shopping list while something has to be
    /// collected. Returns where it ends; the rows scroll when they don't fit.</summary>
    private float DrawMaterials(PlannerClientConfig s, RoadPreviewResult preview, float x, float y, float end, bool free)
    {
        var g = _g;
        var mats = preview.Materials;
        // What is missing and can't be crafted either is what the shopping list has.
        var collect = !free && mats.Any(m => !m.Enough && !m.CanCraftMissing);
        if (collect) end -= GameLook.RowHeight + 6;
        var shortOf = 0;
        foreach (var m in mats)
            if (!m.Enough) shortOf++;
        g.Heading("Materials", x, y, RightW, free ? "Free in Creative" : shortOf > 0 ? $"{shortOf} short" : "All in stock",
            free || shortOf == 0 ? GameLook.Ok : preview.AllAffordable ? GameLook.Warn : GameLook.Bad);
        g.Text("Name", x + 6, y + 26, 16, GameLook.Muted);
        // In Creative nothing is needed, and the server doesn't count it.
        if (!free) g.Text("Need", x + 224, y + 26, 16, GameLook.Muted, align: 1);
        if (!free)
        {
            g.Icon(Icon.Bag, x + 252, y + 26, 19, GameLook.Muted);
            g.Icon(Icon.Chest, x + 292, y + 26, 19, GameLook.Muted);
            g.Icon(Icon.House, x + 330, y + 26, 19, GameLook.Muted);
            g.Text("Have", x + 386, y + 26, 16, GameLook.Muted, align: 1);
        }
        y += 40;
        g.Line(x, y, RightW, GameLook.Rule);
        y += 1;

        const float rowH = 32, noteH = 27;
        var need = 0f;
        foreach (var m in mats) need += rowH + (!free && !m.Enough ? noteH : 0);
        var room = Math.Max(rowH * 2, end - y);
        var listH = Math.Min(need, room);
        var top = g.BeginScroll("R.materials", x, y, RightW, listH);
        var scrolls = need > room;
        var ry = top;
        foreach (var m in mats)
        {
            var bad = !free && !m.Enough;
            var h = rowH + (bad ? noteH : 0);
            var rowW = RightW - (scrolls ? 14 : 0);
            g.Hit($"R.material.{m.MaterialId}", x, ry, rowW, h);
            g.Tooltip(ResolveMaterialName(m.MaterialId), beside: true);
            if (g.InView(ry, h)) DrawMaterialRow(m, x, ry, rowW, h, free);
            ry += h;
        }
        g.EndScroll(ry);
        y += listH;
        if (!collect) return y;

        y += 6;
        var pinned = s is { ShowShoppingList: true, PinShoppingList: true };
        if (SwitchedRow("R.pin", x, ref y, RightW, Icon.Pin, "Pin Shopping List", pinned, "Keeps the list on your screen without the hammer in your hand"))
            Flip(pinned, v =>
            {
                s.PinShoppingList = v;
                if (v) s.ShowShoppingList = true;
            });
        return y;
    }

    private void DrawMaterialRow(MaterialCostLine m, float x, float y, float w, float h, bool free)
    {
        var g = _g;
        var bad = !free && !m.Enough;
        var cy = y + 16;
        if (bad)
        {
            g.Rect(x, y, w, h, GameLook.Bad.WithAlpha(46));
            g.Rect(x, y, 3, h, GameLook.Bad);
        }
        g.ItemIcon(m.ItemId, x + 18, cy, 25);
        g.Text(ResolveMaterialName(m.MaterialId), x + 36, cy, 16.5f, GameLook.Ink, maxW: free ? w - 42 : 146);
        if (free) return;
        g.Text($"{m.ItemsNeeded:N0}", x + 224, cy, 17, GameLook.Ink, bold: true, align: 1);
        void Stock(int n, float at) => g.Text(n > 0 ? $"{n:N0}" : "-", x + at, cy, 16, GameLook.Sub, align: 1);
        Stock(m.ItemsInBag, 262);
        Stock(m.ItemsInBaseChests, 302);
        Stock(m.ItemsInOtherBases, 340);
        g.Text($"{m.Have:N0}", x + w - 6, cy, 17, bad ? GameLook.Bad : GameLook.Ok, bold: true, align: 1);
        if (!bad) return;
        var note = m.CraftSummary.Length > 0 ? m.CraftSummary : $"{m.ItemsNeeded - m.Have:N0} short";
        var color = m.CanCraftMissing ? GameLook.Ok : GameLook.Bad;
        g.Icon(m.CanCraftMissing ? Icon.Craft : Icon.Info, x + 21, y + 43, 18, color);
        g.Text(note, x + 37, y + 43, 16, color, maxW: w - 43);
    }

    private float LastBuildHeight() =>
        _lastBuild is { } last ? 22 + _g.WrappedHeight(last.Message, RightW - 29, 17) + 24 : 0;

    private void DrawLastBuild(float x, float y)
    {
        if (_lastBuild is not { } last) return;
        _g.Heading("Last build", x, y, RightW);
        var color = last.Ok ? GameLook.Ok : GameLook.Bad;
        _g.Icon(last.Ok ? Icon.Check : Icon.Warnt, x + 10, y + 30, 19, color);
        _g.Wrapped(last.Message, x + 29, y + 19, RightW - 29, 17, color);
    }

    private string BuildLabel(int total, int changed)
    {
        if (_building) return changed > 0 ? "Rebuilding..." : "Working...";
        if (IsOnlyUntouchedBuiltEdit() && !_chains.Any(IsPartBuilt)) return "Nothing to rebuild";
        var verb = changed > 0 ? "Rebuild" : "Build";
        if (StageNow() is { } stage) return $"{verb} {StageLabel(stage)}";
        if (WillCraftOnBuild()) return $"Craft & {verb}";
        if (changed == 0 && BuiltInWords().Length > 0) return "Build the Rest";
        if (total != 1) return total == 0 ? "Build" : $"{verb} Plan";
        foreach (var pc in _chains)
            if (pc.Chain.Points.Count >= 2) return $"{verb} {ToolNoun(ToolOf(pc.Profile))}";
        return $"{verb} Plot";
    }

    private void DrawMapOptions(PlannerClientConfig s, float x)
    {
        var g = _g;
        var map = _map;
        var view = Math.Clamp(s.MapInfoView, 0, 3);
        g.Heading("Info view", x, 163, RightW);
        for (var i = 0; i < 4; i++)
        {
            var on = view == i;
            float cx = x + i % 2 * 201, cy = 187 + i / 2 * 118;
            const float cw = 191, ch = 109;
            var hit = g.Hit($"R.view.{i}", cx, cy, cw, ch);
            g.Rect(cx, cy, cw, ch, GameLook.Dark);
            g.Piece(ViewPictures[i], cx, cy, cw, 79, on || hit.Hovered ? Color.White : new Color(190, 190, 190));
            g.Icon(ViewIcons[i], cx + 19, cy + 94, 20, GameLook.Caption);
            g.Text(ViewNames[i], cx + 36, cy + 93, 16.5f, on ? GameLook.Ink : GameLook.Sub, bold: true);
            if (on) g.Icon(Icon.Check, cx + cw - 18, cy + 94, 18, GameLook.Ink);
            g.Outline(cx, cy, cw, ch, on ? GameLook.SelBar : GameLook.Edge, on ? 2 : 1);
            if (hit.Focused) g.FocusRing(cx, cy, cw, ch);
            if (hit.Clicked) SetInfoView(s, i);
        }

        var y = DrawViewLegend(s, view, map, x, 428) + 30;
        g.Heading("Show on map", x, y, RightW);
        y += 13;
        CountMarkers(map);
        for (var i = 0; i < LayerCount; i++)
        {
            var (icon, name, tip, count, on) = Layer(s, i);
            if (g.SwitchRow($"R.layer.{i}", x, y, RightW, icon, name, on, count >= 0 ? $"{count}" : "", dimOff: true)) FlipLayer(s, i);
            g.Tooltip(tip, title: name);
            y += GameLook.RowHeight;
        }

        if (_terrainMode)
        {
            if (g.SwitchRow("R.cut", x, y, RightW, Icon.Edge, "Cross-section", s.ShowGroundCut, dimOff: true)) Flip(s.ShowGroundCut, v => s.ShowGroundCut = v);
            g.Tooltip("The ground cut through at the pointer, as it is and as planned", title: "Cross-section");
            y += GameLook.RowHeight;
        }

        var foot = _bottom - 67;
        if (s.ShowLandmarks && y + 118 < foot)
        {
            y += 30;
            g.Heading("Landmark key", x, y, RightW);
            y += 36;
            void Mark(float kx, float ky, ArtPiece icon, MapMarkerKind kind, string name)
            {
                g.Icon(icon, kx + 11, ky, 22, MarkerAccentColor(kind));
                g.Text(name, kx + 31, ky, 17.5f, GameLook.Ink);
            }
            Mark(x, y, Icon.Flame, MapMarkerKind.Altar, "Flame Altar");
            Mark(x + 204, y, Icon.Bench, MapMarkerKind.Station, "Workstation");
            Mark(x, y + 36, Icon.Chest, MapMarkerKind.Storage, "Storage Chest");
            Mark(x + 204, y + 36, Icon.Bed, MapMarkerKind.Bed, "Bed, Feeder");
        }
        if (g.Button("R.refresh", x, foot, RightW, 44, _scanning ? "Looking at the base..." : "Refresh map", icon: Icon.Refresh, key: "R", enabled: !_scanning))
            RequestFreshMap();
    }

    private float DrawViewLegend(PlannerClientConfig s, int view, DecodedMap? map, float x, float y)
    {
        var g = _g;
        void Swatch(float at, float cy, Color color, string label)
        {
            g.Box(x + at, cy - 7, 14, 14, color, GameLook.Edge);
            g.Text(label, x + at + 22, cy, 16.5f, GameLook.Ink);
        }
        switch ((MapInfoView)view)
        {
            case MapInfoView.Slope:
                Swatch(0, y + 9, new Color(74, 178, 96), "Flat");
                Swatch(131, y + 9, new Color(224, 178, 68), "Sloping");
                Swatch(262, y + 9, new Color(216, 76, 68), "Steep");
                g.Text("Under 10% is easy to build on, over 25% is a cliff", x, y + 35, 16, GameLook.Muted, maxW: RightW);
                return y + 46;
            case MapInfoView.Resources:
                Swatch(0, y + 9, new Color(248, 184, 54), "Ores and clay");
                Swatch(204, y + 9, new Color(118, 214, 88), "Fertile soil");
                Swatch(0, y + 35, new Color(68, 232, 244), "Luminous");
                Swatch(204, y + 35, new Color(246, 96, 42), "Lava");
                return y + 46;
            case MapInfoView.Elevation when map is not null:
            {
                var (low, high) = ActiveElevationRange(map, s);
                Color[] steps = [new(60, 126, 134), new(142, 186, 98), new(212, 146, 86), new(236, 228, 218)];
                for (var i = 0; i < 4; i++) g.Rect(x + i * RightW / 4, y, RightW / 4 + 1, 16, steps[i]);
                g.Outline(x, y, RightW, 16, GameLook.Edge);
                y += 24;
                // The whole range in one row: from, to, and back to the base's own.
                var half = g.HasFocus("R.low") || g.HasFocus("R.high");
                g.Text("From", x, y + 18, 16.5f, half ? GameLook.Ink : GameLook.Sub);
                var from = g.Stepper("R.low", x + 47, y, 126, 36, $"{low:0} m", true, true, tip: "Where the colors begin");
                g.Text("to", x + 180, y + 18, 16.5f, half ? GameLook.Ink : GameLook.Sub);
                var to = g.Stepper("R.high", x + 201, y, 126, 36, $"{high:0} m", true, true, tip: "Where the colors end");
                if (from != 0 || to != 0) ChangeElevationRange(s, map, from, to);
                if (g.Toggle("R.auto", x + 334, y, 58, 36, Icon.Fit, "", s.ElevationRangeAuto) && !s.ElevationRangeAuto)
                {
                    s.ElevationRangeAuto = true;
                    SaveConfigLater();
                    RequestBaseMapRerender();
                }
                g.Tooltip("Uses the base's own lowest and highest ground");
                return y + 38;
            }
            default:
                g.Text("The ground's own colours, darker on slopes", x, y + 9, 16.5f, GameLook.Sub, maxW: RightW);
                g.Text("The gold line is the edge of the Flame Altar's zone", x, y + 34, 16, GameLook.Muted, maxW: RightW);
                return y + 46;
        }
    }

    /// <summary>Moves one end of the elevation colours by 2 m (Shift 5 m, Alt 1 m).</summary>
    private void ChangeElevationRange(PlannerClientConfig s, DecodedMap map, int low, int high)
    {
        var step = _g.Ui.HeldMods.HasFlag(KeyMods.Shift) ? 5f : _g.Ui.HeldMods.HasFlag(KeyMods.Alt) ? 1f : 2f;
        if (s.ElevationRangeAuto)
        {
            s.ElevationMinMetres = MathF.Floor(map.MinElevMetres);
            s.ElevationMaxMetres = MathF.Max(s.ElevationMinMetres + 2f, MathF.Ceiling(map.MaxElevMetres));
            s.ElevationRangeAuto = false;
        }
        var nextMin = s.ElevationMinMetres + low * step;
        var nextMax = s.ElevationMaxMetres + high * step;
        if (nextMax < nextMin + 1f)
        {
            if (low != 0) nextMin = nextMax - 1f;
            else nextMax = nextMin + 1f;
        }
        s.ElevationMinMetres = Math.Clamp(nextMin, map.MinElevMetres - 20f, map.MaxElevMetres + 20f);
        s.ElevationMaxMetres = Math.Clamp(nextMax, s.ElevationMinMetres + 1f, map.MaxElevMetres + 40f);
        SaveConfigLater();
        RequestBaseMapRerender();
    }

    // ---- what the map shows ----

    private const int LayerCount = 7;
    private DecodedMap? _countedMap;
    private int _trees, _landmarks, _crops, _rocks;

    private void CountMarkers(DecodedMap? map)
    {
        if (ReferenceEquals(map, _countedMap)) return;
        _countedMap = map;
        _trees = _landmarks = _crops = _rocks = 0;
        if (map is null) return;
        foreach (var m in map.Snapshot.Markers)
        {
            if (m.Kind is MapMarkerKind.Tree or MapMarkerKind.Sapling) _trees++;
            else if (m.Kind is MapMarkerKind.Altar or MapMarkerKind.Station or MapMarkerKind.Storage or MapMarkerKind.Bed) _landmarks++;
            else if (m.Kind == MapMarkerKind.Crop) _crops++;
            else if (m.Kind == MapMarkerKind.Obstacle) _rocks++;
        }
    }

    private (ArtPiece Icon, string Name, string Tip, int Count, bool On) Layer(PlannerClientConfig s, int i) => i switch
    {
        0 => (Icon.Network, "Network", "What you have built. The Select tool changes it.", _networkItems.Count, s.ShowNetwork),
        1 => (Icon.Names, "Names", "The names you gave in the Select tool's right-click list", Named().Count(), s.ShowNames),
        2 => (Icon.Trees, "Trees", "Trees and saplings", _trees, s.ShowTrees),
        3 => (Icon.Landmarks, "Landmarks", "Flame Altar, workstations, chests, beds and feeders", _landmarks, s.ShowLandmarks),
        4 => (Icon.Crops, "Crops", "What you have planted", _crops, s.ShowCrops),
        5 => (Icon.Rocks, "Rocks and Ruins", "Boulders, giant mushrooms, ruined trees and crystals", _rocks, s.ShowObstacles),
        _ => (Icon.Hazards, "Hazards", "Lava and Shroud lava", -1, s.ShowHazards),
    };

    private void FlipLayer(PlannerClientConfig s, int i)
    {
        switch (i)
        {
            case 0: s.ShowNetwork = !s.ShowNetwork; break;
            case 1: s.ShowNames = !s.ShowNames; break;
            case 2: s.ShowTrees = !s.ShowTrees; break;
            case 3: s.ShowLandmarks = !s.ShowLandmarks; break;
            case 4: s.ShowCrops = !s.ShowCrops; break;
            case 5: s.ShowObstacles = !s.ShowObstacles; break;
            default:
                s.ShowHazards = !s.ShowHazards;
                RequestBaseMapRerender();
                break;
        }
        SaveConfigLater();
    }

    // ---- over the map ----

    /// <summary>Compass, layer buttons, the 3D camera's box and the message of the last action.</summary>
    private void DrawMapControls(PlannerClientConfig s, float x, float y, float w, float h, bool view3D)
    {
        var g = _g;
        var right = x + w;

        // Compass. In 3D the N turns with the camera, and a click turns the camera north again.
        float cx = right - 48, cy = y + 44;
        CoverMap(cx - 32, y + 4, 64, 72);
        if (view3D)
        {
            var hit = g.Hit("M.north", cx - 30, cy - 30, 60, 60);
            g.Tooltip("Turn the camera north");
            g.Rect(cx - 30, cy - 30, 60, 60, GameLook.Tip.WithAlpha(hit.Hovered ? (byte)255 : (byte)214), 30);
            var yaw = (float)_cam3D.YawRadians;
            float nx = -MathF.Sin(yaw), ny = -MathF.Cos(yaw);
            for (var i = -3; i <= 3; i++)
            {
                var d = i * 4.2f;
                var size = 7 - Math.Abs(i) * 1.2f;
                g.Piece(ArtSheet.Diamond, cx + nx * d - size / 2, cy + ny * d - size / 2, size, size, i > 0 ? GameLook.Trim : GameLook.Sub);
            }
            g.Text("N", cx + nx * 21, cy + ny * 21 - 1, 14, GameLook.Ink, bold: true, align: 0.5f);
            if (hit.Clicked) _cam3D.ResetNorth();
        }
        else
        {
            g.Piece(ArtSheet.Compass, cx - 21, cy - 21, 42, 42);
            g.Text("N", cx, y + 17, 14, GameLook.Ink, bold: true, align: 0.5f);
        }

        // The same layers as in Map Options, one click away.
        const float stripW = 64;
        float sx = right - 16 - stripW, sy = y + 82;
        // Closer together where the map is low.
        var each = Math.Clamp(MathF.Floor((y + h - 9 - sy - 36) / LayerCount), 50, 56);
        var stripH = 36 + LayerCount * each;
        if (sy + stripH < y + h - 8)
        {
            CoverMap(sx, sy, stripW, stripH);
            g.Box(sx, sy, stripW, stripH, GameLook.Tip.WithAlpha(224), GameLook.Edge);
            g.Icon(Icon.Layers, sx + stripW / 2, sy + 18, 21, GameLook.Caption);
            CountMarkers(_map);
            for (var i = 0; i < LayerCount; i++)
            {
                var (icon, name, _, count, on) = Layer(s, i);
                float bx = sx + 8, by = sy + 34 + i * each;
                var hit = g.Hit($"M.layer.{i}", bx, by, 48, 50);
                g.Tooltip(on ? $"Hide {name}" : $"Show {name}", beside: true);
                g.Rect(bx, by, 48, 50, hit.Hovered ? GameLook.On : on ? GameLook.Panel : GameLook.Field);
                g.Outline(bx, by, 48, 50, GameLook.FieldEdge);
                if (on) g.Rect(bx, by + 47, 48, 3, GameLook.TabRule);
                g.Icon(icon, bx + 24, by + 20, 25, on ? GameLook.Ink : GameLook.Muted.WithAlpha(130));
                if (count >= 0)
                {
                    var cw = g.Measure($"{count}", 14, bold: true) + 8;
                    g.Rect(bx + 47 - cw, by + 29, cw, 17, GameLook.Bar);
                    g.Text($"{count}", bx + 47 - cw / 2, by + 37, 14, on ? GameLook.Ink : GameLook.Muted, bold: true, align: 0.5f);
                }
                if (hit.Focused) g.FocusRing(bx, by, 48, 50);
                if (hit.Clicked) FlipLayer(s, i);
            }
        }

        var noteLeft = x + 14;
        if (view3D)
        {
            string[] tilts = ["Top-Down", "Angled"];
            ArtPiece[] icons = [Icon.Topdown, Icon.Angled];
            var top = _cam3D.PitchDegrees > 74.0;
            var info = $"{_cam3D.DistanceMetres:0} m, {_cam3D.PitchDegrees:0}\u00b0";
            var tw = g.SegmentWidth(tilts, icons);
            var bw = tw + 118;
            CoverMap(x + 14, y + 14, bw, 52);
            g.Box(x + 14, y + 14, bw, 52, GameLook.Tip.WithAlpha(236), GameLook.Edge);
            if (g.Segment("M.tilt", x + 22, y + 22, 36, tilts, top ? 0 : 1, icons, tip: g.Pad ? "The right stick turns the camera" : "Switch between the two. Hold the mouse wheel to turn the camera.", tipKey: "Q") >= 0) _cam3D.ToggleTopDownTilt();
            g.Text(info, x + 22 + tw + 14, y + 39, 17, GameLook.Ink);
            noteLeft += bw + 12;
        }

        if (TerrainBarShown && s.ShowGroundCut)
        {
            float top = y + (view3D ? 78 : 14), wide = Math.Min(330, w * 0.32f);
            CoverMap(x + 14, top, wide, 124);
            DrawGroundCut(s, x + 14, top, wide, 124);
            if (!view3D) noteLeft += wide + 12;
        }

        if (_actionFeedback is { Length: > 0 } message && (_building || Environment.TickCount64 < _actionFeedbackUntilMs))
        {
            var noteRight = sx - 14;
            var most = Math.Min(560, noteRight - noteLeft);
            if (most > 160)
            {
                var accent = _building ? GameLook.Info : _actionFeedbackError ? GameLook.Bad : GameLook.Ok;
                var tw = Math.Min(g.Measure(message, 18) + 2, most - 58);
                var th = g.WrappedHeight(message, tw, 18);
                var bh = Math.Max(44, th + 20);
                var bw = tw + 58;
                float bx = noteRight - bw, by = y + 16;
                g.Note(bx, by, bw, bh);
                g.Rect(bx, by, 4, bh, accent);
                g.Icon(_building ? Icon.Hammer : _actionFeedbackError ? Icon.Warnt : Icon.Check, bx + 24, by + bh / 2, 21, accent);
                g.Wrapped(message, bx + 43, by + (bh - th) / 2, tw + 2, 18, GameLook.Ink);
            }
        }
    }

    /// <summary>What to do first, while nothing is planned.</summary>
    private void DrawStartHint(PlannerClientConfig s, float x, float y, float w, float h)
    {
        if (_chains.Count > 0 || _plots.Count > 0 || _activePlotPoints.Count > 0 || _building || _map is null || IsChoosing || _terrainMode) return;
        var g = _g;
        var (first, then) = _tool == PlannerTool.Plots
            ? s.PolygonPlots
                ? ("Click each corner of the plot", "Click the first corner again, or right-click, to close it.")
                : ("Click one corner of the plot, then the opposite one", "Hold Shift for a square.")
            : ($"Click the map to start a {ToolNoun(_tool).ToLowerInvariant()}",
                s.CurvedRoads ? "Then click where it bends, and where it ends. Right-click to finish." : "Click again for each point. Right-click to finish.");
        if (g.Pad && _tool == PlannerTool.Plots && !s.PolygonPlots) then = "Move with the left stick.";
        (first, then) = (Tell(first), Tell(then));
        if (_networkItems.Count > 0 && s.ShowNetwork) then += g.Pad ? " Select changes built ones." : " Alt-click a built one to change it.";
        var tw = Math.Max(g.Measure(first, 20, bold: true), g.Measure(then, 17));
        var bw = Math.Min(tw + 86, w - 40);
        float bx = x + (w - bw) / 2, by = y + h - 92;
        // Out of the way when the player points at what is under it.
        if (PointerIn(bx - 30, by - 30, bw + 60, 102)) return;
        g.Note(bx, by, bw, 72);
        g.Icon(Icon.Pointer, bx + 32, by + 36, 30, ToolColors[(int)_tool]);
        g.Text(first, bx + 62, by + 25, 20, GameLook.Ink, bold: true, maxW: bw - 74);
        g.Text(then, bx + 62, by + 50, 17, GameLook.Sub, maxW: bw - 74);
    }

    /// <summary>The road, canal, bridge or plot under the pointer: what it is and how it looks cut across.</summary>
    private void DrawHoverCard(float x, float y, float w, float h)
    {
        if (IsDraggingHandle || _layerMenu is not null || (PadOnMap ? _padAt : PointerOf(_g.Ui)) is not { } p) return;
        if (ShapesGround)
        {
            DrawBrushTag(x, y, w, h);
            return;
        }
        if (_pickingLevel)
        {
            if (_levelAt is var (levelX, levelZ)) DrawTag(p, PickLevelTag(levelX, levelZ), x, y, w, h);
            return;
        }
        // On a point or a gate the pointer is there to move that.
        if (_hoverKind is not (DragKind.None or DragKind.PlotMove)) return;
        var moves = IsChoosing && _hoverKind == DragKind.PlotMove && _hoverChainIdx < _plots.Count ? Tell($"Drag to move {ItemName(_plots[_hoverChainIdx])}") : "";
        // What a click selects. Clicks go through what is locked, so that shows only where there is nothing else.
        var locked = _next is null && _under.Count > 0 && OpenUnder().Count == 0;
        if ((_next ?? (locked ? _under[0] : null)) is not { } layer || ItemOf(layer) is not { } item)
        {
            DrawTag(p, moves, x, y, w, h);
            return;
        }
        var part = layer.Planned is null ? (item as PlannedChain)?.Reach ?? 0 : BuiltPart(item);
        var partWords = item is PlannedChain line ? PartInWords(line, part) : null;
        var built = layer.Planned is null || ReplacingId(item) != 0;
        var open = OpenUnder();
        var act = locked ? _g.Pad ? "Press Y to unlock it" : "Right-click to unlock it"
            : Tell(open.FindIndex(l => l == layer) > open.FindIndex(IsSelected) && open.Exists(IsSelected) ? "Click again to select it"
                : layer.Planned is null && partWords is not null ? "Click to build the rest" : "Click to select it");

        var g = _g;
        var tool = ToolOf(item);
        var road = (item as PlannedChain)?.Profile;
        var plot = (item as PlannedPlot)?.Profile;
        var style = (item as PlannedChain)?.StyleName ?? (item as PlannedPlot)?.Label ?? "";
        const float cw = 268;
        var ch = moves.Length > 0 ? 206 : 184;
        float cx = p.X / g.K + 20, cy = p.Y / g.K + 20;
        if (cx + cw > x + w - 8) cx = p.X / g.K - cw - 16;
        if (cy + ch > y + h - 8) cy = p.Y / g.K - ch - 16;
        cx = Math.Max(cx, x + 8);
        cy = Math.Max(cy, y + 8);
        g.Note(cx, cy, cw, ch);
        g.Icon(ToolIcons[(int)tool], cx + 22, cy + 21, 21, ToolColors[(int)tool]);
        var state = locked ? "Locked" : partWords is not null ? $"{partWords} built" : built ? "Built" : "Planned";
        g.Text(ItemName(item), cx + 40, cy + 21, 18, GameLook.Ink, bold: true, maxW: cw - 60 - g.Measure(state, 16));
        g.Text(state, cx + cw - 12, cy + 21, 16, built && !locked && partWords is null ? GameLook.Ok : GameLook.Gold, align: 1);
        DrawCutaway(cx + 11, cy + 40, cw - 22, 84, road, plot, lift: item is PlannedChain raised ? raised.HeightCells : 0);
        g.Outline(cx + 11, cy + 40, cw - 22, 84, GameLook.Divider);
        g.Text(style, cx + 12, cy + 141, 17, GameLook.Ink, maxW: cw - 24);
        g.Text(act, cx + 12, cy + 165, 15.5f, GameLook.Sub);
        g.Text(moves, cx + 12, cy + 187, 15.5f, GameLook.Sub, maxW: cw - 24);
        g.Text(road is not null ? $"{road.TotalWidthMetres:0.#} m across" : "", cx + cw - 12, cy + 165, 15.5f, GameLook.Muted, align: 1);
    }

    private const float RulerTop = 24, RulerLeft = 42;
    private static readonly int[] RulerSteps = [1, 2, 5, 10, 20, 50, 100, 200];

    /// <summary>Metres from the map's west and south edges, along its top and left. All but the units in pixels.</summary>
    private void DrawRulers(DecodedMap map, float areaX, float areaY, float areaW, float areaH, in MapFrame f, Vector2? at)
    {
        var g = _g;
        var k = g.K;
        g.Rect(areaX, areaY, areaW, RulerTop, GameLook.Bar);
        g.Rect(areaX, areaY + RulerTop, RulerLeft, areaH - RulerTop, GameLook.Bar);
        g.Line(areaX + RulerLeft, areaY + RulerTop - 1, areaW - RulerLeft, GameLook.Edge);
        g.Rect(areaX + RulerLeft - 1, areaY + RulerTop, 1, areaH - RulerTop, GameLook.Edge);

        float acrossM = map.Width * 0.5f, upM = map.Depth * 0.5f;
        var perM = f.W / k / ((f.U1 - f.U0) * acrossM);
        var step = RulerSteps[^1];
        foreach (var candidate in RulerSteps)
        {
            if (candidate * perM < 62) continue;
            step = candidate;
            break;
        }
        var minor = step is 1 ? 0.5f : step is 2 or 20 or 200 ? step / 4f : step / 5f;

        float left = f.X / k, top = f.Y / k, wide = f.W / k, high = f.H / k;
        float m0 = f.U0 * acrossM, m1 = f.U1 * acrossM;
        for (var i = (int)MathF.Ceiling(m0 / minor); i * minor <= m1 + 0.001f; i++)
        {
            var m = i * minor;
            var tx = left + (m - m0) * perM;
            var major = MathF.Abs(m / step - MathF.Round(m / step)) < 0.01f;
            g.Rect(tx, areaY + RulerTop - (major ? 9 : 5), 1, major ? 9 : 5, major ? GameLook.Caption : GameLook.Rule);
            if (major && tx > areaX + RulerLeft + 8 && tx < areaX + areaW - 30)
                g.Text($"{m:0}", tx + 4, areaY + 9, 13, GameLook.Muted);
        }
        float s0 = (1 - f.V1) * upM, s1 = (1 - f.V0) * upM;
        for (var i = (int)MathF.Ceiling(s0 / minor); i * minor <= s1 + 0.001f; i++)
        {
            var m = i * minor;
            var ty = top + high - (m - s0) * perM;
            var major = MathF.Abs(m / step - MathF.Round(m / step)) < 0.01f;
            g.Rect(areaX + RulerLeft - (major ? 9 : 5), ty, major ? 9 : 5, 1, major ? GameLook.Caption : GameLook.Rule);
            if (major && ty > areaY + RulerTop + 8 && ty < areaY + areaH - 7)
                g.Text($"{m:0}", areaX + RulerLeft - 12, ty, 13, GameLook.Muted, align: 1);
        }
        g.Text("m", areaX + RulerLeft / 2, areaY + RulerTop / 2, 13, GameLook.Muted, align: 0.5f);

        if (at is not { } p) return;
        float px = p.X / k, py = p.Y / k;
        if (px >= left && px <= left + wide) g.Rect(px - 1.5f, areaY, 3, RulerTop - 1, GameLook.Gold);
        if (py >= top && py <= top + high) g.Rect(areaX, py - 1.5f, RulerLeft - 1, 3, GameLook.Gold);
    }

    /// <summary>What is under the pointer, in a bar under the map.</summary>
    private void DrawReadout(PlannerClientConfig s, float x, float y, float w, DecodedMap? map, (int X, int Z)? cell)
    {
        var g = _g;
        g.Rect(x, y, w, 46, GameLook.Bar);
        g.Line(x, y, w, GameLook.Edge);

        string position = "-", height = "-", surface = "-", near = "-";
        Color surfaceColor = GameLook.Sub, nearColor = GameLook.Sub;
        if (map is not null && cell is { } c && map.TrySample(c.X, c.Z, out var elevation, out var material, out var flags))
        {
            position = $"{c.X * 0.5f:0.#} m, {c.Z * 0.5f:0.#} m";
            height = $"{elevation:0.0} m";
            var name = ResolveMaterialName(material);
            surface = flags.HasFlag(TopoFlags.Water) ? "Water" : flags.HasFlag(TopoFlags.Building) ? $"Building, {name}" : name;
            surfaceColor = flags.HasFlag(TopoFlags.Water) ? GameLook.Info : flags.HasFlag(TopoFlags.Building) ? GameLook.Warn : GameLook.Ink;
            if (NearestMarker(s, map, c.X + map.Snapshot.OriginCellX, c.Z + map.Snapshot.OriginCellZ) is { } marker)
            {
                near = marker.Name;
                nearColor = MarkerAccentColor(marker.Kind);
            }
        }

        // With a brush in hand it's about the ground, not about what is near.
        var ground = _terrainMode ? GroundUnder(_brushAt) : null;
        if (ground is var (now, before, _))
        {
            height = HeightText(now);
            near = HeightText(before);
            nearColor = MathF.Abs(now - before) > TopoRenderer.ShownChange ? GameLook.Ink : GameLook.Sub;
        }
        else if (_terrainMode)
        {
            (near, nearColor) = ("-", GameLook.Sub);
        }

        DrawBuildLevel(s, x + w - LevelW, y, map is not null && !_building);
        w -= LevelW;
        // Fixed places, so nothing jumps while the pointer moves.
        void Cell(float from, float to, string label, string value, Color color)
        {
            var at = x + 18 + (w - 36) * from;
            var lw = g.Text(label, at, y + 22, 16, GameLook.Muted) + 8;
            g.Text(value, at + lw, y + 22, 17.5f, color, maxW: (w - 36) * (to - from) - lw - 12);
        }
        var narrow = w < 640; // no room for all of it
        var (a, b, c1) = narrow ? (0.38f, 0.66f, 1f) : (0.28f, 0.49f, 0.76f);
        Cell(0, a, "Position", position, position == "-" ? GameLook.Sub : GameLook.Ink);
        Cell(a, b, "Elevation", height, height == "-" ? GameLook.Sub : GameLook.Ink);
        Cell(b, c1, "Surface", surface, surfaceColor);
        if (!narrow) Cell(c1, 1f, _terrainMode ? "Before" : "Nearby", near, nearColor);
    }

    /// <summary>The marker within about a metre; landmarks win over trees.</summary>
    private static MapMarker? NearestMarker(PlannerClientConfig s, DecodedMap map, int cellX, int cellZ)
    {
        MapMarker? best = null;
        var bestScore = int.MaxValue;
        foreach (var m in map.Snapshot.Markers)
        {
            if (!IsMarkerVisible(s, m.Kind)) continue;
            int dx = m.CellX - cellX, dz = m.CellZ - cellZ;
            var far = dx * dx + dz * dz;
            if (far > 5) continue;
            var score = far * 10 + (m.Kind == MapMarkerKind.Altar ? 0 : m.IsLandmark ? 2 : 5);
            if (score >= bestScore) continue;
            bestScore = score;
            best = m;
        }
        return best;
    }

    // ---- key hints ----

    private string DoingNow(PlannerClientConfig s)
    {
        if (_building) return _actionFeedback ?? "Working...";
        if (_tab != PlannerTab.Map && Environment.TickCount64 - _partNoteAt < 4000) return _partNote;
        if (_tab != PlannerTab.Map)
            return _edited is { } changing ? $"Changes here go to {ItemName(changing)}" : _tab == PlannerTab.Interior ? "What lies inside new plots" : $"The style for new {ToolNames[(int)_tool].ToLowerInvariant()}";
        if (_pickingLevel) return "Click the ground, or a road, canal, bridge or plot, to build at its elevation";
        if (_terrainMode) return TerrainDoing(s);
        if (_edited is { } item) return IsDraggingHandle ? $"Moving a point of {ItemName(item)}" : $"Editing {ItemName(item)}";
        if (IsChoosing) return "Click a road, canal, bridge or plot to select it";
        if (_tool == PlannerTool.Plots)
        {
            var plot = NextItemName(PlannerTool.Plots);
            if (_activePlotPoints.Count == 0) return $"Click the map to start {plot}";
            if (!s.PolygonPlots) return $"Click the opposite corner of {plot}";
            return _activePlotPoints.Count >= 3 ? $"Right-click to close {plot}" : $"Click the next corner of {plot}";
        }
        if (_activeChain is not { } drawing) return $"Click the map to start {NextItemName(_tool)}";
        var name = ItemName(drawing);
        if (_connectNode is not null) return $"Click to join {name} here";
        if (_pendingBend is not null) return $"Click where this bend of {name} ends";
        return s.CurvedRoads ? $"Click where {name} bends" : $"Click to add the next point of {name}";
    }

    private void DrawHints(PlannerClientConfig s, bool gamepad)
    {
        var g = _g;
        var y = _h - 46;
        g.Rect(0, y, _w, 46, GameLook.Bar);
        g.Line(0, y, _w, GameLook.Edge);
        var cy = y + 23;
        var doing = Tell(DoingNow(s));
        var used = g.Text(doing, 24, cy, 17, GameLook.Sub, maxW: _w * 0.4f);

        var hints = gamepad ? PadHintsNow() : KeyHintsNow(s);
        const float gap = 20;
        float Width(Hint t)
        {
            var w = g.Measure(t.Label, 16.5f) + 7;
            if (t.Mouse is not null) return w + 20;
            if (gamepad) return w + g.KeyCap("", t.Pad, 0, 0, 25, draw: false) + (t.Also is null ? 0 : g.KeyCap("", t.Also, 0, 0, 25, draw: false) + 4);
            foreach (var key in t.Keys) w += g.KeyCap(key, null, 0, 0, 25, draw: false) + 4;
            return w - 4;
        }
        var total = -gap;
        foreach (var t in hints) total += Width(t) + gap;
        while (hints.Count > 1 && total > _w - 24 - 24 - used - 40)
        {
            // Too many for this screen: the least needed goes first.
            var worst = 0;
            for (var i = 1; i < hints.Count; i++)
                if (hints[i].Rank > hints[worst].Rank) worst = i;
            total -= Width(hints[worst]) + gap;
            hints.RemoveAt(worst);
        }

        var x = _w - 24 - total;
        foreach (var t in hints)
        {
            if (t.Mouse is { } mouse)
            {
                PlannerIcons.Draw(g.Ui, mouse, x * g.K, (cy - 13) * g.K, 20.8f * g.K, 26 * g.K, GameLook.Key);
                x += 20;
            }
            else if (gamepad)
            {
                x += g.KeyCap("", t.Pad, x, cy, 25);
                if (t.Also is not null) x += g.KeyCap("", t.Also, x + 4, cy, 25) + 4;
            }
            else
            {
                foreach (var key in t.Keys) x += g.KeyCap(key, null, x, cy, 25) + 4;
                x -= 4;
            }
            x += 7;
            x += g.Text(t.Label, x, cy, 16.5f, GameLook.Ink) + gap;
        }
    }

    private Hint CloseHint() => new(null, MenuKey is { Length: > 0 } key ? ["Esc", .. key.Split('+')] : ["Esc"], null, "Close", 0);

    private List<Hint> KeyHintsNow(PlannerClientConfig s)
    {
        static Hint Key(string key, string label, int rank) => new(null, [key], null, label, rank);
        Hint Mouse(UiImage? icon, string label, int rank) => new(icon, icon is null ? ["Mouse"] : [], null, label, rank);
        if (_tab == PlannerTab.Interior)
            return
            [
                Mouse(_icons.MouseLeft, "Select, drag to move or resize", 0), Key("F", "Favorite", 5), Key("Del", "Delete piece", 2), Key("Z", "Undo", 1),
                Key("E", "Back to the map", 0), CloseHint(),
            ];
        if (_tab != PlannerTab.Map)
            return
            [
                Mouse(_icons.MouseLeft, "Drag a part or its edge", 0), Mouse(_icons.MouseRight, "Material and more, drag to move", 1), Mouse(_icons.MouseWheel, "Zoom", 4), Key("Shift", "Select more", 2), new Hint(null, ["Ctrl", "C"], null, "Copy", 3),
                .. _copied.Count > 0 ? [new Hint(null, ["Ctrl", "V"], null, "Paste", 1)] : (Hint[])[], Key("F", "Favorite", 5),
                Key("Del", "Delete part", 2), Key("Z", "Undo", 1), Key("E", NextTab == PlannerTab.Map ? "Back to the map" : "Interior", 0), CloseHint(),
            ];
        var in3D = Is3DViewActive(s);
        var drawing = _activeChain is not null || _activePlotPoints.Count > 0;
        if (_pickingLevel) return [Mouse(_icons.MouseLeft, "Take this elevation", 0), Mouse(_icons.MouseRight, "Stop, drag to pan", 1), Mouse(_icons.MouseWheel, "Zoom", 2), Key("L", "Stop", 0), CloseHint() with { Keys = ["Esc"], Label = "Stop" }];
        if (_terrainMode) return TerrainKeyHints(s, in3D);
        if (_layerMenu is not null) return [Mouse(_icons.MouseLeft, "Select", 0), Key("Esc", "Close the list", 0)];
        if (IsChoosing)
        {
            List<Hint> choosing =
            [
                Mouse(_icons.MouseLeft, IsEditing ? "Select, or move a point" : "Select", 0), Mouse(_icons.MouseRight, "List what is there, drag to pan", 1),
                Mouse(_icons.MouseWheel, in3D ? "Zoom, hold to turn" : "Zoom", 4), new Hint(null, ["W", "A", "S", "D"], null, "Pan", 8),
            ];
            if (IsEditing) choosing.Add(Key("Del", "Delete", 3));
            if (_selectMode) choosing.Add(Key("T", "Draw", 2));
            choosing.Add(Key("M", in3D ? "2D" : "3D", 5));
            choosing.Add(SizeHint(4));
            choosing.Add(Key("Space", "Build", 2));
            choosing.Add(CloseHint());
            return choosing;
        }
        var list = new List<Hint>
        {
            Mouse(_icons.MouseLeft, IsEditing ? "Move a point" : "Place", 0),
            Mouse(_icons.MouseRight, drawing ? "Finish, drag to pan" : IsEditing ? "Done, drag to pan" : "Drag to pan", 2),
            Mouse(_icons.MouseWheel, in3D ? "Zoom, hold to turn" : "Zoom", 3),
        };
        list.Add(new Hint(null, ["W", "A", "S", "D"], null, "Pan", 8));
        list.Add(Key("Shift", _tool == PlannerTool.Plots && !s.PolygonPlots ? "Square" : "Lock direction", drawing ? 1 : 7));
        if (!IsEditing || IsJustDrawn) list.Add(Key("V", _tool == PlannerTool.Plots ? "Shape" : "Straight or curved", 5));
        if (!drawing) list.Add(Key("Alt", "Select", 2));
        list.Add(Key("G", "Grid", 9));
        list.Add(Key("L", _buildLevel is null ? "Build level" : "Build level off", 7));
        if (in3D) list.Add(Key("Q", "Tilt", 6));
        list.Add(Key("M", in3D ? "2D" : "3D", 4));
        list.Add(SizeHint(3));
        if (_panelsHidden && HasPlanToUndo()) list.Add(Key("Z", CanUndoClear ? "Undo clear" : "Undo point", 2));
        else if (_panelsHidden && _undoCount > 0) list.Add(new Hint(null, ["Ctrl", "Z"], null, "Undo build", 2));
        list.Add(Key("Space", "Build", 1));
        list.Add(CloseHint());
        return list;
    }
}
