using static CityPlanner.Use;

namespace CityPlanner;

/// <summary>What a part of a style is for. A variant says which block each of these is made of.</summary>
internal enum Use : byte
{
    Road, Deck, Trim, Walk, Wall, Base, Quay, Bank, Roof, Wood, Beam, Rail, Soil, Grass, Flowers, Field, Hedge, Strip, Metal, Bed, Moss,
    /// <summary>Of the roofs in a plot: the edge of a sloped one, a flat one, and the edge of that.</summary>
    Ridge, Slab, Eaves,
}

/// <summary>A part of a style's shape, without a material.</summary>
internal sealed record LayoutPart(string Name, RoadBoxKind Kind, int MinX, int MaxX, int MinY, int MaxY, Use Use, bool Mirror, bool FillToGround, bool CarveAbove)
{
    public PartRun Run { get; init; }
    public int Every { get; init; } = 8;
    public int Post { get; init; } = 2;

    public CrossSectionBox Box(Func<Use, byte> block) =>
        new CrossSectionBox(Name, Kind, MinX, MaxX, MinY, MaxY, Kind is RoadBoxKind.Water or RoadBoxKind.Carve ? (byte)0 : block(Use), Mirror, FillToGround, CarveAbove)
        {
            Run = Run, EveryCells = Every, PostCells = Post,
        }.Clamped();
}

/// <summary>A set of materials for a style: "Cobble", or a biome. Every style has the biomes.</summary>
/// <param name="was">What a style with these materials was called before. Several are divided by |.</param>
internal sealed class StyleVariant(string name, string was = "")
{
    private readonly Dictionary<Use, string> _blocks = [];

    public string Name => name;
    public string Was => was;

    /// <summary>The blocks of a variant that the player saved, or of a saved style as it was saved. Null: it comes with the mod.</summary>
    public PartBlocks? Own { get; init; }
    public bool IsBiome => Own is null && Array.Exists(Biomes, b => b.Name == name);

    /// <summary>What lies in a plot has the materials of the plot's style in it.</summary>
    public const string SameName = "Same as Style";
    public bool IsSame { get; private init; }

    /// <summary>The materials of a style, for what lies in the plot. What the style itself has no use for comes from the biome that is
    /// most like it.</summary>
    public static StyleVariant SameAs(StyleVariant style)
    {
        static bool Share(string? a, string? b) => a is not null && b is not null && a.Split('|').Intersect(b.Split('|')).Any();
        int Alike(StyleVariant biome) => style._blocks.Sum(o =>
            Share(o.Value, biome.Named(o.Key)) ? 2 : biome._blocks.Values.Any(block => Share(o.Value, block)) ? 1 : 0);
        var made = new StyleVariant(SameName) { IsSame = true };
        foreach (var from in (StyleVariant[])[Biomes.MaxBy(Alike)!, style])
            foreach (var (use, block) in from._blocks) made[use] = block;
        return made;
    }

    /// <summary>The English name of the block. Of several, divided by |, it is the first one the player may use.</summary>
    public string this[Use use] { set => _blocks[use] = value; }

    /// <summary>The blocks to try for a part, the best first.</summary>
    public string[] BlocksFor(Use use)
    {
        return [.. Named(use)?.Split('|') ?? [], .. StyleBlocks.Instead(use)];
    }

    /// <summary>Whether it says what such a part is made of.</summary>
    public bool Has(Use use) => Named(use) is not null;

    private string? Named(Use use) => _blocks.TryGetValue(use, out var named) ? named : use switch
    {
        Rail => Named(Beam),
        Ridge => Named(Rail),
        Slab => Named(Wood),
        Eaves => Named(Roof),
        Quay or Bank => Named(Base),
        _ => null,
    };

    /// <summary>The same variant with some other blocks, for a style that they look better on.</summary>
    public StyleVariant With(StyleVariant other)
    {
        var both = new StyleVariant(name, other.Was.Length > 0 ? other.Was : was);
        foreach (var (use, block) in _blocks) both[use] = block;
        foreach (var (use, block) in other._blocks) both[use] = block;
        return both;
    }

