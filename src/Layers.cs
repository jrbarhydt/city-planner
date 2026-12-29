using System.Numerics;
using Kiln;

namespace CityPlanner;

/// <summary>What lies where on the map, and what is on top there.</summary>
internal static class Layers
{
    /// <summary>In one plan a road goes over the plots, and a canal or bridge over the roads.</summary>
    public static int Rank(PlannedChain? chain, PlannedPlot? plot) =>
        plot is not null ? plot.Profile.IsPond ? 1 : 0 : chain!.Profile.IsBridge ? 4 : chain.Profile.LevelElevation || chain.Profile.HasWater ? 3 : 2;

    /// <summary>Whether a spot is on a road, canal or bridge.</summary>
    /// <param name="reach">How far beside it still counts, in cells.</param>
    public static bool IsOn(PlannedChain road, float x, float z, float reach)
    {
        var half = Math.Max(road.Profile.MaxOuterCells + 0.5f, reach);
        var chain = road.Chain;
        if (chain.Points.Count == 0 || !IsNear(chain.Points.Concat(chain.Controls.OfType<RoadPoint>()), x, z, half + reach)) return false;
        var pieces = RoadGeometry.PiecesOf(chain);
        for (var i = 0; i < pieces.Count; i++)
        {
            var (x0, z0, x1, z1, arc0, arc1) = pieces[i];
            var length = arc1 - arc0;
            float ux = (x1 - x0) / length, uz = (z1 - z0) / length;
            var along = (x - x0) * ux + (z - z0) * uz;
            var beside = MathF.Abs((x - x0) * uz - (z - z0) * ux);
            var past = Math.Max(-along, along - length);
            // Round at a bend, but cut straight at its ends.
            var atEnd = along < 0 ? i == 0 : i == pieces.Count - 1;
            if (past <= 0 || (atEnd && past <= (road.Profile.HasFlatEnds ? half : reach)) ? beside <= half : !atEnd && float.Hypot(past, beside) <= half) return true;
        }
        return false;
    }

    /// <summary>Whether a spot is on a plot, its walls included.</summary>
    /// <param name="outline">Where its edge is: its corners, or the shore of a pond.</param>
    public static bool IsOn(PlannedPlot plot, IReadOnlyList<RoadPoint> outline, float x, float z, float reach)
    {
        if (outline.Count < 3) return false;
        var beside = Math.Max(plot.Profile.MaxOuterCells + 0.5f, reach);
        return IsNear(outline, x, z, beside) && (PlotGeometry.PointInPolygon(x, z, outline) || PlotGeometry.NearestEdge(x, z, outline).Dist <= beside);
    }

    private static bool IsNear(IEnumerable<RoadPoint> points, float x, float z, float reach)
    {
        float x0 = float.MaxValue, x1 = float.MinValue, z0 = float.MaxValue, z1 = float.MinValue;
        foreach (var p in points)
        {
            x0 = Math.Min(x0, p.CellX);
            x1 = Math.Max(x1, p.CellX);
            z0 = Math.Min(z0, p.CellZ);
            z1 = Math.Max(z1, p.CellZ);
        }
        return x >= x0 - reach && x <= x1 + reach && z >= z0 - reach && z <= z1 + reach;
    }
}

/// <summary>Choosing something on the map: with the Select tool, or with Alt held while a drawing tool is in hand. A click selects
/// what is on top and then what is below it, a right-click lists all that is there, and what is locked lets clicks through.</summary>
internal sealed partial class PlannerMode
{
    /// <param name="Planned">The road, canal, bridge or plot of the plan. Null for one that is as it was built.</param>
    /// <param name="Entry">Which built one it is.</param>
    private readonly record struct MapItem(object? Planned, long Entry);

    /// <param name="At">The elevation there, and whose it is.</param>
    private sealed record LayerMenu(List<MapItem> Layers, Vector2 Spot, LevelSpot? At);

    private bool _selectMode;            // the Select tool is in hand
    private bool _altDown;
    private PlannerTool? _drawTool;      // the tool that was in hand before something else was selected
    private readonly List<MapItem> _under = []; // all that is under the pointer, from the top down
    private List<MapItem> _clicked = [];   // what a click could select where the last one did
    private MapItem? _next;                // what a click selects now
    private MapItem? _releaseSelects;      // what is selected when what was pressed isn't dragged
    private bool _releaseDraws;          // the same, but a point is placed
    private bool _layersWanted;          // from the controller
    private LayerMenu? _layerMenu;
    private Vector4 _layerMenuBox;       // its corners, in units
    private MapItem? _layerInMenu;         // under the pointer there

