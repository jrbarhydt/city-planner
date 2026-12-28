using System.Globalization;

namespace CityPlanner;

/// <summary>What the floor inside a plot is made into. Each has one block in an interior, so all its paths match. The numbers are
/// kept with worlds and settings.</summary>
public enum Fill : byte
{
    None = 0, Lawn = 1, Path = 2, Tiles = 3, Bed = 4, Crop = 5, Moss = 6, Hedge = 7, Edging = 8, Wall = 9, Soil = 10, Stone = 11, PondBed = 12, Shore = 13,
    /// <summary>Has no block: its bed is <see cref="PondBed"/>.</summary>
    Water = 14,
    /// <summary>From here on: what stands over the floor.</summary>
    Post = 15, Roof = 16, Ridge = 17, House = 18,
}

/// <summary>The numbers are kept with worlds and settings.</summary>
public enum PieceKind : byte { Site = 0, Gates = 1, Cross = 2, Ring = 3, Border = 4, Plaza = 5, Beds = 6, Rows = 7, Graves = 8, Edging = 9, Corners = 10, Water = 11, Planter = 12, Pergola = 13, Roof = 14 }

/// <summary>What can be set about a piece. Lengths are in cells, sizes in hundredths of the room there is.</summary>
public enum PieceNumber : byte { Width = 0, Edge = 1, Size = 2, Gap = 3, Row = 4, Depth = 5, Around = 6, Uneven = 7, Height = 8, Every = 9,
    /// <summary>What a roof stands over: 0 for a place of its own, or the number of a piece from 1.</summary>
    Over = 10,
}

/// <summary>Where in the plot a piece lies. Top is the side to the north, as on the map.</summary>
public enum PiecePlace : byte { Middle = 0, Top = 1, Bottom = 2, Left = 3, Right = 4, Corners = 5 }

/// <summary>The lists of plots and interiors are divided by it: plots by what is around them, from low to high, and interiors by
/// what they are for.</summary>
internal enum PlotGroup : byte { Open, Plain, Gardens, Water, Farms, Cemeteries, Squares, Walls, Cloisters, Castles }

public enum WaterKind : byte { Natural = 0, Garden = 1, Pool = 2, Basin = 3 }

public enum RoofKind : byte { Flat = 0, Gable = 1, Pagoda = 2, Vault = 3 }

/// <summary>What carries a roof.</summary>
public enum RoofSides : byte { Posts = 0, Arches = 1, Walls = 2 }

/// <summary>A number of a piece: what it is called, from where to where it goes, and what it starts with.</summary>
internal readonly record struct PieceSetting(PieceNumber Number, string Label, int Min, int Max, int Step, int Start)
{
    public string Text(int value) => Number switch
    {
        PieceNumber.Size => $"{value}%",
        PieceNumber.Uneven => $"{value * 100 / PlotProfile.MostUneven}%",
        _ => $"{value * 0.5f:0.#} m",
    };
}

/// <summary>What there is to know about a kind of piece.</summary>
/// <param name="Fills">What it can be made of. One: there is nothing to choose.</param>
/// <param name="Once">One in an interior is enough: it goes over the whole plot.</param>
internal sealed record PieceRules(PieceKind Kind, string Name, Fill[] Fills, PieceSetting[] Settings, bool Once = false, bool HasPlace = false)
{
    public PieceSetting? Of(PieceNumber number)
    {
        foreach (var s in Settings)
            if (s.Number == number) return s;
        return null;
    }

    private static PieceSetting Wide(int start) => new(PieceNumber.Width, "Width", 1, 10, 1, start);
    private static PieceSetting FromEdge(int start) => new(PieceNumber.Edge, "From the edge", 0, 20, 1, start);
    private static PieceSetting Around(int start) => new(PieceNumber.Edge, "Left free around", 0, 8, 1, start);
    private static PieceSetting Big(int start) => new(PieceNumber.Size, "Size", 10, 100, 5, start);
    private static readonly PieceSetting StandsOver = new(PieceNumber.Over, "Stands over", 0, InteriorLayout.MaxPieces, 1, 0);

