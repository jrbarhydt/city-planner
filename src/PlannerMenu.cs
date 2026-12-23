using System.Numerics;
using Kiln;

namespace CityPlanner;

internal sealed partial class PlannerMode
{
    private enum MaterialFilter : byte { Roads = 0, Blocks = 1, Terrain = 2, All = 3 }

    // Render-thread view state for the topographic map canvas.
    private float _zoom = 1f;            // 1 = fit whole base; higher = zoomed in
    private float _viewCenterX = 0.5f;   // normalized map U (0 = west, 1 = east)
    private float _viewCenterY = 0.5f;   // normalized map V (0 = north/top, 1 = south/bottom)
    private float _padCursorX = 0.5f;    // controller map cursor in normalized map U
    private float _padCursorY = 0.5f;    // controller map cursor in normalized map V
    private bool _mapFocus = true;       // controller focus: true = map canvas, false = sidebar
    private MaterialFilter _filter = MaterialFilter.Roads;
    private string _search = "";
    private bool _roadDropdownOpen;

    // Mouse pan & click tracking on the map canvas.
    private bool _panning;
    private Vector2 _panStartPointer;
    private Vector2 _panLastPointer;
    private bool _panMoved;
    private bool _rightButtonWasDown;
    private bool _middleButtonWasDown;
    private bool _leftButtonWasDown;
    private bool _padAWasDown;

    private enum DragKind : byte { None = 0, Anchor = 1, Bend = 2, PlotCorner = 3, PlotGate = 4 }

    // Click-hold anchor & curve bend handle drag state.
    private DragKind _dragKind;
    private int _dragChainIdx = -1;
    private int _dragIndex = -1;
    private DragKind _hoverKind;
    private RoadPoint? _connectNode; // while drawing a line: the existing node under the pointer, which a click joins
    private int _hoverChainIdx = -1;
    private int _hoverIndex = -1;

    private bool IsDraggingHandle => _dragKind != DragKind.None && _dragChainIdx >= 0;

    private void CancelNodeDrag()
    {
        _dragKind = DragKind.None;
        _dragChainIdx = -1;
        _dragIndex = -1;
        _hoverKind = DragKind.None;
        _hoverChainIdx = -1;
        _hoverIndex = -1;
    }

    private static readonly float[] GridSizes = [0.5f, 1f, 2f, 4f, 8f];
    private const float MinZoom = 1f;
    private const float MaxZoom = 12f;

    // Game-matched palette.
    private static readonly Color Clear = new(0, 0, 0, 0);
    private static readonly Color PanelBg = new(24, 30, 46, 242);
    private static readonly Color CardBg = new(14, 18, 28, 185);
    private static readonly Color MapBg = new(12, 16, 24, 255);
    private static readonly Color Gold = new(226, 196, 116, 255);
    private static readonly Color GoldSoft = new(226, 196, 116, 95);
    private static readonly Color White = new(246, 244, 238, 255);
    private static readonly Color Soft = new(220, 224, 234, 160);
    private static readonly Color AccentBlue = new(96, 196, 255, 255);
    private static readonly Color CreativeGreen = new(132, 226, 112, 255);
    private static readonly Color WarnAmber = new(246, 196, 86, 255);
    private static readonly Color ErrorCoral = new(244, 108, 92, 255);
    private static readonly Color ButtonFill = new(44, 54, 78, 220);
    private static readonly Color ButtonActive = new(74, 90, 126, 245);
    private static readonly Color BuildFill = new(62, 118, 72, 235);
    private static readonly Color BuildHover = new(78, 146, 90, 248);
    private static readonly Color ButtonDisabled = new(32, 38, 54, 170);
    private static readonly Color SelectedFill = new(226, 196, 116, 55);
    private static readonly Color KeycapFill = new(234, 232, 224, 255);
    private static readonly Color KeycapShade = new(148, 144, 134, 255);
    private static readonly Color KeycapInk = new(24, 28, 38, 255);
    private static readonly Color FooterBarBg = new(14, 18, 28, 195);
    private static readonly Color FooterText = new(242, 244, 248, 245);

    private void LoadMenu()
    {
        var theme = Ui.Themes.Define("city-planner-menu", new UiThemeSpec
        {
            Base = UiStyle.Game,
            Background = 0f,
            Colors =
            {
                [UiColorSlot.Button] = Clear,
                [UiColorSlot.ButtonHovered] = Clear,
                [UiColorSlot.ButtonActive] = Clear,
                [UiColorSlot.Header] = Clear,
                [UiColorSlot.HeaderHovered] = Clear,
                [UiColorSlot.HeaderActive] = Clear,
                [UiColorSlot.Border] = Clear,
            },
        });

        _menu = Ui.Screen("City Planner", DrawMenu, new UiScreenOptions
        {
            Style = UiStyle.Game,
            Theme = theme,
            FullScreen = true,
            DimBackground = false,
            CloseOnEscape = true,
        });

        _menu.Opened += () =>
        {
            Interlocked.Exchange(ref _openedAt, Environment.TickCount64);
            Interlocked.Exchange(ref _panKeys, 0);
            _panning = false;
            _panMoved = false;
            _orbiting3D = false;
            _leftButtonWasDown = true; // ignore any click held when opening
            _padAWasDown = true;
            _buildKeyPressed = false;
            _arrowFocus = false;
            CancelNodeDrag();
            CancelCutawayDrag();
            _roadDropdownOpen = false;
            log.Info("planner menu opened");
        };

        _menu.Closed += () =>
        {
            _cam3D.Release();
            _active3DView = null;
            _cursor3D = null;
            _orbiting3D = false;
            Interlocked.Exchange(ref _panKeys, 0);
            _panning = false;
            CancelNodeDrag();
            CancelCutawayDrag();
            _roadDropdownOpen = false;
            if (_configDirty)
            {
                _configDirty = false;
                onTick(config.Save);
            }
            log.Info("planner menu closed");
        };
    }

    private void ResetViewToMap(DecodedMap map)
    {
        _zoom = 1f;
        _viewCenterX = 0.5f;
        _viewCenterY = 0.5f;
        if (map.Width > 0 && map.Depth > 0)
        {
            _padCursorX = Math.Clamp((map.Snapshot.PlayerCellX - map.Snapshot.OriginCellX + 0.5f) / map.Width, 0f, 1f);
            _padCursorY = Math.Clamp(1f - (map.Snapshot.PlayerCellZ - map.Snapshot.OriginCellZ + 0.5f) / map.Depth, 0f, 1f);
        }
        _cam3D.ResetToMap(map);
    }

    private void DrawMenu(UiDraw ui)
    {
        PumpDebouncedPreview();

        // Retire old textures only after 6 frames so Vulkan swapchain frames never sample a freed descriptor.
        while (_retiredImages.Count > 0 && _retiredImages.Peek().FreeAtFrame <= ui.FrameNumber)
            _retiredImages.Dequeue().Image.Dispose();

        // Upload any newly rendered topographic PNG on the render thread (never while actively dragging a handle).
        if (!IsDraggingHandle)
        {
            var png = Interlocked.Exchange(ref _pendingPng, null);
            if (png is not null)
            {
                var next = Ui.LoadImage(png);
                if (next is not null)
                {
                    if (_mapImage is { } prevImg)
                        _retiredImages.Enqueue((prevImg, ui.FrameNumber + 6));
                    _mapImage = next;
                }
                else log.Warn("topo render: Ui.LoadImage returned null");
            }
        }

        var gamepad = UiWidgets.Input.Device == UiInputDevice.Gamepad || PadHints.Pad;
        if (gamepad != _menuPad)
        {
            _menuPad = gamepad;
            log.Info($"menu input: {(gamepad ? "controller" : "keyboard and mouse")}");
        }

        var s = config.Value;
        var canClose = Environment.TickCount64 - Interlocked.Read(ref _openedAt) > 250;

        // Claim controller buttons used by the planner so ImGui navigation doesn't fight them.
        var padB = ui.KeyPressed(UiKey.GamepadB, claim: true);
        var padX = ui.KeyPressed(UiKey.GamepadX, claim: true);
        var padY = ui.KeyPressed(UiKey.GamepadY, claim: true);
        var padLB = ui.KeyPressed(UiKey.GamepadLB, claim: true);
        var padRB = ui.KeyPressed(UiKey.GamepadRB, claim: true);
        var padStart = ui.KeyPressed(UiKey.GamepadStart, claim: true);
        var padADown = gamepad && PadInput.Available && PadInput.Read() is { Connected: true } padState && padState.IsDown(PadButtons.A);
        var padPlace = canClose && gamepad && _mapFocus && padADown && !_padAWasDown;
        _padAWasDown = padADown;

        var buildKey = _buildKeyPressed;
        _buildKeyPressed = false;
        // A click hides the button focus again, and in 3D the arrow keys turn the camera instead of moving it.
        if (ui.ButtonHeld(UiMouseButton.Left) || Is3DViewActive(s)) _arrowFocus = false;

        var typing = UiWidgets.Input.TextActive;
        if (typing)
            Interlocked.Exchange(ref _panKeys, 0);

        if (canClose && !typing)
        {
            if (ui.KeyPressed(UiKey.Tab, claim: true))
            {
                ui.CloseScreen();
                return;
            }
            if (padB)
            {
                var finished = _activeChain is not null
                    ? FinishActiveChain()
                    : _activePlotPoints.Count > 0 && FinishActivePlot();
                if (!finished)
                {
                    ui.CloseScreen();
                    return;
                }
            }
            if (padLB) _mapFocus = !_mapFocus;
            if (padRB) CycleGridSize(s);
            if (padStart || (buildKey && !_arrowFocus && _tab == PlannerTab.Map && !IsDraggingHandle)) TriggerBuildRoad();
            if (padY || ui.KeyPressed(UiKey.G, claim: true))
            {
                s.GridEnabled = !s.GridEnabled;
                SaveConfigLater();
            }
            if (padX)
            {
                if (TotalWaypointCount() > 0) UndoLastPoint();
                else if (_undoCount > 0) TriggerUndoBuild();
                else RequestFreshMap();
            }
            if (_deleteKeyPressed)
            {
                _deleteKeyPressed = false;
                if (_tab == PlannerTab.Map && !_building && _selPlanKind != SelectedPlanKind.None)
                    DeleteSelectedPlanItem();
            }
            if (ui.KeyPressed(UiKey.R, claim: true))
                RequestFreshMap();
            if (ui.KeyPressed(UiKey.Z, claim: true) || ui.KeyPressed(UiKey.Backspace, claim: true))
                UndoLastPoint();
            if (ui.KeyPressed(UiKey.U, claim: true))
                TriggerUndoBuild();
            if (ui.KeyPressed(UiKey.C, claim: true))
                ClearRoadPlan();
            if (ui.KeyPressed(UiKey.V, claim: true))
            {
                if (_tool == PlannerTool.Plots)
                {
                    s.PolygonPlots = !s.PolygonPlots;
                    _activePlotPoints.Clear();
                }
                else
                {
                    s.CurvedRoads = !s.CurvedRoads;
                    if (!s.CurvedRoads) _pendingBend = null;
                }
                SaveConfigLater();
            }
            if (ui.KeyPressed(UiKey.O, claim: true))
            {
                s.MapOptionsOpen = !s.MapOptionsOpen;
                SaveConfigLater();
            }
            if (ui.KeyPressed(UiKey.M, claim: true) && _tab == PlannerTab.Map && BirdsEyeCamera.Available)
            {
                s.View3D = !s.View3D;
                SaveConfigLater();
                CancelNodeDrag();
            }
            if (ui.KeyPressed(UiKey.Q, claim: true) && Is3DViewActive(s))
            {
                _cam3D.ToggleTopDownTilt();
            }
            if (ui.KeyPressed(UiKey.E, claim: true))
            {
                _tab = _tab == PlannerTab.Map
                    ? _tool switch
                    {
                        PlannerTool.Canals => PlannerTab.CanalDetails,
                        PlannerTool.Bridges => PlannerTab.BridgeDetails,
                        PlannerTool.Plots => PlannerTab.PlotDetails,
                        _ => PlannerTab.RoadDetails,
                    }
                    : PlannerTab.Map;
                Interlocked.Exchange(ref _panKeys, 0);
                CancelNodeDrag();
                CancelCutawayDrag();
                _roadDropdownOpen = false;
            }
        }

        // Responsive unit based on 16:9 canvas height.
        var w = ui.Width;
        var h = ui.Height;
        var u = Math.Min(h, w / 1.78f);

        var view3D = Is3DViewActive(s);
        if (view3D && !_awaitingOpenScan && _map is { } map3D)
        {
            _cam3D.Activate(map3D);
            _cam3D.TickActive(map3D);
        }
        else
        {
            _cam3D.Release();
            _active3DView = null;
            _cursor3D = null;
        }

        var outerPad = view3D ? 0.014f * u : 0.030f * u;
        var panelW = view3D ? w - 2 * outerPad : Math.Min(w - 2 * outerPad, 1.68f * u);
        var panelX = (w - panelW) / 2f;
        var panelY = outerPad;
        var panelH = h - 2 * outerPad;

        var pad = view3D ? 0.012f * u : 0.020f * u;
        var headerH = 0.044f * u;
        var footerH = 0.040f * u;
        var creative = _state?.Creative == true;

        var bodyTop = panelY + pad * 0.75f + headerH + 0.012f * u;
        var bodyBottom = panelY + panelH - footerH - 0.010f * u;
        var bodyH = bodyBottom - bodyTop;
        var colGap = 0.012f * u;
        var sideX = panelX + pad;

        var sideW = Math.Clamp(panelW * 0.23f, 0.32f * u, 0.41f * u);
        var optW = s.MapOptionsOpen ? Math.Clamp(panelW * 0.185f, 0.265f * u, 0.33f * u) : 0.030f * u;
        var optX = panelX + panelW - pad - optW;
        var mapX = sideX + sideW + colGap;
        var mapW = Math.Max(0.30f * u, optX - colGap - mapX);

        if (!view3D)
        {
            // Dimmed screen backdrop + solid main frame for 2D Map and Details cutaway views.
            var dim = new Color(6, 10, 18, 200);
            ui.DrawRect(UiLayer.Window, 0, 0, w, h, dim, 0, 0);
            FillScreenEdge(ui, w, h, dim);
            ui.DrawRect(UiLayer.Window, panelX, panelY, panelX + panelW, panelY + panelH, PanelBg, 0.008f * u, 0);
            ui.DrawRect(UiLayer.Window, panelX, panelY, panelX + panelW, panelY + panelH, GoldSoft, 0.008f * u, 1.5f);
        }
        else
        {
            // Dark frosted outer frame covering the entire screen outside the center 3D viewport
            // (so peripheral HUD clutter and outer screen edges stay calmly framed while the 3D window is crystal-clear).
            var telemetryH = 0.036f * u;
            var vpTop = bodyTop;
            var vpBottom = bodyBottom - telemetryH - 0.008f * u;
            var vpLeft = mapX;
            var vpRight = mapX + mapW;
            var matte = new Color(8, 12, 20, 224);
            ui.DrawRect(UiLayer.Window, 0, 0, w, vpTop, matte, 0, 0);
            ui.DrawRect(UiLayer.Window, 0, vpBottom, w, h, matte, 0, 0);
            ui.DrawRect(UiLayer.Window, 0, vpTop, vpLeft, vpBottom, matte, 0, 0);
            ui.DrawRect(UiLayer.Window, vpRight, vpTop, w, vpBottom, matte, 0, 0);
            FillScreenEdge(ui, w, h, matte);

            var hudGlass = new Color(14, 18, 28, 246);
            var hdrBot = bodyTop - 0.006f * u;
            ui.DrawRect(UiLayer.Window, panelX, panelY, panelX + panelW, hdrBot, hudGlass, 0.006f * u, 0);
            ui.DrawRect(UiLayer.Window, panelX, panelY, panelX + panelW, hdrBot, GoldSoft, 0.006f * u, 1.2f);

            var ftrTop = panelY + panelH - footerH - 0.004f * u;
            ui.DrawRect(UiLayer.Window, panelX, ftrTop, panelX + panelW, panelY + panelH, hudGlass, 0.006f * u, 0);
            ui.DrawRect(UiLayer.Window, panelX, ftrTop, panelX + panelW, panelY + panelH, GoldSoft, 0.006f * u, 1.1f);
        }

        DrawHeaderBar(ui, s, panelX + pad, panelY + pad * 0.75f, panelW - 2 * pad, headerH, u, creative);

        if (_tab == PlannerTab.RoadDetails)
        {
            var detSideW = Math.Clamp(panelW * 0.29f, 0.36f * u, 0.50f * u);
            var detRightX = sideX + detSideW + colGap;
            var detRightW = panelX + panelW - pad - detRightX;
            DrawDetailsTab(ui, s, sideX, detSideW, detRightX, detRightW, bodyTop, bodyH, u, creative, DetailsKind.Road);
        }
        else if (_tab == PlannerTab.CanalDetails)
        {
            var detSideW = Math.Clamp(panelW * 0.29f, 0.36f * u, 0.50f * u);
            var detRightX = sideX + detSideW + colGap;
            var detRightW = panelX + panelW - pad - detRightX;
            DrawDetailsTab(ui, s, sideX, detSideW, detRightX, detRightW, bodyTop, bodyH, u, creative, DetailsKind.Canal);
        }
        else if (_tab == PlannerTab.BridgeDetails)
        {
            var detSideW = Math.Clamp(panelW * 0.29f, 0.36f * u, 0.50f * u);
            var detRightX = sideX + detSideW + colGap;
            var detRightW = panelX + panelW - pad - detRightX;
            DrawDetailsTab(ui, s, sideX, detSideW, detRightX, detRightW, bodyTop, bodyH, u, creative, DetailsKind.Bridge);
        }
        else if (_tab == PlannerTab.PlotDetails)
        {
            var detSideW = Math.Clamp(panelW * 0.29f, 0.36f * u, 0.50f * u);
            var detRightX = sideX + detSideW + colGap;
            var detRightW = panelX + panelW - pad - detRightX;
            DrawPlotDetailsTab(ui, s, sideX, detSideW, detRightX, detRightW, bodyTop, bodyH, u, creative);
        }
        else
        {
            if (view3D)
            {
                var sideGlass = new Color(14, 18, 28, 246);
                ui.DrawRect(UiLayer.Window, panelX, bodyTop - 4f, sideX + sideW + 8f, bodyBottom + 4f, sideGlass, 0.006f * u, 0);
                ui.DrawRect(UiLayer.Window, panelX, bodyTop - 4f, sideX + sideW + 8f, bodyBottom + 4f, GoldSoft, 0.006f * u, 1.2f);
            }

            DrawSidebar(ui, s, sideX, bodyTop, sideW, bodyH, u, gamepad, creative);
            DrawMapArea(ui, s, mapX, bodyTop, mapW, bodyH, u, gamepad, padPlace);
            DrawMapOptionsDrawer(ui, s, optX, bodyTop, optW, bodyH, u);
        }

        DrawFooter(ui, panelX + pad, panelX + panelW - pad, panelY + panelH - footerH, u, gamepad);
    }

    private void DrawHeaderBar(UiDraw ui, PlannerClientConfig s, float x, float y, float w, float h, float u, bool creative)
    {
        var right = x + w;
        var titleSz = 0.032f * u;
        float titleW;
        using (ui.Font(UiFont.GameBold))
        {
            titleW = ui.MeasureText("City Planner", titleSz).Width;
            ui.DrawText(UiLayer.Window, x, y + (h - titleSz) / 2f - 2f, "City Planner", White, titleSz);
        }

        // Top mode tabs: [ Map ] | [ Road Details ] | [ Canal Details ] | [ Bridge Details ] | [ Plot Details ]
        var tabX = x + titleW + 0.018f * u;
        var tabH = 0.031f * u;
        var tabY = y + (h - tabH) / 2f;
        var tabGap = 0.006f * u;
        var mapTabW = 0.072f * u;
        const string roadLabel = "Road Details";
        var roadTabW = Math.Max(0.114f * u, ui.MeasureText(roadLabel, 0.016f * u).Width + 0.020f * u);
        const string canalLabel = "Canal Details";
        var canalTabW = Math.Max(0.118f * u, ui.MeasureText(canalLabel, 0.016f * u).Width + 0.020f * u);
        const string bridgeLabel = "Bridge Details";
        var bridgeTabW = Math.Max(0.122f * u, ui.MeasureText(bridgeLabel, 0.016f * u).Width + 0.020f * u);
        const string plotLabel = "Plot Details";
        var plotTabW = Math.Max(0.110f * u, ui.MeasureText(plotLabel, 0.016f * u).Width + 0.020f * u);

        if (DrawButton(ui, "nav_tab_map", "Map", tabX, tabY, mapTabW, tabH, u, _tab == PlannerTab.Map))
        {
            _tab = PlannerTab.Map;
            Interlocked.Exchange(ref _panKeys, 0);
            CancelCutawayDrag();
        }
        var tx1 = tabX + mapTabW + tabGap;
        if (DrawButton(ui, "nav_tab_details", roadLabel, tx1, tabY, roadTabW, tabH, u, _tab == PlannerTab.RoadDetails))
        {
            _tab = PlannerTab.RoadDetails;
            SetActiveTool(PlannerTool.Roads);
            Interlocked.Exchange(ref _panKeys, 0);
            CancelNodeDrag();
            CancelCutawayDrag();
            _roadDropdownOpen = false;
        }
        var tx2 = tx1 + roadTabW + tabGap;
        if (DrawButton(ui, "nav_tab_canal", canalLabel, tx2, tabY, canalTabW, tabH, u, _tab == PlannerTab.CanalDetails))
        {
            _tab = PlannerTab.CanalDetails;
            SetActiveTool(PlannerTool.Canals);
            Interlocked.Exchange(ref _panKeys, 0);
            CancelNodeDrag();
            CancelCutawayDrag();
            _roadDropdownOpen = false;
        }
        var tx3 = tx2 + canalTabW + tabGap;
        if (DrawButton(ui, "nav_tab_bridge", bridgeLabel, tx3, tabY, bridgeTabW, tabH, u, _tab == PlannerTab.BridgeDetails))
        {
            _tab = PlannerTab.BridgeDetails;
            SetActiveTool(PlannerTool.Bridges);
            Interlocked.Exchange(ref _panKeys, 0);
            CancelNodeDrag();
            CancelCutawayDrag();
            _roadDropdownOpen = false;
        }
        var tx4 = tx3 + bridgeTabW + tabGap;
        if (DrawButton(ui, "nav_tab_plot", plotLabel, tx4, tabY, plotTabW, tabH, u, _tab == PlannerTab.PlotDetails))
        {
            _tab = PlannerTab.PlotDetails;
            SetActiveTool(PlannerTool.Plots);
            Interlocked.Exchange(ref _panKeys, 0);
            CancelNodeDrag();
            CancelCutawayDrag();
            _roadDropdownOpen = false;
        }

        // Right-aligned Creative/Survival badge + Base subtitle.
        var modeText = creative ? "CREATIVE" : "SURVIVAL";
        var modeSz = 0.016f * u;
        var (modeW, modeH) = ui.MeasureText(modeText, modeSz);
        var modeX = right - modeW;
        ui.DrawText(UiLayer.Window, modeX, y + (h - modeH) / 2f, modeText, creative ? CreativeGreen : Gold, modeSz);

        var map = _map;
        var subtitle = map is not null
            ? $"{map.Snapshot.BaseName} · {map.Width * 0.5f:0.#} × {map.Depth * 0.5f:0.#} m · Elev {map.MinElevMetres:0.#}–{map.MaxElevMetres:0.#} m"
            : _scanStatus ?? "No base scanned yet.";
        var subSz = 0.0155f * u;
        var (subW, subH) = ui.MeasureText(subtitle, subSz);
        var subAvailLeft = tx4 + plotTabW + 0.016f * u;
        var subMaxW = modeX - 0.018f * u - subAvailLeft;
        if (subMaxW > 80f)
        {
            var subDrawX = Math.Max(subAvailLeft, modeX - 0.018f * u - subW);
            ui.DrawText(UiLayer.Window, subDrawX, y + (h - subH) / 2f, subtitle, Soft, subSz, subMaxW);
        }

        if (!Is3DViewActive(s))
            ui.DrawRect(UiLayer.Window, x, y + h + 0.004f * u, right, y + h + 0.0055f * u, GoldSoft, 0, 0);
    }

