using static CityPlanner.Use;

namespace CityPlanner;

/// <summary>Which block each part of a style has, by the parts' names. What isn't a part of its own, like a plot's pad, has a
/// name with a star.</summary>
internal sealed class PartBlocks
{
    public const string Pad = "*pad", Foundation = "*foundation", Steps = "*steps", Piers = "*piers";

    private readonly List<(string Part, byte Block)> _blocks = [];

    public IReadOnlyList<(string Part, byte Block)> All => _blocks;

    public void Add(string part, byte block) => _blocks.Add((Key(part), block));

    private static string Key(string part) => part.Replace("::", ":").Replace(';', ',').Replace('=', '-').Trim();

    /// <summary>The block of a part. Of two parts with one name, the one at the same place counts.</summary>
    public byte? Of(string part, int at = -1)
    {
        part = Key(part);
        if (at >= 0 && at < _blocks.Count && _blocks[at].Part == part) return _blocks[at].Block;
        foreach (var (name, block) in _blocks)
            if (name == part) return block;
        return null;
    }

    /// <summary>The same blocks for parts that have other names now.</summary>
    public PartBlocks Renamed(Dictionary<string, string> names)
    {
        if (names.Count == 0) return this;
        var made = new PartBlocks();
        foreach (var (part, block) in _blocks) made.Add(names.FirstOrDefault(n => Key(n.Key) == part).Value ?? part, block);
        return made;
    }

    private static PartBlocks From(RoadProfile road)
    {
        var made = new PartBlocks();
        foreach (var b in road.Boxes) made.Add(b.Name, b.IsFluidOrAir ? (byte)0 : road.EffectiveMaterial(b));
        if (road.Bridge is { PierMaterialId: not 0 } bridge) made.Add(Piers, (byte)bridge.PierMaterialId);
        return made;
    }

    public static PartBlocks From(RoadProfile? road, PlotProfile? plot) => plot is not null ? From(plot) : From(road!);

    private static PartBlocks From(PlotProfile plot)
    {
        var made = new PartBlocks();
        foreach (var b in plot.PerimeterBoxes) made.Add(b.Name, b.IsFluidOrAir ? b.MaterialId : plot.EffectivePerimeterMaterial(b));
        made.Add(Pad, plot.EffectivePadMaterial);
        made.Add(Foundation, plot.EffectiveFoundationMaterial);
        if (plot.StepMaterial != 0) made.Add(Steps, plot.StepMaterial);
        return made;
    }

    /// <summary>Gives a road, canal or bridge these blocks. A part that they say nothing about keeps its own.</summary>
    /// <param name="isAllowed">What the player may use. Parts of something else follow the road's own block.</param>
    public RoadProfile On(RoadProfile road, Func<byte, bool> isAllowed)
    {
        byte Take(byte block) => block == 0 || isAllowed(block) ? block : (byte)0;
        List<CrossSectionBox> parts = [.. road.Boxes.Select((b, i) => b.IsFluidOrAir ? b : b with { MaterialId = Take(Of(b.Name, i) ?? b.MaterialId) })];
        var first = parts.Find(b => !b.IsFluidOrAir && b.MaterialId != 0)?.MaterialId ?? road.FallbackMaterial;
        return new RoadProfile(first, parts, road.LevelElevation, road.SealEnds,
            road.Bridge is { } bridge ? bridge with { PierMaterialId = Take(Of(Piers) ?? 0) } : null);
    }

    public PlotProfile On(PlotProfile plot, Func<byte, bool> isAllowed)
    {
        byte Take(byte block) => block == 0 || isAllowed(block) ? block : (byte)0;
        List<CrossSectionBox> parts = [.. plot.PerimeterBoxes.Select((b, i) => b with { MaterialId = Take(Of(b.Name, i) ?? b.MaterialId) })];
        byte pad = Take(Of(Pad) ?? plot.PadMaterial), foundation = Take(Of(Foundation) ?? plot.PadFoundationMaterial);
        var first = parts.Find(b => !b.IsFluidOrAir && b.MaterialId != 0)?.MaterialId ?? (foundation != 0 ? foundation : pad != 0 ? pad : plot.FallbackMaterial);
        return new PlotProfile(first, pad, foundation, plot.PadThicknessCells, plot.FillPadToGround, plot.CarvePadAbove, plot.ElevationOffsetCells,
            plot.GateWidthCells, parts, plot.Steps, Take(Of(Steps) ?? 0), plot.Posts, plot.StepsInside);
    }
}

