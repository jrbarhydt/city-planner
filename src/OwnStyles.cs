using static CityPlanner.Use;

namespace CityPlanner;

/// <summary>Which block each part of a style has, by the parts' names. What isn't a part of its own, like a plot's pad, has a
/// name with a star.</summary>
internal sealed class PartBlocks
{
    public const string Pad = "*pad", Foundation = "*foundation", Steps = "*steps", Piers = "*piers";

    /// <summary>What a fill of a layout is kept as.</summary>
    public static string NameOf(Fill fill) => $"*{fill.ToString().ToLowerInvariant()}";

    /// <summary>The same for a part of a covered walk.</summary>
    public static string NameOfWalk(Fill fill) => $"*walk-{fill.ToString().ToLowerInvariant()}";

    private readonly List<(string Part, byte Block)> _blocks = [];

    public IReadOnlyList<(string Part, byte Block)> All => _blocks;

    public void Add(string part, byte block) => _blocks.Add((Key(part), block));

    private static string Key(string part) => Names.Clean(part.Replace(';', ',').Replace('=', '-'));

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
        if (plot.Layout is { } layout)
            foreach (var fill in InteriorLayout.WithBlocks)
                if (layout[fill] != 0) made.Add(NameOf(fill), layout[fill]);
        if (plot.Walk is { } walk)
            foreach (var fill in CoveredWalk.WithBlocks)
                if (walk[fill] != 0) made.Add(NameOfWalk(fill), walk[fill]);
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
        var made = plot.With(first, pad, foundation, Take(Of(Steps) ?? 0), parts, plot.Pond?.Clone(), plot.Layout?.In(fill => Take(Of(NameOf(fill)) ?? plot.Layout[fill])));
        made.Walk = plot.Walk?.In(fill => Take(Of(NameOfWalk(fill)) ?? plot.Walk[fill]));
        return made;
    }
}

/// <summary>A variant that the player saved, as it is kept in the settings: "Roads::Street::Mossy::Curb=130;Roadway=21".</summary>
internal sealed record SavedVariant(PlannerTool Tool, string Style, string Name, PartBlocks Blocks)
{
    public string Format() =>
        $"{Tool}::{Names.Clean(Style)}::{Names.Clean(Name)}::{string.Join(";", Blocks.All.Select(b => $"{b.Part}={b.Block}"))}";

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

/// <summary>A style that the player saved. It has the variants of the style that it was made from, and the biomes: what each part is
/// for tells which block it gets there.</summary>
internal sealed class PlayerStyle : PlanStyle
{
    private readonly RoadProfile? _road;
    private readonly PlotProfile? _plot;
    private readonly PlannerTool _tool;

    /// <summary>What its parts are for, once it was asked for another variant.</summary>
    private PartUses? _uses;

    public const string AsSaved = "Original";

    public StyleOrigin Origin { get; }

    /// <summary>The built-in style that it was made from.</summary>
    public PlanStyle? Parent { get; }

    public PlayerStyle(string name, PlannerTool tool, RoadProfile? road, PlotProfile? plot, StyleOrigin origin, PlanStyle? parent)
        : base(name,
            [new StyleVariant(origin.Start.Length > 0 ? origin.Start : AsSaved) { Own = PartBlocks.From(road, plot) }, .. From(parent?.Variants.Take(parent.OwnCount), origin) ?? []],
            fit: null, was: "", From(parent?.Variants.Skip(parent.OwnCount), origin))
    {
        Origin = origin;
        Parent = parent;
        _tool = tool;
        _road = road;
        _plot = plot;
    }

    private static StyleVariant[]? From(IEnumerable<StyleVariant>? variants, StyleOrigin origin) =>
        variants is null ? null : [.. variants.Where(v => !origin.Without.Contains(v.Name))];

    public List<CrossSectionBox> Parts => _road?.Boxes ?? _plot!.PerimeterBoxes;

    public override string NameWith(StyleVariant variant) => variant == Variants[0] ? Name : base.NameWith(variant);

    /// <summary>What lies inside, as it was saved.</summary>
    public string Interior => _plot?.Interior ?? "";

    /// <summary>It is a floor with something laid out on it, and not a pond.</summary>
    public bool HasLayout => _plot is { Layout: not null };

    private PartUses UsesBy(Func<byte, string?> nameOf) => _uses ??= PartUses.Of(_tool, Parts, _road, _plot, Parent, nameOf);

    /// <summary>What the floor of the plot is for.</summary>
    public Use Floor(Func<byte, string?> nameOf) => UsesBy(nameOf).Pad;

    /// <summary>What it is made of, by what each part is for.</summary>
    public IEnumerable<(Use Use, byte? Block)> Made(PartBlocks blocks, Func<byte, string?> nameOf)
    {
        var uses = UsesBy(nameOf);
        if (_plot?.Walk is { } walk)
            foreach (var fill in walk.Used) yield return (walk.UseOf(fill), blocks.Of(PartBlocks.NameOfWalk(fill)));
        yield return (uses.Foundation, blocks.Of(PartBlocks.Foundation));
        for (var i = 0; i < Parts.Count; i++)
            if (!Parts[i].IsFluidOrAir) yield return (uses.Parts[i].Use, blocks.Of(Parts[i].Name, i));
        yield return (uses.Pad, blocks.Of(PartBlocks.Pad));
    }

