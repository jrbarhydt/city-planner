using System.Runtime.InteropServices;
using Kiln;

namespace CityPlanner;

/// <summary>How roofs are drawn: not at all, so that what is under them can be seen through them, or as they are.</summary>
internal enum RoofView : byte { Hidden, Through, Solid }

/// <summary>Draws a plot from above, as it comes out: what lies in it, its walls, and the ground around it.</summary>
internal static class InteriorPicture
{
    private readonly record struct Rgb(int R, int G, int B)
    {
        public Rgb By(float f) => new(Clamp(R * f), Clamp(G * f), Clamp(B * f));
        public Rgb Plus(int n) => new(Clamp(R + n), Clamp(G + n), Clamp(B + n));
        public Rgb To(Rgb o, float t) => new(Clamp(R + (o.R - R) * t), Clamp(G + (o.G - G) * t), Clamp(B + (o.B - B) * t));
        private static int Clamp(float v) => Math.Clamp((int)v, 0, 255);
    }

    private static readonly Rgb Outside = new(30, 41, 31), Lawn = new(92, 142, 62), Path = new(190, 168, 126), Tiles = new(197, 193, 181), Bed = new(62, 104, 50), Crop = new(124, 86, 52),
        Moss = new(66, 110, 72), Hedge = new(44, 98, 46), Edging = new(168, 162, 148), Wall = new(150, 147, 140), Soil = new(134, 104, 72), Stone = new(176, 178, 176), Shore = new(150, 140, 98),
        PondBed = new(120, 118, 108), Deck = new(170, 148, 112), Stairs = new(176, 160, 134);
    private static readonly Rgb[] Water = [new(98, 184, 214), new(64, 156, 204), new(44, 130, 184), new(32, 106, 160)];
    private static readonly Rgb[] Petals = [new(236, 120, 158), new(246, 214, 96), new(244, 240, 232), new(170, 118, 214)];

    /// <summary>What the roofs look like, by their kind, and what is at their edges. Then what carries them, and the leaves on a pergola.</summary>
    private static readonly (Rgb Roof, Rgb Ridge)[] Roofs = [(new(166, 143, 102), new(110, 78, 48)), (new(169, 85, 58), new(127, 62, 42)), (new(66, 122, 122), new(217, 164, 65)), (new(203, 196, 180), new(163, 156, 139))];
    private static readonly Rgb Post = new(98, 68, 42), House = new(214, 200, 164), Leaves = new(74, 124, 54);

    /// <summary>What one cell looks like, and how high it is, for the shadows.</summary>
    /// <param name="Cover">How much of it a roof hides, from 0 to 1.</param>
    private readonly record struct Cell(Fill Fill, Rgb Color, float Height, bool Drawn, float Cover = 0, Rgb Above = default, float AboveHeight = 0)
    {
        public float Highest => Cover >= 1 ? AboveHeight : Height;
    }

    /// <summary>The pixels of a part of the footprint, from the north down, with <paramref name="dot"/> pixels to a cell.</summary>
    public static byte[] Pixels(IReadOnlyList<PlannedPlot> plots, PlotGeometry.PlotFootprint made, int x0, int z0, int width, int depth, int dot, RoofView roofs = RoofView.Through)
    {
        // One more on the left and at the top: the light comes from there.
        var cells = new Cell[(width + 1) * (depth + 1)];
        for (var row = 0; row <= depth; row++)
            for (var x = 0; x <= width; x++)
                cells[row * (width + 1) + x] = Look(plots, made.Columns, x0 + x - 1, z0 + depth - row, roofs);

        int w = width * dot, h = depth * dot;
        var pixels = new byte[w * h * 4];
        Parallel.For(0, h, py =>
        {
            for (var px = 0; px < w; px++)
            {
                int cx = px / dot, cy = py / dot, ix = px % dot, iy = py % dot;
                ref readonly var cell = ref cells[(cy + 1) * (width + 1) + cx + 1];
                var color = cell.Drawn ? Grain(cell, x0 + cx, z0 + depth - 1 - cy, (ix + 0.5f) / dot, (iy + 0.5f) / dot) : cell.Color.Plus(Noise(cx, cy, 7) / 30 - 4);
                ref readonly var toLeft = ref cells[(cy + 1) * (width + 1) + cx];
                ref readonly var toTop = ref cells[cy * (width + 1) + cx + 1];
                float left = toLeft.Highest - cell.Height, above = toTop.Highest - cell.Height;
                // The shadow of what stands to the left or above, and a light edge on what stands out itself.
                if (left > 0.4f && ix < dot * Math.Min(0.75f, left * 0.2f)) color = color.By(0.72f);
                else if (above > 0.4f && iy < dot * Math.Min(0.75f, above * 0.2f)) color = color.By(0.72f);
                else if (dot >= 4 && cell.Fill is not Fill.Water && ((left < -0.4f && ix == 0) || (above < -0.4f && iy == 0))) color = color.By(1.22f);
                if (cell.Cover > 0)
                {
                    // The sides of a roof that go up away from the light are lit, and each course of it can be told from the next.
                    float byX = toLeft.Cover > 0 ? cell.AboveHeight - toLeft.AboveHeight : 1, byY = toTop.Cover > 0 ? cell.AboveHeight - toTop.AboveHeight : 1;
                    var roof = cell.Above.By(1 + 0.09f * Math.Clamp(byX + byY, -2f, 2f)).Plus(Noise(x0 + cx, z0 - cy, 11) / 26 - 5);
                    if ((MathF.Abs(byX) > 0.4f && ix == 0) || (MathF.Abs(byY) > 0.4f && iy == 0)) roof = roof.By(0.86f);
                    color = color.To(roof, cell.Cover);
                }
                var at = (py * w + px) * 4;
                (pixels[at], pixels[at + 1], pixels[at + 2], pixels[at + 3]) = ((byte)color.R, (byte)color.G, (byte)color.B, 255);
            }
        });
        return pixels;
    }

