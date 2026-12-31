namespace CityPlanner;

/// <summary>
/// The covered buildings and pergolas of an interior. They come last and stand over what is there. Only what would be in the way of a
/// wall or a post goes, and beds, rows and graves keep out from under a roof that has a place of its own.
/// </summary>
internal sealed partial class InteriorGeometry
{
    private const int LeastRoof = 6, LeastOver = 5; // cells to a side
    private const int BetweenRoofs = 3;             // so that the eaves leave some light between them
    private const int PergolaRoom = 5;              // the cells that are free under it
    private const int FewestPergola = 24;
    private const int DoorHeight = 5;

    private readonly bool[] _covered; // there will be a roof
    private readonly List<FloorBox> _graves = [];
    private readonly Dictionary<int, List<FloorBox>> _roofs = []; // by piece, from the start for those with a place of their own
    private readonly Dictionary<int, List<OverPart>> _parts = [];

    private static FloorBox Grown(FloorBox b, int by) => new(b.X - by, b.Z - by, b.Width + 2 * by, b.Depth + 2 * by);

    private static bool IsInTheWay(InteriorPiece p) => p is { Kind: PieceKind.Roof, Sides: not RoofSides.Posts };

    private static bool Touches(List<FloorBox> others, FloorBox b) => others.Exists(Grown(b, BetweenRoofs).Meets);

    /// <summary>Those that have room beside the roofs of other pieces, and beside each other.</summary>
    private List<FloorBox> Apart(List<FloorBox> boxes, int k)
    {
        var kept = new List<FloorBox>();
        foreach (var b in boxes)
            if (!_roofs.Any(r => r.Key != k && Touches(r.Value, b)) && !Touches(kept, b)) kept.Add(b);
        return kept;
    }

    /// <summary>The roofs that have a place of their own. If one has no room beside another, all of them get smaller first.</summary>
    private void PlanRoofs()
    {
        var own = new List<int>();
        for (var k = 0; k < _layout.Pieces.Count; k++)
            if (_layout.Pieces[k] is { Kind: PieceKind.Roof, Hidden: false } p && p[PieceNumber.Over] == 0) own.Add(k);
        var most = own.Count > 1 || own.Exists(k => _layout.Pieces[k].Place != PiecePlace.Middle) ? _room / 2 : 0;
        for (var smaller = 0; !Plan(smaller, isLast: false); smaller += 2)
        {
            if (smaller <= most) continue;
            Plan(0, isLast: true);
            break;
        }
        foreach (var box in _roofs.Values.SelectMany(b => b))
            foreach (var i in In(box)) _covered[i] = true;

        bool Plan(int smaller, bool isLast)
        {
            _roofs.Clear();
            foreach (var k in own)
            {
                var p = _layout.Pieces[k];
                var found = Fitted(p, LeastRoof, 60, 1.6f, smaller);
                var kept = Apart(found, k);
                if (kept.Count > 0) _roofs[k] = kept;
                if (kept.Count == found.Count && found.Count > 0) continue;
                if (found.Count > 0 && !isLast) return false;
                if (kept.Count == 0) Note(k, found.Count > 0 ? "no room beside the other roofs" : p.Place == PiecePlace.Middle && IsInTheWay(p) ? "needs 5 m" : "needs 3 m");
            }
            return true;
        }
    }

    private void Overhead()
    {
        var pieces = _layout.Pieces;
        for (var k = 0; k < pieces.Count; k++)
        {
            if (pieces[k] is not { Kind: PieceKind.Roof, Hidden: false } p) continue;
            if (p[PieceNumber.Over] > 0 && OverPiece(k, p) is { Count: > 0 } over) _roofs[k] = over;
            if (!_roofs.TryGetValue(k, out var boxes)) continue;
            var before = _count[k];
            foreach (var box in boxes)
                if (Building(k, p, box)) _plan.Boxes.Add((k, box));
            if (_count[k] == before) Note(k, "no room to walk in");
        }
        for (var k = 0; k < pieces.Count; k++)
            if (pieces[k] is { Kind: PieceKind.Pergola, Hidden: false } p) Pergola(k, p);
        foreach (var (i, parts) in _parts)
            if (parts.Count > 0) _plan.Over[i] = [.. parts.OrderBy(q => q.From)];
    }