    /// <summary>Clicks on the map select, and don't draw.</summary>
    private bool IsChoosing => (_selectMode || _altDown) && _activeChain is null && _pendingBend is null && _activePlotPoints.Count == 0;

    private void SetSelectMode(PlannerClientConfig s, bool on)
    {
        if (on)
        {
            FinishActiveChain();
            FinishActivePlot();
        }
        CancelNodeDrag();
        if (IsEditing) EndEditing(s);
        _selectMode = on;
        _clicked = [];
    }

    /// <summary>Takes the tool that something selected needs, until it's let go.</summary>
    private void HoldTool(PlannerTool tool)
    {
        if (_tool == tool) return;
        _drawTool ??= _tool;
        _tool = tool;
    }

    private void TakeDrawToolBack()
    {
        if (_drawTool is not { } own) return;
        _tool = own;
        _drawTool = null;
    }

    // ---- what is there ----

    /// <summary>A built one that is selected and not changed.</summary>
    private bool IsAsBuilt(long entry) => entry != 0 && entry == _loadedUntouchedEntryId;

    private bool IsSelected(MapItem layer) =>
        layer.Planned is { } planned ? ReferenceEquals(planned, SelectedItem()) : IsAsBuilt(layer.Entry) && ReplacingId(SelectedItem()) == layer.Entry;

    private bool IsLocked(MapItem layer) => layer.Planned is null && FindNetworkItem(layer.Entry) is { Locked: true };

    private object? ItemOf(MapItem layer)
    {
        if (layer.Planned is { } planned)
            return planned is PlannedChain chain ? _chains.Contains(chain) ? chain : null : _plots.Contains((PlannedPlot)planned) ? planned : null;
        return FindNetworkItem(layer.Entry) is { } built ? (object?)built.Chain ?? built.Plot : null;
    }

    private static bool IsOn(PlannedPlot plot, float x, float z, float reach) =>
        Layers.IsOn(plot, plot.Profile.IsPond ? PondLine(plot.Shape.Points, plot.Profile) : plot.Shape.Points, x, z, reach);

    /// <summary>What is planned lies over what is built. A built one that is only selected keeps its place.</summary>
    private void FindLayers(float x, float z, float reach, List<MapItem> into)
    {
        var planned = new List<(int Rank, MapItem Item)>();
        foreach (var plot in _plots)
            if (!IsAsBuilt(plot.ReplacingEntryId) && IsOn(plot, x, z, reach)) planned.Add((Layers.Rank(null, plot), new(plot, 0)));
        foreach (var chain in _chains)
            if (!IsAsBuilt(chain.ReplacingEntryId) && Layers.IsOn(chain, x, z, reach)) planned.Add((Layers.Rank(chain, null), new(chain, 0)));
        planned.Reverse();
        into.AddRange(planned.OrderByDescending(p => p.Rank).Select(p => p.Item));

        if (!config.Value.ShowNetwork) return;
        var built = _networkItems;
        for (var i = built.Count - 1; i >= 0; i--)
        {
            var item = built[i];
            if (IsEntryBeingEdited(item.EntryId) && !IsAsBuilt(item.EntryId)) continue;
            if (item.Plot is { } plot ? IsOn(plot, x, z, reach) : item.Chain is { } chain && Layers.IsOn(chain, x, z, reach)) into.Add(new(null, item.EntryId));
        }
    }

    /// <summary>What a click selects: what is on top, or below what is selected.</summary>
    private MapItem? NextUnder()
    {
        var open = OpenUnder();
        if (open.Count == 0) return null;
        var at = open.FindIndex(IsSelected);
        // Something else lies over it here than where it was clicked.
        if (at < 0 || (at > 0 && !open.SequenceEqual(_clicked))) return open[0];
        return open.Count > 1 ? open[(at + 1) % open.Count] : null;
    }

    private List<MapItem> OpenUnder() => _under.FindAll(l => !IsLocked(l));

