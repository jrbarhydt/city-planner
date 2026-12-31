namespace CityPlanner;

/// <summary>
/// Puts a covered walk into the columns of its plot: rows of cells behind the plot's edge, with posts or arches at the garden and a roof
/// over them. The roof comes down from the plot's wall, which goes up to it. Where there is no wall, posts stand on both sides.
/// </summary>
internal sealed class WalkGeometry
{
    /// <summary>The garden goes on so many cells behind the walk, up to its middle.</summary>
    private const int LeastGarden = 2;

    private const int LowWallCells = 2;

    /// <summary>One side of the plot, from corner to corner.</summary>
    /// <param name="Start">How much later it starts for each cell further in. After a corner that points into the plot that is earlier.</param>
    /// <param name="Thick">How wide a line of blocks along it has to be, so that they touch with their sides.</param>
    private readonly record struct Line(int Edge, float X, float Z, float Ux, float Uz, float Nx, float Nz, float Length, float Start, float End, float Thick)
    {
        public float In(float x, float z) => (x - X) * Nx + (z - Z) * Nz;
        public float Along(float x, float z) => (x - X) * Ux + (z - Z) * Uz;
        public float From(float row) => row * Start;
        public float To(float row) => Length + row * End;
    }

    /// <summary>A row of posts along one side: where they stand, from corner to corner, and between which of them there is a way through.</summary>
    private sealed class Posts
    {
        public readonly List<float> At = [];
        public readonly HashSet<int> Open = [];

        /// <summary>The number of the post before a place.</summary>
        public int Before(float along)
        {
            var n = 0;
            while (n + 2 < At.Count && At[n + 1] <= along + 0.01f) n++;
            return n;
        }
    }

    private readonly Dictionary<(int X, int Z), PlotColumnEntry> _cols;
    private readonly int _plot, _padY;
    private readonly PlotProfile _profile;
    private readonly CoveredWalk _walk;
    private readonly CrossSectionBox? _wall;
    private readonly List<PlotGeometry.GateSpot> _gates;
    private readonly List<Line> _lines;
    private readonly int _from, _posts, _last; // rows from the edge
    private readonly int _beam, _under, _cap;  // heights over the pad: the beam, what the roof lies on, and the top of the plot's wall

    private WalkGeometry(Dictionary<(int X, int Z), PlotColumnEntry> cols, int plot, PlotShape shape, PlotProfile profile, List<PlotGeometry.GateSpot> gates, int padY)
    {
        (_cols, _plot, _profile, _gates, _padY) = (cols, plot, profile, gates, padY);
        _walk = profile.Walk!;
        _wall = profile.WalkWall;
        (_from, _posts, _last) = (profile.WalkFrom, profile.WalkPosts, profile.WalkShift);
        _beam = _walk.HeightCells + 1;
        _under = _walk.Roof == WalkRoof.Sloped ? _beam + 1 : _beam; // so that the eave doesn't hide the beam and the arches
        _cap = _walk.Roof == WalkRoof.Flat ? _beam + 2 : Top(_from) + 1;
        _lines = LinesOf(shape.Points);
    }

    /// <summary>The plot with a walk that has room there: maybe a narrower one, or none.</summary>
    public static PlotProfile Fitted(PlotShape shape, PlotProfile profile)
    {
        if (profile.Walk is not { } walk) return profile;
        var deep = DeepestCells(shape);
        if (deep >= profile.WalkShift + LeastGarden) return profile;
        var fits = profile.Clone();
        fits.Walk!.WidthCells = Math.Clamp((int)MathF.Floor(deep) - LeastGarden - (profile.WalkShift - walk.WidthCells), CoveredWalk.MinWidthCells, walk.WidthCells);
        if (deep < fits.WalkShift + LeastGarden) fits.Walk = null;
        return fits;
    }

    /// <summary>How far the middle of a plot is from its nearest side.</summary>
    private static float DeepestCells(PlotShape shape)
    {
        var pts = shape.Points;
        int minX = pts.Min(p => p.CellX), maxX = pts.Max(p => p.CellX), minZ = pts.Min(p => p.CellZ), maxZ = pts.Max(p => p.CellZ);
        if (shape.IsRectangle) return Math.Min(maxX - minX, maxZ - minZ) / 2f;
        var deepest = 0f;
        for (var z = minZ; z <= maxZ; z++)
            for (var x = minX; x <= maxX; x++)
                if (PlotGeometry.PointInPolygon(x, z, pts)) deepest = MathF.Max(deepest, PlotGeometry.NearestEdge(x, z, pts).Dist);
        return deepest;
    }

