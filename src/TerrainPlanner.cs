using System.Diagnostics;
using Kiln;

namespace CityPlanner;

// The server's part of the terrain tool: brings the ground to the heights that were planned. Buildings and what the planner
// built stay. As with roads, ground that is added is paid for in Survival, and ground that is dug away gives nothing.
internal sealed partial class RoadPlanner
{
    private const int MaxTerrainCells = 2_000_000;
    private const byte AnyDirt = 1; // for ground that no item is made of
    private const byte LeastOnBlock = 136; // less ground right on a building block leaves holes

    /// <summary>Ground that the game lets nobody dig: bedrock and lava.</summary>
    public static bool IsUnbreakable(byte material) => material is 5 or 16 or 34;

    private sealed record EvaluatedTerrain(EvaluatedPlan Plan, float DugCubicMetres, float FilledCubicMetres)
    {
        public string InWords =>
            $"{Plan.FootprintColumns * 0.25f:0.#} m²" +
            (DugCubicMetres >= 0.05f ? $", {DugCubicMetres:0.#} m³ dug" : "") +
            (FilledCubicMetres >= 0.05f ? $", {FilledCubicMetres:0.#} m³ filled" : "");
    }

    public async Task<(RoadPreviewResult Result, List<(uint Item, int Count)> Needs)> PreviewTerrainAsync(Player player, TerrainRequest req)
    {
        var sw = Stopwatch.StartNew();
        var eval = await EvaluateTerrainAsync(player, req, build: false);
        return (PreviewEvaluated(player, req.Seq, eval.Plan, "terrain", sw), eval.Plan.Needs);
    }

    public async Task<RoadBuildResult> BuildTerrainAsync(Player player, TerrainRequest req)
    {
        var sw = Stopwatch.StartNew();
        var eval = await EvaluateTerrainAsync(player, req, build: true);
        var said = await BuildEvaluatedAsync(player, req.Seq, req.GiveBackToChests, eval.Plan, "terrain", $"terrain, {eval.InWords}", sw);
        if (!said.Ok) return said;
        var paid = said.ItemsSpent > 0 ? $" for {said.ItemsSpent:N0} items" : "";
        var stays = eval.Plan.BuildingConflicts > 0 ? " Where something is built it stayed as it was." : "";
        return said with { Message = $"Ground shaped: {eval.InWords}{paid}.{stays}" };
    }

