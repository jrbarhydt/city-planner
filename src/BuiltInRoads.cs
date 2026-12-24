namespace CityPlanner;

/// <summary>The roads, canals and bridges that come with the mod. Players' settings refer to them by name, so names stay.</summary>
internal sealed partial record RoadPreset
{
    public static readonly BuiltInSpec[] BuiltInSpecs =
    [
        new("Plain Road", "A 4 m dirt road", pick =>
        [
            new("Roadway", RoadBoxKind.Roadway, -4, 4, 0, 1, pick(["Dirt Road", "Smooth Stone Road", "Rocky Stone Road"], true), Mirror: false, FillToGround: true, CarveAbove: true),
        ]),
        new("Cobble Street", "A 4 m stone road with level curbs and sidewalks", pick => Street(4, 4, 1,
            pick(["Rocky Stone Road", "Smooth Stone Road", "Dirt Road"], true),
            pick(["Refined Stone Block", "Rough Stone Block", "Stone"], false),
            pick(["Weathered Stone Block", "Refined Stone Block", "Rough Stone Block"], false),
            pick(["Rough Stone Block", "Stone", "Refined Stone Block"], false))),
        new("Brick Street", "A 5 m brick road with dark curbs and light sidewalks", pick => Street(5, 4, 1,
            pick(["Fired Bricks Block", .. StyleBlocks.Roads], true),
            pick(["Granite Block", .. StyleBlocks.Stones], false),
            pick(["Refined Stone Block", .. StyleBlocks.Stones], false),
            pick(["Rough Stone Block", .. StyleBlocks.Stones], false))),
        new("Sandstone Street", "A 5 m road in warm, light stone", pick => Street(5, 4, 1,
            pick(["Limestone Road Block", .. StyleBlocks.Roads], true),
            pick(["Desert City Wall", "Mixed Sandstone Block", .. StyleBlocks.Stones], false),
            pick(["Regular Sandstone Block", "Refined Sandstone Block", "Limestone Block", .. StyleBlocks.Stones], false),
            pick(["Rough Sandstone Block", .. StyleBlocks.Stones], false))),
        new("Granite Street", "A 6 m road in dark stone with raised sidewalks", pick => Street(6, 4, 2,
            pick(["Granite Rubble Road Block", .. StyleBlocks.Roads], true),
            pick(["Polished Granite Block", .. StyleBlocks.Stones], false),
            pick(["Granite Block", "Roughly Cut Stone Block", .. StyleBlocks.Stones], false),
            pick(["Roughly Cut Stone Block", "Granite Block", .. StyleBlocks.Stones], false))),
        new("Lantern Street", "A dark 5 m road with a glowing line along both sides", pick => Street(5, 4, 1,
            pick(["Granite Rubble Road Block", .. StyleBlocks.Roads], true),
            pick(["Yellow Luminescent Block", "White Luminescent Block", .. StyleBlocks.Stones], false),
            pick(["Polished Granite Block", "Granite Block", .. StyleBlocks.Stones], false),
            pick(["Granite Block", .. StyleBlocks.Stones], false), "Light Strip")),
        new("City Avenue", "A 6 m road with raised curbs and wide sidewalks", pick => Street(6, 5, 2,
            pick(["Smooth Stone Road", "Rocky Stone Road", "Dirt Road"], true),
            pick(["Fancy Stone Block", "Refined Stone Block", "Rough Stone Block"], false),
            pick(["Refined Stone Block", "Weathered Stone Block", "Rough Stone Block"], false),
            pick(["Rough Stone Block", "Stone"], false))),
        new("Green Avenue", "A 6 m road with hedges between the road and the sidewalks", pick =>
        [
            new("Foundation", RoadBoxKind.Foundation, -13, 13, -2, 0, pick(["Rough Stone Block", .. StyleBlocks.Stones], false), Mirror: false, FillToGround: true, CarveAbove: false),
            new("Roadway", RoadBoxKind.Roadway, -6, 6, 0, 1, pick(["Smooth Stone Road Block", .. StyleBlocks.Roads], true), Mirror: false, FillToGround: false, CarveAbove: true),
            new("Curb", RoadBoxKind.Curb, 6, 7, 0, 1, pick(["Fancy Stone Block", .. StyleBlocks.Stones], false), Mirror: true, FillToGround: false, CarveAbove: true),
            new("Hedge", RoadBoxKind.Wall, 7, 9, 0, 3, pick(StyleBlocks.Hedge, false), Mirror: true, FillToGround: false, CarveAbove: true),
            new("Sidewalk", RoadBoxKind.Sidewalk, 9, 13, 0, 1, pick(["Weathered Stone Block", .. StyleBlocks.Stones], false), Mirror: true, FillToGround: false, CarveAbove: true),
        ]),
        new("Grand Boulevard", "An 8 m road with flowers in the middle and wide sidewalks", pick => Street(8, 5, 2,
            pick(["Smooth Stone Road", "Limestone Road", "Rocky Stone Road"], true),
            pick(["Fancy Stone Block", "Refined Stone Block", "Rough Stone Block"], false),
            pick(["Refined Stone Block", "Weathered Stone Block", "Rough Stone Block"], false),
            pick(["Rough Stone Block", "Stone"], false), middle:
            new("Planter Median", RoadBoxKind.Median, -1, 1, 0, 2, pick(StyleBlocks.Flowers, false), Mirror: false, FillToGround: false, CarveAbove: true))),
        new("Royal Way", "An 8 m road in white stone with a red carpet in the middle", pick => Street(8, 5, 2,
            pick(["Highly Polished Stone Block", "Fancy Stone Block", .. StyleBlocks.Roads], true),
            pick(["Red Marble Block", "Fired Bricks Block", .. StyleBlocks.Stones], false),
            pick(["Fancy Stone Block", .. StyleBlocks.Stones], false),
            pick(["Rough Stone Block", .. StyleBlocks.Stones], false), middle:
            new("Carpet", RoadBoxKind.Median, -2, 2, 0, 1, pick(StyleBlocks.Carpet, false), Mirror: false, FillToGround: false, CarveAbove: true))),
        new("Tiled Lane", "A 5 m road between low walls of red roof tiles", pick =>
        {
            var stone = pick(["Limestone Block", .. StyleBlocks.Stones], false);
            return
            [
                new("Foundation", RoadBoxKind.Foundation, -7, 7, -2, 0, stone, Mirror: false, FillToGround: true, CarveAbove: false),
                new("Roadway", RoadBoxKind.Roadway, -5, 5, 0, 1, pick(["Shell Limestone Road Block", "Limestone Road Block", .. StyleBlocks.Roads], true), Mirror: false, FillToGround: false, CarveAbove: true),
                new("Curb", RoadBoxKind.Curb, 5, 6, 0, 1, stone, Mirror: true, FillToGround: false, CarveAbove: true),
                new("Wall Base", RoadBoxKind.Wall, 6, 7, 0, 2, stone, Mirror: true, FillToGround: false, CarveAbove: true),
                new("Tile Wall", RoadBoxKind.Wall, 6, 7, 2, 5, pick(["Roof Tiles Block", .. StyleBlocks.Roofs], false), Mirror: true, FillToGround: false, CarveAbove: true),
            ];
        }),
        new("Village Lane", "A 4 m dirt road with rough edges and grass beside it", pick =>
        [
            new("Roadway", RoadBoxKind.Roadway, -4, 4, 0, 1, pick(["Dirt Road Block", .. StyleBlocks.Roads], true), Mirror: false, FillToGround: true, CarveAbove: true),
            new("Edging", RoadBoxKind.Curb, 4, 5, 0, 1, pick(["Rough Flintstone Block", "Rough Stone Block", .. StyleBlocks.Stones], false), Mirror: true, FillToGround: true, CarveAbove: true),
            new("Grass", RoadBoxKind.Custom, 5, 8, 0, 1, pick(StyleBlocks.Grass, false), Mirror: true, FillToGround: true, CarveAbove: true),
        ]),
        new("Garden Path", "A 2 m path between flower beds", pick =>
        [
            new("Path", RoadBoxKind.Roadway, -2, 2, 0, 1, pick(["Shell Limestone Road Block", .. StyleBlocks.Roads], true), Mirror: false, FillToGround: true, CarveAbove: true),
            new("Edging", RoadBoxKind.Curb, 2, 3, 0, 1, pick(["Rough Stone Block", .. StyleBlocks.Stones], false), Mirror: true, FillToGround: true, CarveAbove: true),
            new("Flower Bed", RoadBoxKind.Custom, 3, 5, 0, 1, pick(StyleBlocks.Flowers, false), Mirror: true, FillToGround: true, CarveAbove: true),
        ]),
        new("Boardwalk", "A 4 m wooden path with raised edges", pick =>
        {
            var beams = pick(["Tarred Wood Block", "Rough Wood Block", .. StyleBlocks.Woods], false);
            return
            [
                new("Beams", RoadBoxKind.Foundation, -5, 5, -1, 0, beams, Mirror: false, FillToGround: true, CarveAbove: false),
                new("Deck", RoadBoxKind.Roadway, -4, 4, 0, 1, pick(["Refined Wood Block", .. StyleBlocks.Woods], false), Mirror: false, FillToGround: false, CarveAbove: true),
                new("Edge", RoadBoxKind.Curb, 4, 5, 0, 2, beams, Mirror: true, FillToGround: false, CarveAbove: true),
            ];
        }),
        new("Elevated Bridge", "A 4 m stone road that floats 2 m above the ground", pick =>
        [
            new("Bridge Deck", RoadBoxKind.Roadway, -4, 4, 4, 5, pick(["Refined Stone Block", "Rough Stone Block", "Smooth Stone Road"], false), Mirror: false, FillToGround: false, CarveAbove: true),
            new("Parapet", RoadBoxKind.Wall, 4, 6, 4, 7, pick(["Fancy Stone Block", "Refined Stone Block", "Rough Stone Block"], false), Mirror: true, FillToGround: false, CarveAbove: false),
        ]),
    ];

