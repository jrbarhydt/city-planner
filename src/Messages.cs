using Kiln;

namespace CityPlanner;

// Every message is read back field by field with limits. Both sides register them in the same order in
// CityPlannerMod.OnLoad; raise the channel version whenever a field changes.

/// <summary>Server to player, when it changes: held item, Planner Hammer id, creative state, and session undo count.</summary>
public sealed record PlannerState(uint Held, uint PlannerHammerId, bool Creative, int UndoCount) : INetMessage<PlannerState>
{
    public void Encode(NetWriter w) => w.UInt32(Held).UInt32(PlannerHammerId).Bool(Creative).Int32(UndoCount);
    public static PlannerState Decode(ref NetReader r) => new(r.UInt32(), r.UInt32(), r.Bool(), r.Int32());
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
/// (ushort HeightQ in 0.125 m steps above MinY, byte Material, byte Flags).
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
    List<MapMarker> Markers) : INetMessage<MapSnapshot>
{
    private const int MaxPayloadBytes = 400 * 1024;
    private const int MaxMarkers = 2048;

    public void Encode(NetWriter w)
    {
        w.UInt32(Seq)
         .Bool(Ok)
         .String(Message)
         .String(BaseName)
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
            w.Int32(m.CellX).Int32(m.CellZ).Byte((byte)m.Kind).String(m.Name);
        }
    }

    public static MapSnapshot Decode(ref NetReader r)
    {
        var seq = r.UInt32();
        var ok = r.Bool();
        var msg = r.String(300);
        var baseName = r.String(120);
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
            var name = r.String(64);
            markers.Add(new MapMarker(cx, cz, kind, name));
        }

        return new MapSnapshot(seq, ok, msg, baseName, ox, oy, oz, w, d, bMinX, bMaxX, bMinZ, bMaxZ, px, py, pz, gox, goy, goz, cellSize, cols, markers);
    }
}

/// <summary>One world-cell waypoint on a planned road chain.</summary>
public readonly record struct RoadPoint(int CellX, int CellZ);

internal static class RoadWire
{
    public const int MaxChains = 32;
    public const int MaxPointsPerChain = 64;

    public static void WriteChains(NetWriter w, List<RoadChain> chains)
    {
        var chainCount = Math.Min(chains.Count, MaxChains);
        w.UInt16((ushort)chainCount);
        for (var i = 0; i < chainCount; i++)
        {
            var chain = chains[i];
            var ptCount = Math.Min(chain.Points.Count, MaxPointsPerChain);
            w.UInt16((ushort)ptCount);
            for (var j = 0; j < ptCount; j++)
                w.Int32(chain.Points[j].CellX).Int32(chain.Points[j].CellZ);

            var segCount = Math.Max(0, ptCount - 1);
            for (var j = 0; j < segCount; j++)
            {
                var ctrl = chain.ControlAt(j);
                w.Bool(ctrl.HasValue);
                if (ctrl is { } c)
                    w.Int32(c.CellX).Int32(c.CellZ);
            }
        }
    }