    private void DrawSidebar(UiDraw ui, PlannerClientConfig s, float x, float y, float w, float h, float u, bool gamepad, bool creative)
    {
        var right = x + w;
        var curY = y;

        if (gamepad && !_mapFocus)
            ui.DrawRect(UiLayer.Window, x - 4, y - 4, right + 4, y + h + 4, Gold, 0.006f * u, 2f);

        var btnH = 0.029f * u;
        var gap = 0.007f * u;
        var halfW = (w - gap) / 2f;

        // ---- TOOL SWITCH: ROADS | CANALS | BRIDGES | PLOTS ----
        ui.DrawText(UiLayer.Window, x, curY, "TOOL", Gold, 0.015f * u);
        curY += 0.020f * u;
        var quarterW = (w - 3 * gap) / 4f;
        if (DrawButton(ui, "tool_roads", "Roads", x, curY, quarterW, btnH, u, _tool == PlannerTool.Roads))
            SetActiveTool(PlannerTool.Roads);
        if (DrawButton(ui, "tool_canals", "Canals", x + (quarterW + gap), curY, quarterW, btnH, u, _tool == PlannerTool.Canals))
            SetActiveTool(PlannerTool.Canals);
        if (DrawButton(ui, "tool_bridges", "Bridges", x + 2 * (quarterW + gap), curY, quarterW, btnH, u, _tool == PlannerTool.Bridges))
            SetActiveTool(PlannerTool.Bridges);
        if (DrawButton(ui, "tool_plots", "Plots", x + 3 * (quarterW + gap), curY, quarterW, btnH, u, _tool == PlannerTool.Plots))
            SetActiveTool(PlannerTool.Plots);
        curY += btnH + 0.012f * u;

        var isCanal = _tool == PlannerTool.Canals;
        var isBridge = _tool == PlannerTool.Bridges;
        var isPlot = _tool == PlannerTool.Plots;

        // ---- ROAD / CANAL / BRIDGE / PLOT SETTINGS ----
        var settingsTitle = isPlot ? "PLOT SETTINGS" : isBridge ? "BRIDGE SETTINGS" : isCanal ? "CANAL SETTINGS" : "ROAD SETTINGS";
        ui.DrawText(UiLayer.Window, x, curY, settingsTitle, Gold, 0.015f * u);
        var detBtnW = 0.095f * u;
        if (DrawButton(ui, "open_road_details", "Details", right - detBtnW, curY - 0.004f * u, detBtnW, 0.024f * u, u, false))
        {
            _tab = isPlot ? PlannerTab.PlotDetails : isBridge ? PlannerTab.BridgeDetails : isCanal ? PlannerTab.CanalDetails : PlannerTab.RoadDetails;
            Interlocked.Exchange(ref _panKeys, 0);
            CancelNodeDrag();
            CancelCutawayDrag();
            _roadDropdownOpen = false;
        }
        curY += 0.026f * u;

        // Shape row: Rectangle/Polygon for Plots, Straight/Curved for Roads & Canals.
        if (isPlot)
        {
            if (DrawIconButton(ui, "plot_shape_rect", _icons.Rectangle, "Rectangle", x, curY, halfW, btnH, u, !s.PolygonPlots))
            {
                if (s.PolygonPlots)
                {
                    s.PolygonPlots = false;
                    _activePlotPoints.Clear();
                    SaveConfigLater();
                }
            }
            if (DrawIconButton(ui, "plot_shape_poly", _icons.Polygon, "Polygon", x + halfW + gap, curY, halfW, btnH, u, s.PolygonPlots))
            {
                if (!s.PolygonPlots)
                {
                    s.PolygonPlots = true;
                    _activePlotPoints.Clear();
                    SaveConfigLater();
                }
            }
        }
        else
        {
            if (DrawIconButton(ui, "shape_straight", _icons.Straight, "Straight", x, curY, halfW, btnH, u, !s.CurvedRoads))
            {
                if (s.CurvedRoads)
                {
                    s.CurvedRoads = false;
                    _pendingBend = null;
                    SaveConfigLater();
                }
            }
            if (DrawIconButton(ui, "shape_curved", _icons.Curved, "Curved", x + halfW + gap, curY, halfW, btnH, u, s.CurvedRoads))
            {
                if (!s.CurvedRoads)
                {
                    s.CurvedRoads = true;
                    SaveConfigLater();
                }
            }
        }
        curY += btnH + 0.008f * u;

        // Reserve bottom space for the Plan Summary & Build/Undo card.
        var planCardH = 0.274f * u;
        var listBottom = y + h - planCardH - 0.010f * u;

        if (isPlot)
        {
            var plotProf = PlotProfile.FromConfig(s);
            // Quick Terrace Elevation & Gate bar (shown right below dropdown when closed).
            var elevRowY = curY + 0.032f * u + 0.008f * u;
            if (!_roadDropdownOpen)
            {
                var selPlot = _selPlanKind == SelectedPlanKind.Plot && _selPlanIdx >= 0 && _selPlanIdx < _plots.Count
                    ? _plots[_selPlanIdx]
                    : null;
                var stepW = 0.028f * u;
                var elevGrpW = halfW + 0.018f * u;
                var elevValW = Math.Max(40f, elevGrpW - 2 * stepW - 2 * gap);
                if (DrawButton(ui, "map_elev_dec", "-", x, elevRowY, stepW, btnH, u, false, enabled: plotProf.ElevationOffsetCells > PlotProfile.MinOffsetCells))
                {
                    plotProf.ElevationOffsetCells--;
                    if (selPlot is not null) selPlot.Profile.ElevationOffsetCells = plotProf.ElevationOffsetCells;
                    ApplyPlotProfileChange(s, plotProf, immediatePreview: true, presetName: null);
                }
                var sign = plotProf.ElevationOffsetCells > 0 ? "+" : "";
                if (DrawButton(ui, "map_elev_rst", $"Elev {sign}{plotProf.ElevationOffsetMetres:0.#}m", x + stepW + gap, elevRowY, elevValW, btnH, u, plotProf.ElevationOffsetCells != 0))
                {
                    if (plotProf.ElevationOffsetCells != 0 || (selPlot is not null && selPlot.Profile.ElevationOffsetCells != 0))
                    {
                        plotProf.ElevationOffsetCells = 0;
                        if (selPlot is not null) selPlot.Profile.ElevationOffsetCells = 0;
                        ApplyPlotProfileChange(s, plotProf, immediatePreview: true, presetName: null);
                    }
                }
                if (DrawButton(ui, "map_elev_inc", "+", x + stepW + gap + elevValW + gap, elevRowY, stepW, btnH, u, false, enabled: plotProf.ElevationOffsetCells < PlotProfile.MaxOffsetCells))
                {
                    plotProf.ElevationOffsetCells++;
                    if (selPlot is not null) selPlot.Profile.ElevationOffsetCells = plotProf.ElevationOffsetCells;
                    ApplyPlotProfileChange(s, plotProf, immediatePreview: true, presetName: null);
                }

                var gateX = x + elevGrpW + gap;
                var gateW = right - gateX;
                var gateLbl = plotProf.GateWidthCells > 0 ? $"Gate {plotProf.GateWidthMetres:0.#}m" : "Gate: Off";
                if (DrawButton(ui, "map_gate_cyc", gateLbl, gateX, elevRowY, gateW, btnH, u, plotProf.GateWidthCells > 0))
                {
                    plotProf.GateWidthCells = plotProf.GateWidthCells switch
                    {
                        0 => 4,
                        <= 4 => 6,
                        <= 6 => 8,
                        _ => 0,
                    };
                    if (selPlot is not null) selPlot.Profile.GateWidthCells = plotProf.GateWidthCells;
                    ApplyPlotProfileChange(s, plotProf, immediatePreview: true, presetName: null);
                }
                ui.Tooltip("Cycle gate width (Off / 2m / 3m / 4m). Click an edge marker on the map to move the gate.");
            }

            var maxDropH = Math.Max(0.08f * u, listBottom - curY - 0.036f * u);
            DrawPlotPresetDropdown(ui, s, x, curY, w, 0.032f * u, maxDropH, u, creative);
        }
        else
        {
            // Width stepper right below preset dropdown (when closed) for Roads, Canals, AND Bridges — keeps style intact!
            var detKind = isCanal ? DetailsKind.Canal : isBridge ? DetailsKind.Bridge : DetailsKind.Road;
            if (!_roadDropdownOpen)
            {
                var optY = curY + 0.032f * u + 0.008f * u;
                var curProf = SelectedMatchesKind(detKind)
                    ? _chains[_selPlanIdx].Profile
                    : isCanal ? RoadProfile.CanalFromConfig(s) : isBridge ? RoadProfile.BridgeFromConfig(s) : RoadProfile.FromConfig(s);
                var chHalf = curProf.ChannelHalfCells();
                var stepW = 0.032f * u;
                var valW = Math.Max(60f, w - 2 * stepW - 2 * gap);
                var widthLbl = isCanal
                    ? $"Water Width: {curProf.ChannelWidthMetres:0.#} m"
                    : $"Width: {curProf.ChannelWidthMetres:0.#} m";
                var canShrink = chHalf > 1;
                var canGrow = chHalf < 14 && curProf.MaxOuterCells + 1 <= CrossSectionBox.MaxCoordX;

                if (DrawButton(ui, "map_width_dec", "-", x, optY, stepW, btnH, u, false, enabled: canShrink))
                    AdjustWidthFromMap(s, detKind, -1);
                ui.DrawRect(UiLayer.Window, x + stepW + gap, optY, x + stepW + gap + valW, optY + btnH, CardBg, 0.004f * u, 0);
                ui.DrawRect(UiLayer.Window, x + stepW + gap, optY, x + stepW + gap + valW, optY + btnH, SelectedMatchesKind(detKind) ? Gold : GoldSoft, 0.004f * u, 1f);
                var (wlw, wlh) = ui.MeasureText(widthLbl, 0.0155f * u);
                ui.DrawText(UiLayer.Window, x + stepW + gap + (valW - wlw) / 2f, optY + (btnH - wlh) / 2f, widthLbl, White, 0.0155f * u);
                if (DrawButton(ui, "map_width_inc", "+", x + stepW + gap + valW + gap, optY, stepW, btnH, u, false, enabled: canGrow))
                    AdjustWidthFromMap(s, detKind, 1);
                ui.Tooltip("Adjust roadway / deck / water channel width live on the selected item (and for new items), keeping curbs, walls, and materials intact.");

                // Under Roads, also show Auto-Bridge, Auto-Width, and Bridge Ravines controls right below Width.
                if (!isCanal && !isBridge)
                {
                    var optRow1Y = optY + btnH + gap;
                    var brName = ActiveBridgeStyleLabel(s);
                    var abLabel = s.AutoBridgeEnabled ? $"Auto-Bridge: {brName}" : "Auto-Bridge: OFF";
                    if (DrawButton(ui, "road_autobr_toggle", abLabel, x, optRow1Y, w, btnH, u, s.AutoBridgeEnabled))
                    {
                        s.AutoBridgeEnabled = !s.AutoBridgeEnabled;
                        SaveConfigLater();
                    }
                    ui.Tooltip("Automatically splits roads crossing planned canals or water into Road -> Bridge -> Road using the active Bridge preset.");

                    if (s.AutoBridgeEnabled)
                    {
                        var optRow2Y = optRow1Y + btnH + gap;
                        if (DrawButton(ui, "road_autow", s.AutoBridgeMatchWidth ? "Auto-Width: ON" : "Auto-Width: OFF", x, optRow2Y, w, btnH, u, s.AutoBridgeMatchWidth))
                        {
                            s.AutoBridgeMatchWidth = !s.AutoBridgeMatchWidth;
                            SaveConfigLater();
                        }
                        ui.Tooltip("Matches the auto-bridge roadway width to the crossing road while keeping the bridge preset's railings and arch.");

                        var optRow3Y = optRow2Y + btnH + gap;
                        if (!s.AutoBridgeRavines)
                        {
                            if (DrawButton(ui, "road_rav_off", "Bridge Ravines: OFF", x, optRow3Y, w, btnH, u, false))
                            {
                                s.AutoBridgeRavines = true;
                                SaveConfigLater();
                            }
                            ui.Tooltip("When ON, roads crossing dry terrain drops deeper than the threshold also auto-bridge.");
                        }
                        else
                        {
                            var ravStepW = 0.028f * u;
                            var ravToggleW = halfW + 0.012f * u;
                            var ravValW = Math.Max(40f, w - ravToggleW - 2 * ravStepW - 3 * gap);
                            if (DrawButton(ui, "road_rav_on", "Ravines: ON", x, optRow3Y, ravToggleW, btnH, u, true))
                            {
                                s.AutoBridgeRavines = false;
                                SaveConfigLater();
                            }
                            var rx = x + ravToggleW + gap;
                            if (DrawButton(ui, "road_rav_dec", "-", rx, optRow3Y, ravStepW, btnH, u, false, enabled: s.AutoBridgeRavineDepthMetres > 1.5f))
                            {
                                s.AutoBridgeRavineDepthMetres = MathF.Max(1.5f, s.AutoBridgeRavineDepthMetres - 0.5f);
                                SaveConfigLater();
                            }
                            DrawButton(ui, "road_rav_val", $">={s.AutoBridgeRavineDepthMetres:0.#}m", rx + ravStepW + gap, optRow3Y, ravValW, btnH, u, false);
                            if (DrawButton(ui, "road_rav_inc", "+", rx + ravStepW + gap + ravValW + gap, optRow3Y, ravStepW, btnH, u, false, enabled: s.AutoBridgeRavineDepthMetres < 12f))
                            {
                                s.AutoBridgeRavineDepthMetres = MathF.Min(12f, s.AutoBridgeRavineDepthMetres + 0.5f);
                                SaveConfigLater();
                            }
                        }
                    }
                }
            }
            var maxDropH = Math.Max(0.08f * u, listBottom - curY - 0.036f * u);
            DrawPresetDropdown(ui, s, x, curY, w, 0.032f * u, maxDropH, u, creative, detKind);
        }

        // ---- PLAN SUMMARY & BUILD/UNDO CARD ----
        DrawPlanSummaryCard(ui, s, x, listBottom + 0.010f * u, w, planCardH, u, creative);
    }

    private void DrawPlotPresetDropdown(UiDraw ui, PlannerClientConfig s, float x, float y, float w, float boxH, float maxDropH, float u, bool creative)
    {
        var currentName = string.IsNullOrWhiteSpace(s.ActivePlotPreset) ? "Custom Plot" : s.ActivePlotPreset;

        Place(ui, x, y);
        var toggled = ui.Selectable("##plot_preset_combo", _roadDropdownOpen, w, boxH);
        var br = ui.LastItem;
        if (toggled)
            _roadDropdownOpen = !_roadDropdownOpen;

        var bg = _roadDropdownOpen ? ButtonActive : br.Hovered || br.Focused ? new Color(62, 76, 108, 235) : CardBg;
        var edge = _roadDropdownOpen || br.Hovered || br.Focused ? Gold : GoldSoft;
        ui.DrawRect(UiLayer.Window, br.MinX, br.MinY, br.MaxX, br.MaxY, bg, 0.004f * u, 0);
        ui.DrawRect(UiLayer.Window, br.MinX, br.MinY, br.MaxX, br.MaxY, edge, 0.004f * u, _roadDropdownOpen ? 1.5f : 1f);

        var textSz = 0.0165f * u;
        var (_, th) = ui.MeasureText(currentName, textSz);
        ui.DrawText(UiLayer.Window, br.MinX + 0.011f * u, br.MinY + (boxH - th) / 2f, currentName, White, textSz, w - 0.038f * u);

        var arrow = _roadDropdownOpen ? "^" : "v";
        var (aw, ah) = ui.MeasureText(arrow, 0.015f * u);
        ui.DrawText(UiLayer.Window, br.MaxX - aw - 0.011f * u, br.MinY + (boxH - ah) / 2f, arrow, Gold, 0.015f * u);

        if (!_roadDropdownOpen) return;

        var fb = (byte)Math.Clamp(s.SelectedMaterial, 0, 255);
        var customPresets = new List<PlotPreset>(s.CustomPlotPresets.Count);
        for (var i = 0; i < s.CustomPlotPresets.Count; i++)
            if (PlotPreset.TryParse(s.CustomPlotPresets[i], fb, out var cp) && cp is not null)
                customPresets.Add(cp);

        var totalItems = customPresets.Count + PlotPreset.BuiltInSpecs.Length;
        var rowH = 0.030f * u;
        var dropY = y + boxH + 0.004f * u;
        var dropH = Math.Min(maxDropH, totalItems * rowH + 10f);

        ui.DrawRect(UiLayer.Window, x, dropY, x + w, dropY + dropH, PanelBg, 0.004f * u, 0);
        ui.DrawRect(UiLayer.Window, x, dropY, x + w, dropY + dropH, Gold, 0.004f * u, 1.3f);

        var leftJustPressed = ui.ButtonHeld(UiMouseButton.Left) && !_leftButtonWasDown;
        if (leftJustPressed && !toggled && ui.Pointer is { } ptr)
        {
            var inBox = ptr.X >= br.MinX && ptr.X <= br.MaxX && ptr.Y >= br.MinY && ptr.Y <= br.MaxY;
            var inDrop = ptr.X >= x && ptr.X <= x + w && ptr.Y >= dropY && ptr.Y <= dropY + dropH;
            if (!inBox && !inDrop)
            {
                _roadDropdownOpen = false;
                return;
            }
        }

        Place(ui, x + 4, dropY + 4);
        if (ui.BeginChild("plot_preset_drop", w - 8, dropH - 8, UiChildFlags.NavFlattened))
        {
            var startX = ui.Cursor.X;
            float? nextRowY = null;

            for (var i = 0; i < customPresets.Count; i++)
            {
                if (nextRowY is { } ny) ui.SetCursor(startX, ny);
                var cp = customPresets[i];
                var selected = s.ActivePlotPreset.Equals(cp.Name, StringComparison.OrdinalIgnoreCase);
                var clicked = ui.Selectable($"##pdd_cp_{i}", selected, 0, rowH);
                var r = ui.LastItem;
                nextRowY = ui.Cursor.Y;
                DrawDropdownRow(ui, r, rowH, u, selected, cp.Name);
                if (clicked)
                {
                    ApplyCustomPlotPreset(s, cp);
                    _roadDropdownOpen = false;
                }
            }

            for (var i = 0; i < PlotPreset.BuiltInSpecs.Length; i++)
            {
                if (nextRowY is { } ny) ui.SetCursor(startX, ny);
                var spec = PlotPreset.BuiltInSpecs[i];
                var selected = s.ActivePlotPreset.Equals(spec.Name, StringComparison.OrdinalIgnoreCase);
                var clicked = ui.Selectable($"##pdd_bi_{i}", selected, 0, rowH);
                var r = ui.LastItem;
                nextRowY = ui.Cursor.Y;
                DrawDropdownRow(ui, r, rowH, u, selected, spec.Name);
                if (clicked)
                {
                    ApplyBuiltInPlotPreset(s, spec, creative);
                    _roadDropdownOpen = false;
                }
            }
        }
        ui.EndChild();
    }

    private void DrawPresetDropdown(UiDraw ui, PlannerClientConfig s, float x, float y, float w, float boxH, float maxDropH, float u, bool creative, DetailsKind kind)
    {
        var isCanal = kind == DetailsKind.Canal;
        var isBridge = kind == DetailsKind.Bridge;
        var activeName = isCanal ? s.ActiveCanalPreset : isBridge ? s.ActiveBridgePreset : s.ActivePreset;
        var currentName = string.IsNullOrWhiteSpace(activeName) ? "Custom" : activeName;
        var specs = isCanal ? RoadPreset.CanalBuiltInSpecs : isBridge ? RoadPreset.BridgeBuiltInSpecs : RoadPreset.BuiltInSpecs;
        var customRawList = isCanal ? s.CustomCanalPresets : isBridge ? s.CustomBridgePresets : s.CustomPresets;

        Place(ui, x, y);
        var toggled = ui.Selectable("##road_preset_combo", _roadDropdownOpen, w, boxH);
        var br = ui.LastItem;
        if (toggled)
            _roadDropdownOpen = !_roadDropdownOpen;

        var bg = _roadDropdownOpen ? ButtonActive : br.Hovered || br.Focused ? new Color(62, 76, 108, 235) : CardBg;
        var edge = _roadDropdownOpen || br.Hovered || br.Focused ? Gold : GoldSoft;
        ui.DrawRect(UiLayer.Window, br.MinX, br.MinY, br.MaxX, br.MaxY, bg, 0.004f * u, 0);
        ui.DrawRect(UiLayer.Window, br.MinX, br.MinY, br.MaxX, br.MaxY, edge, 0.004f * u, _roadDropdownOpen ? 1.5f : 1f);

        var textSz = 0.0165f * u;
        var (_, th) = ui.MeasureText(currentName, textSz);
        ui.DrawText(UiLayer.Window, br.MinX + 0.011f * u, br.MinY + (boxH - th) / 2f, currentName, White, textSz, w - 0.038f * u);

        var arrow = _roadDropdownOpen ? "^" : "v";
        var (aw, ah) = ui.MeasureText(arrow, 0.015f * u);
        ui.DrawText(UiLayer.Window, br.MaxX - aw - 0.011f * u, br.MinY + (boxH - ah) / 2f, arrow, Gold, 0.015f * u);

        if (!_roadDropdownOpen) return;

        // Build clean name-only list: saved custom presets + built-in presets.
        var customPresets = new List<RoadPreset>(customRawList.Count);
        for (var i = 0; i < customRawList.Count; i++)
            if (RoadPreset.TryParse(customRawList[i], out var cp) && cp is not null)
                customPresets.Add(cp);

        var totalItems = customPresets.Count + specs.Length;
        var rowH = 0.030f * u;
        var dropY = y + boxH + 0.004f * u;
        var dropH = Math.Min(maxDropH, totalItems * rowH + 10f);

        ui.DrawRect(UiLayer.Window, x, dropY, x + w, dropY + dropH, PanelBg, 0.004f * u, 0);
        ui.DrawRect(UiLayer.Window, x, dropY, x + w, dropY + dropH, Gold, 0.004f * u, 1.3f);

        // Close dropdown if the user clicks anywhere outside the combo box and dropdown list.
        var leftJustPressed = ui.ButtonHeld(UiMouseButton.Left) && !_leftButtonWasDown;
        if (leftJustPressed && !toggled && ui.Pointer is { } ptr)
        {
            var inBox = ptr.X >= br.MinX && ptr.X <= br.MaxX && ptr.Y >= br.MinY && ptr.Y <= br.MaxY;
            var inDrop = ptr.X >= x && ptr.X <= x + w && ptr.Y >= dropY && ptr.Y <= dropY + dropH;
            if (!inBox && !inDrop)
            {
                _roadDropdownOpen = false;
                return;
            }
        }

        Place(ui, x + 4, dropY + 4);
        if (ui.BeginChild("road_preset_drop", w - 8, dropH - 8, UiChildFlags.NavFlattened))
        {
            var startX = ui.Cursor.X;
            float? nextRowY = null;

            for (var i = 0; i < customPresets.Count; i++)
            {
                if (nextRowY is { } ny)
                    ui.SetCursor(startX, ny);
                var cp = customPresets[i];
                var selected = activeName.Equals(cp.Name, StringComparison.OrdinalIgnoreCase);
                var clicked = ui.Selectable($"##dd_cp_{i}", selected, 0, rowH);
                var r = ui.LastItem;
                nextRowY = ui.Cursor.Y;

                DrawDropdownRow(ui, r, rowH, u, selected, cp.Name);
                if (clicked)
                {
                    FinishActiveChain();
                    ApplyCustomPreset(s, cp, kind);
                    _roadDropdownOpen = false;
                }
            }

            for (var i = 0; i < specs.Length; i++)
            {
                if (nextRowY is { } ny)
                    ui.SetCursor(startX, ny);
                var spec = specs[i];
                var selected = activeName.Equals(spec.Name, StringComparison.OrdinalIgnoreCase);
                var clicked = ui.Selectable($"##dd_bi_{i}", selected, 0, rowH);
                var r = ui.LastItem;
                nextRowY = ui.Cursor.Y;

                DrawDropdownRow(ui, r, rowH, u, selected, spec.Name);
                if (clicked)
                {
                    FinishActiveChain();
                    ApplyBuiltInPreset(s, spec, creative, kind);
                    _roadDropdownOpen = false;
                }
            }
        }
        ui.EndChild();
    }

    private static void DrawDropdownRow(UiDraw ui, UiItem r, float rowH, float u, bool selected, string label)
    {
        if (selected)
            ui.DrawRect(UiLayer.Window, r.MinX, r.MinY, r.MaxX, r.MaxY, SelectedFill, 0.003f * u, 0);
        else if (r.Hovered || r.Focused)
            ui.DrawRect(UiLayer.Window, r.MinX, r.MinY, r.MaxX, r.MaxY, new Color(255, 255, 255, 24), 0.003f * u, 0);

        var sz = 0.0155f * u;
        var (_, th) = ui.MeasureText(label, sz);
        ui.DrawText(UiLayer.Window, r.MinX + 0.009f * u, r.MinY + (rowH - th) / 2f, label, selected ? Gold : White, sz, r.Width - 0.018f * u);
    }

    private void DrawMaterialFilterRow(UiDraw ui, string idPrefix, float x, float y, float w, float h, float gap, float u)
    {
        var tabW = (w - 3 * gap) / 4f;
        if (DrawButton(ui, $"{idPrefix}_roads", "Roads", x, y, tabW, h, u, _filter == MaterialFilter.Roads))
            _filter = MaterialFilter.Roads;
        if (DrawButton(ui, $"{idPrefix}_blocks", "Blocks", x + tabW + gap, y, tabW, h, u, _filter == MaterialFilter.Blocks))
            _filter = MaterialFilter.Blocks;
        if (DrawButton(ui, $"{idPrefix}_terrain", "Terrain", x + 2 * (tabW + gap), y, tabW, h, u, _filter == MaterialFilter.Terrain))
            _filter = MaterialFilter.Terrain;
        if (DrawButton(ui, $"{idPrefix}_all", "All", x + 3 * (tabW + gap), y, tabW, h, u, _filter == MaterialFilter.All))
            _filter = MaterialFilter.All;
    }

    private void DrawMaterialListBox(UiDraw ui, string childId, float x, float y, float w, float h, float u, bool creative, byte selectedMaterial, Action<RoadMaterial> onSelect)
    {
        ui.DrawRect(UiLayer.Window, x, y, x + w, y + h, CardBg, 0.005f * u, 0);
        Place(ui, x + 4, y + 4);
        if (ui.BeginChild(childId, w - 8, h - 8, UiChildFlags.NavFlattened))
        {
            var all = _materials;
            if (all is null || all.Count == 0)
            {
                ui.DrawText(UiLayer.Window, x + 12, y + 12, "Loading materials...", Soft, 0.017f * u);
            }
            else
            {
                var query = _search.Trim();
                var rowH = 0.035f * u;
                var iconSize = 0.027f * u;
                float? nextRowY = null;
                var startX = ui.Cursor.X;
                var shownCount = 0;
                foreach (var m in all)
                {
                    if (_filter == MaterialFilter.Roads && !m.IsRoadTerrain) continue;
                    if (_filter == MaterialFilter.Blocks && !m.IsBuilding) continue;
                    if (_filter == MaterialFilter.Terrain && (m.IsBuilding || m.IsRoadTerrain)) continue;
                    if (!creative && !IsMaterialAllowed(m.MaterialId)) continue;

                    var label = Items.DisplayName(new ItemId(m.ItemId)) ?? $"Material {m.MaterialId}";
                    if (query.Length > 0 && !label.Contains(query, StringComparison.OrdinalIgnoreCase))
                        continue;
                    shownCount++;

                    if (nextRowY is { } ny)
                        ui.SetCursor(startX, ny);

                    var selected = selectedMaterial == m.MaterialId;
                    var clicked = ui.Selectable($"##{childId}_{m.MaterialId}", selected, 0, rowH);
                    var itemRect = ui.LastItem;
                    nextRowY = ui.Cursor.Y;

                    if (selected)
                    {
                        ui.DrawRect(UiLayer.Window, itemRect.MinX, itemRect.MinY, itemRect.MaxX, itemRect.MaxY, SelectedFill, 0.004f * u, 0);
                        ui.DrawRect(UiLayer.Window, itemRect.MinX, itemRect.MinY, itemRect.MaxX, itemRect.MaxY, Gold, 0.004f * u, 1.5f);
                    }
                    else if (itemRect.Hovered || itemRect.Focused)
                    {
                        ui.DrawRect(UiLayer.Window, itemRect.MinX, itemRect.MinY, itemRect.MaxX, itemRect.MaxY, new Color(255, 255, 255, 24), 0.004f * u, 0);
                    }

                    var icon = Ui.ItemImage(new ItemId(m.ItemId));
                    if (icon is not null)
                    {
                        var cur = ui.Cursor;
                        // SetCursor expects unscrolled window-local coordinates, so add cur.ScrollY back to itemRect.MinY.
                        ui.SetCursor(itemRect.MinX + 4 - cur.WindowX, itemRect.MinY + (rowH - iconSize) / 2f - cur.WindowY + cur.ScrollY);
                        ui.ImageTrimmed(icon, iconSize, iconSize);
                    }

                    ui.DrawText(UiLayer.Window, itemRect.MinX + iconSize + 10, itemRect.MinY + (rowH - 0.0175f * u) / 2f,
                        label, selected ? White : Soft, 0.017f * u, itemRect.Width - iconSize - 14);

                    if (clicked)
                        onSelect(m);
                }
                if (shownCount == 0)
                {
                    var emptyMsg = query.Length > 0
                        ? $"No materials match \"{query}\"."
                        : "No unlocked recipes in this tab yet. Switch to Creative to see all blocks.";
                    ui.DrawText(UiLayer.Window, x + 12, y + 12, emptyMsg, Soft, 0.016f * u, w - 24);
                }
            }
        }
        ui.EndChild();
    }