    /// <summary>In the order in which they are offered.</summary>
    public static readonly PieceRules[] All =
    [
        new(PieceKind.Gates, "Paths to the Gates", [Fill.Path, Fill.Tiles], [Wide(4)], Once: true),
        new(PieceKind.Cross, "Cross Paths", [Fill.Path, Fill.Tiles, Fill.Water], [Wide(4)]),
        new(PieceKind.Ring, "Ring Path", [Fill.Path, Fill.Tiles, Fill.Moss, Fill.Water], [FromEdge(4), Wide(3)]),
        new(PieceKind.Border, "Border", [Fill.Hedge, Fill.Bed, Fill.Wall, Fill.Crop, Fill.Path, Fill.Tiles, Fill.Water], [FromEdge(0), Wide(2)]),
        new(PieceKind.Plaza, "Plaza", [Fill.Tiles, Fill.Path, Fill.Moss, Fill.Bed], [Big(40)]),
        new(PieceKind.Beds, "Beds Between", [Fill.Bed, Fill.Crop, Fill.Moss, Fill.Hedge], [Around(1)], Once: true),
        new(PieceKind.Rows, "Crop Rows", [Fill.Crop, Fill.Bed, Fill.Hedge], [Wide(2), new(PieceNumber.Gap, "Between rows", 1, 6, 1, 2), Around(1)], Once: true),
        new(PieceKind.Edging, "Edging", [Fill.Edging, Fill.Hedge, Fill.Wall], [], Once: true),
        new(PieceKind.Corners, "Corner Beds", [Fill.Bed, Fill.Hedge, Fill.Moss, Fill.Water], [new(PieceNumber.Width, "Size", 2, 12, 1, 4), FromEdge(2)]),
        new(PieceKind.Water, "Water", [Fill.Water], [Big(45), new(PieceNumber.Depth, "Depth", 1, 8, 1, 3), new(PieceNumber.Around, "Around it", 0, 8, 1, 2),
            new(PieceNumber.Uneven, "Uneven edge", 0, PlotProfile.MostUneven, 1, 3), FromEdge(2)], HasPlace: true),
        new(PieceKind.Roof, "Covered Building", [Fill.Tiles, Fill.Path, Fill.Soil, Fill.None], [Big(35), new(PieceNumber.Around, "Room around it", 1, 8, 1, 2),
            new(PieceNumber.Height, "Height", 4, 12, 1, 6), new(PieceNumber.Every, "Posts every", 3, 12, 1, 5), FromEdge(2), StandsOver], HasPlace: true),
        new(PieceKind.Pergola, "Pergola", [Fill.Post], [new(PieceNumber.Every, "Posts every", 3, 10, 1, 5), StandsOver], Once: true),
        new(PieceKind.Planter, "Raised Bed", [Fill.Bed, Fill.Crop, Fill.Moss, Fill.Hedge], [Big(20), FromEdge(2)], HasPlace: true),
        new(PieceKind.Graves, "Graves", [Fill.Soil, Fill.Bed, Fill.Moss], [new(PieceNumber.Gap, "Side by side", 1, 8, 1, 2), new(PieceNumber.Row, "Between rows", 1, 8, 1, 3), Around(1)], Once: true),
        new(PieceKind.Site, "Building Site", [Fill.Soil, Fill.Lawn, Fill.Tiles, Fill.Path], [Big(45), FromEdge(2)], HasPlace: true),
    ];

    private static readonly PieceRules[] ByKind = [.. All.OrderBy(r => r.Kind)];

    public static PieceRules For(PieceKind kind) => ByKind[(int)kind];
}

/// <summary>One piece of an interior: a rule for where it goes, not a picture, so that it fits a plot of any size.</summary>
public sealed class InteriorPiece
{
    private const int Numbers = 11;
    private readonly int[] _numbers = new int[Numbers];

    public PieceKind Kind { get; }
    public Fill Fill { get; set; }
    public PiecePlace Place { get; set; }
    public WaterKind Water { get; set; }
    public RoofKind Roof { get; set; }
    public RoofSides Sides { get; set; }
    public bool Round { get; set; }
    /// <summary>It is kept, but not built.</summary>
    public bool Hidden { get; set; }

    internal PieceRules Rules => PieceRules.For(Kind);

    /// <summary>It stands over the others, wherever it is among them.</summary>
    internal bool IsOverhead => Kind is PieceKind.Roof or PieceKind.Pergola;

    /// <summary>What it looks like in a list.</summary>
    internal Fill Shows => Kind == PieceKind.Roof ? Fill.Roof : Fill;

    /// <summary>One as it comes.</summary>
    public InteriorPiece(PieceKind kind)
    {
        Kind = kind;
        Fill = Rules.Fills[0];
        if (kind == PieceKind.Water) Water = WaterKind.Garden;
        if (kind == PieceKind.Site) Place = PiecePlace.Top;
        foreach (var s in Rules.Settings) _numbers[(int)s.Number] = s.Start;
    }

