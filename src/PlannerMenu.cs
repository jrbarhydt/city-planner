using System.Numerics;
using Kiln;

namespace CityPlanner;

internal sealed partial class PlannerMode
{
    private enum MaterialFilter : byte { Roads = 0, Blocks = 1, Terrain = 2, All = 3, Favorites = 4 }

    // Render-thread view state for the topographic map canvas.
    private float _zoom = 1f;            // 1 = fit whole base; higher = zoomed in
    private float _viewCenterX = 0.5f;   // normalized map U (0 = west, 1 = east)
    private float _viewCenterY = 0.5f;   // normalized map V (0 = north/top, 1 = south/bottom)
    private float _padCursorX = 0.5f;    // controller map cursor in normalized map U
    private float _padCursorY = 0.5f;    // controller map cursor in normalized map V
    private MaterialFilter _filter = MaterialFilter.All;
    private string _search = "";

    // Mouse pan & click tracking on the map canvas.
    private bool _panning;
    private Vector2 _panStartPointer;
    private Vector2 _panLastPointer;
    private bool _panMoved;
    private bool _rightButtonWasDown;
    private bool _middleButtonWasDown;
    private bool _leftButtonWasDown;

    private enum DragKind : byte { None = 0, Anchor = 1, Bend = 2, PlotCorner = 3, PlotGate = 4, PlotMove = 5, PlotGateAdd = 6 }
    private Vector2? _dragPressed;               // where the button went down, null for a controller
    private RoadPoint? _dragFrom;                // the map cell there
    private List<RoadPoint> _plotMovePoints = []; // and the plot's corners
    private bool _dragMoving;                    // the pointer went far enough to be a drag, not a click

    // Click-hold anchor & curve bend handle drag state.
    private DragKind _dragKind;
    private int _dragChainIdx = -1;
    private int _dragIndex = -1;
    private bool _dragChanged; // since it was taken hold of
    private DragKind _hoverKind;
    private RoadPoint? _connectNode; // while drawing a line: the existing node under the pointer, which a click joins
    private int _hoverChainIdx = -1;
    private int _hoverIndex = -1;

    private bool IsDraggingHandle => _dragKind != DragKind.None && _dragChainIdx >= 0;