    /// <summary>Around another piece, with as much room as there is. Where it lies in every corner, there is a roof over each.</summary>
    private List<FloorBox> OverPiece(int k, InteriorPiece p)
    {
        var over = p[PieceNumber.Over] - 1;
        var under = _layout.CanStandOver(p, over) ? _plan.Boxes.FindAll(b => b.Piece == over) : [];
        if (under.Count == 0)
        {
            Note(k, "what it stands over isn't here");
            return [];
        }
        // With less room around each where they would touch.
        List<FloorBox> boxes = [];
        for (var most = p[PieceNumber.Around]; most >= 0; most--)
        {
            var fewer = WithRoom(most);
            if (most < p[PieceNumber.Around] && fewer.Count < boxes.Count) break;
            boxes = fewer;
            if (!boxes.Where((b, i) => Touches(boxes[..i], b)).Any()) break;
        }
        var kept = Apart(boxes, k);
        if (kept.Count == 0) Note(k, boxes.Count > 0 ? "no room beside the other roofs" : "no room around it");
        return kept;

        List<FloorBox> WithRoom(int most)
        {
            var found = new List<FloorBox>();
            foreach (var (_, box) in under)
                for (var room = most; room >= 0; room--)
                {
                    var b = Grown(box, room);
                    if (Math.Min(b.Width, b.Depth) < LeastOver) break;
                    if (b.X < 1 || b.Z < 1 || b.X + b.Width >= _w || b.Z + b.Depth >= _h || !In(b).All(i => _free[i] && !_taken[i])) continue;
                    found.Add(b);
                    break;
                }
            return found;
        }
    }

    // ---- a covered building ----

    private void Stand(int i, int from, int to, Fill fill)
    {
        if (to < from) return;
        if (!_parts.TryGetValue(i, out var parts)) _parts[i] = parts = [];
        parts.Add(new(from, to, fill));
    }

    /// <summary>Where the posts of one side are: at both ends, and at even distances that are the same from both.</summary>
    private static bool[] PostsAlong(int length, int every)
    {
        var posts = new bool[length];
        var bays = Math.Max(1, (int)MathF.Round((length - 1) / (float)every));
        // Without a cell in the middle there is an opening, and not two posts side by side.
        float Off(int number) => MathF.Abs((length - 1) / (float)number - every);
        if (length % 2 == 0 && bays % 2 == 0) bays += Off(bays + 1) <= Off(bays - 1) ? 1 : -1;
        for (var n = 0; n <= bays / 2; n++)
        {
            var at = (int)MathF.Round(n * (length - 1) / (float)bays);
            posts[at] = posts[length - 1 - at] = true;
        }
        return posts;
    }

