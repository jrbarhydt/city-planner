using static CityPlanner.Use;

namespace CityPlanner;

/// <summary>The plots that come with the mod. When a name changes, the old one goes in "was".</summary>
internal sealed partial record PlotPreset
{
    // Walls of a yard can be timbered. Those of a moat or a terrace are stone.
    private static StyleVariant[] Timbered =>
    [
        new("Springlands") { [Wall] = "Half-Timbered Block|Regular Stone Block" },
        new("Revelwood") { [Wall] = "Brick-Timbered Block|Fired Bricks Block" },
        new("Veilwater Basin") { [Wall] = "Half-timbered Shell Limestone Block|Shell Limestone Block" },
    ];

    public static readonly PlotStyle[] BuiltInSpecs =
    [
        new("House Plot", Soil, Base, gate: 0,
        [
            new("Border Curb", RoadBoxKind.Curb, 0, 1, 0, 1, Trim, Mirror: false, FillToGround: true, CarveAbove: true),
        ],
        [
            new("Stone") { [Soil] = "Springlands Dirt", [Base] = "Rough Stone Block", [Trim] = "Refined Stone Block" },
            new("Brick") { [Soil] = "Springlands Dirt", [Base] = "Rough Stone Block", [Trim] = "Fired Bricks Block" },
            new("Timber") { [Soil] = "Springlands Dirt", [Base] = "Rough Stone Block", [Trim] = "Rough Wood Block" },
        ], fit: [new("Springlands") { [Trim] = "Regular Stone Block" }]),
        new("Walled Estate", Soil, Base, gate: 4,
        [
            new("Retaining Base", RoadBoxKind.Foundation, 0, 1, -2, 1, Base, Mirror: false, FillToGround: true, CarveAbove: false),
            new("Estate Wall", RoadBoxKind.Wall, 0, 1, 1, 5, Wall, Mirror: false, FillToGround: false, CarveAbove: true),
            new("Wall Coping", RoadBoxKind.Curb, 0, 1, 5, 6, Trim, Mirror: false, FillToGround: false, CarveAbove: false),
        ],
        [
            new("Stone") { [Soil] = "Springlands Dirt", [Base] = "Rough Stone Block", [Wall] = "Weathered Stone Block", [Trim] = "Fancy Stone Block" },
            new("Brick") { [Soil] = "Springlands Dirt", [Base] = "Rough Stone Block", [Wall] = "Fired Bricks Block", [Trim] = "Granite Block|Roughly Cut Stone Block" },
            new("White Stone")
            {
                [Soil] = "Springlands Dirt", [Base] = "Fancy Stone Block|Refined Stone Block", [Wall] = "Highly Polished Stone Block|Fancy Stone Block",
                [Trim] = "Red Marble Block|Fired Bricks Block",
            },
        ], fit: Timbered),
        new("Tiled Courtyard", Road, Base, gate: 6,
        [
            new("Wall Base", RoadBoxKind.Foundation, 0, 1, -2, 2, Base, Mirror: false, FillToGround: true, CarveAbove: false),
            new("Tile Wall", RoadBoxKind.Wall, 0, 1, 2, 6, Roof, Mirror: false, FillToGround: false, CarveAbove: true),
        ],
        [
            new("Red Tile") { [Road] = "Shell Limestone Road Block|Limestone Road Block", [Base] = "Limestone Block", [Roof] = "Roof Tiles Block" },
            new("Blue Tile") { [Road] = "Smooth Stone Road Block", [Base] = "Highly Polished Stone Block|Fancy Stone Block", [Roof] = "Desert Shingle Roof Block" },
            new("Thatched") { [Road] = "Dirt Road Block", [Base] = "Rough Stone Block", [Roof] = "Straw Roof Block" },
        ]),
        new("Tiled Garden", Grass, Base, gate: 4,
        [
            new("Flower Bed", RoadBoxKind.Custom, -3, 0, 0, 1, Flowers, Mirror: false, FillToGround: false, CarveAbove: true),
            new("Wall Base", RoadBoxKind.Foundation, 0, 1, -2, 2, Base, Mirror: false, FillToGround: true, CarveAbove: false),
            new("Tile Wall", RoadBoxKind.Wall, 0, 1, 2, 5, Roof, Mirror: false, FillToGround: false, CarveAbove: true),
        ],
        [
            new("Blue Tile")
            {
                [Grass] = "Fertile Springlands Dirt", [Flowers] = "Flower Soil", [Base] = "Highly Polished Stone Block|Fancy Stone Block",
                [Roof] = "Desert Shingle Roof Block",
            },
            new("Red Tile") { [Grass] = "Fertile Revelwood Dirt", [Flowers] = "Flower Soil", [Base] = "Limestone Block", [Roof] = "Roof Tiles Block" },
            new("Golden Tile") { [Grass] = "Fertile Springlands Dirt", [Flowers] = "Flower Soil", [Base] = "Weathered Stone Block", [Roof] = "Drak Temple Roof Block" },
        ], was: "Blue Tile Garden"),
        new("Shingled Manor", Road, Base, gate: 6,
        [
            new("Wall Base", RoadBoxKind.Foundation, 0, 1, -2, 1, Base, Mirror: false, FillToGround: true, CarveAbove: false),
            new("Manor Wall", RoadBoxKind.Wall, 0, 1, 1, 4, Wall, Mirror: false, FillToGround: false, CarveAbove: true),
            new("Shingles", RoadBoxKind.Wall, 0, 1, 4, 6, Roof, Mirror: false, FillToGround: false, CarveAbove: true),
        ],
        [
            new("Granite")
            {
                [Road] = "Rocky Stone Road Block", [Base] = "Granite Block|Roughly Cut Stone Block", [Wall] = "Granite Block|Roughly Cut Stone Block",
                [Roof] = "Granite Shingle Roof Block",
            },
            new("White Stone")
            {
                [Road] = "Shell Limestone Road Block|Limestone Road Block", [Base] = "Fancy Stone Block|Refined Stone Block",
                [Wall] = "Highly Polished Stone Block|Fancy Stone Block", [Roof] = "Desert Shingle Roof Block",
            },
            new("Thatched") { [Road] = "Dirt Road Block", [Base] = "Rough Stone Block", [Wall] = "Rough Wood Block", [Roof] = "Plant Fiber Roof Block" },
        ], fit: Timbered, posts: true),
        new("Hedge Garden", Grass, Soil, gate: 4,
        [
            new("Hedge Bed", RoadBoxKind.Foundation, 0, 2, -1, 1, Field, Mirror: false, FillToGround: true, CarveAbove: false),
            new("Hedge", RoadBoxKind.Median, 0, 2, 1, 4, Hedge, Mirror: false, FillToGround: false, CarveAbove: true),
        ],
        [
            new("Green") { [Grass] = "Fertile Springlands Dirt", [Soil] = "Springlands Dirt", [Field] = "Farm Soil", [Hedge] = "Foliage" },
            new("Flowers") { [Grass] = "Flower Soil", [Soil] = "Springlands Dirt", [Field] = "Farm Soil", [Hedge] = "Foliage" },
            new("Sand Garden") { [Grass] = "Fine Sand|Sand", [Soil] = "Sand", [Field] = "Farm Soil", [Hedge] = "Foliage" },
        ], fit: [new("Springlands") { [Field] = "Fertile Springlands Dirt" }]),
        new("Fenced Garden", Flowers, Soil, gate: 4,
        [
            new("Garden Border", RoadBoxKind.Wall, 0, 1, 0, 2, Beam, Mirror: false, FillToGround: true, CarveAbove: true),
            new("Top Rail", RoadBoxKind.Curb, 0, 1, 2, 3, Wood, Mirror: false, FillToGround: false, CarveAbove: false),
        ],
        [
            new("Timber") { [Flowers] = "Flower Soil", [Soil] = "Springlands Dirt", [Beam] = "Rough Wood Block", [Wood] = "Refined Wood Block" },
            new("Stone and Timber") { [Flowers] = "Flower Soil", [Soil] = "Springlands Dirt", [Beam] = "Weathered Stone Block", [Wood] = "Refined Wood Block" },
            new("Vegetables")
            {
                [Flowers] = "Fertilised Farm Soil|Farm Soil", [Soil] = "Springlands Dirt", [Beam] = "Rough Wood Block", [Wood] = "Plaited Block|Rough Wood Block",
            },
        ], fit: [new("Springlands") { [Beam] = "Rough Stone Block", [Wood] = "Rough Wood Block" }]),
        new("Sunken Garden", Grass, Wall, gate: 6,
        [
            new("Flower Bed", RoadBoxKind.Custom, -3, 0, 0, 1, Flowers, Mirror: false, FillToGround: false, CarveAbove: true),
            new("Retaining Wall", RoadBoxKind.Wall, 0, 1, -1, 5, Wall, Mirror: false, FillToGround: true, CarveAbove: true),
        ],
        [
            new("Stone") { [Grass] = "Fertile Springlands Dirt", [Flowers] = "Flower Soil", [Wall] = "Weathered Stone Block" },
            new("White Stone") { [Grass] = "Fertile Springlands Dirt", [Flowers] = "Flower Soil", [Wall] = "Highly Polished Stone Block|Fancy Stone Block" },
            new("Mossy") { [Grass] = "Moss", [Flowers] = "Fertile Revelwood Dirt", [Wall] = "Drak Temple Block|Mycelium Overgrown Block" },
        ], lift: -3),
        new("Farmstead", Field, Soil, gate: 6,
        [
            new("Field Wall", RoadBoxKind.Wall, 0, 1, -1, 3, Base, Mirror: false, FillToGround: true, CarveAbove: true),
        ],
        [
            new("Rough Stone") { [Field] = "Farm Soil", [Soil] = "Springlands Dirt", [Base] = "Rough Flintstone Block" },
            new("Timber") { [Field] = "Farm Soil", [Soil] = "Springlands Dirt", [Base] = "Rough Wood Block" },
            new("Woven Fence") { [Field] = "Fertilised Farm Soil|Farm Soil", [Soil] = "Springlands Dirt", [Base] = "Plaited Block|Rough Wood Block" },
        ]),
        new("Palisade", Road, Base, gate: 6,
        [
            new("Wall Base", RoadBoxKind.Foundation, 0, 1, -2, 1, Base, Mirror: false, FillToGround: true, CarveAbove: false),
            new("High Wall", RoadBoxKind.Wall, 0, 1, 1, 7, Beam, Mirror: false, FillToGround: false, CarveAbove: true),
        ],
        [
            new("Timber") { [Road] = "Dirt Road Block", [Base] = "Rough Stone Block", [Beam] = "Tarred Wood Block" },
            new("Light Timber") { [Road] = "Rocky Stone Road Block", [Base] = "Weathered Stone Block", [Beam] = "Refined Wood Block" },
            new("Bamboo") { [Road] = "Sand", [Base] = "Rough Stone Block", [Beam] = "Bamboo Wood Block" },
        ], posts: true),
        new("Plaza", Road, Base, gate: 6,
        [
            new("Plaza Curb", RoadBoxKind.Curb, 0, 1, 0, 2, Trim, Mirror: false, FillToGround: true, CarveAbove: true),
            new("Outer Apron", RoadBoxKind.Sidewalk, 1, 3, 0, 1, Walk, Mirror: false, FillToGround: true, CarveAbove: true),
        ],
        [
            new("Cobble") { [Road] = "Smooth Stone Road Block", [Base] = "Rough Stone Block", [Trim] = "Fancy Stone Block", [Walk] = "Weathered Stone Block" },
            new("Brick")
            {
                [Road] = "Fired Bricks Block", [Base] = "Rough Stone Block", [Trim] = "Granite Block|Roughly Cut Stone Block", [Walk] = "Refined Stone Block",
            },
            new("Marble")
            {
                [Road] = "Highly Polished Stone Block|Fancy Stone Block", [Base] = "Rough Stone Block", [Trim] = "Red Marble Block|Fired Bricks Block",
                [Walk] = "Fancy Stone Block|Refined Stone Block",
            },
        ], was: "Cobbled Plaza"),
        new("Market Square", Road, Base, gate: 12,
        [
            new("Retaining Wall", RoadBoxKind.Foundation, 0, 1, -3, 0, Base, Mirror: false, FillToGround: true, CarveAbove: false),
            new("Edge", RoadBoxKind.Curb, 0, 1, 0, 1, Trim, Mirror: false, FillToGround: false, CarveAbove: true),
        ],
        [
            new("Limestone") { [Road] = "Limestone Road Block", [Base] = "Limestone Block", [Trim] = "Fancy Stone Block" },
            new("Brick") { [Road] = "Fired Bricks Block", [Base] = "Weathered Stone Block", [Trim] = "Refined Stone Block" },
            new("Timber Deck") { [Road] = "Refined Wood Block", [Base] = "Rough Stone Block", [Trim] = "Tarred Wood Block" },
        ], lift: 2),
        new("Terraced Citadel", Deck, Base, gate: 6,
        [
            new("Retaining Wall", RoadBoxKind.Foundation, 0, 2, -4, 1, Base, Mirror: false, FillToGround: true, CarveAbove: false),
            new("Parapet Wall", RoadBoxKind.Wall, 0, 1, 1, 6, Wall, Mirror: false, FillToGround: false, CarveAbove: true),
            new("Battlement Cap", RoadBoxKind.Curb, 0, 1, 6, 7, Trim, Mirror: false, FillToGround: false, CarveAbove: false),
        ],
        [
            new("City Wall")
            {
                [Deck] = "Refined Stone Block", [Base] = "Citywall Block|Castle Wall Stone Block", [Wall] = "Citywall Block|Castle Wall Stone Block",
                [Trim] = "Fancy Stone Block",
            },
            new("Brick")
            {
                [Deck] = "Granite Block|Roughly Cut Stone Block", [Base] = "Weathered Stone Block", [Wall] = "Fired Bricks Block", [Trim] = "Refined Stone Block",
            },
            new("Obsidian")
            {
                [Deck] = "Polished Granite Block|Granite Block", [Base] = "Castle Wall Stone Block|Citywall Block", [Wall] = "Obsidian Block|Polished Granite Block",
                [Trim] = "Metal Block",
            },
        ], lift: 3, padThickness: 2, posts: true),
        new("Temple Terrace", Deck, Base, gate: 12,
        [
            new("Retaining Wall", RoadBoxKind.Foundation, 0, 2, -5, 1, Base, Mirror: false, FillToGround: true, CarveAbove: false),
            new("Low Wall", RoadBoxKind.Wall, 0, 1, 1, 3, Wall, Mirror: false, FillToGround: false, CarveAbove: true),
            new("Top Rail", RoadBoxKind.Curb, 0, 1, 3, 4, Metal, Mirror: false, FillToGround: false, CarveAbove: false),
        ],
        [
            new("White Stone")
            {
                [Deck] = "Highly Polished Stone Block|Fancy Stone Block", [Base] = "Fancy Stone Block", [Wall] = "Highly Polished Stone Block|Fancy Stone Block",
                [Metal] = "Bronze Block|Copper Block|Red Marble Block",
            },
            new("Red Marble")
            {
                [Deck] = "Fancy Stone Block|Refined Stone Block", [Base] = "Red Marble Block|Fired Bricks Block", [Wall] = "Red Marble Block|Fired Bricks Block",
                [Metal] = "Bronze Block|Copper Block",
            },
            new("Midnight")
            {
                [Deck] = "Midnight Tomb Block|Polished Granite Block", [Base] = "Polished Granite Block|Granite Block",
                [Wall] = "Midnight Tomb Block|Polished Granite Block", [Metal] = "Bronze Block|Copper Block",
            },
        ], lift: 4, padThickness: 2, posts: true),
        new("Moated Keep", Road, Quay, gate: 6,
        [
            new("Wall Base", RoadBoxKind.Foundation, 0, 2, -2, 1, Quay, Mirror: false, FillToGround: true, CarveAbove: false),
            new("Keep Wall", RoadBoxKind.Wall, 0, 2, 1, 7, Quay, Mirror: false, FillToGround: false, CarveAbove: true),
            new("Battlement", RoadBoxKind.Curb, 1, 2, 7, 9, Trim, Mirror: false, FillToGround: false, CarveAbove: false),
            new("Moat", RoadBoxKind.Water, 3, 9, -4, 0, Quay, Mirror: false, FillToGround: false, CarveAbove: true),
        ],
        [
            new("Castle") { [Road] = "Rocky Stone Road Block", [Quay] = "Castle Wall Stone Block|Citywall Block", [Trim] = "Castle Block|Fancy Stone Block" },
            new("Brick") { [Road] = "Rocky Stone Road Block", [Quay] = "Fired Bricks Block", [Trim] = "Granite Block|Roughly Cut Stone Block" },
            new("Obsidian") { [Road] = "Ancient Road Block|Granite Rubble Road Block", [Quay] = "Obsidian Block|Polished Granite Block", [Trim] = "Metal Block" },
        ], fit: [new("Veilwater Basin") { [Quay] = "Castle Block|Shell Limestone Block" }], posts: true),

        // Ponds. The bed has to hold water: rubble, stone, moss and blocks do, dirt and sand don't.
        new("Natural Pond", Bed, Grass, gate: 0, [],
        [
            new("Meadow") { [Bed] = "Field Stones", [Grass] = "Flower Soil" },
            new("Mossy") { [Bed] = "Stone", [Grass] = "Moss" },
            new("Sandy") { [Bed] = "Veilwater Basin Sand|Rubble", [Grass] = "Fine Sand|Sand" },
        ], lift: -4, shore: 8),
        new("Garden Pond", Bed, Grass, gate: 0,
        [
            new("Stone Edge", RoadBoxKind.Curb, 0, 1, 0, 1, Trim, Mirror: false, FillToGround: true, CarveAbove: true),
            new("Flower Bed", RoadBoxKind.Custom, 1, 3, 0, 1, Flowers, Mirror: false, FillToGround: true, CarveAbove: true),
        ],
        [
            new("Stone") { [Bed] = "Field Stones", [Grass] = "Moss", [Trim] = "Weathered Stone Block", [Flowers] = "Flower Soil" },
            new("White Stone") { [Bed] = "Limestone", [Grass] = "Fertile Springlands Dirt", [Trim] = "Fancy Stone Block|Refined Stone Block", [Flowers] = "Flower Soil" },
            new("Timber") { [Bed] = "Rubble", [Grass] = "Fertile Springlands Dirt", [Trim] = "Rough Wood Block", [Flowers] = "Flower Soil" },
        ], lift: -3, shore: 4),
        new("Bathing Pool", Deck, Deck, gate: 0,
        [
            new("Pool Edge", RoadBoxKind.Curb, 0, 1, 0, 1, Trim, Mirror: false, FillToGround: true, CarveAbove: true),
            new("Path", RoadBoxKind.Sidewalk, 1, 4, 0, 1, Walk, Mirror: false, FillToGround: true, CarveAbove: true),
        ],
        [
            new("White Stone") { [Deck] = "Highly Polished Stone Block|Fancy Stone Block", [Trim] = "Red Marble Block|Fired Bricks Block", [Walk] = "Fancy Stone Block|Refined Stone Block" },
            new("Limestone") { [Deck] = "Limestone Block", [Trim] = "Fancy Stone Block", [Walk] = "Shell Limestone Block|Weathered Stone Block" },
        ], lift: -4, shore: 3),
    ];
}
