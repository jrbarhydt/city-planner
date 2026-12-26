namespace CityPlanner;

/// <summary>How a part goes along the road.</summary>
public enum PartRun : byte { Solid = 0, Posts = 1, Arches = 2 }

/// <summary>Where a column lies in the stretch that a part with posts or arches covers, in cells.</summary>
/// <param name="Slant">1 where the road runs along the blocks, up to 1.41 where it runs across them.</param>
internal readonly record struct PartPlace(CrossSectionBox Box, float Along, float Length, float Slant);

/// <summary>
/// Shares out the posts and arches of a road, canal or bridge. Each stretch without a crossing has a post at both ends and
/// the others at even distances between them, so an arch is never cut in two. A sharp corner ends a stretch as well.
/// </summary>
internal static class PartSpans
{
    private const float SharpCorner = 0.45f; // about 25 degrees

    /// <summary>
    /// Where a column is along the line. Corner: it lies outside a sharp corner, this far around it. Without a corner, Turned
    /// is how far it lies around the round end of a canal: below zero at its start.
    /// </summary>
    private readonly record struct Spot(float Arc, float Dist, int Corner, float Turned, float Slant);

    /// <summary>Gives every column its place in the parts that have posts or arches.</summary>
    /// <param name="whole">Works out the same plan as it will be when all of it is built, for one that is built in parts.</param>
    public static RoadGeometry.MultiFootprint Lay(
        RoadGeometry.MultiFootprint footprint, IReadOnlyList<PlannedChain> chains,
        Func<List<PlannedChain>, RoadGeometry.MultiFootprint>? whole = null)
    {
        if (footprint.Columns is not { Count: > 0 } || !chains.Any(c => HasAny(c.Profile))) return footprint;
        var all = footprint.Columns;
        if (whole is not null && chains.Any(c => c.Reach != PlannedChain.Whole))
        {
            var finished = chains.Select(c => c.Clone()).ToList();
            foreach (var c in finished) c.Reach = PlannedChain.Whole;
            all = whole(finished).Columns ?? all;
        }

        var laid = new Dictionary<(int X, int Z), MultiRoadCell>(footprint.Columns);
        for (var i = 0; i < chains.Count; i++)
        {
            if (!HasAny(chains[i].Profile)) continue;
            foreach (var (key, places) in PlacesOf(chains[i], i, all))
                if (laid.TryGetValue(key, out var col) && col.Primary.ChainIndex == i)
                    laid[key] = col with { Primary = col.Primary with { Places = places } };
            // What another road will take once all of the plan is built stays open from the start.
            if (all != footprint.Columns)
                foreach (var (key, col) in footprint.Columns)
                    if (col.Primary.ChainIndex == i && (!all.TryGetValue(key, out var then) || then.Primary.ChainIndex != i || then.Primary.IntersectedByRoadway))
                        laid[key] = col with { Primary = col.Primary with { OpenAbove = true } };
        }
        return footprint with { Columns = laid };
    }

    /// <summary>How much higher a laid out column is than the road itself, or than the ground under an eave, in cells.</summary>
    public static int RoofOver(RoadProfile p, RoadCell cell)
    {
        int top = 0, plain = 0;
        foreach (var box in p.Boxes)
        {
            if (box.IsFluidOrAir || !p.Builds(box, cell, out _)) continue;
            top = Math.Max(top, box.MaxY);
            if (!p.StandsOnRoad(box)) plain = Math.Max(plain, box.MaxY);
        }
        return top - plain;
    }

    public static bool HasAny(RoadProfile p) => p.Boxes.Exists(b => b.Run != PartRun.Solid);

