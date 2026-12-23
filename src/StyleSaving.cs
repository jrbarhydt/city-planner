using Kiln;

namespace CityPlanner;

/// <summary>What a changed style is called, saving it, taking changes back, and keeping the built-in styles' materials up to
/// date with what the player may use.</summary>
internal sealed partial class PlannerMode
{
    /// <summary>The style in the settings that a tool works on: a road, canal or bridge, or a plot.</summary>
    private sealed record Draft(PlannerTool Tool, RoadProfile? Road, PlotProfile? Plot)
    {
        public List<CrossSectionBox> Parts => Plot?.PerimeterBoxes ?? Road!.Boxes;

        public byte MaterialOf(CrossSectionBox part) => Plot is { } p
            ? part.IsFluidOrAir ? p.LiningMaterial(part) : p.EffectivePerimeterMaterial(part)
            : Road!.EffectiveMaterial(part);
    }

    private const int MaxStyleName = 48;

    private string _nameField = "";
    private bool _nameTyped;            // the player wrote the name, so changes don't replace it
    private string _nameFieldFor = "";  // the style and item the name was written for

    private Draft DraftOf(PlannerClientConfig s, PlannerTool tool) => tool switch
    {
        PlannerTool.Plots => new(tool, null, PlotProfile.FromConfig(s)),
        PlannerTool.Canals => new(tool, RoadProfile.CanalFromConfig(s), null),
        PlannerTool.Bridges => new(tool, RoadProfile.BridgeFromConfig(s), null),
        _ => new(tool, RoadProfile.FromConfig(s), null),
    };

    private static string ActiveName(PlannerClientConfig s, PlannerTool tool) => tool switch
    {
        PlannerTool.Canals => s.ActiveCanalPreset,
        PlannerTool.Bridges => s.ActiveBridgePreset,
        PlannerTool.Plots => s.ActivePlotPreset,
        _ => s.ActivePreset,
    };

    private static void SetActiveName(PlannerClientConfig s, PlannerTool tool, string name)
    {
        switch (tool)
        {
            case PlannerTool.Canals: s.ActiveCanalPreset = name; break;
            case PlannerTool.Bridges: s.ActiveBridgePreset = name; break;
            case PlannerTool.Plots: s.ActivePlotPreset = name; break;
            default: s.ActivePreset = name; break;
        }
    }

    private static List<string> SavedStyles(PlannerClientConfig s, PlannerTool tool) => tool switch
    {
        PlannerTool.Canals => s.CustomCanalPresets,
        PlannerTool.Bridges => s.CustomBridgePresets,
        PlannerTool.Plots => s.CustomPlotPresets,
        _ => s.CustomPresets,
    };

    private static RoadPreset.BuiltInSpec[] BuiltInRoads(PlannerTool tool) => tool switch
    {
        PlannerTool.Canals => RoadPreset.CanalBuiltInSpecs,
        PlannerTool.Bridges => RoadPreset.BridgeBuiltInSpecs,
        _ => RoadPreset.BuiltInSpecs,
    };

    private void ApplyDraft(PlannerClientConfig s, Draft d, bool immediate = true, string? name = "")
    {
        if (d.Plot is { } plot) ApplyPlotProfileChange(s, plot, immediate, name);
        else ApplyProfileChange(s, d.Road!, immediate, name, KindOf(d.Tool));
    }

    // ---- names ----

    /// <summary>The style that a name stands for, or that "Cobble Street, Dirt Curb" was made from.</summary>
    private StyleChoice? StyleBehind(PlannerClientConfig s, PlannerTool tool, string name)
    {
        var styles = StylesFor(s, tool);
        if (IndexOfStyle(styles, name) is var at and >= 0) return styles[at];
        StyleChoice? from = null;
        foreach (var style in styles)
            if (name.StartsWith(style.Name + ",", StringComparison.OrdinalIgnoreCase) && style.Name.Length > (from?.Name.Length ?? 0)) from = style;
        return from;
    }