    private async Task<EvaluatedTerrain> EvaluateTerrainAsync(Player player, TerrainRequest req, bool build)
    {
        static EvaluatedTerrain Stop(string message, bool creative = false) => new(Error(message, creative), 0, 0);

        if (!Build.Available || Build.Grid is not { } grid)
            return Stop("World building data is unavailable.");
        if (player.Position is not { } pos)
            return Stop("Could not read your position.");
        if (FindBase(pos) is not { } zone)
            return Stop("Stand inside a Flame Altar base to plan or build.");
        var creative = Creative.IsOn(player.Entity);
        if (Refusal(player.Entity, pos) is { } refusal)
            return Stop(refusal, creative);

        var baseMin = Build.CellOf(new WorldPosition(zone.Center.X - zone.Half.X, zone.Center.Y - zone.Half.Y, zone.Center.Z - zone.Half.Z));
        var baseMax = Build.CellOf(new WorldPosition(zone.Center.X + zone.Half.X - 0.01, zone.Center.Y + zone.Half.Y - 0.01, zone.Center.Z + zone.Half.Z - 0.01));
        // The same heights as on the map that it was planned on: a roof or a cliff above them isn't looked at.
        var minY = Math.Max(0, req.OriginY);
        var maxY = Math.Min(Math.Min(8191, baseMax.Y), minY + MaxHeightCells - 1);
        if (req.OriginY < baseMin.Y || maxY <= minY || req.OriginX > baseMax.X || req.OriginZ > baseMax.Z ||
            req.OriginX + req.Width <= baseMin.X || req.OriginZ + req.Depth <= baseMin.Z)
            return Stop("The terrain was planned in another base.", creative);

        var heights = req.Heights();
        if (heights.Length == 0) return Stop("The terrain plan could not be read.", creative);
        int sizeY = maxY - minY + 1, columns = 0, outside = 0, stays = 0, placed = 0, carved = 0, ticks = 1;
        long dug = 0, filled = 0; // in fill, 255 a cell
        var costs = new Dictionary<byte, long>();
        var owed = new Dictionary<byte, long>(); // the same in Survival, also when it's planned in Creative
        var paid = new List<PaidCell>();
        var patches = build ? new BuildPatchSet(grid) : null;
        int? lowest = null, highest = null;

        var built = registry.ColumnsIn(new CellBox(req.OriginX, minY, req.OriginZ, req.Width, sizeY, req.Depth));
        var slice = Stopwatch.StartNew();
        for (var tz = 0; tz < req.Depth; tz += TileCells)
            for (var tx = 0; tx < req.Width; tx += TileCells)
            {
                // Only the part of the tile in which something changes is read.
                int x0 = int.MaxValue, z0 = int.MaxValue, x1 = -1, z1 = -1;
                for (var z = tz; z < Math.Min(req.Depth, tz + TileCells); z++)
                    for (var x = tx; x < Math.Min(req.Width, tx + TileCells); x++)
                    {
                        if (heights[z * req.Width + x] is not { } h) continue;
                        int wx = req.OriginX + x, wz = req.OriginZ + z;
                        if (wx < baseMin.X || wx > baseMax.X || wz < baseMin.Z || wz > baseMax.Z || wx < 0 || wz < 0 || wx >= grid.CellsX || wz >= grid.CellsZ)
                        {
                            heights[z * req.Width + x] = null;
                            outside++;
                            continue;
                        }
                        (x0, z0, x1, z1) = (Math.Min(x0, x), Math.Min(z0, z), Math.Max(x1, x), Math.Max(z1, z));
                    }
                if (x1 < 0) continue;

                if (slice.Elapsed.TotalMilliseconds >= SliceMs)
                {
                    await scheduler.NextTick();
                    ticks++;
                    slice.Restart();
                    if (Players.Find(player.Entity) is null) return Stop("Player left.", creative);
                }
                var box = new CellBox(req.OriginX + x0, minY, req.OriginZ + z0, x1 - x0 + 1, sizeY, z1 - z0 + 1);
                if (!Build.IsLoaded(box))
                {
                    var loaded = await Build.Load(box, TimeSpan.FromSeconds(5));
                    ticks++;
                    slice.Restart();
                    if (Players.Find(player.Entity) is null) return Stop("Player left.", creative);
                    if (!loaded) return Stop("Base terrain is still loading. Try again in a moment.", creative);
                }
                if (!Build.TryRead(box, out var cells)) return Stop("Base terrain is still loading. Try again in a moment.", creative);

                for (var z = z0; z <= z1; z++)
                    for (var x = x0; x <= x1; x++)
                        if (heights[z * req.Width + x] is { } height)
                            Shape(cells, box, x - x0, z - z0, height);
                if (placed + carved > MaxTerrainCells)
                    return Stop("Too much ground for one build. Build a smaller part first.", creative);
            }

        // One column: takes away what is above the new height, or adds ground up to it.
        void Shape(Voxel[] cells, CellBox box, int x, int z, float height)
        {
            int At(int y) => (z * box.SizeY + y - minY) * box.SizeX + x;
            int wx = box.X + x, wz = box.Z + z;
            var top = maxY;
            while (top >= minY && !IsSolid(cells[At(top)])) top--;
            if (top < minY) return;
            var surface = cells[At(top)];
            if (surface.IsBuilding || IsUnbreakable(surface.Material) || built.Contains((wx, wz)))
            {
                stays++;
                return;
            }
            height = Math.Clamp(height, minY + 1, maxY);
            if (MathF.Abs(height - TerrainPlan.HeightOf(top, surface.Fill)) <= TerrainPlan.Least) return;
            var (toCell, toFill) = TerrainPlan.CellOf(height);
            var changed = false;

            if (toCell < top || (toCell == top && toFill < surface.Fill))
            {
                for (var y = top; y >= toCell; y--)
                {
                    var old = cells[At(y)];
                    if (!IsSolid(old)) continue;
                    if (old.IsBuilding || IsUnbreakable(old.Material)) break;
                    var keeps = y > toCell ? (byte)0 : toFill;
                    if (keeps > 0 && y > minY && cells[At(y - 1)].IsBuilding) keeps = Math.Max(keeps, LeastOnBlock);
                    if (keeps >= old.Fill) break;
                    dug += old.Fill - keeps;
                    carved++;
                    changed = true;
                    patches?.Add(new CellPos(wx, y, wz), keeps == 0 ? Voxel.Air : Voxel.Of(old.Material, keeps), old);
                }
            }
            else
            {
                var payable = catalog.ItemIdFor(surface.Material) != 0 ? surface.Material : PayableUnder(cells, At, top);
                var material = creative ? surface.Material : payable;
                for (var y = top; y <= toCell; y++)
                {
                    var old = cells[At(y)];
                    var had = IsSolid(old) ? old.Fill : (byte)0;
                    var fill = y < toCell ? (byte)255 : toFill;
                    if (fill <= had) continue;
                    filled += fill - had;
                    costs[material] = costs.GetValueOrDefault(material) + fill - had;
                    owed[payable] = owed.GetValueOrDefault(payable) + fill - had;
                    placed++;
                    changed = true;
                    if (!build) continue;
                    if (!creative) paid.Add(new PaidCell(wx, (short)y, wz, material));
                    patches!.Add(new CellPos(wx, y, wz), Voxel.Of(material, fill), old);
                }
            }
            if (!changed) return;
            columns++;
            lowest = Math.Min(lowest ?? int.MaxValue, Math.Min(top, toCell));
            highest = Math.Max(highest ?? int.MinValue, Math.Max(top, toCell));
        }

        // Much of the world's ground isn't an item. What lies under it often is.
        byte PayableUnder(Voxel[] cells, Func<int, int> at, int top)
        {
            for (var y = top - 1; y >= minY; y--)
                if (cells[at(y)] is var v && v.Material is > 0 and < 128 && v.Fill > 0 && catalog.ItemIdFor(v.Material) != 0) return v.Material;
            return AnyDirt;
        }

        var demands = new List<MaterialDemand>(costs.Count);
        foreach (var (material, fill) in costs.OrderByDescending(c => c.Value))
        {
            var item = catalog.ItemIdFor(material);
            if (!creative && item == 0) return Stop($"Material {material} cannot be placed in survival mode.", creative);
            var needed = ItemsFor(material, 0, fill);
            demands.Add(new MaterialDemand(material, item, creative ? 0 : needed));
        }
        var needs = owed.Where(o => catalog.ItemIdFor(o.Key) != 0).OrderByDescending(o => o.Value).Select(o => (Item: catalog.ItemIdFor(o.Key), Count: ItemsFor(o.Key, 0, o.Value))).ToList();

        if (columns + stays > 0)
            log.Info($"player {player.Entity.Value}: terrain {(build ? "to build" : "planned")}: {columns} columns, {placed} cells to fill, {carved} to dig, Y {lowest}..{highest}, " +
                     $"{stays} stay, {outside} outside, materials {string.Join(' ', costs.Keys)}, {ticks} ticks{(build && lowest is { } lo ? PropsIn(req, lo, highest!.Value) : "")}");
        return new EvaluatedTerrain(new EvaluatedPlan
        {
            Creative = creative,
            At = pos,
            Grid = grid,
            FootprintColumns = columns,
            CellsToPlace = placed,
            CellsToCarve = carved,
            BuildingConflicts = stays,
            OutsideBaseColumns = outside,
            Demands = demands,
            Needs = needs,
            PaidCells = paid,
            Patches = patches,
        }, dug / 255f * 0.125f, filled / 255f * 0.125f);
    }

    /// <summary>For the log: the trees, stones and other things over the ground that changes. What the game does with them shows in play.</summary>
    private string PropsIn(TerrainRequest req, int lowest, int highest)
    {
        try
        {
            var props = Build.Props(new CellBox(req.OriginX, lowest - 4, req.OriginZ, req.Width, highest - lowest + 12, req.Depth), PropFilter.All);
            var kinds = props.GroupBy(p => p.TemplateName).OrderByDescending(g => g.Count()).Take(6).Select(g => $"{g.Count()} {g.Key}");
            return $", {props.Count} props near: {string.Join(", ", kinds)}";
        }
        catch (Exception e) when (e is KilnUnavailableException or BuildException)
        {
            return $", props unknown ({e.Message})";
        }
    }
}