    /// <summary>
    /// Where a built road, canal or bridge needs a post because new ones cut through it: at each end of what stays of its
    /// arches, unless there is a post close by already. That one is made wider then, so no narrow gap is left.
    /// </summary>
    /// <param name="built">Its columns, laid out as it was built.</param>
    /// <param name="cut">Which of them the new roads take.</param>
    public static List<((int X, int Z) Key, CrossSectionBox Box)> PostsAtCuts(PlannedChain road, Dictionary<(int X, int Z), MultiRoadCell> built, HashSet<(int X, int Z)> cut)
    {
        var posts = new List<((int X, int Z) Key, CrossSectionBox Box)>();
        if (!HasAny(road.Profile)) return posts;
        var stays = built.Where(c => !cut.Contains(c.Key)).ToDictionary(c => c.Key, c => c.Value);
        foreach (var (box, columns) in StretchesOf(road, 0, stays))
        {
            if (road.Profile.IsOverhead(box) || columns.Count == 0) continue;
            var length = columns[0].Place.Length;
            foreach (var atStart in new[] { true, false })
            {
                float From(PartPlace p) => atStart ? p.Along : length - p.Along;
                if (!columns.Exists(c => From(c.Place) < 2 && IsNear(c.Key, cut))) continue;
                var close = columns.Where(c => From(c.Place) < box.PostCells + 2).ToList();
                var next = close.Where(c => IsPost(built[c.Key], box)).Select(c => From(c.Place)).DefaultIfEmpty(0).Max();
                foreach (var c in close)
                    if (From(c.Place) < Math.Max(box.PostCells, next)) posts.Add((c.Key, box));
            }
        }
        return posts;

        static bool IsNear((int X, int Z) at, HashSet<(int X, int Z)> cut)
        {
            for (var x = at.X - 1; x <= at.X + 1; x++)
                for (var z = at.Z - 1; z <= at.Z + 1; z++)
                    if (cut.Contains((x, z))) return true;
            return false;
        }
        static bool IsPost(MultiRoadCell col, CrossSectionBox box) =>
            Array.Find(col.Primary.Places ?? [], p => ReferenceEquals(p.Box, box)) is { Box: not null } place && box.BottomAt(place.Along, place.Length, place.Slant) == box.MinY;
    }

    private static Dictionary<(int X, int Z), PartPlace[]> PlacesOf(PlannedChain road, int index, Dictionary<(int X, int Z), MultiRoadCell> columns)
    {
        var places = new Dictionary<(int X, int Z), PartPlace[]>();
        foreach (var (_, stretch) in StretchesOf(road, index, columns))
            foreach (var (key, place) in stretch)
                places[key] = places.TryGetValue(key, out var had) ? [.. had, place] : [place];
        return places;
    }

    /// <summary>The free stretches of each part with posts or arches, with the place of every column in them.</summary>
    private static List<(CrossSectionBox Box, List<((int X, int Z) Key, PartPlace Place)> Columns)> StretchesOf(PlannedChain road, int index, Dictionary<(int X, int Z), MultiRoadCell> columns)
    {
        var profile = road.Profile;
        var (spots, corners) = SpotsOf(road);
        var parts = profile.Boxes.Where(b => b.Run != PartRun.Solid).ToArray();
        // The columns of each part, by the side of the road and the stretch between two sharp corners.
        var groups = new Dictionary<(int Part, bool Left, int Stretch, int Corner), List<((int X, int Z) Key, Spot At)>>();
        foreach (var (key, col) in columns)
        {
            var cell = col.Primary;
            if (cell.ChainIndex != index || cell.IntersectedByRoadway || !spots.TryGetValue(key, out var at)) continue;
            for (var n = 0; n < parts.Length; n++)
            {
                if (!profile.Covers(parts[n], cell.SignedLateralCells)) continue;
                var group = (n, parts[n].HasDistinctMirror && cell.SignedLateralCells < 0, at.Corner >= 0 ? -1 : corners.Count(c => c.Arc < at.Arc), at.Corner);
                if (!groups.TryGetValue(group, out var list)) groups[group] = list = [];
                list.Add((key, at));
            }
        }

        var stretches = new List<(CrossSectionBox Box, List<((int X, int Z) Key, PartPlace Place)> Columns)>();
        foreach (var ((n, _, _, corner), list) in groups)
        {
            var box = parts[n];
            if (corner >= 0)
            {
                // The stretches on both sides end with a post each, so there is only the way around to fill.
                var radius = Math.Abs(box.MinX + box.MaxX) * 0.5f;
                var length = corners[corner].Turn * radius + 2 * box.PostCells;
                stretches.Add((box, [.. list.Select(q => (q.Key, new PartPlace(box, q.At.Turned * radius + box.PostCells, length, q.At.Slant)))]));
                continue;
            }
            if (road.Profile.IsCanal)
            {
                // Both sides end right before the tip, so their posts are across from each other.
                float around = Math.Abs(box.MinX + box.MaxX) * 0.5f, tip = MathF.Max(0, around * MathF.PI / 2 - 1.5f);
                for (var i = 0; i < list.Count; i++)
                    list[i] = (list[i].Key, list[i].At with { Arc = list[i].At.Arc + Math.Clamp(list[i].At.Turned * around, -tip, tip) });
            }
            list.Sort((a, b) => a.At.Arc.CompareTo(b.At.Arc));
            for (int first = 0, i = 1; i <= list.Count; i++)
            {
                if (i < list.Count && list[i].At.Arc - list[i - 1].At.Arc < 2.2f) continue;
                float from = list[first].At.Arc, length = list[i - 1].At.Arc - from + 1;
                stretches.Add((box, [.. list[first..i].Select(q => (q.Key, new PartPlace(box, q.At.Arc - from + 0.5f, length, q.At.Slant)))]));
                first = i;
            }
        }
        return stretches;
    }

