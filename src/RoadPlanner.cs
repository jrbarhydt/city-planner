using System.Collections;
using System.Diagnostics;
using Kiln;

namespace CityPlanner;

/// <summary>
/// Server-side road planner, builder, and session undo manager. Supports full multi-material road cross-sections
/// (roadway, curbs, sidewalks, center trim/median, retaining-wall foundation, drop-off parapet), atomic
/// <see cref="BuildPatchSet"/> + <see cref="BuildTransaction"/> building, shared-stock on-the-spot crafting, and
/// complete per-material refunds on session undo. Tick thread.
/// </summary>
internal sealed partial class RoadPlanner(
    MaterialCatalog catalog,
    RoadRecipes recipes,
    PlannerRegistry registry,
    Func<PlannerServerConfig> serverConfig,
    Scheduler scheduler,
    Logger log)
{
    public const string BuildLabel = "city-planner road";

    private const int TileCells = 64;
    private const int MaxHeightCells = 192;
    private const int MaxSpanCells = 360;
    private const double SliceMs = 4.0;
    private const int MaxFootprintColumns = 32_768;
    private const int PatchBlocksPerTick = 16;
    private const int MaxUndoDepth = 20;
    private const int LowestRoomCells = 4; // a player needs 2 m to stand

    private readonly record struct PaidMaterial(byte MaterialId, uint ItemId, int Count);

    /// <summary>One cell that was paid for, and what it was paid as.</summary>
    private readonly record struct PaidCell(int X, short Y, int Z, byte Material);

    private sealed record BuiltRoad(
        long JournalId,
        List<PaidMaterial> PaidItems,
        WorldPosition At,
        PaidCell[] PaidCells,
        PlannedItems? PlanBefore = null, // when it was a part of a plan
        PlannedItems? Rest = null)       // what stayed planned then
    {
        /// <summary>Where a canal, moat or pond that was changed or deleted had its water.</summary>
        public List<CellBox> WaterBefore { get; init; } = [];
    }

    private readonly record struct MaterialDemand(byte MaterialId, uint ItemId, int ItemsNeeded);

    /// <summary>How much of a material <paramref name="cell"/> holds: a block is one, ground is counted by how full it is.</summary>
    private static int AmountIn(Voxel cell) => cell.IsBuilding ? 1 : cell.Fill;

    private readonly Dictionary<EntityId, List<BuiltRoad>> _history = [];

    public int UndoCount(EntityId player) => _history.TryGetValue(player, out var list) ? list.Count : 0;

    public void Forget(EntityId player) => _history.Remove(player);

    // ---- Shared road plan evaluation ----

    private sealed class EvaluatedPlan
    {
        public string? Error { get; init; }
        public bool Creative { get; init; }
        public WorldPosition At { get; init; }
        public VoxelGrid? Grid { get; init; }
        public int FootprintColumns { get; init; }
        public int CellsToPlace { get; init; }
        public int CellsToCarve { get; init; }
        public int WaterCellsToFill { get; init; }
        public int BuildingConflicts { get; init; }
        /// <summary>The columns where blocks that a player built stay and are seen, and the highest such block.</summary>
        public IReadOnlyDictionary<(int X, int Z), (int Y, byte Material)> InTheWay { get; init; } = new Dictionary<(int X, int Z), (int Y, byte Material)>();
        public int OutsideBaseColumns { get; init; }
        public float TotalLengthMetres { get; init; }
        public float MaxSlopePercent { get; init; }
        public string WaterWarning { get; init; } = "";
        public List<MaterialDemand> Demands { get; init; } = [];
        /// <summary>What it takes in Survival, also while the player is in Creative.</summary>
        public List<(uint Item, int Count)> Needs { get; init; } = [];
        public List<PaidCell> PaidCells { get; init; } = [];
        public BuildPatchSet? Patches { get; init; }
        public List<CellBox> WaterRuns { get; init; } = [];
        /// <summary>Everything that was dug out for the canals, moats and ponds that are being changed.</summary>
        public List<CellBox> WasDug { get; init; } = [];
        public List<CellBox> OldWater { get; init; } = [];
        public HashSet<long> ReplacedEntryIds { get; init; } = [];
        public List<PlannerRegistry.BuiltItemCapture> NetworkCaptures { get; init; } = [];
        public List<(long EntryId, PlannerRegistry.StoredVoxelDiff Cell)> Given { get; init; } = [];
        /// <summary>What has to be paid for, by item (a plot is -1 less its place) and how far along it, in steps.</summary>
        public Dictionary<(int Owner, int Step, byte Material), (int Blocks, long Fill)> Costs { get; init; } = [];
    }

    /// <summary>Where a built canal or moat had its water: what was dug out for it, but for <paramref name="keep"/>.</summary>
    private static List<CellBox> OldWaterRuns(IEnumerable<PlannerRegistry.StoredVoxelDiff> diffs, HashSet<(int X, int Y, int Z)> keep, CellPos min, CellPos max)
    {
        var dug = diffs
            .Where(d => d.X > min.X && d.X < max.X && d.Z > min.Z && d.Z < max.Z && d.Y >= min.Y && d.Y <= max.Y && !keep.Contains((d.X, d.Y, d.Z)))
            .Select(d => (d.X, d.Y, d.Z)).Distinct().OrderBy(d => d.X).ThenBy(d => d.Z).ThenBy(d => d.Y);
        var cols = new List<(int X, int Z, int YMin, int YMax)>();
        foreach (var (x, y, z) in dug)
        {
            if (cols.Count > 0 && cols[^1] is var last && last.X == x && last.Z == z && last.YMax == y) cols[^1] = last with { YMax = y + 1 };
            else cols.Add((x, z, y, y + 1));
        }
        return CoalesceWaterRuns(cols);
    }

    private static List<CellBox> CoalesceWaterRuns(List<(int X, int Z, int YMin, int YMax)> cols)
    {
        cols.Sort((a, b) =>
        {
            var c = a.Z.CompareTo(b.Z);
            if (c != 0) return c;
            c = a.YMin.CompareTo(b.YMin);
            if (c != 0) return c;
            c = a.YMax.CompareTo(b.YMax);
            if (c != 0) return c;
            return a.X.CompareTo(b.X);
        });

        var runs = new List<CellBox>();
        var i = 0;
        while (i < cols.Count)
        {
            var first = cols[i];
            var endX = first.X;
            var j = i + 1;
            while (j < cols.Count &&
                   cols[j].Z == first.Z &&
                   cols[j].YMin == first.YMin &&
                   cols[j].YMax == first.YMax &&
                   cols[j].X == endX + 1)
            {
                endX = cols[j].X;
                j++;
            }
            runs.Add(new CellBox(first.X, first.YMin, first.Z, endX - first.X + 1, first.YMax - first.YMin, 1));
            i = j;
        }
        return runs;
    }

    // ---- Preview ----

    /// <returns>What the player sees, and the items the plan takes in Survival.</returns>
    public async Task<(RoadPreviewResult Result, List<(uint Item, int Count)> Needs)> PreviewBlueprintAsync(Player player, BlueprintPreviewRequest req)
    {
        var sw = Stopwatch.StartNew();
        foreach (var chain in req.Chains) chain.Reach = PlannedChain.Whole;
        var parts = PartsOf(player, req.Chains, req.Plots);
        var eval = await EvaluateBlueprintAsync(player, req.Chains, req.Plots, buildPatches: false, parts?.Along);
        var result = PreviewEvaluated(player, req.Seq, eval, "blueprint", sw);
        if (parts is null || !result.Ok || result.AllAffordable) return (result, eval.Needs);
        var stage = await FindStageAsync(player, parts, eval, buildPatches: false);
        return (result with { Stage = stage?.Told }, eval.Needs);
    }

    private RoadPreviewResult PreviewEvaluated(Player player, uint seq, EvaluatedPlan eval, string kindLabel, Stopwatch sw)
    {
        if (eval.Error is not null)
            return new RoadPreviewResult(seq, false, eval.Error, eval.Creative, 0, 0, 0, 0, 0, 0, 0f, 0f, false, false, "", []);

        var costLines = new List<MaterialCostLine>(eval.Demands.Count);
        var allAffordable = true;
        var anyNeedsCraft = false;

        if (eval.Creative)
        {
            foreach (var d in eval.Demands)
                costLines.Add(new MaterialCostLine(d.MaterialId, d.ItemId, 0, 0, 0, 0, false, 0, ""));
        }
        else if (eval.Demands.Count > 0)
        {
            var chests = ChestsFor(player.Entity, eval.At, deposit: false);
            var sharedStock = new Dictionary<uint, int>();
            var stockByDemand = new (int Bag, int Base, int Other)[eval.Demands.Count];

            // First reserve any finished pieces the player will consume directly so crafting never double-counts them.
            for (var i = 0; i < eval.Demands.Count; i++)
            {
                var d = eval.Demands[i];
                var s = d.ItemId != 0 ? CountStock(player.Entity, eval.At, new ItemId(d.ItemId)) : (0, 0, 0);
                stockByDemand[i] = s;
                if (d.ItemId != 0)
                {
                    var total = s.Item1 + s.Item2 + s.Item3;
                    var consume = Math.Min(total, d.ItemsNeeded);
                    sharedStock[d.ItemId] = Math.Max(0, total - consume);
                }
            }

            for (var i = 0; i < eval.Demands.Count; i++)
            {
                var d = eval.Demands[i];
                var (inBag, inBase, inOther) = stockByDemand[i];
                var have = inBag + inBase + inOther;
                var canCraft = false;
                var craftOut = 0;
                var craftSummary = "";

                if (d.ItemsNeeded > have && d.ItemId != 0)
                {
                    var shortfall = d.ItemsNeeded - have;
                    var plan = recipes.PlanCraft(player, d.ItemId, shortfall, chests, sharedStock);
                    canCraft = plan.CanCraft;
                    craftOut = plan.TotalProduced;
                    craftSummary = plan.Summary;
                    if (canCraft) anyNeedsCraft = true;
                    else allAffordable = false;
                }

                costLines.Add(new MaterialCostLine(
                    d.MaterialId, d.ItemId, d.ItemsNeeded,
                    inBag, inBase, inOther,
                    canCraft, craftOut, craftSummary));
            }
        }

        sw.Stop();
        if (eval.FootprintColumns > 0)
        {
            log.Info($"player {player.Entity.Value}: {kindLabel} preview {eval.FootprintColumns} cols, " +
                     $"place {eval.CellsToPlace}, carve {eval.CellsToCarve}, water {eval.WaterCellsToFill}, " +
                     $"buildings {eval.BuildingConflicts}, mats {costLines.Count}, affordable {allAffordable}" +
                     $" in {sw.Elapsed.TotalMilliseconds:0.0} ms{(eval.InTheWay.Count > 0 ? $", in the way at {string.Join(' ', eval.InTheWay.Take(8).Select(b => $"({b.Key.X}, {b.Value.Y}, {b.Key.Z}: {b.Value.Material})"))}" : "")}");
        }

        return new RoadPreviewResult(
            seq, true, "", eval.Creative,
            eval.FootprintColumns, eval.CellsToPlace, eval.CellsToCarve, eval.WaterCellsToFill, eval.BuildingConflicts, eval.OutsideBaseColumns,
            eval.TotalLengthMetres, eval.MaxSlopePercent,
            allAffordable, anyNeedsCraft, eval.WaterWarning, costLines, InTheWay: [.. eval.InTheWay.Keys.Take(RoadPreviewResult.MaxInTheWay)]);
    }

    // ---- Build ----

    public async Task<RoadBuildResult> BuildBlueprintAsync(Player player, BlueprintBuildRequest req)
    {
        var sw = Stopwatch.StartNew();
        foreach (var chain in req.Chains) chain.Reach = PlannedChain.Whole;
        var parts = PartsOf(player, req.Chains, req.Plots);
        var eval = await EvaluateBlueprintAsync(player, req.Chains, req.Plots, buildPatches: true, req.Part ? parts?.Along : null);
        if (req.Part && parts is not null && eval.Error is null && !CanPay(player, eval.Demands, HaveOf(player, eval.At)) &&
            await FindStageAsync(player, parts, eval, buildPatches: true) is { } stage)
        {
            var said = await BuildEvaluatedAsync(player, req.Seq, req.GiveBackToChests, stage.Eval, "part of a plan", stage.Told.InWords(), sw, PlanOf(req));
            if (!said.Ok) return said;
            var rest = RestAfter(parts, stage);
            if (_history.TryGetValue(player.Entity, out var builds)) builds[^1] = builds[^1] with { Rest = rest };
            return said with { Rest = rest, Message = said.Message + " The rest stays planned." };
        }
        var hasRoads = req.Chains.Any(c => !c.Profile.HasWater && !c.Profile.LevelElevation && !c.Profile.IsBridge && c.Chain.Points.Count >= 2);
        var hasCanals = req.Chains.Any(c => (c.Profile.HasWater || c.Profile.LevelElevation) && c.Chain.Points.Count >= 2);
        var hasBridges = req.Chains.Any(c => c.Profile.IsBridge && c.Chain.Points.Count >= 2);
        var hasPlots = req.Plots.Any(p => p.Shape.Points.Count >= 3);
        var kinds = (hasRoads ? 1 : 0) + (hasCanals ? 1 : 0) + (hasBridges ? 1 : 0) + (hasPlots ? 1 : 0);
        var kind = kinds > 1 ? "blueprint" : hasBridges ? "bridge" : hasCanals ? "canal" : hasPlots ? "plot" : "road";
        var metric = kinds > 1
            ? "city plan"
            : hasPlots
                ? $"{eval.TotalLengthMetres:0.#} m² plot"
                : $"{eval.TotalLengthMetres:0.#} m {kind}";
        // The last part of a plan: undone, the plan is back as it was before it.
        var goesOn = req.Chains.Any(c => registry.IsBuilt(c, out _)) || req.Plots.Any(registry.IsBuilt) ||
            _history.TryGetValue(player.Entity, out var before) && before.Any(b => b.Rest is { } rest && HasAnyOf(rest, req.Chains, req.Plots));
        return await BuildEvaluatedAsync(player, req.Seq, req.GiveBackToChests, eval, kind, metric, sw, goesOn ? PlanOf(req) : null);
    }

    public List<BuiltNetworkItem> GetNetworkForPlayer(Player player)
    {
        if (!Build.Available || player.Position is not { } pos) return [];
        var baseZone = FindBase(pos);
        if (baseZone is null) return [];
        var bMin = Build.CellOf(new WorldPosition(
            baseZone.Center.X - baseZone.Half.X,
            baseZone.Center.Y - baseZone.Half.Y,
            baseZone.Center.Z - baseZone.Half.Z));
        var bMax = Build.CellOf(new WorldPosition(
            baseZone.Center.X + baseZone.Half.X - 0.01,
            baseZone.Center.Y + baseZone.Half.Y - 0.01,
            baseZone.Center.Z + baseZone.Half.Z - 0.01));
        return registry.InLayers(registry.GetItemsInBounds(bMin.X, bMax.X, bMin.Z, bMax.Z));
    }

    /// <summary>Locks a built item or unlocks it. Gives the reason when that can't be.</summary>
    public string? LockNetworkItem(Player player, NetworkLockRequest req)
    {
        if (player.Position is not { } pos || FindBase(pos) is null) return "Stand inside a Flame Altar base to edit built items.";
        if (Refusal(player.Entity, pos) is { } refusal) return refusal;
        if (!registry.SetLocked(req.EntryId, req.Locked)) return "That built item is no longer in the registry.";
        log.Info($"player {player.Entity.Value}: {(req.Locked ? "locked" : "unlocked")} network item #{req.EntryId}");
        return null;
    }

    /// <summary>Gives a built item another name. Gives the reason when that can't be.</summary>
    public string? RenameNetworkItem(Player player, NetworkRenameRequest req)
    {
        if (player.Position is not { } pos || FindBase(pos) is null) return "Stand inside a Flame Altar base to edit built items.";
        if (Refusal(player.Entity, pos) is { } refusal) return refusal;
        return registry.SetName(req.EntryId, req.Name) ? null : "That built item is no longer in the registry.";
    }

    public async Task<RoadBuildResult> RemoveNetworkItemAsync(Player player, NetworkRemoveRequest req)
    {
        if (!Build.Available || Build.Grid is not { } grid)
            return new RoadBuildResult(req.Seq, false, "World building data is unavailable.", 0, 0, 0, UndoCount(player.Entity));
        if (player.Position is not { } pos)
            return new RoadBuildResult(req.Seq, false, "Could not read your position.", 0, 0, 0, UndoCount(player.Entity));
        var baseZone = FindBase(pos);
        if (baseZone is null)
            return new RoadBuildResult(req.Seq, false, "Stand inside a Flame Altar base to edit built items.", 0, 0, 0, UndoCount(player.Entity));
        if (Refusal(player.Entity, pos) is { } refusal)
            return new RoadBuildResult(req.Seq, false, refusal, 0, 0, 0, UndoCount(player.Entity));
        if (!registry.TryGetRecord(req.EntryId, out var rec) || rec is null)
            return new RoadBuildResult(req.Seq, false, "That built item is no longer in the registry.", 0, 0, 0, UndoCount(player.Entity));
        var called = PlannerRegistry.LabelOf(rec);
        if (rec.Locked)
            return new RoadBuildResult(req.Seq, false, $"{called} is locked. Unlock it to delete it.", 0, 0, 0, UndoCount(player.Entity));

        if (!registry.KnowsCells(req.EntryId))
        {
            registry.RecordBlueprintBuild(0, [req.EntryId], []);
            log.Info($"player {player.Entity.Value}: took network item #{req.EntryId} ({called}) off the map; its cells aren't known");
            return new RoadBuildResult(req.Seq, true, $"Took {called} off the map. Its blocks stay: it was too large for an earlier version to remember what was there before.",
                0, 0, 0, UndoCount(player.Entity));
        }

        var sw = Stopwatch.StartNew();
        var taken = registry.TakeOut([req.EntryId]);
        var diffs = taken.Reverts.SelectMany(r => r.Cells).ToList();
        var patches = new BuildPatchSet(grid);
        var reverted = 0;
        var kept = 0;

        if (diffs.Count > 0)
        {
            int minX = int.MaxValue, maxX = int.MinValue;
            int minY = int.MaxValue, maxY = int.MinValue;
            int minZ = int.MaxValue, maxZ = int.MinValue;
            foreach (var d in diffs)
            {
                if (d.X < minX) minX = d.X; if (d.X > maxX) maxX = d.X;
                if (d.Y < minY) minY = d.Y; if (d.Y > maxY) maxY = d.Y;
                if (d.Z < minZ) minZ = d.Z; if (d.Z > maxZ) maxZ = d.Z;
            }
            var box = new CellBox(minX, minY, minZ, maxX - minX + 1, maxY - minY + 1, maxZ - minZ + 1);
            if ((!Build.IsLoaded(box) && !await Build.Load(box, TimeSpan.FromSeconds(5))) || !Build.TryRead(box, out var cells))
                return new RoadBuildResult(req.Seq, false, "Base terrain is still loading. Try again in a moment.", 0, 0, 0, UndoCount(player.Entity));
            foreach (var d in diffs)
            {
                var cur = cells[((d.Z - minZ) * box.SizeY + d.Y - minY) * box.SizeX + d.X - minX];
                if (!d.LeftAlone(cur))
                {
                    kept++;
                    continue;
                }
                if (IsAsBefore(cur, d.Old)) continue;
                patches.Add(new CellPos(d.X, d.Y, d.Z), d.Old, cur);
                reverted++;
            }
        }

        // The water of a canal or moat goes too. There may be other water beside it.
        var oldWater = !Water.Available || taken.Wet.Count == 0 ? [] : OldWaterRuns(taken.Wet, [],
            Build.CellOf(new WorldPosition(baseZone.Center.X - baseZone.Half.X, baseZone.Center.Y - baseZone.Half.Y, baseZone.Center.Z - baseZone.Half.Z)),
            Build.CellOf(new WorldPosition(baseZone.Center.X + baseZone.Half.X - 0.01, baseZone.Center.Y + baseZone.Half.Y - 0.01, baseZone.Center.Z + baseZone.Half.Z - 0.01)));

        var waterBefore = await WetIn(oldWater);
        long journalId = 0;
        if (reverted > 0 || oldWater.Count > 0)
        {
            string? abortReason = null;
            using (var tx = Build.BeginTransaction(new BuildOptions
            {
                Actor = player.Entity,
                Flags = BuildFlags.InBases | BuildFlags.GameSave | BuildFlags.RespectZones,
                Label = "city-planner remove",
            }))
            {
                try
                {
                    foreach (var box in oldWater)
                        await Water.Clear(box, new WaterOptions
                        {
                            Actor = player.Entity, Flags = tx.Options.Flags, Transaction = tx, Journal = true, Label = "city-planner remove", ColumnsPerStep = 64,
                        });
                    if (reverted > 0)
                        (abortReason, _, _) = await Apply(patches, tx.Options, player.Entity, "Remove");
                }
                catch (Exception e)
                {
                    abortReason = "Remove failed. See kiln.log for details.";
                    log.Warn($"player {player.Entity.Value}: removing network item #{req.EntryId} failed: {e}");
                }
                journalId = tx.Commit();
            }
            if (abortReason is not null)
            {
                if (journalId != 0) await Build.UndoEntry(journalId);
                await PourBack(player.Entity, waterBefore);
                return new RoadBuildResult(req.Seq, false, abortReason, 0, 0, 0, UndoCount(player.Entity));
            }
        }

        if (journalId != 0)
            RememberBuild(player.Entity, new BuiltRoad(journalId, [], pos, []) { WaterBefore = waterBefore });
        registry.RecordBlueprintBuild(journalId, [req.EntryId], []);
        sw.Stop();
        log.Info($"player {player.Entity.Value}: removed network item #{req.EntryId} ({called}), reverted {reverted} voxels (kept {kept} player edits), journal {journalId} in {sw.Elapsed.TotalMilliseconds:0.0} ms");

        var msg = kept > 0
            ? $"Removed {called} ({reverted} voxels restored, {kept} newer edits kept)."
            : $"Removed {called} ({reverted} voxels restored).";
        return new RoadBuildResult(req.Seq, true, msg, 0, reverted, 0, UndoCount(player.Entity));
    }

    /// <summary>Puts prepared changes into the world, some every tick. Gives the reason when it had to stop halfway.</summary>
    private async Task<(string? Stopped, long Changed, int Ticks)> Apply(BuildPatchSet patches, BuildOptions options, EntityId player, string what)
    {
        var waitTicks = 0;
        for (var ticks = 1; ; ticks++)
        {
            var progress = Build.ApplyPatches(patches, PatchBlocksPerTick, options);
            if (progress.Refused) return ($"{what} refused: {progress.Reason}", progress.CellsChanged, ticks);
            if (progress.Done) return (null, progress.CellsChanged, ticks);
            if (progress.Waiting && ++waitTicks > 200) return ("Timed out waiting for base terrain to load.", progress.CellsChanged, ticks);
            await scheduler.NextTick();
            if (Players.Find(player) is null) return ($"Player left during {what.ToLowerInvariant()}.", progress.CellsChanged, ticks);
        }
    }

    private async Task<RoadBuildResult> BuildEvaluatedAsync(
        Player player,
        uint seq,
        bool giveBackToChests,
        EvaluatedPlan eval,
        string buildKindLabel,
        string metricLabel,
        Stopwatch sw,
        PlannedItems? planBefore = null)
    {
        if (eval.Error is not null)
            return new RoadBuildResult(seq, false, eval.Error, 0, 0, 0, UndoCount(player.Entity));

        var hasVoxelChanges = eval.Patches is not null && eval.Patches.Cells > 0;
        var hasWaterFill = eval.WaterRuns.Count > 0 && Water.Available;
        if (!hasVoxelChanges && !hasWaterFill)
        {
            // Such as one that lies at the build level already, and now belongs there.
            var noted = eval.NetworkCaptures.Count > 0 && registry.NoteAnew(eval.NetworkCaptures);
            return new RoadBuildResult(seq, noted, noted ? "No blocks had to change." : "Nothing to change along that plan.", 0, 0, 0, UndoCount(player.Entity));
        }

        var ledger = new ItemLedger(log);
        var paidItems = new List<PaidMaterial>(eval.Demands.Count);
        var totalPaid = 0;
        var totalCrafted = 0;
        var built = false; // from then on the materials are spent

        try
        {
            // 1. Pay all required materials (Bag -> Base Magic Chests -> Other Bases' Magic Chests), crafting shortfalls on the spot.
            if (!eval.Creative && eval.Demands.Count > 0)
            {
                var chests = ChestsFor(player.Entity, eval.At, deposit: false);
                var depositChests = ChestsFor(player.Entity, eval.At, deposit: true);
                var sharedStock = new Dictionary<uint, int>();
                var stockByDemand = new int[eval.Demands.Count];

                for (var i = 0; i < eval.Demands.Count; i++)
                {
                    var d = eval.Demands[i];
                    var (b, bc, oc) = CountStock(player.Entity, eval.At, new ItemId(d.ItemId));
                    var have = b + bc + oc;
                    stockByDemand[i] = have;
                    sharedStock[d.ItemId] = Math.Max(0, have - Math.Min(have, d.ItemsNeeded));
                }

                // Plan all crafts before mutating inventories so any shortfall aborts cleanly without touching items.
                var craftPlans = new RoadRecipes.CraftPlan?[eval.Demands.Count];
                for (var i = 0; i < eval.Demands.Count; i++)
                {
                    var d = eval.Demands[i];
                    if (d.ItemsNeeded <= stockByDemand[i]) continue;
                    var missing = d.ItemsNeeded - stockByDemand[i];
                    var plan = recipes.PlanCraft(player, d.ItemId, missing, chests, sharedStock);
                    if (!plan.CanCraft)
                    {
                        var matName = Items.DisplayName(new ItemId(d.ItemId)) ?? $"Material {d.MaterialId}";
                        var reason = plan.Summary.Length > 0 ? $" ({plan.Summary})" : "";
                        return new RoadBuildResult(seq, false, $"Need {d.ItemsNeeded} {matName}, short {missing}{reason}.", 0, 0, 0, UndoCount(player.Entity));
                    }
                    craftPlans[i] = plan;
                }

                // Execute all takes & surplus deposits inside the single rollback-capable ItemLedger.
                for (var i = 0; i < eval.Demands.Count; i++)
                {
                    var d = eval.Demands[i];
                    if (d.ItemsNeeded <= 0) continue;
                    var roadItem = new ItemId(d.ItemId);
                    var matName = Items.DisplayName(roadItem) ?? $"Material {d.MaterialId}";
                    var plan = craftPlans[i];

                    if (plan is null)
                    {
                        var shortfall = await ledger.Take(player.Entity, chests, roadItem, d.ItemsNeeded);
                        if (shortfall != 0)
                        {
                            await ledger.Rollback();
                            var msg = shortfall < 0
                                ? $"Could not take {matName} from your inventory. Try again."
                                : $"Need {d.ItemsNeeded} {matName}, and you are {shortfall} short.";
                            return new RoadBuildResult(seq, false, msg, 0, 0, 0, UndoCount(player.Entity));
                        }
                    }
                    else
                    {
                        var have = stockByDemand[i];
                        var missing = d.ItemsNeeded - have;

                        foreach (var (ingItem, ingCount) in plan.Ingredients)
                        {
                            var missIng = await ledger.Take(player.Entity, chests, new ItemId(ingItem), ingCount);
                            if (missIng != 0)
                            {
                                await ledger.Rollback();
                                var ingName = Items.DisplayName(new ItemId(ingItem)) ?? $"0x{ingItem:x8}";
                                return new RoadBuildResult(seq, false, $"Could not take {ingCount} {ingName} to craft {matName}.", 0, 0, 0, UndoCount(player.Entity));
                            }
                        }

                        if (have > 0)
                        {
                            var missHave = await ledger.Take(player.Entity, chests, roadItem, have);
                            if (missHave != 0)
                            {
                                await ledger.Rollback();
                                return new RoadBuildResult(seq, false, $"Could not take {have} {matName} from your inventory. Try again.", 0, 0, 0, UndoCount(player.Entity));
                            }
                        }

                        var surplus = plan.TotalProduced - missing;
                        if (surplus > 0)
                        {
                            var unfitted = await ledger.Put(player.Entity, depositChests, roadItem, surplus, giveBackToChests, notify: false);
                            if (unfitted > 0)
                                log.Info($"player {player.Entity.Value}: {unfitted} surplus crafted {matName} did not fit in bag/chests");
                        }

                        totalCrafted += plan.TotalProduced;
                    }

                    paidItems.Add(new PaidMaterial(d.MaterialId, d.ItemId, d.ItemsNeeded));
                    totalPaid += d.ItemsNeeded;
                }
            }

            // 2. Apply all voxel patches (and fill water if present) inside one atomic transaction.
            var options = new BuildOptions
            {
                Actor = player.Entity,
                Flags = BuildFlags.InBases | BuildFlags.GameSave | BuildFlags.RespectZones,
                Label = $"city-planner {buildKindLabel}",
            };

            var waterBefore = await WetIn(eval.WasDug);
            long journalId;
            long totalChanged = 0;
            double totalWaterAdded = 0;
            var isFull = true;
            var ticks = 1;
            string? abortReason = null;
            using (var tx = Build.BeginTransaction(options))
            {
                try
                {
                    // Take out the water of a canal or moat that is being changed, before the ground comes back there.
                    foreach (var box in eval.OldWater)
                        await Water.Clear(box, new WaterOptions
                        {
                            Actor = player.Entity, Flags = options.Flags, Transaction = tx, Journal = true, Label = options.Label, ColumnsPerStep = 64,
                        });

                    if (hasVoxelChanges && eval.Patches is not null)
                    {
                        var (stopped, changedCells, spentTicks) = await Apply(eval.Patches, tx.Options, player.Entity, "Build");
                        (abortReason, totalChanged, ticks) = (stopped, changedCells, spentTicks);
                    }

                    // 3. Pour simulated water if the profile contains Water boxes (canals or plot moats).
                    if (abortReason is null && hasWaterFill)
                    {
                        await scheduler.NextTick();
                        ticks++;
                        var waterOpts = new WaterOptions
                        {
                            Actor = player.Entity,
                            Flags = BuildFlags.InBases | BuildFlags.GameSave | BuildFlags.RespectZones,
                            Transaction = tx,
                            Journal = true,
                            Label = options.Label,
                            ColumnsPerStep = 32,
                        };

                        (abortReason, totalWaterAdded, isFull) = await Pour(eval.WaterRuns, waterOpts, player.Entity, "build");
                    }
                }
                catch (Exception e)
                {
                    // What is already in the world is undone below, and the materials come back.
                    abortReason = "Build failed. See kiln.log for details.";
                    log.Warn($"player {player.Entity.Value}: {buildKindLabel} build failed: {e}");
                }

                journalId = tx.Commit();
            }

            if (abortReason is not null)
            {
                if (journalId != 0)
                    await Build.UndoEntry(journalId);
                await PourBack(player.Entity, waterBefore);
                await ledger.Rollback();
                return new RoadBuildResult(seq, false, abortReason, 0, 0, 0, UndoCount(player.Entity));
            }

            if ((totalChanged == 0 && totalWaterAdded <= 0.01) || journalId == 0)
            {
                await ledger.Rollback();
                return new RoadBuildResult(seq, false, "No blocks or water were changed (terrain may have changed beneath the plan).", 0, 0, 0, UndoCount(player.Entity));
            }

            built = true;
            RememberBuild(player.Entity, new BuiltRoad(journalId, paidItems, eval.At, [.. eval.PaidCells], planBefore) { WaterBefore = waterBefore });
            registry.RecordBlueprintBuild(journalId, eval.ReplacedEntryIds, eval.NetworkCaptures, eval.Given);
            sw.Stop();

            var label = eval.Demands.Count == 1 && eval.Demands[0].ItemId != 0
                ? Items.DisplayName(new ItemId(eval.Demands[0].ItemId)) ?? buildKindLabel
                : $"{eval.Demands.Count} materials";

            var waterText = totalWaterAdded > 0.01 ? $", water +{totalWaterAdded:0.#} cells" : "";
            var costText = eval.Creative
                ? "Creative (free)"
                : totalCrafted > 0 ? $"crafted {totalCrafted}, spent {totalPaid} ({label})" : $"spent {totalPaid} ({label})";
            log.Info($"player {player.Entity.Value}: built {metricLabel} ({eval.FootprintColumns} cols), " +
                     $"placed {eval.CellsToPlace}, carved {eval.CellsToCarve}, changed {totalChanged} voxels{waterText}, " +
                     $"journal {journalId}, {costText} in {sw.Elapsed.TotalMilliseconds:0.0} ms over {ticks} ticks");

            var waterBadge = totalWaterAdded > 0.01 ? $", {totalWaterAdded:0} water" : "";
            var summary = eval.Creative
                ? $"Built {metricLabel} ({eval.CellsToPlace} placed, {eval.CellsToCarve} carved{waterBadge})."
                : totalCrafted > 0
                    ? $"Crafted {totalCrafted} & built {metricLabel} ({totalPaid} items{waterBadge})."
                    : $"Built {metricLabel} ({totalPaid} items{waterBadge}).";

            if (!isFull) summary += " Not all of the water went in yet.";
            return new RoadBuildResult(seq, true, summary, eval.CellsToPlace, eval.CellsToCarve, totalPaid, UndoCount(player.Entity));
        }
        catch (Exception e)
        {
            if (!built) await ledger.Rollback();
            log.Warn($"player {player.Entity.Value}: {buildKindLabel} build failed{(built ? " after it was built" : "")}: {e}");
            return new RoadBuildResult(seq, built, built ? "Built, but it may be missing on the map. See kiln.log for details." : "Build failed. See kiln.log for details.",
                0, 0, 0, UndoCount(player.Entity));
        }
    }

    // ---- Unified Multi-Style Blueprint evaluation (mixed roads, canals, floating bridges, and plots in one pass) ----

    /// <param name="along">For each chain how far along it its columns are, if the costs are to be told apart by that.</param>
    private async Task<EvaluatedPlan> EvaluateBlueprintAsync(
        Player player,
        List<PlannedChain> chains,
        List<PlannedPlot> plots,
        bool buildPatches,
        IReadOnlyList<Dictionary<(int X, int Z), float>>? along = null)
    {
        if (!Build.Available || Build.Grid is not { } grid)
            return Error("World building data is unavailable.");

        if (player.Position is not { } pos)
            return Error("Could not read your position.");

        var baseZone = FindBase(pos);
        if (baseZone is null)
            return Error("Stand inside a Flame Altar base to plan or build.");

        var creative = Creative.IsOn(player.Entity);
        if (Refusal(player.Entity, pos) is { } refusal)
            return Error(refusal, creative);

        // A plan as the game's own screens make it lies on the map. This also keeps the sums below within bounds.
        if (PointsOf(chains, plots).Any(p => p.CellX < 0 || p.CellZ < 0 || p.CellX >= grid.CellsX || p.CellZ >= grid.CellsZ))
            return Error("Part of the plan lies outside the world.", creative);
        // One far too large isn't measured, that could take forever. A curve can stay well inside of its handles.
        if (!IsInBounds(chains, plots, MaxSpanCells * 2))
            return Error("Planned blueprint spans too large an area for a single build.", creative);

        var drainingMats = new List<string>();
        void NoteDrain(byte material)
        {
            // Soils take up a little of the water that first spreads over them, but what stands on them stays.
            if (Water.BehaviourOf(material) is not WaterBehaviour.Boil) return;
            var itemId = catalog.ItemIdFor(material);
            var name = itemId != 0 ? Items.DisplayName(new ItemId(itemId)) ?? $"Mat {material}" : $"Mat {material}";
            if (!drainingMats.Contains(name)) drainingMats.Add(name);
        }
        var anyWater = false;

        // Validate every planned chain's profile materials.
        for (var ci = 0; ci < chains.Count; ci++)
        {
            var pc = chains[ci];
            if (pc.Chain.Points.Count < 2) continue;
            if (pc.Profile.Boxes.Count == 0)
                return Error("One of your planned road/canal styles has no cross-section boxes.", creative);
            var chWater = pc.Profile.HasWater;
            if (chWater) anyWater = true;

            foreach (var b in pc.Profile.Boxes)
            {
                if (b.IsFluidOrAir) continue;
                var m = pc.Profile.EffectiveMaterial(b);
                if (m == 0)
                    return Error($"Pick a material for \"{b.Name}\" first.", creative);
                if (!creative && catalog.ItemIdFor(m) == 0)
                    return Error($"Material {m} ({b.Name}) cannot be placed in survival mode.", creative);

                if (chWater && b.Kind is RoadBoxKind.Foundation or RoadBoxKind.Wall or RoadBoxKind.Curb) NoteDrain(m);
            }
            if (pc.Profile.IsBridge)
            {
                var pm = pc.Profile.EffectivePierMaterial();
                if (pm == 0)
                    return Error("Pick a material for the bridge deck/piers first.", creative);
                if (!creative && catalog.ItemIdFor(pm) == 0)
                    return Error($"Material {pm} (Bridge Piers) cannot be placed in survival mode.", creative);
            }
        }

        // Validate every planned plot's profile materials.
        for (var pi = 0; pi < plots.Count; pi++)
        {
            var pp = plots[pi];
            if (pp.Shape.Points.Count < 3) continue;
            var prof = pp.Profile;
            var padMat = prof.EffectivePadMaterial;
            var foundMat = prof.EffectiveFoundationMaterial;
            if (padMat == 0)
                return Error("Pick a surface material for a planned plot's Interior Pad first.", creative);
            if (!creative && catalog.ItemIdFor(padMat) == 0)
                return Error($"Material {padMat} (Interior Pad) cannot be placed in survival mode.", creative);
            if ((prof.FillPadToGround || prof.FoundationCells > 0) && foundMat != 0 && !creative && catalog.ItemIdFor(foundMat) == 0)
                return Error($"Material {foundMat} (Pad Foundation) cannot be placed in survival mode.", creative);

            if (prof.HasWater) anyWater = true;
            if (prof.Pond is { } inner && (inner.EffectivePadMaterial == 0 || inner.EffectiveFoundationMaterial == 0))
                return Error("Pick a material for the pond in a planned plot first.", creative);
            if (prof.Pond is { } inside && !creative && (catalog.ItemIdFor(inside.EffectivePadMaterial) == 0 || catalog.ItemIdFor(inside.EffectiveFoundationMaterial) == 0))
                return Error("The pond in a planned plot has a material that cannot be placed in survival mode.", creative);
            if (prof.Layout is { } layout)
            {
                foreach (var fill in layout.Used)
                    if (layout[fill] is not 0 and var laid && !creative && catalog.ItemIdFor(laid) == 0)
                        return Error($"Material {laid} ({InteriorLayout.NameOf(fill)}) cannot be placed in survival mode.", creative);
                if (layout.HasWater) NoteDrain(layout[Fill.PondBed]);
            }
            if (prof.Walk is { } walk && !creative)
                foreach (var fill in walk.Used)
                    if (walk[fill] is not 0 and var its && catalog.ItemIdFor(its) == 0)
                        return Error($"Material {its} ({walk.NameOf(fill)}) cannot be placed in survival mode.", creative);
            foreach (var part in prof.Pond is { } pond ? [prof, pond] : (PlotProfile[])[prof])
            {
                if (part.IsPond) NoteDrain(part.EffectivePadMaterial);
                foreach (var b in part.PerimeterBoxes)
                {
                    if (b.Kind == RoadBoxKind.Carve || (part.IsPond && b.IsFluidOrAir)) continue;
                    var m = b.IsFluidOrAir ? part.LiningMaterial(b) : part.EffectivePerimeterMaterial(b);
                    if (m == 0)
                        return Error($"Pick a material for plot \"{b.Name}\" first.", creative);
                    if (!creative && catalog.ItemIdFor(m) == 0)
                        return Error($"Material {m} ({b.Name}) cannot be placed in survival mode.", creative);
                    if (b.Kind == RoadBoxKind.Water) NoteDrain(m);
                }
            }
        }

        var waterWarning = "";
        if (anyWater && !Water.Available)
            waterWarning = "Water filling is unavailable on this server (channels will be carved dry).";
        else if (drainingMats.Count > 0)
            waterWarning = $"Water boils away on {string.Join(" and ", drainingMats)}.";

        // Collect any previously built Network items being updated/replaced in this blueprint.
        var replacedIds = new HashSet<long>();
        foreach (var pc in chains)
            if (pc.ReplacingEntryId != 0) replacedIds.Add(pc.ReplacingEntryId);
        foreach (var pp in plots)
            if (pp.ReplacingEntryId != 0) replacedIds.Add(pp.ReplacingEntryId);
        // A pond that lies in one of the plots is built with it again, or the pad would close it.
        var ownPlots = plots.Count;
        var pondIn = PondsIn(plots, replacedIds);
        plots = [.. plots, .. pondIn.Select(p => p.Pond)];
        replacedIds.UnionWith(pondIn.Select(p => p.Pond.ReplacingEntryId));

        if (registry.LockedIn(replacedIds) is { } locked)
            return Error($"{locked} is locked. Unlock it to change it.", creative);
        if (!replacedIds.All(registry.KnowsCells))
            return Error("This was too large for an earlier version to remember what was there before, so it can't be changed. Delete takes it off the map.", creative);

        var taken = registry.TakeOut(replacedIds);
        var hasReplaceBounds = false;
        int rMinX = int.MaxValue, rMaxX = int.MinValue, rMinZ = int.MaxValue, rMaxZ = int.MinValue;
        foreach (var (_, cells) in taken.Reverts)
            foreach (var d in cells)
            {
                if (d.X < rMinX) rMinX = d.X; if (d.X > rMaxX) rMaxX = d.X;
                if (d.Z < rMinZ) rMinZ = d.Z; if (d.Z > rMaxZ) rMaxZ = d.Z;
                hasReplaceBounds = true;
            }

        var hasChainBounds = RoadGeometry.TryBoundsMulti(chains, out var cMinX, out var cMaxX, out var cMinZ, out var cMaxZ);
        var hasPlotBounds = PlotGeometry.TryBoundsMulti(plots, out var pMinX, out var pMaxX, out var pMinZ, out var pMaxZ);
        if (!hasChainBounds && !hasPlotBounds)
            return new EvaluatedPlan { Creative = creative, At = pos, Grid = grid };

        int rawMinX = int.MaxValue, rawMaxX = int.MinValue, rawMinZ = int.MaxValue, rawMaxZ = int.MinValue;
        if (hasChainBounds) { rawMinX = Math.Min(rawMinX, cMinX); rawMaxX = Math.Max(rawMaxX, cMaxX); rawMinZ = Math.Min(rawMinZ, cMinZ); rawMaxZ = Math.Max(rawMaxZ, cMaxZ); }
        if (hasPlotBounds) { rawMinX = Math.Min(rawMinX, pMinX); rawMaxX = Math.Max(rawMaxX, pMaxX); rawMinZ = Math.Min(rawMinZ, pMinZ); rawMaxZ = Math.Max(rawMaxZ, pMaxZ); }
        if (hasReplaceBounds) { rawMinX = Math.Min(rawMinX, rMinX); rawMaxX = Math.Max(rawMaxX, rMaxX); rawMinZ = Math.Min(rawMinZ, rMinZ); rawMaxZ = Math.Max(rawMaxZ, rMaxZ); }
        // An arcade that gets cut has its new end posts beside the plan.
        const int postRoom = CrossSectionBox.MaxPostCells + 2;
        if (Math.Max(rawMaxX - rawMinX, rawMaxZ - rawMinZ) + 2 * postRoom < MaxSpanCells &&
            registry.GetItemsInBounds(rawMinX - postRoom, rawMaxX + postRoom, rawMinZ - postRoom, rawMaxZ + postRoom)
                .Exists(i => i.Chain is { } road && PartSpans.HasAny(road.Profile) && !replacedIds.Contains(i.EntryId)))
            (rawMinX, rawMaxX, rawMinZ, rawMaxZ) = (rawMinX - postRoom, rawMaxX + postRoom, rawMinZ - postRoom, rawMaxZ + postRoom);

        var minX = Math.Clamp(rawMinX, 0, grid.CellsX - 1);
        var maxX = Math.Clamp(rawMaxX, minX, grid.CellsX - 1);
        var minZ = Math.Clamp(rawMinZ, 0, grid.CellsZ - 1);
        var maxZ = Math.Clamp(rawMaxZ, minZ, grid.CellsZ - 1);

        var spanX = maxX - minX + 1;
        var spanZ = maxZ - minZ + 1;
        if (spanX > MaxSpanCells || spanZ > MaxSpanCells)
            return Error("Planned blueprint spans too large an area for a single build.", creative);

        var playerCell = Build.CellOf(pos);
        var baseMin = Build.CellOf(new WorldPosition(
            baseZone.Center.X - baseZone.Half.X,
            baseZone.Center.Y - baseZone.Half.Y,
            baseZone.Center.Z - baseZone.Half.Z));
        var baseMax = Build.CellOf(new WorldPosition(
            baseZone.Center.X + baseZone.Half.X - 0.01,
            baseZone.Center.Y + baseZone.Half.Y - 0.01,
            baseZone.Center.Z + baseZone.Half.Z - 0.01));

        var minY = Math.Max(0, Math.Max(baseMin.Y, playerCell.Y - 80));
        var maxY = Math.Min(8191, Math.Min(baseMax.Y, minY + MaxHeightCells - 1));
        if (maxY < playerCell.Y + 48)
        {
            maxY = Math.Min(8191, Math.Min(baseMax.Y, playerCell.Y + 64));
            minY = Math.Max(0, Math.Max(baseMin.Y, maxY - MaxHeightCells + 1));
        }
        var sizeY = Math.Max(1, maxY - minY + 1);
        const int levelRoom = 8; // above and below a floor
        foreach (var (floor, name) in chains.Where(c => c.Level is not null).Select(c => (c.Level!.Value + c.HeightCells, c.StyleName))
                     .Concat(plots.Where(p => p.Level is not null).Select(p => (p.Level!.Value + p.Profile.ElevationOffsetCells, p.Label))))
        {
            if (floor - levelRoom < baseMin.Y || floor + levelRoom > baseMax.Y)
                return Error($"{name}: its build level lies outside the base.", creative);
            if (floor - levelRoom < minY || floor + levelRoom > maxY)
                return Error($"{name}: its build level is too far above or below you. Go nearer to that height.", creative);
        }

        var voxels = new Voxel[spanX * sizeY * spanZ];
        var surfaceY = new float[spanX * spanZ];
        Array.Fill(surfaceY, float.NaN);

        var slice = Stopwatch.StartNew();
        for (var tz = 0; tz < spanZ; tz += TileCells)
        {
            var tileD = Math.Min(TileCells, spanZ - tz);
            for (var tx = 0; tx < spanX; tx += TileCells)
            {
                var tileW = Math.Min(TileCells, spanX - tx);
                if (slice.Elapsed.TotalMilliseconds >= SliceMs)
                {
                    await scheduler.NextTick();
                    if (Players.Find(player.Entity) is null)
                        return Error("Player left.", creative);
                    slice.Restart();
                }

                var tileBox = new CellBox(minX + tx, minY, minZ + tz, tileW, sizeY, tileD);
                if (!Build.IsLoaded(tileBox))
                {
                    var loaded = await Build.Load(tileBox, TimeSpan.FromSeconds(5));
                    if (Players.Find(player.Entity) is null)
                        return Error("Player left.", creative);
                    slice.Restart();
                    if (!loaded)
                        return Error("Base terrain is still loading. Try again in a moment.", creative);
                }

                if (!Build.TryRead(tileBox, out var cells))
                    continue;

                for (var lz = 0; lz < tileD; lz++)
                {
                    var wz = tz + lz;
                    var srcZ = lz * sizeY * tileW;
                    var dstZ = wz * sizeY * spanX;
                    for (var lx = 0; lx < tileW; lx++)
                    {
                        var wx = tx + lx;
                        float topAny = float.NaN;
                        for (var ly = sizeY - 1; ly >= 0; ly--)
                        {
                            var v = cells[srcZ + ly * tileW + lx];
                            voxels[dstZ + ly * spanX + wx] = v;
                            if (!IsSolid(v)) continue;
                            var sub = v.IsBuilding ? 1.0f : Math.Clamp(v.Fill / 255f, 0.25f, 1.0f);
                            if (float.IsNaN(topAny)) topAny = minY + ly + sub;
                        }
                        surfaceY[wz * spanX + wx] = topAny;
                    }
                }
            }
        }

        // Virtually revert replaced Network entries' unmodified voxels in our working buffer so the replacement evaluates
        // against clean pre-build terrain, while keeping original world voxels for accurate BuildPatchSet diffs.
        var pendingReverts = new Dictionary<(int X, int Y, int Z), (Voxel WorldOld, Voxel RevertedTarget)>();
        var staying = new List<(long Id, PlannerRegistry.StoredVoxelDiff Cell)>(); // out of reach for this build
        if (hasReplaceBounds)
        {
            var touchedRevertCols = new HashSet<(int lx, int lz)>();
            foreach (var (rid, cells) in taken.Reverts)
                foreach (var d in cells)
                {
                    var lx = d.X - minX;
                    var ly = d.Y - minY;
                    var lz = d.Z - minZ;
                    if (lx < 0 || ly < 0 || lz < 0 || lx >= spanX || ly >= sizeY || lz >= spanZ ||
                        d.X < baseMin.X || d.X > baseMax.X || d.Z < baseMin.Z || d.Z > baseMax.Z)
                    {
                        staying.Add((rid, d));
                        continue;
                    }
                    var idx = (lz * sizeY + ly) * spanX + lx;
                    var cur = voxels[idx];
                    if (!d.LeftAlone(cur)) continue; // player edited this voxel since — preserve it!
                    pendingReverts[(d.X, d.Y, d.Z)] = (pendingReverts.TryGetValue((d.X, d.Y, d.Z), out var newer) ? newer.WorldOld : cur, d.Old);
                    voxels[idx] = d.Old;
                    touchedRevertCols.Add((lx, lz));
                }
            foreach (var (lx, lz) in touchedRevertCols)
            {
                var colOff = lz * sizeY * spanX + lx;
                float topAny = float.NaN;
                for (var ly = sizeY - 1; ly >= 0; ly--)
                {
                    var v = voxels[colOff + ly * spanX];
                    if (!IsSolid(v)) continue;
                    var sub = v.IsBuilding ? 1.0f : Math.Clamp(v.Fill / 255f, 0.25f, 1.0f);
                    topAny = minY + ly + sub;
                    break;
                }
                surfaceY[lz * spanX + lx] = topAny;
            }
        }

        // Which cells belong to built items: blocks that may be cut or replaced, and cells that another item changed too.
        var ours = new BitArray(voxels.Length);
        var shared = new BitArray(voxels.Length);
        registry.Mark(new CellBox(minX, minY, minZ, spanX, sizeY, spanZ), replacedIds, ours, shared);
        // A block that the replaced item had taken the place of is dug out as its own are, also where only ground was put there.
        foreach (var ((x, y, z), (_, before)) in pendingReverts)
            if (before.IsBuilding) ours[((z - minZ) * sizeY + y - minY) * spanX + x - minX] = true;
        bool IsOurs(int cx, int cy, int cz) =>
            cy >= minY && cy <= maxY && ours[((cz - minZ) * sizeY + cy - minY) * spanX + cx - minX];

        // Whether the ground around a player's block is as high as the block, on two sides at least: on a slope it isn't on the others.
        bool IsInTheGround(int cx, int cz, int top)
        {
            var sides = 0;
            foreach (var (dx, dz) in (ReadOnlySpan<(int, int)>)[(1, 0), (-1, 0), (0, 1), (0, -1)])
                for (int x = cx - minX + dx, z = cz - minZ + dz; x >= 0 && z >= 0 && x < spanX && z < spanZ; x += dx, z += dz)
                {
                    var isBlock = false; // more of the same thing
                    for (var y = Math.Max(minY, top - 1); y <= Math.Min(maxY, top + LowestRoomCells) && !isBlock; y++)
                        isBlock = voxels[(z * sizeY + y - minY) * spanX + x].IsBuilding && !IsOurs(x + minX, y, z + minZ);
                    if (isBlock) continue;
                    if (surfaceY[z * spanX + x] >= top + 1) sides++;
                    break;
                }
            return sides >= 2;
        }

        // Detect existing built canals (from PlannerRegistry — works even if dry/shallow!) AND live water
        // (Queries.WaterAt — covers natural water / older builds) so connecting canals always lock onto the
        // existing canal's exact waterline, open their connecting ends, and never dam existing canal channels.
        float? lockedCanalSurfaceY = null;
        var openCanalEnds = new HashSet<RoadPoint>();
        // Open: it is finished, so there is water in it. One that isn't keeps its walls, or water would run out into it.
        var builtCanalCols = new Dictionary<(int X, int Z), (float SurfaceY, RoadZone Zone, bool Open)>();
        var anyPlannedCanal = chains.Any(c => c.Profile.LevelElevation || c.Profile.HasWater);

        static int CanalWaterMaxY(RoadProfile p)
        {
            var found = false;
            var hi = 0;
            for (var i = 0; i < p.Boxes.Count; i++)
            {
                if (p.Boxes[i].Kind != RoadBoxKind.Water) continue;
                if (!found || p.Boxes[i].MaxY > hi) hi = p.Boxes[i].MaxY;
                found = true;
            }
            return found ? hi : 0;
        }

        int? SampleExistingWaterTop(int cx, int cz)
        {
            if (!Queries.WaterAvailable) return null;
            var lx = cx - minX;
            var lz = cz - minZ;
            if (lx < 0 || lz < 0 || lx >= spanX || lz >= spanZ) return null;
            var h = surfaceY[lz * spanX + lx];
            if (float.IsNaN(h)) return null;
            var baseCell = (int)MathF.Floor(h);
            var topWet = -1;
            try
            {
                for (var dy = 0; dy <= 10; dy++)
                {
                    var wy = baseCell + dy;
                    if (wy > maxY) break;
                    var wr = Queries.WaterAt(Build.CenterOf(new CellPos(cx, wy, cz)));
                    if (wr.Ok && wr.Wet) topWet = wy + 1;
                    else if (topWet >= 0) break;
                }
            }
            catch (KilnUnavailableException)
            {
                return null;
            }
            return topWet >= 0 ? topWet : null;
        }

        if (anyPlannedCanal && hasChainBounds)
        {
            var existingCanals = registry.GetBuiltCanalsInBounds(minX - 16, maxX + 16, minZ - 16, maxZ + 16);
            foreach (var (eid, bc, savedSurfY) in existingCanals)
            {
                if (replacedIds.Contains(eid)) continue;
                var surfY = savedSurfY;
                if (surfY <= 0f)
                {
                    var wMax = CanalWaterMaxY(bc.Profile);
                    foreach (var pt in bc.Chain.Points)
                    {
                        if (SampleExistingWaterTop(pt.CellX, pt.CellZ) is { } wt)
                        {
                            surfY = wt - wMax + 1f;
                            break;
                        }
                    }
                }
                if (surfY <= 0f) continue;

                var bcFp = RoadGeometry.RasterizeMulti([bc], (_, _) => surfY, lockedCanalSurfaceY: surfY);
                if (bcFp.Columns is null) continue;
                foreach (var (k, mCol) in bcFp.Columns)
                {
                    var z = mCol.Primary.Zone;
                    var open = bc.Reach == PlannedChain.Whole;
                    if (!builtCanalCols.TryGetValue(k, out var prev) || (int)z < (int)prev.Zone || z == prev.Zone && open)
                        builtCanalCols[k] = (surfY, z, open);
                }
            }
        }

        (float SurfaceY, bool Open)? SampleBuiltCanalNear(int cx, int cz, int radius)
        {
            if (builtCanalCols.Count == 0) return null;
            if (builtCanalCols.TryGetValue((cx, cz), out var direct) && direct.Zone is RoadZone.Water or RoadZone.Wall or RoadZone.Curb)
                return (direct.SurfaceY, direct.Open);
            for (var r = 2; r <= radius; r += 2)
            {
                if (builtCanalCols.TryGetValue((cx + r, cz), out var a) && a.Zone == RoadZone.Water) return (a.SurfaceY, a.Open);
                if (builtCanalCols.TryGetValue((cx - r, cz), out var b) && b.Zone == RoadZone.Water) return (b.SurfaceY, b.Open);
                if (builtCanalCols.TryGetValue((cx, cz + r), out var c) && c.Zone == RoadZone.Water) return (c.SurfaceY, c.Open);
                if (builtCanalCols.TryGetValue((cx, cz - r), out var d) && d.Zone == RoadZone.Water) return (d.SurfaceY, d.Open);
            }
            return null;
        }

        int? SampleNearWaterTop(int cx, int cz, int radius)
        {
            if (SampleExistingWaterTop(cx, cz) is { } direct) return direct;
            for (var r = 2; r <= radius; r += 2)
            {
                if (SampleExistingWaterTop(cx + r, cz) is { } a) return a;
                if (SampleExistingWaterTop(cx - r, cz) is { } b) return b;
                if (SampleExistingWaterTop(cx, cz + r) is { } c) return c;
                if (SampleExistingWaterTop(cx, cz - r) is { } d) return d;
            }
            return null;
        }

        if (anyPlannedCanal || Queries.WaterAvailable)
        {
            for (var ci = 0; ci < chains.Count; ci++)
            {
                var pc = chains[ci];
                var isCanal = pc.Profile.LevelElevation || pc.Profile.HasWater;
                if (!isCanal && !pc.Profile.IsBridge) continue;
                var wMaxY = isCanal ? CanalWaterMaxY(pc.Profile) : 0;

                var pts = pc.Chain.Points;
                for (var pi = 0; pi < pts.Count; pi++)
                {
                    var pt = pts[pi];
                    var lx = pt.CellX - minX;
                    var lz = pt.CellZ - minZ;

                    if (isCanal && SampleBuiltCanalNear(pt.CellX, pt.CellZ, 6) is var (regSurf, isOpen))
                    {
                        if (!lockedCanalSurfaceY.HasValue || regSurf < lockedCanalSurfaceY.Value)
                            lockedCanalSurfaceY = regSurf;
                        if (isOpen && (pi == 0 || pi == pts.Count - 1))
                            openCanalEnds.Add(pt);
                        continue;
                    }

                    var waterTop = isCanal ? SampleNearWaterTop(pt.CellX, pt.CellZ, 6) : SampleExistingWaterTop(pt.CellX, pt.CellZ);
                    if (waterTop is { } wt)
                    {
                        if (lx >= 0 && lz >= 0 && lx < spanX && lz < spanZ)
                            surfaceY[lz * spanX + lx] = wt;
                        if (isCanal)
                        {
                            // baseCellY = Floor(surfaceY - 0.001) -> we need baseCellY + wMaxY == wt, so surfaceY == wt - wMaxY + 1.
                            var targetSurf = wt - wMaxY + 1f;
                            if (!lockedCanalSurfaceY.HasValue || targetSurf < lockedCanalSurfaceY.Value)
                                lockedCanalSurfaceY = targetSurf;
                            if (pi == 0 || pi == pts.Count - 1)
                                openCanalEnds.Add(pt);
                        }
                    }
                }

                // Also scan along the middle of canal segments so a canal crossing THROUGH an existing canal
                // (with both ends on high dry hills) still detects and locks to the existing canal's waterline!
                if (isCanal && pts.Count >= 2)
                {
                    for (var si = 0; si < pts.Count - 1; si++)
                    {
                        var pa = pts[si];
                        var pb = pts[si + 1];
                        var ctrl = pc.Chain.ControlAt(si);
                        var segLen = MathF.Sqrt((pb.CellX - pa.CellX) * (pb.CellX - pa.CellX) + (pb.CellZ - pa.CellZ) * (pb.CellZ - pa.CellZ));
                        var steps = Math.Clamp((int)MathF.Ceiling(segLen / 2f), 4, 120);
                        for (var k = 1; k < steps; k++)
                        {
                            var t = k / (float)steps;
                            float fx, fz;
                            if (ctrl is { } cc) (fx, fz) = RoadGeometry.EvalQuad(pa, cc, pb, t);
                            else { fx = pa.CellX + (pb.CellX - pa.CellX) * t; fz = pa.CellZ + (pb.CellZ - pa.CellZ) * t; }
                            var rx = (int)MathF.Round(fx);
                            var rz = (int)MathF.Round(fz);
                            if (builtCanalCols.TryGetValue((rx, rz), out var hitReg) && hitReg.Zone == RoadZone.Water)
                            {
                                if (!lockedCanalSurfaceY.HasValue || hitReg.SurfaceY < lockedCanalSurfaceY.Value)
                                    lockedCanalSurfaceY = hitReg.SurfaceY;
                            }
                            else if (SampleExistingWaterTop(rx, rz) is { } midWt)
                            {
                                var targetSurf = midWt - wMaxY + 1f;
                                if (!lockedCanalSurfaceY.HasValue || targetSurf < lockedCanalSurfaceY.Value)
                                    lockedCanalSurfaceY = targetSurf;
                            }
                        }
                    }
                }
            }
        }

        // Built roads with posts, arches or a roof, and how high the ground or the road itself is there.
        var roofed = new List<(PlannedChain Road, Dictionary<(int X, int Z), MultiRoadCell> Columns)>();
        var underRoof = new Dictionary<(int X, int Z), float>();
        foreach (var item in registry.GetItemsInBounds(minX, maxX, minZ, maxZ))
        {
            if (item.Chain is not { } road || replacedIds.Contains(item.EntryId) || !road.Profile.Boxes.Exists(road.Profile.StandsOnRoad)) continue;
            if (PartSpans.Lay(RoadGeometry.RasterizeMulti([road], (_, _) => 0f), [road]).Columns is not { } columns) continue;
            roofed.Add((road, columns));
            foreach (var (key, col) in columns)
                if (UnderRoof(road.Profile, col.Primary, key.X, key.Z) is { } height && !(underRoof.TryGetValue(key, out var had) && had <= height))
                    underRoof[key] = height;
        }

        // The covered buildings, pergolas and covered walks in built plots, with the level of the floor: under them that is the ground.
        var halls = new List<(PlotProfile Profile, int Pad, Dictionary<(int X, int Z), PlotColumnEntry> Columns)>();
        foreach (var item in registry.GetItemsInBounds(minX, maxX, minZ, maxZ))
        {
            if (item.Plot is not { Profile.HasRoofs: true } plot || replacedIds.Contains(item.EntryId)) continue;
            var columns = (PlotGeometry.RasterizeMulti([plot], (_, _) => 0f).Columns ?? []).Where(q => q.Value.Over is not null).ToDictionary();
            // As most of the roof says: a road may have cut it, or somebody has built on it.
            var pads = new Dictionary<int, int>();
            foreach (var (key, col) in columns)
                if (SampleTop(key.X, key.Z) is { } roof && (int)MathF.Ceiling(roof) - 1 - col.Over![^1].To is var by) pads[by] = pads.GetValueOrDefault(by) + 1;
            if (pads.Count == 0) continue;
            var pad = pads.MaxBy(q => q.Value).Key;
            halls.Add((plot.Profile, pad, columns));
            foreach (var (key, col) in columns)
            {
                var floor = pad + col.FloorTop;
                if (SampleTop(key.X, key.Z) is not { } top || top <= floor + 1.001f || !IsOurs(key.X, floor, key.Z)) continue;
                var v = voxels[((key.Z - minZ) * sizeY + floor - minY) * spanX + key.X - minX];
                if (IsSolid(v)) underRoof[key] = floor + (v.IsBuilding ? 1f : Math.Clamp(v.Fill / 255f, 0.25f, 1f));
            }
        }

        // The road's own cell in a column of it, found by the blocks that stand there: the posts and rafters of a road aren't
        // always where they would be if it were built now.
        int? FootOf(RoadProfile profile, RoadCell cell, int cx, int cz)
        {
            if (SampleTop(cx, cz) is not { } top) return null;
            var parts = profile.Boxes.Where(b => !b.IsFluidOrAir && profile.Builds(b, cell)).OrderByDescending(b => b.MaxY).ToList();
            var plain = parts.Find(b => !profile.StandsOnRoad(b));
            var col = (cz - minZ) * sizeY * spanX + cx - minX;
            bool Is(int cy, CrossSectionBox box) =>
                cy >= minY && cy <= maxY && voxels[col + (cy - minY) * spanX] is var v && IsSolid(v) && v.Material == profile.EffectiveMaterial(box) && (!v.IsBuilding || IsOurs(cx, cy, cz));
            for (var wy = (int)MathF.Floor(top - 0.001f); wy >= minY; wy--)
            {
                var v = voxels[col + (wy - minY) * spanX];
                if (!IsSolid(v)) continue;
                foreach (var box in parts)
                    if (Is(wy, box) && wy - box.MaxY + 1 is var foot && (plain is null || Is(foot + plain.MaxY - 1, plain))) return foot;
                if (!v.IsBuilding) return null;
            }
            return null;
        }

        float? UnderRoof(RoadProfile profile, RoadCell cell, int cx, int cz)
        {
            if (!profile.Boxes.Exists(b => profile.StandsOnRoad(b) && profile.Builds(b, cell)) || FootOf(profile, cell, cx, cz) is not { } foot) return null;
            var col = (cz - minZ) * sizeY * spanX + cx - minX;
            Voxel At(int cy) => voxels[col + (cy - minY) * spanX];
            int wy;
            if (profile.Boxes.Exists(b => !b.IsFluidOrAir && !profile.StandsOnRoad(b) && profile.Builds(b, cell)))
            {
                wy = foot + RoadGeometry.TopCells(profile, cell);
            }
            else
            {
                // Only an eave: what is below it, but for the pier that holds it.
                wy = foot + profile.Boxes.Where(b => profile.Builds(b, cell)).Min(b => b.MinY) - 1;
                while (wy >= minY && wy <= maxY && IsSolid(At(wy)) && IsOurs(cx, wy, cz)) wy--;
                while (wy >= minY && wy <= maxY && !IsSolid(At(wy))) wy--;
            }
            if (wy < minY || wy > maxY) return null;
            return wy + (At(wy).IsBuilding ? 1f : Math.Clamp(At(wy).Fill / 255f, 0.25f, 1f));
        }

        float? SampleSurface(int cx, int cz) => underRoof.TryGetValue((cx, cz), out var h) ? h : SampleTop(cx, cz);

        float? SampleTop(int cx, int cz)
        {
            var lx = cx - minX;
            var lz = cz - minZ;
            if (lx < 0 || lz < 0 || lx >= spanX || lz >= spanZ) return null;
            var h = surfaceY[lz * spanX + lx];
            return float.IsNaN(h) ? null : h;
        }

        // Hug Terrain follows the ground, not an eave, arch or bridge overhead. A planner road lying on the ground counts
        // as ground, so crossing one doesn't cut a trench through it.
        float? SampleGround(int cx, int cz)
        {
            const int maxRoadCells = 4;
            var lx = cx - minX;
            var lz = cz - minZ;
            if (lx < 0 || lz < 0 || lx >= spanX || lz >= spanZ) return null;
            var col = lz * sizeY * spanX + lx;
            for (var ly = sizeY - 1; ly >= 0; ly--)
            {
                var v = voxels[col + ly * spanX];
                if (!IsSolid(v) || v.IsBuilding) continue;
                var top = ly;
                while (top + 1 < sizeY && top - ly <= maxRoadCells &&
                       voxels[col + (top + 1) * spanX].IsBuilding && IsOurs(cx, minY + top + 1, cz))
                    top++;
                if (top > ly && top - ly <= maxRoadCells) return minY + top + 1f;
                return minY + ly + Math.Clamp(v.Fill / 255f, 0.25f, 1.0f);
            }
            return SampleSurface(cx, cz);
        }

        var beside = new List<PlannedChain>();
        var besideIds = new Dictionary<PlannedChain, long>();
        if (hasChainBounds && chains.Any(c => RoadGeometry.IsPlainRoad(c.Profile)))
            foreach (var item in registry.GetItemsInBounds(minX, maxX, minZ, maxZ))
                if (item.Chain is { } road && RoadGeometry.IsPlainRoad(road.Profile) && !replacedIds.Contains(item.EntryId))
                {
                    beside.Add(road);
                    besideIds[road] = item.EntryId;
                }

        RoadGeometry.MultiFootprint RoadsOf(List<PlannedChain> roads) =>
            RoadGeometry.RasterizeMulti(roads, SampleSurface, lockedCanalSurfaceY, openCanalEnds.Count > 0 ? openCanalEnds.Contains : null, SampleGround, beside, levels: true, plots);
        var roadFp = hasChainBounds ? RoadsOf(chains) : default;
        var plotFp = hasPlotBounds ? PlotGeometry.RasterizeMulti(plots, SampleSurface, levels: true) : default;

        var given = new List<(long EntryId, PlannerRegistry.StoredVoxelDiff Cell)>();
        if (beside.Count > 0)
        {
            var left = new Dictionary<(int X, int Z), PlannedChain>();
            roadFp = RoadGeometry.JoinBuiltRoads(roadFp, chains, beside, SampleSurface, left);
            // What the road being replaced had under a road that was built later belongs to that road now.
            if (left.Count > 0)
                foreach (var (rid, cells) in taken.Reverts)
                    foreach (var d in cells)
                        if (left.TryGetValue((d.X, d.Z), out var other) && besideIds[other] > rid && pendingReverts.Remove((d.X, d.Y, d.Z), out var kept))
                        {
                            voxels[((d.Z - minZ) * sizeY + d.Y - minY) * spanX + d.X - minX] = kept.WorldOld;
                            given.Add((besideIds[other], d));
                        }
        }

        roadFp = PartSpans.Lay(roadFp, chains, all => RoadGeometry.JoinBuiltRoads(RoadsOf(all), all, beside, SampleSurface));

        // Arcades that are built already: where the new roads run through them they are cut all the way up, and what stays
        // gets a post at its end. The new road notes both, so that without it the arcade is whole again.
        var standing = new Dictionary<(int X, int Z), (int Slot, List<(int From, int To, byte Material, bool Post)> Parts)>();
        var postAt = new Dictionary<(int X, int Z), (int X, int Z)>(); // the column of the new road that an end post is for
        if (roadFp.Columns is { Count: > 0 } newColumns)
            foreach (var (road, columns) in roofed)
            {
                var cut = new HashSet<(int X, int Z)>();
                foreach (var key in columns.Keys)
                    // Of two canals that cross, only the water of the new one goes through the other.
                    if (newColumns.TryGetValue(key, out var there) && (there.Primary.Zone == RoadZone.Water || !road.Profile.IsCanal || !chains[there.Primary.ChainIndex].Profile.IsCanal) &&
                        IsInTheWay(there.Primary, key))
                        cut.Add(key);
                if (cut.Count == 0) continue;

                int? Foot((int X, int Z) key) => FootOf(road.Profile, columns[key].Primary, key.X, key.Z) ??
                    (SampleSurface(key.X, key.Z) is { } top ? (int)MathF.Floor(top - 0.001f) - RoadGeometry.TopCells(road.Profile, columns[key].Primary) : null);

                // A road far below a covered bridge, or a bridge far above an arcade, leaves it whole.
                bool IsInTheWay(RoadCell now, (int X, int Z) key)
                {
                    if (Foot(key) is not { } foot) return true;
                    var made = chains[now.ChainIndex];
                    var at = (int)MathF.Floor(now.SurfaceY - 0.001f);
                    if (now.IsBridgeDeck && at + made.Profile.Boxes.Min(b => b.MinY) > foot + road.Profile.Boxes.Max(b => b.MaxY)) return false;
                    var headroom = Math.Max(0, -made.HeightCells) + (made.Profile.IsCanal ? RoadGeometry.CanalHeadroomCells : RoadGeometry.HeadroomCells);
                    var lowest = road.Profile.Boxes.Where(b => !b.IsFluidOrAir && !road.Profile.StandsOnRoad(b)).Select(b => b.MinY).DefaultIfEmpty(0).Min();
                    return foot + lowest <= at + headroom + 1;
                }

                void Note((int X, int Z) key, int slot, CrossSectionBox box, bool post)
                {
                    if (Foot(key) is not { } foot) return;
                    if (!standing.TryGetValue(key, out var parts)) standing[key] = parts = (slot, []);
                    parts.Parts.Add((foot + box.MinY, foot + box.MaxY, road.Profile.EffectiveMaterial(box), post));
                }
                foreach (var key in cut)
                    foreach (var box in road.Profile.Boxes)
                        if (road.Profile.StandsOnRoad(box) && road.Profile.Builds(box, columns[key].Primary))
                            Note(key, newColumns[key].Primary.ChainIndex, box, post: false);
                foreach (var (key, box) in PartSpans.PostsAtCuts(road, columns, cut))
                {
                    var by = cut.Where(c => Math.Abs(c.X - key.X) <= 8 && Math.Abs(c.Z - key.Z) <= 8).MinBy(c => (c.X - key.X) * (c.X - key.X) + (c.Z - key.Z) * (c.Z - key.Z));
                    if (!newColumns.TryGetValue(by, out var beside2)) continue;
                    Note(key, beside2.Primary.ChainIndex, box, post: true);
                    postAt[key] = by;
                }
            }

        // A covered building that is high enough stays over what goes through it, and only its posts and walls go. Else it is open
        // all the way up there.
        var opened = new Dictionary<(int X, int Z), (int From, int To)>(); // in the plots of this plan
        foreach (var (profile, pad, columns) in halls)
            foreach (var (key, slot, _, _) in Through(columns, pad, hasPlots: true).Where(c => c.IsLow))
            {
                if (!standing.TryGetValue(key, out var parts)) standing[key] = parts = (slot, []);
                foreach (var part in columns[key].Over!) parts.Parts.Add((pad + part.From, pad + part.To + 1, PlotColumn.MaterialOver(columns[key], profile, part.Fill), false));
            }
        if (plotFp.Columns is not null && roadFp.Columns is not null)
            foreach (var plot in plotFp.Columns.Where(q => q.Value.Over is not null).GroupBy(q => q.Value.PlotIndex))
            {
                var ways = Through(plot.ToDictionary(), plot.First().Value.PadY, hasPlots: false);
                foreach (var (key, _, cleared, isLow) in ways) opened[key] = isLow ? cleared with { To = int.MaxValue } : cleared;
                // Between two beams there is nothing overhead, but the floor there would be left hanging over a road that lies lower.
                foreach (var ((x, z), _, _, _) in ways)
                    foreach (var (dx, dz) in (ReadOnlySpan<(int, int)>)[(1, 0), (0, 1)])
                        if (opened.TryGetValue((x + 2 * dx, z + 2 * dz), out var far) && plotFp.Columns.TryGetValue((x + dx, z + dz), out var gap) && gap.PlotIndex == plot.Key && gap.Over is null)
                            opened.TryAdd((x + dx, z + dz), far);
            }

        List<((int X, int Z) Key, int Slot, (int From, int To) Cleared, bool IsLow)> Through(Dictionary<(int X, int Z), PlotColumnEntry> columns, int pad, bool hasPlots)
        {
            var found = new Dictionary<(int X, int Z), (int Slot, (int From, int To) Cleared)>();
            var low = new HashSet<byte>();
            foreach (var (key, col) in columns)
            {
                int slot, from, to;
                if (roadFp.Columns is not null && roadFp.Columns.TryGetValue(key, out var road))
                {
                    var cell = road.Primary;
                    var profile = chains[slot = cell.ChainIndex].Profile;
                    from = (int)MathF.Floor(cell.SurfaceY - 0.001f);
                    to = from + profile.Boxes.Where(b => b.CarveAbove).Select(b => b.MaxY - 1).DefaultIfEmpty(0).Max() + Math.Max(0, -chains[slot].HeightCells) +
                        (profile.HasWater || profile.LevelElevation ? RoadGeometry.CanalHeadroomCells : RoadGeometry.HeadroomCells);
                    if (cell.IsBridgeDeck) from += profile.Boxes.Min(b => b.MinY);
                }
                else if (hasPlots && plotFp.Columns is not null && plotFp.Columns.TryGetValue(key, out var plot))
                {
                    slot = -(plot.PlotIndex + 1);
                    (from, to) = (plot.PadY, plot.PadY + PlotGeometry.HeadroomCells(plots[plot.PlotIndex].Profile));
                }
                else
                {
                    continue;
                }
                var roof = col.Over![^1];
                if (pad + roof.To < from) continue; // a bridge high above it
                found[key] = (slot, (from + 1, to));
                if (pad + roof.From <= to) low.Add(col.Roof);
            }
            var ways = found.Select(f => (f.Key, f.Value.Slot, f.Value.Cleared, low.Contains(columns[f.Key].Roof))).ToList();
            if (ways.Count == 0) return ways;
            // What has no post or wall left goes too, such as an eave beside the road.
            var hanging = columns.Where(q => !(found.ContainsKey(q.Key) && low.Contains(q.Value.Roof)) && found.Keys.Any(k => columns[k].Roof == q.Value.Roof)).Select(q => q.Key).ToHashSet();
            var held = new Queue<(int X, int Z)>(hanging.Where(k => !found.ContainsKey(k) && columns[k].Over![0].From <= columns[k].FloorTop + 1));
            hanging.ExceptWith(held);
            while (held.TryDequeue(out var at))
                for (var i = 0; i < 9; i++)
                    if ((at.X + i % 3 - 1, at.Z + i / 3 - 1) is var beside && hanging.Remove(beside)) held.Enqueue(beside);
            foreach (var key in hanging)
            {
                var (slot, _) = found.MinBy(f => (f.Key.X - key.X) * (f.Key.X - key.X) + (f.Key.Z - key.Z) * (f.Key.Z - key.Z)).Value;
                ways.RemoveAll(q => q.Key == key);
                ways.Add((key, slot, (pad + columns[key].FloorTop + 1, int.MaxValue), true));
            }
            return ways;
        }

        if (PondMeetsWater())
            return Error("A pond would meet another pond, a canal or a moat here, and the water would run out. Leave some ground between them.", creative);

        // Ponds have a water level of their own, so they can't share a place with other water, planned or built.
        bool PondMeetsWater()
        {
            var built = registry.GetItemsInBounds(minX, maxX, minZ, maxZ).Where(i => !replacedIds.Contains(i.EntryId)).ToList();
            static bool HasPond(PlannedPlot? p) => p is { Profile: { IsPond: true } or { Pond: not null } or { Layout.HasWater: true } };
            if (!plots.Exists(HasPond) && !built.Exists(i => HasPond(i.Plot))) return false;

            var ponds = new HashSet<(int X, int Z)>();
            var others = new HashSet<(int X, int Z)>();
            bool Meets(PlannedChain? chain, PlannedPlot? plot, bool isPlanned)
            {
                List<(int X, int Z)> itsPond = [], itsOther = [];
                if (chain is not null && (chain.Profile.HasWater || chain.Profile.LevelElevation))
                    itsOther = [.. RoadGeometry.RasterizeMulti([chain], (_, _) => 0f).Columns?.Keys ?? Enumerable.Empty<(int X, int Z)>()];
                else if (plot is { Profile.HasWater: true } && PlotGeometry.RasterizeMulti([plot], (_, _) => 0f).Columns is { } columns)
                    foreach (var (key, col) in columns)
                    {
                        if (col.Part == PlotPart.Pond || col.Lay is Fill.Water or Fill.Shore) itsPond.Add(key);
                        else if (!col.InsidePlot && !col.Inner && plot.Profile.HasMoat) itsOther.Add(key);
                    }
                // Two that are both built already are no matter of this plan, and one's own moat isn't in the way of its pond.
                if (isPlanned && (itsPond.Exists(key => ponds.Contains(key) || others.Contains(key)) || itsOther.Exists(ponds.Contains))) return true;
                ponds.UnionWith(itsPond);
                others.UnionWith(itsOther);
                return false;
            }
            foreach (var item in built) Meets(item.Chain, item.Plot, false);
            // What lies around a pool is cut into higher ground, and would open the water that is there.
            foreach (var (key, col) in plotFp.Columns ?? [])
                if (col is { InsidePlot: false, Part: PlotPart.None } && (col.ProfileIn(plots).IsLevelPool || plots[col.PlotIndex].Level is not null) && col.NaturalY > col.PadY &&
                    (ponds.Contains(key) || others.Contains(key))) return true;
            foreach (var pond in plots.Skip(ownPlots)) Meets(null, pond, false);
            // One at a time: each one's own columns must not count against it.
            return plots.Take(ownPlots).Any(p => Meets(null, p, true)) || chains.Exists(c => Meets(c, null, true));
        }

        // A canal that isn't finished keeps out of what has water: that would run out into it.
        var watery = new HashSet<(int X, int Z)>();
        if (hasChainBounds && chains.Any(IsOpenCanal))
        {
            foreach (var item in registry.GetItemsInBounds(minX, maxX, minZ, maxZ))
            {
                if (replacedIds.Contains(item.EntryId)) continue;
                if (item.Chain is { Reach: PlannedChain.Whole, Profile.HasWater: true } canal && RoadGeometry.RasterizeMulti([canal], (_, _) => 0f).Columns is { } wet)
                    watery.UnionWith(wet.Keys);
                if (item.Plot is { Profile.HasWater: true } moat)
                    watery.UnionWith(PlotGeometry.AtWater([moat], PlotGeometry.RasterizeMulti([moat], (_, _) => 0f)));
            }
            watery.UnionWith(PlotGeometry.AtWater(plots, plotFp));
        }
        // A canal that is there stays open when a plot goes around it.
        var canals = new HashSet<(int X, int Z)>();
        if (hasPlotBounds)
            foreach (var item in registry.GetItemsInBounds(minX, maxX, minZ, maxZ))
                if (item.Chain is { Profile.IsCanal: true } canal && !replacedIds.Contains(item.EntryId) && RoadGeometry.RasterizeMulti([canal], (_, _) => 0f).Columns is { } itsColumns)
                    canals.UnionWith(itsColumns.Keys);

        static bool IsOpenCanal(PlannedChain c) => c.Reach > 0 && (c.Profile.HasWater || c.Profile.LevelElevation);

        // Collect all unique (cx, cz) touched by plots and/or chains.
        var allKeys = new HashSet<(int X, int Z)>();
        if (plotFp.Columns is not null)
            foreach (var k in plotFp.Columns.Keys) allKeys.Add(k);
        if (roadFp.Columns is not null)
            foreach (var k in roadFp.Columns.Keys) allKeys.Add(k);
        allKeys.UnionWith(standing.Keys);

        if (allKeys.Count == 0)
            return new EvaluatedPlan { Creative = creative, At = pos, Grid = grid };
        if (allKeys.Count > MaxFootprintColumns)
            return Error("Planned blueprint is too large for a single build.", creative);

        var cellsToPlace = 0;
        var cellsToCarve = 0;
        var waterCellsToFill = 0;
        var buildingConflicts = 0;
        var outsideBase = 0;
        var matOrder = new List<byte>(12);
        var matBlockCells = new Dictionary<byte, int>();
        var matTerrainFill = new Dictionary<byte, long>();
        var costs = new Dictionary<(int Owner, int Step, byte Material), (int Blocks, long Fill)>();
        var paidCells = buildPatches && !creative ? new List<PaidCell>() : null;
        var patches = buildPatches ? new BuildPatchSet(grid) : null;
        var colWrites = new Dictionary<int, (Voxel Voxel, int OwnerSlot)>(32);
        var openAbove = chains.Select(c => c.Level is not null || (RoadGeometry.IsPlainRoad(c.Profile) &&
            chains.Concat(beside).Any(o => o.Level is not null && RoadGeometry.IsPlainRoad(o.Profile) && RoadGeometry.Touch(c.Chain, o.Chain)))).ToArray();
        var plotColumn = new PlotColumn();
        var waterCols = buildPatches ? new List<(int X, int Z, int YMin, int YMax)>() : null;
        // Where a player built: that column is left as it is, up to this height. In the way are those that are seen.
        var leftUpTo = new Dictionary<(int X, int Z), int>();
        var inTheWay = new Dictionary<(int X, int Z), (int Y, byte Material)>();
        bool Stays(int cx, int wy, int cz) => leftUpTo.TryGetValue((cx, cz), out var upTo) && wy <= upTo;

        // Per-item diff & footprint captures so each built chain/plot becomes an independently editable Network entry.
        List<PlannerRegistry.BuiltItemCapture>? chainCaptures = null;
        List<PlannerRegistry.BuiltItemCapture>? plotCaptures = null;
        if (buildPatches)
        {
            chainCaptures = new List<PlannerRegistry.BuiltItemCapture>(chains.Count);
            for (var i = 0; i < chains.Count; i++)
                chainCaptures.Add(new PlannerRegistry.BuiltItemCapture(chains[i].Chain.Points.Count >= 2 ? chains[i] : null, null));
            plotCaptures = new List<PlannerRegistry.BuiltItemCapture>(plots.Count);
            for (var i = 0; i < plots.Count; i++)
                plotCaptures.Add(new PlannerRegistry.BuiltItemCapture(null, plots[i].Shape.Points.Count >= 3 ? plots[i] : null));
        }

        void RecordOwnerVoxel(int ownerSlot, int cx, int wy, int cz, Voxel old, byte placedMat, bool placedWater)
        {
            if (chainCaptures is null || plotCaptures is null) return;
            PlannerRegistry.BuiltItemCapture? cap = ownerSlot >= 0 && ownerSlot < chainCaptures.Count
                ? chainCaptures[ownerSlot]
                : ownerSlot < 0 && (-ownerSlot - 1) < plotCaptures.Count
                    ? plotCaptures[-ownerSlot - 1]
                    : null;
            cap?.Add(new PlannerRegistry.StoredVoxelDiff(cx, wy, cz, old, placedMat, placedWater));
        }

        void Tally(byte matId, byte fill)
        {
            cellsToPlace++;
            if (!matBlockCells.ContainsKey(matId))
            {
                matOrder.Add(matId);
                matBlockCells[matId] = 0;
                matTerrainFill[matId] = 0;
            }
            if (matId >= 128) matBlockCells[matId]++;
            else matTerrainFill[matId] += fill;
        }

        foreach (var (cx, cz) in allKeys)
        {
            if (cx < baseMin.X || cx > baseMax.X || cz < baseMin.Z || cz > baseMax.Z)
            {
                outsideBase++;
                continue;
            }
            var lx = cx - minX;
            var lz = cz - minZ;
            if (lx < 0 || lz < 0 || lx >= spanX || lz >= spanZ)
            {
                outsideBase++;
                continue;
            }

            var colOffset = lz * sizeY * spanX + lx;
            colWrites.Clear();
            var anyWork = false;
            var anyCarve = false;
            var carveLo = int.MaxValue;
            var carveHi = int.MinValue;
            var checkLo = int.MaxValue;
            var checkHi = int.MinValue;
            var waterLo = int.MaxValue;
            var waterHi = int.MinValue;
            var waterOwner = int.MinValue;

            // Helper to apply one RoadCell layer using its own PlannedChain's RoadProfile.
            void ApplyRoadLayer(RoadCell rCell, bool under = false)
            {
                var ownerSlot = rCell.ChainIndex;
                var profile = chains[rCell.ChainIndex].Profile;
                int raised = Math.Max(0, chains[rCell.ChainIndex].HeightCells), sunken = Math.Max(0, -chains[rCell.ChainIndex].HeightCells);
                var baseCellY = (int)MathF.Floor(rCell.SurfaceY - 0.001f);
                var frac = rCell.SurfaceY - baseCellY;
                var minSolidDeckY = int.MaxValue;
                var vaultFrom = int.MaxValue; // the same without a roof

                // When joining a new canal into an already-built canal in a separate build:
                // 1) Avoid damming the existing canal's open water channel with our side quay walls / coping / promenades
                //    (including boundary cells like |lat| == 4 where Water and Wall/Curb overlap!).
                // 2) Avoid having our flat Promenade (Sidewalk) shave off an existing canal's higher-priority raised coping.
                var isCanalLayer = profile.HasWater || profile.LevelElevation;
                if (isCanalLayer && chainCaptures is not null && ownerSlot >= 0 && ownerSlot < chainCaptures.Count && chainCaptures[ownerSlot].BuiltSurfaceY <= 0f)
                    chainCaptures[ownerSlot].BuiltSurfaceY = rCell.SurfaceY;
                var inExistingOpenWater = false;
                var wMinY = -4;
                var wMaxY = 0;
                if (lockedCanalSurfaceY.HasValue && isCanalLayer)
                {
                    var foundW = false;
                    for (var i = 0; i < profile.Boxes.Count; i++)
                    {
                        var b = profile.Boxes[i];
                        if (b.Kind != RoadBoxKind.Water) continue;
                        if (!foundW) { wMinY = b.MinY; wMaxY = b.MaxY; foundW = true; }
                        else { if (b.MinY < wMinY) wMinY = b.MinY; if (b.MaxY > wMaxY) wMaxY = b.MaxY; }
                    }
                }

                bool ColumnHasExistingOpenWater(int wx, int wz)
                {
                    if (builtCanalCols.TryGetValue((wx, wz), out var regCol) && regCol.Zone == RoadZone.Water)
                        return regCol.Open;
                    if (!Queries.WaterAvailable) return false;
                    var slx = wx - minX;
                    var slz = wz - minZ;
                    if (slx < 0 || slz < 0 || slx >= spanX || slz >= spanZ) return false;
                    var scol = slz * sizeY * spanX + slx;
                    var yTop = Math.Min(maxY, baseCellY + wMaxY - 1);
                    var yBot = Math.Max(minY, baseCellY + wMinY);
                    for (var wy = yTop; wy >= yBot; wy--)
                    {
                        if (IsSolid(voxels[scol + (wy - minY) * spanX])) continue;
                        try
                        {
                            var wr = Queries.WaterAt(Build.CenterOf(new CellPos(wx, wy, wz)));
                            if (wr.Ok && wr.Wet) return true;
                        }
                        catch (KilnUnavailableException)
                        {
                            return false;
                        }
                    }
                    return false;
                }

                if (lockedCanalSurfaceY.HasValue && isCanalLayer && !rCell.IntersectedByRoadway)
                {
                    var hasSideBox = false;
                    for (var i = 0; i < profile.Boxes.Count; i++)
                    {
                        var b = profile.Boxes[i];
                        if (b.Kind is RoadBoxKind.Roadway or RoadBoxKind.Water or RoadBoxKind.Carve or RoadBoxKind.Foundation)
                            continue;
                        if (profile.Covers(b, rCell.SignedLateralCells)) { hasSideBox = true; break; }
                    }
                    if (hasSideBox)
                        inExistingOpenWater = ColumnHasExistingOpenWater(cx, cz);
                }

                // A bridge resting on a player's roof stops there: anything lower would hang from the ceiling or stand in the
                // room below. One cell above the deck counts too, as a sloped deck can dip just under the roof it meets.
                var roofY = int.MinValue;
                if (profile.IsBridge)
                {
                    var deckTop = baseCellY;
                    for (var i = 0; i < profile.Boxes.Count; i++)
                    {
                        var b = profile.Boxes[i];
                        if (b.Kind == RoadBoxKind.Roadway) deckTop = Math.Max(deckTop, baseCellY + b.MaxY - 1);
                    }
                    for (var wy = Math.Min(maxY, deckTop + 1); wy >= minY; wy--)
                    {
                        if (!voxels[colOffset + (wy - minY) * spanX].IsBuilding || IsOurs(cx, wy, cz)) continue;
                        roofY = wy;
                        break;
                    }
                }

                for (var bi = 0; bi < profile.Boxes.Count; bi++)
                {
                    var box = profile.Boxes[bi];
                    if (!profile.Builds(box, rCell, out var boxMinY)) continue;
                    // The roof of a quay ends where a bridge goes over it.
                    if (under && profile.StandsOnRoad(box)) continue;
                    if (inExistingOpenWater &&
                        box.Kind is not (RoadBoxKind.Roadway or RoadBoxKind.Water or RoadBoxKind.Carve or RoadBoxKind.Foundation))
                        continue;

                    var yLo = baseCellY + boxMinY;
                    var yHi = baseCellY + box.MaxY - 1;

                    // Preserve an already-built canal's raised coping / quay wall when a crossing canal's flat Promenade overlaps it.
                    if (lockedCanalSurfaceY.HasValue && isCanalLayer && box.Kind == RoadBoxKind.Sidewalk)
                    {
                        var hasExistingCoping = builtCanalCols.TryGetValue((cx, cz), out var regC) &&
                            regC.Zone is RoadZone.Curb or RoadZone.Wall;
                        for (var cyCheck = yHi + 1; !hasExistingCoping && cyCheck <= Math.Min(maxY, yHi + 2); cyCheck++)
                        {
                            if (cyCheck < minY) continue;
                            var above = voxels[colOffset + (cyCheck - minY) * spanX];
                            if (above.IsBuilding && IsOurs(cx, cyCheck, cz))
                            {
                                hasExistingCoping = true;
                                break;
                            }
                        }
                        if (!hasExistingCoping && yHi >= minY && yHi <= maxY)
                        {
                            var atTop = voxels[colOffset + (yHi - minY) * spanX];
                            if (atTop.IsBuilding && IsOurs(cx, yHi, cz) &&
                                (ColumnHasExistingOpenWater(cx + 1, cz) || ColumnHasExistingOpenWater(cx - 1, cz) ||
                                 ColumnHasExistingOpenWater(cx, cz + 1) || ColumnHasExistingOpenWater(cx, cz - 1)))
                            {
                                hasExistingCoping = true;
                            }
                        }
                        if (hasExistingCoping) continue;
                    }

                    anyWork = true;
                    if (yLo < checkLo) checkLo = yLo;
                    if (yHi > checkHi) checkHi = yHi;

                    if (box.IsFluidOrAir)
                    {
                        for (var wy = yLo; wy <= yHi; wy++)
                        {
                            if (wy < minY || wy > maxY || wy < roofY) continue;
                            colWrites[wy] = (Voxel.Air, ownerSlot);
                        }
                        if (box.Kind == RoadBoxKind.Water)
                        {
                            var wyLo = Math.Max(minY, yLo);
                            var wyHiEx = Math.Min(maxY + 1, yHi + 1);
                            if (wyHiEx > wyLo)
                            {
                                if (wyLo < waterLo) waterLo = wyLo;
                                if (wyHiEx > waterHi) waterHi = wyHiEx;
                                waterOwner = ownerSlot;
                            }
                        }
                    }
                    else
                    {
                        var mat = profile.EffectiveMaterial(box);
                        if (mat == 0) continue;
                        if (yLo < minSolidDeckY) minSolidDeckY = yLo;
                        if (yLo < vaultFrom && !profile.IsOverhead(box)) vaultFrom = yLo;
                        var isBlock = mat >= 128;
                        // Terrain voxels with Fill < 128 drop below Enshrouded's marching-cubes isosurface threshold,
                        // opening rectangular holes over stone-block foundations (Cobble Street, City Avenue, etc.).
                        // Use full 255 fill whenever a building block sits directly underneath, and keep smooth terrain
                        // slopes in 136..255 so the surface stays continuous with zero tears.
                        var blockBelow = (colWrites.TryGetValue(yLo - 1, out var belowW) && belowW.Voxel.Material >= 128) ||
                            (yLo - 1 >= minY && yLo - 1 <= maxY && voxels[colOffset + (yLo - 1 - minY) * spanX].IsBuilding);
                        var smoothTerrainTop = !isBlock && !blockBelow && !profile.IsBridge && box.Kind == RoadBoxKind.Roadway && box.MinY == 0 && box.MaxY == 1;
                        var topFill = smoothTerrainTop
                            ? (byte)Math.Clamp((int)MathF.Round(136f + frac * 119f), 136, 255)
                            : (isBlock ? (byte)0 : (byte)255);

                        for (var wy = yLo; wy <= yHi; wy++)
                        {
                            if (wy < minY || wy > maxY || wy < roofY) continue;
                            var fill = wy == yHi ? topFill : (isBlock ? (byte)0 : (byte)255);
                            colWrites[wy] = (Voxel.Of(mat, fill), ownerSlot);
                        }

                        if (smoothTerrainTop && box.FillToGround)
                        {
                            var supY = yLo - 1;
                            if (supY >= minY && supY <= maxY && !colWrites.ContainsKey(supY))
                            {
                                var oldSup = voxels[colOffset + (supY - minY) * spanX];
                                if (!oldSup.IsBuilding || IsOurs(cx, supY, cz))
                                    colWrites[supY] = (Voxel.Of(mat, 255), ownerSlot);
                            }
                        }

                        if (box.FillToGround && boxMinY == box.MinY)
                        {
                            var embBottom = Math.Max(minY, yLo - (chains[ownerSlot].Level is null ? RoadGeometry.MaxEmbankmentCells : RoadGeometry.DeepestFillCells) - raised);
                            for (var wy = yLo - 1; wy >= embBottom; wy--)
                            {
                                if (wy < roofY) break;
                                if (wy > maxY || colWrites.ContainsKey(wy)) continue;
                                var old = voxels[colOffset + (wy - minY) * spanX];
                                if (IsSolid(old) || old.IsBuilding) break;
                                colWrites[wy] = (Voxel.Of(mat, isBlock ? (byte)0 : (byte)255), ownerSlot);
                            }
                        }
                    }

                    if (box.CarveAbove || sunken > 0)
                    {
                        anyCarve = true;
                        var cLo = yHi + 1;
                        var headroom = sunken + ((profile.HasWater || profile.LevelElevation)
                            ? RoadGeometry.CanalHeadroomCells
                            : RoadGeometry.HeadroomCells);
                        var cHi = yHi + headroom;
                        if (cLo < carveLo) carveLo = cLo;
                        if (cHi > carveHi) carveHi = cHi;
                        // Keep building-conflict bounds to the normal clearance (not 12 m canal sky carving),
                        // because the carve pass already skips individual non-planner building blocks cleanly!
                        var conflictHi = yHi + RoadGeometry.HeadroomCells + sunken;
                        if (conflictHi > checkHi) checkHi = conflictHi;
                    }
                }

                // Bridge longitudinal structure: vaulted underside arches + architectural pillars & dry-bank abutments.
                if (profile.IsBridge && minSolidDeckY < int.MaxValue && !rCell.IntersectedByRoadway)
                {
                    var pierMat = profile.EffectivePierMaterial();
                    if (pierMat != 0)
                    {
                        var pierIsBlock = pierMat >= 128;
                        var pierVox = Voxel.Of(pierMat, pierIsBlock ? (byte)0 : (byte)255);
                        var overWater = waterHi > waterLo;

                        if (rCell.BridgeVaultDrop > 0 && vaultFrom < int.MaxValue)
                        {
                            var vLo = Math.Max(minY, vaultFrom - rCell.BridgeVaultDrop);
                            // Keep underside arch vault cleanly above any canal waterline so it never dams the canal!
                            if (overWater) vLo = Math.Max(vLo, waterHi);
                            for (var wy = vaultFrom - 1; wy >= vLo; wy--)
                            {
                                if (wy <= roofY) break;
                                if (wy > maxY) continue;
                                if (colWrites.TryGetValue(wy, out var ex) && ex.Voxel.Material != 0) continue;
                                colWrites[wy] = (pierVox, ownerSlot);
                                if (wy < checkLo) checkLo = wy;
                            }
                        }

                        // Skip bank abutments over open canal water; for mid-span piers on wide bridges, place spaced
                        // architectural pillar columns (left, right, and center if wide) rather than a solid wall across water.
                        var allowPierHere = rCell.IsBridgePier;
                        if (allowPierHere && rCell.IsBridgeAbutment && overWater)
                            allowPierHere = false;
                        else if (allowPierHere && !rCell.IsBridgeAbutment)
                        {
                            var halfOuter = profile.MaxOuterCells;
                            if (halfOuter > 2.5f)
                            {
                                var absLat = MathF.Abs(rCell.SignedLateralCells);
                                var isEdgeCol = absLat >= halfOuter - 2.0f;
                                var isCenterCol = halfOuter >= 5.0f && absLat <= 0.9f;
                                allowPierHere = isEdgeCol || isCenterCol;
                            }
                        }

                        if (allowPierHere)
                        {
                            var pierBottom = Math.Max(minY, minSolidDeckY - 36); // up to 18 m tall piers into deep canals/ravines
                            var solidDepth = 0;
                            for (var wy = minSolidDeckY - 1; wy >= pierBottom; wy--)
                            {
                                if (wy <= roofY) break;
                                if (wy > maxY) continue;
                                if (colWrites.TryGetValue(wy, out var ex) && ex.Voxel.Material != 0)
                                {
                                    // Continue right past our own vault/beam cells; only stop when meeting an underpass layer's solid canal bed!
                                    if (ex.OwnerSlot == ownerSlot) continue;
                                    break;
                                }
                                var old = voxels[colOffset + (wy - minY) * spanX];
                                if (IsSolid(old))
                                {
                                    // Sink 2 cells into solid ground/bed so piers anchor cleanly into sloped terrain with zero air gaps.
                                    colWrites[wy] = (pierVox, ownerSlot);
                                    if (wy < checkLo) checkLo = wy;
                                    solidDepth++;
                                    if (solidDepth >= 2) break;
                                    continue;
                                }
                                colWrites[wy] = (pierVox, ownerSlot);
                                if (wy < checkLo) checkLo = wy;
                            }
                        }
                    }
                }
            }

            // 1. Apply plot column first (if any), so intersecting roads/canals take clean precedence over outer plot aprons.
            var plotOwnerSlot = int.MinValue;
            var inPond = false;
            var plotUnderSlot = int.MinValue;
            Dictionary<int, Voxel>? plotUnderByY = null;
            int plotUnderLo = int.MaxValue, plotUnderHi = int.MinValue;
            if (plotFp.Columns is not null && plotFp.Columns.TryGetValue((cx, cz), out var pCol))
            {
                bool IsFilled(int y) => voxels[colOffset + (y - minY) * spanX] is var old && (IsSolid(old) || old.IsBuilding);
                int DeepestFill(PlotColumnEntry of) => plots[of.PlotIndex].Level is null ? RoadGeometry.MaxEmbankmentCells : RoadGeometry.DeepestFillCells;
                bool HangsInAir(PlotColumnEntry of) => of.Inner && !plots[of.PlotIndex].Profile.FillPadToGround;
                // The plot that a pond lies in comes first, as if it had been there before.
                if (plotFp.UnderPonds?.TryGetValue((cx, cz), out var uCol) == true)
                {
                    plotUnderSlot = -(uCol.PlotIndex + 1);
                    plotColumn.Build(uCol, uCol.ProfileIn(plots), minY, maxY, IsFilled, DeepestFill(uCol), HangsInAir(uCol));
                    plotUnderByY = [];
                    foreach (var (y, (material, fill)) in plotColumn.Cells)
                    {
                        plotUnderByY[y] = material == 0 ? Voxel.Air : Voxel.Of(material, fill);
                        colWrites[y] = (plotUnderByY[y], plotUnderSlot);
                    }
                    (plotUnderLo, plotUnderHi) = (carveLo, carveHi) = (plotColumn.CarveLo, plotColumn.CarveHi);
                    (checkLo, checkHi) = (plotColumn.CheckLo, plotColumn.CheckHi);
                }
                var here = plotUnderByY;
                plotOwnerSlot = -(pCol.PlotIndex + 1);
                inPond = pCol.Inner || pCol.Part is PlotPart.Laid or PlotPart.Walk || plots[pCol.PlotIndex].Profile.IsPond;
                var overCanal = pCol is { InsidePlot: true, Part: PlotPart.None or PlotPart.Laid or PlotPart.Walk } && canals.Contains((cx, cz));
                plotColumn.Build(pCol, pCol.ProfileIn(plots), minY, maxY, y =>
                    here is null ? IsFilled(y) && !(overCanal && shared[colOffset + (y - minY) * spanX])
                    : here.TryGetValue(y, out var made) ? IsSolid(made) : IsFilled(y) && !(y >= plotUnderLo && y <= plotUnderHi), DeepestFill(pCol), HangsInAir(pCol));
                if (overCanal)
                {
                    // Only what the plot has below the canal's bed.
                    var bed = minY;
                    while (bed <= maxY && !shared[colOffset + (bed - minY) * spanX]) bed++;
                    foreach (var (y, (material, fill)) in plotColumn.Cells)
                        if (y < bed && bed <= maxY && material != 0) colWrites[y] = (Voxel.Of(material, fill), plotOwnerSlot);
                }
                else
                {
                    // What the plot has where the pond is dug out goes again.
                    if (here is not null)
                        for (var y = Math.Max(minY, plotColumn.CarveLo); y <= Math.Min(maxY, plotColumn.CarveHi); y++)
                            if (here.TryGetValue(y, out var made) && IsSolid(made)) colWrites[y] = (Voxel.Air, plotOwnerSlot);
                    foreach (var (y, (material, fill)) in plotColumn.Cells)
                        colWrites[y] = (material == 0 ? Voxel.Air : Voxel.Of(material, fill), plotOwnerSlot);
                    (carveLo, carveHi) = (Math.Min(carveLo, plotColumn.CarveLo), Math.Max(carveHi, plotColumn.CarveHi));
                    (waterLo, waterHi) = (plotColumn.WaterLo, plotColumn.WaterHi);
                    waterOwner = plotOwnerSlot;
                    (checkLo, checkHi) = (Math.Min(checkLo, plotColumn.CheckLo), Math.Max(checkHi, plotColumn.CheckHi));
                }
                anyCarve = carveHi >= carveLo;
                anyWork = anyCarve || colWrites.Count > 0;
            }

            // 2. Apply underpass channel (e.g. canal beneath bridge), snapshotting what it wrote so if the overpass
            // bridge is later restyled or removed, its voxels revert to the canal's air/water instead of pre-canal grass!
            var primaryOwnerSlot = plotOwnerSlot;
            var underOwnerSlot = int.MinValue;
            var isBridgePrimary = false;
            Dictionary<int, Voxel>? underpassByY = null;
            int underCarveLo = int.MaxValue, underCarveHi = int.MinValue;
            if (roadFp.Columns is not null && roadFp.Columns.TryGetValue((cx, cz), out var mCol) &&
                !(watery.Contains((cx, cz)) && IsOpenCanal(chains[mCol.Primary.ChainIndex])))
            {
                if (mCol.Underpass is { } under)
                {
                    underOwnerSlot = under.ChainIndex;
                    ApplyRoadLayer(under, under: true);
                    if (buildPatches)
                    {
                        underpassByY = new Dictionary<int, Voxel>(colWrites.Count);
                        foreach (var (uy, uEntry) in colWrites)
                            underpassByY[uy] = uEntry.Voxel;
                        if (anyCarve)
                        {
                            underCarveLo = carveLo;
                            underCarveHi = carveHi;
                        }
                    }
                }
                ApplyRoadLayer(mCol.Primary);
                primaryOwnerSlot = mCol.Primary.ChainIndex;
                isBridgePrimary = mCol.Primary.IsBridgeDeck;
            }
            else if (plotUnderByY is not null)
            {
                // Noted as for a bridge over a canal: without the pond the plot is whole again.
                (underOwnerSlot, underpassByY) = (plotUnderSlot, plotUnderByY);
                (underCarveLo, underCarveHi) = (plotUnderLo, plotUnderHi);
            }

            if (anyWork && (primaryOwnerSlot >= 0 ? openAbove[primaryOwnerSlot]
                    : primaryOwnerSlot != int.MinValue && plots[-primaryOwnerSlot - 1] is { Level: not null, Profile.CarvePadAbove: true }))
            {
                // What is built at an elevation of its own can lie deep in a hill, and a road goes down to one like that: the ground over it goes, up to the sky or to a building.
                var top = carveHi;
                foreach (var (y, entry) in colWrites)
                    if (entry.Voxel.Material != 0) top = Math.Max(top, y);
                var clear = Math.Max(minY, top + 1);
                while (clear <= maxY && voxels[colOffset + (clear - minY) * spanX] is var over && IsSolid(over) && !over.IsBuilding && !IsOurs(cx, clear, cz)) clear++;
                if (top != int.MinValue && clear > top + 1)
                {
                    (carveLo, carveHi) = (Math.Min(carveLo, top + 1), clear - 1);
                    anyCarve = true;
                }
            }

            if (opened.TryGetValue((cx, cz), out var open))
                foreach (var y in colWrites.Where(q => q.Value.OwnerSlot == plotOwnerSlot && q.Key >= open.From && q.Key <= open.To).Select(q => q.Key).ToList()) colWrites.Remove(y);
            if (standing.TryGetValue((cx, cz), out var arcade))
                foreach (var (from, to, material, post) in arcade.Parts)
                {
                    // Not where something else stands by now.
                    if (post && !(IsOurs(cx, to - 1, cz) || IsOurs(cx, from - 1, cz))) continue;
                    for (var wy = Math.Max(minY, from); wy < Math.Min(maxY + 1, to); wy++)
                    {
                        var old = voxels[colOffset + (wy - minY) * spanX];
                        if (colWrites.ContainsKey(wy) || (post ? IsSolid(old) && !shared[colOffset + (wy - minY) * spanX] : old.Material != material || !IsOurs(cx, wy, cz))) continue;
                        colWrites[wy] = (post ? Voxel.Of(material, material >= 128 ? (byte)0 : (byte)255) : Voxel.Air, arcade.Slot);
                        anyWork = true;
                    }
                }
            if (!anyWork) continue;

            // Preserve hand-built player buildings, while allowing new roads/canals/bridges to cut cleanly through
            // previously City Planner-built sidewalks, curbs, and quay walls (recorded in WorldData).
            // Bridges skip only the building voxels themselves instead of dropping the whole column, so skybridges and
            // roof-to-ground ramps connect onto rooftops and over parapets; the overlap still counts for the warning.
            // Of blocks that lie buried, or below the waterline, only they stay, and what is below them: not the ground
            // on top of them. Right in the floor or the bed they'd be seen, so there they are replaced.
            var hasBuildingConflict = false;
            var bLo = Math.Max(minY, checkLo);
            var bHi = Math.Min(maxY, checkHi);
            for (var wy = bLo; wy <= bHi; wy++)
            {
                if (voxels[colOffset + (wy - minY) * spanX].IsBuilding && !IsOurs(cx, wy, cz))
                {
                    hasBuildingConflict = true;
                    break;
                }
            }
            var lowest = int.MinValue; // nothing changes below this
            if (hasBuildingConflict && isBridgePrimary) buildingConflicts++;
            else if (hasBuildingConflict)
            {
                var top = maxY;
                while (!voxels[colOffset + (top - minY) * spanX].IsBuilding || IsOurs(cx, top, cz)) top--;
                // A gap that is too low to stand in doesn't make it a room.
                var isCovered = waterHi > waterLo && top < waterHi;
                if (!isCovered)
                {
                    int lowestOver = int.MaxValue, highestOver = top;
                    for (var wy = top + 1; wy <= maxY; wy++)
                        if (IsSolid(voxels[colOffset + (wy - minY) * spanX])) (lowestOver, highestOver) = (Math.Min(lowestOver, wy), wy);
                    // A little ground on a block that stands out is a bed or a roof garden, not a hill.
                    var standsOut = top >= carveLo && top <= carveHi && !(colWrites.TryGetValue(top, out var own) && own.Voxel.Material != 0);
                    isCovered = lowestOver <= top + LowestRoomCells && !(standsOut && highestOver <= top + LowestRoomCells && !IsInTheGround(cx, cz, top));
                }
                lowest = isCovered ? top + 1 : int.MaxValue;
                while (isCovered && lowest > minY && colWrites.TryGetValue(lowest - 1, out var floor) && floor.Voxel.Material != 0 &&
                       voxels[colOffset + (lowest - 1 - minY) * spanX].IsBuilding && !IsOurs(cx, lowest - 1, cz)) lowest--;
                leftUpTo.Add((cx, cz), lowest == int.MaxValue ? lowest : lowest - 1);
                if (lowest > top && (lowest > maxY || (colWrites.TryGetValue(lowest, out var over) ? over.Voxel.Material == 0
                        : (lowest >= carveLo && lowest <= carveHi) || !IsSolid(voxels[colOffset + (lowest - minY) * spanX]))))
                {
                    buildingConflicts++;
                    inTheWay.Add((cx, cz), (top, voxels[colOffset + (top - minY) * spanX].Material));
                }
                if (lowest > maxY) continue;
            }

            foreach (var (wy, entry) in colWrites)
            {
                if (wy < lowest) continue;
                var target = entry.Voxel;
                var ownerSlot = entry.OwnerSlot;
                var idx = colOffset + (wy - minY) * spanX;
                var old = voxels[idx];
                if (old.IsBuilding && !ours[idx] && lowest == int.MinValue) continue;

                var hasRevert = pendingReverts.Remove((cx, wy, cz), out var revPair);
                var patchOld = hasRevert ? revPair.WorldOld : old;
                // Noted even where nothing changes: the replaced item had done it already, or another item that may go before this one.
                var note = hasRevert || shared[idx];
                // When a bridge overpass shares a blueprint with an underpass canal, record the canal's state (e.g. Air)
                // as what the bridge found, so restyling/removing the bridge never resurrects pre-canal grass! The canal
                // notes what it found itself, for when it goes before the bridge.
                var recordedOld = old;
                if (underpassByY is not null && ownerSlot == primaryOwnerSlot && ownerSlot != underOwnerSlot &&
                    (underpassByY.TryGetValue(wy, out var under) || (wy >= underCarveLo && wy <= underCarveHi)))
                {
                    if (note || IsSolid(old) || IsSolid(under)) RecordOwnerVoxel(underOwnerSlot, cx, wy, cz, old, under.Material, placedWater: false);
                    recordedOld = under;
                }

                if (target.Material == 0)
                {
                    // Also what the replaced item had dug out already: removing the new one must bring that ground back.
                    if (note || IsSolid(patchOld) || IsSolid(recordedOld)) RecordOwnerVoxel(ownerSlot, cx, wy, cz, recordedOld, 0, placedWater: false);
                    if (!IsSolid(patchOld)) continue;
                    cellsToCarve++;
                    patches?.Add(new CellPos(cx, wy, cz), Voxel.Air, patchOld);
                    continue;
                }

                var isBlock = target.Material >= 128;
                if (!isBlock && patchOld.Material == target.Material && patchOld.Fill > target.Fill && ownerSlot == plotOwnerSlot && inPond)
                {
                    // The slope of a pond that is changed gets lower here: ground is taken away, so it costs nothing.
                    RecordOwnerVoxel(ownerSlot, cx, wy, cz, recordedOld, target.Material, placedWater: false);
                    cellsToCarve++;
                    patches?.Add(new CellPos(cx, wy, cz), target, patchOld);
                    continue;
                }
                if (patchOld.Material == target.Material && (isBlock || patchOld.Fill >= target.Fill))
                {
                    if (note)
                        RecordOwnerVoxel(ownerSlot, cx, wy, cz, recordedOld, target.Material, placedWater: false);
                    continue;
                }

                Tally(target.Material, target.Fill);
                if (along is not null)
                {
                    // What a pond that is there already costs is a part of what its plot costs.
                    var payer = -ownerSlot - 1 >= ownPlots ? -pondIn[-ownerSlot - 1 - ownPlots].Plot - 1 : ownerSlot;
                    var part = (payer, ownerSlot < 0 ? 0 : StepAt(along[ownerSlot].GetValueOrDefault(postAt.GetValueOrDefault((cx, cz), (cx, cz)))), target.Material);
                    var (blocks, ground) = costs.GetValueOrDefault(part);
                    costs[part] = isBlock ? (blocks + 1, ground) : (blocks, ground + target.Fill);
                }
                paidCells?.Add(new PaidCell(cx, (short)wy, cz, target.Material));
                patches?.Add(new CellPos(cx, wy, cz), target, patchOld);
                RecordOwnerVoxel(ownerSlot, cx, wy, cz, recordedOld, target.Material, placedWater: false);
            }

            // A canal gets its water with its last part: it would run out where the canal ends for now.
            var staysDry = waterOwner >= 0 && chains[waterOwner].Reach != PlannedChain.Whole;
            if (waterHi > waterLo && !staysDry && cx > baseMin.X && cx < baseMax.X && cz > baseMin.Z && cz < baseMax.Z)
            {
                var wStart = -1;
                for (var wy = waterLo; wy <= waterHi; wy++)
                {
                    var isWaterCell = wy < waterHi && wy >= lowest && (!colWrites.TryGetValue(wy, out var written) || written.Voxel.Material == 0);
                    if (isWaterCell)
                    {
                        // Where there was only air nothing is dug, but removing the item must take the water out there too.
                        if (waterOwner != int.MinValue && !IsSolid(voxels[colOffset + (wy - minY) * spanX]))
                            RecordOwnerVoxel(waterOwner, cx, wy, cz, Voxel.Air, 0, placedWater: true);
                        if (wStart < 0) wStart = wy;
                    }
                    else if (wStart >= 0)
                    {
                        waterCellsToFill += wy - wStart;
                        waterCols?.Add((cx, cz, wStart, wy));
                        wStart = -1;
                    }
                }
            }

            if (anyCarve)
            {
                var cLo = Math.Max(Math.Max(minY, lowest), carveLo);
                var cHi = Math.Min(maxY, carveHi);
                for (var wy = cLo; wy <= cHi; wy++)
                {
                    if (colWrites.ContainsKey(wy)) continue;
                    var idx = colOffset + (wy - minY) * spanX;
                    var old = voxels[idx];
                    if ((old.IsBuilding && !ours[idx]) || (!IsSolid(old) && !shared[idx])) continue;
                    var hasRevert = pendingReverts.Remove((cx, wy, cz), out var revPair);
                    var patchOld = hasRevert ? revPair.WorldOld : old;
                    // Headroom carved inside an underpass canal's clearance belongs to the canal (NOT the bridge overhead),
                    // so restyling or removing the bridge never resurrects pre-canal grass!
                    var carveOwner = underOwnerSlot != int.MinValue && wy >= underCarveLo && wy <= underCarveHi
                        ? underOwnerSlot
                        : primaryOwnerSlot;
                    if (carveOwner != int.MinValue)
                        RecordOwnerVoxel(carveOwner, cx, wy, cz, old, 0, placedWater: false);
                    if (!IsSolid(patchOld)) continue; // the replaced item or another one had dug it out already
                    cellsToCarve++;
                    patches?.Add(new CellPos(cx, wy, cz), Voxel.Air, patchOld);
                }
            }
        }

        // Emit any leftover voxels from replaced Network entries that weren't overwritten by the replacement item.
        foreach (var ((rx, ry, rz), (worldOld, revTarget)) in pendingReverts)
        {
            if (Stays(rx, ry, rz) || IsAsBefore(worldOld, revTarget)) continue;
            if (!IsSolid(revTarget)) cellsToCarve++;
            patches?.Add(new CellPos(rx, ry, rz), revTarget, worldOld);
        }

        var networkCaptures = new List<PlannerRegistry.BuiltItemCapture>();
        if (chainCaptures is not null && plotCaptures is not null)
        {
            // What stays of a replaced item belongs to the one that replaces it.
            foreach (var (rid, cells) in taken.Reverts)
                foreach (var d in cells)
                    if (Stays(d.X, d.Y, d.Z)) staying.Add((rid, d));
            foreach (var (rid, d) in staying)
            {
                var chain = chains.FindIndex(c => c.ReplacingEntryId == rid);
                (chain >= 0 ? chainCaptures[chain] : plotCaptures[plots.FindIndex(p => p.ReplacingEntryId == rid)]).Add(d);
            }
            // What passes over another item comes after it: it stands on what the other one made.
            chainCaptures.RemoveAll(c => c.Chain is not { } road || road.Reach == PlannedChain.NotYet);
            networkCaptures.AddRange(chainCaptures.Where(c => !RoadGeometry.IsFloatingProfile(c.Chain!.Profile)));
            networkCaptures.AddRange(plotCaptures.Where(p => p.Plot is { Profile.IsPond: false }));
            networkCaptures.AddRange(plotCaptures.Where(p => p.Plot is { Profile.IsPond: true })); // they lie in the plots
            networkCaptures.AddRange(chainCaptures.Where(c => RoadGeometry.IsFloatingProfile(c.Chain!.Profile)));
        }

        List<CellBox> oldWater = [], wasDug = [];
        if (buildPatches && Water.Available && taken.Wet.Count > 0)
        {
            wasDug = OldWaterRuns(taken.Wet, [], baseMin, baseMax);
            var stays = new HashSet<(int X, int Y, int Z)>();
            foreach (var (x, z, lo, hi) in waterCols!)
                for (var y = lo; y < hi; y++) stays.Add((x, y, z));
            oldWater = OldWaterRuns(taken.Wet, stays, baseMin, baseMax);
        }
        var waterRuns = waterCols is { Count: > 0 } ? CoalesceWaterRuns(waterCols) : [];
        var demands = new List<MaterialDemand>(matOrder.Count);
        var needs = new List<(uint Item, int Count)>(matOrder.Count);
        foreach (var matId in matOrder)
        {
            var itemId = catalog.ItemIdFor(matId);
            if (!creative && itemId == 0)
                return Error($"Material {matId} cannot be placed in survival mode.", creative);

            var needed = ItemsFor(matId, matBlockCells[matId], matTerrainFill[matId]);
            if (needed > 0 && itemId != 0) needs.Add((itemId, needed));
            if (creative) needed = 0;
            if (needed > 0 || (creative && (matBlockCells[matId] > 0 || matTerrainFill[matId] > 0)))
                demands.Add(new MaterialDemand(matId, itemId, needed));
        }

        var metricPrimary = roadFp.TotalLengthMetres > 0f ? roadFp.TotalLengthMetres : plotFp.TotalAreaSqMetres;
        var metricSecondary = roadFp.TotalLengthMetres > 0f ? roadFp.MaxSlopePercent : plotFp.TotalPerimeterMetres;

        return new EvaluatedPlan
        {
            Creative = creative,
            At = pos,
            Grid = grid,
            FootprintColumns = allKeys.Count,
            CellsToPlace = cellsToPlace,
            CellsToCarve = cellsToCarve,
            WaterCellsToFill = waterCellsToFill,
            BuildingConflicts = buildingConflicts,
            InTheWay = inTheWay,
            OutsideBaseColumns = outsideBase,
            TotalLengthMetres = metricPrimary,
            MaxSlopePercent = metricSecondary,
            WaterWarning = waterWarning,
            Demands = demands,
            Needs = needs,
            PaidCells = paidCells ?? [],
            Patches = patches,
            WaterRuns = waterRuns,
            OldWater = oldWater,
            WasDug = wasDug,
            ReplacedEntryIds = replacedIds,
            NetworkCaptures = networkCaptures,
            Given = given,
            Costs = costs,
        };
    }

    // ---- Undo ----

    public async Task<RoadUndoResult> UndoAsync(Player player, RoadUndoRequest req)
    {
        if (!_history.TryGetValue(player.Entity, out var list) || list.Count == 0)
            return new RoadUndoResult(req.Seq, false, "No builds to undo.", 0);

        var last = list[^1];
        if (registry.LockedOf(last.JournalId) is { } locked)
            return new RoadUndoResult(req.Seq, false, $"{locked} is locked. Unlock it to undo.", list.Count);
        var sw = Stopwatch.StartNew();
        // Only what the undo takes out of the world is given back: what was dug out since is in someone's bag already.
        var standing = new Dictionary<PaidCell, Voxel>();
        if (!await ReadCells(last.PaidCells, (cell, now) => { if (now.Material == cell.Material) standing[cell] = now; }))
            return new RoadUndoResult(req.Seq, false, "Base terrain is still loading. Try again in a moment.", list.Count);
        // What comes back is put away first: without room for all of it the build stays, or the rest would be lost.
        var ledger = new ItemLedger(log);
        var chests = ChestsFor(player.Entity, last.At, deposit: true);
        var expected = DueOf(last, [.. standing.Keys], standing, out _);
        int noRoom = 0, dueInAll = 0;
        UndoResult? undone;
        try
        {
            for (var i = 0; i < last.PaidItems.Count; i++)
            {
                dueInAll += expected[i];
                if (expected[i] > 0)
                    noRoom += await ledger.Put(player.Entity, chests, new ItemId(last.PaidItems[i].ItemId), expected[i], req.GiveBackToChests, notify: false);
            }
            if (noRoom > 0)
            {
                await ledger.Rollback();
                log.Info($"player {player.Entity.Value}: journal {last.JournalId} not undone, no room for {noRoom} of {dueInAll} items");
                return new RoadUndoResult(req.Seq, false,
                    $"No room for {noRoom:N0} of the {dueInAll:N0} items you would get back. Make room in your bag or in this base's chests first.", list.Count);
            }
            undone = await Build.UndoEntry(last.JournalId);
        }
        catch
        {
            await ledger.Rollback();
            throw;
        }
        if (undone is null)
        {
            await ledger.Rollback();
            list.RemoveAt(list.Count - 1);
            registry.RemoveJournal(last.JournalId);
            return new RoadUndoResult(req.Seq, false, "That build is no longer in the session undo journal.", list.Count);
        }

        var kept = undone.CellsKept;
        var cells = kept > 0 ? registry.CellsOf(last.JournalId) : [];
        list.RemoveAt(list.Count - 1);
        registry.RemoveJournal(last.JournalId);
        if (cells.Count > 0) kept -= await TakeOutRests(player.Entity, cells);
        await PourBack(player.Entity, last.WaterBefore);

        var takenOut = new HashSet<PaidCell>(standing.Keys);
        if (standing.Count > 0)
            await ReadCells([.. standing.Keys], (cell, now) => { if (now == standing[cell]) takenOut.Remove(cell); });
        var due = DueOf(last, takenOut, standing, out var stayed); // stayed: paid for, and the undo didn't take it out

        var totalReturned = 0;
        var totalPaid = 0;
        var refundParts = new List<string>(last.PaidItems.Count);
        for (var i = 0; i < last.PaidItems.Count; i++)
        {
            var p = last.PaidItems[i];
            if (p.Count <= 0 || p.ItemId == 0) continue;
            totalPaid += p.Count;
            var tooMany = expected[i] - due[i];
            if (tooMany > 0 && await ledger.Take(player.Entity, chests, new ItemId(p.ItemId), tooMany) != 0)
                log.Warn($"player {player.Entity.Value}: {tooMany} x item {p.ItemId:x8} given back too many");
            if (due[i] == 0) continue;
            totalReturned += due[i];
            refundParts.Add($"{due[i]} {Items.DisplayName(new ItemId(p.ItemId)) ?? $"Material {p.MaterialId}"}");
        }

        var refundNote = refundParts.Count switch
        {
            0 => "",
            1 => $" Returned {refundParts[0]}.",
            _ => $" Returned {totalReturned} items ({refundParts.Count} materials).",
        };
        if (stayed > 0)
            refundNote += $" Nothing back for {stayed} {(stayed == 1 ? "block" : "blocks")} dug out or changed since.";

        sw.Stop();
        log.Info($"player {player.Entity.Value}: undid journal {last.JournalId} in {sw.Elapsed.TotalMilliseconds:0.0} ms " +
                 $"(kept {kept} newer cells of {undone.CellsKept}, refunded {totalReturned}/{totalPaid}){refundNote}");

        var msg = kept > 0 && stayed == 0
            ? $"Undid last build (kept {kept} blocks you edited since).{refundNote}"
            : $"Undid last build.{refundNote}";
        // The plan is for the base it was made in.
        var isHere = player.Position is { } here && FindBase(here) is { } zone && zone.Contains(last.At);
        var goesOn = last.PlanBefore is { } plan && list.LastOrDefault()?.Rest is { } rest && HasAnyOf(rest, plan.Chains, plan.Plots);
        return new RoadUndoResult(req.Seq, true, msg, list.Count, isHere ? last.PlanBefore : null, goesOn)
        {
            Elsewhere = !isHere && last.PlanBefore is { } gone ? new UndonePlan(gone, last.At, [.. last.PaidItems.Where(p => p.ItemId != 0).Select(p => (p.ItemId, p.Count))]) : null,
        };
    }

    /// <summary>
    /// An undo leaves every cell that isn't exactly as it was built, so where someone dug away a part of the ground, the rest of
    /// it would stay behind. That goes too, as when it's deleted. Returns how many cells that were.
    /// </summary>
    private async Task<long> TakeOutRests(EntityId player, List<PlannerRegistry.StoredVoxelDiff> cells)
    {
        if (Build.Grid is not { } grid) return 0;
        var before = new Dictionary<PaidCell, Voxel>(cells.Count);
        foreach (var d in cells) before[new(d.X, (short)d.Y, d.Z, d.PlacedMaterial)] = d.Old;
        var patches = new BuildPatchSet(grid);
        var rests = 0;
        var all = await ReadCells(before.Keys, (cell, now) =>
        {
            if (!PlannerRegistry.StoredVoxelDiff.Has(now, cell.Material) || IsAsBefore(now, before[cell])) return;
            patches.Add(new CellPos(cell.X, cell.Y, cell.Z), before[cell], now);
            rests++;
        });
        if (!all || rests == 0) return 0;
        var (stopped, _, _) = await Apply(patches, new BuildOptions
        {
            Actor = player, Flags = BuildFlags.InBases | BuildFlags.GameSave | BuildFlags.RespectZones, Journal = false, Label = "city-planner undo",
        }, player, "Undo");
        if (stopped is null) return rests;
        log.Warn($"player {player.Value}: {rests} cells that were dug into stay after the undo: {stopped}");
        return 0;
    }

    /// <summary>How much of each paid material comes back when <paramref name="takenOut"/> is taken out of the world.</summary>
    /// <param name="stayed">How many cells that were paid for aren't among those.</param>
    private static int[] DueOf(BuiltRoad built, HashSet<PaidCell> takenOut, Dictionary<PaidCell, Voxel> standing, out int stayed)
    {
        var amounts = new Dictionary<byte, (long TakenOut, int CellsLeft)>();
        foreach (var cell in built.PaidCells)
        {
            var a = amounts.GetValueOrDefault(cell.Material);
            amounts[cell.Material] = takenOut.Contains(cell)
                ? a with { TakenOut = a.TakenOut + AmountIn(standing[cell]) }
                : a with { CellsLeft = a.CellsLeft + 1 };
        }
        stayed = amounts.Values.Sum(a => a.CellsLeft);
        return [.. built.PaidItems.Select(p =>
        {
            if (p.Count <= 0 || p.ItemId == 0) return 0;
            var (amount, cellsLeft) = amounts.GetValueOrDefault(p.MaterialId);
            return cellsLeft == 0 ? p.Count
                : (int)Math.Min(p.Count, p.MaterialId >= 128 ? amount : amount / (255L * RoadGeometry.TerrainCellsPerItem));
        })];
    }

    private static bool HasAnyOf(PlannedItems plan, List<PlannedChain> chains, List<PlannedPlot> plots) =>
        chains.Any(c => plan.Chains.Any(p => PlannerRegistry.IsSame(p, c))) || plots.Any(q => plan.Plots.Any(p => PlannerRegistry.IsSame(p, q)));

    /// <summary>The ponds that are built and lie wholly on the pads of <paramref name="plots"/>, as plans that replace them, and which plot
    /// each is in.</summary>
    private List<(PlannedPlot Pond, int Plot)> PondsIn(List<PlannedPlot> plots, HashSet<long> replaced)
    {
        var found = new List<(PlannedPlot Pond, int Plot)>();
        if (!PlotGeometry.TryBoundsMulti(plots, out var x0, out var x1, out var z0, out var z1)) return found;
        Dictionary<(int X, int Z), PlotColumnEntry>? pads = null;
        foreach (var item in registry.GetItemsInBounds(x0, x1, z0, z1))
        {
            if (item.Plot is not { Profile.IsPond: true } pond || replaced.Contains(item.EntryId) || !registry.KnowsCells(item.EntryId)) continue;
            pads ??= PlotGeometry.RasterizeMulti([.. plots.Select(p => p.Profile.IsPond ? new PlannedPlot(p.Profile, new PlotShape(false)) : p)], (_, _) => 0f).Columns;
            var columns = PlotGeometry.RasterizeMulti([pond], (_, _) => 0f).Columns;
            if (columns.Count == 0 || !columns.Keys.All(key => pads.TryGetValue(key, out var pad) && pad.InsidePlot)) continue;
            found.Add((new PlannedPlot(pond.Profile, pond.Shape, pond.StyleName, item.EntryId) { Name = pond.Name }, pads[columns.Keys.First()].PlotIndex));
        }
        return found;
    }

    // ---- Water ----

    /// <summary>
    /// Fills <paramref name="runs"/> until they are full. The game's water sees dug ground a little late, and takes no
    /// water where it still sees the old ground, one water tile at a time. So what is missing is poured again a moment later.
    /// </summary>
    /// <returns>Why the build has to stop, how much was added in cells, and whether it's full.</returns>
    private async Task<(string? Stopped, double Added, bool Full)> Pour(List<CellBox> runs, WaterOptions options, EntityId player, string what)
    {
        const int ticksBetween = 10, most = 40, patience = 4;
        const double nearly = 0.03; // what the game says about a full cell isn't more exact than this
        var watch = Stopwatch.StartNew();
        var room = runs.Sum(r => (double)r.SizeX * r.SizeY * r.SizeZ);
        double added = 0, missing = 0, firstMissing = 0, least = double.MaxValue;
        var leastAt = 1;
        var refusals = 0;
        string? refusal = null;
        var toFill = runs;
        var round = 1;
        for (; ; round++)
        {
            foreach (var run in toFill)
            {
                if (Players.Find(player) is null) return ("Player left during water fill.", added, false);
                var poured = await Water.Fill(run, options);
                added += poured.CellsAdded;
                if (poured.Ok) continue;
                refusals++;
                refusal ??= $"{run}: {poured.Reason}";
                if (poured.Reason.Contains("server stopped", StringComparison.OrdinalIgnoreCase)) return (poured.Reason, added, false);
            }
            (missing, toFill) = await Missing(runs);
            if (round == 1) firstMissing = missing;
            if (missing < least * 0.95) (least, leastAt) = (missing, round);
            // If it runs out somewhere, more of it doesn't help.
            if (missing <= 1 || (missing <= room * nearly && round - leastAt >= patience) || round == most || added > room * 2) break;
            for (var i = 0; i < ticksBetween; i++) await scheduler.NextTick();
        }
        var full = missing <= Math.Max(1, room * nearly);
        if (round > 1 || refusals > 0)
            log.Info($"player {player.Value}: water for {what}: room for {room:0} cells, added {added:0.#}, missing {firstMissing:0} at first and {missing:0} " +
                     $"after {round} times in {watch.Elapsed.TotalSeconds:0.0} s, refused {refusals}{(refusal is null ? "" : $" (first: {refusal})")}");
        return (null, added, full);
    }

    /// <summary>The water that was there before a build or a deletion: undoing brings back the ground, but often not the water.</summary>
    private async Task PourBack(EntityId player, List<CellBox> runs)
    {
        if (runs.Count == 0 || !Water.Available) return;
        // The build it belongs to has its own record of this water, so undoing that one takes it out.
        await Pour(runs, new WaterOptions
        {
            Actor = player, Flags = BuildFlags.InBases | BuildFlags.GameSave | BuildFlags.RespectZones, Journal = false, Label = "city-planner undo", ColumnsPerStep = 32,
        }, player, "undo");
    }

    /// <summary>How much water <paramref name="runs"/> still lack, in cells, and which of them.</summary>
    private async Task<(double Cells, List<CellBox> Runs)> Missing(List<CellBox> runs)
    {
        long units = 0;
        var lacking = new List<CellBox>();
        await EachColumn(runs, (run, x, cells, water) =>
        {
            long lacks = 0;
            for (var y = 0; y < run.SizeY; y++)
                if (cells[y * run.SizeX + x] is { IsAir: true, IsBuilding: false }) lacks += Math.Max(0, Water.UnitsPerCell - water[y]);
            units += lacks;
            if (lacks > 0 && (lacking.Count == 0 || lacking[^1] != run)) lacking.Add(run);
        });
        return (units / (double)Water.UnitsPerCell, lacking);
    }

    /// <summary>Where there is water in <paramref name="runs"/>.</summary>
    private async Task<List<CellBox>> WetIn(List<CellBox> runs)
    {
        if (runs.Count == 0 || !Water.Available) return [];
        var wet = new List<(int X, int Z, int YMin, int YMax)>();
        await EachColumn(runs, (run, x, _, water) =>
        {
            for (var y = 0; y < run.SizeY; y++)
            {
                if (water[y] < Water.UnitsPerCell / 2) continue;
                var from = y;
                while (y + 1 < run.SizeY && water[y + 1] >= Water.UnitsPerCell / 2) y++;
                wet.Add((run.X + x, run.Z, run.Y + from, run.Y + y + 1));
            }
        });
        return CoalesceWaterRuns(wet);
    }

    /// <summary>Reads the ground and the water of each column. One that can't be read is left out.</summary>
    private async Task EachColumn(List<CellBox> runs, Action<CellBox, int, Voxel[], IReadOnlyList<ushort>> seen)
    {
        var slice = Stopwatch.StartNew();
        foreach (var run in runs)
        {
            if (!Build.TryRead(run, out var cells)) continue;
            for (var x = 0; x < run.SizeX; x++)
            {
                if (slice.Elapsed.TotalMilliseconds >= SliceMs)
                {
                    await scheduler.NextTick();
                    slice.Restart();
                }
                var column = Water.Column(run.X + x, run.Z, run.Y, run.Y + run.SizeY);
                // Only so much water can be read in one tick.
                for (var i = 0; i < 20 && !column.Ok; i++)
                {
                    await scheduler.NextTick();
                    slice.Restart();
                    column = Water.Column(run.X + x, run.Z, run.Y, run.Y + run.SizeY);
                }
                if (column.Ok) seen(run, x, cells, column.Units);
            }
        }
    }

    // ---- Helpers ----

    /// <summary>Reads each of <paramref name="cells"/> from the world, a tile at a time. False when a tile didn't load in time.</summary>
    private async Task<bool> ReadCells(IReadOnlyCollection<PaidCell> cells, Action<PaidCell, Voxel> seen)
    {
        var slice = Stopwatch.StartNew();
        foreach (var tile in cells.GroupBy(c => (c.X / TileCells, c.Z / TileCells)))
        {
            if (slice.Elapsed.TotalMilliseconds >= SliceMs)
            {
                await scheduler.NextTick();
                slice.Restart();
            }
            int minX = tile.Min(c => c.X), minY = tile.Min(c => c.Y), minZ = tile.Min(c => c.Z);
            var box = new CellBox(minX, minY, minZ, tile.Max(c => c.X) - minX + 1, tile.Max(c => c.Y) - minY + 1, tile.Max(c => c.Z) - minZ + 1);
            if ((!Build.IsLoaded(box) && !await Build.Load(box, TimeSpan.FromSeconds(5))) || !Build.TryRead(box, out var voxels))
                return false;
            foreach (var c in tile)
                seen(c, voxels[((c.Z - minZ) * box.SizeY + c.Y - minY) * box.SizeX + c.X - minX]);
        }
        return true;
    }

    private void RememberBuild(EntityId player, BuiltRoad built)
    {
        if (!_history.TryGetValue(player, out var list))
            _history[player] = list = [];
        list.Add(built);
        if (list.Count > MaxUndoDepth)
            list.RemoveAt(0);
    }

    public List<EntityId> ChestsFor(EntityId player, WorldPosition at, bool deposit)
    {
        var chests = new List<EntityId>();
        if (!Bases.Available) return chests;
        var who = Players.Find(player);
        if (who is { PermissionsKnown: true } && !who.Can(PlayerPermissions.AccessInventories))
            return chests;

        var here = Bases.At(at)?.Id is { IsNone: false } found ? found : (BaseId?)null;
        if (here is { } id)
        {
            foreach (var chest in Bases.Storage(id, deposit))
                if (World.Position(chest) is not { } where || !Gameplay.IsDenied(player, where, GameplayActions.Interact, out _))
                    chests.Add(chest);
        }

        if (!deposit && serverConfig().OtherBases)
        {
            foreach (var b in Bases.All)
            {
                if (here is { } x && b.Id.Equals(x)) continue;
                if (Bases.MayBuildAvailable && who is not null && !Bases.MayBuild(who, b).Allowed) continue;
                foreach (var chest in Bases.Storage(b.Id))
                    if (World.Position(chest) is not { } where || !Gameplay.IsDenied(player, where, GameplayActions.Interact, out _))
                        chests.Add(chest);
            }
        }

        return chests;
    }

    private (int InBag, int InBaseChests, int InOtherBases) CountStock(EntityId player, WorldPosition at, ItemId item)
    {
        var inBag = ItemLedger.Held(player, item);
        var inBase = 0;
        var inOther = 0;

        if (!Bases.Available) return (inBag, 0, 0);
        var who = Players.Find(player);
        if (who is { PermissionsKnown: true } && !who.Can(PlayerPermissions.AccessInventories))
            return (inBag, 0, 0);

        var here = Bases.At(at)?.Id is { IsNone: false } found ? found : (BaseId?)null;
        if (here is { } id)
        {
            foreach (var chest in Bases.Storage(id, deposit: false))
                if (World.Position(chest) is not { } where || !Gameplay.IsDenied(player, where, GameplayActions.Interact, out _))
                    inBase += ItemLedger.Held(chest, item);
        }

        if (serverConfig().OtherBases)
        {
            foreach (var b in Bases.All)
            {
                if (here is { } x && b.Id.Equals(x)) continue;
                if (Bases.MayBuildAvailable && who is not null && !Bases.MayBuild(who, b).Allowed) continue;
                foreach (var chest in Bases.Storage(b.Id))
                    if (World.Position(chest) is not { } where || !Gameplay.IsDenied(player, where, GameplayActions.Interact, out _))
                        inOther += ItemLedger.Held(chest, item);
            }
        }

        return (inBag, inBase, inOther);
    }

    private static string? Refusal(EntityId player, WorldPosition at)
    {
        if (Bases.Available && Bases.At(at) is not null && Players.Find(player) is { PermissionsKnown: true } p && !p.Can(PlayerPermissions.EditBase))
            return "You don't have permission to edit this base.";
        if (Gameplay.IsDenied(player, at, GameplayActions.Build | GameplayActions.Break, out _))
            return "This area is protected.";
        return null;
    }

    public static PlayerBase? FindBase(WorldPosition pos)
    {
        foreach (var b in Build.Bases)
            if (!b.Abandoned && b.Contains(pos)) return b;
        return null;
    }

    private static bool IsSolid(Voxel v) => !PlannerRegistry.StoredVoxelDiff.IsEmpty(v);

    /// <summary>Whether a cell needs no change to be as it was. Paint alone doesn't count.</summary>
    private static bool IsAsBefore(Voxel now, Voxel before) =>
        IsSolid(now) ? now.Material == before.Material && (now.Material >= 128 || now.Fill == before.Fill) : !IsSolid(before);

    private static EvaluatedPlan Error(string message, bool creative = false) =>
        new() { Error = message, Creative = creative };
}