/// <summary>A variant that the player saved, as it is kept in the settings: "Roads::Street::Mossy::Curb=130;Roadway=21".</summary>
internal sealed record SavedVariant(PlannerTool Tool, string Style, string Name, PartBlocks Blocks)
{
    private static string Safe(string text) => text.Replace("::", ":").Replace('\n', ' ').Trim();

    public string Format() =>
        $"{Tool}::{Safe(Style)}::{Safe(Name)}::{string.Join(";", Blocks.All.Select(b => $"{b.Part}={b.Block}"))}";

    public static SavedVariant? Parse(string raw)
    {
        var fields = raw.Split("::");
        if (fields.Length != 4 || !Enum.TryParse<PlannerTool>(fields[0], out var tool) || fields[1].Trim().Length == 0 || fields[2].Trim().Length == 0) return null;
        var blocks = new PartBlocks();
        foreach (var part in fields[3].Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var end = part.LastIndexOf('=');
            if (end > 0 && byte.TryParse(part.AsSpan(end + 1), out var block)) blocks.Add(part[..end], block);
        }
        return new(tool, fields[1].Trim(), fields[2].Trim(), blocks);
    }

    public bool IsFor(PlannerTool tool, string style) => Tool == tool && Style.Equals(style, StringComparison.OrdinalIgnoreCase);
}

/// <summary>A style that the player saved. It has the biomes too: what each part is for tells which block it gets there.</summary>
internal sealed class PlayerStyle : PlanStyle
{
    private readonly RoadProfile? _road;
    private readonly PlotProfile? _plot;
    private readonly PlannerTool _tool;

    /// <summary>What its parts are for, once it was asked for a biome.</summary>
    private (Use[] Parts, Use Pad, Use Foundation)? _uses;

    public const string AsSaved = "Original";

    public PlayerStyle(string name, PlannerTool tool, RoadProfile? road, PlotProfile? plot)
        : base(name, [new StyleVariant(AsSaved) { Own = PartBlocks.From(road, plot) }], fit: null, was: "")
    {
        _tool = tool;
        _road = road;
        _plot = plot;
    }

    public List<CrossSectionBox> Parts => _road?.Boxes ?? _plot!.PerimeterBoxes;

    public override string NameWith(StyleVariant variant) => variant == Variants[0] ? Name : base.NameWith(variant);

    /// <param name="block">The block that a biome has for a use.</param>
    /// <param name="nameOf">The English name of a block.</param>
    public (RoadProfile? Road, PlotProfile? Plot) In(StyleVariant variant, Func<Use, byte> block, Func<byte, string?> nameOf, Func<byte, bool> isAllowed)
    {
        if (variant.Own is { } own) return (_road is null ? null : own.On(_road, isAllowed), _plot is null ? null : own.On(_plot, isAllowed));
        var parts = Parts;
        var uses = _uses ??= PartUses.Of(_tool, parts, _road, _plot, nameOf);
        var made = new PartBlocks();
        for (var i = 0; i < parts.Count; i++) made.Add(parts[i].Name, parts[i].IsFluidOrAir ? (byte)0 : block(uses.Parts[i]));
        if (_road is not null) return (made.On(_road, isAllowed), null);
        made.Add(PartBlocks.Pad, block(uses.Pad));
        made.Add(PartBlocks.Foundation, block(uses.Foundation));
        return (null, made.On(_plot!, isAllowed));
    }
}

