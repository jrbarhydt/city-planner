using System.Diagnostics;
using System.IO.Compression;
using Kiln;

namespace CityPlanner;

/// <summary>Column flags packed into each column's 4-byte topographic record.</summary>
[Flags]
internal enum TopoFlags : byte
{
    None = 0,
    Building = 1 << 0,
    Water = 1 << 1,
    Road = 1 << 2,
}

/// <summary>
/// Server-side topographic scanner for the Flame Altar base a player stands in. Reads voxels in 64x64 horizontal tiles
/// sliced across ticks (~4 ms per tick) so large bases never hitch the game. Tick thread.
/// </summary>
internal sealed class BaseScanner(MaterialCatalog catalog, Scheduler scheduler, Logger log)
{
    private const int MaxSpanCells = 320;    // 160 m across (covers Flame Altar levels 1 through 4)
    private const int MaxHeightCells = 192;  // 96 m vertical scan window around the player / base
    private const int TileCells = 64;        // 64 x 192 x 64 = 786,432 cells per read (well under Kiln's 4M limit)
    private const double SliceMs = 4.0;

    public async Task<MapSnapshot> ScanAsync(Player player, uint seq)
    {
        if (!Build.Available)
            return Fail(seq, "World building data is unavailable on this Kiln build.");

        if (player.Position is not { } pos)
            return Fail(seq, "Could not read your position.");

        var baseZone = FindBase(pos);
        if (baseZone is null)
            return Fail(seq, "Stand inside a Flame Altar base to open the City Planner map.");

        var baseName = Bases.Available && Bases.At(pos) is { Name.Length: > 0 } info ? info.Name : "Flame Altar";

        var playerCell = Build.CellOf(pos);
        var baseMin = Build.CellOf(new WorldPosition(
            baseZone.Center.X - baseZone.Half.X,
            baseZone.Center.Y - baseZone.Half.Y,
            baseZone.Center.Z - baseZone.Half.Z));
        var baseMax = Build.CellOf(new WorldPosition(
            baseZone.Center.X + baseZone.Half.X - 0.01,
            baseZone.Center.Y + baseZone.Half.Y - 0.01,
            baseZone.Center.Z + baseZone.Half.Z - 0.01));

        if (Build.Grid is not { } grid)
            return Fail(seq, "Voxel grid is not ready yet.");
        var bMinX = Math.Clamp(baseMin.X, 0, grid.CellsX - 1);
        var bMaxX = Math.Clamp(baseMax.X, bMinX, grid.CellsX - 1);
        var bMinZ = Math.Clamp(baseMin.Z, 0, grid.CellsZ - 1);
        var bMaxZ = Math.Clamp(baseMax.Z, bMinZ, grid.CellsZ - 1);

        var (minX, width) = Window(bMinX, bMaxX, playerCell.X, MaxSpanCells);
        var (minZ, depth) = Window(bMinZ, bMaxZ, playerCell.Z, MaxSpanCells);

        var minY = Math.Max(0, Math.Max(baseMin.Y, playerCell.Y - 80));
        var maxY = Math.Min(8191, Math.Min(baseMax.Y, minY + MaxHeightCells - 1));
        if (maxY < playerCell.Y + 48)
        {
            maxY = Math.Min(8191, Math.Min(baseMax.Y, playerCell.Y + 64));
            minY = Math.Max(0, Math.Max(baseMin.Y, maxY - MaxHeightCells + 1));
        }
        var sizeY = Math.Max(1, maxY - minY + 1);

        // 4 bytes per column: ushort heightQ (little-endian), byte material, byte flags.
        var raw = new byte[width * depth * 4];
        var swTotal = Stopwatch.StartNew();
        var slice = Stopwatch.StartNew();
        double workMs = 0;
        var ticks = 1;
        var solidCols = 0;
        var buildingCols = 0;
        var roadCols = 0;
        var waterCols = 0;
        var minH = int.MaxValue;
        var maxH = int.MinValue;

        for (var tz = 0; tz < depth; tz += TileCells)
        {
            var tileD = Math.Min(TileCells, depth - tz);
            for (var tx = 0; tx < width; tx += TileCells)
            {
                var tileW = Math.Min(TileCells, width - tx);
                if (slice.Elapsed.TotalMilliseconds >= SliceMs)
                {
                    workMs += slice.Elapsed.TotalMilliseconds;
                    await scheduler.NextTick();
                    if (Players.Find(player.Entity) is null)
                        return Fail(seq, "Player left during scan.");
                    ticks++;
                    slice.Restart();
                }

                // Check/load per 64xsizeYx64 tile (always <= 786k cells, safely under Kiln's 4M single-box limit for Level 3-4 bases).
                var tileBox = new CellBox(minX + tx, minY, minZ + tz, tileW, sizeY, tileD);
                if (!Build.IsLoaded(tileBox))
                {
                    workMs += slice.Elapsed.TotalMilliseconds;
                    var loaded = await Build.Load(tileBox, TimeSpan.FromSeconds(10));
                    if (Players.Find(player.Entity) is null)
                        return Fail(seq, "Player left during scan.");
                    ticks++;
                    slice.Restart();
                    if (!loaded)
                        return Fail(seq, "The base terrain is still streaming in. Try again in a moment.");
                }

                if (!Build.TryRead(tileBox, out var cells))
                    continue;

                for (var lz = 0; lz < tileD; lz++)
                {
                    var wz = tz + lz;
                    var zBase = lz * sizeY * tileW;
                    for (var lx = 0; lx < tileW; lx++)
                    {
                        var wx = tx + lx;
                        var foundY = -1;
                        Voxel top = default;
                        for (var ly = sizeY - 1; ly >= 0; ly--)
                        {
                            var v = cells[zBase + ly * tileW + lx];
                            if (IsSolid(v))
                            {
                                foundY = ly;
                                top = v;
                                break;
                            }
                        }

                        var off = (wz * width + wx) * 4;
                        if (foundY < 0) continue;

                        solidCols++;
                        var sub = top.IsBuilding ? 4 : Math.Clamp((top.Fill + 32) / 64, 1, 4);
                        var hq = (ushort)Math.Clamp(1 + foundY * 4 + sub, 1, ushort.MaxValue);
                        if (foundY < minH) minH = foundY;
                        if (foundY > maxH) maxH = foundY;

                        var flags = TopoFlags.None;
                        if (top.IsBuilding)
                        {
                            flags |= TopoFlags.Building;
                            buildingCols++;
                        }
                        else if (catalog.IsRoadTerrain(top.Material))
                        {
                            flags |= TopoFlags.Road;
                            roadCols++;
                        }

                        raw[off] = (byte)(hq & 0xFF);
                        raw[off + 1] = (byte)(hq >> 8);
                        raw[off + 2] = top.Material;
                        raw[off + 3] = (byte)flags;
                    }
                }
            }
        }

        // Coarse water check (2 m step, refined only where wet) so water pops on the map in < 2 ms.
        if (Queries.WaterAvailable)
        {
            const int step = 4;
            for (var wz = 0; wz < depth; wz += step)
            {
                if (slice.Elapsed.TotalMilliseconds >= SliceMs)
                {
                    workMs += slice.Elapsed.TotalMilliseconds;
                    await scheduler.NextTick();
                    if (Players.Find(player.Entity) is null)
                        return Fail(seq, "Player left during scan.");
                    ticks++;
                    slice.Restart();
                }

                for (var wx = 0; wx < width; wx += step)
                {
                    if (!IsWetColumn(raw, width, minX, minY, minZ, wx, wz)) continue;
                    var endZ = Math.Min(depth, wz + step);
                    var endX = Math.Min(width, wx + step);
                    for (var rz = wz; rz < endZ; rz++)
                    {
                        for (var rx = wx; rx < endX; rx++)
                        {
                            if (!IsWetColumn(raw, width, minX, minY, minZ, rx, rz)) continue;
                            raw[(rz * width + rx) * 4 + 3] |= (byte)TopoFlags.Water;
                            waterCols++;
                        }
                    }
                }
            }
        }

        workMs += slice.Elapsed.TotalMilliseconds;
        var compressed = Compress(raw);
        swTotal.Stop();

        log.Info($"player {player.Entity.Value}: scanned base '{baseName}' {width}x{depth} cells ({width * 0.5:0.#}x{depth * 0.5:0.#} m, Y {minY}..{maxY}) " +
                 $"in {workMs:0.0} ms work / {swTotal.Elapsed.TotalMilliseconds:0.0} ms wall over {ticks} ticks; " +
                 $"solid {solidCols}, buildings {buildingCols}, roads {roadCols}, water {waterCols}, " +
                 $"elev {(minH <= maxH ? $"{minY + minH}..{minY + maxH}" : "none")}, payload {compressed.Length / 1024.0:0.0} KiB");

        return new MapSnapshot(
            seq, true, "", baseName,
            minX, minY, minZ, width, depth,
            bMinX, bMaxX, bMinZ, bMaxZ,
            playerCell.X, playerCell.Y, playerCell.Z,
            compressed);
    }