    /// <summary>One for each biome, from what its people build with.</summary>
    public static readonly StyleVariant[] Biomes =
    [
        new("Springlands")
        {
            [Road] = "Smooth Stone Road Block", [Deck] = "Regular Stone Block", [Trim] = "Refined Stone Block", [Walk] = "Rough Stone Block",
            [Wall] = "Regular Stone Block", [Base] = "Rough Stone Block", [Quay] = "Regular Stone Block", [Roof] = "Stone Shingle Roof Block",
            [Wood] = "Tarred Wood Block", [Beam] = "Shroud Wood Block", [Rail] = "Stone Shingle Roof Block", [Ridge] = "Tarred Wood Block",
            [Soil] = "Springlands Dirt", [Grass] = "Fertile Springlands Dirt", [Flowers] = "Flower Soil", [Field] = "Farm Soil", [Hedge] = "Foliage", [Moss] = "Moss",
            [Strip] = "Fertile Springlands Dirt", [Metal] = "Copper Block", [Bed] = "Springlands Rubble|Rubble",
        },
        new("Revelwood")
        {
            [Road] = "Rocky Stone Road Block", [Deck] = "Citywall Block", [Trim] = "Fired Bricks Block", [Walk] = "Weathered Stone Block",
            [Wall] = "Fired Bricks Block", [Base] = "Citywall Block", [Roof] = "Roof Tiles Block",
            [Wood] = "Ornate Wood Block", [Beam] = "Fired Bricks Block", [Rail] = "Roof Tiles Block", [Ridge] = "Ornate Wood Block",
            [Soil] = "Revelwood Dirt", [Grass] = "Fertile Revelwood Dirt", [Flowers] = "Flower Soil", [Field] = "Farm Soil", [Hedge] = "Foliage", [Moss] = "Moss",
            [Strip] = "Fired Bricks Block", [Metal] = "Copper Block", [Bed] = "Revelwood Rubble|Rubble",
        },
        new("Nomad Highlands")
        {
            [Road] = "Limestone Road Block", [Deck] = "Mixed Sandstone Block", [Trim] = "Limestone Block",
            [Walk] = "Rough Sandstone Block|Mixed Sandstone Block", [Wall] = "Limestone Block", [Base] = "Mixed Sandstone Block",
            [Quay] = "Limestone Block", [Roof] = "Shell Limestone Shingles|Roof Tiles Block",
            [Wood] = "Plaited Block", [Beam] = "Limestone Block", [Rail] = "Shell Limestone Shingles|Roof Tiles Block", [Ridge] = "Bronze Block",
            [Soil] = "Nomad Highlands Dirt", [Grass] = "Fertile Nomad Highlands Dirt", [Flowers] = "Flower Soil", [Field] = "Farm Soil", [Hedge] = "Foliage", [Moss] = "Moss",
            [Strip] = "Plaited Block", [Metal] = "Bronze Block", [Bed] = "Nomad Highlands Rubble|Rubble",
        },
        new("Kindlewastes")
        {
            [Road] = "Shell Limestone Road Block|Limestone Road Block", [Deck] = "Regular Sandstone Block", [Trim] = "Desert Temple Block|Rough Sandstone Block",
            [Walk] = "Refined Sandstone Block", [Wall] = "Desert City Wall|Refined Sandstone Block", [Base] = "Rough Sandstone Block",
            [Roof] = "Desert Shingle Roof Block", [Wood] = "Palm Wood Block",
            [Beam] = "Desert Temple Block|Rough Sandstone Block", [Rail] = "Desert Shingle Roof Block", [Ridge] = "Palm Wood Block",
            [Soil] = "Sand", [Grass] = "Fertile Kindlewastes Sand", [Flowers] = "Flower Soil", [Field] = "Farm Soil", [Hedge] = "Foliage", [Moss] = "Moss",
            [Strip] = "Red Marble Block|Fired Bricks Block", [Metal] = "Bronze Block", [Bed] = "Kindlewastes Rubble|Rubble",
        },
        new("Blackmire")
        {
            [Road] = "Dirt Road Block", [Deck] = "Temple Stones|Rough Stone Block", [Trim] = "Rough Flintstone Block",
            [Walk] = "Weathered Stone Block", [Wall] = "Mycelium Overgrown Block|Roughly Cut Stone Block", [Base] = "Temple Stones|Rough Stone Block",
            [Roof] = "Granite Shingle Roof Block|Tarred Shingle Roof Block", [Wood] = "Shroud Wood Block", [Beam] = "Tarred Wood Block", [Ridge] = "Tarred Shingle Roof Block",
            [Soil] = "Blackmire Dirt", [Grass] = "Fertile Blackmire Dirt", [Flowers] = "Flower Soil", [Field] = "Farm Soil", [Hedge] = "Foliage", [Moss] = "Moss",
            [Strip] = "Green Luminescent Block", [Metal] = "Copper Block", [Bed] = "Blackmire Rubble|Rubble",
        },
        new("Albaneve Summits")
        {
            [Road] = "Granite Rubble Road Block", [Deck] = "Polished Granite Block|Granite Block", [Trim] = "Highly Polished Stone Block|Refined Stone Block",
            [Walk] = "Granite Block", [Wall] = "Granite Block", [Base] = "Granite Block", [Quay] = "Polished Granite Block|Granite Block",
            [Roof] = "Granite Ornamented Roof Block|Granite Shingle Roof Block",
            [Wood] = "Conifer Wood Block", [Beam] = "Tarred Wood Block", [Rail] = "Granite Ornamented Roof Block|Granite Shingle Roof Block", [Ridge] = "Conifer Wood Block",
            [Soil] = "Albaneve Summits Dirt", [Grass] = "Moss", [Flowers] = "Flower Soil", [Field] = "Farm Soil", [Hedge] = "Foliage", [Moss] = "Fertile Springlands Dirt",
            [Strip] = "Blue Luminescent Block", [Metal] = "Iron Block", [Bed] = "Granite|Rubble",
        },
        new("Veilwater Basin")
        {
            [Road] = "Shell Limestone Road Block", [Deck] = "Shell Limestone Block", [Trim] = "Drak Temple Block", [Walk] = "Castle Block|Refined Stone Block",
            [Wall] = "Castle Block|Shell Limestone Block", [Base] = "Shell Limestone Block", [Roof] = "Castle Roof Block|Shell Limestone Shingles",
            [Wood] = "Bamboo Wood Block", [Beam] = "Palm Wood Block", [Ridge] = "Shell Limestone Shingles",
            [Soil] = "Veilwater Basin Sand", [Grass] = "Fertile Veilwater Basin Dirt", [Flowers] = "Flower Soil", [Field] = "Farm Soil", [Hedge] = "Foliage", [Moss] = "Moss",
            [Strip] = "Red Carpet Block", [Metal] = "Bronze Block", [Bed] = "Veilwater Basin Rubble|Rubble",
        },
        new("Cinder's Cradle")
        {
            [Road] = "Ancient Road Block", [Deck] = "Ancient Dungeon Block", [Trim] = "Obsidian Block|Ancient Dungeon Block",
            [Walk] = "Weathered Ancient Stone Block|Ancient Dungeon Block", [Wall] = "Ancient Dungeon Block", [Base] = "Ancient Dungeon Block",
            [Roof] = "Tarred Shingle Roof Block", [Wood] = "Tarred Wood Block", [Beam] = "Metal Block", [Ridge] = "Copper Block",
            [Soil] = "Cinder's Cradle Dirt", [Grass] = "Fertile Cinder's Cradle Dirt|Fertile Altered Dirt", [Flowers] = "Flower Soil", [Field] = "Basalt Farm Soil|Farm Soil", [Hedge] = "Foliage", [Moss] = "Moss",
            [Strip] = "Yellow Luminescent Block", [Metal] = "Copper Block", [Bed] = "Cinder's Cradle Rubble|Rubble",
        },
    ];
}

