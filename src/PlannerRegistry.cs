using System.Globalization;
using System.IO.Compression;
using Kiln;

namespace CityPlanner;

/// <summary>
/// Persists both (1) voxel footprints built by City Planner so future roads/canals can cleanly intersect previously
/// planner-built curbs/sidewalks/quays while protecting hand-built player houses, and (2) the editable Network graph
/// of previously built roads, canals, bridges, and plots with compressed pre-build diffs so players can inspect,
/// restyle, reposition, or remove built edges via the Network map overlay. Tick thread.
/// </summary>
internal sealed class PlannerRegistry(Logger log)
{
    private const string FootprintsKey = "city-planner.footprints";
    private const string NetworkKey = "city-planner.network";
    private const int MaxStoredRecords = 256;

    public readonly record struct StoredVoxelDiff(
        int X,
        int Y,
        int Z,
        byte OldMaterial,
        byte PlacedMaterial,
        bool OldWater,
        bool PlacedWater);

    public sealed class BuiltItemCapture(
        PlannedChain? chain,
        PlannedPlot? plot,
        List<StoredVoxelDiff> diffs,
        Dictionary<(int X, int Z), (int YLo, int YHi)> columns)
    {
        public PlannedChain? Chain { get; } = chain;
        public PlannedPlot? Plot { get; } = plot;
        public List<StoredVoxelDiff> Diffs { get; } = diffs;
        public Dictionary<(int X, int Z), (int YLo, int YHi)> Columns { get; } = columns;
        public float BuiltSurfaceY { get; set; }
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
        public float BuiltSurfaceY { get; set; }
    }

    public sealed class NetworkBook
    {
        public long NextId { get; set; } = 1;
        public List<NetworkRecord> Entries { get; set; } = [];
    }

    private string? _loadedWorldId;
    private readonly Dictionary<(int X, int Z), (int YLo, int YHi)> _owned = [];
    private readonly Dictionary<long, NetworkRecord> _networkCache = [];
    private readonly Dictionary<long, List<NetworkRecord>> _removedByJournal = [];
    private readonly Dictionary<long, List<FootprintRecord>> _removedFootprintsByJournal = [];
    private long _nextLocalId = 1;

