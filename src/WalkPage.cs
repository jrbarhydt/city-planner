using Kiln;

namespace CityPlanner;

/// <summary>The covered walk behind a plot's edge on the Details page: its parts, its settings, and what it looks like cut across.</summary>
internal sealed partial class PlannerMode
{
    private const int PartWalk = -20; // the parts of a covered walk count down from here, by their fills

    private static bool IsWalkPart(int part) => part is < PartWalk and > PartFills;

    private static int WalkPart(Fill fill) => PartWalk - (int)fill;

    private static Fill WalkFillOf(int part) => (Fill)(PartWalk - part);

    private CoveredWalk? _walkDragFrom;

    // ---- its materials ----

    /// <summary>The walk in the materials of its plot's style.</summary>
    /// <param name="comes">The style as it comes. One with a walk of its own says what that is made of.</param>
    private CoveredWalk WalkIn(PlannerClientConfig s, CoveredWalk walk, Look? edge, PlotProfile? comes = null, Func<byte, bool>? isAllowed = null)
    {
        // A plot without an edge has the materials of what lies in it.
        var variant = IsPlain(edge) && InsideNamed(s, ActiveName(s, PlannerTool.Interiors), edge) is { Variant: { IsBiome: true } biome } ? biome : SameFor(edge);
        var its = comes?.Walk;
        return walk.In(fill => its is not null && its[fill] != 0 && its.Uses(fill) && its.UseOf(fill) == walk.UseOf(fill) ? its[fill]
            : StyleBlocks.Pick(variant, walk.UseOf(fill), _materials, isAllowed ?? IsMaterialAllowed, (byte)Math.Clamp(s.SelectedMaterial, 0, 255)));
    }

    private void AddWalk(PlannerClientConfig s, Draft d)
    {
        d.Plot!.Walk = WalkIn(s, new CoveredWalk(), EdgeInHand(s));
        ChoosePart(WalkPart(Fill.Post), add: false);
        ApplyDraft(s, d);
    }

    /// <summary>Other settings can make a part something else, as a flat roof is no sloped one. If it was made of what is usual for it, it gets
    /// what is usual now.</summary>
    private void ChangeWalk(PlannerClientConfig s, Draft d, CoveredWalk next, bool immediate = true)
    {
        var had = d.Plot!.Walk!;
        var edge = EdgeInHand(s);
        var comes = edge is { } look ? ChoiceOf(s, PlannerTool.Plots, look.Style, look.Variant).Plot : null;
        CoveredWalk was = WalkIn(s, had, edge, comes), now = WalkIn(s, next, edge, comes);
        foreach (var fill in CoveredWalk.WithBlocks)
            if (next[fill] == 0 || (had.UseOf(fill) != next.UseOf(fill) && had[fill] == was[fill])) next[fill] = now[fill];
        d.Plot.Walk = next;
        ApplyDraft(s, d, immediate);
    }

    /// <summary>The settings of the walk as they came, and one of its parts in the block that it had. The others keep theirs, where they still are
    /// what they were.</summary>
    private CoveredWalk WalkReset(PlannerClientConfig s, CoveredWalk now, CoveredWalk? was, Fill fill)
    {
        was ??= WalkIn(s, new CoveredWalk(), EdgeInHand(s));
        return was.In(f => f == fill || now[f] == 0 || now.UseOf(f) != was.UseOf(f) ? was[f] : now[f]);
    }

    /// <summary>The first thing that is different about a walk.</summary>
    private static string? WalkDifference(CoveredWalk? now, CoveredWalk? was)
    {
        static string Size(int cells) => $"{cells * 0.5f:0.#} m";
        if (now is null || was is null) return now is not null ? "with Covered Walk" : was is not null ? "no Covered Walk" : null;
        if (now.Roof != was.Roof) return now.Roof switch { WalkRoof.Flat => "Flat Walk Roof", WalkRoof.Beams => "with Beams", _ => "Sloped Walk Roof" };
        if (now.Arches != was.Arches) return now.Arches ? "with Arches" : "no Arches";
        if (now.WidthCells != was.WidthCells) return $"{Size(now.WidthCells)} Walk";
        if (now.HeightCells != was.HeightCells) return $"{Size(now.HeightCells)} High Walk";
        if (now.EveryCells != was.EveryCells) return $"Walk Posts {Size(now.EveryCells)}";
        return now.LowWall != was.LowWall ? now.LowWall ? "with Low Wall" : "no Low Wall" : null;
    }