    public static void Lay(Dictionary<(int X, int Z), PlotColumnEntry> cols, int plot, PlotShape shape, PlotProfile profile, List<PlotGeometry.GateSpot> gates, int padY)
    {
        if (profile.Walk is not null) new WalkGeometry(cols, plot, shape, profile, gates, padY).Build();
    }

    private static List<Line> LinesOf(List<RoadPoint> pts)
    {
        var twice = 0f;
        for (var i = 0; i < pts.Count; i++) twice += (float)pts[i].CellX * pts[(i + 1) % pts.Count].CellZ - (float)pts[(i + 1) % pts.Count].CellX * pts[i].CellZ;
        var way = twice < 0 ? -1 : 1;
        var lines = new List<Line>();
        for (var i = 0; i < pts.Count; i++)
        {
            var (a, b) = (pts[i], pts[(i + 1) % pts.Count]);
            float dx = b.CellX - a.CellX, dz = b.CellZ - a.CellZ, length = float.Hypot(dx, dz);
            if (length < 0.5f) continue;
            float ux = dx / length, uz = dz / length;
            lines.Add(new(i, a.CellX, a.CellZ, ux, uz, -uz * way, ux * way, length, 0, 0, MathF.Max(1f, MathF.Abs(ux) + MathF.Abs(uz))));
        }
        for (var i = 0; i < lines.Count; i++)
        {
            // Where the lines meet that lie as far inside the sides.
            var (line, before, after) = (lines[i], lines[(i + lines.Count - 1) % lines.Count], lines[(i + 1) % lines.Count]);
            float Meet(Line other)
            {
                var by = MathF.Max(0.15f, 1 + line.Nx * other.Nx + line.Nz * other.Nz);
                return (other.Nx * line.Ux + other.Nz * line.Uz) / by;
            }
            lines[i] = line with { Start = Meet(before), End = Meet(after) };
        }
        return lines;
    }

    /// <summary>The side that a place belongs to which is so far inside. At a corner it is the one that reaches it.</summary>
    private int LineAt(int x, int z, float inside)
    {
        var (best, least) = (0, float.MaxValue);
        for (var i = 0; i < _lines.Count; i++)
        {
            var line = _lines[i];
            var along = line.Along(x, z);
            var off = MathF.Abs(line.In(x, z) - inside) * 10 + MathF.Max(0, MathF.Max(line.From(inside) - along, along - line.To(inside)));
            if (off < least - 1e-3f) (best, least) = (i, off);
        }
        return best;
    }

    /// <summary>What a cut across the walk shows, from the edge to the garden: the middle between two posts, with a post behind it.</summary>
    public static List<(int Row, OverPart Part)> Across(PlotProfile profile)
    {
        var cut = new WalkGeometry([], 0, new PlotShape(false), profile, [], 0);
        var walk = profile.Walk!;
        var outer = cut._wall is null ? cut._from + 1 : -1;
        var parts = new List<(int, OverPart)>();
        void Rows(Func<int, OverPart?> part)
        {
            for (var row = cut._from; row <= cut._last; row++)
                if (part(row) is { } there) parts.Add((row, there));
        }
        bool IsPosts(int row) => row == cut._posts || row == outer;
        bool HasLowWall(int row) => row == cut._posts && walk.LowWall;
        var lintel = walk.Arches ? cut._beam - 1 : cut._under + 1;
        Rows(row => IsPosts(row) ? new(HasLowWall(row) ? LowWallCells + 1 : 1, lintel - 1, Fill.Post) : null);
        Rows(row => HasLowWall(row) ? new(1, LowWallCells, Fill.House) : null);
        if (walk.Arches) Rows(row => IsPosts(row) ? new(lintel, cut._under, Fill.House) : null);
        if (walk.Roof == WalkRoof.Beams)
        {
            Rows(row => IsPosts(row) ? null : new(cut._beam, cut._beam, Fill.Post));
            Rows(_ => new(cut._beam + 1, cut._beam + 1, Fill.Hedge));
        }
        else
        {
            Rows(row => cut.RoofAt(row, outer) is var (top, fill) ? new(walk.Roof == WalkRoof.Flat ? cut._beam + 1 : top, top, fill) : null);
        }
        return parts;
    }

    /// <summary>How high the plot's wall goes behind the walk.</summary>
    public static int CapOf(PlotProfile profile) => new WalkGeometry([], 0, new PlotShape(false), profile, [], 0)._cap;

    // ---- where the posts are ----