    private void LookUnder(Vector2 pointer, DecodedMap map, float drawX, float drawY, float drawW, float drawH, float u0, float v0, float u1, float v1)
    {
        float x, z, pixels; // of a cell
        if (_active3DView is { } view)
        {
            if (_cam3D.PickGroundCell(view, pointer, _viewOrigin3D, _viewSize3D, map) is not var (cellX, cellZ)) return;
            (x, z) = (cellX, cellZ);
            Vector2 At(int dx, int dz) => WorldCellToUnclampedScreen(map, cellX + dx, cellZ + dz, drawX, drawY, drawW, drawH, u0, v0, u1, v1);
            Vector2 here = At(0, 0), east = At(4, 0), north = At(0, 4);
            pixels = here.X < -9e4f || east.X < -9e4f || north.X < -9e4f ? 8f : Math.Max(Vector2.Distance(here, east), Vector2.Distance(here, north)) / 4;
        }
        else
        {
            x = map.Snapshot.OriginCellX + (u0 + (pointer.X - drawX) / drawW * (u1 - u0)) * map.Width - 0.5f;
            z = map.Snapshot.OriginCellZ + (1f - v0 - (pointer.Y - drawY) / drawH * (v1 - v0)) * map.Depth - 0.5f;
            pixels = drawW / ((u1 - u0) * map.Width);
        }
        // The controller's cursor stops on the grid only, so it reaches half a step further.
        var reach = Math.Max(8f, PadOnMap ? _padReach * 1.1f : 0) / Math.Max(pixels, 0.2f);
        FindLayers(x, z, reach, _under);
        _next = NextUnder();
        if (_next is { } next) Highlight(next);
        if (_hoverKind != DragKind.None || _selPlanKind != SelectedPlanKind.Plot || !_under.Exists(IsSelected)) return;
        _hoverKind = DragKind.PlotMove;
        _hoverChainIdx = _selPlanIdx;
        _hoverIndex = 0;
    }

    private void Highlight(MapItem layer)
    {
        switch (layer.Planned)
        {
            case PlannedChain chain:
                (_hoverPlanEdgeKind, _hoverPlanEdgeIdx) = (SelectedPlanKind.Chain, _chains.IndexOf(chain));
                break;
            case PlannedPlot plot:
                (_hoverPlanEdgeKind, _hoverPlanEdgeIdx) = (SelectedPlanKind.Plot, _plots.IndexOf(plot));
                break;
            default:
                _hoverNetworkEntryId = layer.Entry;
                break;
        }
    }

    // ---- selecting ----

    private void Select(MapItem layer)
    {
        if (IsSelected(layer)) return;
        switch (layer.Planned)
        {
            case PlannedChain chain when _chains.IndexOf(chain) is var at and >= 0:
                SelectAndSyncPlanItem(SelectedPlanKind.Chain, at);
                break;
            case PlannedPlot plot when _plots.IndexOf(plot) is var at and >= 0:
                SelectAndSyncPlanItem(SelectedPlanKind.Plot, at);
                break;
            case null:
                SelectBuiltNetworkItem(layer.Entry);
                break;
        }
    }

    /// <summary>The button went down on the map: what is there is selected. A plot can also be dragged, so when the selected one is
    /// pressed, the next is only selected if it wasn't.</summary>
    private MapClickAction PressToSelect(Vector2 pointer)
    {
        var next = _next;
        if (next is not null) _clicked = OpenUnder();
        if (_hoverKind == DragKind.PlotMove)
        {
            TakePlot(_hoverChainIdx, pointer);
            _releaseSelects = next;
            return MapClickAction.None;
        }
        if (next is not { } layer) return _under.Exists(IsSelected) ? MapClickAction.None : MapClickAction.LetGo;
        Select(layer);
        if (_selPlanKind == SelectedPlanKind.Plot && IsSelected(layer)) TakePlot(_selPlanIdx, pointer);
        return MapClickAction.None;
    }

    /// <summary>What a click does here, when what is selected is under the pointer.</summary>
    private void DrawNextTag(Vector2 at, float x, float y, float w, float h)
    {
        var moves = _hoverKind == DragKind.PlotMove && _selPlanIdx < _plots.Count ? $"Drag to move {ItemName(_plots[_selPlanIdx])}" : "";
        var click = "";
        if (_next is { } next && ItemOf(next) is { } item)
        {
            var open = OpenUnder();
            click = open.FindIndex(l => l == next) > open.FindIndex(IsSelected) ? $"Click again for {ItemName(item)}" : $"Click to select {ItemName(item)}";
        }
        DrawTag(at, moves.Length > 0 && click.Length > 0 ? $"{Tell(click)}. {Tell(moves)}." : Tell(click + moves), x, y, w, h);
    }