    // ---- its settings ----

    private float DrawWalkOptions(PlannerClientConfig s, Draft d, float x, float y, float w)
    {
        var g = _g;
        var walk = d.Plot!.Walk!;
        DrawReset(s, d, x, y + 10, w);
        y += 74;
        g.Heading("Whole walk", x, y, w);
        y += 13;
        var next = walk.Clone();
        next.WidthCells += StepRow("D.walk.wide", x, ref y, w, Icon.Width, "Width", $"{walk.WidthCells * 0.5f:0.#} m", walk.WidthCells > CoveredWalk.MinWidthCells, walk.WidthCells < CoveredWalk.MaxWidthCells);
        g.Tooltip("How much there is to walk on, without the posts");
        next.HeightCells += StepRow("D.walk.high", x, ref y, w, Icon.Elevation, "Height", $"{walk.HeightCells * 0.5f:0.#} m", walk.HeightCells > CoveredWalk.MinHeightCells, walk.HeightCells < CoveredWalk.MaxHeightCells);
        g.Tooltip("How much is free under the beam. A wall behind the walk goes up to its roof.");
        next.EveryCells += StepRow("D.walk.every", x, ref y, w, Icon.Piers, "Post to post", $"{walk.EveryCells * 0.5f:0.#} m", walk.EveryCells > CoveredWalk.MinEveryCells, walk.EveryCells < CoveredWalk.MaxEveryCells);
        g.Tooltip("Gives a little on each side of the plot, so that the posts come out even");
        if (ChoiceRow("D.walk.form", x, ref y, w, Icon.Arch, "Form", ["Posts", "Arches"], walk.Arches ? 1 : 0) is >= 0 and var form) next.Arches = form == 1;
        if (ChoiceRow("D.walk.roof", x, ref y, w, Icon.House, "Roof", ["Sloped", "Flat", "Beams"], (int)walk.Roof) is >= 0 and var roof) next.Roof = (WalkRoof)roof;
        g.Tooltip("Beams are open to the sky, with leaves on them");
        if (SwitchedRow("D.walk.low", x, ref y, w, Icon.Fill, "Low wall", walk.LowWall, "Between the posts at the garden, with ways through it."))
            next.LowWall = !walk.LowWall;
        if (_edited is PlannedPlot plot && _plotFootprint.SmallerWalks is { } smaller && smaller.TryGetValue(_plots.IndexOf(plot), out var fits))
        {
            y += 8;
            y += g.Wrapped(fits == 0 ? "This plot is too small for a covered walk." : $"This plot only has room for a walk {fits * 0.5f:0.#} m wide.", x, y, w, 16.5f, GameLook.Gold);
        }
        y += 12;
        if (g.Button("D.delete", x, y, w, 42, "Remove Covered Walk", GameLook.Look.Danger, Icon.Trash, "Del", size: 17)) DeletePart(s, d);
        else if (next.Format() != walk.Format()) ChangeWalk(s, d, next);
        return y + 42;
    }

    private static string WalkPartSize(CoveredWalk walk, Fill fill) => fill switch
    {
        Fill.Tiles => $"{walk.WidthCells * 0.5f:0.#} m",
        Fill.Post => $"Every {walk.EveryCells * 0.5f:0.#} m",
        Fill.Roof or Fill.Hedge => $"{walk.HeightCells * 0.5f:0.#} m up",
        _ => "",
    };

    // ---- the picture ----

