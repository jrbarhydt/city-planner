using System.Numerics;
using Kiln;

namespace CityPlanner;

internal sealed partial class PlannerMode
{
    private enum PlannerTab : byte { Map = 0, RoadDetails = 1, CanalDetails = 2, BridgeDetails = 3, PlotDetails = 4 }
    private enum DetailsKind : byte { Road = 0, Canal = 1, Bridge = 2 }

    private enum CutDragMode : byte
    {
        None = 0,
        Move = 1,
        ResizeLeft = 2,
        ResizeRight = 3,
        ResizeTop = 4,
        ResizeBottom = 5,
        ScaleTL = 6,
        ScaleTR = 7,
        ScaleBL = 8,
        ScaleBR = 9,
    }

    private PlannerTab _tab = PlannerTab.Map;
    private int _selectedBoxIdx;
    private string _presetName = "";

    // Cutaway canvas view, pan & drag state.
    private float _cutZoom = 1f;
    private float _cutPanX;
    private float _cutPanY;
    private bool _cutPanning;
    private Vector2 _cutPanLastPointer;
    private CutDragMode _cutDragMode;
    private int _cutDragBoxIdx = -1;
    private bool _cutDragMirroredSide;
    private int _cutDragStartCellX;
    private int _cutDragStartCellY;
    private CrossSectionBox? _cutDragOriginBox;

    private static readonly Color CutawayBg = new(11, 15, 24, 255);
    private static readonly Color CutawayGrid = new(255, 255, 255, 16);
    private static readonly Color CutawayGridMajor = new(255, 255, 255, 36);
    private static readonly Color GroundFill = new(42, 56, 40, 140);
    private static readonly Color GroundGrass = new(104, 148, 84, 235);
    private static readonly Color ZoneRoadFill = new(152, 126, 74, 232);
    private static readonly Color ZoneCurbFill = new(182, 178, 166, 238);
    private static readonly Color ZoneWalkFill = new(112, 138, 172, 232);
    private static readonly Color ZoneMedianFill = new(104, 154, 94, 232);
    private static readonly Color ZoneFoundFill = new(86, 92, 108, 238);
    private static readonly Color ZoneWallFill = new(146, 122, 164, 236);
    private static readonly Color ZoneCustomFill = new(116, 148, 152, 232);
    private static readonly Color ZoneWaterFill = new(38, 158, 226, 200);
    private static readonly Color ZoneWaterTop = new(152, 232, 255, 245);
    private static readonly Color ZoneCarveFill = new(24, 30, 44, 185);

    private void CancelCutawayDrag()
    {
        _cutDragMode = CutDragMode.None;
        _cutDragBoxIdx = -1;
        _cutDragOriginBox = null;
        _cutDragMirroredSide = false;
        _cutPanning = false;
    }

    private void DrawDetailsTab(UiDraw ui, PlannerClientConfig s, float sideX, float sideW, float rightX, float rightW, float bodyTop, float bodyH, float u, bool creative, DetailsKind kind)
    {
        var profile = kind switch
        {
            DetailsKind.Canal => RoadProfile.CanalFromConfig(s),
            DetailsKind.Bridge => RoadProfile.BridgeFromConfig(s),
            _ => RoadProfile.FromConfig(s),
        };
        if (profile.Boxes.Count == 0)
            return;
        _selectedBoxIdx = Math.Clamp(_selectedBoxIdx, 0, profile.Boxes.Count - 1);

        // Left column: Material picker wired to the currently selected cross-section box.
        DrawBoxMaterialPicker(ui, s, profile, sideX, bodyTop, sideW, bodyH, u, creative, kind);

        // Right column: Top = Interactive Cutaway (+ Live Bridge Side-Profile when Bridge), Bottom = Controls & Presets.
        var cutawayH = Math.Clamp(bodyH * 0.46f, 0.28f * u, 0.44f * u);
        var gap = 0.012f * u;
        if (kind == DetailsKind.Bridge)
        {
            var crossW = (rightW - gap) * 0.60f;
            var sideProfW = rightW - gap - crossW;
            DrawCutawayCard(ui, s, profile, rightX, bodyTop, crossW, cutawayH, u, kind);
            DrawBridgeSideProfileCard(ui, s, profile, rightX + crossW + gap, bodyTop, sideProfW, cutawayH, u);
        }
        else
        {
            DrawCutawayCard(ui, s, profile, rightX, bodyTop, rightW, cutawayH, u, kind);
        }

        var bottomY = bodyTop + cutawayH + gap;
        var bottomH = bodyH - cutawayH - gap;
        var ctrlW = (rightW - gap) * 0.58f;
        var presetW = rightW - gap - ctrlW;

        DrawSelectedBoxControlsCard(ui, s, profile, rightX, bottomY, ctrlW, bottomH, u, kind);
        DrawPresetsCard(ui, s, profile, rightX + ctrlW + gap, bottomY, presetW, bottomH, u, creative, kind);

        // Keep mouse button edge tracking fresh while on the Details tab (HandleMapInput does this on the Map tab).
        _leftButtonWasDown = ui.ButtonHeld(UiMouseButton.Left);
        _rightButtonWasDown = ui.ButtonHeld(UiMouseButton.Right);
        _middleButtonWasDown = ui.ButtonHeld(UiMouseButton.Middle);
    }

