using Kiln;

namespace CityPlanner;

// Every message is read back field by field with limits. Both sides register them in the same order in
// CityPlannerMod.OnLoad; raise the channel version whenever a field changes.

/// <summary>Server to player, when it changes: held item, Planner Hammer id, creative state, and session undo count.</summary>
/// <param name="Pinned">The server counts for the shopping list without the hammer in hand too.</param>
public sealed record PlannerState(uint Held, uint PlannerHammerId, bool Creative, int UndoCount, bool Pinned = false) : INetMessage<PlannerState>
{
    public void Encode(NetWriter w) => w.UInt32(Held).UInt32(PlannerHammerId).Bool(Creative).Int32(UndoCount).Bool(Pinned);
    public static PlannerState Decode(ref NetReader r) => new(r.UInt32(), r.UInt32(), r.Bool(), r.Int32(), r.Bool());
}

/// <summary>Player to server, when it isn't what the server's <see cref="PlannerState"/> says: whether the shopping list stays on the screen without the hammer.</summary>
public sealed record ShoppingPin(bool Pinned) : INetMessage<ShoppingPin>
{
    public void Encode(NetWriter w) => w.Bool(Pinned);
    public static ShoppingPin Decode(ref NetReader r) => new(r.Bool());
}

/// <summary>One selectable road material (terrain road block or building block).</summary>
public readonly record struct RoadMaterial(byte MaterialId, uint ItemId, bool IsBuilding, bool IsRoadTerrain);

/// <summary>Server to player: the road materials the game has (terrain roads and building blocks).</summary>
public sealed record MaterialList(List<RoadMaterial> Items) : INetMessage<MaterialList>
{
    private const int MaxItems = 512;

    public void Encode(NetWriter w)
    {
        var count = Math.Min(Items.Count, MaxItems);
        w.UInt16((ushort)count);
        for (var i = 0; i < count; i++)
        {
            var m = Items[i];
            byte flags = (byte)((m.IsBuilding ? 1 : 0) | (m.IsRoadTerrain ? 2 : 0));
            w.Byte(m.MaterialId).UInt32(m.ItemId).Byte(flags);
        }
    }

    public static MaterialList Decode(ref NetReader r)
    {
        var count = Math.Min((int)r.UInt16(), MaxItems);
        var list = new List<RoadMaterial>(count);
        for (var i = 0; i < count; i++)
        {
            var mat = r.Byte();
            var item = r.UInt32();
            var flags = r.Byte();
            list.Add(new RoadMaterial(mat, item, (flags & 1) != 0, (flags & 2) != 0));
        }
        return new MaterialList(list);
    }
}

/// <summary>Server to player: road/block material ids whose crafting recipes the player has learned.</summary>
public sealed record LearnedMaterials(List<byte> MaterialIds) : INetMessage<LearnedMaterials>
{
    private const int MaxItems = 256;

    public void Encode(NetWriter w)
    {
        var count = Math.Min(MaterialIds.Count, MaxItems);
        w.UInt16((ushort)count);
        for (var i = 0; i < count; i++)
            w.Byte(MaterialIds[i]);
    }

    public static LearnedMaterials Decode(ref NetReader r)
    {
        var count = Math.Min((int)r.UInt16(), MaxItems);
        var list = new List<byte>(count);
        for (var i = 0; i < count; i++)
            list.Add(r.Byte());
        return new LearnedMaterials(list);
    }
}

/// <summary>Player to server: scan the Flame Altar base I stand in and send a topographic map snapshot.</summary>
public sealed record MapRequest(uint Seq) : INetMessage<MapRequest>
{
    public void Encode(NetWriter w) => w.UInt32(Seq);
    public static MapRequest Decode(ref NetReader r) => new(r.UInt32());
}

/// <summary>Category of a point-of-interest marker located inside the scanned base.</summary>
public enum MapMarkerKind : byte
{
    Tree = 0,
    Sapling = 1,
    Altar = 2,
    Station = 3,
    Storage = 4,
    Bed = 5,
    Crop = 6,
    Obstacle = 7,
}

/// <summary>One surface marker (tree trunk, Flame Altar, workstation, chest, bed, crop, or boulder/ruin) inside the base.</summary>
public readonly record struct MapMarker(int CellX, int CellZ, MapMarkerKind Kind, string Name)
{
    public bool IsTree => Kind is MapMarkerKind.Tree or MapMarkerKind.Sapling;
    public bool IsLandmark => Kind is MapMarkerKind.Altar or MapMarkerKind.Station or MapMarkerKind.Storage or MapMarkerKind.Bed;
}

