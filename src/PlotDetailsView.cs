using System.Numerics;
using Kiln;

namespace CityPlanner;

internal sealed partial class PlannerMode
{
    // Selected layer in Plot Details: -2 = Interior Pad, -1 = Pad Foundation, 0..N-1 = Perimeter Box index.
    private const int PlotLayerPad = -2;
    private const int PlotLayerFoundation = -1;

    private int _plotSelLayer = PlotLayerPad;
    private string _plotPresetName = "";

    private static readonly Color ZonePlotPadFill = new(96, 152, 96, 230);
    private static readonly Color ZonePlotFoundFill = new(80, 88, 104, 224);

    private void DrawPlotDetailsTab(UiDraw ui, PlannerClientConfig s, float sideX, float sideW, float rightX, float rightW, float bodyTop, float bodyH, float u, bool creative)
    {
        var profile = PlotProfile.FromConfig(s);
        if (_plotSelLayer >= profile.PerimeterBoxes.Count)
            _plotSelLayer = profile.PerimeterBoxes.Count > 0 ? profile.PerimeterBoxes.Count - 1 : PlotLayerPad;

        // Left column: Material picker wired to Interior Pad, Pad Foundation, or the selected Perimeter Box.
        DrawPlotMaterialPicker(ui, s, profile, sideX, bodyTop, sideW, bodyH, u, creative);

        // Right column: Top = Interactive Plot & Perimeter Cutaway, Bottom = Plot Controls & Presets.
        var cutawayH = Math.Clamp(bodyH * 0.50f, 0.30f * u, 0.48f * u);
        var gap = 0.012f * u;
        DrawPlotCutawayCard(ui, s, profile, rightX, bodyTop, rightW, cutawayH, u);

        var bottomY = bodyTop + cutawayH + gap;
        var bottomH = bodyH - cutawayH - gap;
        var ctrlW = (rightW - gap) * 0.57f;
        var presetW = rightW - gap - ctrlW;

        DrawPlotControlsCard(ui, s, profile, rightX, bottomY, ctrlW, bottomH, u);
        DrawPlotPresetsCard(ui, s, profile, rightX + ctrlW + gap, bottomY, presetW, bottomH, u, creative);

        _leftButtonWasDown = ui.ButtonHeld(UiMouseButton.Left);
        _rightButtonWasDown = ui.ButtonHeld(UiMouseButton.Right);
        _middleButtonWasDown = ui.ButtonHeld(UiMouseButton.Middle);
    }

    private void DrawPlotMaterialPicker(UiDraw ui, PlannerClientConfig s, PlotProfile profile, float x, float y, float w, float h, float u, bool creative)
    {
        var right = x + w;
        var curY = y;
        var gap = 0.006f * u;
        var btnH = 0.028f * u;

        var isPad = _plotSelLayer == PlotLayerPad;
        var isFound = _plotSelLayer == PlotLayerFoundation;
        var selBox = !isPad && !isFound && _plotSelLayer >= 0 && _plotSelLayer < profile.PerimeterBoxes.Count
            ? profile.PerimeterBoxes[_plotSelLayer]
            : null;

        var layerTitle = isPad ? "INTERIOR PAD" : isFound ? "PAD FOUNDATION" : selBox!.Name.ToUpperInvariant();
        ui.DrawText(UiLayer.Window, x, curY, $"MATERIAL: {layerTitle}", Gold, 0.015f * u, w - 0.10f * u);

        if ((isFound && profile.PadFoundationMaterial != 0) || (selBox is { IsFluidOrAir: false, MaterialId: not 0 }))
        {
            var resetW = 0.095f * u;
            var resetLabel = isFound ? "Match Pad" : "Match Found.";
            if (DrawButton(ui, "plot_match_mat", resetLabel, right - resetW, curY - 0.003f * u, resetW, 0.023f * u, u, false))
            {
                if (isFound) profile.PadFoundationMaterial = 0;
                else if (selBox is not null) profile.PerimeterBoxes[_plotSelLayer] = selBox with { MaterialId = 0 };
                ApplyPlotProfileChange(s, profile, immediatePreview: true);
            }
        }
        curY += 0.024f * u;

        var cardH = 0.044f * u;
        ui.DrawRect(UiLayer.Window, x, curY, right, curY + cardH, CardBg, 0.005f * u, 0);
        ui.DrawRect(UiLayer.Window, x, curY, right, curY + cardH, GoldSoft, 0.005f * u, 1f);
        var iconSz = 0.030f * u;

        if (selBox is { IsFluidOrAir: true })
        {
            var swX0 = x + 8;
            var swY0 = curY + (cardH - iconSz) / 2f;
            ui.DrawRect(UiLayer.Window, swX0, swY0, swX0 + iconSz, swY0 + iconSz, BoxKindColor(selBox.Kind), 3f, 0);
            if (selBox.Kind == RoadBoxKind.Water)
                ui.DrawRect(UiLayer.Window, swX0, swY0, swX0 + iconSz, swY0 + 3f, ZoneWaterTop, 1f, 0);
            ui.DrawRect(UiLayer.Window, swX0, swY0, swX0 + iconSz, swY0 + iconSz, GoldSoft, 3f, 1f);

            var dimsFluid = $"{selBox.WidthMetres:0.#}m × {selBox.HeightMetres:0.#}m · Y {selBox.MinY * 0.5f:+0.#;-0.#;0}..{selBox.MaxY * 0.5f:+0.#;-0.#;0}m";
            var fluidLabel = selBox.Kind == RoadBoxKind.Water ? "Simulated Moat Water (Free)" : "Excavated Air Void (Free)";
            ui.DrawText(UiLayer.Window, x + iconSz + 16, curY + 0.005f * u, dimsFluid, Gold, 0.0132f * u, w - iconSz - 24);
            ui.DrawText(UiLayer.Window, x + iconSz + 16, curY + 0.022f * u, fluidLabel, selBox.Kind == RoadBoxKind.Water ? AccentBlue : Soft, 0.0155f * u, w - iconSz - 24);
            curY += cardH + 0.012f * u;

            var noteH = 0.125f * u;
            ui.DrawRect(UiLayer.Window, x, curY, right, curY + noteH, CardBg, 0.005f * u, 0);
            ui.DrawRect(UiLayer.Window, x, curY, right, curY + noteH, GoldSoft, 0.005f * u, 1f);
            var note = selBox.Kind == RoadBoxKind.Water
                ? "Moat water boxes excavate a perimeter trench and fill it with real simulated water at no block cost.\n\nSelect Interior Pad, Pad Foundation, or a solid perimeter wall box to choose its material."
                : "Carve boxes clear terrain to air at no block cost.\n\nSelect Interior Pad or any solid perimeter wall box to choose its building material.";
            ui.DrawText(UiLayer.Window, x + 12, curY + 12, note, Soft, 0.0155f * u, w - 24);
            return;
        }

        var effMat = isPad
            ? profile.EffectivePadMaterial
            : isFound
                ? profile.EffectiveFoundationMaterial
                : profile.EffectivePerimeterMaterial(selBox!);
        var effItem = FindMaterialItemId(effMat);
        var effName = effItem != 0 ? Items.DisplayName(new ItemId(effItem)) ?? $"Material {effMat}" : "None selected";
        var subLabel = (isFound && profile.PadFoundationMaterial == 0) || (selBox is { MaterialId: 0 })
            ? $"Matching: {effName}"
            : effName;

        if (effItem != 0 && Ui.ItemImage(new ItemId(effItem)) is { } curIcon)
        {
            Place(ui, x + 8, curY + (cardH - iconSz) / 2f);
            ui.ImageTrimmed(curIcon, iconSz, iconSz);
        }
        var dims = isPad
            ? $"Pad surface · {profile.PadThicknessCells * 0.5f:0.#} m thick"
            : isFound
                ? (profile.FillPadToGround ? "Retaining fill under plot pad" : "Pad is floating (Fill Ground OFF)")
                : $"{selBox!.WidthMetres:0.#}m × {selBox.HeightMetres:0.#}m · Y {selBox.MinY * 0.5f:+0.#;-0.#;0}..{selBox.MaxY * 0.5f:+0.#;-0.#;0}m";
        ui.DrawText(UiLayer.Window, x + iconSz + 16, curY + 0.005f * u, dims, Gold, 0.0132f * u, w - iconSz - 24);
        ui.DrawText(UiLayer.Window, x + iconSz + 16, curY + 0.022f * u, subLabel, White, 0.0155f * u, w - iconSz - 24);
        curY += cardH + 0.008f * u;

        // 4 material filter tabs: Roads | Blocks | Terrain | All
        DrawMaterialFilterRow(ui, "plot_tab", x, curY, w, btnH * 0.88f, gap, u);
        curY += btnH * 0.88f + 0.007f * u;

        // Search box.
        var searchH = 0.028f * u;
        var hasSearch = _search.Length > 0;
        var clearBtnW = hasSearch ? 0.028f * u : 0f;
        var searchW = w - (hasSearch ? clearBtnW + gap : 0f);
        ui.DrawRect(UiLayer.Window, x, curY, x + searchW, curY + searchH, CardBg, 0.004f * u, 0);
        ui.DrawRect(UiLayer.Window, x, curY, x + searchW, curY + searchH, GoldSoft, 0.004f * u, 1f);
        using (ui.FontSize(0.0165f * u))
        using (ui.PushColor(UiColorSlot.FrameBg, Clear))
        using (ui.PushColor(UiColorSlot.Text, White))
        {
            Place(ui, x + 2, curY + 1);
            ui.NextItemWidth(searchW - 4);
            ui.InputText("##plot_mat_search", ref _search, 64);
        }
        var searchItem = ui.LastItem;
        if (!hasSearch && !searchItem.Active)
            ui.DrawText(UiLayer.Window, x + 10, curY + (searchH - 0.0165f * u) / 2f, "Search materials...", Soft, 0.0165f * u);
        if (hasSearch && DrawButton(ui, "plot_search_clear", "x", x + searchW + gap, curY, clearBtnW, searchH, u, false))
            _search = "";
        curY += searchH + 0.007f * u;

        var listH = Math.Max(0.12f * u, y + h - curY);
        DrawMaterialListBox(ui, "plot_mat_list", x, curY, w, listH, u, creative, effMat, picked =>
        {
            if (isPad) profile.PadMaterial = picked.MaterialId;
            else if (isFound) profile.PadFoundationMaterial = picked.MaterialId;
            else if (selBox is not null) profile.PerimeterBoxes[_plotSelLayer] = selBox with { MaterialId = picked.MaterialId };
            ApplyPlotProfileChange(s, profile, immediatePreview: true);
        });
    }

