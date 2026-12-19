using System.Numerics;
using Kiln;

namespace CityPlanner;

internal sealed partial class PlannerMode
{
    private enum MaterialFilter : byte { Roads = 0, Blocks = 1, All = 2 }

    // Render-thread view state for the topographic map canvas.
    private float _zoom = 1f;            // 1 = fit whole base; higher = zoomed in
    private float _viewCenterX = 0.5f;   // normalized map U (0 = west, 1 = east)
    private float _viewCenterY = 0.5f;   // normalized map V (0 = north/top, 1 = south/bottom)
    private float _padCursorX = 0.5f;    // controller map cursor in normalized map U
    private float _padCursorY = 0.5f;    // controller map cursor in normalized map V
    private bool _mapFocus = true;       // controller focus: true = map canvas, false = sidebar
    private MaterialFilter _filter = MaterialFilter.Roads;

    // Mouse pan tracking on the map canvas.
    private bool _panning;
    private Vector2 _panLastPointer;
    private bool _panButtonWasDown;

    private static readonly int[] GridSizes = [1, 2, 4, 8];
    private const float MinZoom = 1f;
    private const float MaxZoom = 12f;

    // Game-matched palette.
    private static readonly Color Clear = new(0, 0, 0, 0);
    private static readonly Color PanelBg = new(24, 30, 46, 242);
    private static readonly Color CardBg = new(14, 18, 28, 175);
    private static readonly Color MapBg = new(12, 16, 24, 255);
    private static readonly Color Gold = new(226, 196, 116, 255);
    private static readonly Color GoldSoft = new(226, 196, 116, 95);
    private static readonly Color White = new(246, 244, 238, 255);
    private static readonly Color Soft = new(220, 224, 234, 160);
    private static readonly Color AccentBlue = new(96, 196, 255, 255);
    private static readonly Color CreativeGreen = new(132, 226, 112, 255);
    private static readonly Color ButtonFill = new(44, 54, 78, 220);
    private static readonly Color ButtonActive = new(74, 90, 126, 245);
    private static readonly Color SelectedFill = new(226, 196, 116, 55);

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
            _panning = false;
            log.Info("planner menu opened");
        };

        _menu.Closed += () =>
        {
            _panning = false;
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
        // Upload any newly rendered topographic PNG on the render thread and dispose the previous texture.
        var png = Interlocked.Exchange(ref _pendingPng, null);
        if (png is not null)
        {
            var next = Ui.LoadImage(png);
            if (next is not null)
            {
                _mapImage?.Dispose();
                _mapImage = next;
            }
            else log.Warn("topo render: Ui.LoadImage returned null");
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

        if (canClose)
        {
            if (padB || ui.KeyPressed(UiKey.Tab, claim: true))
            {
                ui.CloseScreen();
                return;
            }
            if (padLB) _mapFocus = !_mapFocus;
            if (padRB) CycleGridSize(s);
            if (padY || ui.KeyPressed(UiKey.G, claim: true))
            {
                s.GridEnabled = !s.GridEnabled;
                SaveConfigLater();
            }
            if (padX || ui.KeyPressed(UiKey.R, claim: true))
                RequestFreshMap();
        }

        // Responsive unit based on 16:9 canvas height.
        var w = ui.Width;
        var h = ui.Height;
        var u = Math.Min(h, w / 1.78f);

        var outerPad = 0.032f * u;
        var panelX = (w - Math.Min(w - 2 * outerPad, 1.66f * u)) / 2f;
        var panelY = outerPad;
        var panelW = Math.Min(w - 2 * outerPad, 1.66f * u);
        var panelH = h - 2 * outerPad;

        // Main outer frame.
        ui.DrawRect(UiLayer.Window, panelX, panelY, panelX + panelW, panelY + panelH, PanelBg, 0.008f * u, 0);
        ui.DrawRect(UiLayer.Window, panelX, panelY, panelX + panelW, panelY + panelH, GoldSoft, 0.008f * u, 1.5f);

        var pad = 0.022f * u;
        var footerH = 0.044f * u;
        var bodyTop = panelY + pad;
        var bodyBottom = panelY + panelH - footerH - 0.012f * u;
        var bodyH = bodyBottom - bodyTop;

        var sideW = Math.Clamp(panelW * 0.28f, 0.34f * u, 0.48f * u);
        var sideX = panelX + pad;
        var mapX = sideX + sideW + 0.018f * u;
        var mapW = panelX + panelW - pad - mapX;

        DrawSidebar(ui, s, sideX, bodyTop, sideW, bodyH, u, gamepad);
        DrawMapArea(ui, s, mapX, bodyTop, mapW, bodyH, u, gamepad);
        DrawFooter(ui, panelX + pad, panelX + panelW - pad, panelY + panelH - footerH, u, gamepad);
    }

    private void DrawSidebar(UiDraw ui, PlannerClientConfig s, float x, float y, float w, float h, float u, bool gamepad)
    {
        var right = x + w;
        var curY = y;

        // Highlight sidebar border when controller focuses sidebar.
        if (gamepad && !_mapFocus)
            ui.DrawRect(UiLayer.Window, x - 4, y - 4, right + 4, y + h + 4, Gold, 0.006f * u, 2f);

        using (ui.Font(UiFont.GameBold))
            ui.DrawText(UiLayer.Window, x, curY, "City Planner", White, 0.036f * u);

        var creative = _state?.Creative == true;
        var modeText = creative ? "CREATIVE" : "SURVIVAL";
        var modeW = ui.MeasureText(modeText, 0.016f * u).Width;
        ui.DrawText(UiLayer.Window, right - modeW, curY + 0.012f * u, modeText, creative ? CreativeGreen : Gold, 0.016f * u);
        curY += 0.044f * u;

        var map = _map;
        var subtitle = map is not null
            ? $"{map.Snapshot.BaseName} · {map.Width * 0.5f:0.#} × {map.Depth * 0.5f:0.#} m · Elev {map.MinElevMetres:0.#}–{map.MaxElevMetres:0.#} m"
            : _scanStatus ?? "No base scanned yet.";
        ui.DrawText(UiLayer.Window, x, curY, subtitle, Soft, 0.017f * u, w);
        curY += 0.034f * u;

        ui.DrawRect(UiLayer.Window, x, curY, right, curY + 1.5f, GoldSoft, 0, 0);
        curY += 0.012f * u;

        // ---- MAP VIEW CONTROLS ----
        ui.DrawText(UiLayer.Window, x, curY, "MAP VIEW", Gold, 0.016f * u);
        curY += 0.024f * u;

        // Zoom row: -, current %, +, Fit
        var btnH = 0.032f * u;
        var gap = 0.008f * u;
        var zBtnW = (w - 3 * gap) / 4f;
        if (DrawButton(ui, "zoom_out", "-", x, curY, zBtnW, btnH, u, false))
            AdjustZoom(1f / 1.35f);
        ui.DrawRect(UiLayer.Window, x + zBtnW + gap, curY, x + 2 * zBtnW + gap, curY + btnH, CardBg, 0.004f * u, 0);
        var zoomLabel = $"{_zoom * 100f:0}%";
        var zlW = ui.MeasureText(zoomLabel, 0.018f * u).Width;
        ui.DrawText(UiLayer.Window, x + zBtnW + gap + (zBtnW - zlW) / 2f, curY + 0.006f * u, zoomLabel, White, 0.018f * u);
        if (DrawButton(ui, "zoom_in", "+", x + 2 * (zBtnW + gap), curY, zBtnW, btnH, u, false))
            AdjustZoom(1.35f);
        if (DrawButton(ui, "zoom_fit", "Fit", x + 3 * (zBtnW + gap), curY, zBtnW, btnH, u, false) && map is not null)
            ResetViewToMap(map);
        curY += btnH + 0.010f * u;

        // Toggles: Snap Grid + Contours + Refresh
        var halfW = (w - gap) / 2f;
        if (DrawButton(ui, "grid_toggle", s.GridEnabled ? "Grid: ON" : "Grid: OFF", x, curY, halfW, btnH, u, s.GridEnabled))
        {
            s.GridEnabled = !s.GridEnabled;
            SaveConfigLater();
        }
        if (DrawButton(ui, "topo_toggle", s.ShowContours ? "Contours: ON" : "Contours: OFF", x + halfW + gap, curY, halfW, btnH, u, s.ShowContours))
        {
            s.ShowContours = !s.ShowContours;
            SaveConfigLater();
            RequestContourRerender();
        }
        curY += btnH + 0.008f * u;

        // Grid size buttons: 1 m, 2 m, 4 m, 8 m
        ui.DrawText(UiLayer.Window, x, curY + 0.006f * u, "Grid Size", Soft, 0.017f * u);
        var gsStart = x + 0.095f * u;
        var gsW = (right - gsStart - (GridSizes.Length - 1) * gap) / GridSizes.Length;
        for (var i = 0; i < GridSizes.Length; i++)
        {
            var sizeM = GridSizes[i];
            var bx = gsStart + i * (gsW + gap);
            if (DrawButton(ui, $"gs_{sizeM}", $"{sizeM}m", bx, curY, gsW, btnH, u, s.GridSizeMetres == sizeM))
            {
                s.GridSizeMetres = sizeM;
                SaveConfigLater();
            }
        }
        curY += btnH + 0.010f * u;

        if (DrawButton(ui, "refresh_map", _scanning ? "Scanning..." : "Refresh Map", x, curY, w, btnH, u, false))
            RequestFreshMap();
        curY += btnH + 0.016f * u;

        ui.DrawRect(UiLayer.Window, x, curY, right, curY + 1.5f, GoldSoft, 0, 0);
        curY += 0.012f * u;

        // ---- ROAD TYPE & WIDTH ----
        ui.DrawText(UiLayer.Window, x, curY, "ROAD SETTINGS", Gold, 0.016f * u);
        curY += 0.024f * u;

        var widthVal = Math.Clamp(s.RoadWidthMetres, 1, 8);
        ui.DrawText(UiLayer.Window, x, curY + 0.005f * u, $"Width: {widthVal} m", White, 0.018f * u);
        using (ui.FontSize(0.018f * u))
        using (ui.PushColor(UiColorSlot.FrameBg, CardBg))
        using (ui.PushColor(UiColorSlot.SliderGrab, Gold))
        {
            Place(ui, x + 0.11f * u, curY);
            ui.NextItemWidth(right - (x + 0.11f * u));
            if (ui.Slider("##road_width", ref widthVal, 1, 8))
            {
                s.RoadWidthMetres = widthVal;
                SaveConfigLater();
            }
        }
        curY += 0.036f * u;

        // Material filter tabs: Roads | Blocks | All
        var tabW = (w - 2 * gap) / 3f;
        if (DrawButton(ui, "tab_roads", "Roads", x, curY, tabW, btnH * 0.9f, u, _filter == MaterialFilter.Roads))
            _filter = MaterialFilter.Roads;
        if (DrawButton(ui, "tab_blocks", "Blocks", x + tabW + gap, curY, tabW, btnH * 0.9f, u, _filter == MaterialFilter.Blocks))
            _filter = MaterialFilter.Blocks;
        if (DrawButton(ui, "tab_all", "All", x + 2 * (tabW + gap), curY, tabW, btnH * 0.9f, u, _filter == MaterialFilter.All))
            _filter = MaterialFilter.All;
        curY += btnH * 0.9f + 0.010f * u;

        // Scrollable material list with game item icons.
        var listBottom = y + h - 0.056f * u;
        var listH = Math.Max(0.12f * u, listBottom - curY);
        ui.DrawRect(UiLayer.Window, x, curY, right, curY + listH, CardBg, 0.005f * u, 0);
        Place(ui, x + 4, curY + 4);
        if (ui.BeginChild("mat_list", w - 8, listH - 8, UiChildFlags.NavFlattened))
        {
            var all = _materials;
            if (all is null || all.Count == 0)
            {
                ui.DrawText(UiLayer.Window, x + 12, curY + 12, "Loading road materials...", Soft, 0.018f * u);
            }
            else
            {
                var rowH = 0.038f * u;
                var iconSize = 0.030f * u;
                foreach (var m in all)
                {
                    if (_filter == MaterialFilter.Roads && !m.IsRoadTerrain) continue;
                    if (_filter == MaterialFilter.Blocks && !m.IsBuilding) continue;

                    var selected = s.SelectedMaterial == m.MaterialId;
                    var clicked = ui.Selectable($"##mat_{m.MaterialId}", selected, 0, rowH);
                    var itemRect = ui.LastItem;
                    if (selected)
                        ui.DrawRect(UiLayer.Window, itemRect.MinX, itemRect.MinY, itemRect.MaxX, itemRect.MaxY, SelectedFill, 0.004f * u, 0);
                    else if (itemRect.Hovered || itemRect.Focused)
                        ui.DrawRect(UiLayer.Window, itemRect.MinX, itemRect.MinY, itemRect.MaxX, itemRect.MaxY, new Color(255, 255, 255, 24), 0.004f * u, 0);

                    if (selected)
                        ui.DrawRect(UiLayer.Window, itemRect.MinX, itemRect.MinY, itemRect.MaxX, itemRect.MaxY, Gold, 0.004f * u, 1.5f);

                    var icon = Ui.ItemImage(new ItemId(m.ItemId));
                    if (icon is not null)
                    {
                        var cur = ui.Cursor;
                        ui.SetCursor(itemRect.MinX + 4 - cur.WindowX, itemRect.MinY + (rowH - iconSize) / 2f - cur.WindowY);
                        ui.ImageTrimmed(icon, iconSize, iconSize);
                        ui.SetCursor(cur.X, cur.Y);
                    }

                    var label = Items.DisplayName(new ItemId(m.ItemId)) ?? $"Material {m.MaterialId}";
                    ui.DrawText(UiLayer.Window, itemRect.MinX + iconSize + 10, itemRect.MinY + (rowH - 0.019f * u) / 2f,
                        label, selected ? White : Soft, 0.018f * u, itemRect.Width - iconSize - 14);

                    if (clicked)
                    {
                        s.SelectedMaterial = m.MaterialId;
                        SaveConfigLater();
                        log.Info($"selected road material: {m.MaterialId} ({label})");
                    }
                }
            }
        }
        ui.EndChild();

        // Status note at bottom of sidebar.
        var noteY = listBottom + 0.008f * u;
        ui.DrawText(UiLayer.Window, x, noteY,
            "Road drawing & build arrive in Step 2. Test the map, topography, zoom, pan, grid & materials first.",
            Soft, 0.0155f * u, w);
    }

    private void DrawMapArea(UiDraw ui, PlannerClientConfig s, float x, float y, float w, float h, float u, bool gamepad)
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
            DrawTelemetryBar(ui, x, mapBottom + 0.008f * u, w, telemetryH, u, null, null);
            return;
        }

        // Fit the square/rectangular map centered inside the viewport rectangle.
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

        // Handle wheel zoom & drag pan & controller sticks.
        HandleMapInput(ui, s, map, drawX, drawY, drawW, drawH, gamepad);

        // Compute visible UV window from _zoom and _viewCenter.
        var halfSpan = 0.5f / _zoom;
        _viewCenterX = Math.Clamp(_viewCenterX, halfSpan, 1f - halfSpan);
        _viewCenterY = Math.Clamp(_viewCenterY, halfSpan, 1f - halfSpan);
        var u0 = _viewCenterX - halfSpan;
        var v0 = _viewCenterY - halfSpan;
        var u1 = _viewCenterX + halfSpan;
        var v1 = _viewCenterY + halfSpan;

        Place(ui, drawX, drawY);
        ui.ImagePart(img, drawW, drawH, u0, v0, u1, v1);

        // Optional snap grid aligned to whole world metres.
        if (s.GridEnabled)
            DrawGridOverlay(ui, map, s.GridSizeMetres, drawX, drawY, drawW, drawH, u0, v0, u1, v1);

        // Player position & heading marker.
        var playerU = (map.Snapshot.PlayerCellX - map.Snapshot.OriginCellX + 0.5f) / map.Width;
        var playerV = 1f - (map.Snapshot.PlayerCellZ - map.Snapshot.OriginCellZ + 0.5f) / map.Depth;
        if (playerU >= u0 && playerU <= u1 && playerV >= v0 && playerV <= v1)
        {
            var px = drawX + (playerU - u0) / (u1 - u0) * drawW;
            var py = drawY + (playerV - v0) / (v1 - v0) * drawH;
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

        // Map cursor (mouse hover inside map, or controller stick cursor).
        (int CellX, int CellZ)? cursorCell = null;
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
            var rawCellX = map.Snapshot.OriginCellX + (int)MathF.Floor(cu * map.Width);
            var rawCellZ = map.Snapshot.OriginCellZ + (int)MathF.Floor((1f - cv) * map.Depth);
            if (s.GridEnabled)
            {
                var stepCells = Math.Max(1, s.GridSizeMetres * 2);
                rawCellX = (int)MathF.Round(rawCellX / (float)stepCells) * stepCells;
                rawCellZ = (int)MathF.Round(rawCellZ / (float)stepCells) * stepCells;
            }
            var localX = Math.Clamp(rawCellX - map.Snapshot.OriginCellX, 0, map.Width - 1);
            var localZ = Math.Clamp(rawCellZ - map.Snapshot.OriginCellZ, 0, map.Depth - 1);
            cursorCell = (localX, localZ);

            var snapU = (localX + 0.5f) / map.Width;
            var snapV = 1f - (localZ + 0.5f) / map.Depth;
            if (snapU >= u0 && snapU <= u1 && snapV >= v0 && snapV <= v1)
            {
                var sx = drawX + (snapU - u0) / (u1 - u0) * drawW;
                var sy = drawY + (snapV - v0) / (v1 - v0) * drawH;
                var arm = 0.010f * u;
                ui.DrawRect(UiLayer.Window, sx - arm, sy - 1f, sx + arm, sy + 1f, AccentBlue, 0, 0);
                ui.DrawRect(UiLayer.Window, sx - 1f, sy - arm, sx + 1f, sy + arm, AccentBlue, 0, 0);
                ui.DrawRect(UiLayer.Window, sx - 4f, sy - 4f, sx + 4f, sy + 4f, White, 1f, 1.5f);
            }
        }

        // North badge & legend inside top corners of the map.
        var badgeSize = 0.032f * u;
        ui.DrawRect(UiLayer.Window, mapRight - badgeSize - 10, y + 10, mapRight - 10, y + 10 + badgeSize, new Color(10, 14, 24, 200), 4f, 0);
        ui.DrawRect(UiLayer.Window, mapRight - badgeSize - 10, y + 10, mapRight - 10, y + 10 + badgeSize, GoldSoft, 4f, 1f);
        var nw = ui.MeasureText("N", 0.019f * u).Width;
        ui.DrawText(UiLayer.Window, mapRight - 10 - (badgeSize + nw) / 2f, y + 10 + 0.005f * u, "N", Gold, 0.019f * u);

        DrawTelemetryBar(ui, x, mapBottom + 0.008f * u, w, telemetryH, u, map, cursorCell);
    }

    private void HandleMapInput(UiDraw ui, PlannerClientConfig s, DecodedMap map, float drawX, float drawY, float drawW, float drawH, bool gamepad)
    {
        var dt = (float)Math.Clamp(ui.DeltaSeconds, 0.001, 0.1);

        // Mouse wheel zoom around pointer.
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

        // Right-drag or middle-drag to pan the map.
        var panDown = ui.ButtonHeld(UiMouseButton.Right) || ui.ButtonHeld(UiMouseButton.Middle);
        if (ui.Pointer is { } ptr)
        {
            var overMap = ptr.X >= drawX && ptr.X <= drawX + drawW && ptr.Y >= drawY && ptr.Y <= drawY + drawH;
            if (!_panning && panDown && !_panButtonWasDown && overMap)
            {
                _panning = true;
                _panLastPointer = ptr;
            }
            if (_panning && panDown)
            {
                var dx = ptr.X - _panLastPointer.X;
                var dy = ptr.Y - _panLastPointer.Y;
                _panLastPointer = ptr;
                var span = 1f / _zoom;
                _viewCenterX -= (dx / drawW) * span;
                _viewCenterY -= (dy / drawH) * span;
            }
        }
        if (!panDown) _panning = false;
        _panButtonWasDown = panDown;

        // Controller sticks & triggers while Map has focus.
        if (gamepad && _mapFocus && PadInput.Available)
        {
            var pad = PadInput.Read();
            if (pad.Connected)
            {
                var span = 1f / _zoom;
                if (pad.RightTrigger > 0.08f)
                    _zoom = Math.Clamp(_zoom * (1f + pad.RightTrigger * 1.6f * dt), MinZoom, MaxZoom);
                if (pad.LeftTrigger > 0.08f)
                    _zoom = Math.Clamp(_zoom / (1f + pad.LeftTrigger * 1.6f * dt), MinZoom, MaxZoom);

                if (pad.RightStick.LengthSquared() > 0.01f)
                {
                    _viewCenterX += pad.RightStick.X * 0.65f * span * dt;
                    _viewCenterY -= pad.RightStick.Y * 0.65f * span * dt;
                }
                if (pad.LeftStick.LengthSquared() > 0.01f)
                {
                    _padCursorX = Math.Clamp(_padCursorX + pad.LeftStick.X * 0.55f * span * dt, 0f, 1f);
                    _padCursorY = Math.Clamp(_padCursorY - pad.LeftStick.Y * 0.55f * span * dt, 0f, 1f);
                }

                // D-pad nudges cursor by 1 grid step (or 1 cell if grid is off).
                var stepCells = s.GridEnabled ? Math.Max(1, s.GridSizeMetres * 2) : 1;
                var stepU = stepCells / (float)Math.Max(1, map.Width);
                var stepV = stepCells / (float)Math.Max(1, map.Depth);
                if (ui.KeyPressed(UiKey.GamepadDpadLeft, repeat: true, claim: true)) _padCursorX = Math.Clamp(_padCursorX - stepU, 0f, 1f);
                if (ui.KeyPressed(UiKey.GamepadDpadRight, repeat: true, claim: true)) _padCursorX = Math.Clamp(_padCursorX + stepU, 0f, 1f);
                if (ui.KeyPressed(UiKey.GamepadDpadUp, repeat: true, claim: true)) _padCursorY = Math.Clamp(_padCursorY - stepV, 0f, 1f);
                if (ui.KeyPressed(UiKey.GamepadDpadDown, repeat: true, claim: true)) _padCursorY = Math.Clamp(_padCursorY + stepV, 0f, 1f);
            }
        }
    }

    private static void DrawGridOverlay(UiDraw ui, DecodedMap map, int gridSizeMetres, float drawX, float drawY, float drawW, float drawH,
        float u0, float v0, float u1, float v1)
    {
        var stepCells = Math.Max(2, gridSizeMetres * 2);
        var pxPerCellX = drawW / ((u1 - u0) * map.Width);
        var pxPerCellZ = drawH / ((v1 - v0) * map.Depth);
        var pxStep = Math.Min(pxPerCellX, pxPerCellZ) * stepCells;
        if (pxStep < 6f) return; // avoid visual clutter when very dense

        var alpha = (byte)Math.Clamp((int)((pxStep - 4f) * 3.5f), 18, 70);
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

    private static void DrawTelemetryBar(UiDraw ui, float x, float y, float w, float h, float u, DecodedMap? map, (int X, int Z)? cell)
    {
        ui.DrawRect(UiLayer.Window, x, y, x + w, y + h, CardBg, 0.004f * u, 0);
        string text;
        if (map is not null && cell is { } c && map.TrySample(c.X, c.Z, out var elev, out var mat, out var flags))
        {
            var worldX = (map.Snapshot.OriginCellX + c.X) * 0.5f;
            var worldZ = (map.Snapshot.OriginCellZ + c.Z) * 0.5f;
            var kind = flags.HasFlag(TopoFlags.Water) ? "Water"
                : flags.HasFlag(TopoFlags.Building) ? "Building"
                : flags.HasFlag(TopoFlags.Road) ? "Road"
                : "Terrain";
            text = $"Pos ({worldX:0.#}, {worldZ:0.#}) m   ·   Elev {elev:0.0} m   ·   {kind} (mat {mat})";
        }
        else
        {
            text = "Move cursor over the map to inspect coordinates and elevation.";
        }
        ui.DrawText(UiLayer.Window, x + 0.012f * u, y + (h - 0.018f * u) / 2f, text, White, 0.018f * u);
    }

    private void DrawFooter(UiDraw ui, float left, float right, float y, float u, bool gamepad)
    {
        ui.DrawRect(UiLayer.Window, left, y - 0.006f * u, right, y - 0.0045f * u, GoldSoft, 0, 0);
        var midY = y + 0.018f * u;
        var textSize = 0.017f * u;

        if (gamepad)
        {
            (UiPadButton Button, string Label)[] hints =
            [
                (UiPadButton.TriggerLeft, "Zoom Out"),
                (UiPadButton.TriggerRight, "Zoom In"),
                (UiPadButton.ShoulderLeft, _mapFocus ? "Sidebar" : "Map"),
                (UiPadButton.ShoulderRight, "Grid Size"),
                (UiPadButton.FaceTop, "Grid"),
                (UiPadButton.FaceLeft, "Refresh"),
                (UiPadButton.FaceRight, "Close"),
            ];
            var curX = left;
            var gh = 0.024f * u;
            foreach (var (btn, label) in hints)
            {
                var gw = PadHints.DrawGlyph(ui, curX, midY, gh, btn);
                curX += (gw > 0 ? gw + 6 : 0);
                ui.DrawText(UiLayer.Window, curX, midY - textSize * 0.55f, label, Soft, textSize);
                curX += ui.MeasureText(label, textSize).Width + 0.024f * u;
            }
        }
        else
        {
            var hint = "Wheel: Zoom   ·   Right / Middle Drag: Pan   ·   G: Grid   ·   R: Refresh   ·   Tab / Esc: Close";
            ui.DrawText(UiLayer.Window, left, midY - textSize * 0.55f, hint, Soft, textSize);
        }
    }

    private void AdjustZoom(float factor) => _zoom = Math.Clamp(_zoom * factor, MinZoom, MaxZoom);

    private void CycleGridSize(PlannerClientConfig s)
    {
        var idx = Array.IndexOf(GridSizes, s.GridSizeMetres);
        s.GridSizeMetres = GridSizes[(idx + 1) % GridSizes.Length];
        SaveConfigLater();
    }

    private static bool DrawButton(UiDraw ui, string id, string label, float x, float y, float w, float h, float u, bool active)
    {
        Place(ui, x, y);
        var clicked = ui.Selectable($"##{id}", active, w, h);
        var r = ui.LastItem;
        var bg = active ? ButtonActive : r.Hovered || r.Focused ? new Color(62, 76, 108, 235) : ButtonFill;
        var edge = active || r.Focused ? Gold : GoldSoft;
        ui.DrawRect(UiLayer.Window, r.MinX, r.MinY, r.MaxX, r.MaxY, bg, 0.004f * u, 0);
        ui.DrawRect(UiLayer.Window, r.MinX, r.MinY, r.MaxX, r.MaxY, edge, 0.004f * u, active || r.Focused ? 1.5f : 1f);
        var size = 0.0175f * u;
        var (tw, th) = ui.MeasureText(label, size);
        ui.DrawText(UiLayer.Window, r.MinX + (w - tw) / 2f, r.MinY + (h - th) / 2f, label, active ? White : new Color(235, 235, 240, 235), size);
        return clicked;
    }

    private static void Place(UiDraw ui, float screenX, float screenY)
    {
        var c = ui.Cursor;
        ui.SetCursor(screenX - c.WindowX, screenY - c.WindowY);
    }
}