    private static (Dictionary<(int X, int Z), Spot> Spots, List<(float Arc, float Turn)> Corners) SpotsOf(PlannedChain road)
    {
        var pieces = RoadGeometry.PiecesOf(road.Chain);
        var corners = new List<(float Arc, float Turn)>();
        var cornerAfter = new int[pieces.Count];
        for (var i = 0; i < pieces.Count; i++)
        {
            cornerAfter[i] = -1;
            if (i + 1 >= pieces.Count) continue;
            var (ax, az) = Way(pieces[i]);
            var (bx, bz) = Way(pieces[i + 1]);
            var turn = MathF.Abs(MathF.Atan2(ax * bz - az * bx, ax * bx + az * bz));
            if (turn < SharpCorner) continue;
            cornerAfter[i] = corners.Count;
            corners.Add((pieces[i].Arc1, turn));
        }

        var width = road.Profile.MaxOuterCells + 0.5f;
        var pad = (int)MathF.Ceiling(width);
        var again = 3f * width + 4f; // further along than this it isn't a bend but another time
        var spots = new Dictionary<(int X, int Z), Spot>();
        for (var i = 0; i < pieces.Count; i++)
        {
            var p = pieces[i];
            var (wx, wz) = Way(p);
            var len = p.Arc1 - p.Arc0;
            // The ends of a road can reach on into the one they meet. A canal's are round.
            var reach = road.Profile.IsCanal ? 0 : width;
            float least = i == 0 ? -reach : 0, most = i == pieces.Count - 1 ? len + reach : len;
            int x0 = (int)MathF.Floor(MathF.Min(p.X0, p.X1)) - pad, x1 = (int)MathF.Ceiling(MathF.Max(p.X0, p.X1)) + pad;
            int z0 = (int)MathF.Floor(MathF.Min(p.Z0, p.Z1)) - pad, z1 = (int)MathF.Ceiling(MathF.Max(p.Z0, p.Z1)) + pad;
            for (var z = z0; z <= z1; z++)
                for (var x = x0; x <= x1; x++)
                {
                    var to = (x - p.X0) * wx + (z - p.Z0) * wz;
                    var t = Math.Clamp(to, least, most);
                    float ox = x - p.X0 - wx * t, oz = z - p.Z0 - wz * t, dist = float.Hypot(ox, oz);
                    if (dist > width) continue;
                    var arc = p.Arc0 + t;
                    if (spots.TryGetValue((x, z), out var had) && (arc - had.Arc > again || dist >= had.Dist - 1e-3f)) continue;
                    var corner = to > len + 1e-3f && t == len ? cornerAfter[i] : -1;
                    var end = (i == 0 && to < 0) || (i == pieces.Count - 1 && to > len);
                    // How far the way out to it has turned from straight beside the road.
                    var turned = corner < 0 && !end ? 0 : MathF.Asin(Math.Clamp((ox * wx + oz * wz) / MathF.Max(0.01f, dist), -1f, 1f));
                    var slant = turned == 0 ? MathF.Abs(wx) + MathF.Abs(wz) : (MathF.Abs(ox) + MathF.Abs(oz)) / dist;
                    spots[(x, z)] = new(arc, dist, corner, turned, slant);
                }
        }
        return (spots, corners);
    }

    private static (float X, float Z) Way((float X0, float Z0, float X1, float Z1, float Arc0, float Arc1) p) =>
        ((p.X1 - p.X0) / (p.Arc1 - p.Arc0), (p.Z1 - p.Z0) / (p.Arc1 - p.Arc0));
}