    private void DrawPlotCutawayCard(UiDraw ui, PlannerClientConfig s, PlotProfile p, float x, float y, float w, float h, float u)
    {
        var right = x + w;
        var bottom = y + h;
        ui.DrawRect(UiLayer.Window, x, y, right, bottom, CutawayBg, 0.006f * u, 0);
        ui.DrawRect(UiLayer.Window, x, y, right, bottom, GoldSoft, 0.006f * u, 1.2f);

        var pad = 0.012f * u;
        var headerY = y + pad;
        const string cutTitle = "PLOT & PERIMETER CUTAWAY";
        ui.DrawText(UiLayer.Window, x + pad, headerY + 0.002f * u, cutTitle, Gold, 0.015f * u);
        var hdrW = ui.MeasureText(cutTitle, 0.015f * u).Width;
        ui.DrawText(UiLayer.Window, x + pad + hdrW + 0.012f * u, headerY + 0.003f * u,
            "Drag the pad up or down. Drag a part to move it, its edge to resize it.", Soft, 0.0138f * u);

        var zBtnH = 0.023f * u;
        var zBtnW = 0.026f * u;
        var zGap = 0.004f * u;
        var fitW = 0.038f * u;
        var zRight = right - pad;
        if (DrawButton(ui, "plot_cut_fit", "Fit", zRight - fitW, headerY - 1f, fitW, zBtnH, u, false))
        {
            _cutZoom = 1f;
            _cutPanX = 0f;
            _cutPanY = 0f;
        }
        if (DrawButton(ui, "plot_cut_zin", "+", zRight - fitW - zGap - zBtnW, headerY - 1f, zBtnW, zBtnH, u, false))
            _cutZoom = Math.Clamp(_cutZoom * 1.25f, 0.55f, 2.4f);
        if (DrawButton(ui, "plot_cut_zout", "-", zRight - fitW - 2 * (zGap + zBtnW), headerY - 1f, zBtnW, zBtnH, u, false))
            _cutZoom = Math.Clamp(_cutZoom / 1.25f, 0.55f, 2.4f);

        var gateInfo = p.GateWidthCells > 0 ? $"Gate {p.GateWidthMetres:0.#} m" : "No gate";
        var summaryText = $"{PadHeightText(p)} · {gateInfo}";
        var stw = ui.MeasureText(summaryText, 0.014f * u).Width;
        ui.DrawText(UiLayer.Window, zRight - fitW - 2 * (zGap + zBtnW) - stw - 0.014f * u, headerY + 0.002f * u, summaryText, White, 0.014f * u);

        var canvasX0 = x + pad + 0.044f * u;
        var canvasX1 = right - pad;
        var canvasY0 = headerY + zBtnH + 0.008f * u;
        var canvasY1 = bottom - pad - 0.022f * u;
        var canvasW = Math.Max(80f, canvasX1 - canvasX0);
        var canvasH = Math.Max(60f, canvasY1 - canvasY0);

        var maxHalfX = MathF.Max(10f, p.MaxOuterCells + 5f);
        // The ground stays where it is and the plot moves. A pad that isn't raised takes the place of the top layer of ground.
        const int naturalGroundYCell = 1;
        var lift = p.ElevationOffsetCells;
        if (_padDrag) lift = _cutDragMode == CutDragMode.Move ? _padDragFrom : lift; // the view keeps still during a drag
        var maxYCell = Math.Max(naturalGroundYCell + 3, 7 + lift);
        var minYCell = Math.Min(naturalGroundYCell - 3, lift - 4);
        foreach (var b in p.PerimeterBoxes)
        {
            if (b.MaxY + lift + 2 > maxYCell) maxYCell = b.MaxY + lift + 2;
            if (b.MinY + lift - 2 < minYCell) minYCell = b.MinY + lift - 2;
        }
        lift = p.ElevationOffsetCells;
        var spanYCells = Math.Max(10, maxYCell - minYCell);
        var baseCellPx = MathF.Min(canvasW / (2f * maxHalfX), canvasH / spanYCells);
        var cellPx = Math.Clamp(baseCellPx * _cutZoom, 10f, 0.056f * u);

        var ptr = ui.Pointer;
        var overCanvas = ptr is { } cp && cp.X >= canvasX0 && cp.X <= canvasX1 && cp.Y >= canvasY0 && cp.Y <= canvasY1;
        var wheel = Interlocked.Exchange(ref _wheelNotches, 0);
        if (wheel != 0 && overCanvas)
            _cutZoom = Math.Clamp(_cutZoom * MathF.Pow(1.16f, wheel), 0.55f, 2.4f);

        var rightDown = ui.ButtonHeld(UiMouseButton.Right);
        var middleDown = ui.ButtonHeld(UiMouseButton.Middle);
        var panDown = rightDown || middleDown;
        var panJustPressed = (rightDown && !_rightButtonWasDown) || (middleDown && !_middleButtonWasDown);
        if (!_cutPanning && _cutDragMode == CutDragMode.None && panJustPressed && overCanvas && ptr is { } panStart)
        {
            _cutPanning = true;
            _cutPanLastPointer = panStart;
        }
        if (_cutPanning && panDown && ptr is { } panNow)
        {
            var pdx = panNow.X - _cutPanLastPointer.X;
            var pdy = panNow.Y - _cutPanLastPointer.Y;
            _cutPanLastPointer = panNow;
            _cutPanX = Math.Clamp(_cutPanX + pdx / cellPx, -30f, 30f);
            _cutPanY = Math.Clamp(_cutPanY - pdy / cellPx, -20f, 24f);
        }
        if (!panDown)
            _cutPanning = false;

        var centerX = canvasX0 + canvasW * 0.52f + _cutPanX * cellPx;
        var midCellY = (maxYCell + minYCell) * 0.5f;
        var baseOriginY = canvasY0 + canvasH * 0.5f + midCellY * cellPx;
        baseOriginY = Math.Clamp(baseOriginY, canvasY0 + 3f * cellPx, canvasY1 - 1.5f * cellPx);
        var originY = baseOriginY - _cutPanY * cellPx;

        float CellToX(float cx) => centerX + cx * cellPx;
        float CellToY(float cy) => originY - cy * cellPx;
        int ScreenToCellX(float sx) => (int)MathF.Round((sx - centerX) / cellPx);
        int ScreenToCellY(float sy) => (int)MathF.Round((originY - sy) / cellPx);

        // 1. The ground around the plot.
        var natGroundScreenY = CellToY(naturalGroundYCell);
        var clampedNatY = Math.Clamp(natGroundScreenY, canvasY0, canvasY1);
        if (clampedNatY < canvasY1)
            ui.DrawRect(UiLayer.Window, canvasX0, clampedNatY, canvasX1, canvasY1, GroundFill, 0, 0);
        if (natGroundScreenY >= canvasY0 && natGroundScreenY <= canvasY1)
            ui.DrawRect(UiLayer.Window, canvasX0, natGroundScreenY - 1f, canvasX1, natGroundScreenY + 1.5f, GroundGrass, 0, 0);

        // Horizontal grid lines, and metres above the ground.
        var firstGy = (int)MathF.Floor((originY - canvasY1) / cellPx);
        var lastGy = (int)MathF.Ceiling((originY - canvasY0) / cellPx);
        for (var cy = firstGy; cy <= lastGy; cy++)
        {
            var sy = CellToY(cy);
            if (sy < canvasY0 || sy > canvasY1) continue;
            var major = (cy & 1) == 0;
            ui.DrawRect(UiLayer.Window, canvasX0, sy, canvasX1, sy + 1f, major ? CutawayGridMajor : CutawayGrid, 0, 0);
            if (major && (cellPx >= 15f || cy % 2 == 0))
            {
                var elevM = (cy - 1) * 0.5f;
                var lbl = elevM > 0 ? $"+{elevM:0.#}m" : $"{elevM:0.#}m";
                var (lw, lh) = ui.MeasureText(lbl, 0.012f * u);
                ui.DrawText(UiLayer.Window, canvasX0 - lw - 6f, sy - lh / 2f, lbl, cy == naturalGroundYCell ? GroundGrass : Soft, 0.012f * u);
            }
        }

        // Vertical grid lines + plot-edge ruler.
        var firstGx = (int)MathF.Floor((canvasX0 - centerX) / cellPx);
        var lastGx = (int)MathF.Ceiling((canvasX1 - centerX) / cellPx);
        for (var cx = firstGx; cx <= lastGx; cx++)
        {
            var sx = CellToX(cx);
            if (sx < canvasX0 || sx > canvasX1) continue;
            var major = (cx & 1) == 0;
            ui.DrawRect(UiLayer.Window, sx, canvasY0, sx + 1f, canvasY1,
                cx == 0 ? Gold : major ? CutawayGridMajor : CutawayGrid, 0, 0);
            if (cx % 4 == 0)
            {
                var distM = cx * 0.5f;
                var lbl = cx == 0 ? "Edge" : $"{distM:+0;-0}m";
                var lw = ui.MeasureText(lbl, 0.0115f * u).Width;
                ui.DrawText(UiLayer.Window, sx - lw / 2f, canvasY1 + 3f, lbl, cx == 0 ? Gold : Soft, 0.0115f * u);
            }
        }

        // Inside / Outside banner labels at top of cutaway canvas.
        if (centerX - canvasX0 > 70f)
            ui.DrawText(UiLayer.Window, canvasX0 + 8f, canvasY0 + 5f, "← INSIDE PLOT", CreativeGreen, 0.0125f * u);
        if (canvasX1 - centerX > 70f)
        {
            var outLbl = "OUTSIDE →";
            var ow = ui.MeasureText(outLbl, 0.0125f * u).Width;
            ui.DrawText(UiLayer.Window, canvasX1 - ow - 8f, canvasY0 + 5f, outLbl, Soft, 0.0125f * u);
        }

        // 2. Active drag update for Perimeter Boxes.
        var leftDown = ui.ButtonHeld(UiMouseButton.Left);
        var leftJustPressed = leftDown && !_leftButtonWasDown;
        var leftJustReleased = !leftDown && _leftButtonWasDown;

        if (_cutDragMode != CutDragMode.None && _cutDragBoxIdx >= 0 && _cutDragBoxIdx < p.PerimeterBoxes.Count && _cutDragOriginBox is { } orig)
        {
            if (leftDown && ptr is { } mp)
            {
                var dx = ScreenToCellX(mp.X) - _cutDragStartCellX;
                var dy = ScreenToCellY(mp.Y) - _cutDragStartCellY;
                var updated = ApplyCutawayDrag(orig, _cutDragMode, mirroredSide: false, dx, dy) with { Mirror = false };
                if (updated != p.PerimeterBoxes[_cutDragBoxIdx])
                {
                    p.PerimeterBoxes[_cutDragBoxIdx] = updated;
                    ApplyPlotProfileChange(s, p, immediatePreview: false);
                }
            }
            if (leftJustReleased || !leftDown)
            {
                CancelCutawayDrag();
                OnPlanEdited(immediatePreview: true);
            }
        }
        else if (_padDrag)
        {
            if (leftDown && ptr is { } mp)
            {
                var dy = ScreenToCellY(mp.Y) - _cutDragStartCellY;
                int height = p.ElevationOffsetCells, thick = p.PadThicknessCells;
                if (_cutDragMode == CutDragMode.Move) height = Math.Clamp(_padDragFrom + dy, PlotProfile.MinOffsetCells, PlotProfile.MaxOffsetCells);
                else thick = Math.Clamp(_padDragFrom - dy, 1, 4);
                if (height != p.ElevationOffsetCells || thick != p.PadThicknessCells)
                {
                    p.ElevationOffsetCells = lift = height;
                    p.PadThicknessCells = thick;
                    ApplyPlotProfileChange(s, p, immediatePreview: false, presetName: null);
                }
            }
            if (!leftDown)
            {
                CancelCutawayDrag();
                OnPlanEdited(immediatePreview: true);
            }
        }

        // Compute screen rects for Interior Pad, Pad Foundation, and Perimeter Boxes.
        var padMinYCell = lift + 1 - p.PadThicknessCells;
        var padX0 = canvasX0; // the plot goes on past the picture
        var padX1 = Math.Clamp(CellToX(0f), canvasX0, canvasX1);
        var padY0 = Math.Clamp(CellToY(lift + 1f), canvasY0, canvasY1);
        var padY1 = Math.Clamp(CellToY(padMinYCell), canvasY0, canvasY1);

        var foundY0 = padY1;
        var foundY1 = Math.Min(canvasY1, Math.Max(clampedNatY, padY1 + cellPx * 2f));

        var perimRects = new List<(int BoxIdx, float X0, float Y0, float X1, float Y1)>(p.PerimeterBoxes.Count);
        for (var i = 0; i < p.PerimeterBoxes.Count; i++)
        {
            var b = p.PerimeterBoxes[i];
            perimRects.Add((i, CellToX(b.MinX), CellToY(b.MaxY + lift), CellToX(b.MaxX), CellToY(b.MinY + lift)));
        }

        // Hit-test Perimeter Boxes first (selected handles first), then Interior Pad, then Pad Foundation.
        var hoverLayer = int.MinValue;
        var hoverMode = CutDragMode.None;
        if (_cutDragMode == CutDragMode.None && !_cutPanning && ptr is { } hp && overCanvas)
        {
            for (var ri = perimRects.Count - 1; ri >= 0; ri--)
            {
                var rc = perimRects[ri];
                if (rc.BoxIdx != _plotSelLayer) continue;
                var mode = HitTestBox(hp, rc.X0, rc.Y0, rc.X1, rc.Y1, edgesAndCornersOnly: true);
                if (mode != CutDragMode.None)
                {
                    hoverLayer = rc.BoxIdx;
                    hoverMode = mode;
                    break;
                }
            }

            if (hoverLayer == int.MinValue)
            {
                for (var ri = perimRects.Count - 1; ri >= 0; ri--)
                {
                    var rc = perimRects[ri];
                    var mode = HitTestBox(hp, rc.X0, rc.Y0, rc.X1, rc.Y1, edgesAndCornersOnly: false);
                    if (mode != CutDragMode.None)
                    {
                        hoverLayer = rc.BoxIdx;
                        hoverMode = mode;
                        break;
                    }
                }
            }

            // The lower edge of the pad has room to grab below it too: a thin pad is only a few pixels high.
            var padEdge = Math.Min(6f, (padY1 - padY0) * 0.3f);
            if (hoverLayer == int.MinValue && hp.X >= padX0 && hp.X <= padX1 && hp.Y >= padY0 - 4f && hp.Y <= padY1 + 5f)
            {
                hoverLayer = PlotLayerPad;
                hoverMode = hp.Y >= padY1 - padEdge ? CutDragMode.ResizeBottom : CutDragMode.Move;
            }
            else if (hoverLayer == int.MinValue && p.FillPadToGround && hp.X >= padX0 && hp.X <= padX1 && hp.Y >= foundY0 && hp.Y <= foundY1)
            {
                hoverLayer = PlotLayerFoundation;
                hoverMode = CutDragMode.Move;
            }

            if (leftJustPressed && hoverLayer != int.MinValue)
            {
                _plotSelLayer = hoverLayer;
                if (hoverLayer >= 0)
                {
                    _cutDragBoxIdx = hoverLayer;
                    _cutDragMirroredSide = false;
                    _cutDragMode = hoverMode;
                    _cutDragStartCellX = ScreenToCellX(hp.X);
                    _cutDragStartCellY = ScreenToCellY(hp.Y);
                    _cutDragOriginBox = p.PerimeterBoxes[hoverLayer];
                }
                else
                {
                    _padDrag = true;
                    _cutDragMode = hoverMode;
                    _cutDragStartCellY = ScreenToCellY(hp.Y);
                    _padDragFrom = hoverMode == CutDragMode.Move ? p.ElevationOffsetCells : p.PadThicknessCells;
                }
            }
        }

        // A lowered pad lies in a hole.
        if (p.CarvePadAbove && padY0 > clampedNatY + 1f)
            ui.DrawRect(UiLayer.Window, padX0, clampedNatY - 1f, padX1, padY0, CutawayBg, 0, 0);

        // 3. Draw Interior Pad Foundation (when FillPadToGround is ON) and Interior Pad.
        if (p.FillPadToGround && padX1 - padX0 > 2f && foundY1 - foundY0 > 2f)
        {
            var fSel = _plotSelLayer == PlotLayerFoundation;
            var fHov = hoverLayer == PlotLayerFoundation;
            var fCol = fHov ? new Color(102, 112, 132, 232) : ZonePlotFoundFill;
            ui.DrawRect(UiLayer.Window, padX0, foundY0, padX1, foundY1, fCol, 2f, 0);
            for (var hx = padX0 + cellPx * 0.6f; hx < padX1 - 2f; hx += cellPx)
                ui.DrawRect(UiLayer.Window, hx, foundY0 + 2f, hx + 1.2f, foundY1 - 2f, new Color(180, 192, 210, 48), 0, 0);
            ui.DrawRect(UiLayer.Window, padX0, foundY0, padX1, foundY1, fSel ? Gold : fHov ? White : new Color(255, 255, 255, 90), 2f, fSel ? 2.2f : 1.1f);
            if (foundY1 - foundY0 >= 18f)
            {
                const string fLbl = "Pad Foundation";
                var (flw, flh) = ui.MeasureText(fLbl, 0.0125f * u);
                if (padX1 - padX0 >= flw + 10f)
                    ui.DrawText(UiLayer.Window, (padX0 + padX1 - flw) / 2f, (foundY0 + foundY1 - flh) / 2f, fLbl, White, 0.0125f * u);
            }
        }

        if (padX1 - padX0 > 2f && padY1 - padY0 > 2f)
        {
            var pSel = _plotSelLayer == PlotLayerPad;
            var pHov = hoverLayer == PlotLayerPad;
            var pCol = pHov ? new Color(118, 176, 118, 240) : ZonePlotPadFill;
            ui.DrawRect(UiLayer.Window, padX0, padY0, padX1, padY1, pCol, 2f, 0);
            ui.DrawRect(UiLayer.Window, padX0, padY0, padX1, padY1, pSel ? Gold : pHov ? White : new Color(255, 255, 255, 130), 2f, pSel ? 2.4f : 1.2f);
            const string padLbl = "Interior Pad";
            var (plw, plh) = ui.MeasureText(padLbl, 0.0125f * u);
            if (padX1 - padX0 >= plw + 10f && padY1 - padY0 >= plh + 2f)
                ui.DrawText(UiLayer.Window, (padX0 + padX1 - plw) / 2f, (padY0 + padY1 - plh) / 2f, padLbl, White, 0.0125f * u);
        }

        // 4. Draw fill-to-ground support shadows for Perimeter Boxes.
        foreach (var rc in perimRects)
        {
            var b = p.PerimeterBoxes[rc.BoxIdx];
            if (!b.FillToGround || b.IsFluidOrAir) continue;
            var fillTop = Math.Clamp(rc.Y1, canvasY0, canvasY1);
            var fillBot = Math.Min(canvasY1, Math.Max(clampedNatY, rc.Y1 + cellPx * 1.4f));
            var fx0 = Math.Clamp(rc.X0, canvasX0, canvasX1);
            var fx1 = Math.Clamp(rc.X1, canvasX0, canvasX1);
            if (fx1 - fx0 > 1f && fillBot - fillTop > 1f)
            {
                ui.DrawRect(UiLayer.Window, fx0, fillTop, fx1, fillBot, new Color(110, 120, 140, 58), 0, 0);
                for (var hx = fx0 + cellPx * 0.5f; hx < fx1 - 2f; hx += cellPx)
                    ui.DrawRect(UiLayer.Window, hx, fillTop + 2f, hx + 1.2f, fillBot - 2f, new Color(180, 192, 210, 52), 0, 0);
            }
        }

        // 5. Draw Perimeter Boxes.
        foreach (var rc in perimRects)
        {
            var b = p.PerimeterBoxes[rc.BoxIdx];
            var selected = rc.BoxIdx == _plotSelLayer;
            var hovered = rc.BoxIdx == hoverLayer && _cutDragMode == CutDragMode.None;
            var dragging = rc.BoxIdx == _cutDragBoxIdx && _cutDragMode != CutDragMode.None;

            var bx0 = Math.Clamp(rc.X0, canvasX0, canvasX1);
            var bx1 = Math.Clamp(rc.X1, canvasX0, canvasX1);
            var by0 = Math.Clamp(rc.Y0, canvasY0, canvasY1);
            var by1 = Math.Clamp(rc.Y1, canvasY0, canvasY1);
            if (bx1 - bx0 < 2f || by1 - by0 < 2f) continue;

            var fill = BoxKindColor(b.Kind);
            if (hovered || dragging)
                fill = new Color((byte)Math.Min(255, fill.R + 24), (byte)Math.Min(255, fill.G + 24), (byte)Math.Min(255, fill.B + 24), fill.A);
            ui.DrawRect(UiLayer.Window, bx0, by0, bx1, by1, fill, 2f, 0);

            if (b.Kind is RoadBoxKind.Foundation or RoadBoxKind.Wall)
            {
                var stripe = new Color(16, 20, 28, 95);
                for (var ly = by0 + cellPx * 0.5f; ly < by1 - 2f; ly += cellPx * 0.5f)
                    ui.DrawRect(UiLayer.Window, bx0 + 2f, ly, bx1 - 2f, ly + 1f, stripe, 0, 0);
            }
            else if (b.Kind == RoadBoxKind.Water)
            {
                ui.DrawRect(UiLayer.Window, bx0 + 1f, by0, bx1 - 1f, Math.Min(by1, by0 + 3f), ZoneWaterTop, 1f, 0);
            }

            var borderCol = selected || dragging ? Gold : hovered ? White : new Color(255, 255, 255, 115);
            ui.DrawRect(UiLayer.Window, bx0, by0, bx1, by1, borderCol, 2f, selected || dragging ? 2.4f : 1.2f);

            var bw = bx1 - bx0;
            var bh = by1 - by0;
            var lsz = 0.012f * u;
            var (lw, lh) = ui.MeasureText(b.Name, lsz);
            if (bw >= lw + 8f && bh >= lh + 4f)
                ui.DrawText(UiLayer.Window, (bx0 + bx1 - lw) / 2f, (by0 + by1 - lh) / 2f, b.Name, White, lsz);

            if (selected)
            {
                var activeEdge = dragging ? _cutDragMode : (hovered ? hoverMode : CutDragMode.None);
                DrawSelectionHandles(ui, bx0, by0, bx1, by1, activeEdge);
            }
        }

        // Floating tag when dragging/hovering a perimeter box.
        var activeMode = _cutDragMode != CutDragMode.None ? _cutDragMode : hoverMode;
        var activeIdx = _cutDragMode != CutDragMode.None ? _cutDragBoxIdx : (hoverLayer >= 0 ? hoverLayer : -1);
        if (activeMode != CutDragMode.None && activeIdx >= 0 && activeIdx < p.PerimeterBoxes.Count && ptr is { } tp)
        {
            var ab = p.PerimeterBoxes[activeIdx];
            var verb = activeMode == CutDragMode.Move ? "Move"
                : activeMode is CutDragMode.ResizeLeft or CutDragMode.ResizeRight or CutDragMode.ResizeTop or CutDragMode.ResizeBottom ? "Resize"
                : "Scale";
            var tag = $"{ab.Name} ({verb}) · {ab.WidthMetres:0.#}×{ab.HeightMetres:0.#}m · Y {ab.MinY * 0.5f:+0.#;-0.#;0}..{ab.MaxY * 0.5f:+0.#;-0.#;0}m";
            DrawFloatingTag(ui, tp.X, tp.Y, tag, _cutDragMode != CutDragMode.None ? Gold : AccentBlue, canvasX0, canvasY0, canvasX1, canvasY1, u);
        }
        else if (activeMode != CutDragMode.None && (_padDrag || hoverLayer is PlotLayerPad or PlotLayerFoundation) && ptr is { } pp)
        {
            var thickness = activeMode == CutDragMode.ResizeBottom;
            var now = thickness ? $"Pad {p.PadThicknessCells * 0.5f:0.#} m thick" : PadHeightText(p);
            var tag = _padDrag ? now : now + (thickness ? " · drag for a thicker pad" : " · drag up or down");
            DrawFloatingTag(ui, pp.X, pp.Y, tag, _padDrag ? Gold : AccentBlue, canvasX0, canvasY0, canvasX1, canvasY1, u);
        }
    }