    private void DrawPlanSummaryCard(UiDraw ui, PlannerClientConfig s, float x, float y, float w, float h, float u, bool creative)
    {
        var right = x + w;
        ui.DrawRect(UiLayer.Window, x, y, right, y + h, CardBg, 0.006f * u, 0);
        ui.DrawRect(UiLayer.Window, x, y, right, y + h, GoldSoft, 0.006f * u, 1f);

        var pad = 0.010f * u;
        var ix = x + pad;
        var iw = w - 2 * pad;
        var curY = y + pad;
        var textSz = 0.016f * u;

        var isCanal = _tool == PlannerTool.Canals;
        var isBridge = _tool == PlannerTool.Bridges;
        var isPlot = _tool == PlannerTool.Plots;
        var roadSegs = _footprint.RoadSegments;
        var canalSegs = _footprint.CanalSegments;
        var bridgeSegs = _footprint.BridgeSegments;
        var plotCount = _plotFootprint.PlotCount;
        var totalSegs = roadSegs + canalSegs + bridgeSegs;
        var kindsPresent = (roadSegs > 0 ? 1 : 0) + (canalSegs > 0 ? 1 : 0) + (bridgeSegs > 0 ? 1 : 0) + (plotCount > 0 ? 1 : 0);
        var hasAnyPlan = totalSegs > 0 || plotCount > 0;
        var onlyPlots = plotCount > 0 && totalSegs == 0;
        var onlyCanals = canalSegs > 0 && roadSegs == 0 && bridgeSegs == 0 && plotCount == 0;
        var onlyBridges = bridgeSegs > 0 && roadSegs == 0 && canalSegs == 0 && plotCount == 0;
        var onlyRoads = roadSegs > 0 && canalSegs == 0 && bridgeSegs == 0 && plotCount == 0;

        var planTitle = kindsPresent > 1 ? "CITY PLAN"
            : onlyPlots ? "PLOT PLAN"
            : onlyBridges ? "BRIDGE PLAN"
            : onlyCanals ? "CANAL PLAN"
            : onlyRoads ? "ROAD PLAN"
            : isPlot ? "PLOT PLAN"
            : isBridge ? "BRIDGE PLAN"
            : isCanal ? "CANAL PLAN"
            : "ROAD PLAN";
        ui.DrawText(UiLayer.Window, ix, curY, planTitle, Gold, 0.015f * u);

        var pts = TotalWaypointCount();
        string countLabel;
        if (kindsPresent > 1)
        {
            var parts = new List<string>(4);
            if (roadSegs > 0) parts.Add($"{roadSegs} rd");
            if (bridgeSegs > 0) parts.Add($"{bridgeSegs} br");
            if (canalSegs > 0) parts.Add($"{canalSegs} can");
            if (plotCount > 0) parts.Add($"{plotCount} plt");
            countLabel = string.Join(" · ", parts);
        }
        else if (onlyPlots)
        {
            countLabel = $"{plotCount} plot{(plotCount == 1 ? "" : "s")} · {_plotFootprint.TotalAreaSqMetres:0.#} m²";
        }
        else if (totalSegs > 0)
        {
            countLabel = $"{totalSegs} seg{(totalSegs == 1 ? "" : "s")} · {_footprint.TotalLengthMetres:0.#} m";
        }
        else if (isPlot)
        {
            countLabel = _activePlotPoints.Count > 0
                ? (s.PolygonPlots
                    ? (_activePlotPoints.Count >= 3 ? "RMB or click start to close" : $"{_activePlotPoints.Count} corner(s) placed...")
                    : "Click opposite corner...")
                : "Click map to place plot";
        }
        else
        {
            countLabel = _pendingBend.HasValue ? "Click curve end..."
                : pts > 0 ? (s.CurvedRoads ? "Click curve bend..." : "Click next point...")
                : "Click map to start";
        }
        var clW = ui.MeasureText(countLabel, 0.015f * u).Width;
        ui.DrawText(UiLayer.Window, ix + iw - clW, curY, countLabel, hasAnyPlan ? White : Soft, 0.015f * u);
        curY += 0.021f * u;

        var preview = _preview;
        var showFeedback = _actionFeedback is { Length: > 0 } && (_building || Environment.TickCount64 < _actionFeedbackUntilMs);

        if (_building)
        {
            ui.DrawText(UiLayer.Window, ix, curY, _actionFeedback ?? "Working...", AccentBlue, textSz, iw);
        }
        else if (!hasAnyPlan)
        {
            var noun = isCanal ? "canal" : "road";
            if (showFeedback)
                ui.DrawText(UiLayer.Window, ix, curY, _actionFeedback!, _actionFeedbackError ? ErrorCoral : CreativeGreen, 0.0155f * u, iw);
            else if (isPlot)
                ui.DrawText(UiLayer.Window, ix, curY,
                    s.PolygonPlots
                        ? "Polygon mode: click 3+ corners on the map, then right-click (or click the first corner) to close."
                        : "Rectangle mode: click two opposite corners on the map (hold Shift for a square). Drag any corner to resize.",
                    Soft, 0.0155f * u, iw);
            else if (s.CurvedRoads)
                ui.DrawText(UiLayer.Window, ix, curY,
                    $"Curved mode: click Start, then Bend handle, then End. Switch presets or tools anytime to mix styles.",
                    Soft, 0.0155f * u, iw);
            else
                ui.DrawText(UiLayer.Window, ix, curY,
                    $"Left-click to place {noun} points; right-click to finish and switch presets or tools before building.",
                    Soft, 0.0155f * u, iw);
        }
        else if (_previewLoading && preview is null)
        {
            ui.DrawText(UiLayer.Window, ix, curY, "Calculating material cost & terrain cuts...", Soft, textSz, iw);
        }
        else if (preview is { Ok: false })
        {
            ui.DrawText(UiLayer.Window, ix, curY, preview.Message, ErrorCoral, textSz, iw);
        }
        else if (preview is not null)
        {
            if (preview.WaterCellsToFill > 0)
            {
                var waterStats = $"Water {preview.WaterCellsToFill} · Place {preview.CellsToPlace} · Cut {preview.CellsToCarve}";
                ui.DrawText(UiLayer.Window, ix, curY, waterStats, AccentBlue, 0.0155f * u, iw);
            }
            else if (onlyPlots)
            {
                var plotStats = $"Place {preview.CellsToPlace} · Cut {preview.CellsToCarve} · Perim {preview.MaxSlopePercent:0.#} m";
                ui.DrawText(UiLayer.Window, ix, curY, plotStats, CreativeGreen, 0.0155f * u, iw);
            }
            else
            {
                var slopeColor = preview.MaxSlopePercent > 30f ? ErrorCoral : preview.MaxSlopePercent > 15f ? WarnAmber : CreativeGreen;
                var statsLine = $"Max slope {preview.MaxSlopePercent:0.#}% · Place {preview.CellsToPlace} · Cut {preview.CellsToCarve}";
                ui.DrawText(UiLayer.Window, ix, curY, statsLine, slopeColor, 0.0155f * u, iw);
            }
            curY += 0.020f * u;

            if (creative || preview.Creative)
            {
                var matCount = preview.Materials.Count;
                var freeText = matCount == 1 && preview.Materials[0].ItemId != 0
                    ? $"Cost: FREE (Creative) · {Items.DisplayName(new ItemId(preview.Materials[0].ItemId)) ?? $"Mat {preview.Materials[0].MaterialId}"}"
                    : $"Cost: FREE (Creative) · {Math.Max(1, matCount)} material{(matCount == 1 ? "" : "s")}";
                ui.DrawText(UiLayer.Window, ix, curY, freeText, CreativeGreen, textSz, iw);
                curY += 0.020f * u;
            }
            else if (preview.Materials.Count == 1)
            {
                var m0 = preview.Materials[0];
                var matName = m0.ItemId != 0
                    ? Items.DisplayName(new ItemId(m0.ItemId)) ?? $"Material {m0.MaterialId}"
                    : $"Material {m0.MaterialId}";
                var costText = m0.Enough
                    ? $"Need {m0.ItemsNeeded} {matName} (Have {m0.Have})"
                    : $"Need {m0.ItemsNeeded} {matName} (Short {m0.ItemsNeeded - m0.Have})";
                var costColor = m0.Enough ? CreativeGreen : m0.CanCraftMissing ? WarnAmber : ErrorCoral;
                ui.DrawText(UiLayer.Window, ix, curY, costText, costColor, textSz, iw);
                curY += 0.019f * u;

                if (!m0.Enough && m0.CraftSummary.Length > 0)
                {
                    ui.DrawText(UiLayer.Window, ix, curY, m0.CraftSummary,
                        m0.CanCraftMissing ? AccentBlue : ErrorCoral, 0.0145f * u, iw);
                    curY += 0.020f * u;
                }
                else
                {
                    var stockLine = m0.ItemsInOtherBases > 0
                        ? $"Stock: Bag {m0.ItemsInBag} · Base {m0.ItemsInBaseChests} · Other {m0.ItemsInOtherBases}"
                        : $"Stock: Bag {m0.ItemsInBag} · Base Magic Chests {m0.ItemsInBaseChests}";
                    ui.DrawText(UiLayer.Window, ix, curY, stockLine, Soft, 0.0145f * u, iw);
                    curY += 0.018f * u;
                }
            }
            else if (preview.Materials.Count > 1)
            {
                var maxRows = Math.Min(preview.Materials.Count, 3);
                string? firstShortCraft = null;
                var firstShortCanCraft = false;
                for (var mi = 0; mi < maxRows; mi++)
                {
                    var m = preview.Materials[mi];
                    var name = m.ItemId != 0
                        ? Items.DisplayName(new ItemId(m.ItemId)) ?? $"Mat {m.MaterialId}"
                        : $"Mat {m.MaterialId}";
                    var line = m.Enough
                        ? $"{name}: {m.ItemsNeeded} (Have {m.Have})"
                        : m.CanCraftMissing
                            ? $"{name}: {m.ItemsNeeded} (Craft +{m.CraftOutputCount})"
                            : $"{name}: {m.ItemsNeeded} (Short {m.ItemsNeeded - m.Have})";
                    var col = m.Enough ? CreativeGreen : m.CanCraftMissing ? WarnAmber : ErrorCoral;
                    ui.DrawText(UiLayer.Window, ix, curY, line, col, 0.014f * u, iw);
                    curY += 0.0165f * u;
                    if (!m.Enough && firstShortCraft is null && m.CraftSummary.Length > 0)
                    {
                        firstShortCraft = m.CraftSummary;
                        firstShortCanCraft = m.CanCraftMissing;
                    }
                }
                if (preview.Materials.Count > 3)
                {
                    ui.DrawText(UiLayer.Window, ix, curY, $"+ {preview.Materials.Count - 3} more material(s)", Soft, 0.0135f * u, iw);
                    curY += 0.0155f * u;
                }
                else if (firstShortCraft is not null)
                {
                    ui.DrawText(UiLayer.Window, ix, curY, firstShortCraft,
                        firstShortCanCraft ? AccentBlue : ErrorCoral, 0.0135f * u, iw);
                    curY += 0.016f * u;
                }
            }

            if (preview.WaterWarning.Length > 0)
            {
                ui.DrawText(UiLayer.Window, ix, curY, preview.WaterWarning, WarnAmber, 0.014f * u, iw);
                curY += 0.018f * u;
            }
            if (preview.BuildingConflicts > 0 || preview.OutsideBaseColumns > 0)
            {
                var warn = preview.BuildingConflicts > 0 && preview.OutsideBaseColumns > 0
                    ? $"{preview.BuildingConflicts} building cells preserved · {preview.OutsideBaseColumns} outside base"
                    : preview.BuildingConflicts > 0
                        ? $"{preview.BuildingConflicts} cells overlap buildings (preserved)"
                        : $"{preview.OutsideBaseColumns} cells outside Flame Altar (skipped)";
                ui.DrawText(UiLayer.Window, ix, curY, warn, WarnAmber, 0.014f * u, iw);
            }
            else if (showFeedback && _actionFeedbackError)
            {
                ui.DrawText(UiLayer.Window, ix, curY, _actionFeedback!, ErrorCoral, 0.0145f * u, iw);
            }
        }

        // Action buttons pinned to bottom of card:
        // Optional selected item strip: [Editing: Name | Cancel | Remove] or [Name | Del]
        // Row 1: Undo Point | Clear | Undo Build (N)
        // Row 2: Single unified primary action button (Apply Style OR Edit <Kind> OR Build/Update Plan — never two at once!)
        var btnH = 0.030f * u;
        var gap = 0.007f * u;
        var row2Y = y + h - pad - btnH;
        var row1Y = row2Y - gap - btnH;
        var triW = (iw - 2 * gap) / 3f;

        string? selLabel = null;
        var isEditingBuilt = false;
        if (_selPlanKind == SelectedPlanKind.Chain && _selPlanIdx >= 0 && _selPlanIdx < _chains.Count)
        {
            isEditingBuilt = _chains[_selPlanIdx].ReplacingEntryId != 0;
            selLabel = isEditingBuilt ? $"Editing: {_chains[_selPlanIdx].StyleName}" : _chains[_selPlanIdx].StyleName;
        }
        else if (_selPlanKind == SelectedPlanKind.Plot && _selPlanIdx >= 0 && _selPlanIdx < _plots.Count)
        {
            isEditingBuilt = _plots[_selPlanIdx].ReplacingEntryId != 0;
            selLabel = isEditingBuilt ? $"Editing: {_plots[_selPlanIdx].StyleName}" : _plots[_selPlanIdx].StyleName;
        }

        if (selLabel is not null)
        {
            var selBarH = 0.024f * u;
            var selBarY = row1Y - gap - selBarH;
            if (isEditingBuilt)
            {
                var remW = 0.062f * u;
                var cancelW = 0.056f * u;
                var lblW = Math.Max(40f, iw - remW - cancelW - 2 * gap);

                ui.DrawRect(UiLayer.Window, ix, selBarY, ix + lblW, selBarY + selBarH, PanelBg, 0.004f * u, 0);
                ui.DrawRect(UiLayer.Window, ix, selBarY, ix + lblW, selBarY + selBarH, AccentBlue, 0.004f * u, 1f);
                var (_, sth) = ui.MeasureText(selLabel, 0.013f * u);
                ui.DrawText(UiLayer.Window, ix + 6f, selBarY + (selBarH - sth) / 2f, selLabel, AccentBlue, 0.013f * u, lblW - 10f);

                if (DrawButton(ui, "sel_cancel_edit", "Cancel", ix + lblW + gap, selBarY, cancelW, selBarH, u, false, enabled: !_building))
                    CancelSelectedPlanItem();
                ui.Tooltip("Stop editing and leave the built item unchanged.");

                if (DrawButton(ui, "sel_remove_built", "Remove", ix + lblW + gap + cancelW + gap, selBarY, remW, selBarH, u, false, enabled: !_building))
                    RemoveSelectedBuiltItemFromWorld();
                ui.Tooltip("Safely remove this built item from the world (newer player builds are preserved).");
            }
            else
            {
                var delW = 0.044f * u;
                var lblW = Math.Max(40f, iw - delW - gap);

                ui.DrawRect(UiLayer.Window, ix, selBarY, ix + lblW, selBarY + selBarH, PanelBg, 0.004f * u, 0);
                ui.DrawRect(UiLayer.Window, ix, selBarY, ix + lblW, selBarY + selBarH, GoldSoft, 0.004f * u, 1f);
                var (_, sth) = ui.MeasureText(selLabel, 0.013f * u);
                ui.DrawText(UiLayer.Window, ix + 6f, selBarY + (selBarH - sth) / 2f, selLabel, Gold, 0.013f * u, lblW - 10f);

                if (DrawButton(ui, "sel_delete", "Del", ix + lblW + gap, selBarY, delW, selBarH, u, false, enabled: !_building))
                    DeleteSelectedPlanItem();
                ui.Tooltip("Remove only this selected item from the blueprint.");
            }
        }

        if (DrawButton(ui, "undo_pt", "Undo Pt", ix, row1Y, triW, btnH, u, false, enabled: !_building && pts > 0))
            UndoLastPoint();
        if (DrawButton(ui, "clear_plan", "Clear", ix + triW + gap, row1Y, triW, btnH, u, false, enabled: !_building && pts > 0))
            ClearRoadPlan();

        var undos = _undoCount;
        var undoLabel = undos > 0 ? $"Undo ({undos})" : "Undo";
        if (DrawButton(ui, "undo_build", undoLabel, ix + 2 * (triW + gap), row1Y, triW, btnH, u, false, enabled: !_building && undos > 0))
            TriggerUndoBuild();

        // Single primary button slot: Apply Style / Apply & Rebuild -> Edit <Kind> -> Build / Rebuild (same style, never doubled).
        if (!_building && CanApplyStyle(s, out var nextStyleName))
        {
            var isBuilt = IsSelectedBuiltItem();
            var applyLbl = isBuilt ? $"Apply & Rebuild ({nextStyleName})" : $"Apply Style ({nextStyleName})";
            if (DrawPrimaryButton(ui, "build_road", applyLbl, ix, row2Y, iw, btnH, u, enabled: true))
                ApplyStyleAndMaybeRebuild(s, rebuildIfBuilt: true);
            ui.Tooltip(isBuilt
                ? "Apply the new style and immediately rebuild this item in the world."
                : "Apply the newly selected style to this planned item on the map.");
        }
        else if (!_building && IsOnlyUntouchedBuiltEdit(out var editVerb, out var editTab))
        {
            if (DrawPrimaryButton(ui, "build_road", editVerb, ix, row2Y, iw, btnH, u, enabled: true))
            {
                // Load the clicked built item's exact style into the Details editor so the player edits from its current look.
                if (_selPlanKind == SelectedPlanKind.Chain && _selPlanIdx >= 0 && _selPlanIdx < _chains.Count)
                {
                    var selChain = _chains[_selPlanIdx];
                    selChain.Profile.SaveToConfig(s);
                    if (selChain.Profile.IsBridge) s.ActiveBridgePreset = selChain.StyleName;
                    else if (selChain.Profile.LevelElevation || selChain.Profile.HasWater) s.ActiveCanalPreset = selChain.StyleName;
                    else { s.ActivePreset = selChain.StyleName; s.HugTerrain = selChain.HugTerrain; }
                    SaveConfigLater();
                }
                else if (_selPlanKind == SelectedPlanKind.Plot && _selPlanIdx >= 0 && _selPlanIdx < _plots.Count)
                {
                    var selPlot = _plots[_selPlanIdx];
                    selPlot.Profile.SaveToConfig(s);
                    s.ActivePlotPreset = selPlot.StyleName;
                    SaveConfigLater();
                }
                _styleEditedSinceSelect = false;
                _tab = editTab;
                Interlocked.Exchange(ref _panKeys, 0);
                CancelNodeDrag();
                CancelCutawayDrag();
                _roadDropdownOpen = false;
            }
            ui.Tooltip("Open Details to edit this item's style, or drag any node on the map to reposition it.");
        }
        else
        {
            var canBuild = CanBuildNow();
            var isRebuilding = HasAnyReplacement();
            var buildLabel = _building ? (isRebuilding ? "Rebuilding..." : "Building...")
                : WillCraftOnBuild() ? (isRebuilding ? "Craft & Rebuild" : "Craft & Build")
                : isRebuilding
                    ? (kindsPresent > 1 ? "Rebuild Plan"
                        : onlyPlots ? "Rebuild Plot"
                        : onlyBridges ? "Rebuild Bridge"
                        : onlyCanals ? "Rebuild Canal"
                        : "Rebuild Road")
                : kindsPresent > 1 ? "Build Plan"
                : onlyPlots ? "Build Plot"
                : onlyBridges ? "Build Bridge"
                : onlyCanals ? "Build Canal"
                : onlyRoads ? "Build Road"
                : isPlot ? "Build Plot"
                : isBridge ? "Build Bridge"
                : isCanal ? "Build Canal"
                : "Build Road";
            if (DrawPrimaryButton(ui, "build_road", buildLabel, ix, row2Y, iw, btnH, u, enabled: canBuild))
                TriggerBuildRoad();
        }
    }

