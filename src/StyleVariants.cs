using static CityPlanner.Use;

namespace CityPlanner;

/// <summary>What a part of a built-in style is. A variant says which block each of these is made of.</summary>
internal enum Use : byte
{
    Road, Deck, Trim, Walk, Wall, Base, Quay, Roof, Wood, Beam, Rail, Soil, Grass, Flowers, Field, Hedge, Strip, Metal,
}

/// <summary>A part of a style's shape, without a material.</summary>
internal sealed record LayoutPart(string Name, RoadBoxKind Kind, int MinX, int MaxX, int MinY, int MaxY, Use Use, bool Mirror, bool FillToGround, bool CarveAbove)
{
    public CrossSectionBox Box(Func<Use, byte> block) =>
        new(Name, Kind, MinX, MaxX, MinY, MaxY, Kind is RoadBoxKind.Water or RoadBoxKind.Carve ? (byte)0 : block(Use), Mirror, FillToGround, CarveAbove);
}

/// <summary>A set of materials for a style: "Cobble", or a biome. Every style has the biomes.</summary>
/// <param name="was">What a style with these materials was called when it was one of its own.</param>
internal sealed class StyleVariant(string name, string was = "")
{
    private readonly Dictionary<Use, string> _blocks = [];

    public string Name => name;
    public string Was => was;
    public bool IsBiome => Array.Exists(Biomes, b => b.Name == name);

    /// <summary>The English name of the block. Of several, divided by |, it is the first one the player may use.</summary>
    public string this[Use use] { set => _blocks[use] = value; }

    /// <summary>The blocks to try for a part, the best first.</summary>
    public string[] BlocksFor(Use use)
    {
        if (!_blocks.TryGetValue(use, out var named) && use is Rail) _blocks.TryGetValue(Beam, out named);
        if (named is null && use is Quay) _blocks.TryGetValue(Base, out named);
        return [.. named?.Split('|') ?? [], .. StyleBlocks.Instead(use)];
    }

