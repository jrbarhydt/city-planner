using System.Runtime.CompilerServices;
using Kiln;

namespace CityPlanner;

/// <summary>The list of styles for each tool, and the picture of what a style looks like cut across.</summary>
internal sealed partial class PlannerMode
{
    private sealed record StyleChoice(string Name, bool Saved, RoadProfile? Road, PlotProfile? Plot, Action<PlannerClientConfig> Choose);

    private readonly record struct CutBox(float X0, float X1, float Y0, float Y1, Color Color);

    private sealed class StyleList
    {
        public object? Materials;
        public object? Learned;
        public bool Creative;
        public int Saved;
        public List<StyleChoice> Choices = [];
    }

    private readonly StyleList[] _styleLists = [new(), new(), new(), new()];
    private readonly Dictionary<byte, Color?> _materialColors = [];
    private object? _materialColorsFor;
    private readonly List<CutBox> _cutBoxes = [];

    private static readonly Color CutSkyTop = new(83, 97, 122);
    private static readonly Color CutSkyBottom = new(132, 146, 160);
    private static readonly Color CutGround = new(74, 59, 44);
    private static readonly Color CutGrass = new(93, 138, 60);
    private static readonly Color CutLine = new(0, 0, 0, 115);

    private static readonly (string Word, Color Color)[] MaterialColors =
    [
        ("Dirt Road", new(138, 106, 72)), ("Rocky Stone Road", new(125, 122, 114)), ("Smooth Stone Road", new(151, 148, 138)),
        ("Limestone", new(194, 180, 143)), ("Rough Stone", new(109, 106, 99)), ("Refined Stone", new(161, 157, 146)),
        ("Weathered Stone", new(133, 136, 124)), ("Fancy Stone", new(200, 192, 170)), ("Castle Wall", new(119, 112, 106)),
        ("Citywall", new(141, 132, 120)), ("City Wall", new(141, 132, 120)), ("Rough Wood", new(122, 83, 52)),
        ("Refined Wood", new(168, 115, 69)), ("Half-Timbered", new(184, 154, 112)), ("Flower Soil", new(94, 74, 48)),
        ("Farm Soil", new(77, 58, 40)), ("Mud", new(76, 74, 60)), ("Grass", new(93, 138, 60)), ("Foliage", new(82, 124, 58)),
        ("Dirt", new(123, 91, 62)), ("Sand", new(204, 182, 132)), ("Snow", new(226, 232, 238)), ("Ice", new(176, 212, 230)),
        ("Clay", new(168, 104, 78)), ("Marble", new(218, 214, 206)), ("Brick", new(150, 84, 66)), ("Obsidian", new(52, 46, 60)),
        ("Copper", new(184, 114, 76)), ("Bronze", new(160, 122, 72)), ("Iron", new(130, 132, 138)), ("Gold", new(214, 172, 80)),
        ("Wood", new(140, 98, 60)), ("Plank", new(150, 106, 66)), ("Straw", new(196, 166, 96)), ("Thatch", new(196, 166, 96)),
        ("Roof", new(140, 78, 62)), ("Tile", new(150, 96, 76)), ("Stone", new(128, 128, 124)), ("Rock", new(116, 114, 110)),
        ("Metal", new(134, 138, 146)), ("Bone", new(214, 206, 184)), ("Moss", new(96, 118, 62)),
    ];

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

    /// <summary>About the colour a block has in the game, from its name. A name it doesn't know (another language) gives
    /// the colour of the part it is used for.</summary>
    private Color MaterialColor(byte material, RoadBoxKind kind)
    {
        if (kind == RoadBoxKind.Water) return new Color(56, 186, 242, 190);
        if (kind == RoadBoxKind.Carve) return ZoneCarveFill;
        if (!ReferenceEquals(_materialColorsFor, _materials))
        {
            _materialColorsFor = _materials;
            _materialColors.Clear();
        }
        if (!_materialColors.TryGetValue(material, out var known))
        {
            var shown = ResolveMaterialName(material);
            var inner = Content.TryGetVoxelMaterials()?.Get(material)?.DisplayName ?? "";
            foreach (var (word, color) in MaterialColors)
            {
                if (!shown.Contains(word, StringComparison.OrdinalIgnoreCase) && !inner.Contains(word, StringComparison.OrdinalIgnoreCase)) continue;
                known = color;
                break;
            }
            if (_materials is not null && Content.TryGetVoxelMaterials() is not null) _materialColors[material] = known;
        }
        return known ?? BoxKindColor(kind).WithAlpha(255);
    }

    /// <summary>Draws a road, canal, bridge or plot edge as if cut across, with a person for size.</summary>
    private void DrawCutaway(float x, float y, float w, float h, RoadProfile? road, PlotProfile? plot, bool person = true)
    {
        var g = _g;
        g.FadeBox(x, y, w, h, CutSkyTop, CutSkyBottom);
        _cutBoxes.Clear();
        float standX = 0, standY = 0;
        var lift = 0;
        if (plot is not null)
        {
            lift = plot.ElevationOffsetCells;
            var thick = Math.Max(1, plot.PadThicknessCells);
            _cutBoxes.Add(new(-10, 0, Math.Min(-2, lift - 3), lift + 1 - thick, MaterialColor(plot.EffectiveFoundationMaterial, RoadBoxKind.Foundation)));
            _cutBoxes.Add(new(-10, 0, lift + 1 - thick, lift + 1, MaterialColor(plot.EffectivePadMaterial, RoadBoxKind.Roadway)));
            standX = -5;
            standY = lift + 1;
        }
        var boxes = plot?.PerimeterBoxes ?? road?.Boxes;
        if (boxes is null || (boxes.Count == 0 && plot is null)) return;
        var standOn = false;
        foreach (var b in boxes)
        {
            var color = MaterialColor(plot?.EffectivePerimeterMaterial(b) ?? road!.EffectiveMaterial(b), b.Kind);
            _cutBoxes.Add(new(b.MinX, b.MaxX, b.MinY + lift, b.MaxY + lift, color));
            if (plot is null && b.HasDistinctMirror) _cutBoxes.Add(new(-b.MaxX, -b.MinX, b.MinY, b.MaxY, color));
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

        g.Rect(x, bottom, w, y + h - bottom, CutGround);
        g.Rect(x, bottom, w, Math.Max(2, scale * 0.14f), CutGrass);
        foreach (var b in _cutBoxes)
        {
            float bx = left + b.X0 * scale, by = bottom - b.Y1 * scale, bw = (b.X1 - b.X0) * scale, bh = (b.Y1 - b.Y0) * scale;
            if (bh <= 0) continue;
            g.Rect(bx, by, bw, bh, b.Color);
            g.Outline(bx, by, bw, bh, CutLine);
        }
        if (person)
        {
            var tall = 3.6f * scale;
            g.Piece(ArtSheet.Person, left + standX * scale - tall / 6, bottom - standY * scale - tall, tall / 3, tall, GameLook.Ink.WithAlpha(220));
        }
    }
}