/// <summary>A style: a shape, and the variants it can have. It comes with the mod, or the player saved it. Settings and built
/// roads refer to them by name, "Street, Cobble", so a name that changes stays known as what it was.</summary>
/// <param name="own">Its own variants. The first one is what it looks like at first.</param>
/// <param name="fit">Other blocks for some of its biomes.</param>
/// <param name="biomes">Its biomes, when they are those of another style.</param>
internal abstract class PlanStyle(string name, StyleVariant[] own, StyleVariant[]? fit, string was, StyleVariant[]? biomes = null)
{
    private (string Name, StyleVariant Variant)[]? _names;

    public string Name => name;

    /// <summary>How many of the variants are its own. The biomes come after them.</summary>
    public int OwnCount => own.Length;

    public StyleVariant[] Variants { get; } =
        [.. own, .. biomes ?? StyleVariant.Biomes.Select(b => fit is not null && Array.Find(fit, f => f.Name == b.Name) is { } other ? b.With(other) : b)];

    /// <summary>What the lists are sorted by: how wide it is, and then its lanes or its water. For a plot, how high its edge is.</summary>
    public virtual (float, float) Size => default;

    public virtual string NameWith(StyleVariant variant) => $"{name}, {variant.Name}";

    private (string Name, StyleVariant Variant)[] Names => _names ??=
    [
        .. Variants.Select(v => (NameWith(v), v)),
        .. Variants.Where(v => v.Was.Length > 0 && this is not PlayerStyle).SelectMany(v => v.Was.Split('|').Select(was => (was, v))),
        (name, Variants[0]),
        .. was.Length > 0 ? [(was, Variants[0])] : Array.Empty<(string, StyleVariant)>(),
    ];

    /// <summary>What a name stands for, or what "Street, Cobble, Dirt Curb" was made from. The length is how much of it that is.</summary>
    /// <param name="saved">The variants that the player saved for a style.</param>
    public static (PlanStyle Style, StyleVariant Variant, int Length)? Named(IEnumerable<PlanStyle> styles, string name,
        Func<PlanStyle, IReadOnlyList<StyleVariant>>? saved = null)
    {
        (PlanStyle Style, StyleVariant Variant, int Length)? found = null;
        void Look(PlanStyle style, string known, StyleVariant variant)
        {
            if (known.Length > (found?.Length ?? 0) && Starts(name, known)) found = (style, variant, known.Length);
        }
        foreach (var style in styles)
        {
            foreach (var variant in saved?.Invoke(style) ?? []) Look(style, style.NameWith(variant), variant);
            foreach (var (known, variant) in style.Names) Look(style, known, variant);
        }
        return found;
    }