    /// <summary>A line of text beside the pointer.</summary>
    private void DrawTag(Vector2 at, string text, float x, float y, float w, float h)
    {
        if (text.Length == 0) return;
        var g = _g;
        const float size = 18, high = 32;
        var wide = g.Measure(text, size) + 22;
        var bx = Math.Clamp(at.X / g.K + 14, x + 6, Math.Max(x + 6, x + w - wide - 6));
        var by = Math.Clamp(at.Y / g.K - high - 12, y + 6, y + h - high - 6);
        g.Box(bx, by, wide, high, GameLook.Tip.WithAlpha(240), GameLook.TipEdge);
        g.Text(text, bx + 11, by + high / 2, size, GameLook.Ink);
    }

    // ---- locks ----

    /// <summary>One that was changed and not built yet can't be locked.</summary>
    private bool CanLock(long entry) => IsAsBuilt(entry) || !IsEntryBeingEdited(entry);

    private void SetLocked(long entry, bool locked)
    {
        if (_building || (locked && !CanLock(entry))) return;
        if (locked && IsAsBuilt(entry)) EndEditing(config.Value);
        _networkItems = [.. _networkItems.Select(i => i.EntryId == entry ? i with { Locked = locked } : i)];
        var request = new NetworkLockRequest(entry, locked);
        Client.Post(() => requestLock(request));
    }

    /// <summary>A padlock at the top right of what is selected, and of all that is locked.</summary>
    private void DrawPadlocks(DecodedMap map, in MapFrame f)
    {
        if (_building || IsDraggingHandle || !config.Value.ShowNetwork) return;
        var g = _g;
        const float size = 30;
        foreach (var item in _networkItems)
        {
            var selected = IsSelected(new MapItem(null, item.EntryId));
            if (!selected && !(item.Locked && IsChoosing)) continue;
            if (TopRightOf(map, item, f) is not { } corner) continue;
            // Not under the buttons at the right.
            var x = Math.Clamp(corner.X / g.K + 11, f.X / g.K + 4, (f.X + f.W) / g.K - 96 - size);
            var y = Math.Clamp(corner.Y / g.K - 11 - size, f.Y / g.K + 4, (f.Y + f.H) / g.K - 4 - size);
            // With a controller there is the list.
            var hit = g.Pad || _layerMenu is not null ? default : g.Hit($"M.lock.{item.EntryId}", x, y, size, size);
            g.Box(x, y, size, size, hit.Hovered ? GameLook.Hover : GameLook.Tip.WithAlpha(236), item.Locked ? GameLook.Gold : GameLook.Edge);
            g.Icon(item.Locked ? Icon.Lock : Icon.Unlock, x + size / 2, y + size / 2, 20, item.Locked ? GameLook.Gold : hit.Hovered ? GameLook.Ink : GameLook.Caption);
            if (g.Pad || _layerMenu is not null) continue;
            CoverMap(x, y, size, size);
            var name = ItemName((object?)item.Chain ?? item.Plot!);
            g.Tooltip(item.Locked ? $"Unlock {name}" : $"Lock {name}");
            if (!hit.Clicked) continue;
            SetLocked(item.EntryId, !item.Locked);
            if (item.Locked && !IsEntryBeingEdited(item.EntryId)) SelectBuiltNetworkItem(item.EntryId);
            return;
        }
    }

    /// <summary>Of what shows of it, in pixels.</summary>
    private Vector2? TopRightOf(DecodedMap map, BuiltNetworkItem item, in MapFrame f)
    {
        Vector2? best = null;
        var at = f;
        void Along(float x0, float z0, float x1, float z1)
        {
            var steps = Math.Clamp((int)(float.Hypot(x1 - x0, z1 - z0) / 6), 1, 60);
            for (var i = 0; i <= steps; i++)
            {
                var t = i / (float)steps;
                if (!WorldCellToScreen(map, (int)MathF.Round(x0 + (x1 - x0) * t), (int)MathF.Round(z0 + (z1 - z0) * t), at.X, at.Y, at.W, at.H, at.U0, at.V0, at.U1, at.V1, out var x, out var y)) continue;
                if (best is not { } had || x - y > had.X - had.Y) best = new(x, y);
            }
        }
        if (item.Plot is { } plot)
        {
            var points = plot.Shape.Points;
            for (var i = 0; i < points.Count; i++) Along(points[i].CellX, points[i].CellZ, points[(i + 1) % points.Count].CellX, points[(i + 1) % points.Count].CellZ);
        }
        else if (item.Chain is { } chain)
        {
            foreach (var p in RoadGeometry.PiecesOf(chain.Chain)) Along(p.X0, p.Z0, p.X1, p.Z1);
        }
        return best;
    }

