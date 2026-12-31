namespace CityPlanner;

/// <summary>Other names for the player's own styles and variants: the pencil in their lists. The plan, the settings and what is
/// built already go by names, so all of them follow.</summary>
internal sealed partial class PlannerMode
{
    /// <summary>A row of the list while its name is being changed.</summary>
    private sealed class RowNaming(StyleChoice choice, bool style)
    {
        public readonly PlanStyle Style = choice.Style;
        public readonly StyleVariant? Variant = style ? null : choice.Variant;
        public string Text = style ? choice.Name : choice.Variant.Name;
        public bool Typing; // the field has the keyboard

        public bool IsOf(StyleChoice o) => ReferenceEquals(o.Style, Style) && (Variant is null || ReferenceEquals(o.Variant, Variant));
    }

    private RowNaming? _rowNaming;

    private void StartNaming(StyleChoice choice, bool style)
    {
        _trashAsked = "";
        _rowNaming = new RowNaming(choice, style);
        if (_g.Pad) _g.WantsLetters = ("S.name", _rowNaming.Text, style ? "Name of this style" : "Name of this variant", LongestFor(_rowNaming) + 1);
    }

    private static int LongestFor(RowNaming naming) => naming.Variant is null ? MaxNameTyped : MostForVariant(naming.Style.Name);

    /// <summary>The field for the name, in the row. True when the name is done.</summary>
    private bool DrawRowNaming(RowNaming naming, float x, float y, float w)
    {
        var g = _g;
        g.TextField("S.name", x, y, w, 34, ref naming.Text, "Name", 18, lit: true, LongestFor(naming) + 1, focus: !naming.Typing);
        if (g.FieldActive) naming.Typing = true;
        else return g.Pad ? _typing is null && g.WantsLetters is null : naming.Typing;
        return false;
    }

    /// <summary>Gives the style or variant the name that was typed. One that is taken gets a number.</summary>
    private void TakeRowName(PlannerClientConfig s, PlannerTool tool)
    {
        if (_rowNaming is not { } naming) return;
        _rowNaming = null;
        if (naming.Variant is { } variant) RenameVariant(s, tool, naming.Style, variant, naming.Text);
        else RenameStyle(s, tool, naming.Style.Name, naming.Text);
    }

    private void RenameStyle(PlannerClientConfig s, PlannerTool tool, string was, string typed)
    {
        var name = Names.Cut(Names.Clean(typed), MaxNameTyped);
        if (name.Length == 0 || name == was) return;
        if (!name.Equals(was, StringComparison.OrdinalIgnoreCase)) name = FreeName(s, tool, name);

        // Before the style itself: these tell by the saved styles whose variants they are.
        foreach (var list in (List<string>[])[s.StyleVariants, s.FavoriteVariants])
            Replace(list, kept => IsVariantOf(s, tool, was, kept), kept => $"{tool}: {name}{kept[($"{tool}: ".Length + was.Length)..]}");
        Replace(s.FavoriteStyles, kept => IsKeyOf(kept, tool, was), _ => $"{tool}: {name}");
        Replace(s.CustomVariants, kept => IsVariantKept(kept, tool, was), kept => (SavedVariant.Parse(kept)! with { Style = name }).Format());
        Replace(s.StyleOrigins, kept => StyleOrigin.IsFor(kept, tool, was), kept => StyleOrigin.Parse(kept).Format(tool, name));
        Replace(SavedStyles(s, tool), kept => IsKeptAs(kept, was), kept => name + kept[kept.IndexOf("::", StringComparison.Ordinal)..]);
        HasRenamed(s, tool, was, name);
    }

    private void RenameVariant(PlannerClientConfig s, PlannerTool tool, PlanStyle style, StyleVariant variant, string typed)
    {
        var was = variant.Name;
        var name = Names.Cut(Names.Clean(typed), MostForVariant(style.Name));
        if (name.Length == 0 || name == was) return;
        var start = $"{style.Name}, ";
        if (!name.Equals(was, StringComparison.OrdinalIgnoreCase)) name = FreeName(s, tool, start + name)[start.Length..];

        foreach (var list in (List<string>[])[s.StyleVariants, s.FavoriteVariants])
            Replace(list, kept => IsKeyOf(kept, tool, start + was), _ => $"{tool}: {start}{name}");
        if (style is PlayerStyle own && variant == own.Variants[0])
        {
            // How the style was saved. It goes by the style's name, so nothing else has this one.
            s.StyleOrigins.RemoveAll(kept => StyleOrigin.IsFor(kept, tool, own.Name));
            s.StyleOrigins.Add((own.Origin with { Start = name }).Format(tool, own.Name));
            SaveConfigLater();
            log.Info($"{ToolNoun(tool).ToLowerInvariant()} style '{own.Name}' starts with the variant '{name}' now");
            return;
        }
        Replace(s.CustomVariants, kept => IsVariantKept(kept, tool, style.Name, was), kept => (SavedVariant.Parse(kept)! with { Name = name }).Format());
        HasRenamed(s, tool, start + was, start + name);
    }