    /// <summary>A road with a curb and a sidewalk on both sides.</summary>
    /// <param name="half">Half the width of the road, in cells: 4 is a 4 m road.</param>
    /// <param name="top">Where curbs and sidewalks end: 1 is level with the road.</param>
    private static List<CrossSectionBox> Street(int half, int walk, int top, byte road, byte curb, byte sidewalk, byte foundation,
        string curbName = "Curb", CrossSectionBox? middle = null)
    {
        List<CrossSectionBox> parts =
        [
            new("Foundation", RoadBoxKind.Foundation, -half - 1 - walk, half + 1 + walk, -2, 0, foundation, Mirror: false, FillToGround: true, CarveAbove: false),
            new("Roadway", RoadBoxKind.Roadway, -half, half, 0, 1, road, Mirror: false, FillToGround: false, CarveAbove: true),
        ];
        if (middle is not null) parts.Add(middle);
        parts.Add(new(curbName, RoadBoxKind.Curb, half, half + 1, 0, top, curb, Mirror: true, FillToGround: false, CarveAbove: true));
        parts.Add(new("Sidewalk", RoadBoxKind.Sidewalk, half + 1, half + 1 + walk, 0, top, sidewalk, Mirror: true, FillToGround: false, CarveAbove: true));
        return parts;
    }