    private void DrawBridgeSideProfileCard(UiDraw ui, PlannerClientConfig s, RoadProfile p, float x, float y, float w, float h, float u)
    {
        var right = x + w;
        var bottom = y + h;
        ui.DrawRect(UiLayer.Window, x, y, right, bottom, CutawayBg, 0.006f * u, 0);
        ui.DrawRect(UiLayer.Window, x, y, right, bottom, GoldSoft, 0.006f * u, 1.2f);

        var pad = 0.011f * u;
        var ix = x + pad;
        var iw = w - 2 * pad;
        var curY = y + pad;
        var spec = p.Bridge ?? new BridgeSpec();

        ui.DrawText(UiLayer.Window, ix, curY, "BRIDGE SIDE PROFILE", Gold, 0.0145f * u);
        var spanLabel = spec.PierSpacingCells > 0 ? $"Piers {spec.PierSpacingMetres:0.#}m" : "Clear Span";
        var slw = ui.MeasureText(spanLabel, 0.013f * u).Width;
        ui.DrawText(UiLayer.Window, ix + iw - slw, curY, spanLabel, AccentBlue, 0.013f * u);
        curY += 0.022f * u;

        // Live 2D side-elevation diagram showing banks, canal water, arched bridge deck, parapets, vaults, and piers!
        var diagH = Math.Max(0.11f * u, h * 0.44f);
        var dx0 = ix;
        var dy0 = curY;
        var dx1 = ix + iw;
        var dy1 = dy0 + diagH;
        ui.DrawRect(UiLayer.Window, dx0, dy0, dx1, dy1, new Color(8, 12, 20, 255), 0.004f * u, 0);
        ui.DrawRect(UiLayer.Window, dx0, dy0, dx1, dy1, new Color(255, 255, 255, 22), 0.004f * u, 1f);

        // Simulate a 16 m (32 cell) crossing over a canal to visualize clearance, arch rise, vaults, and piers.
        const float sampleSpanCells = 32f;
        var baseGroundY = dy0 + diagH * 0.64f;
        var pxPerCellY = Math.Clamp(diagH / 16f, 4f, 12f);
        var bankW = iw * 0.14f;
        var waterX0 = dx0 + bankW;
        var waterX1 = dx1 - bankW;
        var waterTopY = baseGroundY + pxPerCellY * 0.6f;
        var bedTopY = Math.Min(dy1 - 4f, baseGroundY + pxPerCellY * 4.5f);

        // Water & canal bed + banks.
        ui.DrawRect(UiLayer.Window, waterX0, waterTopY, waterX1, bedTopY, ZoneWaterFill, 0, 0);
        ui.DrawRect(UiLayer.Window, waterX0, waterTopY, waterX1, waterTopY + 2f, ZoneWaterTop, 0, 0);
        ui.DrawRect(UiLayer.Window, dx0 + 1f, baseGroundY, waterX0, dy1 - 1f, GroundFill, 0, 0);
        ui.DrawRect(UiLayer.Window, waterX1, baseGroundY, dx1 - 1f, dy1 - 1f, GroundFill, 0, 0);
        ui.DrawRect(UiLayer.Window, dx0 + 1f, bedTopY, dx1 - 1f, dy1 - 1f, ZoneFoundFill, 0, 0);
        ui.DrawRect(UiLayer.Window, dx0 + 1f, baseGroundY, waterX0, baseGroundY + 2f, GroundGrass, 0, 0);
        ui.DrawRect(UiLayer.Window, waterX1, baseGroundY, dx1 - 1f, baseGroundY + 2f, GroundGrass, 0, 0);

        // Draw bridge profile slices across span.
        var spanX0 = dx0 + bankW * 0.55f;
        var spanX1 = dx1 - bankW * 0.55f;
        var spanPx = spanX1 - spanX0;
        var slices = 48;
        var sliceW = spanPx / slices;
        var minBoxY = p.Boxes.Count > 0 ? p.Boxes.Min(b => b.MinY) : 0;
        var maxBoxY = p.Boxes.Count > 0 ? p.Boxes.Max(b => b.MaxY) : 2;
        var deckHCells = Math.Max(1, 1 - minBoxY);
        var railHCells = Math.Max(0, maxBoxY - 1);

        var numBays = spec.PierSpacingCells > 0 && sampleSpanCells >= spec.PierSpacingCells * 1.15f
            ? Math.Max(2, (int)MathF.Round(sampleSpanCells / spec.PierSpacingCells))
            : 1;

        for (var i = 0; i < slices; i++)
        {
            var t = (i + 0.5f) / slices;
            var distEnd = MathF.Min(t, 1f - t);
            var rampU = Math.Clamp(distEnd / 0.22f, 0f, 1f);
            var ramp = rampU * rampU * (3f - 2f * rampU);
            var extraY = ramp * spec.DeckClearanceCells + 4f * t * (1f - t) * spec.ArchRiseCells;

            var sx0 = spanX0 + i * sliceW;
            var sx1 = sx0 + sliceW + 0.6f;
            var deckTopY = Math.Max(dy0 + 6f, baseGroundY - (extraY + 1f) * pxPerCellY);
            var deckBotY = Math.Min(dy1 - 2f, deckTopY + deckHCells * pxPerCellY);

            // Vaulted underside arch.
            var arcPos = t * sampleSpanCells;
            var isAbut = arcPos <= 1.5f || (sampleSpanCells - arcPos) <= 1.5f;
            var isPier = isAbut;
            if (numBays > 1)
            {
                var halfPier = MathF.Max(0.6f, spec.PierWidthCells * 0.5f);
                for (var k = 1; k < numBays; k++)
                {
                    if (MathF.Abs(arcPos - sampleSpanCells * (k / (float)numBays)) <= halfPier)
                    {
                        isPier = true;
                        break;
                    }
                }
            }

            if (isPier)
            {
                ui.DrawRect(UiLayer.Window, sx0, deckBotY, sx1, bedTopY, ZoneFoundFill, 0, 0);
            }
            else if (spec.VaultedUnderside)
            {
                var bayPos = t * numBays;
                var bayT = bayPos - MathF.Floor(bayPos);
                var uu = 2f * bayT - 1f;
                var maxV = Math.Clamp(spec.ArchRiseCells + 2, 2, 7);
                var vDrop = uu * uu * maxV * pxPerCellY;
                if (vDrop > 1f)
                    ui.DrawRect(UiLayer.Window, sx0, deckBotY, sx1, Math.Min(bedTopY, deckBotY + vDrop), ZoneFoundFill, 0, 0);
            }

            // Parapet / railing above deck.
            if (railHCells > 0)
            {
                var railTop = Math.Max(dy0 + 3f, deckTopY - railHCells * pxPerCellY);
                ui.DrawRect(UiLayer.Window, sx0, railTop, sx1, deckTopY, ZoneWallFill, 0, 0);
            }
            // Bridge deck slab.
            ui.DrawRect(UiLayer.Window, sx0, deckTopY, sx1, deckBotY, ZoneRoadFill, 0, 0);
        }

        curY = dy1 + 0.009f * u;

        // Compact longitudinal structure steppers right below the diagram.
        var gap = 0.005f * u;
        var btnH = 0.025f * u;
        var stepW = 0.025f * u;
        var halfW = (iw - gap) / 2f;

        void UpdateSpec(BridgeSpec nextSpec)
        {
            var nextProf = new RoadProfile(p.FallbackMaterial, p.Boxes, levelElevation: false, sealEnds: false, bridge: nextSpec);
            ApplyProfileChange(s, nextProf, immediatePreview: true, presetName: "", kind: DetailsKind.Bridge);
        }

        // Row 1: Clearance (- / +) | Arch Rise (- / +)
        var valW = Math.Max(36f, halfW - 2 * stepW - 2 * gap);
        if (DrawButton(ui, "br_clr_dec", "-", ix, curY, stepW, btnH, u, false, enabled: spec.DeckClearanceCells > BridgeSpec.MinClearanceCells))
            UpdateSpec(spec with { DeckClearanceCells = spec.DeckClearanceCells - 1 });
        DrawButton(ui, "br_clr_val", $"Clear +{spec.DeckClearanceMetres:0.#}m", ix + stepW + gap, curY, valW, btnH, u, spec.DeckClearanceCells > 0);
        if (DrawButton(ui, "br_clr_inc", "+", ix + stepW + gap + valW + gap, curY, stepW, btnH, u, false, enabled: spec.DeckClearanceCells < BridgeSpec.MaxClearanceCells))
            UpdateSpec(spec with { DeckClearanceCells = spec.DeckClearanceCells + 1 });

        var col2X = ix + halfW + gap;
        if (DrawButton(ui, "br_arch_dec", "-", col2X, curY, stepW, btnH, u, false, enabled: spec.ArchRiseCells > BridgeSpec.MinArchCells))
            UpdateSpec(spec with { ArchRiseCells = spec.ArchRiseCells - 1 });
        DrawButton(ui, "br_arch_val", spec.ArchRiseCells > 0 ? $"Arch +{spec.ArchRiseMetres:0.#}m" : "Flat Deck", col2X + stepW + gap, curY, valW, btnH, u, spec.ArchRiseCells > 0);
        if (DrawButton(ui, "br_arch_inc", "+", col2X + stepW + gap + valW + gap, curY, stepW, btnH, u, false, enabled: spec.ArchRiseCells < BridgeSpec.MaxArchCells))
            UpdateSpec(spec with { ArchRiseCells = spec.ArchRiseCells + 1 });
        curY += btnH + gap;

        // Row 2: Pier Spacing (- / +) | Vaulted Underside toggle
        if (DrawButton(ui, "br_pier_dec", "-", ix, curY, stepW, btnH, u, false, enabled: spec.PierSpacingCells > 0))
            UpdateSpec(spec with { PierSpacingCells = spec.PierSpacingCells <= BridgeSpec.MinPierSpacingCells ? 0 : spec.PierSpacingCells - 2 });
        DrawButton(ui, "br_pier_val", spec.PierSpacingCells > 0 ? $"Piers {spec.PierSpacingMetres:0.#}m" : "Piers: Off", ix + stepW + gap, curY, valW, btnH, u, spec.PierSpacingCells > 0);
        if (DrawButton(ui, "br_pier_inc", "+", ix + stepW + gap + valW + gap, curY, stepW, btnH, u, false, enabled: spec.PierSpacingCells < BridgeSpec.MaxPierSpacingCells))
            UpdateSpec(spec with { PierSpacingCells = spec.PierSpacingCells == 0 ? BridgeSpec.MinPierSpacingCells : spec.PierSpacingCells + 2 });

        if (DrawButton(ui, "br_vault", spec.VaultedUnderside ? "Arch Vault: ON" : "Arch Vault: OFF", col2X, curY, halfW, btnH, u, spec.VaultedUnderside))
            UpdateSpec(spec with { VaultedUnderside = !spec.VaultedUnderside });
        ui.Tooltip("Shapes curved stone arch vaults under each bridge span between piers and abutments.");
        curY += btnH + gap;

        // Row 3: Auto-Width & Ravine Auto-Bridge options right in Bridge Builder too!
        if (DrawButton(ui, "br_det_autow", s.AutoBridgeMatchWidth ? "Auto-Width: ON" : "Auto-Width: OFF", ix, curY, halfW, btnH, u, s.AutoBridgeMatchWidth))
        {
            s.AutoBridgeMatchWidth = !s.AutoBridgeMatchWidth;
            SaveConfigLater();
        }
        ui.Tooltip("Automatically adjusts auto-bridge deck width to match the crossing road while keeping bridge railings/arch.");

        var ravW = halfW;
        if (!s.AutoBridgeRavines)
        {
            if (DrawButton(ui, "br_det_rav", "Ravines: OFF", col2X, curY, ravW, btnH, u, false))
            {
                s.AutoBridgeRavines = true;
                SaveConfigLater();
            }
            ui.Tooltip("Enable to also auto-bridge across deep dry ravines and terrain drops.");
        }
        else
        {
            var rValW = Math.Max(34f, ravW - 2 * stepW - 2 * gap);
            if (DrawButton(ui, "br_det_rav_dec", "-", col2X, curY, stepW, btnH, u, false, enabled: s.AutoBridgeRavineDepthMetres > 1.5f))
            {
                s.AutoBridgeRavineDepthMetres = MathF.Max(1.5f, s.AutoBridgeRavineDepthMetres - 0.5f);
                SaveConfigLater();
            }
            if (DrawButton(ui, "br_det_rav_on", $"Rav >={s.AutoBridgeRavineDepthMetres:0.#}m", col2X + stepW + gap, curY, rValW, btnH, u, true))
            {
                s.AutoBridgeRavines = false;
                SaveConfigLater();
            }
            ui.Tooltip("Click to disable ravine auto-bridging. Use -/+ to set trigger drop height.");
            if (DrawButton(ui, "br_det_rav_inc", "+", col2X + stepW + gap + rValW + gap, curY, stepW, btnH, u, false, enabled: s.AutoBridgeRavineDepthMetres < 12f))
            {
                s.AutoBridgeRavineDepthMetres = MathF.Min(12f, s.AutoBridgeRavineDepthMetres + 0.5f);
                SaveConfigLater();
            }
        }
    }

