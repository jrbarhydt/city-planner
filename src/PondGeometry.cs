namespace CityPlanner;

/// <summary>
/// The shape of a pond: the outline with its corners rounded off or straight as drawn, one water level for all of it, and
/// a bed that slopes down from the shore. The lowest place of the shore sets the water level, so that nothing runs out on a slope.
/// </summary>
internal static class PondGeometry
{
    /// <summary>What stays dry inside the outline, in cells: it keeps the water in.</summary>
    private const float Rim = 1.01f;

    /// <summary>How far the water may lie below the middle height of the shore, in cells.</summary>
    private const int DeepestCut = 12;

    /// <summary>The outline as it is built: a curve inside the corners that the player set, with bays as deep as it is uneven,
    /// or straight from corner to corner.</summary>
    public static List<(float X, float Z)> Outline(IReadOnlyList<RoadPoint> corners, PlotProfile p) =>
        Outline([.. corners.Select(c => ((float)c.CellX, (float)c.CellZ))], p, p.InsetCells);

    private static List<(float X, float Z)> Outline(List<(float X, float Z)> corners, PlotProfile p, int inset)
    {
        var line = corners;
        if (p.Straight) return line;
        for (var round = corners.Count <= 8 ? 3 : 2; round > 0 && line.Count >= 3; round--)
        {
            var next = new List<(float X, float Z)>(line.Count * 2);
            for (var i = 0; i < line.Count; i++)
            {
                var (a, b) = (line[i], line[(i + 1) % line.Count]);
                next.Add((a.X + (b.X - a.X) * 0.25f, a.Z + (b.Z - a.Z) * 0.25f));
                next.Add((a.X + (b.X - a.X) * 0.75f, a.Z + (b.Z - a.Z) * 0.75f));
            }
            line = next;
        }
        return p.Uneven > 0 && line.Count >= 3 ? Bays(line, corners[0], p.Uneven, inset) : line;
    }

    private static List<(float X, float Z)> Bays(List<(float X, float Z)> line, (float X, float Z) first, int uneven, int inset)
    {
        var (area, around) = Measure(line);
        if (around < 1) return line;
        var inward = area < 0 ? -1f : 1f;
        // From one side to the other it's about four times the area by the length around it. A small pond keeps room for water.
        (area, var length0) = Within((area, around), inset);
        var deepest = Math.Clamp(MathF.Abs(area) / length0 * 0.085f - 0.13f, 0.05f, 0.7f) * uneven;
        var step = MathF.Max(2f, around / 160f);
        var ragged = new List<(float X, float Z)>((int)(around / step) + 1);
        var next = 0f; // how far along the line the next point is
        var along = 0f;
        for (var i = 0; i < line.Count; i++)
        {
            var (a, b) = (line[i], line[(i + 1) % line.Count]);
            float dx = b.X - a.X, dz = b.Z - a.Z, length = float.Hypot(dx, dz);
            for (; next < along + length && next <= around - step * 0.5f; next += step)
            {
                float t = (next - along) / length, x = a.X + dx * t, z = a.Z + dz * t;
                float px = x - first.X, pz = z - first.Z; // so that it keeps its shape when it's moved
                var bay = Math.Clamp(0.35f + 0.6f * Wave(px, pz) + 0.35f * Wave(px * 2.3f + 40, pz * 2.3f), 0f, 1f) * deepest;
                ragged.Add((x - dz / length * bay * inward, z + dx / length * bay * inward));
            }
            along += length;
        }
        return ragged.Count >= 3 ? ragged : line;
    }

    /// <summary>The area, below 0 when it goes the other way around, and the length around it.</summary>
    private static (float Area, float Around) Measure(List<(float X, float Z)> line)
    {
        double twice = 0;
        var around = 0f;
        for (var i = 0; i < line.Count; i++)
        {
            var (a, b) = (line[i], line[(i + 1) % line.Count]);
            twice += (double)a.X * b.Z - (double)b.X * a.Z;
            around += float.Hypot(b.X - a.X, b.Z - a.Z);
        }
        return ((float)(twice * 0.5), around);
    }

    /// <summary>About the same for the line that lies this far inside.</summary>
    private static (float Area, float Around) Within((float Area, float Around) size, float inset) => inset <= 0 ? size
        : (MathF.Max(0, MathF.Abs(size.Area) - size.Around * inset + MathF.PI * inset * inset), MathF.Max(1, size.Around - 2 * MathF.PI * inset));

