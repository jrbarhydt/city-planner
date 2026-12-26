namespace CityPlanner;

/// <summary>
/// The shape of a pond: the outline with its corners rounded off, one water level for all of it, and a bed that slopes
/// down from the shore. The lowest place of the shore sets the water level, so that nothing runs out on a slope.
/// </summary>
internal static class PondGeometry
{
    /// <summary>What stays dry inside the outline, in cells: it keeps the water in.</summary>
    private const float Rim = 1.01f;

    /// <summary>How far the water may lie below the middle height of the shore, in cells.</summary>
    private const int DeepestCut = 12;

    /// <summary>The outline as it is built: a smooth curve inside the corners that the player set.</summary>
    public static List<(float X, float Z)> Outline(IReadOnlyList<RoadPoint> corners)
    {
        List<(float X, float Z)> line = [.. corners.Select(p => ((float)p.CellX, (float)p.CellZ))];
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
        return line;
    }

    /// <summary>How high the ground of a pond is at a distance inside its outline, both in cells.</summary>
    public static float HeightAt(float inside, float ground, int waterLevel, PlotProfile p)
    {
        var t = Math.Clamp((inside - Rim) / p.ShoreCells, 0f, 1f);
        return Math.Min(ground, ground + (waterLevel - p.PondDepthCells - ground) * t * t * (3 - 2 * t));
    }

    /// <summary>The highest cell of a surface at this height.</summary>
    public static int TopCell(float surface) => (int)MathF.Ceiling(surface - 0.001f) - 1;

    /// <summary>The water ends below this cell. Half a metre or less under the lowest place of the shore.</summary>
    /// <param name="shore">The heights of the ground along the shore.</param>
    public static int WaterLevel(List<float> shore)
    {
        if (shore.Count == 0) return -1;
        shore.Sort();
        // Only a hole or a cliff at the edge gets closed with a wall. It would take the whole pond down with it.
        return Math.Max(TopCell(shore[0]), TopCell(shore[shore.Count / 2]) - DeepestCut);
    }

    /// <summary>Adds the columns of a pond, and returns its area in cells and the length of its shore.</summary>
    /// <param name="cols">What else is planned. A pond goes into a plot, whatever the order they were planned in.</param>
    public static (float Area, float Around) Rasterize(
        Dictionary<(int X, int Z), PlotColumnEntry> cols, int plotIndex, PlotShape shape, PlotProfile profile, Func<int, int, float?> sampleSurfaceY)
    {
        var line = Outline(shape.Points);
        if (line.Count < 3) return default;
        double twice = 0;
        var around = 0f;
        for (var i = 0; i < line.Count; i++)
        {
            var (a, b) = (line[i], line[(i + 1) % line.Count]);
            twice += (double)a.X * b.Z - (double)b.X * a.Z;
            around += float.Hypot(b.X - a.X, b.Z - a.Z);
        }

        float? Ground(int x, int z) =>
            cols.TryGetValue((x, z), out var there) && there.InsidePlot && there.Part == PlotPart.None ? there.PadY + 1 : sampleSurfaceY(x, z);

        var outer = 0f;
        foreach (var b in profile.PerimeterBoxes)
            if (!b.IsFluidOrAir) outer = MathF.Max(outer, b.MaxX);
        var reach = MathF.Max(outer, 1.5f);
        int x0 = (int)MathF.Floor(line.Min(p => p.X) - reach), x1 = (int)MathF.Ceiling(line.Max(p => p.X) + reach);
        int z0 = (int)MathF.Floor(line.Min(p => p.Z) - reach), z1 = (int)MathF.Ceiling(line.Max(p => p.Z) + reach);

        // Distances from the outline, above 0 inside it.
        var near = new Dictionary<(int X, int Z), (float Inside, float Ground)>();
        var shore = new List<float>();
        for (var z = z0; z <= z1; z++)
        {
            for (var x = x0; x <= x1; x++)
            {
                var inside = Inside(line, x, z);
                if (inside < -reach || Ground(x, z) is not { } ground) continue;
                near[(x, z)] = (inside, ground);
                if (MathF.Abs(inside) <= 1.5f) shore.Add(ground);
            }
        }
        var level = WaterLevel(shore);

        var heights = new Dictionary<(int X, int Z), float>(near.Count);
        foreach (var ((x, z), (inside, ground)) in near)
        {
            if (inside <= 0) continue;
            heights[(x, z)] = inside <= Rim
                ? MathF.Max(ground, level + 0.5f)
                : HeightAt(MathF.Max(Rim, inside + Wave(x, z) * MathF.Min(1.5f, profile.ShoreCells * 0.25f)), ground, level, profile);
        }

        foreach (var ((x, z), (inside, ground)) in near)
        {
            if (heights.TryGetValue((x, z), out var height))
            {
                var top = TopCell(height);
                // Down to where the water beside it ends.
                var lowest = top;
                foreach (var (dx, dz) in (ReadOnlySpan<(int, int)>)[(1, 0), (-1, 0), (0, 1), (0, -1)])
                    if (heights.TryGetValue((x + dx, z + dz), out var beside)) lowest = Math.Min(lowest, TopCell(beside));
                cols[(x, z)] = new PlotColumnEntry(height, -inside, true, false, top + 1 < level ? RoadZone.Water : RoadZone.PlotPad, plotIndex,
                    PlotPart.Pond, Math.Min(top - 1, lowest), top, level, TopCell(ground), height > ground - 0.01f && height < ground + 0.01f);
                continue;
            }
            if (inside > 0 || !profile.TryClassifyPerimeterPreview(-inside, false, out var zone)) continue;
            // What lies around the pond follows the ground.
            if (!cols.TryGetValue((x, z), out var had) || had.Part == PlotPart.None)
                cols[(x, z)] = new PlotColumnEntry(ground, -inside, false, false, zone, plotIndex, PadY: TopCell(ground), GroundY: level);
        }
        return ((float)(Math.Abs(twice) * 0.5), around);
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

    /// <summary>From -1 to 1, changing slowly from place to place, so that the shore isn't the same all around.</summary>
    private static float Wave(int x, int z) =>
        (MathF.Sin(x * 0.43f + 1.7f * MathF.Sin(z * 0.21f)) + MathF.Sin(z * 0.37f + 1.3f * MathF.Sin(x * 0.17f))) * 0.5f;
}