/// <summary>
/// Server to player: top-down topographic scan of the player's current Flame Altar base.
/// <see cref="CompressedColumns"/> is Deflate-compressed: Width * Depth records of 4 bytes each
/// (ushort HeightQ in 0.125 m steps above MinY, byte Material, byte Flags). <see cref="CompressedFills"/> has a byte for each
/// column: how full its highest cell is, for heights finer than those steps.
/// </summary>
public sealed record MapSnapshot(
    uint Seq,
    bool Ok,
    string Message,
    string BaseName,
    int OriginCellX,
    int OriginCellY,
    int OriginCellZ,
    int Width,
    int Depth,
    int BaseMinCellX,
    int BaseMaxCellX,
    int BaseMinCellZ,
    int BaseMaxCellZ,
    int PlayerCellX,
    int PlayerCellY,
    int PlayerCellZ,
    double GridOriginX,
    double GridOriginY,
    double GridOriginZ,
    float CellSize,
    byte[] CompressedColumns,
    List<MapMarker> Markers,
    byte[]? CompressedFills = null) : INetMessage<MapSnapshot>
{
    private const int MaxPayloadBytes = 400 * 1024;
    private const int MaxMarkers = 2048;

    public void Encode(NetWriter w)
    {
        w.UInt32(Seq)
         .Bool(Ok)
         .Text(Message, Names.MaxTextSent)
         .Text(BaseName, Names.MaxStyleSent)
         .Int32(OriginCellX)
         .Int32(OriginCellY)
         .Int32(OriginCellZ)
         .Int32(Width)
         .Int32(Depth)
         .Int32(BaseMinCellX)
         .Int32(BaseMaxCellX)
         .Int32(BaseMinCellZ)
         .Int32(BaseMaxCellZ)
         .Int32(PlayerCellX)
         .Int32(PlayerCellY)
         .Int32(PlayerCellZ)
         .Double(GridOriginX)
         .Double(GridOriginY)
         .Double(GridOriginZ)
         .Single(CellSize)
         .Bytes(CompressedColumns);

        var count = Math.Min(Markers.Count, MaxMarkers);
        w.UInt16((ushort)count);
        for (var i = 0; i < count; i++)
        {
            var m = Markers[i];
            w.Int32(m.CellX).Int32(m.CellZ).Byte((byte)m.Kind).Text(m.Name, Names.MaxPartSent);
        }
        w.Bytes(CompressedFills ?? []);
    }

    public static MapSnapshot Decode(ref NetReader r)
    {
        var seq = r.UInt32();
        var ok = r.Bool();
        var msg = r.String(Names.MaxTextSent);
        var baseName = r.String(Names.MaxStyleSent);
        var ox = r.Int32();
        var oy = r.Int32();
        var oz = r.Int32();
        var w = r.Int32();
        var d = r.Int32();
        var bMinX = r.Int32();
        var bMaxX = r.Int32();
        var bMinZ = r.Int32();
        var bMaxZ = r.Int32();
        var px = r.Int32();
        var py = r.Int32();
        var pz = r.Int32();
        var gox = r.Double();
        var goy = r.Double();
        var goz = r.Double();
        var cellSize = r.Single();
        if (!(cellSize > 0.05f && cellSize <= 4f)) cellSize = 0.5f;
        var cols = r.Bytes(MaxPayloadBytes);

        var markerCount = Math.Min((int)r.UInt16(), MaxMarkers);
        var markers = new List<MapMarker>(markerCount);
        for (var i = 0; i < markerCount; i++)
        {
            var cx = r.Int32();
            var cz = r.Int32();
            var kind = (MapMarkerKind)Math.Clamp((int)r.Byte(), 0, (int)MapMarkerKind.Obstacle);
            var name = r.String(Names.MaxPartSent);
            markers.Add(new MapMarker(cx, cz, kind, name));
        }

        return new MapSnapshot(seq, ok, msg, baseName, ox, oy, oz, w, d, bMinX, bMaxX, bMinZ, bMaxZ, px, py, pz, gox, goy, goz, cellSize, cols, markers, r.Bytes(MaxPayloadBytes));
    }
}

/// <summary>One world-cell waypoint on a planned road chain.</summary>
public readonly record struct RoadPoint(int CellX, int CellZ);

internal static class RoadWire
{
    public const int MaxChains = 32;
    public const int MaxPointsPerChain = 64;

    public static void WriteProfile(NetWriter w, RoadProfile p)
    {
        w.Byte(p.FallbackMaterial);
        byte profileFlags = (byte)((p.LevelElevation ? 1 : 0) | (p.SealEnds ? 2 : 0) | (p.Bridge is not null ? 4 : 0));
        w.Byte(profileFlags);
        if (p.Bridge is { } br)
        {
            var c = br.Clamped();
            w.Int32(c.DeckClearanceCells)
             .Int32(c.ArchRiseCells)
             .Int32(c.PierSpacingCells)
             .Int32(c.PierWidthCells)
             .Byte(c.PierMaterialId)
             .Bool(c.VaultedUnderside);
        }
        var count = Math.Min(p.Boxes.Count, RoadProfile.MaxBoxes);
        w.Byte((byte)count);
        for (var i = 0; i < count; i++)
        {
            var b = p.Boxes[i].Clamped();
            byte flags = (byte)((b.Mirror ? 1 : 0) | (b.FillToGround ? 2 : 0) | (b.CarveAbove ? 4 : 0) | ((int)b.Run << 3));
            w.Text(b.Name, Names.MaxPartSent)
             .Byte((byte)b.Kind)
             .Int32(b.MinX)
             .Int32(b.MaxX)
             .Int32(b.MinY)
             .Int32(b.MaxY)
             .Byte(b.MaterialId)
             .Byte(flags);
            if (b.Run != PartRun.Solid) w.Byte((byte)b.EveryCells).Byte((byte)b.PostCells);
        }
    }

    public static RoadProfile ReadProfile(ref NetReader r)
    {
        var fallback = r.Byte();
        var profileFlags = r.Byte();
        var levelElev = (profileFlags & 1) != 0;
        var sealEnds = (profileFlags & 2) != 0;
        BridgeSpec? bridge = null;
        if ((profileFlags & 4) != 0)
        {
            bridge = new BridgeSpec(
                r.Int32(),
                r.Int32(),
                r.Int32(),
                r.Int32(),
                r.Byte(),
                r.Bool()).Clamped();
        }
        var count = Math.Min((int)r.Byte(), RoadProfile.MaxBoxes);
        var boxes = new List<CrossSectionBox>(count);
        for (var i = 0; i < count; i++)
        {
            var name = r.String(Names.MaxPartSent);
            var kind = (RoadBoxKind)Math.Clamp((int)r.Byte(), 0, (int)RoadBoxKind.Carve);
            var minX = r.Int32();
            var maxX = r.Int32();
            var minY = r.Int32();
            var maxY = r.Int32();
            var mat = r.Byte();
            var flags = r.Byte();
            var run = (PartRun)((flags >> 3) & 3);
            boxes.Add(new CrossSectionBox(
                name, kind, minX, maxX, minY, maxY, mat,
                (flags & 1) != 0,
                (flags & 2) != 0,
                (flags & 4) != 0)
            {
                Run = run, EveryCells = run != PartRun.Solid ? r.Byte() : 8, PostCells = run != PartRun.Solid ? r.Byte() : 2,
            }.Clamped());
        }
        return new RoadProfile(fallback, boxes, levelElev, sealEnds, bridge);
    }
}

