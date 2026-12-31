using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using Kiln;

namespace CityPlanner;

/// <summary>One letter of a name on the map: where the middle of it is, from the middle of the name, and how far it is turned.</summary>
internal readonly record struct MapLetter(char Char, Vector2 At, float Angle);

/// <summary>
/// The letters of the names on the map. Kiln can't turn text, so the mod draws them itself, from shapes in
/// art/map-letters.bin (made by tools/make_map_letters.py). Lengths are in parts of the letters' size.
/// </summary>
internal sealed class MapLetters
{
    /// <summary>The outlines are straight pieces, y up from the line that the letters stand on.</summary>
    private readonly record struct Shape(float Wide, Vector2[][] Outlines);

    private const float Apart = 0.03f; // names on maps are set a little wider

    private readonly Dictionary<char, Shape> _shapes = [];
    private readonly float _capital;

    public static MapLetters? Load()
    {
        using var stream = typeof(MapLetters).Assembly.GetManifestResourceStream("map-letters.bin");
        if (stream is null) return null;
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return new(copy.ToArray());
    }

    private MapLetters(byte[] data)
    {
        var at = 0;
        int U16() => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan((at += 2) - 2));
        int I16() => BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan((at += 2) - 2));
        var many = U16();
        _capital = I16() / 1000f;
        for (var i = 0; i < many; i++)
        {
            var c = (char)U16();
            var wide = I16() / 1000f;
            var outlines = new Vector2[data[at++]][];
            for (var o = 0; o < outlines.Length; o++)
            {
                var points = new (Vector2 P, bool On)[U16()];
                for (var p = 0; p < points.Length; p++) points[p] = (new Vector2(I16(), I16()) / 1000f, data[at++] != 0);
                outlines[o] = Straight(points);
            }
            _shapes[c] = new(wide, outlines);
        }
    }

    /// <summary>An outline with curves as one of short straight pieces. Between two points beside the outline lies one on it.</summary>
    private static Vector2[] Straight((Vector2 P, bool On)[] points)
    {
        const int steps = 5;
        var all = new List<(Vector2 P, bool On)>();
        for (var i = 0; i < points.Length; i++)
        {
            var next = points[(i + 1) % points.Length];
            all.Add(points[i]);
            if (!points[i].On && !next.On) all.Add(((points[i].P + next.P) / 2, true));
        }
        var made = new List<Vector2>();
        for (var i = 0; i < all.Count; i++)
        {
            if (all[i].On)
            {
                made.Add(all[i].P);
                continue;
            }
            Vector2 a = all[(i + all.Count - 1) % all.Count].P, b = all[i].P, c = all[(i + 1) % all.Count].P;
            for (var s = 1; s < steps; s++)
            {
                var t = s / (float)steps;
                made.Add(Vector2.Lerp(Vector2.Lerp(a, b, t), Vector2.Lerp(b, c, t), t));
            }
        }
        return [.. made];
    }

    /// <summary>There is a shape for each letter.</summary>
    public bool CanWrite(string text)
    {
        foreach (var c in text) if (!_shapes.ContainsKey(c)) return false;
        return text.Length > 0;
    }

    /// <summary>Where the middle of each letter is along the name, from the middle of it, and how long the name is.</summary>
    public (float[] Middles, float Wide) Measure(string text)
    {
        var middles = new float[text.Length];
        var x = 0f;
        for (var i = 0; i < text.Length; i++)
        {
            var wide = _shapes[text[i]].Wide;
            middles[i] = x + wide / 2;
            x += wide + Apart;
        }
        x -= Apart;
        for (var i = 0; i < middles.Length; i++) middles[i] -= x / 2;
        return (middles, x);
    }

    /// <summary>A name as a picture, and where its upper left corner is from the middle of the name. In pixels.</summary>
    public (byte[] Pixels, int W, int H, int X, int Y) Draw(IReadOnlyList<MapLetter> letters, float size, Color color)
    {
        const int lines = 8; // to a pixel's height, for smooth edges
        var edges = new List<(Vector2 A, Vector2 B)>();
        Vector2 min = new(float.MaxValue), max = new(float.MinValue);
        foreach (var letter in letters)
        {
            var shape = _shapes[letter.Char];
            var (sin, cos) = MathF.SinCos(letter.Angle);
            Vector2 On(Vector2 p)
            {
                float x = (p.X - shape.Wide / 2) * size, y = (_capital / 2 - p.Y) * size;
                var q = letter.At + new Vector2(x * cos - y * sin, x * sin + y * cos);
                (min, max) = (Vector2.Min(min, q), Vector2.Max(max, q));
                return q;
            }
            foreach (var outline in shape.Outlines)
            {
                if (outline.Length < 3) continue;
                var from = On(outline[^1]);
                foreach (var p in outline)
                {
                    var to = On(p);
                    edges.Add((from, to));
                    from = to;
                }
            }
        }
        if (edges.Count == 0) return ([0, 0, 0, 0], 1, 1, 0, 0);
        int x0 = (int)MathF.Floor(min.X) - 1, y0 = (int)MathF.Floor(min.Y) - 1;
        int w = (int)MathF.Ceiling(max.X) + 1 - x0, h = (int)MathF.Ceiling(max.Y) + 1 - y0;

        // Where the outlines cross each line. Inside is where they don't cancel each other out.
        var crossings = new List<(float X, int Turn)>[h * lines];
        foreach (var (a, b) in edges)
        {
            if (a.Y == b.Y) continue;
            var (top, low, turn) = a.Y < b.Y ? (a, b, 1) : (b, a, -1);
            var first = (int)MathF.Ceiling((top.Y - y0) * lines - 0.5f);
            var last = (int)MathF.Ceiling((low.Y - y0) * lines - 0.5f);
            for (var i = Math.Max(0, first); i < Math.Min(crossings.Length, last); i++)
            {
                var y = y0 + (i + 0.5f) / lines;
                (crossings[i] ??= []).Add((top.X + (low.X - top.X) * (y - top.Y) / (low.Y - top.Y) - x0, turn));
            }
        }
        var cover = new float[w * h];
        for (var i = 0; i < crossings.Length; i++)
        {
            if (crossings[i] is not { } line) continue;
            line.Sort((p, q) => p.X.CompareTo(q.X));
            var row = i / lines * w;
            var turns = 0;
            for (var c = 0; c + 1 < line.Count; c++)
            {
                turns += line[c].Turn;
                if (turns == 0) continue;
                float from = line[c].X, to = line[c + 1].X;
                for (var x = Math.Max(0, (int)from); x < w && x < to; x++)
                    cover[row + x] += Math.Max(0, Math.Min(to, x + 1) - Math.Max(from, x)) / lines;
            }
        }
        var pixels = new byte[w * h * 4];
        for (var i = 0; i < cover.Length; i++)
        {
            (pixels[i * 4], pixels[i * 4 + 1], pixels[i * 4 + 2]) = (color.R, color.G, color.B);
            pixels[i * 4 + 3] = (byte)MathF.Round(Math.Min(1, cover[i]) * color.A);
        }
        return (pixels, w, h, x0, y0);
    }
}