    /// <summary>The name for a style that was just changed. A style of the player's own keeps its name.</summary>
    private string NameAfterChange(PlannerClientConfig s, Draft d)
    {
        if (StyleBehind(s, d.Tool, ActiveName(s, d.Tool)) is not { } from) return "";
        return from.Saved || Difference(d, from) is not { } what ? from.Name : NewName(s, d.Tool, from, what);
    }

    private string NewName(PlannerClientConfig s, PlannerTool tool, StyleChoice from, string what)
    {
        var name = $"{from.Name}, {what}";
        if (name.Length > MaxStyleName - 4) name = name[..(MaxStyleName - 4)].TrimEnd();
        var styles = StylesFor(s, tool);
        for (var n = 2; IndexOfStyle(styles, name) >= 0 && n < 100; n++) name = $"{from.Name}, {what} {n}";
        return name;
    }

    /// <summary>In a few words, the first thing that sets a style apart from the one it was made from. Null: nothing does.</summary>
    private string? Difference(Draft d, StyleChoice from)
    {
        static string Size(int cells) => $"{cells * 0.5f:0.#} m";
        var was = new Draft(d.Tool, from.Road, from.Plot);
        if (was.Parts.Count < d.Parts.Count)
        {
            foreach (var b in d.Parts)
                if (!was.Parts.Exists(o => o.Name == b.Name)) return $"with {b.Name}";
            return "with More Parts";
        }
        if (was.Parts.Count > d.Parts.Count)
        {
            foreach (var b in was.Parts)
                if (!d.Parts.Exists(o => o.Name == b.Name)) return $"no {b.Name}";
            return "with Fewer Parts";
        }
        if (d.Plot is { } plot && was.Plot is { } old)
        {
            if (plot.EffectivePadMaterial != old.EffectivePadMaterial) return $"{ShortName(plot.EffectivePadMaterial)} Pad";
            if (plot.EffectiveFoundationMaterial != old.EffectiveFoundationMaterial) return $"{ShortName(plot.EffectiveFoundationMaterial)} Foundation";
        }
        for (var i = 0; i < d.Parts.Count; i++)
            if ((d.Plot is not null || !d.Parts[i].IsFluidOrAir) && d.MaterialOf(d.Parts[i]) != was.MaterialOf(was.Parts[i]))
                return $"{ShortName(d.MaterialOf(d.Parts[i]))} {d.Parts[i].Name}";

        if (d.Plot is { } now && was.Plot is { } before)
        {
            if (now.ElevationOffsetCells != before.ElevationOffsetCells)
                return now.ElevationOffsetCells == 0 ? "Level" : now.ElevationOffsetCells > 0 ? $"Raised {Size(now.ElevationOffsetCells)}" : $"Lowered {Size(-now.ElevationOffsetCells)}";
            for (var i = 0; i < d.Parts.Count; i++)
                if (d.Parts[i].HeightCells != was.Parts[i].HeightCells) return $"{Size(d.Parts[i].HeightCells)} {d.Parts[i].Name}";
            if (now.GateWidthCells != before.GateWidthCells) return now.GateWidthCells == 0 ? "no Gate" : $"{Size(now.GateWidthCells)} Gate";
            if (now.Posts != before.Posts) return now.Posts ? "with Posts" : "no Posts";
            if (now.Steps != before.Steps) return now.Steps switch { GateSteps.None => "no Stairs", GateSteps.Ramp => "with Ramp", _ => "with Stairs" };
            if (now.StepsInside != before.StepsInside) return now.StepsInside ? "Stairs Inside" : "Stairs Outside";
            if (now.EffectiveStepMaterial != before.EffectiveStepMaterial) return $"{ShortName(now.EffectiveStepMaterial)} Stairs";
            if (now.PadThicknessCells != before.PadThicknessCells) return "Thicker Pad";
            if (now.FillPadToGround != before.FillPadToGround || now.CarvePadAbove != before.CarvePadAbove) return "Changed";
        }
        else if (d.Road is { } road && was.Road is { } oldRoad)
        {
            if (MathF.Abs(road.TotalWidthMetres - oldRoad.TotalWidthMetres) > 0.01f) return $"{road.TotalWidthMetres:0.#} m";
            if (road.Bridge is { } b && oldRoad.Bridge is { } o && b != o)
            {
                if (b.ArchRiseCells != o.ArchRiseCells) return b.ArchRiseCells == 0 ? "Flat" : $"{Size(b.ArchRiseCells)} Arch";
                if (b.DeckClearanceCells != o.DeckClearanceCells) return $"{Size(b.DeckClearanceCells)} Clearance";
                if (b.PierSpacingCells != o.PierSpacingCells) return b.PierSpacingCells == 0 ? "no Piers" : $"Piers {Size(b.PierSpacingCells)}";
                return b.VaultedUnderside != o.VaultedUnderside ? (b.VaultedUnderside ? "Vaulted" : "no Vault") : "New Piers";
            }
        }
        for (var i = 0; i < d.Parts.Count; i++)
            if (d.Parts[i] with { MaterialId = 0 } != was.Parts[i] with { MaterialId = 0 }) return $"New {d.Parts[i].Name}";
        return null;
    }