/// <summary>Per-material stock & crafting breakdown for a multi-material road preview.</summary>
public readonly record struct MaterialCostLine(
    byte MaterialId,
    uint ItemId,
    int ItemsNeeded,
    int ItemsInBag,
    int ItemsInBaseChests,
    int ItemsInOtherBases,
    bool CanCraftMissing,
    int CraftOutputCount,
    string CraftSummary)
{
    public int Have => ItemsInBag + ItemsInBaseChests + ItemsInOtherBases;
    public bool Enough => Have >= ItemsNeeded;
    public bool Affordable => Enough || CanCraftMissing;
}

/// <summary>Server to player: exact voxel, per-material cost, and on-the-spot crafting preview for the current road plan.</summary>
public sealed record RoadPreviewResult(
    uint Seq,
    bool Ok,
    string Message,
    bool Creative,
    int FootprintColumns,
    int CellsToPlace,
    int CellsToCarve,
    int WaterCellsToFill,
    int BuildingConflicts,
    int OutsideBaseColumns,
    float TotalLengthMetres,
    float MaxSlopePercent,
    bool AllAffordable,
    bool AnyNeedsCraft,
    string WaterWarning,
    List<MaterialCostLine> Materials,
    PlanStage? Stage = null,
    List<(int X, int Z)>? InTheWay = null) : INetMessage<RoadPreviewResult>
{
    private const int MaxCostLines = 64;
    public const int MaxInTheWay = 600;

    public void Encode(NetWriter w)
    {
        w.UInt32(Seq)
         .Bool(Ok)
         .Text(Message, Names.MaxTextSent)
         .Bool(Creative)
         .Int32(FootprintColumns)
         .Int32(CellsToPlace)
         .Int32(CellsToCarve)
         .Int32(WaterCellsToFill)
         .Int32(BuildingConflicts)
         .Int32(OutsideBaseColumns)
         .Single(TotalLengthMetres)
         .Single(MaxSlopePercent)
         .Bool(AllAffordable)
         .Bool(AnyNeedsCraft)
         .Text(WaterWarning, Names.MaxTextSent);

        var count = Math.Min(Materials.Count, MaxCostLines);
        w.UInt16((ushort)count);
        for (var i = 0; i < count; i++)
        {
            var m = Materials[i];
            w.Byte(m.MaterialId)
             .UInt32(m.ItemId)
             .Int32(m.ItemsNeeded)
             .Int32(m.ItemsInBag)
             .Int32(m.ItemsInBaseChests)
             .Int32(m.ItemsInOtherBases)
             .Bool(m.CanCraftMissing)
             .Int32(m.CraftOutputCount)
             .Text(m.CraftSummary, Names.MaxTextSent);
        }
        w.Bool(Stage is not null);
        Stage?.Write(w);
        var there = Math.Min(InTheWay?.Count ?? 0, MaxInTheWay);
        w.UInt16((ushort)there);
        for (var i = 0; i < there; i++) w.Int32(InTheWay![i].X).Int32(InTheWay[i].Z);
    }

    public static RoadPreviewResult Decode(ref NetReader r)
    {
        var seq = r.UInt32();
        var ok = r.Bool();
        var msg = r.String(Names.MaxTextSent);
        var creative = r.Bool();
        var fp = r.Int32();
        var place = r.Int32();
        var carve = r.Int32();
        var water = r.Int32();
        var bldg = r.Int32();
        var outside = r.Int32();
        var len = r.Single();
        var slope = r.Single();
        var afford = r.Bool();
        var craft = r.Bool();
        var waterWarn = r.String(Names.MaxTextSent);
        var count = Math.Min((int)r.UInt16(), MaxCostLines);
        var mats = new List<MaterialCostLine>(count);
        for (var i = 0; i < count; i++)
        {
            mats.Add(new MaterialCostLine(
                r.Byte(),
                r.UInt32(),
                r.Int32(),
                r.Int32(),
                r.Int32(),
                r.Int32(),
                r.Bool(),
                r.Int32(),
                r.String(Names.MaxTextSent)));
        }
        var stage = r.Bool() ? PlanStage.Read(ref r) : null;
        var there = new List<(int X, int Z)>();
        for (var left = Math.Min((int)r.UInt16(), MaxInTheWay); left > 0; left--) there.Add((r.Int32(), r.Int32()));
        return new RoadPreviewResult(seq, ok, msg, creative, fp, place, carve, water, bldg, outside, len, slope, afford, craft, waterWarn, mats, stage, there);
    }
}