/// <summary>What the parts of a player's style are for: as in the style that it was made from, unless the block it has now says
/// something else.</summary>
internal static class PartUses
{
    public static (Use[] Parts, Use Pad, Use Foundation) Of(PlannerTool tool, List<CrossSectionBox> parts, RoadProfile? road, PlotProfile? plot, Func<byte, string?> nameOf)
    {
        (LayoutPart[] Parts, Use Pad, Use Foundation)[] known = tool switch
        {
            PlannerTool.Plots => [.. PlotPreset.BuiltInSpecs.Select(o => (o.Parts, o.Pad, o.Foundation))],
            PlannerTool.Canals => [.. RoadPreset.CanalBuiltInSpecs.Select(o => (o.Parts, Road, Base))],
            PlannerTool.Bridges => [.. RoadPreset.BridgeBuiltInSpecs.Select(o => (o.Parts, Road, Base))],
            _ => [.. RoadPreset.BuiltInSpecs.Select(o => (o.Parts, Road, Base))],
        };
        // A part that the player gave another name is still at its place.
        static bool IsNamed(LayoutPart k, CrossSectionBox p) => k.Kind == p.Kind && k.Name == p.Name;
        static bool IsAt(LayoutPart k, CrossSectionBox p) => k.Kind == p.Kind && (k.MinX, k.MaxX, k.MinY, k.MaxY) == (p.MinX, p.MaxX, p.MinY, p.MaxY);
        // The one with the most parts in common is what it was made from.
        var from = known.MaxBy(o => parts.Count(p => Array.Exists(o.Parts, k => IsNamed(k, p) || IsAt(k, p))) * 100 - o.Parts.Length);

        var uses = new Use[parts.Count];
        for (var i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            if (part.IsFluidOrAir) continue;
            var usual = OfKind(tool, part.Kind);
            var use = (Array.Find(from.Parts, k => IsNamed(k, part)) ?? Array.Find(from.Parts, k => IsAt(k, part)))?.Use ?? usual;
            uses[i] = ByBlock(nameOf(road?.EffectiveMaterial(part) ?? plot!.EffectivePerimeterMaterial(part)), use, usual);
        }
        return plot is null ? (uses, Road, Base)
            : (uses, ByBlock(nameOf(plot.EffectivePadMaterial), from.Pad, Deck), ByBlock(nameOf(plot.EffectiveFoundationMaterial), from.Foundation, Base));
    }

    private static Use OfKind(PlannerTool tool, RoadBoxKind kind) => kind switch
    {
        RoadBoxKind.Roadway => tool == PlannerTool.Bridges ? Deck : Road,
        RoadBoxKind.Curb => Trim,
        RoadBoxKind.Sidewalk => Walk,
        RoadBoxKind.Wall => tool == PlannerTool.Canals ? Quay : Wall,
        RoadBoxKind.Median => Flowers,
        RoadBoxKind.Custom => Grass,
        _ => Base,
    };

    /// <summary>A hedge that the player made a wall is a wall, and a wall that is wood now is wood in every biome.</summary>
    private static Use ByBlock(string? block, Use use, Use usual)
    {
        if (block is null) return use;
        bool Has(string word) => block.Contains(word, StringComparison.OrdinalIgnoreCase);
        var growsHere = use is Flowers or Field or Grass or Soil;
        if (Has("Road Block")) return use is Walk or Deck or Soil ? use : Road;
        if (Has("Roof") || Has("Shingle")) return Roof;
        if (Has("Foliage")) return Hedge;
        if (Has("Luminescent") || Has("Carpet")) return use is Trim ? use : Strip;
        if (Has("Flower Soil")) return Flowers;
        if (Has("Farm Soil")) return growsHere ? use : Field;
        if (Has("Fertile") || Has("Moss")) return growsHere ? use : Grass;
        if (Has(" Dirt") || block.Equals("Dirt", StringComparison.OrdinalIgnoreCase) || (Has("Sand") && !Has("Sandstone"))) return growsHere ? use : Soil;
        if (Has(" Wood") || block.StartsWith("Wood", StringComparison.OrdinalIgnoreCase) || Has("Plaited")) return use is Wood or Beam or Rail or Quay ? use : Wood;
        if (Has("Copper") || Has("Bronze") || Has("Iron") || Has("Metal")) return use is Beam or Rail ? use : Metal;
        // Stone of some kind.
        if (!growsHere && use is not (Roof or Hedge or Wood or Beam or Rail or Strip or Metal)) return use;
        return usual is Flowers or Grass ? Walk : usual;
    }
}