    /// <summary>Between two posts more of them at even distances, the same from both.</summary>
    private static void Between(Posts posts, float from, float to, int bays, bool gateLast = false)
    {
        var length = to - from;
        for (var n = 1; n < bays; n++)
        {
            var off = n * 2 < bays ? MathF.Round(n * length / bays) : n * 2 > bays ? length - MathF.Round((bays - n) * length / bays) : gateLast ? length - MathF.Floor(length / 2) : MathF.Floor(length / 2);
            posts.At.Add(from + off);
        }
    }

    private int BaysIn(float length) => Math.Max(1, (int)MathF.Round(length / _walk.EveryCells));

    /// <summary>Those at the garden. There is a way through before each gate, and in the middle of a side without one.</summary>
    private Posts AtGarden(Line line)
    {
        var posts = new Posts();
        float from = line.From(_posts), to = line.To(_posts);
        if (to - from < 1.5f) return posts;
        posts.At.Add(from);
        var last = from;
        foreach (var gate in _gates.Where(g => g.Edge == line.Edge).OrderBy(g => g.Along))
        {
            var half = MathF.Floor(gate.Half + 0.01f) + 1;
            float left = gate.Along - half, right = gate.Along + half;
            if (right < from + 4 || left > to - 4) continue; // behind it is the corner of the walk
            if (left - last >= 2)
            {
                Between(posts, last, left, BaysIn(left - last), gateLast: true);
                posts.At.Add(left);
            }
            posts.Open.Add(posts.At.Count - 1);
            if (to - right < 2) right = to;
            if (right > posts.At[^1] + 1) posts.At.Add(right);
            last = right;
        }
        if (last < to)
        {
            var bays = BaysIn(to - last);
            if (posts.Open.Count == 0)
            {
                float Off(int number) => MathF.Abs((to - from) / number - _walk.EveryCells);
                if (bays % 2 == 0) bays += Off(bays + 1) <= Off(bays - 1) ? 1 : -1;
                posts.Open.Add(bays / 2);
            }
            Between(posts, last, to, bays);
            posts.At.Add(to);
        }
        return posts;
    }

    /// <summary>Where one gets into the garden from a gate that has the corner of the walk behind it: the next way through on that side.</summary>
    public static (float X, float Z)? WayIn(PlotShape shape, PlotProfile profile, PlotGeometry.GateSpot gate)
    {
        var walk = new WalkGeometry([], 0, shape, profile, PlotGeometry.GateSpots(shape, profile), 0);
        foreach (var line in walk._lines)
        {
            if (line.Edge != gate.Edge) continue;
            var posts = walk.AtGarden(line);
            var ways = posts.Open.Where(n => n + 1 < posts.At.Count).Select(n => (posts.At[n] + posts.At[n + 1]) / 2).ToList();
            if (ways.Count == 0) return null;
            float along = ways.MinBy(at => MathF.Abs(at - gate.Along)), row = profile.WalkShift + 1;
            return (line.X + line.Ux * along + line.Nx * row, line.Z + line.Uz * along + line.Nz * row);
        }
        return null;
    }

    /// <summary>Those at the plot's edge, across from the ones at the garden.</summary>
    private Posts AtEdge(Line line, Posts garden, int row)
    {
        var posts = new Posts();
        float from = line.From(row), to = line.To(row);
        if (to - from < 1.5f) return posts;
        posts.At.Add(from);
        if (garden.At.Count == 0) Between(posts, from, to, BaysIn(to - from));
        else posts.At.AddRange(garden.At.Where(at => at >= from + 2 && at <= to - 2));
        posts.At.Add(to);
        return posts;
    }

    private bool IsIn(int row, float inside, Line line) => inside > row - line.Thick + 0.01f && inside <= row + 0.01f;

    /// <summary>The cells that the posts of a row stand on.</summary>
    private HashSet<(int X, int Z)> CellsOf(Posts[] rows, int row)
    {
        var cells = new HashSet<(int X, int Z)>();
        for (var i = 0; i < _lines.Count; i++)
        {
            var line = _lines[i];
            foreach (var at in rows[i].At)
            {
                float x = line.X + line.Ux * at + line.Nx * row, z = line.Z + line.Uz * at + line.Nz * row, least = 4;
                (int X, int Z)? best = null;
                for (var n = 0; n < 9; n++)
                {
                    var key = ((int)MathF.Round(x) + n % 3 - 1, (int)MathF.Round(z) + n / 3 - 1);
                    var away = (key.Item1 - x) * (key.Item1 - x) + (key.Item2 - z) * (key.Item2 - z);
                    if (away < least - 1e-3f && _cols.TryGetValue(key, out var col) && col.PlotIndex == _plot && _profile.IsWalkRow(col.SignedEdgeDistCells) && IsIn(row, -col.SignedEdgeDistCells, line))
                        (best, least) = (key, away);
                }
                if (best is { } found) cells.Add(found);
            }
        }
        return cells;
    }