    /// <summary>True when voxel (cx, cy, cz) belongs to a previously City Planner-built road, canal, bridge, or plot.</summary>
    public bool IsPlannerOwned(int cx, int cy, int cz)
    {
        EnsureLoaded();
        if (!_owned.TryGetValue((cx, cz), out var range))
            return false;
        return cy >= range.YLo - 1 && cy <= range.YHi + 1;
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

    public bool TryGetRecord(long entryId, out NetworkRecord? record)
    {
        EnsureLoaded();
        return _networkCache.TryGetValue(entryId, out record);
    }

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

    public static List<StoredVoxelDiff> DecodeDiffs(NetworkRecord rec)
    {
        var list = new List<StoredVoxelDiff>();
        if (string.IsNullOrEmpty(rec.CompressedDiff)) return list;
        try
        {
            var raw = Decompress(Convert.FromBase64String(rec.CompressedDiff));
            list.Capacity = raw.Length / 9;
            for (var off = 0; off + 9 <= raw.Length; off += 9)
            {
                var dx = raw[off] | (raw[off + 1] << 8);
                var dy = raw[off + 2] | (raw[off + 3] << 8);
                var dz = raw[off + 4] | (raw[off + 5] << 8);
                var oldMat = raw[off + 6];
                var newMat = raw[off + 7];
                var fl = raw[off + 8];
                list.Add(new StoredVoxelDiff(
                    rec.DiffOriginX + dx,
                    rec.DiffOriginY + dy,
                    rec.DiffOriginZ + dz,
                    oldMat,
                    newMat,
                    (fl & 1) != 0,
                    (fl & 2) != 0));
            }
        }
        catch
        {
            // Ignore malformed diffs cleanly.
        }
        return list;
    }

    /// <summary>Records legacy single-footprint build (for single-tool paths without network items).</summary>
    public void RecordBuild(long journalId, string kind, Dictionary<(int X, int Z), (int YLo, int YHi)> columns)
    {
        if (columns.Count == 0) return;
        EnsureLoaded();
        var rec = PackFootprint(journalId, entryId: 0, kind, columns);
        if (rec is null) return;
        foreach (var (key, range) in columns)
            MergeOwned(key, range.YLo, range.YHi);

        try
        {
            var book = WorldData.Get<FootprintBook>(FootprintsKey);
            book.Records.Add(rec);
            if (book.Records.Count > MaxStoredRecords)
                book.Records.RemoveRange(0, book.Records.Count - MaxStoredRecords);
            WorldData.Set(FootprintsKey, book);
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
        }
    }

    /// <summary>Records a full blueprint build: removes any replaced network entries, adds new entries + footprints, and persists.</summary>
    public void RecordBlueprintBuild(
        long journalId,
        IReadOnlyCollection<long> replacedEntryIds,
        List<BuiltItemCapture> captures)
    {
        EnsureLoaded();

        var removedEntries = new List<NetworkRecord>();
        var removedFootprints = new List<FootprintRecord>();

        FootprintBook? fpBook = null;
        NetworkBook? netBook = null;
        try
        {
            fpBook = WorldData.Get<FootprintBook>(FootprintsKey);
            netBook = WorldData.Get<NetworkBook>(NetworkKey);
            if (netBook.NextId > _nextLocalId) _nextLocalId = netBook.NextId;
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
        }

        // Remove any replaced/removed network entries first (remembering them in case the player hits Undo!).
        if (replacedEntryIds.Count > 0)
        {
            foreach (var rid in replacedEntryIds)
            {
                if (_networkCache.Remove(rid, out var oldRec))
                    removedEntries.Add(oldRec);
                if (netBook is not null)
                    netBook.Entries.RemoveAll(e => e.Id == rid);
                if (fpBook is not null)
                {
                    for (var i = fpBook.Records.Count - 1; i >= 0; i--)
                    {
                        if (fpBook.Records[i].EntryId == rid)
                        {
                            removedFootprints.Add(fpBook.Records[i]);
                            fpBook.Records.RemoveAt(i);
                        }
                    }
                }
            }
            if (journalId != 0 && removedEntries.Count > 0)
                _removedByJournal[journalId] = removedEntries;
            if (journalId != 0 && removedFootprints.Count > 0)
                _removedFootprintsByJournal[journalId] = removedFootprints;
        }

        // Add newly built items.
        for (var i = 0; i < captures.Count; i++)
        {
            var cap = captures[i];
            if (cap.Chain is null && cap.Plot is null) continue;

            var entryId = _nextLocalId++;
            var netRec = PackNetworkRecord(entryId, journalId, cap);
            if (netRec is not null)
            {
                _networkCache[entryId] = netRec;
                if (netBook is not null)
                {
                    netBook.NextId = _nextLocalId;
                    netBook.Entries.Add(netRec);
                    if (netBook.Entries.Count > MaxStoredRecords)
                    {
                        var dropped = netBook.Entries[0];
                        netBook.Entries.RemoveAt(0);
                        _networkCache.Remove(dropped.Id);
                    }
                }
            }

            if (cap.Columns.Count > 0)
            {
                var kind = cap.Plot is not null ? "plot" : cap.Chain!.Profile.IsBridge ? "bridge" : cap.Chain.Profile.HasWater ? "canal" : "road";
                var fpRec = PackFootprint(journalId, entryId, kind, cap.Columns);
                if (fpRec is not null && fpBook is not null)
                {
                    fpBook.Records.Add(fpRec);
                    if (fpBook.Records.Count > MaxStoredRecords)
                        fpBook.Records.RemoveRange(0, fpBook.Records.Count - MaxStoredRecords);
                }
                foreach (var (key, range) in cap.Columns)
                    MergeOwned(key, range.YLo, range.YHi);
            }
        }

        if (fpBook is not null)
        {
            if (replacedEntryIds.Count > 0) RebuildFootprintCache(fpBook);
            try { WorldData.Set(FootprintsKey, fpBook); } catch { }
        }
        if (netBook is not null)
        {
            netBook.NextId = _nextLocalId;
            try { WorldData.Set(NetworkKey, netBook); } catch { }
        }
    }

    /// <summary>Reverts footprint &amp; network records for an undone journal (restoring any entries it had replaced/removed).</summary>
    public void RemoveJournal(long journalId)
    {
        if (journalId == 0) return;
        EnsureLoaded();

        // Restore any entries that this journal had replaced/deleted.
        _removedByJournal.Remove(journalId, out var restoredEntries);
        _removedFootprintsByJournal.Remove(journalId, out var restoredFootprints);

        // Update in-memory network cache first.
        var toRemoveIds = new List<long>();
        foreach (var (id, rec) in _networkCache)
            if (rec.JournalId == journalId) toRemoveIds.Add(id);
        foreach (var id in toRemoveIds)
            _networkCache.Remove(id);
        if (restoredEntries is not null)
            foreach (var r in restoredEntries)
                _networkCache[r.Id] = r;

        try
        {
            if (WorldData.TryGet<FootprintBook>(FootprintsKey, out var fpBook) && fpBook is not null)
            {
                var changed = fpBook.Records.RemoveAll(r => r.JournalId == journalId) > 0;
                if (restoredFootprints is { Count: > 0 })
                {
                    fpBook.Records.AddRange(restoredFootprints);
                    changed = true;
                }
                if (changed)
                {
                    WorldData.Set(FootprintsKey, fpBook);
                    RebuildFootprintCache(fpBook);
                }
            }

            if (WorldData.TryGet<NetworkBook>(NetworkKey, out var netBook) && netBook is not null)
            {
                var changed = netBook.Entries.RemoveAll(e => e.JournalId == journalId) > 0;
                if (restoredEntries is { Count: > 0 })
                {
                    netBook.Entries.AddRange(restoredEntries);
                    changed = true;
                }
                if (changed)
                    WorldData.Set(NetworkKey, netBook);
            }
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
        }
    }

    private void EnsureLoaded()
    {
        var currentWorld = Saves.Available ? Saves.WorldId : null;
        if (_loadedWorldId == currentWorld && _loadedWorldId is not null)
            return;

        _loadedWorldId = currentWorld;
        _owned.Clear();
        _networkCache.Clear();
        _removedByJournal.Clear();
        _removedFootprintsByJournal.Clear();
        _nextLocalId = 1;
        if (currentWorld is null) return;

        try
        {
            if (WorldData.TryGet<FootprintBook>(FootprintsKey, out var book) && book is not null)
            {
                RebuildFootprintCache(book);
                if (book.Records.Count > 0)
                    log.Info($"loaded {book.Records.Count} City Planner build footprint(s) ({_owned.Count} cols) from WorldData");
            }
            if (WorldData.TryGet<NetworkBook>(NetworkKey, out var netBook) && netBook is not null)
            {
                _nextLocalId = Math.Max(1, netBook.NextId);
                for (var i = 0; i < netBook.Entries.Count; i++)
                {
                    var e = netBook.Entries[i];
                    _networkCache[e.Id] = e;
                    if (e.Id >= _nextLocalId) _nextLocalId = e.Id + 1;
                }
                if (_networkCache.Count > 0)
                    log.Info($"loaded {_networkCache.Count} City Planner network item(s) from WorldData");
            }
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or InvalidDataException)
        {
            log.Info($"could not load City Planner data from WorldData ({e.Message})");
        }
    }

    private void RebuildFootprintCache(FootprintBook book)
    {
        _owned.Clear();
        for (var i = 0; i < book.Records.Count; i++)
        {
            var rec = book.Records[i];
            if (string.IsNullOrEmpty(rec.CompressedColumns)) continue;
            try
            {
                var raw = Decompress(Convert.FromBase64String(rec.CompressedColumns));
                for (var off = 0; off + 8 <= raw.Length; off += 8)
                {
                    var dx = raw[off] | (raw[off + 1] << 8);
                    var dz = raw[off + 2] | (raw[off + 3] << 8);
                    var lo = (short)(raw[off + 4] | (raw[off + 5] << 8));
                    var hi = (short)(raw[off + 6] | (raw[off + 7] << 8));
                    MergeOwned((rec.MinX + dx, rec.MinZ + dz), lo, hi);
                }
            }
            catch
            {
            }
        }
    }

    private void MergeOwned((int X, int Z) key, int yLo, int yHi)
    {
        if (_owned.TryGetValue(key, out var prev))
            _owned[key] = (Math.Min(prev.YLo, yLo), Math.Max(prev.YHi, yHi));
        else
            _owned[key] = (yLo, yHi);
    }

    private static FootprintRecord? PackFootprint(long journalId, long entryId, string kind, Dictionary<(int X, int Z), (int YLo, int YHi)> columns)
    {
        int minX = int.MaxValue, maxX = int.MinValue, minZ = int.MaxValue, maxZ = int.MinValue;
        foreach (var (cx, cz) in columns.Keys)
        {
            if (cx < minX) minX = cx;
            if (cx > maxX) maxX = cx;
            if (cz < minZ) minZ = cz;
            if (cz > maxZ) maxZ = cz;
        }
        if (maxX - minX > ushort.MaxValue || maxZ - minZ > ushort.MaxValue) return null;

        var raw = new byte[columns.Count * 8];
        var off = 0;
        foreach (var ((cx, cz), (yLo, yHi)) in columns)
        {
            var dx = (ushort)(cx - minX);
            var dz = (ushort)(cz - minZ);
            var lo = (short)Math.Clamp(yLo, short.MinValue, short.MaxValue);
            var hi = (short)Math.Clamp(yHi, short.MinValue, short.MaxValue);
            raw[off++] = (byte)(dx & 0xFF);
            raw[off++] = (byte)(dx >> 8);
            raw[off++] = (byte)(dz & 0xFF);
            raw[off++] = (byte)(dz >> 8);
            raw[off++] = (byte)(lo & 0xFF);
            raw[off++] = (byte)(lo >> 8);
            raw[off++] = (byte)(hi & 0xFF);
            raw[off++] = (byte)(hi >> 8);
        }

        return new FootprintRecord
        {
            JournalId = journalId,
            EntryId = entryId,
            Kind = kind,
            MinX = minX,
            MaxX = maxX,
            MinZ = minZ,
            MaxZ = maxZ,
            CompressedColumns = Convert.ToBase64String(Compress(raw)),
        };
    }

    private static NetworkRecord? PackNetworkRecord(long entryId, long journalId, BuiltItemCapture cap)
    {
        int minX = int.MaxValue, maxX = int.MinValue, minZ = int.MaxValue, maxZ = int.MinValue;
        string serialized;
        string style;
        bool isPlot;

        if (cap.Plot is { } pp)
        {
            isPlot = true;
            style = pp.StyleName;
            foreach (var pt in pp.Shape.Points)
            {
                if (pt.CellX < minX) minX = pt.CellX;
                if (pt.CellX > maxX) maxX = pt.CellX;
                if (pt.CellZ < minZ) minZ = pt.CellZ;
                if (pt.CellZ > maxZ) maxZ = pt.CellZ;
            }
            serialized = SerializePlot(pp);
        }
        else if (cap.Chain is { } pc)
        {
            isPlot = false;
            style = pc.StyleName;
            foreach (var pt in pc.Chain.Points)
            {
                if (pt.CellX < minX) minX = pt.CellX;
                if (pt.CellX > maxX) maxX = pt.CellX;
                if (pt.CellZ < minZ) minZ = pt.CellZ;
                if (pt.CellZ > maxZ) maxZ = pt.CellZ;
            }
            serialized = SerializeChain(pc);
        }
        else
        {
            return null;
        }

        if (minX > maxX) return null;

        // Pack per-voxel diff (capped at 40,000 voxels per item so WorldData stays snappy).
        var originX = 0;
        var originY = 0;
        var originZ = 0;
        var diffB64 = "";
        if (cap.Diffs.Count > 0 && cap.Diffs.Count <= 40_000)
        {
            int dMinX = int.MaxValue, dMaxX = int.MinValue;
            int dMinY = int.MaxValue, dMaxY = int.MinValue;
            int dMinZ = int.MaxValue, dMaxZ = int.MinValue;
            for (var i = 0; i < cap.Diffs.Count; i++)
            {
                var v = cap.Diffs[i];
                if (v.X < dMinX) dMinX = v.X; if (v.X > dMaxX) dMaxX = v.X;
                if (v.Y < dMinY) dMinY = v.Y; if (v.Y > dMaxY) dMaxY = v.Y;
                if (v.Z < dMinZ) dMinZ = v.Z; if (v.Z > dMaxZ) dMaxZ = v.Z;
            }
            if (dMaxX - dMinX <= ushort.MaxValue && dMaxY - dMinY <= ushort.MaxValue && dMaxZ - dMinZ <= ushort.MaxValue)
            {
                originX = dMinX;
                originY = dMinY;
                originZ = dMinZ;
                var raw = new byte[cap.Diffs.Count * 9];
                var off = 0;
                for (var i = 0; i < cap.Diffs.Count; i++)
                {
                    var v = cap.Diffs[i];
                    var dx = (ushort)(v.X - originX);
                    var dy = (ushort)(v.Y - originY);
                    var dz = (ushort)(v.Z - originZ);
                    raw[off++] = (byte)(dx & 0xFF);
                    raw[off++] = (byte)(dx >> 8);
                    raw[off++] = (byte)(dy & 0xFF);
                    raw[off++] = (byte)(dy >> 8);
                    raw[off++] = (byte)(dz & 0xFF);
                    raw[off++] = (byte)(dz >> 8);
                    raw[off++] = v.OldMaterial;
                    raw[off++] = v.PlacedMaterial;
                    raw[off++] = (byte)((v.OldWater ? 1 : 0) | (v.PlacedWater ? 2 : 0));
                }
                diffB64 = Convert.ToBase64String(Compress(raw));
            }
        }

        return new NetworkRecord
        {
            Id = entryId,
            JournalId = journalId,
            IsPlot = isPlot,
            StyleName = style,
            MinX = minX,
            MaxX = maxX,
            MinZ = minZ,
            MaxZ = maxZ,
            SerializedGeometry = serialized,
            DiffOriginX = originX,
            DiffOriginY = originY,
            DiffOriginZ = originZ,
            CompressedDiff = diffB64,
            BuiltSurfaceY = cap.BuiltSurfaceY,
        };
    }

    private static string SerializeChain(PlannedChain pc)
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
            pc.HeightCells.ToString(CultureInfo.InvariantCulture));
    }

    private static string SerializePlot(PlannedPlot pp)
    {
        var profStr = pp.Profile.FormatData();
        var pts = string.Join(";", pp.Shape.Points.Select(pt => $"{pt.CellX},{pt.CellZ}"));
        return string.Join("\t",
            pp.Profile.FallbackMaterial.ToString(CultureInfo.InvariantCulture),
            pp.Shape.IsRectangle ? "1" : "0",
            pp.Shape.FormatGates(),
            profStr,
            pts);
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
            item = new BuiltNetworkItem(rec.Id, null, new PlannedPlot(prof, new PlotShape(isRect, pts, gates), rec.StyleName));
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
            var height = parts.Length > 6 && int.TryParse(parts[6], CultureInfo.InvariantCulture, out var cells) ? cells : 0;
            item = new BuiltNetworkItem(rec.Id, new PlannedChain(profile, (flags & 4) != 0, new RoadChain(pts, ctrls), rec.StyleName,
                heightCells: height, levelEnds: (flags & 8) != 0), null);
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