    private static string PadHeightText(PlotProfile p) => p.ElevationOffsetCells switch
    {
        0 => "Level with the ground",
        > 0 => $"Raised {p.ElevationOffsetMetres:0.#} m",
        _ => $"Lowered {-p.ElevationOffsetMetres:0.#} m",
    };

    private void DrawPlotControlsCard(UiDraw ui, PlannerClientConfig s, PlotProfile p, float x, float y, float w, float h, float u)
    {
        var right = x + w;
        ui.DrawRect(UiLayer.Window, x, y, right, y + h, CardBg, 0.006f * u, 0);
        ui.DrawRect(UiLayer.Window, x, y, right, y + h, GoldSoft, 0.006f * u, 1f);

        var pad = 0.011f * u;
        var ix = x + pad;
        var iw = w - 2 * pad;
        var curY = y + pad;
        var gap = 0.005f * u;
        var btnH = 0.026f * u;

        // Row 1: Terrace Elevation stepper + Entrance Gate stepper.
        ui.DrawText(UiLayer.Window, ix, curY, "TERRACE & GATE", Gold, 0.014f * u);
        curY += 0.020f * u;

        var halfW = (iw - gap * 2) / 2f;
        var stepBtnW = 0.028f * u;
        var valW = Math.Max(40f, halfW - 2 * stepBtnW - 2 * gap);

        // Elevation Offset (- / +0.0m / +)
        if (DrawButton(ui, "plot_elev_dec", "-", ix, curY, stepBtnW, btnH, u, false, enabled: p.ElevationOffsetCells > PlotProfile.MinOffsetCells))
        {
            p.ElevationOffsetCells--;
            ApplyPlotProfileChange(s, p, immediatePreview: true, presetName: null);
        }
        var elevSign = p.ElevationOffsetCells > 0 ? "+" : "";
        var elevLbl = $"Height {elevSign}{p.ElevationOffsetMetres:0.#}m";
        if (DrawButton(ui, "plot_elev_rst", elevLbl, ix + stepBtnW + gap, curY, valW, btnH, u, p.ElevationOffsetCells != 0))
        {
            if (p.ElevationOffsetCells != 0)
            {
                p.ElevationOffsetCells = 0;
                ApplyPlotProfileChange(s, p, immediatePreview: true, presetName: null);
            }
        }
        Tip(ui, "How far the pad is above the ground. You can also drag the pad in the picture. Click to put it level with the ground.");
        if (DrawButton(ui, "plot_elev_inc", "+", ix + stepBtnW + gap + valW + gap, curY, stepBtnW, btnH, u, false, enabled: p.ElevationOffsetCells < PlotProfile.MaxOffsetCells))
        {
            p.ElevationOffsetCells++;
            ApplyPlotProfileChange(s, p, immediatePreview: true, presetName: null);
        }

        // Gate Opening Width (- / Gate 2m / +)
        var gx = ix + halfW + gap * 2;
        if (DrawButton(ui, "plot_gate_dec", "-", gx, curY, stepBtnW, btnH, u, false, enabled: p.GateWidthCells > 0))
        {
            p.GateWidthCells = p.GateWidthCells <= 4 ? 0 : p.GateWidthCells - 2;
            ApplyPlotProfileChange(s, p, immediatePreview: true, presetName: null);
        }
        var gateLbl = p.GateWidthCells > 0 ? $"Gate {p.GateWidthMetres:0.#}m" : "Gate: None";
        if (DrawButton(ui, "plot_gate_tog", gateLbl, gx + stepBtnW + gap, curY, valW, btnH, u, p.GateWidthCells > 0))
        {
            p.GateWidthCells = p.GateWidthCells > 0 ? 0 : 4;
            ApplyPlotProfileChange(s, p, immediatePreview: true, presetName: null);
        }
        Tip(ui, "Opening width punched through perimeter walls on one side of the plot. On the map, drag a gate to move it and click + on another side to add one.");
        if (DrawButton(ui, "plot_gate_inc", "+", gx + stepBtnW + gap + valW + gap, curY, stepBtnW, btnH, u, false, enabled: p.GateWidthCells < PlotProfile.MaxGateCells))
        {
            p.GateWidthCells = Math.Clamp(p.GateWidthCells + 2, 4, PlotProfile.MaxGateCells);
            ApplyPlotProfileChange(s, p, immediatePreview: true, presetName: null);
        }
        curY += btnH + 0.008f * u;

        // Row 2: Add Perimeter Box buttons.
        var canAdd = p.PerimeterBoxes.Count < PlotProfile.MaxPerimeterBoxes;
        (string Label, RoadBoxKind Kind)[] addKinds =
        [
            ("+ Wall", RoadBoxKind.Wall),
            ("+ Coping", RoadBoxKind.Curb),
            ("+ Hedge", RoadBoxKind.Median),
            ("+ Walk", RoadBoxKind.Sidewalk),
            ("+ Found.", RoadBoxKind.Foundation),
            ("+ Moat", RoadBoxKind.Water),
        ];
        var addW = (iw - (addKinds.Length - 1) * gap) / addKinds.Length;
        for (var i = 0; i < addKinds.Length; i++)
        {
            var (lbl, kind) = addKinds[i];
            if (DrawButton(ui, $"plot_add_{i}", lbl, ix + i * (addW + gap), curY, addW, btnH, u, false, enabled: canAdd))
            {
                p.PerimeterBoxes.Add(CreateDefaultPlotBox(p, kind));
                _plotSelLayer = p.PerimeterBoxes.Count - 1;
                ApplyPlotProfileChange(s, p, immediatePreview: true);
            }
        }
        curY += btnH + 0.009f * u;

        // Row 3: Selected layer controls.
        if (_plotSelLayer == PlotLayerPad || _plotSelLayer == PlotLayerFoundation)
        {
            var title = _plotSelLayer == PlotLayerPad ? "SELECTED: Interior Pad" : "SELECTED: Pad Foundation";
            ui.DrawText(UiLayer.Window, ix, curY, title, Gold, 0.014f * u);
            curY += 0.020f * u;

            var triW = (iw - 2 * gap) / 3f;
            if (DrawButton(ui, "plot_pad_thick", $"Thick: {p.PadThicknessCells * 0.5f:0.#}m", ix, curY, triW, btnH, u, false))
            {
                p.PadThicknessCells = p.PadThicknessCells >= 4 ? 1 : p.PadThicknessCells + 1;
                ApplyPlotProfileChange(s, p, immediatePreview: true);
            }
            if (DrawButton(ui, "plot_pad_fill", p.FillPadToGround ? "Fill Ground: ON" : "Floating Pad", ix + triW + gap, curY, triW, btnH, u, p.FillPadToGround))
            {
                p.FillPadToGround = !p.FillPadToGround;
                ApplyPlotProfileChange(s, p, immediatePreview: true);
            }
            if (DrawButton(ui, "plot_pad_carve", p.CarvePadAbove ? "Clear Sky: ON" : "Keep Above", ix + 2 * (triW + gap), curY, triW, btnH, u, p.CarvePadAbove))
            {
                p.CarvePadAbove = !p.CarvePadAbove;
                ApplyPlotProfileChange(s, p, immediatePreview: true);
            }
            curY += btnH + 0.008f * u;
        }
        else if (_plotSelLayer >= 0 && _plotSelLayer < p.PerimeterBoxes.Count)
        {
            var sel = p.PerimeterBoxes[_plotSelLayer];
            ui.DrawText(UiLayer.Window, ix, curY, $"SELECTED: {sel.Name}", Gold, 0.014f * u);
            var coordText = $"W {sel.WidthMetres:0.#}m · H {sel.HeightMetres:0.#}m · X {sel.MinX * 0.5f:+0.#;-0.#;0}..{sel.MaxX * 0.5f:+0.#;-0.#;0}m";
            var cw = ui.MeasureText(coordText, 0.013f * u).Width;
            ui.DrawText(UiLayer.Window, ix + iw - cw, curY, coordText, White, 0.013f * u);
            curY += 0.020f * u;

            var actW = (iw - 4 * gap) / 5f;
            var fillEn = !sel.IsFluidOrAir;
            if (DrawButton(ui, "psel_fill", sel.IsFluidOrAir ? "Fluid" : sel.FillToGround ? "Fill: ON" : "Float", ix, curY, actW, btnH, u, fillEn && sel.FillToGround, enabled: fillEn))
            {
                p.PerimeterBoxes[_plotSelLayer] = sel with { FillToGround = !sel.FillToGround };
                ApplyPlotProfileChange(s, p, immediatePreview: true);
            }
            if (DrawButton(ui, "psel_carve", sel.CarveAbove ? "Carve" : "Keep", ix + (actW + gap), curY, actW, btnH, u, sel.CarveAbove))
            {
                p.PerimeterBoxes[_plotSelLayer] = sel with { CarveAbove = !sel.CarveAbove };
                ApplyPlotProfileChange(s, p, immediatePreview: true);
            }
            if (DrawButton(ui, "psel_y1", "On Pad", ix + 2 * (actW + gap), curY, actW, btnH, u, false))
            {
                var hc = sel.HeightCells;
                p.PerimeterBoxes[_plotSelLayer] = (sel with { MinY = 1, MaxY = 1 + hc }).Clamped();
                ApplyPlotProfileChange(s, p, immediatePreview: true);
            }
            if (DrawButton(ui, "psel_dup", "Copy", ix + 3 * (actW + gap), curY, actW, btnH, u, false, enabled: canAdd))
            {
                p.PerimeterBoxes.Add((sel with { Name = sel.Name + " 2", MinY = sel.MaxY, MaxY = sel.MaxY + sel.HeightCells }).Clamped());
                _plotSelLayer = p.PerimeterBoxes.Count - 1;
                ApplyPlotProfileChange(s, p, immediatePreview: true);
            }
            if (DrawButton(ui, "psel_del", "Delete", ix + 4 * (actW + gap), curY, actW, btnH, u, false))
            {
                p.PerimeterBoxes.RemoveAt(_plotSelLayer);
                _plotSelLayer = p.PerimeterBoxes.Count > 0 ? Math.Clamp(_plotSelLayer, 0, p.PerimeterBoxes.Count - 1) : PlotLayerPad;
                CancelCutawayDrag();
                ApplyPlotProfileChange(s, p, immediatePreview: true);
            }
            curY += btnH + 0.008f * u;
        }

        // Scrollable layer list (Interior Pad, Pad Foundation, plus all Perimeter Boxes).
        var listH = Math.Max(0.05f * u, y + h - pad - curY);
        ui.DrawRect(UiLayer.Window, ix, curY, ix + iw, curY + listH, PanelBg, 0.004f * u, 0);
        Place(ui, ix + 4, curY + 4);
        if (ui.BeginChild("plot_layers_list", iw - 8, listH - 8, UiChildFlags.NavFlattened))
        {
            var rowH = 0.027f * u;
            var iconSz = 0.020f * u;
            var startX = ui.Cursor.X;
            float? nextRowY = null;

            void DrawLayerRow(int layerKey, string id, Color swatch, byte matId, bool isFluid, RoadBoxKind fluidKind, string label, string tag)
            {
                if (nextRowY is { } ny)
                    ui.SetCursor(startX, ny);

                var isSel = _plotSelLayer == layerKey;
                var clicked = ui.Selectable(id, isSel, 0, rowH);
                var r = ui.LastItem;
                nextRowY = ui.Cursor.Y;

                var bg = isSel ? SelectedFill : r.Hovered ? new Color(255, 255, 255, 20) : Clear;
                if (bg.A > 0)
                    ui.DrawRect(UiLayer.Window, r.MinX, r.MinY, r.MaxX, r.MaxY, bg, 0.003f * u, 0);
                ui.DrawRect(UiLayer.Window, r.MinX, r.MinY + 2f, r.MinX + 4f, r.MaxY - 2f, swatch, 1f, 0);
                if (isSel)
                    ui.DrawRect(UiLayer.Window, r.MinX, r.MinY, r.MaxX, r.MaxY, Gold, 0.003f * u, 1.3f);

                string matName;
                if (isFluid)
                {
                    var swY = r.MinY + (rowH - iconSz) / 2f;
                    ui.DrawRect(UiLayer.Window, r.MinX + 8, swY, r.MinX + 8 + iconSz, swY + iconSz, swatch, 2f, 0);
                    matName = fluidKind == RoadBoxKind.Water ? "Simulated Water" : "Air Void";
                }
                else
                {
                    var itemId = FindMaterialItemId(matId);
                    if (itemId != 0 && Ui.ItemImage(new ItemId(itemId)) is { } icon)
                    {
                        var cur = ui.Cursor;
                        ui.SetCursor(r.MinX + 8 - cur.WindowX, r.MinY + (rowH - iconSz) / 2f - cur.WindowY + cur.ScrollY);
                        ui.ImageTrimmed(icon, iconSz, iconSz);
                    }
                    matName = itemId != 0 ? Items.DisplayName(new ItemId(itemId)) ?? $"Mat {matId}" : "None";
                }

                ui.DrawText(UiLayer.Window, r.MinX + iconSz + 14, r.MinY + (rowH - 0.014f * u) / 2f,
                    $"{label}  ·  {matName}", isSel ? White : Soft, 0.014f * u, r.Width - iconSz - 0.085f * u);
                var tw = ui.MeasureText(tag, 0.012f * u).Width;
                ui.DrawText(UiLayer.Window, r.MaxX - tw - 8, r.MinY + (rowH - 0.012f * u) / 2f, tag, Soft, 0.012f * u);

                if (clicked)
                    _plotSelLayer = layerKey;
            }

            DrawLayerRow(PlotLayerPad, "##pl_pad", ZonePlotPadFill, p.EffectivePadMaterial, false, RoadBoxKind.Roadway,
                $"Interior Pad ({p.PadThicknessCells * 0.5f:0.#}m)", p.FillPadToGround ? "Ground" : "Float");
            DrawLayerRow(PlotLayerFoundation, "##pl_found", ZonePlotFoundFill, p.EffectiveFoundationMaterial, false, RoadBoxKind.Foundation,
                "Pad Foundation", p.FillPadToGround ? "Active" : "Off");

            for (var i = 0; i < p.PerimeterBoxes.Count; i++)
            {
                var b = p.PerimeterBoxes[i];
                var tag = b.IsFluidOrAir ? "Free" : b.FillToGround ? "Ground" : "Float";
                DrawLayerRow(i, $"##pl_box_{i}", BoxKindColor(b.Kind), b.IsFluidOrAir ? (byte)0 : p.EffectivePerimeterMaterial(b),
                    b.IsFluidOrAir, b.Kind, $"{b.Name} ({b.WidthMetres:0.#}×{b.HeightMetres:0.#}m)", tag);
            }
        }
        ui.EndChild();
    }