    public int this[PieceNumber number]
    {
        get => _numbers[(int)number];
        set
        {
            if (Rules.Of(number) is { } s) _numbers[(int)number] = Math.Clamp(value, s.Min, s.Max);
        }
    }

    public string Name => Kind switch
    {
        PieceKind.Water => Water switch { WaterKind.Natural => "Natural Pond", WaterKind.Garden => "Garden Pond", WaterKind.Pool => "Bathing Pool", _ => "Basin" },
        PieceKind.Roof => Roof switch { RoofKind.Flat => "Flat Roof", RoofKind.Gable => "Gable Roof", RoofKind.Pagoda => "Pagoda", _ => "Vault" },
        PieceKind.Corners when Fill != Fill.Bed => "Corners",
        PieceKind.Ring when Fill == Fill.Water => "Ring of Water",
        PieceKind.Cross when Fill == Fill.Water => "Cross of Water",
        PieceKind.Beds when Fill == Fill.Crop => "Fields Between",
        _ => Rules.Name,
    };

    /// <summary>The settings that matter as it is now.</summary>
    internal IEnumerable<PieceSetting> SettingsNow => Rules.Settings.Where(s => s.Number switch
    {
        PieceNumber.Over => false, // that is chosen by name
        PieceNumber.Edge when Kind == PieceKind.Roof => this[PieceNumber.Over] == 0 && Place != PiecePlace.Middle,
        PieceNumber.Edge => !Rules.HasPlace || Place != PiecePlace.Middle,
        PieceNumber.Size => Kind != PieceKind.Roof || this[PieceNumber.Over] == 0,
        PieceNumber.Around when Kind == PieceKind.Roof => this[PieceNumber.Over] > 0,
        PieceNumber.Around => Water is WaterKind.Garden or WaterKind.Pool,
        PieceNumber.Uneven => Water is WaterKind.Natural or WaterKind.Garden,
        _ => true,
    });

    /// <summary>What it needs a block for. A pond has its bed and what is around it.</summary>
    internal IEnumerable<Fill> Uses
    {
        get
        {
            if (Fill == Fill.Water)
            {
                yield return Fill.PondBed;
                if (Kind != PieceKind.Water) yield break;
                yield return Water switch { WaterKind.Natural => Fill.Shore, WaterKind.Basin => Fill.Wall, _ => Fill.Edging };
                if (Water == WaterKind.Garden) yield return Fill.Shore;
                if (this[PieceNumber.Around] > 0 && Water is WaterKind.Garden or WaterKind.Pool) yield return Water == WaterKind.Garden ? Fill.Bed : Fill.Path;
                yield break;
            }
            if (Kind == PieceKind.Roof)
            {
                yield return Fill.Roof;
                yield return Fill.Ridge;
                yield return Fill.Post;
                if (Sides != RoofSides.Posts || Roof != RoofKind.Flat) yield return Fill.House;
            }
            if (Fill != Fill.None) yield return Fill;
            if (Kind == PieceKind.Pergola) yield return Fill.Hedge;
            if (Kind == PieceKind.Planter) yield return Fill.Edging;
            if (Kind == PieceKind.Graves) yield return Fill.Stone;
            if (Fill == Fill.Hedge) yield return Fill.Soil;
        }
    }

    public InteriorPiece Clone()
    {
        var made = new InteriorPiece(Kind) { Fill = Fill, Place = Place, Water = Water, Roof = Roof, Sides = Sides, Round = Round, Hidden = Hidden };
        _numbers.CopyTo(made._numbers, 0);
        return made;
    }

    /// <summary>Numbers with a point between them, first what every piece has.</summary>
    public string Format() => string.Join('.', new[] { (int)Kind, (int)Fill, (int)Place, Kind == PieceKind.Roof ? (int)Roof : (int)Water, (Round ? 1 : 0) | (Hidden ? 2 : 0) | (int)Sides << 2 }
        .Concat(Rules.Settings.Select(s => this[s.Number])).Select(n => n.ToString(CultureInfo.InvariantCulture)));