    private void DrawMapArea(UiDraw ui, PlannerClientConfig s, float x, float y, float w, float h, float u, bool gamepad, bool padPlace)
    {
        var telemetryH = 0.036f * u;
        var mapH = h - telemetryH - 0.008f * u;
        var mapRight = x + w;
        var mapBottom = y + mapH;
        var view3D = Is3DViewActive(s);

        if (!view3D)
        {
            ui.DrawRect(UiLayer.Window, x, y, mapRight, mapBottom, MapBg, 0.006f * u, 0);
            ui.DrawRect(UiLayer.Window, x, y, mapRight, mapBottom, gamepad && _mapFocus ? Gold : GoldSoft, 0.006f * u, gamepad && _mapFocus ? 2f : 1.5f);
        }
        else
        {
            // Keep the center 3D viewport transparent so the live Enshrouded world shines straight through.
            ui.DrawRect(UiLayer.Window, x, y, mapRight, mapBottom, gamepad && _mapFocus ? Gold : new Color(GoldSoft.R, GoldSoft.G, GoldSoft.B, 110), 0.006f * u, 1.2f);
        }

        var map = view3D && _awaitingOpenScan ? null : _map;
        var img = _mapImage;
        if (map is null || (!view3D && img is null) || map.Width <= 0 || map.Depth <= 0)
        {
            var msg = _scanStatus ?? "Scanning base topography...";
            var (tw, th) = ui.MeasureText(msg, 0.022f * u);
            var tx = x + (w - tw) / 2f;
            var ty = y + (mapH - th) / 2f;
            if (view3D)
            {
                // The live world is behind the text here, so give it a dark card to stay readable.
                var padX = 0.022f * u;
                var padY = 0.014f * u;
                ui.DrawRect(UiLayer.Window, tx - padX, ty - padY, tx + tw + padX, ty + th + padY, new Color(14, 18, 28, 240), 0.006f * u, 0);
                ui.DrawRect(UiLayer.Window, tx - padX, ty - padY, tx + tw + padX, ty + th + padY, GoldSoft, 0.006f * u, 1.2f);
            }
            ui.DrawText(UiLayer.Window, tx, ty, msg, view3D ? White : Soft, 0.022f * u);
            DrawTelemetryBar(ui, s, x, mapBottom + 0.008f * u, w, telemetryH, u, null, null);
            return;
        }

        float drawX, drawY, drawW, drawH;
        float u0, v0, u1, v1;
        MapClickAction clickAction;

        if (view3D)
        {
            drawX = x;
            drawY = y;
            drawW = w;
            drawH = mapH;
            u0 = 0f; v0 = 0f; u1 = 1f; v1 = 1f;

            _active3DView = _cam3D.TryGetRenderedView();
            _viewOrigin3D = Vector2.Zero;
            _viewSize3D = new Vector2(ui.Width, ui.Height);
            if (_active3DView is null)
            {
                // No rendered view to project with (the game isn't drawing): nothing can be placed or picked this frame.
                _cursor3D = null;
                DrawTelemetryBar(ui, s, x, mapBottom + 0.008f * u, w, telemetryH, u, map, null);
                return;
            }

            UpdateHoveredNode(ui, map, drawX, drawY, drawW, drawH, u0, v0, u1, v1, gamepad, u);
            clickAction = Handle3DCameraInput(ui, s, map, drawX, drawY, drawW, drawH, gamepad, u);
            // Re-read latest visual snapshot after input.
            _active3DView = _cam3D.TryGetRenderedView() ?? _active3DView;
        }
        else
        {
            _active3DView = null;
            var innerPad = 0.008f * u;
            var availW = w - 2 * innerPad;
            var availH = mapH - 2 * innerPad;
            var aspect = (float)map.Width / map.Depth;
            if (availW / availH > aspect)
            {
                drawH = availH;
                drawW = drawH * aspect;
            }
            else
            {
                drawW = availW;
                drawH = drawW / aspect;
            }
            drawX = x + (w - drawW) / 2f;
            drawY = y + (mapH - drawH) / 2f;

            // First compute pre-input UV window so we can hit-test existing waypoint nodes for click-hold dragging.
            var preHalf = 0.5f / _zoom;
            var preU0 = Math.Clamp(_viewCenterX, preHalf, 1f - preHalf) - preHalf;
            var preV0 = Math.Clamp(_viewCenterY, preHalf, 1f - preHalf) - preHalf;
            var preU1 = preU0 + 2f * preHalf;
            var preV1 = preV0 + 2f * preHalf;

            UpdateHoveredNode(ui, map, drawX, drawY, drawW, drawH, preU0, preV0, preU1, preV1, gamepad, u);
            clickAction = HandleMapInput(ui, s, map, drawX, drawY, drawW, drawH, gamepad);

            var halfSpan = 0.5f / _zoom;
            _viewCenterX = Math.Clamp(_viewCenterX, halfSpan, 1f - halfSpan);
            _viewCenterY = Math.Clamp(_viewCenterY, halfSpan, 1f - halfSpan);
            u0 = _viewCenterX - halfSpan;
            v0 = _viewCenterY - halfSpan;
            u1 = _viewCenterX + halfSpan;
            v1 = _viewCenterY + halfSpan;

            Place(ui, drawX, drawY);
            ui.ImagePart(img!, drawW, drawH, u0, v0, u1, v1);

            if (s.GridEnabled)
                DrawGridOverlay(ui, map, s.GridSizeMetres, drawX, drawY, drawW, drawH, u0, v0, u1, v1);
        }

        if (map.Snapshot.Markers.Count > 0)
            DrawMapMarkersOverlay(ui, s, map, drawX, drawY, drawW, drawH, u0, v0, u1, v1, view3D ? 2.2f : _zoom);

        (int LocalX, int LocalZ, int WorldX, int WorldZ)? cursorCell = null;
        int? rawPickX = null, rawPickZ = null;
        if (view3D)
        {
            if (_active3DView is { } v3)
            {
                Vector2? pickPt = null;
                if (gamepad && _mapFocus)
                    pickPt = new Vector2(drawX + drawW * 0.5f, drawY + drawH * 0.5f);
                else if (ui.Pointer is { } ptr && ptr.X >= drawX && ptr.X <= drawX + drawW && ptr.Y >= drawY && ptr.Y <= drawY + drawH &&
                         !IsOver3DCameraHud(ptr, drawX + drawW, drawY, u))
                    pickPt = ptr;

                if (pickPt is { } pp && _cam3D.PickGroundCell(v3, pp, _viewOrigin3D, _viewSize3D, map) is { } hit)
                {
                    rawPickX = hit.WorldX;
                    rawPickZ = hit.WorldZ;
                }
            }
        }
        else
        {
            float? cursorU = null, cursorV = null;
            if (gamepad && _mapFocus)
            {
                cursorU = _padCursorX;
                cursorV = _padCursorY;
            }
            else if (ui.Pointer is { } ptr && ptr.X >= drawX && ptr.X <= drawX + drawW && ptr.Y >= drawY && ptr.Y <= drawY + drawH)
            {
                cursorU = u0 + (ptr.X - drawX) / drawW * (u1 - u0);
                cursorV = v0 + (ptr.Y - drawY) / drawH * (v1 - v0);
            }
            if (cursorU is { } cu && cursorV is { } cv)
            {
                rawPickX = map.Snapshot.OriginCellX + (int)MathF.Floor(cu * map.Width);
                rawPickZ = map.Snapshot.OriginCellZ + (int)MathF.Floor((1f - cv) * map.Depth);
            }
        }

        var shiftCardinal = ui.HeldMods.HasFlag(KeyMods.Shift);
        string? cardinalAxis = null;
        if (rawPickX is { } rx && rawPickZ is { } rz)
        {
            var rawCellX = rx;
            var rawCellZ = rz;
            if (s.GridEnabled)
            {
                var stepCells = GridStepCells(s.GridSizeMetres);
                rawCellX = (int)MathF.Round(rawCellX / (float)stepCells) * stepCells;
                rawCellZ = (int)MathF.Round(rawCellZ / (float)stepCells) * stepCells;
            }

            // Hold Shift to constrain placement/dragging: Square for Rectangle plots, Cardinal N/S or E/W for Roads/Canals/Polygons.
            if (shiftCardinal && _tool == PlannerTool.Plots && TryGetSquareOrigin(s) is { } sqOrig)
            {
                var sdx = rawCellX - sqOrig.CellX;
                var sdz = rawCellZ - sqOrig.CellZ;
                var side = Math.Max(Math.Abs(sdx), Math.Abs(sdz));
                rawCellX = sqOrig.CellX + (sdx < 0 ? -side : side);
                rawCellZ = sqOrig.CellZ + (sdz < 0 ? -side : side);
                cardinalAxis = "Square";
            }
            else if (shiftCardinal && TryGetCardinalOrigin() is { } origin)
            {
                var adx = Math.Abs(rawCellX - origin.CellX);
                var adz = Math.Abs(rawCellZ - origin.CellZ);
                if (adx >= adz)
                {
                    rawCellZ = origin.CellZ;
                    cardinalAxis = "E/W";
                }
                else
                {
                    rawCellX = origin.CellX;
                    cardinalAxis = "N/S";
                }
            }

            var localX = Math.Clamp(rawCellX - map.Snapshot.OriginCellX, 0, map.Width - 1);
            var localZ = Math.Clamp(rawCellZ - map.Snapshot.OriginCellZ, 0, map.Depth - 1);
            cursorCell = (localX, localZ, map.Snapshot.OriginCellX + localX, map.Snapshot.OriginCellZ + localZ);
        }

        // Joining an existing node wins over the grid and the Shift lock.
        if (_connectNode is { } join)
        {
            var joinX = join.CellX - map.Snapshot.OriginCellX;
            var joinZ = join.CellZ - map.Snapshot.OriginCellZ;
            if (joinX >= 0 && joinZ >= 0 && joinX < map.Width && joinZ < map.Depth)
            {
                cursorCell = (joinX, joinZ, join.CellX, join.CellZ);
                cardinalAxis = null;
            }
        }

        _cursor3D = view3D && cursorCell is { } gcur ? new CellCoord(gcur.WorldX, gcur.WorldZ) : null;
        _cursor3DCardinal = cardinalAxis is not null;

        // Apply active anchor/bend/plot-corner drag (zero PNG flicker during drag), gate click, or click-to-place / finish.
        if (IsDraggingHandle)
        {
            if (_dragKind == DragKind.PlotCorner && _dragChainIdx < _plots.Count)
            {
                if (cursorCell is { } dragCell)
                {
                    var moved = new RoadPoint(dragCell.WorldX, dragCell.WorldZ);
                    if (DragPlotCorner(_dragChainIdx, _dragIndex, moved))
                    {
                        MarkSelectedEditTouched();
                        OnPlanEdited(immediatePreview: false, recompositePng: false);
                    }
                }
            }
            else if (_dragChainIdx < _chains.Count)
            {
                var draggedChain = _chains[_dragChainIdx].Chain;
                if (cursorCell is { } dragCell)
                {
                    var moved = new RoadPoint(dragCell.WorldX, dragCell.WorldZ);
                    if (_dragKind == DragKind.Anchor && _dragIndex >= 0 && _dragIndex < draggedChain.Points.Count)
                    {
                        if (MoveChainAnchorWithWelds(_dragChainIdx, _dragIndex, moved))
                            OnPlanEdited(immediatePreview: false, recompositePng: false);
                    }
                    else if (_dragKind == DragKind.Bend && _dragIndex >= 0 && _dragIndex < draggedChain.Controls.Count)
                    {
                        if (draggedChain.Controls[_dragIndex] != moved)
                        {
                            draggedChain.Controls[_dragIndex] = moved;
                            MarkSelectedEditTouched();
                            OnPlanEdited(immediatePreview: false, recompositePng: false);
                        }
                    }
                }
            }

            if (clickAction == MapClickAction.EndDrag)
            {
                _dragKind = DragKind.None;
                _dragChainIdx = -1;
                _dragIndex = -1;
                OnPlanEdited(immediatePreview: true, recompositePng: true);
            }
        }
        else if ((clickAction == MapClickAction.Place || padPlace) && cursorCell is { } cc)
        {
            if (_tool == PlannerTool.Plots)
                AddPlotPoint(new RoadPoint(cc.WorldX, cc.WorldZ));
            else
                AddWaypoint(new RoadPoint(cc.WorldX, cc.WorldZ), joinsNode: _connectNode is not null);
        }
        else if (clickAction == MapClickAction.FinishChain)
        {
            if (_tool == PlannerTool.Plots)
                FinishActivePlot();
            else
                FinishActiveChain();
        }

        // Draw previously built Network layer (when enabled in Map Options) underneath active planned items.
        if (s.ShowNetwork && _networkItems.Count > 0)
            DrawBuiltNetworkOverlay(ui, map, drawX, drawY, drawW, drawH, u0, v0, u1, v1, u);

        // Draw BOTH plot and road/canal/bridge overlays so mixed blueprints stay fully visible and editable together.
        DrawPlannedPlotsOverlay(ui, s, map, drawX, drawY, drawW, drawH, u0, v0, u1, v1, u, _tool == PlannerTool.Plots ? cursorCell : null);
        DrawPlannedRoadsOverlay(ui, s, map, drawX, drawY, drawW, drawH, u0, v0, u1, v1, u, _tool != PlannerTool.Plots ? cursorCell : null);

        if (WorldCellToScreen(map, map.Snapshot.PlayerCellX, map.Snapshot.PlayerCellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var px, out var py))
        {
            var markerR = Math.Max(4f, 0.006f * u);
            ui.DrawRect(UiLayer.Window, px - markerR - 1, py - markerR - 1, px + markerR + 1, py + markerR + 1, new Color(0, 0, 0, 220), 2f, 0);
            ui.DrawRect(UiLayer.Window, px - markerR, py - markerR, px + markerR, py + markerR, Gold, 2f, 0);

            if (Render.Camera.Valid)
            {
                var rad = (float)(Render.Camera.Heading * (Math.PI / 180.0));
                var fx = px + MathF.Sin(rad) * markerR * 2.1f;
                var fy = py - MathF.Cos(rad) * markerR * 2.1f;
                ui.DrawRect(UiLayer.Window, fx - 2.5f, fy - 2.5f, fx + 2.5f, fy + 2.5f, White, 1f, 0);
            }
        }

        if (cursorCell is { } cur && WorldCellToScreen(map, cur.WorldX, cur.WorldZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var sx, out var sy))
        {
            if (!view3D)
            {
                // Light full-map horizontal & vertical alignment guide lines extending to all edges of the 2D map canvas.
                var guideCol = cardinalAxis is not null ? new Color(246, 214, 128, 96) : new Color(190, 228, 255, 58);
                ui.DrawRect(UiLayer.Window, drawX, sy - 0.5f, drawX + drawW, sy + 0.5f, guideCol, 0, 0);
                ui.DrawRect(UiLayer.Window, sx - 0.5f, drawY, sx + 0.5f, drawY + drawH, guideCol, 0, 0);
            }

            var arm = 0.010f * u;
            var crossColor = cardinalAxis is not null ? Gold : AccentBlue;
            ui.DrawRect(UiLayer.Window, sx - arm, sy - 1f, sx + arm, sy + 1f, crossColor, 0, 0);
            ui.DrawRect(UiLayer.Window, sx - 1f, sy - arm, sx + 1f, sy + arm, crossColor, 0, 0);
            ui.DrawRect(UiLayer.Window, sx - 4f, sy - 4f, sx + 4f, sy + 4f, White, 1f, 1.5f);
            if (cardinalAxis is not null)
            {
                var lockLabel = $"Cardinal {cardinalAxis}";
                var (lw, lh) = ui.MeasureText(lockLabel, 0.013f * u);
                var lx = Math.Clamp(sx - lw - 12f, drawX + 6f, mapRight - lw - 10f);
                var ly = Math.Clamp(sy + 10f, drawY + 6f, mapBottom - lh - 10f);
                ui.DrawRect(UiLayer.Window, lx - 5f, ly - 3f, lx + lw + 5f, ly + lh + 3f, new Color(10, 14, 24, 225), 3f, 0);
                ui.DrawRect(UiLayer.Window, lx - 5f, ly - 3f, lx + lw + 5f, ly + lh + 3f, Gold, 3f, 1f);
                ui.DrawText(UiLayer.Window, lx, ly, lockLabel, Gold, 0.013f * u);
            }
        }

        var badgeSize = 0.030f * u;
        if (view3D)
        {
            // Clickable 3D camera compass (click to reset North) + quick Top-Down / Angled tilt pill.
            var tiltW = 0.068f * u;
            var tiltLabel = _cam3D.PitchDegrees > 74.0 ? "Angled" : "Top-Down";
            if (DrawButton(ui, "cam3d_tilt", tiltLabel, mapRight - badgeSize - tiltW - 16f, y + 10f, tiltW, badgeSize, u, _cam3D.PitchDegrees > 74.0))
                _cam3D.ToggleTopDownTilt();
            ui.Tooltip("Toggle between Cities: Skylines angled 3D view and straight top-down (Q)");

            if (DrawButton(ui, "cam3d_north", "N", mapRight - badgeSize - 10f, y + 10f, badgeSize, badgeSize, u, Math.Abs(_cam3D.YawRadians) < 0.05))
                _cam3D.ResetNorth();
            ui.Tooltip("Click to snap camera North-up (0°). Orbit with Middle-drag or Arrow keys.");

            var camInfo = $"{_cam3D.DistanceMetres:0}m · {_cam3D.PitchDegrees:0}°";
            var (ciw, cih) = ui.MeasureText(camInfo, 0.013f * u);
            var cix = mapRight - ciw - 14f;
            var ciy = y + 10f + badgeSize + 6f;
            ui.DrawRect(UiLayer.Window, cix - 5f, ciy - 2f, cix + ciw + 5f, ciy + cih + 2f, new Color(10, 14, 24, 195), 3f, 0);
            ui.DrawText(UiLayer.Window, cix, ciy, camInfo, Soft, 0.013f * u);
        }
        else
        {
            ui.DrawRect(UiLayer.Window, mapRight - badgeSize - 10, y + 10, mapRight - 10, y + 10 + badgeSize, new Color(10, 14, 24, 200), 4f, 0);
            ui.DrawRect(UiLayer.Window, mapRight - badgeSize - 10, y + 10, mapRight - 10, y + 10 + badgeSize, GoldSoft, 4f, 1f);
            var nw = ui.MeasureText("N", 0.018f * u).Width;
            ui.DrawText(UiLayer.Window, mapRight - 10 - (badgeSize + nw) / 2f, y + 10 + 0.005f * u, "N", Gold, 0.018f * u);
        }

        // Right-side floating notification banner (build/undo results) so it never overlaps sidebar buttons.
        if (_actionFeedback is { Length: > 0 } fb && (_building || Environment.TickCount64 < _actionFeedbackUntilMs))
        {
            var fbSz = 0.017f * u;
            var maxBannerW = Math.Min(w * 0.62f, 0.65f * u);
            var (tw, th) = ui.MeasureText(fb, fbSz, maxBannerW - 28f);
            var bw = Math.Min(maxBannerW, tw + 28f);
            var bh = Math.Max(0.036f * u, th + 16f);
            var bx1 = mapRight - badgeSize - 18f;
            var bx0 = Math.Max(x + 10f, bx1 - bw);
            var by0 = y + 10f;
            var by1 = by0 + bh;
            var accent = _building ? AccentBlue : _actionFeedbackError ? ErrorCoral : CreativeGreen;

            ui.DrawRect(UiLayer.Window, bx0, by0, bx1, by1, new Color(14, 18, 28, 238), 5f, 0);
            ui.DrawRect(UiLayer.Window, bx0, by0, bx0 + 4f, by1, accent, 2f, 0);
            ui.DrawRect(UiLayer.Window, bx0, by0, bx1, by1, accent, 5f, 1.2f);
            ui.DrawText(UiLayer.Window, bx0 + 14f, by0 + (bh - th) / 2f, fb, White, fbSz, bx1 - bx0 - 20f);
        }

        DrawTelemetryBar(ui, s, x, mapBottom + 0.008f * u, w, telemetryH, u, map, cursorCell is { } c ? (c.LocalX, c.LocalZ) : null);
    }

    private void DrawMapOptionsDrawer(UiDraw ui, PlannerClientConfig s, float x, float y, float w, float h, float u)
    {
        var right = x + w;
        var bottom = y + h;

        var view3D = Is3DViewActive(s);
        var drawerBg = view3D ? new Color(14, 18, 28, 246) : CardBg;

        if (!s.MapOptionsOpen)
        {
            // Collapsed right-edge dock strip (never overlaps the map canvas).
            Place(ui, x, y);
            var expand = ui.Selectable("##opt_expand_strip", false, w, h);
            var r = ui.LastItem;
            var bg = r.Hovered || r.Focused ? new Color(46, 56, 82, 246) : drawerBg;
            ui.DrawRect(UiLayer.Window, r.MinX, r.MinY, r.MaxX, r.MaxY, bg, 0.005f * u, 0);
            ui.DrawRect(UiLayer.Window, r.MinX, r.MinY, r.MaxX, r.MaxY, r.Hovered ? Gold : GoldSoft, 0.005f * u, 1.2f);
            var (aw, ah) = ui.MeasureText("<", 0.019f * u);
            ui.DrawText(UiLayer.Window, x + (w - aw) / 2f, y + 0.014f * u, "<", Gold, 0.019f * u);

            var vertChars = "OPTIONS";
            var chY = y + 0.056f * u;
            var chSz = 0.013f * u;
            for (var i = 0; i < vertChars.Length; i++)
            {
                var ch = vertChars[i].ToString();
                var (cw, chH) = ui.MeasureText(ch, chSz);
                ui.DrawText(UiLayer.Window, x + (w - cw) / 2f, chY, ch, Soft, chSz);
                chY += chH + 0.003f * u;
            }
            ui.Tooltip("Open Map Options & Info Views (O)");
            if (expand)
            {
                s.MapOptionsOpen = true;
                SaveConfigLater();
            }
            return;
        }

        // Expanded Cities: Skylines / SimCity style Map Options drawer.
        ui.DrawRect(UiLayer.Window, x, y, right, bottom, drawerBg, 0.006f * u, 0);
        ui.DrawRect(UiLayer.Window, x, y, right, bottom, GoldSoft, 0.006f * u, 1.2f);

        var pad = 0.010f * u;
        var ix = x + pad;
        var iw = w - 2 * pad;
        var iright = ix + iw;
        var curY = y + pad;
        var gap = 0.006f * u;
        var btnH = 0.027f * u;
        var halfW = (iw - gap) / 2f;
        var map = _map;

        // Drawer title + collapse button.
        ui.DrawText(UiLayer.Window, ix, curY + 0.002f * u, "MAP OPTIONS", Gold, 0.015f * u);
        var colBtnW = 0.026f * u;
        if (DrawButton(ui, "opt_collapse", ">", iright - colBtnW, curY - 0.002f * u, colBtnW, 0.023f * u, u, false))
        {
            s.MapOptionsOpen = false;
            SaveConfigLater();
        }
        ui.Tooltip("Collapse Map Options (O)");
        curY += 0.025f * u;

        // ---- 1. VIEW & GRID ----
        ui.DrawText(UiLayer.Window, ix, curY, "VIEW & GRID", Soft, 0.013f * u);
        curY += 0.018f * u;

        // 2D Map | 3D View camera mode toggle.
        var camAvail = BirdsEyeCamera.Available;
        if (DrawButton(ui, "opt_view_2d", "2D Map", ix, curY, halfW, btnH, u, !s.View3D))
        {
            if (s.View3D)
            {
                s.View3D = false;
                SaveConfigLater();
                CancelNodeDrag();
            }
        }
        ui.Tooltip("Top-down 2D topographic map view (M)");
        if (DrawButton(ui, "opt_view_3d", "3D View", ix + halfW + gap, curY, halfW, btnH, u, s.View3D && camAvail, enabled: camAvail))
        {
            if (!s.View3D)
            {
                s.View3D = true;
                SaveConfigLater();
                CancelNodeDrag();
            }
        }
        ui.Tooltip(camAvail
            ? "Live 3D bird's-eye camera over your base (M). WASD/RMB pan, MMB or Arrows orbit, Wheel zooms, Q flips tilt."
            : "3D camera requires Kiln.Camera (camera.local_pose + camera.rendered_snapshot).");
        curY += btnH + gap;

        // Zoom row: - | 100% (or distance in 3D) | +
        var zBtnW = 0.030f * u;
        var zPctW = Math.Max(40f, iw - 2 * zBtnW - 2 * gap);
        if (DrawButton(ui, "opt_zoom_out", "-", ix, curY, zBtnW, btnH, u, false))
            AdjustZoom(1f / 1.35f);
        ui.DrawRect(UiLayer.Window, ix + zBtnW + gap, curY, ix + zBtnW + gap + zPctW, curY + btnH, PanelBg, 0.004f * u, 0);
        var zoomLbl = view3D ? $"{_cam3D.DistanceMetres:0} m" : $"{_zoom * 100f:0}%";
        var (zlW, zlH) = ui.MeasureText(zoomLbl, 0.0155f * u);
        ui.DrawText(UiLayer.Window, ix + zBtnW + gap + (zPctW - zlW) / 2f, curY + (btnH - zlH) / 2f, zoomLbl, White, 0.0155f * u);
        if (DrawButton(ui, "opt_zoom_in", "+", iright - zBtnW, curY, zBtnW, btnH, u, false))
            AdjustZoom(1.35f);
        curY += btnH + gap;

        // Fit Map / Reset Cam | Refresh
        if (DrawButton(ui, "opt_fit", view3D ? "Reset Cam" : "Fit Map", ix, curY, halfW, btnH, u, false) && map is not null)
            ResetViewToMap(map);
        if (DrawButton(ui, "opt_refresh", _scanning ? "Scanning..." : "Refresh", ix + halfW + gap, curY, halfW, btnH, u, false))
            RequestFreshMap();
        curY += btnH + gap;

        // Grid: ON/OFF | Contours: ON/OFF
        if (DrawButton(ui, "opt_grid", s.GridEnabled ? "Grid: ON" : "Grid: OFF", ix, curY, halfW, btnH, u, s.GridEnabled))
        {
            s.GridEnabled = !s.GridEnabled;
            SaveConfigLater();
        }
        if (DrawButton(ui, "opt_contours", s.ShowContours ? "Contours: ON" : "Contours: OFF", ix + halfW + gap, curY, halfW, btnH, u, s.ShowContours))
        {
            s.ShowContours = !s.ShowContours;
            SaveConfigLater();
            RequestBaseMapRerender();
        }
        curY += btnH + gap;

        // Grid size buttons: 0.5m, 1m, 2m, 4m, 8m
        var gsGap = 0.004f * u;
        var gsW = (iw - (GridSizes.Length - 1) * gsGap) / GridSizes.Length;
        for (var i = 0; i < GridSizes.Length; i++)
        {
            var sizeM = GridSizes[i];
            var bx = ix + i * (gsW + gsGap);
            var active = MathF.Abs(s.GridSizeMetres - sizeM) < 0.05f;
            var label = sizeM < 1f ? "0.5" : $"{sizeM:0}m";
            if (DrawButton(ui, $"opt_gs_{i}", label, bx, curY, gsW, btnH * 0.90f, u, active))
            {
                s.GridSizeMetres = sizeM;
                SaveConfigLater();
            }
        }
        curY += btnH * 0.90f + 0.011f * u;

        ui.DrawRect(UiLayer.Window, ix, curY, iright, curY + 1f, GoldSoft, 0, 0);
        curY += 0.009f * u;

        // ---- 2. INFO VIEWS (Cities: Skylines style color lenses) ----
        ui.DrawText(UiLayer.Window, ix, curY, "INFO VIEW", Gold, 0.014f * u);
        curY += 0.020f * u;

        var view = (MapInfoView)Math.Clamp(s.MapInfoView, 0, 3);
        void SetView(MapInfoView next)
        {
            if (s.MapInfoView == (int)next) return;
            s.MapInfoView = (int)next;
            SaveConfigLater();
            RequestBaseMapRerender();
        }

        if (DrawButton(ui, "view_topo", "Topographic", ix, curY, halfW, btnH, u, view == MapInfoView.Topographic))
            SetView(MapInfoView.Topographic);
        if (DrawButton(ui, "view_slope", "Slope", ix + halfW + gap, curY, halfW, btnH, u, view == MapInfoView.Slope))
            SetView(MapInfoView.Slope);
        curY += btnH + gap;
        if (DrawButton(ui, "view_elev", "Elevation", ix, curY, halfW, btnH, u, view == MapInfoView.Elevation))
            SetView(MapInfoView.Elevation);
        if (DrawButton(ui, "view_res", "Resources", ix + halfW + gap, curY, halfW, btnH, u, view == MapInfoView.Resources))
            SetView(MapInfoView.Resources);
        curY += btnH + 0.008f * u;

        // Compact Info View Legend card.
        var legH = 0.046f * u;
        ui.DrawRect(UiLayer.Window, ix, curY, iright, curY + legH, PanelBg, 0.004f * u, 0);
        var (activeElevMin, activeElevMax) = map is not null ? ActiveElevationRange(map, s) : (0f, 100f);
        DrawInfoViewLegend(ui, ix + 8f, curY + 5f, iw - 16f, legH - 10f, u, view, map, activeElevMin, activeElevMax);
        curY += legH + 0.006f * u;

        // Custom Elevation Range controls (Min / Max / Auto) when Elevation Info View is active.
        if (view == MapInfoView.Elevation && map is not null)
        {
            var rBtnH = 0.023f * u;
            var rStepW = 0.021f * u;
            var rGap = 0.004f * u;
            var autoW = 0.046f * u;
            var pairW = (iw - autoW - 2 * rGap) / 2f;
            var valW = Math.Max(34f, pairW - 2 * rStepW - 2 * rGap);
            var stepM = ui.HeldMods.HasFlag(KeyMods.Shift) ? 5f : ui.HeldMods.HasFlag(KeyMods.Alt) ? 1f : 2f;

            void AdjustElevRange(float dMin, float dMax)
            {
                if (s.ElevationRangeAuto)
                {
                    s.ElevationMinMetres = MathF.Floor(map.MinElevMetres);
                    s.ElevationMaxMetres = MathF.Max(s.ElevationMinMetres + 2f, MathF.Ceiling(map.MaxElevMetres));
                    s.ElevationRangeAuto = false;
                }
                var nextMin = s.ElevationMinMetres + dMin;
                var nextMax = s.ElevationMaxMetres + dMax;
                if (nextMax < nextMin + 1f)
                {
                    if (dMin != 0f) nextMin = nextMax - 1f;
                    else nextMax = nextMin + 1f;
                }
                s.ElevationMinMetres = Math.Clamp(nextMin, map.MinElevMetres - 20f, map.MaxElevMetres + 20f);
                s.ElevationMaxMetres = Math.Clamp(nextMax, s.ElevationMinMetres + 1f, map.MaxElevMetres + 40f);
                SaveConfigLater();
                RequestBaseMapRerender();
            }

            // Min stepper
            var mx = ix;
            if (DrawButton(ui, "elev_min_dec", "-", mx, curY, rStepW, rBtnH, u, false))
                AdjustElevRange(-stepM, 0f);
            ui.DrawRect(UiLayer.Window, mx + rStepW + rGap, curY, mx + rStepW + rGap + valW, curY + rBtnH, PanelBg, 0.003f * u, 0);
            var minTxt = $"{activeElevMin:0}m";
            var (mnW, mnH) = ui.MeasureText(minTxt, 0.0125f * u);
            ui.DrawText(UiLayer.Window, mx + rStepW + rGap + (valW - mnW) / 2f, curY + (rBtnH - mnH) / 2f, minTxt, s.ElevationRangeAuto ? Soft : White, 0.0125f * u);
            if (DrawButton(ui, "elev_min_inc", "+", mx + rStepW + rGap + valW + rGap, curY, rStepW, rBtnH, u, false))
                AdjustElevRange(stepM, 0f);
            ui.Tooltip("Adjust Elevation low bound (2 m; Shift = 5 m, Alt = 1 m).");

            // Max stepper
            var hx = ix + pairW + rGap;
            if (DrawButton(ui, "elev_max_dec", "-", hx, curY, rStepW, rBtnH, u, false))
                AdjustElevRange(0f, -stepM);
            ui.DrawRect(UiLayer.Window, hx + rStepW + rGap, curY, hx + rStepW + rGap + valW, curY + rBtnH, PanelBg, 0.003f * u, 0);
            var maxTxt = $"{activeElevMax:0}m";
            var (mxW, mxH) = ui.MeasureText(maxTxt, 0.0125f * u);
            ui.DrawText(UiLayer.Window, hx + rStepW + rGap + (valW - mxW) / 2f, curY + (rBtnH - mxH) / 2f, maxTxt, s.ElevationRangeAuto ? Soft : White, 0.0125f * u);
            if (DrawButton(ui, "elev_max_inc", "+", hx + rStepW + rGap + valW + rGap, curY, rStepW, rBtnH, u, false))
                AdjustElevRange(0f, stepM);
            ui.Tooltip("Adjust Elevation high bound (2 m; Shift = 5 m, Alt = 1 m).");

            // Auto reset toggle
            if (DrawButton(ui, "elev_auto", "Auto", iright - autoW, curY, autoW, rBtnH, u, s.ElevationRangeAuto))
            {
                if (!s.ElevationRangeAuto)
                {
                    s.ElevationRangeAuto = true;
                    SaveConfigLater();
                    RequestBaseMapRerender();
                }
            }
            ui.Tooltip("Reset elevation range to auto-fit the scanned base.");
            curY += rBtnH + 0.007f * u;
        }
        else
        {
            curY += 0.005f * u;
        }

        ui.DrawRect(UiLayer.Window, ix, curY, iright, curY + 1f, GoldSoft, 0, 0);
        curY += 0.009f * u;

        // ---- 3. MAP MARKERS / OVERLAYS ----
        ui.DrawText(UiLayer.Window, ix, curY, "MAP LAYERS", Gold, 0.014f * u);
        curY += 0.020f * u;

        int treeCount = 0, landmarkCount = 0, cropCount = 0, obstacleCount = 0;
        if (map is not null)
        {
            var ms = map.Snapshot.Markers;
            for (var i = 0; i < ms.Count; i++)
            {
                var k = ms[i].Kind;
                if (k is MapMarkerKind.Tree or MapMarkerKind.Sapling) treeCount++;
                else if (k is MapMarkerKind.Altar or MapMarkerKind.Station or MapMarkerKind.Storage or MapMarkerKind.Bed) landmarkCount++;
                else if (k == MapMarkerKind.Crop) cropCount++;
                else if (k == MapMarkerKind.Obstacle) obstacleCount++;
            }
        }

        bool DrawLayerToggle(string id, string label, int count, bool on, Color swatch, string tip)
        {
            var rowH = 0.029f * u;
            Place(ui, ix, curY);
            var clicked = ui.Selectable($"##{id}", on, iw, rowH);
            var r = ui.LastItem;
            var bg = on ? ButtonActive : r.Hovered || r.Focused ? new Color(54, 66, 94, 220) : PanelBg;
            var edge = on ? Gold : GoldSoft;
            ui.DrawRect(UiLayer.Window, r.MinX, r.MinY, r.MaxX, r.MaxY, bg, 0.004f * u, 0);
            ui.DrawRect(UiLayer.Window, r.MinX, r.MinY, r.MaxX, r.MaxY, edge, 0.004f * u, on ? 1.3f : 0.9f);

            var swR = 0.0055f * u;
            var swCx = r.MinX + 0.013f * u;
            var swCy = (r.MinY + r.MaxY) * 0.5f;
            ui.DrawRect(UiLayer.Window, swCx - swR, swCy - swR, swCx + swR, swCy + swR, on ? swatch : new Color(swatch.R, swatch.G, swatch.B, 90), swR, 0);

            var lsz = 0.015f * u;
            var (_, lh) = ui.MeasureText(label, lsz);
            ui.DrawText(UiLayer.Window, swCx + swR + 0.008f * u, r.MinY + (rowH - lh) / 2f, label, on ? White : Soft, lsz);

            var statusText = count >= 0 ? $"{count}" : (on ? "ON" : "OFF");
            var (sw, sh) = ui.MeasureText(statusText, 0.0135f * u);
            ui.DrawText(UiLayer.Window, r.MaxX - sw - 0.010f * u, r.MinY + (rowH - sh) / 2f, statusText, on ? Gold : Soft, 0.0135f * u);
            ui.Tooltip(tip);
            curY += rowH + 0.005f * u;
            return clicked;
        }

        if (DrawLayerToggle("lyr_network", "Network", _networkItems.Count, s.ShowNetwork, new Color(236, 168, 86, 255),
            "Previously built roads, canals, bridges, and plots. Click any built edge on the map to restyle, edit, or remove it."))
        {
            s.ShowNetwork = !s.ShowNetwork;
            SaveConfigLater();
        }
        if (DrawLayerToggle("lyr_trees", "Trees", treeCount, s.ShowTrees, new Color(76, 178, 88, 255),
            "Standing wild trees and planted saplings (trunk bases only)."))
        {
            s.ShowTrees = !s.ShowTrees;
            SaveConfigLater();
        }
        if (DrawLayerToggle("lyr_landmarks", "Landmarks", landmarkCount, s.ShowLandmarks, Gold,
            "Flame Altar, workstations, storage chests, beds, and animal feeders."))
        {
            s.ShowLandmarks = !s.ShowLandmarks;
            SaveConfigLater();
        }
        if (DrawLayerToggle("lyr_crops", "Crops", cropCount, s.ShowCrops, new Color(186, 228, 92, 255),
            "Player-planted crops and garden beds."))
        {
            s.ShowCrops = !s.ShowCrops;
            SaveConfigLater();
        }
        if (DrawLayerToggle("lyr_obstacles", "Rocks & Ruins", obstacleCount, s.ShowObstacles, new Color(162, 170, 186, 255),
            "Giant mushrooms, ruined trees, boulders, and crystals."))
        {
            s.ShowObstacles = !s.ShowObstacles;
            SaveConfigLater();
        }
        if (DrawLayerToggle("lyr_hazards", "Hazards", -1, s.ShowHazards, new Color(246, 96, 42, 255),
            "Highlight Lava and Shroud Lava hazard zones on any Info View."))
        {
            s.ShowHazards = !s.ShowHazards;
            SaveConfigLater();
            RequestBaseMapRerender();
        }

        // Compact Landmarks color key at bottom of drawer when Landmarks are on.
        if (s.ShowLandmarks && bottom - curY > 0.068f * u)
        {
            curY += 0.004f * u;
            ui.DrawText(UiLayer.Window, ix, curY, "LANDMARK KEY", Soft, 0.012f * u);
            curY += 0.016f * u;
            void KeyPair(float kx, float ky, Color col, string name)
            {
                ui.DrawRect(UiLayer.Window, kx, ky + 3f, kx + 7f, ky + 10f, col, 2f, 0);
                ui.DrawText(UiLayer.Window, kx + 11f, ky, name, Soft, 0.0125f * u);
            }
            KeyPair(ix, curY, Gold, "Flame Altar");
            KeyPair(ix + halfW, curY, new Color(68, 212, 224, 255), "Workstation");
            curY += 0.017f * u;
            KeyPair(ix, curY, new Color(238, 168, 68, 255), "Storage Chest");
            KeyPair(ix + halfW, curY, new Color(196, 152, 238, 255), "Bed / Feeder");
        }
    }

