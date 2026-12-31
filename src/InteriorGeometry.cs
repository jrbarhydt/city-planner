namespace CityPlanner;

/// <summary>A place in a plot, in cells of <see cref="InteriorPlan"/>.</summary>
internal readonly record struct FloorBox(int X, int Z, int Width, int Depth)
{
    public bool Meets(FloorBox o) => X < o.X + o.Width && o.X < X + Width && Z < o.Z + o.Depth && o.Z < Z + Depth;
}

/// <summary>Something that stands over the floor, with air under it or beside it: from which cell to which, where the top one of the floor
/// is 0, and of what.</summary>
public readonly record struct OverPart(int From, int To, Fill Fill);

/// <summary>An interior as it comes out on one plot: what each cell is made into, and what found no room there.</summary>
internal sealed class InteriorPlan(int x0, int z0, int width, int depth)
{
    /// <summary>The cell of the world that the first one here is.</summary>
    public int X0 => x0;
    public int Z0 => z0;
    public int Width => width;
    public int Depth => depth;

    /// <summary>None: not a part of the interior.</summary>
    public readonly Fill[] Fills = new Fill[width * depth];
    /// <summary>Which piece it is of, from 1. 0: the floor.</summary>
    public readonly byte[] Pieces = new byte[width * depth];
    /// <summary>How many cells it stands above the floor.</summary>
    public readonly byte[] Up = new byte[width * depth];
    /// <summary>How high the ground is, in cells. The floor is at 1.</summary>
    public readonly float[] Surface = new float[width * depth];
    /// <summary>The water ends below this cell, where the top one of the floor is 0. Also at the dry shore of a pond.</summary>
    public readonly int[] Level = new int[width * depth];
    /// <summary>It has to be closed down to this cell, or water would run out under it.</summary>
    public readonly int[] Low = new int[width * depth];
    /// <summary>What stands over it: posts, walls and roofs. The highest part comes last.</summary>
    public readonly OverPart[]?[] Over = new OverPart[width * depth][];
    /// <summary>Which roof or pergola is over it, from 1.</summary>
    public readonly byte[] Roof = new byte[width * depth];

    /// <summary>What was left out, and why. The piece counts from 0, and -1 is all of it.</summary>
    public readonly List<(int Piece, string Text)> Notes = [];
    /// <summary>Where the pieces lie that have a place of their own.</summary>
    public readonly List<(int Piece, FloorBox Box)> Boxes = [];

    public float MiddleX, MiddleZ;

    public int At(int x, int z) => x < x0 || z < z0 || x >= x0 + width || z >= z0 + depth ? -1 : (z - z0) * width + x - x0;

    /// <summary>The highest solid cell, where the top one of the floor is 0.</summary>
    public int Top(int i) => PondGeometry.TopCell(Surface[i]) + Up[i];

    public bool IsWet(int i) => Fills[i] == Fill.Water && Top(i) + 1 < Level[i];
}

/// <summary>
/// Lays the pieces of an interior out on a plot of any shape and size. A piece is a rule, such as "as far from the edge as
/// that", so the same interior fits every plot. Later pieces lie over earlier ones, and what has no room is left out and noted.
/// </summary>
internal sealed partial class InteriorGeometry
{
    private const int NoWater = int.MinValue;
    private const int FewestCells = 12; // of beds, for it to be worth it
    private const int ShortestRow = 4;

    /// <summary>How wide the shore of a pond is, and how deep water is that is only a ditch.</summary>
    private const int NaturalShore = 8, GardenShore = 4, DitchDepth = 2;

    private enum Side : byte { Top, Bottom, Left, Right }

    /// <param name="Mid">Its middle along its side.</param>
    /// <param name="X">The first cell of the interior behind it.</param>
    private readonly record struct Entry(Side Side, float Mid, int X, int Z, bool Slanted, PlotGeometry.GateSpot Spot, float InX, float InZ)
    {
        public bool Upright => Side is Side.Top or Side.Bottom;
    }

    private readonly InteriorPlan _plan;
    private readonly InteriorLayout _layout;
    private readonly int _w, _h;
    private readonly bool[] _free;  // a part of the interior that isn't built on
    private readonly bool[] _taken; // stairs and posts: nothing goes there, but they are no edge either
    private readonly int[] _count;  // the cells that a piece got
    private int[] _near = [];       // steps from the edge of the interior, 0 for the cells along it
    private int[] _fromEdge = [];   // the same without going by the building sites
    private readonly bool[] _ringed; // under a ring path, which nothing in the middle may cut
    private readonly int[]? _fromSides; // the same where the plot has slanted sides
    private readonly float _frame;  // how far the parts at the plot's edge come in
    private float _cx, _cz;         // the middle, where a cell is from its number to the next one
    private int _deep, _room;       // the steps to the middle, and how much room that makes
    private FloorBox _bounds;
    private readonly List<Entry> _gates = [];

    private InteriorGeometry(Dictionary<(int X, int Z), PlotColumnEntry> cols, int plotIndex, PlotShape shape, PlotProfile profile)
    {
        _layout = profile.Layout!;
        var pts = shape.Points;
        int minX = pts.Min(p => p.CellX), maxX = pts.Max(p => p.CellX), minZ = pts.Min(p => p.CellZ), maxZ = pts.Max(p => p.CellZ);
        // One more on each side, so that every cell of the plot has neighbors.
        _plan = new InteriorPlan(minX - 1, minZ - 1, _w = maxX - minX + 3, _h = maxZ - minZ + 3);
        var n = _w * _h;
        (_free, _taken, _ringed, _covered, _count) = (new bool[n], new bool[n], new bool[n], new bool[n], new int[_layout.Pieces.Count]);
        _frame = MathF.Max(0f, -profile.MinInnerCells);
        for (var i = 0; i < pts.Count; i++)
            if (pts[i] is var a && pts[(i + 1) % pts.Count] is var b && a.CellX != b.CellX && a.CellZ != b.CellZ) _fromSides = new int[n];
        for (var i = 0; i < n; i++)
        {
            int x = i % _w + minX - 1, z = i / _w + minZ - 1;
            var own = cols.TryGetValue((x, z), out var col) && col.PlotIndex == plotIndex && col.InsidePlot;
            if (!own && !PlotGeometry.PointInPolygon(x, z, pts)) continue;
            var inside = own ? -col.SignedEdgeDistCells : PlotGeometry.NearestEdge(x, z, pts).Dist;
            if (profile.TryClassifyPerimeterPreview(-inside, false, out _)) continue;
            _free[i] = true;
            _taken[i] = !own || col is not { Part: PlotPart.None, Zone: RoadZone.PlotPad };
            _plan.Fills[i] = _layout.Floor;
            if (_fromSides is not null) _fromSides[i] = Math.Max(0, (int)MathF.Ceiling(inside - _frame - 0.01f) - 1);
        }
        Array.Fill(_plan.Surface, 1f);
        Array.Fill(_plan.Level, NoWater);
    }

