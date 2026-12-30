using Kiln;

namespace CityPlanner;

/// <summary>Duplicating, copying and resetting the parts of a style that are selected.</summary>
internal sealed partial class PlannerMode
{
    /// <param name="Material">What it is made of, also where it only follows another part.</param>
    private readonly record struct CopiedPart(CrossSectionBox Box, byte Material);

    private readonly List<CopiedPart> _copied = [];
    private PlannerTool _copiedFrom;
    private float? _emptySpotX;    // where the pointer is in the cross-section, in cells, while there is no part under it

    private string _partNote = ""; // said at the bottom for a moment
    private long _partNoteAt;

    private void Say(string note) => (_partNote, _partNoteAt) = (note, Environment.TickCount64);

    // ---- duplicating and copying ----

    /// <summary>The selected parts that there can be more of. A pad, its foundation, stairs and piers are there only once.</summary>
    private List<CopiedPart> ChosenBoxes(Draft d)
    {
        var all = new List<CopiedPart>();
        for (var i = 0; i < d.Parts.Count; i++)
            if (IsChosen(i)) all.Add(new(d.Parts[i], MaterialOfPart(d, i) ?? 0));
        return all;
    }

    private static int MostBoxes(Draft d) => d.Plot is null ? RoadProfile.MaxBoxes : PlotProfile.MaxPerimeterBoxes;

    private static bool CanAddBoxes(Draft d, int count = 1) => count > 0 && d.Parts.Count + count <= MostBoxes(d);

    private void DuplicateParts(PlannerClientConfig s, Draft d) => AddCopies(s, d, ChosenBoxes(d), d.Tool, null);

    private void CopyParts(Draft d)
    {
        var parts = ChosenBoxes(d);
        if (parts.Count == 0)
        {
            Say($"{PartName(d, _part)} can't be copied");
            return;
        }
        _copied.Clear();
        _copied.AddRange(parts);
        _copiedFrom = d.Tool;
        Say($"{CopiedText()} copied");
    }

    private string CopiedText() => _copied.Count == 1 ? _copied[0].Box.Name : $"{_copied.Count} parts";

    /// <param name="atX">Where to put them, in cells from the middle or the plot's edge. Null: where they were.</param>
    private void PasteParts(PlannerClientConfig s, Draft d, float? atX)
    {
        if (_copied.Count == 0) Say("Nothing to paste. Select a part and copy it first.");
        else AddCopies(s, d, _copied, _copiedFrom, atX);
    }

