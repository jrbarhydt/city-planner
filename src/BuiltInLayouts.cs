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

    private static PlotStyle Laid(string name, InteriorGroup group, Fill floor, StyleVariant[] own, params InteriorPiece[] pieces) =>
        new(name, Grass, Base, gate: 0, [], own, group: group, layout: new InteriorLayout(floor, [.. pieces]));

    /// <summary>What nearly every garden is made of. A variant only names what it has otherwise.</summary>
    private static StyleVariant Garden(string name, StyleVariant other) => new StyleVariant(name)
    {
        [Grass] = "Fertile Springlands Dirt", [Flowers] = "Flower Soil", [Field] = "Farm Soil", [Use.Moss] = "Moss", [Hedge] = "Foliage", [Soil] = "Springlands Dirt",
        [Bed] = "Field Stones",
    }.With(other);

    private static StyleVariant[] Gardens =>
    [
        Garden("Stone", new("") { [Road] = "Rocky Stone Road Block", [Deck] = "Refined Stone Block", [Trim] = "Rough Stone Block", [Wall] = "Regular Stone Block", [Base] = "Rough Stone Block" }),
        Garden("Limestone", new("") { [Road] = "Limestone Road Block", [Deck] = "Shell Limestone Block", [Trim] = "Limestone Block", [Wall] = "Limestone Block", [Base] = "Weathered Stone Block" }),
        Garden("Timber", new("") { [Road] = "Dirt Road Block", [Deck] = "Refined Wood Block", [Trim] = "Rough Wood Block", [Wall] = "Rough Stone Block", [Base] = "Rough Stone Block" }),
    ];

    private static StyleVariant[] Farms =>
    [
        Garden("Timber", new("") { [Road] = "Dirt Road Block", [Deck] = "Refined Wood Block", [Trim] = "Rough Wood Block", [Wall] = "Rough Stone Block", [Base] = "Rough Stone Block" }),
        Garden("Stone", new("") { [Road] = "Rocky Stone Road Block", [Deck] = "Rough Stone Block", [Trim] = "Rough Stone Block", [Wall] = "Rough Stone Block", [Base] = "Rough Stone Block" }),
    ];

    private static StyleVariant[] Cemeteries =>
    [
        Garden("Stone", new("") { [Road] = "Rocky Stone Road Block", [Deck] = "Weathered Stone Block", [Trim] = "Rough Stone Block", [Wall] = "Weathered Stone Block", [Base] = "Weathered Stone Block" }),
        Garden("Mossy", new("") { [Grass] = "Moss", [Use.Moss] = "Fertile Revelwood Dirt", [Road] = "Dirt Road Block", [Deck] = "Rough Stone Block", [Trim] = "Rough Stone Block", [Wall] = "Rough Stone Block", [Base] = "Roughly Cut Stone Block|Rough Stone Block", [Soil] = "Revelwood Dirt|Springlands Dirt" }),
        Garden("Marble", new("") { [Road] = "Limestone Road Block", [Deck] = "Limestone Block", [Trim] = "Limestone Block", [Wall] = "Limestone Block", [Base] = "Highly Polished Stone Block|Refined Stone Block" }),
    ];

    private static StyleVariant[] Squares =>
    [
        Garden("Stone", new("") { [Road] = "Smooth Stone Road Block", [Deck] = "Refined Stone Block", [Trim] = "Rough Stone Block", [Wall] = "Regular Stone Block", [Base] = "Rough Stone Block" }),
        Garden("Brick", new("") { [Road] = "Rocky Stone Road Block", [Deck] = "Fired Bricks Block", [Trim] = "Refined Stone Block", [Wall] = "Refined Stone Block", [Base] = "Rough Stone Block" }),
        Garden("Marble", new("") { [Road] = "Limestone Road Block", [Deck] = "Highly Polished Stone Block|Fancy Stone Block", [Trim] = "Red Marble Block|Fired Bricks Block", [Wall] = "Fancy Stone Block|Refined Stone Block", [Base] = "Limestone Block" }),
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

        Laid("Water Garden", InteriorGroup.Water, Fill.Lawn, Gardens,
            Piece(PieceKind.Gates, Fill.Path, (Width, 6)), Piece(PieceKind.Cross, Fill.Path, (Width, 6)), Piece(PieceKind.Cross, Fill.Water, (Width, 2)),
            Piece(PieceKind.Beds), Piece(PieceKind.Edging), Piece(PieceKind.Plaza, Fill.Tiles, (Size, 40)), Water(WaterKind.Basin, (Size, 25), (PieceNumber.Depth, 2))),

        Laid("Kitchen Garden", InteriorGroup.Farm, Fill.Lawn, Farms,
            Piece(PieceKind.Cross, Fill.Path, (Width, 3)), Piece(PieceKind.Gates, Fill.Path, (Width, 3)), Piece(PieceKind.Ring, Fill.Path, (Edge, 0), (Width, 2)),
            Piece(PieceKind.Rows, Fill.Crop, (Gap, 1)), Round(Piece(PieceKind.Plaza, Fill.Path, (Size, 25))), Water(WaterKind.Basin, (Size, 15), (PieceNumber.Depth, 2))),
        Laid("Farmyard", InteriorGroup.Farm, Fill.Lawn, Farms,
            Piece(PieceKind.Site, Fill.Path, (Size, 40), (Edge, 1)), Piece(PieceKind.Gates, Fill.Path), Piece(PieceKind.Rows, Fill.Crop, (Edge, 2))),

        Laid("Graveyard", InteriorGroup.Cemetery, Fill.Lawn, Cemeteries,
            Piece(PieceKind.Border, Fill.Hedge, (Width, 1)), Piece(PieceKind.Cross, Fill.Path, (Width, 3)), Piece(PieceKind.Gates, Fill.Path, (Width, 3)), Piece(PieceKind.Graves)),
        Laid("Churchyard", InteriorGroup.Cemetery, Fill.Lawn, Cemeteries,
            Piece(PieceKind.Site, Fill.Tiles, (Size, 40), (Edge, 3)), Piece(PieceKind.Border, Fill.Hedge, (Width, 1)), Piece(PieceKind.Gates), Piece(PieceKind.Graves)),

        Laid("Fountain Square", InteriorGroup.Square, Fill.Tiles, Squares,
            Piece(PieceKind.Border, Fill.Path), Piece(PieceKind.Corners, Fill.Bed, (Width, 4), (Edge, 3)), Piece(PieceKind.Edging),
            Round(Piece(PieceKind.Plaza, Fill.Path, (Size, 55))), Round(Water(WaterKind.Basin, (Size, 30), (PieceNumber.Depth, 2)))),
        Laid("Market Square", InteriorGroup.Square, Fill.Path, Squares,
            Piece(PieceKind.Border, Fill.Tiles, (Width, 3)), Piece(PieceKind.Gates, Fill.Tiles, (Width, 5)), Piece(PieceKind.Plaza, Fill.Tiles, (Size, 60))),
    ];
}