    public static InteriorPiece? Parse(string raw)
    {
        var fields = raw.Split('.');
        var numbers = new int[fields.Length];
        for (var i = 0; i < fields.Length; i++)
            if (!int.TryParse(fields[i], CultureInfo.InvariantCulture, out numbers[i])) return null;
        if (numbers.Length < 5 || numbers[0] < 0 || numbers[0] >= PieceRules.All.Length) return null;
        var piece = new InteriorPiece((PieceKind)numbers[0]);
        if (Array.IndexOf(piece.Rules.Fills, (Fill)numbers[1]) >= 0) piece.Fill = (Fill)numbers[1];
        if (piece.Rules.HasPlace && Enum.IsDefined((PiecePlace)numbers[2])) piece.Place = (PiecePlace)numbers[2];
        if (piece.Kind == PieceKind.Roof)
        {
            if (Enum.IsDefined((RoofKind)numbers[3])) piece.Roof = (RoofKind)numbers[3];
            if (Enum.IsDefined((RoofSides)(numbers[4] >> 2))) piece.Sides = (RoofSides)(numbers[4] >> 2);
        }
        else if (Enum.IsDefined((WaterKind)numbers[3]))
        {
            piece.Water = (WaterKind)numbers[3];
        }
        (piece.Round, piece.Hidden) = ((numbers[4] & 1) != 0, (numbers[4] & 2) != 0);
        for (var i = 0; i < piece.Rules.Settings.Length && i + 5 < numbers.Length; i++) piece[piece.Rules.Settings[i].Number] = numbers[i + 5];
        return piece;
    }
}

/// <summary>What is laid out on the floor of a plot: its pieces, later ones over earlier ones, and the block that each fill has.</summary>
public sealed class InteriorLayout
{
    public const int MaxPieces = 24;
    public const int MaxLength = 1200; // of the text that it is kept and sent as
    internal const int Fills = 19;

    /// <summary>What the floor is where no piece lies. Its block is that of the plot's pad.</summary>
    public Fill Floor { get; set; }
    public List<InteriorPiece> Pieces { get; }
    private readonly byte[] _blocks = new byte[Fills];

    public InteriorLayout(Fill floor, List<InteriorPiece> pieces)
    {
        Floor = floor is Fill.None or Fill.Water or Fill.Hedge or >= Fill.Post ? Fill.Lawn : floor;
        Pieces = pieces;
    }

    /// <summary>What the floor can be.</summary>
    internal static readonly Fill[] Floors = [Fill.Lawn, Fill.Path, Fill.Tiles, Fill.Moss, Fill.Soil, Fill.Crop, Fill.Bed];

    /// <summary>The block of a fill. 0: it has none yet.</summary>
    public byte this[Fill fill]
    {
        get => _blocks[(int)fill];
        set
        {
            if (fill is not (Fill.None or Fill.Water)) _blocks[(int)fill] = value;
        }
    }

    /// <summary>The fills that are in use, each once: the floor and what the pieces are made of.</summary>
    internal List<Fill> Used
    {
        get
        {
            List<Fill> used = [Floor];
            foreach (var piece in Pieces)
                if (!piece.Hidden)
                    foreach (var fill in piece.Uses)
                        if (!used.Contains(fill)) used.Add(fill);
            return used;
        }
    }

    /// <summary>Whether a roof or a pergola can stand over a piece, and not somewhere of its own or over all paths.</summary>
    internal bool CanStandOver(InteriorPiece above, int piece) => piece >= 0 && piece < Pieces.Count && Pieces[piece] is { Hidden: false } p && (above.Kind == PieceKind.Pergola
        ? p.Kind is PieceKind.Gates or PieceKind.Cross or PieceKind.Ring or PieceKind.Border && p.Fill is Fill.Path or Fill.Tiles
        : p.Kind is PieceKind.Water or PieceKind.Plaza or PieceKind.Planter);

    // What stands over a piece knows it by its number, which changes with the pieces before it.

    internal void Insert(int at, InteriorPiece piece)
    {
        Renumber(n => n >= at ? n + 1 : n);
        if (piece[PieceNumber.Over] > at) piece[PieceNumber.Over]++;
        Pieces.Insert(at, piece);
    }

    internal void RemoveAt(int at)
    {
        Pieces.RemoveAt(at);
        Renumber(n => n == at ? -1 : n > at ? n - 1 : n);
    }

    internal void Swap(int a, int b)
    {
        (Pieces[a], Pieces[b]) = (Pieces[b], Pieces[a]);
        Renumber(n => n == a ? b : n == b ? a : n);
    }

    private void Renumber(Func<int, int> now)
    {
        foreach (var piece in Pieces)
            if (piece[PieceNumber.Over] is > 0 and var over) piece[PieceNumber.Over] = now(over - 1) + 1;
    }

    /// <summary>All of its roofs are flat: those are of other blocks than sloped ones.</summary>
    internal bool HasFlatRoofs => Pieces.Exists(p => p.Kind == PieceKind.Roof) && Pieces.TrueForAll(p => p.Kind != PieceKind.Roof || p.Roof == RoofKind.Flat);

