using System.Numerics;
using Kiln;

namespace CityPlanner;

/// <summary>
/// A plan that is built in parts, on the player's side: what is there of it already, how far the materials reach now,
/// and the plan that comes back from the server after a part was built or undone.
/// </summary>
internal sealed partial class PlannerMode
{
    /// <summary>A plan to put on the map. After a part was built it is all there is, after an undo it goes with what was
    /// planned since.</summary>
    /// <param name="GoesOn">The last build that can be undone is a part of it.</param>
    private sealed record PlanToTake(PlannedItems Items, bool KeepOthers, bool GoesOn);

    private volatile PlanToTake? _planToTake;
    private volatile bool _builtItemsChanged; // the plan was drawn with the ones before
    private bool _dropWhenMapIsHere; // the plan was taken away before it was clear which base it's for
    private bool _asLeft; // nothing was planned or changed since the last part was built, so Ctrl+Z undoes that part

    /// <summary>How much of a planned item is built just as it is planned: for a line in cells along it, for a plot 1.</summary>
    private Dictionary<object, float> _builtOf = new(ReferenceEqualityComparer.Instance);

    // ---- what is built ----

    private float BuiltPart(object item) => _builtOf.GetValueOrDefault(item);

    private static float LengthOf(object item) => item is PlannedChain c ? RoadGeometry.LengthOf(c.Chain) : 1f;

    /// <summary>Whether part of an item is built, and the rest is planned.</summary>
    private bool IsPartBuilt(object? item) => item is PlannedChain c && BuiltPart(c) is > 0 and var built && built < LengthOf(c);

    /// <summary>Whether a planned item changes a built one. If not, it's new, or goes on with what is built of it.</summary>
    private bool IsChange(object item) => ReplacingId(item) != 0 && BuiltPart(item) == 0;

    private void CompareWithBuilt()
    {
        var built = new Dictionary<object, float>(ReferenceEqualityComparer.Instance);
        foreach (var chain in _chains)
            if (FindNetworkItem(chain.ReplacingEntryId)?.Chain is { } there && PlannerRegistry.IsSame(there, chain))
                built[chain] = there.Reach > 0 ? there.Reach : LengthOf(chain);
        foreach (var plot in _plots)
            if (FindNetworkItem(plot.ReplacingEntryId)?.Plot is { } there && PlannerRegistry.IsSame(there, plot))
                built[plot] = 1f;
        _builtOf = built;
    }

    /// <summary>The columns of a planned item that are built already. A built item that is only looked at shows as a whole.</summary>
    private Func<(int X, int Z), bool>? BuiltColumnsOf(object item)
    {
        var part = BuiltPart(item);
        if (part <= 0) return null;
        if (item is not PlannedChain chain || !IsPartBuilt(chain)) return IsOnlyUntouched(item) ? null : _ => true;
        var along = RoadGeometry.AlongOf(chain);
        return key => along.GetValueOrDefault(key, float.MaxValue) <= part;
    }

    /// <summary>"40 of 120 m", or null if none of a line is built, or all of it.</summary>
    private static string? PartInWords(PlannedChain chain, float built)
    {
        var length = LengthOf(chain);
        return built > 0 && built < length ? $"{MathF.Floor(built * 0.5f):0} of {MathF.Ceiling(length * 0.5f):0} m" : null;
    }

    /// <summary>"40 of 120 m", "1 plot" or both: what is built of the plan. Empty if nothing is.</summary>
    private string BuiltInWords()
    {
        if (_builtOf.Count == 0) return "";
        float metres = 0, all = 0;
        foreach (var chain in _chains)
        {
            if (IsOnlyUntouched(chain) && !IsPartBuilt(chain)) continue;
            metres += BuiltPart(chain) * 0.5f;
            all += LengthOf(chain) * 0.5f;
        }
        var parts = new List<string>(2);
        if (metres > 0) parts.Add($"{MathF.Floor(metres):0} of {MathF.Ceiling(all):0} m");
        if (_plots.Count(p => BuiltPart(p) > 0 && !IsOnlyUntouched(p)) is > 0 and var plots) parts.Add(plots == 1 ? "1 plot" : $"{plots} plots");
        return string.Join(" and ", parts);
    }

    /// <summary>Takes the finished items out of the plan, if there is nothing else in it: they were there for the others.</summary>
    private void DropFinished()
    {
        CompareWithBuilt();
        if (_chains.All(c => BuiltPart(c) > 0 && !IsPartBuilt(c)) && _plots.All(p => BuiltPart(p) > 0))
        {
            _chains.Clear();
            _plots.Clear();
        }
    }

