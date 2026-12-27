using static CityPlanner.Use;

namespace CityPlanner;

/// <summary>The roads, canals and bridges that come with the mod. When a name changes, the old one goes in "was".</summary>
internal sealed partial record RoadPreset
{
    public static readonly RoadStyle[] BuiltInSpecs =
    [
        new("Plain Road",
        [
            new("Roadway", RoadBoxKind.Roadway, -4, 4, 0, 1, Road, Mirror: false, FillToGround: true, CarveAbove: true),
        ],
        [
            new("Dirt") { [Road] = "Dirt Road Block" },
            new("Field Stone") { [Road] = "Field Stones|Rocky Stone Road Block" },
            new("Gravel") { [Road] = "Rubble|Springlands Rubble" },
        ], fit:
        [
            new("Kindlewastes") { [Road] = "Kindlewastes Rubble|Sand" },
            new("Blackmire") { [Road] = "Blackmire Rubble|Blackmire Dirt" },
        ]),
        new("Street", Street(5, 4, 1),
        [
            new("Cobble", was: "Cobble Street")
            {
                [Road] = "Rocky Stone Road Block", [Trim] = "Refined Stone Block", [Walk] = "Weathered Stone Block", [Base] = "Rough Stone Block",
            },
            new("Brick", was: "Brick Street")
            {
                [Road] = "Fired Bricks Block", [Trim] = "Granite Block", [Walk] = "Refined Stone Block", [Base] = "Rough Stone Block",
            },
            new("Lantern", was: "Lantern Street")
            {
                [Road] = "Granite Rubble Road Block", [Trim] = "Yellow Luminescent Block|White Luminescent Block",
                [Walk] = "Polished Granite Block|Granite Block", [Base] = "Granite Block",
            },
        ], fit:
        [
            new("Nomad Highlands", was: "Sandstone Street|Street, Sandstone") { [Trim] = "Desert City Wall|Limestone Block" },
        ]),
        new("Pergola Walk",
        [
            new("Foundation", RoadBoxKind.Foundation, -6, 6, -2, 0, Soil, Mirror: false, FillToGround: true, CarveAbove: false),
            new("Path", RoadBoxKind.Roadway, -4, 4, 0, 1, Road, Mirror: false, FillToGround: false, CarveAbove: true),
            new("Flower Bed", RoadBoxKind.Custom, 4, 6, 0, 1, Flowers, Mirror: true, FillToGround: false, CarveAbove: true),
            new("Posts", RoadBoxKind.Wall, 4, 5, 1, 6, Beam, Mirror: true, FillToGround: false, CarveAbove: false) { Run = PartRun.Posts, Every = 6, Post = 1 },
            new("Beam", RoadBoxKind.Curb, 4, 6, 6, 7, Beam, Mirror: true, FillToGround: false, CarveAbove: false),
            new("Rafters", RoadBoxKind.Median, -6, 6, 7, 8, Wood, Mirror: false, FillToGround: false, CarveAbove: false) { Run = PartRun.Posts, Every = 3, Post = 1 },
        ],
        [
            new("Brick Posts") { [Road] = "Field Stones|Rocky Stone Road Block", [Soil] = "Springlands Dirt", [Flowers] = "Flower Soil", [Beam] = "Fired Bricks Block", [Wood] = "Refined Wood Block" },
            new("Stone Posts") { [Road] = "Weathered Stone Block", [Soil] = "Springlands Dirt", [Flowers] = "Flower Soil", [Beam] = "Highly Polished Stone Block|Refined Stone Block", [Wood] = "Ornate Wood Block|Refined Wood Block" },
            new("Green Roof") { [Road] = "Smooth Stone Road Block", [Soil] = "Springlands Dirt", [Flowers] = "Flower Soil", [Beam] = "Tarred Wood Block|Rough Wood Block", [Wood] = "Foliage" },
        ],
        [
            new("Springlands") { [Beam] = "Regular Stone Block", [Wood] = "Rough Wood Block" },
            new("Revelwood") { [Beam] = "Refined Wood Block", [Wood] = "Roof Tiles Block" },
            new("Nomad Highlands") { [Beam] = "Limestone Block" },
            new("Kindlewastes") { [Beam] = "Desert Temple Block|Rough Sandstone Block" },
            new("Blackmire") { [Beam] = "Temple Stones|Rough Stone Block", [Wood] = "Tarred Wood Block" },
            new("Albaneve Summits") { [Beam] = "Polished Granite Block|Granite Block" },
            new("Veilwater Basin") { [Beam] = "Drak Temple Block|Shell Limestone Block" },
            new("Cinder's Cradle") { [Beam] = "Obsidian Block|Ancient Dungeon Block", [Wood] = "Copper Block|Metal Block" },
        ]),
        new("Arcade Street",
        [
            new("Foundation", RoadBoxKind.Foundation, -11, 11, -2, 0, Base, Mirror: false, FillToGround: true, CarveAbove: false),
            new("Roadway", RoadBoxKind.Roadway, -5, 5, 0, 1, Road, Mirror: false, FillToGround: false, CarveAbove: true),
            new("Curb", RoadBoxKind.Curb, 5, 6, 0, 1, Trim, Mirror: true, FillToGround: false, CarveAbove: true),
            new("Sidewalk", RoadBoxKind.Sidewalk, 6, 11, 0, 1, Walk, Mirror: true, FillToGround: false, CarveAbove: true),
            new("Arcade", RoadBoxKind.Wall, 5, 6, 1, 8, Wall, Mirror: true, FillToGround: false, CarveAbove: false) { Run = PartRun.Arches, Every = 8, Post = 2 },
            new("Arcade Roof", RoadBoxKind.Curb, 5, 11, 8, 9, Roof, Mirror: true, FillToGround: false, CarveAbove: false),
        ],
        [
            new("Stone")
            {
                [Road] = "Rocky Stone Road Block", [Trim] = "Refined Stone Block", [Walk] = "Weathered Stone Block", [Base] = "Rough Stone Block",
                [Wall] = "Refined Stone Block", [Roof] = "Roof Tiles Block",
            },
            new("Brick")
            {
                [Road] = "Granite Rubble Road Block", [Trim] = "Granite Block", [Walk] = "Refined Stone Block", [Base] = "Rough Stone Block",
                [Wall] = "Fired Bricks Block", [Roof] = "Granite Shingle Roof Block|Stone Shingle Roof Block",
            },
            new("Blue Tile")
            {
                [Road] = "Shell Limestone Road Block|Limestone Road Block", [Trim] = "Limestone Block", [Walk] = "Refined Sandstone Block", [Base] = "Limestone Block",
                [Wall] = "Highly Polished Stone Block|Fancy Stone Block", [Roof] = "Desert Shingle Roof Block",
            },
        ]),
        new("City Avenue", Street(6, 5, 2),
        [
            new("Stone")
            {
                [Road] = "Smooth Stone Road Block", [Trim] = "Fancy Stone Block", [Walk] = "Refined Stone Block", [Base] = "Rough Stone Block",
            },
            new("Granite", was: "Granite Street")
            {
                [Road] = "Granite Rubble Road Block", [Trim] = "Polished Granite Block", [Walk] = "Granite Block|Roughly Cut Stone Block",
                [Base] = "Roughly Cut Stone Block|Granite Block",
            },
            new("Marble")
            {
                [Road] = "Smooth Stone Road Block", [Trim] = "Red Marble Block|Fired Bricks Block", [Walk] = "Highly Polished Stone Block|Fancy Stone Block",
                [Base] = "Rough Stone Block",
            },
        ]),
        new("Green Avenue",
        [
            new("Foundation", RoadBoxKind.Foundation, -13, 13, -2, 0, Base, Mirror: false, FillToGround: true, CarveAbove: false),
            new("Roadway", RoadBoxKind.Roadway, -6, 6, 0, 1, Road, Mirror: false, FillToGround: false, CarveAbove: true),
            new("Curb", RoadBoxKind.Curb, 6, 7, 0, 1, Trim, Mirror: true, FillToGround: false, CarveAbove: true),
            new("Hedge", RoadBoxKind.Wall, 7, 9, 0, 3, Hedge, Mirror: true, FillToGround: false, CarveAbove: true),
            new("Sidewalk", RoadBoxKind.Sidewalk, 9, 13, 0, 1, Walk, Mirror: true, FillToGround: false, CarveAbove: true),
        ],
        [
            new("Stone")
            {
                [Road] = "Smooth Stone Road Block", [Trim] = "Fancy Stone Block", [Hedge] = "Foliage", [Walk] = "Weathered Stone Block", [Base] = "Rough Stone Block",
            },
            new("Brick")
            {
                [Road] = "Rocky Stone Road Block", [Trim] = "Granite Block|Roughly Cut Stone Block", [Hedge] = "Foliage", [Walk] = "Fired Bricks Block",
                [Base] = "Rough Stone Block",
            },
        ]),
        new("Grand Boulevard", Street(8, 5, 2,
            new LayoutPart("Planter Median", RoadBoxKind.Median, -1, 1, 0, 2, Flowers, Mirror: false, FillToGround: false, CarveAbove: true)),
        [
            new("Stone")
            {
                [Road] = "Smooth Stone Road Block|Limestone Road Block", [Trim] = "Fancy Stone Block", [Walk] = "Refined Stone Block", [Base] = "Rough Stone Block",
                [Flowers] = "Flower Soil",
            },
            new("Midnight")
            {
                [Road] = "Granite Rubble Road Block", [Trim] = "White Luminescent Block|Polished Granite Block",
                [Walk] = "Midnight Tomb Block|Polished Granite Block", [Base] = "Granite Block|Roughly Cut Stone Block", [Flowers] = "Flower Soil",
            },
        ]),
        new("Royal Way", Street(8, 5, 2,
            new LayoutPart("Middle Strip", RoadBoxKind.Median, -2, 2, 0, 1, Strip, Mirror: false, FillToGround: false, CarveAbove: true)),
        [
            new("White Stone")
            {
                [Road] = "Highly Polished Stone Block|Fancy Stone Block", [Trim] = "Red Marble Block|Fired Bricks Block", [Walk] = "Fancy Stone Block",
                [Base] = "Rough Stone Block", [Strip] = "Red Carpet Block",
            },
            new("Midnight")
            {
                [Road] = "Midnight Tomb Block|Polished Granite Block", [Trim] = "Bronze Block|Copper Block", [Walk] = "Polished Granite Block|Granite Block",
                [Base] = "Granite Block|Roughly Cut Stone Block", [Strip] = "Starlight Block|Blue Luminescent Block",
            },
            new("Golden")
            {
                [Road] = "Refined Sandstone Block", [Trim] = "Bronze Block|Copper Block", [Walk] = "Limestone Block", [Base] = "Rough Sandstone Block",
                [Strip] = "Red Marble Block|Fired Bricks Block",
            },
        ]),
        new("Tiled Lane",
        [
            new("Foundation", RoadBoxKind.Foundation, -7, 7, -2, 0, Base, Mirror: false, FillToGround: true, CarveAbove: false),
            new("Roadway", RoadBoxKind.Roadway, -5, 5, 0, 1, Road, Mirror: false, FillToGround: false, CarveAbove: true),
            new("Curb", RoadBoxKind.Curb, 5, 6, 0, 1, Base, Mirror: true, FillToGround: false, CarveAbove: true),
            new("Wall Base", RoadBoxKind.Wall, 6, 7, 0, 2, Base, Mirror: true, FillToGround: false, CarveAbove: true),
            new("Tile Wall", RoadBoxKind.Wall, 6, 7, 2, 5, Roof, Mirror: true, FillToGround: false, CarveAbove: true),
        ],
        [
            new("Red Tile") { [Road] = "Shell Limestone Road Block|Limestone Road Block", [Base] = "Limestone Block", [Roof] = "Roof Tiles Block" },
            new("Blue Tile") { [Road] = "Smooth Stone Road Block", [Base] = "Highly Polished Stone Block|Fancy Stone Block", [Roof] = "Desert Shingle Roof Block" },
            new("Golden Tile") { [Road] = "Limestone Road Block", [Base] = "Weathered Stone Block", [Roof] = "Drak Temple Roof Block" },
        ]),
        new("Village Lane",
        [
            new("Roadway", RoadBoxKind.Roadway, -4, 4, 0, 1, Road, Mirror: false, FillToGround: true, CarveAbove: true),
            new("Edging", RoadBoxKind.Curb, 4, 5, 0, 1, Base, Mirror: true, FillToGround: true, CarveAbove: true),
            new("Grass", RoadBoxKind.Custom, 5, 8, 0, 1, Grass, Mirror: true, FillToGround: true, CarveAbove: true),
        ],
        [
            new("Dirt") { [Road] = "Dirt Road Block", [Base] = "Rough Flintstone Block", [Grass] = "Fertile Springlands Dirt" },
            new("Field Stone") { [Road] = "Field Stones|Rocky Stone Road Block", [Base] = "Weathered Stone Block", [Grass] = "Fertile Revelwood Dirt" },
            new("Flowers") { [Road] = "Dirt Road Block", [Base] = "Rough Wood Block", [Grass] = "Flower Soil" },
        ]),
        new("Garden Path",
        [
            new("Path", RoadBoxKind.Roadway, -2, 2, 0, 1, Road, Mirror: false, FillToGround: true, CarveAbove: true),
            new("Edging", RoadBoxKind.Curb, 2, 3, 0, 1, Base, Mirror: true, FillToGround: true, CarveAbove: true),
            new("Flower Bed", RoadBoxKind.Custom, 3, 5, 0, 1, Flowers, Mirror: true, FillToGround: true, CarveAbove: true),
        ],
        [
            new("Light Stone") { [Road] = "Shell Limestone Road Block", [Base] = "Rough Stone Block", [Flowers] = "Flower Soil" },
            new("Brick") { [Road] = "Fired Bricks Block", [Base] = "Granite Block|Roughly Cut Stone Block", [Flowers] = "Flower Soil" },
            new("Timber") { [Road] = "Refined Wood Block", [Base] = "Rough Wood Block", [Flowers] = "Fertile Blackmire Dirt|Flower Soil" },
        ]),
        new("Boardwalk",
        [
            new("Beams", RoadBoxKind.Foundation, -5, 5, -1, 0, Beam, Mirror: false, FillToGround: true, CarveAbove: false),
            new("Deck", RoadBoxKind.Roadway, -4, 4, 0, 1, Wood, Mirror: false, FillToGround: false, CarveAbove: true),
            new("Edge", RoadBoxKind.Curb, 4, 5, 0, 2, Beam, Mirror: true, FillToGround: false, CarveAbove: true),
        ],
        [
            new("Timber") { [Beam] = "Tarred Wood Block", [Wood] = "Refined Wood Block" },
            new("Rough Timber") { [Beam] = "Refined Wood Block", [Wood] = "Rough Wood Block" },
            new("Copper Edge") { [Beam] = "Copper Block", [Wood] = "Refined Wood Block" },
        ]),
        new("Elevated Bridge",
        [
            new("Bridge Deck", RoadBoxKind.Roadway, -4, 4, 4, 5, Deck, Mirror: false, FillToGround: false, CarveAbove: true),
            new("Parapet", RoadBoxKind.Wall, 4, 6, 4, 7, Wall, Mirror: true, FillToGround: false, CarveAbove: false),
        ],
        [
            new("Stone") { [Deck] = "Refined Stone Block", [Wall] = "Fancy Stone Block" },
            new("Brick") { [Deck] = "Granite Block|Roughly Cut Stone Block", [Wall] = "Fired Bricks Block" },
            new("Half-Timbered") { [Deck] = "Refined Wood Block", [Wall] = "Half-Timbered Block" },
        ]),
    ];