    /// <summary>Whether something in it stands over the rest: a covered building or a pergola.</summary>
    internal bool HasRoofs => Pieces.Exists(p => p.IsOverhead && !p.Hidden);

    internal bool HasWater => Pieces.Exists(p => !p.Hidden && p.Fill == Fill.Water);

    internal static string NameOf(Fill fill) => fill switch
    {
        Fill.Bed => "Flower Bed",
        Fill.Crop => "Farm Soil",
        Fill.Wall => "Low Wall",
        Fill.Soil => "Bare Soil",
        Fill.Stone => "Gravestones",
        Fill.PondBed => "Pond Bed",
        Fill.Post => "Posts",
        Fill.Ridge => "Roof Edge",
        Fill.House => "Walls",
        Fill.None => "As It Is",
        _ => fill.ToString(),
    };

    /// <summary>What there is, for the lists: "Cross paths, beds, basin". A roof is what is seen first.</summary>
    internal string InWords()
    {
        var names = Pieces.Where(p => !p.Hidden).OrderByDescending(p => p.IsOverhead).Select(p => p.Name.ToLowerInvariant()).Distinct().ToList();
        // The paths to the gates and what goes around the beds are in nearly all of them.
        if (names.Count > 2) names.RemoveAll(n => n is "paths to the gates" or "edging");
        return names.Count == 0 ? "Only the floor" : char.ToUpperInvariant(names[0][0]) + string.Join(", ", names.Take(3))[1..];
    }

    /// <summary>What a style's variant has a block for.</summary>
    internal static Use UseOf(Fill fill, bool flatRoofs = false) => fill switch
    {
        Fill.Path => Use.Road,
        Fill.Tiles => Use.Deck,
        Fill.Bed or Fill.Shore => Use.Flowers,
        Fill.Crop => Use.Field,
        Fill.Moss => Use.Moss,
        Fill.Hedge => Use.Hedge,
        Fill.Edging => Use.Trim,
        Fill.Wall => Use.Wall,
        Fill.Soil => Use.Soil,
        Fill.Stone => Use.Base,
        Fill.PondBed => Use.Bed,
        Fill.Post => Use.Beam,
        Fill.Roof => flatRoofs ? Use.Slab : Use.Roof,
        Fill.Ridge => flatRoofs ? Use.Eaves : Use.Ridge,
        Fill.House => Use.Wall,
        _ => Use.Grass,
    };

    /// <summary>All fills that have a block.</summary>
    internal static readonly Fill[] WithBlocks =
        [Fill.Lawn, Fill.Path, Fill.Tiles, Fill.Bed, Fill.Crop, Fill.Moss, Fill.Hedge, Fill.Edging, Fill.Wall, Fill.Soil, Fill.Stone, Fill.PondBed, Fill.Shore,
            Fill.Post, Fill.Roof, Fill.Ridge, Fill.House];

    public InteriorLayout Clone()
    {
        var made = new InteriorLayout(Floor, [.. Pieces.Select(p => p.Clone())]);
        _blocks.CopyTo(made._blocks, 0);
        return made;
    }

    /// <summary>The same pieces in other blocks.</summary>
    internal InteriorLayout In(Func<Fill, byte> block)
    {
        var made = Clone();
        foreach (var fill in WithBlocks) made[fill] = block(fill);
        return made;
    }

    /// <summary>"floor/its blocks/its pieces", without any sign that plots are divided by.</summary>
    public string Format() =>
        $"{((int)Floor).ToString(CultureInfo.InvariantCulture)}/{string.Join('.', _blocks.Select(b => b.ToString(CultureInfo.InvariantCulture)))}/{string.Join('+', Pieces.Take(MaxPieces).Select(p => p.Format()))}";

    public static InteriorLayout? Parse(string raw)
    {
        var fields = raw.Split('/');
        if (fields.Length != 3 || !byte.TryParse(fields[0], CultureInfo.InvariantCulture, out var floor)) return null;
        List<InteriorPiece> pieces = [];
        foreach (var part in fields[2].Split('+', StringSplitOptions.RemoveEmptyEntries))
            if (pieces.Count < MaxPieces && InteriorPiece.Parse(part) is { } piece) pieces.Add(piece);
        var made = new InteriorLayout(Array.IndexOf(Floors, (Fill)floor) >= 0 ? (Fill)floor : Fill.Lawn, pieces);
        var blocks = fields[1].Split('.');
        for (var i = 0; i < blocks.Length && i < Fills; i++)
            if (byte.TryParse(blocks[i], CultureInfo.InvariantCulture, out var block)) made[(Fill)i] = block;
        return made;
    }
}