    /// <summary>Works out what lies in a plot, and puts it into its columns.</summary>
    public static InteriorPlan? Lay(Dictionary<(int X, int Z), PlotColumnEntry> cols, int plotIndex, PlotShape shape, PlotProfile profile)
    {
        if (profile.Layout is not { Pieces.Count: > 0 }) return null;
        var made = new InteriorGeometry(cols, plotIndex, shape, profile);
        made.Build(shape, profile);
        made.Settle();
        made.Write(cols);
        return made._plan;
    }

    // ---- measuring ----

    /// <summary>Steps to the nearest of these cells, where a corner is one step too.</summary>
    private int[] Steps(Func<int, bool> from)
    {
        var steps = new int[_w * _h];
        var row = new Queue<int>();
        for (var i = 0; i < steps.Length; i++)
        {
            steps[i] = int.MaxValue;
            if (!from(i)) continue;
            steps[i] = 0;
            row.Enqueue(i);
        }
        while (row.TryDequeue(out var i))
        {
            int x = i % _w, z = i / _w;
            for (var dz = -1; dz <= 1; dz++)
                for (var dx = -1; dx <= 1; dx++)
                {
                    if (x + dx < 0 || z + dz < 0 || x + dx >= _w || z + dz >= _h) continue;
                    var to = i + dz * _w + dx;
                    if (steps[to] != int.MaxValue) continue;
                    steps[to] = steps[i] + 1;
                    row.Enqueue(to);
                }
        }
        return steps;
    }

    private IEnumerable<int> Around(int i)
    {
        int x = i % _w, z = i / _w;
        for (var dz = -1; dz <= 1; dz++)
            for (var dx = -1; dx <= 1; dx++)
                if ((dx | dz) != 0 && x + dx >= 0 && z + dz >= 0 && x + dx < _w && z + dz < _h) yield return i + dz * _w + dx;
    }

    /// <returns>False: there is no room for anything.</returns>
    private bool Measure()
    {
        if (_fromSides is null)
        {
            _near = Steps(i => !_free[i]);
        }
        else
        {
            // In straight steps a path along a slanted side would come out too wide.
            _near = Steps(i => !_free[i] && _plan.Fills[i] != Fill.None);
            for (var i = 0; i < _near.Length; i++) _near[i] = Math.Min(_near[i], _free[i] ? _fromSides[i] + 1 : 0);
        }
        _deep = -1;
        int x0 = _w, x1 = -1, z0 = _h, z1 = -1;
        for (var i = 0; i < _near.Length; i++)
        {
            _near[i]--;
            if (!_free[i]) continue;
            _deep = Math.Max(_deep, _near[i]);
            (x0, x1, z0, z1) = (Math.Min(x0, i % _w), Math.Max(x1, i % _w), Math.Min(z0, i / _w), Math.Max(z1, i / _w));
        }
        if (_deep < 1) return false;
        _bounds = new FloorBox(x0, z0, x1 - x0 + 1, z1 - z0 + 1);
        _room = _deep * 2 + 1;

        // The middle of the plot, or where most room is if that isn't a good place.
        float mx = x0 + _bounds.Width / 2f, mz = z0 + _bounds.Depth / 2f;
        (_cx, _cz) = (mx, mz);
        var middle = (int)mz * _w + (int)mx;
        if (!_free[middle] || _near[middle] < _deep * 0.8f)
        {
            float sx = 0, sz = 0, best = float.MaxValue;
            var roomy = new List<int>();
            for (var i = 0; i < _near.Length; i++)
                if (_free[i] && _near[i] >= _deep - 1) roomy.Add(i);
            foreach (var i in roomy) (sx, sz) = (sx + i % _w + 0.5f, sz + i / _w + 0.5f);
            (sx, sz) = (sx / roomy.Count, sz / roomy.Count);
            foreach (var i in roomy)
            {
                float x = i % _w + 0.5f, z = i / _w + 0.5f, away = float.Hypot(x - sx, z - sz);
                if (away < best - 1e-4f) (best, _cx, _cz) = (away, x, z);
            }
            _cx = MathF.Abs(_cx - mx) <= 1 ? mx : MathF.Round(_cx);
            _cz = MathF.Abs(_cz - mz) <= 1 ? mz : MathF.Round(_cz);
        }
        (_plan.MiddleX, _plan.MiddleZ) = (_cx, _cz);
        return true;
    }

    /// <summary>One more if it couldn't lie right in the middle otherwise.</summary>
    private static int Even(int width, float middle) => (width + (int)MathF.Round(middle * 2)) % 2 == 0 ? width : width + 1;

    private static bool IsInStrip(int at, float middle, int width) => (int)MathF.Round(middle - width / 2f) is var lo && at >= lo && at < lo + width;