    private string ShortName(byte material)
    {
        var name = ResolveMaterialName(material);
        foreach (var end in (ReadOnlySpan<string>)[" Block", " Blocks", " Road"])
            if (name.EndsWith(end, StringComparison.OrdinalIgnoreCase)) return name[..^end.Length];
        return name;
    }

    // ---- saving ----

    /// <summary>Keeps the style under this name, over the one of the player's that has it already.</summary>
    private void SaveStyle(PlannerClientConfig s, Draft d, string name)
    {
        // Each part keeps the material it has now, also where it only follows another part.
        string kept;
        if (d.Plot is { } p)
        {
            var whole = p.Clone();
            whole.PadMaterial = p.EffectivePadMaterial;
            whole.PadFoundationMaterial = p.EffectiveFoundationMaterial;
            for (var i = 0; i < whole.PerimeterBoxes.Count; i++)
                if (!whole.PerimeterBoxes[i].IsFluidOrAir)
                    whole.PerimeterBoxes[i] = whole.PerimeterBoxes[i] with { MaterialId = p.EffectivePerimeterMaterial(p.PerimeterBoxes[i]) };
            kept = new PlotPreset(name, whole, BuiltIn: false).Format();
        }
        else
        {
            var road = d.Road!;
            var parts = road.Boxes.Select(b => b with { MaterialId = b.IsFluidOrAir ? (byte)0 : road.EffectiveMaterial(b) }).ToList();
            kept = new RoadPreset(name, parts, BuiltIn: false, Bridge: road.Bridge).Format();
        }

        var list = SavedStyles(s, d.Tool);
        var at = list.FindIndex(raw => raw.IndexOf("::", StringComparison.Ordinal) is var end and > 0 && raw[..end].Trim().Equals(name, StringComparison.OrdinalIgnoreCase));
        if (at >= 0) list[at] = kept;
        else list.Add(kept);
        SetActiveName(s, d.Tool, name);
        switch (_edited)
        {
            case PlannedChain c: c.StyleName = name; break;
            case PlannedPlot plot: plot.StyleName = name; break;
        }
        _nameTyped = false;
        SaveConfigLater();
        log.Info($"saved {ToolNoun(d.Tool).ToLowerInvariant()} style '{name}'");
    }

    private void DeleteSavedStyle(PlannerClientConfig s, PlannerTool tool, string name)
    {
        SavedStyles(s, tool).RemoveAll(raw => raw.IndexOf("::", StringComparison.Ordinal) is var end and > 0 && raw[..end].Trim().Equals(name, StringComparison.OrdinalIgnoreCase));
        s.FavoriteStyles.RemoveAll(o => IsKeyOf(o, tool, name));
        SaveConfigLater();
        log.Info($"deleted {ToolNoun(tool).ToLowerInvariant()} style '{name}'");
    }

    // ---- taking changes back ----

    private readonly List<PlacingStyle> _styleBefore = []; // the style before each change on the Details page, the newest last
    private PlacingStyle? _styleNow;
    private string _styleMark = "";
    private (PlannerTool Tool, object? Item) _styleBeforeFor;