    public static List<RoadChain> ReadChains(ref NetReader r)
    {
        var chainCount = Math.Min((int)r.UInt16(), MaxChains);
        var chains = new List<RoadChain>(chainCount);
        for (var i = 0; i < chainCount; i++)
        {
            var ptCount = Math.Min((int)r.UInt16(), MaxPointsPerChain);
            var pts = new List<RoadPoint>(ptCount);
            for (var j = 0; j < ptCount; j++)
                pts.Add(new RoadPoint(r.Int32(), r.Int32()));

            var segCount = Math.Max(0, ptCount - 1);
            var ctrls = new List<RoadPoint?>(segCount);
            for (var j = 0; j < segCount; j++)
                ctrls.Add(r.Bool() ? new RoadPoint(r.Int32(), r.Int32()) : null);

            chains.Add(new RoadChain(pts, ctrls));
        }
        return chains;
    }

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
            byte flags = (byte)((b.Mirror ? 1 : 0) | (b.FillToGround ? 2 : 0) | (b.CarveAbove ? 4 : 0));
            w.String(b.Name)
             .Byte((byte)b.Kind)
             .Int32(b.MinX)
             .Int32(b.MaxX)
             .Int32(b.MinY)
             .Int32(b.MaxY)
             .Byte(b.MaterialId)
             .Byte(flags);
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
            var name = r.String(48);
            var kind = (RoadBoxKind)Math.Clamp((int)r.Byte(), 0, (int)RoadBoxKind.Carve);
            var minX = r.Int32();
            var maxX = r.Int32();
            var minY = r.Int32();
            var maxY = r.Int32();
            var mat = r.Byte();
            var flags = r.Byte();
            boxes.Add(new CrossSectionBox(
                name, kind, minX, maxX, minY, maxY, mat,
                (flags & 1) != 0,
                (flags & 2) != 0,
                (flags & 4) != 0).Clamped());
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

/// <summary>Player to server: compute exact voxel changes, building conflicts and material costs for a planned road.</summary>
public sealed record RoadPreviewRequest(
    uint Seq,
    RoadProfile Profile,
    bool HugTerrain,
    List<RoadChain> Chains) : INetMessage<RoadPreviewRequest>
{
    public const int MaxChains = RoadWire.MaxChains;
    public const int MaxPointsPerChain = RoadWire.MaxPointsPerChain;

    public void Encode(NetWriter w)
    {
        w.UInt32(Seq);
        RoadWire.WriteProfile(w, Profile);
        w.Bool(HugTerrain);
        RoadWire.WriteChains(w, Chains);
    }

    public static RoadPreviewRequest Decode(ref NetReader r) =>
        new(r.UInt32(), RoadWire.ReadProfile(ref r), r.Bool(), RoadWire.ReadChains(ref r));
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
    List<MaterialCostLine> Materials) : INetMessage<RoadPreviewResult>
{
    private const int MaxCostLines = 16;

    public void Encode(NetWriter w)
    {
        w.UInt32(Seq)
         .Bool(Ok)
         .String(Message)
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
         .String(WaterWarning);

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
             .String(m.CraftSummary);
        }
    }

    public static RoadPreviewResult Decode(ref NetReader r)
    {
        var seq = r.UInt32();
        var ok = r.Bool();
        var msg = r.String(300);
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
        var waterWarn = r.String(200);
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
                r.String(300)));
        }
        return new RoadPreviewResult(seq, ok, msg, creative, fp, place, carve, water, bldg, outside, len, slope, afford, craft, waterWarn, mats);
    }
}

/// <summary>Player to server: build the planned road inside the current Flame Altar base.</summary>
public sealed record RoadBuildRequest(
    uint Seq,
    RoadProfile Profile,
    bool HugTerrain,
    bool GiveBackToChests,
    List<RoadChain> Chains) : INetMessage<RoadBuildRequest>
{
    public void Encode(NetWriter w)
    {
        w.UInt32(Seq);
        RoadWire.WriteProfile(w, Profile);
        w.Bool(HugTerrain).Bool(GiveBackToChests);
        RoadWire.WriteChains(w, Chains);
    }

    public static RoadBuildRequest Decode(ref NetReader r) =>
        new(r.UInt32(), RoadWire.ReadProfile(ref r), r.Bool(), r.Bool(), RoadWire.ReadChains(ref r));
}

/// <summary>Server to player: outcome of a road build.</summary>
public sealed record RoadBuildResult(
    uint Seq,
    bool Ok,
    string Message,
    int CellsPlaced,
    int CellsCarved,
    int ItemsSpent,
    int UndoCount) : INetMessage<RoadBuildResult>
{
    public void Encode(NetWriter w) =>
        w.UInt32(Seq).Bool(Ok).String(Message).Int32(CellsPlaced).Int32(CellsCarved).Int32(ItemsSpent).Int32(UndoCount);

    public static RoadBuildResult Decode(ref NetReader r) =>
        new(r.UInt32(), r.Bool(), r.String(300), r.Int32(), r.Int32(), r.Int32(), r.Int32());
}