    // ---- how high it is ----

    /// <summary>The highest cell of a sloped roof over a row. Over a wide walk it is less steep, or its wall would be a tower.</summary>
    private int Top(int row)
    {
        const int steepUpTo = 5;
        int Rise(int cells) => _walk.WidthCells > steepUpTo ? (cells + 1) / 2 : cells;
        return _under + (_wall is null ? Rise(Math.Min(row - _from, _last - row)) : row > _posts ? 0 : 1 + Rise(_posts - row));
    }

    private bool IsRidge(int row) => _wall is null && Math.Min(row - _from, _last - row) * 2 >= _last - _from - 1;

    /// <summary>How far an arch has come down at a place between two posts, from -1 to 1.</summary>
    private int Drop(float place, float wide)
    {
        var rise = MathF.Min(MathF.Min(3f, wide / 2f), _beam - 4);
        return (int)MathF.Round(rise * (1 - MathF.Sqrt(MathF.Max(0, 1 - place * place))));
    }

    private void Build()
    {
        if (_lines.Count < 3) return;
        var outer = _wall is null ? _from + 1 : -1;
        Posts[] garden = [.. _lines.Select(AtGarden)], edge = outer < 0 ? [] : [.. _lines.Select((line, i) => AtEdge(line, garden[i], outer))];
        HashSet<(int X, int Z)> gardenPosts = CellsOf(garden, _posts), edgePosts = outer < 0 ? [] : CellsOf(edge, outer);
        var own = _cols.Where(c => c.Value.PlotIndex == _plot && c.Value.Part is PlotPart.None or PlotPart.Post).ToList();

        var walk = new List<((int X, int Z) Key, PlotColumnEntry Col, int Line, int Row)>();
        foreach (var (key, col) in own)
        {
            if (_profile.IsWalkRow(col.SignedEdgeDistCells))
            {
                var inside = -col.SignedEdgeDistCells;
                var at = LineAt(key.X, key.Z, inside);
                walk.Add((key, col, at, IsIn(_posts, inside, _lines[at]) ? _posts : outer >= 0 && IsIn(outer, inside, _lines[at]) ? outer : PlotProfile.RowOf(col.SignedEdgeDistCells)));
            }
            else if (_wall is { } wall && wall.OwnsLateral(col.SignedEdgeDistCells))
            {
                _cols[key] = Raised(key, col);
            }
        }
        var tops = new Dictionary<(int X, int Z), (int Top, Fill Fill)>();
        if (_walk.Roof != WalkRoof.Beams)
            foreach (var (key, _, _, row) in walk) tops[key] = RoofAt(row, outer);

        foreach (var (key, col, at, row) in walk)
        {
            var over = new List<OverPart>();
            var line = _lines[at];
            if (col.Part == PlotPart.None)
            {
                if (row == _posts) Stand(over, garden[at], line.Along(key.X, key.Z), gardenPosts.Contains(key), hasWall: _walk.LowWall && !col.InGate);
                else if (row == outer) Stand(over, edge[at], line.Along(key.X, key.Z), edgePosts.Contains(key), hasWall: false);
            }
            if (_walk.Roof == WalkRoof.Beams)
            {
                var middle = (line.From(_posts) + line.To(_posts)) / 2;
                if (over.Count == 0 && (int)MathF.Round(MathF.Abs(line.Along(key.X, key.Z) - middle)) % 2 == 0) over.Add(new(_beam, _beam, Fill.Post));
                if (over.Count > 0 && HasLeaves(key.X, key.Z)) over.Add(new(_beam + 1, _beam + 1, Fill.Hedge));
            }
            else if (tops.TryGetValue(key, out var roof))
            {
                var lowest = roof.Top;
                foreach (var beside in (ReadOnlySpan<(int, int)>)[(key.X - 1, key.Z), (key.X + 1, key.Z), (key.X, key.Z - 1), (key.X, key.Z + 1)])
                    if (tops.TryGetValue(beside, out var its)) lowest = Math.Min(lowest, its.Top);
                // As on the covered buildings: roof tiles lie one cell up for one cell in, other blocks touch with their sides.
                var from = roof.Fill == Fill.Roof ? Math.Min(roof.Top, lowest + 1) : lowest;
                if (over.Count > 0) from = Math.Min(Math.Max(from, _under + 1), roof.Top);
                over.Add(new(from, roof.Top, roof.Fill));
            }

            if (col.Part == PlotPart.Post)
            {
                // A post of the plot's edge: with the wall it goes up, else the roof lies over it.
                var top = col.PartTop - _padY;
                if (_wall is not null) _cols[key] = Raised(key, col);
                else if (over.Exists(q => q.To > top)) _cols[key] = col with { Over = [.. over.Where(q => q.To > top).Select(q => q with { From = Math.Max(q.From, top + 1) })], Roof = PlotColumnEntry.WalkRoof };
                continue;
            }
            _cols[key] = col with
            {
                Part = PlotPart.Walk,
                Zone = col.InGate ? RoadZone.PlotGate : over.Count == 0 ? RoadZone.Sidewalk : over[0].From <= 1 ? RoadZone.Wall : RoadZone.Foundation,
                Over = over.Count > 0 ? [.. over] : null,
                Roof = PlotColumnEntry.WalkRoof,
            };
        }
    }