    private static void Replace(List<string> list, Predicate<string> which, Func<string, string> with)
    {
        // First all that are meant: a new one can change what is meant.
        var found = Enumerable.Range(0, list.Count).Where(i => which(list[i])).ToList();
        foreach (var i in found) list[i] = with(list[i]);
    }

    /// <summary>Everything that goes by the old name has the new one from now on.</summary>
    private void HasRenamed(PlannerClientConfig s, PlannerTool tool, string was, string name)
    {
        s.RenamedStyles.RemoveAll(o => o.StartsWith($"{tool}::{was}::", StringComparison.OrdinalIgnoreCase));
        s.RenamedStyles.Add($"{tool}::{was}::{name}");

        var unchanged = _styleNow is not null && MarkOf(s, _tool) == _styleMark;
        string Now(PlannerTool of, string has) => of == tool ? NameSince(s, of, has) : has;
        SetActiveName(s, tool, Now(tool, ActiveName(s, tool)));
        _placing?.Rename(Now);
        foreach (var before in _styleBefore) before.Rename(Now);
        _styleNow?.Rename(Now);
        if (unchanged) _styleMark = MarkOf(s, _tool);
        foreach (var c in _chains.Concat(_cleared?.Chains ?? [])) c.StyleName = Now(ToolOf(c.Profile), c.StyleName);
        if (_activeChain is { } line) line.StyleName = Now(ToolOf(line.Profile), line.StyleName);
        foreach (var p in _plots.Concat(_cleared?.Plots ?? []))
        {
            p.StyleName = Now(PlannerTool.Plots, p.StyleName);
            p.Profile.Interior = Now(PlannerTool.Interiors, p.Profile.Interior);
        }
        if (tool == PlannerTool.Interiors)
            Replace(s.CustomPlotPresets, _ => true, kept =>
            {
                if (!PlotPreset.TryParse(kept, 0, out var saved) || Now(tool, saved!.Profile.Interior) is var inside && inside == saved.Profile.Interior) return kept;
                saved.Profile.Interior = inside;
                return saved.Format();
            });
        FollowRenames(s, _networkItems);
        _nameTyped = false;
        SaveConfigLater();
        log.Info($"{ToolNoun(tool).ToLowerInvariant()} style '{was}' is called '{name}' now");
    }

    /// <summary>What is built keeps the name that it was built with. This gives it the one that its style has now.</summary>
    private static void FollowRenames(PlannerClientConfig s, List<BuiltNetworkItem> built)
    {
        if (s.RenamedStyles.Count == 0) return;
        foreach (var item in built)
        {
            if (item.Chain is { } c) c.StyleName = NameSince(s, ToolOf(c.Profile), c.StyleName);
            if (item.Plot is not { } p) continue;
            p.StyleName = NameSince(s, PlannerTool.Plots, p.StyleName);
            p.Profile.Interior = NameSince(s, PlannerTool.Interiors, p.Profile.Interior);
        }
    }

    /// <summary>What a name became, with what follows it ("My Road, Mossy, with Hedge"). A name that the player has given to
    /// something else since stays.</summary>
    private static string NameSince(PlannerClientConfig s, PlannerTool tool, string name)
    {
        var start = $"{tool}::";
        foreach (var kept in s.RenamedStyles)
        {
            if (!kept.StartsWith(start, StringComparison.Ordinal) || kept.Split("::") is not { Length: 3 } o) continue;
            // With other capital letters it still is the same one.
            var same = o[1].Equals(o[2], StringComparison.OrdinalIgnoreCase);
            if (PlanStyle.Starts(name, o[1]) && (same || !IsOwnName(s, tool, name, o[1].Length))) name = o[2] + name[o[1].Length..];
        }
        return name;
    }
}