    /// <param name="block">The block that the variant has for a use.</param>
    /// <param name="nameOf">The English name of a block.</param>
    public (RoadProfile? Road, PlotProfile? Plot) In(StyleVariant variant, Func<Use, byte> block, Func<byte, string?> nameOf, Func<byte, bool> isAllowed)
    {
        if (variant.Own is { } own) return (_road is null ? null : own.On(_road, isAllowed), _plot is null ? null : own.On(_plot, isAllowed));
        var parts = Parts;
        var uses = UsesBy(nameOf);
        byte BlockOf(int i)
        {
            if (parts[i].IsFluidOrAir) return 0;
            // One that the player added stays as it is where the variant has nothing for it.
            return uses.Parts[i] is { Added: true } added && !variant.Has(added.Use) ? _road?.EffectiveMaterial(parts[i]) ?? _plot!.EffectivePerimeterMaterial(parts[i])
                : block(uses.Parts[i].Use);
        }
        var made = new PartBlocks();
        for (var i = 0; i < parts.Count; i++) made.Add(parts[i].Name, BlockOf(i));
        if (_road is not null) return (made.On(_road, isAllowed), null);
        made.Add(PartBlocks.Pad, block(uses.Pad));
        made.Add(PartBlocks.Foundation, block(uses.Foundation));
        if (_plot!.Layout is { } layout)
            foreach (var fill in InteriorLayout.WithBlocks) made.Add(PartBlocks.NameOf(fill), block(InteriorLayout.UseOf(fill, layout.HasFlatRoofs)));
        return (null, made.On(_plot, isAllowed));
    }
}

/// <summary>What the parts of a player's style are for.</summary>
internal sealed record PartUses((Use Use, bool Added)[] Parts, Use Pad, Use Foundation)
{
    /// <summary>A part that came with a style is for the same as there. One that the player added goes by its kind and its block.</summary>
    /// <param name="parent">The style that it was made from. Not known: the one that is most like it, and all parts go by their block too.</param>
    public static PartUses Of(PlannerTool tool, List<CrossSectionBox> parts, RoadProfile? road, PlotProfile? plot, PlanStyle? parent, Func<byte, string?> nameOf)
    {
        var from = parent ?? MostLike(tool, parts).Style;
        // What lies inside can be something else than what the style comes with.
        var known = plot is { IsPond: false } && from is PlotStyle edge ? [.. PlotPreset.FloorParts(plot.Interior), .. edge.Parts] : LayoutOf(from);
        var origins = PlannerMode.OriginsOf(parts, [.. known.Select(k => k.Box(_ => 1))]);
        var uses = new (Use, bool)[parts.Count];
        for (var i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            if (part.IsFluidOrAir) continue;
            var usual = OfKind(tool, part.Kind);
            Use? same = origins[i] >= 0 ? known[origins[i]].Use : null;
            uses[i] = parent is not null && same is { } use ? (use, false)
                : (ByBlock(nameOf(road?.EffectiveMaterial(part) ?? plot!.EffectivePerimeterMaterial(part)), same ?? usual, usual), true);
        }
        if (plot is null) return new(uses, Road, Base);
        if (parent is PlotStyle p) return new(uses, p.Pad, p.Foundation);
        var like = (PlotStyle)from;
        return new(uses, ByBlock(nameOf(plot.EffectivePadMaterial), like.Pad, Deck), ByBlock(nameOf(plot.EffectiveFoundationMaterial), like.Foundation, Base));
    }

    /// <summary>The built-in style that these parts were made from: at least half of them are still like there.</summary>
    public static PlanStyle? MadeFrom(PlannerTool tool, List<CrossSectionBox> parts) =>
        MostLike(tool, parts) is var (style, common) && common * 2 >= Math.Max(parts.Count, LayoutOf(style).Length) ? style : null;

    private static LayoutPart[] LayoutOf(PlanStyle style) => style is PlotStyle plot ? plot.IsPond ? plot.Parts : plot.AllParts : ((RoadStyle)style).Parts;

    private static (PlanStyle Style, int Common) MostLike(PlannerTool tool, List<CrossSectionBox> parts)
    {
        PlanStyle[] all = tool switch
        {
            PlannerTool.Plots => PlotPreset.BuiltInSpecs,
            PlannerTool.Interiors => [.. PlotPreset.BuiltInInteriors.Where(o => o.IsPond)], // only ponds are saved by themselves
            PlannerTool.Canals => RoadPreset.CanalBuiltInSpecs,
            PlannerTool.Bridges => RoadPreset.BridgeBuiltInSpecs,
            _ => RoadPreset.BuiltInSpecs,
        };
        // A part that the player gave another name is still at its place.
        static bool IsLike(LayoutPart k, CrossSectionBox p) =>
            k.Kind == p.Kind && (k.Name == p.Name || (k.MinX, k.MaxX, k.MinY, k.MaxY) == (p.MinX, p.MaxX, p.MinY, p.MaxY));
        int Common(PlanStyle style) => parts.Count(p => Array.Exists(LayoutOf(style), k => IsLike(k, p)));
        var most = all.MaxBy(o => Common(o) * 100 - LayoutOf(o).Length)!;
        return (most, Common(most));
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
