namespace CityPlanner;

/// <summary>Which built-in style a saved one was made from: it has the variants of that one too. Kept in the settings as
/// "Canals::My Stream::Garden Stream::Natural::Natural;Mossy".</summary>
/// <param name="From">The built-in style. Empty: none.</param>
/// <param name="Start">The variant that it was saved in, when that is just as it comes. Empty: its materials were changed.</param>
/// <param name="Without">The variants that it doesn't have from there: the one it starts with, and those that were changed.</param>
internal sealed record StyleOrigin(string From, string Start, string[] Without)
{
    public static readonly StyleOrigin None = new("", "", []);

    private static string Safe(string text) => text.Replace("::", ":").Replace('\n', ' ').Trim();

    public string Format(PlannerTool tool, string style) => $"{tool}::{Safe(style)}::{From}::{Safe(Start)}::{string.Join(";", Without)}";

    public static StyleOrigin Parse(string kept) =>
        kept.Split("::") is { Length: 5 } fields ? new(fields[2], fields[3], fields[4].Split(';', StringSplitOptions.RemoveEmptyEntries)) : None;

    public static bool IsFor(string kept, PlannerTool tool, ReadOnlySpan<char> style)
    {
        var rest = kept.AsSpan();
        var of = tool.ToString();
        if (!rest.StartsWith(of, StringComparison.Ordinal) || !rest[of.Length..].StartsWith("::", StringComparison.Ordinal)) return false;
        rest = rest[(of.Length + 2)..];
        return rest.StartsWith(style, StringComparison.OrdinalIgnoreCase) && rest[style.Length..].StartsWith("::", StringComparison.Ordinal);
    }
}

/// <summary>What a saved style takes over from the one that it was made from.</summary>
internal sealed partial class PlannerMode
{
    private static PlanStyle? BuiltInStyle(PlannerTool tool, string name)
    {
        foreach (var style in BuiltInStyles(tool))
            if (style.Name == name) return style;
        return null;
    }

    /// <summary>What the settings say about where a saved style comes from. Empty: nothing.</summary>
    private static string OriginKept(PlannerClientConfig s, PlannerTool tool, ReadOnlySpan<char> style)
    {
        foreach (var kept in s.StyleOrigins)
            if (StyleOrigin.IsFor(kept, tool, style)) return kept;
        return "";
    }

    /// <summary>Where a style comes from that is saved now.</summary>
    /// <param name="from">What it was made from.</param>
    /// <param name="changed">Whether it has other materials than that.</param>
    private StyleOrigin OriginAfter(PlannerClientConfig s, PlannerTool tool, StyleChoice? from, bool changed)
    {
        if (from is null) return StyleOrigin.None;
        var own = from.Style as PlayerStyle;
        var before = own?.Origin ?? new StyleOrigin(from.Name, "", []);
        var asSaved = own is not null && from.Variant == own.Variants[0];
        var variant = asSaved ? before.Start : from.Variant.Name;
        List<string> without = [.. before.Without];
        if (!asSaved) without.Remove(before.Start);

        // With other blocks for some that aren't learned yet it isn't that variant, which comes along for later.
        var standsIn = !changed && MissingBlocks(s, tool, from) > 0;
        without.Remove(variant);
        if (!standsIn && BuiltInStyle(tool, before.From) is { } parent && Array.Exists(parent.Variants, v => v.Name == variant)) without.Add(variant);
        return new(before.From, changed || standsIn ? "" : variant, [.. without]);
    }

    /// <summary>Gives a new style the variants that the player saved for the one it was made from, but not the one in hand: that
    /// is what the new style looks like.</summary>
    private void TakeVariantsAlong(PlannerClientConfig s, Draft d, StyleChoice from, string name)
    {
        var renamed = NewPartNames(new Draft(d.Tool, from.Road, from.Plot).Parts, d);
        void Take(string variant, PartBlocks blocks)
        {
            if (variant.Length > MostForVariant(name)) variant = variant[..MostForVariant(name)].TrimEnd();
            if (s.CustomVariants.Exists(raw => IsVariantKept(raw, d.Tool, name, variant))) return;
            s.CustomVariants.Add(new SavedVariant(d.Tool, name, variant, blocks.Renamed(renamed)).Format());
        }

        foreach (var raw in s.CustomVariants.ToList())
            if (SavedVariant.Parse(raw) is { } v && v.IsFor(d.Tool, from.Name) && !v.Name.Equals(from.Variant.Name, StringComparison.OrdinalIgnoreCase)) Take(v.Name, v.Blocks);
        // How the player's own style was saved, unless that is a variant that comes with the mod.
        if (from.Style is not PlayerStyle own || from.Variant == own.Variants[0]) return;
        var start = own.Origin.Start;
        if (!own.Origin.Without.Contains(start)) Take(start.Length > 0 ? start : own.Name, own.Variants[0].Own!);
    }

    /// <summary>Finds out where styles come from that were saved before this was kept: by their name, or by their parts.</summary>
    private void FindOrigins(PlannerClientConfig s)
    {
        var fallback = (byte)Math.Clamp(s.SelectedMaterial, 0, 255);
        var found = 0;
        foreach (var tool in Enum.GetValues<PlannerTool>())
            foreach (var raw in SavedStyles(s, tool))
            {
                var name = SavedName(raw);
                if (name.Length == 0 || OriginKept(s, tool, name).Length > 0 || ReadStyle(raw, tool, fallback, "") is not { } style) continue;
                var origin = StyleOrigin.None;
                if ((PlanStyle.Named(BuiltInStyles(tool), name)?.Style ?? PartUses.MadeFrom(tool, style.Parts)) is { } parent)
                {
                    origin = new(parent.Name, "", []);
                    var made = ReadStyle(raw, tool, fallback, origin.Format(tool, name))!;
                    var look = made.Variants[0].Own!.All;
                    foreach (var v in parent.Variants)
                    {
                        var (road, plot) = Resolved(tool, made, v, _ => true, fallback);
                        if (!PartBlocks.From(road, plot).All.SequenceEqual(look)) continue;
                        origin = new(parent.Name, v.Name, [v.Name]);
                        break;
                    }
                }
                s.StyleOrigins.Add(origin.Format(tool, name));
                found++;
                log.Info($"saved {ToolNoun(tool).ToLowerInvariant()} style '{name}' comes from '{origin.From}'{(origin.Start.Length > 0 ? $", in {origin.Start}" : "")}");
            }
        if (found > 0) SaveConfigLater();
    }
}
