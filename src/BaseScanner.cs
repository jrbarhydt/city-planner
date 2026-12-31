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
        var fills = new byte[width * depth];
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

                        fills[wz * width + wx] = top.IsBuilding ? (byte)255 : top.Fill;
                        raw[off] = (byte)(hq & 0xFF);
                        raw[off + 1] = (byte)(hq >> 8);
                        raw[off + 2] = top.Material;
                        raw[off + 3] = (byte)flags;
                    }
                }
            }
        }

        // Water is looked for every 2 m, then column by column there and in the squares around it: its edge can lie in one whose own spot is dry.
        if (Queries.WaterAvailable)
        {
            const int step = 4;
            int squaresX = (width + step - 1) / step, squaresZ = (depth + step - 1) / step;
            var wet = new bool[squaresX * squaresZ];
            bool HasWetBeside(int sx, int sz)
            {
                for (var z = Math.Max(0, sz - 1); z <= Math.Min(squaresZ - 1, sz + 1); z++)
                    for (var x = Math.Max(0, sx - 1); x <= Math.Min(squaresX - 1, sx + 1); x++)
                        if (wet[z * squaresX + x]) return true;
                return false;
            }
            for (var sz = 0; sz < squaresZ; sz++)
                for (var sx = 0; sx < squaresX; sx++)
                    wet[sz * squaresX + sx] = IsWetColumn(raw, width, minX, minY, minZ, sx * step, sz * step);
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
                    if (!HasWetBeside(wx / step, wz / step)) continue;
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

        // Scan surface markers (tree trunks, Flame Altar, workstations, chests, beds, crops, rocks/obstacles) in one fast call.
        var markers = ScanMarkers(new CellBox(minX, minY, minZ, width, sizeY, depth));

        workMs += slice.Elapsed.TotalMilliseconds;
        var compressed = Compress(raw);
        swTotal.Stop();

        var treeCount = 0;
        var landmarkCount = 0;
        var cropCount = 0;
        var obstacleCount = 0;
        for (var i = 0; i < markers.Count; i++)
        {
            var k = markers[i].Kind;
            if (k is MapMarkerKind.Tree or MapMarkerKind.Sapling) treeCount++;
            else if (k is MapMarkerKind.Altar or MapMarkerKind.Station or MapMarkerKind.Storage or MapMarkerKind.Bed) landmarkCount++;
            else if (k == MapMarkerKind.Crop) cropCount++;
            else if (k == MapMarkerKind.Obstacle) obstacleCount++;
        }

        log.Info($"player {player.Entity.Value}: scanned base '{baseName}' {width}x{depth} cells ({width * 0.5:0.#}x{depth * 0.5:0.#} m, Y {minY}..{maxY}) " +
                 $"in {workMs:0.0} ms work / {swTotal.Elapsed.TotalMilliseconds:0.0} ms wall over {ticks} ticks; " +
                 $"solid {solidCols}, buildings {buildingCols}, roads {roadCols}, water {waterCols}, " +
                 $"markers {markers.Count} (trees {treeCount}, landmarks {landmarkCount}, crops {cropCount}, obstacles {obstacleCount}), " +
                 $"elev {(minH <= maxH ? $"{minY + minH}..{minY + maxH}" : "none")}, payload {compressed.Length / 1024.0:0.0} KiB");

        return new MapSnapshot(
            seq, true, "", baseName,
            minX, minY, minZ, width, depth,
            bMinX, bMaxX, bMinZ, bMaxZ,
            playerCell.X, playerCell.Y, playerCell.Z,
            grid.Origin.X, grid.Origin.Y, grid.Origin.Z, (float)grid.CellSize,
            compressed,
            markers,
            Compress(fills));
    }

    private List<MapMarker> ScanMarkers(CellBox scanBox)
    {
        var result = new List<MapMarker>();
        try
        {
            var props = Build.Props(scanBox, PropFilter.All);
            for (var i = 0; i < props.Count; i++)
            {
                var p = props[i];
                if (!TryClassifyMarker(p, out var kind, out var label))
                    continue;

                var cell = Build.CellOf(p.Position);

                // Deduplicate overlapping root/stage entities of the same category sitting on the same spot.
                var merged = false;
                var mergeRadius = kind is MapMarkerKind.Tree or MapMarkerKind.Sapling or MapMarkerKind.Crop ? 1 : 0;
                for (var j = 0; j < result.Count; j++)
                {
                    var prev = result[j];
                    var sameGroup = prev.Kind == kind || (prev.IsTree && (kind is MapMarkerKind.Tree or MapMarkerKind.Sapling));
                    if (!sameGroup) continue;
                    if (Math.Abs(prev.CellX - cell.X) <= mergeRadius && Math.Abs(prev.CellZ - cell.Z) <= mergeRadius)
                    {
                        if (prev.Kind == MapMarkerKind.Sapling && kind == MapMarkerKind.Tree)
                            result[j] = new MapMarker(cell.X, cell.Z, kind, label);
                        merged = true;
                        break;
                    }
                }
                if (!merged)
                    result.Add(new MapMarker(cell.X, cell.Z, kind, label));
            }
        }
        catch (Exception e) when (e is KilnUnavailableException or BuildException)
        {
            log.Info($"prop marker scan unavailable ({e.Message})");
        }
        return result;
    }

    private static bool TryClassifyMarker(PlacedProp p, out MapMarkerKind kind, out string label)
    {
        kind = MapMarkerKind.Tree;
        label = "";

        var name = p.TemplateName;
        if (string.IsNullOrEmpty(name)) return false;

        // 1. Flame Altar (exact native flag).
        if (p.Flags.HasFlag(PropFlags.Altar) || name.Contains("FlameAltar", StringComparison.OrdinalIgnoreCase))
        {
            kind = MapMarkerKind.Altar;
            label = CleanPropName(p, "Flame Altar");
            return true;
        }

        // 2. Player-placed Base Landmarks (workstations, storage chests, beds, animal feeders).
        if (p.Flags.HasFlag(PropFlags.Placed))
        {
            if (ContainsAny(name, "Storage", "Chest") && !ContainsAny(name, "Scaffold", "Lid", "Smoke", "VFX"))
            {
                kind = MapMarkerKind.Storage;
                label = CleanPropName(p, "Storage Chest");
                return true;
            }
            if (ContainsAny(name, "Workbench", "Factory", "Craftingstation", "Alchemy_Station", "Smelter", "Charcoal",
                    "Kiln", "Forge", "Loom", "Spindle", "TableSaw", "Table_Saw", "GrindMill", "Grinding", "Seedbed",
                    "Tanning", "Oven", "Fireplace", "Beehive", "Watermill", "Windmill")
                && !ContainsAny(name, "Invisible", "VFX", "Broken", "Bellows"))
            {
                kind = MapMarkerKind.Station;
                label = CleanPropName(p, "Workstation");
                return true;
            }
            if (ContainsAny(name, "_Bed_", "Bed_", "Feeder") && !ContainsAny(name, "Broken", "Table", "Seedbed", "Farmbed", "Farm_Bed"))
            {
                kind = MapMarkerKind.Bed;
                label = CleanPropName(p, name.Contains("Feeder", StringComparison.OrdinalIgnoreCase) ? "Animal Feeder" : "Bed");
                return true;
            }
        }

        // 3. Growth plants (planted trees/saplings vs. planted crops/gardens).
        if (name.Contains("Plant_Growth_", StringComparison.OrdinalIgnoreCase))
        {
            if (ContainsAny(name, "tree", "palm"))
            {
                var sap = ContainsAny(name, "seedling", "sapling");
                kind = sap ? MapMarkerKind.Sapling : MapMarkerKind.Tree;
                label = FormatTreeLabel(name, sap);
                return true;
            }
            kind = MapMarkerKind.Crop;
            label = FormatCropLabel(p, name);
            return true;
        }

        // 4. Standing wild trees & palms.
        var isScatter = name.StartsWith("Scatter_Loot_", StringComparison.OrdinalIgnoreCase);
        var isEnv = name.StartsWith("Env_", StringComparison.OrdinalIgnoreCase);
        if (isScatter || isEnv)
        {
            // Large surface obstacles (giant mushrooms, ruined trees, large boulders/pillars/crystals).
            if (ContainsAny(name, "Mushrooms_0", "Mushroom_0", "Tree_Ruined", "Boulder", "Stalagmite", "IcePillar", "Crystal_0")
                && !ContainsAny(name, "donotplace", "vfx"))
            {
                kind = MapMarkerKind.Obstacle;
                label = FormatObstacleLabel(name);
                return true;
            }

            if (ContainsAny(name, "stump", "fallen", "branch", "woodpile", "bush", "shrub", "moss", "flower", "mushroom",
                    "berry", "plantfiber", "frame", "door", "bed", "chair", "table", "window", "fence", "roof", "wall",
                    "boardwalk", "crate", "basket", "totem", "bowl", "christmas", "skillpoint", "donotplace"))
                return false;

            if (isScatter)
            {
                if (!ContainsAny(name, "tree", "palm", "bananaplant", "birch", "conifer", "hornbeam", "cedar", "cypress", "oak", "pine", "willow"))
                    return false;
            }
            else if (!ContainsAny(name, "_tree_", "palm"))
            {
                return false;
            }

            var isSapling = ContainsAny(name, "seedling", "sapling");
            kind = isSapling ? MapMarkerKind.Sapling : MapMarkerKind.Tree;
            label = FormatTreeLabel(name, isSapling);
            return true;
        }

        return false;
    }

    private static string CleanPropName(PlacedProp p, string fallback)
    {
        if (p.ItemId != 0 && Items.DisplayName(new ItemId(p.ItemId)) is { Length: > 0 } itemName)
            return itemName;
        var disp = p.DisplayName;
        if (!string.IsNullOrWhiteSpace(disp) && !disp.Contains('_'))
            return disp;
        return fallback;
    }

    private static string FormatCropLabel(PlacedProp p, string templateName)
    {
        if (p.ItemId != 0 && Items.DisplayName(new ItemId(p.ItemId)) is { Length: > 0 } itemName)
            return itemName;
        var idx = templateName.IndexOf("Plant_Growth_", StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            var rest = templateName[(idx + "Plant_Growth_".Length)..];
            var cut = rest.IndexOf('_');
            if (cut > 0) rest = rest[..cut];
            if (rest.Length > 0) return $"{rest} Crop";
        }
        return "Planted Crop";
    }

    private static string FormatObstacleLabel(string templateName) =>
        templateName.Contains("Mushroom", StringComparison.OrdinalIgnoreCase) ? "Giant Mushroom" :
        templateName.Contains("Ruined", StringComparison.OrdinalIgnoreCase) ? "Ruined Tree" :
        templateName.Contains("Crystal", StringComparison.OrdinalIgnoreCase) ? "Crystal Formation" :
        templateName.Contains("Ice", StringComparison.OrdinalIgnoreCase) ? "Ice Pillar" :
        templateName.Contains("Stalagmite", StringComparison.OrdinalIgnoreCase) ? "Stalagmite" :
        "Boulder";

    private static bool ContainsAny(string haystack, params string[] needles)
    {
        for (var i = 0; i < needles.Length; i++)
            if (haystack.Contains(needles[i], StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private static string FormatTreeLabel(string templateName, bool isSapling)
    {
        string species =
            templateName.Contains("ResinTree", StringComparison.OrdinalIgnoreCase) ? "Resin Tree" :
            templateName.Contains("LivingBirch", StringComparison.OrdinalIgnoreCase) ? "Living Birch" :
            templateName.Contains("Birch", StringComparison.OrdinalIgnoreCase) ? "Birch Tree" :
            templateName.Contains("Conifer", StringComparison.OrdinalIgnoreCase) ? "Conifer Tree" :
            templateName.Contains("Hornbeam", StringComparison.OrdinalIgnoreCase) ? "Hornbeam Tree" :
            templateName.Contains("Mangrove", StringComparison.OrdinalIgnoreCase) ? "Mangrove Tree" :
            templateName.Contains("Datepalm", StringComparison.OrdinalIgnoreCase) ? "Date Palm" :
            templateName.Contains("Coconutpalm", StringComparison.OrdinalIgnoreCase) ? "Coconut Palm" :
            templateName.Contains("Licualapalm", StringComparison.OrdinalIgnoreCase) ? "Licuala Palm" :
            templateName.Contains("Coffeetree", StringComparison.OrdinalIgnoreCase) ? "Coffee Tree" :
            templateName.Contains("Bananaplant", StringComparison.OrdinalIgnoreCase) ? "Banana Tree" :
            templateName.Contains("Treefern", StringComparison.OrdinalIgnoreCase) ? "Tree Fern" :
            templateName.Contains("TallTrees", StringComparison.OrdinalIgnoreCase) || templateName.Contains("Tall_Trees", StringComparison.OrdinalIgnoreCase) ? "Giant Tree" :
            templateName.Contains("Deepforest", StringComparison.OrdinalIgnoreCase) || templateName.Contains("Deepwoods", StringComparison.OrdinalIgnoreCase) ? "Revelwood Tree" :
            templateName.Contains("Coldheights", StringComparison.OrdinalIgnoreCase) ? "Alpine Tree" :
            templateName.Contains("Grassland", StringComparison.OrdinalIgnoreCase) || templateName.Contains("Greenhillzone", StringComparison.OrdinalIgnoreCase) ? "Oak Tree" :
            templateName.Contains("Steppes", StringComparison.OrdinalIgnoreCase) ? "Nomad Tree" :
            templateName.Contains("Wetland", StringComparison.OrdinalIgnoreCase) ? "Mire Tree" :
            "Tree";
        return isSapling ? $"{species} Sapling" : species;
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
        var cellY = minY + (hq - 2) / 4; // the highest one with ground in it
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

    public static byte[] Compress(byte[] data)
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
        new(seq, false, message, "", 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0.5f, [], []);
}
