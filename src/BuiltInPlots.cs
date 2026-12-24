namespace CityPlanner;

/// <summary>The plots that come with the mod. Players' settings refer to them by name, so names stay.</summary>
internal sealed partial record PlotPreset
{
    public static readonly BuiltInSpec[] BuiltInSpecs =
    [
        new("House Plot", "Level ground with a low stone edge", pick =>
            Plot(pick(["Springlands Dirt", "Dirt", "Smooth Stone Road"], false), pick(["Rough Stone Block", "Stone", "Refined Stone Block"], false), gate: 0, parts:
            [
                new("Border Curb", RoadBoxKind.Curb, 0, 1, 0, 1, pick(["Refined Stone Block", "Rough Stone Block", "Weathered Stone Block"], false), Mirror: false, FillToGround: true, CarveAbove: true),
            ])),
        new("Walled Estate", "A yard with a 2 m stone wall and a gate", pick =>
        {
            var foundMat = pick(["Rough Stone Block", "Stone", "Refined Stone Block"], false);
            return Plot(pick(["Springlands Dirt", "Farm Soil", "Dirt"], false), foundMat, gate: 4, parts:
            [
                new("Retaining Base", RoadBoxKind.Foundation, 0, 1, -2, 1, foundMat, Mirror: false, FillToGround: true, CarveAbove: false),
                new("Estate Wall", RoadBoxKind.Wall, 0, 1, 1, 5, pick(["Weathered Stone Block", "Rough Stone Block"], false), Mirror: false, FillToGround: false, CarveAbove: true),
                new("Wall Coping", RoadBoxKind.Curb, 0, 1, 5, 6, pick(["Fancy Stone Block", "Refined Stone Block", "Rough Stone Block"], false), Mirror: false, FillToGround: false, CarveAbove: false),
            ]);
        }),
        new("Tiled Courtyard", "A paved yard with 2.5 m walls of red roof tiles", pick =>
        {
            var stone = pick(["Limestone Block", .. StyleBlocks.Stones], false);
            return Plot(pick(["Shell Limestone Road Block", "Limestone Road Block", .. StyleBlocks.Roads], true), stone, gate: 6, parts:
            [
                new("Wall Base", RoadBoxKind.Foundation, 0, 1, -2, 2, stone, Mirror: false, FillToGround: true, CarveAbove: false),
                new("Tile Wall", RoadBoxKind.Wall, 0, 1, 2, 6, pick(["Roof Tiles Block", .. StyleBlocks.Roofs], false), Mirror: false, FillToGround: false, CarveAbove: true),
            ]);
        }),
        new("Blue Tile Garden", "Grass and flower beds behind 2 m walls of blue roof tiles", pick =>
        {
            var stone = pick(["Highly Polished Stone Block", "Fancy Stone Block", .. StyleBlocks.Stones], false);
            return Plot(pick(StyleBlocks.Grass, false), stone, gate: 4, parts:
            [
                new("Flower Bed", RoadBoxKind.Custom, -3, 0, 0, 1, pick(StyleBlocks.Flowers, false), Mirror: false, FillToGround: false, CarveAbove: true),
                new("Wall Base", RoadBoxKind.Foundation, 0, 1, -2, 2, stone, Mirror: false, FillToGround: true, CarveAbove: false),
                new("Tile Wall", RoadBoxKind.Wall, 0, 1, 2, 5, pick(["Desert Shingle Roof Block", .. StyleBlocks.Roofs], false), Mirror: false, FillToGround: false, CarveAbove: true),
            ]);
        }),
        new("Shingled Manor", "A yard with a dark stone wall, shingles along the top and posts", pick =>
        {
            var stone = pick(["Granite Block", "Roughly Cut Stone Block", .. StyleBlocks.Stones], false);
            return Plot(pick(["Rocky Stone Road Block", .. StyleBlocks.Roads], true), stone, gate: 6, posts: true, parts:
            [
                new("Wall Base", RoadBoxKind.Foundation, 0, 1, -2, 1, stone, Mirror: false, FillToGround: true, CarveAbove: false),
                new("Stone Wall", RoadBoxKind.Wall, 0, 1, 1, 4, stone, Mirror: false, FillToGround: false, CarveAbove: true),
                new("Shingles", RoadBoxKind.Wall, 0, 1, 4, 6, pick(["Granite Shingle Roof Block", .. StyleBlocks.Roofs], false), Mirror: false, FillToGround: false, CarveAbove: true),
            ]);
        }),
        new("Hedge Garden", "Grass behind a thick 1.5 m hedge", pick =>
            Plot(pick(StyleBlocks.Grass, false), pick(["Springlands Dirt", "Dirt", "Rough Stone Block"], false), gate: 4, parts:
            [
                new("Hedge Bed", RoadBoxKind.Foundation, 0, 2, -1, 1, pick(["Farm Soil", "Springlands Dirt", "Dirt", "Rough Stone Block"], false), Mirror: false, FillToGround: true, CarveAbove: false),
                new("Hedge", RoadBoxKind.Median, 0, 2, 1, 4, pick(StyleBlocks.Hedge, false), Mirror: false, FillToGround: false, CarveAbove: true),
            ])),
        new("Fenced Garden", "Soil for flowers behind a low wooden wall", pick =>
            Plot(pick(StyleBlocks.Flowers, false), pick(["Springlands Dirt", "Dirt", "Rough Stone Block"], false), gate: 4, parts:
            [
                new("Garden Border", RoadBoxKind.Wall, 0, 1, 0, 2, pick(["Rough Wood Block", "Half-Timbered Block", "Foliage", "Rough Stone Block"], false), Mirror: false, FillToGround: true, CarveAbove: true),
                new("Top Rail", RoadBoxKind.Curb, 0, 1, 2, 3, pick(["Refined Wood Block", "Rough Wood Block", "Rough Stone Block"], false), Mirror: false, FillToGround: false, CarveAbove: false),
            ])),
        new("Sunken Garden", "Grass and flower beds 1.5 m below the ground, with stairs down", pick =>
        {
            var stone = pick(["Weathered Stone Block", .. StyleBlocks.Stones], false);
            return Plot(pick(StyleBlocks.Grass, false), stone, gate: 6, lift: -3, parts:
            [
                new("Flower Bed", RoadBoxKind.Custom, -3, 0, 0, 1, pick(StyleBlocks.Flowers, false), Mirror: false, FillToGround: false, CarveAbove: true),
                new("Retaining Wall", RoadBoxKind.Wall, 0, 1, -1, 5, stone, Mirror: false, FillToGround: true, CarveAbove: true),
            ]);
        }),
        new("Farmstead", "Farm soil inside a low wall of rough stone", pick =>
            Plot(pick(["Farm Soil", "Springlands Dirt", "Dirt"], false), pick(["Springlands Dirt", "Dirt", "Rough Stone Block"], false), gate: 6, parts:
            [
                new("Field Wall", RoadBoxKind.Wall, 0, 1, -1, 3, pick(["Rough Flintstone Block", "Rough Stone Block", .. StyleBlocks.Stones], false), Mirror: false, FillToGround: true, CarveAbove: true),
            ])),
        new("Palisade", "A dirt yard behind a 3 m wooden wall with posts", pick =>
            Plot(pick(["Dirt Road Block", .. StyleBlocks.Roads], true), pick(["Rough Stone Block", .. StyleBlocks.Stones], false), gate: 6, posts: true, parts:
            [
                new("Wall Base", RoadBoxKind.Foundation, 0, 1, -2, 1, pick(["Rough Stone Block", .. StyleBlocks.Stones], false), Mirror: false, FillToGround: true, CarveAbove: false),
                new("Wooden Wall", RoadBoxKind.Wall, 0, 1, 1, 7, pick(["Tarred Wood Block", "Rough Wood Block", .. StyleBlocks.Woods], false), Mirror: false, FillToGround: false, CarveAbove: true),
            ])),
        new("Cobbled Plaza", "A paved square with a raised edge and a path around it", pick =>
            Plot(pick(["Smooth Stone Road", "Rocky Stone Road", "Refined Stone Block"], true), pick(["Rough Stone Block", "Stone", "Refined Stone Block"], false), gate: 6, parts:
            [
                new("Plaza Curb", RoadBoxKind.Curb, 0, 1, 0, 2, pick(["Fancy Stone Block", "Refined Stone Block", "Rough Stone Block"], false), Mirror: false, FillToGround: true, CarveAbove: true),
                new("Outer Apron", RoadBoxKind.Sidewalk, 1, 3, 0, 1, pick(["Weathered Stone Block", "Refined Stone Block", "Rough Stone Block"], false), Mirror: false, FillToGround: true, CarveAbove: true),
            ])),
        new("Market Square", "A paved square 1 m above the ground, with wide stairs", pick =>
        {
            var stone = pick(["Limestone Block", .. StyleBlocks.Stones], false);
            return Plot(pick(["Limestone Road Block", .. StyleBlocks.Roads], true), stone, gate: 12, lift: 2, parts:
            [
                new("Retaining Wall", RoadBoxKind.Foundation, 0, 1, -3, 0, stone, Mirror: false, FillToGround: true, CarveAbove: false),
                new("Edge", RoadBoxKind.Curb, 0, 1, 0, 1, pick(["Fancy Stone Block", .. StyleBlocks.Stones], false), Mirror: false, FillToGround: false, CarveAbove: true),
            ]);
        }),
        new("Terraced Citadel", "A stone platform 1.5 m above the ground, with a wall and posts", pick =>
        {
            var foundMat = pick(["Citywall Block", "Castle Wall Stone Block", "Rough Stone Block"], false);
            var wallMat = pick(["Citywall Block", "Castle Wall Stone Block", "Refined Stone Block"], false);
            return Plot(pick(["Refined Stone Block", "Smooth Stone Road", "Weathered Stone Block"], false), foundMat,
                gate: 6, lift: 3, padThickness: 2, posts: true, parts:
            [
                new("Retaining Wall", RoadBoxKind.Foundation, 0, 2, -4, 1, foundMat, Mirror: false, FillToGround: true, CarveAbove: false),
                new("Parapet Wall", RoadBoxKind.Wall, 0, 1, 1, 6, wallMat, Mirror: false, FillToGround: false, CarveAbove: true),
                new("Battlement Cap", RoadBoxKind.Curb, 0, 1, 6, 7, pick(["Fancy Stone Block", "Refined Stone Block", "Rough Stone Block"], false), Mirror: false, FillToGround: false, CarveAbove: false),
            ]);
        }),
        new("Temple Terrace", "White stone 2 m above the ground, with wide stairs and bronze on the posts", pick =>
        {
            var white = pick(["Highly Polished Stone Block", "Fancy Stone Block", .. StyleBlocks.Stones], false);
            return Plot(white, pick(["Fancy Stone Block", .. StyleBlocks.Stones], false), gate: 12, lift: 4, padThickness: 2, posts: true, parts:
            [
                new("Retaining Wall", RoadBoxKind.Foundation, 0, 2, -5, 1, pick(["Fancy Stone Block", .. StyleBlocks.Stones], false), Mirror: false, FillToGround: true, CarveAbove: false),
                new("Low Wall", RoadBoxKind.Wall, 0, 1, 1, 3, white, Mirror: false, FillToGround: false, CarveAbove: true),
                new("Top Rail", RoadBoxKind.Curb, 0, 1, 3, 4, pick(["Bronze Block", "Copper Block", "Red Marble Block", .. StyleBlocks.Stones], false), Mirror: false, FillToGround: false, CarveAbove: false),
            ]);
        }),
        new("Moated Keep", "A paved yard with a thick 4 m wall, posts and a 3 m wide moat", pick =>
        {
            var wall = pick(["Castle Wall Stone Block", "Citywall Block", .. StyleBlocks.Stones], false);
            return Plot(pick(["Rocky Stone Road Block", .. StyleBlocks.Roads], true), wall, gate: 6, posts: true, parts:
            [
                new("Wall Base", RoadBoxKind.Foundation, 0, 2, -2, 1, wall, Mirror: false, FillToGround: true, CarveAbove: false),
                new("Keep Wall", RoadBoxKind.Wall, 0, 2, 1, 7, wall, Mirror: false, FillToGround: false, CarveAbove: true),
                new("Battlement", RoadBoxKind.Curb, 1, 2, 7, 9, pick(["Castle Block", "Fancy Stone Block", .. StyleBlocks.Stones], false), Mirror: false, FillToGround: false, CarveAbove: false),
                new("Moat", RoadBoxKind.Water, 3, 9, -4, 0, 0, Mirror: false, FillToGround: false, CarveAbove: true),
            ]);
        }),
    ];

    /// <param name="gate">How wide the gate is, in cells of 0.5 m.</param>
    /// <param name="lift">How far the plot is above or below the ground, in cells.</param>
    private static PlotProfile Plot(byte pad, byte foundation, int gate, List<CrossSectionBox> parts, int lift = 0, int padThickness = 1, bool posts = false) => new(
        parts.Find(b => b.Kind == RoadBoxKind.Wall)?.MaterialId ?? pad, pad, foundation,
        padThicknessCells: padThickness,
        fillPadToGround: true,
        carvePadAbove: true,
        elevationOffsetCells: lift,
        gateWidthCells: gate,
        perimeterBoxes: parts,
        posts: posts);
}
