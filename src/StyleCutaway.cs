using System.Runtime.CompilerServices;
using Kiln;

namespace CityPlanner;

/// <summary>The list of styles for each tool, and the picture of what a style looks like cut across.</summary>
internal sealed partial class PlannerMode
{
    private sealed record StyleChoice(string Name, bool Saved, RoadProfile? Road, PlotProfile? Plot, Action<PlannerClientConfig> Choose);

    private readonly record struct CutBox(float X0, float X1, float Y0, float Y1, Color Color, byte Material, bool Water = false);

    private sealed class StyleList
    {
        public object? Materials;
        public object? Learned;
        public bool Creative;
        public int Saved;
        public List<StyleChoice> Choices = [];
    }

    private readonly StyleList[] _styleLists = [new(), new(), new(), new()];
    private readonly List<CutBox> _cutBoxes = [];

    private static readonly Color CutLine = new(255, 255, 255, 70);

    private static DetailsKind KindOf(PlannerTool tool) => tool switch
    {
        PlannerTool.Canals => DetailsKind.Canal,
        PlannerTool.Bridges => DetailsKind.Bridge,
        _ => DetailsKind.Road,
    };

    /// <summary>Saved styles first, then the ones that come with the mod.</summary>
    private List<StyleChoice> StylesFor(PlannerClientConfig s, PlannerTool tool)
    {
        var list = _styleLists[(int)tool];
        var creative = _state?.Creative == true;
        var savedRaw = tool switch
        {
            PlannerTool.Canals => s.CustomCanalPresets,
            PlannerTool.Bridges => s.CustomBridgePresets,
            PlannerTool.Plots => s.CustomPlotPresets,
            _ => s.CustomPresets,
        };
        var hash = new HashCode();
        for (var i = 0; i < savedRaw.Count; i++)
            hash.Add(RuntimeHelpers.GetHashCode(savedRaw[i]));
        var saved = hash.ToHashCode();
        if (list.Choices.Count > 0 && ReferenceEquals(list.Materials, _materials) && ReferenceEquals(list.Learned, _learnedMaterials) &&
            list.Creative == creative && list.Saved == saved)
            return list.Choices;

        list.Materials = _materials;
        list.Learned = _learnedMaterials;
        list.Creative = creative;
        list.Saved = saved;
        var fallback = (byte)Math.Clamp(s.SelectedMaterial, 0, 255);
        bool Allowed(byte m) => creative || IsMaterialAllowed(m);

        var choices = new List<StyleChoice>();
        if (tool == PlannerTool.Plots)
        {
            foreach (var raw in savedRaw)
                if (PlotPreset.TryParse(raw, fallback, out var cp) && cp is not null)
                    choices.Add(new(cp.Name, true, null, cp.Profile, c => ApplyCustomPlotPreset(c, cp)));
            foreach (var spec in PlotPreset.BuiltInSpecs)
                choices.Add(new(spec.Name, false, null, PlotPreset.ResolveBuiltIn(spec, _materials, Allowed, fallback),
                    c => ApplyBuiltInPlotPreset(c, spec, _state?.Creative == true)));
        }
        else
        {
            var kind = KindOf(tool);
            var specs = kind == DetailsKind.Canal ? RoadPreset.CanalBuiltInSpecs
                : kind == DetailsKind.Bridge ? RoadPreset.BridgeBuiltInSpecs
                : RoadPreset.BuiltInSpecs;
            RoadProfile Profile(List<CrossSectionBox> boxes, BridgeSpec? bridge) => new(
                boxes.FirstOrDefault(b => !b.IsFluidOrAir && b.MaterialId != 0)?.MaterialId ?? fallback, boxes,
                levelElevation: kind == DetailsKind.Canal, bridge: kind == DetailsKind.Bridge ? bridge ?? new BridgeSpec() : null);

            foreach (var raw in savedRaw)
                if (RoadPreset.TryParse(raw, out var cp) && cp is not null)
                    choices.Add(new(cp.Name, true, Profile(cp.Boxes, cp.Bridge), null, c => ApplyCustomPreset(c, cp, kind)));
            foreach (var spec in specs)
                choices.Add(new(spec.Name, false, Profile(RoadPreset.ResolveBuiltIn(spec, _materials, Allowed, fallback), spec.Bridge), null,
                    c => ApplyBuiltInPreset(c, spec, _state?.Creative == true, kind)));
        }
        list.Choices = choices;
        return choices;
    }