/// <summary>The part of a plan that there are materials for, while they don't reach for all of it.</summary>
/// <param name="Metres">How much of the roads, canals and bridges it is, of <paramref name="OfMetres"/> that aren't built yet.</param>
/// <param name="Plots">How many plots it has, of <paramref name="OfPlots"/> that aren't built yet.</param>
/// <param name="Reaches">How far each of the plan's roads, canals and bridges is built then, as <see cref="PlannedChain.Reach"/> has it.</param>
public sealed record PlanStage(float Metres, float OfMetres, int Plots, int OfPlots, List<int> Reaches)
{
    /// <summary>"40 of 120 m", "1 of 3 plots", or both.</summary>
    public string InWords()
    {
        var length = Metres > 0 ? $"{MathF.Floor(Metres):0} of {MathF.Ceiling(OfMetres):0} m" : "";
        if (Plots == 0) return length;
        var plots = OfPlots == 1 ? "1 plot" : $"{Plots} of {OfPlots} plots";
        return length.Length > 0 ? $"{length} and {plots}" : plots;
    }

    internal void Write(NetWriter w)
    {
        w.Single(Metres).Single(OfMetres).Int32(Plots).Int32(OfPlots);
        var count = Math.Min(Reaches.Count, RoadWire.MaxChains);
        w.UInt16((ushort)count);
        for (var i = 0; i < count; i++) w.Int32(Reaches[i]);
    }

    internal static PlanStage Read(ref NetReader r)
    {
        float metres = r.Single(), of = r.Single();
        int plots = r.Int32(), ofPlots = r.Int32();
        var count = Math.Min((int)r.UInt16(), RoadWire.MaxChains);
        var reaches = new List<int>(count);
        for (var i = 0; i < count; i++) reaches.Add(r.Int32());
        return new PlanStage(metres, of, plots, ofPlots, reaches);
    }
}

/// <summary>A plan on its way to a player.</summary>
public sealed record PlannedItems(List<PlannedChain> Chains, List<PlannedPlot> Plots)
{
    internal static void Write(NetWriter w, PlannedItems? items)
    {
        w.Bool(items is not null);
        if (items is null) return;
        BlueprintWire.WritePlannedChains(w, items.Chains);
        BlueprintWire.WritePlannedPlots(w, items.Plots);
    }

    internal static PlannedItems? Read(ref NetReader r) =>
        r.Bool() ? new PlannedItems(BlueprintWire.ReadPlannedChains(ref r), BlueprintWire.ReadPlannedPlots(ref r)) : null;
}

/// <summary>Server to player: outcome of a road build.</summary>
/// <param name="Rest">What is still planned, if only a part was built: with what is built of it, unless that is done with.</param>
public sealed record RoadBuildResult(
    uint Seq,
    bool Ok,
    string Message,
    int CellsPlaced,
    int CellsCarved,
    int ItemsSpent,
    int UndoCount,
    PlannedItems? Rest = null) : INetMessage<RoadBuildResult>
{
    public void Encode(NetWriter w)
    {
        w.UInt32(Seq).Bool(Ok).Text(Message, Names.MaxTextSent).Int32(CellsPlaced).Int32(CellsCarved).Int32(ItemsSpent).Int32(UndoCount);
        PlannedItems.Write(w, Rest);
    }

    public static RoadBuildResult Decode(ref NetReader r) =>
        new(r.UInt32(), r.Bool(), r.String(Names.MaxTextSent), r.Int32(), r.Int32(), r.Int32(), r.Int32(), PlannedItems.Read(ref r));
}

/// <summary>Player to server: the heights the ground should have. With <paramref name="Build"/> it's built, without only worked out.</summary>
/// <param name="OriginY">The lowest cell of the map it was planned on.</param>
/// <param name="CompressedHeights">Width * Depth ushorts: 0 where nothing changes, else 1 and the height above OriginY in 1/64 cells.</param>
public sealed record TerrainRequest(
    uint Seq, bool Build, bool GiveBackToChests, int OriginX, int OriginY, int OriginZ, int Width, int Depth, byte[] CompressedHeights) : INetMessage<TerrainRequest>
{
    private const int MaxSpanCells = 320; // as the scanned map
    private const float Steps = 64;

    /// <summary>The part of a plan that changes something. Null when nothing does.</summary>
    internal static TerrainRequest? Of(TerrainPlan plan, uint seq, bool build, bool giveBackToChests)
    {
        if (plan.ChangedBounds() is not var (x0, z0, x1, z1)) return null;
        int width = x1 - x0 + 1, depth = z1 - z0 + 1;
        var raw = new byte[width * depth * 2];
        for (var z = 0; z < depth; z++)
            for (var x = 0; x < width; x++)
            {
                var i = (z0 + z) * plan.Width + x0 + x;
                if (!plan.IsChanged(i)) continue;
                var q = (ushort)Math.Clamp(1 + MathF.Round((plan.Now[i] - plan.OriginY) * Steps), 1, ushort.MaxValue);
                BitConverter.TryWriteBytes(raw.AsSpan((z * width + x) * 2), q);
            }
        return new(seq, build, giveBackToChests, plan.OriginX + x0, plan.OriginY, plan.OriginZ + z0, width, depth, BaseScanner.Compress(raw));
    }

    /// <summary>Nothing is planned any more, so the server keeps nothing either.</summary>
    internal static TerrainRequest Nothing(uint seq) => new(seq, false, false, 0, 0, 0, 0, 0, []);

    internal bool IsNothing => Width == 0;

    /// <summary>The height of each column in world cells, null where nothing changes. Empty when it can't be read.</summary>
    internal float?[] Heights()
    {
        if (Width is < 1 or > MaxSpanCells || Depth is < 1 or > MaxSpanCells) return [];
        byte[] raw;
        try
        {
            raw = BaseScanner.Decompress(CompressedHeights, Width * Depth * 2);
        }
        catch (InvalidDataException)
        {
            return [];
        }
        var heights = new float?[Width * Depth];
        for (var i = 0; i < heights.Length; i++)
            if (BitConverter.ToUInt16(raw, i * 2) is not 0 and var q) heights[i] = OriginY + (q - 1) / Steps;
        return heights;
    }

    public void Encode(NetWriter w) =>
        w.UInt32(Seq).Bool(Build).Bool(GiveBackToChests).Int32(OriginX).Int32(OriginY).Int32(OriginZ).UInt16((ushort)Width).UInt16((ushort)Depth).Bytes(CompressedHeights);

    public static TerrainRequest Decode(ref NetReader r) =>
        new(r.UInt32(), r.Bool(), r.Bool(), r.Int32(), r.Int32(), r.Int32(), r.UInt16(), r.UInt16(), r.Bytes(400 * 1024));
}