    private static Cell Look(IReadOnlyList<PlannedPlot> plots, Dictionary<(int X, int Z), PlotColumnEntry> columns, int x, int z, RoofView roofs)
    {
        if (!columns.TryGetValue((x, z), out var c)) return new(Fill.None, Outside, 0, false);
        Cell Of(Fill fill, float height) => new(fill, ColorOf(fill), height, true);
        var profile = c.ProfileIn(plots);
        switch (c.Part)
        {
            case PlotPart.Laid:
                var floor = c.Lay == Fill.Water ? Wet(c.Level - c.PartTop - 1, c.PadY) : Of(c.Lay, c.PartTop);
                return c.Over is { Length: > 0 } over ? Under(floor, over, c, profile.Layout!.Pieces[c.Roof - 1] is var piece && piece.Kind == PieceKind.Pergola ? null : piece.Roof, roofs) : floor;
            case PlotPart.Walk:
                var way = Of(Fill.Tiles, c.PadY);
                return c.Over is { Length: > 0 } roof ? Under(way, roof, c, KindOf(profile.Walk), roofs) : way;
            case PlotPart.Pond:
                return c.PadY + 1 < c.GroundY ? Wet(c.GroundY - c.PadY - 1, c.GroundY) : Of(Fill.Shore, c.PadY);
            case PlotPart.Post:
                return new(Fill.Wall, Wall.By(1.12f), c.PartTop, true);
            case PlotPart.Step or PlotPart.StepWall:
                return new(Fill.Tiles, Stairs, c.PartTop, true);
        }
        if (c.Zone == RoadZone.PlotPad) return Of(FloorOf(profile), c.PadY);
        // What is around the plot: as high as the highest part that is there.
        CrossSectionBox? top = null;
        foreach (var b in profile.PerimeterBoxes)
            if (!b.IsFluidOrAir && PlotProfile.Owns(b, c.SignedEdgeDistCells, c.Shift) && !(c.InGate && b.MaxY > 1) && b.MaxY > (top?.MaxY ?? int.MinValue)) top = b;
        var height = c.PadY + (top is null ? 0f : top.MaxY - 1);
        // The wall that the roof of a covered walk comes down from, and what is over its gates.
        if (c.Over is { Length: > 0 } up)
        {
            if (c.InGate) return Under(new(Fill.Path, Deck, height, true), up, c, KindOf(profile.Walk), roofs);
            height = c.PadY + up[^1].To;
        }
        return c.Zone switch
        {
            RoadZone.Water => Wet(3, c.PadY - 1),
            RoadZone.Wall or RoadZone.Foundation => Of(Fill.Wall, height),
            RoadZone.Curb => Of(Fill.Edging, height),
            RoadZone.Median => Of(height > c.PadY ? Fill.Hedge : Fill.Bed, height),
            RoadZone.Sidewalk => Of(top is { Kind: RoadBoxKind.Custom } && top.Name.StartsWith("Flower", StringComparison.Ordinal) ? Fill.Bed : Fill.Tiles, height),
            _ => new(Fill.Path, Deck, height, true),
        };
    }