    /// <returns>False: nobody could walk in.</returns>
    private bool Building(int k, InteriorPiece p, FloorBox box)
    {
        // The way in is in the middle of a side.
        (int First, int Step, int Length, int Out) Line(Side side) => side switch
        {
            Side.Bottom => (box.Z * _w + box.X, 1, box.Width, -_w),
            Side.Top => ((box.Z + box.Depth - 1) * _w + box.X, 1, box.Width, _w),
            Side.Left => (box.Z * _w + box.X, _w, box.Depth, -1),
            _ => (box.Z * _w + box.X + box.Width - 1, _w, box.Depth, 1),
        };
        static int DoorWidth(int length) => (length >= 12 ? 4 : 2) + length % 2;
        IEnumerable<int> Before(Side side) // the cells outside, in front of the way in
        {
            var (first, step, length, outwards) = Line(side);
            for (var n = 0; n < DoorWidth(length); n++) yield return first + ((length - DoorWidth(length)) / 2 + n) * step + outwards;
        }
        ReadOnlySpan<Side> sides = [Side.Bottom, Side.Top, Side.Left, Side.Right];
        List<Side> led = [], open = [], free = [];
        foreach (var side in sides)
        {
            var before = Before(side).ToList();
            if (!before.TrueForAll(i => _free[i] && !_taken[i])) continue;
            free.Add(side);
            if (!before.TrueForAll(i => _plan.Fills[i] is not Fill.Water && _plan.Up[i] == 0)) continue;
            open.Add(side);
            if (before.Exists(i => _plan.Fills[i] is Fill.Path or Fill.Tiles && _plan.Pieces[i] != 0)) led.Add(side);
        }
        if (free.Count == 0) return false;

        // ---- what lies under it ----
        foreach (var grave in _graves.FindAll(box.Meets))
        {
            // One that a wall would cut goes as a whole.
            _graves.Remove(grave);
            foreach (var i in In(grave))
                if (_plan.Pieces[i] is var piece and > 0 && _layout.Pieces[piece - 1].Kind == PieceKind.Graves) Clean(i);
        }
        var ground = p.Fill == Fill.None ? _layout.Floor : p.Fill;
        foreach (var i in In(box))
        {
            _count[k]++;
            PieceKind? lies = _plan.Pieces[i] == 0 ? null : _layout.Pieces[_plan.Pieces[i] - 1].Kind;
            if ((p.Fill != Fill.None && lies is null or PieceKind.Beds or PieceKind.Rows or PieceKind.Edging) || _plan.Fills[i] == Fill.Hedge) Put(i, ground, k);
        }
        var doors = led.Count > 0 ? led : open.Count > 0 ? [open[0]] : [free[0]];
        if (open.Count == 0)
            foreach (var i in Before(doors[0])) Put(i, ground, k);

        // ---- its sides, up to the beam that the roof lies on ----
        var beam = p[PieceNumber.Height] + 1;
        foreach (var side in sides)
        {
            var (first, step, length, _) = Line(side);
            var posts = PostsAlong(length, p[PieceNumber.Every]);
            var door = doors.Contains(side) ? ((length - DoorWidth(length)) / 2, (length + DoorWidth(length)) / 2 - 1) : (length, -1);
            for (var n = door.Item1; n <= door.Item2; n++) posts[n] = false;
            for (var n = 0; n < length; n++)
            {
                // The corners belong to the sides in the south and the north.
                if (side is Side.Left or Side.Right && (n == 0 || n == length - 1)) continue;
                Upright(k, p, first + n * step, n, posts, n >= door.Item1 && n <= door.Item2, beam, ground);
            }
        }
        Cover(k, p, box, beam);
        return true;
    }

