using System.Collections;
using System.Globalization;
using System.IO.Compression;
using Kiln;

namespace CityPlanner;

/// <summary>
/// The roads, canals, bridges and plots that were built, kept with the world: their shapes, so that they can be changed or
/// deleted on the map, and every cell each of them changed, so that what was there comes back and what players built
/// themselves is told apart. Where items cross, a cell is in all of them, in the order they were built (their ids).
/// Tick thread.
/// </summary>
internal sealed class PlannerRegistry(Logger log)
{
    private const string FootprintsKey = "city-planner.footprints";
    private const string NetworkKey = "city-planner.network";

    /// <summary>One cell that an item changed: what was there, and the material it put there (0: dug out).</summary>
    public readonly record struct StoredVoxelDiff(int X, int Y, int Z, Voxel Old, byte PlacedMaterial, bool PlacedWater)
    {
        /// <summary>Whether the cell still is as the item left it.</summary>
        public bool LeftAlone(Voxel now) => Has(now, PlacedMaterial);

        /// <summary>Whether <paramref name="now"/> is <paramref name="material"/>, or empty for 0. Empty cells next to the ground keep its material.</summary>
        public static bool Has(Voxel now, byte material) => material == 0 ? IsEmpty(now) : now.Material == material && !IsEmpty(now);

        public static bool IsEmpty(Voxel v) => v.Material == 0 || (v.Material < 128 && v.Fill == 0);
    }

    /// <summary>What one road, canal, bridge or plot changed when it was built.</summary>
    public sealed class BuiltItemCapture(PlannedChain? chain, PlannedPlot? plot)
    {
        private readonly Dictionary<(int X, int Y, int Z), StoredVoxelDiff> _cells = [];

        public PlannedChain? Chain { get; } = chain;
        public PlannedPlot? Plot { get; } = plot;
        /// <summary>The id it got once it was noted.</summary>
        public long EntryId { get; set; }
        public IReadOnlyCollection<StoredVoxelDiff> Diffs => _cells.Values;
        public float BuiltSurfaceY { get; set; }

        /// <summary>Notes a cell. The first note of what was there counts.</summary>
        public void Add(StoredVoxelDiff d)
        {
            if (!_cells.TryAdd((d.X, d.Y, d.Z), d) && d.PlacedWater)
                _cells[(d.X, d.Y, d.Z)] = _cells[(d.X, d.Y, d.Z)] with { PlacedWater = true };
        }
    }

    /// <summary>What has to happen to the world and to the other items when some items go.</summary>
    public sealed class TakenOut
    {
        /// <summary>The cells to put back, by item, the newest item first. Those that a later item changed too aren't here.</summary>
        public List<(long Id, List<StoredVoxelDiff> Cells)> Reverts { get; } = [];

        /// <summary>Dug out cells whose water goes with the items.</summary>
        public List<StoredVoxelDiff> Wet { get; } = [];

        /// <summary>The later items that now stand on what was there before the ones that go, with all their cells.</summary>
        internal Dictionary<long, List<StoredVoxelDiff>> Changed { get; } = [];
    }

    public sealed class FootprintRecord
    {
        public long JournalId { get; set; }
        public long EntryId { get; set; }
        public string Kind { get; set; } = "";
        public int MinX { get; set; }
        public int MaxX { get; set; }
        public int MinZ { get; set; }
        public int MaxZ { get; set; }
        public string CompressedColumns { get; set; } = "";
    }

    public sealed class FootprintBook
    {
        public List<FootprintRecord> Records { get; set; } = [];
    }

    public sealed class NetworkRecord
    {
        public long Id { get; set; }
        public long JournalId { get; set; }
        public bool IsPlot { get; set; }
        public string StyleName { get; set; } = "";
        public int MinX { get; set; }
        public int MaxX { get; set; }
        public int MinZ { get; set; }
        public int MaxZ { get; set; }
        public string SerializedGeometry { get; set; } = "";
        public int DiffOriginX { get; set; }
        public int DiffOriginY { get; set; }
        public int DiffOriginZ { get; set; }
        public string CompressedDiff { get; set; } = "";
        /// <summary>How full each cell was before, in the order of the cells. Empty in items of earlier versions.</summary>
        public string CompressedOldFills { get; set; } = "";
        /// <summary>How far the cells reach from the origin. 0 until they were measured.</summary>
        public int DiffSizeX { get; set; }
        public int DiffSizeY { get; set; }
        public int DiffSizeZ { get; set; }
        public float BuiltSurfaceY { get; set; }
        /// <summary>It can't be changed, deleted or undone until a player unlocks it.</summary>
        public bool Locked { get; set; }
        /// <summary>The name that a player gave it, or nothing.</summary>
        public string Name { get; set; } = "";

        public NetworkRecord Copy() => (NetworkRecord)MemberwiseClone();
    }

    public sealed class NetworkBook
    {
        public long NextId { get; set; } = 1;
        public List<NetworkRecord> Entries { get; set; } = [];
    }