    /// <summary>Adds the parts at their own height, or on top of what is there already, and selects them.</summary>
    private void AddCopies(PlannerClientConfig s, Draft d, List<CopiedPart> parts, PlannerTool from, float? atX)
    {
        var noun = NounFor(d).ToLowerInvariant();
        if (from != d.Tool)
        {
            var kinds = AddableParts(d.Tool);
            parts = parts.Where(c => Array.Exists(kinds, k => k.Kind == c.Box.Kind)).ToList();
        }
        if (parts.Count == 0)
        {
            Say($"That can't be part of a {noun}");
            return;
        }
        if (!CanAddBoxes(d, parts.Count))
        {
            Say($"A {noun} can have {MostBoxes(d)} parts");
            return;
        }

        // The ground is one cell higher at a plot, and its parts are on one side only.
        var fromPlot = from is PlannerTool.Plots or PlannerTool.Interiors;
        var up = (d.Plot is null ? 0 : 1) - (fromPlot ? 1 : 0);
        var boxes = new List<CrossSectionBox>();
        foreach (var (part, _) in parts)
        {
            var b = part with { MinY = part.MinY + up, MaxY = part.MaxY + up, Mirror = d.Plot is null && (part.Mirror || fromPlot) };
            if (d.Plot is not null) b = b with { Run = PartRun.Solid };
            boxes.Add(b.HasDistinctMirror && b.MinX + b.MaxX < 0 ? b with { MinX = -b.MaxX, MaxX = -b.MinX } : b);
        }

        // What lies in the middle stays there while the others are on both sides of it.
        var bothSides = boxes.Exists(b => b.HasDistinctMirror);
        if (atX is { } x && !(bothSides && boxes.Exists(b => b.MinX == -b.MaxX)))
        {
            int x0 = boxes.Min(b => b.MinX), x1 = boxes.Max(b => b.MaxX);
            if (bothSides) x = Math.Abs(x);
            var by = Math.Max((int)MathF.Round(x - (x0 + x1) / 2f), (bothSides ? 0 : CrossSectionBox.MinCoordX) - x0);
            by = Math.Min(by, CrossSectionBox.MaxCoordX - x1);
            for (var i = 0; i < boxes.Count; i++) boxes[i] = boxes[i] with { MinX = boxes[i].MinX + by, MaxX = boxes[i].MaxX + by };
        }

        var there = d.Parts.Where(b => b.Kind != RoadBoxKind.Carve).ToList();
        if (d.Plot is { } plot)
            there.Add(new("Pad", RoadBoxKind.Custom, CrossSectionBox.MinCoordX, 0, 1 - plot.PadThicknessCells, 1, 0, Mirror: false, FillToGround: false, CarveAbove: false));
        var lift = 0;
        if (boxes.Exists(b => there.Exists(o => IsAbove(b, o) && b.MinY < o.MaxY && o.MinY < b.MaxY)))
            foreach (var b in boxes)
                foreach (var o in there)
                    if (IsAbove(b, o)) lift = Math.Max(lift, o.MaxY - b.MinY);
        lift = Math.Min(lift, CrossSectionBox.MaxCoordY - boxes.Max(b => b.MaxY));

        var first = d.Parts.Count;
        for (var i = 0; i < boxes.Count; i++)
        {
            var b = boxes[i];
            d.Parts.Add((b with { Name = FreeName(d, b.Name), MinY = b.MinY + lift, MaxY = b.MaxY + lift }).Clamped());
            // In another style, what it followed may be made of something else.
            if (parts[i].Material is var made and not 0 && MaterialOfPart(d, first + i) is { } now && now != made)
                d.Parts[first + i] = d.Parts[first + i] with { MaterialId = made };
        }
        SelectParts([.. Enumerable.Range(first, boxes.Count)]);
        ApplyDraft(s, d);
        _partNames = NamesOf(DraftOf(s, d.Tool)); // so they stay selected
    }

    /// <summary>Whether two parts have a column in common, on either side.</summary>
    private static bool IsAbove(CrossSectionBox a, CrossSectionBox b)
    {
        static bool Meet(int a0, int a1, int b0, int b1) => a0 < b1 && b0 < a1;
        return Meet(a.MinX, a.MaxX, b.MinX, b.MaxX) ||
            (a.HasDistinctMirror && Meet(-a.MaxX, -a.MinX, b.MinX, b.MaxX)) ||
            (b.HasDistinctMirror && Meet(a.MinX, a.MaxX, -b.MaxX, -b.MinX));
    }

    /// <summary>"Curb" when there is none yet, or else "Curb 2", "Curb 3".</summary>
    private static string FreeName(Draft d, string name)
    {
        bool IsTaken(string o) => d.Parts.Exists(b => b.Name.Equals(o, StringComparison.OrdinalIgnoreCase));
        if (!IsTaken(name)) return name;
        if (name.LastIndexOf(' ') is var end and > 0 && int.TryParse(name.AsSpan(end + 1), out _)) name = name[..end];
        var n = 2;
        while (IsTaken($"{name} {n}")) n++;
        return $"{name} {n}";
    }

    private const int MaxPartName = 24; // a copy gets a number

    /// <summary>Gives a part a name of the player's own. One that another part has already gets a number.</summary>
    private void RenamePart(PlannerClientConfig s, Draft d, int part, string name)
    {
        // Signs that divide the parts where styles are kept.
        name = Names.Cut(Names.Clean(name.Replace('|', '/').Replace(';', ',').Replace('=', '-')), MaxPartName);
        var was = d.Parts[part];
        if (name.Length == 0 || name == was.Name) return;
        d.Parts[part] = was with { Name = "" };
        d.Parts[part] = was with { Name = FreeName(d, name) };
        ApplyDraft(s, d);
        _partNames = NamesOf(d);
        log.Info($"part '{was.Name}' is called '{d.Parts[part].Name}' now");
    }

