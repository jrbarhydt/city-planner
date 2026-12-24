using Kiln;

namespace CityPlanner;

/// <summary>The variant of the style in hand: choosing another one, and what it is made of.</summary>
internal sealed partial class PlannerMode
{
    private static IReadOnlyList<BuiltInStyle> BuiltInStyles(PlannerTool tool) => tool switch
    {
        PlannerTool.Canals => RoadPreset.CanalBuiltInSpecs,
        PlannerTool.Bridges => RoadPreset.BridgeBuiltInSpecs,
        PlannerTool.Plots => PlotPreset.BuiltInSpecs,
        _ => RoadPreset.BuiltInSpecs,
    };

    private static bool IsBuiltInName(PlannerTool tool, string name) =>
        BuiltInStyles(tool).Any(o => o.Name.Equals(name, StringComparison.OrdinalIgnoreCase) ||
            Array.Exists(o.Variants, v => o.NameWith(v).Equals(name, StringComparison.OrdinalIgnoreCase)));

    /// <summary>The variant that a style starts with. A biome stays from style to style, so that a town fits together;
    /// otherwise it is the style's own one that was used last.</summary>
    private static StyleVariant FirstVariant(PlannerClientConfig s, PlannerTool tool, BuiltInStyle style, StyleVariant? inHand)
    {
        if (inHand is not null)
        {
            if (Array.IndexOf(style.Variants, inHand) >= 0) return inHand;
            if (inHand.IsBiome && style.Find(inHand.Name) is { } biome) return biome;
        }
        var start = $"{tool}: {style.Name}, ";
        foreach (var kept in s.StyleVariants)
            if (kept.StartsWith(start, StringComparison.OrdinalIgnoreCase) && style.Find(kept[start.Length..]) is { } last) return last;
        return style.Variants[0];
    }

    private static void RememberVariant(PlannerClientConfig s, PlannerTool tool, BuiltInStyle style, StyleVariant variant)
    {
        if (variant.IsBiome) return;
        s.StyleVariants.RemoveAll(o => o.StartsWith($"{tool}: {style.Name}, ", StringComparison.OrdinalIgnoreCase));
        if (variant != style.Variants[0]) s.StyleVariants.Add($"{tool}: {style.NameWith(variant)}");
    }

    // ---- names from before there were variants ----

