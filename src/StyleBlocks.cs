using System.Collections.Concurrent;
using Kiln;

namespace CityPlanner;

/// <summary>Chooses the blocks for the styles that come with the mod, by their English names.</summary>
internal static class StyleBlocks
{
    private static readonly string[] Stones = ["Refined Stone Block", "Weathered Stone Block", "Rough Stone Block"];

    /// <summary>What to take when the block that a variant is made for isn't learned yet.</summary>
    public static string[] Instead(Use use) => use switch
    {
        Use.Road => ["Smooth Stone Road Block", "Rocky Stone Road Block", "Dirt Road Block"],
        Use.Wood or Use.Beam or Use.Rail or Use.Ridge or Use.Slab =>
            ["Tarred Wood Block", "Shroud Wood Block", "Refined Wood Block", "Rough Wood Block", "Wood Block"],
        Use.Roof or Use.Eaves => ["Roof Tiles Block", "Stone Shingle Roof Block", "Tarred Shingle Roof Block", "Plant Fiber Roof Block", "Roof Block"],
        Use.Soil => ["Springlands Dirt", "Farm Soil", "Dirt"],
        Use.Field => ["Farm Soil", "Springlands Dirt", "Dirt"],
        Use.Flowers => ["Flower Soil", "Farm Soil", "Fertile Springlands Dirt", "Springlands Dirt"],
        Use.Grass => ["Fertile Springlands Dirt", "Fertile Revelwood Dirt", "Springlands Dirt", "Dirt"],
        Use.Moss => ["Moss", "Fertile Revelwood Dirt", "Fertile Springlands Dirt", "Springlands Dirt", "Dirt"],
        // Gravel and stones, so that the bed looks different from the shore.
        Use.Bed => ["Springlands Rubble", "Rubble", "Field Stones", "Dirt Road Block", .. Stones],
        Use.Hedge => ["Foliage", "Moss", "Rough Wood Block", .. Stones],
        Use.Strip => ["Red Carpet Block", "Red Marble Block", "Fired Bricks Block", .. Stones],
        _ => Stones,
    };

    private static readonly ConcurrentDictionary<uint, string> Names = new();

    /// <summary>The block for a part: the variant's own, another one for the same use, or any road or building block that is
    /// allowed.</summary>
    public static byte Pick(StyleVariant variant, Use use, IReadOnlyList<RoadMaterial>? catalog, Func<byte, bool> isAllowed, byte fallback)
    {
        if (catalog is null || catalog.Count == 0) return fallback;

        var preferRoad = use == Use.Road;
        foreach (var name in variant.BlocksFor(use))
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
    public static string? NameOf(uint itemId)
    {
        if (Names.TryGetValue(itemId, out var known)) return known;
        var name = Items.DisplayNameIn(new ItemId(itemId), "en-us") ?? Items.DisplayName(new ItemId(itemId));
        if (name is not null) Names[itemId] = name;
        return name;
    }
}
