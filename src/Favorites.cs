using Kiln;

namespace CityPlanner;

/// <summary>Favorite materials, styles and variants, and the materials used last.</summary>
internal sealed partial class PlannerMode
{
    private const int MaxRecent = 12;

    private bool _favoritePressed; // F, or Y on a controller: marks what the pointer or the focus is on

    private void ToggleFavorite(PlannerClientConfig s, byte material)
    {
        if (!s.FavoriteMaterials.Remove(material)) s.FavoriteMaterials.Add(material);
        SaveConfigLater();
    }

    private void ToggleFavorite(PlannerClientConfig s, PlannerTool tool, string style)
    {
        if (s.FavoriteStyles.RemoveAll(o => IsKeyOf(o, tool, style)) == 0) s.FavoriteStyles.Add($"{tool}: {style}");
        SaveConfigLater();
    }

    private static bool IsFavorite(PlannerClientConfig s, PlannerTool tool, string style) =>
        s.FavoriteStyles.Exists(o => IsKeyOf(o, tool, style));

    private void ToggleFavoriteVariant(PlannerClientConfig s, PlannerTool tool, StyleChoice choice)
    {
        var name = VariantKey(choice.Style, choice.Variant);
        if (s.FavoriteVariants.RemoveAll(o => IsKeyOf(o, tool, name)) == 0) s.FavoriteVariants.Add($"{tool}: {name}");
        SaveConfigLater();
    }

    private static bool IsFavoriteVariant(PlannerClientConfig s, PlannerTool tool, PlanStyle style, StyleVariant variant) =>
        s.FavoriteVariants.Count > 0 && VariantKey(style, variant) is var name && s.FavoriteVariants.Exists(o => IsKeyOf(o, tool, name));

    /// <summary>With the name of the variant every time. A saved style in the variant it starts with is only called like the style.</summary>
    private static string VariantKey(PlanStyle style, StyleVariant variant) => $"{style.Name}, {variant.Name}";

    private static bool IsKeyOf(string kept, PlannerTool tool, string style) =>
        kept.Equals($"{tool}: {style}", StringComparison.OrdinalIgnoreCase);

    private void RememberMaterial(PlannerClientConfig s, byte material)
    {
        if (material == 0 || (s.RecentMaterials.Count > 0 && s.RecentMaterials[0] == material)) return;
        s.RecentMaterials.Remove(material);
        s.RecentMaterials.Insert(0, material);
        if (s.RecentMaterials.Count > MaxRecent) s.RecentMaterials.RemoveRange(MaxRecent, s.RecentMaterials.Count - MaxRecent);
        SaveConfigLater();
    }

    /// <summary>The ones of a kept list that exist here and that the player may use.</summary>
    private List<byte> Usable(List<int> kept, bool creative)
    {
        var usable = new List<byte>(kept.Count);
        if (_materials is not { } all) return usable;
        foreach (var id in kept)
            if (id is > 0 and < 256 && (creative || IsMaterialAllowed((byte)id)) && all.Any(m => m.MaterialId == id)) usable.Add((byte)id);
        return usable;
    }

    /// <summary>The star in the corner of a tile or picture. It shows on favorites, and on the one the pointer is over. Call it
    /// before the tile's own <see cref="GameLook.Hit"/>, so that a click on the star is only the star's.</summary>
    private bool StarHit(string id, float x, float y)
    {
        // With a controller or the arrow keys there is a button for it, and one place less to step over.
        if (_g.Pad || _g.ShowFocus) return false;
        var hit = _g.Hit(id, x, y, 26, 26);
        _starHovered = hit.Hovered;
        return hit.Clicked;
    }

    private bool _starHovered;

    private void DrawStar(float x, float y, bool favorite, bool tileHovered)
    {
        var over = _starHovered;
        _starHovered = false;
        if (!favorite && !tileHovered && !over) return;
        _g.Rect(x + 1, y + 1, 24, 24, GameLook.Page.WithAlpha((byte)(over ? 235 : 190)));
        _g.Icon(favorite ? Icon.Starfull : Icon.Star, x + 13, y + 13, 18, favorite || over ? GameLook.Gold : GameLook.Sub);
    }
}
