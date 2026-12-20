using Kiln;

namespace CityPlanner;

internal sealed partial class PlannerMode
{
    private enum PlannerTab : byte { Map = 0, RoadDetails = 1 }

    private PlannerTab _tab = PlannerTab.Map;
    private ProfileSlot _editingSlot = ProfileSlot.Roadway;
    private string _presetName = "";

    private static readonly Color CutawayBg = new(11, 15, 24, 255);
    private static readonly Color CutawayGrid = new(255, 255, 255, 16);
    private static readonly Color CutawayGridMajor = new(255, 255, 255, 34);
    private static readonly Color GroundFill = new(48, 62, 46, 225);
    private static readonly Color GroundGrass = new(96, 134, 78, 255);
    private static readonly Color ZoneRoadFill = new(146, 122, 74, 235);
    private static readonly Color ZoneCurbFill = new(176, 174, 164, 240);
    private static readonly Color ZoneWalkFill = new(112, 136, 166, 235);
    private static readonly Color ZoneMedianFill = new(102, 148, 92, 235);
    private static readonly Color ZoneFoundFill = new(82, 86, 98, 240);
    private static readonly Color ZoneParapetFill = new(156, 154, 146, 240);

    private void DrawRoadDetailsTab(UiDraw ui, PlannerClientConfig s, float sideX, float sideW, float rightX, float rightW, float bodyTop, float bodyH, float u, bool creative)
    {
        var profile = RoadProfile.FromConfig(s);

        // Left column: Material picker wired to the active cutaway slot.
        DrawSlotMaterialPicker(ui, s, profile, sideX, bodyTop, sideW, bodyH, u, creative);

        // Right column: Top = Interactive Cross-Section Cutaway, Bottom = Profile Controls + Presets.
        var cutawayH = Math.Clamp(bodyH * 0.47f, 0.28f * u, 0.44f * u);
        var gap = 0.012f * u;
        DrawCutawayCard(ui, s, profile, rightX, bodyTop, rightW, cutawayH, u);

        var bottomY = bodyTop + cutawayH + gap;
        var bottomH = bodyH - cutawayH - gap;
        var ctrlW = (rightW - gap) * 0.56f;
        var presetW = rightW - gap - ctrlW;

        DrawRoadDetailControlsCard(ui, s, profile, rightX, bottomY, ctrlW, bottomH, u);
        DrawPresetsCard(ui, s, profile, rightX + ctrlW + gap, bottomY, presetW, bottomH, u);

        // Keep left-click edge tracking fresh while on the Road Details tab (HandleMapInput does this on the Map tab).
        _leftButtonWasDown = ui.ButtonHeld(UiMouseButton.Left);
    }

    private void DrawSlotMaterialPicker(UiDraw ui, PlannerClientConfig s, RoadProfile profile, float x, float y, float w, float h, float u, bool creative)
    {
        var right = x + w;
        var curY = y;
        var gap = 0.006f * u;
        var btnH = 0.028f * u;

        ui.DrawText(UiLayer.Window, x, curY, $"EDITING: {SlotTitle(_editingSlot).ToUpperInvariant()}", Gold, 0.0155f * u);
        var activeMat = GetSlotRawMaterial(s, _editingSlot);
        if (_editingSlot != ProfileSlot.Roadway && activeMat != 0)
        {
            var resetW = 0.095f * u;
            if (DrawButton(ui, "slot_match_road", "Match Road", right - resetW, curY - 0.003f * u, resetW, 0.023f * u, u, false))
            {
                SetSlotMaterial(s, _editingSlot, 0);
                SaveConfigLater();
                OnPlanEdited(immediatePreview: true);
            }
        }
        curY += 0.024f * u;

        // Current slot material readout card.
        var cardH = 0.042f * u;
        ui.DrawRect(UiLayer.Window, x, curY, right, curY + cardH, CardBg, 0.005f * u, 0);
        ui.DrawRect(UiLayer.Window, x, curY, right, curY + cardH, GoldSoft, 0.005f * u, 1f);
        var effMat = GetSlotEffectiveMaterial(profile, _editingSlot);
        var effItem = FindMaterialItemId(effMat);
        var effName = effItem != 0 ? Items.DisplayName(new ItemId(effItem)) ?? $"Material {effMat}" : "None selected";
        var subLabel = _editingSlot != ProfileSlot.Roadway && activeMat == 0
            ? $"Matching: {effName}"
            : effName;

        var iconSz = 0.030f * u;
        if (effItem != 0 && Ui.ItemImage(new ItemId(effItem)) is { } curIcon)
        {
            Place(ui, x + 8, curY + (cardH - iconSz) / 2f);
            ui.ImageTrimmed(curIcon, iconSz, iconSz);
        }
        ui.DrawText(UiLayer.Window, x + iconSz + 16, curY + 0.006f * u, SlotTitle(_editingSlot), Gold, 0.0135f * u);
        ui.DrawText(UiLayer.Window, x + iconSz + 16, curY + 0.021f * u, subLabel, White, 0.016f * u, w - iconSz - 24);
        curY += cardH + 0.008f * u;

        // 5 quick slot selector buttons (synced with clicking the cutaway).
        (ProfileSlot Slot, string Label)[] slots =
        [
            (ProfileSlot.Roadway, "Road"),
            (ProfileSlot.Curb, "Curb"),
            (ProfileSlot.Sidewalk, "Walk"),
            (ProfileSlot.Median, "Trim"),
            (ProfileSlot.Foundation, "Wall"),
        ];
        var sw = (w - (slots.Length - 1) * gap) / slots.Length;
        for (var i = 0; i < slots.Length; i++)
        {
            var (slot, lbl) = slots[i];
            if (DrawButton(ui, $"slot_tab_{i}", lbl, x + i * (sw + gap), curY, sw, btnH * 0.90f, u, _editingSlot == slot))
                _editingSlot = slot;
        }
        curY += btnH * 0.90f + 0.008f * u;

        // Filter tabs: Roads | Blocks | All
        var tabW = (w - 2 * gap) / 3f;
        if (DrawButton(ui, "det_tab_roads", "Roads", x, curY, tabW, btnH * 0.88f, u, _filter == MaterialFilter.Roads))
            _filter = MaterialFilter.Roads;
        if (DrawButton(ui, "det_tab_blocks", "Blocks", x + tabW + gap, curY, tabW, btnH * 0.88f, u, _filter == MaterialFilter.Blocks))
            _filter = MaterialFilter.Blocks;
        if (DrawButton(ui, "det_tab_all", "All", x + 2 * (tabW + gap), curY, tabW, btnH * 0.88f, u, _filter == MaterialFilter.All))
            _filter = MaterialFilter.All;
        curY += btnH * 0.88f + 0.007f * u;

        // Search input box.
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
            ui.InputText("##det_mat_search", ref _search, 64);
        }
        var searchItem = ui.LastItem;
        if (!hasSearch && !searchItem.Active)
            ui.DrawText(UiLayer.Window, x + 10, curY + (searchH - 0.0165f * u) / 2f, "Search materials...", Soft, 0.0165f * u);
        if (hasSearch && DrawButton(ui, "det_search_clear", "x", x + searchW + gap, curY, clearBtnW, searchH, u, false))
            _search = "";
        curY += searchH + 0.007f * u;