    private static string MarkOf(PlannerClientConfig s, PlannerTool tool) => tool switch
    {
        PlannerTool.Plots => s.CurrentPlotProfile,
        PlannerTool.Canals => string.Join(";", s.CurrentCanalBoxes) + s.SealCanalEnds,
        PlannerTool.Bridges => string.Join(";", s.CurrentBridgeBoxes) + BridgeSpec.FromConfig(s).Format(),
        _ => string.Join(";", s.CurrentBoxes) + s.HugTerrain,
    } + ActiveName(s, tool);

    /// <summary>Every frame of the Details page: notices a finished change and keeps what was there before it.</summary>
    private void KeepForUndo(PlannerClientConfig s)
    {
        var fresh = _styleNow is null || _styleBeforeFor.Tool != _tool || !ReferenceEquals(_styleBeforeFor.Item, _edited);
        if (!fresh && _cutDragMode != CutDragMode.None) return;
        var mark = MarkOf(s, _tool);
        if (!fresh && mark == _styleMark) return;
        if (fresh) _styleBefore.Clear();
        else _styleBefore.Add(_styleNow!);
        if (_styleBefore.Count > 60) _styleBefore.RemoveAt(0);
        _styleBeforeFor = (_tool, _edited);
        _styleNow = new PlacingStyle(s);
        _styleMark = mark;
    }

    private void UndoStyleChange(PlannerClientConfig s, bool all = false)
    {
        if (_styleBefore.Count == 0) return;
        CancelCutawayDrag();
        var back = _styleBefore[all ? 0 : ^1];
        if (all) _styleBefore.Clear();
        else _styleBefore.RemoveAt(_styleBefore.Count - 1);
        back.PutBack(s);
        _styleNow = back;
        _styleMark = MarkOf(s, _tool);
        _styleEditedSinceSelect = true;
        SaveConfigLater();
        OnPlanEdited(immediatePreview: true);
    }

    // ---- materials ----

    // What the player could use when the built-in styles last got their materials.
    private object? _pickedFrom;
    private HashSet<byte>? _pickedLearned;
    private bool _pickedCreative;

    /// <summary>Gives the built-in styles in hand and in the plan their first choice of material again when Creative is switched
    /// or a recipe is learned. A material that the player chose stays, and so does everything that is built.</summary>
    private void FollowAllowedMaterials(PlannerClientConfig s)
    {
        var creative = _state?.Creative == true;
        var learned = _learnedMaterials;
        if (_materials is not { Count: > 0 } all || (!creative && learned is null)) return;
        if (ReferenceEquals(_pickedFrom, all) && _pickedCreative == creative && (creative || ReferenceEquals(_pickedLearned, learned))) return;

        Func<byte, bool>? before = null;
        if (_pickedFrom is not null)
        {
            var (wasCreative, wasLearned) = (_pickedCreative, _pickedLearned);
            before = m => wasCreative || wasLearned?.Contains(m) == true;
        }
        (_pickedFrom, _pickedCreative, _pickedLearned) = (all, creative, learned);

        var inPlan = false;
        foreach (var c in _chains)
        {
            if (c.ReplacingEntryId != 0 || WithAllowedMaterials(s, new(ToolOf(c.Profile), c.Profile, null), c.StyleName, before) is not { Road: { } road }) continue;
            c.Profile = road;
            inPlan = true;
        }
        foreach (var p in _plots)
        {
            if (p.ReplacingEntryId != 0 || WithAllowedMaterials(s, new(PlannerTool.Plots, null, p.Profile), p.StyleName, before) is not { Plot: { } plot }) continue;
            p.Profile = plot;
            inPlan = true;
        }
        if (_placing is null) RefreshHeldStyles(s, before);
        else if (_edited is { } item && ReplacingId(item) == 0) LoadStyle(s, item);
        if (inPlan) OnPlanEdited(immediatePreview: true);
    }

