using static CityPlanner.PieceNumber;
using static CityPlanner.Use;

namespace CityPlanner;

/// <summary>The interiors that lay something out on the floor. In all of them the later pieces lie over the earlier ones.</summary>
internal sealed partial record PlotPreset
{
    private static InteriorPiece Piece(PieceKind kind, Fill fill = Fill.None, params (PieceNumber Number, int Value)[] numbers)
    {
        var made = new InteriorPiece(kind);
        if (fill != Fill.None) made.Fill = fill;
        foreach (var (number, value) in numbers) made[number] = value;
        return made;
    }

    private static InteriorPiece Round(InteriorPiece piece)
    {
        piece.Round = true;
        return piece;
    }

    private static InteriorPiece At(PiecePlace place, InteriorPiece piece)
    {
        piece.Place = place;
        return piece;
    }

    private static InteriorPiece Water(WaterKind kind, params (PieceNumber Number, int Value)[] numbers)
    {
        var made = Piece(PieceKind.Water, Fill.Water, numbers);
        made.Water = kind;
        return made;
    }

    private static InteriorPiece Covered(RoofKind kind, RoofSides sides, Fill floor, params (PieceNumber Number, int Value)[] numbers)
    {
        var made = Piece(PieceKind.Roof, floor, numbers);
        (made.Roof, made.Sides) = (kind, sides);
        return made;
    }

    private static PlotStyle Laid(string name, InteriorGroup group, Fill floor, StyleVariant[] own, params InteriorPiece[] pieces) =>
        new(name, Grass, Base, gate: 0, [], own, group: group, layout: new InteriorLayout(floor, [.. pieces]));

    /// <summary>What nearly every garden is made of. A variant only names what it has otherwise.</summary>
    private static StyleVariant Garden(string name, StyleVariant other) => new StyleVariant(name)
    {
        [Grass] = "Fertile Springlands Dirt", [Flowers] = "Flower Soil", [Field] = "Farm Soil", [Use.Moss] = "Moss", [Hedge] = "Foliage", [Soil] = "Springlands Dirt",
        [Bed] = "Field Stones", [Roof] = "Roof Tiles Block", [Ridge] = "Stone Shingle Roof Block", [Beam] = "Tarred Wood Block",
    }.With(other);

    private static StyleVariant[] Gardens =>
    [
        Garden("Stone", new("") { [Road] = "Rocky Stone Road Block", [Deck] = "Refined Stone Block", [Trim] = "Rough Stone Block", [Wall] = "Regular Stone Block", [Base] = "Rough Stone Block" }),
        Garden("Limestone", new("") { [Road] = "Limestone Road Block", [Deck] = "Shell Limestone Block", [Trim] = "Limestone Block", [Wall] = "Limestone Block", [Base] = "Weathered Stone Block",
            [Roof] = "Desert Shingle Roof Block", [Ridge] = "Shell Limestone Shingles|Limestone Block", [Beam] = "Limestone Block" }),
        Garden("Timber", new("") { [Road] = "Dirt Road Block", [Deck] = Palm, [Trim] = Tarred, [Wall] = "Rough Stone Block", [Base] = "Rough Stone Block",
            [Roof] = Thatch, [Ridge] = "Tarred Straw Block|Tarred Wood Block", [Beam] = "Shroud Wood Block" }),
    ];

    private const string Thatch = "Straw Roof Block|Plant Fiber Roof Block";

    private static StyleVariant[] Pagodas =>
    [
        Garden("Green Tile", new("") { [Road] = "Rocky Stone Road Block", [Deck] = "Refined Stone Block", [Trim] = "Rough Stone Block", [Wall] = "Limestone Block", [Base] = "Rough Stone Block",
            [Roof] = "Castle Roof Block", [Ridge] = "Copper Block", [Beam] = "Red Marble Block" }),
        Garden("Blue Tile", new("") { [Road] = "Limestone Road Block", [Deck] = "Shell Limestone Block", [Trim] = "Limestone Block", [Wall] = "Highly Polished Stone Block|Fancy Stone Block", [Base] = "Weathered Stone Block",
            [Roof] = "Desert Shingle Roof Block", [Ridge] = "Bronze Block|Copper Block|Limestone Block", [Beam] = "Tarred Wood Block" }),
        Garden("Red Tile", new("") { [Road] = "Smooth Stone Road Block", [Deck] = "Weathered Stone Block", [Trim] = "Rough Stone Block", [Wall] = "Limestone Block", [Base] = "Rough Stone Block",
            [Roof] = "Roof Tiles Block", [Ridge] = "Drak Temple Roof Block|Shell Limestone Shingles", [Beam] = "Ornate Wood Block" }),
    ];