    // ---- the list of all that is there ----

    private void OpenLayerMenu(Vector2 at, int x, int z)
    {
        TakePieceName();
        _clicked = OpenUnder();
        var height = LevelAt(_under, x, z);
        if (_under.Count == 0 && height is null) return;
        _layerMenu = new LayerMenu([.. _under], at / _g.K + new Vector2(6, 6), height);
        _layerMenuBox = default;
        _layerInMenu = null;
        _g.WantFocus(_under.Count > 0 ? "A.row.0" : "A.do.0");
    }

    private void CloseLayerMenu()
    {
        _layerMenu = null;
        _layerInMenu = null;
        _pieceNaming = null;
    }

    private const float LayerMenuW = 392;

    private void DrawLayerMenu(PlannerClientConfig s)
    {
        if (_layerMenu is not { } menu) return;
        var gone = menu.Layers.RemoveAll(l => ItemOf(l) is null);
        if (menu.Layers.Count == 0 && (gone > 0 || menu.At is null))
        {
            CloseLayerMenu();
            return;
        }
        var g = _g;
        var ui = g.Ui;
        const float w = LayerMenuW, rowH = 46;
        const float doH = 38;
        var things = LevelThings(menu);
        var top = menu.Layers.Count > 0 ? 46 + menu.Layers.Count * rowH : 0;
        var h = top + (things.Count > 0 ? 34 + things.Count * doH : 0) + 6;
        var x = Math.Clamp(menu.Spot.X, 12, _w - w - 12);
        var y = Math.Clamp(menu.Spot.Y, 70, Math.Max(70, _bottom - h));
        _layerMenuBox = new(x, y, x + w, y + h);
        CoverMap(0, 0, _w, _h);

        g.Group = (int)PadPanel.PartMenu;
        g.Place(0, 0);
        ui.BeginChild("A", ui.Width, ui.Height, UiChildFlags.None, UiWindowFlags.NoScrollbar | UiWindowFlags.NoScrollWithMouse);
        g.Rect(x + 5, y + 6, w, h, new Color(0, 0, 0, 90));
        g.Box(x, y, w, h, GameLook.Tip, GameLook.TipEdge);
        if (menu.Layers.Count > 0)
        {
            g.Rect(x + 1, y + 1, w - 2, 38, GameLook.Bar);
            g.Icon(Icon.Layers, x + 25, y + 20, 21, GameLook.Caption);
            g.Text("From the top down", x + 46, y + 20, 18, GameLook.Ink, bold: true);
        }

        MapItem? inMenu = null, chosen = null;
        (long Entry, bool Locked)? turned = null;
        var named = false;
        var at = y + 43;
        for (var i = 0; i < menu.Layers.Count; i++, at += rowH)
        {
            var layer = menu.Layers[i];
            var item = ItemOf(layer)!;
            var tool = ToolOf(item);
            var locked = IsLocked(layer);
            const float side = 40, pen = 32;
            var state = layer.Planned is null ? "" : ReplacingId(item) != 0 ? "Changed" : "Planned";
            // What is planned has no padlock, unless the built one that it changes was locked in the meantime.
            var entry = layer.Planned is null ? layer.Entry : FindNetworkItem(ReplacingId(item)) is { Locked: true } shut ? shut.EntryId : 0;
            var lockW = entry != 0 ? side : 0;
            if (_pieceNaming is { } naming && naming.Of == layer)
            {
                g.Icon(ToolIcons[(int)tool], x + 28, at + rowH / 2 - 1, 23, ToolColors[(int)tool]);
                named = DrawPieceNaming(naming, x + 46, at + 5, w - 46 - 10);
                if (named && g.ShowFocus) g.WantFocus($"A.name.{i}");
                continue;
            }
            // The pencil first: it lies in the row.
            var stateW = state.Length > 0 ? g.Measure(state, 15.5f) + 24 + lockW : side + 4;
            var nameW = MathF.Min(g.Measure(ItemName(item), 18, bold: true), w - 48 - stateW - pen - 8);
            var pencil = _building ? default : g.Hit($"A.name.{i}", x + 50 + nameW, at + 3, pen, rowH - 8);
            if (!_building) g.Tooltip("Rename");
            // With a controller there are no two buttons in one place.
            var hit = g.Hit($"A.row.{i}", x + 6, at, g.Pad || g.ShowFocus ? 42 + nameW : w - 12 - side, rowH - 2);
            if (locked) g.Tooltip("Unlock it to select it");
            if (hit.Hovered || hit.Focused || pencil.Hovered || pencil.Focused)
            {
                inMenu = layer;
                g.Rect(x + 6, at, w - 12 - side, rowH - 2, GameLook.Hover);
            }
            if (hit.Focused) g.Outline(x + 6, at, w - 12 - side, rowH - 2, GameLook.Gold, 2);
            if (IsSelected(layer)) g.Rect(x + 6, at, 4, rowH - 2, GameLook.Gold);
            g.Icon(ToolIcons[(int)tool], x + 28, at + rowH / 2 - 1, 23, locked ? ToolColors[(int)tool].WithAlpha(110) : ToolColors[(int)tool]);
            g.Text(ItemName(item), x + 48, at + rowH / 2 - 1, 18, locked ? GameLook.Muted : GameLook.Ink, bold: true, maxW: nameW + 1);
            if (!_building) g.Icon(Icon.Edit, x + 50 + nameW + pen / 2, at + rowH / 2 - 1, 17, pencil.Hovered || pencil.Focused ? GameLook.Ink : GameLook.Caption);
            if (pencil.Focused) g.Outline(x + 50 + nameW, at + 3, pen, rowH - 8, GameLook.Gold, 2);
            if (pencil.Clicked) StartNaming(layer);
            g.Text(state, x + w - 14 - lockW, at + rowH / 2 - 1, 15.5f, GameLook.Gold, align: 1);
            var style = (item as PlannedChain)?.StyleName ?? ((PlannedPlot)item).Label;
            if (LevelOf(item) is { } own) style = $"{LevelText(own)}, {style}";
            var room = w - 50 - nameW - pen - 4 - stateW;
            if (room > 40) g.Text(style, x + 54 + nameW + pen, at + rowH / 2 - 1, 16, GameLook.Muted, maxW: room);
            if (hit.Clicked && !locked) chosen = layer;
            if (entry == 0) continue;

            var isShut = locked || layer.Planned is not null;
            float bx = x + w - side - 2, by = at + 3;
            var press = g.Hit($"A.lock.{i}", bx, by, side - 4, rowH - 8);
            g.Tooltip(isShut ? "Unlock" : "Lock: it can't be selected, changed or undone");
            if (press.Hovered || press.Focused)
            {
                inMenu = layer;
                g.Rect(bx, by, side - 4, rowH - 8, GameLook.Hover);
            }
            if (press.Focused) g.Outline(bx, by, side - 4, rowH - 8, GameLook.Gold, 2);
            g.Icon(isShut ? Icon.Lock : Icon.Unlock, bx + side / 2 - 2, by + rowH / 2 - 4, 21, isShut ? GameLook.Gold : press.Hovered ? GameLook.Ink : GameLook.Caption);
            if (press.Clicked) turned = (entry, !isShut);
        }

        Action? wanted = null;
        if (things.Count > 0)
        {
            at = y + top + 1;
            g.Rect(x + 1, at, w - 2, 30, GameLook.Bar);
            g.Icon(Icon.Elevation, x + 25, at + 15, 19, GameLook.Caption);
            var used = g.Text("Elevation", x + 46, at + 15, 17, GameLook.Ink, bold: true);
            if (menu.At is { } here) g.Text($"{LevelText(here.Level)}, {here.Of}", x + 46 + used + 10, at + 15, 16, GameLook.Muted, maxW: w - 46 - used - 24);
            at += 33;
            for (var i = 0; i < things.Count; i++, at += doH)
            {
                var hit = g.Hit($"A.do.{i}", x + 6, at, w - 12, doH - 2);
                if (hit.Hovered || hit.Focused) g.Rect(x + 6, at, w - 12, doH - 2, GameLook.Hover);
                if (hit.Focused) g.Outline(x + 6, at, w - 12, doH - 2, GameLook.Gold, 2);
                g.Text(things[i].Label, x + 18, at + doH / 2 - 1, 17.5f, GameLook.Ink, maxW: w - 36);
                if (hit.Clicked) wanted = things[i].Do;
            }
        }
        ui.EndChild();
        _layerInMenu = inMenu;

        if (_typing is not null) return; // the letters lie over it
        var outside = _pressed && !PointerIn(x, y, w, h);
        if (named || outside || chosen is not null || wanted is not null || turned is not null) TakePieceName();
        if (turned is var (turnedEntry, on)) SetLocked(turnedEntry, on);
        else if (chosen is not null || wanted is not null || outside) CloseLayerMenu();
        if (chosen is { } select) Select(select);
        else wanted?.Invoke();
    }