    private static int IndexOfStyle(List<StyleChoice> styles, string name)
    {
        for (var i = 0; i < styles.Count; i++)
            if (styles[i].Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    private static string AcrossText(RoadProfile? road, PlotProfile? plot)
    {
        if (plot is not null)
        {
            var wall = 0;
            foreach (var b in plot.PerimeterBoxes)
                if (b.Kind == RoadBoxKind.Wall) wall = Math.Max(wall, b.MaxY - 1);
            if (plot.HasWater) return "With a moat around it";
            return wall > 0 ? $"Wall {wall * 0.5f:0.#} m high" : "No wall";
        }
        if (road is null) return "";
        var across = $"{road.TotalWidthMetres:0.#} m across";
        if (road.HasWater) return $"{across}, {road.ChannelWidthMetres:0.#} m of water";
        foreach (var b in road.Boxes)
            if (b.Kind == RoadBoxKind.Sidewalk) return across + " with sidewalks";
        return across;
    }

    /// <summary>Draws a road, canal, bridge or plot edge as if cut across, with a person for size. The parts have the same
    /// colours as on the Details pages, and show their block where there is room.</summary>
    private void DrawCutaway(float x, float y, float w, float h, RoadProfile? road, PlotProfile? plot, bool person = true)
    {
        var g = _g;
        g.Rect(x, y, w, h, CutawayBg);
        _cutBoxes.Clear();
        float standX = 0, standY = 0;
        var lift = 0;
        if (plot is not null)
        {
            lift = plot.ElevationOffsetCells;
            var thick = Math.Max(1, plot.PadThicknessCells);
            _cutBoxes.Add(new(-10, 0, Math.Min(-2, lift - 3), lift + 1 - thick, ZonePlotFoundFill, plot.EffectiveFoundationMaterial));
            _cutBoxes.Add(new(-10, 0, lift + 1 - thick, lift + 1, ZonePlotPadFill, plot.EffectivePadMaterial));
            standX = -5;
            standY = lift + 1;
        }
        var boxes = plot?.PerimeterBoxes ?? road?.Boxes;
        if (boxes is null || (boxes.Count == 0 && plot is null)) return;
        var standOn = false;
        foreach (var b in boxes)
        {
            var color = BoxKindColor(b.Kind);
            var material = b.IsFluidOrAir ? (byte)0 : plot?.EffectivePerimeterMaterial(b) ?? road!.EffectiveMaterial(b);
            var water = b.Kind == RoadBoxKind.Water;
            _cutBoxes.Add(new(b.MinX, b.MaxX, b.MinY + lift, b.MaxY + lift, color, material, water));
            if (plot is null && b.HasDistinctMirror) _cutBoxes.Add(new(-b.MaxX, -b.MinX, b.MinY, b.MaxY, color, material, water));
            if (plot is null && !standOn && b.Kind == RoadBoxKind.Roadway && b.MinX <= 0 && b.MaxX >= 0)
            {
                standOn = true;
                standY = b.MaxY;
            }
        }
        // On a canal the person stands on the bank's path, or beside the water.
        if (plot is null && !standOn)
        {
            foreach (var b in boxes)
                if (b.Kind == RoadBoxKind.Sidewalk && b.MaxX > standX) { standX = (b.MinX + b.MaxX) / 2f; standY = b.MaxY; }
            if (standX == 0)
            {
                standX = road!.RightOuterCells + 1.5f;
                standY = 0;
            }
        }

        float x0 = standX - 1, x1 = standX + 1, y0 = -2, y1 = person ? standY + 3.8f : 1;
        foreach (var b in _cutBoxes)
        {
            x0 = Math.Min(x0, b.X0);
            x1 = Math.Max(x1, b.X1);
            y0 = Math.Min(y0, b.Y0);
            y1 = Math.Max(y1, b.Y1);
        }
        x0 -= 2;
        x1 += plot is not null ? 6 : 2;
        y0 -= 1;
        y1 += 1;
        var scale = Math.Min(w / (x1 - x0), h / (y1 - y0));
        var left = x + (w - scale * (x1 - x0)) / 2 - x0 * scale;
        var bottom = y + h - (h - scale * (y1 - y0)) / 2 + y0 * scale;

        // A plot's pad takes the place of the top layer of ground, so level with it is one cell up.
        var ground = plot is null ? bottom : bottom - scale;
        g.Rect(x, ground, w, y + h - ground, GroundFill);
        g.Rect(x, ground, w, 2, GroundGrass);
        foreach (var b in _cutBoxes)
        {
            float bx = left + b.X0 * scale, by = bottom - b.Y1 * scale, bw = (b.X1 - b.X0) * scale, bh = (b.Y1 - b.Y0) * scale;
            if (bh <= 0) continue;
            g.Rect(bx, by, bw, bh, b.Color);
            if (b.Water) g.Rect(bx, by, bw, Math.Min(2, bh), ZoneWaterTop);
            g.Outline(bx, by, bw, bh, CutLine);
            var icon = Math.Min(22, bh - 2);
            if (b.Material != 0 && icon >= 11 && bw >= icon + 4) g.ItemIcon(FindMaterialItemId(b.Material), bx + bw / 2, by + bh / 2, icon);
        }
        if (person)
        {
            var tall = 3.6f * scale;
            g.Piece(ArtSheet.Person, left + standX * scale - tall / 6, bottom - standY * scale - tall, tall / 3, tall, GameLook.Ink.WithAlpha(220));
        }
    }
}
