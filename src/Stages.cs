using Kiln;

namespace CityPlanner;

/// <summary>
/// Building a plan in parts, while the materials don't reach for all of it. In the order they were drawn, roads, canals
/// and bridges are built from their first point as far as the materials reach, and plots whole or not at all.
/// The whole plan is always worked out together, and what is built already stays in it, as items to be replaced, until
/// everything it touches is there: so the last part leaves exactly what building all at once would have.
/// </summary>
internal sealed partial class RoadPlanner
{
    private const int StepCells = 2; // a part ends at a whole metre
    private const int MinSteps = 2;  // and is worth it from 2 m on
    private const int LeftOut = int.MinValue; // in place of a reach: what is built stays as it is for now
    private const int MaxTries = 8;

    private static int StepAt(float along) => (int)MathF.Ceiling(along / StepCells);

    /// <summary>A plan with what is known of its items beforehand.</summary>
    private sealed class PlanParts
    {
        public required List<PlannedChain> Chains { get; init; }
        public required List<PlannedPlot> Plots { get; init; }
        public required Dictionary<(int X, int Z), float>[] Along { get; init; }
        /// <summary>How long each chain is, in cells.</summary>
        public required float[] Lengths { get; init; }
        /// <summary>How far each chain is built. Of one that changes a built item: how long that is.</summary>
        public required int[] Built { get; init; }
        /// <summary>Whether it is, as far as it's built, just as it is planned.</summary>
        public required bool[] AsBuilt { get; init; }
        public required bool[] PlotAsBuilt { get; init; }
    }

    private sealed class Stage
    {
        public required EvaluatedPlan Eval { get; init; }
        /// <summary>How far each of the plan's chains is built with it, or <see cref="LeftOut"/>.</summary>
        public required int[] Reaches { get; init; }
        public required bool[] PlotIn { get; init; }
        /// <summary>What was built, in the order of the plan. Null for what was left out.</summary>
        public required PlannedChain?[] Chains { get; init; }
        public required PlannedPlot?[] Plots { get; init; }
        public required PlanStage Told { get; init; }
    }

    /// <returns>Null where nothing has to be paid: then there is nothing to build in parts.</returns>
    private PlanParts? PartsOf(Player player, List<PlannedChain> chains, List<PlannedPlot> plots)
    {
        if (Creative.IsOn(player.Entity) || !IsInBounds(chains, plots)) return null;
        var built = new int[chains.Count];
        var asBuilt = new bool[chains.Count];
        for (var i = 0; i < chains.Count; i++) asBuilt[i] = registry.IsBuilt(chains[i], out built[i]);
        return new PlanParts
        {
            Chains = chains,
            Plots = plots,
            Along = [.. chains.Select(RoadGeometry.AlongOf)],
            Lengths = [.. chains.Select(c => RoadGeometry.LengthOf(c.Chain))],
            Built = built,
            AsBuilt = asBuilt,
            PlotAsBuilt = [.. plots.Select(registry.IsBuilt)],
        };
    }

    private static IEnumerable<RoadPoint> PointsOf(List<PlannedChain> chains, List<PlannedPlot> plots) =>
        chains.SelectMany(c => c.Chain.Points.Concat(c.Chain.Controls.OfType<RoadPoint>())).Concat(plots.SelectMany(p => p.Shape.Points));

    /// <summary>False for a plan too large to be built. Measuring that could take forever, so it's left to the evaluation to refuse it.</summary>
    private static bool IsInBounds(List<PlannedChain> chains, List<PlannedPlot> plots, int most = MaxSpanCells)
    {
        long minX = long.MaxValue, maxX = long.MinValue, minZ = long.MaxValue, maxZ = long.MinValue;
        foreach (var p in PointsOf(chains, plots))
            (minX, maxX, minZ, maxZ) = (Math.Min(minX, p.CellX), Math.Max(maxX, p.CellX), Math.Min(minZ, p.CellZ), Math.Max(maxZ, p.CellZ));
        return maxX - minX < most && maxZ - minZ < most;
    }