    /// <summary>The part that one was made from, by its name, or by its place when it has another name now. -1: it was added.</summary>
    private static int OriginOf(List<CrossSectionBox> parts, int at, List<CrossSectionBox> was)
    {
        var part = parts[at];
        if (at < was.Count && was[at].Name == part.Name) return at;
        var same = was.FindIndex(o => o.Name == part.Name);
        return same >= 0 ? same : RenamedFrom(parts, at, was);
    }

    private static int RenamedFrom(List<CrossSectionBox> parts, int at, List<CrossSectionBox> was)
    {
        var part = parts[at];
        bool IsFree(CrossSectionBox o) => o.Kind == part.Kind && !parts.Exists(p => p.Name == o.Name);
        if (at < was.Count && IsFree(was[at])) return at;
        return was.FindIndex(o => IsFree(o) && part == o with { Name = part.Name, MaterialId = part.MaterialId });
    }

    private static int NamesOf(Draft d)
    {
        var names = new HashCode();
        foreach (var b in d.Parts) names.Add(b.Name);
        return names.ToHashCode();
    }

    // ---- resetting ----

    /// <summary>The style that this one was made from, or else how it was before the first change.</summary>
    private Draft? DraftBehind(PlannerClientConfig s, Draft d)
    {
        if (StyleBehind(s, d.Tool, ActiveName(s, d.Tool)) is { } from) return new(d.Tool, from.Road, from.Plot);
        if (_styleBefore.Count == 0) return null;
        var was = new PlannerClientConfig();
        _styleBefore[0].PutBack(was);
        return DraftOf(was, d.Tool);
    }

    /// <summary>The style with the selected parts as they came with it. Null when that changes nothing.</summary>
    private Draft? WithPartsReset(PlannerClientConfig s, Draft d)
    {
        if (DraftBehind(s, d) is not { } was) return null;
        var next = new Draft(d.Tool, d.Road?.Clone(), d.Plot?.Clone());
        var parts = was.Road is { } road ? AtWidthOf(d, road).Boxes : was.Parts;
        var origins = OriginsOf(d.Parts, parts);
        var chosen = PartsOf(d).Where(IsChosen).ToList();
        foreach (var part in chosen)
        {
            if (part >= 0)
            {
                if (origins[part] >= 0) next.Parts[part] = parts[origins[part]] with { };
            }
            else if (part == PartPiers)
            {
                var old = was.Road!.Bridge is { PierSpacingCells: > 0 } o ? o : new BridgeSpec();
                var spec = d.Road!.Bridge! with { PierSpacingCells = old.PierSpacingCells, PierWidthCells = old.PierWidthCells, PierMaterialId = old.PierMaterialId };
                next = next with { Road = new RoadProfile(next.Road!.FallbackMaterial, next.Road.Boxes, sealEnds: false, bridge: spec) };
            }
            else if (IsWalkPart(part))
            {
                next.Plot!.Walk = WalkReset(s, next.Plot.Walk!, was.Plot?.Walk, WalkFillOf(part));
            }
            else if (next.Plot is { } plot && was.Plot is { } old)
            {
                if (part == PartSteps)
                {
                    var had = old.Steps != GateSteps.None;
                    plot.Steps = had ? old.Steps : GateSteps.Stairs;
                    plot.StepMaterial = had ? old.StepMaterial : (byte)0;
                    plot.StepsInside = had && old.StepsInside;
                    continue;
                }
                plot.FillPadToGround = old.FillPadToGround;
                if (part == PartFoundation)
                {
                    plot.PadFoundationMaterial = old.PadFoundationMaterial;
                    plot.FoundationCells = old.FoundationCells;
                    plot.ShoreCells = old.ShoreCells;
                    plot.Uneven = old.Uneven;
                    if (plot.IsPond) plot.Straight = old.Straight;
                    continue;
                }
                plot.PadMaterial = old.PadMaterial;
                plot.PadThicknessCells = old.PadThicknessCells;
                plot.CarvePadAbove = old.CarvePadAbove;
                plot.SetWater(old.WaterDownCells);
                plot.ElevationOffsetCells = old.ElevationOffsetCells;
            }
        }
        return chosen.Exists(part => !LookOf(d, part).Equals(LookOf(next, part))) ? next : null;
    }