    private static CrossSectionBox CreateDefaultPlotBox(PlotProfile p, RoadBoxKind kind)
    {
        var outer = Math.Max(0, (int)MathF.Ceiling(p.MaxOuterCells));
        return kind switch
        {
            RoadBoxKind.Wall => new CrossSectionBox("Perimeter Wall", kind, 0, 1, 1, 5, 0, Mirror: false, FillToGround: false, CarveAbove: true).Clamped(),
            RoadBoxKind.Curb => new CrossSectionBox("Coping", kind, 0, 1, 5, 6, 0, Mirror: false, FillToGround: false, CarveAbove: false).Clamped(),
            RoadBoxKind.Median => new CrossSectionBox("Hedge", kind, 0, 1, 1, 3, 0, Mirror: false, FillToGround: false, CarveAbove: true).Clamped(),
            RoadBoxKind.Sidewalk => new CrossSectionBox("Outer Walk", kind, outer, outer + 2, 0, 1, 0, Mirror: false, FillToGround: true, CarveAbove: true).Clamped(),
            RoadBoxKind.Foundation => new CrossSectionBox("Retaining Base", kind, 0, 1, -3, 1, 0, Mirror: false, FillToGround: true, CarveAbove: false).Clamped(),
            RoadBoxKind.Water => new CrossSectionBox("Moat", kind, outer, outer + 4, -3, 0, 0, Mirror: false, FillToGround: false, CarveAbove: true).Clamped(),
            _ => new CrossSectionBox("Trim", RoadBoxKind.Custom, 0, 1, 1, 2, 0, Mirror: false, FillToGround: false, CarveAbove: false).Clamped(),
        };
    }

