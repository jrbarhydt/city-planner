using Kiln;

namespace CityPlanner;

/// <summary>
/// Server-side catalog of placeable voxel materials: terrain road blocks, all other terrain materials (dirt, stone,
/// sand, farm/flower soil, snow, etc.), and building blocks (material 128..255). Tick thread.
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
        var terrainCount = 0;
        var buildingCount = 0;
        foreach (var (mat, item) in byMaterial.OrderBy(e => e.Key))
        {
            itemByMat[mat] = item.Id.Value;
            var isBuilding = mat >= 128;
            var isRoadTerrain = !isBuilding && IsRoadName(item.Name, item.DisplayName);
            if (isRoadTerrain) roadTerrains.Add(mat);
            else if (isBuilding) buildingCount++;
            else terrainCount++;

            list.Add(new RoadMaterial(mat, item.Id.Value, isBuilding, isRoadTerrain));
        }

        // Order: terrain roads first, then building blocks, then other terrain materials.
        list.Sort((a, b) =>
        {
            static int Group(RoadMaterial m) => m.IsRoadTerrain ? 0 : m.IsBuilding ? 1 : 2;
            var g = Group(a).CompareTo(Group(b));
            return g != 0 ? g : a.MaterialId.CompareTo(b.MaterialId);
        });

        _roadTerrains = roadTerrains;
        _itemByMaterial = itemByMat;
        _materials = list;
        log.Info($"material catalog: {roadTerrains.Count} terrain roads, {buildingCount} building blocks, {terrainCount} terrain materials");
        return list;
    }

    private static bool IsRoadName(string? name, string? display) =>
        (name is not null && name.Contains("Road", StringComparison.OrdinalIgnoreCase)) ||
        (display is not null && display.Contains("Road", StringComparison.OrdinalIgnoreCase));
}