    private static PlayerBase? FindBase(WorldPosition pos)
    {
        foreach (var b in Build.Bases)
            if (!b.Abandoned && b.Contains(pos)) return b;
        return null;
    }

    private static bool IsSolid(Voxel v) => v.Material >= 128 || (v.Material != 0 && v.Fill > 0);

    private static bool IsWetColumn(byte[] raw, int width, int minX, int minY, int minZ, int wx, int wz)
    {
        var off = (wz * width + wx) * 4;
        var hq = (ushort)(raw[off] | (raw[off + 1] << 8));
        if (hq == 0) return false;
        var cellY = minY + (hq - 1) / 4;
        var above = Build.CenterOf(new CellPos(minX + wx, cellY + 1, minZ + wz));
        try
        {
            var r = Queries.WaterAt(above);
            return r.Ok && r.Wet;
        }
        catch (KilnUnavailableException)
        {
            return false;
        }
    }

    private static (int Start, int Length) Window(int bMin, int bMax, int playerCell, int maxSpan)
    {
        var span = bMax - bMin + 1;
        if (span <= maxSpan) return (bMin, span);
        var start = Math.Clamp(playerCell - maxSpan / 2, bMin, bMax - maxSpan + 1);
        return (start, maxSpan);
    }

    private static byte[] Compress(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var deflate = new DeflateStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            deflate.Write(data, 0, data.Length);
        return ms.ToArray();
    }

    public static byte[] Decompress(byte[] compressed, int expectedBytes)
    {
        var output = new byte[expectedBytes];
        using var src = new MemoryStream(compressed);
        using var deflate = new DeflateStream(src, CompressionMode.Decompress);
        var total = 0;
        while (total < expectedBytes)
        {
            var n = deflate.Read(output, total, expectedBytes - total);
            if (n == 0) break;
            total += n;
        }
        return output;
    }

    private static MapSnapshot Fail(uint seq, string message) =>
        new(seq, false, message, "", 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, []);
}