    /// <summary>The place for a box: on free ground, as near as that gets to where it should be. Four for the corners.</summary>
    private List<FloorBox> Spots(int w, int h, PiecePlace place, int fromEdge)
    {
        var sum = new int[(_w + 1) * (_h + 1)];
        for (var z = 0; z < _h; z++)
            for (var x = 0; x < _w; x++)
                sum[(z + 1) * (_w + 1) + x + 1] = sum[z * (_w + 1) + x + 1] + sum[(z + 1) * (_w + 1) + x] - sum[z * (_w + 1) + x]
                    + (z * _w + x is var i && _free[i] && !_taken[i] && !_ringed[i] && _near[i] >= fromEdge ? 1 : 0);
        const float far = 1e4f;
        (float X, float Z, float ByX, float ByZ)[] goals = place switch
        {
            PiecePlace.Top => [(_cx, far, 1, 4)],
            PiecePlace.Bottom => [(_cx, -far, 1, 4)],
            PiecePlace.Left => [(-far, _cz, 4, 1)],
            PiecePlace.Right => [(far, _cz, 4, 1)],
            PiecePlace.Corners => [(-far, far, 1, 1), (far, far, 1, 1), (-far, -far, 1, 1), (far, -far, 1, 1)],
            _ => [(_cx, _cz, 1, 1)],
        };
        var found = new List<FloorBox>();
        foreach (var goal in goals)
        {
            FloorBox? best = null;
            var least = float.MaxValue;
            for (var z = 0; z + h <= _h; z++)
                for (var x = 0; x + w <= _w; x++)
                {
                    if (sum[(z + h) * (_w + 1) + x + w] - sum[z * (_w + 1) + x + w] - sum[(z + h) * (_w + 1) + x] + sum[z * (_w + 1) + x] != w * h) continue;
                    var away = goal.ByX * MathF.Abs(x + w / 2f - goal.X) + goal.ByZ * MathF.Abs(z + h / 2f - goal.Z);
                    if (away < least) (least, best) = (away, new FloorBox(x, z, w, h));
                }
            if (best is { } b && !found.Exists(b.Meets)) found.Add(b);
        }
        return found;
    }

    /// <summary>The places for a piece that gets its size from the plot: longer the way the plot is longer, and a little smaller when
    /// it just doesn't fit.</summary>
    /// <param name="smaller">So many cells less than it should have.</param>
    private List<FloorBox> Fitted(InteriorPiece p, int least, int most, float longest, int smaller = 0)
    {
        int sx = _bounds.Width, sz = _bounds.Depth, small = Math.Min(sx, sz);
        var room = p.Place == PiecePlace.Middle ? _room : Math.Min(_room, small);
        var size = Math.Clamp((int)MathF.Round(room * p[PieceNumber.Size] / 100f) - smaller, Math.Min(least, most), most);
        var longer = (int)MathF.Round(size * Math.Min(longest, Math.Max(sx, sz) / (float)small));
        int w = Even(sx >= sz ? longer : size, _cx), h = Even(sx >= sz ? size : longer, _cz);
        // Around walls in the middle there is a way for a person.
        var off = p.Place != PiecePlace.Middle ? p[PieceNumber.Edge] : IsInTheWay(p) ? 2 : 0;
        for (var tries = 0; tries < 12; tries++)
        {
            if (Spots(w, h, p.Place, off) is { Count: > 0 } found) return found;
            if (Math.Min(w, h) - 2 < least) break;
            (w, h) = (Math.Max(least, w - 2), Math.Max(least, h - 2));
        }
        return [];
    }

    // ---- laying the pieces ----

    private void Note(int piece, string text) => _plan.Notes.Add((piece, text));

    private static byte UpOf(Fill fill) => fill switch { Fill.Edging => 1, Fill.Wall or Fill.Stone => 2, Fill.Hedge => 3, _ => 0 };

    private void Put(int i, Fill fill, int piece, int up = -1, float surface = 1f, int level = NoWater)
    {
        if (!_free[i] || _taken[i]) return;
        if (fill == Fill.Water && level == NoWater)
        {
            // A ditch, filled to the brim. Beside the edge of the plot or its stairs the water would run out.
            foreach (var j in Around(i))
                if (!_free[j] || _taken[j]) return;
            (surface, level) = (1 - DitchDepth, 1);
        }
        _ringed[i] = _layout.Pieces[piece].Kind == PieceKind.Ring;
        _plan.Fills[i] = fill;
        _plan.Pieces[i] = (byte)(piece + 1);
        _plan.Up[i] = up < 0 ? UpOf(fill) : (byte)up;
        _plan.Surface[i] = surface;
        _plan.Level[i] = level;
        _count[piece]++;
    }

    private bool IsOpen(int i) => _free[i] && !_taken[i] && _plan.Pieces[i] == 0;

    private void Build(PlotShape shape, PlotProfile profile)
    {
        if (!Measure())
        {
            Note(-1, "The edge leaves no room inside");
            return;
        }
        var pieces = _layout.Pieces;
        _fromEdge = _near;
        // Everything else goes around the building sites.
        var sites = false;
        for (var k = 0; k < pieces.Count; k++)
            if (pieces[k] is { Kind: PieceKind.Site, Hidden: false } site) sites |= Site(k, site);
        if (sites && !Measure())
        {
            Note(-1, "The building site leaves no room for more");
            return;
        }
        FindGates(shape, profile);
        PlanRoofs();
        for (var k = 0; k < pieces.Count; k++)
        {
            var p = pieces[k];
            if (p.Hidden || p.IsOverhead || p.Kind == PieceKind.Site) continue;
            var before = _plan.Notes.Count;
            switch (p.Kind)
            {
                case PieceKind.Gates: Gates(k, p); break;
                case PieceKind.Cross: Cross(k, p); break;
                case PieceKind.Ring or PieceKind.Border: Band(k, p); break;
                case PieceKind.Corners: Corners(k, p); break;
                case PieceKind.Beds or PieceKind.Rows: Beds(k, p); break;
                case PieceKind.Graves: Graves(k, p); break;
                case PieceKind.Edging: Edging(k, p); break;
                case PieceKind.Plaza: Plaza(k, p); break;
                case PieceKind.Planter: Planter(k, p); break;
                case PieceKind.Water: Water(k, p); break;
            }
            if (_count[k] == 0 && _plan.Notes.Count == before) Note(k, "no place for it");
        }
        Overhead();
    }