    /// <summary>One column of a side: a post, a piece of wall, or the beam with whatever is under it.</summary>
    private void Upright(int k, InteriorPiece p, int i, int n, bool[] posts, bool isDoor, int beam, Fill ground)
    {
        int before = n, after = n;
        while (!posts[before]) before--;
        while (!posts[after]) after++;
        int from = n - before - 1, wide = after - before - 1; // where in the opening, and how wide that is
        var isWall = p.Sides == RoofSides.Walls && !posts[n] && !isDoor;
        if (posts[n] || isWall)
        {
            // It stands on the bed of a pond, and in the place of a basin's wall.
            if (_plan.Fills[i] is Fill.Water or Fill.Shore) Put(i, Fill.Post, k, 0);
        }
        else if (isDoor && _plan.Up[i] > 0 && _layout.Pieces[_plan.Pieces[i] - 1].Kind is not (PieceKind.Water or PieceKind.Planter))
        {
            Put(i, ground, k);
        }
        if (posts[n])
        {
            Stand(i, 1, beam, Fill.Post);
            return;
        }
        if (p.Sides == RoofSides.Posts)
        {
            Stand(i, beam, beam, Fill.Post);
            return;
        }
        if (p.Sides == RoofSides.Arches)
        {
            // A person has room under it at its ends too.
            var rise = Math.Min(Math.Min(3f, wide / 2f), beam - 5);
            var u = (from + 0.5f) / wide * 2 - 1;
            Stand(i, beam - (int)MathF.Round(rise * (1 - MathF.Sqrt(MathF.Max(0, 1 - u * u)))), beam, Fill.House);
            return;
        }
        if (isDoor)
        {
            Stand(i, Math.Min(beam, DoorHeight + 1), beam, Fill.House);
            return;
        }
        // A window in the middle between two posts, a metre above the floor.
        var isWindow = beam >= 6 && Math.Min(from, wide - 1 - from) >= 1 && MathF.Abs(from + 0.5f - wide / 2f) < 2 && !IsBesideDoor();
        Stand(i, 1, isWindow ? 2 : beam, Fill.House);
        if (isWindow) Stand(i, Math.Min(beam, DoorHeight + 1), beam, Fill.House);

        // The posts at the door are gone, so the wall beside it reaches further than usual: no window there.
        bool IsBesideDoor() => wide > p[PieceNumber.Every] + 1;
    }

    /// <summary>The roof on the beams, and the ends of a gable or a vault.</summary>
    private void Cover(int k, InteriorPiece p, FloorBox box, int beam)
    {
        var isVault = p.Roof == RoofKind.Vault;
        var eave = isVault ? 0 : 1;
        var tops = new Dictionary<int, (int Top, Fill Fill, int WallFrom)>();
        for (var z = -eave; z < box.Depth + eave; z++)
            for (var x = -eave; x < box.Width + eave; x++)
            {
                var i = (box.Z + z) * _w + box.X + x;
                if (_free[i] && !_taken[i] && _plan.Roof[i] == 0) tops[i] = RoofAt(p.Roof, box, x, z);
            }
        var under = new Dictionary<int, int>(); // the lowest cell of the roof
        var across = box.Width >= box.Depth ? _w : 1; // from one side of a vault to the other
        foreach (var (i, (top, fill, wallFrom)) in tops)
        {
            var lowest = top;
            foreach (var j in (ReadOnlySpan<int>)[i - 1, i + 1, i - _w, i + _w])
                if (tops.TryGetValue(j, out var beside)) lowest = Math.Min(lowest, beside.Top);
                else if (isVault && Math.Abs(j - i) == across) lowest = 1;
            // Roof tiles lie like those of the game, where one step up is one step in. Other blocks touch with their sides.
            var from = fill == Fill.Roof && !isVault ? Math.Min(top, lowest + 1) : lowest;
            under[i] = beam + from;
            if (wallFrom < top)
            {
                Stand(i, beam + wallFrom, beam + Math.Min(top, wallFrom + 2) - 1, Fill.House);
                from = wallFrom + 2;
            }
            Stand(i, beam + from, beam + top, fill);
            _plan.Roof[i] = (byte)(k + 1);
        }
        if (p.Roof is RoofKind.Gable or RoofKind.Vault) Ends(p, box, beam, under);
    }

