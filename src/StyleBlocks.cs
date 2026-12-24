using System.Collections.Concurrent;
using Kiln;

namespace CityPlanner;

/// <summary>Chooses the blocks for the styles that come with the mod, by their English names.</summary>
internal static class StyleBlocks
{
    // What to take when the block a style is made for isn't learned yet.
    public static readonly string[] Roads = ["Smooth Stone Road Block", "Rocky Stone Road Block", "Dirt Road Block"];
    public static readonly string[] Stones = ["Refined Stone Block", "Weathered Stone Block", "Rough Stone Block"];
    public static readonly string[] Woods = ["Refined Wood Block", "Rough Wood Block", "Wood Block"];
    public static readonly string[] Roofs = ["Roof Tiles Block", "Stone Shingle Roof Block", "Tarred Shingle Roof Block", "Plant Fiber Roof Block", "Roof Block"];
    public static readonly string[] Flowers = ["Flower Soil", "Farm Soil", "Fertile Springlands Dirt", "Springlands Dirt"];
    public static readonly string[] Grass = ["Fertile Springlands Dirt", "Fertile Revelwood Dirt", "Springlands Dirt", "Dirt"];
    public static readonly string[] Hedge = ["Foliage", "Moss", "Rough Wood Block", .. Stones];
    public static readonly string[] Carpet = ["Red Carpet Block", "Red Marble Block", "Fired Bricks Block", .. Stones];

    private static readonly ConcurrentDictionary<uint, string> Names = new();

    /// <summary>The first of the wanted blocks that is allowed, or any road or building block that is.</summary>
    public static byte Pick(string[] wanted, bool preferRoad, IReadOnlyList<RoadMaterial>? catalog, Func<byte, bool> isAllowed, byte fallback)
    {
        if (catalog is null || catalog.Count == 0) return fallback;

        foreach (var name in wanted)
            if (Find(name, catalog, isAllowed) is { } found) return found;

        // So that styles in Survival only have blocks the player can make.
        foreach (var m in catalog)
            if (isAllowed(m.MaterialId) && (preferRoad ? m.IsRoadTerrain : m.IsBuilding)) return m.MaterialId;
        foreach (var m in catalog)
            if (isAllowed(m.MaterialId)) return m.MaterialId;
        return fallback;
    }

    /// <summary>The allowed block with this name, or else one whose name has it in it: "Roof Block" is any of them.</summary>
    public static byte? Find(string name, IReadOnlyList<RoadMaterial> catalog, Func<byte, bool> isAllowed)
    {
        byte? close = null;
        foreach (var m in catalog)
        {
            if (!isAllowed(m.MaterialId) || NameOf(m.ItemId) is not { } has) continue;
            if (has.Equals(name, StringComparison.OrdinalIgnoreCase)) return m.MaterialId;
            if (close is null && has.Contains(name, StringComparison.OrdinalIgnoreCase)) close = m.MaterialId;
        }
        return close;
    }

    /// <summary>In English whatever language the game is in, since that's how the styles name their blocks.</summary>
    private static string? NameOf(uint itemId)
    {
        if (Names.TryGetValue(itemId, out var known)) return known;
        var name = Items.DisplayNameIn(new ItemId(itemId), "en-us") ?? Items.DisplayName(new ItemId(itemId));
        if (name is not null) Names[itemId] = name;
        return name;
    }
}
