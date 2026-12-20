using System.IO.Compression;
using Kiln;

namespace CityPlanner;

/// <summary>
/// Persists the voxel footprints built by City Planner in Kiln's per-world <see cref="WorldData"/> so future roads,
/// canals, and plots can safely cut through previously planner-built curbs, sidewalks, and quay walls to form clean
/// intersections while still protecting all hand-built player houses and structures. Tick thread.
/// </summary>
internal sealed class PlannerRegistry(Logger log)
{
    private const string WorldDataKey = "city-planner.footprints";
    private const int MaxStoredRecords = 256;

    public sealed class FootprintRecord
    {
        public long JournalId { get; set; }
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

    private string? _loadedWorldId;
    private readonly Dictionary<(int X, int Z), (int YLo, int YHi)> _owned = [];

    /// <summary>True when voxel (cx, cy, cz) belongs to a previously City Planner-built road, canal, or plot.</summary>
    public bool IsPlannerOwned(int cx, int cy, int cz)
    {
        EnsureLoaded();
        if (!_owned.TryGetValue((cx, cz), out var range))
            return false;
        return cy >= range.YLo - 1 && cy <= range.YHi + 1;
    }

    /// <summary>Records the (X, Z) vertical extents written by a successful City Planner build and persists to WorldData.</summary>
    public void RecordBuild(long journalId, string kind, Dictionary<(int X, int Z), (int YLo, int YHi)> columns)
    {
        if (columns.Count == 0) return;
        EnsureLoaded();

        int minX = int.MaxValue, maxX = int.MinValue, minZ = int.MaxValue, maxZ = int.MinValue;
        foreach (var (cx, cz) in columns.Keys)
        {
            if (cx < minX) minX = cx;
            if (cx > maxX) maxX = cx;
            if (cz < minZ) minZ = cz;
            if (cz > maxZ) maxZ = cz;
        }

        // Pack each column as 8 bytes: ushort dx, ushort dz, short yLo, short yHi (clipped to signed 16-bit).
        var spanX = maxX - minX;
        var spanZ = maxZ - minZ;
        if (spanX > ushort.MaxValue || spanZ > ushort.MaxValue) return;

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

            MergeOwned((cx, cz), yLo, yHi);
        }

        var record = new FootprintRecord
        {
            JournalId = journalId,
            Kind = kind,
            MinX = minX,
            MaxX = maxX,
            MinZ = minZ,
            MaxZ = maxZ,
            CompressedColumns = Convert.ToBase64String(Compress(raw)),
        };

        try
        {
            var book = WorldData.Get<FootprintBook>(WorldDataKey);
            book.Records.Add(record);
            if (book.Records.Count > MaxStoredRecords)
                book.Records.RemoveRange(0, book.Records.Count - MaxStoredRecords);
            WorldData.Set(WorldDataKey, book);
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            // WorldData unavailable in this environment; in-memory ownership cache still works for this session.
        }
    }

    /// <summary>Removes an undone build's footprint record from WorldData and rebuilds the in-memory lookup.</summary>
    public void RemoveJournal(long journalId)
    {
        if (journalId == 0) return;
        try
        {
            if (WorldData.TryGet<FootprintBook>(WorldDataKey, out var book) && book is not null)
            {
                var removed = book.Records.RemoveAll(r => r.JournalId == journalId);
                if (removed > 0)
                {
                    WorldData.Set(WorldDataKey, book);
                    RebuildCache(book);
                }
            }
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            // Ignore when saves are unavailable.
        }
    }

    private void EnsureLoaded()
    {
        var currentWorld = Saves.Available ? Saves.WorldId : null;
        if (_loadedWorldId == currentWorld && _loadedWorldId is not null)
            return;

        _loadedWorldId = currentWorld;
        _owned.Clear();
        if (currentWorld is null) return;

        try
        {
            if (WorldData.TryGet<FootprintBook>(WorldDataKey, out var book) && book is not null)
            {
                RebuildCache(book);
                if (book.Records.Count > 0)
                    log.Info($"loaded {book.Records.Count} City Planner build footprint(s) ({_owned.Count} cols) from WorldData");
            }
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or InvalidDataException)
        {
            log.Info($"could not load City Planner footprints from WorldData ({e.Message})");
        }
    }

    private void RebuildCache(FootprintBook book)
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
                // Skip any corrupt entry cleanly.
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