/// <summary>Player to server: undo the player's most recent build and refund paid materials.</summary>
public sealed record RoadUndoRequest(uint Seq, bool GiveBackToChests) : INetMessage<RoadUndoRequest>
{
    public void Encode(NetWriter w) => w.UInt32(Seq).Bool(GiveBackToChests);
    public static RoadUndoRequest Decode(ref NetReader r) => new(r.UInt32(), r.Bool());
}

/// <summary>Server to player: outcome of a road/canal/plot undo.</summary>
/// <param name="Plan">The plan as it was before, if a part of it was undone.</param>
/// <param name="GoesOn">The build before that one was a part of the same plan.</param>
public sealed record RoadUndoResult(uint Seq, bool Ok, string Message, int UndoCount, PlannedItems? Plan = null, bool GoesOn = false) : INetMessage<RoadUndoResult>
{
    /// <summary>For the server only: the plan, when the player isn't in its base.</summary>
    internal UndonePlan? Elsewhere { get; init; }

    public void Encode(NetWriter w)
    {
        w.UInt32(Seq).Bool(Ok).Text(Message, Names.MaxTextSent).Int32(UndoCount);
        PlannedItems.Write(w, Plan);
        w.Bool(GoesOn);
    }

    public static RoadUndoResult Decode(ref NetReader r) => new(r.UInt32(), r.Bool(), r.String(Names.MaxTextSent), r.Int32(), PlannedItems.Read(ref r), r.Bool());
}

/// <summary>A plan whose last part was undone from outside its base.</summary>
/// <param name="At">A place in its base.</param>
/// <param name="Paid">What that part had taken, which the plan needs again.</param>
internal sealed record UndonePlan(PlannedItems Plan, WorldPosition At, List<(uint Item, int Count)> Paid);

internal static class PlotWire
{
    public const int MaxPlots = 24;
    public const int MaxPointsPerPlot = 32;

    public static void WriteProfile(NetWriter w, PlotProfile p)
    {
        const int hasPond = 32, hasLayout = 64, hasWalk = 128;
        byte flags = (byte)((p.FillPadToGround ? 1 : 0) | (p.CarvePadAbove ? 2 : 0) | (p.Posts ? 4 : 0) | (p.StepsInside ? 8 : 0) | (p.Straight ? 16 : 0) |
            (p.Pond is null ? 0 : hasPond) | (p.Layout is null ? 0 : hasLayout) | (p.Walk is null ? 0 : hasWalk));
        w.Byte(p.FallbackMaterial)
         .Byte(p.PadMaterial)
         .Byte(p.PadFoundationMaterial)
         .Byte((byte)Math.Clamp(p.PadThicknessCells, 1, 4))
         .Byte(flags)
         .Int32(Math.Clamp(p.ElevationOffsetCells, PlotProfile.MinOffsetCells, PlotProfile.MaxOffsetCells))
         .Int32(Math.Clamp(p.GateWidthCells, 0, PlotProfile.MaxGateCells))
         .Byte((byte)p.Steps)
         .Byte(p.StepMaterial)
         .Byte((byte)(p.ShoreCells - PlotProfile.NoPond))
         .Byte((byte)(p.WaterDownCells - PlotProfile.MinWaterCells))
         .Byte((byte)Math.Clamp(p.Uneven, 0, PlotProfile.MostUneven))
         .Byte((byte)(p.RoomCells - PlotProfile.NoRoom))
         .Byte((byte)Math.Clamp(p.FoundationCells, 0, PlotProfile.MaxFoundationCells))
         .Text(p.Interior, Names.MaxStyleSent);

        var count = Math.Min(p.PerimeterBoxes.Count, PlotProfile.MaxPerimeterBoxes);
        w.Byte((byte)count);
        for (var i = 0; i < count; i++)
        {
            var b = p.PerimeterBoxes[i].Clamped();
            byte bf = (byte)((b.FillToGround ? 2 : 0) | (b.CarveAbove ? 4 : 0));
            w.Text(b.Name, Names.MaxPartSent)
             .Byte((byte)b.Kind)
             .Int32(b.MinX)
             .Int32(b.MaxX)
             .Int32(b.MinY)
             .Int32(b.MaxY)
             .Byte(b.MaterialId)
             .Byte(bf);
        }
        if (p.Pond is { } pond) WriteProfile(w, pond);
        if (p.Layout is { } layout) w.Text(layout.Format(), InteriorLayout.MaxLength);
        if (p.Walk is { } walk) w.Text(walk.Format(), CoveredWalk.MaxLength);
    }