    private static void DrawInfoViewLegend(UiDraw ui, float x, float y, float w, float h, float u, MapInfoView view, DecodedMap? map, float elevMin, float elevMax)
    {
        var sz = 0.0125f * u;
        if (view == MapInfoView.Slope)
        {
            var third = w / 3f;
            void Swatch(float sx, Color c, string lbl)
            {
                ui.DrawRect(UiLayer.Window, sx, y + 3f, sx + 9f, y + 12f, c, 2f, 0);
                ui.DrawText(UiLayer.Window, sx + 12f, y + 1f, lbl, White, sz);
            }
            Swatch(x, new Color(74, 178, 96, 255), "Flat");
            Swatch(x + third, new Color(224, 178, 68, 255), "Ramp");
            Swatch(x + 2 * third, new Color(216, 76, 68, 255), "Steep");
            ui.DrawText(UiLayer.Window, x, y + h * 0.54f, "<10% buildable · >25% cliff", Soft, 0.0118f * u);
        }
        else if (view == MapInfoView.Elevation)
        {
            const int steps = 16;
            var sw = w / steps;
            var barH = Math.Max(8f, h * 0.34f);
            for (var i = 0; i < steps; i++)
            {
                var t = i / (float)(steps - 1);
                Color c = t < 0.33f ? new Color(60, 126, 134, 255)
                    : t < 0.66f ? new Color(142, 186, 98, 255)
                    : t < 0.88f ? new Color(212, 146, 86, 255)
                    : new Color(236, 228, 218, 255);
                ui.DrawRect(UiLayer.Window, x + i * sw, y + 2f, x + (i + 1) * sw + 0.5f, y + 2f + barH, c, 0, 0);
            }
            var loLbl = map is not null ? $"{elevMin:0} m" : "Low";
            var hiLbl = map is not null ? $"{elevMax:0} m" : "High";
            ui.DrawText(UiLayer.Window, x, y + barH + 5f, loLbl, Soft, 0.012f * u);
            var hw = ui.MeasureText(hiLbl, 0.012f * u).Width;
            ui.DrawText(UiLayer.Window, x + w - hw, y + barH + 5f, hiLbl, White, 0.012f * u);
        }
        else if (view == MapInfoView.Resources)
        {
            var half = w / 2f;
            void Swatch(float sx, float sy, Color c, string lbl)
            {
                ui.DrawRect(UiLayer.Window, sx, sy + 2f, sx + 8f, sy + 10f, c, 2f, 0);
                ui.DrawText(UiLayer.Window, sx + 11f, sy, lbl, White, 0.012f * u);
            }
            Swatch(x, y, new Color(248, 184, 54, 255), "Ores / Clay");
            Swatch(x + half, y, new Color(118, 214, 88, 255), "Fertile Soil");
            Swatch(x, y + h * 0.52f, new Color(68, 232, 244, 255), "Luminous");
            Swatch(x + half, y + h * 0.52f, new Color(246, 96, 42, 255), "Lava");
        }
        else
        {
            ui.DrawText(UiLayer.Window, x, y + 1f, "Biome shaded relief + contours", White, 0.0122f * u, w);
            ui.DrawText(UiLayer.Window, x, y + h * 0.54f, "Gold border = Flame Altar zone", Soft, 0.0118f * u, w);
        }
    }

    private RoadPoint? TryGetSquareOrigin(PlannerClientConfig s)
    {
        if (IsDraggingHandle && _dragKind == DragKind.PlotCorner && _dragChainIdx >= 0 && _dragChainIdx < _plots.Count)
        {
            var p = _plots[_dragChainIdx].Shape;
            if (p.IsRectangle && p.Points.Count == 4)
                return p.Points[(_dragIndex + 2) % 4];
            return null;
        }
        if (!s.PolygonPlots && _activePlotPoints.Count == 1)
            return _activePlotPoints[0];
        return null;
    }

    private RoadPoint? TryGetCardinalOrigin()
    {
        if (IsDraggingHandle && _dragKind == DragKind.PlotCorner && _dragChainIdx >= 0 && _dragChainIdx < _plots.Count)
        {
            var p = _plots[_dragChainIdx].Shape;
            if (!p.IsRectangle && p.Points.Count > 1)
                return p.Points[(_dragIndex + p.Points.Count - 1) % p.Points.Count];
            return null;
        }

        if (IsDraggingHandle && _dragChainIdx >= 0 && _dragChainIdx < _chains.Count)
        {
            var chain = _chains[_dragChainIdx].Chain;
            if (_dragKind == DragKind.Anchor)
            {
                if (_dragIndex > 0 && _dragIndex - 1 < chain.Points.Count)
                    return chain.Points[_dragIndex - 1];
                if (_dragIndex == 0 && chain.Points.Count > 1)
                    return chain.Points[1];
            }
            else if (_dragKind == DragKind.Bend && _dragIndex >= 0 && _dragIndex < chain.Points.Count)
            {
                return chain.Points[_dragIndex];
            }
            return null;
        }

        if (_tool == PlannerTool.Plots)
            return _activePlotPoints.Count > 0 ? _activePlotPoints[^1] : null;

        if (_pendingBend is { } bend)
            return bend;
        if (_activeChain is { Chain.Points.Count: > 0 } active)
            return active.Chain.Points[^1];
        return null;
    }

    private bool DragPlotCorner(int plotIdx, int cornerIdx, RoadPoint moved)
    {
        if (plotIdx < 0 || plotIdx >= _plots.Count) return false;
        var plot = _plots[plotIdx].Shape;
        if (cornerIdx < 0 || cornerIdx >= plot.Points.Count) return false;

        if (plot.IsRectangle && plot.Points.Count == 4)
        {
            var opp = plot.Points[(cornerIdx + 2) % 4];
            if (Math.Abs(moved.CellX - opp.CellX) < 1 || Math.Abs(moved.CellZ - opp.CellZ) < 1)
                return false;
            var changed = plot.Points[cornerIdx] != moved;
            if (!changed) return false;
            plot.Points[cornerIdx] = moved;
            // Keep opposite corners axis-aligned depending on which adjacent vertex shares X vs Z.
            var adjA = (cornerIdx + 1) % 4;
            var adjB = (cornerIdx + 3) % 4;
            if ((cornerIdx & 1) == 0)
            {
                // Corners 0 and 2: adjA shares Z with moved, adjB shares X with moved.
                plot.Points[adjA] = new RoadPoint(opp.CellX, moved.CellZ);
                plot.Points[adjB] = new RoadPoint(moved.CellX, opp.CellZ);
            }
            else
            {
                // Corners 1 and 3: adjA shares X with moved, adjB shares Z with moved.
                plot.Points[adjA] = new RoadPoint(moved.CellX, opp.CellZ);
                plot.Points[adjB] = new RoadPoint(opp.CellX, moved.CellZ);
            }
            return true;
        }

        if (plot.Points[cornerIdx] == moved) return false;
        plot.Points[cornerIdx] = moved;
        return true;
    }

    private void DrawPlannedPlotsOverlay(
        UiDraw ui, PlannerClientConfig s, DecodedMap map,
        float drawX, float drawY, float drawW, float drawH,
        float u0, float v0, float u1, float v1, float u,
        (int LocalX, int LocalZ, int WorldX, int WorldZ)? cursorCell)
    {
        var mapRight = drawX + drawW;
        var mapBottom = drawY + drawH;

        // 1. Live in-progress plot preview (Rectangle rubber-band or Polygon outline).
        if (!IsDraggingHandle && _activePlotPoints.Count > 0 && cursorCell is { } cur)
        {
            var target = new RoadPoint(cur.WorldX, cur.WorldZ);
            if (!s.PolygonPlots)
            {
                var a = _activePlotPoints[0];
                var x0 = Math.Min(a.CellX, target.CellX);
                var x1 = Math.Max(a.CellX, target.CellX);
                var z0 = Math.Min(a.CellZ, target.CellZ);
                var z1 = Math.Max(a.CellZ, target.CellZ);
                var corners = new RoadPoint[] { new(x0, z0), new(x1, z0), new(x1, z1), new(x0, z1) };
                for (var i = 0; i < 4; i++)
                    DrawGuideLine(ui, map, corners[i], corners[(i + 1) % 4], drawX, drawY, drawW, drawH, u0, v0, u1, v1, CreativeGreen);

                if (WorldCellToScreen(map, target.CellX, target.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var tx, out var ty))
                {
                    var wM = Math.Abs(target.CellX - a.CellX) * 0.5f;
                    var dM = Math.Abs(target.CellZ - a.CellZ) * 0.5f;
                    DrawFloatingTag(ui, tx, ty, $"{wM:0.#} × {dM:0.#} m ({wM * dM:0.#} m²)", CreativeGreen, drawX, drawY, mapRight, mapBottom, u);
                }
            }
            else
            {
                for (var i = 0; i + 1 < _activePlotPoints.Count; i++)
                    DrawGuideLine(ui, map, _activePlotPoints[i], _activePlotPoints[i + 1], drawX, drawY, drawW, drawH, u0, v0, u1, v1, CreativeGreen);
                DrawGuideLine(ui, map, _activePlotPoints[^1], target, drawX, drawY, drawW, drawH, u0, v0, u1, v1, AccentBlue);
                if (_activePlotPoints.Count >= 2)
                    DrawGuideLine(ui, map, target, _activePlotPoints[0], drawX, drawY, drawW, drawH, u0, v0, u1, v1, new Color(AccentBlue.R, AccentBlue.G, AccentBlue.B, 110));

                if (WorldCellToScreen(map, target.CellX, target.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var tx, out var ty))
                {
                    var tail = _activePlotPoints[^1];
                    var segM = float.Hypot(target.CellX - tail.CellX, target.CellZ - tail.CellZ) * 0.5f;
                    var hint = _activePlotPoints.Count >= 3 ? $"{segM:0.#} m · RMB to close" : $"{segM:0.#} m";
                    DrawFloatingTag(ui, tx, ty, hint, AccentBlue, drawX, drawY, mapRight, mapBottom, u);
                }
            }

            // Draw placed in-progress corners.
            var apR = Math.Max(3.5f, 0.0046f * u);
            for (var i = 0; i < _activePlotPoints.Count; i++)
            {
                var p = _activePlotPoints[i];
                if (!WorldCellToScreen(map, p.CellX, p.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var px, out var py)) continue;
                ui.DrawRect(UiLayer.Window, px - apR - 1f, py - apR - 1f, px + apR + 1f, py + apR + 1f, new Color(0, 0, 0, 210), 2f, 0);
                ui.DrawRect(UiLayer.Window, px - apR, py - apR, px + apR, py + apR, i == 0 ? Gold : AccentBlue, 2f, 0);
            }
        }

        // 2. Draw crisp outline, corner drag pins, and clickable edge gate handles for every placed plot.
        var pinR = Math.Max(3.5f, 0.0048f * u);
        var gateR = Math.Max(3.8f, 0.0052f * u);
        for (var pi = 0; pi < _plots.Count; pi++)
        {
            var pp = _plots[pi];
            var plot = pp.Shape;
            var hasGate = pp.Profile.GateWidthCells > 0;
            var n = plot.Points.Count;
            if (n < 3) continue;

            var isSel = _selPlanKind == SelectedPlanKind.Plot && _selPlanIdx == pi;
            var isEdgeHov = _hoverPlanEdgeKind == SelectedPlanKind.Plot && _hoverPlanEdgeIdx == pi;
            var outlineCol = (_dragKind == DragKind.PlotCorner && _dragChainIdx == pi) || isSel
                ? Gold
                : isEdgeHov
                    ? White
                    : new Color(184, 242, 192, 210);
            for (var i = 0; i < n; i++)
                DrawGuideLine(ui, map, plot.Points[i], plot.Points[(i + 1) % n], drawX, drawY, drawW, drawH, u0, v0, u1, v1, outlineCol);
            if (isEdgeHov && !IsDraggingHandle && ui.Pointer is { } plotPtr)
                DrawFloatingTag(ui, plotPtr.X, plotPtr.Y, isSel ? $"Selected: {pp.StyleName}" : $"Click to select ({pp.StyleName})", isSel ? Gold : White, drawX, drawY, mapRight, mapBottom, u);

            // Edge midpoint gate handles when this plot's profile has an entrance opening.
            if (hasGate)
            {
                var activeEdge = ((plot.GateEdgeIndex % n) + n) % n;
                for (var ei = 0; ei < n; ei++)
                {
                    var a = plot.Points[ei];
                    var b = plot.Points[(ei + 1) % n];
                    var mx = (a.CellX + b.CellX) / 2;
                    var mz = (a.CellZ + b.CellZ) / 2;
                    if (!WorldCellToScreen(map, mx, mz, drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var gx, out var gy)) continue;

                    var isActive = ei == activeEdge;
                    var isHov = _hoverKind == DragKind.PlotGate && _hoverChainIdx == pi && _hoverIndex == ei;
                    var r = isActive ? gateR * 1.15f : isHov ? gateR * 1.1f : gateR * 0.78f;
                    var fill = isActive ? AccentBlue : isHov ? Gold : new Color(36, 46, 68, 220);
                    var rim = isActive || isHov ? White : GoldSoft;

                    ui.DrawRect(UiLayer.Window, gx - r - 1.5f, gy - r - 1.5f, gx + r + 1.5f, gy + r + 1.5f, new Color(0, 0, 0, 210), r, 0);
                    ui.DrawRect(UiLayer.Window, gx - r, gy - r, gx + r, gy + r, fill, r, 0);
                    ui.DrawRect(UiLayer.Window, gx - r - 1f, gy - r - 1f, gx + r + 1f, gy + r + 1f, rim, r, isActive || isHov ? 1.8f : 1.1f);

                    if (isHov && !IsDraggingHandle)
                        DrawFloatingTag(ui, gx, gy, isActive ? $"Entrance Gate ({pp.StyleName})" : $"Click to move Gate ({pp.StyleName})", AccentBlue, drawX, drawY, mapRight, mapBottom, u);
                }
            }

            // Draggable corner pins.
            for (var ci = 0; ci < n; ci++)
            {
                var wp = plot.Points[ci];
                if (!WorldCellToScreen(map, wp.CellX, wp.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var wx, out var wy)) continue;

                var isDragged = _dragKind == DragKind.PlotCorner && _dragChainIdx == pi && _dragIndex == ci;
                var isHovered = _hoverKind == DragKind.PlotCorner && _hoverChainIdx == pi && _hoverIndex == ci;
                var r = isDragged ? pinR * 1.45f : isHovered ? pinR * 1.3f : pinR;
                var fill = isDragged || isHovered ? Gold : White;
                var rim = isDragged || isHovered ? White : isSel ? Gold : CreativeGreen;

                ui.DrawRect(UiLayer.Window, wx - r - 1.5f, wy - r - 1.5f, wx + r + 1.5f, wy + r + 1.5f, new Color(0, 0, 0, 210), 2f, 0);
                ui.DrawRect(UiLayer.Window, wx - r, wy - r, wx + r, wy + r, fill, 2f, 0);
                ui.DrawRect(UiLayer.Window, wx - r - 1f, wy - r - 1f, wx + r + 1f, wy + r + 1f, rim, 2f, isDragged || isHovered || isSel ? 1.8f : 1.2f);

                if (isHovered && !IsDraggingHandle)
                    DrawFloatingTag(ui, wx, wy, plot.IsRectangle ? $"Drag corner ({pp.StyleName})" : $"Drag vertex ({pp.StyleName})", Gold, drawX, drawY, mapRight, mapBottom, u);
            }
        }
    }