    /// <summary>The same for the styles that new roads, canals, bridges and plots get.</summary>
    private void RefreshHeldStyles(PlannerClientConfig s, Func<byte, bool>? before)
    {
        if (_pickedFrom is null) return;
        var changed = 0;
        foreach (var tool in Enum.GetValues<PlannerTool>())
        {
            if (WithAllowedMaterials(s, DraftOf(s, tool), ActiveName(s, tool), before) is not { } fresh) continue;
            fresh.Road?.SaveToConfig(s);
            fresh.Plot?.SaveToConfig(s);
            changed++;
        }
        if (changed == 0) return;
        SaveConfigLater();
        log.Info($"{changed} styles got new materials ({(_pickedCreative ? "Creative" : "learned recipes")})");
    }

    /// <summary>Null when nothing changes.</summary>
    /// <param name="before">What the player could use until now: tells materials that were chosen from those that came with the
    /// style. Not known: only styles that are just as they came are looked at.</param>
    private Draft? WithAllowedMaterials(PlannerClientConfig s, Draft d, string name, Func<byte, bool>? before)
    {
        foreach (var raw in SavedStyles(s, d.Tool))
            if (raw.StartsWith(name + "::", StringComparison.OrdinalIgnoreCase)) return null;

        var fallback = (byte)Math.Clamp(s.SelectedMaterial, 0, 255);
        Draft? now = null, old = null;
        var asItCame = false;
        bool IsFrom(string style) => (asItCame = name.Equals(style, StringComparison.OrdinalIgnoreCase)) || name.StartsWith(style + ",", StringComparison.OrdinalIgnoreCase);
        if (d.Plot is not null)
        {
            foreach (var spec in PlotPreset.BuiltInSpecs)
            {
                if (!IsFrom(spec.Name)) continue;
                now = new(d.Tool, null, PlotPreset.ResolveBuiltIn(spec, _materials, IsMaterialAllowed, fallback));
                if (before is not null) old = new(d.Tool, null, PlotPreset.ResolveBuiltIn(spec, _materials, before, fallback));
                break;
            }
        }
        else
        {
            foreach (var spec in BuiltInRoads(d.Tool))
            {
                if (!IsFrom(spec.Name)) continue;
                RoadProfile Made(Func<byte, bool> allowed) => new(fallback, RoadPreset.ResolveBuiltIn(spec, _materials, allowed, fallback));
                now = new(d.Tool, Made(IsMaterialAllowed), null);
                if (before is not null) old = new(d.Tool, Made(before), null);
                break;
            }
        }
        if (now is null || (!asItCame && old is null)) return null;

        var changed = false;
        byte Pick(byte has, byte came, byte wanted)
        {
            // One that wasn't allowed any more has been taken out already.
            var untouched = asItCame || has == came || ((has == 0 || has == fallback) && !IsMaterialAllowed(came));
            if (!untouched || has == wanted) return has;
            changed = true;
            return wanted;
        }

        List<CrossSectionBox> parts = [.. d.Parts];
        for (var i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            var at = i < now.Parts.Count && now.Parts[i].Name == part.Name ? i : now.Parts.FindIndex(b => b.Name == part.Name);
            if (at < 0 || part.IsFluidOrAir) continue;
            parts[i] = part with { MaterialId = Pick(part.MaterialId, old?.Parts[at].MaterialId ?? 0, now.Parts[at].MaterialId) };
        }
        if (d.Plot is { } plot)
        {
            var next = plot.Clone();
            next.PadMaterial = Pick(plot.PadMaterial, old?.Plot!.PadMaterial ?? 0, now.Plot!.PadMaterial);
            next.PadFoundationMaterial = Pick(plot.PadFoundationMaterial, old?.Plot!.PadFoundationMaterial ?? 0, now.Plot.PadFoundationMaterial);
            next.PerimeterBoxes.Clear();
            next.PerimeterBoxes.AddRange(parts);
            return changed ? new(d.Tool, null, next) : null;
        }
        var road = d.Road!;
        var first = parts.Find(b => !b.IsFluidOrAir && b.MaterialId != 0)?.MaterialId ?? road.FallbackMaterial;
        return changed ? new(d.Tool, new RoadProfile(first, parts, road.LevelElevation, road.SealEnds, road.Bridge), null) : null;
    }
}