    /// <summary>A road with a curb and a sidewalk on both sides.</summary>
    /// <param name="half">Half the width of the road, in cells: 4 is a 4 m road.</param>
    /// <param name="top">Where curbs and sidewalks end: 1 is level with the road.</param>
    private static LayoutPart[] Street(int half, int walk, int top, params LayoutPart[] middle) =>
    [
        new("Foundation", RoadBoxKind.Foundation, -half - 1 - walk, half + 1 + walk, -2, 0, Base, Mirror: false, FillToGround: true, CarveAbove: false),
        new("Roadway", RoadBoxKind.Roadway, -half, half, 0, 1, Road, Mirror: false, FillToGround: false, CarveAbove: true),
        .. middle,
        new("Curb", RoadBoxKind.Curb, half, half + 1, 0, top, Trim, Mirror: true, FillToGround: false, CarveAbove: true),
        new("Sidewalk", RoadBoxKind.Sidewalk, half + 1, half + 1 + walk, 0, top, Walk, Mirror: true, FillToGround: false, CarveAbove: true),
    ];

    public static readonly RoadStyle[] CanalBuiltInSpecs =
    [
        new("Simple Canal", Canal(3, 3, 0, Quay,
            new LayoutPart("Coping", RoadBoxKind.Curb, 3, 4, 0, 1, Trim, Mirror: true, FillToGround: false, CarveAbove: true)),
        [
            new("Stone") { [Base] = "Rough Stone Block", [Quay] = "Rough Stone Block", [Trim] = "Refined Stone Block" },
            new("Brick") { [Base] = "Rough Stone Block", [Quay] = "Fired Bricks Block", [Trim] = "Granite Block|Roughly Cut Stone Block" },
            new("Timber") { [Base] = "Rough Stone Block", [Quay] = "Tarred Wood Block", [Trim] = "Refined Wood Block" },
        ]),
        new("Venetian Quay", Canal(4, 4, 1, Quay,
            new LayoutPart("Coping", RoadBoxKind.Curb, 4, 5, 1, 2, Trim, Mirror: true, FillToGround: false, CarveAbove: true),
            new LayoutPart("Promenade", RoadBoxKind.Sidewalk, 5, 9, 0, 1, Walk, Mirror: true, FillToGround: true, CarveAbove: true)),
        [
            new("Stone") { [Base] = "Rough Stone Block", [Quay] = "Weathered Stone Block", [Trim] = "Fancy Stone Block", [Walk] = "Refined Stone Block" },
            new("Brick") { [Base] = "Rough Stone Block", [Quay] = "Fired Bricks Block", [Trim] = "Limestone Block", [Walk] = "Refined Sandstone Block" },
            new("Marble")
            {
                [Base] = "Rough Stone Block", [Quay] = "Highly Polished Stone Block|Fancy Stone Block", [Trim] = "Red Marble Block|Fired Bricks Block",
                [Walk] = "Fancy Stone Block|Refined Stone Block",
            },
        ]),
        new("Tiled Canal", Canal(4, 4, 1, Base,
            new LayoutPart("Tile Wall", RoadBoxKind.Wall, 4, 5, 1, 3, Roof, Mirror: true, FillToGround: false, CarveAbove: true),
            new LayoutPart("Promenade", RoadBoxKind.Sidewalk, 5, 9, 0, 1, Walk, Mirror: true, FillToGround: true, CarveAbove: true)),
        [
            new("Blue Tile") { [Base] = "Limestone Block", [Roof] = "Desert Shingle Roof Block", [Walk] = "Highly Polished Stone Block|Fancy Stone Block" },
            new("Red Tile") { [Base] = "Fancy Stone Block|Refined Stone Block", [Roof] = "Roof Tiles Block", [Walk] = "Refined Sandstone Block" },
            new("Green Tile") { [Base] = "Refined Stone Block", [Roof] = "Castle Roof Block", [Walk] = "Weathered Stone Block" },
        ], fit:
        [
            new("Springlands") { [Walk] = "Refined Stone Block" },
            new("Albaneve Summits") { [Walk] = "Polished Granite Block" },
        ]),
        new("Harbor Quay",
        [
            new("Canal Bed", RoadBoxKind.Foundation, -6, 6, -5, -4, Base, Mirror: false, FillToGround: true, CarveAbove: false),
            new("Water", RoadBoxKind.Water, -5, 5, -4, 0, Base, Mirror: false, FillToGround: false, CarveAbove: true),
            new("Lower Quay", RoadBoxKind.Wall, 5, 6, -5, 1, Quay, Mirror: true, FillToGround: true, CarveAbove: false),
            new("Towpath", RoadBoxKind.Sidewalk, 6, 8, 0, 1, Walk, Mirror: true, FillToGround: true, CarveAbove: true),
            new("Upper Quay", RoadBoxKind.Wall, 8, 9, 0, 3, Quay, Mirror: true, FillToGround: true, CarveAbove: false),
            new("Coping", RoadBoxKind.Curb, 8, 9, 3, 4, Trim, Mirror: true, FillToGround: false, CarveAbove: true),
        ],
        [
            new("Stone")
            {
                [Base] = "Rough Stone Block", [Quay] = "Citywall Block|Castle Wall Stone Block", [Walk] = "Weathered Stone Block", [Trim] = "Fancy Stone Block",
            },
            new("Brick")
            {
                [Base] = "Rough Stone Block", [Quay] = "Fired Bricks Block", [Walk] = "Granite Block|Roughly Cut Stone Block", [Trim] = "Refined Stone Block",
            },
            new("Timber") { [Base] = "Rough Stone Block", [Quay] = "Rough Wood Block", [Walk] = "Refined Wood Block", [Trim] = "Tarred Wood Block" },
        ]),
        new("Arcade Quay", Canal(5, 4, 1, Quay,
            new LayoutPart("Walkway", RoadBoxKind.Sidewalk, 6, 11, 0, 1, Walk, Mirror: true, FillToGround: true, CarveAbove: true),
            new LayoutPart("Arcade", RoadBoxKind.Wall, 5, 6, 1, 8, Wall, Mirror: true, FillToGround: false, CarveAbove: false) { Run = PartRun.Arches, Every = 8, Post = 2 },
            new LayoutPart("Arcade Roof", RoadBoxKind.Curb, 5, 11, 8, 9, Roof, Mirror: true, FillToGround: false, CarveAbove: false)),
        [
            new("White Stone")
            {
                [Base] = "Rough Stone Block", [Quay] = "Limestone Block", [Walk] = "Refined Stone Block", [Wall] = "Highly Polished Stone Block|Fancy Stone Block",
                [Roof] = "Roof Tiles Block",
            },
            new("Brick")
            {
                [Base] = "Rough Stone Block", [Quay] = "Weathered Stone Block", [Walk] = "Granite Block|Roughly Cut Stone Block", [Wall] = "Fired Bricks Block",
                [Roof] = "Castle Roof Block",
            },
        ]),
        new("Wharf", Canal(6, 4, 1, Quay,
            new LayoutPart("Deck", RoadBoxKind.Sidewalk, 7, 13, 0, 1, Wood, Mirror: true, FillToGround: true, CarveAbove: true)),
        [
            new("Timber") { [Base] = "Rough Stone Block", [Quay] = "Tarred Wood Block|Rough Wood Block", [Wood] = "Refined Wood Block" },
            new("Stone and Timber") { [Base] = "Rough Stone Block", [Quay] = "Weathered Stone Block", [Wood] = "Refined Wood Block" },
            new("Dark Timber") { [Base] = "Rough Stone Block", [Quay] = "Tarred Wood Block|Rough Wood Block", [Wood] = "Ornate Wood Block|Refined Wood Block" },
        ], was: "Timber Wharf"),
        new("Grand Canal", Canal(8, 5, 1, Quay,
            new LayoutPart("Coping", RoadBoxKind.Curb, 8, 9, 1, 2, Trim, Mirror: true, FillToGround: false, CarveAbove: true),
            new LayoutPart("Promenade", RoadBoxKind.Sidewalk, 9, 15, 0, 1, Walk, Mirror: true, FillToGround: true, CarveAbove: true)),
        [
            new("Sandstone")
            {
                [Base] = "Rough Stone Block", [Quay] = "Limestone Block", [Trim] = "Fancy Stone Block", [Walk] = "Regular Sandstone Block|Refined Sandstone Block",
            },
            new("White Stone")
            {
                [Base] = "Rough Stone Block", [Quay] = "Highly Polished Stone Block|Fancy Stone Block", [Trim] = "Fancy Stone Block|Refined Stone Block",
                [Walk] = "Refined Stone Block",
            },
            new("Midnight")
            {
                [Base] = "Granite Block|Roughly Cut Stone Block", [Quay] = "Midnight Tomb Block|Polished Granite Block", [Trim] = "Bronze Block|Copper Block",
                [Walk] = "Polished Granite Block|Granite Block",
            },
        ]),
        new("Garden Stream", Canal(2, 1, 1, Bank,
            new LayoutPart("Flower Bed", RoadBoxKind.Custom, 3, 6, 0, 1, Flowers, Mirror: true, FillToGround: true, CarveAbove: true)),
        [
            new("Rough Stone") { [Base] = "Rough Flintstone Block", [Flowers] = "Flower Soil" },
            new("Mossy") { [Base] = "Drak Temple Block|Mycelium Overgrown Block", [Flowers] = "Moss" },
            new("Brick") { [Base] = "Fired Bricks Block", [Flowers] = "Flower Soil" },
            new("Natural") { [Base] = "Fertilised Farm Soil|Farm Soil", [Bank] = "Flower Soil|Springlands Dirt", [Flowers] = "Flower Soil" },
        ]),
        new("Aqueduct",
        [
            new("Trough Bed", RoadBoxKind.Foundation, -4, 4, 3, 4, Quay, Mirror: false, FillToGround: false, CarveAbove: false),
            new("Water", RoadBoxKind.Water, -3, 3, 4, 6, Quay, Mirror: false, FillToGround: false, CarveAbove: true),
            new("Trough Wall", RoadBoxKind.Wall, 3, 4, 4, 6, Quay, Mirror: true, FillToGround: false, CarveAbove: false),
            new("Coping", RoadBoxKind.Curb, 3, 4, 6, 7, Trim, Mirror: true, FillToGround: false, CarveAbove: false),
        ],
        [
            new("Stone") { [Quay] = "Refined Stone Block", [Trim] = "Fancy Stone Block" },
            new("Brick") { [Quay] = "Fired Bricks Block", [Trim] = "Refined Stone Block" },
            new("Copper") { [Quay] = "Weathered Stone Block", [Trim] = "Copper Block" },
        ], was: "Stone Aqueduct"),
    ];