    /// <summary>The same variant with some other blocks, for a style that they look better on.</summary>
    public StyleVariant With(StyleVariant other)
    {
        var both = new StyleVariant(name, was);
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
            [Wood] = "Refined Wood Block", [Beam] = "Rough Wood Block",
            [Soil] = "Springlands Dirt", [Grass] = "Fertile Springlands Dirt", [Flowers] = "Flower Soil", [Field] = "Farm Soil", [Hedge] = "Foliage",
            [Strip] = "Red Carpet Block", [Metal] = "Copper Block",
        },
        new("Revelwood")
        {
            [Road] = "Rocky Stone Road Block", [Deck] = "Citywall Block", [Trim] = "Fired Bricks Block", [Walk] = "Weathered Stone Block",
            [Wall] = "Fired Bricks Block", [Base] = "Citywall Block", [Roof] = "Roof Tiles Block",
            [Wood] = "Ornate Wood Block|Rough Wood Block", [Beam] = "Refined Wood Block",
            [Soil] = "Revelwood Dirt", [Grass] = "Fertile Revelwood Dirt", [Flowers] = "Flower Soil", [Field] = "Farm Soil", [Hedge] = "Foliage",
            [Strip] = "Fired Bricks Block", [Metal] = "Copper Block",
        },
        new("Nomad Highlands")
        {
            [Road] = "Limestone Road Block", [Deck] = "Mixed Sandstone Block", [Trim] = "Limestone Block",
            [Walk] = "Rough Sandstone Block|Mixed Sandstone Block", [Wall] = "Limestone Block", [Base] = "Mixed Sandstone Block",
            [Quay] = "Limestone Block", [Roof] = "Straw Roof Block",
            [Wood] = "Plaited Block|Refined Wood Block", [Beam] = "Rough Wood Block",
            [Soil] = "Nomad Highlands Dirt", [Grass] = "Fertile Nomad Highlands Dirt", [Flowers] = "Flower Soil", [Field] = "Farm Soil", [Hedge] = "Foliage",
            [Strip] = "Plaited Block", [Metal] = "Bronze Block",
        },
        new("Kindlewastes")
        {
            [Road] = "Shell Limestone Road Block|Limestone Road Block", [Deck] = "Regular Sandstone Block", [Trim] = "Desert Temple Block|Rough Sandstone Block",
            [Walk] = "Refined Sandstone Block", [Wall] = "Desert City Wall|Refined Sandstone Block", [Base] = "Rough Sandstone Block",
            [Roof] = "Desert Shingle Roof Block", [Wood] = "Palm Wood Block", [Beam] = "Rough Wood Block",
            [Soil] = "Sand", [Grass] = "Fertile Kindlewastes Sand", [Flowers] = "Flower Soil", [Field] = "Farm Soil", [Hedge] = "Foliage",
            [Strip] = "Desert Shingle Roof Block", [Metal] = "Bronze Block",
        },
        new("Blackmire")
        {
            [Road] = "Dirt Road Block", [Deck] = "Temple Stones|Weathered Stone Block", [Trim] = "Mycelium Overgrown Block|Roughly Cut Stone Block",
            [Walk] = "Weathered Stone Block", [Wall] = "Mycelium Overgrown Block|Weathered Stone Block", [Base] = "Temple Stones|Rough Flintstone Block",
            [Roof] = "Granite Shingle Roof Block|Tarred Shingle Roof Block", [Wood] = "Shroud Wood Block", [Beam] = "Tarred Wood Block",
            [Soil] = "Blackmire Dirt", [Grass] = "Fertile Blackmire Dirt", [Flowers] = "Fertile Blackmire Dirt", [Field] = "Farm Soil", [Hedge] = "Moss",
            [Strip] = "Green Luminescent Block", [Metal] = "Copper Block",
        },
        new("Albaneve Summits")
        {
            [Road] = "Granite Rubble Road Block", [Deck] = "Polished Granite Block|Granite Block", [Trim] = "Highly Polished Stone Block|Refined Stone Block",
            [Walk] = "Granite Block", [Wall] = "Granite Block", [Base] = "Granite Block", [Quay] = "Polished Granite Block|Granite Block",
            [Roof] = "Granite Ornamented Roof Block|Granite Shingle Roof Block",
            [Wood] = "Conifer Wood Block", [Beam] = "Tarred Wood Block",
            [Soil] = "Albaneve Summits Dirt", [Grass] = "Snow", [Flowers] = "Moss", [Field] = "Farm Soil", [Hedge] = "Ice",
            [Strip] = "Blue Luminescent Block", [Metal] = "Iron Block",
        },
        new("Veilwater Basin")
        {
            [Road] = "Shell Limestone Road Block", [Deck] = "Shell Limestone Block", [Trim] = "Drak Temple Block", [Walk] = "Castle Block|Refined Stone Block",
            [Wall] = "Castle Block|Shell Limestone Block", [Base] = "Shell Limestone Block", [Roof] = "Castle Roof Block|Shell Limestone Shingles",
            [Wood] = "Bamboo Wood Block", [Beam] = "Palm Wood Block",
            [Soil] = "Veilwater Basin Sand", [Grass] = "Fertile Veilwater Basin Dirt", [Flowers] = "Flower Soil", [Field] = "Farm Soil", [Hedge] = "Foliage",
            [Strip] = "Gold Coins|Red Carpet Block", [Metal] = "Bronze Block",
        },
        new("Cinder's Cradle")
        {
            [Road] = "Ancient Road Block", [Deck] = "Ancient Dungeon Block", [Trim] = "Obsidian Block|Ancient Dungeon Block",
            [Walk] = "Weathered Ancient Stone Block|Ancient Dungeon Block", [Wall] = "Ancient Dungeon Block", [Base] = "Ancient Dungeon Block",
            [Roof] = "Tarred Straw Block|Tarred Shingle Roof Block", [Wood] = "Tarred Wood Block", [Beam] = "Metal Block",
            [Soil] = "Cinder's Cradle Dirt", [Grass] = "Fertile Altered Dirt", [Flowers] = "Fertile Altered Dirt", [Field] = "Basalt Farm Soil|Farm Soil", [Hedge] = "Basalt",
            [Strip] = "Yellow Luminescent Block", [Metal] = "Copper Block",
        },
    ];
}