/// <summary>Player to server: undo the player's most recent build and refund paid materials.</summary>
public sealed record RoadUndoRequest(uint Seq, bool GiveBackToChests) : INetMessage<RoadUndoRequest>
{
    public void Encode(NetWriter w) => w.UInt32(Seq).Bool(GiveBackToChests);
    public static RoadUndoRequest Decode(ref NetReader r) => new(r.UInt32(), r.Bool());
}

/// <summary>Server to player: outcome of a road/canal/plot undo.</summary>
public sealed record RoadUndoResult(uint Seq, bool Ok, string Message, int UndoCount) : INetMessage<RoadUndoResult>
{
    public void Encode(NetWriter w) => w.UInt32(Seq).Bool(Ok).String(Message).Int32(UndoCount);
    public static RoadUndoResult Decode(ref NetReader r) => new(r.UInt32(), r.Bool(), r.String(300), r.Int32());
}

internal static class PlotWire
{
    public const int MaxPlots = 24;
    public const int MaxPointsPerPlot = 32;

    public static void WritePlots(NetWriter w, List<PlotShape> plots)
    {
        var count = Math.Min(plots.Count, MaxPlots);
        w.UInt16((ushort)count);
        for (var i = 0; i < count; i++)
        {
            var plot = plots[i];
            w.Bool(plot.IsRectangle).String(plot.FormatGates());
            var ptCount = Math.Min(plot.Points.Count, MaxPointsPerPlot);
            w.UInt16((ushort)ptCount);
            for (var j = 0; j < ptCount; j++)
                w.Int32(plot.Points[j].CellX).Int32(plot.Points[j].CellZ);
        }
    }

    public static List<PlotShape> ReadPlots(ref NetReader r)
    {
        var count = Math.Min((int)r.UInt16(), MaxPlots);
        var list = new List<PlotShape>(count);
        for (var i = 0; i < count; i++)
        {
            var isRect = r.Bool();
            var gates = PlotShape.ParseGates(r.String(200));
            var ptCount = Math.Min((int)r.UInt16(), MaxPointsPerPlot);
            var pts = new List<RoadPoint>(ptCount);
            for (var j = 0; j < ptCount; j++)
                pts.Add(new RoadPoint(r.Int32(), r.Int32()));
            list.Add(new PlotShape(isRect, pts, gates));
        }
        return list;
    }

    public static void WriteProfile(NetWriter w, PlotProfile p)
    {
        byte flags = (byte)((p.FillPadToGround ? 1 : 0) | (p.CarvePadAbove ? 2 : 0) | (p.Posts ? 4 : 0));
        w.Byte(p.FallbackMaterial)
         .Byte(p.PadMaterial)
         .Byte(p.PadFoundationMaterial)
         .Byte((byte)Math.Clamp(p.PadThicknessCells, 1, 4))
         .Byte(flags)
         .Int32(Math.Clamp(p.ElevationOffsetCells, PlotProfile.MinOffsetCells, PlotProfile.MaxOffsetCells))
         .Int32(Math.Clamp(p.GateWidthCells, 0, PlotProfile.MaxGateCells))
         .Byte((byte)p.Steps)
         .Byte(p.StepMaterial);

        var count = Math.Min(p.PerimeterBoxes.Count, PlotProfile.MaxPerimeterBoxes);
        w.Byte((byte)count);
        for (var i = 0; i < count; i++)
        {
            var b = p.PerimeterBoxes[i].Clamped();
            byte bf = (byte)((b.FillToGround ? 2 : 0) | (b.CarveAbove ? 4 : 0));
            w.String(b.Name)
             .Byte((byte)b.Kind)
             .Int32(b.MinX)
             .Int32(b.MaxX)
             .Int32(b.MinY)
             .Int32(b.MaxY)
             .Byte(b.MaterialId)
             .Byte(bf);
        }
    }

