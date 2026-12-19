using System.Diagnostics;
using Kiln;

namespace CityPlanner;

/// <summary>
/// Server-side road planner: evaluates planned road chains against live base voxels, preserves existing player
/// buildings, calculates exact material costs and counts available stock across bag, base Magic chests, and (when
/// configured) other bases' Magic chests. Tick thread.
/// </summary>
internal sealed class RoadPlanner(
    MaterialCatalog catalog,
    Func<PlannerServerConfig> serverConfig,
    Scheduler scheduler,
    Logger log)
{
    private const int TileCells = 64;
    private const int MaxHeightCells = 192;
    private const double SliceMs = 4.0;
    private const int MaxFootprintColumns = 32_768;

    public async Task<RoadPreviewResult> PreviewAsync(Player player, RoadPreviewRequest req)
    {
        if (!Build.Available || Build.Grid is not { } grid)
            return Fail(req, "World building data is unavailable.");

        if (player.Position is not { } pos)
            return Fail(req, "Could not read your position.");

        var baseZone = FindBase(pos);
        if (baseZone is null)
            return Fail(req, "Stand inside a Flame Altar base to plan roads.");

        var creative = Creative.IsOn(player.Entity);
        var refusal = Refusal(player.Entity, pos);
        if (refusal is not null)
            return Fail(req, refusal, creative);

        if (req.MaterialId == 0)
            return Fail(req, "Pick a road material first.", creative);

        var itemId = catalog.ItemIdFor(req.MaterialId);
        if (!creative && itemId == 0)
            return Fail(req, "That material cannot be placed in survival mode.", creative);

        if (!RoadGeometry.TryBounds(req.Chains, req.WidthMetres, out var minX, out var maxX, out var minZ, out var maxZ))
            return Empty(req, creative, itemId);

        minX = Math.Clamp(minX, 0, grid.CellsX - 1);
        maxX = Math.Clamp(maxX, minX, grid.CellsX - 1);
        minZ = Math.Clamp(minZ, 0, grid.CellsZ - 1);
        maxZ = Math.Clamp(maxZ, minZ, grid.CellsZ - 1);

        var spanX = maxX - minX + 1;
        var spanZ = maxZ - minZ + 1;
        if (spanX > 360 || spanZ > 360)
            return Fail(req, "Planned road spans too large an area for a single preview.", creative);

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

        var whole = new CellBox(minX, minY, minZ, spanX, sizeY, spanZ);
        if (!Build.IsLoaded(whole))
        {
            var loaded = await Build.Load(whole, TimeSpan.FromSeconds(5));
            if (!loaded)
                return Fail(req, "Base terrain is still loading. Try again in a moment.", creative);
        }

        // Read the enclosing region in sliced tiles so we can both sample exact ground heights and diff every road cell.
        var voxels = new Voxel[spanX * sizeY * spanZ];
        var surfaceY = new float[spanX * spanZ];
        Array.Fill(surfaceY, float.NaN);

        var sw = Stopwatch.StartNew();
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
                        return Fail(req, "Player left.", creative);
                    slice.Restart();
                }

                var tileBox = new CellBox(minX + tx, minY, minZ + tz, tileW, sizeY, tileD);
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
                            if (!v.IsBuilding && float.IsNaN(topTerrain))
                            {
                                topTerrain = h;
                                // We still need the rest of the column copied for embankment/carve checks, so don't break.
                            }
                        }
                        // Prefer natural terrain top for grading (so starting next to a roof doesn't pull road up to roof height).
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

        var footprint = RoadGeometry.Rasterize(req.Chains, req.WidthMetres, req.HugTerrain, SampleSurface);
        if (footprint.Columns.Count == 0)
            return Empty(req, creative, itemId);
        if (footprint.Columns.Count > MaxFootprintColumns)
            return Fail(req, "Planned road is too large for a single build.", creative);

        var isBlock = req.MaterialId >= 128;
        var cellsToPlace = 0;
        var cellsToCarve = 0;
        var buildingConflicts = 0;
        var outsideBase = 0;
        long totalTerrainFill = 0;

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

            // Determine top cell and sub-cell fill for the road surface.
            var surfaceCellY = (int)MathF.Floor(targetTopY - 0.001f);
            var frac = targetTopY - surfaceCellY;
            var surfaceFill = isBlock ? (byte)0 : (byte)Math.Clamp((int)MathF.Round(frac * 255f), 64, 255);

            var colOffset = lz * sizeY * spanX + lx;
            var hasBuildingConflict = false;

            // Check vertical envelope [surfaceCellY - 1 .. surfaceCellY + HeadroomCells] for existing buildings.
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

            // 1. Place top road surface cell (and 1 solid support cell directly below for terrain roads).
            var minDeckY = isBlock ? surfaceCellY : surfaceCellY - 1;
            var embankmentBottom = Math.Max(minY, surfaceCellY - RoadGeometry.MaxEmbankmentCells);

            for (var wy = surfaceCellY; wy >= embankmentBottom; wy--)
            {
                if (wy < minY || wy > maxY) continue;
                var old = voxels[colOffset + (wy - minY) * spanX];
                var mustPlace = wy >= minDeckY;
                if (!mustPlace && IsSolid(old))
                    break; // Reached existing solid ground beneath embankment.
                if (old.IsBuilding)
                    break;

                var targetFill = wy == surfaceCellY ? surfaceFill : (isBlock ? (byte)0 : (byte)255);
                if (old.Material == req.MaterialId && (isBlock || old.Fill >= targetFill))
                    continue;

                cellsToPlace++;
                if (!isBlock)
                    totalTerrainFill += targetFill;
            }

            // 2. Carve terrain headroom above the road surface (preserving buildings).
            var carveHi = Math.Min(maxY, surfaceCellY + RoadGeometry.HeadroomCells);
            for (var wy = surfaceCellY + 1; wy <= carveHi; wy++)
            {
                if (wy < minY || wy > maxY) continue;
                var old = voxels[colOffset + (wy - minY) * spanX];
                if (old.IsBuilding || !IsSolid(old)) continue;
                cellsToCarve++;
            }
        }

        var itemsNeeded = 0;
        if (!creative && cellsToPlace > 0)
        {
            itemsNeeded = isBlock
                ? cellsToPlace
                : (int)Math.Max(1, (totalTerrainFill + 255L * RoadGeometry.TerrainCellsPerItem - 1) / (255L * RoadGeometry.TerrainCellsPerItem));
        }

        var (inBag, inBase, inOther) = !creative && itemId != 0
            ? CountStock(player.Entity, pos, new ItemId(itemId))
            : (0, 0, 0);

        sw.Stop();
        log.Info($"player {player.Entity.Value}: road preview {footprint.Columns.Count} cols, {footprint.TotalLengthMetres:0.#} m, " +
                 $"max slope {footprint.MaxSlopePercent:0.#}%, place {cellsToPlace}, carve {cellsToCarve}, " +
                 $"buildings {buildingConflicts}, need {itemsNeeded} (have {inBag}/{inBase}/{inOther}) in {sw.Elapsed.TotalMilliseconds:0.0} ms");

        return new RoadPreviewResult(
            req.Seq, true, "", creative, req.MaterialId, itemId,
            footprint.Columns.Count, cellsToPlace, cellsToCarve, buildingConflicts, outsideBase,
            itemsNeeded, inBag, inBase, inOther,
            footprint.TotalLengthMetres, footprint.MaxSlopePercent);
    }

    private (int InBag, int InBaseChests, int InOtherBases) CountStock(EntityId player, WorldPosition at, ItemId item)
    {
        var inBag = Held(player, item);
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
                    inBase += Held(chest, item);
        }

        if (serverConfig().OtherBases)
        {
            foreach (var b in Bases.All)
            {
                if (here is { } x && b.Id.Equals(x)) continue;
                if (Bases.MayBuildAvailable && who is not null && !Bases.MayBuild(who, b).Allowed) continue;
                foreach (var chest in Bases.Storage(b.Id))
                    if (World.Position(chest) is not { } where || !Gameplay.IsDenied(player, where, GameplayActions.Interact, out _))
                        inOther += Held(chest, item);
            }
        }

        return (inBag, inBase, inOther);
    }

    private static int Held(EntityId owner, ItemId item) =>
        Items.Read(owner)?.Slots.Where(s => s.Item == item).Sum(s => s.Count) ?? 0;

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

    private static RoadPreviewResult Empty(RoadPreviewRequest req, bool creative, uint itemId) =>
        new(req.Seq, true, "", creative, req.MaterialId, itemId, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0f, 0f);

    private static RoadPreviewResult Fail(RoadPreviewRequest req, string message, bool creative = false) =>
        new(req.Seq, false, message, creative, req.MaterialId, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0f, 0f);
}