    /// <summary>Of a vault the roof is stone too.</summary>
    private static StyleVariant[] Baths =>
    [
        Garden("Limestone", new("") { [Road] = "Limestone Road Block", [Deck] = "Shell Limestone Block", [Trim] = "Limestone Block", [Wall] = "Shell Limestone Block", [Base] = "Weathered Stone Block",
            [Roof] = "Shell Limestone Block", [Ridge] = "Limestone Block", [Beam] = "Limestone Block" }),
        Garden("Marble", new("") { [Road] = "Shell Limestone Road Block|Limestone Road Block", [Deck] = "Highly Polished Stone Block|Fancy Stone Block", [Trim] = "Red Marble Block|Fired Bricks Block", [Wall] = "Fancy Stone Block|Refined Stone Block", [Base] = "Limestone Block",
            [Roof] = "Highly Polished Stone Block|Fancy Stone Block", [Ridge] = "Red Marble Block|Fired Bricks Block", [Beam] = "Fancy Stone Block|Refined Stone Block" }),
        Garden("Brick", new("") { [Road] = "Rocky Stone Road Block", [Deck] = "Refined Stone Block", [Trim] = "Rough Stone Block", [Wall] = "Fired Bricks Block", [Base] = "Rough Stone Block",
            [Roof] = "Fired Bricks Block", [Ridge] = "Refined Stone Block", [Beam] = "Refined Stone Block" }),
    ];

    private static StyleVariant[] Farms =>
    [
        Garden("Timber", new("") { [Road] = "Dirt Road Block", [Deck] = Palm, [Trim] = "Plaited Block|Refined Wood Block|Rough Wood Block", [Wall] = "Rough Stone Block", [Base] = "Rough Stone Block",
            [Roof] = Thatch, [Ridge] = "Tarred Straw Block|Tarred Wood Block", [Beam] = "Tarred Wood Block" }),
        Garden("Stone", new("") { [Road] = "Rocky Stone Road Block", [Deck] = "Rough Stone Block", [Trim] = "Rough Stone Block", [Wall] = "Rough Stone Block", [Base] = "Rough Stone Block" }),
    ];

    private static StyleVariant[] Barns => [Farms[0].With(new("") { [Wall] = "Shroud Wood Block|Refined Wood Block|Rough Wood Block" }), Farms[1]];

    private static StyleVariant[] Cemeteries =>
    [
        Garden("Stone", new("") { [Road] = "Rocky Stone Road Block", [Deck] = "Weathered Stone Block", [Trim] = "Rough Stone Block", [Wall] = "Weathered Stone Block", [Base] = "Weathered Stone Block",
            [Roof] = "Stone Shingle Roof Block", [Ridge] = "Refined Stone Block", [Beam] = "Refined Stone Block" }),
        Garden("Mossy", new("") { [Grass] = "Moss", [Use.Moss] = "Fertile Revelwood Dirt", [Road] = "Dirt Road Block", [Deck] = "Rough Stone Block", [Trim] = "Rough Stone Block", [Wall] = "Rough Stone Block", [Base] = "Roughly Cut Stone Block|Rough Stone Block", [Soil] = "Revelwood Dirt|Springlands Dirt",
            [Roof] = "Tarred Shingle Roof Block", [Ridge] = "Granite Shingle Roof Block", [Beam] = "Shroud Wood Block" }),
        Garden("Marble", new("") { [Road] = "Limestone Road Block", [Deck] = "Limestone Block", [Trim] = "Limestone Block", [Wall] = "Limestone Block", [Base] = "Highly Polished Stone Block|Refined Stone Block",
            [Roof] = "Desert Shingle Roof Block", [Ridge] = "Highly Polished Stone Block|Refined Stone Block", [Beam] = "Highly Polished Stone Block|Refined Stone Block" }),
    ];

    private static StyleVariant[] Tombs =>
    [
        Cemeteries[0].With(new("") { [Roof] = "Weathered Stone Block" }), Cemeteries[1].With(new("") { [Roof] = "Roughly Cut Stone Block|Rough Stone Block", [Beam] = "Rough Stone Block" }),
        Cemeteries[2].With(new("") { [Roof] = "Limestone Block" }),
    ];