    private void DrawBoxMaterialPicker(UiDraw ui, PlannerClientConfig s, RoadProfile profile, float x, float y, float w, float h, float u, bool creative, DetailsKind kind)
    {
        var isCanal = kind == DetailsKind.Canal;
        var isBridge = kind == DetailsKind.Bridge;
        var right = x + w;
        var curY = y;
        var gap = 0.006f * u;
        var btnH = 0.028f * u;

        var box = profile.Boxes[_selectedBoxIdx];
        var primaryIdx = profile.PrimaryRoadIndex();
        ui.DrawText(UiLayer.Window, x, curY, $"BOX MATERIAL: {box.Name.ToUpperInvariant()}", Gold, 0.015f * u, w - 0.10f * u);

        if (!box.IsFluidOrAir && (isCanal || isBridge || _selectedBoxIdx != primaryIdx) && box.MaterialId != 0)
        {
            var resetW = 0.095f * u;
            var resetLabel = isCanal || isBridge ? "Use Default" : "Match Road";
            if (DrawButton(ui, "box_match_road", resetLabel, right - resetW, curY - 0.003f * u, resetW, 0.023f * u, u, false))
            {
                profile.Boxes[_selectedBoxIdx] = box with { MaterialId = 0 };
                ApplyProfileChange(s, profile, immediatePreview: true, kind: kind);
            }
        }
        curY += 0.024f * u;

        // Current selected box material readout card.
        var cardH = 0.044f * u;
        ui.DrawRect(UiLayer.Window, x, curY, right, curY + cardH, CardBg, 0.005f * u, 0);
        ui.DrawRect(UiLayer.Window, x, curY, right, curY + cardH, GoldSoft, 0.005f * u, 1f);

        var iconSz = 0.030f * u;
        var dims = $"{box.WidthMetres:0.#}m × {box.HeightMetres:0.#}m · Y {box.MinY * 0.5f:+0.#;-0.#;0}..{box.MaxY * 0.5f:+0.#;-0.#;0}m";

        if (box.IsFluidOrAir)
        {
            var swX0 = x + 8;
            var swY0 = curY + (cardH - iconSz) / 2f;
            ui.DrawRect(UiLayer.Window, swX0, swY0, swX0 + iconSz, swY0 + iconSz, BoxKindColor(box.Kind), 3f, 0);
            if (box.Kind == RoadBoxKind.Water)
                ui.DrawRect(UiLayer.Window, swX0, swY0, swX0 + iconSz, swY0 + 3f, ZoneWaterTop, 1f, 0);
            ui.DrawRect(UiLayer.Window, swX0, swY0, swX0 + iconSz, swY0 + iconSz, GoldSoft, 3f, 1f);

            var fluidLabel = box.Kind == RoadBoxKind.Water ? "Simulated Water (Free)" : "Excavated Air Void (Free)";
            ui.DrawText(UiLayer.Window, x + iconSz + 16, curY + 0.005f * u, dims, Gold, 0.0132f * u, w - iconSz - 24);
            ui.DrawText(UiLayer.Window, x + iconSz + 16, curY + 0.022f * u, fluidLabel, box.Kind == RoadBoxKind.Water ? AccentBlue : Soft, 0.0155f * u, w - iconSz - 24);
            curY += cardH + 0.012f * u;

            var noteH = 0.135f * u;
            ui.DrawRect(UiLayer.Window, x, curY, right, curY + noteH, CardBg, 0.005f * u, 0);
            ui.DrawRect(UiLayer.Window, x, curY, right, curY + noteH, GoldSoft, 0.005f * u, 1f);
            var note = box.Kind == RoadBoxKind.Water
                ? "Water boxes excavate the channel and pour real simulated Enshrouded water at no block cost.\n\nSelect a Quay Wall, Coping, Walkway, or Canal Bed box to change its building material. Stone and masonry blocks keep water sealed."
                : "Carve boxes hollow out terrain or overhead rock to open air at no block cost.\n\nSelect any solid wall, coping, walkway, or bed box to choose its building material.";
            ui.DrawText(UiLayer.Window, x + 12, curY + 12, note, Soft, 0.0155f * u, w - 24);
            return;
        }

        var effMat = profile.EffectiveMaterial(box);
        var effItem = FindMaterialItemId(effMat);
        var effName = effItem != 0 ? Items.DisplayName(new ItemId(effItem)) ?? $"Material {effMat}" : "None selected";
        var subLabel = (isCanal || isBridge || _selectedBoxIdx != primaryIdx) && box.MaterialId == 0
            ? $"Default: {effName}"
            : effName;

        if (effItem != 0 && Ui.ItemImage(new ItemId(effItem)) is { } curIcon)
        {
            Place(ui, x + 8, curY + (cardH - iconSz) / 2f);
            ui.ImageTrimmed(curIcon, iconSz, iconSz);
        }
        ui.DrawText(UiLayer.Window, x + iconSz + 16, curY + 0.005f * u, dims, Gold, 0.0132f * u, w - iconSz - 24);
        ui.DrawText(UiLayer.Window, x + iconSz + 16, curY + 0.022f * u, subLabel, White, 0.0155f * u, w - iconSz - 24);
        curY += cardH + 0.008f * u;

        // 4 material filter tabs: Roads | Blocks | Terrain | All
        DrawMaterialFilterRow(ui, "det_tab", x, curY, w, btnH * 0.88f, gap, u);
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
            profile.Boxes[_selectedBoxIdx] = profile.Boxes[_selectedBoxIdx] with { MaterialId = picked.MaterialId };
            ApplyProfileChange(s, profile, immediatePreview: true, kind: kind);
            var label = Items.DisplayName(new ItemId(picked.ItemId)) ?? $"Material {picked.MaterialId}";
            log.Info($"selected box '{box.Name}' material: {picked.MaterialId} ({label})");
        });
    }

    private void DrawCutawayCard(UiDraw ui, PlannerClientConfig s, RoadProfile p, float x, float y, float w, float h, float u, DetailsKind kind)
    {
        var right = x + w;
        var bottom = y + h;
        ui.DrawRect(UiLayer.Window, x, y, right, bottom, CutawayBg, 0.006f * u, 0);
        ui.DrawRect(UiLayer.Window, x, y, right, bottom, GoldSoft, 0.006f * u, 1.2f);

        var pad = 0.012f * u;
        var headerY = y + pad;
        var cutTitle = kind == DetailsKind.Canal ? "CANAL CROSS-SECTION" : kind == DetailsKind.Bridge ? "BRIDGE CROSS-SECTION" : "CROSS-SECTION EDITOR";
        ui.DrawText(UiLayer.Window, x + pad, headerY + 0.002f * u, cutTitle, Gold, 0.015f * u);
        var hdrW = ui.MeasureText(cutTitle, 0.015f * u).Width;
        if (kind != DetailsKind.Bridge)
            ui.DrawText(UiLayer.Window, x + pad + hdrW + 0.012f * u, headerY + 0.003f * u,
                "Drag box to move · Edges to resize · Corners to scale (0.5 m grid)", Soft, 0.0138f * u);

        // Zoom & Fit buttons on top-right of cutaway card.
        var zBtnH = 0.023f * u;
        var zBtnW = 0.026f * u;
        var zGap = 0.004f * u;
        var fitW = 0.038f * u;
        var zRight = right - pad;
        if (DrawButton(ui, "cut_fit", "Fit", zRight - fitW, headerY - 1f, fitW, zBtnH, u, false))
        {
            _cutZoom = 1f;
            _cutPanX = 0f;
            _cutPanY = 0f;
        }
        if (DrawButton(ui, "cut_zin", "+", zRight - fitW - zGap - zBtnW, headerY - 1f, zBtnW, zBtnH, u, false))
            _cutZoom = Math.Clamp(_cutZoom * 1.25f, 0.55f, 2.4f);
        if (DrawButton(ui, "cut_zout", "-", zRight - fitW - 2 * (zGap + zBtnW), headerY - 1f, zBtnW, zBtnH, u, false))
            _cutZoom = Math.Clamp(_cutZoom / 1.25f, 0.55f, 2.4f);

        var totalText = $"Total: {p.TotalWidthMetres:0.#} m";
        var ttw = ui.MeasureText(totalText, 0.0145f * u).Width;
        ui.DrawText(UiLayer.Window, zRight - fitW - 2 * (zGap + zBtnW) - ttw - 0.014f * u, headerY + 0.002f * u, totalText, White, 0.0145f * u);

        // Cutaway blueprint canvas bounds.
        var canvasX0 = x + pad + 0.044f * u;
        var canvasX1 = right - pad;
        var canvasY0 = headerY + zBtnH + 0.008f * u;
        var canvasY1 = bottom - pad - 0.022f * u;
        var canvasW = Math.Max(80f, canvasX1 - canvasX0);
        var canvasH = Math.Max(60f, canvasY1 - canvasY0);

        // Compute dynamic auto-fit cell scale based on all boxes (with room to drag higher/wider).
        var maxHalfX = MathF.Max(10f, p.MaxOuterCells + 3.5f);
        var maxYCell = 6;
        var minYCell = -4;
        foreach (var b in p.Boxes)
        {
            if (b.MaxY + 2 > maxYCell) maxYCell = b.MaxY + 2;
            if (b.MinY - 2 < minYCell) minYCell = b.MinY - 2;
        }
        var spanYCells = Math.Max(10, maxYCell - minYCell);
        var baseCellPx = MathF.Min(canvasW / (2f * maxHalfX), canvasH / spanYCells);
        var cellPx = Math.Clamp(baseCellPx * _cutZoom, 10f, 0.056f * u);

        // Mouse wheel zooms cutaway and right/middle-drag pans around the cutaway canvas.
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

        var centerX = canvasX0 + canvasW * 0.5f + _cutPanX * cellPx;
        var midCellY = (maxYCell + minYCell) * 0.5f;
        var baseGroundY = canvasY0 + canvasH * 0.5f + midCellY * cellPx;
        baseGroundY = Math.Clamp(baseGroundY, canvasY0 + 3f * cellPx, canvasY1 - 1.5f * cellPx);
        var groundY = baseGroundY - _cutPanY * cellPx;

        float CellToX(float cx) => centerX + cx * cellPx;
        float CellToY(float cy) => groundY - cy * cellPx;
        int ScreenToCellX(float sx) => (int)MathF.Round((sx - centerX) / cellPx);
        int ScreenToCellY(float sy) => (int)MathF.Round((groundY - sy) / cellPx);

        // 1. Draw translucent ground reference zone below Y = 0 and crisp 0.5 m blueprint grid.
        var clampedGroundY = Math.Clamp(groundY, canvasY0, canvasY1);
        if (clampedGroundY < canvasY1)
            ui.DrawRect(UiLayer.Window, canvasX0, clampedGroundY, canvasX1, canvasY1, GroundFill, 0, 0);
        if (groundY >= canvasY0 && groundY <= canvasY1)
            ui.DrawRect(UiLayer.Window, canvasX0, groundY - 1f, canvasX1, groundY + 1.5f, GroundGrass, 0, 0);

        // Horizontal grid lines + left elevation ruler.
        var firstGy = (int)MathF.Floor((groundY - canvasY1) / cellPx);
        var lastGy = (int)MathF.Ceiling((groundY - canvasY0) / cellPx);
        for (var cy = firstGy; cy <= lastGy; cy++)
        {
            var sy = CellToY(cy);
            if (sy < canvasY0 || sy > canvasY1) continue;
            var major = (cy & 1) == 0;
            if (cy != 0)
                ui.DrawRect(UiLayer.Window, canvasX0, sy, canvasX1, sy + 1f, major ? CutawayGridMajor : CutawayGrid, 0, 0);
            if (major && (cellPx >= 15f || cy % 2 == 0))
            {
                var elevM = cy * 0.5f;
                var lbl = elevM > 0 ? $"+{elevM:0}m" : $"{elevM:0}m";
                var (lw, lh) = ui.MeasureText(lbl, 0.012f * u);
                ui.DrawText(UiLayer.Window, canvasX0 - lw - 6f, sy - lh / 2f, lbl, cy == 0 ? GroundGrass : Soft, 0.012f * u);
            }
        }

        // Vertical grid lines + bottom distance ruler.
        var firstGx = (int)MathF.Floor((canvasX0 - centerX) / cellPx);
        var lastGx = (int)MathF.Ceiling((canvasX1 - centerX) / cellPx);
        for (var cx = firstGx; cx <= lastGx; cx++)
        {
            var sx = CellToX(cx);
            if (sx < canvasX0 || sx > canvasX1) continue;
            var major = (cx & 1) == 0;
            ui.DrawRect(UiLayer.Window, sx, canvasY0, sx + 1f, canvasY1,
                cx == 0 ? GoldSoft : major ? CutawayGridMajor : CutawayGrid, 0, 0);
            if (cx % 4 == 0)
            {
                var distM = cx * 0.5f;
                var lbl = cx == 0 ? "0" : $"{distM:+0;-0}m";
                var lw = ui.MeasureText(lbl, 0.0115f * u).Width;
                ui.DrawText(UiLayer.Window, sx - lw / 2f, canvasY1 + 3f, lbl, cx == 0 ? Gold : Soft, 0.0115f * u);
            }
        }

        // 2. Build rendered box list (primary + mirrored twins) and run hover/drag hit-testing.
        var leftDown = ui.ButtonHeld(UiMouseButton.Left);
        var leftJustPressed = leftDown && !_leftButtonWasDown;
        var leftJustReleased = !leftDown && _leftButtonWasDown;

        // Handle active drag updates BEFORE drawing so boxes follow the cursor with zero lag.
        if (_cutDragMode != CutDragMode.None && _cutDragBoxIdx >= 0 && _cutDragBoxIdx < p.Boxes.Count && _cutDragOriginBox is { } orig)
        {
            if (leftDown && ptr is { } mp)
            {
                var curCx = ScreenToCellX(mp.X);
                var curCy = ScreenToCellY(mp.Y);
                var dx = curCx - _cutDragStartCellX;
                var dy = curCy - _cutDragStartCellY;
                var updated = ApplyCutawayDrag(orig, _cutDragMode, _cutDragMirroredSide, dx, dy);
                if (updated != p.Boxes[_cutDragBoxIdx])
                {
                    p.Boxes[_cutDragBoxIdx] = updated;
                    ApplyProfileChange(s, p, immediatePreview: false, kind: kind);
                }
            }
            if (leftJustReleased || !leftDown)
            {
                CancelCutawayDrag();
                OnPlanEdited(immediatePreview: true);
            }
        }

        // Precompute screen rectangles for every box (and its distinct mirror twin).
        var rects = new List<(int BoxIdx, bool IsMirror, float X0, float Y0, float X1, float Y1)>(p.Boxes.Count * 2);
        for (var i = 0; i < p.Boxes.Count; i++)
        {
            var b = p.Boxes[i];
            rects.Add((i, false, CellToX(b.MinX), CellToY(b.MaxY), CellToX(b.MaxX), CellToY(b.MinY)));
            if (b.HasDistinctMirror)
                rects.Add((i, true, CellToX(-b.MaxX), CellToY(b.MaxY), CellToX(-b.MinX), CellToY(b.MinY)));
        }

        // Hit-test pointer against selected box handles first, then any box edge/corner/body (topmost first).
        var hoverBoxIdx = -1;
        var hoverMirror = false;
        var hoverMode = CutDragMode.None;
        if (_cutDragMode == CutDragMode.None && !_cutPanning && ptr is { } hp && overCanvas)
        {
            // Check selected box edges/corners first so overlapping boxes never steal resize handles.
            for (var ri = rects.Count - 1; ri >= 0; ri--)
            {
                var rc = rects[ri];
                if (rc.BoxIdx != _selectedBoxIdx) continue;
                var mode = HitTestBox(hp, rc.X0, rc.Y0, rc.X1, rc.Y1, edgesAndCornersOnly: true);
                if (mode != CutDragMode.None)
                {
                    hoverBoxIdx = rc.BoxIdx;
                    hoverMirror = rc.IsMirror;
                    hoverMode = mode;
                    break;
                }
            }

            // Otherwise check topmost box (corners -> edges -> body).
            if (hoverMode == CutDragMode.None)
            {
                for (var ri = rects.Count - 1; ri >= 0; ri--)
                {
                    var rc = rects[ri];
                    var mode = HitTestBox(hp, rc.X0, rc.Y0, rc.X1, rc.Y1, edgesAndCornersOnly: false);
                    if (mode != CutDragMode.None)
                    {
                        hoverBoxIdx = rc.BoxIdx;
                        hoverMirror = rc.IsMirror;
                        hoverMode = mode;
                        break;
                    }
                }
            }

            if (leftJustPressed && hoverBoxIdx >= 0)
            {
                _selectedBoxIdx = hoverBoxIdx;
                _cutDragBoxIdx = hoverBoxIdx;
                _cutDragMirroredSide = hoverMirror;
                _cutDragMode = hoverMode;
                _cutDragStartCellX = ScreenToCellX(hp.X);
                _cutDragStartCellY = ScreenToCellY(hp.Y);
                _cutDragOriginBox = p.Boxes[hoverBoxIdx];
            }
        }

        // 3. Draw fill-to-ground support shadows first so floating vs grounded is unmistakable.
        foreach (var rc in rects)
        {
            var b = p.Boxes[rc.BoxIdx];
            if (!b.FillToGround || b.IsFluidOrAir) continue;
            var fillTop = Math.Clamp(rc.Y1, canvasY0, canvasY1);
            var fillBot = Math.Min(canvasY1, Math.Max(groundY, rc.Y1 + cellPx * 1.4f));
            var fx0 = Math.Clamp(rc.X0, canvasX0, canvasX1);
            var fx1 = Math.Clamp(rc.X1, canvasX0, canvasX1);
            if (fx1 - fx0 > 1f && fillBot - fillTop > 1f)
            {
                ui.DrawRect(UiLayer.Window, fx0, fillTop, fx1, fillBot, new Color(110, 120, 140, 58), 0, 0);
                // Vertical pillar hatch lines showing downward embankment fill.
                for (var hx = fx0 + cellPx * 0.5f; hx < fx1 - 2f; hx += cellPx)
                    ui.DrawRect(UiLayer.Window, hx, fillTop + 2f, hx + 1.2f, fillBot - 2f, new Color(180, 192, 210, 52), 0, 0);
            }
        }

        // 4. Draw every cross-section box (and mirrored twin).
        foreach (var rc in rects)
        {
            var b = p.Boxes[rc.BoxIdx];
            var selected = rc.BoxIdx == _selectedBoxIdx;
            var hovered = rc.BoxIdx == hoverBoxIdx && _cutDragMode == CutDragMode.None;
            var dragging = rc.BoxIdx == _cutDragBoxIdx && _cutDragMode != CutDragMode.None;

            var bx0 = Math.Clamp(rc.X0, canvasX0, canvasX1);
            var bx1 = Math.Clamp(rc.X1, canvasX0, canvasX1);
            var by0 = Math.Clamp(rc.Y0, canvasY0, canvasY1);
            var by1 = Math.Clamp(rc.Y1, canvasY0, canvasY1);
            if (bx1 - bx0 < 2f || by1 - by0 < 2f) continue;

            var baseFill = BoxKindColor(b.Kind);
            var fill = rc.IsMirror
                ? new Color(baseFill.R, baseFill.G, baseFill.B, (byte)(baseFill.A * 0.78f))
                : baseFill;
            if (hovered || dragging)
                fill = new Color((byte)Math.Min(255, fill.R + 24), (byte)Math.Min(255, fill.G + 24), (byte)Math.Min(255, fill.B + 24), fill.A);

            ui.DrawRect(UiLayer.Window, bx0, by0, bx1, by1, fill, 2f, 0);

            // Subtle masonry stripes on foundations & walls, surface shimmer on water.
            if (b.Kind is RoadBoxKind.Foundation or RoadBoxKind.Wall)
            {
                var stripe = new Color(16, 20, 28, 95);
                for (var ly = by0 + cellPx * 0.5f; ly < by1 - 2f; ly += cellPx * 0.5f)
                    ui.DrawRect(UiLayer.Window, bx0 + 2f, ly, bx1 - 2f, ly + 1f, stripe, 0, 0);
            }
            else if (b.Kind == RoadBoxKind.Water)
            {
                ui.DrawRect(UiLayer.Window, bx0 + 1f, by0, bx1 - 1f, Math.Min(by1, by0 + 3f), ZoneWaterTop, 1f, 0);
                var wave = new Color(172, 238, 255, 72);
                for (var ly = by0 + cellPx * 0.65f; ly < by1 - 3f; ly += cellPx * 0.65f)
                    ui.DrawRect(UiLayer.Window, bx0 + 5f, ly, bx1 - 5f, ly + 1.2f, wave, 0, 0);
            }
            else if (b.Kind == RoadBoxKind.Carve)
            {
                var inner = new Color(140, 152, 174, 85);
                if (bx1 - bx0 > 8f && by1 - by0 > 8f)
                    ui.DrawRect(UiLayer.Window, bx0 + 3f, by0 + 3f, bx1 - 3f, by1 - 3f, inner, 1f, 1f);
            }

            var borderCol = selected || dragging ? Gold : hovered ? White : b.Kind == RoadBoxKind.Water ? ZoneWaterTop : new Color(255, 255, 255, 110);
            var borderW = selected || dragging ? 2.4f : hovered ? 1.8f : 1.1f;
            ui.DrawRect(UiLayer.Window, bx0, by0, bx1, by1, borderCol, 2f, borderW);

            // Label & material icon inside box when large enough.
            var bw = bx1 - bx0;
            var bh = by1 - by0;
            var effMat = b.IsFluidOrAir ? (byte)0 : p.EffectiveMaterial(b);
            var itemId = b.IsFluidOrAir ? 0u : FindMaterialItemId(effMat);
            var showIcon = !rc.IsMirror && itemId != 0 && bw >= 22f && bh >= 18f;
            var iconSz = Math.Min(bh - 6f, Math.Min(bw - 6f, 0.022f * u));
            var lsz = 0.0125f * u;
            var labelText = rc.IsMirror ? $"{b.Name} (M)" : b.Name;
            var (lw, lh) = ui.MeasureText(labelText, lsz);

            if (showIcon && bw >= iconSz + lw + 12f && Ui.ItemImage(new ItemId(itemId)) is { } bIcon)
            {
                var contentW = iconSz + 4f + lw;
                var sx = (bx0 + bx1 - contentW) / 2f;
                Place(ui, sx, (by0 + by1 - iconSz) / 2f);
                ui.ImageTrimmed(bIcon, iconSz, iconSz);
                ui.DrawText(UiLayer.Window, sx + iconSz + 4f, (by0 + by1 - lh) / 2f, labelText, White, lsz);
            }
            else if (bw >= lw + 8f && bh >= lh + 4f)
            {
                ui.DrawText(UiLayer.Window, (bx0 + bx1 - lw) / 2f, (by0 + by1 - lh) / 2f, labelText, White, lsz);
            }
            else if (showIcon && Ui.ItemImage(new ItemId(itemId)) is { } smallIcon)
            {
                Place(ui, (bx0 + bx1 - iconSz) / 2f, (by0 + by1 - iconSz) / 2f);
                ui.ImageTrimmed(smallIcon, iconSz, iconSz);
            }

            // Draw crisp resize/scale handles on the selected box!
            if (selected)
            {
                var activeEdge = dragging ? _cutDragMode : (hovered && hoverMirror == rc.IsMirror ? hoverMode : CutDragMode.None);
                DrawSelectionHandles(ui, bx0, by0, bx1, by1, activeEdge);
            }
        }

        // 5. Floating live drag/hover badge inside the cutaway.
        var activeMode = _cutDragMode != CutDragMode.None ? _cutDragMode : hoverMode;
        var activeIdx = _cutDragMode != CutDragMode.None ? _cutDragBoxIdx : hoverBoxIdx;
        if (activeMode != CutDragMode.None && activeIdx >= 0 && activeIdx < p.Boxes.Count && ptr is { } tp)
        {
            var ab = p.Boxes[activeIdx];
            var verb = activeMode switch
            {
                CutDragMode.Move => "Move",
                CutDragMode.ResizeLeft or CutDragMode.ResizeRight or CutDragMode.ResizeTop or CutDragMode.ResizeBottom => "Resize",
                _ => "Scale",
            };
            var tagSuffix = ab.Kind == RoadBoxKind.Water ? " · Free Water"
                : ab.Kind == RoadBoxKind.Carve ? " · Carve Void"
                : ab.FillToGround ? "" : " · Floating";
            var tag = $"{ab.Name} ({verb}) · {ab.WidthMetres:0.#}×{ab.HeightMetres:0.#}m · Y {ab.MinY * 0.5f:+0.#;-0.#;0}..{ab.MaxY * 0.5f:+0.#;-0.#;0}m{tagSuffix}";
            DrawFloatingTag(ui, tp.X, tp.Y, tag, _cutDragMode != CutDragMode.None ? Gold : AccentBlue, canvasX0, canvasY0, canvasX1, canvasY1, u);
        }
    }

    private static CutDragMode HitTestBox(Vector2 p, float x0, float y0, float x1, float y1, bool edgesAndCornersOnly)
    {
        const float cornerR = 8f;
        const float edgeR = 6f;

        if (MathF.Abs(p.X - x0) <= cornerR && MathF.Abs(p.Y - y0) <= cornerR) return CutDragMode.ScaleTL;
        if (MathF.Abs(p.X - x1) <= cornerR && MathF.Abs(p.Y - y0) <= cornerR) return CutDragMode.ScaleTR;
        if (MathF.Abs(p.X - x0) <= cornerR && MathF.Abs(p.Y - y1) <= cornerR) return CutDragMode.ScaleBL;
        if (MathF.Abs(p.X - x1) <= cornerR && MathF.Abs(p.Y - y1) <= cornerR) return CutDragMode.ScaleBR;

        var inX = p.X >= x0 - edgeR && p.X <= x1 + edgeR;
        var inY = p.Y >= y0 - edgeR && p.Y <= y1 + edgeR;
        if (inY && MathF.Abs(p.X - x0) <= edgeR) return CutDragMode.ResizeLeft;
        if (inY && MathF.Abs(p.X - x1) <= edgeR) return CutDragMode.ResizeRight;
        if (inX && MathF.Abs(p.Y - y0) <= edgeR) return CutDragMode.ResizeTop;
        if (inX && MathF.Abs(p.Y - y1) <= edgeR) return CutDragMode.ResizeBottom;

        if (!edgesAndCornersOnly && p.X >= x0 && p.X <= x1 && p.Y >= y0 && p.Y <= y1)
            return CutDragMode.Move;

        return CutDragMode.None;
    }

    private static void DrawSelectionHandles(UiDraw ui, float x0, float y0, float x1, float y1, CutDragMode active)
    {
        // Highlight hovered/dragged edge line cleanly.
        if (active == CutDragMode.ResizeLeft) ui.DrawRect(UiLayer.Window, x0 - 2f, y0, x0 + 2f, y1, AccentBlue, 0, 0);
        if (active == CutDragMode.ResizeRight) ui.DrawRect(UiLayer.Window, x1 - 2f, y0, x1 + 2f, y1, AccentBlue, 0, 0);
        if (active == CutDragMode.ResizeTop) ui.DrawRect(UiLayer.Window, x0, y0 - 2f, x1, y0 + 2f, AccentBlue, 0, 0);
        if (active == CutDragMode.ResizeBottom) ui.DrawRect(UiLayer.Window, x0, y1 - 2f, x1, y1 + 2f, AccentBlue, 0, 0);

        // 4 corner scale handles.
        void Handle(float hx, float hy, bool hi)
        {
            var r = hi ? 5.2f : 3.8f;
            ui.DrawRect(UiLayer.Window, hx - r - 1f, hy - r - 1f, hx + r + 1f, hy + r + 1f, new Color(0, 0, 0, 220), 1f, 0);
            ui.DrawRect(UiLayer.Window, hx - r, hy - r, hx + r, hy + r, hi ? AccentBlue : Gold, 1f, 0);
        }

        Handle(x0, y0, active == CutDragMode.ScaleTL);
        Handle(x1, y0, active == CutDragMode.ScaleTR);
        Handle(x0, y1, active == CutDragMode.ScaleBL);
        Handle(x1, y1, active == CutDragMode.ScaleBR);

        // 4 edge midpoint ticks when edge is wide enough.
        if (x1 - x0 >= 22f)
        {
            var mx = (x0 + x1) * 0.5f;
            ui.DrawRect(UiLayer.Window, mx - 4f, y0 - 2f, mx + 4f, y0 + 2f, active == CutDragMode.ResizeTop ? AccentBlue : White, 1f, 0);
            ui.DrawRect(UiLayer.Window, mx - 4f, y1 - 2f, mx + 4f, y1 + 2f, active == CutDragMode.ResizeBottom ? AccentBlue : White, 1f, 0);
        }
        if (y1 - y0 >= 22f)
        {
            var my = (y0 + y1) * 0.5f;
            ui.DrawRect(UiLayer.Window, x0 - 2f, my - 4f, x0 + 2f, my + 4f, active == CutDragMode.ResizeLeft ? AccentBlue : White, 1f, 0);
            ui.DrawRect(UiLayer.Window, x1 - 2f, my - 4f, x1 + 2f, my + 4f, active == CutDragMode.ResizeRight ? AccentBlue : White, 1f, 0);
        }
    }

    private static CrossSectionBox ApplyCutawayDrag(CrossSectionBox orig, CutDragMode mode, bool mirroredSide, int dx, int dy)
    {
        var effDx = mirroredSide ? -dx : dx;
        var effMode = mirroredSide
            ? mode switch
            {
                CutDragMode.ResizeLeft => CutDragMode.ResizeRight,
                CutDragMode.ResizeRight => CutDragMode.ResizeLeft,
                CutDragMode.ScaleTL => CutDragMode.ScaleTR,
                CutDragMode.ScaleTR => CutDragMode.ScaleTL,
                CutDragMode.ScaleBL => CutDragMode.ScaleBR,
                CutDragMode.ScaleBR => CutDragMode.ScaleBL,
                _ => mode,
            }
            : mode;

        int x0 = orig.MinX, x1 = orig.MaxX, y0 = orig.MinY, y1 = orig.MaxY;
        var centeredSymmetric = orig.Mirror && orig.MinX == -orig.MaxX;

        switch (effMode)
        {
            case CutDragMode.Move:
            {
                var w = orig.MaxX - orig.MinX;
                var h = orig.MaxY - orig.MinY;
                x0 = Math.Clamp(orig.MinX + effDx, CrossSectionBox.MinCoordX, CrossSectionBox.MaxCoordX - w);
                x1 = x0 + w;
                y0 = Math.Clamp(orig.MinY + dy, CrossSectionBox.MinCoordY, CrossSectionBox.MaxCoordY - h);
                y1 = y0 + h;
                break;
            }
            case CutDragMode.ResizeLeft:
                x0 = Math.Clamp(orig.MinX + effDx, CrossSectionBox.MinCoordX, x1 - 1);
                if (centeredSymmetric) x1 = Math.Clamp(-x0, 1, CrossSectionBox.MaxCoordX);
                break;
            case CutDragMode.ResizeRight:
                x1 = Math.Clamp(orig.MaxX + effDx, x0 + 1, CrossSectionBox.MaxCoordX);
                if (centeredSymmetric) x0 = Math.Clamp(-x1, CrossSectionBox.MinCoordX, -1);
                break;
            case CutDragMode.ResizeTop:
                y1 = Math.Clamp(orig.MaxY + dy, y0 + 1, CrossSectionBox.MaxCoordY);
                break;
            case CutDragMode.ResizeBottom:
                y0 = Math.Clamp(orig.MinY + dy, CrossSectionBox.MinCoordY, y1 - 1);
                break;
            case CutDragMode.ScaleTL:
                x0 = Math.Clamp(orig.MinX + effDx, CrossSectionBox.MinCoordX, x1 - 1);
                if (centeredSymmetric) x1 = Math.Clamp(-x0, 1, CrossSectionBox.MaxCoordX);
                y1 = Math.Clamp(orig.MaxY + dy, y0 + 1, CrossSectionBox.MaxCoordY);
                break;
            case CutDragMode.ScaleTR:
                x1 = Math.Clamp(orig.MaxX + effDx, x0 + 1, CrossSectionBox.MaxCoordX);
                if (centeredSymmetric) x0 = Math.Clamp(-x1, CrossSectionBox.MinCoordX, -1);
                y1 = Math.Clamp(orig.MaxY + dy, y0 + 1, CrossSectionBox.MaxCoordY);
                break;
            case CutDragMode.ScaleBL:
                x0 = Math.Clamp(orig.MinX + effDx, CrossSectionBox.MinCoordX, x1 - 1);
                if (centeredSymmetric) x1 = Math.Clamp(-x0, 1, CrossSectionBox.MaxCoordX);
                y0 = Math.Clamp(orig.MinY + dy, CrossSectionBox.MinCoordY, y1 - 1);
                break;
            case CutDragMode.ScaleBR:
                x1 = Math.Clamp(orig.MaxX + effDx, x0 + 1, CrossSectionBox.MaxCoordX);
                if (centeredSymmetric) x0 = Math.Clamp(-x1, CrossSectionBox.MinCoordX, -1);
                y0 = Math.Clamp(orig.MinY + dy, CrossSectionBox.MinCoordY, y1 - 1);
                break;
        }

        return (orig with { MinX = x0, MaxX = x1, MinY = y0, MaxY = y1 }).Clamped();
    }

    private void DrawSelectedBoxControlsCard(UiDraw ui, PlannerClientConfig s, RoadProfile p, float x, float y, float w, float h, float u, DetailsKind kind)
    {
        var isCanal = kind == DetailsKind.Canal;
        var isBridge = kind == DetailsKind.Bridge;
        var right = x + w;
        ui.DrawRect(UiLayer.Window, x, y, right, y + h, CardBg, 0.006f * u, 0);
        ui.DrawRect(UiLayer.Window, x, y, right, y + h, GoldSoft, 0.006f * u, 1f);

        var pad = 0.011f * u;
        var ix = x + pad;
        var iw = w - 2 * pad;
        var curY = y + pad;
        var gap = 0.005f * u;
        var btnH = 0.026f * u;

        ui.DrawText(UiLayer.Window, ix, curY, "ADD BOX", Gold, 0.014f * u);
        var slopeHint = isCanal
            ? "Flat waterline · keeps water level"
            : isBridge
                ? "Floating span · pairs cleanly over canals"
                : p.HasDetails ? "Detailed roads use Graded Slope" : "Plain road";
        var shw = ui.MeasureText(slopeHint, 0.013f * u).Width;
        ui.DrawText(UiLayer.Window, ix + iw - shw, curY, slopeHint, isCanal || isBridge ? AccentBlue : Soft, 0.013f * u);
        curY += 0.020f * u;

        if (isCanal)
        {
            var halfW = (iw - gap) / 2f;
            if (DrawButton(ui, "canal_seal_on", "Sealed Ends", ix, curY, halfW, btnH, u, p.SealEnds))
            {
                if (!p.SealEnds)
                {
                    var next = new RoadProfile(p.FallbackMaterial, p.Boxes, levelElevation: true, sealEnds: true);
                    ApplyProfileChange(s, next, immediatePreview: true, presetName: null, kind: DetailsKind.Canal);
                }
            }
            ui.Tooltip("Wraps quay walls around canal ends so water stays sealed inside a closed basin.");
            if (DrawButton(ui, "canal_seal_off", "Open Ends", ix + halfW + gap, curY, halfW, btnH, u, !p.SealEnds))
            {
                if (p.SealEnds)
                {
                    var next = new RoadProfile(p.FallbackMaterial, p.Boxes, levelElevation: true, sealEnds: false);
                    ApplyProfileChange(s, next, immediatePreview: true, presetName: null, kind: DetailsKind.Canal);
                }
            }
            ui.Tooltip("Leaves canal ends open flat to connect cleanly into lakes, rivers, or existing canals.");
            curY += btnH + 0.008f * u;
        }
        else if (!isBridge)
        {
            // Grade mode lives here in Road Details (kept off the Map tab to avoid clutter).
            var effectiveHug = s.HugTerrain && !p.HasDetails;
            var gradeW = (iw - gap) / 2f;
            if (DrawIconButton(ui, "det_grade_smooth", _icons.GradedSlope, "Graded Slope", ix, curY, gradeW, btnH, u, !effectiveHug))
            {
                if (s.HugTerrain)
                {
                    s.HugTerrain = false;
                    SaveConfigLater();
                    OnPlanEdited(immediatePreview: true);
                }
            }
            if (DrawIconButton(ui, "det_grade_hug", _icons.HugTerrain, "Hug Terrain", ix + gradeW + gap, curY, gradeW, btnH, u, effectiveHug, enabled: !p.HasDetails))
            {
                if (!s.HugTerrain)
                {
                    s.HugTerrain = true;
                    SaveConfigLater();
                    OnPlanEdited(immediatePreview: true);
                }
            }
            if (p.HasDetails)
                ui.Tooltip("Detailed roads (multi-box or floating) always use Graded Slope.");
            curY += btnH + 0.008f * u;
        }

        // Quick-add buttons for common road / canal / bridge elements.
        var canAdd = p.Boxes.Count < RoadProfile.MaxBoxes;
        (string Label, RoadBoxKind Kind)[] addKinds = isCanal
            ? [
                ("+ Water", RoadBoxKind.Water),
                ("+ Carve", RoadBoxKind.Carve),
                ("+ Quay", RoadBoxKind.Wall),
                ("+ Coping", RoadBoxKind.Curb),
                ("+ Walk", RoadBoxKind.Sidewalk),
                ("+ Bed", RoadBoxKind.Foundation),
            ]
            : isBridge
                ? [
                    ("+ Deck", RoadBoxKind.Roadway),
                    ("+ Beam", RoadBoxKind.Foundation),
                    ("+ Curb", RoadBoxKind.Curb),
                    ("+ Walk", RoadBoxKind.Sidewalk),
                    ("+ Parapet", RoadBoxKind.Wall),
                    ("+ Median", RoadBoxKind.Median),
                ]
                : [
                    ("+ Road", RoadBoxKind.Roadway),
                    ("+ Curb", RoadBoxKind.Curb),
                    ("+ Walk", RoadBoxKind.Sidewalk),
                    ("+ Median", RoadBoxKind.Median),
                    ("+ Wall", RoadBoxKind.Wall),
                    ("+ Found.", RoadBoxKind.Foundation),
                ];
        var addW = (iw - (addKinds.Length - 1) * gap) / addKinds.Length;
        for (var i = 0; i < addKinds.Length; i++)
        {
            var (lbl, bKind) = addKinds[i];
            if (DrawButton(ui, $"add_box_{i}", lbl, ix + i * (addW + gap), curY, addW, btnH, u, false, enabled: canAdd))
            {
                var created = isCanal ? CreateDefaultCanalBox(p, bKind) : isBridge ? CreateDefaultBridgeBox(p, bKind) : CreateDefaultBox(p, bKind);
                p.Boxes.Add(created);
                _selectedBoxIdx = p.Boxes.Count - 1;
                ApplyProfileChange(s, p, immediatePreview: true, kind: kind);
            }
        }
        curY += btnH + 0.009f * u;

        // Selected box toggles: Mirror | Fill to Ground | Carve Headroom.
        var sel = p.Boxes[_selectedBoxIdx];
        ui.DrawText(UiLayer.Window, ix, curY, $"SELECTED: {sel.Name}", Gold, 0.014f * u);
        var coordText = $"W {sel.WidthMetres:0.#}m · H {sel.HeightMetres:0.#}m · X {sel.MinX * 0.5f:+0.#;-0.#;0}..{sel.MaxX * 0.5f:+0.#;-0.#;0}m · Y {sel.MinY * 0.5f:+0.#;-0.#;0}..{sel.MaxY * 0.5f:+0.#;-0.#;0}m";
        var cw = ui.MeasureText(coordText, 0.013f * u).Width;
        ui.DrawText(UiLayer.Window, ix + iw - cw, curY, coordText, White, 0.013f * u);
        curY += 0.020f * u;

        var triW = (iw - 2 * gap) / 3f;
        if (DrawButton(ui, "sel_mirror", sel.Mirror ? "Mirror: ON" : "Mirror: OFF", ix, curY, triW, btnH, u, sel.Mirror))
        {
            p.Boxes[_selectedBoxIdx] = sel with { Mirror = !sel.Mirror };
            ApplyProfileChange(s, p, immediatePreview: true, kind: kind);
        }
        var fillEnabled = !sel.IsFluidOrAir;
        var fillLabel = sel.IsFluidOrAir ? "Fluid / Air" : sel.FillToGround ? "Fill Ground: ON" : "Floating";
        if (DrawButton(ui, "sel_fill", fillLabel, ix + triW + gap, curY, triW, btnH, u, fillEnabled && sel.FillToGround, enabled: fillEnabled))
        {
            p.Boxes[_selectedBoxIdx] = sel with { FillToGround = !sel.FillToGround };
            ApplyProfileChange(s, p, immediatePreview: true, kind: kind);
        }
        if (DrawButton(ui, "sel_carve", sel.CarveAbove ? "Clear Headroom" : "Keep Above", ix + 2 * (triW + gap), curY, triW, btnH, u, sel.CarveAbove))
        {
            p.Boxes[_selectedBoxIdx] = sel with { CarveAbove = !sel.CarveAbove };
            ApplyProfileChange(s, p, immediatePreview: true, kind: kind);
        }
        curY += btnH + 0.006f * u;

        // Utility actions: Center X | Drop to Y=0 | Duplicate | Up | Down | Delete.
        var actW = (iw - 5 * gap) / 6f;
        if (DrawButton(ui, "sel_center", "Center", ix, curY, actW, btnH * 0.90f, u, false))
        {
            var half = Math.Max(1, sel.WidthCells / 2);
            var wCells = sel.WidthCells;
            p.Boxes[_selectedBoxIdx] = (sel with { MinX = -half, MaxX = -half + wCells }).Clamped();
            ApplyProfileChange(s, p, immediatePreview: true, kind: kind);
        }
        if (DrawButton(ui, "sel_ground", "Y = 0", ix + (actW + gap), curY, actW, btnH * 0.90f, u, false))
        {
            var hCells = sel.HeightCells;
            p.Boxes[_selectedBoxIdx] = (sel with { MinY = 0, MaxY = hCells }).Clamped();
            ApplyProfileChange(s, p, immediatePreview: true, kind: kind);
        }
        if (DrawButton(ui, "sel_dup", "Copy", ix + 2 * (actW + gap), curY, actW, btnH * 0.90f, u, false, enabled: canAdd))
        {
            var copy = (sel with { Name = sel.Name + " 2", MinY = sel.MaxY, MaxY = sel.MaxY + sel.HeightCells }).Clamped();
            p.Boxes.Add(copy);
            _selectedBoxIdx = p.Boxes.Count - 1;
            ApplyProfileChange(s, p, immediatePreview: true, kind: kind);
        }
        if (DrawButton(ui, "sel_up", "Back", ix + 3 * (actW + gap), curY, actW, btnH * 0.90f, u, false, enabled: _selectedBoxIdx > 0))
        {
            (p.Boxes[_selectedBoxIdx - 1], p.Boxes[_selectedBoxIdx]) = (p.Boxes[_selectedBoxIdx], p.Boxes[_selectedBoxIdx - 1]);
            _selectedBoxIdx--;
            ApplyProfileChange(s, p, immediatePreview: true, kind: kind);
        }
        if (DrawButton(ui, "sel_down", "Front", ix + 4 * (actW + gap), curY, actW, btnH * 0.90f, u, false, enabled: _selectedBoxIdx + 1 < p.Boxes.Count))
        {
            (p.Boxes[_selectedBoxIdx + 1], p.Boxes[_selectedBoxIdx]) = (p.Boxes[_selectedBoxIdx], p.Boxes[_selectedBoxIdx + 1]);
            _selectedBoxIdx++;
            ApplyProfileChange(s, p, immediatePreview: true, kind: kind);
        }
        if (DrawButton(ui, "sel_del", "Delete", ix + 5 * (actW + gap), curY, actW, btnH * 0.90f, u, false, enabled: p.Boxes.Count > 1))
        {
            p.Boxes.RemoveAt(_selectedBoxIdx);
            _selectedBoxIdx = Math.Clamp(_selectedBoxIdx, 0, p.Boxes.Count - 1);
            CancelCutawayDrag();
            ApplyProfileChange(s, p, immediatePreview: true, kind: kind);
        }
        curY += btnH * 0.90f + 0.008f * u;

        // Scrollable list of all boxes in the cross-section.
        var listH = Math.Max(0.05f * u, y + h - pad - curY);
        ui.DrawRect(UiLayer.Window, ix, curY, ix + iw, curY + listH, PanelBg, 0.004f * u, 0);
        Place(ui, ix + 4, curY + 4);
        if (ui.BeginChild("box_layers_list", iw - 8, listH - 8, UiChildFlags.NavFlattened))
        {
            var rowH = 0.028f * u;
            var iconSz = 0.021f * u;
            var startX = ui.Cursor.X;
            float? nextRowY = null;

            for (var i = 0; i < p.Boxes.Count; i++)
            {
                if (nextRowY is { } ny)
                    ui.SetCursor(startX, ny);

                var b = p.Boxes[i];
                var isSel = i == _selectedBoxIdx;
                var clicked = ui.Selectable($"##layer_row_{i}", isSel, 0, rowH);
                var r = ui.LastItem;
                nextRowY = ui.Cursor.Y;

                var bg = isSel ? SelectedFill : r.Hovered ? new Color(255, 255, 255, 20) : Clear;
                if (bg.A > 0)
                    ui.DrawRect(UiLayer.Window, r.MinX, r.MinY, r.MaxX, r.MaxY, bg, 0.003f * u, 0);
                ui.DrawRect(UiLayer.Window, r.MinX, r.MinY + 2f, r.MinX + 4f, r.MaxY - 2f, BoxKindColor(b.Kind), 1f, 0);
                if (isSel)
                    ui.DrawRect(UiLayer.Window, r.MinX, r.MinY, r.MaxX, r.MaxY, Gold, 0.003f * u, 1.3f);

                string matName;
                if (b.IsFluidOrAir)
                {
                    var swY = r.MinY + (rowH - iconSz) / 2f;
                    ui.DrawRect(UiLayer.Window, r.MinX + 8, swY, r.MinX + 8 + iconSz, swY + iconSz, BoxKindColor(b.Kind), 2f, 0);
                    matName = b.Kind == RoadBoxKind.Water ? "Simulated Water" : "Air Void";
                }
                else
                {
                    var effMat = p.EffectiveMaterial(b);
                    var itemId = FindMaterialItemId(effMat);
                    if (itemId != 0 && Ui.ItemImage(new ItemId(itemId)) is { } icon)
                    {
                        var cur = ui.Cursor;
                        ui.SetCursor(r.MinX + 8 - cur.WindowX, r.MinY + (rowH - iconSz) / 2f - cur.WindowY + cur.ScrollY);
                        ui.ImageTrimmed(icon, iconSz, iconSz);
                    }
                    matName = itemId != 0 ? Items.DisplayName(new ItemId(itemId)) ?? $"Mat {effMat}" : "None";
                }

                var tags = b.IsFluidOrAir
                    ? (b.Mirror ? "Mirror · Free" : "Free")
                    : (b.Mirror ? "Mirror · " : "") + (b.FillToGround ? "Ground" : "Float");
                var rowText = $"{b.Name}  ({b.WidthMetres:0.#}×{b.HeightMetres:0.#}m)  ·  {matName}";
                ui.DrawText(UiLayer.Window, r.MinX + iconSz + 14, r.MinY + (rowH - 0.0145f * u) / 2f,
                    rowText, isSel ? White : Soft, 0.0145f * u, r.Width - iconSz - 0.095f * u);
                var tw = ui.MeasureText(tags, 0.0125f * u).Width;
                ui.DrawText(UiLayer.Window, r.MaxX - tw - 8, r.MinY + (rowH - 0.0125f * u) / 2f,
                    tags, b.IsFluidOrAir || !b.FillToGround ? AccentBlue : Soft, 0.0125f * u);

                if (clicked)
                    _selectedBoxIdx = i;
            }
        }
        ui.EndChild();
    }

    private static CrossSectionBox CreateDefaultBox(RoadProfile p, RoadBoxKind kind)
    {
        var outer = (int)MathF.Ceiling(p.RightOuterCells);
        var mat = p.FallbackMaterial;
        return kind switch
        {
            RoadBoxKind.Roadway => new CrossSectionBox("Roadway", kind, -4, 4, 0, 1, mat, Mirror: false, FillToGround: true, CarveAbove: true),
            RoadBoxKind.Curb => new CrossSectionBox("Curb", kind, outer, outer + 1, 0, 2, 0, Mirror: true, FillToGround: false, CarveAbove: true).Clamped(),
            RoadBoxKind.Sidewalk => new CrossSectionBox("Sidewalk", kind, outer, outer + 3, 0, 2, 0, Mirror: true, FillToGround: false, CarveAbove: true).Clamped(),
            RoadBoxKind.Median => new CrossSectionBox("Median", kind, -1, 1, 0, 2, 0, Mirror: false, FillToGround: false, CarveAbove: true),
            RoadBoxKind.Wall => new CrossSectionBox("Wall", kind, outer, outer + 1, 0, 4, 0, Mirror: true, FillToGround: false, CarveAbove: false).Clamped(),
            RoadBoxKind.Foundation => new CrossSectionBox("Foundation", kind, -outer, outer, -2, 0, 0, Mirror: false, FillToGround: true, CarveAbove: false).Clamped(),
            _ => new CrossSectionBox("Trim", RoadBoxKind.Custom, -2, 2, 1, 2, 0, Mirror: false, FillToGround: false, CarveAbove: false),
        };
    }

    private static CrossSectionBox CreateDefaultCanalBox(RoadProfile p, RoadBoxKind kind)
    {
        var outer = (int)MathF.Ceiling(p.RightOuterCells);
        return kind switch
        {
            RoadBoxKind.Water => new CrossSectionBox("Water", kind, -4, 4, -4, 0, 0, Mirror: false, FillToGround: false, CarveAbove: true),
            RoadBoxKind.Carve => new CrossSectionBox("Carve", kind, -4, 4, 0, 4, 0, Mirror: false, FillToGround: false, CarveAbove: false),
            RoadBoxKind.Wall => new CrossSectionBox("Quay Wall", kind, outer, outer + 1, -5, 1, 0, Mirror: true, FillToGround: true, CarveAbove: false).Clamped(),
            RoadBoxKind.Curb => new CrossSectionBox("Coping", kind, Math.Max(1, outer - 1), outer, 1, 2, 0, Mirror: true, FillToGround: false, CarveAbove: true).Clamped(),
            RoadBoxKind.Sidewalk => new CrossSectionBox("Walkway", kind, outer, outer + 3, 0, 1, 0, Mirror: true, FillToGround: true, CarveAbove: true).Clamped(),
            RoadBoxKind.Foundation => new CrossSectionBox("Canal Bed", kind, -outer, outer, -5, -4, 0, Mirror: false, FillToGround: true, CarveAbove: false).Clamped(),
            _ => new CrossSectionBox("Trim", RoadBoxKind.Custom, outer, outer + 1, 1, 2, 0, Mirror: true, FillToGround: false, CarveAbove: false).Clamped(),
        };
    }

    private static CrossSectionBox CreateDefaultBridgeBox(RoadProfile p, RoadBoxKind kind)
    {
        var outer = (int)MathF.Ceiling(p.RightOuterCells);
        var mat = p.FallbackMaterial;
        return kind switch
        {
            RoadBoxKind.Roadway => new CrossSectionBox("Bridge Deck", kind, -3, 3, 0, 1, mat, Mirror: false, FillToGround: false, CarveAbove: true),
            RoadBoxKind.Foundation => new CrossSectionBox("Deck Beam", kind, -outer, outer, -1, 0, 0, Mirror: false, FillToGround: false, CarveAbove: false).Clamped(),
            RoadBoxKind.Curb => new CrossSectionBox("Curb", kind, outer, outer + 1, 0, 1, 0, Mirror: true, FillToGround: false, CarveAbove: true).Clamped(),
            RoadBoxKind.Sidewalk => new CrossSectionBox("Walkway", kind, outer, outer + 2, 0, 1, 0, Mirror: true, FillToGround: false, CarveAbove: true).Clamped(),
            RoadBoxKind.Wall => new CrossSectionBox("Parapet", kind, outer, outer + 1, 0, 3, 0, Mirror: true, FillToGround: false, CarveAbove: false).Clamped(),
            RoadBoxKind.Median => new CrossSectionBox("Center Divider", kind, -1, 1, 0, 2, 0, Mirror: false, FillToGround: false, CarveAbove: true),
            _ => new CrossSectionBox("Trim", RoadBoxKind.Custom, outer, outer + 1, 1, 2, 0, Mirror: true, FillToGround: false, CarveAbove: false).Clamped(),
        };
    }

    private void DrawPresetsCard(UiDraw ui, PlannerClientConfig s, RoadProfile p, float x, float y, float w, float h, float u, bool creative, DetailsKind kind)
    {
        var isCanal = kind == DetailsKind.Canal;
        var isBridge = kind == DetailsKind.Bridge;
        var right = x + w;
        ui.DrawRect(UiLayer.Window, x, y, right, y + h, CardBg, 0.006f * u, 0);
        ui.DrawRect(UiLayer.Window, x, y, right, y + h, GoldSoft, 0.006f * u, 1f);

        var pad = 0.011f * u;
        var ix = x + pad;
        var iw = w - 2 * pad;
        var curY = y + pad;
        var gap = 0.006f * u;
        var btnH = 0.027f * u;

        var activeName = isCanal ? s.ActiveCanalPreset : isBridge ? s.ActiveBridgePreset : s.ActivePreset;
        var customList = isCanal ? s.CustomCanalPresets : isBridge ? s.CustomBridgePresets : s.CustomPresets;
        var specs = isCanal ? RoadPreset.CanalBuiltInSpecs : isBridge ? RoadPreset.BridgeBuiltInSpecs : RoadPreset.BuiltInSpecs;

        var title = isCanal ? "CANAL PRESETS (WITH MATERIALS)" : isBridge ? "BRIDGE PRESETS (WITH ARCH & PIERS)" : "ROAD PRESETS (WITH MATERIALS)";
        ui.DrawText(UiLayer.Window, ix, curY, title, Gold, 0.0145f * u);
        curY += 0.022f * u;

        // Built-in presets (2-column grid, odd last preset spans full width).
        var halfW = (iw - gap) / 2f;
        for (var i = 0; i < specs.Length; i++)
        {
            var spec = specs[i];
            var isLastOdd = i == specs.Length - 1 && specs.Length % 2 == 1;
            var col = i % 2;
            var row = i / 2;
            var bx = isLastOdd ? ix : ix + col * (halfW + gap);
            var bw = isLastOdd ? iw : halfW;
            var by = curY + row * (btnH + gap);
            if (DrawButton(ui, $"preset_bi_{i}", spec.Name, bx, by, bw, btnH, u, activeName.Equals(spec.Name, StringComparison.OrdinalIgnoreCase)))
                ApplyBuiltInPreset(s, spec, creative, kind);
            ui.Tooltip(spec.Description);
        }
        var builtInRows = (specs.Length + 1) / 2;
        curY += builtInRows * (btnH + gap) + 0.004f * u;

        // Save current profile + materials as a custom preset.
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
            ui.InputText("##preset_name", ref _presetName, 32);
        }
        var nameItem = ui.LastItem;
        if (_presetName.Length == 0 && !nameItem.Active)
            ui.DrawText(UiLayer.Window, ix + 8, curY + (inputH - 0.0155f * u) / 2f, "Custom preset name...", Soft, 0.0155f * u);

        var canSave = _presetName.Trim().Length > 0;
        if (DrawButton(ui, "preset_save", "Save", ix + nameW + gap, curY, saveBtnW, inputH, u, false, enabled: canSave))
        {
            var trimmed = _presetName.Trim();
            // Bake effective materials into each solid saved box so loading the preset reproduces the exact palette.
            var bakedBoxes = p.Boxes.Select(b => b with { MaterialId = b.IsFluidOrAir ? (byte)0 : p.EffectiveMaterial(b) }).ToList();
            var formatted = new RoadPreset(trimmed, bakedBoxes, BuiltIn: false, Bridge: isBridge ? p.Bridge : null).Format();
            var existingIdx = customList.FindIndex(raw =>
                RoadPreset.TryParse(raw, out var ep) && ep is not null && ep.Name.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
            if (existingIdx >= 0) customList[existingIdx] = formatted;
            else customList.Add(formatted);
            if (isCanal) s.ActiveCanalPreset = trimmed;
            else if (isBridge) s.ActiveBridgePreset = trimmed;
            else s.ActivePreset = trimmed;
            _presetName = "";
            SaveConfigLater();
        }
        curY += inputH + 0.007f * u;

        // Bottom "Back to Map" button pinned to bottom of card.
        var backBtnH = 0.031f * u;
        var backBtnY = y + h - pad - backBtnH;
        var listH = Math.Max(0.04f * u, backBtnY - curY - 0.007f * u);

        ui.DrawRect(UiLayer.Window, ix, curY, ix + iw, curY + listH, PanelBg, 0.004f * u, 0);
        Place(ui, ix + 4, curY + 4);
        if (ui.BeginChild("custom_presets", iw - 8, listH - 8, UiChildFlags.NavFlattened))
        {
            if (customList.Count == 0)
            {
                ui.DrawText(UiLayer.Window, ix + 10, curY + 10, "No saved custom presets yet.", Soft, 0.014f * u);
            }
            else
            {
                var delIdx = -1;
                var rowH = 0.028f * u;
                var listStartX = ui.Cursor.X;
                float? nextRowY = null;
                for (var i = 0; i < customList.Count; i++)
                {
                    if (!RoadPreset.TryParse(customList[i], out var cp) || cp is null) continue;
                    if (nextRowY is { } ny)
                        ui.SetCursor(listStartX, ny);
                    var startY = ui.Cursor.Y;
                    var delW = 0.026f * u;
                    var applyW = Math.Max(40f, iw - 14 - delW - gap);

                    var applyClicked = ui.Selectable($"##cp_apply_{i}", false, applyW, rowH);
                    var ar = ui.LastItem;
                    var afterApplyY = ui.Cursor.Y;

                    ui.DrawRect(UiLayer.Window, ar.MinX, ar.MinY, ar.MaxX, ar.MaxY,
                        ar.Hovered ? new Color(62, 76, 108, 220) : ButtonFill, 0.004f * u, 0);
                    ui.DrawRect(UiLayer.Window, ar.MinX, ar.MinY, ar.MaxX, ar.MaxY, GoldSoft, 0.004f * u, 1f);
                    var tmpProf = new RoadProfile((byte)Math.Clamp(s.SelectedMaterial, 0, 255), cp.Boxes, levelElevation: isCanal, bridge: isBridge ? (cp.Bridge ?? new BridgeSpec()) : null);
                    ui.DrawText(UiLayer.Window, ar.MinX + 8, ar.MinY + (rowH - 0.0145f * u) / 2f,
                        $"{cp.Name} ({tmpProf.TotalWidthMetres:0.#}m · {cp.Boxes.Count})", White, 0.0145f * u, applyW - 14);

                    ui.SetCursor(listStartX + applyW + gap, startY);
                    var delClicked = ui.Selectable($"##cp_del_{i}", false, delW, rowH);
                    var dr = ui.LastItem;
                    ui.DrawRect(UiLayer.Window, dr.MinX, dr.MinY, dr.MaxX, dr.MaxY,
                        dr.Hovered ? new Color(148, 56, 52, 230) : ButtonFill, 0.004f * u, 0);
                    var (xw, xh) = ui.MeasureText("x", 0.0145f * u);
                    ui.DrawText(UiLayer.Window, dr.MinX + (delW - xw) / 2f, dr.MinY + (rowH - xh) / 2f, "x", White, 0.0145f * u);

                    nextRowY = afterApplyY + 2;

                    if (applyClicked)
                        ApplyCustomPreset(s, cp, kind);
                    else if (delClicked)
                    {
                        delIdx = i;
                    }
                }
                if (delIdx >= 0)
                {
                    customList.RemoveAt(delIdx);
                    SaveConfigLater();
                }
            }
        }
        ui.EndChild();

        if (DrawPrimaryButton(ui, "back_to_map", "Back to Map", ix, backBtnY, iw, backBtnH, u, enabled: true))
        {
            CancelCutawayDrag();
            _tab = PlannerTab.Map;
        }
    }

    private void ApplyBuiltInPreset(PlannerClientConfig s, RoadPreset.BuiltInSpec spec, bool creative, DetailsKind kind = DetailsKind.Road)
    {
        var isCanal = kind == DetailsKind.Canal;
        var isBridge = kind == DetailsKind.Bridge;
        var boxes = RoadPreset.ResolveBuiltIn(
            spec,
            _materials,
            mat => creative || IsMaterialAllowed(mat),
            (byte)Math.Clamp(s.SelectedMaterial, 0, 255));
        var fallback = boxes.FirstOrDefault(b => !b.IsFluidOrAir && b.MaterialId != 0)?.MaterialId
            ?? (byte)Math.Clamp(s.SelectedMaterial, 0, 255);
        var nextProfile = new RoadProfile(
            fallback,
            boxes,
            levelElevation: isCanal,
            sealEnds: !isCanal || s.SealCanalEnds,
            bridge: isBridge ? (spec.Bridge ?? new BridgeSpec()) : null);
        _selectedBoxIdx = 0;
        CancelCutawayDrag();
        ApplyProfileChange(s, nextProfile, immediatePreview: true, presetName: spec.Name, kind: kind);
    }

    private void ApplyCustomPreset(PlannerClientConfig s, RoadPreset cp, DetailsKind kind = DetailsKind.Road)
    {
        var isCanal = kind == DetailsKind.Canal;
        var isBridge = kind == DetailsKind.Bridge;
        var fallback = cp.Boxes.FirstOrDefault(b => !b.IsFluidOrAir && b.MaterialId != 0)?.MaterialId
            ?? (byte)Math.Clamp(s.SelectedMaterial, 0, 255);
        var loaded = new RoadProfile(
            fallback,
            cp.Boxes.Select(b => b with { }).ToList(),
            levelElevation: isCanal,
            sealEnds: !isCanal || s.SealCanalEnds,
            bridge: isBridge ? (cp.Bridge ?? BridgeSpec.FromConfig(s)) : null);
        _selectedBoxIdx = 0;
        CancelCutawayDrag();
        ApplyProfileChange(s, loaded, immediatePreview: true, presetName: cp.Name, kind: kind);
        EnsureSelectedMaterialAllowed();
    }

    private void ApplyProfileChange(PlannerClientConfig s, RoadProfile profile, bool immediatePreview, string? presetName = "", DetailsKind kind = DetailsKind.Road)
    {
        if (presetName is not null)
        {
            if (kind == DetailsKind.Canal) s.ActiveCanalPreset = presetName;
            else if (kind == DetailsKind.Bridge) s.ActiveBridgePreset = presetName;
            else s.ActivePreset = presetName;
        }
        profile.SaveToConfig(s);
        SaveConfigLater();
        OnPlanEdited(immediatePreview: immediatePreview);
    }

    private static Color BoxKindColor(RoadBoxKind kind) => kind switch
    {
        RoadBoxKind.Roadway => ZoneRoadFill,
        RoadBoxKind.Water => ZoneWaterFill,
        RoadBoxKind.Carve => ZoneCarveFill,
        RoadBoxKind.Curb => ZoneCurbFill,
        RoadBoxKind.Sidewalk => ZoneWalkFill,
        RoadBoxKind.Median => ZoneMedianFill,
        RoadBoxKind.Foundation => ZoneFoundFill,
        RoadBoxKind.Wall => ZoneWallFill,
        _ => ZoneCustomFill,
    };

    private uint FindMaterialItemId(byte materialId)
    {
        var all = _materials;
        if (all is null || materialId == 0) return 0;
        for (var i = 0; i < all.Count; i++)
            if (all[i].MaterialId == materialId) return all[i].ItemId;
        return 0;
    }
}