        var listH = Math.Max(0.12f * u, y + h - curY);
        DrawMaterialListBox(ui, "det_mat_list", x, curY, w, listH, u, creative, effMat, picked =>
        {
            SetSlotMaterial(s, _editingSlot, picked.MaterialId);
            SaveConfigLater();
            OnPlanEdited(immediatePreview: true);
            var label = Items.DisplayName(new ItemId(picked.ItemId)) ?? $"Material {picked.MaterialId}";
            log.Info($"selected {_editingSlot} material: {picked.MaterialId} ({label})");
        });
    }

    private void DrawCutawayCard(UiDraw ui, PlannerClientConfig s, RoadProfile p, float x, float y, float w, float h, float u)
    {
        var right = x + w;
        var bottom = y + h;
        ui.DrawRect(UiLayer.Window, x, y, right, bottom, CutawayBg, 0.006f * u, 0);
        ui.DrawRect(UiLayer.Window, x, y, right, bottom, GoldSoft, 0.006f * u, 1.2f);

        var pad = 0.012f * u;
        var headerY = y + pad;
        ui.DrawText(UiLayer.Window, x + pad, headerY, "CROSS-SECTION CUTAWAY", Gold, 0.0155f * u);
        var hintText = "Click any layer to choose its material";
        var hw = ui.MeasureText("CROSS-SECTION CUTAWAY", 0.0155f * u).Width;
        ui.DrawText(UiLayer.Window, x + pad + hw + 0.014f * u, headerY + 0.001f * u, hintText, Soft, 0.0145f * u);

        var totalSummary = $"Total: {p.TotalWidthMetres:0.#} m  (Road {p.ClampedRoadWidth}m" +
            (p.LeftCurbCells + p.RightCurbCells > 0 ? $" + Curb {(p.LeftCurbCells + p.RightCurbCells) * 0.5f:0.#}m" : "") +
            (p.LeftSidewalkCells + p.RightSidewalkCells > 0 ? $" + Walk {(p.LeftSidewalkCells + p.RightSidewalkCells) * 0.5f:0.#}m" : "") + ")";
        var tsw = ui.MeasureText(totalSummary, 0.0155f * u).Width;
        ui.DrawText(UiLayer.Window, right - pad - tsw, headerY, totalSummary, White, 0.0155f * u);

        // Bottom swatch bar (5 clickable pills showing exact material icons & names for every layer).
        var pillH = 0.044f * u;
        var pillY = bottom - pad - pillH;

        // Cutaway canvas area between header and bottom swatch bar.
        var canvasX0 = x + pad + 0.044f * u; // room for elevation ruler on left
        var canvasX1 = right - pad;
        var canvasY0 = headerY + 0.026f * u;
        var canvasY1 = pillY - 0.010f * u;
        var canvasW = Math.Max(80f, canvasX1 - canvasX0);
        var canvasH = Math.Max(60f, canvasY1 - canvasY0);

        // Scale cells so full road + 3 cells of natural terrain on each side fits cleanly.
        var roadTotalCells = p.LeftOuterCells + p.RightOuterCells;
        var totalSceneCellsX = MathF.Max(14f, roadTotalCells + 6f);
        var pxPerCellX = canvasW / totalSceneCellsX;
        var pxPerCellY = canvasH / 7.5f; // spans roughly +2.5 cells above to -5.0 cells below
        var cellPx = Math.Clamp(MathF.Min(pxPerCellX, pxPerCellY), 10f, 0.048f * u);

        // Center road cross-section horizontally; road surface (0.0 m) sits at 52% down the canvas.
        var roadPixelW = roadTotalCells * cellPx;
        var leftEdgeX = canvasX0 + (canvasW - roadPixelW) / 2f;
        var centerX = leftEdgeX + p.LeftOuterCells * cellPx;
        var baseY = canvasY0 + canvasH * 0.52f; // 0.0 m road top surface

        // Draw blueprint grid & elevation ruler (+1.0 m down to -1.5 m).
        for (var ey = -4; ey <= 2; ey++)
        {
            var gy = baseY - ey * cellPx;
            if (gy < canvasY0 || gy > canvasY1) continue;
            var major = (ey & 1) == 0;
            ui.DrawRect(UiLayer.Window, canvasX0, gy, canvasX1, gy + 1f, major ? CutawayGridMajor : CutawayGrid, 0, 0);
            if (major || ey == 1)
            {
                var elevM = ey * 0.5f;
                var lbl = elevM > 0 ? $"+{elevM:0.0}m" : $"{elevM:0.0}m";
                var (lw, lh) = ui.MeasureText(lbl, 0.0125f * u);
                ui.DrawText(UiLayer.Window, canvasX0 - lw - 6f, gy - lh / 2f, lbl, ey == 0 ? Gold : Soft, 0.0125f * u);
            }
        }
        var gridStartX = centerX - MathF.Floor((centerX - canvasX0) / cellPx) * cellPx;
        for (var gx = gridStartX; gx <= canvasX1; gx += cellPx)
            ui.DrawRect(UiLayer.Window, gx, canvasY0, gx + 1f, canvasY1, CutawayGrid, 0, 0);

        // Natural terrain banks on far left (level) and far right (sloped drop-off to showcase retaining wall & parapet).
        var roadRightX = centerX + p.RightOuterCells * cellPx;
        var groundBottomY = Math.Min(canvasY1, baseY + 3.2f * cellPx);
        var leftGroundTopY = baseY + 0.1f * cellPx;
        if (leftEdgeX > canvasX0)
        {
            ui.DrawRect(UiLayer.Window, canvasX0, leftGroundTopY, leftEdgeX, groundBottomY, GroundFill, 0, 0);
            ui.DrawRect(UiLayer.Window, canvasX0, leftGroundTopY, leftEdgeX, leftGroundTopY + 3f, GroundGrass, 0, 0);
            ui.DrawText(UiLayer.Window, canvasX0 + 6f, leftGroundTopY + 6f, "Ground", Soft, 0.0125f * u);
        }
        var rightDropTopY = Math.Min(groundBottomY - 8f, baseY + 2.4f * cellPx);
        if (roadRightX < canvasX1)
        {
            ui.DrawRect(UiLayer.Window, roadRightX, rightDropTopY, canvasX1, groundBottomY, GroundFill, 0, 0);
            ui.DrawRect(UiLayer.Window, roadRightX, rightDropTopY, canvasX1, rightDropTopY + 3f, GroundGrass, 0, 0);
            ui.DrawText(UiLayer.Window, roadRightX + 6f, rightDropTopY - 16f, "Drop-off", Soft, 0.012f * u);
        }

        // Collect clickable cutaway rectangles (drawn back-to-front).
        var hitZones = new List<(float X0, float Y0, float X1, float Y1, ProfileSlot Slot)>(8);
        var ptr = ui.Pointer;
        var clickedLeft = ui.ButtonHeld(UiMouseButton.Left) && !_leftButtonWasDown;

        // Helper to draw one architectural cross-section block.
        void DrawZoneBlock(float bx0, float by0, float bx1, float by1, Color fill, ProfileSlot slot, string? label, bool masonryLines = false)
        {
            var selected = _editingSlot == slot;
            var hovered = ptr is { } mp && mp.X >= bx0 && mp.X <= bx1 && mp.Y >= by0 && mp.Y <= by1;
            var actualFill = hovered
                ? new Color((byte)Math.Min(255, fill.R + 22), (byte)Math.Min(255, fill.G + 22), (byte)Math.Min(255, fill.B + 22), fill.A)
                : fill;
            ui.DrawRect(UiLayer.Window, bx0, by0, bx1, by1, actualFill, 2f, 0);

            if (masonryLines)
            {
                var lineCol = new Color(20, 24, 34, 105);
                for (var ly = by0 + cellPx * 0.55f; ly < by1 - 3f; ly += cellPx * 0.65f)
                    ui.DrawRect(UiLayer.Window, bx0 + 2f, ly, bx1 - 2f, ly + 1.2f, lineCol, 0, 0);
            }

            var border = selected ? Gold : hovered ? White : new Color(255, 255, 255, 95);
            var thick = selected ? 2.5f : hovered ? 1.8f : 1.1f;
            ui.DrawRect(UiLayer.Window, bx0, by0, bx1, by1, border, 2f, thick);

            if (label is not null && bx1 - bx0 >= 32f && by1 - by0 >= 14f)
            {
                var lsz = 0.013f * u;
                var (lw, lh) = ui.MeasureText(label, lsz);
                if (lw <= bx1 - bx0 - 6f)
                    ui.DrawText(UiLayer.Window, (bx0 + bx1 - lw) / 2f, (by0 + by1 - lh) / 2f, label, White, lsz);
            }

            hitZones.Add((bx0, by0, bx1, by1, slot));
        }

        // 1. Foundation / Retaining Wall underneath the full cross-section deck.
        var deckBottomY = baseY + cellPx;
        DrawZoneBlock(leftEdgeX, deckBottomY, roadRightX, groundBottomY, ZoneFoundFill, ProfileSlot.Foundation,
            "Foundation / Retaining Wall", masonryLines: true);

        // 2. Roadway (drawn as continuous deck across [-roadHalf, +roadHalf]).
        var roadX0 = centerX - p.RoadHalfCells * cellPx;
        var roadX1 = centerX + p.RoadHalfCells * cellPx;
        DrawZoneBlock(roadX0, baseY, roadX1, deckBottomY, ZoneRoadFill, ProfileSlot.Roadway,
            p.EffectiveMedianCells > 0 ? null : $"Roadway {p.ClampedRoadWidth}m");

        // 3. Center Trim / Median (if active).
        if (p.EffectiveMedianCells > 0)
        {
            var medHalfPx = p.EffectiveMedianCells * 0.5f * cellPx;
            var medTopY = baseY - p.MedianElevationDelta * cellPx;
            DrawZoneBlock(centerX - medHalfPx, medTopY, centerX + medHalfPx, deckBottomY, ZoneMedianFill, ProfileSlot.Median,
                p.EffectiveMedianCells >= 2 ? "Median" : null);
            // Draw left/right lane labels cleanly on either side of the median.
            var laneW = (centerX - medHalfPx) - roadX0;
            if (laneW >= 34f)
            {
                var (lw, lh) = ui.MeasureText("Road", 0.0125f * u);
                ui.DrawText(UiLayer.Window, roadX0 + (laneW - lw) / 2f, baseY + (cellPx - lh) / 2f, "Road", White, 0.0125f * u);
                ui.DrawText(UiLayer.Window, centerX + medHalfPx + (laneW - lw) / 2f, baseY + (cellPx - lh) / 2f, "Road", White, 0.0125f * u);
            }
        }

        // 4. Left & Right Curbs (if active).
        var curbTopY = baseY - p.CurbElevationDelta * cellPx;
        var lCurbX0 = roadX0 - p.LeftCurbCells * cellPx;
        var rCurbX1 = roadX1 + p.RightCurbCells * cellPx;
        if (p.LeftCurbCells > 0)
            DrawZoneBlock(lCurbX0, curbTopY, roadX0, deckBottomY, ZoneCurbFill, ProfileSlot.Curb, null);
        if (p.RightCurbCells > 0)
            DrawZoneBlock(roadX1, curbTopY, rCurbX1, deckBottomY, ZoneCurbFill, ProfileSlot.Curb, null);

        // 5. Left & Right Sidewalks (if active).
        var walkTopY = baseY - p.SidewalkElevationDelta * cellPx;
        if (p.LeftSidewalkCells > 0)
            DrawZoneBlock(leftEdgeX, walkTopY, lCurbX0, deckBottomY, ZoneWalkFill, ProfileSlot.Sidewalk,
                $"Walk {p.LeftSidewalkCells * 0.5f:0.#}m");
        if (p.RightSidewalkCells > 0)
            DrawZoneBlock(rCurbX1, walkTopY, roadRightX, deckBottomY, ZoneWalkFill, ProfileSlot.Sidewalk,
                $"Walk {p.RightSidewalkCells * 0.5f:0.#}m");

        // 6. Optional Drop-off Parapet shown on the right cliff drop-off edge.
        if (p.DropoffParapet)
        {
            var parX0 = roadRightX - cellPx;
            var outerTopY = p.RightSidewalkCells > 0 ? walkTopY : p.RightCurbCells > 0 ? curbTopY : baseY;
            var parTopY = outerTopY - cellPx;
            DrawZoneBlock(parX0, parTopY, roadRightX, outerTopY, ZoneParapetFill, ProfileSlot.Curb, null);
            var (pw, _) = ui.MeasureText("Parapet", 0.0115f * u);
            ui.DrawText(UiLayer.Window, parX0 + (cellPx - pw) / 2f, parTopY - 0.016f * u, "Parapet", Gold, 0.0115f * u);
        }

        // Dimension callout brackets along the top of the cross-section.
        var dimY = Math.Min(curbTopY, walkTopY) - (p.DropoffParapet ? 1.35f * cellPx : 0.65f * cellPx);
        dimY = Math.Max(canvasY0 + 6f, dimY);
        DrawDimBracket(ui, leftEdgeX, roadRightX, dimY, $"{p.TotalWidthMetres:0.#} m total", Gold, u);

        // Apply click hit-testing (topmost drawn zone wins).
        if (clickedLeft && ptr is { } clickPos)
        {
            for (var i = hitZones.Count - 1; i >= 0; i--)
            {
                var hz = hitZones[i];
                if (clickPos.X >= hz.X0 && clickPos.X <= hz.X1 && clickPos.Y >= hz.Y0 && clickPos.Y <= hz.Y1)
                {
                    _editingSlot = hz.Slot;
                    break;
                }
            }
        }

        // Bottom 5 clickable layer-material swatch pills.
        (ProfileSlot Slot, string Title, Color Swatch, bool Active)[] pills =
        [
            (ProfileSlot.Roadway, "Roadway", ZoneRoadFill, true),
            (ProfileSlot.Curb, "Curb", ZoneCurbFill, p.CurbStyle != CurbStyle.None),
            (ProfileSlot.Sidewalk, "Sidewalk", ZoneWalkFill, p.SidewalkEnabled),
            (ProfileSlot.Median, "Center Trim", ZoneMedianFill, p.EffectiveMedianCells > 0),
            (ProfileSlot.Foundation, "Foundation", ZoneFoundFill, true),
        ];

        var pGap = 0.007f * u;
        var pillW = (w - 2 * pad - (pills.Length - 1) * pGap) / pills.Length;
        for (var i = 0; i < pills.Length; i++)
        {
            var (slot, title, swatch, layerActive) = pills[i];
            var px = x + pad + i * (pillW + pGap);
            var selected = _editingSlot == slot;

            Place(ui, px, pillY);
            if (ui.Selectable($"##cut_pill_{i}", selected, pillW, pillH))
                _editingSlot = slot;
            var r = ui.LastItem;

            var bg = selected ? ButtonActive : r.Hovered ? new Color(56, 68, 96, 235) : CardBg;
            var edge = selected ? Gold : r.Hovered ? White : GoldSoft;
            ui.DrawRect(UiLayer.Window, r.MinX, r.MinY, r.MaxX, r.MaxY, bg, 0.004f * u, 0);
            ui.DrawRect(UiLayer.Window, r.MinX, r.MinY, r.MinX + 4f, r.MaxY, layerActive ? swatch : new Color(90, 96, 110, 140), 2f, 0);
            ui.DrawRect(UiLayer.Window, r.MinX, r.MinY, r.MaxX, r.MaxY, edge, 0.004f * u, selected ? 1.8f : 1f);

            var rawMat = GetSlotRawMaterial(s, slot);
            var effMat = GetSlotEffectiveMaterial(p, slot);
            var itemId = FindMaterialItemId(effMat);
            var iconSz = 0.026f * u;
            if (itemId != 0 && Ui.ItemImage(new ItemId(itemId)) is { } pIcon)
            {
                Place(ui, r.MinX + 8f, r.MinY + (pillH - iconSz) / 2f);
                ui.ImageTrimmed(pIcon, iconSz, iconSz);
            }

            var tx = r.MinX + iconSz + 13f;
            var twMax = r.Width - iconSz - 18f;
            var statusTag = !layerActive ? $"{title} (Off)" : title;
            var matLabel = slot != ProfileSlot.Roadway && rawMat == 0
                ? "Match Road"
                : itemId != 0 ? Items.DisplayName(new ItemId(itemId)) ?? $"Mat {effMat}" : "None";

            ui.DrawText(UiLayer.Window, tx, r.MinY + 0.005f * u, statusTag, selected ? Gold : layerActive ? White : Soft, 0.013f * u, twMax);
            ui.DrawText(UiLayer.Window, tx, r.MinY + 0.021f * u, matLabel, layerActive ? Soft : new Color(150, 156, 170, 140), 0.013f * u, twMax);
        }
    }

    private static void DrawDimBracket(UiDraw ui, float x0, float x1, float y, string text, Color color, float u)
    {
        if (x1 - x0 < 24f) return;
        ui.DrawRect(UiLayer.Window, x0, y - 4f, x0 + 1.5f, y + 5f, color, 0, 0);
        ui.DrawRect(UiLayer.Window, x1 - 1.5f, y - 4f, x1, y + 5f, color, 0, 0);
        var (tw, th) = ui.MeasureText(text, 0.0135f * u);
        var mid = (x0 + x1) / 2f;
        var gapHalf = tw / 2f + 6f;
        if (mid - gapHalf > x0 + 3f)
            ui.DrawRect(UiLayer.Window, x0, y, mid - gapHalf, y + 1.2f, color, 0, 0);
        if (mid + gapHalf < x1 - 3f)
            ui.DrawRect(UiLayer.Window, mid + gapHalf, y, x1, y + 1.2f, color, 0, 0);
        ui.DrawText(UiLayer.Window, mid - tw / 2f, y - th / 2f, text, color, 0.0135f * u);
    }

    private void DrawRoadDetailControlsCard(UiDraw ui, PlannerClientConfig s, RoadProfile p, float x, float y, float w, float h, float u)
    {
        var right = x + w;
        ui.DrawRect(UiLayer.Window, x, y, right, y + h, CardBg, 0.006f * u, 0);
        ui.DrawRect(UiLayer.Window, x, y, right, y + h, GoldSoft, 0.006f * u, 1f);

        var pad = 0.012f * u;
        var ix = x + pad;
        var iw = w - 2 * pad;
        var curY = y + pad;
        var gap = 0.006f * u;
        var btnH = 0.028f * u;
        var lblW = 0.115f * u;
        var ctrlX = ix + lblW;
        var ctrlW = iw - lblW;

        ui.DrawText(UiLayer.Window, ix, curY, "ROAD PROFILE SETTINGS", Gold, 0.015f * u);
        var slopeNote = p.HasDetails ? "Graded Slope (auto for detailed roads)" : "Plain road";
        var snw = ui.MeasureText(slopeNote, 0.0135f * u).Width;
        ui.DrawText(UiLayer.Window, ix + iw - snw, curY + 0.001f * u, slopeNote, Soft, 0.0135f * u);
        curY += 0.025f * u;

        // 1. Roadway Width (1-8 m)
        var widthVal = Math.Clamp(s.RoadWidthMetres, 1, 8);
        ui.DrawText(UiLayer.Window, ix, curY + 0.004f * u, $"Roadway: {widthVal} m", White, 0.016f * u);
        using (ui.FontSize(0.016f * u))
        using (ui.PushColor(UiColorSlot.FrameBg, PanelBg))
        using (ui.PushColor(UiColorSlot.SliderGrab, Gold))
        {
            Place(ui, ctrlX, curY);
            ui.NextItemWidth(ctrlW);
            if (ui.Slider("##det_road_width", ref widthVal, 1, 8))
            {
                s.RoadWidthMetres = widthVal;
                SaveConfigLater();
                OnPlanEdited(immediatePreview: false);
            }
        }
        curY += 0.034f * u;

        // 2. Curbs: Style (None | Flush | Raised +0.5m)
        ui.DrawText(UiLayer.Window, ix, curY + 0.005f * u, "Curbs", White, 0.016f * u);
        var triW = (ctrlW - 2 * gap) / 3f;
        if (DrawButton(ui, "curb_none", "None", ctrlX, curY, triW, btnH, u, p.CurbStyle == CurbStyle.None))
        {
            s.CurbStyle = (int)CurbStyle.None;
            SaveConfigLater();
            OnPlanEdited(immediatePreview: true);
        }
        if (DrawButton(ui, "curb_flush", "Flush", ctrlX + triW + gap, curY, triW, btnH, u, p.CurbStyle == CurbStyle.Flush))
        {
            s.CurbStyle = (int)CurbStyle.Flush;
            _editingSlot = ProfileSlot.Curb;
            SaveConfigLater();
            OnPlanEdited(immediatePreview: true);
        }
        if (DrawButton(ui, "curb_raised", "Raised +0.5m", ctrlX + 2 * (triW + gap), curY, triW, btnH, u, p.CurbStyle == CurbStyle.Raised))
        {
            s.CurbStyle = (int)CurbStyle.Raised;
            _editingSlot = ProfileSlot.Curb;
            SaveConfigLater();
            OnPlanEdited(immediatePreview: true);
        }
        curY += btnH + 0.006f * u;

        // Curb width & sides
        var curbOn = p.CurbStyle != CurbStyle.None;
        ui.DrawText(UiLayer.Window, ix + 0.010f * u, curY + 0.005f * u, "Curb Size / Side", Soft, 0.0145f * u);
        var cwPart = (ctrlW - gap) * 0.38f;
        var csPart = ctrlW - gap - cwPart;
        var cw2 = (cwPart - gap) / 2f;
        if (DrawButton(ui, "curb_w1", "0.5m", ctrlX, curY, cw2, btnH * 0.90f, u, p.ClampedCurbCells == 1, enabled: curbOn))
        {
            s.CurbWidthCells = 1;
            SaveConfigLater();
            OnPlanEdited(immediatePreview: true);
        }
        if (DrawButton(ui, "curb_w2", "1.0m", ctrlX + cw2 + gap, curY, cw2, btnH * 0.90f, u, p.ClampedCurbCells == 2, enabled: curbOn))
        {
            s.CurbWidthCells = 2;
            SaveConfigLater();
            OnPlanEdited(immediatePreview: true);
        }
        DrawSidesRow(ui, "curb_side", ctrlX + cwPart + gap, curY, csPart, btnH * 0.90f, gap, u, p.CurbSides, curbOn, side =>
        {
            s.CurbSides = (int)side;
            SaveConfigLater();
            OnPlanEdited(immediatePreview: true);
        });
        curY += btnH * 0.90f + 0.011f * u;

        // 3. Sidewalks: OFF/ON + Width stepper
        ui.DrawText(UiLayer.Window, ix, curY + 0.005f * u, "Sidewalks", White, 0.016f * u);
        var onOffW = 0.088f * u;
        if (DrawButton(ui, "sw_toggle", p.SidewalkEnabled ? "Sidewalk: ON" : "Sidewalk: OFF", ctrlX, curY, onOffW * 1.25f, btnH, u, p.SidewalkEnabled))
        {
            s.SidewalkEnabled = !s.SidewalkEnabled;
            if (s.SidewalkEnabled) _editingSlot = ProfileSlot.Sidewalk;
            SaveConfigLater();
            OnPlanEdited(immediatePreview: true);
        }
        var swStepX = ctrlX + onOffW * 1.25f + gap;
        var swStepW = ctrlW - onOffW * 1.25f - gap;
        var stepBtn = 0.032f * u;
        var readW = Math.Max(0.050f * u, swStepW - 2 * stepBtn - 2 * gap);
        if (DrawButton(ui, "sw_minus", "-", swStepX, curY, stepBtn, btnH, u, false, enabled: p.SidewalkEnabled && p.ClampedSidewalkCells > 1))
        {
            s.SidewalkWidthCells = Math.Max(1, p.ClampedSidewalkCells - 1);
            SaveConfigLater();
            OnPlanEdited(immediatePreview: true);
        }
        ui.DrawRect(UiLayer.Window, swStepX + stepBtn + gap, curY, swStepX + stepBtn + gap + readW, curY + btnH, PanelBg, 0.004f * u, 0);
        var swText = $"{p.ClampedSidewalkCells * 0.5f:0.0} m";
        var (swtw, swth) = ui.MeasureText(swText, 0.0155f * u);
        ui.DrawText(UiLayer.Window, swStepX + stepBtn + gap + (readW - swtw) / 2f, curY + (btnH - swth) / 2f, swText,
            p.SidewalkEnabled ? White : Soft, 0.0155f * u);
        if (DrawButton(ui, "sw_plus", "+", swStepX + stepBtn + gap + readW + gap, curY, stepBtn, btnH, u, false, enabled: p.SidewalkEnabled && p.ClampedSidewalkCells < 8))
        {
            s.SidewalkWidthCells = Math.Min(8, p.ClampedSidewalkCells + 1);
            SaveConfigLater();
            OnPlanEdited(immediatePreview: true);
        }
        curY += btnH + 0.006f * u;

        // Sidewalk sides
        ui.DrawText(UiLayer.Window, ix + 0.010f * u, curY + 0.005f * u, "Sidewalk Sides", Soft, 0.0145f * u);
        DrawSidesRow(ui, "sw_side", ctrlX, curY, ctrlW, btnH * 0.90f, gap, u, p.SidewalkSides, p.SidewalkEnabled, side =>
        {
            s.SidewalkSides = (int)side;
            SaveConfigLater();
            OnPlanEdited(immediatePreview: true);
        });
        curY += btnH * 0.90f + 0.011f * u;

        // 4. Center Trim / Median
        ui.DrawText(UiLayer.Window, ix, curY + 0.005f * u, "Center Trim", White, 0.016f * u);
        var medAllowed = p.ClampedRoadWidth >= 2;
        if (DrawButton(ui, "med_none", "None", ctrlX, curY, triW, btnH, u, p.MedianStyle == MedianStyle.None))
        {
            s.MedianStyle = (int)MedianStyle.None;
            SaveConfigLater();
            OnPlanEdited(immediatePreview: true);
        }
        if (DrawButton(ui, "med_flush", "Flush", ctrlX + triW + gap, curY, triW, btnH, u, p.MedianStyle == MedianStyle.Flush, enabled: medAllowed))
        {
            s.MedianStyle = (int)MedianStyle.Flush;
            _editingSlot = ProfileSlot.Median;
            SaveConfigLater();
            OnPlanEdited(immediatePreview: true);
        }
        if (DrawButton(ui, "med_raised", "Raised +0.5m", ctrlX + 2 * (triW + gap), curY, triW, btnH, u, p.MedianStyle == MedianStyle.Raised, enabled: medAllowed))
        {
            s.MedianStyle = (int)MedianStyle.Raised;
            _editingSlot = ProfileSlot.Median;
            SaveConfigLater();
            OnPlanEdited(immediatePreview: true);
        }
        curY += btnH + 0.006f * u;

        var medOn = p.MedianStyle != MedianStyle.None && medAllowed;
        ui.DrawText(UiLayer.Window, ix + 0.010f * u, curY + 0.005f * u, "Center Width", Soft, 0.0145f * u);
        var halfCtrl = (ctrlW - gap) / 2f;
        if (DrawButton(ui, "med_w1", "0.5 m (1 block)", ctrlX, curY, halfCtrl, btnH * 0.90f, u, p.ClampedMedianCells == 1, enabled: medOn))
        {
            s.MedianWidthCells = 1;
            SaveConfigLater();
            OnPlanEdited(immediatePreview: true);
        }
        if (DrawButton(ui, "med_w2", "1.0 m (2 blocks)", ctrlX + halfCtrl + gap, curY, halfCtrl, btnH * 0.90f, u, p.ClampedMedianCells == 2, enabled: medOn && p.ClampedRoadWidth >= 3))
        {
            s.MedianWidthCells = 2;
            SaveConfigLater();
            OnPlanEdited(immediatePreview: true);
        }
        curY += btnH * 0.90f + 0.011f * u;

        // 5. Hills & Drop-off Parapet
        ui.DrawText(UiLayer.Window, ix, curY + 0.005f * u, "Hillside Edge", White, 0.016f * u);
        if (DrawButton(ui, "dropoff_parapet", p.DropoffParapet ? "Drop-off Parapet: ON" : "Drop-off Parapet: OFF",
            ctrlX, curY, ctrlW, btnH, u, p.DropoffParapet))
        {
            s.DropoffParapet = !s.DropoffParapet;
            SaveConfigLater();
            OnPlanEdited(immediatePreview: true);
        }
    }

    private static void DrawSidesRow(UiDraw ui, string idPrefix, float x, float y, float w, float h, float gap, float u,
        RoadSides current, bool enabled, Action<RoadSides> onPick)
    {
        var tw = (w - 2 * gap) / 3f;
        if (DrawButton(ui, $"{idPrefix}_both", "Both", x, y, tw, h, u, current == RoadSides.Both, enabled))
            onPick(RoadSides.Both);
        if (DrawButton(ui, $"{idPrefix}_left", "Left", x + tw + gap, y, tw, h, u, current == RoadSides.Left, enabled))
            onPick(RoadSides.Left);
        if (DrawButton(ui, $"{idPrefix}_right", "Right", x + 2 * (tw + gap), y, tw, h, u, current == RoadSides.Right, enabled))
            onPick(RoadSides.Right);
    }

    private void DrawPresetsCard(UiDraw ui, PlannerClientConfig s, RoadProfile p, float x, float y, float w, float h, float u)
    {
        var right = x + w;
        ui.DrawRect(UiLayer.Window, x, y, right, y + h, CardBg, 0.006f * u, 0);
        ui.DrawRect(UiLayer.Window, x, y, right, y + h, GoldSoft, 0.006f * u, 1f);

        var pad = 0.012f * u;
        var ix = x + pad;
        var iw = w - 2 * pad;
        var curY = y + pad;
        var gap = 0.006f * u;
        var btnH = 0.029f * u;

        ui.DrawText(UiLayer.Window, ix, curY, "ROAD PRESETS", Gold, 0.015f * u);
        curY += 0.023f * u;

        // 2x2 grid of built-in starter presets.
        var halfW = (iw - gap) / 2f;
        for (var i = 0; i < RoadPreset.BuiltIns.Length; i++)
        {
            var preset = RoadPreset.BuiltIns[i];
            var col = i % 2;
            var row = i / 2;
            var bx = ix + col * (halfW + gap);
            var by = curY + row * (btnH + gap);
            if (DrawButton(ui, $"preset_bi_{i}", preset.Name, bx, by, halfW, btnH, u, false))
            {
                preset.Profile.ApplyToConfig(s, applyMaterials: false);
                SaveConfigLater();
                OnPlanEdited(immediatePreview: true);
            }
        }
        curY += 2 * (btnH + gap) + 0.004f * u;

        // Save current profile as a custom preset.
        ui.DrawText(UiLayer.Window, ix, curY, "SAVED PRESETS", Gold, 0.014f * u);
        curY += 0.020f * u;

        var saveBtnW = 0.072f * u;
        var nameW = iw - saveBtnW - gap;
        var inputH = 0.028f * u;
        ui.DrawRect(UiLayer.Window, ix, curY, ix + nameW, curY + inputH, PanelBg, 0.004f * u, 0);
        ui.DrawRect(UiLayer.Window, ix, curY, ix + nameW, curY + inputH, GoldSoft, 0.004f * u, 1f);
        using (ui.FontSize(0.0155f * u))
        using (ui.PushColor(UiColorSlot.FrameBg, Clear))
        using (ui.PushColor(UiColorSlot.Text, White))
        {
            Place(ui, ix + 2, curY + 1);
            ui.NextItemWidth(nameW - 4);
            ui.InputText("##preset_name", ref _presetName, 32);
        }
        var nameItem = ui.LastItem;
        if (_presetName.Length == 0 && !nameItem.Active)
            ui.DrawText(UiLayer.Window, ix + 8, curY + (inputH - 0.0155f * u) / 2f, "Custom preset name...", Soft, 0.0155f * u);

        var canSave = _presetName.Trim().Length > 0;
        if (DrawButton(ui, "preset_save", "Save", ix + nameW + gap, curY, saveBtnW, inputH, u, false, enabled: canSave))
        {
            var trimmed = _presetName.Trim();
            var formatted = new RoadPreset(trimmed, p, BuiltIn: false, ApplyMaterials: true).Format();
            var existingIdx = s.CustomPresets.FindIndex(raw =>
                RoadPreset.TryParse(raw, out var ep) && ep is not null && ep.Name.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
            if (existingIdx >= 0) s.CustomPresets[existingIdx] = formatted;
            else s.CustomPresets.Add(formatted);
            _presetName = "";
            SaveConfigLater();
        }
        curY += inputH + 0.008f * u;

        // Bottom "Back to Map" button pinned to bottom of card.
        var backBtnH = 0.032f * u;
        var backBtnY = y + h - pad - backBtnH;
        var listH = Math.Max(0.04f * u, backBtnY - curY - 0.008f * u);

        ui.DrawRect(UiLayer.Window, ix, curY, ix + iw, curY + listH, PanelBg, 0.004f * u, 0);
        Place(ui, ix + 4, curY + 4);
        if (ui.BeginChild("custom_presets", iw - 8, listH - 8, UiChildFlags.NavFlattened))
        {
            if (s.CustomPresets.Count == 0)
            {
                ui.DrawText(UiLayer.Window, ix + 10, curY + 10, "No saved custom presets yet.", Soft, 0.0145f * u);
            }
            else
            {
                var delIdx = -1;
                var rowH = 0.029f * u;
                var listStartX = ui.Cursor.X;
                float? nextRowY = null;
                for (var i = 0; i < s.CustomPresets.Count; i++)
                {
                    if (!RoadPreset.TryParse(s.CustomPresets[i], out var cp) || cp is null) continue;
                    if (nextRowY is { } ny)
                        ui.SetCursor(listStartX, ny);
                    var startY = ui.Cursor.Y;
                    var delW = 0.028f * u;
                    var applyW = Math.Max(40f, iw - 14 - delW - gap);

                    var applyClicked = ui.Selectable($"##cp_apply_{i}", false, applyW, rowH);
                    var ar = ui.LastItem;
                    var afterApplyY = ui.Cursor.Y;

                    ui.DrawRect(UiLayer.Window, ar.MinX, ar.MinY, ar.MaxX, ar.MaxY,
                        ar.Hovered ? new Color(62, 76, 108, 220) : ButtonFill, 0.004f * u, 0);
                    ui.DrawRect(UiLayer.Window, ar.MinX, ar.MinY, ar.MaxX, ar.MaxY, GoldSoft, 0.004f * u, 1f);
                    ui.DrawText(UiLayer.Window, ar.MinX + 8, ar.MinY + (rowH - 0.015f * u) / 2f,
                        $"{cp.Name} ({cp.Profile.TotalWidthMetres:0.#}m)", White, 0.015f * u, applyW - 14);

                    ui.SetCursor(listStartX + applyW + gap, startY);
                    var delClicked = ui.Selectable($"##cp_del_{i}", false, delW, rowH);
                    var dr = ui.LastItem;
                    ui.DrawRect(UiLayer.Window, dr.MinX, dr.MinY, dr.MaxX, dr.MaxY,
                        dr.Hovered ? new Color(148, 56, 52, 230) : ButtonFill, 0.004f * u, 0);
                    var (xw, xh) = ui.MeasureText("x", 0.015f * u);
                    ui.DrawText(UiLayer.Window, dr.MinX + (delW - xw) / 2f, dr.MinY + (rowH - xh) / 2f, "x", White, 0.015f * u);

                    nextRowY = afterApplyY + 2;

                    if (applyClicked)
                    {
                        cp.Profile.ApplyToConfig(s, applyMaterials: true);
                        EnsureSelectedMaterialAllowed();
                        SaveConfigLater();
                        OnPlanEdited(immediatePreview: true);
                    }
                    else if (delClicked)
                    {
                        delIdx = i;
                    }
                }
                if (delIdx >= 0)
                {
                    s.CustomPresets.RemoveAt(delIdx);
                    SaveConfigLater();
                }
            }
        }
        ui.EndChild();

        if (DrawPrimaryButton(ui, "back_to_map", "Back to Map", ix, backBtnY, iw, backBtnH, u, enabled: true))
            _tab = PlannerTab.Map;
    }

    private static string SlotTitle(ProfileSlot slot) => slot switch
    {
        ProfileSlot.Roadway => "Roadway",
        ProfileSlot.Curb => "Curb",
        ProfileSlot.Sidewalk => "Sidewalk",
        ProfileSlot.Median => "Center Trim / Median",
        ProfileSlot.Foundation => "Foundation / Wall",
        _ => "Roadway",
    };

    private static byte GetSlotRawMaterial(PlannerClientConfig s, ProfileSlot slot) => slot switch
    {
        ProfileSlot.Roadway => (byte)Math.Clamp(s.SelectedMaterial, 0, 255),
        ProfileSlot.Curb => (byte)Math.Clamp(s.CurbMaterial, 0, 255),
        ProfileSlot.Sidewalk => (byte)Math.Clamp(s.SidewalkMaterial, 0, 255),
        ProfileSlot.Median => (byte)Math.Clamp(s.MedianMaterial, 0, 255),
        ProfileSlot.Foundation => (byte)Math.Clamp(s.FoundationMaterial, 0, 255),
        _ => (byte)Math.Clamp(s.SelectedMaterial, 0, 255),
    };

    private static byte GetSlotEffectiveMaterial(RoadProfile p, ProfileSlot slot) => slot switch
    {
        ProfileSlot.Roadway => p.RoadMaterial,
        ProfileSlot.Curb => p.MaterialFor(RoadZone.Curb),
        ProfileSlot.Sidewalk => p.MaterialFor(RoadZone.Sidewalk),
        ProfileSlot.Median => p.MaterialFor(RoadZone.Median),
        ProfileSlot.Foundation => p.EffectiveFoundationMaterial,
        _ => p.RoadMaterial,
    };

    private static void SetSlotMaterial(PlannerClientConfig s, ProfileSlot slot, byte materialId)
    {
        switch (slot)
        {
            case ProfileSlot.Roadway: s.SelectedMaterial = materialId; break;
            case ProfileSlot.Curb: s.CurbMaterial = materialId; break;
            case ProfileSlot.Sidewalk: s.SidewalkMaterial = materialId; break;
            case ProfileSlot.Median: s.MedianMaterial = materialId; break;
            case ProfileSlot.Foundation: s.FoundationMaterial = materialId; break;
        }
    }

    private uint FindMaterialItemId(byte materialId)
    {
        var all = _materials;
        if (all is null || materialId == 0) return 0;
        for (var i = 0; i < all.Count; i++)
            if (all[i].MaterialId == materialId) return all[i].ItemId;
        return 0;
    }
}
