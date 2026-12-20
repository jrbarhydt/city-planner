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
    PlannerRegistry registry,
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
        public int WaterCellsToFill { get; init; }
        public int BuildingConflicts { get; init; }
        public int OutsideBaseColumns { get; init; }
        public float TotalLengthMetres { get; init; }
        public float MaxSlopePercent { get; init; }
        public string WaterWarning { get; init; } = "";
        public List<MaterialDemand> Demands { get; init; } = [];
        public BuildPatchSet? Patches { get; init; }
        public List<CellBox> WaterRuns { get; init; } = [];
        public Dictionary<(int X, int Z), (int YLo, int YHi)> BuiltColumns { get; init; } = [];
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
            return Error("Add at least one box in Details first.", creative);

        // Verify every solid box resolves to a valid material (and item in Survival).
        var drainingMats = new List<string>();
        var hasWater = profile.HasWater;
        foreach (var b in profile.Boxes)
        {
            if (b.IsFluidOrAir) continue;
            var m = profile.EffectiveMaterial(b);
            if (m == 0)
                return Error($"Pick a material for \"{b.Name}\" first.", creative);
            if (!creative && catalog.ItemIdFor(m) == 0)
                return Error($"Material {m} ({b.Name}) cannot be placed in survival mode.", creative);

            if (hasWater && b.Kind is RoadBoxKind.Foundation or RoadBoxKind.Wall or RoadBoxKind.Curb)
            {
                var behav = Water.BehaviourOf(m);
                if (behav is WaterBehaviour.SlowDrain or WaterBehaviour.FastDrain or WaterBehaviour.Boil)
                {
                    var itemId = catalog.ItemIdFor(m);
                    var matName = itemId != 0 ? Items.DisplayName(new ItemId(itemId)) ?? $"Mat {m}" : $"Mat {m}";
                    if (!drainingMats.Contains(matName))
                        drainingMats.Add(matName);
                }
            }
        }

        var waterWarning = "";
        if (hasWater && !Water.Available)
            waterWarning = "Water filling is unavailable on this server (channel will be carved dry).";
        else if (drainingMats.Count > 0)
            waterWarning = $"Note: {string.Join(", ", drainingMats)} drains water — use stone blocks for waterproof walls/bed.";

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
        var waterCellsToFill = 0;
        var buildingConflicts = 0;
        var outsideBase = 0;
        var matOrder = new List<byte>(8);
        var matBlockCells = new Dictionary<byte, int>();
        var matTerrainFill = new Dictionary<byte, long>();
        var patches = buildPatches ? new BuildPatchSet(grid) : null;
        var colWrites = new Dictionary<int, Voxel>(24);
        var waterCols = buildPatches ? new List<(int X, int Z, int YMin, int YMax)>() : null;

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
            var waterLo = int.MaxValue;
            var waterHi = int.MinValue;

            for (var bi = 0; bi < profile.Boxes.Count; bi++)
            {
                var box = profile.Boxes[bi];
                if (!box.CoversLateral(cell.SignedLateralCells)) continue;
                if (cell.IntersectedByRoadway && box.Kind is not (RoadBoxKind.Roadway or RoadBoxKind.Water or RoadBoxKind.Carve or RoadBoxKind.Foundation))
                    continue;

                // Y=0 corresponds to baseCellY; box [MinY..MaxY) spans baseCellY + MinY .. baseCellY + MaxY - 1.
                var yLo = baseCellY + box.MinY;
                var yHi = baseCellY + box.MaxY - 1;
                anyBox = true;
                if (yLo < checkLo) checkLo = yLo;
                if (yHi > checkHi) checkHi = yHi;

                if (box.IsFluidOrAir)
                {
                    for (var wy = yLo; wy <= yHi; wy++)
                    {
                        if (wy < minY || wy > maxY) continue;
                        colWrites[wy] = Voxel.Air;
                    }
                    if (box.Kind == RoadBoxKind.Water)
                    {
                        var wyLo = Math.Max(minY, yLo);
                        var wyHiEx = Math.Min(maxY + 1, yHi + 1);
                        if (wyHiEx > wyLo)
                        {
                            if (wyLo < waterLo) waterLo = wyLo;
                            if (wyHiEx > waterHi) waterHi = wyHiEx;
                        }
                    }
                }
                else
                {
                    var mat = profile.EffectiveMaterial(box);
                    if (mat == 0) continue;
                    var isBlock = mat >= 128;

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

            // 1. Apply deduplicated box writes (solid blocks & excavated air channels) for this column.
            foreach (var (wy, target) in colWrites)
            {
                var old = voxels[colOffset + (wy - minY) * spanX];
                if (old.IsBuilding) continue;

                if (target.Material == 0)
                {
                    if (!IsSolid(old)) continue;
                    cellsToCarve++;
                    patches?.Add(new CellPos(cx, wy, cz), Voxel.Air, old);
                    continue;
                }

                var isBlock = target.Material >= 128;
                if (old.Material == target.Material && (isBlock || old.Fill >= target.Fill))
                    continue;

                Tally(target.Material, target.Fill);
                patches?.Add(new CellPos(cx, wy, cz), target, old);
            }

            // 2. Record simulated water fill range (stay 1 cell inside base bounds for Water.Fill's fringe check).
            if (waterHi > waterLo && cx > baseMin.X && cx < baseMax.X && cz > baseMin.Z && cz < baseMax.Z)
            {
                // Trim any top/bottom cells overwritten by a later solid box in the same column.
                var wStart = -1;
                for (var wy = waterLo; wy <= waterHi; wy++)
                {
                    var isWaterCell = wy < waterHi && (!colWrites.TryGetValue(wy, out var written) || written.Material == 0);
                    if (isWaterCell)
                    {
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

            // 3. Carve terrain headroom above CarveAbove boxes (never touching buildings or other boxes of this profile).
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

        var waterRuns = waterCols is { Count: > 0 } ? CoalesceWaterRuns(waterCols) : [];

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
            WaterCellsToFill = waterCellsToFill,
            BuildingConflicts = buildingConflicts,
            OutsideBaseColumns = outsideBase,
            TotalLengthMetres = footprint.TotalLengthMetres,
            MaxSlopePercent = footprint.MaxSlopePercent,
            WaterWarning = waterWarning,
            Demands = demands,
            Patches = patches,
            WaterRuns = waterRuns,
        };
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

    public async Task<RoadPreviewResult> PreviewAsync(Player player, RoadPreviewRequest req)
    {
        var sw = Stopwatch.StartNew();
        var eval = await EvaluateAsync(player, req.Profile, req.HugTerrain, req.Chains, buildPatches: false);
        return PreviewEvaluated(player, req.Seq, eval, req.Profile.HasWater ? "canal" : "road", sw);
    }

    public async Task<RoadPreviewResult> PreviewPlotsAsync(Player player, PlotPreviewRequest req)
    {
        var sw = Stopwatch.StartNew();
        var eval = await EvaluatePlotsAsync(player, req.Profile, req.Plots, buildPatches: false);
        return PreviewEvaluated(player, req.Seq, eval, "plot", sw);
    }

    public async Task<RoadPreviewResult> PreviewBlueprintAsync(Player player, BlueprintPreviewRequest req)
    {
        var sw = Stopwatch.StartNew();
        var eval = await EvaluateBlueprintAsync(player, req.Chains, req.Plots, buildPatches: false);
        return PreviewEvaluated(player, req.Seq, eval, "blueprint", sw);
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
                     $" in {sw.Elapsed.TotalMilliseconds:0.0} ms");
        }

        return new RoadPreviewResult(
            seq, true, "", eval.Creative,
            eval.FootprintColumns, eval.CellsToPlace, eval.CellsToCarve, eval.WaterCellsToFill, eval.BuildingConflicts, eval.OutsideBaseColumns,
            eval.TotalLengthMetres, eval.MaxSlopePercent,
            allAffordable, anyNeedsCraft, eval.WaterWarning, costLines);
    }

    // ---- Build ----

    public async Task<RoadBuildResult> BuildAsync(Player player, RoadBuildRequest req)
    {
        var sw = Stopwatch.StartNew();
        var eval = await EvaluateAsync(player, req.Profile, req.HugTerrain, req.Chains, buildPatches: true);
        var kind = req.Profile.HasWater ? "canal" : "road";
        var metric = $"{eval.TotalLengthMetres:0.#} m {kind}";
        return await BuildEvaluatedAsync(player, req.Seq, req.GiveBackToChests, eval, kind, metric, sw);
    }

    public async Task<RoadBuildResult> BuildPlotsAsync(Player player, PlotBuildRequest req)
    {
        var sw = Stopwatch.StartNew();
        var eval = await EvaluatePlotsAsync(player, req.Profile, req.Plots, buildPatches: true);
        var metric = $"{eval.TotalLengthMetres:0.#} m² plot";
        return await BuildEvaluatedAsync(player, req.Seq, req.GiveBackToChests, eval, "plot", metric, sw);
    }

    public async Task<RoadBuildResult> BuildBlueprintAsync(Player player, BlueprintBuildRequest req)
    {
        var sw = Stopwatch.StartNew();
        var eval = await EvaluateBlueprintAsync(player, req.Chains, req.Plots, buildPatches: true);
        var hasRoads = req.Chains.Any(c => !c.Profile.HasWater && !c.Profile.LevelElevation && c.Chain.Points.Count >= 2);
        var hasCanals = req.Chains.Any(c => (c.Profile.HasWater || c.Profile.LevelElevation) && c.Chain.Points.Count >= 2);
        var hasPlots = req.Plots.Any(p => p.Shape.Points.Count >= 3);
        var kinds = (hasRoads ? 1 : 0) + (hasCanals ? 1 : 0) + (hasPlots ? 1 : 0);
        var kind = kinds > 1 ? "blueprint" : hasCanals ? "canal" : hasPlots ? "plot" : "road";
        var metric = kinds > 1
            ? "city plan"
            : hasPlots
                ? $"{eval.TotalLengthMetres:0.#} m² plot"
                : $"{eval.TotalLengthMetres:0.#} m {kind}";
        return await BuildEvaluatedAsync(player, req.Seq, req.GiveBackToChests, eval, kind, metric, sw);
    }

    private async Task<RoadBuildResult> BuildEvaluatedAsync(
        Player player,
        uint seq,
        bool giveBackToChests,
        EvaluatedPlan eval,
        string buildKindLabel,
        string metricLabel,
        Stopwatch sw)
    {
        if (eval.Error is not null)
            return new RoadBuildResult(seq, false, eval.Error, 0, 0, 0, UndoCount(player.Entity));

        var hasVoxelChanges = eval.Patches is not null && eval.Patches.Cells > 0;
        var hasWaterFill = eval.WaterRuns.Count > 0 && Water.Available;
        if (!hasVoxelChanges && !hasWaterFill)
            return new RoadBuildResult(seq, false, "Nothing to change along that plan.", 0, 0, 0, UndoCount(player.Entity));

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

            long journalId;
            long totalChanged = 0;
            double totalWaterAdded = 0;
            var ticks = 1;
            string? abortReason = null;
            using (var tx = Build.BeginTransaction(options))
            {
                if (hasVoxelChanges && eval.Patches is not null)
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

                    foreach (var run in eval.WaterRuns)
                    {
                        if (Players.Find(player.Entity) is null)
                        {
                            abortReason = "Player left during water fill.";
                            break;
                        }
                        var wr = await Water.Fill(run, waterOpts);
                        totalWaterAdded += wr.CellsAdded;
                        if (!wr.Ok)
                        {
                            log.Info($"player {player.Entity.Value}: water fill partial/refused on {run}: {wr.Reason}");
                            if (wr.Reason.Contains("server stopped", StringComparison.OrdinalIgnoreCase))
                            {
                                abortReason = wr.Reason;
                                break;
                            }
                        }
                    }
                }

                journalId = tx.Commit();
            }

            if (abortReason is not null)
            {
                if (journalId != 0)
                    await Build.UndoEntry(journalId);
                await ledger.Rollback();
                return new RoadBuildResult(seq, false, abortReason, 0, 0, 0, UndoCount(player.Entity));
            }

            if ((totalChanged == 0 && totalWaterAdded <= 0.01) || journalId == 0)
            {
                await ledger.Rollback();
                return new RoadBuildResult(seq, false, "No blocks or water were changed (terrain may have changed beneath the plan).", 0, 0, 0, UndoCount(player.Entity));
            }

            RememberBuild(player.Entity, new BuiltRoad(journalId, paidItems, eval.At));
            if (eval.BuiltColumns.Count > 0)
                registry.RecordBuild(journalId, buildKindLabel, eval.BuiltColumns);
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

            return new RoadBuildResult(seq, true, summary, eval.CellsToPlace, eval.CellsToCarve, totalPaid, UndoCount(player.Entity));
        }
        catch (Exception e)
        {
            await ledger.Rollback();
            log.Warn($"player {player.Entity.Value}: {buildKindLabel} build failed: {e}");
            return new RoadBuildResult(seq, false, "Build failed. See kiln.log for details.", 0, 0, 0, UndoCount(player.Entity));
        }
    }

    // ---- Shared building plot evaluation ----

    private async Task<EvaluatedPlan> EvaluatePlotsAsync(
        Player player,
        PlotProfile profile,
        List<PlotShape> plots,
        bool buildPatches)
    {
        if (!Build.Available || Build.Grid is not { } grid)
            return Error("World building data is unavailable.");

        if (player.Position is not { } pos)
            return Error("Could not read your position.");

        var baseZone = FindBase(pos);
        if (baseZone is null)
            return Error("Stand inside a Flame Altar base to plan or build plots.");

        var creative = Creative.IsOn(player.Entity);
        if (Refusal(player.Entity, pos) is { } refusal)
            return Error(refusal, creative);

        var padMat = profile.EffectivePadMaterial;
        var foundMat = profile.EffectiveFoundationMaterial;
        if (padMat == 0)
            return Error("Pick a surface material for the Interior Pad first.", creative);
        if (!creative && catalog.ItemIdFor(padMat) == 0)
            return Error($"Material {padMat} (Interior Pad) cannot be placed in survival mode.", creative);
        if (profile.FillPadToGround && foundMat != 0 && !creative && catalog.ItemIdFor(foundMat) == 0)
            return Error($"Material {foundMat} (Pad Foundation) cannot be placed in survival mode.", creative);

        var drainingMats = new List<string>();
        var hasWater = profile.HasWater;
        foreach (var b in profile.PerimeterBoxes)
        {
            if (b.IsFluidOrAir) continue;
            var m = profile.EffectivePerimeterMaterial(b);
            if (m == 0)
                return Error($"Pick a material for \"{b.Name}\" first.", creative);
            if (!creative && catalog.ItemIdFor(m) == 0)
                return Error($"Material {m} ({b.Name}) cannot be placed in survival mode.", creative);

            if (hasWater && b.Kind is RoadBoxKind.Foundation or RoadBoxKind.Wall or RoadBoxKind.Curb)
            {
                var behav = Water.BehaviourOf(m);
                if (behav is WaterBehaviour.SlowDrain or WaterBehaviour.FastDrain or WaterBehaviour.Boil)
                {
                    var itemId = catalog.ItemIdFor(m);
                    var matName = itemId != 0 ? Items.DisplayName(new ItemId(itemId)) ?? $"Mat {m}" : $"Mat {m}";
                    if (!drainingMats.Contains(matName))
                        drainingMats.Add(matName);
                }
            }
        }

        var waterWarning = "";
        if (hasWater && !Water.Available)
            waterWarning = "Water filling is unavailable on this server (moat will be carved dry).";
        else if (drainingMats.Count > 0)
            waterWarning = $"Note: {string.Join(", ", drainingMats)} drains water — use stone blocks for waterproof moat walls.";

        if (!PlotGeometry.TryBounds(plots, profile, out var minX, out var maxX, out var minZ, out var maxZ))
            return new EvaluatedPlan { Creative = creative, At = pos, Grid = grid };

        minX = Math.Clamp(minX, 0, grid.CellsX - 1);
        maxX = Math.Clamp(maxX, minX, grid.CellsX - 1);
        minZ = Math.Clamp(minZ, 0, grid.CellsZ - 1);
        maxZ = Math.Clamp(maxZ, minZ, grid.CellsZ - 1);

        var spanX = maxX - minX + 1;
        var spanZ = maxZ - minZ + 1;
        if (spanX > 360 || spanZ > 360)
            return Error("Planned plot spans too large an area for a single build.", creative);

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

        var footprint = PlotGeometry.Rasterize(plots, profile, SampleSurface);
        if (footprint.Columns.Count == 0)
            return new EvaluatedPlan { Creative = creative, At = pos, Grid = grid };
        if (footprint.Columns.Count > MaxFootprintColumns)
            return Error("Planned plot is too large for a single build.", creative);

        var cellsToPlace = 0;
        var cellsToCarve = 0;
        var waterCellsToFill = 0;
        var buildingConflicts = 0;
        var outsideBase = 0;
        var matOrder = new List<byte>(8);
        var matBlockCells = new Dictionary<byte, int>();
        var matTerrainFill = new Dictionary<byte, long>();
        var patches = buildPatches ? new BuildPatchSet(grid) : null;
        var colWrites = new Dictionary<int, Voxel>(32);
        var waterCols = buildPatches ? new List<(int X, int Z, int YMin, int YMax)>() : null;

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

        var padIsBlock = padMat >= 128;
        var foundIsBlock = foundMat >= 128;
        var padThick = Math.Clamp(profile.PadThicknessCells, 1, 4);

        foreach (var ((cx, cz), col) in footprint.Columns)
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

            var baseCellY = (int)MathF.Floor(col.SurfaceY);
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

            // 1. Interior leveled pad (Y = baseCellY - padThick + 1 .. baseCellY) + retaining foundation.
            if (col.InsidePlot)
            {
                anyWork = true;
                var padLo = baseCellY - padThick + 1;
                var padHi = baseCellY;
                if (padLo < checkLo) checkLo = padLo;
                if (padHi > checkHi) checkHi = padHi;

                for (var wy = padLo; wy <= padHi; wy++)
                {
                    if (wy < minY || wy > maxY) continue;
                    colWrites[wy] = Voxel.Of(padMat, padIsBlock ? (byte)0 : (byte)255);
                }

                if (profile.FillPadToGround)
                {
                    var embBottom = Math.Max(minY, padLo - RoadGeometry.MaxEmbankmentCells);
                    for (var wy = padLo - 1; wy >= embBottom; wy--)
                    {
                        if (wy > maxY) continue;
                        var old = voxels[colOffset + (wy - minY) * spanX];
                        if (IsSolid(old) || old.IsBuilding) break;
                        colWrites[wy] = Voxel.Of(foundMat, foundIsBlock ? (byte)0 : (byte)255);
                        if (wy < checkLo) checkLo = wy;
                    }
                }

                if (profile.CarvePadAbove)
                {
                    anyCarve = true;
                    var cLo = padHi + 1;
                    var cHi = padHi + PlotGeometry.PlotHeadroomCells;
                    if (cLo < carveLo) carveLo = cLo;
                    if (cHi > carveHi) carveHi = cHi;
                    if (cHi > checkHi) checkHi = cHi;
                }
            }

            // 2. Perimeter cross-section boxes (walls, coping, curbs, hedges, walkways, moats).
            for (var bi = 0; bi < profile.PerimeterBoxes.Count; bi++)
            {
                var box = profile.PerimeterBoxes[bi];
                if (col.SignedEdgeDistCells < box.MinX || col.SignedEdgeDistCells > box.MaxX) continue;
                // Punch the gate opening cleanly through walls/hedges/coping above ground level while keeping foundation solid.
                if (col.InGate && !box.IsFluidOrAir && box.MaxY > 1) continue;

                var yLo = baseCellY + box.MinY;
                var yHi = baseCellY + box.MaxY - 1;
                anyWork = true;
                if (yLo < checkLo) checkLo = yLo;
                if (yHi > checkHi) checkHi = yHi;

                if (box.IsFluidOrAir)
                {
                    for (var wy = yLo; wy <= yHi; wy++)
                    {
                        if (wy < minY || wy > maxY) continue;
                        colWrites[wy] = Voxel.Air;
                    }
                    if (box.Kind == RoadBoxKind.Water)
                    {
                        var wyLo = Math.Max(minY, yLo);
                        var wyHiEx = Math.Min(maxY + 1, yHi + 1);
                        if (wyHiEx > wyLo)
                        {
                            if (wyLo < waterLo) waterLo = wyLo;
                            if (wyHiEx > waterHi) waterHi = wyHiEx;
                        }
                    }
                }
                else
                {
                    var mat = profile.EffectivePerimeterMaterial(box);
                    if (mat == 0) continue;
                    var isBlock = mat >= 128;

                    for (var wy = yLo; wy <= yHi; wy++)
                    {
                        if (wy < minY || wy > maxY) continue;
                        colWrites[wy] = Voxel.Of(mat, isBlock ? (byte)0 : (byte)255);
                    }

                    if (box.FillToGround)
                    {
                        var embBottom = Math.Max(minY, yLo - RoadGeometry.MaxEmbankmentCells);
                        for (var wy = yLo - 1; wy >= embBottom; wy--)
                        {
                            if (wy > maxY) continue;
                            if (colWrites.ContainsKey(wy)) continue;
                            var old = voxels[colOffset + (wy - minY) * spanX];
                            if (IsSolid(old) || old.IsBuilding) break;
                            colWrites[wy] = Voxel.Of(mat, isBlock ? (byte)0 : (byte)255);
                        }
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

            if (!anyWork) continue;

            // Preserve existing player buildings.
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

            foreach (var (wy, target) in colWrites)
            {
                var old = voxels[colOffset + (wy - minY) * spanX];
                if (old.IsBuilding) continue;

                if (target.Material == 0)
                {
                    if (!IsSolid(old)) continue;
                    cellsToCarve++;
                    patches?.Add(new CellPos(cx, wy, cz), Voxel.Air, old);
                    continue;
                }

                var isBlock = target.Material >= 128;
                if (old.Material == target.Material && (isBlock || old.Fill >= target.Fill))
                    continue;

                Tally(target.Material, target.Fill);
                patches?.Add(new CellPos(cx, wy, cz), target, old);
            }

            if (waterHi > waterLo && cx > baseMin.X && cx < baseMax.X && cz > baseMin.Z && cz < baseMax.Z)
            {
                var wStart = -1;
                for (var wy = waterLo; wy <= waterHi; wy++)
                {
                    var isWaterCell = wy < waterHi && (!colWrites.TryGetValue(wy, out var written) || written.Material == 0);
                    if (isWaterCell)
                    {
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

        var waterRuns = waterCols is { Count: > 0 } ? CoalesceWaterRuns(waterCols) : [];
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
            WaterCellsToFill = waterCellsToFill,
            BuildingConflicts = buildingConflicts,
            OutsideBaseColumns = outsideBase,
            TotalLengthMetres = footprint.TotalAreaSqMetres,
            MaxSlopePercent = footprint.TotalPerimeterMetres,
            WaterWarning = waterWarning,
            Demands = demands,
            Patches = patches,
            WaterRuns = waterRuns,
        };
    }

    // ---- Unified Multi-Style Blueprint evaluation (mixed roads, canals, floating bridges, and plots in one pass) ----

    private async Task<EvaluatedPlan> EvaluateBlueprintAsync(
        Player player,
        List<PlannedChain> chains,
        List<PlannedPlot> plots,
        bool buildPatches)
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

        var drainingMats = new List<string>();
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

                if (chWater && b.Kind is RoadBoxKind.Foundation or RoadBoxKind.Wall or RoadBoxKind.Curb)
                {
                    var behav = Water.BehaviourOf(m);
                    if (behav is WaterBehaviour.SlowDrain or WaterBehaviour.FastDrain or WaterBehaviour.Boil)
                    {
                        var itemId = catalog.ItemIdFor(m);
                        var matName = itemId != 0 ? Items.DisplayName(new ItemId(itemId)) ?? $"Mat {m}" : $"Mat {m}";
                        if (!drainingMats.Contains(matName))
                            drainingMats.Add(matName);
                    }
                }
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
            if (prof.FillPadToGround && foundMat != 0 && !creative && catalog.ItemIdFor(foundMat) == 0)
                return Error($"Material {foundMat} (Pad Foundation) cannot be placed in survival mode.", creative);

            var pWater = prof.HasWater;
            if (pWater) anyWater = true;
            foreach (var b in prof.PerimeterBoxes)
            {
                if (b.IsFluidOrAir) continue;
                var m = prof.EffectivePerimeterMaterial(b);
                if (m == 0)
                    return Error($"Pick a material for plot \"{b.Name}\" first.", creative);
                if (!creative && catalog.ItemIdFor(m) == 0)
                    return Error($"Material {m} ({b.Name}) cannot be placed in survival mode.", creative);
                if (pWater && b.Kind is RoadBoxKind.Foundation or RoadBoxKind.Wall or RoadBoxKind.Curb)
                {
                    var behav = Water.BehaviourOf(m);
                    if (behav is WaterBehaviour.SlowDrain or WaterBehaviour.FastDrain or WaterBehaviour.Boil)
                    {
                        var itemId = catalog.ItemIdFor(m);
                        var matName = itemId != 0 ? Items.DisplayName(new ItemId(itemId)) ?? $"Mat {m}" : $"Mat {m}";
                        if (!drainingMats.Contains(matName))
                            drainingMats.Add(matName);
                    }
                }
            }
        }

        var waterWarning = "";
        if (anyWater && !Water.Available)
            waterWarning = "Water filling is unavailable on this server (channels will be carved dry).";
        else if (drainingMats.Count > 0)
            waterWarning = $"Note: {string.Join(", ", drainingMats)} drains water — use stone blocks for waterproof walls/bed.";

        var hasChainBounds = RoadGeometry.TryBoundsMulti(chains, out var cMinX, out var cMaxX, out var cMinZ, out var cMaxZ);
        var hasPlotBounds = PlotGeometry.TryBoundsMulti(plots, out var pMinX, out var pMaxX, out var pMinZ, out var pMaxZ);
        if (!hasChainBounds && !hasPlotBounds)
            return new EvaluatedPlan { Creative = creative, At = pos, Grid = grid };

        var minX = Math.Clamp(hasChainBounds && hasPlotBounds ? Math.Min(cMinX, pMinX) : hasChainBounds ? cMinX : pMinX, 0, grid.CellsX - 1);
        var maxX = Math.Clamp(hasChainBounds && hasPlotBounds ? Math.Max(cMaxX, pMaxX) : hasChainBounds ? cMaxX : pMaxX, minX, grid.CellsX - 1);
        var minZ = Math.Clamp(hasChainBounds && hasPlotBounds ? Math.Min(cMinZ, pMinZ) : hasChainBounds ? cMinZ : pMinZ, 0, grid.CellsZ - 1);
        var maxZ = Math.Clamp(hasChainBounds && hasPlotBounds ? Math.Max(cMaxZ, pMaxZ) : hasChainBounds ? cMaxZ : pMaxZ, minZ, grid.CellsZ - 1);

        var spanX = maxX - minX + 1;
        var spanZ = maxZ - minZ + 1;
        if (spanX > 360 || spanZ > 360)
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

        var roadFp = hasChainBounds ? RoadGeometry.RasterizeMulti(chains, SampleSurface) : default;
        var plotFp = hasPlotBounds ? PlotGeometry.RasterizeMulti(plots, SampleSurface) : default;

        // Collect all unique (cx, cz) touched by plots and/or chains.
        var allKeys = new HashSet<(int X, int Z)>();
        if (plotFp.Columns is not null)
            foreach (var k in plotFp.Columns.Keys) allKeys.Add(k);
        if (roadFp.Columns is not null)
            foreach (var k in roadFp.Columns.Keys) allKeys.Add(k);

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
        var patches = buildPatches ? new BuildPatchSet(grid) : null;
        var colWrites = new Dictionary<int, Voxel>(32);
        var waterCols = buildPatches ? new List<(int X, int Z, int YMin, int YMax)>() : null;
        var builtCols = buildPatches ? new Dictionary<(int X, int Z), (int YLo, int YHi)>(allKeys.Count) : null;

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

            // Helper to apply one RoadCell layer using its own PlannedChain's RoadProfile.
            void ApplyRoadLayer(RoadCell rCell)
            {
                var profile = chains[rCell.ChainIndex].Profile;
                var baseCellY = (int)MathF.Floor(rCell.SurfaceY - 0.001f);
                var frac = rCell.SurfaceY - baseCellY;

                for (var bi = 0; bi < profile.Boxes.Count; bi++)
                {
                    var box = profile.Boxes[bi];
                    if (!box.CoversLateral(rCell.SignedLateralCells)) continue;
                    if (rCell.IntersectedByRoadway && box.Kind is not (RoadBoxKind.Roadway or RoadBoxKind.Water or RoadBoxKind.Carve or RoadBoxKind.Foundation))
                        continue;

                    var yLo = baseCellY + box.MinY;
                    var yHi = baseCellY + box.MaxY - 1;
                    anyWork = true;
                    if (yLo < checkLo) checkLo = yLo;
                    if (yHi > checkHi) checkHi = yHi;

                    if (box.IsFluidOrAir)
                    {
                        for (var wy = yLo; wy <= yHi; wy++)
                        {
                            if (wy < minY || wy > maxY) continue;
                            colWrites[wy] = Voxel.Air;
                        }
                        if (box.Kind == RoadBoxKind.Water)
                        {
                            var wyLo = Math.Max(minY, yLo);
                            var wyHiEx = Math.Min(maxY + 1, yHi + 1);
                            if (wyHiEx > wyLo)
                            {
                                if (wyLo < waterLo) waterLo = wyLo;
                                if (wyHiEx > waterHi) waterHi = wyHiEx;
                            }
                        }
                    }
                    else
                    {
                        var mat = profile.EffectiveMaterial(box);
                        if (mat == 0) continue;
                        var isBlock = mat >= 128;
                        var smoothTerrainTop = !isBlock && box.Kind == RoadBoxKind.Roadway && box.MinY == 0 && box.MaxY == 1;
                        var topFill = smoothTerrainTop ? (byte)Math.Clamp((int)MathF.Round(frac * 255f), 64, 255) : (isBlock ? (byte)0 : (byte)255);

                        for (var wy = yLo; wy <= yHi; wy++)
                        {
                            if (wy < minY || wy > maxY) continue;
                            var fill = wy == yHi ? topFill : (isBlock ? (byte)0 : (byte)255);
                            colWrites[wy] = Voxel.Of(mat, fill);
                        }

                        if (smoothTerrainTop && box.FillToGround)
                        {
                            var supY = yLo - 1;
                            if (supY >= minY && supY <= maxY && !colWrites.ContainsKey(supY))
                            {
                                var oldSup = voxels[colOffset + (supY - minY) * spanX];
                                if (!oldSup.IsBuilding || registry.IsPlannerOwned(cx, supY, cz))
                                    colWrites[supY] = Voxel.Of(mat, 255);
                            }
                        }

                        if (box.FillToGround)
                        {
                            var embBottom = Math.Max(minY, yLo - RoadGeometry.MaxEmbankmentCells);
                            for (var wy = yLo - 1; wy >= embBottom; wy--)
                            {
                                if (wy > maxY || colWrites.ContainsKey(wy)) continue;
                                var old = voxels[colOffset + (wy - minY) * spanX];
                                if (IsSolid(old) || old.IsBuilding) break;
                                colWrites[wy] = Voxel.Of(mat, isBlock ? (byte)0 : (byte)255);
                            }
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
            }

            // 1. Apply plot column first (if any), so intersecting roads/canals take clean precedence over outer plot aprons.
            if (plotFp.Columns is not null && plotFp.Columns.TryGetValue((cx, cz), out var pCol))
            {
                var pProf = plots[pCol.PlotIndex].Profile;
                var baseCellY = (int)MathF.Floor(pCol.SurfaceY);
                var padMat = pProf.EffectivePadMaterial;
                var foundMat = pProf.EffectiveFoundationMaterial;
                var padIsBlock = padMat >= 128;
                var foundIsBlock = foundMat >= 128;
                var padThick = Math.Clamp(pProf.PadThicknessCells, 1, 4);

                if (pCol.InsidePlot)
                {
                    anyWork = true;
                    var padLo = baseCellY - padThick + 1;
                    var padHi = baseCellY;
                    if (padLo < checkLo) checkLo = padLo;
                    if (padHi > checkHi) checkHi = padHi;

                    for (var wy = padLo; wy <= padHi; wy++)
                        if (wy >= minY && wy <= maxY)
                            colWrites[wy] = Voxel.Of(padMat, padIsBlock ? (byte)0 : (byte)255);

                    if (pProf.FillPadToGround)
                    {
                        var embBottom = Math.Max(minY, padLo - RoadGeometry.MaxEmbankmentCells);
                        for (var wy = padLo - 1; wy >= embBottom; wy--)
                        {
                            if (wy > maxY) continue;
                            var old = voxels[colOffset + (wy - minY) * spanX];
                            if (IsSolid(old) || old.IsBuilding) break;
                            colWrites[wy] = Voxel.Of(foundMat, foundIsBlock ? (byte)0 : (byte)255);
                            if (wy < checkLo) checkLo = wy;
                        }
                    }

                    if (pProf.CarvePadAbove)
                    {
                        anyCarve = true;
                        var cLo = padHi + 1;
                        var cHi = padHi + PlotGeometry.PlotHeadroomCells;
                        if (cLo < carveLo) carveLo = cLo;
                        if (cHi > carveHi) carveHi = cHi;
                        if (cHi > checkHi) checkHi = cHi;
                    }
                }

                for (var bi = 0; bi < pProf.PerimeterBoxes.Count; bi++)
                {
                    var box = pProf.PerimeterBoxes[bi];
                    if (pCol.SignedEdgeDistCells < box.MinX || pCol.SignedEdgeDistCells > box.MaxX) continue;
                    if (pCol.InGate && !box.IsFluidOrAir && box.MaxY > 1) continue;

                    var yLo = baseCellY + box.MinY;
                    var yHi = baseCellY + box.MaxY - 1;
                    anyWork = true;
                    if (yLo < checkLo) checkLo = yLo;
                    if (yHi > checkHi) checkHi = yHi;

                    if (box.IsFluidOrAir)
                    {
                        for (var wy = yLo; wy <= yHi; wy++)
                            if (wy >= minY && wy <= maxY) colWrites[wy] = Voxel.Air;
                        if (box.Kind == RoadBoxKind.Water)
                        {
                            var wyLo = Math.Max(minY, yLo);
                            var wyHiEx = Math.Min(maxY + 1, yHi + 1);
                            if (wyHiEx > wyLo)
                            {
                                if (wyLo < waterLo) waterLo = wyLo;
                                if (wyHiEx > waterHi) waterHi = wyHiEx;
                            }
                        }
                    }
                    else
                    {
                        var mat = pProf.EffectivePerimeterMaterial(box);
                        if (mat == 0) continue;
                        var isBlock = mat >= 128;
                        for (var wy = yLo; wy <= yHi; wy++)
                            if (wy >= minY && wy <= maxY)
                                colWrites[wy] = Voxel.Of(mat, isBlock ? (byte)0 : (byte)255);

                        if (box.FillToGround)
                        {
                            var embBottom = Math.Max(minY, yLo - RoadGeometry.MaxEmbankmentCells);
                            for (var wy = yLo - 1; wy >= embBottom; wy--)
                            {
                                if (wy > maxY || colWrites.ContainsKey(wy)) continue;
                                var old = voxels[colOffset + (wy - minY) * spanX];
                                if (IsSolid(old) || old.IsBuilding) break;
                                colWrites[wy] = Voxel.Of(mat, isBlock ? (byte)0 : (byte)255);
                            }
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
            }

            // 2. Apply underpass channel (e.g. canal beneath floating bridge), then primary road/canal layer.
            if (roadFp.Columns is not null && roadFp.Columns.TryGetValue((cx, cz), out var mCol))
            {
                if (mCol.Underpass is { } under)
                    ApplyRoadLayer(under);
                ApplyRoadLayer(mCol.Primary);
            }

            if (!anyWork) continue;

            // Preserve hand-built player buildings, while allowing new roads/canals to cut cleanly through
            // previously City Planner-built sidewalks, curbs, and quay walls (recorded in WorldData).
            var hasBuildingConflict = false;
            var bLo = Math.Max(minY, checkLo);
            var bHi = Math.Min(maxY, checkHi);
            for (var wy = bLo; wy <= bHi; wy++)
            {
                if (voxels[colOffset + (wy - minY) * spanX].IsBuilding && !registry.IsPlannerOwned(cx, wy, cz))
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

            var wroteLo = int.MaxValue;
            var wroteHi = int.MinValue;
            foreach (var (wy, target) in colWrites)
            {
                var old = voxels[colOffset + (wy - minY) * spanX];
                if (old.IsBuilding && !registry.IsPlannerOwned(cx, wy, cz)) continue;

                if (wy < wroteLo) wroteLo = wy;
                if (wy > wroteHi) wroteHi = wy;

                if (target.Material == 0)
                {
                    if (!IsSolid(old)) continue;
                    cellsToCarve++;
                    patches?.Add(new CellPos(cx, wy, cz), Voxel.Air, old);
                    continue;
                }

                var isBlock = target.Material >= 128;
                if (old.Material == target.Material && (isBlock || old.Fill >= target.Fill))
                    continue;

                Tally(target.Material, target.Fill);
                patches?.Add(new CellPos(cx, wy, cz), target, old);
            }

            if (builtCols is not null && wroteLo <= wroteHi)
                builtCols[(cx, cz)] = (wroteLo, wroteHi);

            if (waterHi > waterLo && cx > baseMin.X && cx < baseMax.X && cz > baseMin.Z && cz < baseMax.Z)
            {
                var wStart = -1;
                for (var wy = waterLo; wy <= waterHi; wy++)
                {
                    var isWaterCell = wy < waterHi && (!colWrites.TryGetValue(wy, out var written) || written.Material == 0);
                    if (isWaterCell)
                    {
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
                var cLo = Math.Max(minY, carveLo);
                var cHi = Math.Min(maxY, carveHi);
                for (var wy = cLo; wy <= cHi; wy++)
                {
                    if (colWrites.ContainsKey(wy)) continue;
                    var old = voxels[colOffset + (wy - minY) * spanX];
                    if ((old.IsBuilding && !registry.IsPlannerOwned(cx, wy, cz)) || !IsSolid(old)) continue;
                    cellsToCarve++;
                    patches?.Add(new CellPos(cx, wy, cz), Voxel.Air, old);
                }
            }
        }

        var waterRuns = waterCols is { Count: > 0 } ? CoalesceWaterRuns(waterCols) : [];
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
            OutsideBaseColumns = outsideBase,
            TotalLengthMetres = metricPrimary,
            MaxSlopePercent = metricSecondary,
            WaterWarning = waterWarning,
            Demands = demands,
            Patches = patches,
            WaterRuns = waterRuns,
            BuiltColumns = builtCols ?? [],
        };
    }

    // ---- Undo ----

    public async Task<RoadUndoResult> UndoAsync(Player player, RoadUndoRequest req)
    {
        if (!_history.TryGetValue(player.Entity, out var list) || list.Count == 0)
            return new RoadUndoResult(req.Seq, false, "No builds to undo.", 0);

        var last = list[^1];
        var sw = Stopwatch.StartNew();
        var undone = await Build.UndoEntry(last.JournalId);
        if (undone is null)
        {
            list.RemoveAt(list.Count - 1);
        registry.RemoveJournal(last.JournalId);
            return new RoadUndoResult(req.Seq, false, "That build is no longer in the session undo journal.", list.Count);
        }

        list.RemoveAt(list.Count - 1);
        registry.RemoveJournal(last.JournalId);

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
        log.Info($"player {player.Entity.Value}: undid journal {last.JournalId} in {sw.Elapsed.TotalMilliseconds:0.0} ms " +
                 $"(kept {undone.CellsKept} newer cells, refunded {totalReturned}/{totalPaid}){refundNote}");

        var msg = undone.CellsKept > 0
            ? $"Undid last build (kept {undone.CellsKept} blocks you edited since).{refundNote}"
            : $"Undid last build.{refundNote}";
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