    private static PlannedItems PlanOf(BlueprintBuildRequest req) =>
        new([.. req.Chains.Select(c => c.Clone())], [.. req.Plots.Select(p => p.Clone())]);

    // ---- what it costs ----

    /// <summary>How many items a material takes: a block is one, ground is counted by how full its cells are.</summary>
    private static int ItemsFor(byte material, int blocks, long fill) =>
        material >= 128 ? blocks
        : fill > 0 ? (int)Math.Max(1, (fill + 255L * RoadGeometry.TerrainCellsPerItem - 1) / (255L * RoadGeometry.TerrainCellsPerItem))
        : 0;

    /// <summary>Counts what there is of an item in the bag and the chests, each only once.</summary>
    private Func<uint, int> HaveOf(Player player, WorldPosition at)
    {
        var counted = new Dictionary<uint, int>();
        return item =>
        {
            if (counted.TryGetValue(item, out var n)) return n;
            var (bag, here, other) = CountStock(player.Entity, at, new ItemId(item));
            return counted[item] = bag + here + other;
        };
    }

    /// <summary>Whether there is enough of everything, or of what the missing can be crafted from.</summary>
    private bool CanPay(Player player, IReadOnlyCollection<MaterialDemand> demands, Func<uint, int> have)
    {
        // What is used as it is isn't there to craft from.
        var stock = new Dictionary<uint, int>();
        foreach (var d in demands) stock[d.ItemId] = Math.Max(0, have(d.ItemId) - d.ItemsNeeded);
        foreach (var d in demands)
        {
            var missing = d.ItemsNeeded - have(d.ItemId);
            if (missing > 0 && !recipes.PlanCraft(player, d.ItemId, missing, [], stock, have).CanCraft) return false;
        }
        return true;
    }

    // ---- finding the part ----

    /// <summary>Works out how much of a plan can be built now, or null if that's nothing.</summary>
    /// <param name="whole">All of it, with the costs told apart.</param>
    private async Task<Stage?> FindStageAsync(Player player, PlanParts plan, EvaluatedPlan whole, bool buildPatches)
    {
        if (whole.Error is not null || whole.Creative) return null;
        var have = HaveOf(player, whole.At);
        var reaches = new int[plan.Chains.Count]; // all whole
        var plotIn = plan.Plots.Select(_ => true).ToArray();
        var costs = whole.Costs;
        for (var attempt = 0; attempt < MaxTries; attempt++)
        {
            (reaches, plotIn) = Fit(player, plan, costs, reaches, plotIn, have, spare: attempt / 2);
            if (!IsAnything(plan, reaches, plotIn)) return null;
            var chains = new PlannedChain?[plan.Chains.Count];
            for (var i = 0; i < chains.Length; i++)
            {
                if (reaches[i] == LeftOut) continue;
                chains[i] = plan.Chains[i].Clone();
                chains[i]!.Reach = reaches[i];
            }
            var plots = plan.Plots.Select((p, i) => plotIn[i] ? p.Clone() : null).ToArray();
            var chainAt = Enumerable.Range(0, chains.Length).Where(i => chains[i] is not null).ToArray();
            var plotAt = Enumerable.Range(0, plots.Length).Where(i => plots[i] is not null).ToArray();

            await scheduler.NextTick();
            var eval = await EvaluateBlueprintAsync(player, [.. chainAt.Select(i => chains[i]!)], [.. plotAt.Select(i => plots[i]!)], buildPatches,
                [.. chainAt.Select(i => plan.Along[i])]);
            if (eval.Error is not null) return null;
            if (CanPay(player, eval.Demands, have))
                return new Stage { Eval = eval, Reaches = reaches, PlotIn = plotIn, Chains = chains, Plots = plots, Told = Tell(plan, reaches, plotIn) };
            // A road alone has curbs where another will cross it in the end, so a part can cost more than its share of the whole.
            costs = eval.Costs.ToDictionary(c => (c.Key.Owner >= 0 ? chainAt[c.Key.Owner] : -plotAt[-c.Key.Owner - 1] - 1, c.Key.Step, c.Key.Material), c => c.Value);
        }
        return null;
    }