    private void CancelNodeDrag()
    {
        _padDragging = _dragChanged = false;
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
    private static readonly Color MapBg = new(12, 16, 24, 255);
    private static readonly Color Gold = new(226, 196, 116, 255);
    private static readonly Color GoldSoft = new(226, 196, 116, 95);
    private static readonly Color White = new(246, 244, 238, 255);
    private static readonly Color Selected = new(255, 226, 52, 255); // brighter than the lines of built roads
    private static readonly Color SelectedRim = new(92, 70, 0, 255);
    private static readonly Color AccentBlue = new(96, 196, 255, 255);
    private static readonly Color CreativeGreen = new(132, 226, 112, 255);
    private static readonly Color WarnAmber = new(246, 196, 86, 255);
    private static readonly Color ErrorCoral = new(244, 108, 92, 255);
    private static readonly Color ButtonActive = new(74, 90, 126, 245);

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
            CloseOnEscape = false, // an open list closes first, see HandleMenuKeys
        });

        _menu.Opened += () =>
        {
            Interlocked.Exchange(ref _openedAt, Environment.TickCount64);
            Interlocked.Exchange(ref _panKeys, 0);
            _panning = false;
            _panMoved = false;
            _orbiting3D = false;
            _leftButtonWasDown = true; // ignore any click held when opening
            _buildKeyPressed = false;
            _arrowFocus = false;
            CancelNodeDrag();
            CancelCutawayDrag();
            CancelStroke();
            _pickingHeight = false;
            _backKeyPressed = false;
            _escPressed = false;
            _closeRequested = false;
            _deleteKeyPressed = false;
            _panelsHidden = false;
            _picker = Picker.None;
            _viewMenuOpen = false;
            _partMenu = null;
            _pieceNaming = null;
            _valueTyping = null;
            CloseLayerMenu();
            _selectMode = _altDown = _layersWanted = false;
            _typing = null;
            _pressedBefore = true;
            _rightBefore = true;
            _deviceBefore = UiWidgets.Input.Device;
            _menuPad = _deviceBefore == UiInputDevice.Gamepad || PadHints.Pad;
            _overMap.Clear();
            _overMapBefore.Clear();
            log.Info("planner menu opened");
        };

        _menu.Closed += () =>
        {
            // The settings kept for next time are the player's own, not those of the item being edited.
            _placing?.PutBack(config.Value);
            _placing = null;
            CancelStroke();
            _edited = null;
            _justDrawn = null;
            TakeDrawToolBack();
            _cam3D.Release();
            HideGameHud(false);
            _active3DView = null;
            _cursor3D = null;
            _orbiting3D = false;
            Interlocked.Exchange(ref _panKeys, 0);
            _panning = false;
            _pickingLevel = false;
            CancelNodeDrag();
            CancelCutawayDrag();
            // The server keeps the plan as it last saw it.
            if (_previewDueMs != 0 && !_clearPlanOnNextFrame && !_awaitingOpenScan) SendPreview();
            if (!_awaitingOpenScan && !_dropTerrain && _terrain is { } ground) AskForTerrain(ground, atOnce: true);
            if (_configDirty)
            {
                _configDirty = false;
                onTick(config.Save);
            }
            Interlocked.Exchange(ref _menuClosedAt, Environment.TickCount64);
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

    /// <summary>The part of the map that shows: where it is on the screen, in pixels, and its edges as parts of the whole.</summary>
    private readonly record struct MapFrame(float X, float Y, float W, float H, float U0, float V0, float U1, float V1)
    {
        public bool Has(Vector2 p) => p.X >= X && p.X <= X + W && p.Y >= Y && p.Y <= Y + H;
    }

    /// <summary>Fits the map into its canvas at the zoom, and keeps the view inside the map.</summary>
    private MapFrame FrameMap(DecodedMap map, float x, float y, float w, float h)
    {
        var scale = Math.Min(w / map.Width, h / map.Depth) * _zoom;
        float fullW = map.Width * scale, fullH = map.Depth * scale;
        float shownW = Math.Min(w, fullW), shownH = Math.Min(h, fullH);
        float halfU = Math.Min(0.5f, shownW / fullW / 2f), halfV = Math.Min(0.5f, shownH / fullH / 2f);
        _viewCenterX = Math.Clamp(_viewCenterX, halfU, 1f - halfU);
        _viewCenterY = Math.Clamp(_viewCenterY, halfV, 1f - halfV);
        return new MapFrame(x + (w - shownW) / 2f, y + (h - shownH) / 2f, shownW, shownH,
            _viewCenterX - halfU, _viewCenterY - halfV, _viewCenterX + halfU, _viewCenterY + halfV);
    }

    /// <summary>The map and all that lies over it. The place is in the look's units; everything in here is in pixels.</summary>
    private void DrawMapArea(UiDraw ui, PlannerClientConfig s, float areaX, float areaY, float areaW, float areaH, float u, bool gamepad, bool padPlace)
    {
        var g = _g;
        var view3D = Is3DViewActive(s);
        if (!view3D) g.Rect(areaX, areaY, areaW, areaH, MapBg);

        var map = view3D && _awaitingOpenScan ? null : _map;
        var img = _mapImage;
        if (map is null || (!view3D && img is null) || map.Width <= 0 || map.Depth <= 0)
        {
            var msg = _scanStatus ?? "Looking at the base...";
            var tw = Math.Min(areaW - 80, g.Measure(msg, 21) + 2);
            var th = g.WrappedHeight(msg, tw, 21);
            float nx = areaX + (areaW - tw) / 2 - 26, ny = areaY + (areaH - th) / 2 - 18;
            g.Note(nx, ny, tw + 52, th + 36);
            g.Wrapped(msg, nx + 26, ny + 18, tw + 2, 21, GameLook.Ink);
            DrawReadout(s, areaX, areaY + areaH, areaW, null, null);
            return;
        }

        // The wheel is the brush's while Ctrl is down.
        if (ShapesGround && _wheel != 0 && ui.HeldMods.HasFlag(KeyMods.Ctrl))
        {
            var by = Math.Sign(_wheel);
            if (Brush == TerrainTool.Slope) SetSlopeWidth(s, NextOf(BrushSizes, s.TerrainSlopeMetres, by));
            else if (Brush == TerrainTool.Area) SetBank(s, NextOf(BankSizes, s.TerrainBankMetres, by));
            else StepBrushSize(s, by);
            _wheel = 0;
        }

        var k = g.K;
        MapFrame f;
        MapClickAction clickAction;
        if (view3D)
        {
            f = new MapFrame(areaX * k, areaY * k, areaW * k, areaH * k, 0f, 0f, 1f, 1f);
            _active3DView = _cam3D.TryGetRenderedView();
            _viewOrigin3D = Vector2.Zero;
            _viewSize3D = new Vector2(ui.Width, ui.Height);
            if (_active3DView is null)
            {
                // No rendered view to project with (the game isn't drawing): nothing can be placed or picked this frame.
                _cursor3D = null;
                DrawReadout(s, areaX, areaY + areaH, areaW, map, null);
                return;
            }

            UpdateHoveredNode(PickAt(f), map, f.X, f.Y, f.W, f.H, f.U0, f.V0, f.U1, f.V1);
            clickAction = Handle3DCameraInput(ui, s, map, f);
            // Re-read latest visual snapshot after input.
            _active3DView = _cam3D.TryGetRenderedView() ?? _active3DView;
        }
        else
        {
            _active3DView = null;
            float cx = (areaX + RulerLeft) * k, cy = (areaY + RulerTop) * k, cw = (areaW - RulerLeft) * k, ch = (areaH - RulerTop) * k;
            f = FrameMap(map, cx, cy, cw, ch);
            UpdateHoveredNode(PickAt(f), map, f.X, f.Y, f.W, f.H, f.U0, f.V0, f.U1, f.V1);
            clickAction = HandleMapInput(ui, s, map, f, ch);
            f = FrameMap(map, cx, cy, cw, ch);

            // The game shows a new picture only after a few frames: until then the one before it is still there.
            foreach (var (old, of, since) in _retiredImages)
            {
                if (of != _mapImageOf || since + RetiredShownFrames <= ui.FrameNumber) continue;
                Place(ui, f.X, f.Y);
                ui.ImagePart(old, f.W, f.H, f.U0, f.V0, f.U1, f.V1);
            }
            Place(ui, f.X, f.Y);
            ui.ImagePart(img!, f.W, f.H, f.U0, f.V0, f.U1, f.V1);
            if (s.GridEnabled)
                DrawGridOverlay(ui, map, s.GridSizeMetres, f.X, f.Y, f.W, f.H, f.U0, f.V0, f.U1, f.V1);
        }

        if (_layersWanted && _padAt is { } listSpot && PadCell(map, f) is var (listX, listZ)) OpenLayerMenu(listSpot, listX, listZ);
        _layersWanted = false;
        if (PadPress(s, map, f, padPlace) is var byPad and not MapClickAction.None) clickAction = byPad;

        // Where a click would land: under the pointer, or under the controller's cursor.
        // A brush takes hold of nothing.
        Vector2? PickAt(in MapFrame at) =>
            ShapesGround ? null : PadOnMap ? _padAt = PadPointer(s, map, at) : !gamepad && PointerOf(ui) is { } p && !IsOverMapControls(p) ? p : null;

        var (drawX, drawY, drawW, drawH, u0, v0, u1, v1) = f;
        var mapRight = drawX + drawW;
        var mapBottom = drawY + drawH;

        if (map.Snapshot.Markers.Count > 0)
            DrawMapMarkersOverlay(ui, s, map, drawX, drawY, drawW, drawH, u0, v0, u1, v1, view3D ? 2.2f : _zoom);

        // The pointer counts while it is on the map itself, or while it drags something.
        Vector2? pointer = PointerOf(ui) is { } ptr && f.Has(ptr) && (IsDraggingHandle || InStroke || !IsOverMapControls(ptr)) ? ptr : null;
        (int LocalX, int LocalZ, int WorldX, int WorldZ)? cursorCell = null;
        int? rawPickX = null, rawPickZ = null;
        if (PadOnMap)
        {
            if (PadCell(map, f) is var (padX, padZ))
            {
                rawPickX = padX;
                rawPickZ = padZ;
            }
        }
        else if (view3D)
        {
            if (_active3DView is { } v3 && pointer is { } pp && _cam3D.PickGroundCell(v3, pp, _viewOrigin3D, _viewSize3D, map) is { } hit)
            {
                rawPickX = hit.WorldX;
                rawPickZ = hit.WorldZ;
            }
        }
        else
        {
            if (pointer is { } at)
            {
                var cursorU = u0 + (at.X - drawX) / drawW * (u1 - u0);
                var cursorV = v0 + (at.Y - drawY) / drawH * (v1 - v0);
                rawPickX = map.Snapshot.OriginCellX + (int)MathF.Floor(cursorU * map.Width);
                rawPickZ = map.Snapshot.OriginCellZ + (int)MathF.Floor((1f - cursorV) * map.Depth);
            }
        }

        var shiftCardinal = ui.HeldMods.HasFlag(KeyMods.Shift);
        string? cardinalAxis = null;
        if (rawPickX is { } rx && rawPickZ is { } rz)
        {
            var rawCellX = rx;
            var rawCellZ = rz;
            if (s.GridEnabled && !ShapesGround)
            {
                var stepCells = GridStepCells(s.GridSizeMetres);
                rawCellX = (int)MathF.Round(rawCellX / (float)stepCells) * stepCells;
                rawCellZ = (int)MathF.Round(rawCellZ / (float)stepCells) * stepCells;
            }

            // Hold Shift to constrain placement/dragging: Square for Rectangle plots, Cardinal N/S or E/W for Roads/Canals/Polygons.
            if (shiftCardinal && !ShapesGround && _tool == PlannerTool.Plots && TryGetSquareOrigin(s) is { } sqOrig)
            {
                var sdx = rawCellX - sqOrig.CellX;
                var sdz = rawCellZ - sqOrig.CellZ;
                var side = Math.Max(Math.Abs(sdx), Math.Abs(sdz));
                rawCellX = sqOrig.CellX + (sdx < 0 ? -side : side);
                rawCellZ = sqOrig.CellZ + (sdz < 0 ? -side : side);
                cardinalAxis = "Square";
            }
            else if (shiftCardinal && !ShapesGround && TryGetCardinalOrigin() is { } origin)
            {
                var adx = Math.Abs(rawCellX - origin.CellX);
                var adz = Math.Abs(rawCellZ - origin.CellZ);
                if (adx >= adz)
                {
                    rawCellZ = origin.CellZ;
                    cardinalAxis = "Straight, west to east";
                }
                else
                {
                    rawCellX = origin.CellX;
                    cardinalAxis = "Straight, north to south";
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

        // Where clicks select there is no point to show, but for a controller this is its pointer.
        var showsPoint = !ShapesGround && (!(IsChoosing || _pickingLevel) || PadOnMap || IsDraggingHandle);
        _levelAt = rawPickX is { } levelX && rawPickZ is { } levelZ ? (levelX, levelZ) : null;
        _cursor3D = view3D && showsPoint && cursorCell is { } gcur ? new CellCoord(gcur.WorldX, gcur.WorldZ) : null;
        _cursor3DCardinal = cardinalAxis is not null;

        _brushAt = null;
        if (ShapesGround)
        {
            if (rawPickX is { } brushX && rawPickZ is { } brushZ)
                _brushAt = view3D ? new(brushX + 0.5f, brushZ + 0.5f)
                    : PadOnMap ? new(map.Snapshot.OriginCellX + _padCursorX * map.Width, map.Snapshot.OriginCellZ + (1 - _padCursorY) * map.Depth)
                    : SpotOf(map, f, pointer!.Value);
            if (PadOnMap) _padAt = _brushAt is { } under ? ScreenOf(map, f, under) : null;
            ShapeGround(ui, s, clickAction);
        }

        // Apply active anchor/bend/plot-corner drag (zero PNG flicker during drag), gate click, or click-to-place / finish.
        if (ShapesGround)
        {
            // Done above.
        }
        else if (IsDraggingHandle)
        {
            if (!_dragMoving && cursorCell is { } dragAt) _dragMoving = StartsToMove(new RoadPoint(dragAt.WorldX, dragAt.WorldZ), PointerOf(ui));
            if (!_dragMoving)
            {
                // Only pressed until now.
            }
            else if (_dragKind == DragKind.PlotMove)
            {
                if (_dragChainIdx < _plots.Count && cursorCell is { } dragCell)
                    DragPlot(_plots[_dragChainIdx], new RoadPoint(dragCell.WorldX, dragCell.WorldZ));
            }
            else if (_dragKind == DragKind.PlotCorner && _dragChainIdx < _plots.Count)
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
            else if (_dragKind == DragKind.PlotGate)
            {
                if (_dragChainIdx < _plots.Count && cursorCell is { } dragCell)
                    DragGate(_plots[_dragChainIdx].Shape, _dragIndex, dragCell.WorldX, dragCell.WorldZ);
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
                var changed = _dragChanged;
                var onlyClicked = !_dragMoving;
                _dragChanged = false;
                _dragKind = DragKind.None;
                _dragChainIdx = -1;
                _dragIndex = -1;
                if (changed) OnPlanEdited(immediatePreview: true, recompositePng: true);
                if (onlyClicked && _releaseSelects is { } next) Select(next);
                else if (onlyClicked && _releaseDraws && cursorCell is { } spot) PlacePoint(s, new RoadPoint(spot.WorldX, spot.WorldZ));
            }
        }
        else if (clickAction == MapClickAction.PickLevel)
        {
            if (_levelAt is var (levelAtX, levelAtZ) && LevelAt(_under, levelAtX, levelAtZ) is { } picked) SetBuildLevel(picked.Level);
        }
        else if (clickAction == MapClickAction.FinishChain && _pickingLevel)
        {
            _pickingLevel = false;
        }
        else if (clickAction == MapClickAction.Place && cursorCell is { } cc)
        {
            PlacePoint(s, new RoadPoint(cc.WorldX, cc.WorldZ));
        }
        else if (clickAction == MapClickAction.LetGo)
        {
            if (IsEditing) EndEditing(s);
        }
        else if (clickAction == MapClickAction.FinishChain && _pressedGate is var (ofPlot, gate) && ofPlot < _plots.Count)
        {
            RemoveGate(ofPlot, gate);
        }
        else if (clickAction == MapClickAction.FinishChain && IsChoosing && (_under.Count > 0 || !IsEditing) && _levelAt is var (underX, underZ) && PointerOf(ui) is { } listAt)
        {
            OpenLayerMenu(listAt, underX, underZ);
        }
        else if (clickAction == MapClickAction.FinishChain)
        {
            var finished = _tool == PlannerTool.Plots ? FinishActivePlot(edit: true) : FinishActiveChain(edit: true);
            if (!finished && IsEditing) EndEditing(s);
        }

        // Draw previously built Network layer (when enabled in Map Options) underneath active planned items.
        if (s.ShowNetwork && _networkItems.Count > 0)
            DrawBuiltNetworkOverlay(ui, map, drawX, drawY, drawW, drawH, u0, v0, u1, v1, u);

        // Draw BOTH plot and road/canal/bridge overlays so mixed blueprints stay fully visible and editable together.
        DrawInTheWay(ui, map, drawX, drawY, drawW, drawH, u0, v0, u1, v1, u);
        DrawPlannedPlotsOverlay(ui, s, map, drawX, drawY, drawW, drawH, u0, v0, u1, v1, u, _tool == PlannerTool.Plots && !ShapesGround ? cursorCell : null);
        DrawPlannedRoadsOverlay(ui, s, map, drawX, drawY, drawW, drawH, u0, v0, u1, v1, u, _tool != PlannerTool.Plots && !ShapesGround ? cursorCell : null);

        DrawNames(map, f);
        DrawPadlocks(map, f);
        if (ShapesGround)
        {
            _shownFrame = f;
            DrawBrush(ui, s, map, f);
        }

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

        if (showsPoint && cursorCell is { } cur && WorldCellToScreen(map, cur.WorldX, cur.WorldZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var sx, out var sy))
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
                DrawFloatingTag(ui, sx, sy + 46f, cardinalAxis, Gold, drawX, drawY, mapRight, mapBottom, u);
            }
        }

        if (view3D)
        {
            DrawMapControls(s, areaX, areaY, areaW, areaH, view3D);
        }
        else
        {
            Vector2? mark = cursorCell is { } mc && WorldCellToScreen(map, mc.WorldX, mc.WorldZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var rulerX, out var rulerY)
                ? new Vector2(rulerX, rulerY)
                : null;
            DrawRulers(map, areaX, areaY, areaW, areaH, f, mark);
            DrawMapControls(s, areaX + RulerLeft, areaY + RulerTop, areaW - RulerLeft, areaH - RulerTop, view3D);
        }
        DrawStartHint(s, areaX, areaY, areaW, areaH);
        DrawHoverCard(areaX, areaY, areaW, areaH);
        DrawReadout(s, areaX, areaY + areaH, areaW, map, cursorCell is { } c ? (c.LocalX, c.LocalZ) : null);
    }

    private void PlacePoint(PlannerClientConfig s, RoadPoint at)
    {
        // A click beside the item being edited means drawing a new one, in the player's own style.
        if (IsEditing) EndEditing(s);
        if (_tool == PlannerTool.Plots) AddPlotPoint(at);
        else AddWaypoint(at, joinsNode: _connectNode is not null);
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
        if (_dragKind == DragKind.PlotMove) return _dragFrom;
        if (_dragKind == DragKind.PlotGate) return null;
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

    private void TakePlot(int plotIdx, Vector2 pointer)
    {
        TakeHold(DragKind.PlotMove, plotIdx, 0, pointer);
        _plotMovePoints = [.. _plots[plotIdx].Shape.Points];
    }

    private void TakeHold(DragKind kind, int item, int index, Vector2 pointer)
    {
        _dragKind = kind;
        _dragChainIdx = item;
        _dragIndex = index;
        _dragPressed = pointer;
        _dragFrom = null;
        _dragMoving = false;
        _releaseSelects = null;
        _releaseDraws = false;
    }

    /// <summary>A click beside the middle of a point doesn't move it there.</summary>
    private bool StartsToMove(RoadPoint at, Vector2? pointer)
    {
        _dragFrom ??= at;
        // A controller's cursor goes from cell to cell, so there every step counts.
        return _dragPressed is { } from ? pointer is { } p && Vector2.Distance(p, from) > 6f : at != _dragFrom.Value;
    }

    private void RemoveGate(int plotIdx, int gate)
    {
        SelectAndSyncPlanItem(SelectedPlanKind.Plot, plotIdx);
        var gates = _plots[_selPlanIdx].Shape.Gates;
        if (gate < gates.Count) gates.RemoveAt(gate);
        MarkSelectedEditTouched();
        OnPlanEdited(immediatePreview: true);
    }

    /// <summary>The gate goes to the nearest place on the plot's outline, on any side.</summary>
    private void DragGate(PlotShape shape, int index, int cellX, int cellZ)
    {
        if (index < 0 || index >= shape.Gates.Count) return;
        var (_, edge, along, length) = PlotGeometry.NearestEdge(cellX, cellZ, shape.Points);
        if (length < 2f) return;
        var gate = new PlotGate(edge, MathF.Round(along) / length);
        if (shape.Gates[index] == gate) return;
        shape.Gates[index] = gate;
        MarkSelectedEditTouched();
        OnPlanEdited(immediatePreview: false, recompositePng: false);
    }

    /// <summary>The handles on a plot's outline: one on each gate, and one on each side where another gate can be added.</summary>
    private static void GateHandles(PlannedPlot plot, List<(DragKind Kind, int Index, int X, int Z)> into)
    {
        into.Clear();
        if (plot.Profile.GateWidthCells <= 0) return;
        var shape = plot.Shape;
        var n = shape.Points.Count;
        for (var i = 0; i < shape.Gates.Count; i++)
            if (PlotGeometry.SpotOf(shape, shape.Gates[i], plot.Profile) is { } spot)
                into.Add((DragKind.PlotGate, i, (int)MathF.Round(spot.X), (int)MathF.Round(spot.Z)));
        var gates = into.Count;
        for (var ei = 0; ei < n && shape.Gates.Count < PlotShape.MaxGates; ei++)
        {
            if (PlotGeometry.SpotOf(shape, new PlotGate(ei, 0.5f), plot.Profile) is not { } middle) continue;
            var taken = false;
            for (var i = 0; i < gates; i++)
                taken |= float.Hypot(into[i].X - middle.X, into[i].Z - middle.Z) < plot.Profile.GateWidthCells + 4;
            if (!taken) into.Add((DragKind.PlotGateAdd, ei, (int)MathF.Round(middle.X), (int)MathF.Round(middle.Z)));
        }
    }

    private readonly List<(DragKind Kind, int Index, int X, int Z)> _gateHandles = [];
    private (int Plot, int Gate)? _pressedGate;

    private void DragPlot(PlannedPlot plot, RoadPoint at)
    {
        if (!ReferenceEquals(SelectedItem(), plot))
        {
            // Selecting it can take another one out of the plan.
            SelectAndSyncPlanItem(SelectedPlanKind.Plot, _dragChainIdx);
            _dragChainIdx = _selPlanIdx;
        }
        var from = _dragFrom ?? at;
        int dx = at.CellX - from.CellX, dz = at.CellZ - from.CellZ;
        var points = plot.Shape.Points;
        var first = new RoadPoint(_plotMovePoints[0].CellX + dx, _plotMovePoints[0].CellZ + dz);
        if (points[0] == first) return;
        for (var i = 0; i < points.Count; i++)
            points[i] = new RoadPoint(_plotMovePoints[i].CellX + dx, _plotMovePoints[i].CellZ + dz);
        MarkSelectedEditTouched();
        OnPlanEdited(immediatePreview: false, recompositePng: false);
    }

    /// <summary>The map point under the pointer lies inside the plot's outline on the screen.</summary>
    private bool IsInPlot(DecodedMap map, PlotShape shape, Vector2 p, float drawX, float drawY, float drawW, float drawH, float u0, float v0, float u1, float v1)
    {
        var inside = false;
        var pts = shape.Points;
        if (pts.Count < 3) return false;
        var b = WorldCellToUnclampedScreen(map, pts[^1].CellX, pts[^1].CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1);
        foreach (var pt in pts)
        {
            var a = WorldCellToUnclampedScreen(map, pt.CellX, pt.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1);
            if (a.X < -9e4f || b.X < -9e4f) return false; // a corner behind the camera
            if (a.Y > p.Y != b.Y > p.Y && p.X < (b.X - a.X) * (p.Y - a.Y) / (b.Y - a.Y) + a.X) inside = !inside;
            b = a;
        }
        return inside;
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

    /// <summary>A pond's shore, on whole cells.</summary>
    private static List<RoadPoint> PondLine(List<RoadPoint> corners, PlotProfile p) =>
        [.. PondGeometry.Outline(corners, p).Select(p => new RoadPoint((int)MathF.Round(p.X), (int)MathF.Round(p.Z))).Distinct()];

    /// <summary>How large a plot is, and with what lies around it.</summary>
    private static string PlotSize(PlotProfile p, float wide, float deep) => p.MaxOuterCells is > 0 and var outer
        ? $"{wide:0.#} × {deep:0.#} m inside, {wide + outer:0.#} × {deep + outer:0.#} m in all"
        : $"{wide:0.#} × {deep:0.#} m ({wide * deep:0.#} m²)";

    /// <summary>How far what lies around a plot reaches, as roads show their width while they're drawn.</summary>
    private void DrawOutsideLine(UiDraw ui, DecodedMap map, List<RoadPoint> corners, PlotProfile p,
        float drawX, float drawY, float drawW, float drawH, float u0, float v0, float u1, float v1)
    {
        if (p.MaxOuterCells <= 0 || corners.Count < 3 || PlotGeometry.PolygonAreaCells(corners) < 4f) return;
        var line = p.IsPond ? PondGeometry.Outline(corners, p) : [.. corners.Select(c => ((float)c.CellX, (float)c.CellZ))];
        List<RoadPoint> around = [.. PlotGeometry.OutsideLine(line, p.MaxOuterCells, p.IsPond ? p.Straight : p.SquareOutside)
            .Select(q => new RoadPoint((int)MathF.Round(q.X), (int)MathF.Round(q.Z))).Distinct()];
        for (var i = 0; i < around.Count; i++)
            DrawNetworkEdge(ui, map, around[i], null, around[(i + 1) % around.Count], drawX, drawY, drawW, drawH, u0, v0, u1, v1, new Color(AccentBlue.R, AccentBlue.G, AccentBlue.B, 190), 1.5f);
    }

    /// <summary>The lines of what is selected, on a dark edge so that they show on any ground.</summary>
    private void DrawSelectedLine(UiDraw ui, DecodedMap map, IEnumerable<(RoadPoint A, RoadPoint? Control, RoadPoint B)> pieces,
        float drawX, float drawY, float drawW, float drawH, float u0, float v0, float u1, float v1)
    {
        foreach (var (color, half) in new[] { (new Color(0, 0, 0, 190), 4.4f), (Selected, 2.7f) })
            foreach (var (a, control, b) in pieces)
                DrawNetworkEdge(ui, map, a, control, b, drawX, drawY, drawW, drawH, u0, v0, u1, v1, color, half);
    }

    /// <summary>Marks blocks that City Planner didn't put there: the ground around them stays as well, also when they are buried.</summary>
    private void DrawInTheWay(UiDraw ui, DecodedMap map,
        float drawX, float drawY, float drawW, float drawH, float u0, float v0, float u1, float v1, float u)
    {
        if (_preview is not { Ok: true, InTheWay: { Count: > 0 } there } || TotalWaypointCount() == 0) return;
        var r = Math.Max(2.4f, 0.0026f * u);
        foreach (var (x, z) in there)
            if (WorldCellToScreen(map, x, z, drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var sx, out var sy))
                ui.DrawRect(UiLayer.Window, sx - r - 1.2f, sy - r - 1.2f, sx + r + 1.2f, sy + r + 1.2f, new Color(0, 0, 0, 210), 0, 0);
        foreach (var (x, z) in there)
            if (WorldCellToScreen(map, x, z, drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var sx, out var sy))
                ui.DrawRect(UiLayer.Window, sx - r, sy - r, sx + r, sy + r, ErrorCoral, 0, 0);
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
            var drawn = PlotProfile.FromConfig(s);
            List<RoadPoint> corners = s.PolygonPlots ? [.. _activePlotPoints] : PlotShape.FromRectangle(_activePlotPoints[0], target).Points;
            if (s.PolygonPlots && corners[^1] != target) corners.Add(target);
            DrawOutsideLine(ui, map, corners, drawn, drawX, drawY, drawW, drawH, u0, v0, u1, v1);
            if (drawn.IsPond)
            {
                if (corners.Count >= 3 && PlotGeometry.PolygonAreaCells(corners) >= 4f)
                {
                    var shore = PondLine(corners, drawn);
                    for (var i = 0; i < shore.Count; i++)
                        DrawNetworkEdge(ui, map, shore[i], null, shore[(i + 1) % shore.Count], drawX, drawY, drawW, drawH, u0, v0, u1, v1, White, 1.5f);
                }
            }
            if (!s.PolygonPlots)
            {
                var a = _activePlotPoints[0];
                for (var i = 0; i < 4; i++)
                    DrawGuideLine(ui, map, corners[i], corners[(i + 1) % 4], drawX, drawY, drawW, drawH, u0, v0, u1, v1, CreativeGreen);

                if (WorldCellToScreen(map, target.CellX, target.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var tx, out var ty))
                {
                    var wM = Math.Abs(target.CellX - a.CellX) * 0.5f;
                    var dM = Math.Abs(target.CellZ - a.CellZ) * 0.5f;
                    DrawFloatingTag(ui, tx, ty, PlotSize(drawn, wM, dM), CreativeGreen, drawX, drawY, mapRight, mapBottom, u);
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
                    var hint = _activePlotPoints.Count >= 3 ? $"{segM:0.#} m · {Tell("right-click to close")}" : $"{segM:0.#} m";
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
            var n = plot.Points.Count;
            if (n < 3) continue;

            var isSel = _selPlanKind == SelectedPlanKind.Plot && _selPlanIdx == pi;
            var isEdgeHov = (_hoverPlanEdgeKind == SelectedPlanKind.Plot && _hoverPlanEdgeIdx == pi) || (_hoverKind == DragKind.PlotMove && _hoverChainIdx == pi);
            var outlineCol = isEdgeHov ? White : new Color(184, 242, 192, 210);
            var line = pp.Profile.IsPond ? PondLine(plot.Points, pp.Profile) : plot.Points;
            if (isSel || (IsDraggingHandle && _dragChainIdx == pi && _dragKind is DragKind.PlotCorner or DragKind.PlotMove or DragKind.PlotGate))
                DrawSelectedLine(ui, map, line.Select((a, i) => (a, (RoadPoint?)null, line[(i + 1) % line.Count])).ToList(), drawX, drawY, drawW, drawH, u0, v0, u1, v1);
            else
                for (var i = 0; i < line.Count; i++)
                    DrawGuideLine(ui, map, line[i], line[(i + 1) % line.Count], drawX, drawY, drawW, drawH, u0, v0, u1, v1, outlineCol);

            if (_hoverKind == DragKind.PlotMove && _hoverChainIdx == pi && !IsDraggingHandle && !IsChoosing && (PadOnMap ? _padAt : PointerOf(ui)) is { } over)
                DrawFloatingTag(ui, over.X, over.Y, Tell($"Drag to move {ItemName(pp)}"), Gold, drawX, drawY, mapRight, mapBottom, u);

            GateHandles(pp, _gateHandles);
            {
                foreach (var (kind, gi, mx, mz) in _gateHandles)
                {
                    if (!WorldCellToScreen(map, mx, mz, drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var gx, out var gy)) continue;

                    var isActive = kind == DragKind.PlotGate;
                    var isHov = IsDraggingHandle
                        ? _dragKind == kind && _dragChainIdx == pi && _dragIndex == gi
                        : _hoverKind == kind && _hoverChainIdx == pi && _hoverIndex == gi;
                    var r = isActive ? gateR * 1.15f : isHov ? gateR * 1.1f : gateR * 0.78f;
                    var fill = isActive ? AccentBlue : isHov ? Gold : new Color(36, 46, 68, 220);
                    var rim = isActive || isHov ? White : GoldSoft;

                    ui.DrawRect(UiLayer.Window, gx - r - 1.5f, gy - r - 1.5f, gx + r + 1.5f, gy + r + 1.5f, new Color(0, 0, 0, 210), r, 0);
                    ui.DrawRect(UiLayer.Window, gx - r, gy - r, gx + r, gy + r, fill, r, 0);
                    ui.DrawRect(UiLayer.Window, gx - r - 1f, gy - r - 1f, gx + r + 1f, gy + r + 1f, rim, r, isActive || isHov ? 1.8f : 1.1f);

                    if (!isActive)
                    {
                        var arm = r * 0.62f;
                        ui.DrawRect(UiLayer.Window, gx - arm, gy - 0.8f, gx + arm, gy + 0.8f, isHov ? new Color(20, 24, 34) : GoldSoft, 0, 0);
                        ui.DrawRect(UiLayer.Window, gx - 0.8f, gy - arm, gx + 0.8f, gy + arm, isHov ? new Color(20, 24, 34) : GoldSoft, 0, 0);
                    }
                    if (isHov && !IsDraggingHandle)
                        DrawFloatingTag(ui, gx, gy, isActive ? PadOnMap ? "Hold A to move this gate. Press X to remove it." : "Drag to move this gate. Right-click to remove it." : Tell("Click to add a gate here"), AccentBlue, drawX, drawY, mapRight, mapBottom, u);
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
                var fill = isSel || isDragged ? Selected : isHovered ? Gold : White;
                var rim = isDragged || isHovered ? White : isSel ? SelectedRim : CreativeGreen;

                ui.DrawRect(UiLayer.Window, wx - r - 1.5f, wy - r - 1.5f, wx + r + 1.5f, wy + r + 1.5f, new Color(0, 0, 0, 210), 2f, 0);
                ui.DrawRect(UiLayer.Window, wx - r, wy - r, wx + r, wy + r, fill, 2f, 0);
                ui.DrawRect(UiLayer.Window, wx - r - 1f, wy - r - 1f, wx + r + 1f, wy + r + 1f, rim, 2f, isDragged || isHovered || isSel ? 1.8f : 1.2f);

                if (isDragged && plot.IsRectangle && n == 4)
                    DrawFloatingTag(ui, wx, wy, PlotSize(pp.Profile, plot.Points.Max(q => q.CellX) * 0.5f - plot.Points.Min(q => q.CellX) * 0.5f,
                        plot.Points.Max(q => q.CellZ) * 0.5f - plot.Points.Min(q => q.CellZ) * 0.5f), Selected, drawX, drawY, mapRight, mapBottom, u);
                if (isHovered && !IsDraggingHandle)
                    DrawFloatingTag(ui, wx, wy, Tell($"Drag to reshape {ItemName(pp)}"), Gold, drawX, drawY, mapRight, mapBottom, u);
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
                        draggedChain.Points[_dragIndex], drawX, drawY, drawW, drawH, u0, v0, u1, v1, u, showTag: true, HeightNote(draggedPc));
                if (_dragIndex >= 0 && _dragIndex + 1 < draggedChain.Points.Count)
                    DrawLiveSegmentOrCurve(ui, draggedProf, map, draggedChain.Points[_dragIndex], draggedChain.ControlAt(_dragIndex),
                        draggedChain.Points[_dragIndex + 1], drawX, drawY, drawW, drawH, u0, v0, u1, v1, u, showTag: _dragIndex == 0, HeightNote(draggedPc));
            }
            else if (_dragKind == DragKind.Bend && _dragIndex >= 0 && _dragIndex + 1 < draggedChain.Points.Count)
            {
                DrawLiveSegmentOrCurve(ui, draggedProf, map, draggedChain.Points[_dragIndex], draggedChain.ControlAt(_dragIndex),
                    draggedChain.Points[_dragIndex + 1], drawX, drawY, drawW, drawH, u0, v0, u1, v1, u, showTag: true, HeightNote(draggedPc));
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
                        DrawFloatingTag(ui, tx, ty, $"{distM:0.#} m · {Tell("click where it bends")}", AccentBlue, drawX, drawY, mapRight, mapBottom, u);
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
                    DrawFloatingTag(ui, cx, cy, Tell($"Drag to bend {ItemName(pc)}"), AccentBlue, drawX, drawY, mapRight, mapBottom, u);
            }
        }

        // Highlight selected or hovered planned chain centerlines so unbuilt edges can be clicked & styled directly.
        for (var ci = 0; ci < _chains.Count; ci++)
        {
            var pc = _chains[ci];
            var chain = pc.Chain;
            if (chain.SegmentCount == 0) continue;
            var isSel = (_selPlanKind == SelectedPlanKind.Chain && _selPlanIdx == ci) || ReferenceEquals(pc, _activeChain);
            var isEdgeHov = _hoverPlanEdgeKind == SelectedPlanKind.Chain && _hoverPlanEdgeIdx == ci;
            if (!isSel && !isEdgeHov) continue;

            if (isSel)
            {
                DrawSelectedLine(ui, map, Enumerable.Range(0, chain.SegmentCount).Select(si => (chain.Points[si], chain.ControlAt(si), chain.Points[si + 1])).ToList(),
                    drawX, drawY, drawW, drawH, u0, v0, u1, v1);
                continue;
            }
            for (var si = 0; si < chain.SegmentCount; si++)
                DrawNetworkEdge(ui, map, chain.Points[si], chain.ControlAt(si), chain.Points[si + 1], drawX, drawY, drawW, drawH, u0, v0, u1, v1, White, 2.6f);
        }

        DrawStageEnds(ui, map, drawX, drawY, drawW, drawH, u0, v0, u1, v1, u);

        // Draw anchor pins for every chain.
        var pinR = Math.Max(3.5f, 0.0048f * u);
        for (var ci = 0; ci < _chains.Count; ci++)
        {
            var pc = _chains[ci];
            var chain = pc.Chain;
            var isSel = (_selPlanKind == SelectedPlanKind.Chain && _selPlanIdx == ci) || ReferenceEquals(pc, _activeChain);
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
                var fill = isActiveTail && !(isDragged || isHovered || isJoin) ? AccentBlue : isSel || isDragged ? Selected : isHovered || isJoin ? Gold : White;
                var rim = isDragged || isHovered || isJoin || isActiveTail ? White : isSel ? SelectedRim : pc.Profile.HasWater ? AccentBlue : GoldSoft;

                ui.DrawRect(UiLayer.Window, wx - r - 1.5f, wy - r - 1.5f, wx + r + 1.5f, wy + r + 1.5f, new Color(0, 0, 0, 210), 2f, 0);
                ui.DrawRect(UiLayer.Window, wx - r, wy - r, wx + r, wy + r, fill, 2f, 0);
                ui.DrawRect(UiLayer.Window, wx - r - 1f, wy - r - 1f, wx + r + 1f, wy + r + 1f, rim, 2f, isDragged || isHovered || isSel ? 1.8f : 1.2f);

                if (isHovered && !IsDraggingHandle)
                    DrawFloatingTag(ui, wx, wy, Tell($"Drag to move {ItemName(pc)}"), Gold, drawX, drawY, mapRight, mapBottom, u);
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
        ui.DrawRect(UiLayer.Window, bx - 6f, by - 4f, bx + tw + 6f, by + th + 4f, GameLook.Tip.WithAlpha(240), 0, 0);
        ui.DrawRect(UiLayer.Window, bx - 6f, by - 4f, bx + tw + 6f, by + th + 4f, border, 0, 1.2f);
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
                tail, control, target, map, _activeChain is { } drawn ? RoadLine(map, drawn) : RoadSurface(map), _footprint,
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
                        overrideTagSuffix: piece.IsBridge ? $" · Auto-Bridge ({StyleLabel(s, PlannerTool.Bridges)})" : " · Auto-Bridge");
                }
                return;
            }
        }

        DrawLiveSegmentOrCurve(ui, activeProf, map, tail, control, target, drawX, drawY, drawW, drawH, u0, v0, u1, v1, u, showTag: true, HeightNote(_activeChain));
    }

    private string? HeightNote(PlannedChain? chain) =>
        chain?.Level is { } level ? $" · at {LevelText(level + chain.HeightCells)}" : chain is { HeightCells: not 0 } ? $" · {HeightText(chain.HeightCells)}" : null;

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
            // In a plan that is built in parts, what is there of it shows as built.
            var inPlan = IsEntryBeingEdited(item.EntryId);
            if (inPlan && !_chains.Any(c => c.ReplacingEntryId == item.EntryId && BuiltPart(c) > 0 && !ReferenceEquals(c, SelectedItem()))) continue;

            var isHov = _hoverNetworkEntryId == item.EntryId;
            var through = item.Locked && !isHov && IsChoosing; // clicks go through it

            if (item.Plot is { } pp)
            {
                var pts = pp.Shape.Points;
                if (pts.Count < 3) continue;
                var col = isHov ? White : new Color(118, 214, 146, through ? (byte)90 : (byte)175);
                for (var i = 0; i < pts.Count; i++)
                    DrawNetworkEdge(ui, map, pts[i], null, pts[(i + 1) % pts.Count], drawX, drawY, drawW, drawH, u0, v0, u1, v1, col, isHov ? 2.2f : 1.4f);
                for (var i = 0; i < pts.Count; i++)
                {
                    if (!WorldCellToScreen(map, pts[i].CellX, pts[i].CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var sx, out var sy)) continue;
                    ui.DrawRect(UiLayer.Window, sx - nodeR, sy - nodeR, sx + nodeR, sy + nodeR, new Color(16, 22, 34, 220), nodeR, 0);
                    ui.DrawRect(UiLayer.Window, sx - nodeR, sy - nodeR, sx + nodeR, sy + nodeR, col, nodeR, isHov ? 1.6f : 1.1f);
                }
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
                var col = isHov ? White : through ? baseCol.WithAlpha((byte)(baseCol.A / 2)) : baseCol;
                var thick = isHov ? 2.5f : pc.Profile.IsBridge ? 2.2f : 1.5f;

                void Line(RoadChain chain, Color color)
                {
                    for (var si = 0; si < chain.SegmentCount; si++)
                        DrawNetworkEdge(ui, map, chain.Points[si], chain.ControlAt(si), chain.Points[si + 1], drawX, drawY, drawW, drawH, u0, v0, u1, v1, color, thick);
                }
                if (pc.Reach > 0)
                {
                    // The rest of it is only faint.
                    var (there, rest) = RoadGeometry.Split(pc.Chain, pc.Reach);
                    if (!inPlan) Line(rest, col.WithAlpha((byte)(col.A * 2 / 5)));
                    Line(there, col);
                }
                else
                {
                    Line(pc.Chain, col);
                }
                if (inPlan) continue;

                for (var i = 0; i < pts.Count; i++)
                {
                    if (!WorldCellToScreen(map, pts[i].CellX, pts[i].CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var sx, out var sy)) continue;
                    var r = isHov ? nodeR * 1.25f : nodeR;
                    ui.DrawRect(UiLayer.Window, sx - r, sy - r, sx + r, sy + r, new Color(16, 22, 34, 225), r, 0);
                    ui.DrawRect(UiLayer.Window, sx - r, sy - r, sx + r, sy + r, col, r, isHov ? 1.6f : 1.1f);
                }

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
        var stats = RoadGeometry.MeasureSegment(a, control, b, RoadSurface(map));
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

    private void UpdateHoveredNode(Vector2? pointer, DecodedMap map, float drawX, float drawY, float drawW, float drawH,
        float u0, float v0, float u1, float v1)
    {
        _connectNode = null;
        if (IsDraggingHandle) return;
        // Nothing is hovered while a mouse button moves the view, so a right-click has to remember the gate it started on.
        if (_hoverKind == DragKind.PlotGate) _pressedGate = (_hoverChainIdx, _hoverIndex);
        else if (!_panning && !_orbiting3D) _pressedGate = null;
        _hoverKind = DragKind.None;
        _hoverChainIdx = -1;
        _hoverIndex = -1;
        _hoverPlanEdgeKind = SelectedPlanKind.None;
        _hoverPlanEdgeIdx = -1;
        _hoverNetworkEntryId = 0;
        // The same for what a right-click lists.
        if (!_panning && !_orbiting3D)
        {
            _under.Clear();
            _next = null;
        }
        if (_layerMenu is not null)
        {
            if (_layerInMenu is { } shown) Highlight(shown);
            return;
        }
        if (_building || _panning) return;
        if (pointer is not { } ptr) return;
        if (ptr.X < drawX || ptr.X > drawX + drawW || ptr.Y < drawY || ptr.Y > drawY + drawH) return;

        if (_pickingLevel)
        {
            // Also what is locked, and always what is on top.
            LookUnder(ptr, map, drawX, drawY, drawW, drawH, u0, v0, u1, v1);
            (_hoverKind, _hoverPlanEdgeKind, _hoverPlanEdgeIdx, _hoverNetworkEntryId) = (DragKind.None, SelectedPlanKind.None, -1, 0);
            if (_under.Count > 0) Highlight(_under[0]);
            return;
        }

        // The controller's cursor stops on the grid only, so it reaches half a step further.
        var further = PadOnMap ? _padReach : 0;
        var bestDistSq = MathF.Pow(Math.Max(14f, further * 1.3f), 2);

        // While actively sketching a plot polygon/rectangle, avoid stealing clicks onto existing handles.
        if (_activePlotPoints.Count > 0) return;

        // While drawing a line, a click on a node joins the line to it. Only the line's own last node can still be dragged.
        void TryNode(RoadPoint wp)
        {
            if (!WorldCellToScreen(map, wp.CellX, wp.CellZ, drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var sx, out var sy)) return;
            var dSq = (ptr.X - sx) * (ptr.X - sx) + (ptr.Y - sy) * (ptr.Y - sy);
            if (dSq >= bestDistSq) return;
            bestDistSq = dSq;
            _connectNode = wp;
        }
        if (_activeChain is { } drawing && _tool != PlannerTool.Plots)
        {
            var tail = drawing.Chain.Points[^1];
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

        // The points of everything planned can be dragged with any tool. Where clicks select, only those of what is selected.
        var choosing = IsChoosing;
        var selected = choosing ? SelectedItem() : null;
        if (_activeChain is null)
        {
            for (var pi = 0; pi < _plots.Count; pi++)
            {
                var pp = _plots[pi];
                if (choosing && !ReferenceEquals(pp, selected)) continue;
                var plot = pp.Shape;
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
                GateHandles(pp, _gateHandles);
                {
                    foreach (var (kind, gi, mx, mz) in _gateHandles)
                    {
                        if (!WorldCellToScreen(map, mx, mz, drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var sx, out var sy)) continue;
                        var dSq = (ptr.X - sx) * (ptr.X - sx) + (ptr.Y - sy) * (ptr.Y - sy);
                        if (dSq < bestDistSq)
                        {
                            bestDistSq = dSq;
                            _hoverKind = kind;
                            _hoverChainIdx = pi;
                            _hoverIndex = gi;
                        }
                    }
                }
            }
        }

        for (var ci = 0; ci < _chains.Count; ci++)
        {
            if (choosing && !ReferenceEquals(_chains[ci], selected)) continue;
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

        if (choosing)
        {
            LookUnder(ptr, map, drawX, drawY, drawW, drawH, u0, v0, u1, v1);
            return;
        }
        if (_hoverKind != DragKind.None) return;

        if (_tool == PlannerTool.Plots)
        {
            // A plot can be dragged as a whole. A click in it draws, as everywhere.
            for (var pi = _plots.Count - 1; pi >= 0; pi--)
            {
                if (!IsInPlot(map, _plots[pi].Shape, ptr, drawX, drawY, drawW, drawH, u0, v0, u1, v1)) continue;
                _hoverKind = DragKind.PlotMove;
                _hoverChainIdx = pi;
                _hoverIndex = 0;
                return;
            }
            return;
        }
        // A new line starts on the node of a built one that is near.
        if (!config.Value.ShowNetwork) return;
        foreach (var item in _networkItems)
            if (item.Chain is { } line && !IsEntryBeingEdited(item.EntryId))
                foreach (var wp in line.Chain.Points)
                    TryNode(wp);
    }

    private enum MapClickAction { None, Place, FinishChain, EndDrag, LetGo, PickLevel, Shape }

    /// <summary>The left button went down on the map: takes hold of what is under the pointer, or places a point.</summary>
    private MapClickAction PressMap(Vector2 pointer)
    {
        if (_pickingLevel) return MapClickAction.PickLevel;
        if (_terrainMode) return MapClickAction.Shape;
        if (IsChoosing && _hoverKind is DragKind.None or DragKind.PlotMove) return PressToSelect(pointer);
        if (_hoverKind == DragKind.PlotMove)
        {
            TakePlot(_hoverChainIdx, pointer);
            _releaseDraws = true;
        }
        else if (_hoverKind == DragKind.PlotGateAdd)
        {
            if (_hoverChainIdx < 0 || _hoverChainIdx >= _plots.Count) return MapClickAction.None;
            // Selecting can take another item out of the plan, so the place in the list is only right afterwards.
            SelectAndSyncPlanItem(SelectedPlanKind.Plot, _hoverChainIdx);
            var gates = _plots[_selPlanIdx].Shape.Gates;
            gates.Add(new PlotGate(_hoverIndex, 0.5f));
            TakeHold(DragKind.PlotGate, _selPlanIdx, gates.Count - 1, pointer);
            MarkSelectedEditTouched();
            OnPlanEdited(immediatePreview: true);
        }
        else if (_hoverKind != DragKind.None)
        {
            // A click on a point of what is selected goes on to what is below it, too.
            var next = IsChoosing ? _next : null;
            if (next is not null) _clicked = OpenUnder();
            if (_activeChain is null)
                SelectAndSyncPlanItem(_hoverKind is DragKind.PlotCorner or DragKind.PlotGate ? SelectedPlanKind.Plot : SelectedPlanKind.Chain, _hoverChainIdx);
            TakeHold(_hoverKind, _activeChain is null ? _selPlanIdx : _hoverChainIdx, _hoverIndex, pointer);
            _releaseSelects = next;
        }
        else
        {
            return MapClickAction.Place;
        }
        return MapClickAction.None;
    }

    private MapClickAction HandleMapInput(UiDraw ui, PlannerClientConfig s, DecodedMap map, in MapFrame f, float canvasH)
    {
        var dt = (float)Math.Clamp(ui.DeltaSeconds, 0.001, 0.1);
        // Pixels that the whole map would take at this zoom.
        var fullW = f.W / (f.U1 - f.U0);
        var fullH = f.H / (f.V1 - f.V0);
        var action = MapClickAction.None;

        var panBits = Volatile.Read(ref _panKeys);
        if (panBits != 0)
        {
            var vx = ((panBits & PanBitD) != 0 ? 1f : 0f) - ((panBits & PanBitA) != 0 ? 1f : 0f);
            var vy = ((panBits & PanBitS) != 0 ? 1f : 0f) - ((panBits & PanBitW) != 0 ? 1f : 0f);
            var len = MathF.Sqrt(vx * vx + vy * vy);
            if (len > 0.001f)
            {
                var go = 0.75f * canvasH * dt;
                _viewCenterX += vx / len * go / fullW;
                _viewCenterY += vy / len * go / fullH;
            }
        }

        if (_wheel != 0 && PointerOf(ui) is { } wp && f.Has(wp) && !IsOverMapControls(wp))
        {
            // The spot under the pointer stays there.
            float offX = wp.X - (f.X + f.W / 2f), offY = wp.Y - (f.Y + f.H / 2f);
            float mapU = _viewCenterX + offX / fullW, mapV = _viewCenterY + offY / fullH;
            var before = _zoom;
            _zoom = Math.Clamp(_zoom * MathF.Pow(1.22f, _wheel), MinZoom, MaxZoom);
            fullW *= _zoom / before;
            fullH *= _zoom / before;
            _viewCenterX = mapU - offX / fullW;
            _viewCenterY = mapV - offY / fullH;
        }

        var leftDown = IsHeld(ui, UiMouseButton.Left);
        var rightDown = IsHeld(ui, UiMouseButton.Right);
        var middleDown = IsHeld(ui, UiMouseButton.Middle);
        var panDown = rightDown || middleDown;

        // Also when the mouse has left the window meanwhile.
        if (!leftDown && _leftButtonWasDown && IsDraggingHandle)
            action = MapClickAction.EndDrag;
        if (PointerOf(ui) is { } ptr)
        {
            var overMap = f.Has(ptr) && !IsOverMapControls(ptr);

            if (leftDown && !_leftButtonWasDown && overMap && !_panning)
            {
                action = PressMap(ptr);
            }

            var panJustPressed = (rightDown && !_rightButtonWasDown) || (middleDown && !_middleButtonWasDown);
            if (!_panning && !IsDraggingHandle && !InStroke && panJustPressed && overMap)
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
                    _viewCenterX -= dx / fullW;
                    _viewCenterY -= dy / fullH;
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

        if (PadOnMap)
        {
            var pad = _pad;
            if (pad.Connected)
            {
                var before = _zoom;
                if (pad.RightTrigger > 0.08f)
                    _zoom = Math.Clamp(_zoom * (1f + pad.RightTrigger * 1.6f * dt), MinZoom, MaxZoom);
                if (pad.LeftTrigger > 0.08f)
                    _zoom = Math.Clamp(_zoom / (1f + pad.LeftTrigger * 1.6f * dt), MinZoom, MaxZoom);
                fullW *= _zoom / before;
                fullH *= _zoom / before;

                if (pad.RightStick.LengthSquared() > 0.01f)
                {
                    _viewCenterX += pad.RightStick.X * 0.7f * canvasH * dt / fullW;
                    _viewCenterY -= pad.RightStick.Y * 0.7f * canvasH * dt / fullH;
                }
                float wasX = _padCursorX, wasY = _padCursorY;
                if (pad.LeftStick.LengthSquared() > 0.01f)
                {
                    _padCursorX = Math.Clamp(_padCursorX + pad.LeftStick.X * 0.55f * canvasH * dt / fullW, 0f, 1f);
                    _padCursorY = Math.Clamp(_padCursorY - pad.LeftStick.Y * 0.55f * canvasH * dt / fullH, 0f, 1f);
                }

                var stepCells = s.GridEnabled ? GridStepCells(s.GridSizeMetres) : 1;
                var stepU = stepCells / (float)Math.Max(1, map.Width);
                var stepV = stepCells / (float)Math.Max(1, map.Depth);
                _padCursorX = Math.Clamp(_padCursorX + _dpad.X * stepU, 0f, 1f);
                _padCursorY = Math.Clamp(_padCursorY - _dpad.Y * stepV, 0f, 1f);

                // The view follows the cursor when it is moved past the edge.
                if (_padCursorX != wasX || _padCursorY != wasY)
                {
                    float halfU = f.W / fullW * 0.46f, halfV = f.H / fullH * 0.46f;
                    _viewCenterX = Math.Clamp(_viewCenterX, _padCursorX - halfU, _padCursorX + halfU);
                    _viewCenterY = Math.Clamp(_viewCenterY, _padCursorY - halfV, _padCursorY + halfV);
                }
            }
        }

        return action;
    }

    private static int GridStepCells(float gridSizeMetres) => Math.Max(1, (int)MathF.Round(gridSizeMetres * 2f));

    private MapClickAction Handle3DCameraInput(UiDraw ui, PlannerClientConfig s, DecodedMap map, in MapFrame f)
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
        if (!_behind && !UiWidgets.Input.TextActive)
        {
            if (ui.KeyPressed(UiKey.Left, repeat: true, claim: true)) _cam3D.Orbit(-0.08, 0.0);
            if (ui.KeyPressed(UiKey.Right, repeat: true, claim: true)) _cam3D.Orbit(0.08, 0.0);
            if (ui.KeyPressed(UiKey.Up, repeat: true, claim: true)) _cam3D.Orbit(0.0, 0.05);
            if (ui.KeyPressed(UiKey.Down, repeat: true, claim: true)) _cam3D.Orbit(0.0, -0.05);
        }

        if (_wheel != 0 && PointerOf(ui) is { } wp && f.Has(wp) && !IsOverMapControls(wp))
            _cam3D.ZoomByFactor(Math.Pow(0.86, _wheel));

        var leftDown = IsHeld(ui, UiMouseButton.Left);
        var rightDown = IsHeld(ui, UiMouseButton.Right);
        var middleDown = IsHeld(ui, UiMouseButton.Middle);
        var altHeld = ui.HeldMods.HasFlag(KeyMods.Alt);
        var orbitDown = middleDown || (rightDown && altHeld);
        var panDown = rightDown && !altHeld;

        if (!leftDown && _leftButtonWasDown && IsDraggingHandle)
            action = MapClickAction.EndDrag;
        if (PointerOf(ui) is { } ptr)
        {
            var overMap = f.Has(ptr) && !IsOverMapControls(ptr);

            if (leftDown && !_leftButtonWasDown && overMap && !_panning && !_orbiting3D)
            {
                action = PressMap(ptr);
            }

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
            if (!_panning && !_orbiting3D && !IsDraggingHandle && !InStroke && panJustPressed && overMap)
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
                    var mPerPx = _cam3D.DistanceMetres * 1.15 / Math.Max(300.0, f.H);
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

        if (PadOnMap)
        {
            var pad = _pad;
            if (pad.Connected)
            {
                if (pad.RightTrigger > 0.08f) _cam3D.ZoomByFactor(1.0 / (1.0 + pad.RightTrigger * 1.4 * dt));
                if (pad.LeftTrigger > 0.08f) _cam3D.ZoomByFactor(1.0 + pad.LeftTrigger * 1.4 * dt);
                if (pad.LeftStick.LengthSquared() > 0.01f)
                    _cam3D.PanGround(map, pad.LeftStick.X * panSpeed * dt, pad.LeftStick.Y * panSpeed * dt);
                if (pad.RightStick.LengthSquared() > 0.01f)
                    _cam3D.Orbit(pad.RightStick.X * 1.8 * dt, -pad.RightStick.Y * 1.2 * dt);

                var step = s.GridEnabled ? s.GridSizeMetres : 0.5;
                if (_dpad != default) _cam3D.PanGround(map, _dpad.X * step, _dpad.Y * step);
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

    private void AdjustZoom(float factor)
    {
        if (Is3DViewActive(config.Value))
            _cam3D.ZoomByFactor(1.0 / factor);
        else
            _zoom = Math.Clamp(_zoom * factor, MinZoom, MaxZoom);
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