    /// <summary>"Cobble Street" is "Street, Cobble" now. A style of the player's own with that name keeps it.</summary>
    private static string NameNow(PlannerClientConfig s, PlannerTool tool, string name) =>
        IsSavedStyle(s, tool, name) ? name : BuiltInStyle.NameNow(BuiltInStyles(tool), name);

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
                if (!IsSavedStyle(s, tool, name) && BuiltInStyle.Named(BuiltInStyles(tool), name) is { } found) s.FavoriteStyles[i] = start + found.Style.Name;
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
            if (item.Plot is { } p) p.StyleName = NameNow(s, PlannerTool.Plots, p.StyleName);
        }
    }

    // ---- choosing one ----

    private (PlannerTool Tool, float Y)? _variantInfo; // beside which row what it is made of is shown, in this frame

    /// <summary>The variant of a tool's style, with a way to the others. What it is made of shows while the pointer or the
    /// focus is on it.</summary>
    private void DrawVariantRow(PlannerClientConfig s, PlannerTool tool, float x, float y, float w, string id = "L.variant")
    {
        var g = _g;
        var from = StyleBehind(s, tool, ActiveName(s, tool));
        g.Row(id, x, y, w, Icon.Variant, "Variant");
        const float valueW = 216;
        if (from?.Variant is { } variant)
        {
            var step = g.Stepper(id, x + w - 8 - valueW, y + 5, valueW, 36, variant.Name, canLess: true, canMore: true, arrows: true);
            if (step != 0) StepVariant(s, tool, from, step);
        }
        else
        {
            g.Text("Your own", x + w - 16, y + GameLook.RowHeight / 2 - 1, 18, g.HasFocus(id) ? GameLook.FocusSub : GameLook.Sub, align: 1);
        }
        if (g.HasFocus(id) || (!g.Inert && !g.Pad && PointerIn(x, y, w, GameLook.RowHeight - 1))) _variantInfo = (tool, y);
    }

    private void StepVariant(PlannerClientConfig s, PlannerTool tool, StyleChoice from, int step)
    {
        var all = from.BuiltIn!.Variants;
        var to = all[(Array.IndexOf(all, from.Variant) + step + all.Length) % all.Length];
        UseVariant(s, tool, from, BuiltInChoice(s, tool, from.BuiltIn, to));
    }

    /// <summary>Gives the style in hand the materials of another variant. Its parts keep their places and sizes.</summary>
    private void UseVariant(PlannerClientConfig s, PlannerTool tool, StyleChoice from, StyleChoice to)
    {
        var name = ActiveName(s, tool);
        var d = DraftOf(s, tool);
        var made = new Draft(tool, to.Road, to.Plot);
        var same = d.Parts.Count == made.Parts.Count;
        for (var i = 0; same && i < d.Parts.Count; i++) same = d.Parts[i].Kind == made.Parts[i].Kind;

        List<CrossSectionBox> parts = [.. d.Parts];
        for (var i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            if (part.IsFluidOrAir) continue;
            var at = same ? i : made.Parts.FindIndex(b => b.Name == part.Name);
            if (at < 0) at = made.Parts.FindIndex(b => b.Kind == part.Kind); // one that was added
            if (at >= 0) parts[i] = part with { MaterialId = made.Parts[at].MaterialId };
        }

        Draft next;
        if (d.Plot is { } plot)
        {
            var other = to.Plot!;
            var now = new PlotProfile(other.FallbackMaterial, other.PadMaterial, other.PadFoundationMaterial, plot.PadThicknessCells, plot.FillPadToGround,
                plot.CarvePadAbove, plot.ElevationOffsetCells, plot.GateWidthCells, parts, plot.Steps, stepMaterial: 0, plot.StepsInside, plot.Posts);
            next = new(tool, null, now);
        }
        else
        {
            var road = d.Road!;
            next = new(tool, new RoadProfile(to.Road!.FallbackMaterial, parts, road.LevelElevation, road.SealEnds,
                road.Bridge is { } bridge ? bridge with { PierMaterialId = 0 } : null), null);
        }
        CancelCutawayDrag();
        RememberVariant(s, tool, to.BuiltIn!, to.Variant!);
        SetActiveName(s, tool, to.FullName);
        ApplyDraft(s, next, name: from.IsIn(name) ? to.FullName : "");
    }

    // ---- what it is made of ----

    private readonly List<(byte Material, string Parts)> _madeOf = [];

    /// <summary>The blocks of a style and what each one is used for, beside the variant's row.</summary>
    private void DrawVariantInfo(PlannerClientConfig s)
    {
        if (_variantInfo is not { } at) return;
        _variantInfo = null;
        var g = _g;
        var d = DraftOf(s, at.Tool);
        _madeOf.Clear();
        foreach (var part in PartsOf(d))
        {
            if (MaterialOfPart(d, part) is not { } material || (part == PartSteps && StepCount(d.Plot!) == 0)) continue;
            var had = _madeOf.FindIndex(o => o.Material == material);
            if (had < 0) _madeOf.Add((material, PartName(d, part)));
            else _madeOf[had] = (material, $"{_madeOf[had].Parts}, {PartName(d, part)}");
        }

        var from = StyleBehind(s, at.Tool, ActiveName(s, at.Tool));
        var note = MissingBlocks(s, at.Tool, from) switch
        {
            0 => "",
            1 => "One block isn't learned yet, so another is used for now.",
            var n => $"{n} blocks aren't learned yet, so others are used for now.",
        };
        const float x = 424, w = 330, rowH = 47; // right of the left panel
        var noteH = note.Length > 0 ? g.WrappedHeight(note, w - 28, 16) + 14 : 0;
        var h = 42 + _madeOf.Count * rowH + 6 + noteH;
        var y = Math.Clamp(at.Y - 8, PanelTop + 8, Math.Max(PanelTop + 8, _bottom - h - 8));
        // A part of its own, or the cross-section would lie over it.
        g.Place(g.Px(x), g.Px(y));
        g.Ui.BeginChild("V", g.Px(w), g.Px(h), UiChildFlags.None, UiWindowFlags.NoScrollbar | UiWindowFlags.NoScrollWithMouse);
        g.Note(x, y, w, h);
        g.Heading("Made of", x + 14, y + 22, w - 28);
        var row = y + 42;
        foreach (var (material, parts) in _madeOf)
        {
            g.ItemIcon(FindMaterialItemId(material), x + 34, row + rowH / 2 - 2, 38);
            g.Text(ResolveMaterialName(material), x + 62, row + 13, 17.5f, GameLook.Ink, bold: true, maxW: w - 76);
            g.Text(parts, x + 62, row + 33, 15.5f, GameLook.Sub, maxW: w - 76);
            row += rowH;
        }
        if (note.Length > 0) g.Wrapped(note, x + 14, row + 4, w - 28, 16, GameLook.Gold);
        g.Ui.EndChild();
    }

    private (StyleChoice? For, int Count) _missing;

    /// <summary>How many of a variant's blocks the player can't make yet.</summary>
    private int MissingBlocks(PlannerClientConfig s, PlannerTool tool, StyleChoice? from)
    {
        if (from is not { BuiltIn: { } style, Variant: { } variant }) return 0;
        if (ReferenceEquals(_missing.For, from)) return _missing.Count;
        var (road, plot) = Resolved(tool, style, variant, _ => true, (byte)Math.Clamp(s.SelectedMaterial, 0, 255));
        Draft wanted = new(tool, road, plot), has = new(tool, from.Road, from.Plot);
        HashSet<byte> missing = [];
        foreach (var part in PartsOf(wanted))
            if (MaterialOfPart(wanted, part) is { } material && MaterialOfPart(has, part) != material && !IsMaterialAllowed(material)) missing.Add(material);
        _missing = (from, missing.Count);
        return missing.Count;
    }
}