    private bool Site(int k, InteriorPiece p)
    {
        const int least = 6;
        var beside = p.Place is PiecePlace.Left or PiecePlace.Right;
        var middle = p.Place is PiecePlace.Middle or PiecePlace.Corners;
        for (var size = p[PieceNumber.Size]; size >= 10; size -= 5)
        {
            // Along the side that it is at, it is a little longer.
            float part = size / 100f, along = middle ? part : MathF.Min(0.9f, part + 0.15f);
            var w = Even(Math.Max(least, (int)MathF.Round(_bounds.Width * (beside ? part : along))), _cx);
            var h = Even(Math.Max(least, (int)MathF.Round(_bounds.Depth * (beside ? along : part))), _cz);
            var spots = Spots(w, h, p.Place, p.Place == PiecePlace.Middle ? 0 : p[PieceNumber.Edge]);
            if (spots.Count == 0) continue;
            foreach (var box in spots)
            {
                _plan.Boxes.Add((k, box));
                foreach (var i in In(box)) Put(i, p.Fill, k);
                foreach (var i in In(box)) _free[i] = false;
            }
            return true;
        }
        Note(k, $"needs {least * 0.5f:0.#} x {least * 0.5f:0.#} m");
        return false;
    }

    private IEnumerable<int> In(FloorBox box)
    {
        for (var z = box.Z; z < box.Z + box.Depth; z++)
            for (var x = box.X; x < box.X + box.Width; x++) yield return z * _w + x;
    }

    private void FindGates(PlotShape shape, PlotProfile profile)
    {
        foreach (var spot in PlotGeometry.GateSpots(shape, profile))
        {
            float inX = -spot.Uz, inZ = spot.Ux;
            if (!PlotGeometry.PointInPolygon(spot.X + inX, spot.Z + inZ, shape.Points)) (inX, inZ) = (-inX, -inZ);
            var side = MathF.Abs(inX) > MathF.Abs(inZ) ? inX > 0 ? Side.Left : Side.Right : inZ > 0 ? Side.Bottom : Side.Top;
            if (LeadsIn(spot) || profile.Walk is null || WalkGeometry.WayIn(shape, profile, spot) is not var (wx, wz)) continue;
            LeadsIn(spot with { X = wx - inX * _frame, Z = wz - inZ * _frame });

            bool LeadsIn(PlotGeometry.GateSpot at)
            {
                float x = at.X - _plan.X0, z = at.Z - _plan.Z0;
                for (var deep = 0f; deep <= _frame + 3; deep++)
                {
                    int cx = (int)MathF.Round(x + inX * deep), cz = (int)MathF.Round(z + inZ * deep);
                    if (cx < 0 || cz < 0 || cx >= _w || cz >= _h || !_free[cz * _w + cx]) continue;
                    _gates.Add(new Entry(side, side is Side.Top or Side.Bottom ? x + 0.5f : z + 0.5f, cx, cz, MathF.Min(MathF.Abs(inX), MathF.Abs(inZ)) > 0.1f, at, inX, inZ));
                    return true;
                }
                return false;
            }
        }
    }

    /// <summary>Where the paths lead: to the middle, or to the front of the house if there is one. A covered building at a side is one too.</summary>
    private (float X, float Z) Goal(int w)
    {
        var sites = _plan.Boxes.FindAll(b => _layout.Pieces[b.Piece].Kind == PieceKind.Site);
        if (sites.Count == 0)
            sites = [.. _roofs.Where(r => _layout.Pieces[r.Key].Place is not (PiecePlace.Middle or PiecePlace.Corners)).SelectMany(r => r.Value.Select(b => (r.Key, b)))];
        if (sites is not [var (piece, box)]) return (_cx, _cz);
        Side? front = null;
        var most = 0;
        foreach (var side in (ReadOnlySpan<Side>)[Side.Bottom, Side.Top, Side.Left, Side.Right])
        {
            var at = side switch
            {
                Side.Bottom => (box.Z - 1) * _w + box.X + box.Width / 2,
                Side.Top => (box.Z + box.Depth) * _w + box.X + box.Width / 2,
                Side.Left => (box.Z + box.Depth / 2) * _w + box.X - 1,
                _ => (box.Z + box.Depth / 2) * _w + box.X + box.Width,
            };
            var by = side switch { Side.Bottom => -_w, Side.Top => _w, Side.Left => -1, _ => 1 };
            var far = 0;
            while (_free[at + by * far]) far++;
            var usual = side == _layout.Pieces[piece].Place switch { PiecePlace.Bottom => Side.Top, PiecePlace.Left => Side.Right, PiecePlace.Right => Side.Left, _ => Side.Bottom };
            if (usual && far >= w + 2) far = int.MaxValue;
            // With little room before it, a path goes right in under a roof.
            else if (usual && _layout.Pieces[piece].Kind != PieceKind.Site) return (box.X + box.Width / 2f, box.Z + box.Depth / 2f);
            if (far >= w && far > most) (front, most) = (side, far);
        }
        float x = box.X + box.Width / 2f, z = box.Z + box.Depth / 2f;
        return front switch
        {
            Side.Bottom => (x, box.Z - w / 2f),
            Side.Top => (x, box.Z + box.Depth + w / 2f),
            Side.Left => (box.X - w / 2f, z),
            Side.Right => (box.X + box.Width + w / 2f, z),
            _ => (_cx, _cz),
        };
    }

    private void Gates(int k, InteriorPiece p)
    {
        var w = p[PieceNumber.Width];
        if (w > _room - 2) Note(k, "too wide here");
        else if (_gates.Count == 0) Note(k, "the plot has no gate");
        else foreach (var gate in _gates) PathFrom(gate, Goal(w), w, p.Fill, k);
    }