    /// <summary>A line of the menu. A long name is cut, not what comes after it.</summary>
    private string LineWith(string before, string name, string after)
    {
        var shown = name;
        for (var most = name.Length - 1; most > 4 && _g.Measure(before + shown + after, 17.5f) > LayerMenuW - 38; most--) shown = Names.Cut(name, most) + "\u2026";
        return before + shown + after;
    }

    /// <summary>What the menu can do with elevations.</summary>
    private List<(string Label, Action Do)> LevelThings(LayerMenu menu)
    {
        var things = new List<(string Label, Action Do)>();
        if (_building) return things;
        if (menu.At is { } at && at.Level != _buildLevel) things.Add(("Set build level here", () => SetBuildLevel(at.Level)));
        // Of what is selected, else of what is on top.
        var open = menu.Layers.FindAll(l => !IsLocked(l) && ItemOf(l) is not null);
        if (open.Count > 0)
        {
            var layer = open.Exists(IsSelected) ? open.Find(IsSelected) : open[0];
            var item = ItemOf(layer)!;
            if (_buildLevel is { } level && LevelOf(item) != level) things.Add((LineWith("Set ", ItemName(item), " to build level"), () => MoveToLevel(layer, level)));
            if (LevelOf(item) is not null) things.Add((LineWith("Set ", ItemName(item), " back to the ground"), () => MoveToLevel(layer, null)));
        }
        if (menu.At is { } here && UnbuiltPlans() is { Count: > 0 } plans && plans.Exists(p => LevelOf(p) != here.Level)) things.Add(("Set all plans to this elevation", () => MovePlansTo(here.Level)));
        return things;
    }