    private void DrawPlannedRoadsOverlay(
        UiDraw ui, PlannerClientConfig s, DecodedMap map,
        float drawX, float drawY, float drawW, float drawH,
        float u0, float v0, float u1, float v1, float u,
        (int LocalX, int LocalZ, int WorldX, int WorldZ)? cursorCell)
    {
        var mapRight = drawX + drawW;
        var mapBottom = drawY + drawH;

        // While dragging an anchor or bend handle, draw affected segment(s) smoothly with DrawRect (zero flicker).
        if (IsDraggingHandle && _dragKind is DragKind.Anchor or DragKind.Bend && _dragChainIdx >= 0 && _dragChainIdx < _chains.Count)
        {
            var draggedPc = _chains[_dragChainIdx];
            var draggedChain = draggedPc.Chain;
            var draggedProf = draggedPc.Profile;
            if (_dragKind == DragKind.Anchor)
            {
                if (_dragIndex > 0 && _dragIndex < draggedChain.Points.Count)
                    DrawLiveSegmentOrCurve(ui, draggedProf, map, draggedChain.Points[_dragIndex - 1], draggedChain.ControlAt(_dragIndex - 1),
                        draggedChain.Points[_dragIndex], drawX, drawY, drawW, drawH, u0, v0, u1, v1, u, showTag: true);
                if (_dragIndex >= 0 && _dragIndex + 1 < draggedChain.Points.Count)
                    DrawLiveSegmentOrCurve(ui, draggedProf, map, draggedChain.Points[_dragIndex], draggedChain.ControlAt(_dragIndex),
                        draggedChain.Points[_dragIndex + 1], drawX, drawY, drawW, drawH, u0, v0, u1, v1, u, showTag: _dragIndex == 0);
            }
            else if (_dragKind == DragKind.Bend && _dragIndex >= 0 && _dragIndex + 1 < draggedChain.Points.Count)
            {
                DrawLiveSegmentOrCurve(ui, draggedProf, map, draggedChain.Points[_dragIndex], draggedChain.ControlAt(_dragIndex),
                    draggedChain.Points[_dragIndex + 1], drawX, drawY, drawW, drawH, u0, v0, u1, v1, u, showTag: true);
            }
        }

        // Live preview while placing the next point (straight segment, curve bend guide, or full Bezier curve, including Auto-Bridge splits).
        var hoveringHandle = _hoverKind != DragKind.None || _hoverPlanEdgeKind != SelectedPlanKind.None || _hoverNetworkEntryId != 0;
        if (!IsDraggingHandle && !hoveringHandle && _activeChain is { Chain.Points.Count: > 0 } activePc && cursorCell is { } cur)
        {
            var active = activePc.Chain;
            var activeProf = activePc.Profile;
            var tail = active.Points[^1];
            var target = new RoadPoint(cur.WorldX, cur.WorldZ);
            if (s.CurvedRoads)
            {
                if (_pendingBend is { } bend)
                {
                    if (tail != target)
                        DrawLiveAimWithAutoBridge(ui, s, activeProf, map, tail, bend, target, drawX, drawY, drawW, drawH, u0, v0, u1, v1, u);
                    // Draw the placed bend handle pin while choosing the curve end.
                    if (WorldCellToScreen(map, bend.CellX, bend.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var bx, out var by))
                        DrawBendHandlePin(ui, bx, by, Math.Max(3.5f, 0.0046f * u), highlighted: true);
                }
                else if (_connectNode is not null)
                {
                    if (tail != target)
                        DrawLiveAimWithAutoBridge(ui, s, activeProf, map, tail, null, target, drawX, drawY, drawW, drawH, u0, v0, u1, v1, u);
                }
                else if (tail != target)
                {
                    DrawGuideLine(ui, map, tail, target, drawX, drawY, drawW, drawH, u0, v0, u1, v1, AccentBlue);
                    if (WorldCellToScreen(map, target.CellX, target.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var tx, out var ty))
                    {
                        var ddx = target.CellX - tail.CellX;
                        var ddz = target.CellZ - tail.CellZ;
                        var distM = MathF.Sqrt(ddx * ddx + ddz * ddz) * 0.5f;
                        DrawFloatingTag(ui, tx, ty, $"Click curve bend ({distM:0.#} m)", AccentBlue, drawX, drawY, mapRight, mapBottom, u);
                    }
                }
            }
            else if (tail != target)
            {
                DrawLiveAimWithAutoBridge(ui, s, activeProf, map, tail, null, target, drawX, drawY, drawW, drawH, u0, v0, u1, v1, u);
            }
        }

        // Draw bend handles & subtle tangent guide lines for every committed curved segment.
        var bendR = Math.Max(3.2f, 0.0042f * u);
        for (var ci = 0; ci < _chains.Count; ci++)
        {
            var pc = _chains[ci];
            var chain = pc.Chain;
            for (var si = 0; si < chain.SegmentCount; si++)
            {
                if (chain.ControlAt(si) is not { } ctrl) continue;
                var isDragged = _dragKind == DragKind.Bend && ci == _dragChainIdx && si == _dragIndex;
                var isHovered = _hoverKind == DragKind.Bend && ci == _hoverChainIdx && si == _hoverIndex;
                var guideColor = isDragged || isHovered
                    ? new Color(AccentBlue.R, AccentBlue.G, AccentBlue.B, 175)
                    : new Color(AccentBlue.R, AccentBlue.G, AccentBlue.B, 70);
                DrawGuideLine(ui, map, chain.Points[si], ctrl, drawX, drawY, drawW, drawH, u0, v0, u1, v1, guideColor);
                DrawGuideLine(ui, map, ctrl, chain.Points[si + 1], drawX, drawY, drawW, drawH, u0, v0, u1, v1, guideColor);

                if (!WorldCellToScreen(map, ctrl.CellX, ctrl.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var cx, out var cy))
                    continue;

                DrawBendHandlePin(ui, cx, cy, isDragged ? bendR * 1.4f : isHovered ? bendR * 1.25f : bendR, isDragged || isHovered);
                if (isHovered && !IsDraggingHandle)
                    DrawFloatingTag(ui, cx, cy, $"Drag curve ({pc.StyleName})", AccentBlue, drawX, drawY, mapRight, mapBottom, u);
            }
        }

        // Highlight selected or hovered planned chain centerlines so unbuilt edges can be clicked & styled directly.
        for (var ci = 0; ci < _chains.Count; ci++)
        {
            var pc = _chains[ci];
            var chain = pc.Chain;
            if (chain.SegmentCount == 0) continue;
            var isSel = _selPlanKind == SelectedPlanKind.Chain && _selPlanIdx == ci;
            var isEdgeHov = _hoverPlanEdgeKind == SelectedPlanKind.Chain && _hoverPlanEdgeIdx == ci;
            if (!isSel && !isEdgeHov) continue;

            var edgeCol = isEdgeHov ? White : new Color(Gold.R, Gold.G, Gold.B, 175);
            var thick = isEdgeHov ? 2.4f : 1.7f;
            for (var si = 0; si < chain.SegmentCount; si++)
                DrawNetworkEdge(ui, map, chain.Points[si], chain.ControlAt(si), chain.Points[si + 1], drawX, drawY, drawW, drawH, u0, v0, u1, v1, edgeCol, thick);

            if (isEdgeHov && !IsDraggingHandle && ui.Pointer is { } edgePtr)
                DrawFloatingTag(ui, edgePtr.X, edgePtr.Y, isSel ? $"Selected: {pc.StyleName}" : $"Click to select ({pc.StyleName})", isSel ? Gold : White, drawX, drawY, mapRight, mapBottom, u);
        }

        // Draw anchor pins for every chain.
        var pinR = Math.Max(3.5f, 0.0048f * u);
        for (var ci = 0; ci < _chains.Count; ci++)
        {
            var pc = _chains[ci];
            var chain = pc.Chain;
            var isSel = _selPlanKind == SelectedPlanKind.Chain && _selPlanIdx == ci;
            for (var i = 0; i < chain.Points.Count; i++)
            {
                var wp = chain.Points[i];
                if (!WorldCellToScreen(map, wp.CellX, wp.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var wx, out var wy))
                    continue;

                var isDragged = _dragKind == DragKind.Anchor && ci == _dragChainIdx && i == _dragIndex;
                var isHovered = _hoverKind == DragKind.Anchor && ci == _hoverChainIdx && i == _hoverIndex;
                var isJoin = _connectNode == wp;
                var isActiveTail = ReferenceEquals(pc, _activeChain) && i == chain.Points.Count - 1;
                var r = isDragged ? pinR * 1.45f : isHovered || isJoin ? pinR * 1.3f : isSel ? pinR * 1.12f : pinR;
                var fill = isDragged || isHovered || isJoin ? Gold : isActiveTail ? AccentBlue : White;
                var rim = isDragged || isHovered || isJoin || isActiveTail ? White : isSel ? Gold : pc.Profile.HasWater ? AccentBlue : GoldSoft;

                ui.DrawRect(UiLayer.Window, wx - r - 1.5f, wy - r - 1.5f, wx + r + 1.5f, wy + r + 1.5f, new Color(0, 0, 0, 210), 2f, 0);
                ui.DrawRect(UiLayer.Window, wx - r, wy - r, wx + r, wy + r, fill, 2f, 0);
                ui.DrawRect(UiLayer.Window, wx - r - 1f, wy - r - 1f, wx + r + 1f, wy + r + 1f, rim, 2f, isDragged || isHovered || isSel ? 1.8f : 1.2f);

                if (isHovered && !IsDraggingHandle)
                    DrawFloatingTag(ui, wx, wy, $"Drag node ({pc.StyleName})", Gold, drawX, drawY, mapRight, mapBottom, u);
            }
        }
    }

    private static void DrawBendHandlePin(UiDraw ui, float cx, float cy, float r, bool highlighted)
    {
        var fill = highlighted ? Gold : AccentBlue;
        var rim = White;
        ui.DrawRect(UiLayer.Window, cx - r - 1.5f, cy - r - 1.5f, cx + r + 1.5f, cy + r + 1.5f, new Color(0, 0, 0, 210), r, 0);
        ui.DrawRect(UiLayer.Window, cx - r, cy - r, cx + r, cy + r, fill, r, 0);
        ui.DrawRect(UiLayer.Window, cx - r - 1f, cy - r - 1f, cx + r + 1f, cy + r + 1f, rim, r, highlighted ? 1.8f : 1.2f);
    }

    private static void DrawFloatingTag(UiDraw ui, float x, float y, string text, Color border,
        float drawX, float drawY, float mapRight, float mapBottom, float u)
    {
        var tagSz = 0.015f * u;
        var (tw, th) = ui.MeasureText(text, tagSz);
        var bx = Math.Clamp(x + 14f, drawX + 6f, mapRight - tw - 18f);
        var by = Math.Clamp(y - th - 14f, drawY + 6f, mapBottom - th - 12f);
        ui.DrawRect(UiLayer.Window, bx - 6f, by - 4f, bx + tw + 6f, by + th + 4f, new Color(10, 14, 24, 225), 4f, 0);
        ui.DrawRect(UiLayer.Window, bx - 6f, by - 4f, bx + tw + 6f, by + th + 4f, border, 4f, 1.2f);
        ui.DrawText(UiLayer.Window, bx, by, text, White, tagSz);
    }

    private void DrawGuideLine(UiDraw ui, DecodedMap map, RoadPoint a, RoadPoint b,
        float drawX, float drawY, float drawW, float drawH, float u0, float v0, float u1, float v1, Color color)
    {
        var mapRight = drawX + drawW;
        var mapBottom = drawY + drawH;
        if (_active3DView is not null)
        {
            var dx = b.CellX - a.CellX;
            var dz = b.CellZ - a.CellZ;
            var cells = MathF.Sqrt(dx * dx + dz * dz);
            var steps = Math.Clamp((int)(cells * 0.8f), 2, 96);
            for (var i = 1; i < steps; i++)
            {
                var t = i / (float)steps;
                var cx = (int)MathF.Round(a.CellX + dx * t);
                var cz = (int)MathF.Round(a.CellZ + dz * t);
                if (WorldCellToScreen(map, cx, cz, drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var sx, out var sy))
                    ui.DrawRect(UiLayer.Window, sx - 1.3f, sy - 1.3f, sx + 1.3f, sy + 1.3f, color, 0, 0);
            }
            return;
        }
        var p0 = WorldCellToUnclampedScreen(map, a.CellX, a.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1);
        var p1 = WorldCellToUnclampedScreen(map, b.CellX, b.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1);
        var diff = p1 - p0;
        var pxLen = diff.Length();
        if (pxLen <= 2f) return;
        var sSteps = Math.Clamp((int)(pxLen / 10f), 2, 120);
        for (var i = 1; i < sSteps; i++)
        {
            var pt = p0 + diff * (i / (float)sSteps);
            if (pt.X >= drawX && pt.X <= mapRight && pt.Y >= drawY && pt.Y <= mapBottom)
                ui.DrawRect(UiLayer.Window, pt.X - 1.2f, pt.Y - 1.2f, pt.X + 1.2f, pt.Y + 1.2f, color, 0, 0);
        }
    }

    private void DrawLiveAimWithAutoBridge(
        UiDraw ui, PlannerClientConfig s, RoadProfile activeProf, DecodedMap map,
        RoadPoint tail, RoadPoint? control, RoadPoint target,
        float drawX, float drawY, float drawW, float drawH,
        float u0, float v0, float u1, float v1, float u)
    {
        if (_tool == PlannerTool.Roads && !activeProf.IsBridge && s.AutoBridgeEnabled)
        {
            var pieces = BridgeAutoSplit.Analyze(
                tail, control, target, map, _footprint,
                s.AutoBridgeEnabled, s.AutoBridgeRavines, s.AutoBridgeRavineDepthMetres,
                roadHalfWidthCells: (int)MathF.Ceiling(activeProf.MaxOuterCells));
            if (pieces.Count > 1 || (pieces.Count == 1 && pieces[0].IsBridge))
            {
                var brProf = RoadProfile.BridgeFromConfig(s);
                if (s.AutoBridgeMatchWidth) brProf = brProf.WithAutoWidth(activeProf.RoadwayHalfCells());
                for (var i = 0; i < pieces.Count; i++)
                {
                    var piece = pieces[i];
                    DrawLiveSegmentOrCurve(ui, piece.IsBridge ? brProf : activeProf, map,
                        piece.A, piece.Control, piece.B,
                        drawX, drawY, drawW, drawH, u0, v0, u1, v1, u,
                        showTag: i == pieces.Count - 1,
                        overrideTagSuffix: piece.IsBridge ? $" · Auto-Bridge ({ActiveBridgeStyleLabel(s)})" : " · Auto-Bridge");
                }
                return;
            }
        }

        DrawLiveSegmentOrCurve(ui, activeProf, map, tail, control, target, drawX, drawY, drawW, drawH, u0, v0, u1, v1, u, showTag: true);
    }

    private void DrawBuiltNetworkOverlay(
        UiDraw ui, DecodedMap map,
        float drawX, float drawY, float drawW, float drawH,
        float u0, float v0, float u1, float v1, float u)
    {
        var items = _networkItems;
        var mapRight = drawX + drawW;
        var mapBottom = drawY + drawH;
        var nodeR = Math.Max(2.6f, 0.0034f * u);

        for (var idx = 0; idx < items.Count; idx++)
        {
            var item = items[idx];
            if (IsEntryBeingEdited(item.EntryId)) continue;

            var isSel = _selPlanKind == SelectedPlanKind.BuiltNetwork && _selNetworkEntryId == item.EntryId;
            var isHov = _hoverNetworkEntryId == item.EntryId;

            if (item.Plot is { } pp)
            {
                var pts = pp.Shape.Points;
                if (pts.Count < 3) continue;
                var col = isSel ? Gold : isHov ? White : new Color(118, 214, 146, 175);
                for (var i = 0; i < pts.Count; i++)
                    DrawNetworkEdge(ui, map, pts[i], null, pts[(i + 1) % pts.Count], drawX, drawY, drawW, drawH, u0, v0, u1, v1, col, isSel || isHov ? 2.2f : 1.4f);
                for (var i = 0; i < pts.Count; i++)
                {
                    if (!WorldCellToScreen(map, pts[i].CellX, pts[i].CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var sx, out var sy)) continue;
                    ui.DrawRect(UiLayer.Window, sx - nodeR, sy - nodeR, sx + nodeR, sy + nodeR, new Color(16, 22, 34, 220), nodeR, 0);
                    ui.DrawRect(UiLayer.Window, sx - nodeR, sy - nodeR, sx + nodeR, sy + nodeR, col, nodeR, isSel || isHov ? 1.6f : 1.1f);
                }
                if (isHov && !IsDraggingHandle && ui.Pointer is { } ptr)
                    DrawFloatingTag(ui, ptr.X, ptr.Y, $"Built: {item.StyleName} (click to edit)", col, drawX, drawY, mapRight, mapBottom, u);
            }
            else if (item.Chain is { } pc)
            {
                var pts = pc.Chain.Points;
                if (pts.Count < 2) continue;
                var baseCol = pc.Profile.IsBridge
                    ? new Color(242, 162, 92, 215)
                    : pc.Profile.HasWater || pc.Profile.LevelElevation
                        ? new Color(76, 198, 244, 195)
                        : new Color(228, 196, 118, 180);
                var col = isSel ? Gold : isHov ? White : baseCol;
                var thick = isSel || isHov ? 2.5f : pc.Profile.IsBridge ? 2.2f : 1.5f;

                for (var si = 0; si < pc.Chain.SegmentCount; si++)
                    DrawNetworkEdge(ui, map, pts[si], pc.Chain.ControlAt(si), pts[si + 1], drawX, drawY, drawW, drawH, u0, v0, u1, v1, col, thick);

                for (var i = 0; i < pts.Count; i++)
                {
                    if (!WorldCellToScreen(map, pts[i].CellX, pts[i].CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var sx, out var sy)) continue;
                    var r = isSel || isHov ? nodeR * 1.25f : nodeR;
                    ui.DrawRect(UiLayer.Window, sx - r, sy - r, sx + r, sy + r, new Color(16, 22, 34, 225), r, 0);
                    ui.DrawRect(UiLayer.Window, sx - r, sy - r, sx + r, sy + r, col, r, isSel || isHov ? 1.6f : 1.1f);
                }

                if (isHov && !IsDraggingHandle && ui.Pointer is { } ptr)
                    DrawFloatingTag(ui, ptr.X, ptr.Y, $"Built: {item.StyleName} (click to edit)", col, drawX, drawY, mapRight, mapBottom, u);
            }
        }
    }

    private void DrawNetworkEdge(
        UiDraw ui, DecodedMap map, RoadPoint a, RoadPoint? control, RoadPoint b,
        float drawX, float drawY, float drawW, float drawH,
        float u0, float v0, float u1, float v1, Color color, float halfThick)
    {
        var mapRight = drawX + drawW;
        var mapBottom = drawY + drawH;
        if (_active3DView is not null)
        {
            if (control is { } c3)
            {
                var approxC = MathF.Sqrt((c3.CellX - a.CellX) * (c3.CellX - a.CellX) + (c3.CellZ - a.CellZ) * (c3.CellZ - a.CellZ))
                    + MathF.Sqrt((b.CellX - c3.CellX) * (b.CellX - c3.CellX) + (b.CellZ - c3.CellZ) * (b.CellZ - c3.CellZ));
                var steps3 = Math.Clamp((int)(approxC * 1.1f), 8, 160);
                for (var i = 0; i <= steps3; i++)
                {
                    var (fx, fz) = RoadGeometry.EvalQuad(a, c3, b, i / (float)steps3);
                    if (WorldCellToScreen(map, (int)MathF.Round(fx), (int)MathF.Round(fz), drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var sx, out var sy))
                        ui.DrawRect(UiLayer.Window, sx - halfThick, sy - halfThick, sx + halfThick, sy + halfThick, color, 0.5f, 0);
                }
                return;
            }
            var dx3 = b.CellX - a.CellX;
            var dz3 = b.CellZ - a.CellZ;
            var len3 = MathF.Sqrt(dx3 * dx3 + dz3 * dz3);
            var sSteps3 = Math.Clamp((int)(len3 * 1.1f), 4, 160);
            for (var i = 0; i <= sSteps3; i++)
            {
                var t = i / (float)sSteps3;
                if (WorldCellToScreen(map, (int)MathF.Round(a.CellX + dx3 * t), (int)MathF.Round(a.CellZ + dz3 * t), drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var sx, out var sy))
                    ui.DrawRect(UiLayer.Window, sx - halfThick, sy - halfThick, sx + halfThick, sy + halfThick, color, 0.5f, 0);
            }
            return;
        }
        var p0 = WorldCellToUnclampedScreen(map, a.CellX, a.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1);
        var p1 = WorldCellToUnclampedScreen(map, b.CellX, b.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1);

        if (control is { } c)
        {
            var pc = WorldCellToUnclampedScreen(map, c.CellX, c.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1);
            var approxPx = Vector2.Distance(p0, pc) + Vector2.Distance(pc, p1);
            if (approxPx <= 1f) return;
            var steps = Math.Clamp((int)(approxPx / 5f), 6, 160);
            for (var i = 0; i <= steps; i++)
            {
                var t = i / (float)steps;
                var inv = 1f - t;
                var pt = inv * inv * p0 + 2f * inv * t * pc + t * t * p1;
                if (pt.X >= drawX && pt.X <= mapRight && pt.Y >= drawY && pt.Y <= mapBottom)
                    ui.DrawRect(UiLayer.Window, pt.X - halfThick, pt.Y - halfThick, pt.X + halfThick, pt.Y + halfThick, color, 0.5f, 0);
            }
            return;
        }

        var diff = p1 - p0;
        var pxLen = diff.Length();
        if (pxLen <= 1f) return;
        var sSteps = Math.Clamp((int)(pxLen / 5f), 2, 160);
        for (var i = 0; i <= sSteps; i++)
        {
            var pt = p0 + diff * (i / (float)sSteps);
            if (pt.X >= drawX && pt.X <= mapRight && pt.Y >= drawY && pt.Y <= mapBottom)
                ui.DrawRect(UiLayer.Window, pt.X - halfThick, pt.Y - halfThick, pt.X + halfThick, pt.Y + halfThick, color, 0.5f, 0);
        }
    }

    private static float DistanceSqPointToSegment(Vector2 p, Vector2 a, Vector2 b)
    {
        if (a.X < -1e4f || b.X < -1e4f) return float.MaxValue;
        var ab = b - a;
        var lenSq = ab.LengthSquared();
        if (lenSq < 1e-4f) return Vector2.DistanceSquared(p, a);
        var t = Math.Clamp(Vector2.Dot(p - a, ab) / lenSq, 0f, 1f);
        var proj = a + ab * t;
        return Vector2.DistanceSquared(p, proj);
    }

    private void DrawLiveSegmentOrCurve(
        UiDraw ui, RoadProfile profile, DecodedMap map, RoadPoint a, RoadPoint? control, RoadPoint b,
        float drawX, float drawY, float drawW, float drawH,
        float u0, float v0, float u1, float v1, float u, bool showTag, string? overrideTagSuffix = null)
    {
        var mapRight = drawX + drawW;
        var mapBottom = drawY + drawH;
        var stats = RoadGeometry.MeasureSegment(a, control, b, map.SampleWorldSurfaceCellY);
        var segColor = profile.IsBridge
            ? new Color(244, 168, 96, 255)
            : profile.LevelElevation
                ? AccentBlue
                : stats.SlopePercent > 30f ? ErrorCoral : stats.SlopePercent > 15f ? WarnAmber : AccentBlue;
        var pxPerCell = drawW / ((u1 - u0) * map.Width);
        if (_active3DView is not null)
        {
            var m0 = WorldCellToUnclampedScreen(map, b.CellX, b.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1);
            var m1 = WorldCellToUnclampedScreen(map, b.CellX + 2, b.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1);
            if (m0.X > -1e4f && m1.X > -1e4f)
                pxPerCell = Math.Clamp(Vector2.Distance(m0, m1) * 0.5f, 1.5f, 40f);
        }
        var halfRoadPx = profile.MaxOuterCells * pxPerCell;
        var edgeCol = new Color(segColor.R, segColor.G, segColor.B, 145);

        if (control is { } c)
        {
            // Faint tangent guides from anchors to bend handle.
            var guideCol = new Color(segColor.R, segColor.G, segColor.B, 95);
            DrawGuideLine(ui, map, a, c, drawX, drawY, drawW, drawH, u0, v0, u1, v1, guideCol);
            DrawGuideLine(ui, map, c, b, drawX, drawY, drawW, drawH, u0, v0, u1, v1, guideCol);

            var p0 = WorldCellToUnclampedScreen(map, a.CellX, a.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1);
            var pc = WorldCellToUnclampedScreen(map, c.CellX, c.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1);
            var p1 = WorldCellToUnclampedScreen(map, b.CellX, b.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1);
            if (p0.X < -1e4f || pc.X < -1e4f || p1.X < -1e4f) return;
            var approxPx = Vector2.Distance(p0, pc) + Vector2.Distance(pc, p1);
            if (approxPx <= 2f) return;

            var steps = Math.Clamp((int)(approxPx / 7f), 8, 200);
            for (var i = 0; i <= steps; i++)
            {
                var t = i / (float)steps;
                var inv = 1f - t;
                var pt = inv * inv * p0 + 2f * inv * t * pc + t * t * p1;
                if (pt.X >= drawX && pt.X <= mapRight && pt.Y >= drawY && pt.Y <= mapBottom)
                    ui.DrawRect(UiLayer.Window, pt.X - 2f, pt.Y - 2f, pt.X + 2f, pt.Y + 2f, segColor, 1f, 0);

                if (halfRoadPx >= 4f && (i & 1) == 0)
                {
                    var tan = 2f * inv * (pc - p0) + 2f * t * (p1 - pc);
                    var tanLen = tan.Length();
                    if (tanLen > 0.001f)
                    {
                        var perp = new Vector2(-tan.Y / tanLen, tan.X / tanLen);
                        var eL = pt + perp * halfRoadPx;
                        var eR = pt - perp * halfRoadPx;
                        if (eL.X >= drawX && eL.X <= mapRight && eL.Y >= drawY && eL.Y <= mapBottom)
                            ui.DrawRect(UiLayer.Window, eL.X - 1.5f, eL.Y - 1.5f, eL.X + 1.5f, eL.Y + 1.5f, edgeCol, 0, 0);
                        if (eR.X >= drawX && eR.X <= mapRight && eR.Y >= drawY && eR.Y <= mapBottom)
                            ui.DrawRect(UiLayer.Window, eR.X - 1.5f, eR.Y - 1.5f, eR.X + 1.5f, eR.Y + 1.5f, edgeCol, 0, 0);
                    }
                }
            }

            if (showTag)
            {
                var sign = stats.DeltaElevMetres >= 0.05f ? "+" : "";
                var baseTag = profile.IsBridge
                    ? $"{stats.LengthMetres:0.#} m · Bridge"
                    : profile.LevelElevation
                        ? $"{stats.LengthMetres:0.#} m · Level"
                        : $"{stats.LengthMetres:0.#} m · {sign}{stats.DeltaElevMetres:0.#} m ({stats.SlopePercent:0}%)";
                var tag = overrideTagSuffix is not null ? baseTag + overrideTagSuffix : baseTag;
                DrawFloatingTag(ui, p1.X, p1.Y, tag, segColor, drawX, drawY, mapRight, mapBottom, u);
            }
            return;
        }

        // Straight segment preview.
        var sp0 = WorldCellToUnclampedScreen(map, a.CellX, a.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1);
        var sp1 = WorldCellToUnclampedScreen(map, b.CellX, b.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1);
        if (sp0.X < -1e4f || sp1.X < -1e4f) return;
        var diff = sp1 - sp0;
        var pxLen = diff.Length();
        if (pxLen <= 2f) return;

        var sPerp = new Vector2(-diff.Y / pxLen, diff.X / pxLen);
        var sSteps = Math.Clamp((int)(pxLen / 7f), 2, 180);
        for (var i = 0; i <= sSteps; i++)
        {
            var pt = sp0 + diff * (i / (float)sSteps);
            if (pt.X >= drawX && pt.X <= mapRight && pt.Y >= drawY && pt.Y <= mapBottom)
                ui.DrawRect(UiLayer.Window, pt.X - 2f, pt.Y - 2f, pt.X + 2f, pt.Y + 2f, segColor, 1f, 0);

            if (halfRoadPx >= 4f && (i & 1) == 0)
            {
                var eL = pt + sPerp * halfRoadPx;
                var eR = pt - sPerp * halfRoadPx;
                if (eL.X >= drawX && eL.X <= mapRight && eL.Y >= drawY && eL.Y <= mapBottom)
                    ui.DrawRect(UiLayer.Window, eL.X - 1.5f, eL.Y - 1.5f, eL.X + 1.5f, eL.Y + 1.5f, edgeCol, 0, 0);
                if (eR.X >= drawX && eR.X <= mapRight && eR.Y >= drawY && eR.Y <= mapBottom)
                    ui.DrawRect(UiLayer.Window, eR.X - 1.5f, eR.Y - 1.5f, eR.X + 1.5f, eR.Y + 1.5f, edgeCol, 0, 0);
            }
        }

        if (showTag)
        {
            var sign = stats.DeltaElevMetres >= 0.05f ? "+" : "";
            var baseTag = profile.IsBridge
                ? $"{stats.LengthMetres:0.#} m · Bridge"
                : profile.LevelElevation
                    ? $"{stats.LengthMetres:0.#} m · Level"
                    : $"{stats.LengthMetres:0.#} m · {sign}{stats.DeltaElevMetres:0.#} m ({stats.SlopePercent:0}%)";
            var tag = overrideTagSuffix is not null ? baseTag + overrideTagSuffix : baseTag;
            DrawFloatingTag(ui, sp1.X, sp1.Y, tag, segColor, drawX, drawY, mapRight, mapBottom, u);
        }
    }