    /// <summary>The distance inside the outline as the slope takes it, so that the waterline isn't the same all around.</summary>
    /// <param name="x">How far it is from the first corner.</param>
    /// <param name="most">What the size of the pond allows: a small one would have no room left for water.</param>
    public static float Sloped(float inside, float x, float z, PlotProfile p, float most = 1.5f) =>
        MathF.Max(Rim, inside + Wave(x, z) * MathF.Min(most, p.ShoreCells * 0.25f) * p.EdgeUneven / PlotProfile.UsualUneven);

    private static float MostSloped((float Area, float Around) size) => MathF.Min(1.5f, MathF.Abs(size.Area) / MathF.Max(1, size.Around) * 0.2f);

    /// <summary>How wide the shore is, in cells. On a small pond it's narrower than it's set to, or there would be no room for water.</summary>
    private static float ShoreOf(List<(float X, float Z)> line, float inset, (float Area, float Around) size, PlotProfile p)
    {
        const float part = 0.8f; // of the way to the middle
        if (p.ShoreCells <= 1) return p.ShoreCells;
        // From the edge to the middle it's at least the area by the length around it.
        if ((MathF.Abs(size.Area) / MathF.Max(1, size.Around) - Rim) * part >= p.ShoreCells) return p.ShoreCells;
        var middle = 0f;
        int x0 = (int)MathF.Floor(line.Min(q => q.X)), x1 = (int)MathF.Ceiling(line.Max(q => q.X));
        int z0 = (int)MathF.Floor(line.Min(q => q.Z)), z1 = (int)MathF.Ceiling(line.Max(q => q.Z));
        for (var z = z0; z <= z1; z++)
            for (var x = x0; x <= x1; x++)
                middle = MathF.Max(middle, Inside(line, x, z) - inset);
        return Math.Clamp((middle - Rim) * part, 1f, p.ShoreCells);
    }

    /// <summary>How high the ground of a pond is at a distance inside its outline, both in cells.</summary>
    /// <param name="shore">How wide its shore is there. Left out: as wide as it's set to.</param>
    public static float HeightAt(float inside, float ground, int waterLevel, PlotProfile p, float shore = 0f)
    {
        var width = shore > 0f ? shore : p.ShoreCells;
        var t = width > 0f ? Math.Clamp((inside - Rim) / width, 0f, 1f) : inside > Rim ? 1f : 0f;
        return Math.Min(ground, ground + (waterLevel - p.PondDepthCells - ground) * t * t * (3 - 2 * t));
    }

    /// <summary>The highest cell of a surface at this height.</summary>
    public static int TopCell(float surface) => (int)MathF.Ceiling(surface - 0.001f) - 1;

    /// <summary>Whether there is water over ground of this height: only in cells with no ground in them.</summary>
    public static bool IsWet(float surface, int waterLevel) => TopCell(surface) + 1 < waterLevel;

    /// <summary>A pond on level ground, inside a line that was not drawn by the player.</summary>
    internal sealed class Shape
    {
        private readonly List<(float X, float Z)> _line;
        private readonly (float X, float Z) _first;
        private readonly PlotProfile _profile;
        private readonly float _inset, _sloped, _wide;

        /// <param name="inset">How far its edge lies inside the line, in cells.</param>
        public Shape(List<(float X, float Z)> corners, PlotProfile p, int inset)
        {
            (_line, _first, _profile, _inset) = (Outline(corners, p, inset), corners[0], p, inset);
            var size = Within(Measure(_line), inset);
            (_sloped, _wide) = (MostSloped(size), ShoreOf(_line, inset, size, p));
        }

        /// <summary>How far inside its edge a place is, and how high the ground is there.</summary>
        public (float Inside, float Height) At(float x, float z, float ground, int waterLevel)
        {
            var inside = PondGeometry.Inside(_line, x, z) - _inset;
            return (inside, inside <= Rim ? ground : HeightAt(Sloped(inside, x - _first.X, z - _first.Z, _profile, _sloped), ground, waterLevel, _profile, _wide));
        }
    }

    /// <summary>The water ends below this cell: half a metre or less under the lowest place of the shore, or as far as it's lowered.
    /// A pool lies as high as the middle one of them, like a plot.</summary>
    /// <param name="shore">The heights of the ground along the shore.</param>
    public static int WaterLevel(List<float> shore, PlotProfile p)
    {
        if (shore.Count == 0) return -1;
        shore.Sort();
        if (p.IsLevelPool) return TopCell(shore[shore.Count / 2]) - p.WaterDownCells;
        // Only a hole or a cliff at the edge gets closed with a wall. It would take the whole pond down with it.
        return Math.Max(TopCell(shore[0]), TopCell(shore[shore.Count / 2]) - DeepestCut) - p.WaterDownCells;
    }

