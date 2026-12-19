using System.Diagnostics;
using Kiln;

namespace CityPlanner;

/// <summary>
/// Server-side road planner, builder, and session undo manager. Uses one shared evaluation pipeline so preview
/// footprints/costs match actual built voxels, applies sparse voxel edits in sliced engine blocks inside a single
/// <see cref="BuildTransaction"/> for atomic undo, and handles survival material payment/refunds via <see cref="ItemLedger"/>.
/// Tick thread.
/// </summary>
internal sealed class RoadPlanner(
    MaterialCatalog catalog,
    RoadRecipes recipes,
    Func<PlannerServerConfig> serverConfig,
    Scheduler scheduler,
    Logger log)
{
    public const string BuildLabel = "city-planner road";

    private const int TileCells = 64;
    private const int MaxHeightCells = 192;
    private const double SliceMs = 4.0;
    private const int MaxFootprintColumns = 32_768;
    private const int PatchBlocksPerTick = 16;
    private const int MaxUndoDepth = 20;

    private sealed record BuiltRoad(
        long JournalId,
        byte MaterialId,
        uint ItemId,
        int ItemsPaid,
        WorldPosition At);

    private readonly Dictionary<EntityId, List<BuiltRoad>> _history = [];

    public int UndoCount(EntityId player) => _history.TryGetValue(player, out var list) ? list.Count : 0;

    public void Forget(EntityId player) => _history.Remove(player);

    // ---- Shared road plan evaluation ----

    private sealed class EvaluatedPlan
    {
        public string? Error { get; init; }
        public bool Creative { get; init; }
        public byte MaterialId { get; init; }
        public uint ItemId { get; init; }
        public WorldPosition At { get; init; }
        public VoxelGrid? Grid { get; init; }
        public int FootprintColumns { get; init; }
        public int CellsToPlace { get; init; }
        public int CellsToCarve { get; init; }
        public int BuildingConflicts { get; init; }
        public int OutsideBaseColumns { get; init; }
        public int ItemsNeeded { get; init; }
        public float TotalLengthMetres { get; init; }
        public float MaxSlopePercent { get; init; }
        public BuildPatchSet? Patches { get; init; }
    }

    private async Task<EvaluatedPlan> EvaluateAsync(
        Player player,
        byte materialId,
        int widthMetres,
        bool hugTerrain,
        List<List<RoadPoint>> chains,
        bool buildPatches)
    {
        if (!Build.Available || Build.Grid is not { } grid)
            return Error("World building data is unavailable.");

        if (player.Position is not { } pos)
            return Error("Could not read your position.");

        var baseZone = FindBase(pos);
        if (baseZone is null)
            return Error("Stand inside a Flame Altar base to plan or build roads.");

        var creative = Creative.IsOn(player.Entity);
        if (Refusal(player.Entity, pos) is { } refusal)
            return Error(refusal, creative);

        if (materialId == 0)
            return Error("Pick a road material first.", creative);

        var itemId = catalog.ItemIdFor(materialId);
        if (!creative && itemId == 0)
            return Error("That material cannot be placed in survival mode.", creative);

        if (!RoadGeometry.TryBounds(chains, widthMetres, out var minX, out var maxX, out var minZ, out var maxZ))
            return new EvaluatedPlan { Creative = creative, MaterialId = materialId, ItemId = itemId, At = pos, Grid = grid };

        minX = Math.Clamp(minX, 0, grid.CellsX - 1);
        maxX = Math.Clamp(maxX, minX, grid.CellsX - 1);
        minZ = Math.Clamp(minZ, 0, grid.CellsZ - 1);
        maxZ = Math.Clamp(maxZ, minZ, grid.CellsZ - 1);

        var spanX = maxX - minX + 1;
        var spanZ = maxZ - minZ + 1;
        if (spanX > 360 || spanZ > 360)
            return Error("Planned road spans too large an area for a single build.", creative);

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
                        float topTerrain = float.NaN;
                        float topAny = float.NaN;
                        for (var ly = sizeY - 1; ly >= 0; ly--)
                        {
                            var v = cells[srcZ + ly * tileW + lx];
                            voxels[dstZ + ly * spanX + wx] = v;
                            if (!IsSolid(v)) continue;
                            var sub = v.IsBuilding ? 1.0f : Math.Clamp(v.Fill / 255f, 0.25f, 1.0f);
                            var h = minY + ly + sub;
                            if (float.IsNaN(topAny)) topAny = h;
                            if (!v.IsBuilding && float.IsNaN(topTerrain)) topTerrain = h;
                        }
                        surfaceY[wz * spanX + wx] = !float.IsNaN(topTerrain) ? topTerrain : topAny;
                    }
                }
            }
        }

        float? SampleSurface(int cx, int cz)
        {
            var lx = cx - minX;
            var lz = cz - minZ;
            if (lx < 0 || lz < 0 || lx >= spanX || lz >= spanZ) return null;
            var h = surfaceY[lz * spanX + lx];
            return float.IsNaN(h) ? null : h;
        }

        var footprint = RoadGeometry.Rasterize(chains, widthMetres, hugTerrain, SampleSurface);
        if (footprint.Columns.Count == 0)
            return new EvaluatedPlan { Creative = creative, MaterialId = materialId, ItemId = itemId, At = pos, Grid = grid };
        if (footprint.Columns.Count > MaxFootprintColumns)
            return Error("Planned road is too large for a single build.", creative);

        var isBlock = materialId >= 128;
        var cellsToPlace = 0;
        var cellsToCarve = 0;
        var buildingConflicts = 0;
        var outsideBase = 0;
        long totalTerrainFill = 0;
        var patches = buildPatches ? new BuildPatchSet(grid) : null;

        foreach (var ((cx, cz), targetTopY) in footprint.Columns)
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

            var surfaceCellY = (int)MathF.Floor(targetTopY - 0.001f);
            var frac = targetTopY - surfaceCellY;
            var surfaceFill = isBlock ? (byte)0 : (byte)Math.Clamp((int)MathF.Round(frac * 255f), 64, 255);

            var colOffset = lz * sizeY * spanX + lx;
            var hasBuildingConflict = false;

            var checkLo = Math.Max(minY, surfaceCellY - 1);
            var checkHi = Math.Min(maxY, surfaceCellY + RoadGeometry.HeadroomCells);
            for (var wy = checkLo; wy <= checkHi; wy++)
            {
                var v = voxels[colOffset + (wy - minY) * spanX];
                if (v.IsBuilding)
                {
                    hasBuildingConflict = true;
                    break;
                }
            }

            if (hasBuildingConflict)
            {
                buildingConflicts++;
                continue;
            }

            // 1. Place top road surface cell (+ 1 solid support cell for terrain roads + embankment down to solid ground).
            var minDeckY = isBlock ? surfaceCellY : surfaceCellY - 1;
            var embankmentBottom = Math.Max(minY, surfaceCellY - RoadGeometry.MaxEmbankmentCells);

            for (var wy = surfaceCellY; wy >= embankmentBottom; wy--)
            {
                if (wy < minY || wy > maxY) continue;
                var old = voxels[colOffset + (wy - minY) * spanX];
                var mustPlace = wy >= minDeckY;
                if (!mustPlace && IsSolid(old))
                    break;
                if (old.IsBuilding)
                    break;

                var targetFill = wy == surfaceCellY ? surfaceFill : (isBlock ? (byte)0 : (byte)255);
                if (old.Material == materialId && (isBlock || old.Fill >= targetFill))
                    continue;

                cellsToPlace++;
                if (!isBlock)
                    totalTerrainFill += targetFill;

                patches?.Add(new CellPos(cx, wy, cz), Voxel.Of(materialId, targetFill), old);
            }

            // 2. Carve terrain headroom above the road surface (never touching buildings).
            var carveHi = Math.Min(maxY, surfaceCellY + RoadGeometry.HeadroomCells);
            for (var wy = surfaceCellY + 1; wy <= carveHi; wy++)
            {
                if (wy < minY || wy > maxY) continue;
                var old = voxels[colOffset + (wy - minY) * spanX];
                if (old.IsBuilding || !IsSolid(old)) continue;

                cellsToCarve++;
                patches?.Add(new CellPos(cx, wy, cz), Voxel.Air, old);
            }
        }

        var itemsNeeded = 0;
        if (!creative && cellsToPlace > 0)
        {
            itemsNeeded = isBlock
                ? cellsToPlace
                : (int)Math.Max(1, (totalTerrainFill + 255L * RoadGeometry.TerrainCellsPerItem - 1) / (255L * RoadGeometry.TerrainCellsPerItem));
        }

        return new EvaluatedPlan
        {
            Creative = creative,
            MaterialId = materialId,
            ItemId = itemId,
            At = pos,
            Grid = grid,
            FootprintColumns = footprint.Columns.Count,
            CellsToPlace = cellsToPlace,
            CellsToCarve = cellsToCarve,
            BuildingConflicts = buildingConflicts,
            OutsideBaseColumns = outsideBase,
            ItemsNeeded = itemsNeeded,
            TotalLengthMetres = footprint.TotalLengthMetres,
            MaxSlopePercent = footprint.MaxSlopePercent,
            Patches = patches,
        };
    }

    // ---- Preview ----

    public async Task<RoadPreviewResult> PreviewAsync(Player player, RoadPreviewRequest req)
    {
        var sw = Stopwatch.StartNew();
        var eval = await EvaluateAsync(player, req.MaterialId, req.WidthMetres, req.HugTerrain, req.Chains, buildPatches: false);
        if (eval.Error is not null)
            return new RoadPreviewResult(req.Seq, false, eval.Error, eval.Creative, req.MaterialId, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0f, 0f, false, 0, "");

        var (inBag, inBase, inOther) = !eval.Creative && eval.ItemId != 0 && eval.FootprintColumns > 0
            ? CountStock(player.Entity, eval.At, new ItemId(eval.ItemId))
            : (0, 0, 0);

        var canCraft = false;
        var craftOut = 0;
        var craftSummary = "";
        if (!eval.Creative && eval.ItemId != 0 && eval.ItemsNeeded > inBag + inBase + inOther)
        {
            var shortfall = eval.ItemsNeeded - (inBag + inBase + inOther);
            var chests = ChestsFor(player.Entity, eval.At, deposit: false);
            var plan = recipes.PlanCraft(player, eval.ItemId, shortfall, chests);
            canCraft = plan.CanCraft;
            craftOut = plan.TotalProduced;
            craftSummary = plan.Summary;
        }

        sw.Stop();
        if (eval.FootprintColumns > 0)
        {
            log.Info($"player {player.Entity.Value}: road preview {eval.FootprintColumns} cols, {eval.TotalLengthMetres:0.#} m, " +
                     $"max slope {eval.MaxSlopePercent:0.#}%, place {eval.CellsToPlace}, carve {eval.CellsToCarve}, " +
                     $"buildings {eval.BuildingConflicts}, need {eval.ItemsNeeded} (have {inBag}/{inBase}/{inOther})" +
                     (craftSummary.Length > 0 ? $", craft: {craftSummary}" : "") +
                     $" in {sw.Elapsed.TotalMilliseconds:0.0} ms");
        }

        return new RoadPreviewResult(
            req.Seq, true, "", eval.Creative, eval.MaterialId, eval.ItemId,
            eval.FootprintColumns, eval.CellsToPlace, eval.CellsToCarve, eval.BuildingConflicts, eval.OutsideBaseColumns,
            eval.ItemsNeeded, inBag, inBase, inOther,
            eval.TotalLengthMetres, eval.MaxSlopePercent,
            canCraft, craftOut, craftSummary);
    }

    // ---- Build ----

    public async Task<RoadBuildResult> BuildAsync(Player player, RoadBuildRequest req)
    {
        var sw = Stopwatch.StartNew();
        var eval = await EvaluateAsync(player, req.MaterialId, req.WidthMetres, req.HugTerrain, req.Chains, buildPatches: true);
        if (eval.Error is not null)
            return new RoadBuildResult(req.Seq, false, eval.Error, 0, 0, 0, UndoCount(player.Entity));

        if (eval.Patches is null || eval.Patches.Cells == 0)
            return new RoadBuildResult(req.Seq, false, "Nothing to change along that road plan.", 0, 0, 0, UndoCount(player.Entity));

        var matName = eval.ItemId != 0
            ? Items.DisplayName(new ItemId(eval.ItemId)) ?? $"Material {eval.MaterialId}"
            : $"Material {eval.MaterialId}";

        var ledger = new ItemLedger(log);
        var paid = 0;
        var craftedCount = 0;

        try
        {
            // 1. Pay materials first (Bag -> Base Magic Chests -> Other Bases' Magic Chests), crafting any shortfall on the spot.
            if (!eval.Creative && eval.ItemsNeeded > 0)
            {
                var chests = ChestsFor(player.Entity, eval.At, deposit: false);
                var roadItem = new ItemId(eval.ItemId);
                var (inBag, inBase, inOther) = CountStock(player.Entity, eval.At, roadItem);
                var have = inBag + inBase + inOther;

                if (have >= eval.ItemsNeeded)
                {
                    var shortfall = await ledger.Take(player.Entity, chests, roadItem, eval.ItemsNeeded);
                    if (shortfall != 0)
                    {
                        await ledger.Rollback();
                        var msg = shortfall < 0
                            ? $"Could not take {matName} from your inventory. Try again."
                            : $"Need {eval.ItemsNeeded} {matName}, and you are {shortfall} short.";
                        return new RoadBuildResult(req.Seq, false, msg, 0, 0, 0, UndoCount(player.Entity));
                    }
                }
                else
                {
                    var missing = eval.ItemsNeeded - have;
                    var plan = recipes.PlanCraft(player, eval.ItemId, missing, chests);
                    if (!plan.CanCraft)
                    {
                        var reason = plan.Summary.Length > 0 ? $" ({plan.Summary})" : "";
                        return new RoadBuildResult(req.Seq, false, $"Need {eval.ItemsNeeded} {matName}, short {missing}{reason}.", 0, 0, 0, UndoCount(player.Entity));
                    }

                    // Take raw crafting ingredients first.
                    foreach (var (ingItem, ingCount) in plan.Ingredients)
                    {
                        var missIng = await ledger.Take(player.Entity, chests, new ItemId(ingItem), ingCount);
                        if (missIng != 0)
                        {
                            await ledger.Rollback();
                            var ingName = Items.DisplayName(new ItemId(ingItem)) ?? $"0x{ingItem:x8}";
                            return new RoadBuildResult(req.Seq, false, $"Could not take {ingCount} {ingName} to craft {matName}.", 0, 0, 0, UndoCount(player.Entity));
                        }
                    }

                    // Take whatever finished road pieces the player already had.
                    if (have > 0)
                    {
                        var missHave = await ledger.Take(player.Entity, chests, roadItem, have);
                        if (missHave != 0)
                        {
                            await ledger.Rollback();
                            return new RoadBuildResult(req.Seq, false, $"Could not take {have} {matName} from your inventory. Try again.", 0, 0, 0, UndoCount(player.Entity));
                        }
                    }

                    // Deposit any batch-rounding surplus road pieces (e.g. crafting 100 blocks when 15 were needed).
                    var surplus = plan.TotalProduced - missing;
                    if (surplus > 0)
                    {
                        var depositChests = ChestsFor(player.Entity, eval.At, deposit: true);
                        var unfitted = await ledger.Put(player.Entity, depositChests, roadItem, surplus, req.GiveBackToChests, notify: false);
                        if (unfitted > 0)
                            log.Info($"player {player.Entity.Value}: {unfitted} surplus crafted {matName} did not fit in bag/chests");
                    }

                    craftedCount = plan.TotalProduced;
                }

                paid = eval.ItemsNeeded;
            }

            // 2. Apply all road voxel patches in sliced engine blocks inside one atomic transaction.
            var options = new BuildOptions
            {
                Actor = player.Entity,
                Flags = BuildFlags.InBases | BuildFlags.GameSave | BuildFlags.RespectZones,
                Label = BuildLabel,
            };

            long journalId;
            long totalChanged = 0;
            var ticks = 1;
            string? abortReason = null;
            using (var tx = Build.BeginTransaction(options))
            {
                var waitTicks = 0;
                while (true)
                {
                    var progress = Build.ApplyPatches(eval.Patches, PatchBlocksPerTick, tx.Options);
                    totalChanged = progress.CellsChanged;

                    if (progress.Refused)
                    {
                        abortReason = $"Build refused: {progress.Reason}";
                        break;
                    }

                    if (progress.Done)
                        break;

                    if (progress.Waiting)
                    {
                        waitTicks++;
                        if (waitTicks > 200)
                        {
                            abortReason = "Timed out waiting for base terrain to load.";
                            break;
                        }
                    }

                    await scheduler.NextTick();
                    ticks++;
                    if (Players.Find(player.Entity) is null)
                    {
                        abortReason = "Player left during build.";
                        break;
                    }
                }

                journalId = tx.Commit();
            }

            if (abortReason is not null)
            {
                if (journalId != 0)
                    await Build.UndoEntry(journalId);
                await ledger.Rollback();
                return new RoadBuildResult(req.Seq, false, abortReason, 0, 0, 0, UndoCount(player.Entity));
            }

            if (totalChanged == 0 || journalId == 0)
            {
                await ledger.Rollback();
                return new RoadBuildResult(req.Seq, false, "No blocks were changed (terrain may have changed beneath the plan).", 0, 0, 0, UndoCount(player.Entity));
            }

            RememberBuild(player.Entity, new BuiltRoad(journalId, eval.MaterialId, eval.ItemId, paid, eval.At));
            sw.Stop();

            var costText = eval.Creative
                ? "Creative (free)"
                : craftedCount > 0 ? $"crafted {craftedCount}, spent {paid} {matName}" : $"spent {paid} {matName}";
            log.Info($"player {player.Entity.Value}: built road {eval.TotalLengthMetres:0.#} m ({eval.FootprintColumns} cols), " +
                     $"placed {eval.CellsToPlace}, carved {eval.CellsToCarve}, changed {totalChanged} voxels, " +
                     $"journal {journalId}, {costText} in {sw.Elapsed.TotalMilliseconds:0.0} ms over {ticks} ticks");

            var summary = eval.Creative
                ? $"Built {eval.TotalLengthMetres:0.#} m of {matName} ({eval.CellsToPlace} placed, {eval.CellsToCarve} carved)."
                : craftedCount > 0
                    ? $"Crafted {craftedCount} & built {eval.TotalLengthMetres:0.#} m of {matName} ({paid} used)."
                    : $"Built {eval.TotalLengthMetres:0.#} m of {matName} ({paid} used).";

            return new RoadBuildResult(req.Seq, true, summary, eval.CellsToPlace, eval.CellsToCarve, paid, UndoCount(player.Entity));
        }
        catch (Exception e)
        {
            await ledger.Rollback();
            log.Warn($"player {player.Entity.Value}: road build failed: {e}");
            return new RoadBuildResult(req.Seq, false, "Road build failed. See kiln.log for details.", 0, 0, 0, UndoCount(player.Entity));
        }
    }

    // ---- Undo ----

    public async Task<RoadUndoResult> UndoAsync(Player player, RoadUndoRequest req)
    {
        if (!_history.TryGetValue(player.Entity, out var list) || list.Count == 0)
            return new RoadUndoResult(req.Seq, false, "No road builds to undo.", 0);

        var last = list[^1];
        var sw = Stopwatch.StartNew();
        var undone = await Build.UndoEntry(last.JournalId);
        if (undone is null)
        {
            list.RemoveAt(list.Count - 1);
            return new RoadUndoResult(req.Seq, false, "That road build is no longer in the session undo journal.", list.Count);
        }

        list.RemoveAt(list.Count - 1);

        var refundNote = "";
        if (last.ItemsPaid > 0 && last.ItemId != 0)
        {
            var ledger = new ItemLedger(log);
            var chests = ChestsFor(player.Entity, last.At, deposit: true);
            var leftover = await ledger.Put(player.Entity, chests, new ItemId(last.ItemId), last.ItemsPaid, req.GiveBackToChests);
            var returned = last.ItemsPaid - leftover;
            var matName = Items.DisplayName(new ItemId(last.ItemId)) ?? $"Material {last.MaterialId}";
            refundNote = leftover > 0
                ? $" Returned {returned}/{last.ItemsPaid} {matName} ({leftover} did not fit)."
                : $" Returned {returned} {matName}.";
        }

        sw.Stop();
        log.Info($"player {player.Entity.Value}: undid road journal {last.JournalId} in {sw.Elapsed.TotalMilliseconds:0.0} ms " +
                 $"(kept {undone.CellsKept} newer cells, refunded {last.ItemsPaid}){refundNote}");

        var msg = undone.CellsKept > 0
            ? $"Undid road (kept {undone.CellsKept} blocks you edited since).{refundNote}"
            : $"Undid last road build.{refundNote}";
        return new RoadUndoResult(req.Seq, true, msg, list.Count);
    }

    // ---- Helpers ----

    private void RememberBuild(EntityId player, BuiltRoad built)
    {
        if (!_history.TryGetValue(player, out var list))
            _history[player] = list = [];
        list.Add(built);
        if (list.Count > MaxUndoDepth)
            list.RemoveAt(0);
    }

    private List<EntityId> ChestsFor(EntityId player, WorldPosition at, bool deposit)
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

    private static PlayerBase? FindBase(WorldPosition pos)
    {
        foreach (var b in Build.Bases)
            if (!b.Abandoned && b.Contains(pos)) return b;
        return null;
    }

    private static bool IsSolid(Voxel v) => v.Material >= 128 || (v.Material != 0 && v.Fill > 0);

    private static EvaluatedPlan Error(string message, bool creative = false) =>
        new() { Error = message, Creative = creative };
}