    // ---- the plan that comes back ----

    private void TakePlan()
    {
        if (_planToTake is not { } next) return;
        _planToTake = null;
        CancelNodeDrag();
        DiscardUntouchedLoadedEdit();
        ClearPlanSelection();
        _cleared = null;
        var (chains, plots) = (next.Items.Chains, next.Items.Plots);
        if (next.KeepOthers)
        {
            // What was built with the part that was undone isn't there any more, and stands in the plan as it was before.
            bool IsGone(object item) => ReplacingId(item) is not 0 and var id && FindNetworkItem(id) is null;
            _chains.RemoveAll(c => IsGone(c) || chains.Any(b => PlannerRegistry.IsSame(b, c)));
            _plots.RemoveAll(p => IsGone(p) || plots.Any(b => PlannerRegistry.IsSame(b, p)));
        }
        else
        {
            _chains.Clear();
            _plots.Clear();
        }
        var alone = _chains.Count + _plots.Count == 0;
        _chains.InsertRange(0, chains);
        _plots.InsertRange(0, plots);
        _serverHasPlan = true;
        OnPlanEdited(immediatePreview: true);
        _asLeft = alone && next.GoesOn;
        log.Info($"the plan is {(next.KeepOthers ? "back as it was" : "what is left of it")}: {chains.Count} lines, {plots.Count} plots, {BuiltInWords()} built");
    }

    // ---- how far the materials reach ----

    /// <summary>The part that can be built now, while there isn't enough for the whole plan.</summary>
    private PlanStage? StageNow() =>
        _preview is { Ok: true, AllAffordable: false, Creative: false, Stage: { } stage } && _state?.Creative != true ? stage : null;

    /// <summary>"40 of 120 m", "1 of 3 Plots" or "40 of 120 m, 1 Plot".</summary>
    private static string StageLabel(PlanStage stage)
    {
        if (stage.Plots == 0) return stage.InWords();
        var plots = stage.Plots == 1 ? "1 Plot" : $"{stage.Plots} Plots";
        if (stage.Metres > 0) return $"{stage.InWords()[..stage.InWords().IndexOf(" and ", StringComparison.Ordinal)]}, {plots}";
        return stage.OfPlots > 1 ? $"{stage.Plots} of {stage.OfPlots} Plots" : plots;
    }

    /// <summary>A bar across each road, canal and bridge where the part ends that can be built now.</summary>
    private void DrawStageEnds(UiDraw ui, DecodedMap map,
        float drawX, float drawY, float drawW, float drawH, float u0, float v0, float u1, float v1, float u)
    {
        if (StageNow() is not { } stage || IsDraggingHandle) return;
        var at = -1;
        foreach (var pc in _chains)
        {
            if (pc.Chain.Points.Count < 2) continue;
            if (++at >= stage.Reaches.Count) return; // the plan has grown since
            var reach = stage.Reaches[at];
            if (reach <= BuiltPart(pc) || reach >= LengthOf(pc) || RoadGeometry.PlaceAt(pc.Chain, reach) is not { } place) continue;
            var half = pc.Profile.MaxOuterCells + 2f;
            if (!WorldCellToScreen(map, (int)MathF.Round(place.X - place.DirZ * half), (int)MathF.Round(place.Z + place.DirX * half),
                    drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var ax, out var ay) ||
                !WorldCellToScreen(map, (int)MathF.Round(place.X + place.DirZ * half), (int)MathF.Round(place.Z - place.DirX * half),
                    drawX, drawY, drawW, drawH, u0, v0, u1, v1, out var bx, out var by)) continue;
            Vector2 a = new(ax, ay), b = new(bx, by);
            var steps = Math.Clamp((int)(Vector2.Distance(a, b) / 1.5f), 1, 400);
            foreach (var (thick, color) in new[] { (3.6f, new Color(0, 0, 0, 220)), (2.1f, White) })
                for (var i = 0; i <= steps; i++)
                {
                    var p = Vector2.Lerp(a, b, i / (float)steps);
                    ui.DrawRect(UiLayer.Window, p.X - thick, p.Y - thick, p.X + thick, p.Y + thick, color, thick, 0);
                }
            if (_activeChain is not null || _hoverKind != DragKind.None) continue;
            var right = ax > bx ? a : b;
            DrawFloatingTag(ui, right.X, right.Y, "Build ends here", Gold, drawX, drawY, drawX + drawW, drawY + drawH, u);
        }
    }
}
