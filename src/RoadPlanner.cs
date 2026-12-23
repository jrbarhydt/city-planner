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
        public HashSet<long> ReplacedEntryIds { get; init; } = [];
        public List<PlannerRegistry.BuiltItemCapture> NetworkCaptures { get; init; } = [];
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
                if (!profile.Builds(box, cell)) continue;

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

                    // Terrain voxels with Fill < 128 drop below Enshrouded's marching-cubes isosurface threshold,
                    // opening rectangular holes over stone-block foundations (Cobble Street, City Avenue, etc.).
                    // Use full 255 fill whenever a building block sits directly underneath, and keep smooth terrain
                    // slopes in 136..255 so the surface stays continuous with zero tears.
                    var blockBelow = (colWrites.TryGetValue(yLo - 1, out var belowW) && belowW.Material >= 128) ||
                        (yLo - 1 >= minY && yLo - 1 <= maxY && voxels[colOffset + (yLo - 1 - minY) * spanX].IsBuilding);
                    var smoothTerrainTop = !isBlock && !blockBelow && box.Kind == RoadBoxKind.Roadway && box.MinY == 0 && box.MaxY == 1;
                    var topFill = smoothTerrainTop
                        ? (byte)Math.Clamp((int)MathF.Round(136f + frac * 119f), 136, 255)
                        : (isBlock ? (byte)0 : (byte)255);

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
        return await BuildEvaluatedAsync(player, req.Seq, req.GiveBackToChests, eval, kind, metric, sw);
    }

    public NetworkSnapshot GetNetworkForPlayer(Player player)
    {
        if (!Build.Available || player.Position is not { } pos) return new NetworkSnapshot([]);
        var baseZone = FindBase(pos);
        if (baseZone is null) return new NetworkSnapshot([]);
        var bMin = Build.CellOf(new WorldPosition(
            baseZone.Center.X - baseZone.Half.X,
            baseZone.Center.Y - baseZone.Half.Y,
            baseZone.Center.Z - baseZone.Half.Z));
        var bMax = Build.CellOf(new WorldPosition(
            baseZone.Center.X + baseZone.Half.X - 0.01,
            baseZone.Center.Y + baseZone.Half.Y - 0.01,
            baseZone.Center.Z + baseZone.Half.Z - 0.01));
        return new NetworkSnapshot(registry.GetItemsInBounds(bMin.X, bMax.X, bMin.Z, bMax.Z));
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

        var sw = Stopwatch.StartNew();
        var diffs = PlannerRegistry.DecodeDiffs(rec);
        var patches = new BuildPatchSet(grid);
        var reverted = 0;
        var kept = 0;
        CellBox? waterClearBox = null;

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
            if (!Build.IsLoaded(box))
            {
                var loaded = await Build.Load(box, TimeSpan.FromSeconds(5));
                if (!loaded)
                    return new RoadBuildResult(req.Seq, false, "Base terrain is still loading. Try again in a moment.", 0, 0, 0, UndoCount(player.Entity));
            }
            if (Build.TryRead(box, out var cells))
            {
                var w = box.SizeX;
                var h = box.SizeY;
                foreach (var d in diffs)
                {
                    var lx = d.X - minX;
                    var ly = d.Y - minY;
                    var lz = d.Z - minZ;
                    var cur = cells[(lz * h + ly) * w + lx];
                    if (cur.Material != d.PlacedMaterial)
                    {
                        kept++;
                        continue;
                    }
                    var target = d.OldMaterial == 0
                        ? Voxel.Air
                        : Voxel.Of(d.OldMaterial, d.OldMaterial >= 128 ? (byte)0 : (byte)255);
                    if (cur.Material == target.Material && (target.Material == 0 || target.Material >= 128 || cur.Fill == target.Fill))
                        continue;
                    patches.Add(new CellPos(d.X, d.Y, d.Z), target, cur);
                    reverted++;
                }
            }

            // If removing a canal or water-bearing item, also clear its simulated water inside the base so no puddles remain.
            if (Water.Available && !rec.IsPlot &&
                registry.GetBuiltCanalsInBounds(minX, maxX, minZ, maxZ).Any(c => c.EntryId == req.EntryId))
            {
                var bMin = Build.CellOf(new WorldPosition(baseZone.Center.X - baseZone.Half.X, baseZone.Center.Y - baseZone.Half.Y, baseZone.Center.Z - baseZone.Half.Z));
                var bMax = Build.CellOf(new WorldPosition(baseZone.Center.X + baseZone.Half.X - 0.01, baseZone.Center.Y + baseZone.Half.Y - 0.01, baseZone.Center.Z + baseZone.Half.Z - 0.01));
                var wx0 = Math.Max(minX, bMin.X + 1);
                var wx1 = Math.Min(maxX, bMax.X - 1);
                var wz0 = Math.Max(minZ, bMin.Z + 1);
                var wz1 = Math.Min(maxZ, bMax.Z - 1);
                var wy0 = Math.Max(minY, bMin.Y);
                var wy1 = Math.Min(maxY, bMax.Y);
                if (wx1 >= wx0 && wy1 >= wy0 && wz1 >= wz0)
                    waterClearBox = new CellBox(wx0, wy0, wz0, wx1 - wx0 + 1, wy1 - wy0 + 1, wz1 - wz0 + 1);
            }
        }

        long journalId = 0;
        if (reverted > 0 || waterClearBox.HasValue)
        {
            var opts = new BuildOptions
            {
                Actor = player.Entity,
                Flags = BuildFlags.InBases | BuildFlags.GameSave | BuildFlags.RespectZones,
                Label = "city-planner remove",
            };
            using var tx = Build.BeginTransaction(opts);
            if (waterClearBox is { } wBox)
            {
                var wOpts = new WaterOptions
                {
                    Actor = player.Entity,
                    Flags = BuildFlags.InBases | BuildFlags.GameSave | BuildFlags.RespectZones,
                    Transaction = tx,
                    Journal = true,
                    Label = "city-planner remove",
                    ColumnsPerStep = 64,
                };
                await Water.Clear(wBox, wOpts);
            }
            if (reverted > 0)
            {
                while (true)
                {
                    var p = Build.ApplyPatches(patches, PatchBlocksPerTick, tx.Options);
                    if (p.Refused) return new RoadBuildResult(req.Seq, false, $"Remove refused: {p.Reason}", 0, 0, 0, UndoCount(player.Entity));
                    if (p.Done) break;
                    await scheduler.NextTick();
                    if (Players.Find(player.Entity) is null)
                        return new RoadBuildResult(req.Seq, false, "Player left.", 0, 0, 0, UndoCount(player.Entity));
                }
            }
            journalId = tx.Commit();
        }

        if (journalId != 0)
            RememberBuild(player.Entity, new BuiltRoad(journalId, [], pos));
        registry.RecordBlueprintBuild(journalId, [req.EntryId], []);
        sw.Stop();
        log.Info($"player {player.Entity.Value}: removed network item #{req.EntryId} ({rec.StyleName}), reverted {reverted} voxels (kept {kept} player edits), journal {journalId} in {sw.Elapsed.TotalMilliseconds:0.0} ms");

        var msg = kept > 0
            ? $"Removed {rec.StyleName} ({reverted} voxels restored, {kept} newer edits kept)."
            : $"Removed {rec.StyleName} ({reverted} voxels restored).";
        return new RoadBuildResult(req.Seq, true, msg, 0, reverted, 0, UndoCount(player.Entity));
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

                    var waterRefusedRuns = 0;
                    string? firstWaterRefusal = null;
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
                            waterRefusedRuns++;
                            firstWaterRefusal ??= $"{run}: {wr.Reason}";
                            if (wr.Reason.Contains("server stopped", StringComparison.OrdinalIgnoreCase))
                            {
                                abortReason = wr.Reason;
                                break;
                            }
                        }
                    }
                    if (eval.WaterCellsToFill > 0 && (waterRefusedRuns > 0 || totalWaterAdded < eval.WaterCellsToFill * 0.5))
                    {
                        log.Info($"player {player.Entity.Value}: water fill summary: {eval.WaterRuns.Count} run(s), " +
                                 $"requested {eval.WaterCellsToFill} cells, added {totalWaterAdded:0.#}, refused {waterRefusedRuns}" +
                                 (firstWaterRefusal is not null ? $" (first: {firstWaterRefusal})" : ""));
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
            if (eval.NetworkCaptures.Count > 0 || eval.ReplacedEntryIds.Count > 0)
                registry.RecordBlueprintBuild(journalId, eval.ReplacedEntryIds, eval.NetworkCaptures);
            else if (eval.BuiltColumns.Count > 0)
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
                    var cHi = padHi + PlotGeometry.HeadroomCells(profile);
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

        // Collect any previously built Network items being updated/replaced in this blueprint.
        var replacedIds = new HashSet<long>();
        foreach (var pc in chains)
            if (pc.ReplacingEntryId != 0) replacedIds.Add(pc.ReplacingEntryId);
        foreach (var pp in plots)
            if (pp.ReplacingEntryId != 0) replacedIds.Add(pp.ReplacingEntryId);

        var replacedDiffs = new List<PlannerRegistry.StoredVoxelDiff>();
        var hasReplaceBounds = false;
        int rMinX = int.MaxValue, rMaxX = int.MinValue, rMinZ = int.MaxValue, rMaxZ = int.MinValue;
        foreach (var rid in replacedIds)
        {
            if (registry.TryGetRecord(rid, out var rec) && rec is not null)
            {
                var list = PlannerRegistry.DecodeDiffs(rec);
                foreach (var d in list)
                {
                    replacedDiffs.Add(d);
                    if (d.X < rMinX) rMinX = d.X; if (d.X > rMaxX) rMaxX = d.X;
                    if (d.Z < rMinZ) rMinZ = d.Z; if (d.Z > rMaxZ) rMaxZ = d.Z;
                    hasReplaceBounds = true;
                }
            }
        }

        var hasChainBounds = RoadGeometry.TryBoundsMulti(chains, out var cMinX, out var cMaxX, out var cMinZ, out var cMaxZ);
        var hasPlotBounds = PlotGeometry.TryBoundsMulti(plots, out var pMinX, out var pMaxX, out var pMinZ, out var pMaxZ);
        if (!hasChainBounds && !hasPlotBounds)
            return new EvaluatedPlan { Creative = creative, At = pos, Grid = grid };

        int rawMinX = int.MaxValue, rawMaxX = int.MinValue, rawMinZ = int.MaxValue, rawMaxZ = int.MinValue;
        if (hasChainBounds) { rawMinX = Math.Min(rawMinX, cMinX); rawMaxX = Math.Max(rawMaxX, cMaxX); rawMinZ = Math.Min(rawMinZ, cMinZ); rawMaxZ = Math.Max(rawMaxZ, cMaxZ); }
        if (hasPlotBounds) { rawMinX = Math.Min(rawMinX, pMinX); rawMaxX = Math.Max(rawMaxX, pMaxX); rawMinZ = Math.Min(rawMinZ, pMinZ); rawMaxZ = Math.Max(rawMaxZ, pMaxZ); }
        if (hasReplaceBounds) { rawMinX = Math.Min(rawMinX, rMinX); rawMaxX = Math.Max(rawMaxX, rMaxX); rawMinZ = Math.Min(rawMinZ, rMinZ); rawMaxZ = Math.Max(rawMaxZ, rMaxZ); }

        var minX = Math.Clamp(rawMinX, 0, grid.CellsX - 1);
        var maxX = Math.Clamp(rawMaxX, minX, grid.CellsX - 1);
        var minZ = Math.Clamp(rawMinZ, 0, grid.CellsZ - 1);
        var maxZ = Math.Clamp(rawMaxZ, minZ, grid.CellsZ - 1);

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
        if (replacedDiffs.Count > 0)
        {
            var touchedRevertCols = new HashSet<(int lx, int lz)>();
            foreach (var d in replacedDiffs)
            {
                var lx = d.X - minX;
                var ly = d.Y - minY;
                var lz = d.Z - minZ;
                if (lx < 0 || ly < 0 || lz < 0 || lx >= spanX || ly >= sizeY || lz >= spanZ) continue;
                var idx = (lz * sizeY + ly) * spanX + lx;
                var cur = voxels[idx];
                if (cur.Material != d.PlacedMaterial) continue; // player edited this voxel since — preserve it!
                var rev = d.OldMaterial == 0
                    ? Voxel.Air
                    : Voxel.Of(d.OldMaterial, d.OldMaterial >= 128 ? (byte)0 : (byte)255);
                pendingReverts[(d.X, d.Y, d.Z)] = (cur, rev);
                voxels[idx] = rev;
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

        // Detect existing built canals (from PlannerRegistry — works even if dry/shallow!) AND live water
        // (Queries.WaterAt — covers natural water / older builds) so connecting canals always lock onto the
        // existing canal's exact waterline, open their connecting ends, and never dam existing canal channels.
        float? lockedCanalSurfaceY = null;
        var openCanalEnds = new HashSet<RoadPoint>();
        var builtCanalCols = new Dictionary<(int X, int Z), (float SurfaceY, RoadZone Zone)>();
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
                    if (!builtCanalCols.TryGetValue(k, out var prev) || (int)z < (int)prev.Zone)
                        builtCanalCols[k] = (surfY, z);
                }
            }
        }

        float? SampleBuiltCanalSurfNear(int cx, int cz, int radius)
        {
            if (builtCanalCols.Count == 0) return null;
            if (builtCanalCols.TryGetValue((cx, cz), out var direct) && direct.Zone is RoadZone.Water or RoadZone.Wall or RoadZone.Curb)
                return direct.SurfaceY;
            for (var r = 2; r <= radius; r += 2)
            {
                if (builtCanalCols.TryGetValue((cx + r, cz), out var a) && a.Zone == RoadZone.Water) return a.SurfaceY;
                if (builtCanalCols.TryGetValue((cx - r, cz), out var b) && b.Zone == RoadZone.Water) return b.SurfaceY;
                if (builtCanalCols.TryGetValue((cx, cz + r), out var c) && c.Zone == RoadZone.Water) return c.SurfaceY;
                if (builtCanalCols.TryGetValue((cx, cz - r), out var d) && d.Zone == RoadZone.Water) return d.SurfaceY;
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

                    if (isCanal && SampleBuiltCanalSurfNear(pt.CellX, pt.CellZ, 6) is { } regSurf)
                    {
                        if (!lockedCanalSurfaceY.HasValue || regSurf < lockedCanalSurfaceY.Value)
                            lockedCanalSurfaceY = regSurf;
                        if (pi == 0 || pi == pts.Count - 1)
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

        float? SampleSurface(int cx, int cz)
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
                       voxels[col + (top + 1) * spanX].IsBuilding && registry.IsPlannerOwned(cx, minY + top + 1, cz))
                    top++;
                if (top > ly && top - ly <= maxRoadCells) return minY + top + 1f;
                return minY + ly + Math.Clamp(v.Fill / 255f, 0.25f, 1.0f);
            }
            return SampleSurface(cx, cz);
        }

        var beside = new List<PlannedChain>();
        if (hasChainBounds && chains.Any(c => RoadGeometry.IsPlainRoad(c.Profile)))
            foreach (var item in registry.GetItemsInBounds(minX, maxX, minZ, maxZ))
                if (item.Chain is { } road && RoadGeometry.IsPlainRoad(road.Profile) && !replacedIds.Contains(item.EntryId))
                    beside.Add(road);

        var roadFp = hasChainBounds
            ? RoadGeometry.RasterizeMulti(chains, SampleSurface, lockedCanalSurfaceY, openCanalEnds.Count > 0 ? openCanalEnds.Contains : null, SampleGround, beside)
            : default;
        var plotFp = hasPlotBounds ? PlotGeometry.RasterizeMulti(plots, SampleSurface) : default;

        if (beside.Count > 0)
        {
            var left = new HashSet<(int X, int Z)>();
            roadFp = RoadGeometry.JoinBuiltRoads(roadFp, chains, beside, SampleSurface, left);
            // What the road being replaced had there belongs to the other road now.
            if (left.Count > 0)
                foreach (var cell in pendingReverts.Keys.Where(c => left.Contains((c.X, c.Z))).ToList())
                    pendingReverts.Remove(cell);
        }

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
        var colWrites = new Dictionary<int, (Voxel Voxel, int OwnerSlot)>(32);
        var waterCols = buildPatches ? new List<(int X, int Z, int YMin, int YMax)>() : null;
        var builtCols = buildPatches ? new Dictionary<(int X, int Z), (int YLo, int YHi)>(allKeys.Count) : null;

        // Per-item diff & footprint captures so each built chain/plot becomes an independently editable Network entry.
        List<PlannerRegistry.BuiltItemCapture>? chainCaptures = null;
        List<PlannerRegistry.BuiltItemCapture>? plotCaptures = null;
        if (buildPatches)
        {
            chainCaptures = new List<PlannerRegistry.BuiltItemCapture>(chains.Count);
            for (var i = 0; i < chains.Count; i++)
                chainCaptures.Add(new PlannerRegistry.BuiltItemCapture(chains[i].Chain.Points.Count >= 2 ? chains[i] : null, null, [], []));
            plotCaptures = new List<PlannerRegistry.BuiltItemCapture>(plots.Count);
            for (var i = 0; i < plots.Count; i++)
                plotCaptures.Add(new PlannerRegistry.BuiltItemCapture(null, plots[i].Shape.Points.Count >= 3 ? plots[i] : null, [], []));
        }

        void RecordOwnerVoxel(int ownerSlot, int cx, int wy, int cz, byte oldMat, byte placedMat, bool placedWater)
        {
            if (chainCaptures is null || plotCaptures is null) return;
            PlannerRegistry.BuiltItemCapture? cap = ownerSlot >= 0 && ownerSlot < chainCaptures.Count
                ? chainCaptures[ownerSlot]
                : ownerSlot < 0 && (-ownerSlot - 1) < plotCaptures.Count
                    ? plotCaptures[-ownerSlot - 1]
                    : null;
            if (cap is null) return;
            cap.Diffs.Add(new PlannerRegistry.StoredVoxelDiff(cx, wy, cz, oldMat, placedMat, OldWater: false, PlacedWater: placedWater));
            if (cap.Columns.TryGetValue((cx, cz), out var prev))
                cap.Columns[(cx, cz)] = (Math.Min(prev.YLo, wy), Math.Max(prev.YHi, wy));
            else
                cap.Columns[(cx, cz)] = (wy, wy);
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

            // Stairs, ramps and posts of a plot, and the crossing where a gate leads over a moat.
            void ApplyPlotPart(PlotColumnEntry col, PlotProfile p, int owner)
            {
                var baseY = (int)MathF.Floor(col.SurfaceY);

                void Put(int y, byte mat, byte terrainFill = 255)
                {
                    if (y < minY || y > maxY) return;
                    colWrites[y] = (Voxel.Of(mat, mat >= 128 ? (byte)0 : terrainFill), owner);
                    if (y < checkLo) checkLo = y;
                    if (y > checkHi) checkHi = y;
                    anyWork = true;
                }

                void FillDown(int y, byte mat)
                {
                    for (var end = y - RoadGeometry.MaxEmbankmentCells * 2; y > end && y >= minY; y--)
                    {
                        if (y > maxY || colWrites.ContainsKey(y)) continue;
                        var old = voxels[colOffset + (y - minY) * spanX];
                        if (IsSolid(old) || old.IsBuilding) break;
                        Put(y, mat);
                    }
                }

                void ClearAbove(int y)
                {
                    anyCarve = true;
                    carveLo = Math.Min(carveLo, y + 1);
                    carveHi = Math.Max(carveHi, y + PlotGeometry.HeadroomCells(p));
                    checkHi = Math.Max(checkHi, y + RoadGeometry.HeadroomCells);
                }

                if (col.Part == PlotPart.Step)
                {
                    var mat = p.EffectiveStepMaterial;
                    var slopes = p.Steps == GateSteps.Ramp && mat < 128;
                    Put(baseY, mat, slopes ? (byte)Math.Clamp((int)MathF.Round(136f + (col.SurfaceY - baseY) * 119f), 136, 255) : (byte)255);
                    if (slopes) Put(baseY - 1, mat);
                    FillDown(slopes ? baseY - 2 : baseY - 1, slopes ? mat : p.EffectiveFoundationMaterial);
                    ClearAbove(baseY);
                }
                else if (col.Part == PlotPart.StepWall)
                {
                    var mat = p.HighestPart is { } wall ? p.EffectivePerimeterMaterial(wall) : p.EffectiveFoundationMaterial;
                    for (var y = baseY; y <= col.PartTop; y++) Put(y, mat);
                }
                else if (col.Part == PlotPart.Post && p.HighestPart is { } highest)
                {
                    var body = highest;
                    foreach (var b in p.PerimeterBoxes)
                        if (b.Kind == RoadBoxKind.Wall && (body.Kind != RoadBoxKind.Wall || b.HeightCells > body.HeightCells)) body = b;
                    for (var y = baseY; y < col.PartTop; y++) Put(y, p.EffectivePerimeterMaterial(body));
                    Put(col.PartTop, p.EffectivePerimeterMaterial(highest));
                    FillDown(baseY - 1, p.EffectivePerimeterMaterial(body));
                }
                else if (col.InGate)
                {
                    ClearAbove(baseY);
                    foreach (var b in p.PerimeterBoxes)
                    {
                        if (!b.IsFluidOrAir || b.MinY > 0 || col.SignedEdgeDistCells < b.MinX || col.SignedEdgeDistCells > b.MaxX) continue;
                        Put(baseY, p.EffectiveFoundationMaterial >= 128 ? p.EffectiveFoundationMaterial : p.EffectiveStepMaterial);
                        break;
                    }
                }
            }

            // Helper to apply one RoadCell layer using its own PlannedChain's RoadProfile.
            void ApplyRoadLayer(RoadCell rCell)
            {
                var ownerSlot = rCell.ChainIndex;
                var profile = chains[rCell.ChainIndex].Profile;
                var baseCellY = (int)MathF.Floor(rCell.SurfaceY - 0.001f);
                var frac = rCell.SurfaceY - baseCellY;
                var minSolidDeckY = int.MaxValue;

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
                        return true;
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
                        if (!voxels[colOffset + (wy - minY) * spanX].IsBuilding || registry.IsPlannerOwned(cx, wy, cz)) continue;
                        roofY = wy;
                        break;
                    }
                }

                for (var bi = 0; bi < profile.Boxes.Count; bi++)
                {
                    var box = profile.Boxes[bi];
                    if (!profile.Builds(box, rCell)) continue;
                    if (inExistingOpenWater &&
                        box.Kind is not (RoadBoxKind.Roadway or RoadBoxKind.Water or RoadBoxKind.Carve or RoadBoxKind.Foundation))
                        continue;

                    var yLo = baseCellY + box.MinY;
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
                            if (above.IsBuilding && registry.IsPlannerOwned(cx, cyCheck, cz))
                            {
                                hasExistingCoping = true;
                                break;
                            }
                        }
                        if (!hasExistingCoping && yHi >= minY && yHi <= maxY)
                        {
                            var atTop = voxels[colOffset + (yHi - minY) * spanX];
                            if (atTop.IsBuilding && registry.IsPlannerOwned(cx, yHi, cz) &&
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
                            }
                        }
                    }
                    else
                    {
                        var mat = profile.EffectiveMaterial(box);
                        if (mat == 0) continue;
                        if (yLo < minSolidDeckY) minSolidDeckY = yLo;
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
                                if (!oldSup.IsBuilding || registry.IsPlannerOwned(cx, supY, cz))
                                    colWrites[supY] = (Voxel.Of(mat, 255), ownerSlot);
                            }
                        }

                        if (box.FillToGround)
                        {
                            var embBottom = Math.Max(minY, yLo - RoadGeometry.MaxEmbankmentCells);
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

                    if (box.CarveAbove)
                    {
                        anyCarve = true;
                        var cLo = yHi + 1;
                        var headroom = (profile.HasWater || profile.LevelElevation)
                            ? RoadGeometry.CanalHeadroomCells
                            : RoadGeometry.HeadroomCells;
                        var cHi = yHi + headroom;
                        if (cLo < carveLo) carveLo = cLo;
                        if (cHi > carveHi) carveHi = cHi;
                        // Keep building-conflict bounds to the normal clearance (not 12 m canal sky carving),
                        // because the carve pass already skips individual non-planner building blocks cleanly!
                        var conflictHi = yHi + RoadGeometry.HeadroomCells;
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

                        if (rCell.BridgeVaultDrop > 0)
                        {
                            var vLo = Math.Max(minY, minSolidDeckY - rCell.BridgeVaultDrop);
                            // Keep underside arch vault cleanly above any canal waterline so it never dams the canal!
                            if (overWater) vLo = Math.Max(vLo, waterHi);
                            for (var wy = minSolidDeckY - 1; wy >= vLo; wy--)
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
            if (plotFp.Columns is not null && plotFp.Columns.TryGetValue((cx, cz), out var pCol))
            {
                plotOwnerSlot = -(pCol.PlotIndex + 1);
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
                            colWrites[wy] = (Voxel.Of(padMat, padIsBlock ? (byte)0 : (byte)255), plotOwnerSlot);

                    if (pProf.FillPadToGround)
                    {
                        var embBottom = Math.Max(minY, padLo - RoadGeometry.MaxEmbankmentCells);
                        for (var wy = padLo - 1; wy >= embBottom; wy--)
                        {
                            if (wy > maxY) continue;
                            var old = voxels[colOffset + (wy - minY) * spanX];
                            if (IsSolid(old) || old.IsBuilding) break;
                            colWrites[wy] = (Voxel.Of(foundMat, foundIsBlock ? (byte)0 : (byte)255), plotOwnerSlot);
                            if (wy < checkLo) checkLo = wy;
                        }
                    }

                    if (pProf.CarvePadAbove)
                    {
                        anyCarve = true;
                        var cLo = padHi + 1;
                        var cHi = padHi + PlotGeometry.HeadroomCells(pProf);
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
                            if (wy >= minY && wy <= maxY) colWrites[wy] = (Voxel.Air, plotOwnerSlot);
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
                                colWrites[wy] = (Voxel.Of(mat, isBlock ? (byte)0 : (byte)255), plotOwnerSlot);

                        if (box.FillToGround)
                        {
                            var embBottom = Math.Max(minY, yLo - RoadGeometry.MaxEmbankmentCells);
                            for (var wy = yLo - 1; wy >= embBottom; wy--)
                            {
                                if (wy > maxY || colWrites.ContainsKey(wy)) continue;
                                var old = voxels[colOffset + (wy - minY) * spanX];
                                if (IsSolid(old) || old.IsBuilding) break;
                                colWrites[wy] = (Voxel.Of(mat, isBlock ? (byte)0 : (byte)255), plotOwnerSlot);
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

            if (plotOwnerSlot != int.MinValue && plotFp.Columns!.TryGetValue((cx, cz), out var part))
                ApplyPlotPart(part, plots[part.PlotIndex].Profile, plotOwnerSlot);

            // 2. Apply underpass channel (e.g. canal beneath bridge), snapshotting what it wrote so if the overpass
            // bridge is later restyled or removed, its voxels revert to the canal's air/water instead of pre-canal grass!
            var primaryOwnerSlot = plotOwnerSlot;
            var underOwnerSlot = int.MinValue;
            var isBridgePrimary = false;
            Dictionary<int, byte>? underpassMatByY = null;
            int underCarveLo = int.MaxValue, underCarveHi = int.MinValue;
            if (roadFp.Columns is not null && roadFp.Columns.TryGetValue((cx, cz), out var mCol))
            {
                if (mCol.Underpass is { } under)
                {
                    underOwnerSlot = under.ChainIndex;
                    ApplyRoadLayer(under);
                    if (buildPatches)
                    {
                        underpassMatByY = new Dictionary<int, byte>(colWrites.Count);
                        foreach (var (uy, uEntry) in colWrites)
                            underpassMatByY[uy] = uEntry.Voxel.Material;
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

            if (!anyWork) continue;

            // Preserve hand-built player buildings, while allowing new roads/canals/bridges to cut cleanly through
            // previously City Planner-built sidewalks, curbs, and quay walls (recorded in WorldData).
            // Bridges skip only the building voxels themselves instead of dropping the whole column, so skybridges and
            // roof-to-ground ramps connect onto rooftops and over parapets; the overlap still counts for the warning.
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
                if (!isBridgePrimary) continue;
            }

            var wroteLo = int.MaxValue;
            var wroteHi = int.MinValue;
            foreach (var (wy, entry) in colWrites)
            {
                var target = entry.Voxel;
                var ownerSlot = entry.OwnerSlot;
                var old = voxels[colOffset + (wy - minY) * spanX];
                if (old.IsBuilding && !registry.IsPlannerOwned(cx, wy, cz)) continue;

                var hasRevert = pendingReverts.Remove((cx, wy, cz), out var revPair);
                var patchOld = hasRevert ? revPair.WorldOld : old;
                // When a bridge overpass shares a blueprint with an underpass canal, record the canal's state (e.g. Air)
                // as the bridge's pre-build OldMaterial so restyling/removing the bridge never resurrects pre-canal grass!
                byte recordedOldMat = old.Material;
                if (underpassMatByY is not null && ownerSlot == primaryOwnerSlot)
                {
                    if (underpassMatByY.TryGetValue(wy, out var uMat))
                        recordedOldMat = uMat;
                    else if (wy >= underCarveLo && wy <= underCarveHi)
                        recordedOldMat = 0;
                }

                if (wy < wroteLo) wroteLo = wy;
                if (wy > wroteHi) wroteHi = wy;

                if (target.Material == 0)
                {
                    if (!IsSolid(patchOld)) continue;
                    cellsToCarve++;
                    patches?.Add(new CellPos(cx, wy, cz), Voxel.Air, patchOld);
                    RecordOwnerVoxel(ownerSlot, cx, wy, cz, recordedOldMat, 0, placedWater: false);
                    continue;
                }

                var isBlock = target.Material >= 128;
                if (patchOld.Material == target.Material && (isBlock || patchOld.Fill >= target.Fill))
                {
                    // Even if matching the replaced voxel in place, record ownership for the new network entry!
                    if (hasRevert)
                        RecordOwnerVoxel(ownerSlot, cx, wy, cz, recordedOldMat, target.Material, placedWater: false);
                    continue;
                }

                Tally(target.Material, target.Fill);
                patches?.Add(new CellPos(cx, wy, cz), target, patchOld);
                RecordOwnerVoxel(ownerSlot, cx, wy, cz, recordedOldMat, target.Material, placedWater: false);
            }

            if (builtCols is not null && wroteLo <= wroteHi)
                builtCols[(cx, cz)] = (wroteLo, wroteHi);

            if (waterHi > waterLo && cx > baseMin.X && cx < baseMax.X && cz > baseMin.Z && cz < baseMax.Z)
            {
                var wStart = -1;
                for (var wy = waterLo; wy <= waterHi; wy++)
                {
                    var isWaterCell = wy < waterHi && (!colWrites.TryGetValue(wy, out var written) || written.Voxel.Material == 0);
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
                    var hasRevert = pendingReverts.Remove((cx, wy, cz), out var revPair);
                    var patchOld = hasRevert ? revPair.WorldOld : old;
                    if (!IsSolid(patchOld)) continue;
                    cellsToCarve++;
                    patches?.Add(new CellPos(cx, wy, cz), Voxel.Air, patchOld);
                    // Headroom carved inside an underpass canal's clearance belongs to the canal (NOT the bridge overhead),
                    // so restyling or removing the bridge never resurrects pre-canal grass!
                    var carveOwner = underOwnerSlot != int.MinValue && wy >= underCarveLo && wy <= underCarveHi
                        ? underOwnerSlot
                        : primaryOwnerSlot;
                    if (carveOwner != int.MinValue)
                        RecordOwnerVoxel(carveOwner, cx, wy, cz, old.Material, 0, placedWater: false);
                }
            }
        }

        // Emit any leftover voxels from replaced Network entries that weren't overwritten by the replacement item.
        foreach (var ((rx, ry, rz), (worldOld, revTarget)) in pendingReverts)
        {
            if (rx < baseMin.X || rx > baseMax.X || rz < baseMin.Z || rz > baseMax.Z) continue;
            if (worldOld.Material == revTarget.Material && (revTarget.Material == 0 || revTarget.Material >= 128 || worldOld.Fill == revTarget.Fill))
                continue;
            if (revTarget.Material == 0) cellsToCarve++;
            patches?.Add(new CellPos(rx, ry, rz), revTarget, worldOld);
        }

        var networkCaptures = new List<PlannerRegistry.BuiltItemCapture>();
        if (chainCaptures is not null)
            foreach (var c in chainCaptures)
                if (c.Chain is not null) networkCaptures.Add(c);
        if (plotCaptures is not null)
            foreach (var p in plotCaptures)
                if (p.Plot is not null) networkCaptures.Add(p);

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
            ReplacedEntryIds = replacedIds,
            NetworkCaptures = networkCaptures,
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