    /// <param name="isInside">It is the pond of another plot, and can't have one in it.</param>
    public static PlotProfile ReadProfile(ref NetReader r, bool isInside = false)
    {
        var fallback = r.Byte();
        var padMat = r.Byte();
        var foundMat = r.Byte();
        var padThick = Math.Clamp((int)r.Byte(), 1, 4);
        var flags = r.Byte();
        var elevOff = Math.Clamp(r.Int32(), PlotProfile.MinOffsetCells, PlotProfile.MaxOffsetCells);
        var gateW = Math.Clamp(r.Int32(), 0, PlotProfile.MaxGateCells);
        var steps = (GateSteps)Math.Min(r.Byte(), (byte)GateSteps.Ramp);
        var stepMat = r.Byte();
        var shore = r.Byte() + PlotProfile.NoPond;
        var down = r.Byte() + PlotProfile.MinWaterCells;
        var uneven = (int)r.Byte();
        var room = r.Byte() + PlotProfile.NoRoom;
        var under = (int)r.Byte();
        var interior = r.String(Names.MaxStyleSent);
        var count = Math.Min((int)r.Byte(), PlotProfile.MaxPerimeterBoxes);
        var boxes = new List<CrossSectionBox>(count);
        for (var i = 0; i < count; i++)
        {
            var name = r.String(Names.MaxPartSent);
            var kind = (RoadBoxKind)Math.Clamp((int)r.Byte(), 0, (int)RoadBoxKind.Carve);
            var minX = r.Int32();
            var maxX = r.Int32();
            var minY = r.Int32();
            var maxY = r.Int32();
            var mat = r.Byte();
            var bf = r.Byte();
            boxes.Add(new CrossSectionBox(
                name, kind, minX, maxX, minY, maxY, mat,
                Mirror: false,
                FillToGround: (bf & 2) != 0,
                CarveAbove: (bf & 4) != 0).Clamped());
        }
        var pond = (flags & 32) != 0 && !isInside ? ReadProfile(ref r, isInside: true) : null;
        return new PlotProfile(fallback, padMat, foundMat, padThick, (flags & 1) != 0, (flags & 2) != 0, elevOff, gateW, boxes, steps, stepMat, (flags & 4) != 0, (flags & 8) != 0, shore, down, uneven, (flags & 16) != 0,
            interior, pond, room, (flags & 64) != 0 ? InteriorLayout.Parse(r.String(InteriorLayout.MaxLength)) : null,
            (flags & 128) != 0 ? CoveredWalk.Parse(r.String(CoveredWalk.MaxLength)) : null, under);
    }
}

internal static class BlueprintWire
{
    private const int NoLevel = -1;

    private static int? ReadLevel(ref NetReader r) => r.Int32() is >= 0 and var level ? Math.Min(level, 8191) : null;

    public static void WritePlannedChains(NetWriter w, List<PlannedChain> list)
    {
        var count = Math.Min(list.Count, RoadWire.MaxChains);
        w.UInt16((ushort)count);
        for (var i = 0; i < count; i++)
        {
            var pc = list[i];
            RoadWire.WriteProfile(w, pc.Profile);
            w.Bool(pc.HugTerrain).Text(pc.StyleName, Names.MaxStyleSent).Int64(pc.ReplacingEntryId).Int32(pc.HeightCells).Bool(pc.LevelEnds).Int32(pc.Reach).Int32(pc.Level ?? NoLevel).Text(pc.Name, Names.MaxPartSent);
            var ptCount = Math.Min(pc.Chain.Points.Count, RoadWire.MaxPointsPerChain);
            w.UInt16((ushort)ptCount);
            for (var j = 0; j < ptCount; j++)
                w.Int32(pc.Chain.Points[j].CellX).Int32(pc.Chain.Points[j].CellZ);
            var segCount = Math.Max(0, ptCount - 1);
            for (var j = 0; j < segCount; j++)
            {
                var ctrl = pc.Chain.ControlAt(j);
                w.Bool(ctrl.HasValue);
                if (ctrl is { } c)
                    w.Int32(c.CellX).Int32(c.CellZ);
            }
        }
    }

    public static List<PlannedChain> ReadPlannedChains(ref NetReader r)
    {
        var count = Math.Min((int)r.UInt16(), RoadWire.MaxChains);
        var list = new List<PlannedChain>(count);
        for (var i = 0; i < count; i++)
        {
            var prof = RoadWire.ReadProfile(ref r);
            var hug = r.Bool();
            var style = r.String(Names.MaxStyleSent);
            var replacingId = r.Int64();
            var height = r.Int32();
            var levelEnds = r.Bool();
            var reach = Math.Max(PlannedChain.NotYet, r.Int32());
            var level = ReadLevel(ref r);
            var name = Names.OfPiece(r.String(Names.MaxPartSent));
            var ptCount = Math.Min((int)r.UInt16(), RoadWire.MaxPointsPerChain);
            var pts = new List<RoadPoint>(ptCount);
            for (var j = 0; j < ptCount; j++)
                pts.Add(new RoadPoint(r.Int32(), r.Int32()));
            var segCount = Math.Max(0, ptCount - 1);
            var ctrls = new List<RoadPoint?>(segCount);
            for (var j = 0; j < segCount; j++)
                ctrls.Add(r.Bool() ? new RoadPoint(r.Int32(), r.Int32()) : null);
            list.Add(new PlannedChain(prof, hug, new RoadChain(pts, ctrls), style, replacingId, prof.IsBridge ? 0 : height, levelEnds, level) { Reach = reach, Name = name });
        }
        return list;
    }