    private static StyleVariant[] Squares =>
    [
        Garden("Stone", new("") { [Road] = "Smooth Stone Road Block", [Deck] = "Refined Stone Block", [Trim] = "Rough Stone Block", [Wall] = "Regular Stone Block", [Base] = "Rough Stone Block" }),
        Garden("Brick", new("") { [Road] = "Rocky Stone Road Block", [Deck] = "Fired Bricks Block", [Trim] = "Refined Stone Block", [Wall] = "Refined Stone Block", [Base] = "Rough Stone Block" }),
        Garden("Marble", new("") { [Road] = "Limestone Road Block", [Deck] = "Highly Polished Stone Block|Fancy Stone Block", [Trim] = "Red Marble Block|Fired Bricks Block", [Wall] = "Fancy Stone Block|Refined Stone Block", [Base] = "Limestone Block" }),
    ];

    /// <summary>With flat roofs, of planks or slabs, and tiles around them.</summary>
    private static StyleVariant[] Markets =>
    [
        Squares[0].With(new("") { [Slab] = "Shroud Wood Block", [Eaves] = "Roof Tiles Block", [Beam] = "Tarred Wood Block" }),
        Squares[1].With(new("") { [Slab] = "Ornate Wood Block", [Eaves] = "Castle Roof Block", [Beam] = "Tarred Wood Block" }),
        Squares[2].With(new("") { [Slab] = "Fancy Stone Block|Refined Stone Block", [Eaves] = "Red Marble Block|Fired Bricks Block", [Beam] = "Highly Polished Stone Block|Refined Stone Block" }),
    ];

