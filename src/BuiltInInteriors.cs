using static CityPlanner.Use;

namespace CityPlanner;

/// <summary>What can lie inside a plot. The variants of an interior are only materials, as those of a style are, and on a plot with
/// an edge it starts with the materials of that.</summary>
internal sealed partial record PlotPreset
{
    /// <summary>The same floor whatever the style has there: a lawn, a road or a deck.</summary>
    private static StyleVariant Floor(string name, string block)
    {
        var made = new StyleVariant(name) { [Base] = "Rough Stone Block" };
        foreach (var use in (Use[])[Road, Deck, Soil, Grass, Field, Flowers]) made[use] = block;
        return made;
    }

    private static readonly PlotStyle[] FloorsAndPonds =
    [
        // The floor of the style.
        new(PlotProfile.Plain, Soil, Base, gate: 0, [],
        [
            Floor("Lawn", "Fertile Springlands Dirt"),
            Floor("Paved", "Smooth Stone Road Block"),
            Floor("Timber", Palm),
        ], group: PlotGroup.Plain),
        new(PlotProfile.FlowerBorder, Grass, Base, gate: 0,
        [
            new("Flower Bed", RoadBoxKind.Custom, -3, 0, 0, 1, Flowers, Mirror: false, FillToGround: false, CarveAbove: true),
        ],
        [
            new("Mossy") { [Grass] = "Moss", [Base] = "Rough Stone Block", [Flowers] = "Fertile Revelwood Dirt" },
            new("Kitchen Garden") { [Grass] = "Springlands Dirt", [Base] = "Rough Stone Block", [Flowers] = "Farm Soil" },
            new("Sandy") { [Grass] = "Fine Sand|Sand", [Base] = "Rough Sandstone Block|Rough Stone Block", [Flowers] = "Flower Soil" },
        ], group: PlotGroup.Plain),

        // Ponds.
        new("Natural Pond", Bed, Grass, gate: 0, [],
        [
            new("Meadow") { [Bed] = "Field Stones", [Grass] = "Flower Soil" },
            new("Mossy") { [Bed] = "Stone", [Grass] = "Moss" },
            new("Sandy") { [Bed] = "Veilwater Basin Sand|Rubble", [Grass] = "Fine Sand|Sand" },
        ], lift: -4, shore: 8, uneven: 4, group: PlotGroup.Water),
        new("Garden Pond", Bed, Grass, gate: 0,
        [
            new("Stone Edge", RoadBoxKind.Curb, 0, 1, 0, 1, Trim, Mirror: false, FillToGround: true, CarveAbove: true),
            new("Flower Bed", RoadBoxKind.Custom, 1, 3, 0, 1, Flowers, Mirror: false, FillToGround: true, CarveAbove: true),
        ],
        [
            new("Stone") { [Bed] = "Field Stones", [Grass] = "Moss", [Trim] = "Weathered Stone Block", [Flowers] = "Flower Soil" },
            new("White Stone") { [Bed] = "Limestone", [Grass] = "Fertile Springlands Dirt", [Trim] = "Fancy Stone Block|Refined Stone Block", [Flowers] = "Flower Soil" },
            new("Timber") { [Bed] = "Rubble", [Grass] = "Fertile Springlands Dirt", [Trim] = Tarred, [Flowers] = "Flower Soil" },
        ], lift: -3, shore: 4, uneven: 3, group: PlotGroup.Water),
        new("Bathing Pool", Deck, Deck, gate: 0,
        [
            new("Pool Edge", RoadBoxKind.Curb, 0, 1, 0, 1, Trim, Mirror: false, FillToGround: true, CarveAbove: true),
            new("Path", RoadBoxKind.Sidewalk, 1, 4, 0, 1, Walk, Mirror: false, FillToGround: true, CarveAbove: true),
        ],
        [
            new("White Stone") { [Deck] = "Highly Polished Stone Block|Fancy Stone Block", [Trim] = "Red Marble Block|Fired Bricks Block", [Walk] = "Fancy Stone Block|Refined Stone Block" },
            new("Limestone") { [Deck] = "Limestone Block", [Trim] = "Fancy Stone Block", [Walk] = "Shell Limestone Block|Weathered Stone Block" },
        ], lift: -4, shore: 0, group: PlotGroup.Water),
    ];

    /// <summary>In the order of the lists.</summary>
    public static readonly PlotStyle[] BuiltInInteriors = [.. FloorsAndPonds.Concat(Layouts).OrderBy(i => i.Group)];

    /// <summary>What lies along the edge of an interior's floor, by its name. A pond has no floor.</summary>
    public static LayoutPart[] FloorParts(string interior) =>
        PlanStyle.Named(BuiltInInteriors, interior)?.Style is PlotStyle { IsPond: false } floor ? floor.Parts : [];
}
