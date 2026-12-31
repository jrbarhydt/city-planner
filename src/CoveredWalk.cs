using System.Globalization;

namespace CityPlanner;

/// <summary>What is over a walk. The numbers are kept with worlds and settings.</summary>
public enum WalkRoof : byte
{
    /// <summary>Down from the plot's wall to the garden. Where there is no wall, down to both sides.</summary>
    Sloped = 0,
    Flat = 1,
    /// <summary>A pergola: beams with leaves on them.</summary>
    Beams = 2,
}

/// <summary>A covered walk along the inside of a plot's edge, as in a cloister. It belongs to the edge, as a wall does, so that whatever
/// lies in the plot goes into the garden in the middle.</summary>
public sealed class CoveredWalk
{
    public const int MinWidthCells = 3, MaxWidthCells = 8, UsualWidthCells = 4;
    public const int MinHeightCells = 4, MaxHeightCells = 10, UsualHeightCells = 5;
    public const int MinEveryCells = 4, MaxEveryCells = 12, UsualEveryCells = 5;
    public const int MaxLength = 80; // of the text that it is kept and sent as

    /// <summary>How much there is to walk on, without the posts.</summary>
    public int WidthCells { get; set; }
    /// <summary>What is free under the beam that the roof lies on.</summary>
    public int HeightCells { get; set; }
    /// <summary>From one post to the next. It gives a little, so that they come out even.</summary>
    public int EveryCells { get; set; }
    public bool Arches { get; set; }
    public WalkRoof Roof { get; set; }
    /// <summary>Between the posts at the garden, with ways through it.</summary>
    public bool LowWall { get; set; }

    private readonly byte[] _blocks = new byte[InteriorLayout.Fills];

    public CoveredWalk(int widthCells = UsualWidthCells, int heightCells = UsualHeightCells, int everyCells = UsualEveryCells, bool arches = true, WalkRoof roof = WalkRoof.Sloped, bool lowWall = true)
    {
        WidthCells = Math.Clamp(widthCells, MinWidthCells, MaxWidthCells);
        HeightCells = Math.Clamp(heightCells, MinHeightCells, MaxHeightCells);
        EveryCells = Math.Clamp(everyCells, MinEveryCells, MaxEveryCells);
        (Arches, Roof, LowWall) = (arches, roof, lowWall);
    }

    /// <summary>What a walk can have a block for, in the order of the lists. The house is what stands between the posts.</summary>
    internal static readonly Fill[] WithBlocks = [Fill.Roof, Fill.Ridge, Fill.Hedge, Fill.Post, Fill.House, Fill.Tiles];

    /// <summary>0: it has none yet.</summary>
    public byte this[Fill fill]
    {
        get => _blocks[(int)fill];
        set
        {
            if (Array.IndexOf(WithBlocks, fill) >= 0) _blocks[(int)fill] = value;
        }
    }

    /// <summary>Whether there is anything of it as it is now.</summary>
    internal bool Uses(Fill fill) => fill switch
    {
        Fill.Tiles or Fill.Post => true,
        Fill.House => Arches || LowWall,
        Fill.Roof or Fill.Ridge => Roof != WalkRoof.Beams,
        Fill.Hedge => Roof == WalkRoof.Beams,
        _ => false,
    };

    /// <summary>The parts there are now, in the order of the lists.</summary>
    internal IEnumerable<Fill> Used => WithBlocks.Where(Uses);

    internal string NameOf(Fill fill) => fill switch
    {
        Fill.Tiles => "Walk Floor",
        Fill.Post => Roof == WalkRoof.Beams ? "Posts and Beams" : "Walk Posts",
        Fill.House => Arches ? "Arches" : "Low Wall",
        Fill.Roof => "Walk Roof",
        Fill.Ridge => "Roof Edge",
        _ => "Leaves",
    };

    /// <summary>What a style's variant has a block for. Under arches the posts are columns of stone.</summary>
    internal Use UseOf(Fill fill) => fill switch
    {
        Fill.Tiles => Use.Walk,
        Fill.Post => Arches ? Use.Trim : Use.Beam,
        Fill.House => Use.Wall,
        Fill.Roof => Roof == WalkRoof.Flat ? Use.Slab : Use.Roof,
        Fill.Ridge => Roof == WalkRoof.Flat ? Use.Eaves : Use.Ridge,
        _ => Use.Hedge,
    };

    public CoveredWalk Clone() => In(fill => this[fill]);

    /// <summary>The same walk in other blocks.</summary>
    internal CoveredWalk In(Func<Fill, byte> block)
    {
        var made = new CoveredWalk(WidthCells, HeightCells, EveryCells, Arches, Roof, LowWall);
        foreach (var fill in WithBlocks) made[fill] = block(fill);
        return made;
    }

    /// <summary>"width.height.every.arches.roof.wall/its blocks", without any sign that plots are divided by.</summary>
    public string Format() =>
        $"{string.Join('.', new[] { WidthCells, HeightCells, EveryCells, Arches ? 1 : 0, (int)Roof, LowWall ? 1 : 0 }.Select(n => n.ToString(CultureInfo.InvariantCulture)))}/" +
        string.Join('.', WithBlocks.Select(f => $"{((int)f).ToString(CultureInfo.InvariantCulture)}-{this[f].ToString(CultureInfo.InvariantCulture)}"));

    public static CoveredWalk? Parse(string raw)
    {
        var fields = raw.Split('/');
        if (fields.Length != 2) return null;
        var numbers = new List<int>();
        foreach (var part in fields[0].Split('.'))
        {
            if (!int.TryParse(part, CultureInfo.InvariantCulture, out var n)) return null;
            numbers.Add(n);
        }
        if (numbers.Count < 6) return null;
        var made = new CoveredWalk(numbers[0], numbers[1], numbers[2], numbers[3] == 1, Enum.IsDefined((WalkRoof)numbers[4]) ? (WalkRoof)numbers[4] : WalkRoof.Sloped, numbers[5] == 1);
        foreach (var part in fields[1].Split('.'))
            if (part.Split('-') is [var f, var b] && byte.TryParse(f, CultureInfo.InvariantCulture, out var fill) && byte.TryParse(b, CultureInfo.InvariantCulture, out var block))
                made[(Fill)fill] = block;
        return made;
    }
}