    /// <summary>How far a covered walk comes in from the edge in the picture. Without a wall it begins on the line itself.</summary>
    private static int WalkReach(PlotProfile p) => p.Walk is null ? 0 : p.WalkShift + (p.WalkFrom == 0 ? 1 : 0);

    /// <summary>Adds the walk to the picture of a plot, and returns where a person would stand in it.</summary>
    /// <param name="top">Of the plot's floor.</param>
    private static float CutWalk(List<CutBox> into, PlotProfile p, float top)
    {
        var walk = p.Walk!;
        int from = p.WalkFrom, by = from == 0 ? 0 : 1;
        void Add(Fill fill, int first, int last, int low, int high, CutLook look = CutLook.Solid) => into.Add(new(WalkPart(fill), by - last - 1, by - first,
            top - 1 + low, top + high, InteriorPicture.Shown(fill), p.EffectiveWalkMaterial(fill), look, Name: walk.NameOf(fill)));

        Add(Fill.Tiles, from, p.WalkShift, 0, 0);
        (int Row, OverPart Part)? run = null;
        var begins = 0;
        foreach (var (row, part) in WalkGeometry.Across(p).Append((int.MaxValue, default)))
        {
            if (run is { } had && had.Part == part && row == had.Row + 1)
            {
                run = (row, part);
                continue;
            }
            // Of a slope each row is another box, but it is one roof.
            if (run is { } done) Add(done.Part.Fill, begins, done.Row, done.Part.From, done.Part.To, walk.Roof == WalkRoof.Sloped && done.Part.Fill is Fill.Roof or Fill.Ridge ? CutLook.Slice : CutLook.Solid);
            (run, begins) = ((row, part), row);
        }
        if (p.WalkWall is { } wall)
        {
            var (has, cap) = (p.PerimeterBoxes.Where(b => !b.IsFluidOrAir && b.OwnsLateral(0)).Max(b => b.MaxY - 1), WalkGeometry.CapOf(p));
            if (has + 1 < cap) into.Add(new(PartNone, wall.MinX, wall.MaxX, top + has, top + cap - 1, BoxKindColor(wall.Kind), p.EffectivePerimeterMaterial(wall)));
            if (has < cap) into.Add(new(WalkPart(Fill.Ridge), wall.MinX, wall.MaxX, top + cap - 1, top + cap, InteriorPicture.Shown(Fill.Ridge), p.EffectiveWalkMaterial(Fill.Ridge),
                walk.Roof == WalkRoof.Sloped ? CutLook.Slice : CutLook.Solid, Name: walk.NameOf(Fill.Ridge)));
        }
        return by - (p.WalkPosts - walk.WidthCells + p.WalkPosts) / 2f;
    }

    // ---- dragging it ----

    /// <summary>Its roof goes up and down, and everything else makes it wider or narrower. False: that changes nothing.</summary>
    private static bool ResizeWalk(CoveredWalk walk, CoveredWalk from, int part, int dx, int dy)
    {
        var (wide, high) = (walk.WidthCells, walk.HeightCells);
        if (IsWalkRoof(part)) walk.HeightCells = Math.Clamp(from.HeightCells + dy, CoveredWalk.MinHeightCells, CoveredWalk.MaxHeightCells);
        else walk.WidthCells = Math.Clamp(from.WidthCells - dx, CoveredWalk.MinWidthCells, CoveredWalk.MaxWidthCells);
        return (wide, high) != (walk.WidthCells, walk.HeightCells);
    }

    private static bool IsWalkRoof(int part) => WalkFillOf(part) is Fill.Roof or Fill.Ridge or Fill.Hedge;

    private static string TellWalk(CoveredWalk walk, int part, bool dragging) => IsWalkRoof(part)
        ? $"{walk.HeightCells * 0.5f:0.#} m high under the {(walk.Roof == WalkRoof.Beams ? "beams" : "roof")}" + (dragging ? "" : ", drag up or down")
        : $"Walk {walk.WidthCells * 0.5f:0.#} m wide" + (dragging ? "" : ", drag left or right");
}