    /// <summary>Whether a name is this one, or one that was made from it.</summary>
    public static bool Starts(string name, string known) =>
        name.StartsWith(known, StringComparison.OrdinalIgnoreCase) && (name.Length == known.Length || name[known.Length] == ',');
}

internal sealed class RoadStyle(string name, LayoutPart[] parts, StyleVariant[] own, StyleVariant[]? fit = null, BridgeSpec? bridge = null, string was = "")
    : PlanStyle(name, own, fit, was)
{
    public BridgeSpec? Bridge => bridge;

    public LayoutPart[] Parts => parts;

    public override (float, float) Size => new RoadProfile(1, Build(_ => 1)) is var road ? (road.TotalWidthMetres, road.ChannelWidthMetres) : default;

    public List<CrossSectionBox> Build(Func<Use, byte> block) => [.. parts.Select(p => p.Box(block))];
}

/// <param name="gate">How wide the gate is, in cells of 0.5 m.</param>
/// <param name="lift">How far the plot is above or below the ground, in cells. A pond's water is that deep.</param>
/// <param name="shore">From 0 it's a pond: how wide its sloping shore is, in cells. Its foundation is the shore.</param>
/// <param name="uneven">How uneven a pond's edge is, from 0 to 10.</param>
/// <param name="interior">What lies inside as it comes, in the materials of the style.</param>
/// <param name="group">For an interior: which kind it is.</param>
/// <param name="layout">For an interior: what is laid out on its floor.</param>
/// <param name="walk">A covered walk behind its edge.</param>
internal sealed class PlotStyle(string name, Use pad, Use foundation, int gate, LayoutPart[] parts, StyleVariant[] own, StyleVariant[]? fit = null,
    int lift = 0, int padThickness = 1, bool posts = false, string was = "", int shore = PlotProfile.NoPond, int uneven = 0,
    string interior = PlotProfile.Plain, InteriorGroup group = InteriorGroup.Plain, InteriorLayout? layout = null, CoveredWalk? walk = null) : PlanStyle(name, own, fit, was)
{
    public LayoutPart[] Parts => parts;

    /// <summary>What an interior lays out on the floor, without blocks.</summary>
    public InteriorLayout? Layout => layout;

    /// <summary>Its covered walk, without blocks.</summary>
    public CoveredWalk? Walk => walk;

    /// <summary>Which of the lists of interiors it is in.</summary>
    public InteriorGroup Group => group;

    /// <summary>With those of what lies inside as it comes.</summary>
    public LayoutPart[] AllParts => [.. PlotPreset.FloorParts(interior), .. parts];

    /// <summary>The name of what lies inside as it comes.</summary>
    public string Interior => $"{interior}, {StyleVariant.SameName}";

    public bool IsPond => shore >= 0;

    /// <summary>It has nothing of its own to make of something else.</summary>
    public bool HasVariants => OwnCount > 0;

    public override string NameWith(StyleVariant variant) => HasVariants ? base.NameWith(variant) : Name;

    public Use Pad => pad;

    public Use Foundation => foundation;

    // The ground is at 1 in a plot. The plain one comes first, and ponds after what has none.
    public override (float, float) Size => shore >= 0 ? (100, shore) : parts.Length == 0 ? (-100, 0)
        : (lift < 0 ? lift : lift + Math.Max(parts.Max(p => p.MaxY) - 1, walk is null ? 0 : walk.HeightCells + 2), 0);

    public PlotProfile Build(Func<Use, byte> block)
    {
        List<CrossSectionBox> boxes = [.. AllParts.Select(p => p.Box(block))];
        return new PlotProfile(
            boxes.Find(b => b.Kind == RoadBoxKind.Wall)?.MaterialId ?? block(pad), block(pad), block(foundation),
            padThicknessCells: padThickness,
            fillPadToGround: true,
            carvePadAbove: true,
            elevationOffsetCells: lift,
            gateWidthCells: gate,
            perimeterBoxes: boxes,
            posts: posts,
            shoreCells: shore,
            uneven: uneven,
            interior: IsPond ? "" : Interior,
            layout: layout?.In(fill => block(InteriorLayout.UseOf(fill, layout.HasFlatRoofs))),
            walk: walk?.In(fill => walk.Uses(fill) ? block(walk.UseOf(fill)) : (byte)0));
    }
}