    /// <summary>Adds the columns of a pond, and returns its area in cells and the length of its shore.</summary>
    /// <param name="cols">What else is planned. A pond goes into a plot, whatever the order they were planned in.</param>
    /// <param name="under">Gets what was planned in the pond's columns before.</param>
    /// <param name="taken">A pond in a plot: how far that one's own parts come in from its edge.</param>
    /// <param name="own">The elevation that it is built at, unless it lies in a plot. Its shore is level then.</param>
    public static (float Area, float Around) Rasterize(
        Dictionary<(int X, int Z), PlotColumnEntry> cols, Dictionary<(int X, int Z), PlotColumnEntry> under, int plotIndex, PlotShape shape, PlotProfile profile,
        Func<int, int, float?> sampleSurfaceY, int taken = 0, int? own = null)
    {
        var line = Outline(shape.Points, profile);
        if (line.Count < 3) return default;
        var inner = profile.RoomCells >= 0;
        float inset = inner ? profile.InsetCells + taken : 0;
        var (area, around) = Within(Measure(line), inset);
        var first = shape.Points[0];
        var sloped = MostSloped((area, around));
        var wide = ShoreOf(line, inset, (area, around), profile);

        float? Ground(int x, int z) =>
            cols.TryGetValue((x, z), out var there) && there.InsidePlot && there.Part == PlotPart.None ? there.PadY + 1 : sampleSurfaceY(x, z);

        var outer = 0f;
        foreach (var b in profile.PerimeterBoxes)
            if (!b.IsFluidOrAir) outer = MathF.Max(outer, b.MaxX);
        var reach = MathF.Max(outer, 1.5f);
        var wider = profile.Straight ? reach * PlotGeometry.FurthestCorner : reach;
        int x0 = (int)MathF.Floor(line.Min(p => p.X) - wider), x1 = (int)MathF.Ceiling(line.Max(p => p.X) + wider);
        int z0 = (int)MathF.Floor(line.Min(p => p.Z) - wider), z1 = (int)MathF.Ceiling(line.Max(p => p.Z) + wider);

        // Distances from the outline, above 0 inside it.
        var near = new Dictionary<(int X, int Z), (float Inside, float Ground)>();
        var shore = new List<float>();
        for (var z = z0; z <= z1; z++)
        {
            for (var x = x0; x <= x1; x++)
            {
                var inside = Inside(line, x, z) - inset;
                if (inside < 0 && profile.Straight && !inner) inside = -PlotGeometry.SquareDistance(x, z, shape.Points);
                if (inside < -reach || Ground(x, z) is not { } ground) continue;
                near[(x, z)] = (inside, ground);
                if (MathF.Abs(inside) <= 1.5f) shore.Add(ground);
            }
        }
        if (own is not null && near.Keys.Any(at => cols.TryGetValue(at, out var there) && there.InsidePlot)) own = null;
        var level = own - 1 - profile.WaterDownCells ?? WaterLevel(shore, profile);
        float? rim = profile.IsLevelPool || own is not null ? level + profile.WaterDownCells + 1 : null;

        var heights = new Dictionary<(int X, int Z), float>(near.Count);
        foreach (var ((x, z), (inside, natural)) in near)
        {
            if (inside <= 0) continue;
            var ground = rim ?? natural;
            heights[(x, z)] = inside <= Rim
                ? MathF.Max(ground, profile.WaterDownCells < 0 ? level : level + 0.5f)
                : HeightAt(Sloped(inside, x - first.CellX, z - first.CellZ, profile, sloped), ground, level, profile, wide);
        }
        // A plot that has no room for water stays as it is.
        if (inner && !heights.Values.Any(h => IsWet(h, level))) return default;

        foreach (var ((x, z), (inside, ground)) in near)
        {
            if (heights.TryGetValue((x, z), out var height))
            {
                if (cols.TryGetValue((x, z), out var plot) && plot.Part != PlotPart.Pond) under[(x, z)] = plot;
                var top = TopCell(height);
                // Down to where the water beside it ends.
                var lowest = top;
                foreach (var (dx, dz) in (ReadOnlySpan<(int, int)>)[(1, 0), (-1, 0), (0, 1), (0, -1)])
                    if (heights.TryGetValue((x + dx, z + dz), out var beside)) lowest = Math.Min(lowest, TopCell(beside));
                cols[(x, z)] = new PlotColumnEntry(height, -inside, true, false, top + 1 < level ? RoadZone.Water : RoadZone.PlotPad, plotIndex,
                    PlotPart.Pond, Math.Min(top - 1, lowest), top, level, TopCell(ground), height > ground - 0.01f && height < ground + 0.01f, inner);
                continue;
            }
            if (inside > 0 || !profile.TryClassifyPerimeterPreview(-inside, false, out var zone)) continue;
            // What lies around a pond follows the ground, but around a pool it's level.
            var edge = rim ?? ground;
            var there = cols.TryGetValue((x, z), out var had);
            if (there && had.Part == PlotPart.None && (had.PlotIndex != plotIndex || had.Inner != inner)) under.TryAdd((x, z), had);
            if (!there || had.Part == PlotPart.None)
                cols[(x, z)] = new PlotColumnEntry(edge, -inside, false, false, zone, plotIndex, PadY: TopCell(edge), GroundY: level, NaturalY: TopCell(ground), Inner: inner);
        }
        return (MathF.Abs(area), around);
    }