    /// <summary>From the gate straight in, and then to the side. Where something is in the way, around that.</summary>
    private void PathFrom(Entry gate, (float X, float Z) goal, int w, Fill fill, int k)
    {
        var way = new List<int>();
        var blocked = false;
        if (gate.Slanted)
        {
            float gx = gate.Spot.X - _plan.X0 + 0.5f, gz = gate.Spot.Z - _plan.Z0 + 0.5f, dx = goal.X - gx, dz = goal.Z - gz, length = dx * dx + dz * dz;
            for (var i = 0; i < _free.Length; i++)
            {
                float x = i % _w + 0.5f - gx, z = i / _w + 0.5f - gz, t = Math.Clamp((x * dx + z * dz) / length, 0f, 1f);
                if (float.Hypot(x - dx * t, z - dz * t) > w / 2f) continue;
                if (_free[i]) way.Add(i);
                else blocked |= t * MathF.Sqrt(length) > _frame + w;
            }
        }
        else
        {
            var upright = gate.Upright;
            float middle = upright ? goal.X : goal.Z, along = MathF.Abs(gate.Mid - middle) <= 1 ? middle : gate.Mid, across = upright ? goal.Z : goal.X;
            int wide = Even(w, along), turned = Even(w, across), start = upright ? gate.Z : gate.X;
            for (var i = 0; i < _free.Length; i++)
            {
                int a = upright ? i % _w : i / _w, b = upright ? i / _w : i % _w;
                var straight = IsInStrip(a, along, wide) && b >= MathF.Min(start, across - turned / 2f) && b < MathF.Max(start + 1, across + turned / 2f);
                var after = IsInStrip(b, across, turned) && a >= MathF.Min(along, middle) - wide / 2f && a < MathF.Max(along, middle) + wide / 2f;
                if (!straight && !after) continue;
                if (_free[i]) way.Add(i);
                else blocked = true;
            }
        }
        if (blocked && Around(gate, goal, w) is { } around) way = around;
        foreach (var i in way) Put(i, fill, k);
    }

    /// <summary>A way from the gate with as few turns as it takes. Null: there is none.</summary>
    private List<int>? Around(Entry gate, (float X, float Z) goal, int w)
    {
        int less = (w - 1) / 2, more = w / 2;
        var fits = new bool[_free.Length];
        for (var z = less; z < _h - more; z++)
            for (var x = less; x < _w - more; x++)
            {
                var all = true;
                for (var b = z - less; all && b <= z + more; b++)
                    for (var a = x - less; all && a <= x + more; a++) all = _free[b * _w + a];
                fits[z * _w + x] = all;
            }
        int Nearest(float x, float z, float within)
        {
            var (best, least) = (-1, within);
            for (var i = 0; i < fits.Length; i++)
                if (fits[i] && MathF.Abs(i % _w + 0.5f - x) + MathF.Abs(i / _w + 0.5f - z) is var away && away < least) (best, least) = (i, away);
            return best;
        }
        int to = Nearest(goal.X, goal.Z, w + 4), from = Nearest(gate.X + 0.5f, gate.Z + 0.5f, w + 4);
        if (to < 0 || from < 0) return null;

        var steps = new int[_free.Length];
        Array.Fill(steps, -1);
        steps[to] = 0;
        var row = new Queue<int>([to]);
        ReadOnlySpan<int> ways = [1, -1, _w, -_w];
        while (row.TryDequeue(out var i))
            foreach (var by in ways)
                if (fits[i + by] && steps[i + by] < 0)
                {
                    steps[i + by] = steps[i] + 1;
                    row.Enqueue(i + by);
                }
        if (steps[from] < 0) return null;

        var made = new HashSet<int>();
        void Stamp(int x, int z)
        {
            for (var b = z - less; b <= z + more; b++)
                for (var a = x - less; a <= x + more; a++)
                    if (a >= 0 && b >= 0 && a < _w && b < _h) made.Add(b * _w + a);
        }
        // From the gate to where it is wide enough, and on from there as straight as it goes.
        int far = Math.Max(1, Math.Max(Math.Abs(from % _w - gate.X), Math.Abs(from / _w - gate.Z)));
        for (var s = 0; s < far; s++) Stamp(gate.X + (from % _w - gate.X) * s / far, gate.Z + (from / _w - gate.Z) * s / far);
        var last = MathF.Abs(gate.InX) > MathF.Abs(gate.InZ) ? MathF.Sign(gate.InX) : MathF.Sign(gate.InZ) * _w;
        for (var i = from; ; i += last)
        {
            Stamp(i % _w, i / _w);
            if (steps[i] == 0) return [.. made];
            if (steps[i + last] == steps[i] - 1) continue;
            foreach (var by in ways)
                if (steps[i + by] == steps[i] - 1) last = by;
        }
    }

    private void Cross(int k, InteriorPiece p)
    {
        var w = p[PieceNumber.Width];
        if (w > _room / 3)
        {
            Note(k, "too wide here");
            return;
        }
        // On a side with a gate the path to that is the arm. Water can run along it.
        var led = _layout.Pieces.Exists(o => o is { Kind: PieceKind.Gates, Hidden: false } && o[PieceNumber.Width] <= _room - 2)
            ? _gates.FindAll(g => p.Fill != Fill.Water || MathF.Abs(g.Mid - (g.Upright ? _cx : _cz)) > 1).ConvertAll(g => g.Side) : [];
        int wx = Even(w, _cx), wz = Even(w, _cz);
        for (var i = 0; i < _free.Length; i++)
        {
            int x = i % _w, z = i / _w;
            if ((IsInStrip(x, _cx, wx) && !led.Contains(z + 0.5f < _cz ? Side.Bottom : Side.Top)) ||
                (IsInStrip(z, _cz, wz) && !led.Contains(x + 0.5f < _cx ? Side.Left : Side.Right)))
                if (p.Fill != Fill.Water || !IsBehindGate(i, 2)) Put(i, p.Fill, k);
        }
        _count[k] += led.Count;
    }