    public static readonly BuiltInSpec[] CanalBuiltInSpecs =
    [
        new("Simple Canal", "3 m of water between stone walls", pick => Canal(3, 3, 0,
            pick(["Rough Stone Block", "Refined Stone Block", "Underwater Mud", "Stone"], false),
            pick(["Rough Stone Block", "Refined Stone Block"], false),
            [
                new("Coping", RoadBoxKind.Curb, 3, 4, 0, 1, pick(["Refined Stone Block", "Fancy Stone Block", "Rough Stone Block"], false), Mirror: true, FillToGround: false, CarveAbove: true),
            ])),
        new("Venetian Quay", "4 m of water with a raised edge and a path on both sides", pick => Canal(4, 4, 1,
            pick(["Rough Stone Block", "Refined Stone Block", "Underwater Mud", "Stone"], false),
            pick(["Weathered Stone Block", "Rough Stone Block"], false),
            [
                new("Coping", RoadBoxKind.Curb, 4, 5, 1, 2, pick(["Fancy Stone Block", "Refined Stone Block", "Rough Stone Block"], false), Mirror: true, FillToGround: false, CarveAbove: true),
                new("Promenade", RoadBoxKind.Sidewalk, 5, 9, 0, 1, pick(["Refined Stone Block", "Smooth Stone Road", "Weathered Stone Block"], false), Mirror: true, FillToGround: true, CarveAbove: true),
            ])),
        new("Tiled Canal", "4 m of water between low walls of blue roof tiles, with a path on both sides", pick =>
        {
            var stone = pick(["Limestone Block", .. StyleBlocks.Stones], false);
            return Canal(4, 4, 1, stone, stone,
            [
                new("Tile Wall", RoadBoxKind.Wall, 4, 5, 1, 3, pick(["Desert Shingle Roof Block", .. StyleBlocks.Roofs], false), Mirror: true, FillToGround: false, CarveAbove: true),
                new("Promenade", RoadBoxKind.Sidewalk, 5, 9, 0, 1, pick(["Highly Polished Stone Block", "Fancy Stone Block", .. StyleBlocks.Stones], false), Mirror: true, FillToGround: true, CarveAbove: true),
            ]);
        }),
        new("Harbor Quay", "5 m of water with a low path and a higher wall behind it", pick =>
        {
            var wallMat = pick(["Citywall Block", "Castle Wall Stone Block", "Rough Stone Block"], false);
            return Canal(5, 4, 1, pick(["Rough Stone Block", "Underwater Mud", "Stone"], false), wallMat,
            [
                new("Towpath", RoadBoxKind.Sidewalk, 6, 8, 0, 1, pick(["Weathered Stone Block", "Refined Stone Block", "Rough Stone Block"], false), Mirror: true, FillToGround: true, CarveAbove: true),
                new("Upper Quay", RoadBoxKind.Wall, 8, 9, 0, 3, wallMat, Mirror: true, FillToGround: true, CarveAbove: false),
                new("Coping", RoadBoxKind.Curb, 8, 9, 3, 4, pick(["Fancy Stone Block", "Refined Stone Block", "Rough Stone Block"], false), Mirror: true, FillToGround: false, CarveAbove: true),
            ], "Lower Quay");
        }),
        new("Timber Wharf", "6 m of water with wide wooden decks on both sides", pick =>
        {
            var beams = pick(["Tarred Wood Block", "Rough Wood Block", .. StyleBlocks.Woods], false);
            return Canal(6, 4, 1, pick(["Rough Stone Block", .. StyleBlocks.Stones], false), beams,
            [
                new("Deck", RoadBoxKind.Sidewalk, 7, 13, 0, 1, pick(["Refined Wood Block", .. StyleBlocks.Woods], false), Mirror: true, FillToGround: true, CarveAbove: true),
            ]);
        }),
        new("Grand Canal", "8 m of water with a raised edge and wide paths", pick => Canal(8, 5, 1,
            pick(["Rough Stone Block", .. StyleBlocks.Stones], false),
            pick(["Limestone Block", .. StyleBlocks.Stones], false),
            [
                new("Coping", RoadBoxKind.Curb, 8, 9, 1, 2, pick(["Fancy Stone Block", .. StyleBlocks.Stones], false), Mirror: true, FillToGround: false, CarveAbove: true),
                new("Promenade", RoadBoxKind.Sidewalk, 9, 15, 0, 1, pick(["Regular Sandstone Block", "Refined Sandstone Block", "Refined Stone Block", .. StyleBlocks.Stones], false), Mirror: true, FillToGround: true, CarveAbove: true),
            ])),
        new("Garden Stream", "2 m of shallow water between rough stones and flowers", pick =>
        {
            var stone = pick(["Rough Flintstone Block", "Rough Stone Block", .. StyleBlocks.Stones], false);
            return Canal(2, 2, 1, stone, stone,
            [
                new("Flower Bed", RoadBoxKind.Custom, 3, 6, 0, 1, pick(StyleBlocks.Flowers, false), Mirror: true, FillToGround: true, CarveAbove: true),
            ]);
        }),
        new("Stone Aqueduct", "3 m of water in a stone channel that floats above the ground", pick =>
        {
            var wallMat = pick(["Refined Stone Block", "Rough Stone Block"], false);
            return
            [
                new("Trough Bed", RoadBoxKind.Foundation, -4, 4, 3, 4, wallMat, Mirror: false, FillToGround: false, CarveAbove: false),
                new("Water", RoadBoxKind.Water, -3, 3, 4, 6, 0, Mirror: false, FillToGround: false, CarveAbove: true),
                new("Trough Wall", RoadBoxKind.Wall, 3, 4, 4, 6, wallMat, Mirror: true, FillToGround: false, CarveAbove: false),
                new("Coping", RoadBoxKind.Curb, 3, 4, 6, 7, pick(["Fancy Stone Block", "Refined Stone Block", "Rough Stone Block"], false), Mirror: true, FillToGround: false, CarveAbove: false),
            ];
        }),
    ];

