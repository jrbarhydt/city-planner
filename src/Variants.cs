namespace CityPlanner;

/// <summary>The styles and their variants by name: which ones there are, what a name stands for, and using one.</summary>
internal sealed partial class PlannerMode
{
    private static readonly PlanStyle[] SortedRoads = Sorted(RoadPreset.BuiltInSpecs), SortedCanals = Sorted(RoadPreset.CanalBuiltInSpecs),
        SortedBridges = Sorted(RoadPreset.BridgeBuiltInSpecs), SortedPlots = [.. PlotPreset.BuiltInSpecs.OrderBy(o => o.Group).ThenBy(o => o.Size)],
        SortedInteriors = PlotPreset.BuiltInInteriors;

    private static PlanStyle[] Sorted(IEnumerable<PlanStyle> styles) => [.. styles.OrderBy(o => o.Size)];

    /// <summary>The styles that come with the mod, from narrow to wide. Plots are as wide as they are drawn, so they go by what is
    /// around them and from low to high, and interiors by what they are for.</summary>
    private static IReadOnlyList<PlanStyle> BuiltInStyles(PlannerTool tool) => tool switch
    {
        PlannerTool.Canals => SortedCanals,
        PlannerTool.Bridges => SortedBridges,
        PlannerTool.Plots => SortedPlots,
        PlannerTool.Interiors => SortedInteriors,
        _ => SortedRoads,
    };

    private readonly Dictionary<string, (SavedVariant Kept, StyleVariant Variant)?> _savedVariants = []; // by how they are kept

    /// <summary>The variants that the player saved for a style.</summary>
    private IReadOnlyList<StyleVariant> SavedVariantsOf(PlannerClientConfig s, PlannerTool tool, PlanStyle style)
    {
        List<StyleVariant>? found = null;
        foreach (var raw in s.CustomVariants)
        {
            if (!_savedVariants.TryGetValue(raw, out var known))
            {
                known = SavedVariant.Parse(raw) is { } kept ? (kept, new StyleVariant(kept.Name) { Own = kept.Blocks }) : null;
                _savedVariants[raw] = known;
            }
            if (known is { } v && v.Kept.IsFor(tool, style.Name)) (found ??= []).Add(v.Variant);
        }
        return found is null ? [] : found;
    }

    /// <summary>All variants of a style: its own, the ones that the player saved, and the biomes. What lies in a plot can have the
    /// materials of the plot's style, if that has any.</summary>
    private List<StyleVariant> VariantsOf(PlannerClientConfig s, PlannerTool tool, PlanStyle style) =>
        [.. tool == PlannerTool.Interiors && EdgeInHand(s) is var edge && !IsPlain(edge) ? [SameFor(edge)] : Array.Empty<StyleVariant>(), .. style.Variants.Take(style.OwnCount), .. SavedVariantsOf(s, tool, style), .. style.Variants.Skip(style.OwnCount)];

    /// <summary>The same in the order of the list and the arrows: favorites first.</summary>
    private List<StyleVariant> VariantsInOrder(PlannerClientConfig s, PlannerTool tool, PlanStyle style)
    {
        var all = VariantsOf(s, tool, style);
        return s.FavoriteVariants.Count == 0 ? all : [.. all.OrderBy(v => IsFavoriteVariant(s, tool, style, v) ? 0 : 1)];
    }

    /// <summary>What a name stands for, or what "Street, Cobble, Dirt Curb" was made from.</summary>
    private (PlanStyle Style, StyleVariant Variant, int Length)? Named(PlannerClientConfig s, PlannerTool tool, string name) =>
        tool == PlannerTool.Interiors ? InsideNamed(s, name, EdgeInHand(s)) : PlanStyle.Named(OwnStyles(s, tool).Concat(BuiltInStyles(tool)), name, style => SavedVariantsOf(s, tool, style));

    /// <summary>The style in the variant that a name stands for, or that it was made from. A plot's has what lies in the one in hand.</summary>
    private StyleChoice? StyleBehind(PlannerClientConfig s, PlannerTool tool, string name)
    {
        if (Named(s, tool, name) is not { } found) return null;
        var choice = ChoiceOf(s, tool, found.Style, found.Variant);
        return tool == PlannerTool.Plots ? WithInside(s, choice) : choice;
    }

