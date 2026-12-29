using Kiln;

namespace CityPlanner;

/// <summary>What a changed style is called, saving it as a style or a variant, taking changes back, and keeping the styles'
/// materials up to date with what the player may use.</summary>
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

    private const int MaxNameTyped = 48;
    private const int MaxFullName = 92; // with the variant and what is changed

    /// <summary>How long the name of a variant can be, with room for the style's name in front of it and for a change after it.</summary>
    private static int MostForVariant(string style) => Math.Clamp(MaxFullName - 22 - style.Length, 12, MaxNameTyped);

    private string _nameField = "";
    private bool _nameTyped;            // the player wrote the name, so changes don't replace it
    private string _nameFieldFor = "";  // the style and item the name was written for
    private bool? _saveAsStyle;         // what the player chose to save it as; null: what fits the change

    private Draft DraftOf(PlannerClientConfig s, PlannerTool tool) => tool switch
    {
        PlannerTool.Plots => new(tool, null, PlotProfile.FromConfig(s)),
        PlannerTool.Interiors => new(tool, null, PlotProfile.FromConfig(s) is var on ? InsideOf(on, IsBare(on, EdgeInHand(s))) : null),
        PlannerTool.Canals => new(tool, RoadProfile.CanalFromConfig(s), null),
        PlannerTool.Bridges => new(tool, RoadProfile.BridgeFromConfig(s), null),
        _ => new(tool, RoadProfile.FromConfig(s), null),
    };

    private static string ActiveName(PlannerClientConfig s, PlannerTool tool) => tool switch
    {
        PlannerTool.Canals => s.ActiveCanalPreset,
        PlannerTool.Bridges => s.ActiveBridgePreset,
        PlannerTool.Plots => s.ActivePlotPreset,
        PlannerTool.Interiors => PlotProfile.FromConfig(s).Interior,
        _ => s.ActivePreset,
    };

    private static void SetActiveName(PlannerClientConfig s, PlannerTool tool, string name)
    {
        name = Names.Cut(name, MaxFullName);
        switch (tool)
        {
            case PlannerTool.Canals: s.ActiveCanalPreset = name; break;
            case PlannerTool.Bridges: s.ActiveBridgePreset = name; break;
            case PlannerTool.Plots: s.ActivePlotPreset = name; break;
            case PlannerTool.Interiors:
                // It is kept with the plot.
                if (string.IsNullOrWhiteSpace(s.CurrentPlotProfile)) break;
                var plot = PlotProfile.FromConfig(s);
                plot.Interior = name;
                plot.SaveToConfig(s);
                break;
            default: s.ActivePreset = name; break;
        }
    }

    private static List<string> SavedStyles(PlannerClientConfig s, PlannerTool tool) => tool switch
    {
        PlannerTool.Canals => s.CustomCanalPresets,
        PlannerTool.Bridges => s.CustomBridgePresets,
        PlannerTool.Plots => s.CustomPlotPresets,
        PlannerTool.Interiors => s.CustomInteriors,
        _ => s.CustomPresets,
    };

    /// <summary>The name of a saved style, which is kept in front of its parts.</summary>
    private static string SavedName(string raw) => raw.IndexOf("::", StringComparison.Ordinal) is var end and > 0 ? raw[..end].Trim() : "";

    private static bool IsSavedStyle(PlannerClientConfig s, PlannerTool tool, string name) =>
        SavedStyles(s, tool).Exists(raw => IsKeptAs(raw, name));

    private static bool IsKeptAs(string raw, string name) => SavedName(raw).Equals(name, StringComparison.OrdinalIgnoreCase);

    private void ApplyDraft(PlannerClientConfig s, Draft d, bool immediate = true, string? name = "")
    {
        if (d.Tool == PlannerTool.Interiors)
        {
            var on = PlotProfile.FromConfig(s);
            var next = WithInside(on, d.Plot!, IsBare(on, EdgeInHand(s)));
            if (name is not null) next.Interior = name.Length > 0 ? name : NameAfterChange(s, d);
            next.SaveToConfig(s);
            StyleChanged(immediate);
        }
        else if (d.Plot is { } plot) ApplyPlotProfileChange(s, plot, immediate, name);
        else ApplyProfileChange(s, d.Road!, immediate, name, KindOf(d.Tool));
    }

    // ---- names ----

    /// <summary>The name for a style that was just changed: what it was made from, and what is different.</summary>
    private string NameAfterChange(PlannerClientConfig s, Draft d)
    {
        if (StyleBehind(s, d.Tool, ActiveName(s, d.Tool)) is not { } from) return "";
        return Difference(d, from) is { } what ? NewName(s, d.Tool, from.FullName, what) : from.FullName;
    }

    /// <summary>"Street, Dirt Curb", with a number when there is one like that already.</summary>
    private string NewName(PlannerClientConfig s, PlannerTool tool, string from, string what) => FreeName(s, tool, $"{from}, {what}");

    /// <summary>The name, with a number when a style or variant has it already.</summary>
    private string FreeName(PlannerClientConfig s, PlannerTool tool, string name)
    {
        var first = name = Names.Cut(name, MaxFullName - 4);
        for (var n = 2; n < 100 && WhoHas(s, tool, name) is not null; n++) name = $"{first} {n}";
        return name;
    }

    /// <summary>In a few words, the first thing that sets a style apart from the one it was made from. Null: nothing does.</summary>
    private string? Difference(Draft d, StyleChoice from) => ShapeDifference(d, from) ?? MaterialDifference(d, from);

    /// <summary>The first difference in its parts, their sizes and the options. With one, it isn't a variant of that style any more.</summary>
    private static string? ShapeDifference(Draft d, StyleChoice from)
    {
        static string Size(int cells) => $"{cells * 0.5f:0.#} m";
        if (d is { Tool: PlannerTool.Interiors, Plot: { IsPond: false } floor }) return LayoutDifference(floor.Layout, from.Plot?.Layout);
        // A pond without an edge around it only has sizes as what lies in the plot, and a floor only as the plot.
        if (d.Plot is { } p && p.IsPond != (d.Tool == PlannerTool.Interiors)) return null;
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
        if (d.Plot is { } now && was.Plot is { } before)
        {
            if (WalkDifference(now.Walk, before.Walk) is { } walk) return walk;
            if (now.WaterDownCells != before.WaterDownCells) return now.WaterDownCells < before.WaterDownCells ? "Higher Water" : "Lower Water";
            if (now.IsPond && now.ElevationOffsetCells != before.ElevationOffsetCells) return $"{Size(now.PondDepthCells)} Deep";
            if (now.ShoreCells != before.ShoreCells) return now.ShoreCells == 0 ? "no Shore" : $"{Size(now.ShoreCells)} Shore";
            if (now.Straight != before.Straight) return $"{(now.Straight ? "Straight" : "Rounded")} {(now.IsPond ? "Edge" : "Corners")}";
            if (now.Uneven != before.Uneven) return now.Uneven < before.Uneven ? "Smoother" : "Wilder";
            if (now.ElevationOffsetCells != before.ElevationOffsetCells)
                return now.ElevationOffsetCells == 0 ? "Level" : now.ElevationOffsetCells > 0 ? $"Raised {Size(now.ElevationOffsetCells)}" : $"Lowered {Size(-now.ElevationOffsetCells)}";
            for (var i = 0; i < d.Parts.Count; i++)
                if (d.Parts[i].HeightCells != was.Parts[i].HeightCells) return $"{Size(d.Parts[i].HeightCells)} {d.Parts[i].Name}";
            if (now.GateWidthCells != before.GateWidthCells) return now.GateWidthCells == 0 ? "no Gate" : $"{Size(now.GateWidthCells)} Gate";
            if (now.Posts != before.Posts) return now.Posts ? "with Posts" : "no Posts";
            if (now.Steps != before.Steps) return now.Steps switch { GateSteps.None => "no Stairs", GateSteps.Ramp => "with Ramp", _ => "with Stairs" };
            if (now.StepsInside != before.StepsInside) return now.StepsInside ? "Stairs Inside" : "Stairs Outside";
            if (now.PadThicknessCells != before.PadThicknessCells) return $"{Size(now.PadThicknessCells)} Pad";
            if (now.FoundationCells != before.FoundationCells) return now.FoundationCells == 0 ? "no Foundation" : $"{Size(now.FoundationCells)} Foundation";
            if (now.FillPadToGround != before.FillPadToGround || now.CarvePadAbove != before.CarvePadAbove) return "Changed";
            if (now.Pond is { } pond && before.Pond is { } its && pond.RoomCells != its.RoomCells) return $"{Size(pond.RoomCells)} around the {(pond.IsLevelPool ? "Pool" : "Pond")}";
        }
        else if (d.Road is { } road && was.Road is { } oldRoad)
        {
            if (MathF.Abs(road.TotalWidthMetres - oldRoad.TotalWidthMetres) > 0.01f) return $"{road.TotalWidthMetres:0.#} m";
            if (road.Bridge is { } b && oldRoad.Bridge is { } o)
            {
                if (b.ArchRiseCells != o.ArchRiseCells) return b.ArchRiseCells == 0 ? "Flat" : $"{Size(b.ArchRiseCells)} Arch";
                if (b.DeckClearanceCells != o.DeckClearanceCells) return $"{Size(b.DeckClearanceCells)} High";
                if (b.PierSpacingCells != o.PierSpacingCells) return b.PierSpacingCells == 0 ? "no Piers" : $"Piers {Size(b.PierSpacingCells)}";
                if (b.VaultedUnderside != o.VaultedUnderside) return b.VaultedUnderside ? "Vaulted" : "no Vault";
                if (b.PierWidthCells != o.PierWidthCells) return $"{Size(b.PierWidthCells)} Piers";
            }
        }
        for (var i = 0; i < d.Parts.Count; i++)
        {
            var (part, old) = (d.Parts[i], was.Parts[i]);
            if (part.Run != old.Run) return part.Run == PartRun.Solid ? $"Solid {part.Name}" : $"with {part.Run}";
            if (part.EveryCells != old.EveryCells || part.PostCells != old.PostCells) return $"{part.Run} {Size(part.EveryCells)}";
        }
        for (var i = 0; i < d.Parts.Count; i++)
            if (d.Parts[i] with { MaterialId = 0, Name = "" } != was.Parts[i] with { MaterialId = 0, Name = "" }) return $"New {d.Parts[i].Name}";
        return RenamedPart(d, from) is { } renamed ? $"with {renamed}" : null;
    }

    /// <summary>The first piece of a layout that isn't as it came.</summary>
    private static string? LayoutDifference(InteriorLayout? now, InteriorLayout? was)
    {
        if (now is null) return was is null ? null : "Cleared";
        // Laid out on a floor that had nothing on it.
        if (was is null) return now.Pieces.Count > 0 ? $"with {now.Pieces[0].Name}" : $"on {InteriorLayout.NameOf(now.Floor)}";
        if (now.Floor != was.Floor) return $"on {InteriorLayout.NameOf(now.Floor)}";
        if (now.Pieces.Count > was.Pieces.Count)
            return $"with {now.Pieces.FirstOrDefault(p => !was.Pieces.Exists(o => o.Kind == p.Kind))?.Name ?? "More Pieces"}";
        if (now.Pieces.Count < was.Pieces.Count)
            return $"no {was.Pieces.FirstOrDefault(p => !now.Pieces.Exists(o => o.Kind == p.Kind))?.Name ?? now.Pieces.LastOrDefault()?.Name ?? "Pieces"}";
        for (var i = 0; i < now.Pieces.Count; i++)
        {
            var (piece, old) = (now.Pieces[i], was.Pieces[i]);
            if (piece.Kind != old.Kind) return "Other Order";
            if (piece.Hidden != old.Hidden) return $"{(piece.Hidden ? "no" : "with")} {piece.Name}";
            if (piece.Water != old.Water || piece.Roof != old.Roof) return $"with {piece.Name}";
            if (piece.Fill != old.Fill) return $"{InteriorLayout.NameOf(piece.Fill)} {(piece.Kind == PieceKind.Roof ? "under " : "")}{piece.Name}";
            if (piece.Sides != old.Sides) return $"{piece.Name} with {piece.Sides}";
            if (piece[PieceNumber.Over] is var over && over != old[PieceNumber.Over])
                return over > 0 && over <= now.Pieces.Count ? $"{piece.Name} over {now.Pieces[over - 1].Name}" : piece.Kind == PieceKind.Roof ? $"Moved {piece.Name}" : $"{piece.Name} over all Paths";
            if (piece.Round != old.Round) return $"{(piece.Round ? "Round" : "Square")} {piece.Name}";
            foreach (var setting in piece.Rules.Settings)
                if (piece[setting.Number] != old[setting.Number]) return $"{setting.Text(piece[setting.Number])} {piece.Name}";
            if (piece.Place != old.Place) return $"{piece.Name} {(piece.Place == PiecePlace.Corners ? "in the Corners" : $"at the {piece.Place}")}";
        }
        return null;
    }

    /// <summary>The new name of a part, when its parts are otherwise as they were.</summary>
    private static string? RenamedPart(Draft d, StyleChoice from)
    {
        var was = new Draft(d.Tool, from.Road, from.Plot).Parts;
        if (was.Count != d.Parts.Count) return null;
        string? name = null;
        for (var i = 0; i < was.Count; i++)
        {
            if (d.Parts[i] with { MaterialId = 0, Name = "" } != was[i] with { MaterialId = 0, Name = "" }) return null;
            if (d.Parts[i].Name != was[i].Name) name ??= d.Parts[i].Name;
        }
        return name;
    }

    /// <summary>The first part that is made of something else. If that is all, it is another variant of the style.</summary>
    private string? MaterialDifference(Draft d, StyleChoice from)
    {
        var was = new Draft(d.Tool, from.Road, from.Plot);
        if (d is { Tool: PlannerTool.Interiors, Plot.Layout: { } layout })
        {
            foreach (var fill in layout.Used)
                if (was.Plot?.Layout is { } other && layout[fill] != 0 && other[fill] != 0 && layout[fill] != other[fill]) return $"{ShortName(layout[fill])} {InteriorLayout.NameOf(fill)}";
            return null;
        }
        // The floor with the materials of the style belongs to that.
        if (d.Tool == PlannerTool.Interiors && d.Plot is { IsPond: false } && from.Variant.IsSame) return null;
        if (d.Plot is { } plot && was.Plot is { } old)
        {
            if (plot.IsPond != old.IsPond || (plot.IsPond && d.Tool == PlannerTool.Plots)) return null;
            if (!IsOfInside(d, from, PartPad) && (plot.PadMaterial | old.PadMaterial) != 0 && plot.EffectivePadMaterial != old.EffectivePadMaterial) return $"{ShortName(plot.EffectivePadMaterial)} {(plot.IsPond ? "Bed" : "Pad")}";
            if (HasPart(d, PartFoundation) && !IsOfInside(d, from, PartFoundation) && (plot.PadFoundationMaterial | old.PadFoundationMaterial) != 0 && plot.EffectiveFoundationMaterial != old.EffectiveFoundationMaterial) return $"{ShortName(plot.EffectiveFoundationMaterial)} {(plot.IsPond ? "Shore" : "Foundation")}";
        }
        for (var i = 0; i < d.Parts.Count; i++)
        {
            var part = d.Parts[i];
            var at = OriginOf(d.Parts, i, was.Parts);
            if (IsOfInside(d, from, i)) continue;
            if (at < 0 || (d.Plot is null && part.IsFluidOrAir) || was.Parts[at].IsFluidOrAir != part.IsFluidOrAir) continue;
            // Neither has a block of its own: they show the main one, which isn't a change to this part.
            if (part.MaterialId == 0 && was.Parts[at].MaterialId == 0) continue;
            if (d.MaterialOf(part) != was.MaterialOf(was.Parts[at])) return $"{ShortName(d.MaterialOf(part))} {part.Name}";
        }
        if (d.Plot?.Walk is { } walk && was.Plot?.Walk is { } its)
            foreach (var fill in walk.Used)
                if (its.UseOf(fill) == walk.UseOf(fill) && d.Plot.EffectiveWalkMaterial(fill) != was.Plot.EffectiveWalkMaterial(fill)) return $"{ShortName(d.Plot.EffectiveWalkMaterial(fill))} {walk.NameOf(fill)}";
        if (d.Plot is { } now && was.Plot is { } before && now.Steps == before.Steps && StepCount(now) > 0 && now.EffectiveStepMaterial != before.EffectiveStepMaterial)
            return $"{ShortName(now.EffectiveStepMaterial)} {(now.Steps == GateSteps.Ramp ? "Ramp" : "Stairs")}";
        if (d.Road is { Bridge.PierSpacingCells: > 0 } road && was.Road is { IsBridge: true } oldRoad && road.EffectivePierMaterial() != oldRoad.EffectivePierMaterial())
            return $"{ShortName(road.EffectivePierMaterial())} Piers";
        return null;
    }

    /// <summary>Whether a part of a plot belongs to a floor with materials of its own, and not to the plot's style.</summary>
    private static bool IsOfInside(Draft d, StyleChoice from, int part)
    {
        if (d.Tool == PlannerTool.Plots && part == PartPad && d.Plot!.Layout is not null) return true;
        if (d.Tool != PlannerTool.Plots || from.Inside is not { Variant.IsSame: false } lies || !IsFloor(lies.Style)) return false;
        return part == PartPad || (part == PartFoundation && IsPlain(from.Style)) || (part >= 0 && InsideParts(d.Plot!)[part]);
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
        var from = StyleBehind(s, d.Tool, ActiveName(s, d.Tool));
        var inHand = "";
        var renamed = OwnStyles(s, d.Tool).Find(o => o.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } old ? NewPartNames(old.Parts, d) : [];
        var origin = OriginAfter(s, d.Tool, from, from is not null && MaterialDifference(d, from) is not null);
        // The variants of a plain floor say nothing about what is laid out now.
        if (d is { Tool: PlannerTool.Interiors, Plot.Layout: not null } && BuiltInStyle(d.Tool, origin.From) is not PlotStyle { Layout: not null }) origin = new(UsualGarden, "", []);
        if (from is { Style: PlayerStyle own } && from.Variant != own.Variants[0] && own.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
            MaterialDifference(d, from) is null)
        {
            // It is in another variant now: the style keeps the materials it was saved with.
            var saved = own.Variants[0].Own!.Renamed(renamed);
            d = d with { Road = d.Road is null ? null : saved.On(d.Road, _ => true), Plot = d.Plot is null ? null : saved.On(d.Plot, _ => true) };
            inHand = from.FullName;
            origin = own.Origin;
        }

        // Saved over: the name that the player gave to how it is saved stays.
        if (from is { Style: PlayerStyle { Origin.Start: { Length: > 0 } start } same } && same.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
            origin.Start.Length == 0 && same.Parent?.Variants.Any(v => v.Name == start) != true)
            origin = origin with { Start = start };

        // Each part keeps the material it has now, also where it only follows another part.
        var blocks = inHand.Length > 0 ? PartBlocks.From(d.Road, d.Plot) : BlocksToKeep(d, from);
        if (d.Tool == PlannerTool.Interiors)
        {
            // A pond by itself, wherever it lies now.
            var alone = d.Plot!.Clone();
            (alone.Interior, alone.RoomCells) = ("", PlotProfile.NoRoom);
            d = d with { Plot = alone };
        }
        var kept = d.Plot is { } plot
            ? new PlotPreset(name, blocks.On(plot, _ => true), BuiltIn: false).Format()
            : new RoadPreset(name, blocks.On(d.Road!, _ => true).Boxes, BuiltIn: false, Bridge: d.Road!.Bridge).Format();
        if (from is not null && !from.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) TakeVariantsAlong(s, d, from, name);
        Keep(SavedStyles(s, d.Tool), kept, raw => IsKeptAs(raw, name));
        Keep(s.StyleOrigins, origin.Format(d.Tool, name), raw => StyleOrigin.IsFor(raw, d.Tool, name));
        // Its variants know the parts by their names.
        for (var i = 0; renamed.Count > 0 && i < s.CustomVariants.Count; i++)
            if (SavedVariant.Parse(s.CustomVariants[i]) is { } v && v.IsFor(d.Tool, name))
                s.CustomVariants[i] = (v with { Blocks = v.Blocks.Renamed(renamed) }).Format();
        HasSaved(s, d.Tool, inHand.Length > 0 ? inHand : name);
    }

    /// <summary>The blocks to save. A part of the player's own style that shows another one, because its own isn't learned here,
    /// keeps its own.</summary>
    private PartBlocks BlocksToKeep(Draft d, StyleChoice? from)
    {
        var now = PartBlocks.From(d.Road, d.Plot);
        if (from?.Variant.Own is not { } own) return now;
        var wasParts = new Draft(d.Tool, from.Road, from.Plot).Parts;
        var kept = new PartBlocks();
        // By what is set and not by what shows: a part without a block of its own shows the main one, which can be another one by now.
        void Add(string part, byte? shows, bool unchanged, byte? saved)
        {
            var standsIn = unchanged && saved is { } block and not 0 && !IsMaterialAllowed(block);
            if ((standsIn ? saved : shows) is { } keep) kept.Add(part, keep);
        }
        for (var i = 0; i < d.Parts.Count; i++)
        {
            var at = OriginOf(d.Parts, i, wasParts);
            var unchanged = at >= 0 && d.Parts[i].MaterialId == wasParts[at].MaterialId;
            Add(d.Parts[i].Name, now.All[i].Block, unchanged, at < 0 ? null : own.Of(wasParts[at].Name, at));
        }
        void AddOther(string part, int? set, int? wasSet) => Add(part, now.Of(part), set == wasSet, own.Of(part));
        AddOther(PartBlocks.Pad, d.Plot?.PadMaterial, from.Plot?.PadMaterial);
        AddOther(PartBlocks.Foundation, d.Plot?.PadFoundationMaterial, from.Plot?.PadFoundationMaterial);
        AddOther(PartBlocks.Steps, d.Plot?.StepMaterial, from.Plot?.StepMaterial);
        AddOther(PartBlocks.Piers, d.Road?.Bridge?.PierMaterialId, from.Road?.Bridge?.PierMaterialId);
        if (d.Plot?.Layout is { } layout)
            foreach (var fill in InteriorLayout.WithBlocks) AddOther(PartBlocks.NameOf(fill), layout[fill], from.Plot?.Layout?[fill]);
        if (d.Plot?.Walk is { } walk)
            foreach (var fill in CoveredWalk.WithBlocks) AddOther(PartBlocks.NameOfWalk(fill), walk[fill], from.Plot?.Walk?[fill]);
        return kept;
    }

    /// <summary>What parts of a style are called now, by what they were called.</summary>
    private static Dictionary<string, string> NewPartNames(List<CrossSectionBox> was, Draft d)
    {
        Dictionary<string, string> names = [];
        for (var i = 0; i < d.Parts.Count; i++)
            if (OriginOf(d.Parts, i, was) is >= 0 and var at && was[at].Name != d.Parts[i].Name) names[was[at].Name] = d.Parts[i].Name;
        return names;
    }

    /// <summary>Keeps the materials as a variant of this style, over the one of the player's that has the name already.</summary>
    private void SaveVariant(PlannerClientConfig s, Draft d, PlanStyle style, string name)
    {
        var from = StyleBehind(s, d.Tool, ActiveName(s, d.Tool));
        // Not the materials of a floor that has its own.
        if (d.Tool == PlannerTool.Plots && from?.Inside is { Variant.IsSame: false } lies && IsFloor(lies.Style) && new Look(from.Style, from.Variant) is var look)
            d = d with { Plot = InMaterials(d.Plot!, AsItComes(s, look, new(lies.Style, SameFor(look)), IsMaterialAllowed), edge: false) };
        var kept = new SavedVariant(d.Tool, style.Name, name, BlocksToKeep(d, from)).Format();
        Keep(s.CustomVariants, kept, raw => IsVariantKept(raw, d.Tool, style.Name, name));
        s.StyleVariants.RemoveAll(o => IsVariantOf(s, d.Tool, style.Name, o));
        s.StyleVariants.Add($"{d.Tool}: {style.Name}, {name}");
        HasSaved(s, d.Tool, $"{style.Name}, {name}");
    }

    private static void Keep(List<string> list, string kept, Predicate<string> isOld)
    {
        var at = list.FindIndex(isOld);
        if (at >= 0) list[at] = kept;
        else list.Add(kept);
    }

    private static bool IsVariantKept(string raw, PlannerTool tool, string style, string? name = null) =>
        SavedVariant.Parse(raw) is { } v && v.IsFor(tool, style) && (name is null || v.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private void HasSaved(PlannerClientConfig s, PlannerTool tool, string name)
    {
        SetActiveName(s, tool, name);
        switch (_edited)
        {
            case PlannedChain c: c.StyleName = name; break;
            case PlannedPlot plot when tool == PlannerTool.Interiors: plot.Profile.Interior = name; break;
            case PlannedPlot plot: plot.StyleName = name; break;
        }
        _nameTyped = false;
        _saveAsStyle = null;
        SaveConfigLater();
        log.Info($"saved {ToolNoun(tool).ToLowerInvariant()} style '{name}'");
    }

    /// <summary>With its variants.</summary>
    private void DeleteSavedStyle(PlannerClientConfig s, PlannerTool tool, string name)
    {
        s.StyleVariants.RemoveAll(o => IsVariantOf(s, tool, name, o));
        s.FavoriteVariants.RemoveAll(o => IsVariantOf(s, tool, name, o));
        SavedStyles(s, tool).RemoveAll(raw => IsKeptAs(raw, name));
        s.CustomVariants.RemoveAll(raw => IsVariantKept(raw, tool, name));
        s.StyleOrigins.RemoveAll(raw => StyleOrigin.IsFor(raw, tool, name));
        s.FavoriteStyles.RemoveAll(o => IsKeyOf(o, tool, name));
        SaveConfigLater();
        log.Info($"deleted {ToolNoun(tool).ToLowerInvariant()} style '{name}'");
    }

    private void DeleteSavedVariant(PlannerClientConfig s, PlannerTool tool, string style, string name)
    {
        s.CustomVariants.RemoveAll(raw => IsVariantKept(raw, tool, style, name));
        s.StyleVariants.RemoveAll(o => IsKeyOf(o, tool, $"{style}, {name}"));
        s.FavoriteVariants.RemoveAll(o => IsKeyOf(o, tool, $"{style}, {name}"));
        SaveConfigLater();
        log.Info($"deleted {ToolNoun(tool).ToLowerInvariant()} variant '{style}, {name}'");
    }

    // ---- taking changes back ----

    private readonly List<PlacingStyle> _styleBefore = []; // the style before each change on the Details page, the newest last
    private PlacingStyle? _styleNow;
    private string _styleMark = "";
    private (PlannerTool Tool, object? Item) _styleBeforeFor;

    private static string MarkOf(PlannerClientConfig s, PlannerTool tool) => tool switch
    {
        PlannerTool.Plots => s.CurrentPlotProfile,
        PlannerTool.Canals => string.Join(";", s.CurrentCanalBoxes) + s.SealCanalEnds + s.CanalHeightCells,
        PlannerTool.Bridges => string.Join(";", s.CurrentBridgeBoxes) + BridgeSpec.FromConfig(s).Format(),
        _ => string.Join(";", s.CurrentBoxes) + s.HugTerrain + s.RoadHeightCells + s.RoadLevelEnds + s.RoadFlat,
    } + ActiveName(s, tool);

    /// <summary>Every frame of the Details page: notices a finished change and keeps what was there before it.</summary>
    private void KeepForUndo(PlannerClientConfig s)
    {
        var fresh = _styleNow is null || _styleBeforeFor.Tool != _tool || !ReferenceEquals(_styleBeforeFor.Item, _edited);
        if (!fresh && (_cutDragMode != CutDragMode.None || _pieceDrag is not null)) return;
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
        FindOrigins(s);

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
            if (tool == PlannerTool.Interiors) continue; // with the plots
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
        if (d.Tool == PlannerTool.Plots) return PlotWithAllowedMaterials(s, d.Plot!, name, before) is { } fresh ? d with { Plot = fresh } : null;
        if (Named(s, d.Tool, name) is not { } from) return null;
        var fallback = (byte)Math.Clamp(s.SelectedMaterial, 0, 255);
        return WithAllowedMaterials(d, fallback, isAllowed =>
        {
            var (madeRoad, madePlot) = Resolved(d.Tool, from.Style, from.Variant, isAllowed, fallback);
            return new(d.Tool, madeRoad, madePlot);
        }, before, _ => name.Length == from.Length);
    }

    /// <summary>The same for a plot and what lies in it.</summary>
    private PlotProfile? PlotWithAllowedMaterials(PlannerClientConfig s, PlotProfile plot, string name, Func<byte, bool>? before)
    {
        var fallback = (byte)Math.Clamp(s.SelectedMaterial, 0, 255);
        var from = Named(s, PlannerTool.Plots, name);
        Look? edge = from is { } known ? new(known.Style, known.Variant) : null;
        if (InsideNamed(s, plot.Interior, edge) is not { } lies) return null;
        bool edgeAsItCame = name.Length == from?.Length, insideAsItCame = plot.Interior.Length == lies.Length;

        var next = plot;
        if ((plot.Pond ?? plot) is { IsPond: true } pond && (edge is not null || !lies.Variant.IsSame) && WithAllowedMaterials(new(PlannerTool.Interiors, null, pond), fallback,
                isAllowed => new(PlannerTool.Interiors, null, Resolved(PlannerTool.Interiors, lies.Style, lies.Variant, isAllowed, fallback, FloorIn(edge)).Plot),
                before, _ => insideAsItCame) is { Plot: { } fresh })
            next = WithInside(plot, fresh, plain: false);
        if (!plot.IsPond && edge is { } look)
        {
            var isInside = InsideParts(plot);
            var floor = IsFloor(lies.Style) && !lies.Variant.IsSame;
            bool AsItCame(int part) => part <= PartFills ? insideAsItCame && (edgeAsItCame || !lies.Variant.IsSame) : floor && (part == PartPad || (part == PartFoundation && IsPlain(look)) || (part >= 0 && isInside[part])) ? insideAsItCame : edgeAsItCame;
            next = WithAllowedMaterials(new(PlannerTool.Plots, null, next), fallback,
                isAllowed =>
                {
                    var made = AsItComes(s, look, new(lies.Style, lies.Variant), isAllowed);
                    if (made.Layout is null && plot.Layout is { } laid) made.Layout = laid.In(FillsOf(s, new(lies.Style, lies.Variant), look, made, laid.Floor, isAllowed));
                    if (plot.Walk is { } walk) made.Walk = WalkIn(s, walk, look, made, isAllowed);
                    return new(PlannerTool.Plots, null, made);
                }, before, AsItCame)?.Plot ?? next;
        }
        return ReferenceEquals(next, plot) ? null : next;
    }

    /// <param name="made">The style as it comes, for a player who may use these materials.</param>
    /// <param name="asItCame">Whether nothing about a part was changed, going by the name.</param>
    private Draft? WithAllowedMaterials(Draft d, byte fallback, Func<Func<byte, bool>, Draft> made, Func<byte, bool>? before, Func<int, bool> asItCame)
    {
        if (before is null && !PartsOf(d).Any(asItCame) && !(d.Plot is { Layout: not null } && asItCame(PartFills))) return null;
        var now = made(IsMaterialAllowed);
        var old = before is null ? null : made(before);

        var changed = false;
        byte Pick(int part, byte has, byte came, byte wanted)
        {
            // One that wasn't allowed any more has been taken out already.
            var untouched = asItCame(part) || (before is not null && (has == came || ((has == 0 || has == fallback) && !IsMaterialAllowed(came))));
            if (!untouched || has == wanted) return has;
            changed = true;
            return wanted;
        }

        List<CrossSectionBox> parts = [.. d.Parts];
        for (var i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            var at = OriginOf(parts, i, now.Parts);
            if (at < 0 || part.IsFluidOrAir) continue;
            parts[i] = part with { MaterialId = Pick(i, part.MaterialId, old?.Parts[at].MaterialId ?? 0, now.Parts[at].MaterialId) };
        }
        if (d.Plot is { } plot)
        {
            var next = plot.Clone();
            next.PadMaterial = Pick(PartPad, plot.PadMaterial, old?.Plot!.PadMaterial ?? 0, now.Plot!.PadMaterial);
            next.PadFoundationMaterial = Pick(PartFoundation, plot.PadFoundationMaterial, old?.Plot!.PadFoundationMaterial ?? 0, now.Plot.PadFoundationMaterial);
            next.PerimeterBoxes.Clear();
            next.PerimeterBoxes.AddRange(parts);
            if (next.Layout is { } layout && now.Plot.Layout is { } wanted)
                foreach (var fill in InteriorLayout.WithBlocks) layout[fill] = Pick(PartFills - (int)fill, plot.Layout![fill], old?.Plot!.Layout?[fill] ?? 0, wanted[fill]);
            if (next.Walk is { } walk && now.Plot.Walk is { } its)
                foreach (var fill in CoveredWalk.WithBlocks) walk[fill] = Pick(WalkPart(fill), plot.Walk![fill], old?.Plot!.Walk?[fill] ?? 0, its[fill]);
            return changed ? new(d.Tool, null, next) : null;
        }
        var road = d.Road!;
        var bridge = road.Bridge;
        if (bridge is not null && now.Road!.Bridge is { PierMaterialId: not 0 } wantedPiers)
            bridge = bridge with { PierMaterialId = Pick(PartPiers, bridge.PierMaterialId, old?.Road!.Bridge?.PierMaterialId ?? 0, wantedPiers.PierMaterialId) };
        var first = parts.Find(b => !b.IsFluidOrAir && b.MaterialId != 0)?.MaterialId ?? road.FallbackMaterial;
        return changed ? new(d.Tool, new RoadProfile(first, parts, road.LevelElevation, road.SealEnds, bridge), null) : null;
    }
}