    private string? _loadedWorldId;
    private bool _loaded;
    // Columns of items that earlier versions stored without their cells.
    private readonly Dictionary<(int X, int Z), (int YLo, int YHi)> _oldColumns = [];
    private readonly HashSet<long> _withoutCells = [];
    private readonly Dictionary<long, NetworkRecord> _networkCache = [];
    private readonly Dictionary<NetworkRecord, byte[]> _rawCells = [];
    private readonly Dictionary<long, List<NetworkRecord>> _removedByJournal = [];
    private readonly Dictionary<long, List<FootprintRecord>> _removedFootprintsByJournal = [];
    private readonly Dictionary<long, List<(NetworkRecord Was, NetworkRecord Now)>> _changedByJournal = [];
    // Kiln counts builds from 1 each time the game starts, but what was built stays with the world. So there each build has a number
    // of its own, and an undo finds only what was built since the start.
    private readonly Dictionary<long, long> _builds = [];
    private long _lastBuild;
    private long _nextLocalId = 1;

    /// <summary>
    /// Marks the cells of a box that belong to built items. The bits lie as the box's cells do: x fastest, then y, then z.
    /// </summary>
    /// <param name="except">Items whose cells count as blocks but not as shared: the ones being replaced.</param>
    /// <param name="blocks">Where an item put a building block.</param>
    /// <param name="shared">Where an item changed anything.</param>
    public void Mark(CellBox box, IReadOnlySet<long> except, BitArray blocks, BitArray shared)
    {
        EnsureLoaded();
        foreach (var rec in _networkCache.Values)
        {
            if (!Near(rec, box)) continue;
            if (!_rawCells.TryGetValue(rec, out var raw)) _rawCells[rec] = raw = RawCells(rec);
            var others = !except.Contains(rec.Id);
            for (var off = 0; off + CellBytes <= raw.Length; off += CellBytes)
            {
                var x = rec.DiffOriginX + (raw[off] | (raw[off + 1] << 8)) - box.X;
                var y = rec.DiffOriginY + (raw[off + 2] | (raw[off + 3] << 8)) - box.Y;
                var z = rec.DiffOriginZ + (raw[off + 4] | (raw[off + 5] << 8)) - box.Z;
                if (x < 0 || y < 0 || z < 0 || x >= box.SizeX || y >= box.SizeY || z >= box.SizeZ) continue;
                var at = (z * box.SizeY + y) * box.SizeX + x;
                if (raw[off + 7] >= 128) blocks[at] = true;
                if (others) shared[at] = true;
            }
        }
        if (_oldColumns.Count == 0) return;
        for (var z = 0; z < box.SizeZ; z++)
            for (var x = 0; x < box.SizeX; x++)
                if (_oldColumns.TryGetValue((box.X + x, box.Z + z), out var range))
                    for (var y = Math.Max(0, range.YLo - box.Y); y <= Math.Min(box.SizeY - 1, range.YHi - box.Y); y++)
                        blocks[(z * box.SizeY + y) * box.SizeX + x] = true;
    }

    /// <summary>The columns of a box in which a built item changed a cell.</summary>
    public HashSet<(int X, int Z)> ColumnsIn(CellBox box)
    {
        EnsureLoaded();
        var columns = new HashSet<(int X, int Z)>();
        foreach (var rec in _networkCache.Values)
        {
            if (!Near(rec, box)) continue;
            if (!_rawCells.TryGetValue(rec, out var raw)) _rawCells[rec] = raw = RawCells(rec);
            for (var off = 0; off + CellBytes <= raw.Length; off += CellBytes)
            {
                var x = rec.DiffOriginX + (raw[off] | (raw[off + 1] << 8));
                var z = rec.DiffOriginZ + (raw[off + 4] | (raw[off + 5] << 8));
                if (x >= box.X && z >= box.Z && x < box.X + box.SizeX && z < box.Z + box.SizeZ) columns.Add((x, z));
            }
        }
        foreach (var (x, z) in _oldColumns.Keys)
            if (x >= box.X && z >= box.Z && x < box.X + box.SizeX && z < box.Z + box.SizeZ) columns.Add((x, z));
        return columns;
    }

    /// <summary>Whether the cells of a built item are known. Earlier versions left them out when there were very many.</summary>
    public bool KnowsCells(long entryId)
    {
        EnsureLoaded();
        return !_withoutCells.Contains(entryId);
    }

    /// <summary>
    /// Works out what happens when items go. Where a later item changed the same cell, the world stays as it is there and
    /// that item now stands on what was there before the one that goes.
    /// </summary>
    public TakenOut TakeOut(IReadOnlyCollection<long> ids)
    {
        EnsureLoaded();
        var taken = new TakenOut();
        foreach (var id in ids.OrderDescending())
        {
            if (!_networkCache.TryGetValue(id, out var rec)) continue;
            var cells = new Dictionary<(int X, int Y, int Z), StoredVoxelDiff>();
            foreach (var d in DecodeDiffs(rec)) cells.TryAdd((d.X, d.Y, d.Z), d);
            var wet = HasWater(rec);
            if (cells.Count > 0)
            {
                Measure(rec);
                var box = new CellBox(rec.DiffOriginX, rec.DiffOriginY, rec.DiffOriginZ, rec.DiffSizeX, rec.DiffSizeY, rec.DiffSizeZ);
                foreach (var later in _networkCache.Values.Where(r => r.Id > id && !ids.Contains(r.Id) && Near(r, box)).OrderBy(r => r.Id).ToList())
                {
                    if (!taken.Changed.TryGetValue(later.Id, out var list)) list = DecodeDiffs(later);
                    var changed = false;
                    var laterWet = HasWater(later);
                    for (var i = 0; i < list.Count; i++)
                    {
                        var d = list[i];
                        if (!cells.Remove((d.X, d.Y, d.Z), out var below)) continue;
                        if (wet && below.PlacedMaterial == 0 && (!laterWet || d.PlacedMaterial != 0)) taken.Wet.Add(below);
                        if (!below.LeftAlone(d.Old)) continue; // a player changed it in between
                        list[i] = d with { Old = below.Old };
                        changed = true;
                    }
                    if (changed) taken.Changed[later.Id] = list;
                }
            }
            if (wet) taken.Wet.AddRange(cells.Values.Where(d => d.PlacedMaterial == 0));
            taken.Reverts.Add((id, [.. cells.Values]));
        }
        return taken;
    }