    /// <summary>A floor with something over it. What stands on it shows in any case, but not higher than a person, and so does a wall with
    /// a window in it.</summary>
    /// <param name="kind">Null: a pergola.</param>
    private static Cell Under(Cell floor, OverPart[] over, PlotColumnEntry c, RoofKind? kind, RoofView roofs)
    {
        const int shown = 3;
        var top = over[^1];
        var isStanding = over[0].From <= c.PartTop - c.PadY + 1;
        if (isStanding && roofs != RoofView.Solid) return new(over[0].Fill, ColorOf(over[0].Fill), c.PadY + shown, true);
        if (roofs == RoofView.Hidden) return floor;
        var isPergola = kind is null;
        var (roof, ridge) = Roofs[(int)(kind ?? RoofKind.Flat)];
        var color = top.Fill switch { Fill.Roof => roof, Fill.Ridge => ridge, Fill.Hedge => Leaves, Fill.House => House, _ => isPergola ? Post.By(1.45f) : Post };
        return floor with { Cover = roofs == RoofView.Solid ? 1 : isPergola ? 0.85f : top.Fill == Fill.Ridge ? 0.72f : 0.45f, Above = color, AboveHeight = c.PadY + top.To };
    }

    private static RoofKind? KindOf(CoveredWalk? walk) => walk?.Roof switch { WalkRoof.Sloped => RoofKind.Gable, WalkRoof.Flat => RoofKind.Flat, _ => null };

    private static Cell Wet(int deep, float height) => new(Fill.Water, Water[Math.Clamp(deep - 1, 0, Water.Length - 1)], height, true);

    /// <summary>A floor that nothing is laid out on is shown as a lawn, or as what a layout says it is.</summary>
    private static Fill FloorOf(PlotProfile plot) => plot.Layout?.Floor ?? Fill.Lawn;

    private static Rgb ColorOf(Fill fill) => fill switch
    {
        Fill.Path => Path,
        Fill.Tiles => Tiles,
        Fill.Bed => Bed,
        Fill.Crop => Crop,
        Fill.Moss => Moss,
        Fill.Hedge => Hedge,
        Fill.Edging => Edging,
        Fill.Wall => Wall,
        Fill.Soil => Soil,
        Fill.Stone => Stone,
        Fill.PondBed => PondBed,
        Fill.Shore => Shore,
        Fill.Water => Water[1],
        Fill.Post => Post,
        Fill.Roof => Roofs[1].Roof,
        Fill.Ridge => Roofs[1].Ridge,
        Fill.House => House,
        _ => Lawn,
    };

    /// <summary>For the lists: what a piece is made of, as a color.</summary>
    public static Color Shown(Fill fill) => ColorOf(fill) is var c ? new((byte)c.R, (byte)c.G, (byte)c.B) : default;

    /// <summary>0 to 255, always the same for one place.</summary>
    private static int Noise(int x, int y, int seed)
    {
        var n = unchecked((uint)(x * 374761393 + y * 668265263 + seed * 974711));
        n = unchecked((n ^ (n >> 13)) * 1274126177);
        return (int)((n ^ (n >> 16)) & 255);
    }

    /// <param name="u">Where in the cell, from 0 to 1.</param>
    private static Rgb Grain(in Cell cell, int x, int z, float u, float v)
    {
        // Eight by eight spots to a cell, whatever its size in the picture.
        int sx = x * 8 + (int)(u * 8), sz = z * 8 + 7 - (int)(v * 8);
        var c = cell.Color.Plus(Noise(x, z, 1) / 18 - 7);
        switch (cell.Fill)
        {
            case Fill.Lawn or Fill.Moss:
                return c.Plus(Noise(sx / 2, sz / 2, 2) / 16 - 8);
            case Fill.Path:
                return c.Plus(Noise(sx / 3, sz / 3, 3) / 11 - 11);
            case Fill.Tiles:
                return (x & 1) == 0 && u < 0.1f || (z & 1) == 0 && v > 0.9f ? c.By(0.84f) : c;
            case Fill.Bed:
            {
                // Two or three flowers to a cell.
                int fx = sx >> 2, fz = sz >> 2;
                var n = Noise(fx, fz, 4);
                if (n > 120 && (sx & 3) is 1 or 2 && (sz & 3) is 1 or 2) return Petals[n % Petals.Length];
                return c.Plus(Noise(sx / 2, sz / 2, 5) / 14 - 9);
            }
            case Fill.Crop:
                if ((z & 1) == 0 ? v > 0.72f : v < 0.28f) return Noise(sx / 2, z, 6) > 90 ? new Rgb(108, 156, 60) : c.By(0.8f);
                return c.Plus((int)(v * 8) % 2 * 8 - 4);
            case Fill.Hedge:
                return c.Plus(Noise(sx / 2, sz / 2, 8) / 9 - 14);
            case Fill.Water:
                return c.Plus(Noise(sx / 6, sz / 2, 9) > 236 ? 26 : 0);
            default:
                return c.Plus(Noise(sx / 2, sz / 2, 10) / 22 - 6);
        }
    }
}