    private void Band(int k, InteriorPiece p)
    {
        int from = p[PieceNumber.Edge], to = from + p[PieceNumber.Width];
        // A border is along the edge of the plot, but a path goes around the house too.
        var steps = p.Kind == PieceKind.Border ? _fromEdge : _near;
        if (to > _deep - (p.Kind == PieceKind.Ring ? 1 : 0))
        {
            Note(k, "no room");
            return;
        }
        if (p.Fill == Fill.Water && from == 0) (from, to) = (1, to + 1);
        var closed = p.Fill is Fill.Hedge or Fill.Wall or Fill.Water;
        for (var i = 0; i < _free.Length; i++)
            if (_free[i] && steps[i] >= from && steps[i] < to && !(closed && IsBehindGate(i, to))) Put(i, p.Fill, k);
    }

    /// <summary>Right behind a gate, where nothing may be in the way.</summary>
    private bool IsBehindGate(int i, int deep)
    {
        foreach (var gate in _gates)
        {
            float dx = i % _w + _plan.X0 - gate.Spot.X, dz = i / _w + _plan.Z0 - gate.Spot.Z;
            if (MathF.Abs(dx * gate.Spot.Ux + dz * gate.Spot.Uz) <= gate.Spot.Half + 0.01f && dx * gate.InX + dz * gate.InZ is var inside && inside >= 0 && inside <= _frame + deep + 1) return true;
        }
        return false;
    }

    private void Corners(int k, InteriorPiece p)
    {
        int size = p[PieceNumber.Width], off = p[PieceNumber.Edge];
        if ((off + size) * 2 + 3 > _room)
        {
            Note(k, "no room");
            return;
        }
        if (_fromSides is not null)
        {
            foreach (var box in Spots(size, size, PiecePlace.Corners, off))
                foreach (var i in In(box))
                    if (IsOpen(i)) Put(i, p.Fill, k);
            return;
        }
        // How far it is to the edge each way.
        int Run(int i, int by)
        {
            var far = 0;
            while (far <= off + size && _free[i + by * (far + 1)]) far++;
            return far;
        }
        var hit = new List<int>();
        for (var i = 0; i < _free.Length; i++)
        {
            if (!IsOpen(i)) continue;
            int a = Math.Min(Run(i, -1), Run(i, 1)), b = Math.Min(Run(i, -_w), Run(i, _w));
            if (a >= off && a < off + size && b >= off && b < off + size) hit.Add(i);
        }
        foreach (var i in hit) Put(i, p.Fill, k);
    }

    private void Beds(int k, InteriorPiece p)
    {
        var steps = Steps(i => !IsOpen(i) || _covered[i]);
        int wide = p[PieceNumber.Width], gap = p[PieceNumber.Gap], off = p[PieceNumber.Edge];
        var hit = new List<int>();
        for (var i = 0; i < _free.Length; i++)
            if (IsOpen(i) && !_covered[i] && steps[i] > off) hit.Add(i);
        if (p.Kind == PieceKind.Rows) hit = InRows(hit, wide, gap);
        if (hit.Count < FewestCells) Note(k, "no room");
        else foreach (var i in hit) Put(i, p.Fill, k);
    }

    /// <summary>What of these cells lies in rows, across the longer side and the same to both sides of the middle. Only as wide as they
    /// should be, and none that is just a spot.</summary>
    private List<int> InRows(List<int> cells, int wide, int gap)
    {
        var across = _bounds.Width >= _bounds.Depth;
        var middle = across ? _cx : _cz;
        int by = across ? 1 : _w, on = across ? _w : 1;
        var room = new bool[_free.Length];
        foreach (var i in cells) room[i] = true;
        var whole = new bool[_free.Length];
        foreach (var i in cells)
        {
            var from = (across ? i % _w : i / _w) + 0.5f - middle;
            var place = (int)MathF.Abs(from) % (wide + gap) - gap;
            if (place < 0) continue;
            var step = from < 0 ? -by : by;
            whole[i] = true;
            for (var n = 0; n < wide; n++)
            {
                var j = i + (n - place) * step;
                whole[i] &= j >= 0 && j < room.Length && room[j];
            }
        }
        return cells.FindAll(i =>
        {
            if (!whole[i]) return false;
            var length = 1;
            for (var j = i - on; whole[j]; j -= on) length++;
            for (var j = i + on; whole[j]; j += on) length++;
            return length >= ShortestRow;
        });
    }

    private void Graves(int k, InteriorPiece p)
    {
        const int wide = 2, deep = 5; // room for a person, and the stone
        var steps = Steps(i => !IsOpen(i) || _covered[i]);
        var fits = new bool[_w * _h];
        for (var z = 0; z + deep <= _h; z++)
            for (var x = 0; x + wide <= _w; x++)
            {
                var all = true;
                foreach (var i in In(new FloorBox(x, z, wide, deep))) all &= IsOpen(i) && !_covered[i] && steps[i] > p[PieceNumber.Edge];
                fits[z * _w + x] = all;
            }
        // The rows go out from the middle to both sides, and start where the most graves find room. Of several such places the one between them.
        var best = 0;
        var starts = new List<(int[] X, int[] Z, int AtX, int AtZ)>();
        var across = Rows(_cx, wide, p[PieceNumber.Gap], _w);
        foreach (var (z, atZ) in Rows(_cz, deep, p[PieceNumber.Row], _h))
            foreach (var (x, atX) in across)
            {
                var count = 0;
                foreach (var oz in z)
                    foreach (var ox in x)
                        if (fits[oz * _w + ox]) count++;
                if (count == 0 || count < best) continue;
                if (count > best) starts.Clear();
                best = count;
                starts.Add((x, z, atX, atZ));
            }
        if (best == 0)
        {
            Note(k, "no room");
            return;
        }
        double middleX = starts.Average(s => s.AtX), middleZ = starts.Average(s => s.AtZ);
        var chosen = starts.MinBy(s => Math.Abs(s.AtX - middleX) + Math.Abs(s.AtZ - middleZ));
        foreach (var z in chosen.Z)
            foreach (var x in chosen.X)
            {
                if (!fits[z * _w + x]) continue;
                _graves.Add(new(x, z, wide, deep));
                foreach (var i in In(_graves[^1])) Put(i, i / _w == z + deep - 1 ? Fill.Stone : p.Fill, k);
            }
    }