    // ---- the Select tool's side ----

    /// <summary>In place of the style and the options, while nothing is selected.</summary>
    private void DrawSelectSide(PlannerClientConfig s, float last)
    {
        var g = _g;
        var y = 204f;
        g.Heading("Select", LeftX, y, LeftW);
        y += 26;

        void Line(UiImage? mouse, string key, UiPadButton pad, string text)
        {
            const float side = 56;
            var high = g.WrappedHeight(text, LeftW - side, 18);
            if (g.Pad) g.KeyCap("", pad, LeftX + 8, y + 15, 27);
            else if (mouse is not null) PlannerIcons.Draw(g.Ui, mouse, (LeftX + 10) * g.K, y * g.K, 24 * g.K, 30 * g.K, GameLook.Key);
            else g.KeyCap(key, null, LeftX + 2, y + 15, 27);
            g.Wrapped(text, LeftX + side, y + 3, LeftW - side, 18, GameLook.Ink);
            y += Math.Max(34, high) + 16;
        }
        Line(_icons.MouseLeft, "Click", UiPadButton.FaceBottom, g.Pad ? "Select what is on top. Press again for what is below it." : "Select what is on top. Click again for what is below it.");
        Line(_icons.MouseRight, "Right", UiPadButton.FaceTop, "List all that is there. You can name it, lock it and set its elevation there.");
        if (!g.Pad) Line(null, "Alt", UiPadButton.View, "Hold it to select while you draw.");

        if (g.Button("L.draw", LeftX, last, LeftW, 44, $"Draw {ToolNames[(int)_tool]}", icon: ToolIcons[(int)_tool], key: "T")) SetSelectMode(s, false);
    }
}