/// <summary>The pictures of the names that the map has shown lately. A name keeps its picture while the map is moved.</summary>
internal sealed class MapNamePictures : IDisposable
{
    private const int Most = 60;
    private const ulong StillShown = 40; // frames in which the screen may still use an old picture
    private const ulong Ready = 4; // frames until a new one can be drawn

    private sealed class Made(UiImage? image, int x, int y, int w, int h)
    {
        public readonly UiImage? Image = image;
        public readonly int X = x, Y = y, W = w, H = h;
        public ulong MadeAt, UsedAt;
    }

    private readonly Dictionary<string, Made> _made = [];
    private readonly Dictionary<object, (Made Made, ulong At)> _shown = new(ReferenceEqualityComparer.Instance); // what each piece has on the map, and when it last was there
    private bool _tried;

    public MapLetters? Letters
    {
        get
        {
            if (!_tried) field = MapLetters.Load();
            _tried = true;
            return field;
        }
    }

    /// <summary>Draws the name of a piece around a place on the screen, in pixels. Its last picture stays until a new one can be drawn.</summary>
    public void Draw(GameLook g, object piece, IReadOnlyList<MapLetter> letters, Vector2 middle, float size, Color color)
    {
        var now = g.Ui.FrameNumber;
        var text = new StringBuilder().Append(MathF.Round(size, 1)).Append(' ');
        foreach (var l in letters) text.Append(l.Char).Append(MathF.Round(l.At.X)).Append(',').Append(MathF.Round(l.At.Y)).Append(',').Append(MathF.Round(l.Angle * 60)).Append(' ');
        var key = text.ToString();
        if (!_made.TryGetValue(key, out var made))
        {
            Forget(now);
            var (pixels, w, h, x, y) = Letters!.Draw(letters, size, color);
            _made[key] = made = new(Ui.LoadImage(PngEncoder.EncodeRgba(w, h, pixels)), x, y, w, h) { MadeAt = now };
        }
        made.UsedAt = now;
        if (now - made.MadeAt <= Ready && _shown.TryGetValue(piece, out var last)) (made = last.Made).UsedAt = now;
        if (_shown.Count >= Most * 2)
            foreach (var gone in _shown.Where(p => p.Value.At + StillShown < now).Select(p => p.Key).ToList()) _shown.Remove(gone);
        _shown[piece] = (made, now);
        if (made.Image is { } image)
            g.Picture(image, (MathF.Round(middle.X) + made.X) / g.K, (MathF.Round(middle.Y) + made.Y) / g.K, made.W / g.K, made.H / g.K);
    }

    private void Forget(ulong now)
    {
        if (_made.Count < Most) return;
        foreach (var (key, made) in _made.OrderBy(p => p.Value.UsedAt).Take(Most / 3).ToList())
        {
            if (made.UsedAt + StillShown > now) continue;
            made.Image?.Dispose();
            _made.Remove(key);
            foreach (var piece in _shown.Where(s => s.Value.Made == made).Select(s => s.Key).ToList()) _shown.Remove(piece);
        }
    }

    public void Dispose()
    {
        foreach (var made in _made.Values) made.Image?.Dispose();
        _made.Clear();
        _shown.Clear();
    }
}