    /// <summary>Gives each item in turn as much as the materials reach for, and no more than <paramref name="reaches"/> and
    /// <paramref name="plotIn"/> have.</summary>
    /// <param name="spare">How many steps less than that.</param>
    private (int[] Reaches, bool[] PlotIn) Fit(
        Player player, PlanParts plan, Dictionary<(int Owner, int Step, byte Material), (int Blocks, long Fill)> costs,
        int[] reaches, bool[] plotIn, Func<uint, int> have, int spare)
    {
        var byOwner = costs.ToLookup(c => c.Key.Owner, c => (c.Key.Step, c.Key.Material, c.Value.Blocks, c.Value.Fill));
        var used = new Dictionary<byte, (int Blocks, long Fill)>();

        Dictionary<byte, (int Blocks, long Fill)> With(int owner, int toStep)
        {
            var sum = new Dictionary<byte, (int Blocks, long Fill)>(used);
            foreach (var (step, material, blocks, fill) in byOwner[owner])
                if (step <= toStep && sum.GetValueOrDefault(material) is var had) sum[material] = (had.Blocks + blocks, had.Fill + fill);
            return sum;
        }
        bool Fits(Dictionary<byte, (int Blocks, long Fill)> sum) => CanPay(player,
            [.. sum.Select(s => new MaterialDemand(s.Key, catalog.ItemIdFor(s.Key), ItemsFor(s.Key, s.Value.Blocks, s.Value.Fill)))], have);

        var into = new int[reaches.Length];
        for (var i = 0; i < into.Length; i++)
        {
            into[i] = LeftOut;
            if (reaches[i] == LeftOut) continue;
            var all = reaches[i] == PlannedChain.Whole;
            if (all && Fits(With(i, int.MaxValue)))
            {
                into[i] = PlannedChain.Whole;
                used = With(i, int.MaxValue);
                continue;
            }
            var built = plan.Built[i];
            var length = StepAt(plan.Lengths[i]);
            if (built != PlannedChain.Whole || !plan.AsBuilt[i])
            {
                var from = StepAt(Math.Max(0, built));
                var most = Math.Min(length - 1, all ? length : Math.Max(0, reaches[i]) / StepCells) - spare;
                int fits = from + MinSteps - 1, not = most + 1;
                while (not - fits > 1)
                {
                    var middle = (fits + not) / 2;
                    if (Fits(With(i, middle))) fits = middle;
                    else not = middle;
                }
                if (fits >= from + MinSteps) into[i] = fits * StepCells;
                else if (built == PlannedChain.NotYet) into[i] = built;
                else if (plan.AsBuilt[i] && Fits(With(i, from))) into[i] = built; // no further, but as part of the whole
            }
            if (into[i] > 0) used = With(i, StepAt(into[i]));
        }
        var plotsInto = new bool[plotIn.Length];
        for (var i = 0; i < plotsInto.Length; i++)
        {
            var sum = With(-i - 1, 0);
            if (!plotIn[i] || !Fits(sum)) continue;
            plotsInto[i] = true;
            used = sum;
        }
        return (into, plotsInto);
    }

    private static bool IsAnything(PlanParts plan, int[] reaches, bool[] plotIn)
    {
        for (var i = 0; i < reaches.Length; i++)
            if (reaches[i] != LeftOut && (reaches[i] != plan.Built[i] || !plan.AsBuilt[i] && plan.Built[i] != PlannedChain.NotYet)) return true;
        for (var i = 0; i < plotIn.Length; i++)
            if (plotIn[i] && !plan.PlotAsBuilt[i]) return true;
        return false;
    }