    /// <summary>The shape that shows how a pond will look before one is drawn.</summary>
    public static readonly RoadPoint[] Example = [new(0, 0), new(30, 0), new(36, 10), new(30, 22), new(8, 22), new(0, 14)];

    /// <summary>A picture of the pond on level ground: rows from the far side, each in stretches of the same look.</summary>
    /// <param name="step">How many cells one dot of the picture stands for.</param>
    /// <returns>Water is 0 for the shore and goes from 1 to 4 with the depth.</returns>
    public static List<(int Row, int From, int To, int Water)> FromAbove(IReadOnlyList<RoadPoint> corners, PlotProfile p, int x0, int z1, float step, int across, int rows)
    {
        var runs = new List<(int, int, int, int)>();
        var line = Outline(corners, p);
        if (line.Count < 3) return runs;
        const int ground = 1;
        var level = -p.WaterDownCells;
        float inset = p.InsetCells;
        var size = Within(Measure(line), inset);
        float sloped = MostSloped(size), wide = ShoreOf(line, inset, size, p);
        for (var row = 0; row < rows; row++)
        {
            int from = 0, last = -1;
            for (var i = 0; i <= across; i++)
            {
                var look = -1;
                if (i < across)
                {
                    float x = x0 + (i + 0.5f) * step, z = z1 - (row + 0.5f) * step, inside = Inside(line, x, z) - inset;
                    if (inside > 0)
                    {
                        var height = inside <= Rim ? ground : HeightAt(Sloped(inside, x - corners[0].CellX, z - corners[0].CellZ, p, sloped), ground, level, p, wide);
                        look = IsWet(height, level) ? 1 + Math.Min(3, (int)((level - height) / 2)) : 0;
                    }
                }
                if (look == last) continue;
                if (last >= 0) runs.Add((row, from, i, last));
                (from, last) = (i, look);
            }
        }
        return runs;
    }

    /// <summary>The distance from the outline: above 0 inside it, below 0 outside.</summary>
    private static float Inside(List<(float X, float Z)> line, float x, float z)
    {
        var inside = false;
        var least = float.MaxValue;
        for (int i = 0, j = line.Count - 1; i < line.Count; j = i++)
        {
            var (a, b) = (line[j], line[i]);
            if (a.Z > z != b.Z > z && x < (a.X - b.X) * (z - b.Z) / (a.Z - b.Z) + b.X) inside = !inside;
            float dx = b.X - a.X, dz = b.Z - a.Z, length = dx * dx + dz * dz;
            var t = length < 1e-6f ? 0 : Math.Clamp(((x - a.X) * dx + (z - a.Z) * dz) / length, 0f, 1f);
            float ox = a.X + dx * t - x, oz = a.Z + dz * t - z;
            least = MathF.Min(least, ox * ox + oz * oz);
        }
        return MathF.Sqrt(least) * (inside ? 1 : -1);
    }

    /// <summary>From -1 to 1, changing slowly from place to place, so that nothing is the same all around.</summary>
    private static float Wave(float x, float z) =>
        (MathF.Sin(x * 0.43f + 1.7f * MathF.Sin(z * 0.21f)) + MathF.Sin(z * 0.37f + 1.3f * MathF.Sin(x * 0.17f))) * 0.5f;
}
