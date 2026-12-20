using System.Diagnostics;
using Kiln;

namespace CityPlanner;

/// <summary>
/// Server-side road planner, builder, and session undo manager. Supports full multi-material road cross-sections
/// (roadway, curbs, sidewalks, center trim/median, retaining-wall foundation, drop-off parapet), atomic
/// <see cref="BuildPatchSet"/> + <see cref="BuildTransaction"/> building, shared-stock on-the-spot crafting, and
/// complete per-material refunds on session undo. Tick thread.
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

    private readonly record struct PaidMaterial(byte MaterialId, uint ItemId, int Count);

    private sealed record BuiltRoad(
        long JournalId,
        List<PaidMaterial> PaidItems,
        WorldPosition At);

    private readonly record struct MaterialDemand(byte MaterialId, uint ItemId, int ItemsNeeded);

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
        public int BuildingConflicts { get; init; }
        public int OutsideBaseColumns { get; init; }
        public float TotalLengthMetres { get; init; }
        public float MaxSlopePercent { get; init; }
        public List<MaterialDemand> Demands { get; init; } = [];
        public BuildPatchSet? Patches { get; init; }
    }

    private async Task<EvaluatedPlan> EvaluateAsync(
        Player player,
        RoadProfile profile,
        bool hugTerrain,
        List<RoadChain> chains,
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

        if (profile.Boxes.Count == 0)
            return Error("Add at least one road box in Road Details.", creative);

        // Verify every active box resolves to a valid material (and item in Survival).
        foreach (var b in profile.Boxes)
        {
            var m = profile.EffectiveMaterial(b);
            if (m == 0)
                return Error($"Pick a material for \"{b.Name}\" first.", creative);
            if (!creative && catalog.ItemIdFor(m) == 0)
                return Error($"Material {m} ({b.Name}) cannot be placed in survival mode.", creative);
        }

        if (!RoadGeometry.TryBounds(chains, profile, out var minX, out var maxX, out var minZ, out var maxZ))
            return new EvaluatedPlan { Creative = creative, At = pos, Grid = grid };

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

        var footprint = RoadGeometry.Rasterize(chains, profile, hugTerrain, SampleSurface);
        if (footprint.Columns.Count == 0)
            return new EvaluatedPlan { Creative = creative, At = pos, Grid = grid };
        if (footprint.Columns.Count > MaxFootprintColumns)
            return Error("Planned road is too large for a single build.", creative);

        var cellsToPlace = 0;
        var cellsToCarve = 0;
        var buildingConflicts = 0;
        var outsideBase = 0;
        var matOrder = new List<byte>(8);
        var matBlockCells = new Dictionary<byte, int>();
        var matTerrainFill = new Dictionary<byte, long>();
        var patches = buildPatches ? new BuildPatchSet(grid) : null;
        var colWrites = new Dictionary<int, Voxel>(24);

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

        foreach (var ((cx, cz), cell) in footprint.Columns)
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

            var baseCellY = (int)MathF.Floor(cell.SurfaceY - 0.001f);
            var frac = cell.SurfaceY - baseCellY;
            var colOffset = lz * sizeY * spanX + lx;

            colWrites.Clear();
            var anyBox = false;
            var anyCarve = false;
            var carveLo = int.MaxValue;
            var carveHi = int.MinValue;
            var checkLo = int.MaxValue;
            var checkHi = int.MinValue;

            for (var bi = 0; bi < profile.Boxes.Count; bi++)
            {
                var box = profile.Boxes[bi];
                if (!box.CoversLateral(cell.SignedLateralCells)) continue;
                if (cell.IntersectedByRoadway && box.Kind is not (RoadBoxKind.Roadway or RoadBoxKind.Foundation))
                    continue;

                var mat = profile.EffectiveMaterial(box);
                if (mat == 0) continue;
                var isBlock = mat >= 128;

                // Y=0 corresponds to baseCellY; box [MinY..MaxY) spans baseCellY + MinY .. baseCellY + MaxY - 1.
                var yLo = baseCellY + box.MinY;
                var yHi = baseCellY + box.MaxY - 1;
                anyBox = true;
                if (yLo < checkLo) checkLo = yLo;
                if (yHi > checkHi) checkHi = yHi;

                var smoothTerrainTop = !isBlock && box.Kind == RoadBoxKind.Roadway && box.MinY == 0 && box.MaxY == 1;
                var topFill = smoothTerrainTop ? (byte)Math.Clamp((int)MathF.Round(frac * 255f), 64, 255) : (isBlock ? (byte)0 : (byte)255);

                for (var wy = yLo; wy <= yHi; wy++)
                {
                    if (wy < minY || wy > maxY) continue;
                    var fill = wy == yHi ? topFill : (isBlock ? (byte)0 : (byte)255);
                    colWrites[wy] = Voxel.Of(mat, fill);
                }

                // For single-cell ground terrain roads, ensure 1 solid support voxel directly underneath so slopes never tear.
                if (smoothTerrainTop && box.FillToGround)
                {
                    var supY = yLo - 1;
                    if (supY >= minY && supY <= maxY && !colWrites.ContainsKey(supY))
                    {
                        var oldSup = voxels[colOffset + (supY - minY) * spanX];
                        if (!oldSup.IsBuilding)
                            colWrites[supY] = Voxel.Of(mat, 255);
                    }
                }

                if (box.FillToGround)
                {
                    var embBottom = Math.Max(minY, yLo - RoadGeometry.MaxEmbankmentCells);
                    for (var wy = yLo - 1; wy >= embBottom; wy--)
                    {
                        if (wy > maxY) continue;
                        if (colWrites.ContainsKey(wy)) continue;
                        var old = voxels[colOffset + (wy - minY) * spanX];
                        if (IsSolid(old) || old.IsBuilding)
                            break;
                        colWrites[wy] = Voxel.Of(mat, isBlock ? (byte)0 : (byte)255);
                    }
                }

                if (box.CarveAbove)
                {
                    anyCarve = true;
                    var cLo = yHi + 1;
                    var cHi = yHi + RoadGeometry.HeadroomCells;
                    if (cLo < carveLo) carveLo = cLo;
                    if (cHi > carveHi) carveHi = cHi;
                    if (cHi > checkHi) checkHi = cHi;
                }
            }

            if (!anyBox) continue;

            // Preserve existing player buildings anywhere in the affected vertical envelope.
            var hasBuildingConflict = false;
            var bLo = Math.Max(minY, checkLo);
            var bHi = Math.Min(maxY, checkHi);
            for (var wy = bLo; wy <= bHi; wy++)
            {
                if (voxels[colOffset + (wy - minY) * spanX].IsBuilding)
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

            // 1. Apply deduplicated box writes for this column.
            foreach (var (wy, target) in colWrites)
            {
                var old = voxels[colOffset + (wy - minY) * spanX];
                if (old.IsBuilding) continue;
                var isBlock = target.Material >= 128;
                if (old.Material == target.Material && (isBlock || old.Fill >= target.Fill))
                    continue;

                Tally(target.Material, target.Fill);
                patches?.Add(new CellPos(cx, wy, cz), target, old);
            }

            // 2. Carve terrain headroom above CarveAbove boxes (never touching buildings or other boxes of this road).
            if (anyCarve)
            {
                var cLo = Math.Max(minY, carveLo);
                var cHi = Math.Min(maxY, carveHi);
                for (var wy = cLo; wy <= cHi; wy++)
                {
                    if (colWrites.ContainsKey(wy)) continue;
                    var old = voxels[colOffset + (wy - minY) * spanX];
                    if (old.IsBuilding || !IsSolid(old)) continue;

                    cellsToCarve++;
                    patches?.Add(new CellPos(cx, wy, cz), Voxel.Air, old);
                }
            }
        }

        var demands = new List<MaterialDemand>(matOrder.Count);
        foreach (var matId in matOrder)
        {
            var itemId = catalog.ItemIdFor(matId);
            if (!creative && itemId == 0)
                return Error($"Material {matId} cannot be placed in survival mode.", creative);

            var needed = 0;
            if (!creative)
            {
                if (matId >= 128)
                    needed = matBlockCells[matId];
                else if (matTerrainFill[matId] > 0)
                    needed = (int)Math.Max(1, (matTerrainFill[matId] + 255L * RoadGeometry.TerrainCellsPerItem - 1) / (255L * RoadGeometry.TerrainCellsPerItem));
            }
            if (needed > 0 || (creative && (matBlockCells[matId] > 0 || matTerrainFill[matId] > 0)))
                demands.Add(new MaterialDemand(matId, itemId, needed));
        }

        return new EvaluatedPlan
        {
            Creative = creative,
            At = pos,
            Grid = grid,
            FootprintColumns = footprint.Columns.Count,
            CellsToPlace = cellsToPlace,
            CellsToCarve = cellsToCarve,
            BuildingConflicts = buildingConflicts,
            OutsideBaseColumns = outsideBase,
            TotalLengthMetres = footprint.TotalLengthMetres,
            MaxSlopePercent = footprint.MaxSlopePercent,
            Demands = demands,
            Patches = patches,
        };
    }

    // ---- Preview ----

    public async Task<RoadPreviewResult> PreviewAsync(Player player, RoadPreviewRequest req)
    {
        var sw = Stopwatch.StartNew();
        var eval = await EvaluateAsync(player, req.Profile, req.HugTerrain, req.Chains, buildPatches: false);
        if (eval.Error is not null)
            return new RoadPreviewResult(req.Seq, false, eval.Error, eval.Creative, 0, 0, 0, 0, 0, 0f, 0f, false, false, []);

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
            log.Info($"player {player.Entity.Value}: road preview {eval.FootprintColumns} cols, {eval.TotalLengthMetres:0.#} m, " +
                     $"max slope {eval.MaxSlopePercent:0.#}%, place {eval.CellsToPlace}, carve {eval.CellsToCarve}, " +
                     $"buildings {eval.BuildingConflicts}, mats {costLines.Count}, affordable {allAffordable}" +
                     $" in {sw.Elapsed.TotalMilliseconds:0.0} ms");
        }

        return new RoadPreviewResult(
            req.Seq, true, "", eval.Creative,
            eval.FootprintColumns, eval.CellsToPlace, eval.CellsToCarve, eval.BuildingConflicts, eval.OutsideBaseColumns,
            eval.TotalLengthMetres, eval.MaxSlopePercent,
            allAffordable, anyNeedsCraft, costLines);
    }

    // ---- Build ----

    public async Task<RoadBuildResult> BuildAsync(Player player, RoadBuildRequest req)
    {
        var sw = Stopwatch.StartNew();
        var eval = await EvaluateAsync(player, req.Profile, req.HugTerrain, req.Chains, buildPatches: true);
        if (eval.Error is not null)
            return new RoadBuildResult(req.Seq, false, eval.Error, 0, 0, 0, UndoCount(player.Entity));

        if (eval.Patches is null || eval.Patches.Cells == 0)
            return new RoadBuildResult(req.Seq, false, "Nothing to change along that road plan.", 0, 0, 0, UndoCount(player.Entity));

        var ledger = new ItemLedger(log);
        var paidItems = new List<PaidMaterial>(eval.Demands.Count);
        var totalPaid = 0;
        var totalCrafted = 0;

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
                        return new RoadBuildResult(req.Seq, false, $"Need {d.ItemsNeeded} {matName}, short {missing}{reason}.", 0, 0, 0, UndoCount(player.Entity));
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
                            return new RoadBuildResult(req.Seq, false, msg, 0, 0, 0, UndoCount(player.Entity));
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
                                return new RoadBuildResult(req.Seq, false, $"Could not take {ingCount} {ingName} to craft {matName}.", 0, 0, 0, UndoCount(player.Entity));
                            }
                        }

                        if (have > 0)
                        {
                            var missHave = await ledger.Take(player.Entity, chests, roadItem, have);
                            if (missHave != 0)
                            {
                                await ledger.Rollback();
                                return new RoadBuildResult(req.Seq, false, $"Could not take {have} {matName} from your inventory. Try again.", 0, 0, 0, UndoCount(player.Entity));
                            }
                        }

                        var surplus = plan.TotalProduced - missing;
                        if (surplus > 0)
                        {
                            var unfitted = await ledger.Put(player.Entity, depositChests, roadItem, surplus, req.GiveBackToChests, notify: false);
                            if (unfitted > 0)
                                log.Info($"player {player.Entity.Value}: {unfitted} surplus crafted {matName} did not fit in bag/chests");
                        }

                        totalCrafted += plan.TotalProduced;
                    }

                    paidItems.Add(new PaidMaterial(d.MaterialId, d.ItemId, d.ItemsNeeded));
                    totalPaid += d.ItemsNeeded;
                }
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

            RememberBuild(player.Entity, new BuiltRoad(journalId, paidItems, eval.At));
            sw.Stop();

            var label = eval.Demands.Count == 1 && eval.Demands[0].ItemId != 0
                ? Items.DisplayName(new ItemId(eval.Demands[0].ItemId)) ?? "road"
                : $"{eval.Demands.Count} materials";

            var costText = eval.Creative
                ? "Creative (free)"
                : totalCrafted > 0 ? $"crafted {totalCrafted}, spent {totalPaid} ({label})" : $"spent {totalPaid} ({label})";
            log.Info($"player {player.Entity.Value}: built road {eval.TotalLengthMetres:0.#} m ({eval.FootprintColumns} cols), " +
                     $"placed {eval.CellsToPlace}, carved {eval.CellsToCarve}, changed {totalChanged} voxels, " +
                     $"journal {journalId}, {costText} in {sw.Elapsed.TotalMilliseconds:0.0} ms over {ticks} ticks");

            var summary = eval.Creative
                ? $"Built {eval.TotalLengthMetres:0.#} m road ({eval.CellsToPlace} placed, {eval.CellsToCarve} carved)."
                : totalCrafted > 0
                    ? $"Crafted {totalCrafted} & built {eval.TotalLengthMetres:0.#} m road ({totalPaid} items used)."
                    : $"Built {eval.TotalLengthMetres:0.#} m road ({totalPaid} items used).";

            return new RoadBuildResult(req.Seq, true, summary, eval.CellsToPlace, eval.CellsToCarve, totalPaid, UndoCount(player.Entity));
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

        var totalReturned = 0;
        var totalPaid = 0;
        var totalLeftover = 0;
        var refundParts = new List<string>(last.PaidItems.Count);
        if (last.PaidItems.Count > 0)
        {
            var ledger = new ItemLedger(log);
            var chests = ChestsFor(player.Entity, last.At, deposit: true);
            foreach (var p in last.PaidItems)
            {
                if (p.Count <= 0 || p.ItemId == 0) continue;
                var leftover = await ledger.Put(player.Entity, chests, new ItemId(p.ItemId), p.Count, req.GiveBackToChests);
                var returned = p.Count - leftover;
                totalPaid += p.Count;
                totalReturned += returned;
                totalLeftover += leftover;
                var matName = Items.DisplayName(new ItemId(p.ItemId)) ?? $"Material {p.MaterialId}";
                refundParts.Add($"{returned} {matName}");
            }
        }

        var refundNote = "";
        if (totalPaid > 0)
        {
            refundNote = last.PaidItems.Count == 1
                ? (totalLeftover > 0
                    ? $" Returned {refundParts[0]} ({totalLeftover} did not fit)."
                    : $" Returned {refundParts[0]}.")
                : (totalLeftover > 0
                    ? $" Returned {totalReturned}/{totalPaid} items ({totalLeftover} did not fit)."
                    : $" Returned {totalReturned} items ({last.PaidItems.Count} materials).");
        }

        sw.Stop();
        log.Info($"player {player.Entity.Value}: undid road journal {last.JournalId} in {sw.Elapsed.TotalMilliseconds:0.0} ms " +
                 $"(kept {undone.CellsKept} newer cells, refunded {totalReturned}/{totalPaid}){refundNote}");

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