    public static PlotProfile ReadProfile(ref NetReader r)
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
        var count = Math.Min((int)r.Byte(), PlotProfile.MaxPerimeterBoxes);
        var boxes = new List<CrossSectionBox>(count);
        for (var i = 0; i < count; i++)
        {
            var name = r.String(48);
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
        return new PlotProfile(fallback, padMat, foundMat, padThick, (flags & 1) != 0, (flags & 2) != 0, elevOff, gateW, boxes, steps, stepMat, (flags & 4) != 0);
    }
}

/// <summary>Player to server: preview exact voxel changes, conflicts, and material costs for planned building plots.</summary>
public sealed record PlotPreviewRequest(
    uint Seq,
    PlotProfile Profile,
    List<PlotShape> Plots) : INetMessage<PlotPreviewRequest>
{
    public void Encode(NetWriter w)
    {
        w.UInt32(Seq);
        PlotWire.WriteProfile(w, Profile);
        PlotWire.WritePlots(w, Plots);
    }

    public static PlotPreviewRequest Decode(ref NetReader r) =>
        new(r.UInt32(), PlotWire.ReadProfile(ref r), PlotWire.ReadPlots(ref r));
}

/// <summary>Player to server: build planned building plots inside the current Flame Altar base.</summary>
public sealed record PlotBuildRequest(
    uint Seq,
    PlotProfile Profile,
    bool GiveBackToChests,
    List<PlotShape> Plots) : INetMessage<PlotBuildRequest>
{
    public void Encode(NetWriter w)
    {
        w.UInt32(Seq);
        PlotWire.WriteProfile(w, Profile);
        w.Bool(GiveBackToChests);
        PlotWire.WritePlots(w, Plots);
    }

    public static PlotBuildRequest Decode(ref NetReader r) =>
        new(r.UInt32(), PlotWire.ReadProfile(ref r), r.Bool(), PlotWire.ReadPlots(ref r));
}

internal static class BlueprintWire
{
    public static void WritePlannedChains(NetWriter w, List<PlannedChain> list)
    {
        var count = Math.Min(list.Count, RoadWire.MaxChains);
        w.UInt16((ushort)count);
        for (var i = 0; i < count; i++)
        {
            var pc = list[i];
            RoadWire.WriteProfile(w, pc.Profile);
            w.Bool(pc.HugTerrain).String(pc.StyleName).Int64(pc.ReplacingEntryId);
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
            var style = r.String(64);
            var replacingId = r.Int64();
            var ptCount = Math.Min((int)r.UInt16(), RoadWire.MaxPointsPerChain);
            var pts = new List<RoadPoint>(ptCount);
            for (var j = 0; j < ptCount; j++)
                pts.Add(new RoadPoint(r.Int32(), r.Int32()));
            var segCount = Math.Max(0, ptCount - 1);
            var ctrls = new List<RoadPoint?>(segCount);
            for (var j = 0; j < segCount; j++)
                ctrls.Add(r.Bool() ? new RoadPoint(r.Int32(), r.Int32()) : null);
            list.Add(new PlannedChain(prof, hug, new RoadChain(pts, ctrls), style, replacingId));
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
            w.String(pp.StyleName).Int64(pp.ReplacingEntryId).Bool(pp.Shape.IsRectangle).String(pp.Shape.FormatGates());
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
            var style = r.String(64);
            var replacingId = r.Int64();
            var isRect = r.Bool();
            var gates = PlotShape.ParseGates(r.String(200));
            var ptCount = Math.Min((int)r.UInt16(), PlotWire.MaxPointsPerPlot);
            var pts = new List<RoadPoint>(ptCount);
            for (var j = 0; j < ptCount; j++)
                pts.Add(new RoadPoint(r.Int32(), r.Int32()));
            list.Add(new PlannedPlot(prof, new PlotShape(isRect, pts, gates), style, replacingId));
        }
        return list;
    }
}