    private static PlanStage Tell(PlanParts plan, int[] reaches, bool[] plotIn)
    {
        float now = 0f, all = 0f;
        for (var i = 0; i < reaches.Length; i++)
        {
            float length = plan.Lengths[i], had = !plan.AsBuilt[i] ? 0f : Cells(plan.Built[i]);
            all += length - had;
            if (reaches[i] != LeftOut) now += Cells(reaches[i]) - had;
            float Cells(int reach) => reach switch { PlannedChain.Whole => length, PlannedChain.NotYet => 0f, _ => MathF.Min(reach, length) };
        }
        var plots = plotIn.Where((isIn, i) => isIn && !plan.PlotAsBuilt[i]).Count();
        return new PlanStage(now * 0.5f, all * 0.5f, plots, plan.PlotAsBuilt.Count(b => !b),
            [.. reaches.Select(r => r == LeftOut ? PlannedChain.NotYet : r)]);
    }

    // ---- what is left ----

    /// <summary>The plan once a part of it was built. What is finished stays in it as long as something it touches isn't.
    /// Canals also stay for each other, and with bridges: the canals of a plan have one waterline, and its bridges start above that.</summary>
    private PlannedItems RestAfter(PlanParts plan, Stage stage)
    {
        long IdOf(PlannerRegistry.BuiltItemCapture? capture, long before) =>
            capture is not null ? capture.EntryId : registry.TryGetRecord(before, out _) ? before : 0;
        var items = new List<(object Item, bool Done, IReadOnlyCollection<(int X, int Z)> Columns)>();
        for (var i = 0; i < plan.Chains.Count; i++)
        {
            var chain = plan.Chains[i].Clone();
            chain.ReplacingEntryId = IdOf(stage.Eval.NetworkCaptures.Find(c => stage.Chains[i] is { } b && ReferenceEquals(c.Chain, b)), chain.ReplacingEntryId);
            var done = stage.Reaches[i] == PlannedChain.Whole || stage.Reaches[i] == LeftOut && plan.AsBuilt[i] && plan.Built[i] == PlannedChain.Whole;
            items.Add((chain, done, plan.Along[i].Keys));
        }
        for (var i = 0; i < plan.Plots.Count; i++)
        {
            var plot = plan.Plots[i].Clone();
            plot.ReplacingEntryId = IdOf(stage.Eval.NetworkCaptures.Find(c => stage.Plots[i] is { } b && ReferenceEquals(c.Plot, b)), plot.ReplacingEntryId);
            items.Add((plot, stage.PlotIn[i] || plan.PlotAsBuilt[i], PlotGeometry.RasterizeMulti([plot], (_, _) => 0f).Columns?.Keys.ToArray() ?? []));
        }

        var open = new HashSet<(int X, int Z)>();
        var left = new HashSet<object>();
        void Leave((object Item, bool Done, IReadOnlyCollection<(int X, int Z)> Columns) item)
        {
            left.Add(item.Item);
            foreach (var (x, z) in item.Columns)
                open.UnionWith([(x, z), (x + 1, z), (x - 1, z), (x, z + 1), (x, z - 1)]);
        }
        foreach (var item in items)
            if (!item.Done) Leave(item);
        static bool IsAtWaterline(object item) => item is PlannedChain c && (c.Profile.IsBridge || c.Profile.LevelElevation || c.Profile.HasWater);
        for (var more = true; more;)
        {
            more = false;
            foreach (var item in items)
                if (!left.Contains(item.Item) && (item.Columns.Any(open.Contains) || IsAtWaterline(item.Item) && left.Any(IsAtWaterline)))
                {
                    Leave(item);
                    more = true;
                }
        }
        return new PlannedItems([.. items.Select(i => i.Item).OfType<PlannedChain>().Where(left.Contains)], [.. items.Select(i => i.Item).OfType<PlannedPlot>().Where(left.Contains)]);
    }
}