    /// <summary>Water in the ground between two walls, and what is beside or on top of them.</summary>
    /// <param name="wallTop">Where the walls end: 1 is level with the ground, 0 leaves room for a cap that is.</param>
    private static LayoutPart[] Canal(int half, int depth, int wallTop, Use wall, params LayoutPart[] beside) =>
    [
        new("Canal Bed", RoadBoxKind.Foundation, -half - 1, half + 1, -depth - 1, -depth, Base, Mirror: false, FillToGround: true, CarveAbove: false),
        new("Water", RoadBoxKind.Water, -half, half, -depth, 0, Base, Mirror: false, FillToGround: false, CarveAbove: true),
        new("Quay Wall", RoadBoxKind.Wall, half, half + 1, -depth - 1, wallTop, wall, Mirror: true, FillToGround: true, CarveAbove: false),
        .. beside,
    ];

    public static readonly RoadStyle[] BridgeBuiltInSpecs =
    [
        new("Footbridge",
        [
            new("Timber Deck", RoadBoxKind.Roadway, -3, 3, 0, 1, Wood, Mirror: false, FillToGround: false, CarveAbove: true),
            new("Railing", RoadBoxKind.Wall, 3, 5, 0, 2, Rail, Mirror: true, FillToGround: false, CarveAbove: false),
        ],
        [
            new("Timber") { [Wood] = "Refined Wood Block", [Rail] = "Rough Wood Block" },
            new("Dark Timber") { [Wood] = "Ornate Wood Block|Refined Wood Block", [Rail] = "Tarred Wood Block" },
            new("Stone Rail") { [Wood] = "Refined Wood Block", [Rail] = "Weathered Stone Block" },
        ], fit: [new("Springlands") { [Wood] = "Rough Wood Block", [Rail] = "Refined Wood Block" }],
        bridge: new(DeckClearanceCells: 0, ArchRiseCells: 2, PierSpacingCells: 0, PierWidthCells: 2, VaultedUnderside: false), was: "Timber Footbridge"),
        new("Venetian Canal Bridge",
        [
            new("Bridge Deck", RoadBoxKind.Roadway, -4, 4, 0, 1, Deck, Mirror: false, FillToGround: false, CarveAbove: true),
            new("Arch Rib", RoadBoxKind.Foundation, -5, 5, -1, 0, Base, Mirror: false, FillToGround: false, CarveAbove: false),
            new("Parapet", RoadBoxKind.Wall, 4, 6, 0, 2, Wall, Mirror: true, FillToGround: false, CarveAbove: false),
        ],
        [
            new("Stone") { [Deck] = "Weathered Stone Block", [Base] = "Refined Stone Block", [Wall] = "Fancy Stone Block|Refined Stone Block" },
            new("Brick") { [Deck] = "Refined Stone Block", [Base] = "Fired Bricks Block", [Wall] = "Fancy Stone Block|Refined Stone Block" },
            new("Marble")
            {
                [Deck] = "Highly Polished Stone Block|Fancy Stone Block", [Base] = "Fancy Stone Block|Refined Stone Block",
                [Wall] = "Red Marble Block|Fired Bricks Block",
            },
        ], bridge: new(DeckClearanceCells: 1, ArchRiseCells: 2, PierSpacingCells: 0, PierWidthCells: 2)),
        new("Arch Bridge",
        [
            new("Bridge Deck", RoadBoxKind.Roadway, -4, 4, 0, 1, Deck, Mirror: false, FillToGround: false, CarveAbove: true),
            new("Deck Beam", RoadBoxKind.Foundation, -7, 7, -1, 0, Base, Mirror: false, FillToGround: false, CarveAbove: false),
            new("Sidewalk", RoadBoxKind.Sidewalk, 4, 6, 0, 1, Walk, Mirror: true, FillToGround: false, CarveAbove: true),
            new("Parapet", RoadBoxKind.Wall, 6, 8, 0, 3, Wall, Mirror: true, FillToGround: false, CarveAbove: false),
        ],
        [
            new("Stone")
            {
                [Deck] = "Weathered Stone Block", [Base] = "Rough Stone Block", [Walk] = "Refined Stone Block", [Wall] = "Fancy Stone Block|Refined Stone Block",
            },
            new("Brick")
            {
                [Deck] = "Granite Block|Roughly Cut Stone Block", [Base] = "Fired Bricks Block", [Walk] = "Refined Stone Block", [Wall] = "Fired Bricks Block",
            },
            new("Castle")
            {
                [Deck] = "Refined Stone Block", [Base] = "Citywall Block|Castle Wall Stone Block", [Walk] = "Weathered Stone Block",
                [Wall] = "Castle Block|Refined Stone Block",
            },
        ], bridge: new(DeckClearanceCells: 1, ArchRiseCells: 3, PierSpacingCells: 16, PierWidthCells: 2), was: "Stone Arch Bridge"),
        new("Tiled Bridge",
        [
            new("Bridge Deck", RoadBoxKind.Roadway, -4, 4, 0, 1, Deck, Mirror: false, FillToGround: false, CarveAbove: true),
            new("Arch Rib", RoadBoxKind.Foundation, -5, 5, -1, 0, Base, Mirror: false, FillToGround: false, CarveAbove: false),
            new("Wall Base", RoadBoxKind.Wall, 4, 6, 0, 1, Base, Mirror: true, FillToGround: false, CarveAbove: false),
            new("Tile Wall", RoadBoxKind.Wall, 4, 6, 1, 3, Roof, Mirror: true, FillToGround: false, CarveAbove: false),
        ],
        [
            new("Red Tile") { [Deck] = "Regular Sandstone Block|Refined Sandstone Block", [Base] = "Limestone Block", [Roof] = "Roof Tiles Block" },
            new("Blue Tile")
            {
                [Deck] = "Fancy Stone Block|Refined Stone Block", [Base] = "Highly Polished Stone Block|Fancy Stone Block", [Roof] = "Desert Shingle Roof Block",
            },
            new("Green Tile") { [Deck] = "Weathered Stone Block", [Base] = "Refined Stone Block", [Roof] = "Castle Roof Block" },
        ], fit:
        [
            new("Revelwood") { [Deck] = "Weathered Stone Block" },
            new("Nomad Highlands") { [Deck] = "Rough Sandstone Block" },
            new("Blackmire") { [Deck] = "Rough Flintstone Block" },
            new("Veilwater Basin") { [Deck] = "Castle Block|Refined Stone Block" },
            new("Cinder's Cradle") { [Deck] = "Weathered Ancient Stone Block" },
        ], bridge: new(DeckClearanceCells: 1, ArchRiseCells: 2, PierSpacingCells: 0, PierWidthCells: 2)),
        new("Garden Bridge",
        [
            new("Bridge Deck", RoadBoxKind.Roadway, -4, 4, 0, 1, Deck, Mirror: false, FillToGround: false, CarveAbove: true),
            new("Deck Beam", RoadBoxKind.Foundation, -7, 7, -1, 0, Base, Mirror: false, FillToGround: false, CarveAbove: false),
            new("Flower Bed", RoadBoxKind.Custom, 4, 6, 0, 2, Flowers, Mirror: true, FillToGround: false, CarveAbove: true),
            new("Parapet", RoadBoxKind.Wall, 6, 7, 0, 3, Wall, Mirror: true, FillToGround: false, CarveAbove: false),
        ],
        [
            new("Stone") { [Deck] = "Weathered Stone Block", [Base] = "Refined Stone Block", [Flowers] = "Flower Soil", [Wall] = "Refined Stone Block" },
            new("Green") { [Deck] = "Weathered Stone Block", [Base] = "Refined Stone Block", [Flowers] = "Foliage", [Wall] = "Fancy Stone Block|Refined Stone Block" },
            new("Timber") { [Deck] = "Refined Wood Block", [Base] = "Rough Wood Block", [Flowers] = "Flower Soil", [Wall] = "Rough Wood Block" },
        ], bridge: new(DeckClearanceCells: 1, ArchRiseCells: 2, PierSpacingCells: 0, PierWidthCells: 2)),
        new("Trestle Bridge",
        [
            new("Timber Deck", RoadBoxKind.Roadway, -4, 4, 0, 1, Wood, Mirror: false, FillToGround: false, CarveAbove: true),
            new("Beams", RoadBoxKind.Foundation, -5, 5, -1, 0, Beam, Mirror: false, FillToGround: false, CarveAbove: false),
            new("Railing", RoadBoxKind.Wall, 4, 5, 0, 3, Rail, Mirror: true, FillToGround: false, CarveAbove: false),
        ],
        [
            new("Timber") { [Wood] = "Refined Wood Block", [Beam] = "Tarred Wood Block", [Rail] = "Rough Wood Block" },
            new("Iron") { [Wood] = "Refined Wood Block", [Beam] = "Metal Block", [Rail] = "Iron Block|Metal Block" },
            new("Copper Rail") { [Wood] = "Ornate Wood Block|Refined Wood Block", [Beam] = "Tarred Wood Block", [Rail] = "Copper Block" },
        ], bridge: new(DeckClearanceCells: 2, ArchRiseCells: 0, PierSpacingCells: 8, PierWidthCells: 1, VaultedUnderside: false), was: "Timber Trestle"),
        new("Covered Bridge",
        [
            new("Timber Deck", RoadBoxKind.Roadway, -4, 4, 0, 1, Wood, Mirror: false, FillToGround: false, CarveAbove: true),
            new("Beams", RoadBoxKind.Foundation, -5, 5, -1, 0, Beam, Mirror: false, FillToGround: false, CarveAbove: false),
            new("Railing", RoadBoxKind.Wall, 4, 5, 0, 3, Rail, Mirror: true, FillToGround: false, CarveAbove: false),
            new("Posts", RoadBoxKind.Wall, 4, 5, 3, 7, Beam, Mirror: true, FillToGround: false, CarveAbove: false) { Run = PartRun.Posts, Every = 6, Post = 1 },
            new("Eaves", RoadBoxKind.Curb, -6, 6, 7, 8, Roof, Mirror: false, FillToGround: false, CarveAbove: false),
            new("Roof", RoadBoxKind.Curb, -4, 4, 8, 9, Roof, Mirror: false, FillToGround: false, CarveAbove: false),
            new("Ridge", RoadBoxKind.Curb, -2, 2, 9, 10, Roof, Mirror: false, FillToGround: false, CarveAbove: false),
        ],
        [
            new("Red Roof") { [Wood] = "Refined Wood Block", [Beam] = "Rough Wood Block", [Rail] = "Half-Timbered Block|Rough Wood Block", [Roof] = "Roof Tiles Block" },
            new("Dark Timber") { [Wood] = "Ornate Wood Block|Refined Wood Block", [Beam] = "Tarred Wood Block", [Roof] = "Tarred Shingle Roof Block|Granite Shingle Roof Block" },
            new("Stone Posts") { [Wood] = "Weathered Stone Block", [Beam] = "Refined Stone Block", [Rail] = "Refined Stone Block", [Roof] = "Stone Shingle Roof Block" },
        ],
        [
            new("Springlands") { [Rail] = "Regular Stone Block", [Roof] = "Straw Roof Block|Plant Fiber Roof Block" },
            new("Revelwood") { [Beam] = "Fired Bricks Block", [Rail] = "Brick-Timbered Block|Fired Bricks Block" },
            new("Nomad Highlands") { [Beam] = "Limestone Block", [Rail] = "Plaited Block|Limestone Block", [Wood] = "Mixed Sandstone Block" },
            new("Kindlewastes") { [Beam] = "Desert Temple Block|Rough Sandstone Block", [Rail] = "Desert City Wall|Refined Sandstone Block" },
            new("Blackmire") { [Rail] = "Temple Stones|Rough Stone Block" },
            new("Albaneve Summits") { [Beam] = "Polished Granite Block|Granite Block", [Rail] = "Conifer Wood Block" },
            new("Veilwater Basin") { [Beam] = "Drak Temple Block|Shell Limestone Block", [Rail] = "Bamboo Wood Block", [Wood] = "Palm Wood Block" },
            new("Cinder's Cradle") { [Beam] = "Obsidian Block|Ancient Dungeon Block", [Rail] = "Copper Block|Metal Block", [Roof] = "Tarred Straw Block|Tarred Shingle Roof Block" },
        ], bridge: new(DeckClearanceCells: 1, ArchRiseCells: 1, PierSpacingCells: 12, PierWidthCells: 1, VaultedUnderside: false)),
        new("Masonry Bridge",
        [
            new("Bridge Deck", RoadBoxKind.Roadway, -5, 5, 0, 1, Deck, Mirror: false, FillToGround: false, CarveAbove: true),
            new("Arch Masonry", RoadBoxKind.Foundation, -6, 6, -2, 0, Wall, Mirror: false, FillToGround: false, CarveAbove: false),
            new("Parapet", RoadBoxKind.Wall, 5, 7, 0, 3, Wall, Mirror: true, FillToGround: false, CarveAbove: false),
            new("Coping", RoadBoxKind.Curb, 5, 7, 3, 4, Trim, Mirror: true, FillToGround: false, CarveAbove: false),
        ],
        [
            new("Brick") { [Deck] = "Granite Block", [Wall] = "Fired Bricks Block", [Trim] = "Granite Block" },
            new("Castle") { [Deck] = "Refined Stone Block", [Wall] = "Castle Wall Stone Block|Citywall Block", [Trim] = "Castle Block|Refined Stone Block" },
            new("White Stone")
            {
                [Deck] = "Fancy Stone Block|Refined Stone Block", [Wall] = "Highly Polished Stone Block|Fancy Stone Block",
                [Trim] = "Red Marble Block|Fired Bricks Block",
            },
        ], bridge: new(DeckClearanceCells: 1, ArchRiseCells: 3, PierSpacingCells: 16, PierWidthCells: 2), was: "Brick Arch Bridge"),
        new("Grand Viaduct",
        [
            new("Viaduct Deck", RoadBoxKind.Roadway, -6, 6, 0, 1, Deck, Mirror: false, FillToGround: false, CarveAbove: true),
            new("Arch Masonry", RoadBoxKind.Foundation, -9, 9, -2, 0, Base, Mirror: false, FillToGround: false, CarveAbove: false),
            new("Sidewalk", RoadBoxKind.Sidewalk, 6, 8, 0, 1, Walk, Mirror: true, FillToGround: false, CarveAbove: true),
            new("Battlement", RoadBoxKind.Wall, 8, 10, 0, 3, Wall, Mirror: true, FillToGround: false, CarveAbove: false),
        ],
        [
            new("Stone")
            {
                [Deck] = "Refined Stone Block", [Base] = "Citywall Block|Castle Wall Stone Block", [Walk] = "Weathered Stone Block",
                [Wall] = "Fancy Stone Block|Refined Stone Block",
            },
            new("Brick")
            {
                [Deck] = "Granite Block|Roughly Cut Stone Block", [Base] = "Fired Bricks Block", [Walk] = "Refined Stone Block", [Wall] = "Fired Bricks Block",
            },
            new("Midnight")
            {
                [Deck] = "Polished Granite Block|Granite Block", [Base] = "Midnight Tomb Block|Polished Granite Block",
                [Walk] = "Granite Block|Roughly Cut Stone Block", [Wall] = "Midnight Tomb Block|Polished Granite Block",
            },
        ], bridge: new(DeckClearanceCells: 3, ArchRiseCells: 2, PierSpacingCells: 12, PierWidthCells: 2)),
        new("Royal Bridge",
        [
            new("Bridge Deck", RoadBoxKind.Roadway, -8, 8, 0, 1, Deck, Mirror: false, FillToGround: false, CarveAbove: true),
            new("Arch Masonry", RoadBoxKind.Foundation, -9, 9, -2, 0, Wall, Mirror: false, FillToGround: false, CarveAbove: false),
            new("Middle Strip", RoadBoxKind.Median, -2, 2, 0, 1, Strip, Mirror: false, FillToGround: false, CarveAbove: true),
            new("Parapet", RoadBoxKind.Wall, 8, 10, 0, 3, Wall, Mirror: true, FillToGround: false, CarveAbove: false),
            new("Top Rail", RoadBoxKind.Curb, 8, 10, 3, 4, Metal, Mirror: true, FillToGround: false, CarveAbove: false),
        ],
        [
            new("White Stone")
            {
                [Deck] = "Highly Polished Stone Block", [Wall] = "Fancy Stone Block", [Strip] = "Red Carpet Block", [Metal] = "Bronze Block|Copper Block|Red Marble Block",
            },
            new("Midnight")
            {
                [Deck] = "Midnight Tomb Block|Polished Granite Block", [Wall] = "Polished Granite Block|Granite Block",
                [Strip] = "Starlight Block|Blue Luminescent Block", [Metal] = "Bronze Block|Copper Block",
            },
            new("Golden")
            {
                [Deck] = "Refined Sandstone Block", [Wall] = "Limestone Block", [Strip] = "Red Marble Block|Fired Bricks Block",
                [Metal] = "Bronze Block|Copper Block",
            },
        ], bridge: new(DeckClearanceCells: 2, ArchRiseCells: 3, PierSpacingCells: 20, PierWidthCells: 3), fit: [new("Springlands") { [Strip] = "Red Carpet Block" }]),
    ];
}
