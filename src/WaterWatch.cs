using System.Diagnostics;
using System.Text;
using Kiln;

namespace CityPlanner;

/// <summary>
/// Measures how high the water stands some time after a build and writes it to kiln.log. In one place a pool's water stood at
/// different heights although all of it had gone in, and only the settled water can show why.
/// </summary>
internal sealed partial class RoadPlanner
{
    private const double EvenMetres = 0.05; // what the game says about a surface is about 2 cm exact
    private const int DeepestLook = 24, HighestLook = 4;

    private int _changes; // builds, removals and undos so far

    private async Task WatchWater(List<CellBox> runs, EntityId player)
    {
        if (runs.Count == 0) return;
        try
        {
            var seen = _changes;
            var watch = Stopwatch.StartNew();
            foreach (var seconds in new[] { 3, 15, 60 })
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
        if (Build.Grid is not { } grid) return;
        var cell = grid.CellSize;
        var off = new Dictionary<(int X, int Z), double>();
        var slice = Stopwatch.StartNew();
        int unread = 0, dry = 0, below = 0;
        string firstBelow = "";
        foreach (var run in runs)
            for (var x = run.X; x < run.X + run.SizeX; x++)
            {
                if (slice.Elapsed.TotalMilliseconds >= SliceMs)
                {
                    await scheduler.NextTick();
                    slice.Restart();
                }
                var here = Water.Column(x, run.Z, run.Y - DeepestLook, run.Y + run.SizeY + HighestLook);
                if (!here.Ok)
                {
                    unread++;
                    continue;
                }
                var top = here.Units.Count - 1;
                while (top >= DeepestLook && here.Units[top] == 0) top--;
                if (top < DeepestLook) (dry, off[(x, run.Z)]) = (dry + 1, double.NaN);
                else off[(x, run.Z)] = (top - DeepestLook - run.SizeY + here.Units[top] / (double)Water.UnitsPerCell) * cell;

                // Water in a hollow under the bed, such as from something that was there before.
                var under = DeepestLook - 2;
                while (under >= 0 && here.Units[under] == 0) under--;
                if (under >= 0 && below++ == 0) firstBelow = $" (first {x}, {run.Y - DeepestLook + under}, {run.Z})";
            }
        if (off.Count == 0) return;

        var levels = off.Values.Where(d => !double.IsNaN(d)).Order().ToList();
        var middle = levels.Count > 0 ? levels[levels.Count / 2] : 0;
        bool IsOff(double d) => double.IsNaN(d) || Math.Abs(d - middle) > EvenMetres;
        var uneven = off.Where(p => IsOff(p.Value)).ToList();
        log.Info($"player {player.Value}: water {seconds} s after the build: {off.Count} columns, {middle:+0.00;-0.00;0.00} m from the waterline" +
                 $"{(levels.Count > 0 ? $" ({levels[0]:+0.00;-0.00;0.00} to {levels[^1]:+0.00;-0.00;0.00})" : "")}, uneven {uneven.Count}, dry {dry}, unread {unread}, " +
                 $"under the bed {below}{firstBelow}");
        if (uneven.Count == 0) return;

        // A drawing of it, a sign for each metre: . level, 1 to 9 higher and a to i lower in steps of 5 cm, # dry.
        int x0 = off.Keys.Min(k => k.X), x1 = off.Keys.Max(k => k.X), z0 = off.Keys.Min(k => k.Z), z1 = off.Keys.Max(k => k.Z);
        var step = Math.Max(2, (Math.Max(x1 - x0, z1 - z0) + 59) / 60);
        log.Info($"player {player.Value}: uneven water at x {uneven.Min(p => p.Key.X)}..{uneven.Max(p => p.Key.X)}, z {uneven.Min(p => p.Key.Z)}..{uneven.Max(p => p.Key.Z)}; " +
                 $"every {step} cells from x {x0}, z {z0}:");
        for (var z = z0; z <= z1; z += step)
        {
            var line = new StringBuilder();
            for (var x = x0; x <= x1; x += step)
                line.Append(!off.TryGetValue((x, z), out var d) ? ' ' : double.IsNaN(d) ? '#' : !IsOff(d) ? '.'
                    : (char)((d > middle ? '0' : '`') + Math.Clamp((int)Math.Round(Math.Abs(d - middle) / 0.05), 1, 9)));
            log.Info($"  z {z} |{line}|");
        }

        if (!Water.LakesAvailable || Water.Lakes() is not { Ok: true } all) return;
        foreach (var lake in all.Lakes)
            if (lake.Max.X > x0 * cell && lake.Min.X < (x1 + 1) * cell && lake.Max.Z > z0 * cell && lake.Min.Z < (z1 + 1) * cell)
                log.Info($"  {lake.DisplayName}: {lake.ColumnCount} columns, {lake.AverageSurfaceY:0.00} m{(lake.KeepHeightY is { } keep ? $", kept at {keep:0.00} m" : "")}, " +
                         $"x {lake.Min.X:0.0}..{lake.Max.X:0.0}, y {lake.Min.Y:0.0}..{lake.Max.Y:0.0}, z {lake.Min.Z:0.0}..{lake.Max.Z:0.0}");
    }
}