    /// <summary>The places of rows that lie the same on both sides of the middle: one set for each place that the first can have.</summary>
    private static List<(int[] Places, int First)> Rows(float middle, int size, int gap, int room)
    {
        var twice = (int)MathF.Round(middle * 2);
        List<int> firsts = [.. Enumerable.Range((twice + gap + 1) / 2, size + gap)];
        if ((twice - size) % 2 == 0) firsts.Insert(0, (twice - size) / 2);
        List<(int[], int)> made = [];
        foreach (var first in firsts)
        {
            var places = new HashSet<int>();
            for (var at = first; at + size <= room; at += size + gap) places.Add(at);
            for (var at = twice - size - first; at >= 0; at -= size + gap) places.Add(at);
            made.Add(([.. places.Where(at => at >= 0 && at + size <= room).Order()], first));
        }
        return made;
    }

    private void Edging(int k, InteriorPiece p)
    {
        bool IsBed(int i) => _plan.Pieces[i] != 0 && _plan.Up[i] == 0 && _plan.Fills[i] is Fill.Bed or Fill.Crop or Fill.Moss;
        bool IsRim(int i) => !IsBed(i - 1) || !IsBed(i + 1) || !IsBed(i - _w) || !IsBed(i + _w);
        var beds = false;
        var hit = new List<int>();
        for (var i = 0; i < _free.Length; i++)
        {
            if (!_free[i] || !IsBed(i)) continue;
            beds = true;
            // Of a narrow bed nothing would be left.
            if (IsRim(i) && Around(i).Any(j => _free[j] && IsBed(j) && !IsRim(j))) hit.Add(i);
        }
        if (hit.Count == 0) Note(k, beds ? "the beds are too narrow" : "there are no beds to go around");
        foreach (var i in hit) Put(i, p.Fill, k);
    }

    private void Plaza(int k, InteriorPiece p)
    {
        var size = (int)MathF.Round(_room * p[PieceNumber.Size] / 100f);
        int w = Even(size, _cx), h = Even(size, _cz);
        if (Math.Min(w, h) < 4)
        {
            Note(k, "needs 2 m");
            return;
        }
        var box = new FloorBox((int)MathF.Round(_cx - w / 2f), (int)MathF.Round(_cz - h / 2f), w, h);
        _plan.Boxes.Add((k, box));
        foreach (var i in In(box))
            if (!p.Round || IsInEllipse(i, box)) Put(i, p.Fill, k);
    }

    private bool IsInEllipse(int i, FloorBox box)
    {
        float a = (i % _w + 0.5f - box.X) / box.Width * 2 - 1, b = (i / _w + 0.5f - box.Z) / box.Depth * 2 - 1;
        return a * a + b * b < 1;
    }

    private void Planter(int k, InteriorPiece p)
    {
        var spots = Fitted(p, 4, 24, 1);
        if (spots.Count == 0) Note(k, "needs 2 m");
        foreach (var box in spots)
        {
            _plan.Boxes.Add((k, box));
            foreach (var i in In(box))
            {
                int x = i % _w - box.X, z = i / _w - box.Z;
                var rim = Math.Min(Math.Min(x, z), Math.Min(box.Width - 1 - x, box.Depth - 1 - z)) == 0;
                Put(i, rim ? Fill.Edging : p.Fill, k, Math.Max(1, (int)UpOf(rim ? Fill.Edging : p.Fill)));
            }
        }
    }

    // ---- water ----

    private void Water(int k, InteriorPiece p)
    {
        var straight = p.Water is WaterKind.Pool or WaterKind.Basin;
        var around = p.Water is WaterKind.Garden or WaterKind.Pool ? p[PieceNumber.Around] : 0;
        var rim = p.Water == WaterKind.Natural ? 0 : 1 + around;
        var least = 2 * rim + p.Water switch { WaterKind.Natural => 9, WaterKind.Garden => 8, WaterKind.Pool => 4, _ => 2 };
        var spots = Fitted(p, least, p.Water == WaterKind.Basin ? Math.Max(least, 14) : 400, p.Water == WaterKind.Basin ? 1 : 1.8f);
        if (spots.Count == 0)
        {
            Note(k, $"needs {least * 0.5f:0.#} m");
            return;
        }
        var why = "";
        foreach (var box in spots)
        {
            if (MeetsWater(k, new FloorBox(box.X + rim - 2, box.Z + rim - 2, box.Width - 2 * rim + 4, box.Depth - 2 * rim + 4))) why = "too close to other water";
            else if (straight ? Pool(k, p, box, rim) : Pond(k, p, box, rim)) _plan.Boxes.Add((k, box));
            else if (why.Length == 0) why = "no room for water";
        }
        if (_count[k] == 0) Note(k, why);
    }

    private bool MeetsWater(int k, FloorBox box)
    {
        for (var z = Math.Max(0, box.Z); z < Math.Min(_h, box.Z + box.Depth); z++)
            for (var x = Math.Max(0, box.X); x < Math.Min(_w, box.X + box.Width); x++)
                if (_plan.Fills[z * _w + x] == Fill.Water && _plan.Pieces[z * _w + x] != k + 1) return true;
        return false;
    }

    /// <summary>With upright walls. A basin stands on the floor, and its water is half a metre below its edge.</summary>
    private bool Pool(int k, InteriorPiece p, FloorBox box, int rim)
    {
        var water = new FloorBox(box.X + rim, box.Z + rim, box.Width - 2 * rim, box.Depth - 2 * rim);
        var wet = new HashSet<int>(In(water).Where(i => !p.Round || IsInEllipse(i, water)));
        var steps = Steps(wet.Contains);
        var level = p.Water == WaterKind.Basin ? 2 : 0;
        foreach (var i in In(box))
        {
            if (steps[i] == 0) Put(i, Fill.Water, k, 0, level - p[PieceNumber.Depth], level);
            else if (steps[i] <= rim) Put(i, steps[i] > 1 ? Fill.Path : p.Water == WaterKind.Basin ? Fill.Wall : Fill.Edging, k, p.Water == WaterKind.Basin ? 2 : 0);
        }
        return true;
    }