    /// <summary>How high a roof is above its beam at a place in its box, -1 for where it hangs over, and what it is of there. Of a pagoda's
    /// upper roofs also from where there is a wall under it.</summary>
    private static (int Top, Fill Fill, int WallFrom) RoofAt(RoofKind kind, FloorBox box, int x, int z)
    {
        const int noWall = int.MaxValue;
        int w = box.Width, h = box.Depth;
        int nearX = Math.Min(x, w - 1 - x), nearZ = Math.Min(z, h - 1 - z), edge = Math.Min(nearX, nearZ);
        var along = w >= h; // the ridge goes the longer way
        int side = along ? nearZ : nearX, end = along ? nearX : nearZ, wide = Math.Min(w, h);
        switch (kind)
        {
            case RoofKind.Flat:
                return (edge == 0 ? 2 : 1, edge <= 0 ? Fill.Ridge : Fill.Roof, noWall);
            case RoofKind.Gable:
                // A wide one is less steep, or it would be as high as a tower.
                var top = wide > 16 ? 1 + (int)MathF.Floor(side * 0.5f) : 1 + side;
                return (top, end < 0 || side * 2 >= wide - 2 ? Fill.Ridge : Fill.Roof, noWall);
            case RoofKind.Vault:
                float radius = wide / 2f, u = (radius - side - 0.5f) / radius;
                return (1 + (int)MathF.Round(MathF.Min(7, MathF.Ceiling(radius)) * MathF.Sqrt(1 - u * u)), end % 6 == 0 ? Fill.Ridge : Fill.Roof, noWall);
        }
        // A pagoda: roofs over each other, each three cells further in, with a low wall between.
        int step = edge + 1, from = 0, room = wide, corner = nearX == nearZ ? 1 : 0;
        for (var tier = 0; step >= 3 && room >= 8 && tier < 2; tier++)
        {
            if (step == 3) return (from + 4 + corner, Fill.Ridge, from + 2);
            (step, from, room) = (step - 3, from + 4, room - 6);
        }
        var isTip = Math.Abs(w - h) <= 2 && x >= (w - 1) / 2 && x <= w / 2 && z >= (h - 1) / 2 && z <= h / 2;
        return (from + step + (step == 0 ? corner : 0) + (isTip ? 2 : 0), step == 0 || isTip ? Fill.Ridge : Fill.Roof, noWall);
    }

    /// <summary>The two ends under a roof with a ridge are closed. Those of a vault on posts or arches have an arch in them.</summary>
    private void Ends(InteriorPiece p, FloorBox box, int beam, Dictionary<int, int> roof)
    {
        var along = box.Width >= box.Depth;
        int length = along ? box.Depth : box.Width;
        float inner = length / 2f - 1.5f, rise = MathF.Min(7, MathF.Ceiling(length / 2f)) - 1;
        for (var n = 0; n < length; n++)
            foreach (var atEnd in (ReadOnlySpan<bool>)[false, true])
            {
                var i = along ? (box.Z + n) * _w + box.X + (atEnd ? box.Width - 1 : 0) : (box.Z + (atEnd ? box.Depth - 1 : 0)) * _w + box.X + n;
                var from = beam + 1;
                if (p is { Roof: RoofKind.Vault, Sides: not RoofSides.Walls } && MathF.Abs(n + 0.5f - length / 2f) / inner is var u and < 1) from += (int)MathF.Round(rise * MathF.Sqrt(1 - u * u));
                if (roof.TryGetValue(i, out var top)) Stand(i, from, top - 1, Fill.House);
            }
    }

    /// <summary>Only the floor is left.</summary>
    private void Clean(int i)
    {
        _count[_plan.Pieces[i] - 1]--;
        (_plan.Fills[i], _plan.Pieces[i], _plan.Up[i], _plan.Surface[i], _plan.Level[i]) = (_layout.Floor, 0, 0, 1f, NoWater);
    }

    // ---- a pergola ----