    /// <summary>What a roof has over a row: how high, and of what.</summary>
    private (int Top, Fill Fill) RoofAt(int row, int outer)
    {
        if (_walk.Roof != WalkRoof.Flat) return (Top(row), IsRidge(row) ? Fill.Ridge : Fill.Roof);
        // With an edge that stands up over the posts.
        var isPosts = row == _posts || row == outer;
        return (_beam + (isPosts ? 2 : 1), isPosts || row > _posts || row < outer ? Fill.Ridge : Fill.Roof);
    }

    /// <summary>One column of a row of posts: a post, or the beam with what is under it.</summary>
    private void Stand(List<OverPart> over, Posts posts, float along, bool isPost, bool hasWall)
    {
        if (isPost || posts.At.Count < 2)
        {
            over.Add(new(1, _under, Fill.Post));
            return;
        }
        var before = posts.Before(along);
        if (hasWall && !posts.Open.Contains(before)) over.Add(new(1, LowWallCells, Fill.House));
        if (!_walk.Arches)
        {
            over.Add(new(_beam, _under, Fill.Post));
            return;
        }
        float left = posts.At[before], right = posts.At[before + 1], wide = MathF.Max(1, right - left - 1);
        over.Add(new(_beam - Drop(Math.Clamp((2 * along - left - right) / wide, -1, 1), wide), _under, Fill.House));
    }

    /// <summary>The plot's wall goes up to the roof, and over its gates it is closed again.</summary>
    private PlotColumnEntry Raised((int X, int Z) key, PlotColumnEntry col)
    {
        if (col.Part == PlotPart.Post) return col with { PartTop = Math.Max(col.PartTop, _padY + _cap + 1) };
        int has = 0, from;
        if (col.InGate)
        {
            from = _beam + 1;
            if (_walk.Arches)
            {
                var gate = _gates.MinBy(g => MathF.Abs((key.X - g.X) * g.Uz - (key.Z - g.Z) * g.Ux) * 4 + MathF.Abs((key.X - g.X) * g.Ux + (key.Z - g.Z) * g.Uz));
                var wide = 2 * MathF.Floor(gate.Half + 0.01f) + 1;
                from -= Drop(Math.Clamp(2 * ((key.X - gate.X) * gate.Ux + (key.Z - gate.Z) * gate.Uz) / wide, -1, 1), wide);
            }
        }
        else
        {
            foreach (var b in _profile.PerimeterBoxes)
                if (!b.IsFluidOrAir && PlotProfile.Owns(b, col.SignedEdgeDistCells, col.Shift)) has = Math.Max(has, b.MaxY - 1);
            from = has + 1;
        }
        if (from > _cap) return col;
        return col with
        {
            PartTop = _padY + has,
            Over = from < _cap ? [new(from, _cap - 1, Fill.None), new(_cap, _cap, Fill.Ridge)] : [new(_cap, _cap, Fill.Ridge)],
            Roof = PlotColumnEntry.WalkRoof,
        };
    }

    /// <summary>On about every third cell of the beams, always the same ones.</summary>
    internal static bool HasLeaves(int x, int z)
    {
        var n = unchecked((uint)(x * 374761393 + z * 668265263));
        n = unchecked((n ^ (n >> 13)) * 1274126177);
        return (n ^ (n >> 16)) % 3 == 0;
    }
}