    public static void WritePlannedPlots(NetWriter w, List<PlannedPlot> list)
    {
        var count = Math.Min(list.Count, PlotWire.MaxPlots);
        w.UInt16((ushort)count);
        for (var i = 0; i < count; i++)
        {
            var pp = list[i];
            PlotWire.WriteProfile(w, pp.Profile);
            w.Text(pp.StyleName, Names.MaxStyleSent).Int64(pp.ReplacingEntryId).Bool(pp.Shape.IsRectangle).String(pp.Shape.FormatGates()).Int32(pp.Level ?? NoLevel).Text(pp.Name, Names.MaxPartSent);
            var ptCount = Math.Min(pp.Shape.Points.Count, PlotWire.MaxPointsPerPlot);
            w.UInt16((ushort)ptCount);
            for (var j = 0; j < ptCount; j++)
                w.Int32(pp.Shape.Points[j].CellX).Int32(pp.Shape.Points[j].CellZ);
        }
    }

    public static List<PlannedPlot> ReadPlannedPlots(ref NetReader r)
    {
        var count = Math.Min((int)r.UInt16(), PlotWire.MaxPlots);
        var list = new List<PlannedPlot>(count);
        for (var i = 0; i < count; i++)
        {
            var prof = PlotWire.ReadProfile(ref r);
            var style = r.String(Names.MaxStyleSent);
            var replacingId = r.Int64();
            var isRect = r.Bool();
            var gates = PlotShape.ParseGates(r.String(200));
            var level = ReadLevel(ref r);
            var name = Names.OfPiece(r.String(Names.MaxPartSent));
            var ptCount = Math.Min((int)r.UInt16(), PlotWire.MaxPointsPerPlot);
            var pts = new List<RoadPoint>(ptCount);
            for (var j = 0; j < ptCount; j++)
                pts.Add(new RoadPoint(r.Int32(), r.Int32()));
            list.Add(new PlannedPlot(prof, new PlotShape(isRect, pts, gates), style, replacingId, level) { Name = name });
        }
        return list;
    }
}

/// <summary>Player to server: preview a mixed-style blueprint containing any combination of roads, canals, and plots. The
/// server keeps it as the player's plan for this base; an empty one takes that away.</summary>
/// <param name="Untouched">The built item in it that was only clicked, not changed. It isn't part of the plan.</param>
public sealed record BlueprintPreviewRequest(
    uint Seq,
    List<PlannedChain> Chains,
    List<PlannedPlot> Plots,
    long Untouched = 0) : INetMessage<BlueprintPreviewRequest>
{
    public void Encode(NetWriter w)
    {
        w.UInt32(Seq);
        BlueprintWire.WritePlannedChains(w, Chains);
        BlueprintWire.WritePlannedPlots(w, Plots);
        w.Int64(Untouched);
    }

    public static BlueprintPreviewRequest Decode(ref NetReader r) =>
        new(r.UInt32(), BlueprintWire.ReadPlannedChains(ref r), BlueprintWire.ReadPlannedPlots(ref r), r.Int64());
}

/// <summary>Server to player: the plan kept for this base. Comes before the map that was asked for with this number.</summary>
/// <param name="Ground">What was planned with the Terrain tool.</param>
public sealed record KeptPlanResult(uint Seq, List<PlannedChain> Chains, List<PlannedPlot> Plots, TerrainRequest? Ground = null) : INetMessage<KeptPlanResult>
{
    public void Encode(NetWriter w)
    {
        w.UInt32(Seq);
        BlueprintWire.WritePlannedChains(w, Chains);
        BlueprintWire.WritePlannedPlots(w, Plots);
        w.Bool(Ground is not null);
        Ground?.Encode(w);
    }

    public static KeptPlanResult Decode(ref NetReader r) =>
        new(r.UInt32(), BlueprintWire.ReadPlannedChains(ref r), BlueprintWire.ReadPlannedPlots(ref r), r.Bool() ? TerrainRequest.Decode(ref r) : null);
}

/// <summary>An item there isn't enough of for the plan.</summary>
/// <param name="NotLearned">It can be crafted, but the player doesn't know how yet.</param>
public readonly record struct ShoppingLine(uint ItemId, int Need, int Have, bool NotLearned = false);

/// <summary>Server to player, when it changes, while the Planner Hammer is in hand or the list is pinned: what the plan still needs.</summary>
/// <param name="HasPlan">Whether there is a plan that needs anything at all.</param>
/// <param name="AsLastSeen">The chests can't be read from here, so what was in them last counts.</param>
/// <param name="Blocks">What is missing and can't be crafted from what there is.</param>
/// <param name="ToCraft">What is missing to craft those.</param>
public sealed record ShoppingList(bool HasPlan, bool AsLastSeen, List<ShoppingLine> Blocks, List<ShoppingLine> ToCraft) : INetMessage<ShoppingList>
{
    public const int MaxLines = 64;

    public bool SameAs(ShoppingList? other) =>
        other is not null && HasPlan == other.HasPlan && AsLastSeen == other.AsLastSeen && Blocks.SequenceEqual(other.Blocks) && ToCraft.SequenceEqual(other.ToCraft);

    public void Encode(NetWriter w)
    {
        w.Bool(HasPlan).Bool(AsLastSeen);
        WriteLines(w, Blocks);
        WriteLines(w, ToCraft);
    }

    public static ShoppingList Decode(ref NetReader r) => new(r.Bool(), r.Bool(), ReadLines(ref r), ReadLines(ref r));

    private static void WriteLines(NetWriter w, List<ShoppingLine> lines)
    {
        var count = Math.Min(lines.Count, MaxLines);
        w.Byte((byte)count);
        for (var i = 0; i < count; i++)
            w.UInt32(lines[i].ItemId).Int32(lines[i].Need).Int32(lines[i].Have).Bool(lines[i].NotLearned);
    }