/// <summary>A style that comes with the mod: a shape, and the variants it can have. Players' settings and built roads refer to
/// them by name, "Street, Cobble", so a name that changes stays known as what it was.</summary>
/// <param name="own">Its own variants. The first one is what it looks like at first.</param>
/// <param name="fit">Other blocks for some of its biomes.</param>
internal abstract class BuiltInStyle(string name, StyleVariant[] own, StyleVariant[]? fit, string was)
{
    private (string Name, StyleVariant Variant)[]? _names;

    public string Name => name;

    public StyleVariant[] Variants { get; } =
        [.. own, .. StyleVariant.Biomes.Select(b => fit is not null && Array.Find(fit, f => f.Name == b.Name) is { } other ? b.With(other) : b)];

    public string NameWith(StyleVariant variant) => $"{name}, {variant.Name}";

    public StyleVariant? Find(string variant) => Array.Find(Variants, v => v.Name.Equals(variant, StringComparison.OrdinalIgnoreCase));

    private (string Name, StyleVariant Variant)[] Names => _names ??=
    [
        .. Variants.Select(v => (NameWith(v), v)),
        .. Variants.Where(v => v.Was.Length > 0).Select(v => (v.Was, v)),
        (name, Variants[0]),
        .. was.Length > 0 ? [(was, Variants[0])] : Array.Empty<(string, StyleVariant)>(),
    ];

    /// <summary>What a name stands for, or what "Street, Cobble, Dirt Curb" was made from. The length is how much of it that is.</summary>
    public static (BuiltInStyle Style, StyleVariant Variant, int Length)? Named(IReadOnlyList<BuiltInStyle> styles, string name)
    {
        (BuiltInStyle Style, StyleVariant Variant, int Length)? found = null;
        foreach (var style in styles)
            foreach (var (known, variant) in style.Names)
                if (known.Length > (found?.Length ?? 0) && name.StartsWith(known, StringComparison.OrdinalIgnoreCase) &&
                    (name.Length == known.Length || name[known.Length] == ','))
                    found = (style, variant, known.Length);
        return found;
    }

    /// <summary>The name that a style or a change of one has now: "Cobble Street, Dirt Curb" is "Street, Cobble, Dirt Curb".</summary>
    public static string NameNow(IReadOnlyList<BuiltInStyle> styles, string name) =>
        Named(styles, name) is { } found ? found.Style.NameWith(found.Variant) + name[found.Length..] : name;
}

internal sealed class RoadStyle(string name, LayoutPart[] parts, StyleVariant[] own, StyleVariant[]? fit = null, BridgeSpec? bridge = null, string was = "")
    : BuiltInStyle(name, own, fit, was)
{
    public BridgeSpec? Bridge => bridge;

    public List<CrossSectionBox> Build(Func<Use, byte> block) => [.. parts.Select(p => p.Box(block))];
}

/// <param name="gate">How wide the gate is, in cells of 0.5 m.</param>
/// <param name="lift">How far the plot is above or below the ground, in cells.</param>
internal sealed class PlotStyle(string name, Use pad, Use foundation, int gate, LayoutPart[] parts, StyleVariant[] own, StyleVariant[]? fit = null,
    int lift = 0, int padThickness = 1, bool posts = false, string was = "") : BuiltInStyle(name, own, fit, was)
{
    public PlotProfile Build(Func<Use, byte> block)
    {
        List<CrossSectionBox> boxes = [.. parts.Select(p => p.Box(block))];
        return new PlotProfile(
            boxes.Find(b => b.Kind == RoadBoxKind.Wall)?.MaterialId ?? block(pad), block(pad), block(foundation),
            padThicknessCells: padThickness,
            fillPadToGround: true,
            carvePadAbove: true,
            elevationOffsetCells: lift,
            gateWidthCells: gate,
            perimeterBoxes: boxes,
            posts: posts);
    }
}