/// <summary>A plot worked out and drawn, for a page. The picture is made when it is first shown.</summary>
internal sealed class PlotPicture(PlotGeometry.PlotFootprint made, UiImage? image, int x0, int z0, int width, int depth)
{
    public PlotGeometry.PlotFootprint Made => made;
    public InteriorPlan? Plan => made.Interiors?.GetValueOrDefault(0);
    public UiImage? Image => image;
    public ulong MadeAt { get; init; }
    public ulong UsedAt { get; set; }

    /// <summary>The cell in the lower left corner, and how many there are.</summary>
    public int X0 => x0;
    public int Z0 => z0;
    public int Width => width;
    public int Depth => depth;
}

/// <summary>The pictures that the pages have shown lately.</summary>
internal sealed class PlotPictures : IDisposable
{
    private const int Most = 90;
    private const ulong StillShown = 40; // frames in which the screen may still use an old picture

    private readonly Dictionary<string, PlotPicture> _pictures = [];
    private ulong _drewAt; // the frame in which the last small one was made

    /// <summary>The picture of a plot. Small ones are made one to a frame, so that a page with many of them opens at once: null until then.</summary>
    /// <param name="key">Everything that it depends on.</param>
    public PlotPicture? Get(UiDraw ui, string key, Func<PlannedPlot> plot, float pixelsWide, float aspect, bool small, RoofView roofs = RoofView.Through)
    {
        key = $"{roofs} {key}";
        if (!_pictures.TryGetValue(key, out var picture))
        {
            if (small && _drewAt == ui.FrameNumber) return null;
            if (small) _drewAt = ui.FrameNumber;
            Forget(ui.FrameNumber);
            _pictures[key] = picture = Draw(plot(), pixelsWide, aspect, ui.FrameNumber, roofs);
        }
        picture.UsedAt = ui.FrameNumber;
        return picture;
    }

    private static PlotPicture Draw(PlannedPlot plot, float pixelsWide, float aspect, ulong now, RoofView roofs)
    {
        PlannedPlot[] plots = [plot];
        var made = PlotGeometry.RasterizeMulti(plots, (_, _) => 40f);
        // The whole plot with a little of the ground around it, in the shape of the picture's place.
        const int around = 2;
        int minX = made.Columns.Keys.DefaultIfEmpty().Min(k => k.X) - around, maxX = made.Columns.Keys.DefaultIfEmpty().Max(k => k.X) + around;
        int minZ = made.Columns.Keys.DefaultIfEmpty().Min(k => k.Z) - around, maxZ = made.Columns.Keys.DefaultIfEmpty().Max(k => k.Z) + around;
        int width = maxX - minX + 1, depth = maxZ - minZ + 1;
        if (width < depth * aspect)
        {
            var more = (int)MathF.Ceiling(depth * aspect) - width;
            (minX, width) = (minX - more / 2, width + more);
        }
        else
        {
            var more = (int)MathF.Ceiling(width / aspect) - depth;
            (minZ, depth) = (minZ - more / 2, depth + more);
        }
        var dot = Math.Clamp((int)MathF.Ceiling(pixelsWide / width), 2, 16);
        var pixels = InteriorPicture.Pixels(plots, made, minX, minZ, width, depth, dot, roofs);
        return new(made, Ui.LoadImage(PngEncoder.EncodeRgba(width * dot, depth * dot, pixels)), minX, minZ, width, depth) { MadeAt = now };
    }

    private void Forget(ulong now)
    {
        if (_pictures.Count < Most) return;
        foreach (var (key, picture) in _pictures.OrderBy(p => p.Value.UsedAt).Take(Most / 3).ToList())
        {
            if (picture.UsedAt + StillShown > now) continue;
            picture.Image?.Dispose();
            _pictures.Remove(key);
        }
    }

    public void Dispose()
    {
        foreach (var picture in _pictures.Values) picture.Image?.Dispose();
        _pictures.Clear();
    }
}