    /// <summary>The style or variant that has exactly this name.</summary>
    private (PlanStyle Style, StyleVariant? Variant)? WhoHas(PlannerClientConfig s, PlannerTool tool, string name)
    {
        foreach (var style in OwnStyles(s, tool).Concat(BuiltInStyles(tool)))
        {
            if (style.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return (style, null);
            foreach (var variant in VariantsOf(s, tool, style))
                if (style.NameWith(variant).Equals(name, StringComparison.OrdinalIgnoreCase)) return (style, variant);
            // The variant that a saved style starts with is called like the style, but the list shows its own name.
            if (style is PlayerStyle && $"{style.Name}, {style.Variants[0].Name}".Equals(name, StringComparison.OrdinalIgnoreCase)) return (style, style.Variants[0]);
        }
        return null;
    }

    /// <summary>The variant that a style starts with. A biome stays from style to style, so that a town fits together;
    /// otherwise it is the style's own one that was used last. A style of the player's starts as it was saved.</summary>
    private StyleVariant FirstVariant(PlannerClientConfig s, PlannerTool tool, PlanStyle style, (PlanStyle Style, StyleVariant Variant, int Length)? inHand)
    {
        if (inHand is { } now && ReferenceEquals(now.Style, style)) return now.Variant;
        if (tool == PlannerTool.Interiors) return FirstInside(s, style, EdgeInHand(s), inHand?.Variant);
        // The materials of a plot without an edge are those of what lies in it.
        var before = tool == PlannerTool.Plots && inHand is { } plot && IsPlain(plot.Style) ? Named(s, PlannerTool.Interiors, ActiveName(s, PlannerTool.Interiors))?.Variant : inHand?.Variant;
        return BiomeOf(style, before) ?? LastUsed(s, tool, style) ?? style.Variants[0];
    }

    /// <summary>The same biome for another style.</summary>
    private static StyleVariant? BiomeOf(PlanStyle style, StyleVariant? variant) =>
        variant is null || style is PlayerStyle ? null : Array.Find(style.Variants, v => v.IsBiome && v.Name == variant.Name);

    private StyleVariant? LastUsed(PlannerClientConfig s, PlannerTool tool, PlanStyle style)
    {
        var start = $"{tool}: {style.Name}, ";
        foreach (var kept in s.StyleVariants)
            if (IsVariantOf(s, tool, style.Name, kept) &&
                VariantsOf(s, tool, style).Find(v => v.Name.AsSpan().Equals(kept.AsSpan(start.Length), StringComparison.OrdinalIgnoreCase)) is { } last)
                return last;
        return null;
    }

    private static void RememberVariant(PlannerClientConfig s, PlannerTool tool, PlanStyle style, StyleVariant variant)
    {
        if (variant.IsBiome || variant.IsSame) return;
        var start = $"{tool}: {style.Name}, ";
        s.StyleVariants.RemoveAll(o => IsVariantOf(s, tool, style.Name, o));
        if (variant != style.Variants[0]) s.StyleVariants.Add(start + variant.Name);
    }

    /// <summary>Whether a variant that was used last is of this style, and not of one of the player's with a longer name: "Street"
    /// and "Street, Narrow".</summary>
    private static bool IsVariantOf(PlannerClientConfig s, PlannerTool tool, string style, string kept)
    {
        bool Begins(string name) => kept.StartsWith($"{tool}: {name}, ", StringComparison.OrdinalIgnoreCase);
        return Begins(style) && !SavedStyles(s, tool).Exists(raw => SavedName(raw) is var other && other.Length > style.Length && Begins(other));
    }

    // ---- names from before there were variants ----

    /// <summary>Whether a name is one that the player gave, or begins with one that is at least this long.</summary>
    private static bool IsOwnName(PlannerClientConfig s, PlannerTool tool, string name, int least)
    {
        foreach (var raw in SavedStyles(s, tool))
            if (SavedName(raw) is var own && own.Length >= least && PlanStyle.Starts(name, own)) return true;
        foreach (var raw in s.CustomVariants)
            if (SavedVariant.Parse(raw) is { } v && v.Tool == tool && $"{v.Style}, {v.Name}" is var full && full.Length >= least && PlanStyle.Starts(name, full)) return true;
        return false;
    }

    private static readonly StyleVariant[] JustSame = [new(StyleVariant.SameName)];

    /// <summary>"Cobble Street" is "Street, Cobble" now. A style or variant of the player's own with that name keeps it.</summary>
    private static string NameNow(PlannerClientConfig s, PlannerTool tool, string name) =>
        PlanStyle.Named(BuiltInStyles(tool), name, tool == PlannerTool.Interiors ? _ => JustSame : null) is not { } found || IsOwnName(s, tool, name, found.Length) ? name
            : found.Style.NameWith(found.Variant) + name[found.Length..];

    private static void UseNewStyleNames(PlannerClientConfig s)
    {
        foreach (var tool in Enum.GetValues<PlannerTool>())
        {
            SetActiveName(s, tool, NameNow(s, tool, ActiveName(s, tool)));
            var start = $"{tool}: ";
            for (var i = 0; i < s.FavoriteStyles.Count; i++)
            {
                if (!s.FavoriteStyles[i].StartsWith(start, StringComparison.OrdinalIgnoreCase)) continue;
                var name = s.FavoriteStyles[i][start.Length..];
                if (!IsSavedStyle(s, tool, name) && PlanStyle.Named(BuiltInStyles(tool), name) is { } found) s.FavoriteStyles[i] = start + found.Style.Name;
            }
        }
        // Several that were styles of their own can be variants of one now.
        List<string> favorites = [.. s.FavoriteStyles.Distinct(StringComparer.OrdinalIgnoreCase)];
        s.FavoriteStyles.Clear();
        s.FavoriteStyles.AddRange(favorites);
    }

    private static void UseNewStyleNames(PlannerClientConfig s, List<BuiltNetworkItem> built)
    {
        foreach (var item in built)
        {
            if (item.Chain is { } c) c.StyleName = NameNow(s, ToolOf(c.Profile), c.StyleName);
            if (item.Plot is not { } p) continue;
            p.StyleName = NameNow(s, PlannerTool.Plots, p.StyleName);
            p.Profile.Interior = NameNow(s, PlannerTool.Interiors, p.Profile.Interior);
        }
    }

    // ---- using one ----

    /// <summary>Takes a style in hand as it comes, or as it was saved.</summary>
    private void UseStyle(PlannerClientConfig s, PlannerTool tool, StyleChoice choice)
    {
        CancelCutawayDrag();
        RememberVariant(s, tool, choice.Style, choice.Variant);
        if (tool == PlannerTool.Plots)
        {
            UsePlotStyle(s, choice);
        }
        else if (tool == PlannerTool.Interiors)
        {
            UseInside(s, choice);
        }
        else
        {
            var road = choice.Road!.Clone();
            ApplyProfileChange(s, new RoadProfile(road.FallbackMaterial, road.Boxes, road.LevelElevation, sealEnds: !road.LevelElevation || s.SealCanalEnds, road.Bridge),
                immediatePreview: true, presetName: choice.FullName, kind: KindOf(tool));
        }
        if (choice.Variant.Own is not null) EnsureSelectedMaterialAllowed();
    }

    /// <summary>The parts keep their places and sizes, and get the blocks of these others.</summary>
    private static List<CrossSectionBox> InMaterials(List<CrossSectionBox> was, List<CrossSectionBox> others)
    {
        var same = was.Count == others.Count;
        for (var i = 0; same && i < was.Count; i++) same = was[i].Kind == others[i].Kind;

        List<CrossSectionBox> parts = [.. was];
        for (var i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            if (part.IsFluidOrAir) continue;
            var at = same ? i : OriginOf(parts, i, others);
            if (at < 0) at = others.FindIndex(b => b.Kind == part.Kind); // one that was added
            if (at >= 0) parts[i] = part with { MaterialId = others[at].MaterialId };
        }
        return parts;
    }

    /// <summary>Gives the style in hand the materials of another variant. Its parts keep their places and sizes.</summary>
    private void UseVariant(PlannerClientConfig s, PlannerTool tool, StyleChoice to)
    {
        var d = DraftOf(s, tool);
        Draft next;
        if (d.Plot is { } plot)
        {
            next = new(tool, null, tool == PlannerTool.Plots ? InVariant(s, plot, to)
                : InMaterials(plot, to.Plot!, fills: plot.Layout is { } laid ? FillsOf(s, new(to.Style, to.Variant), EdgeInHand(s), to.Plot!, laid.Floor) : null));
        }
        else
        {
            var road = d.Road!;
            next = new(tool, new RoadProfile(to.Road!.FallbackMaterial, InMaterials(road.Boxes, to.Road.Boxes), road.LevelElevation, road.SealEnds,
                road.Bridge is { } bridge ? bridge with { PierMaterialId = to.Road.Bridge?.PierMaterialId ?? 0 } : null), null);
        }
        CancelCutawayDrag();
        RememberVariant(s, tool, to.Style, to.Variant);
        // What the name says about its shape stays in it.
        var had = ActiveName(s, tool);
        var plain = Named(s, tool, had) is { } held && held.Length == had.Length;
        SetActiveName(s, tool, to.FullName);
        ApplyDraft(s, next, name: plain ? null : "");
        if (to.Variant.Own is not null) EnsureSelectedMaterialAllowed();
    }

    /// <summary>A ramp needs a material that can slope.</summary>
    private static bool NeedsRampMaterial(PlotProfile plot) => plot.Steps == GateSteps.Ramp && plot.EffectiveStepMaterial >= 128;

    private byte RampMaterial() =>
        _materials?.Where(m => m.IsRoadTerrain && IsMaterialAllowed(m.MaterialId)).Select(m => m.MaterialId).FirstOrDefault() ?? 0;

    private void StepStyle(PlannerClientConfig s, PlannerTool tool, int step)
    {
        var styles = StylesFor(s, tool);
        var from = IndexOfStyle(styles, StyleBehind(s, tool, ActiveName(s, tool)));
        if (styles.Count > 0) UseStyle(s, tool, styles[from < 0 ? (step > 0 ? 0 : styles.Count - 1) : (from + step + styles.Count) % styles.Count]);
    }

    private void StepVariant(PlannerClientConfig s, PlannerTool tool, int step)
    {
        if (StyleBehind(s, tool, ActiveName(s, tool)) is not { } from) return;
        var all = VariantsInOrder(s, tool, from.Style);
        UseVariant(s, tool, ChoiceOf(s, tool, from.Style, all[(all.IndexOf(from.Variant) + step + all.Count) % all.Count]));
    }

    private readonly (StyleChoice? For, int Count)[] _missing = new (StyleChoice?, int)[5]; // for each tool

    /// <summary>How many of a variant's blocks the player can't make yet.</summary>
    private int MissingBlocks(PlannerClientConfig s, PlannerTool tool, StyleChoice? from)
    {
        if (from is null || (tool == PlannerTool.Plots && IsPlain(from.Style))) return 0;
        ref var known = ref _missing[(int)tool];
        if (ReferenceEquals(known.For, from)) return known.Count;
        var (road, plot) = Resolved(tool, from.Style, from.Variant, _ => true, (byte)Math.Clamp(s.SelectedMaterial, 0, 255), from.Floor);
        if (from.Inside is { } lies) plot = AsItComes(s, new(from.Style, from.Variant), new(lies.Style, lies.Variant), _ => true);
        Draft wanted = new(tool, road, plot), has = new(tool, from.Road, from.Plot);
        HashSet<byte> missing = [];
        foreach (var part in PartsOf(wanted))
            if (!IsOfInside(has, from, part) && MaterialOfPart(wanted, part) is { } material && MaterialOfPart(has, part) != material && !IsMaterialAllowed(material)) missing.Add(material);
        known = (from, missing.Count);
        return missing.Count;
    }
}