/// <summary>Player to server: preview a mixed-style blueprint containing any combination of roads, canals, and plots.</summary>
public sealed record BlueprintPreviewRequest(
    uint Seq,
    List<PlannedChain> Chains,
    List<PlannedPlot> Plots) : INetMessage<BlueprintPreviewRequest>
{
    public void Encode(NetWriter w)
    {
        w.UInt32(Seq);
        BlueprintWire.WritePlannedChains(w, Chains);
        BlueprintWire.WritePlannedPlots(w, Plots);
    }

    public static BlueprintPreviewRequest Decode(ref NetReader r) =>
        new(r.UInt32(), BlueprintWire.ReadPlannedChains(ref r), BlueprintWire.ReadPlannedPlots(ref r));
}

/// <summary>Player to server: build a mixed-style blueprint (roads, canals, plots) in one atomic transaction.</summary>
public sealed record BlueprintBuildRequest(
    uint Seq,
    bool GiveBackToChests,
    List<PlannedChain> Chains,
    List<PlannedPlot> Plots) : INetMessage<BlueprintBuildRequest>
{
    public void Encode(NetWriter w)
    {
        w.UInt32(Seq).Bool(GiveBackToChests);
        BlueprintWire.WritePlannedChains(w, Chains);
        BlueprintWire.WritePlannedPlots(w, Plots);
    }

    public static BlueprintBuildRequest Decode(ref NetReader r) =>
        new(r.UInt32(), r.Bool(), BlueprintWire.ReadPlannedChains(ref r), BlueprintWire.ReadPlannedPlots(ref r));
}

/// <summary>One previously built City Planner item sent to the client for the editable Network map overlay.</summary>
public sealed record BuiltNetworkItem(
    long EntryId,
    PlannedChain? Chain,
    PlannedPlot? Plot)
{
    public bool IsPlot => Plot is not null;
    public string StyleName => Plot?.StyleName ?? Chain?.StyleName ?? "Built";
}

/// <summary>Server to player: all persisted City Planner network items inside the active Flame Altar base.</summary>
public sealed record NetworkSnapshot(List<BuiltNetworkItem> Items) : INetMessage<NetworkSnapshot>
{
    public const int MaxItems = 256;

    public void Encode(NetWriter w)
    {
        var count = Math.Min(Items.Count, MaxItems);
        w.UInt16((ushort)count);
        for (var i = 0; i < count; i++)
        {
            var it = Items[i];
            w.Int64(it.EntryId).Bool(it.IsPlot);
            if (it.Plot is { } pp)
                BlueprintWire.WritePlannedPlots(w, [pp]);
            else if (it.Chain is { } pc)
                BlueprintWire.WritePlannedChains(w, [pc]);
        }
    }

    public static NetworkSnapshot Decode(ref NetReader r)
    {
        var count = Math.Min((int)r.UInt16(), MaxItems);
        var items = new List<BuiltNetworkItem>(count);
        for (var i = 0; i < count; i++)
        {
            var id = r.Int64();
            var isPlot = r.Bool();
            if (isPlot)
            {
                var plots = BlueprintWire.ReadPlannedPlots(ref r);
                if (plots.Count > 0) items.Add(new BuiltNetworkItem(id, null, plots[0]));
            }
            else
            {
                var chains = BlueprintWire.ReadPlannedChains(ref r);
                if (chains.Count > 0) items.Add(new BuiltNetworkItem(id, chains[0], null));
            }
        }
        return new NetworkSnapshot(items);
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

/// <summary>Server to player: a short message for the menu or toast.</summary>
public sealed record Notice(string Text, byte Kind) : INetMessage<Notice>
{
    public void Encode(NetWriter w) => w.String(Text).Byte(Kind);
    public static Notice Decode(ref NetReader r) => new(r.String(300), r.Byte());
}
