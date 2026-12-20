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
            DimBackground = true,
            CloseOnEscape = true,
        });

        _menu.Opened += () =>
        {
            Interlocked.Exchange(ref _openedAt, Environment.TickCount64);
            Interlocked.Exchange(ref _panKeys, 0);
            _panning = false;
            _panMoved = false;
            _leftButtonWasDown = true; // ignore any click held when opening
            _padAWasDown = true;
            CancelNodeDrag();
            CancelCutawayDrag();
            _roadDropdownOpen = false;
            log.Info("planner menu opened");
        };

        _menu.Closed += () =>
        {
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
                var finished = _tool == PlannerTool.Plots ? FinishActivePlot() : FinishActiveChain();
                if (!finished)
                {
                    ui.CloseScreen();
                    return;
                }
            }
            if (padLB) _mapFocus = !_mapFocus;
            if (padRB) CycleGridSize(s);
            if (padStart) TriggerBuildRoad();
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
            if (ui.KeyPressed(UiKey.E, claim: true))
            {
                _tab = _tab == PlannerTab.Map
                    ? _tool switch
                    {
                        PlannerTool.Canals => PlannerTab.CanalDetails,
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

        var outerPad = 0.030f * u;
        var panelW = Math.Min(w - 2 * outerPad, 1.68f * u);
        var panelX = (w - panelW) / 2f;
        var panelY = outerPad;
        var panelH = h - 2 * outerPad;

        // Main outer frame.
        ui.DrawRect(UiLayer.Window, panelX, panelY, panelX + panelW, panelY + panelH, PanelBg, 0.008f * u, 0);
        ui.DrawRect(UiLayer.Window, panelX, panelY, panelX + panelW, panelY + panelH, GoldSoft, 0.008f * u, 1.5f);

        var pad = 0.020f * u;
        var headerH = 0.044f * u;
        var footerH = 0.042f * u;
        var creative = _state?.Creative == true;

        DrawHeaderBar(ui, s, panelX + pad, panelY + pad * 0.75f, panelW - 2 * pad, headerH, u, creative);

        var bodyTop = panelY + pad * 0.75f + headerH + 0.012f * u;
        var bodyBottom = panelY + panelH - footerH - 0.010f * u;
        var bodyH = bodyBottom - bodyTop;

        var sideW = Math.Clamp(panelW * 0.29f, 0.36f * u, 0.50f * u);
        var sideX = panelX + pad;
        var mapX = sideX + sideW + 0.016f * u;
        var mapW = panelX + panelW - pad - mapX;

        if (_tab == PlannerTab.RoadDetails)
        {
            DrawDetailsTab(ui, s, sideX, sideW, mapX, mapW, bodyTop, bodyH, u, creative, isCanal: false);
        }
        else if (_tab == PlannerTab.CanalDetails)
        {
            DrawDetailsTab(ui, s, sideX, sideW, mapX, mapW, bodyTop, bodyH, u, creative, isCanal: true);
        }
        else if (_tab == PlannerTab.PlotDetails)
        {
            DrawPlotDetailsTab(ui, s, sideX, sideW, mapX, mapW, bodyTop, bodyH, u, creative);
        }
        else
        {
            DrawSidebar(ui, s, sideX, bodyTop, sideW, bodyH, u, gamepad, creative);
            DrawMapArea(ui, s, mapX, bodyTop, mapW, bodyH, u, gamepad, padPlace);
        }

        DrawFooter(ui, panelX + pad, panelX + panelW - pad, panelY + panelH - footerH, u, gamepad);
    }

    private void DrawHeaderBar(UiDraw ui, PlannerClientConfig s, float x, float y, float w, float h, float u, bool creative)
    {
        var right = x + w;
        var profile = RoadProfile.FromConfig(s);
        var titleSz = 0.032f * u;
        float titleW;
        using (ui.Font(UiFont.GameBold))
        {
            titleW = ui.MeasureText("City Planner", titleSz).Width;
            ui.DrawText(UiLayer.Window, x, y + (h - titleSz) / 2f - 2f, "City Planner", White, titleSz);
        }

        // Top mode tabs: [ Map ] | [ Road Details ] | [ Canal Details ] | [ Plot Details ]
        var tabX = x + titleW + 0.020f * u;
        var tabH = 0.031f * u;
        var tabY = y + (h - tabH) / 2f;
        var tabGap = 0.007f * u;
        var mapTabW = 0.080f * u;
        var roadLabel = profile.HasDetails ? $"Road Details ({profile.TotalWidthMetres:0.#}m)" : "Road Details";
        var roadTabW = Math.Max(0.128f * u, ui.MeasureText(roadLabel, 0.016f * u).Width + 0.024f * u);
        var canalProfile = RoadProfile.CanalFromConfig(s);
        var canalLabel = $"Canal Details ({canalProfile.TotalWidthMetres:0.#}m)";
        var canalTabW = Math.Max(0.132f * u, ui.MeasureText(canalLabel, 0.016f * u).Width + 0.024f * u);
        const string plotLabel = "Plot Details";
        var plotTabW = Math.Max(0.118f * u, ui.MeasureText(plotLabel, 0.016f * u).Width + 0.024f * u);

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
        if (DrawButton(ui, "nav_tab_plot", plotLabel, tx3, tabY, plotTabW, tabH, u, _tab == PlannerTab.PlotDetails))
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
        var subAvailLeft = tx3 + plotTabW + 0.016f * u;
        var subMaxW = modeX - 0.018f * u - subAvailLeft;
        if (subMaxW > 80f)
        {
            var subDrawX = Math.Max(subAvailLeft, modeX - 0.018f * u - subW);
            ui.DrawText(UiLayer.Window, subDrawX, y + (h - subH) / 2f, subtitle, Soft, subSz, subMaxW);
        }

        ui.DrawRect(UiLayer.Window, x, y + h + 0.004f * u, right, y + h + 0.0055f * u, GoldSoft, 0, 0);
    }

    private void DrawSidebar(UiDraw ui, PlannerClientConfig s, float x, float y, float w, float h, float u, bool gamepad, bool creative)
    {
        var right = x + w;
        var curY = y;
        var map = _map;

        if (gamepad && !_mapFocus)
            ui.DrawRect(UiLayer.Window, x - 4, y - 4, right + 4, y + h + 4, Gold, 0.006f * u, 2f);

        // ---- MAP VIEW CONTROLS ----
        ui.DrawText(UiLayer.Window, x, curY, "MAP VIEW", Gold, 0.015f * u);
        curY += 0.021f * u;

        var btnH = 0.029f * u;
        var gap = 0.007f * u;
        var halfW = (w - gap) / 2f;

        // Zoom + Fit + Refresh row
        var zStepW = 0.034f * u;
        var zPctW = 0.064f * u;
        var restW = Math.Max(0.08f * u, w - 2 * zStepW - zPctW - 4 * gap);
        var fitW = restW * 0.42f;
        var refW = restW - fitW;
        var zx = x;
        if (DrawButton(ui, "zoom_out", "-", zx, curY, zStepW, btnH, u, false))
            AdjustZoom(1f / 1.35f);
        zx += zStepW + gap;
        ui.DrawRect(UiLayer.Window, zx, curY, zx + zPctW, curY + btnH, CardBg, 0.004f * u, 0);
        var zoomLabel = $"{_zoom * 100f:0}%";
        var (zlW, zlH) = ui.MeasureText(zoomLabel, 0.0165f * u);
        ui.DrawText(UiLayer.Window, zx + (zPctW - zlW) / 2f, curY + (btnH - zlH) / 2f, zoomLabel, White, 0.0165f * u);
        zx += zPctW + gap;
        if (DrawButton(ui, "zoom_in", "+", zx, curY, zStepW, btnH, u, false))
            AdjustZoom(1.35f);
        zx += zStepW + gap;
        if (DrawButton(ui, "zoom_fit", "Fit", zx, curY, fitW, btnH, u, false) && map is not null)
            ResetViewToMap(map);
        zx += fitW + gap;
        if (DrawButton(ui, "refresh_map", _scanning ? "..." : "Refresh", zx, curY, refW, btnH, u, false))
            RequestFreshMap();
        curY += btnH + 0.008f * u;

        // Toggles: Grid: ON/OFF | Contours: ON/OFF | Trees: ON/OFF
        var togW = (w - 2 * gap) / 3f;
        if (DrawButton(ui, "grid_toggle", s.GridEnabled ? "Grid: ON" : "Grid: OFF", x, curY, togW, btnH, u, s.GridEnabled))
        {
            s.GridEnabled = !s.GridEnabled;
            SaveConfigLater();
        }
        if (DrawButton(ui, "topo_toggle", s.ShowContours ? "Contours: ON" : "Contours: OFF", x + togW + gap, curY, togW, btnH, u, s.ShowContours))
        {
            s.ShowContours = !s.ShowContours;
            SaveConfigLater();
            RequestContourRerender();
        }
        if (DrawButton(ui, "tree_toggle", s.ShowTrees ? "Trees: ON" : "Trees: OFF", x + 2 * (togW + gap), curY, togW, btnH, u, s.ShowTrees))
        {
            s.ShowTrees = !s.ShowTrees;
            SaveConfigLater();
        }
        curY += btnH + 0.008f * u;

        // Grid size buttons: 0.5m, 1m, 2m, 4m, 8m
        ui.DrawText(UiLayer.Window, x, curY + 0.005f * u, "Grid", Soft, 0.016f * u);
        var gsStart = x + 0.048f * u;
        var gsW = (right - gsStart - (GridSizes.Length - 1) * gap) / GridSizes.Length;
        for (var i = 0; i < GridSizes.Length; i++)
        {
            var sizeM = GridSizes[i];
            var bx = gsStart + i * (gsW + gap);
            var active = MathF.Abs(s.GridSizeMetres - sizeM) < 0.05f;
            var label = sizeM < 1f ? "0.5m" : $"{sizeM:0}m";
            if (DrawButton(ui, $"gs_{i}", label, bx, curY, gsW, btnH, u, active))
            {
                s.GridSizeMetres = sizeM;
                SaveConfigLater();
            }
        }
        curY += btnH + 0.012f * u;

        ui.DrawRect(UiLayer.Window, x, curY, right, curY + 1.5f, GoldSoft, 0, 0);
        curY += 0.010f * u;

        // ---- TOOL SWITCH: ROADS | CANALS | PLOTS ----
        ui.DrawText(UiLayer.Window, x, curY, "TOOL", Gold, 0.015f * u);
        curY += 0.020f * u;
        var thirdW = (w - 2 * gap) / 3f;
        if (DrawButton(ui, "tool_roads", "Roads", x, curY, thirdW, btnH, u, _tool == PlannerTool.Roads))
            SetActiveTool(PlannerTool.Roads);
        if (DrawButton(ui, "tool_canals", "Canals", x + thirdW + gap, curY, thirdW, btnH, u, _tool == PlannerTool.Canals))
            SetActiveTool(PlannerTool.Canals);
        if (DrawButton(ui, "tool_plots", "Plots", x + 2 * (thirdW + gap), curY, thirdW, btnH, u, _tool == PlannerTool.Plots))
            SetActiveTool(PlannerTool.Plots);
        curY += btnH + 0.012f * u;

        var isCanal = _tool == PlannerTool.Canals;
        var isPlot = _tool == PlannerTool.Plots;

        // ---- ROAD / CANAL / PLOT SETTINGS ----
        var settingsTitle = isPlot ? "PLOT SETTINGS" : isCanal ? "CANAL SETTINGS" : "ROAD SETTINGS";
        ui.DrawText(UiLayer.Window, x, curY, settingsTitle, Gold, 0.015f * u);
        var detBtnW = 0.095f * u;
        if (DrawButton(ui, "open_road_details", "Details", right - detBtnW, curY - 0.004f * u, detBtnW, 0.024f * u, u, false))
        {
            _tab = isPlot ? PlannerTab.PlotDetails : isCanal ? PlannerTab.CanalDetails : PlannerTab.RoadDetails;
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
        var planCardH = 0.244f * u;
        var listBottom = y + h - planCardH - 0.010f * u;

        if (isPlot)
        {
            var plotProf = PlotProfile.FromConfig(s);
            // Quick Terrace Elevation & Gate bar (shown right below dropdown when closed).
            var elevRowY = curY + 0.032f * u + 0.008f * u;
            if (!_roadDropdownOpen)
            {
                var stepW = 0.028f * u;
                var elevGrpW = halfW + 0.018f * u;
                var elevValW = Math.Max(40f, elevGrpW - 2 * stepW - 2 * gap);
                if (DrawButton(ui, "map_elev_dec", "-", x, elevRowY, stepW, btnH, u, false, enabled: plotProf.ElevationOffsetCells > PlotProfile.MinOffsetCells))
                {
                    plotProf.ElevationOffsetCells--;
                    ApplyPlotProfileChange(s, plotProf, immediatePreview: true, presetName: null);
                }
                var sign = plotProf.ElevationOffsetCells > 0 ? "+" : "";
                if (DrawButton(ui, "map_elev_rst", $"Elev {sign}{plotProf.ElevationOffsetMetres:0.#}m", x + stepW + gap, elevRowY, elevValW, btnH, u, plotProf.ElevationOffsetCells != 0))
                {
                    if (plotProf.ElevationOffsetCells != 0)
                    {
                        plotProf.ElevationOffsetCells = 0;
                        ApplyPlotProfileChange(s, plotProf, immediatePreview: true, presetName: null);
                    }
                }
                if (DrawButton(ui, "map_elev_inc", "+", x + stepW + gap + elevValW + gap, elevRowY, stepW, btnH, u, false, enabled: plotProf.ElevationOffsetCells < PlotProfile.MaxOffsetCells))
                {
                    plotProf.ElevationOffsetCells++;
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
                    ApplyPlotProfileChange(s, plotProf, immediatePreview: true, presetName: null);
                }
                ui.Tooltip("Cycle gate width (Off / 2m / 3m / 4m). Click an edge marker on the map to move the gate.");
            }

            var maxDropH = Math.Max(0.08f * u, listBottom - curY - 0.036f * u);
            DrawPlotPresetDropdown(ui, s, x, curY, w, 0.032f * u, maxDropH, u, creative);
        }
        else
        {
            var maxDropH = Math.Max(0.08f * u, listBottom - curY - 0.036f * u);
            DrawPresetDropdown(ui, s, x, curY, w, 0.032f * u, maxDropH, u, creative, isCanal);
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

    private void DrawPresetDropdown(UiDraw ui, PlannerClientConfig s, float x, float y, float w, float boxH, float maxDropH, float u, bool creative, bool isCanal)
    {
        var activeName = isCanal ? s.ActiveCanalPreset : s.ActivePreset;
        var currentName = string.IsNullOrWhiteSpace(activeName) ? "Custom" : activeName;
        var specs = isCanal ? RoadPreset.CanalBuiltInSpecs : RoadPreset.BuiltInSpecs;
        var customRawList = isCanal ? s.CustomCanalPresets : s.CustomPresets;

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
                    ApplyCustomPreset(s, cp, isCanal);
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
                    ApplyBuiltInPreset(s, spec, creative, isCanal);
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
        var isPlot = _tool == PlannerTool.Plots;
        ui.DrawText(UiLayer.Window, ix, curY, isPlot ? "PLOT PLAN" : isCanal ? "CANAL PLAN" : "ROAD PLAN", Gold, 0.015f * u);
        var pts = TotalWaypointCount();
        var segs = isPlot ? _plotFootprint.PlotCount : _footprint.SegmentCount;
        var countLabel = isPlot
            ? (segs > 0
                ? $"{segs} plot{(segs == 1 ? "" : "s")} · {_plotFootprint.TotalAreaSqMetres:0.#} m²"
                : _activePlotPoints.Count > 0
                    ? (s.PolygonPlots
                        ? (_activePlotPoints.Count >= 3 ? "RMB or click start to close" : $"{_activePlotPoints.Count} corner(s) placed...")
                        : "Click opposite corner...")
                    : "Click map to place plot")
            : segs > 0
                ? $"{segs} seg{(segs == 1 ? "" : "s")} · {_footprint.TotalLengthMetres:0.#} m"
                : _pendingBend.HasValue ? "Click curve end..."
                : pts > 0 ? (s.CurvedRoads ? "Click curve bend..." : "Click next point...")
                : "Click map to start";
        var clW = ui.MeasureText(countLabel, 0.015f * u).Width;
        ui.DrawText(UiLayer.Window, ix + iw - clW, curY, countLabel, segs > 0 ? White : Soft, 0.015f * u);
        curY += 0.021f * u;

        var preview = _preview;
        var showFeedback = _actionFeedback is { Length: > 0 } && (_building || Environment.TickCount64 < _actionFeedbackUntilMs);

        if (_building)
        {
            ui.DrawText(UiLayer.Window, ix, curY, _actionFeedback ?? "Working...", AccentBlue, textSz, iw);
        }
        else if (segs == 0)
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
                    $"Curved mode: click Start, then Bend handle, then End. Drag any node or curve handle afterwards.",
                    Soft, 0.0155f * u, iw);
            else
                ui.DrawText(UiLayer.Window, ix, curY,
                    $"Left-click on the map to place {noun} waypoints. Right-click finishes a {noun} so you can start another.",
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
            if (isPlot)
            {
                var plotStats = preview.WaterCellsToFill > 0
                    ? $"Place {preview.CellsToPlace} · Cut {preview.CellsToCarve} · Water {preview.WaterCellsToFill}"
                    : $"Place {preview.CellsToPlace} · Cut {preview.CellsToCarve} · Perim {preview.MaxSlopePercent:0.#} m";
                ui.DrawText(UiLayer.Window, ix, curY, plotStats, preview.WaterCellsToFill > 0 ? AccentBlue : CreativeGreen, 0.0155f * u, iw);
            }
            else if (preview.WaterCellsToFill > 0)
            {
                var waterStats = $"Water {preview.WaterCellsToFill} · Place {preview.CellsToPlace} · Cut {preview.CellsToCarve}";
                ui.DrawText(UiLayer.Window, ix, curY, waterStats, AccentBlue, 0.0155f * u, iw);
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
        // Row 1: Undo Point | Clear | Undo Build (N)
        // Row 2: Build Road / Build Canal / Craft & Build (primary accent button)
        var btnH = 0.030f * u;
        var gap = 0.007f * u;
        var row2Y = y + h - pad - btnH;
        var row1Y = row2Y - gap - btnH;
        var triW = (iw - 2 * gap) / 3f;

        if (DrawButton(ui, "undo_pt", "Undo Pt", ix, row1Y, triW, btnH, u, false, enabled: !_building && pts > 0))
            UndoLastPoint();
        if (DrawButton(ui, "clear_plan", "Clear", ix + triW + gap, row1Y, triW, btnH, u, false, enabled: !_building && pts > 0))
            ClearRoadPlan();

        var undos = _undoCount;
        var undoLabel = undos > 0 ? $"Undo ({undos})" : "Undo";
        if (DrawButton(ui, "undo_build", undoLabel, ix + 2 * (triW + gap), row1Y, triW, btnH, u, false, enabled: !_building && undos > 0))
            TriggerUndoBuild();

        var canBuild = CanBuildNow();
        var buildLabel = _building ? "Building..." : WillCraftOnBuild() ? "Craft & Build" : isPlot ? "Build Plot" : isCanal ? "Build Canal" : "Build Road";
        if (DrawPrimaryButton(ui, "build_road", buildLabel, ix, row2Y, iw, btnH, u, enabled: canBuild))
            TriggerBuildRoad();
    }

    private void DrawMapArea(UiDraw ui, PlannerClientConfig s, float x, float y, float w, float h, float u, bool gamepad, bool padPlace)
    {
        var telemetryH = 0.036f * u;
        var mapH = h - telemetryH - 0.008f * u;
        var mapRight = x + w;
        var mapBottom = y + mapH;

        ui.DrawRect(UiLayer.Window, x, y, mapRight, mapBottom, MapBg, 0.006f * u, 0);
        ui.DrawRect(UiLayer.Window, x, y, mapRight, mapBottom, gamepad && _mapFocus ? Gold : GoldSoft, 0.006f * u, gamepad && _mapFocus ? 2f : 1.5f);

        var map = _map;
        var img = _mapImage;
        if (map is null || img is null || map.Width <= 0 || map.Depth <= 0)
        {
            var msg = _scanStatus ?? "Scanning base topography...";
            var (tw, th) = ui.MeasureText(msg, 0.022f * u);
            ui.DrawText(UiLayer.Window, x + (w - tw) / 2f, y + (mapH - th) / 2f, msg, Soft, 0.022f * u);
            DrawTelemetryBar(ui, x, mapBottom + 0.008f * u, w, telemetryH, u, null, null, s.ShowTrees);
            return;
        }

        var innerPad = 0.008f * u;
        var availW = w - 2 * innerPad;
        var availH = mapH - 2 * innerPad;
        var aspect = (float)map.Width / map.Depth;
        float drawW, drawH;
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
        var drawX = x + (w - drawW) / 2f;
        var drawY = y + (mapH - drawH) / 2f;

        // First compute pre-input UV window so we can hit-test existing waypoint nodes for click-hold dragging.
        var preHalf = 0.5f / _zoom;
        var preU0 = Math.Clamp(_viewCenterX, preHalf, 1f - preHalf) - preHalf;
        var preV0 = Math.Clamp(_viewCenterY, preHalf, 1f - preHalf) - preHalf;
        var preU1 = preU0 + 2f * preHalf;
        var preV1 = preV0 + 2f * preHalf;

        UpdateHoveredNode(ui, map, drawX, drawY, drawW, drawH, preU0, preV0, preU1, preV1, gamepad);

        var clickAction = HandleMapInput(ui, s, map, drawX, drawY, drawW, drawH, gamepad);

        var halfSpan = 0.5f / _zoom;
        _viewCenterX = Math.Clamp(_viewCenterX, halfSpan, 1f - halfSpan);
        _viewCenterY = Math.Clamp(_viewCenterY, halfSpan, 1f - halfSpan);
        var u0 = _viewCenterX - halfSpan;
        var v0 = _viewCenterY - halfSpan;
        var u1 = _viewCenterX + halfSpan;
        var v1 = _viewCenterY + halfSpan;

        Place(ui, drawX, drawY);
        ui.ImagePart(img, drawW, drawH, u0, v0, u1, v1);

        if (s.GridEnabled)
            DrawGridOverlay(ui, map, s.GridSizeMetres, drawX, drawY, drawW, drawH, u0, v0, u1, v1);

        if (s.ShowTrees && map.Snapshot.Trees.Count > 0)
            DrawTreeMarkersOverlay(ui, map, drawX, drawY, drawW, drawH, u0, v0, u1, v1, _zoom);

        (int LocalX, int LocalZ, int WorldX, int WorldZ)? cursorCell = null;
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

        var shiftCardinal = ui.HeldMods.HasFlag(KeyMods.Shift);
        string? cardinalAxis = null;
        if (cursorU is { } cu && cursorV is { } cv)
        {
            var rawCellX = map.Snapshot.OriginCellX + (int)MathF.Floor(cu * map.Width);
            var rawCellZ = map.Snapshot.OriginCellZ + (int)MathF.Floor((1f - cv) * map.Depth);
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

        // Apply active anchor/bend/plot-corner drag (zero PNG flicker during drag), gate click, or click-to-place / finish.
        if (IsDraggingHandle)
        {
            if (_dragKind == DragKind.PlotCorner && _dragChainIdx < _plots.Count)
            {
                if (cursorCell is { } dragCell)
                {
                    var moved = new RoadPoint(dragCell.WorldX, dragCell.WorldZ);
                    if (DragPlotCorner(_dragChainIdx, _dragIndex, moved))
                        OnPlanEdited(immediatePreview: false, recompositePng: false);
                }
            }
            else if (_dragChainIdx < _chains.Count)
            {
                var draggedChain = _chains[_dragChainIdx];
                if (cursorCell is { } dragCell)
                {
                    var moved = new RoadPoint(dragCell.WorldX, dragCell.WorldZ);
                    if (_dragKind == DragKind.Anchor && _dragIndex >= 0 && _dragIndex < draggedChain.Points.Count)
                    {
                        if (draggedChain.Points[_dragIndex] != moved)
                        {
                            draggedChain.Points[_dragIndex] = moved;
                            OnPlanEdited(immediatePreview: false, recompositePng: false);
                        }
                    }
                    else if (_dragKind == DragKind.Bend && _dragIndex >= 0 && _dragIndex < draggedChain.Controls.Count)
                    {
                        if (draggedChain.Controls[_dragIndex] != moved)
                        {
                            draggedChain.Controls[_dragIndex] = moved;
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
                AddWaypoint(new RoadPoint(cc.WorldX, cc.WorldZ));
        }
        else if (clickAction == MapClickAction.FinishChain)
        {
            if (_tool == PlannerTool.Plots)
                FinishActivePlot();
            else
                FinishActiveChain();
        }

        if (_tool == PlannerTool.Plots)
            DrawPlannedPlotsOverlay(ui, s, map, drawX, drawY, drawW, drawH, u0, v0, u1, v1, u, cursorCell);
        else
            DrawPlannedRoadsOverlay(ui, s, map, drawX, drawY, drawW, drawH, u0, v0, u1, v1, u, cursorCell);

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
        ui.DrawRect(UiLayer.Window, mapRight - badgeSize - 10, y + 10, mapRight - 10, y + 10 + badgeSize, new Color(10, 14, 24, 200), 4f, 0);
        ui.DrawRect(UiLayer.Window, mapRight - badgeSize - 10, y + 10, mapRight - 10, y + 10 + badgeSize, GoldSoft, 4f, 1f);
        var nw = ui.MeasureText("N", 0.018f * u).Width;
        ui.DrawText(UiLayer.Window, mapRight - 10 - (badgeSize + nw) / 2f, y + 10 + 0.005f * u, "N", Gold, 0.018f * u);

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

        DrawTelemetryBar(ui, x, mapBottom + 0.008f * u, w, telemetryH, u, map, cursorCell is { } c ? (c.LocalX, c.LocalZ) : null, s.ShowTrees);
    }

    private RoadPoint? TryGetSquareOrigin(PlannerClientConfig s)
    {
        if (IsDraggingHandle && _dragKind == DragKind.PlotCorner && _dragChainIdx >= 0 && _dragChainIdx < _plots.Count)
        {
            var p = _plots[_dragChainIdx];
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
        if (_tool == PlannerTool.Plots)
        {
            if (IsDraggingHandle && _dragKind == DragKind.PlotCorner && _dragChainIdx >= 0 && _dragChainIdx < _plots.Count)
            {
                var p = _plots[_dragChainIdx];
                if (!p.IsRectangle && p.Points.Count > 1)
                    return p.Points[(_dragIndex + p.Points.Count - 1) % p.Points.Count];
                return null;
            }
            if (_activePlotPoints.Count > 0)
                return _activePlotPoints[^1];
            return null;
        }

        if (IsDraggingHandle && _dragChainIdx >= 0 && _dragChainIdx < _chains.Count)
        {
            var chain = _chains[_dragChainIdx];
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

        if (_pendingBend is { } bend)
            return bend;
        if (_activeChain is { Points.Count: > 0 } active)
            return active.Points[^1];
        return null;
    }

    private bool DragPlotCorner(int plotIdx, int cornerIdx, RoadPoint moved)
    {
        if (plotIdx < 0 || plotIdx >= _plots.Count) return false;
        var plot = _plots[plotIdx];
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
        var plotProf = PlotProfile.FromConfig(s);
        var hasGate = plotProf.GateWidthCells > 0;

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
            var plot = _plots[pi];
            var n = plot.Points.Count;
            if (n < 3) continue;

            var outlineCol = _dragKind == DragKind.PlotCorner && _dragChainIdx == pi ? Gold : new Color(184, 242, 192, 210);
            for (var i = 0; i < n; i++)
                DrawGuideLine(ui, map, plot.Points[i], plot.Points[(i + 1) % n], drawX, drawY, drawW, drawH, u0, v0, u1, v1, outlineCol);

            // Edge midpoint gate handles when the profile has an entrance opening.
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
                        DrawFloatingTag(ui, gx, gy, isActive ? "Entrance Gate" : "Click to move Gate here", AccentBlue, drawX, drawY, mapRight, mapBottom, u);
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
                var rim = isDragged || isHovered ? White : CreativeGreen;

                ui.DrawRect(UiLayer.Window, wx - r - 1.5f, wy - r - 1.5f, wx + r + 1.5f, wy + r + 1.5f, new Color(0, 0, 0, 210), 2f, 0);
                ui.DrawRect(UiLayer.Window, wx - r, wy - r, wx + r, wy + r, fill, 2f, 0);
                ui.DrawRect(UiLayer.Window, wx - r - 1f, wy - r - 1f, wx + r + 1f, wy + r + 1f, rim, 2f, isDragged || isHovered ? 1.8f : 1.2f);

                if (isHovered && !IsDraggingHandle)
                    DrawFloatingTag(ui, wx, wy, plot.IsRectangle ? "Drag corner to resize" : "Drag corner", Gold, drawX, drawY, mapRight, mapBottom, u);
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

        var activeProfile = ActiveProfile(s);

        // While dragging an anchor or bend handle, draw affected segment(s) smoothly with DrawRect (zero flicker).
        if (IsDraggingHandle && _dragChainIdx < _chains.Count)
        {
            var draggedChain = _chains[_dragChainIdx];
            if (_dragKind == DragKind.Anchor)
            {
                if (_dragIndex > 0 && _dragIndex < draggedChain.Points.Count)
                    DrawLiveSegmentOrCurve(ui, activeProfile, map, draggedChain.Points[_dragIndex - 1], draggedChain.ControlAt(_dragIndex - 1),
                        draggedChain.Points[_dragIndex], drawX, drawY, drawW, drawH, u0, v0, u1, v1, u, showTag: true);
                if (_dragIndex >= 0 && _dragIndex + 1 < draggedChain.Points.Count)
                    DrawLiveSegmentOrCurve(ui, activeProfile, map, draggedChain.Points[_dragIndex], draggedChain.ControlAt(_dragIndex),
                        draggedChain.Points[_dragIndex + 1], drawX, drawY, drawW, drawH, u0, v0, u1, v1, u, showTag: _dragIndex == 0);
            }
            else if (_dragKind == DragKind.Bend && _dragIndex >= 0 && _dragIndex + 1 < draggedChain.Points.Count)
            {
                DrawLiveSegmentOrCurve(ui, activeProfile, map, draggedChain.Points[_dragIndex], draggedChain.ControlAt(_dragIndex),
                    draggedChain.Points[_dragIndex + 1], drawX, drawY, drawW, drawH, u0, v0, u1, v1, u, showTag: true);
            }
        }

        // Live preview while placing the next point (straight segment, curve bend guide, or full Bezier curve).
        var hoveringHandle = _hoverKind != DragKind.None;
        if (!IsDraggingHandle && !hoveringHandle && _activeChain is { Points.Count: > 0 } active && cursorCell is { } cur)
        {
            var tail = active.Points[^1];
            var target = new RoadPoint(cur.WorldX, cur.WorldZ);
            if (s.CurvedRoads)
            {
                if (_pendingBend is { } bend)
                {
                    if (tail != target)
                        DrawLiveSegmentOrCurve(ui, activeProfile, map, tail, bend, target, drawX, drawY, drawW, drawH, u0, v0, u1, v1, u, showTag: true);
                    // Draw the placed bend handle pin while choosing the curve end.
                    if (WorldCellToScreen(map, bend.CellX, bend.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var bx, out var by))
                        DrawBendHandlePin(ui, bx, by, Math.Max(3.5f, 0.0046f * u), highlighted: true);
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
                DrawLiveSegmentOrCurve(ui, activeProfile, map, tail, null, target, drawX, drawY, drawW, drawH, u0, v0, u1, v1, u, showTag: true);
            }
        }

        // Draw bend handles & subtle tangent guide lines for every committed curved segment.
        var bendR = Math.Max(3.2f, 0.0042f * u);
        for (var ci = 0; ci < _chains.Count; ci++)
        {
            var chain = _chains[ci];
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
                    DrawFloatingTag(ui, cx, cy, "Drag curve", AccentBlue, drawX, drawY, mapRight, mapBottom, u);
            }
        }

        // Draw anchor pins for every chain.
        var pinR = Math.Max(3.5f, 0.0048f * u);
        for (var ci = 0; ci < _chains.Count; ci++)
        {
            var chain = _chains[ci];
            for (var i = 0; i < chain.Points.Count; i++)
            {
                var wp = chain.Points[i];
                if (!WorldCellToScreen(map, wp.CellX, wp.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var wx, out var wy))
                    continue;

                var isDragged = _dragKind == DragKind.Anchor && ci == _dragChainIdx && i == _dragIndex;
                var isHovered = _hoverKind == DragKind.Anchor && ci == _hoverChainIdx && i == _hoverIndex;
                var isActiveTail = ReferenceEquals(chain, _activeChain) && i == chain.Points.Count - 1;
                var r = isDragged ? pinR * 1.45f : isHovered ? pinR * 1.3f : pinR;
                var fill = isDragged || isHovered ? Gold : isActiveTail ? AccentBlue : White;
                var rim = isDragged || isHovered || isActiveTail ? White : Gold;

                ui.DrawRect(UiLayer.Window, wx - r - 1.5f, wy - r - 1.5f, wx + r + 1.5f, wy + r + 1.5f, new Color(0, 0, 0, 210), 2f, 0);
                ui.DrawRect(UiLayer.Window, wx - r, wy - r, wx + r, wy + r, fill, 2f, 0);
                ui.DrawRect(UiLayer.Window, wx - r - 1f, wy - r - 1f, wx + r + 1f, wy + r + 1f, rim, 2f, isDragged || isHovered ? 1.8f : 1.2f);

                if (isHovered && !IsDraggingHandle)
                    DrawFloatingTag(ui, wx, wy, "Drag node", Gold, drawX, drawY, mapRight, mapBottom, u);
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

    private static void DrawGuideLine(UiDraw ui, DecodedMap map, RoadPoint a, RoadPoint b,
        float drawX, float drawY, float drawW, float drawH, float u0, float v0, float u1, float v1, Color color)
    {
        var mapRight = drawX + drawW;
        var mapBottom = drawY + drawH;
        var p0 = WorldCellToUnclampedScreen(map, a.CellX, a.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1);
        var p1 = WorldCellToUnclampedScreen(map, b.CellX, b.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1);
        var diff = p1 - p0;
        var pxLen = diff.Length();
        if (pxLen <= 2f) return;
        var steps = Math.Clamp((int)(pxLen / 10f), 2, 120);
        for (var i = 1; i < steps; i++)
        {
            var pt = p0 + diff * (i / (float)steps);
            if (pt.X >= drawX && pt.X <= mapRight && pt.Y >= drawY && pt.Y <= mapBottom)
                ui.DrawRect(UiLayer.Window, pt.X - 1.2f, pt.Y - 1.2f, pt.X + 1.2f, pt.Y + 1.2f, color, 0, 0);
        }
    }

    private static void DrawLiveSegmentOrCurve(
        UiDraw ui, RoadProfile profile, DecodedMap map, RoadPoint a, RoadPoint? control, RoadPoint b,
        float drawX, float drawY, float drawW, float drawH,
        float u0, float v0, float u1, float v1, float u, bool showTag)
    {
        var mapRight = drawX + drawW;
        var mapBottom = drawY + drawH;
        var stats = RoadGeometry.MeasureSegment(a, control, b, map.SampleWorldSurfaceCellY);
        var segColor = profile.LevelElevation
            ? AccentBlue
            : stats.SlopePercent > 30f ? ErrorCoral : stats.SlopePercent > 15f ? WarnAmber : AccentBlue;
        var pxPerCell = drawW / ((u1 - u0) * map.Width);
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
                var tag = profile.LevelElevation
                    ? $"{stats.LengthMetres:0.#} m · Level"
                    : $"{stats.LengthMetres:0.#} m · {sign}{stats.DeltaElevMetres:0.#} m ({stats.SlopePercent:0}%)";
                DrawFloatingTag(ui, p1.X, p1.Y, tag, segColor, drawX, drawY, mapRight, mapBottom, u);
            }
            return;
        }

        // Straight segment preview.
        var sp0 = WorldCellToUnclampedScreen(map, a.CellX, a.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1);
        var sp1 = WorldCellToUnclampedScreen(map, b.CellX, b.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1);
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
            var tag = profile.LevelElevation
                ? $"{stats.LengthMetres:0.#} m · Level"
                : $"{stats.LengthMetres:0.#} m · {sign}{stats.DeltaElevMetres:0.#} m ({stats.SlopePercent:0}%)";
            DrawFloatingTag(ui, sp1.X, sp1.Y, tag, segColor, drawX, drawY, mapRight, mapBottom, u);
        }
    }

    private void UpdateHoveredNode(UiDraw ui, DecodedMap map, float drawX, float drawY, float drawW, float drawH,
        float u0, float v0, float u1, float v1, bool gamepad)
    {
        if (IsDraggingHandle) return;
        _hoverKind = DragKind.None;
        _hoverChainIdx = -1;
        _hoverIndex = -1;
        if (gamepad || _building || _panning || _pendingBend.HasValue) return;
        if (ui.Pointer is not { } ptr) return;
        if (ptr.X < drawX || ptr.X > drawX + drawW || ptr.Y < drawY || ptr.Y > drawY + drawH) return;

        const float hitRadiusSq = 14f * 14f;
        var bestDistSq = hitRadiusSq;

        if (_tool == PlannerTool.Plots)
        {
            if (_activePlotPoints.Count > 0) return;
            var hasGate = PlotProfile.FromConfig(config.Value).GateWidthCells > 0;
            for (var pi = 0; pi < _plots.Count; pi++)
            {
                var plot = _plots[pi];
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
            return;
        }

        for (var ci = 0; ci < _chains.Count; ci++)
        {
            var chain = _chains[ci];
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
                    _plots[_hoverChainIdx].GateEdgeIndex = _hoverIndex;
                    OnPlanEdited(immediatePreview: true);
                }
                else if (_hoverKind != DragKind.None)
                {
                    _dragKind = _hoverKind;
                    _dragChainIdx = _hoverChainIdx;
                    _dragIndex = _hoverIndex;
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

    private static Vector2 WorldCellToUnclampedScreen(DecodedMap map, int worldX, int worldZ,
        float drawX, float drawY, float drawW, float drawH, float u0, float v0, float u1, float v1)
    {
        var mapU = (worldX - map.Snapshot.OriginCellX + 0.5f) / map.Width;
        var mapV = 1f - (worldZ - map.Snapshot.OriginCellZ + 0.5f) / map.Depth;
        return new Vector2(
            drawX + (mapU - u0) / (u1 - u0) * drawW,
            drawY + (mapV - v0) / (v1 - v0) * drawH);
    }

    private static bool WorldCellToScreen(DecodedMap map, int worldX, int worldZ,
        float drawX, float drawY, float drawW, float drawH, float u0, float v0, float u1, float v1,
        out float sx, out float sy)
    {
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
            var uPos = (cx - map.Snapshot.OriginCellX) / (float)map.Width;
            var sx = drawX + (uPos - u0) / (u1 - u0) * drawW;
            if (sx >= drawX && sx <= drawX + drawW)
                ui.DrawRect(UiLayer.Window, sx, drawY, sx + 1f, drawY + drawH, color, 0, 0);
        }

        var minWorldZ = map.Snapshot.OriginCellZ + (int)MathF.Floor((1f - v1) * map.Depth);
        var maxWorldZ = map.Snapshot.OriginCellZ + (int)MathF.Ceiling((1f - v0) * map.Depth);
        var firstZ = (int)MathF.Ceiling(minWorldZ / (float)stepCells) * stepCells;
        for (var cz = firstZ; cz <= maxWorldZ; cz += stepCells)
        {
            var vPos = 1f - (cz - map.Snapshot.OriginCellZ) / (float)map.Depth;
            var sy = drawY + (vPos - v0) / (v1 - v0) * drawH;
            if (sy >= drawY && sy <= drawY + drawH)
                ui.DrawRect(UiLayer.Window, drawX, sy, drawX + drawW, sy + 1f, color, 0, 0);
        }
    }

    private static void DrawTreeMarkersOverlay(UiDraw ui, DecodedMap map,
        float drawX, float drawY, float drawW, float drawH, float u0, float v0, float u1, float v1, float zoom)
    {
        var trees = map.Snapshot.Trees;
        var baseR = Math.Clamp(2.6f + zoom * 0.42f, 2.8f, 6.0f);
        var outline = new Color(10, 18, 12, 225);
        var treeRing = new Color(76, 178, 88, 240);
        var saplingRing = new Color(148, 222, 114, 235);
        var trunkCore = new Color(156, 108, 66, 255);

        for (var i = 0; i < trees.Count; i++)
        {
            var t = trees[i];
            if (!WorldCellToScreen(map, t.CellX, t.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var tx, out var ty))
                continue;

            var r = t.IsSapling ? Math.Max(2.2f, baseR * 0.72f) : baseR;
            var core = Math.Max(1.1f, r * 0.42f);
            ui.DrawRect(UiLayer.Window, tx - r - 1f, ty - r - 1f, tx + r + 1f, ty + r + 1f, outline, r + 1f, 0);
            ui.DrawRect(UiLayer.Window, tx - r, ty - r, tx + r, ty + r, t.IsSapling ? saplingRing : treeRing, r, 0);
            ui.DrawRect(UiLayer.Window, tx - core, ty - core, tx + core, ty + core, trunkCore, core, 0);
        }
    }

    private void DrawTelemetryBar(UiDraw ui, float x, float y, float w, float h, float u, DecodedMap? map, (int X, int Z)? cell, bool showTrees)
    {
        ui.DrawRect(UiLayer.Window, x, y, x + w, y + h, CardBg, 0.004f * u, 0);
        ui.DrawRect(UiLayer.Window, x, y, x + w, y + h, new Color(226, 196, 116, 48), 0.004f * u, 1f);

        var padX = 0.010f * u;
        var valSz = 0.016f * u;
        var lblSz = 0.0125f * u;
        var sepCol = new Color(255, 255, 255, 26);

        // Fixed column layout so every piece of telemetry stays anchored and never jumps horizontally.
        var col1X = x;
        var col1W = w * 0.21f; // Pos (x, z)
        var col2X = col1X + col1W;
        var col2W = w * 0.14f; // Elev
        var col3X = col2X + col2W;
        var col3W = w * 0.34f; // Surface & Material Name
        var col4X = col3X + col3W;
        var col4W = w * 0.20f; // Tree / Object under cursor
        var col5X = col4X + col4W;
        var col5W = x + w - col5X; // Base tree count

        void DrawDivider(float dx) => ui.DrawRect(UiLayer.Window, dx, y + 5f, dx + 1f, y + h - 5f, sepCol, 0, 0);

        void DrawCell(float cx, float cw, string label, string value, Color valueColor)
        {
            var lx = cx + padX;
            var (lw, lh) = ui.MeasureText(label, lblSz);
            ui.DrawText(UiLayer.Window, lx, y + (h - lh) / 2f + 0.5f, label, GoldSoft, lblSz);
            var vx = lx + lw + 0.007f * u;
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

            string? nearTree = null;
            if (showTrees && map.Snapshot.Trees.Count > 0)
            {
                var bestDistSq = 5; // within ~2 cells (1 m) of trunk base
                var trees = map.Snapshot.Trees;
                for (var i = 0; i < trees.Count; i++)
                {
                    var t = trees[i];
                    var dx = t.CellX - worldCellX;
                    var dz = t.CellZ - worldCellZ;
                    var dSq = dx * dx + dz * dz;
                    if (dSq < bestDistSq)
                    {
                        bestDistSq = dSq;
                        nearTree = t.Name;
                    }
                }
            }

            DrawCell(col1X, col1W, "POS", $"{worldX:0.#}, {worldZ:0.#} m", White);
            DrawCell(col2X, col2W, "ELEV", $"{elev:0.0} m", White);
            DrawCell(col3X, col3W, kind.ToUpperInvariant(), matName, surfColor);
            DrawCell(col4X, col4W, "TREE", nearTree ?? "—", nearTree is not null ? CreativeGreen : Soft);
        }
        else
        {
            DrawCell(col1X, col1W, "POS", "—", Soft);
            DrawCell(col2X, col2W, "ELEV", "—", Soft);
            DrawCell(col3X, col3W, "SURFACE", "Hover map to inspect", Soft);
            DrawCell(col4X, col4W, "TREE", "—", Soft);
        }

        if (map is not null)
        {
            var count = map.Snapshot.Trees.Count;
            var tCount = showTrees ? $"{count} tree{(count == 1 ? "" : "s")}" : "Trees hidden";
            var (tw, th) = ui.MeasureText(tCount, 0.0145f * u);
            ui.DrawText(UiLayer.Window, col5X + Math.Max(padX, col5W - tw - padX), y + (h - th) / 2f,
                tCount, showTrees && count > 0 ? CreativeGreen : Soft, 0.0145f * u, col5W - 2 * padX);
        }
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
                (UiPadButton.FaceRight, _activeChain is not null ? "Finish Road" : "Close"),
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
        else if (_tab is PlannerTab.RoadDetails or PlannerTab.CanalDetails or PlannerTab.PlotDetails)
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
            (UiImage? MouseIcon, string? KeyCap, string Label)[] hints =
            [
                (_icons.MouseLeft, null, "Place / Drag"),
                (_icons.MouseRight, null, "Finish / Pan"),
                (_icons.MouseWheel, null, "Zoom"),
                (null, "SHIFT", "Cardinal"),
                (null, "WASD", "Pan"),
                (null, "E", "Details"),
                (null, "V", _tool == PlannerTool.Plots ? "Shape" : "Curve"),
                (null, "G", "Grid"),
                (null, "Z", "Undo Pt"),
                (null, "U", "Undo"),
                (null, "C", "Clear"),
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

    private void AdjustZoom(float factor) => _zoom = Math.Clamp(_zoom * factor, MinZoom, MaxZoom);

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

    private static void Place(UiDraw ui, float screenX, float screenY)
    {
        var c = ui.Cursor;
        ui.SetCursor(screenX - c.WindowX, screenY - c.WindowY);
    }
}