    private static List<ShoppingLine> ReadLines(ref NetReader r)
    {
        var count = Math.Min((int)r.Byte(), MaxLines);
        var lines = new List<ShoppingLine>(count);
        for (var i = 0; i < count; i++) lines.Add(new ShoppingLine(r.UInt32(), r.Int32(), r.Int32(), r.Bool()));
        return lines;
    }
}

/// <summary>Player to server: build a mixed-style blueprint (roads, canals, plots) in one atomic transaction.</summary>
/// <param name="Part">Whether as much as there are materials for is enough.</param>
public sealed record BlueprintBuildRequest(
    uint Seq,
    bool GiveBackToChests,
    List<PlannedChain> Chains,
    List<PlannedPlot> Plots,
    bool Part = false) : INetMessage<BlueprintBuildRequest>
{
    public void Encode(NetWriter w)
    {
        w.UInt32(Seq).Bool(GiveBackToChests);
        BlueprintWire.WritePlannedChains(w, Chains);
        BlueprintWire.WritePlannedPlots(w, Plots);
        w.Bool(Part);
    }

    public static BlueprintBuildRequest Decode(ref NetReader r) =>
        new(r.UInt32(), r.Bool(), BlueprintWire.ReadPlannedChains(ref r), BlueprintWire.ReadPlannedPlots(ref r), r.Bool());
}

/// <summary>One previously built City Planner item sent to the client for the editable Network map overlay.</summary>
/// <param name="Locked">Clicks go through it, and it can't be changed, deleted or undone.</param>
public sealed record BuiltNetworkItem(
    long EntryId,
    PlannedChain? Chain,
    PlannedPlot? Plot,
    bool Locked = false)
{
    public bool IsPlot => Plot is not null;
    public string StyleName => Plot?.Label ?? Chain?.StyleName ?? "Built";
}

/// <summary>Server to player: the items built in the base the player is in, the lowest first, some in each message.</summary>
/// <param name="First">Whether what came before is an older list.</param>
/// <param name="Last">Whether the list is complete now.</param>
public sealed record NetworkSnapshot(List<BuiltNetworkItem> Items, bool First = true, bool Last = true) : INetMessage<NetworkSnapshot>
{
    public const int MaxItems = 40;

    /// <summary>A list as the messages that it takes.</summary>
    public static IEnumerable<NetworkSnapshot> InParts(List<BuiltNetworkItem> items)
    {
        var at = 0;
        do
        {
            var next = Math.Min(items.Count, at + MaxItems);
            yield return new(items.GetRange(at, next - at), at == 0, next == items.Count);
            at = next;
        }
        while (at < items.Count);
    }

    public void Encode(NetWriter w)
    {
        var count = Math.Min(Items.Count, MaxItems);
        w.Bool(First).Bool(Last).UInt16((ushort)count);
        for (var i = 0; i < count; i++)
        {
            var it = Items[i];
            w.Int64(it.EntryId).Bool(it.IsPlot).Bool(it.Locked);
            if (it.Plot is { } pp)
                BlueprintWire.WritePlannedPlots(w, [pp]);
            else if (it.Chain is { } pc)
                BlueprintWire.WritePlannedChains(w, [pc]);
        }
    }

    public static NetworkSnapshot Decode(ref NetReader r)
    {
        bool first = r.Bool(), last = r.Bool();
        var count = Math.Min((int)r.UInt16(), MaxItems);
        var items = new List<BuiltNetworkItem>(count);
        for (var i = 0; i < count; i++)
        {
            var id = r.Int64();
            bool isPlot = r.Bool(), locked = r.Bool();
            if (isPlot)
            {
                var plots = BlueprintWire.ReadPlannedPlots(ref r);
                if (plots.Count > 0) items.Add(new BuiltNetworkItem(id, null, plots[0], locked));
            }
            else
            {
                var chains = BlueprintWire.ReadPlannedChains(ref r);
                if (chains.Count > 0) items.Add(new BuiltNetworkItem(id, chains[0], null, locked));
            }
        }
        return new NetworkSnapshot(items, first, last);
    }
}

/// <summary>Player to server: safely remove/revert one previously built Network item (preserving newer player builds).</summary>
public sealed record NetworkRemoveRequest(
    uint Seq,
    long EntryId,
    bool GiveBackToChests) : INetMessage<NetworkRemoveRequest>
{
    public void Encode(NetWriter w) => w.UInt32(Seq).Int64(EntryId).Bool(GiveBackToChests);
    public static NetworkRemoveRequest Decode(ref NetReader r) => new(r.UInt32(), r.Int64(), r.Bool());
}

/// <summary>Player to server: lock a built item, or unlock it.</summary>
public sealed record NetworkLockRequest(long EntryId, bool Locked) : INetMessage<NetworkLockRequest>
{
    public void Encode(NetWriter w) => w.Int64(EntryId).Bool(Locked);
    public static NetworkLockRequest Decode(ref NetReader r) => new(r.Int64(), r.Bool());
}

/// <summary>Player to server: another name for a built item. Nothing: it goes by its number again.</summary>
public sealed record NetworkRenameRequest(long EntryId, string Name) : INetMessage<NetworkRenameRequest>
{
    public void Encode(NetWriter w) => w.Int64(EntryId).Text(Name, Names.MaxPartSent);
    public static NetworkRenameRequest Decode(ref NetReader r) => new(r.Int64(), Names.OfPiece(r.String(Names.MaxPartSent)));
}

/// <summary>Server to player: a short message for the menu or toast.</summary>
public sealed record Notice(string Text, byte Kind) : INetMessage<Notice>
{
    public void Encode(NetWriter w) => w.Text(Text, Names.MaxTextSent).Byte(Kind);
    public static Notice Decode(ref NetReader r) => new(r.String(Names.MaxTextSent), r.Byte());
}