    private void UpdateHoveredNode(UiDraw ui, DecodedMap map, float drawX, float drawY, float drawW, float drawH,
        float u0, float v0, float u1, float v1, bool gamepad, float u)
    {
        _connectNode = null;
        if (IsDraggingHandle) return;
        _hoverKind = DragKind.None;
        _hoverChainIdx = -1;
        _hoverIndex = -1;
        _hoverPlanEdgeKind = SelectedPlanKind.None;
        _hoverPlanEdgeIdx = -1;
        _hoverNetworkEntryId = 0;
        if (gamepad || _building || _panning) return;
        if (ui.Pointer is not { } ptr) return;
        if (ptr.X < drawX || ptr.X > drawX + drawW || ptr.Y < drawY || ptr.Y > drawY + drawH) return;
        if (_active3DView is not null && IsOver3DCameraHud(ptr, drawX + drawW, drawY, u)) return;

        const float hitRadiusSq = 14f * 14f;
        var bestDistSq = hitRadiusSq;

        // While actively sketching a plot polygon/rectangle, avoid stealing clicks onto existing handles.
        if (_activePlotPoints.Count > 0) return;

        // While drawing a line, a click on a node joins the line to it. Only the line's own last node can still be dragged.
        if (_activeChain is { } drawing && _tool != PlannerTool.Plots)
        {
            var tail = drawing.Chain.Points[^1];
            void TryNode(RoadPoint wp)
            {
                if (!WorldCellToScreen(map, wp.CellX, wp.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var sx, out var sy)) return;
                var dSq = (ptr.X - sx) * (ptr.X - sx) + (ptr.Y - sy) * (ptr.Y - sy);
                if (dSq >= bestDistSq) return;
                bestDistSq = dSq;
                _connectNode = wp;
            }

            TryNode(tail);
            foreach (var pc in _chains)
                foreach (var wp in pc.Chain.Points)
                    TryNode(wp);
            if (config.Value.ShowNetwork)
                foreach (var item in _networkItems)
                    if (item.Chain is { } built && !IsEntryBeingEdited(item.EntryId))
                        foreach (var wp in built.Chain.Points)
                            TryNode(wp);

            if (_connectNode == tail)
            {
                _connectNode = null;
                if (_pendingBend is null)
                {
                    _hoverKind = DragKind.Anchor;
                    _hoverChainIdx = _chains.IndexOf(drawing);
                    _hoverIndex = drawing.Chain.Points.Count - 1;
                    if (_hoverChainIdx < 0) _hoverKind = DragKind.None;
                }
            }
            return;
        }
        if (_pendingBend.HasValue) return;

        // Hit-test both plots and road/canal chains regardless of active tool so any planned item can be dragged or selected.
        if (_activeChain is null)
        {
            for (var pi = 0; pi < _plots.Count; pi++)
            {
                var pp = _plots[pi];
                var plot = pp.Shape;
                var hasGate = pp.Profile.GateWidthCells > 0;
                var n = plot.Points.Count;
                for (var ci = 0; ci < n; ci++)
                {
                    var wp = plot.Points[ci];
                    if (!WorldCellToScreen(map, wp.CellX, wp.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var sx, out var sy)) continue;
                    var dSq = (ptr.X - sx) * (ptr.X - sx) + (ptr.Y - sy) * (ptr.Y - sy);
                    if (dSq < bestDistSq)
                    {
                        bestDistSq = dSq;
                        _hoverKind = DragKind.PlotCorner;
                        _hoverChainIdx = pi;
                        _hoverIndex = ci;
                    }
                }
                if (hasGate)
                {
                    for (var ei = 0; ei < n; ei++)
                    {
                        var a = plot.Points[ei];
                        var b = plot.Points[(ei + 1) % n];
                        var mx = (a.CellX + b.CellX) / 2;
                        var mz = (a.CellZ + b.CellZ) / 2;
                        if (!WorldCellToScreen(map, mx, mz, drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var sx, out var sy)) continue;
                        var dSq = (ptr.X - sx) * (ptr.X - sx) + (ptr.Y - sy) * (ptr.Y - sy);
                        if (dSq < bestDistSq)
                        {
                            bestDistSq = dSq;
                            _hoverKind = DragKind.PlotGate;
                            _hoverChainIdx = pi;
                            _hoverIndex = ei;
                        }
                    }
                }
            }
        }

        for (var ci = 0; ci < _chains.Count; ci++)
        {
            var chain = _chains[ci].Chain;
            for (var pi = 0; pi < chain.Points.Count; pi++)
            {
                var wp = chain.Points[pi];
                if (!WorldCellToScreen(map, wp.CellX, wp.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var sx, out var sy))
                    continue;
                var dSq = (ptr.X - sx) * (ptr.X - sx) + (ptr.Y - sy) * (ptr.Y - sy);
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    _hoverKind = DragKind.Anchor;
                    _hoverChainIdx = ci;
                    _hoverIndex = pi;
                }
            }
            for (var si = 0; si < chain.SegmentCount; si++)
            {
                if (chain.ControlAt(si) is not { } ctrl) continue;
                if (!WorldCellToScreen(map, ctrl.CellX, ctrl.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var sx, out var sy))
                    continue;
                var dSq = (ptr.X - sx) * (ptr.X - sx) + (ptr.Y - sy) * (ptr.Y - sy);
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    _hoverKind = DragKind.Bend;
                    _hoverChainIdx = ci;
                    _hoverIndex = si;
                }
            }
        }

        // Hit-test unbuilt planned edges (chains & plots) when no handle was hit and we're not mid-chain,
        // so players can click any planned edge directly to select & tweak width/style before building!
        if (_hoverKind == DragKind.None && _activeChain is null && (_chains.Count > 0 || _plots.Count > 0))
        {
            const float planEdgeHitSq = 9f * 9f;
            var bestPlanEdgeSq = planEdgeHitSq;
            for (var ci = 0; ci < _chains.Count; ci++)
            {
                var pc = _chains[ci];
                var pts = pc.Chain.Points;
                for (var si = 0; si < pc.Chain.SegmentCount; si++)
                {
                    var ctrl = pc.Chain.ControlAt(si);
                    if (ctrl is { } c)
                    {
                        const int segs = 12;
                        var prev = WorldCellToUnclampedScreen(map, pts[si].CellX, pts[si].CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1);
                        for (var k = 1; k <= segs; k++)
                        {
                            var (fx, fz) = RoadGeometry.EvalQuad(pts[si], c, pts[si + 1], k / (float)segs);
                            var next = WorldCellToUnclampedScreen(map, (int)MathF.Round(fx), (int)MathF.Round(fz), drawX, drawY, drawW, drawH, u0, v0, u1, v1);
                            var dSq = DistanceSqPointToSegment(ptr, prev, next);
                            if (dSq < bestPlanEdgeSq)
                            {
                                bestPlanEdgeSq = dSq;
                                _hoverPlanEdgeKind = SelectedPlanKind.Chain;
                                _hoverPlanEdgeIdx = ci;
                            }
                            prev = next;
                        }
                    }
                    else
                    {
                        var pa = WorldCellToUnclampedScreen(map, pts[si].CellX, pts[si].CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1);
                        var pb = WorldCellToUnclampedScreen(map, pts[si + 1].CellX, pts[si + 1].CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1);
                        var dSq = DistanceSqPointToSegment(ptr, pa, pb);
                        if (dSq < bestPlanEdgeSq)
                        {
                            bestPlanEdgeSq = dSq;
                            _hoverPlanEdgeKind = SelectedPlanKind.Chain;
                            _hoverPlanEdgeIdx = ci;
                        }
                    }
                }
            }
            for (var pi = 0; pi < _plots.Count; pi++)
            {
                var pts = _plots[pi].Shape.Points;
                for (var e = 0; e < pts.Count; e++)
                {
                    var pa = WorldCellToUnclampedScreen(map, pts[e].CellX, pts[e].CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1);
                    var pb = WorldCellToUnclampedScreen(map, pts[(e + 1) % pts.Count].CellX, pts[(e + 1) % pts.Count].CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1);
                    var dSq = DistanceSqPointToSegment(ptr, pa, pb);
                    if (dSq < bestPlanEdgeSq)
                    {
                        bestPlanEdgeSq = dSq;
                        _hoverPlanEdgeKind = SelectedPlanKind.Plot;
                        _hoverPlanEdgeIdx = pi;
                    }
                }
            }
        }

        // If no active-plan handle or planned edge was hit and we're not mid-chain, hit-test built Network overlay edges so clicking any built edge selects it!
        if (_hoverKind == DragKind.None && _hoverPlanEdgeKind == SelectedPlanKind.None && _activeChain is null && config.Value.ShowNetwork && _networkItems.Count > 0)
        {
            const float edgeHitSq = 8f * 8f;
            var bestEdgeSq = edgeHitSq;
            var items = _networkItems;
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (IsEntryBeingEdited(item.EntryId)) continue;

                if (item.Plot is { } pp)
                {
                    var pts = pp.Shape.Points;
                    for (var e = 0; e < pts.Count; e++)
                    {
                        var pa = WorldCellToUnclampedScreen(map, pts[e].CellX, pts[e].CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1);
                        var pb = WorldCellToUnclampedScreen(map, pts[(e + 1) % pts.Count].CellX, pts[(e + 1) % pts.Count].CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1);
                        var dSq = DistanceSqPointToSegment(ptr, pa, pb);
                        if (dSq < bestEdgeSq)
                        {
                            bestEdgeSq = dSq;
                            _hoverNetworkEntryId = item.EntryId;
                        }
                    }
                }
                else if (item.Chain is { } pc)
                {
                    var pts = pc.Chain.Points;
                    for (var si = 0; si < pc.Chain.SegmentCount; si++)
                    {
                        var ctrl = pc.Chain.ControlAt(si);
                        if (ctrl is { } c)
                        {
                            const int segs = 12;
                            var prev = WorldCellToUnclampedScreen(map, pts[si].CellX, pts[si].CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1);
                            for (var k = 1; k <= segs; k++)
                            {
                                var (fx, fz) = RoadGeometry.EvalQuad(pts[si], c, pts[si + 1], k / (float)segs);
                                var next = WorldCellToUnclampedScreen(map, (int)MathF.Round(fx), (int)MathF.Round(fz), drawX, drawY, drawW, drawH, u0, v0, u1, v1);
                                var dSq = DistanceSqPointToSegment(ptr, prev, next);
                                if (dSq < bestEdgeSq)
                                {
                                    bestEdgeSq = dSq;
                                    _hoverNetworkEntryId = item.EntryId;
                                }
                                prev = next;
                            }
                        }
                        else
                        {
                            var pa = WorldCellToUnclampedScreen(map, pts[si].CellX, pts[si].CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1);
                            var pb = WorldCellToUnclampedScreen(map, pts[si + 1].CellX, pts[si + 1].CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1);
                            var dSq = DistanceSqPointToSegment(ptr, pa, pb);
                            if (dSq < bestEdgeSq)
                            {
                                bestEdgeSq = dSq;
                                _hoverNetworkEntryId = item.EntryId;
                            }
                        }
                    }
                }
            }
        }
    }

    private enum MapClickAction { None, Place, FinishChain, EndDrag }

    private MapClickAction HandleMapInput(UiDraw ui, PlannerClientConfig s, DecodedMap map, float drawX, float drawY, float drawW, float drawH, bool gamepad)
    {
        var dt = (float)Math.Clamp(ui.DeltaSeconds, 0.001, 0.1);
        var span = 1f / _zoom;
        var action = MapClickAction.None;

        var panBits = Volatile.Read(ref _panKeys);
        if (panBits != 0)
        {
            var vx = ((panBits & PanBitD) != 0 ? 1f : 0f) - ((panBits & PanBitA) != 0 ? 1f : 0f);
            var vy = ((panBits & PanBitS) != 0 ? 1f : 0f) - ((panBits & PanBitW) != 0 ? 1f : 0f);
            var len = MathF.Sqrt(vx * vx + vy * vy);
            if (len > 0.001f)
            {
                const float wasdSpeed = 0.68f;
                _viewCenterX += (vx / len) * wasdSpeed * span * dt;
                _viewCenterY += (vy / len) * wasdSpeed * span * dt;
            }
        }

        var wheel = Interlocked.Exchange(ref _wheelNotches, 0);
        if (wheel != 0 && ui.Pointer is { } wp && wp.X >= drawX && wp.X <= drawX + drawW && wp.Y >= drawY && wp.Y <= drawY + drawH)
        {
            var halfBefore = 0.5f / _zoom;
            var relX = (wp.X - drawX) / drawW;
            var relY = (wp.Y - drawY) / drawH;
            var mapU = (_viewCenterX - halfBefore) + relX * (2f * halfBefore);
            var mapV = (_viewCenterY - halfBefore) + relY * (2f * halfBefore);

            var factor = MathF.Pow(1.22f, wheel);
            _zoom = Math.Clamp(_zoom * factor, MinZoom, MaxZoom);

            var halfAfter = 0.5f / _zoom;
            _viewCenterX = mapU - (relX - 0.5f) * (2f * halfAfter);
            _viewCenterY = mapV - (relY - 0.5f) * (2f * halfAfter);
        }

        var leftDown = ui.ButtonHeld(UiMouseButton.Left);
        var rightDown = ui.ButtonHeld(UiMouseButton.Right);
        var middleDown = ui.ButtonHeld(UiMouseButton.Middle);
        var panDown = rightDown || middleDown;

        if (ui.Pointer is { } ptr)
        {
            var overMap = ptr.X >= drawX && ptr.X <= drawX + drawW && ptr.Y >= drawY && ptr.Y <= drawY + drawH;

            if (leftDown && !_leftButtonWasDown && overMap && !_panning)
            {
                if (_hoverKind == DragKind.PlotGate && _hoverChainIdx >= 0 && _hoverChainIdx < _plots.Count)
                {
                    _plots[_hoverChainIdx].Shape.GateEdgeIndex = _hoverIndex;
                    SelectAndSyncPlanItem(SelectedPlanKind.Plot, _hoverChainIdx);
                    MarkSelectedEditTouched();
                    OnPlanEdited(immediatePreview: true);
                }
                else if (_hoverKind != DragKind.None)
                {
                    _dragKind = _hoverKind;
                    _dragChainIdx = _hoverChainIdx;
                    _dragIndex = _hoverIndex;
                    SelectAndSyncPlanItem(_hoverKind == DragKind.PlotCorner ? SelectedPlanKind.Plot : SelectedPlanKind.Chain, _hoverChainIdx);
                }
                else if (_hoverPlanEdgeKind != SelectedPlanKind.None)
                {
                    SelectAndSyncPlanItem(_hoverPlanEdgeKind, _hoverPlanEdgeIdx);
                }
                else if (_hoverNetworkEntryId != 0)
                {
                    SelectBuiltNetworkItem(s, _hoverNetworkEntryId);
                }
                else
                {
                    action = MapClickAction.Place;
                }
            }
            if (!leftDown && _leftButtonWasDown && IsDraggingHandle)
                action = MapClickAction.EndDrag;

            var panJustPressed = (rightDown && !_rightButtonWasDown) || (middleDown && !_middleButtonWasDown);
            if (!_panning && !IsDraggingHandle && panJustPressed && overMap)
            {
                _panning = true;
                _panStartPointer = ptr;
                _panLastPointer = ptr;
                _panMoved = false;
            }
            if (_panning && panDown)
            {
                var dx = ptr.X - _panLastPointer.X;
                var dy = ptr.Y - _panLastPointer.Y;
                _panLastPointer = ptr;
                if (Vector2.Distance(ptr, _panStartPointer) > 6f)
                    _panMoved = true;
                if (_panMoved)
                {
                    _viewCenterX -= (dx / drawW) * span;
                    _viewCenterY -= (dy / drawH) * span;
                }
            }
            if (!rightDown && _rightButtonWasDown && _panning && !_panMoved && overMap)
                action = MapClickAction.FinishChain;
        }

        if (!panDown)
        {
            _panning = false;
            _panMoved = false;
        }
        _leftButtonWasDown = leftDown;
        _rightButtonWasDown = rightDown;
        _middleButtonWasDown = middleDown;

        if (gamepad && _mapFocus && PadInput.Available)
        {
            var pad = PadInput.Read();
            if (pad.Connected)
            {
                if (pad.RightTrigger > 0.08f)
                    _zoom = Math.Clamp(_zoom * (1f + pad.RightTrigger * 1.6f * dt), MinZoom, MaxZoom);
                if (pad.LeftTrigger > 0.08f)
                    _zoom = Math.Clamp(_zoom / (1f + pad.LeftTrigger * 1.6f * dt), MinZoom, MaxZoom);

                var curSpan = 1f / _zoom;
                if (pad.RightStick.LengthSquared() > 0.01f)
                {
                    _viewCenterX += pad.RightStick.X * 0.65f * curSpan * dt;
                    _viewCenterY -= pad.RightStick.Y * 0.65f * curSpan * dt;
                }
                if (pad.LeftStick.LengthSquared() > 0.01f)
                {
                    _padCursorX = Math.Clamp(_padCursorX + pad.LeftStick.X * 0.55f * curSpan * dt, 0f, 1f);
                    _padCursorY = Math.Clamp(_padCursorY - pad.LeftStick.Y * 0.55f * curSpan * dt, 0f, 1f);
                }

                var stepCells = s.GridEnabled ? GridStepCells(s.GridSizeMetres) : 1;
                var stepU = stepCells / (float)Math.Max(1, map.Width);
                var stepV = stepCells / (float)Math.Max(1, map.Depth);
                if (ui.KeyPressed(UiKey.GamepadDpadLeft, repeat: true, claim: true)) _padCursorX = Math.Clamp(_padCursorX - stepU, 0f, 1f);
                if (ui.KeyPressed(UiKey.GamepadDpadRight, repeat: true, claim: true)) _padCursorX = Math.Clamp(_padCursorX + stepU, 0f, 1f);
                if (ui.KeyPressed(UiKey.GamepadDpadUp, repeat: true, claim: true)) _padCursorY = Math.Clamp(_padCursorY - stepV, 0f, 1f);
                if (ui.KeyPressed(UiKey.GamepadDpadDown, repeat: true, claim: true)) _padCursorY = Math.Clamp(_padCursorY + stepV, 0f, 1f);
            }
        }

        return action;
    }

    private static int GridStepCells(float gridSizeMetres) => Math.Max(1, (int)MathF.Round(gridSizeMetres * 2f));

    private static bool IsOver3DCameraHud(Vector2 ptr, float mapRight, float mapTop, float u)
    {
        var badgeSize = 0.030f * u;
        var tiltW = 0.068f * u;
        var x0 = mapRight - badgeSize - tiltW - 22f;
        var y0 = mapTop + 4f;
        var x1 = mapRight - 4f;
        var y1 = mapTop + 10f + badgeSize + 28f;
        return ptr.X >= x0 && ptr.X <= x1 && ptr.Y >= y0 && ptr.Y <= y1;
    }

    private MapClickAction Handle3DCameraInput(UiDraw ui, PlannerClientConfig s, DecodedMap map, float drawX, float drawY, float drawW, float drawH, bool gamepad, float u)
    {
        var dt = (float)Math.Clamp(ui.DeltaSeconds, 0.001, 0.1);
        var action = MapClickAction.None;

        var panSpeed = Math.Clamp(_cam3D.DistanceMetres * 0.85, 14.0, 95.0);
        var panBits = Volatile.Read(ref _panKeys);
        if (panBits != 0)
        {
            var vx = ((panBits & PanBitD) != 0 ? 1.0 : 0.0) - ((panBits & PanBitA) != 0 ? 1.0 : 0.0);
            var vf = ((panBits & PanBitW) != 0 ? 1.0 : 0.0) - ((panBits & PanBitS) != 0 ? 1.0 : 0.0);
            var len = Math.Sqrt(vx * vx + vf * vf);
            if (len > 0.001)
                _cam3D.PanGround(map, (vx / len) * panSpeed * dt, (vf / len) * panSpeed * dt);
        }

        // Arrow keys orbit yaw and tilt pitch smoothly when not typing.
        if (!UiWidgets.Input.TextActive)
        {
            if (ui.KeyPressed(UiKey.Left, repeat: true, claim: true)) _cam3D.Orbit(-0.08, 0.0);
            if (ui.KeyPressed(UiKey.Right, repeat: true, claim: true)) _cam3D.Orbit(0.08, 0.0);
            if (ui.KeyPressed(UiKey.Up, repeat: true, claim: true)) _cam3D.Orbit(0.0, 0.05);
            if (ui.KeyPressed(UiKey.Down, repeat: true, claim: true)) _cam3D.Orbit(0.0, -0.05);
        }

        var wheel = Interlocked.Exchange(ref _wheelNotches, 0);
        if (wheel != 0 && ui.Pointer is { } wp && wp.X >= drawX && wp.X <= drawX + drawW && wp.Y >= drawY && wp.Y <= drawY + drawH)
            _cam3D.ZoomByFactor(Math.Pow(0.86, wheel));

        var leftDown = ui.ButtonHeld(UiMouseButton.Left);
        var rightDown = ui.ButtonHeld(UiMouseButton.Right);
        var middleDown = ui.ButtonHeld(UiMouseButton.Middle);
        var altHeld = ui.HeldMods.HasFlag(KeyMods.Alt);
        var orbitDown = middleDown || (rightDown && altHeld);
        var panDown = rightDown && !altHeld;

        if (ui.Pointer is { } ptr)
        {
            var overMap = ptr.X >= drawX && ptr.X <= drawX + drawW && ptr.Y >= drawY && ptr.Y <= drawY + drawH &&
                !IsOver3DCameraHud(ptr, drawX + drawW, drawY, u);

            if (leftDown && !_leftButtonWasDown && overMap && !_panning && !_orbiting3D)
            {
                if (_hoverKind == DragKind.PlotGate && _hoverChainIdx >= 0 && _hoverChainIdx < _plots.Count)
                {
                    _plots[_hoverChainIdx].Shape.GateEdgeIndex = _hoverIndex;
                    SelectAndSyncPlanItem(SelectedPlanKind.Plot, _hoverChainIdx);
                    MarkSelectedEditTouched();
                    OnPlanEdited(immediatePreview: true);
                }
                else if (_hoverKind != DragKind.None)
                {
                    _dragKind = _hoverKind;
                    _dragChainIdx = _hoverChainIdx;
                    _dragIndex = _hoverIndex;
                    SelectAndSyncPlanItem(_hoverKind == DragKind.PlotCorner ? SelectedPlanKind.Plot : SelectedPlanKind.Chain, _hoverChainIdx);
                }
                else if (_hoverPlanEdgeKind != SelectedPlanKind.None)
                {
                    SelectAndSyncPlanItem(_hoverPlanEdgeKind, _hoverPlanEdgeIdx);
                }
                else if (_hoverNetworkEntryId != 0)
                {
                    SelectBuiltNetworkItem(s, _hoverNetworkEntryId);
                }
                else
                {
                    action = MapClickAction.Place;
                }
            }
            if (!leftDown && _leftButtonWasDown && IsDraggingHandle)
                action = MapClickAction.EndDrag;

            var orbitJustPressed = (middleDown && !_middleButtonWasDown) || (rightDown && !_rightButtonWasDown && altHeld);
            if (!_orbiting3D && !_panning && !IsDraggingHandle && orbitJustPressed && overMap)
            {
                _orbiting3D = true;
                _orbitLastPointer = ptr;
            }
            if (_orbiting3D && orbitDown)
            {
                var dx = ptr.X - _orbitLastPointer.X;
                var dy = ptr.Y - _orbitLastPointer.Y;
                _orbitLastPointer = ptr;
                if (MathF.Abs(dx) > 0.01f || MathF.Abs(dy) > 0.01f)
                    _cam3D.Orbit(dx * 0.0055, dy * 0.0045);
            }

            var panJustPressed = panDown && !_rightButtonWasDown;
            if (!_panning && !_orbiting3D && !IsDraggingHandle && panJustPressed && overMap)
            {
                _panning = true;
                _panStartPointer = ptr;
                _panLastPointer = ptr;
                _panMoved = false;
            }
            if (_panning && panDown)
            {
                var dx = ptr.X - _panLastPointer.X;
                var dy = ptr.Y - _panLastPointer.Y;
                _panLastPointer = ptr;
                if (Vector2.Distance(ptr, _panStartPointer) > 6f)
                    _panMoved = true;
                if (_panMoved)
                {
                    var mPerPx = _cam3D.DistanceMetres * 1.15 / Math.Max(300.0, drawH);
                    _cam3D.PanGround(map, -dx * mPerPx, dy * mPerPx);
                }
            }
            if (!rightDown && _rightButtonWasDown && _panning && !_panMoved && overMap)
                action = MapClickAction.FinishChain;
        }

        if (!orbitDown) _orbiting3D = false;
        if (!panDown) { _panning = false; _panMoved = false; }
        _leftButtonWasDown = leftDown;
        _rightButtonWasDown = rightDown;
        _middleButtonWasDown = middleDown;

        if (gamepad && _mapFocus && PadInput.Available)
        {
            var pad = PadInput.Read();
            if (pad.Connected)
            {
                if (pad.RightTrigger > 0.08f) _cam3D.ZoomByFactor(1.0 / (1.0 + pad.RightTrigger * 1.4 * dt));
                if (pad.LeftTrigger > 0.08f) _cam3D.ZoomByFactor(1.0 + pad.LeftTrigger * 1.4 * dt);
                if (pad.LeftStick.LengthSquared() > 0.01f)
                    _cam3D.PanGround(map, pad.LeftStick.X * panSpeed * dt, pad.LeftStick.Y * panSpeed * dt);
                if (pad.RightStick.LengthSquared() > 0.01f)
                    _cam3D.Orbit(pad.RightStick.X * 1.8 * dt, -pad.RightStick.Y * 1.2 * dt);

                var step = s.GridEnabled ? s.GridSizeMetres : 0.5;
                if (ui.KeyPressed(UiKey.GamepadDpadLeft, repeat: true, claim: true)) _cam3D.PanGround(map, -step, 0);
                if (ui.KeyPressed(UiKey.GamepadDpadRight, repeat: true, claim: true)) _cam3D.PanGround(map, step, 0);
                if (ui.KeyPressed(UiKey.GamepadDpadUp, repeat: true, claim: true)) _cam3D.PanGround(map, 0, step);
                if (ui.KeyPressed(UiKey.GamepadDpadDown, repeat: true, claim: true)) _cam3D.PanGround(map, 0, -step);
            }
        }

        return action;
    }

    private Vector2 WorldCellToUnclampedScreen(DecodedMap map, int worldX, int worldZ,
        float drawX, float drawY, float drawW, float drawH, float u0, float v0, float u1, float v1)
    {
        if (_active3DView is { } v3)
        {
            var proj = v3.Project(map.CellSurfaceWorldPos(worldX, worldZ, 0.14), _viewOrigin3D, _viewSize3D);
            return proj.WithinDepth && proj.Pixel is { } p ? p : new Vector2(-1e5f, -1e5f);
        }
        var mapU = (worldX - map.Snapshot.OriginCellX + 0.5f) / map.Width;
        var mapV = 1f - (worldZ - map.Snapshot.OriginCellZ + 0.5f) / map.Depth;
        return new Vector2(
            drawX + (mapU - u0) / (u1 - u0) * drawW,
            drawY + (mapV - v0) / (v1 - v0) * drawH);
    }

    private bool WorldCellToScreen(DecodedMap map, int worldX, int worldZ,
        float drawX, float drawY, float drawW, float drawH, float u0, float v0, float u1, float v1,
        out float sx, out float sy)
    {
        if (_active3DView is { } v3)
        {
            var proj = v3.Project(map.CellSurfaceWorldPos(worldX, worldZ, 0.14), _viewOrigin3D, _viewSize3D);
            if (proj.WithinDepth && proj.Pixel is { } p &&
                p.X >= drawX && p.X <= drawX + drawW && p.Y >= drawY && p.Y <= drawY + drawH)
            {
                sx = p.X;
                sy = p.Y;
                return true;
            }
            sx = 0;
            sy = 0;
            return false;
        }
        var mapU = (worldX - map.Snapshot.OriginCellX + 0.5f) / map.Width;
        var mapV = 1f - (worldZ - map.Snapshot.OriginCellZ + 0.5f) / map.Depth;
        if (mapU < u0 || mapU > u1 || mapV < v0 || mapV > v1)
        {
            sx = 0;
            sy = 0;
            return false;
        }
        sx = drawX + (mapU - u0) / (u1 - u0) * drawW;
        sy = drawY + (mapV - v0) / (v1 - v0) * drawH;
        return true;
    }

    private static void DrawGridOverlay(UiDraw ui, DecodedMap map, float gridSizeMetres, float drawX, float drawY, float drawW, float drawH,
        float u0, float v0, float u1, float v1)
    {
        var stepCells = GridStepCells(gridSizeMetres);
        var pxPerCellX = drawW / ((u1 - u0) * map.Width);
        var pxPerCellZ = drawH / ((v1 - v0) * map.Depth);
        var pxStep = Math.Min(pxPerCellX, pxPerCellZ) * stepCells;
        if (pxStep < 5f) return;

        var alpha = (byte)Math.Clamp((int)((pxStep - 3.5f) * 3.5f), 16, 70);
        var color = new Color(255, 255, 255, alpha);

        var minWorldX = map.Snapshot.OriginCellX + (int)MathF.Floor(u0 * map.Width);
        var maxWorldX = map.Snapshot.OriginCellX + (int)MathF.Ceiling(u1 * map.Width);
        var firstX = (int)MathF.Ceiling(minWorldX / (float)stepCells) * stepCells;
        for (var cx = firstX; cx <= maxWorldX; cx += stepCells)
        {
            var uPos = (cx - map.Snapshot.OriginCellX + 0.5f) / map.Width;
            var sx = drawX + (uPos - u0) / (u1 - u0) * drawW;
            if (sx >= drawX && sx <= drawX + drawW)
                ui.DrawRect(UiLayer.Window, sx, drawY, sx + 1f, drawY + drawH, color, 0, 0);
        }

        var minWorldZ = map.Snapshot.OriginCellZ + (int)MathF.Floor((1f - v1) * map.Depth);
        var maxWorldZ = map.Snapshot.OriginCellZ + (int)MathF.Ceiling((1f - v0) * map.Depth);
        var firstZ = (int)MathF.Ceiling(minWorldZ / (float)stepCells) * stepCells;
        for (var cz = firstZ; cz <= maxWorldZ; cz += stepCells)
        {
            var vPos = 1f - (cz - map.Snapshot.OriginCellZ + 0.5f) / map.Depth;
            var sy = drawY + (vPos - v0) / (v1 - v0) * drawH;
            if (sy >= drawY && sy <= drawY + drawH)
                ui.DrawRect(UiLayer.Window, drawX, sy, drawX + drawW, sy + 1f, color, 0, 0);
        }
    }

    private static bool IsMarkerVisible(PlannerClientConfig s, MapMarkerKind kind) => kind switch
    {
        MapMarkerKind.Tree or MapMarkerKind.Sapling => s.ShowTrees,
        MapMarkerKind.Altar or MapMarkerKind.Station or MapMarkerKind.Storage or MapMarkerKind.Bed => s.ShowLandmarks,
        MapMarkerKind.Crop => s.ShowCrops,
        MapMarkerKind.Obstacle => s.ShowObstacles,
        _ => false,
    };

    private static Color MarkerAccentColor(MapMarkerKind kind) => kind switch
    {
        MapMarkerKind.Tree => new Color(76, 178, 88, 255),
        MapMarkerKind.Sapling => new Color(148, 222, 114, 255),
        MapMarkerKind.Altar => Gold,
        MapMarkerKind.Station => new Color(68, 212, 224, 255),
        MapMarkerKind.Storage => new Color(238, 168, 68, 255),
        MapMarkerKind.Bed => new Color(196, 152, 238, 255),
        MapMarkerKind.Crop => new Color(186, 228, 92, 255),
        MapMarkerKind.Obstacle => new Color(162, 170, 186, 255),
        _ => White,
    };

    private void DrawMapMarkersOverlay(UiDraw ui, PlannerClientConfig s, DecodedMap map,
        float drawX, float drawY, float drawW, float drawH, float u0, float v0, float u1, float v1, float zoom)
    {
        var markers = map.Snapshot.Markers;
        var baseR = Math.Clamp(2.6f + zoom * 0.42f, 2.8f, 6.0f);
        var outline = new Color(10, 16, 14, 230);
        var trunkCore = new Color(156, 108, 66, 255);

        // Draw natural markers first, then base landmarks on top so Flame Altars & stations always stand out cleanly.
        for (var pass = 0; pass < 2; pass++)
        {
            for (var i = 0; i < markers.Count; i++)
            {
                var m = markers[i];
                if (!IsMarkerVisible(s, m.Kind)) continue;
                var isLandmark = m.IsLandmark;
                if ((pass == 0 && isLandmark) || (pass == 1 && !isLandmark)) continue;

                if (!WorldCellToScreen(map, m.CellX, m.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var mx, out var my))
                    continue;

                var accent = MarkerAccentColor(m.Kind);
                switch (m.Kind)
                {
                    case MapMarkerKind.Tree:
                    case MapMarkerKind.Sapling:
                    {
                        var r = m.Kind == MapMarkerKind.Sapling ? Math.Max(2.2f, baseR * 0.72f) : baseR;
                        var core = Math.Max(1.1f, r * 0.42f);
                        ui.DrawRect(UiLayer.Window, mx - r - 1f, my - r - 1f, mx + r + 1f, my + r + 1f, outline, r + 1f, 0);
                        ui.DrawRect(UiLayer.Window, mx - r, my - r, mx + r, my + r, accent, r, 0);
                        ui.DrawRect(UiLayer.Window, mx - core, my - core, mx + core, my + core, trunkCore, core, 0);
                        break;
                    }
                    case MapMarkerKind.Altar:
                    {
                        var r = Math.Clamp(baseR * 1.35f, 4.5f, 8.2f);
                        ui.DrawRect(UiLayer.Window, mx - r - 1.5f, my - r - 1.5f, mx + r + 1.5f, my + r + 1.5f, outline, 2f, 0);
                        ui.DrawRect(UiLayer.Window, mx - r, my - r, mx + r, my + r, Gold, 2f, 0);
                        ui.DrawRect(UiLayer.Window, mx - r * 0.45f, my - r * 0.45f, mx + r * 0.45f, my + r * 0.45f, new Color(255, 118, 42, 255), 1f, 0);
                        break;
                    }
                    case MapMarkerKind.Station:
                    case MapMarkerKind.Storage:
                    {
                        var r = Math.Clamp(baseR * 0.95f, 3.2f, 6.2f);
                        ui.DrawRect(UiLayer.Window, mx - r - 1f, my - r - 1f, mx + r + 1f, my + r + 1f, outline, 1.5f, 0);
                        ui.DrawRect(UiLayer.Window, mx - r, my - r, mx + r, my + r, accent, 1.5f, 0);
                        ui.DrawRect(UiLayer.Window, mx - 1.4f, my - 1.4f, mx + 1.4f, my + 1.4f, White, 0, 0);
                        break;
                    }
                    case MapMarkerKind.Bed:
                    {
                        var r = Math.Clamp(baseR * 0.88f, 3.0f, 5.8f);
                        ui.DrawRect(UiLayer.Window, mx - r - 1f, my - r - 1f, mx + r + 1f, my + r + 1f, outline, r + 1f, 0);
                        ui.DrawRect(UiLayer.Window, mx - r, my - r, mx + r, my + r, accent, r, 0);
                        break;
                    }
                    case MapMarkerKind.Crop:
                    {
                        var r = Math.Clamp(baseR * 0.62f, 2.0f, 4.2f);
                        ui.DrawRect(UiLayer.Window, mx - r - 0.8f, my - r - 0.8f, mx + r + 0.8f, my + r + 0.8f, outline, r + 0.8f, 0);
                        ui.DrawRect(UiLayer.Window, mx - r, my - r, mx + r, my + r, accent, r, 0);
                        break;
                    }
                    case MapMarkerKind.Obstacle:
                    {
                        var r = Math.Clamp(baseR * 0.78f, 2.6f, 5.2f);
                        ui.DrawRect(UiLayer.Window, mx - r - 1f, my - r - 1f, mx + r + 1f, my + r + 1f, outline, 1f, 0);
                        ui.DrawRect(UiLayer.Window, mx - r, my - r, mx + r, my + r, accent, 1f, 0);
                        break;
                    }
                }
            }
        }
    }

    private void DrawTelemetryBar(UiDraw ui, PlannerClientConfig s, float x, float y, float w, float h, float u, DecodedMap? map, (int X, int Z)? cell)
    {
        var barBg = Is3DViewActive(s) ? new Color(14, 18, 28, 244) : CardBg;
        ui.DrawRect(UiLayer.Window, x, y, x + w, y + h, barBg, 0.004f * u, 0);
        ui.DrawRect(UiLayer.Window, x, y, x + w, y + h, new Color(226, 196, 116, 48), 0.004f * u, 1f);

        var padX = 0.009f * u;
        var valSz = 0.0155f * u;
        var lblSz = 0.012f * u;
        var sepCol = new Color(255, 255, 255, 26);

        // Fixed 5-column layout so every piece of telemetry stays anchored and never jumps horizontally.
        var col1X = x;
        var col1W = w * 0.21f; // Pos (x, z)
        var col2X = col1X + col1W;
        var col2W = w * 0.14f; // Elev
        var col3X = col2X + col2W;
        var col3W = w * 0.32f; // Surface & Material Name
        var col4X = col3X + col3W;
        var col4W = w * 0.21f; // Nearby marker (tree, altar, station, chest, crop, obstacle)
        var col5X = col4X + col4W;
        var col5W = x + w - col5X; // Active Info View badge

        void DrawDivider(float dx) => ui.DrawRect(UiLayer.Window, dx, y + 5f, dx + 1f, y + h - 5f, sepCol, 0, 0);

        void DrawCell(float cx, float cw, string label, string value, Color valueColor)
        {
            var lx = cx + padX;
            var (lw, lh) = ui.MeasureText(label, lblSz);
            ui.DrawText(UiLayer.Window, lx, y + (h - lh) / 2f + 0.5f, label, GoldSoft, lblSz);
            var vx = lx + lw + 0.006f * u;
            var maxValW = Math.Max(20f, cx + cw - padX - vx);
            var (_, vh) = ui.MeasureText(value, valSz);
            ui.DrawText(UiLayer.Window, vx, y + (h - vh) / 2f, value, valueColor, valSz, maxValW);
        }

        DrawDivider(col2X);
        DrawDivider(col3X);
        DrawDivider(col4X);
        DrawDivider(col5X);

        if (map is not null && cell is { } c && map.TrySample(c.X, c.Z, out var elev, out var mat, out var flags))
        {
            var worldCellX = map.Snapshot.OriginCellX + c.X;
            var worldCellZ = map.Snapshot.OriginCellZ + c.Z;
            var worldX = worldCellX * 0.5f;
            var worldZ = worldCellZ * 0.5f;
            var kind = flags.HasFlag(TopoFlags.Water) ? "Water"
                : flags.HasFlag(TopoFlags.Building) ? "Building"
                : flags.HasFlag(TopoFlags.Road) ? "Road"
                : "Terrain";
            var matName = ResolveMaterialName(mat);
            var surfColor = flags.HasFlag(TopoFlags.Water) ? AccentBlue
                : flags.HasFlag(TopoFlags.Building) ? WarnAmber
                : White;

            MapMarker? nearMarker = null;
            if (map.Snapshot.Markers.Count > 0)
            {
                var bestScore = int.MaxValue;
                var markers = map.Snapshot.Markers;
                for (var i = 0; i < markers.Count; i++)
                {
                    var m = markers[i];
                    if (!IsMarkerVisible(s, m.Kind)) continue;
                    var dx = m.CellX - worldCellX;
                    var dz = m.CellZ - worldCellZ;
                    var dSq = dx * dx + dz * dz;
                    if (dSq > 5) continue; // within ~1 m
                    // Slightly prioritize base landmarks over trees if standing right beside each other.
                    var score = dSq * 10 + (m.Kind == MapMarkerKind.Altar ? 0 : m.IsLandmark ? 2 : 5);
                    if (score < bestScore)
                    {
                        bestScore = score;
                        nearMarker = m;
                    }
                }
            }

            DrawCell(col1X, col1W, "POS", $"{worldX:0.#}, {worldZ:0.#} m", White);
            DrawCell(col2X, col2W, "ELEV", $"{elev:0.0} m", White);
            DrawCell(col3X, col3W, kind.ToUpperInvariant(), matName, surfColor);
            if (nearMarker is { } nm)
            {
                var nearLabel = nm.Kind switch
                {
                    MapMarkerKind.Altar => "ALTAR",
                    MapMarkerKind.Station or MapMarkerKind.Storage or MapMarkerKind.Bed => "BASE",
                    MapMarkerKind.Crop => "CROP",
                    MapMarkerKind.Obstacle => "PROP",
                    _ => "TREE",
                };
                DrawCell(col4X, col4W, nearLabel, nm.Name, MarkerAccentColor(nm.Kind));
            }
            else
            {
                DrawCell(col4X, col4W, "OBJECT", "—", Soft);
            }
        }
        else
        {
            DrawCell(col1X, col1W, "POS", "—", Soft);
            DrawCell(col2X, col2W, "ELEV", "—", Soft);
            DrawCell(col3X, col3W, "SURFACE", "Hover map to inspect", Soft);
            DrawCell(col4X, col4W, "OBJECT", "—", Soft);
        }

        var viewName = (MapInfoView)Math.Clamp(s.MapInfoView, 0, 3) switch
        {
            MapInfoView.Slope => "Slope View",
            MapInfoView.Elevation => "Elevation",
            MapInfoView.Resources => "Resources",
            _ => "Topo View",
        };
        var (vw, vh2) = ui.MeasureText(viewName, 0.014f * u);
        ui.DrawText(UiLayer.Window, col5X + Math.Max(padX, col5W - vw - padX), y + (h - vh2) / 2f,
            viewName, s.MapInfoView == 0 ? Soft : Gold, 0.014f * u, col5W - 2 * padX);
    }

    private void DrawFooter(UiDraw ui, float left, float right, float y, float u, bool gamepad)
    {
        var barTop = y - 0.005f * u;
        var barBottom = y + 0.036f * u;
        ui.DrawRect(UiLayer.Window, left, barTop, right, barBottom, FooterBarBg, 0.004f * u, 0);
        ui.DrawRect(UiLayer.Window, left, barTop, right, barTop + 1.5f, GoldSoft, 0, 0);

        var midY = (barTop + barBottom) / 2f;
        var textSize = 0.0165f * u;
        var itemGap = 0.018f * u;
        var badgeGap = 0.006f * u;
        var curX = left + 0.010f * u;

        if (gamepad)
        {
            (UiPadButton Button, string Label)[] hints =
            [
                (UiPadButton.FaceBottom, _mapFocus ? "Place Point" : "Select"),
                (UiPadButton.FaceRight, _activeChain is not null || _activePlotPoints.Count > 0 ? "Finish" : "Close"),
                (UiPadButton.FaceLeft, TotalWaypointCount() > 0 ? "Undo Pt" : _undoCount > 0 ? "Undo Build" : "Refresh"),
                (UiPadButton.FaceTop, "Grid"),
                (UiPadButton.ShoulderLeft, _mapFocus ? "Sidebar" : "Map"),
                (UiPadButton.ShoulderRight, "Grid Size"),
                (UiPadButton.Menu, "Build"),
            ];
            var gh = 0.025f * u;
            foreach (var (btn, label) in hints)
            {
                var (lw, lh) = ui.MeasureText(label, textSize);
                if (curX + gh + badgeGap + lw > right - 0.006f * u) break;
                var gw = PadHints.DrawGlyph(ui, curX, midY, gh, btn);
                curX += gw > 0 ? gw + badgeGap : 0;
                ui.DrawText(UiLayer.Window, curX, midY - lh / 2f, label, FooterText, textSize);
                curX += lw + itemGap;
            }
        }
        else if (_tab is PlannerTab.RoadDetails or PlannerTab.CanalDetails or PlannerTab.BridgeDetails or PlannerTab.PlotDetails)
        {
            (UiImage? MouseIcon, string? KeyCap, string Label)[] hints =
            [
                (_icons.MouseLeft, null, "Drag Box / Edges / Corners"),
                (_icons.MouseRight, null, "Pan Cutaway"),
                (_icons.MouseWheel, null, "Zoom Cutaway"),
                (null, "E", "Back to Map"),
                (null, "TAB", "Close"),
            ];

            var capH = 0.024f * u;
            var mouseH = 0.025f * u;
            var mouseW = mouseH * (32f / 40f);
            foreach (var (mouseIcon, keyCap, label) in hints)
            {
                var (lw, lh) = ui.MeasureText(label, textSize);
                var badgeW = mouseIcon is not null ? mouseW : MeasureKeycapWidth(ui, keyCap!, capH, u);
                if (curX + badgeW + badgeGap + lw > right - 0.006f * u) break;

                if (mouseIcon is not null)
                    PlannerIcons.Draw(ui, mouseIcon, curX, midY - mouseH / 2f, mouseW, mouseH, KeycapFill);
                else
                    DrawKeycap(ui, keyCap!, curX, midY, badgeW, capH, u);

                curX += badgeW + badgeGap;
                ui.DrawText(UiLayer.Window, curX, midY - lh / 2f, label, FooterText, textSize);
                curX += lw + itemGap;
            }
        }
        else
        {
            var in3D = Is3DViewActive(config.Value);
            (UiImage? MouseIcon, string? KeyCap, string Label)[] hints = in3D
                ? [
                    (_icons.MouseLeft, null, "Place / Drag"),
                    (_icons.MouseRight, null, "Finish / Pan"),
                    (_icons.MouseWheel, null, "Zoom / Orbit"),
                    (null, "SPACE", "Build"),
                    (null, "WASD", "Pan"),
                    (null, "Q", "Tilt"),
                    (null, "M", "2D Map"),
                    (null, "SHIFT", "Cardinal"),
                    (null, "DEL", "Remove"),
                    (null, "V", _tool == PlannerTool.Plots ? "Shape" : "Curve"),
                    (null, "G", "Grid"),
                    (null, "Z", "Undo Pt"),
                    (null, "U", "Undo"),
                    (null, "TAB", "Close"),
                ]
                : [
                    (_icons.MouseLeft, null, "Place / Drag"),
                    (_icons.MouseRight, null, "Finish / Pan"),
                    (_icons.MouseWheel, null, "Zoom"),
                    (null, "SPACE", "Build"),
                    (null, "SHIFT", "Cardinal"),
                    (null, "WASD", "Pan"),
                    (null, "M", "3D View"),
                    (null, "E", "Details"),
                    (null, "O", "Map Opts"),
                    (null, "V", _tool == PlannerTool.Plots ? "Shape" : "Curve"),
                    (null, "G", "Grid"),
                    (null, "DEL", "Remove"),
                    (null, "Z", "Undo Pt"),
                    (null, "U", "Undo"),
                    (null, "TAB", "Close"),
                ];

            var capH = 0.024f * u;
            var mouseH = 0.025f * u;
            var mouseW = mouseH * (32f / 40f);
            foreach (var (mouseIcon, keyCap, label) in hints)
            {
                var (lw, lh) = ui.MeasureText(label, textSize);
                var badgeW = mouseIcon is not null ? mouseW : MeasureKeycapWidth(ui, keyCap!, capH, u);
                if (curX + badgeW + badgeGap + lw > right - 0.006f * u) break;

                if (mouseIcon is not null)
                    PlannerIcons.Draw(ui, mouseIcon, curX, midY - mouseH / 2f, mouseW, mouseH, KeycapFill);
                else
                    DrawKeycap(ui, keyCap!, curX, midY, badgeW, capH, u);

                curX += badgeW + badgeGap;
                ui.DrawText(UiLayer.Window, curX, midY - lh / 2f, label, FooterText, textSize);
                curX += lw + itemGap;
            }
        }
    }

    private static float MeasureKeycapWidth(UiDraw ui, string label, float capH, float u)
    {
        var capFont = 0.0138f * u;
        float tw;
        using (ui.Font(UiFont.GameBold))
            tw = ui.MeasureText(label, capFont).Width;
        return Math.Max(capH * 1.05f, tw + 0.012f * u);
    }

    private static void DrawKeycap(UiDraw ui, string label, float x, float midY, float w, float h, float u)
    {
        var top = midY - h / 2f;
        var rad = 0.0035f * u;
        var lip = Math.Max(1.8f, 0.0022f * u);
        var capFont = 0.0138f * u;

        // Cream keycap with darker lower lip, matching Kiln's game-look keycaps.
        ui.DrawRect(UiLayer.Window, x, top, x + w, top + h, KeycapShade, rad, 0);
        ui.DrawRect(UiLayer.Window, x, top, x + w, top + h - lip, KeycapFill, rad, 0);
        using (ui.Font(UiFont.GameBold))
        {
            var (tw, th) = ui.MeasureText(label, capFont);
            ui.DrawText(UiLayer.Window, x + (w - tw) / 2f, top + (h - lip - th) / 2f, label, KeycapInk, capFont);
        }
    }

    private void AdjustZoom(float factor)
    {
        if (Is3DViewActive(config.Value))
            _cam3D.ZoomByFactor(1.0 / factor);
        else
            _zoom = Math.Clamp(_zoom * factor, MinZoom, MaxZoom);
    }

    private void CycleGridSize(PlannerClientConfig s)
    {
        var idx = -1;
        for (var i = 0; i < GridSizes.Length; i++)
            if (MathF.Abs(GridSizes[i] - s.GridSizeMetres) < 0.05f) { idx = i; break; }
        s.GridSizeMetres = GridSizes[(idx + 1) % GridSizes.Length];
        SaveConfigLater();
    }

    private static bool DrawIconButton(UiDraw ui, string id, UiImage? icon, string label, float x, float y, float w, float h, float u, bool active, bool enabled = true)
    {
        Place(ui, x, y);
        var clicked = ui.Selectable($"##{id}", active, w, h) && enabled;
        var r = ui.LastItem;
        var bg = !enabled ? ButtonDisabled
            : active ? ButtonActive
            : r.Hovered || r.Focused ? new Color(62, 76, 108, 235)
            : ButtonFill;
        var edge = !enabled ? new Color(160, 160, 175, 45)
            : active || r.Focused ? Gold
            : GoldSoft;
        ui.DrawRect(UiLayer.Window, r.MinX, r.MinY, r.MaxX, r.MaxY, bg, 0.004f * u, 0);
        ui.DrawRect(UiLayer.Window, r.MinX, r.MinY, r.MaxX, r.MaxY, edge, 0.004f * u, enabled && (active || r.Focused) ? 1.5f : 1f);

        var size = 0.016f * u;
        var (tw, th) = ui.MeasureText(label, size);
        var textColor = !enabled ? new Color(180, 184, 196, 120) : active ? White : new Color(235, 235, 240, 235);
        var iconColor = !enabled ? new Color(180, 184, 196, 120) : active ? Gold : textColor;

        var iconSz = icon is not null ? h * 0.62f : 0f;
        var iconGap = icon is not null ? 0.006f * u : 0f;
        var contentW = iconSz + iconGap + tw;
        var startX = r.MinX + (w - contentW) / 2f;

        if (icon is not null)
            PlannerIcons.Draw(ui, icon, startX, r.MinY + (h - iconSz) / 2f, iconSz, iconSz, iconColor);

        ui.DrawText(UiLayer.Window, startX + iconSz + iconGap, r.MinY + (h - th) / 2f, label, textColor, size);
        return clicked;
    }

    private static bool DrawButton(UiDraw ui, string id, string label, float x, float y, float w, float h, float u, bool active, bool enabled = true)
    {
        Place(ui, x, y);
        var clicked = ui.Selectable($"##{id}", active, w, h) && enabled;
        var r = ui.LastItem;
        var bg = !enabled ? ButtonDisabled
            : active ? ButtonActive
            : r.Hovered || r.Focused ? new Color(62, 76, 108, 235)
            : ButtonFill;
        var edge = !enabled ? new Color(160, 160, 175, 45)
            : active || r.Focused ? Gold
            : GoldSoft;
        ui.DrawRect(UiLayer.Window, r.MinX, r.MinY, r.MaxX, r.MaxY, bg, 0.004f * u, 0);
        ui.DrawRect(UiLayer.Window, r.MinX, r.MinY, r.MaxX, r.MaxY, edge, 0.004f * u, enabled && (active || r.Focused) ? 1.5f : 1f);
        var size = 0.0165f * u;
        var (tw, th) = ui.MeasureText(label, size);
        var textColor = !enabled ? new Color(180, 184, 196, 120) : active ? White : new Color(235, 235, 240, 235);
        ui.DrawText(UiLayer.Window, r.MinX + (w - tw) / 2f, r.MinY + (h - th) / 2f, label, textColor, size);
        return clicked;
    }

    private static bool DrawPrimaryButton(UiDraw ui, string id, string label, float x, float y, float w, float h, float u, bool enabled)
    {
        Place(ui, x, y);
        var clicked = ui.Selectable($"##{id}", false, w, h) && enabled;
        var r = ui.LastItem;
        var bg = !enabled ? ButtonDisabled
            : r.Hovered || r.Focused ? BuildHover
            : BuildFill;
        var edge = !enabled ? new Color(160, 160, 175, 45)
            : r.Hovered || r.Focused ? White
            : Gold;
        ui.DrawRect(UiLayer.Window, r.MinX, r.MinY, r.MaxX, r.MaxY, bg, 0.004f * u, 0);
        ui.DrawRect(UiLayer.Window, r.MinX, r.MinY, r.MaxX, r.MaxY, edge, 0.004f * u, enabled ? 1.5f : 1f);
        var size = 0.0175f * u;
        var (tw, th) = ui.MeasureText(label, size);
        var textColor = !enabled ? new Color(180, 184, 196, 120) : White;
        ui.DrawText(UiLayer.Window, r.MinX + (w - tw) / 2f, r.MinY + (h - th) / 2f, label, textColor, size);
        return clicked;
    }

    /// <summary>
    /// Fills the screen's outermost pixels. Kiln's full-screen window has a border that its own drawing is clipped to, so
    /// a backdrop drawn in the window stops that far short of the screen edge.
    /// </summary>
    private static void FillScreenEdge(UiDraw ui, float w, float h, Color color)
    {
        var border = Math.Max(1f, MathF.Floor(ui.Scale));
        var e = MathF.Floor(0.5f + border * 0.5f);
        ui.DrawRect(UiLayer.Background, 0, 0, w, e, color, 0, 0);
        ui.DrawRect(UiLayer.Background, 0, h - e, w, h, color, 0, 0);
        ui.DrawRect(UiLayer.Background, 0, e, e, h - e, color, 0, 0);
        ui.DrawRect(UiLayer.Background, w - e, e, w, h - e, color, 0, 0);
    }

    private static void Place(UiDraw ui, float screenX, float screenY)
    {
        var c = ui.Cursor;
        ui.SetCursor(screenX - c.WindowX, screenY - c.WindowY);
    }
}