    /// <summary>What a build put into the world, each cell with what was there before. None for one that also changed or deleted
    /// something: its undo brings that back, and not what was there before.</summary>
    public List<StoredVoxelDiff> CellsOf(long journalId)
    {
        EnsureLoaded();
        var cells = new Dictionary<(int X, int Y, int Z), StoredVoxelDiff>();
        if (journalId == 0 || _removedByJournal.ContainsKey(journalId)) return [];
        // The newest first: a pond's cells had the plot's before, and that one's had the ground.
        foreach (var (_, list) in TakeOut([.. BuiltBy(journalId).Select(r => r.Id)]).Reverts)
            foreach (var d in list)
                cells[(d.X, d.Y, d.Z)] = cells.TryGetValue((d.X, d.Y, d.Z), out var above) ? above with { Old = d.Old } : d;
        return [.. cells.Values];
    }

    /// <summary>Returns all persisted built network items whose bounding box intersects the active Flame Altar base.</summary>
    public List<BuiltNetworkItem> GetItemsInBounds(int minX, int maxX, int minZ, int maxZ)
    {
        EnsureLoaded();
        var list = new List<BuiltNetworkItem>();
        foreach (var rec in _networkCache.Values)
        {
            if (rec.MaxX < minX || rec.MinX > maxX || rec.MaxZ < minZ || rec.MinZ > maxZ)
                continue;
            if (TryDeserializeItem(rec, out var item) && item is not null)
                list.Add(item);
        }
        list.Sort((a, b) => a.EntryId.CompareTo(b.EntryId));
        return list;
    }

    /// <summary>The items from the lowest to the one on top: a later build paves over what was there, and in one build a road goes over
    /// the plots.</summary>
    public List<BuiltNetworkItem> InLayers(List<BuiltNetworkItem> items)
    {
        EnsureLoaded();
        var layers = new List<(BuiltNetworkItem Item, int Build, int Kind)>(items.Count);
        var build = 0;
        long lastJournal = 0;
        foreach (var item in items.OrderBy(i => i.EntryId))
        {
            var journal = _networkCache.TryGetValue(item.EntryId, out var rec) ? rec.JournalId : 0;
            if (journal == 0 || journal != lastJournal) build++;
            lastJournal = journal;
            layers.Add((item, build, Layers.Rank(item.Chain, item.Plot)));
        }
        return [.. layers.OrderBy(l => l.Build).ThenBy(l => l.Kind).Select(l => l.Item)];
    }

    /// <summary>Locks an item or unlocks it. False if there is no such item.</summary>
    public bool SetLocked(long entryId, bool locked) => Set(entryId, rec => rec.Locked != locked, rec => rec.Locked = locked);

    /// <summary>Gives an item another name. False if there is no such item.</summary>
    public bool SetName(long entryId, string name) => Set(entryId, rec => rec.Name != name, rec => rec.Name = name);

    private bool Set(long entryId, Predicate<NetworkRecord> isNew, Action<NetworkRecord> set)
    {
        EnsureLoaded();
        if (!_networkCache.TryGetValue(entryId, out var rec)) return false;
        if (!isNew(rec)) return true;
        set(rec);
        try
        {
            var book = WorldData.Get<NetworkBook>(NetworkKey);
            if (book.Entries.Find(e => e.Id == entryId) is { } kept)
            {
                set(kept);
                WorldData.Set(NetworkKey, book);
            }
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or InvalidDataException)
        {
            log.Warn($"the built items can't be kept with this world: {e.Message}");
        }
        return true;
    }

    /// <summary>The name of a locked item among these, or null.</summary>
    public string? LockedIn(IEnumerable<long> entryIds) =>
        entryIds.Select(id => TryGetRecord(id, out var rec) && rec!.Locked ? LabelOf(rec) : null).FirstOrDefault(name => name is not null);

    /// <summary>What a built item is called: the name it was given, else its style. The name of a pond is with what lies in the plot.</summary>
    public static string LabelOf(NetworkRecord rec) => !string.IsNullOrEmpty(rec.Name) ? rec.Name : rec.IsPlot && TryDeserializeItem(rec, out var item) ? item!.StyleName : rec.StyleName;

    /// <summary>The name of a locked item that a build made, or null.</summary>
    public string? LockedOf(long journalId)
    {
        EnsureLoaded();
        return BuiltBy(journalId).FirstOrDefault(r => r.Locked) is { } locked ? LabelOf(locked) : null;
    }

    private IEnumerable<NetworkRecord> BuiltBy(long journalId) =>
        _builds.TryGetValue(journalId, out var build) ? _networkCache.Values.Where(r => r.JournalId == build) : [];

    public bool TryGetRecord(long entryId, out NetworkRecord? record)
    {
        EnsureLoaded();
        return _networkCache.TryGetValue(entryId, out record);
    }