    /// <summary>Beams over the paths. Their posts stand beside the path where they can, or it would be too narrow to walk on.</summary>
    private void Pergola(int k, InteriorPiece p)
    {
        int over = p[PieceNumber.Over] - 1, gap = p[PieceNumber.Every];
        if (over >= 0 && !_layout.CanStandOver(p, over))
        {
            Note(k, "what it stands over isn't here");
            return;
        }
        var on = new bool[_w * _h];
        for (var i = 0; i < on.Length; i++)
            on[i] = _free[i] && !_taken[i] && _plan.Pieces[i] != 0 && _plan.Roof[i] == 0 && _plan.Fills[i] is Fill.Path or Fill.Tiles &&
                (over >= 0 ? _plan.Pieces[i] == over + 1 : _layout.Pieces[_plan.Pieces[i] - 1].Kind is PieceKind.Gates or PieceKind.Cross or PieceKind.Ring or PieceKind.Border);
        int Run(int i, int by)
        {
            var far = 1;
            for (var j = i + by; on[j]; j += by) far++;
            for (var j = i - by; on[j]; j -= by) far++;
            return far;
        }
        int FromMiddle(int i, bool x) => (int)MathF.Abs(x ? i % _w + 0.5f - _cx : i / _w + 0.5f - _cz);
        // On both sides of the middle alike, and if that is between two cells there is an opening.
        bool IsPlace(int i, bool x) => (FromMiddle(i, x) + ((int)MathF.Round((x ? _cx : _cz) * 2) % 2 == 0 ? gap - gap / 2 : 0)) % gap == 0;
        bool IsBeside(int i) => _free[i] && !_taken[i] && _plan.Roof[i] == 0 && _plan.Fills[i] is not (Fill.Water or Fill.Shore or Fill.Path or Fill.Tiles);

        HashSet<int> beams = [], posts = [], corners = [];
        var cells = 0;
        for (var i = 0; i < on.Length; i++)
        {
            if (!on[i]) continue;
            cells++;
            int runX = Run(i, 1), runZ = Run(i, _w);
            if ((runX >= runZ && FromMiddle(i, x: true) % 2 == 0) || (runZ >= runX && FromMiddle(i, x: false) % 2 == 0)) beams.Add(i);
            int byX = 0, byZ = 0;
            foreach (var by in (ReadOnlySpan<int>)[1, -1, _w, -_w])
            {
                var across = by is 1 or -1;
                int wide = across ? runX : runZ, along = across ? runZ : runX, beside = i + by;
                if (on[beside] || (wide > along && along <= _layout.Pieces[_plan.Pieces[i] - 1][PieceNumber.Width] + 1)) continue; // that is where the path ends
                var fits = IsBeside(beside);
                var at = fits ? beside : i;
                beams.Add(at);
                if (across) byX = by;
                else byZ = by;
                if ((!fits && wide < 4) || IsBehindGate(at, 1)) continue;
                // In an inner corner there is a path on two sides.
                if (fits && (across ? on[at + _w] || on[at - _w] : on[at + 1] || on[at - 1])) corners.Add(at);
                else if (IsPlace(at, x: !across)) posts.Add(at);
            }
            if (byX == 0 || byZ == 0 || Math.Min(runX, runZ) < 3) continue;
            var corner = IsBeside(i + byX + byZ) ? i + byX + byZ : i;
            beams.Add(corner);
            corners.Add(corner);
        }
        posts.RemoveWhere(i => Around(i).Any(corners.Contains));
        posts.UnionWith(corners);
        // Only the beams that reach a post, or they would hang in the air.
        var held = new Queue<int>(posts);
        var hanging = beams.Except(posts).ToHashSet();
        while (held.TryDequeue(out var i))
            foreach (var j in Around(i))
                if (hanging.Remove(j)) held.Enqueue(j);
        beams.ExceptWith(hanging);
        if (cells < FewestPergola || posts.Count < 4)
        {
            Note(k, "no path long enough");
            return;
        }
        foreach (var i in posts) Stand(i, _plan.Up[i] + 1, PergolaRoom, Fill.Post);
        foreach (var i in beams)
        {
            Stand(i, PergolaRoom + 1, PergolaRoom + 1, Fill.Post);
            if (WalkGeometry.HasLeaves(i % _w, i / _w)) Stand(i, PergolaRoom + 2, PergolaRoom + 2, Fill.Hedge);
        }
        for (var i = 0; i < on.Length; i++)
            if (on[i] || beams.Contains(i)) _plan.Roof[i] = (byte)(k + 1);
        _count[k] = cells;
    }
}