    /// <summary>With the same bays and shore as a pond that is drawn by itself.</summary>
    private bool Pond(int k, InteriorPiece p, FloorBox box, int rim)
    {
        var pond = new PlotProfile(1, 1, 1, 1, true, true, -p[PieceNumber.Depth], 0, [], shoreCells: p.Water == WaterKind.Natural ? NaturalShore : GardenShore,
            uneven: p[PieceNumber.Uneven], interior: PlotProfile.Plain);
        // Its line runs along the outside of the box, and a cell's place is its middle.
        float x0 = box.X + _plan.X0 - 0.5f, z0 = box.Z + _plan.Z0 - 0.5f, x1 = x0 + box.Width, z1 = z0 + box.Depth;
        var shape = new PondGeometry.Shape([(x0, z0), (x1, z0), (x1, z1), (x0, z1)], pond, rim);
        const int level = 0;
        var made = new List<(int I, float Inside, float Height)>();
        foreach (var i in In(box))
        {
            var (inside, height) = shape.At(i % _w + _plan.X0, i / _w + _plan.Z0, 1f, level);
            made.Add((i, inside, height));
        }
        if (!made.Exists(c => c.Inside > 0 && PondGeometry.IsWet(c.Height, level))) return false;
        foreach (var (i, inside, height) in made)
        {
            if (inside > 0) Put(i, PondGeometry.IsWet(height, level) ? Fill.Water : Fill.Shore, k, 0, height, level);
            else if (rim > 0 && inside >= -1.01f) Put(i, Fill.Edging, k, 0);
            else if (inside >= -rim - 0.01f && rim > 1) Put(i, Fill.Bed, k, 0);
        }
        return true;
    }

    /// <summary>Makes all water stay where it is: no two waters of different heights beside each other, none higher than
    /// what is around it, and nothing open below its edge.</summary>
    private void Settle()
    {
        var (fills, level) = (_plan.Fills, _plan.Level);
        for (var i = 0; i < fills.Length; i++)
            if (fills[i] == Fill.Water && Around(i).Any(j => fills[j] == Fill.Water && level[j] != level[i] && _plan.Pieces[j] < _plan.Pieces[i]))
                (fills[i], _plan.Up[i], _plan.Surface[i], level[i]) = (Fill.Edging, 0, 1f, NoWater);

        for (var changed = true; changed;)
        {
            changed = false;
            var seen = new bool[fills.Length];
            for (var start = 0; start < fills.Length; start++)
            {
                if (seen[start] || !_plan.IsWet(start)) continue;
                var (all, lowest) = (new List<int> { start }, level[start]);
                seen[start] = true;
                for (var at = 0; at < all.Count; at++)
                    foreach (var j in Around(all[at]))
                    {
                        if (_plan.IsWet(j))
                        {
                            if (!seen[j]) all.Add(j);
                            seen[j] = true;
                        }
                        // Leaves don't hold water.
                        else lowest = Math.Min(lowest, (fills[j] == Fill.Hedge ? 0 : _plan.Top(j)) + 1);
                    }
                if (lowest == level[start]) continue;
                foreach (var i in all) level[i] = lowest;
                changed = true;
            }
        }

        for (var i = 0; i < fills.Length; i++)
        {
            var top = fills[i] is Fill.Water or Fill.Shore ? _plan.Top(i) : 0;
            var low = fills[i] is Fill.Water or Fill.Shore ? top - 1 : 0;
            if (fills[i] != Fill.None)
                foreach (var j in Around(i))
                    if (fills[j] == Fill.Water) low = Math.Min(low, _plan.Top(j));
            _plan.Low[i] = low;
        }
    }

    private void Write(Dictionary<(int X, int Z), PlotColumnEntry> cols)
    {
        for (var i = 0; i < _plan.Fills.Length; i++)
        {
            var fill = _plan.Fills[i];
            if (fill == Fill.None || _taken[i] || (_plan.Pieces[i] == 0 && _plan.Low[i] == 0 && _plan.Over[i] is null)) continue;
            var key = (i % _w + _plan.X0, i / _w + _plan.Z0);
            var col = cols[key];
            cols[key] = col with
            {
                SurfaceY = col.SurfaceY + _plan.Surface[i] - 1 + _plan.Up[i],
                Zone = _plan.Over[i] is { } over ? ZoneOver(over) : _plan.IsWet(i) ? RoadZone.Water : ZoneOf(fill),
                Part = PlotPart.Laid,
                PartTop = col.PadY + _plan.Top(i),
                Lay = fill,
                Piece = _plan.Pieces[i],
                Low = col.PadY + _plan.Low[i],
                Level = _plan.Level[i] == NoWater ? int.MinValue : col.PadY + _plan.Level[i],
                Over = _plan.Over[i],
                Roof = _plan.Roof[i],
            };
        }
    }

    /// <summary>The map shows what carries a roof darker than the roof itself.</summary>
    private static RoadZone ZoneOver(OverPart[] over) => over[0].Fill is Fill.Post or Fill.House ? RoadZone.Wall : RoadZone.Foundation;

    /// <summary>How the map shows what is planned.</summary>
    private static RoadZone ZoneOf(Fill fill) => fill switch
    {
        Fill.Path => RoadZone.Roadway,
        Fill.Tiles => RoadZone.Sidewalk,
        Fill.Bed or Fill.Crop or Fill.Moss or Fill.Hedge or Fill.Shore => RoadZone.Median,
        Fill.Edging => RoadZone.Curb,
        Fill.Wall or Fill.Stone or Fill.Post => RoadZone.Wall,
        Fill.Soil or Fill.Water => RoadZone.Foundation,
        _ => RoadZone.PlotPad,
    };
}