    private void DrawPlotPresetsCard(UiDraw ui, PlannerClientConfig s, PlotProfile p, float x, float y, float w, float h, float u, bool creative)
    {
        var right = x + w;
        ui.DrawRect(UiLayer.Window, x, y, right, y + h, CardBg, 0.006f * u, 0);
        ui.DrawRect(UiLayer.Window, x, y, right, y + h, GoldSoft, 0.006f * u, 1f);

        var pad = 0.011f * u;
        var ix = x + pad;
        var iw = w - 2 * pad;
        var curY = y + pad;
        var gap = 0.006f * u;
        var btnH = 0.027f * u;

        ui.DrawText(UiLayer.Window, ix, curY, "PLOT PRESETS (WITH MATERIALS)", Gold, 0.0145f * u);
        curY += 0.022f * u;

        var halfW = (iw - gap) / 2f;
        var specs = PlotPreset.BuiltInSpecs;
        for (var i = 0; i < specs.Length; i++)
        {
            var spec = specs[i];
            var isLastOdd = i == specs.Length - 1 && specs.Length % 2 == 1;
            var col = i % 2;
            var row = i / 2;
            var bx = isLastOdd ? ix : ix + col * (halfW + gap);
            var bw = isLastOdd ? iw : halfW;
            var by = curY + row * (btnH + gap);
            if (DrawButton(ui, $"plot_preset_bi_{i}", spec.Name, bx, by, bw, btnH, u, s.ActivePlotPreset.Equals(spec.Name, StringComparison.OrdinalIgnoreCase)))
                ApplyBuiltInPlotPreset(s, spec, creative);
            Tip(ui, spec.Description);
        }
        var builtInRows = (specs.Length + 1) / 2;
        curY += builtInRows * (btnH + gap) + 0.004f * u;

        ui.DrawText(UiLayer.Window, ix, curY, "SAVED PRESETS", Gold, 0.014f * u);
        curY += 0.019f * u;

        var saveBtnW = 0.070f * u;
        var nameW = iw - saveBtnW - gap;
        var inputH = 0.027f * u;
        ui.DrawRect(UiLayer.Window, ix, curY, ix + nameW, curY + inputH, PanelBg, 0.004f * u, 0);
        ui.DrawRect(UiLayer.Window, ix, curY, ix + nameW, curY + inputH, GoldSoft, 0.004f * u, 1f);
        using (ui.FontSize(0.0155f * u))
        using (ui.PushColor(UiColorSlot.FrameBg, Clear))
        using (ui.PushColor(UiColorSlot.Text, White))
        {
            Place(ui, ix + 2, curY + 1);
            ui.NextItemWidth(nameW - 4);
            ui.InputText("##plot_preset_name", ref _plotPresetName, 32);
        }
        var nameItem = ui.LastItem;
        if (_plotPresetName.Length == 0 && !nameItem.Active)
            ui.DrawText(UiLayer.Window, ix + 8, curY + (inputH - 0.0155f * u) / 2f, "Custom plot name...", Soft, 0.0155f * u);

        var canSave = _plotPresetName.Trim().Length > 0;
        if (DrawButton(ui, "plot_preset_save", "Save", ix + nameW + gap, curY, saveBtnW, inputH, u, false, enabled: canSave))
        {
            var trimmed = _plotPresetName.Trim();
            var bakedBoxes = p.PerimeterBoxes.Select(b => b with { MaterialId = b.IsFluidOrAir ? (byte)0 : p.EffectivePerimeterMaterial(b) }).ToList();
            var bakedProfile = new PlotProfile(
                p.EffectivePadMaterial,
                p.EffectivePadMaterial,
                p.EffectiveFoundationMaterial,
                p.PadThicknessCells,
                p.FillPadToGround,
                p.CarvePadAbove,
                p.ElevationOffsetCells,
                p.GateWidthCells,
                bakedBoxes,
                p.Steps,
                p.StepMaterial,
                p.Posts);
            var formatted = new PlotPreset(trimmed, bakedProfile, BuiltIn: false).Format();
            var existingIdx = s.CustomPlotPresets.FindIndex(raw =>
                PlotPreset.TryParse(raw, p.FallbackMaterial, out var ep) && ep is not null && ep.Name.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
            if (existingIdx >= 0) s.CustomPlotPresets[existingIdx] = formatted;
            else s.CustomPlotPresets.Add(formatted);
            s.ActivePlotPreset = trimmed;
            _plotPresetName = "";
            SaveConfigLater();
        }
        curY += inputH + 0.007f * u;

        var listH = Math.Max(0.04f * u, y + h - pad - curY);

        ui.DrawRect(UiLayer.Window, ix, curY, ix + iw, curY + listH, PanelBg, 0.004f * u, 0);
        Place(ui, ix + 4, curY + 4);
        if (ui.BeginChild("custom_plot_presets", iw - 8, listH - 8, UiChildFlags.NavFlattened))
        {
            if (s.CustomPlotPresets.Count == 0)
            {
                ui.DrawText(UiLayer.Window, ix + 10, curY + 10, "No saved custom plot presets yet.", Soft, 0.014f * u);
            }
            else
            {
                var delIdx = -1;
                var rowH = 0.028f * u;
                var listStartX = ui.Cursor.X;
                float? nextRowY = null;
                var fb = (byte)Math.Clamp(s.SelectedMaterial, 0, 255);
                for (var i = 0; i < s.CustomPlotPresets.Count; i++)
                {
                    if (!PlotPreset.TryParse(s.CustomPlotPresets[i], fb, out var cp) || cp is null) continue;
                    if (nextRowY is { } ny)
                        ui.SetCursor(listStartX, ny);
                    var startY = ui.Cursor.Y;
                    var delW = 0.026f * u;
                    var applyW = Math.Max(40f, iw - 14 - delW - gap);

                    var applyClicked = ui.Selectable($"##pcp_apply_{i}", false, applyW, rowH);
                    var ar = ui.LastItem;
                    var afterApplyY = ui.Cursor.Y;

                    ui.DrawRect(UiLayer.Window, ar.MinX, ar.MinY, ar.MaxX, ar.MaxY,
                        ar.Hovered ? new Color(62, 76, 108, 220) : ButtonFill, 0.004f * u, 0);
                    ui.DrawRect(UiLayer.Window, ar.MinX, ar.MinY, ar.MaxX, ar.MaxY, GoldSoft, 0.004f * u, 1f);
                    ui.DrawText(UiLayer.Window, ar.MinX + 8, ar.MinY + (rowH - 0.0145f * u) / 2f,
                        $"{cp.Name} ({cp.Profile.PerimeterBoxes.Count} wall{(cp.Profile.PerimeterBoxes.Count == 1 ? "" : "s")})", White, 0.0145f * u, applyW - 14);

                    ui.SetCursor(listStartX + applyW + gap, startY);
                    var delClicked = ui.Selectable($"##pcp_del_{i}", false, delW, rowH);
                    var dr = ui.LastItem;
                    ui.DrawRect(UiLayer.Window, dr.MinX, dr.MinY, dr.MaxX, dr.MaxY,
                        dr.Hovered ? new Color(148, 56, 52, 230) : ButtonFill, 0.004f * u, 0);
                    var (xw, xh) = ui.MeasureText("x", 0.0145f * u);
                    ui.DrawText(UiLayer.Window, dr.MinX + (delW - xw) / 2f, dr.MinY + (rowH - xh) / 2f, "x", White, 0.0145f * u);

                    nextRowY = afterApplyY + 2;

                    if (applyClicked)
                        ApplyCustomPlotPreset(s, cp);
                    else if (delClicked)
                        delIdx = i;
                }
                if (delIdx >= 0)
                {
                    s.CustomPlotPresets.RemoveAt(delIdx);
                    SaveConfigLater();
                }
            }
        }
        ui.EndChild();
    }

    private void ApplyBuiltInPlotPreset(PlannerClientConfig s, PlotPreset.BuiltInSpec spec, bool creative)
    {
        var profile = PlotPreset.ResolveBuiltIn(
            spec,
            _materials,
            mat => creative || IsMaterialAllowed(mat),
            (byte)Math.Clamp(s.SelectedMaterial, 0, 255));
        _plotSelLayer = PlotLayerPad;
        CancelCutawayDrag();
        ApplyPlotProfileChange(s, profile, immediatePreview: true, presetName: spec.Name);
    }

    private void ApplyCustomPlotPreset(PlannerClientConfig s, PlotPreset cp)
    {
        _plotSelLayer = PlotLayerPad;
        CancelCutawayDrag();
        ApplyPlotProfileChange(s, cp.Profile.Clone(), immediatePreview: true, presetName: cp.Name);
        EnsureSelectedMaterialAllowed();
    }

    private void ApplyPlotProfileChange(PlannerClientConfig s, PlotProfile profile, bool immediatePreview, string? presetName = "")
    {
        if (presetName is not null)
            s.ActivePlotPreset = presetName;
        profile.SaveToConfig(s);
        _styleEditedSinceSelect = true;
        SaveConfigLater();
        OnPlanEdited(immediatePreview: immediatePreview);
    }
}
