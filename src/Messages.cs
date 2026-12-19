using Kiln;

namespace CityPlanner;

// Every message is read back field by field with limits. Both sides register them in the same order in
// CityPlannerMod.OnLoad; raise the channel version whenever a field changes.

/// <summary>Server to player, when it changes: what the player holds, the Planner Hammer id, and creative state.</summary>
public sealed record PlannerState(uint Held, uint PlannerHammerId, bool Creative) : INetMessage<PlannerState>
{
    public void Encode(NetWriter w) => w.UInt32(Held).UInt32(PlannerHammerId).Bool(Creative);
    public static PlannerState Decode(ref NetReader r) => new(r.UInt32(), r.UInt32(), r.Bool());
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

/// <summary>Player to server: scan the Flame Altar base I stand in and send a topographic map snapshot.</summary>
public sealed record MapRequest(uint Seq) : INetMessage<MapRequest>
{
    public void Encode(NetWriter w) => w.UInt32(Seq);
    public static MapRequest Decode(ref NetReader r) => new(r.UInt32());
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
    byte[] CompressedColumns) : INetMessage<MapSnapshot>
{
    private const int MaxPayloadBytes = 400 * 1024;

    public void Encode(NetWriter w) =>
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
         .Bytes(CompressedColumns);

    public static MapSnapshot Decode(ref NetReader r) =>
        new(
            r.UInt32(),
            r.Bool(),
            r.String(300),
            r.String(120),
            r.Int32(),
            r.Int32(),
            r.Int32(),
            r.Int32(),
            r.Int32(),
            r.Int32(),
            r.Int32(),
            r.Int32(),
            r.Int32(),
            r.Int32(),
            r.Int32(),
            r.Int32(),
            r.Bytes(MaxPayloadBytes));
}

/// <summary>Server to player: a short message for the menu or toast.</summary>
public sealed record Notice(string Text, byte Kind) : INetMessage<Notice>
{
    public void Encode(NetWriter w) => w.String(Text).Byte(Kind);
    public static Notice Decode(ref NetReader r) => new(r.String(300), r.Byte());
}
