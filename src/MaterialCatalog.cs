using Kiln;

namespace CityPlanner;

/// <summary>
/// Server-side catalog of road materials: the game's terrain road blocks (material 1..127 whose item name marks it as a
/// road) and building blocks (material 128..255 with a block item). Tick thread.
/// </summary>
internal sealed class MaterialCatalog(Logger log)
{
    private List<RoadMaterial>? _materials;
    private HashSet<byte>? _roadTerrains;
    private Dictionary<byte, uint>? _itemByMaterial;

    public IReadOnlyList<RoadMaterial> All => EnsureLoaded();

    public bool IsRoadTerrain(byte material)
    {
        EnsureLoaded();
        return _roadTerrains?.Contains(material) == true;
    }

    public uint ItemIdFor(byte material)
    {
        EnsureLoaded();
        return _itemByMaterial is not null && _itemByMaterial.TryGetValue(material, out var id) ? id : 0;
    }

    private List<RoadMaterial> EnsureLoaded()
    {
        if (_materials is not null) return _materials;
        var byMaterial = new Dictionary<byte, ItemInfo>();
        foreach (var item in Items.All)
        {
            var m = Build.MaterialOf(item.Id.Value);
            if (m is <= 0 or > 255) continue;
            var mat = (byte)m;
            if (!byMaterial.TryGetValue(mat, out var had) || (had.DisplayName is null && item.DisplayName is not null))
                byMaterial[mat] = item;
        }
        if (byMaterial.Count == 0) return [];

        var list = new List<RoadMaterial>();
        var roadTerrains = new HashSet<byte>();
        var itemByMat = new Dictionary<byte, uint>();
        foreach (var (mat, item) in byMaterial.OrderBy(e => e.Key))
        {
            itemByMat[mat] = item.Id.Value;
            var isBuilding = mat >= 128;
            var isRoadTerrain = !isBuilding && IsRoadName(item.Name, item.DisplayName);
            if (isRoadTerrain) roadTerrains.Add(mat);
            if (isRoadTerrain || isBuilding)
                list.Add(new RoadMaterial(mat, item.Id.Value, isBuilding, isRoadTerrain));
        }

        // Terrain road blocks first, then building blocks in material order.
        list.Sort((a, b) =>
        {
            var group = a.IsBuilding.CompareTo(b.IsBuilding);
            return group != 0 ? group : a.MaterialId.CompareTo(b.MaterialId);
        });

        _roadTerrains = roadTerrains;
        _itemByMaterial = itemByMat;
        _materials = list;
        log.Info($"road catalog: {roadTerrains.Count} terrain road materials, {list.Count - roadTerrains.Count} building block materials");
        return list;
    }

    private static bool IsRoadName(string? name, string? display) =>
        (name is not null && name.Contains("Road", StringComparison.OrdinalIgnoreCase)) ||
        (display is not null && display.Contains("Road", StringComparison.OrdinalIgnoreCase));
}