    /// <summary>All that can be changed about one part.</summary>
    private static object LookOf(Draft d, int part)
    {
        var material = MaterialOfPart(d, part) ?? 0;
        return part switch
        {
            PartPad => (material, d.Plot!.PadThicknessCells, d.Plot.CarvePadAbove, d.Plot.FillPadToGround, d.Plot.ElevationOffsetCells, d.Plot.WaterDownCells),
            PartFoundation => (material, d.Plot!.FillPadToGround, d.Plot.FoundationCells, d.Plot.ShoreCells, d.Plot.Uneven, d.Plot.IsPond && d.Plot.Straight),
            PartSteps => (material, d.Plot!.Steps, d.Plot.StepsInside),
            PartPiers => (material, d.Road!.Bridge!.PierSpacingCells, d.Road.Bridge.PierWidthCells),
            < PartWalk => d.Plot!.Walk!.Format(),
            _ => d.Parts[part] with { MaterialId = material },
        };
    }

    /// <summary>Another lane, deck or water width has moved the other parts along. That stays, so a part goes back to its place
    /// beside the lanes. A road that was only made wider by dragging its edge goes back to its width.</summary>
    private static RoadProfile AtWidthOf(Draft d, RoadProfile was)
    {
        var by = d.Road!.ChannelHalfCells() - was.ChannelHalfCells();
        var wide = was.Clone();
        if (by == 0 || !wide.AdjustChannelWidthCells(by)) return was;
        int InPlace(RoadProfile o) => d.Parts.Count(p => p.Kind is not (RoadBoxKind.Roadway or RoadBoxKind.Water or RoadBoxKind.Carve) &&
            o.Boxes.Exists(b => b.Name == p.Name && b.MinX == p.MinX && b.MaxX == p.MaxX));
        return InPlace(wide) > InPlace(was) ? wide : was;
    }

    /// <summary>For each part the one it came from, or -1 for one that was added.</summary>
    internal static int[] OriginsOf(List<CrossSectionBox> parts, List<CrossSectionBox> was)
    {
        var origins = new int[parts.Count];
        Array.Fill(origins, -1);
        var used = new bool[was.Count];
        // First the ones that are as they were, so that another one of the same name isn't taken for them.
        foreach (var same in (ReadOnlySpan<bool>)[true, false])
            for (var i = 0; i < parts.Count; i++)
                for (var k = 0; k < was.Count && origins[i] < 0; k++)
                {
                    if (used[k] || was[k].Kind != parts[i].Kind || was[k].Name != parts[i].Name) continue;
                    if (same && was[k] with { MaterialId = 0 } != parts[i] with { MaterialId = 0 }) continue;
                    origins[i] = k;
                    used[k] = true;
                }
        for (var i = 0; i < parts.Count; i++)
        {
            if (origins[i] >= 0 || RenamedFrom(parts, i, was) is not (>= 0 and var k) || used[k]) continue;
            origins[i] = k;
            used[k] = true;
        }
        return origins;
    }

    private string ResetText(Draft d) => _alsoParts.Count > 0 ? $"Reset {_alsoParts.Count + 1} Parts" : $"Reset {PartName(d, _part)}";

    private void ResetParts(PlannerClientConfig s, Draft next)
    {
        CancelCutawayDrag();
        ApplyDraft(s, next);
        EnsureSelectedMaterialAllowed();
    }

    /// <summary>The button for it, 40 high. It is grey while the selected parts are as they were.</summary>
    private void DrawReset(PlannerClientConfig s, Draft d, float x, float y, float w)
    {
        var next = WithPartsReset(s, d);
        var text = ResetText(d);
        if (_g.Measure(text, 16.5f, bold: true) > w - 60) text = "Reset This Part";
        if (_g.Button("D.reset", x, y, w, 40, text, icon: Icon.Refresh, enabled: next is not null, size: 16.5f) && next is not null) ResetParts(s, next);
        var style = StyleBehind(s, d.Tool, ActiveName(s, d.Tool)) is { } from ? $"as in {from.FullName}" : "as it was";
        _g.Tooltip(next is null ? $"Already {style}" : $"{char.ToUpper(style[0])}{style[1..]}. The other parts keep their changes.");
    }
}