    private static PlotStyle[] Layouts =>
    [
        Laid("Cross Garden", InteriorGroup.Gardens, Fill.Lawn, Gardens,
            Piece(PieceKind.Gates, Fill.Path, (Width, 3)), Piece(PieceKind.Cross, Fill.Path, (Width, 3)), Piece(PieceKind.Beds), Piece(PieceKind.Edging),
            Piece(PieceKind.Plaza, Fill.Path, (Size, 35)), Water(WaterKind.Basin, (Size, 20), (PieceNumber.Depth, 2))),
        Laid("Ring Walk", InteriorGroup.Gardens, Fill.Lawn, Gardens,
            Piece(PieceKind.Border, Fill.Bed, (Width, 3)), Piece(PieceKind.Ring, Fill.Path, (Edge, 3), (Width, 3)), Piece(PieceKind.Gates, Fill.Path, (Width, 3)),
            Water(WaterKind.Garden, (Size, 60), (PieceNumber.Around, 1), (Uneven, 2))),
        Laid("Knot Garden", InteriorGroup.Gardens, Fill.Lawn, Gardens,
            Piece(PieceKind.Border, Fill.Path), Piece(PieceKind.Gates, Fill.Path, (Width, 2)), Piece(PieceKind.Cross, Fill.Path, (Width, 2)),
            Piece(PieceKind.Beds, Fill.Moss, (Edge, 0)), Piece(PieceKind.Edging, Fill.Hedge), Round(Piece(PieceKind.Plaza, Fill.Path, (Size, 30))), Piece(PieceKind.Planter, Fill.Bed, (Size, 15))),
        Laid("House and Garden", InteriorGroup.Gardens, Fill.Lawn, Gardens,
            Piece(PieceKind.Site, Fill.Soil, (Size, 50)), Piece(PieceKind.Gates, Fill.Path, (Width, 3)), Piece(PieceKind.Beds), Piece(PieceKind.Edging)),
        Laid("Pergola Walk", InteriorGroup.Gardens, Fill.Lawn, Gardens,
            Piece(PieceKind.Ring, Fill.Path, (Edge, 2), (Width, 4)), Piece(PieceKind.Gates), Piece(PieceKind.Corners, Fill.Bed, (Edge, 8), (Width, 4)),
            Piece(PieceKind.Planter, Fill.Bed, (Size, 25)), Piece(PieceKind.Pergola)),
        Laid("Pagoda Garden", InteriorGroup.Gardens, Fill.Lawn, Pagodas,
            Piece(PieceKind.Border, Fill.Hedge, (Width, 2)), Piece(PieceKind.Corners, Fill.Bed, (Edge, 4), (Width, 4)), Piece(PieceKind.Gates),
            Round(Piece(PieceKind.Plaza, Fill.Path, (Size, 65))), Piece(PieceKind.Planter, Fill.Bed, (Size, 15)), Covered(RoofKind.Pagoda, RoofSides.Posts, Fill.Tiles, (Size, 45), (Every, 6))),

        Laid("Water Garden", InteriorGroup.Water, Fill.Lawn, Gardens,
            Piece(PieceKind.Gates, Fill.Path, (Width, 6)), Piece(PieceKind.Cross, Fill.Path, (Width, 6)), Piece(PieceKind.Cross, Fill.Water, (Width, 2)),
            Piece(PieceKind.Beds), Piece(PieceKind.Edging), Piece(PieceKind.Plaza, Fill.Tiles, (Size, 40)), Water(WaterKind.Basin, (Size, 25), (PieceNumber.Depth, 2))),
        Laid("Water Pavilion", InteriorGroup.Water, Fill.Lawn, Pagodas,
            Water(WaterKind.Pool, (Size, 90), (PieceNumber.Around, 0)), Piece(PieceKind.Gates, Fill.Path, (Width, 3)), Piece(PieceKind.Plaza, Fill.Tiles, (Size, 45)),
            Covered(RoofKind.Pagoda, RoofSides.Posts, Fill.Tiles, (Size, 35), (Every, 6))),
        Laid("Vaulted Bathhouse", InteriorGroup.Water, Fill.Lawn, Baths,
            Piece(PieceKind.Gates), Water(WaterKind.Pool, (Size, 60)), Covered(RoofKind.Vault, RoofSides.Arches, Fill.Tiles, (Over, 2), (Height, 7), (Every, 6))),

        Laid("Kitchen Garden", InteriorGroup.Farm, Fill.Lawn, Farms,
            Piece(PieceKind.Cross, Fill.Path, (Width, 3)), Piece(PieceKind.Gates, Fill.Path, (Width, 3)), Piece(PieceKind.Ring, Fill.Path, (Edge, 0), (Width, 2)),
            Piece(PieceKind.Rows, Fill.Crop, (Gap, 1)), Round(Piece(PieceKind.Plaza, Fill.Path, (Size, 25))), Water(WaterKind.Basin, (Size, 15), (PieceNumber.Depth, 2))),
        Laid("Farmyard", InteriorGroup.Farm, Fill.Lawn, Barns,
            Piece(PieceKind.Gates, Fill.Path), Piece(PieceKind.Rows, Fill.Crop, (Edge, 2)), At(PiecePlace.Top, Covered(RoofKind.Gable, RoofSides.Posts, Fill.Path, (Size, 40), (Edge, 1)))),

        Laid("Graveyard", InteriorGroup.Cemetery, Fill.Lawn, Cemeteries,
            Piece(PieceKind.Border, Fill.Hedge, (Width, 1)), Piece(PieceKind.Cross, Fill.Path, (Width, 3)), Piece(PieceKind.Gates, Fill.Path, (Width, 3)), Piece(PieceKind.Graves)),
        Laid("Churchyard", InteriorGroup.Cemetery, Fill.Lawn, Cemeteries,
            Piece(PieceKind.Border, Fill.Hedge, (Width, 1)), Piece(PieceKind.Gates), Piece(PieceKind.Graves),
            At(PiecePlace.Top, Covered(RoofKind.Gable, RoofSides.Walls, Fill.Tiles, (Size, 40), (Edge, 3), (Height, 8)))),
        Laid("Mausoleum", InteriorGroup.Cemetery, Fill.Moss, Tombs,
            Piece(PieceKind.Border, Fill.Hedge, (Width, 2)), Piece(PieceKind.Cross, Fill.Path, (Width, 3)), Piece(PieceKind.Gates, Fill.Path, (Width, 3)), Piece(PieceKind.Plaza, Fill.Tiles, (Size, 50)),
            Piece(PieceKind.Graves, Fill.Soil, (Gap, 3), (Row, 4)), Covered(RoofKind.Vault, RoofSides.Walls, Fill.Tiles, (Size, 30))),

        Laid("Fountain Square", InteriorGroup.Square, Fill.Tiles, Squares,
            Piece(PieceKind.Border, Fill.Path), Piece(PieceKind.Corners, Fill.Bed, (Width, 4), (Edge, 3)), Piece(PieceKind.Edging),
            Round(Piece(PieceKind.Plaza, Fill.Path, (Size, 55))), Round(Water(WaterKind.Basin, (Size, 30), (PieceNumber.Depth, 2)))),
        Laid("Market Square", InteriorGroup.Square, Fill.Path, Squares,
            Piece(PieceKind.Border, Fill.Tiles, (Width, 3)), Piece(PieceKind.Gates, Fill.Tiles, (Width, 5)), Piece(PieceKind.Plaza, Fill.Tiles, (Size, 60))),
        Laid("Covered Market", InteriorGroup.Square, Fill.Tiles, Markets,
            Water(WaterKind.Basin, (Size, 25), (PieceNumber.Depth, 2)), At(PiecePlace.Left, Covered(RoofKind.Flat, RoofSides.Posts, Fill.Path)), At(PiecePlace.Right, Covered(RoofKind.Flat, RoofSides.Posts, Fill.Path))),
    ];
}