    /// <summary>Whether a planned road, canal or bridge is a built one as it is, or the same with more of it.</summary>
    /// <param name="reach">How far the built one goes, as <see cref="PlannedChain.Reach"/> has it. NotYet if there is none.</param>
    public bool IsBuilt(PlannedChain planned, out int reach)
    {
        reach = PlannedChain.NotYet;
        if (planned.ReplacingEntryId == 0 || !TryGetRecord(planned.ReplacingEntryId, out var rec) ||
            !TryDeserializeItem(rec!, out var item) || item?.Chain is not { } built) return false;
        reach = built.Reach;
        if (IsSame(built, planned)) return true;
        // Another shape: how long the built one is.
        if (reach == PlannedChain.Whole) reach = Math.Max(1, (int)MathF.Ceiling(RoadGeometry.LengthOf(built.Chain)));
        return false;
    }

    /// <summary>Whether a planned plot is a built one as it is.</summary>
    public bool IsBuilt(PlannedPlot planned) =>
        planned.ReplacingEntryId != 0 && TryGetRecord(planned.ReplacingEntryId, out var rec) && TryDeserializeItem(rec!, out var item) &&
        item?.Plot is { } built && IsSame(built, planned);

    /// <summary>Whether two are the same but for how far they are built.</summary>
    public static bool IsSame(PlannedChain a, PlannedChain b) => ShapeOf(a) == ShapeOf(b);

    public static bool IsSame(PlannedPlot a, PlannedPlot b) => SerializePlot(a, named: false) == SerializePlot(b, named: false);

    /// <summary>Whether a built item brought its own water: a canal, or a plot with a moat.</summary>
    public static bool HasWater(NetworkRecord record) =>
        TryDeserializeItem(record, out var item) && (item?.Chain?.Profile.HasWater == true || item?.Plot?.Profile.HasWater == true);

    /// <summary>Returns persisted built canal records overlapping the given XZ bounds along with their saved SurfaceY.</summary>
    public List<(long EntryId, PlannedChain Chain, float BuiltSurfaceY)> GetBuiltCanalsInBounds(int minX, int maxX, int minZ, int maxZ)
    {
        EnsureLoaded();
        var list = new List<(long, PlannedChain, float)>();
        foreach (var rec in _networkCache.Values)
        {
            if (rec.IsPlot) continue;
            if (rec.MaxX < minX || rec.MinX > maxX || rec.MaxZ < minZ || rec.MinZ > maxZ)
                continue;
            if (TryDeserializeItem(rec, out var item) && item?.Chain is { } pc &&
                (pc.Profile.HasWater || pc.Profile.LevelElevation))
            {
                list.Add((rec.Id, pc, rec.BuiltSurfaceY));
            }
        }
        return list;
    }

    private const int CellBytes = 9;

    private static byte[] RawCells(NetworkRecord rec)
    {
        if (string.IsNullOrEmpty(rec.CompressedDiff)) return [];
        try
        {
            return Decompress(Convert.FromBase64String(rec.CompressedDiff));
        }
        catch (Exception e) when (e is FormatException or InvalidDataException)
        {
            return [];
        }
    }

    private static List<StoredVoxelDiff> DecodeDiffs(NetworkRecord rec)
    {
        var raw = RawCells(rec);
        var list = new List<StoredVoxelDiff>(raw.Length / CellBytes);
        byte[] fills = [];
        if (!string.IsNullOrEmpty(rec.CompressedOldFills))
        {
            try
            {
                fills = Decompress(Convert.FromBase64String(rec.CompressedOldFills));
            }
            catch (Exception e) when (e is FormatException or InvalidDataException)
            {
            }
        }
        for (var off = 0; off + CellBytes <= raw.Length; off += CellBytes)
        {
            var material = raw[off + 6];
            // Earlier versions didn't note how full a cell was: ground was taken for full, and a block's fill is its paint.
            var fill = list.Count < fills.Length ? fills[list.Count] : material is > 0 and < 128 ? (byte)255 : (byte)0;
            list.Add(new StoredVoxelDiff(
                rec.DiffOriginX + (raw[off] | (raw[off + 1] << 8)),
                rec.DiffOriginY + (raw[off + 2] | (raw[off + 3] << 8)),
                rec.DiffOriginZ + (raw[off + 4] | (raw[off + 5] << 8)),
                Voxel.Of(material, fill),
                raw[off + 7],
                (raw[off + 8] & 2) != 0));
        }
        return list;
    }

