using System.Diagnostics;
using System.Text;
using Kiln;

namespace CityPlanner;

/// <summary>
/// Writes to kiln.log where the water of a build stands once it has settled: in the cells that it was poured into, and on the slope
/// beside them, where ground and water share a cell.
/// </summary>
internal sealed partial class RoadPlanner
{
    private const int LookAround = 9, MostLooked = 24_000;

    private int _changes; // builds, removals and undos so far

    private async Task WatchWater(List<CellBox> runs, EntityId player)
    {
        try
        {
            var seen = _changes;
            var watch = Stopwatch.StartNew();
            foreach (var seconds in new[] { 2, 6, 20 })
            {
                while (watch.Elapsed.TotalSeconds < seconds) await scheduler.NextTick();
                if (_changes != seen || Players.Find(player) is null) return;
                await MeasureWater(runs, player, seconds);
            }
        }
        catch (Exception e)
        {
            log.Warn($"player {player.Value}: the water could not be measured: {e.Message}");
        }
    }

    private async Task MeasureWater(List<CellBox> runs, EntityId player, int seconds)
    {
        // The water ends below this cell.
        var line = runs.GroupBy(r => r.Y + r.SizeY).MaxBy(g => g.Sum(r => r.SizeX * r.SizeZ))!.Key;
        var poured = new HashSet<(int X, int Z)>();
        foreach (var r in runs.Where(r => r.Y + r.SizeY == line))
            for (var x = r.X; x < r.X + r.SizeX; x++) poured.Add((x, r.Z));
        int x0 = poured.Min(p => p.X) - LookAround, x1 = poured.Max(p => p.X) + LookAround, z0 = poured.Min(p => p.Z) - LookAround, z1 = poured.Max(p => p.Z) + LookAround;
        int across = x1 - x0 + 1, middle = poured.GroupBy(p => p.Z).MaxBy(g => g.Count())!.Key;
        if ((long)across * (z1 - z0 + 1) > MostLooked) return;

        const int deep = 6;
        List<double> inPoured = [], onSlope = [];
        int slope = 0, over = 0, unread = 0;
        var picture = new List<string>();
        var cut = (Ground: new StringBuilder(), Water: new StringBuilder());
        var slice = Stopwatch.StartNew();
        for (var z = z0; z <= z1; z++)
        {
            if (!Build.TryRead(new CellBox(x0, line - 1, z, across, 2, 1), out var cells))
            {
                unread += across;
                continue;
            }
            var row = new StringBuilder(across);
            for (var i = 0; i < across; i++)
            {
                if (slice.Elapsed.TotalMilliseconds >= SliceMs)
                {
                    await scheduler.NextTick();
                    slice.Restart();
                }
                var sampled = Water.Column(x0 + i, z, line - deep, line + 2);
                if (!sampled.Ok)
                {
                    unread++;
                    row.Append('?');
                    continue;
                }
                var top = sampled.Units.Count - 1;
                while (top >= 0 && sampled.Units[top] == 0) top--;
                // How far the water is above the waterline, in metres.
                double? stands = top < 0 ? null : (top - deep + sampled.Units[top] / (double)Water.UnitsPerCell) * 0.5;
                Voxel here = cells[i], above = cells[across + i];
                var isAbove = !above.IsAir || here.IsBuilding || here.Fill == 255;
                if (poured.Contains((x0 + i, z)))
                {
                    if (stands is { } s) inPoured.Add(s);
                    row.Append(stands is null ? '!' : '~');
                }
                else if (isAbove)
                {
                    if (stands is not null) over++;
                    row.Append(stands is null ? ' ' : '^');
                }
                else
                {
                    slope++;
                    if (stands is { } s) onSlope.Add(s);
                    row.Append(stands is null ? '.' : 'w');
                }
                if (z != middle) continue;
                cut.Ground.Append($"{(!above.IsAir ? 999 : here.IsAir ? 0 : here.Fill),4}");
                cut.Water.Append($"{(stands is { } h ? (int)Math.Round(h * 100) : -999),5}");
            }
            picture.Add($"  z {z} |{row}|");
        }

        static string Heights(List<double> of) => of.Count == 0 ? "" : $" at {of.Average():0.00} m ({of.Min():0.00} to {of.Max():0.00})";
        log.Info($"player {player.Value}: water {seconds} s after the build, from the waterline: {inPoured.Count} of {poured.Count} poured columns wet{Heights(inPoured)}, " +
                 $"{onSlope.Count} of {slope} on the slope beside them{Heights(onSlope)}, {over} in ground above it, unread {unread}");
        log.Info($"  z {middle} from x {x0}, fill of the ground: {cut.Ground}");
        log.Info($"  z {middle} from x {x0}, water in cm:       {cut.Water}");
        if (seconds != 6) return;
        log.Info("  ~ poured and wet, ! poured and dry, w wet slope, . dry slope, ^ wet above the waterline");
        foreach (var text in picture) log.Info(text);
    }
}