    /// <summary>Water in the ground between two walls, and what is beside or on top of them.</summary>
    /// <param name="wallTop">Where the walls end: 1 is level with the ground, 0 leaves room for a cap that is.</param>
    private static List<CrossSectionBox> Canal(int half, int depth, int wallTop, byte bed, byte wall, List<CrossSectionBox> beside, string wallName = "Quay Wall") =>
    [
        new("Canal Bed", RoadBoxKind.Foundation, -half - 1, half + 1, -depth - 1, -depth, bed, Mirror: false, FillToGround: true, CarveAbove: false),
        new("Water", RoadBoxKind.Water, -half, half, -depth, 0, 0, Mirror: false, FillToGround: false, CarveAbove: true),
        new(wallName, RoadBoxKind.Wall, half, half + 1, -depth - 1, wallTop, wall, Mirror: true, FillToGround: true, CarveAbove: false),
        .. beside,
    ];

    public static readonly BuiltInSpec[] BridgeBuiltInSpecs =
    [
        new("Timber Footbridge", "3 m wide, with a low wooden railing", pick =>
        [
            new("Timber Deck", RoadBoxKind.Roadway, -3, 3, 0, 1, pick(["Refined Wood Block", "Rough Wood Block", "Half-Timbered Block", "Wood"], false), Mirror: false, FillToGround: false, CarveAbove: true),
            new("Railing", RoadBoxKind.Wall, 3, 5, 0, 2, pick(["Rough Wood Block", "Refined Wood Block", "Half-Timbered Block"], false), Mirror: true, FillToGround: false, CarveAbove: false),
        ], new BridgeSpec(DeckClearanceCells: 0, ArchRiseCells: 2, PierSpacingCells: 0, PierWidthCells: 2, PierMaterialId: 0, VaultedUnderside: false)),

        new("Venetian Canal Bridge", "4 m wide stone arch with low walls", pick =>
        [
            new("Bridge Deck", RoadBoxKind.Roadway, -4, 4, 0, 1, pick(["Weathered Stone Block", "Refined Stone Block", "Rough Stone Block"], false), Mirror: false, FillToGround: false, CarveAbove: true),
            new("Arch Rib", RoadBoxKind.Foundation, -5, 5, -1, 0, pick(["Refined Stone Block", "Rough Stone Block"], false), Mirror: false, FillToGround: false, CarveAbove: false),
            new("Parapet", RoadBoxKind.Wall, 4, 6, 0, 2, pick(["Fancy Stone Block", "Refined Stone Block", "Rough Stone Block"], false), Mirror: true, FillToGround: false, CarveAbove: false),
        ], new BridgeSpec(DeckClearanceCells: 1, ArchRiseCells: 2, PierSpacingCells: 0, PierWidthCells: 2, PierMaterialId: 0, VaultedUnderside: true)),

        new("Stone Arch Bridge", "4 m wide with sidewalks, walls and piers", pick =>
        [
            new("Bridge Deck", RoadBoxKind.Roadway, -4, 4, 0, 1, pick(["Weathered Stone Block", "Refined Stone Block", "Rough Stone Block"], false), Mirror: false, FillToGround: false, CarveAbove: true),
            new("Deck Beam", RoadBoxKind.Foundation, -7, 7, -1, 0, pick(["Rough Stone Block", "Refined Stone Block"], false), Mirror: false, FillToGround: false, CarveAbove: false),
            new("Sidewalk", RoadBoxKind.Sidewalk, 4, 6, 0, 1, pick(["Refined Stone Block", "Weathered Stone Block", "Rough Stone Block"], false), Mirror: true, FillToGround: false, CarveAbove: true),
            new("Parapet", RoadBoxKind.Wall, 6, 8, 0, 3, pick(["Fancy Stone Block", "Refined Stone Block", "Rough Stone Block"], false), Mirror: true, FillToGround: false, CarveAbove: false),
        ], new BridgeSpec(DeckClearanceCells: 1, ArchRiseCells: 3, PierSpacingCells: 16, PierWidthCells: 2, PierMaterialId: 0, VaultedUnderside: true)),

        new("Tiled Bridge", "4 m wide stone arch with walls of red roof tiles", pick =>
        {
            var stone = pick(["Limestone Block", .. StyleBlocks.Stones], false);
            return
            [
                new("Bridge Deck", RoadBoxKind.Roadway, -4, 4, 0, 1, pick(["Regular Sandstone Block", "Refined Sandstone Block", .. StyleBlocks.Stones], false), Mirror: false, FillToGround: false, CarveAbove: true),
                new("Arch Rib", RoadBoxKind.Foundation, -5, 5, -1, 0, stone, Mirror: false, FillToGround: false, CarveAbove: false),
                new("Wall Base", RoadBoxKind.Wall, 4, 6, 0, 1, stone, Mirror: true, FillToGround: false, CarveAbove: false),
                new("Tile Wall", RoadBoxKind.Wall, 4, 6, 1, 3, pick(["Roof Tiles Block", .. StyleBlocks.Roofs], false), Mirror: true, FillToGround: false, CarveAbove: false),
            ];
        }, new BridgeSpec(DeckClearanceCells: 1, ArchRiseCells: 2, PierSpacingCells: 0, PierWidthCells: 2, PierMaterialId: 0, VaultedUnderside: true)),

        new("Garden Bridge", "4 m wide stone arch with flowers along both sides", pick =>
        {
            var stone = pick(["Refined Stone Block", .. StyleBlocks.Stones], false);
            return
            [
                new("Bridge Deck", RoadBoxKind.Roadway, -4, 4, 0, 1, pick(["Weathered Stone Block", .. StyleBlocks.Stones], false), Mirror: false, FillToGround: false, CarveAbove: true),
                new("Deck Beam", RoadBoxKind.Foundation, -7, 7, -1, 0, stone, Mirror: false, FillToGround: false, CarveAbove: false),
                new("Flower Bed", RoadBoxKind.Custom, 4, 6, 0, 2, pick(StyleBlocks.Flowers, false), Mirror: true, FillToGround: false, CarveAbove: true),
                new("Parapet", RoadBoxKind.Wall, 6, 7, 0, 3, stone, Mirror: true, FillToGround: false, CarveAbove: false),
            ];
        }, new BridgeSpec(DeckClearanceCells: 1, ArchRiseCells: 2, PierSpacingCells: 0, PierWidthCells: 2, PierMaterialId: 0, VaultedUnderside: true)),

        new("Timber Trestle", "4 m wide wooden road on many thin posts", pick =>
        {
            var beams = pick(["Tarred Wood Block", "Rough Wood Block", .. StyleBlocks.Woods], false);
            return
            [
                new("Timber Deck", RoadBoxKind.Roadway, -4, 4, 0, 1, pick(["Refined Wood Block", .. StyleBlocks.Woods], false), Mirror: false, FillToGround: false, CarveAbove: true),
                new("Beams", RoadBoxKind.Foundation, -5, 5, -1, 0, beams, Mirror: false, FillToGround: false, CarveAbove: false),
                new("Railing", RoadBoxKind.Wall, 4, 5, 0, 3, pick(["Rough Wood Block", .. StyleBlocks.Woods], false), Mirror: true, FillToGround: false, CarveAbove: false),
            ];
        }, new BridgeSpec(DeckClearanceCells: 2, ArchRiseCells: 0, PierSpacingCells: 8, PierWidthCells: 1, PierMaterialId: 0, VaultedUnderside: false)),

        new("Brick Arch Bridge", "5 m wide in brick with dark stone on top", pick =>
        {
            var brick = pick(["Fired Bricks Block", .. StyleBlocks.Stones], false);
            var stone = pick(["Granite Block", .. StyleBlocks.Stones], false);
            return
            [
                new("Bridge Deck", RoadBoxKind.Roadway, -5, 5, 0, 1, stone, Mirror: false, FillToGround: false, CarveAbove: true),
                new("Arch Masonry", RoadBoxKind.Foundation, -6, 6, -2, 0, brick, Mirror: false, FillToGround: false, CarveAbove: false),
                new("Parapet", RoadBoxKind.Wall, 5, 7, 0, 3, brick, Mirror: true, FillToGround: false, CarveAbove: false),
                new("Coping", RoadBoxKind.Curb, 5, 7, 3, 4, stone, Mirror: true, FillToGround: false, CarveAbove: false),
            ];
        }, new BridgeSpec(DeckClearanceCells: 1, ArchRiseCells: 3, PierSpacingCells: 16, PierWidthCells: 2, PierMaterialId: 0, VaultedUnderside: true)),

        new("Grand Viaduct", "6 m wide with sidewalks, on tall piers", pick =>
        [
            new("Viaduct Deck", RoadBoxKind.Roadway, -6, 6, 0, 1, pick(["Refined Stone Block", "Weathered Stone Block", "Rough Stone Block"], false), Mirror: false, FillToGround: false, CarveAbove: true),
            new("Arch Masonry", RoadBoxKind.Foundation, -9, 9, -2, 0, pick(["Citywall Block", "Castle Wall Stone Block", "Rough Stone Block"], false), Mirror: false, FillToGround: false, CarveAbove: false),
            new("Sidewalk", RoadBoxKind.Sidewalk, 6, 8, 0, 1, pick(["Weathered Stone Block", "Refined Stone Block", "Rough Stone Block"], false), Mirror: true, FillToGround: false, CarveAbove: true),
            new("Battlement", RoadBoxKind.Wall, 8, 10, 0, 3, pick(["Fancy Stone Block", "Refined Stone Block", "Rough Stone Block"], false), Mirror: true, FillToGround: false, CarveAbove: false),
        ], new BridgeSpec(DeckClearanceCells: 3, ArchRiseCells: 2, PierSpacingCells: 12, PierWidthCells: 2, PierMaterialId: 0, VaultedUnderside: true)),

        new("Royal Bridge", "8 m wide in white stone, with a red carpet and bronze on the walls", pick =>
        {
            var stone = pick(["Fancy Stone Block", .. StyleBlocks.Stones], false);
            return
            [
                new("Bridge Deck", RoadBoxKind.Roadway, -8, 8, 0, 1, pick(["Highly Polished Stone Block", .. StyleBlocks.Stones], false), Mirror: false, FillToGround: false, CarveAbove: true),
                new("Arch Masonry", RoadBoxKind.Foundation, -9, 9, -2, 0, stone, Mirror: false, FillToGround: false, CarveAbove: false),
                new("Carpet", RoadBoxKind.Median, -2, 2, 0, 1, pick(StyleBlocks.Carpet, false), Mirror: false, FillToGround: false, CarveAbove: true),
                new("Parapet", RoadBoxKind.Wall, 8, 10, 0, 3, stone, Mirror: true, FillToGround: false, CarveAbove: false),
                new("Top Rail", RoadBoxKind.Curb, 8, 10, 3, 4, pick(["Bronze Block", "Copper Block", "Red Marble Block", .. StyleBlocks.Stones], false), Mirror: true, FillToGround: false, CarveAbove: false),
            ];
        }, new BridgeSpec(DeckClearanceCells: 2, ArchRiseCells: 3, PierSpacingCells: 20, PierWidthCells: 3, PierMaterialId: 0, VaultedUnderside: true)),
    ];
}