    private static void PackDiffs(NetworkRecord rec, IReadOnlyCollection<StoredVoxelDiff> diffs)
    {
        rec.CompressedDiff = rec.CompressedOldFills = "";
        if (diffs.Count == 0) return;
        // Neighbours next to each other: that packs to a fraction.
        var sorted = diffs.ToArray();
        Array.Sort(sorted, static (a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Z != b.Z ? a.Z.CompareTo(b.Z) : a.Y.CompareTo(b.Y));
        var (ox, oy, oz) = (sorted[0].X, sorted.Min(d => d.Y), sorted.Min(d => d.Z));
        (rec.DiffOriginX, rec.DiffOriginY, rec.DiffOriginZ) = (ox, oy, oz);
        (rec.DiffSizeX, rec.DiffSizeY, rec.DiffSizeZ) = (sorted[^1].X - ox + 1, sorted.Max(d => d.Y) - oy + 1, sorted.Max(d => d.Z) - oz + 1);
        var raw = new byte[sorted.Length * CellBytes];
        var fills = new byte[sorted.Length];
        var off = 0;
        for (var i = 0; i < sorted.Length; i++)
        {
            var d = sorted[i];
            int dx = d.X - ox, dy = d.Y - oy, dz = d.Z - oz;
            raw[off++] = (byte)dx;
            raw[off++] = (byte)(dx >> 8);
            raw[off++] = (byte)dy;
            raw[off++] = (byte)(dy >> 8);
            raw[off++] = (byte)dz;
            raw[off++] = (byte)(dz >> 8);
            raw[off++] = d.Old.Material;
            raw[off++] = d.PlacedMaterial;
            raw[off++] = (byte)(d.PlacedWater ? 2 : 0);
            fills[i] = d.Old.Fill;
        }
        rec.CompressedDiff = Convert.ToBase64String(Compress(raw));
        rec.CompressedOldFills = Convert.ToBase64String(Compress(fills));
    }

    private static void Measure(NetworkRecord rec)
    {
        if (rec.DiffSizeX > 0) return;
        int x = 0, y = 0, z = 0;
        var raw = RawCells(rec);
        for (var off = 0; off + CellBytes <= raw.Length; off += CellBytes)
        {
            x = Math.Max(x, raw[off] | (raw[off + 1] << 8));
            y = Math.Max(y, raw[off + 2] | (raw[off + 3] << 8));
            z = Math.Max(z, raw[off + 4] | (raw[off + 5] << 8));
        }
        (rec.DiffSizeX, rec.DiffSizeY, rec.DiffSizeZ) = (x + 1, y + 1, z + 1);
    }

    private static bool Near(NetworkRecord rec, CellBox box)
    {
        if (string.IsNullOrEmpty(rec.CompressedDiff)) return false;
        Measure(rec);
        return rec.DiffOriginX < box.X + box.SizeX && rec.DiffOriginX + rec.DiffSizeX > box.X &&
               rec.DiffOriginY < box.Y + box.SizeY && rec.DiffOriginY + rec.DiffSizeY > box.Y &&
               rec.DiffOriginZ < box.Z + box.SizeZ && rec.DiffOriginZ + rec.DiffSizeZ > box.Z;
    }

    /// <summary>Notes a build: takes out the items it replaced or deleted, and adds the new ones.</summary>
    /// <param name="given">Cells of the replaced items that stay in the world and belong to another item now.</param>
    public void RecordBlueprintBuild(
        long journalId,
        IReadOnlyCollection<long> replacedEntryIds,
        List<BuiltItemCapture> captures,
        IReadOnlyList<(long EntryId, StoredVoxelDiff Cell)>? given = null)
    {
        EnsureLoaded();
        FootprintBook? fpBook = null;
        NetworkBook? netBook = null;
        try
        {
            fpBook = WorldData.Get<FootprintBook>(FootprintsKey);
            netBook = WorldData.Get<NetworkBook>(NetworkKey);
            if (netBook.NextId > _nextLocalId) _nextLocalId = netBook.NextId;
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or InvalidDataException)
        {
            log.Warn($"the built items can't be kept with this world: {e.Message}");
        }

        // Another player may have built since the plan was worked out, so this is done afresh.
        var taken = TakeOut(replacedEntryIds);
        foreach (var (to, cell) in given ?? [])
        {
            if (!_networkCache.TryGetValue(to, out var rec)) continue;
            if (!taken.Changed.TryGetValue(to, out var list)) taken.Changed[to] = list = DecodeDiffs(rec);
            list.Add(cell);
        }

        // What an undo has to bring back.
        var removed = new List<NetworkRecord>();
        foreach (var id in replacedEntryIds)
            if (_networkCache.Remove(id, out var rec))
            {
                removed.Add(rec);
                _rawCells.Remove(rec);
                netBook?.Entries.RemoveAll(e => e.Id == id);
            }
        var changed = Change(taken.Changed, netBook);
        var footprints = fpBook?.Records.Where(r => r.EntryId != 0 && replacedEntryIds.Contains(r.EntryId)).ToList() ?? [];
        if (footprints.Count > 0) fpBook!.Records.RemoveAll(footprints.Contains);
        if (journalId != 0)
        {
            if (removed.Count > 0) _removedByJournal[journalId] = removed;
            if (footprints.Count > 0) _removedFootprintsByJournal[journalId] = footprints;
            if (changed.Count > 0) _changedByJournal[journalId] = changed;
        }

        var build = 0L;
        if (journalId != 0 && !_builds.TryGetValue(journalId, out build)) _builds[journalId] = build = ++_lastBuild;
        foreach (var cap in captures)
        {
            if (PackNetworkRecord(_nextLocalId, build, cap) is not { } rec) continue;
            _nextLocalId++;
            cap.EntryId = rec.Id;
            _networkCache[rec.Id] = rec;
            netBook?.Entries.Add(rec);
        }

        if (netBook is not null)
        {
            netBook.NextId = _nextLocalId;
            WorldData.Set(NetworkKey, netBook);
        }
        if (fpBook is not null && footprints.Count > 0)
        {
            WorldData.Set(FootprintsKey, fpBook);
            ReadOldFootprints(fpBook);
        }
    }

    /// <summary>Gives built items what was set for them anew when that changes none of their cells. False if there is no such item,
    /// or something else would have to be noted too.</summary>
    public bool NoteAnew(List<BuiltItemCapture> captures)
    {
        EnsureLoaded();
        var told = new List<NetworkRecord>();
        foreach (var cap in captures)
        {
            var id = cap.Plot?.ReplacingEntryId ?? cap.Chain!.ReplacingEntryId;
            if (!_networkCache.TryGetValue(id, out var rec) || PackNetworkRecord(id, rec.JournalId, cap) is not { } now) return false;
            if (now.SerializedGeometry != rec.SerializedGeometry || now.StyleName != rec.StyleName || now.Name != rec.Name) told.Add(now);
        }
        if (told.Count == 0) return false;
        foreach (var now in told) Note(_networkCache[now.Id], now);
        try
        {
            var book = WorldData.Get<NetworkBook>(NetworkKey);
            foreach (var now in told)
                if (book.Entries.Find(e => e.Id == now.Id) is { } kept) Note(kept, now);
            WorldData.Set(NetworkKey, book);
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or InvalidDataException)
        {
            log.Warn($"the built items can't be kept with this world: {e.Message}");
        }
        return true;

        static void Note(NetworkRecord rec, NetworkRecord now)
        {
            (rec.StyleName, rec.Name, rec.SerializedGeometry) = (now.StyleName, now.Name, now.SerializedGeometry);
            (rec.MinX, rec.MaxX, rec.MinZ, rec.MaxZ) = (now.MinX, now.MaxX, now.MinZ, now.MaxZ);
        }
    }

    /// <summary>Gives items other cells, as new records, so that the old ones can come back.</summary>
    private List<(NetworkRecord Was, NetworkRecord Now)> Change(Dictionary<long, List<StoredVoxelDiff>> cells, NetworkBook? book)
    {
        var changed = new List<(NetworkRecord Was, NetworkRecord Now)>();
        foreach (var (id, list) in cells)
        {
            if (!_networkCache.TryGetValue(id, out var was)) continue;
            var now = was.Copy();
            PackDiffs(now, list);
            Swap(was, now, book);
            changed.Add((was, now));
        }
        return changed;
    }

    private void Swap(NetworkRecord was, NetworkRecord now, NetworkBook? book)
    {
        _networkCache[now.Id] = now;
        _rawCells.Remove(was);
        var at = book?.Entries.FindIndex(e => e.Id == now.Id) ?? -1;
        if (at >= 0) book!.Entries[at] = now;
    }

    /// <summary>Takes back what a build noted, once it was undone: its items go, and the ones it replaced or changed are as they were.</summary>
    public void RemoveJournal(long journalId)
    {
        if (journalId == 0) return;
        EnsureLoaded();
        _removedByJournal.Remove(journalId, out var restoredEntries);
        _removedFootprintsByJournal.Remove(journalId, out var restoredFootprints);
        _changedByJournal.Remove(journalId, out var changedEntries);

        FootprintBook? fpBook = null;
        NetworkBook? netBook = null;
        try
        {
            fpBook = WorldData.Get<FootprintBook>(FootprintsKey);
            netBook = WorldData.Get<NetworkBook>(NetworkKey);
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or InvalidDataException)
        {
        }

        foreach (var (was, now) in changedEntries ?? [])
            if (_networkCache.TryGetValue(now.Id, out var current) && ReferenceEquals(current, now))
            {
                (was.Locked, was.Name) = (now.Locked, now.Name);
                Swap(now, was, netBook);
            }

        var gone = BuiltBy(journalId).ToList();
        _builds.Remove(journalId);
        // Another player may have built on it in the meantime.
        Change(TakeOut([.. gone.Select(r => r.Id)]).Changed, netBook);
        foreach (var rec in gone)
        {
            _networkCache.Remove(rec.Id);
            _rawCells.Remove(rec);
        }
        netBook?.Entries.RemoveAll(e => gone.Exists(g => g.Id == e.Id));
        foreach (var rec in restoredEntries ?? [])
        {
            _networkCache[rec.Id] = rec;
            netBook?.Entries.Add(rec);
        }

        if (netBook is not null) WorldData.Set(NetworkKey, netBook);
        if (fpBook is not null && restoredFootprints is { Count: > 0 })
        {
            fpBook.Records.AddRange(restoredFootprints);
            WorldData.Set(FootprintsKey, fpBook);
            ReadOldFootprints(fpBook);
        }
    }

    private void EnsureLoaded()
    {
        var currentWorld = Saves.Available ? Saves.WorldId : null;
        // Without the world's data, what was built since is still known.
        if (_loadedWorldId == currentWorld && (_loaded || _networkCache.Count > 0))
            return;

        var tellFailure = _loadedWorldId != currentWorld;
        _loaded = true;
        if (_loadedWorldId is not null) _builds.Clear();
        _loadedWorldId = currentWorld; // null until a new world is saved for the first time
        _oldColumns.Clear();
        _withoutCells.Clear();
        _networkCache.Clear();
        _rawCells.Clear();
        _removedByJournal.Clear();
        _removedFootprintsByJournal.Clear();
        _changedByJournal.Clear();
        _nextLocalId = 1;

        try
        {
            if (WorldData.TryGet<NetworkBook>(NetworkKey, out var netBook) && netBook is not null)
            {
                _nextLocalId = Math.Max(1, netBook.NextId);
                foreach (var e in netBook.Entries)
                {
                    // Earlier versions took the bounds from the points alone, without the width and the curves.
                    if (TryDeserializeItem(e, out var item) && BoundsOf(item!.Chain, item.Plot) is { } b)
                        (e.MinX, e.MaxX, e.MinZ, e.MaxZ) = b;
                    _networkCache[e.Id] = e;
                    if (e.Id >= _nextLocalId) _nextLocalId = e.Id + 1;
                    _lastBuild = Math.Max(_lastBuild, e.JournalId);
                }
                if (_networkCache.Count > 0)
                    log.Info($"loaded {_networkCache.Count} City Planner network item(s) from WorldData");
            }
            if (WorldData.TryGet<FootprintBook>(FootprintsKey, out var book) && book is not null)
                ReadOldFootprints(book);
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or InvalidDataException)
        {
            _loaded = false;
            if (tellFailure) log.Info($"could not load City Planner data from WorldData ({e.Message})");
        }
    }

    /// <summary>Earlier versions kept the columns of each item too. They matter only for items without their cells.</summary>
    private void ReadOldFootprints(FootprintBook book)
    {
        _oldColumns.Clear();
        _withoutCells.Clear();
        foreach (var rec in book.Records)
        {
            if (string.IsNullOrEmpty(rec.CompressedColumns)) continue;
            if (_networkCache.TryGetValue(rec.EntryId, out var item))
            {
                if (!string.IsNullOrEmpty(item.CompressedDiff)) continue;
                _withoutCells.Add(rec.EntryId);
            }
            try
            {
                var raw = Decompress(Convert.FromBase64String(rec.CompressedColumns));
                for (var off = 0; off + 8 <= raw.Length; off += 8)
                {
                    var key = (rec.MinX + (raw[off] | (raw[off + 1] << 8)), rec.MinZ + (raw[off + 2] | (raw[off + 3] << 8)));
                    int lo = (short)(raw[off + 4] | (raw[off + 5] << 8)), hi = (short)(raw[off + 6] | (raw[off + 7] << 8));
                    _oldColumns[key] = _oldColumns.TryGetValue(key, out var prev) ? (Math.Min(prev.YLo, lo), Math.Max(prev.YHi, hi)) : (lo, hi);
                }
            }
            catch (Exception e) when (e is FormatException or InvalidDataException)
            {
            }
        }
    }

    private static (int MinX, int MaxX, int MinZ, int MaxZ)? BoundsOf(PlannedChain? chain, PlannedPlot? plot)
    {
        if (chain is not null && RoadGeometry.TryBoundsMulti([chain], out var x0, out var x1, out var z0, out var z1)) return (x0, x1, z0, z1);
        if (plot is not null && PlotGeometry.TryBoundsMulti([plot], out x0, out x1, out z0, out z1)) return (x0, x1, z0, z1);
        return null;
    }

    private static NetworkRecord? PackNetworkRecord(long entryId, long journalId, BuiltItemCapture cap)
    {
        if (BoundsOf(cap.Chain, cap.Plot) is not { } bounds) return null;
        var rec = new NetworkRecord
        {
            Id = entryId,
            JournalId = journalId,
            IsPlot = cap.Plot is not null,
            StyleName = cap.Plot?.StyleName ?? cap.Chain!.StyleName,
            Name = cap.Plot?.Name ?? cap.Chain!.Name,
            MinX = bounds.MinX,
            MaxX = bounds.MaxX,
            MinZ = bounds.MinZ,
            MaxZ = bounds.MaxZ,
            SerializedGeometry = cap.Plot is { } plot ? SerializePlot(plot) : SerializeChain(cap.Chain!),
            BuiltSurfaceY = cap.BuiltSurfaceY,
        };
        PackDiffs(rec, cap.Diffs);
        return rec;
    }

    /// <summary>A planned item as text, the way built ones are saved.</summary>
    public static string Write(PlannedChain chain) => SerializeChain(chain);

    public static string Write(PlannedPlot plot) => SerializePlot(plot);

    public static BuiltNetworkItem? Read(bool plot, string style, string name, string text) =>
        TryDeserializeItem(new NetworkRecord { IsPlot = plot, StyleName = style, Name = name, SerializedGeometry = text }, out var item) ? item : null;

    private static string SerializeChain(PlannedChain pc) =>
        pc.Reach > 0 ? string.Join("\t", ShapeOf(pc), pc.Reach.ToString(CultureInfo.InvariantCulture)) : ShapeOf(pc);

    private static string ShapeOf(PlannedChain pc)
    {
        var p = pc.Profile;
        var flags = (p.LevelElevation ? 1 : 0) | (p.SealEnds ? 2 : 0) | (pc.HugTerrain ? 4 : 0) | (pc.LevelEnds ? 8 : 0);
        var boxes = string.Join(";", p.Boxes.Select(b => b.Clamped().Format()));
        var bridge = p.Bridge is not null ? p.Bridge.Format() : "";
        var pts = string.Join(";", pc.Chain.Points.Select(pt => $"{pt.CellX},{pt.CellZ}"));
        var ctrls = string.Join(";", Enumerable.Range(0, pc.Chain.SegmentCount).Select(i =>
            pc.Chain.ControlAt(i) is { } c ? $"{c.CellX},{c.CellZ}" : "-"));
        return string.Join("\t",
            p.FallbackMaterial.ToString(CultureInfo.InvariantCulture),
            flags.ToString(CultureInfo.InvariantCulture),
            boxes,
            bridge,
            pts,
            ctrls,
            pc.HeightCells.ToString(CultureInfo.InvariantCulture) + (pc.Level is { } level ? "," + level.ToString(CultureInfo.InvariantCulture) : ""));
    }

    private static int? LevelIn(string raw) => int.TryParse(raw, CultureInfo.InvariantCulture, out var level) && level >= 0 ? level : null;

    private static string SerializePlot(PlannedPlot pp, bool named = true)
    {
        var profStr = pp.Profile.FormatData(named);
        var pts = string.Join(";", pp.Shape.Points.Select(pt => $"{pt.CellX},{pt.CellZ}"));
        return string.Join("\t",
            pp.Profile.FallbackMaterial.ToString(CultureInfo.InvariantCulture),
            pp.Shape.IsRectangle ? "1" : "0",
            pp.Shape.FormatGates(),
            profStr,
            pts) + (pp.Level is { } level ? "\t" + level.ToString(CultureInfo.InvariantCulture) : "");
    }

    private static bool TryDeserializeItem(NetworkRecord rec, out BuiltNetworkItem? item)
    {
        item = null;
        if (string.IsNullOrEmpty(rec.SerializedGeometry)) return false;
        var parts = rec.SerializedGeometry.Split('\t');
        if (rec.IsPlot)
        {
            if (parts.Length < 5) return false;
            if (!byte.TryParse(parts[0], CultureInfo.InvariantCulture, out var fb)) return false;
            var isRect = parts[1] == "1";
            if (PlotShape.ParseGates(parts[2]) is not { } gates) return false;
            if (!PlotProfile.TryParseData(parts[3], fb, out var prof) || prof is null) return false;
            var pts = ParsePoints(parts[4]);
            if (pts.Count < 3) return false;
            item = new BuiltNetworkItem(rec.Id, null, new PlannedPlot(prof, new PlotShape(isRect, pts, gates), rec.StyleName, level: parts.Length > 5 ? LevelIn(parts[5]) : null) { Name = rec.Name ?? "" }, rec.Locked);
            return true;
        }
        else
        {
            if (parts.Length < 6) return false;
            if (!byte.TryParse(parts[0], CultureInfo.InvariantCulture, out var fb)) return false;
            if (!int.TryParse(parts[1], CultureInfo.InvariantCulture, out var flags)) return false;
            var boxToks = parts[2].Split(';', StringSplitOptions.RemoveEmptyEntries);
            var boxes = new List<CrossSectionBox>(boxToks.Length);
            foreach (var bt in boxToks)
                if (CrossSectionBox.TryParse(bt, out var b) && b is not null) boxes.Add(b);
            if (boxes.Count == 0) return false;
            BridgeSpec? bridge = null;
            if (!string.IsNullOrEmpty(parts[3]) && BridgeSpec.TryParse(parts[3], out var br))
                bridge = br;
            var pts = ParsePoints(parts[4]);
            if (pts.Count < 2) return false;
            var segCount = pts.Count - 1;
            var ctrls = new List<RoadPoint?>(segCount);
            var ctrlToks = parts[5].Split(';', StringSplitOptions.None);
            for (var i = 0; i < segCount; i++)
            {
                if (i < ctrlToks.Length && ctrlToks[i] != "-" && TryParsePoint(ctrlToks[i], out var cp))
                    ctrls.Add(cp);
                else
                    ctrls.Add(null);
            }
            var profile = new RoadProfile(fb, boxes, levelElevation: (flags & 1) != 0, sealEnds: (flags & 2) != 0, bridge: bridge);
            // Its height, and after that its elevation if it has one of its own.
            var heights = parts.Length > 6 ? parts[6].Split(',') : [];
            var height = heights.Length > 0 && int.TryParse(heights[0], CultureInfo.InvariantCulture, out var cells) ? cells : 0;
            var reach = parts.Length > 7 && int.TryParse(parts[7], CultureInfo.InvariantCulture, out var along) ? Math.Max(0, along) : PlannedChain.Whole;
            item = new BuiltNetworkItem(rec.Id, new PlannedChain(profile, (flags & 4) != 0, new RoadChain(pts, ctrls), rec.StyleName,
                heightCells: height, levelEnds: (flags & 8) != 0, level: heights.Length > 1 ? LevelIn(heights[1]) : null) { Reach = reach, Name = rec.Name ?? "" }, null, rec.Locked);
            return true;
        }
    }

    private static List<RoadPoint> ParsePoints(string raw)
    {
        var list = new List<RoadPoint>();
        foreach (var tok in raw.Split(';', StringSplitOptions.RemoveEmptyEntries))
            if (TryParsePoint(tok, out var pt)) list.Add(pt);
        return list;
    }

    private static bool TryParsePoint(string tok, out RoadPoint pt)
    {
        pt = default;
        var comma = tok.IndexOf(',');
        if (comma <= 0) return false;
        if (!int.TryParse(tok.AsSpan(0, comma), CultureInfo.InvariantCulture, out var x)) return false;
        if (!int.TryParse(tok.AsSpan(comma + 1), CultureInfo.InvariantCulture, out var z)) return false;
        pt = new RoadPoint(x, z);
        return true;
    }

    private static byte[] Compress(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var deflate = new DeflateStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            deflate.Write(data, 0, data.Length);
        return ms.ToArray();
    }

    private static byte[] Decompress(byte[] compressed)
    {
        using var src = new MemoryStream(compressed);
        using var deflate = new DeflateStream(src, CompressionMode.Decompress);
        using var dst = new MemoryStream();
        deflate.CopyTo(dst);
        return dst.ToArray();
    }
}
