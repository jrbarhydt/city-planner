using System.Diagnostics;
using Kiln;

namespace CityPlanner;

/// <summary>What is saved with the world for one player: their plans, the one worked on last at the end.</summary>
public sealed class KeptPlans
{
    public List<KeptPlan> Plans { get; set; } = [];
    /// <summary>The last one is still what the player is working on: it wasn't built or taken away since.</summary>
    public bool Working { get; set; }
}

/// <summary>A plan that isn't built yet.</summary>
public sealed class KeptPlan
{
    /// <summary>Where the player stood: the base there is the plan's.</summary>
    public double X { get; set; }
    public double Y { get; set; }
    public double Z { get; set; }
    public List<KeptItem> Items { get; set; } = [];
    /// <summary>What they take in Survival.</summary>
    public List<KeptCount> Needs { get; set; } = [];
    /// <summary>What was planned with the Terrain tool, and what that takes.</summary>
    public KeptGround? Ground { get; set; }
    public List<KeptCount> GroundNeeds { get; set; } = [];
    /// <summary>What was in the chests when they were last read, of what the plan can use, and how many chests that were.</summary>
    public List<KeptCount> InChests { get; set; } = [];
    public int Chests { get; set; }

    /// <summary>What all of it takes together.</summary>
    internal List<KeptCount> AllNeeds() => GroundNeeds.Count == 0 ? Needs
        : [.. Needs.Concat(GroundNeeds).GroupBy(n => n.Item).Select(g => new KeptCount { Item = g.Key, Count = g.Sum(n => n.Count) })];
}

/// <summary>Planned heights, as <see cref="TerrainRequest"/> has them.</summary>
public sealed class KeptGround
{
    public int OriginX { get; set; }
    public int OriginY { get; set; }
    public int OriginZ { get; set; }
    public int Width { get; set; }
    public int Depth { get; set; }
    public byte[] Heights { get; set; } = [];
}

public sealed class KeptItem
{
    public bool Plot { get; set; }
    public string Style { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>The built item that it changes.</summary>
    public long Replaces { get; set; }
    public string Geometry { get; set; } = "";
}

public sealed class KeptCount
{
    public uint Item { get; set; }
    public int Count { get; set; }
}

/// <summary>
/// Keeps each player's plans with the world, one for each base, and counts what the last one still needs while the
/// player holds the Planner Hammer in Survival or has the list pinned, also away from the base. Tick thread.
/// </summary>
internal sealed class PlanKeeper(RoadPlanner planner, RoadRecipes recipes, PlannerRegistry registry, Logger log)
{
    private const string Key = "plans/"; // and who it is
    private const int MaxPlans = 8;
    private const long CountEveryMs = 1_000;
    private const long ChestsEveryMs = 4_000;       // about 5 ms for 30 chests
    private const long ChestsWhenPinnedMs = 10_000; // without the hammer in hand
    private const long TellAgainMs = 5_000; // the player may have been to another world
    private const long AfterErrorMs = 60_000;

    private sealed class Watch
    {
        public long CountAt;
        public long ChestsReadAt;
        public KeptPlan? Plan;
        public Dictionary<uint, int> Chests = [];
        public Dictionary<uint, int> Bag = [];
        public HashSet<uint> Useful = []; // what the plan takes, or can be crafted from
        public bool? AsLastSeen;
        public bool IsThere;              // in the plan's base
        public ShoppingList? Sent;
        public long SentAt;
    }

    private readonly Dictionary<EntityId, Watch> _watches = [];
    private readonly Dictionary<(EntityId Player, bool Ground), int> _built = [];
    private readonly Dictionary<EntityId, KeptPlans> _unsaved = [];
    private readonly HashSet<string> _told = [];
    private bool _toldUnsaved;

    /// <summary>Who a player is in the next session too. The tests have no characters.</summary>
    internal Func<Player, string?> IdOf { get; set; } = p => IdFrom(p.CharacterId, p.SteamId);

    /// <summary>Kiln has no Steam id for the player whose own game the world runs in, only for those who join.</summary>
    internal static string? IdFrom(Guid character, ulong steamId) => character != Guid.Empty ? character.ToString("N") : steamId != 0 ? steamId.ToString() : null;

    public void Forget(EntityId player)
    {
        _watches.Remove(player);
        _built.Remove((player, false));
        _built.Remove((player, true));
        _unsaved.Remove(player);
    }

    /// <summary>Goes up when a plan is built. A preview that was started before doesn't bring the plan back.</summary>
    /// <param name="ground">Of the Terrain tool, which has a plan of its own.</param>
    public int BuiltCount(EntityId player, bool ground = false) => _built.GetValueOrDefault((player, ground));

    // ---- the plans ----

    /// <summary>Keeps what the player planned in the base they are in. An empty plan takes the kept one away.</summary>
    public void Keep(Player player, BlueprintPreviewRequest plan, List<(uint Item, int Count)> needs, int builtCount)
    {
        if (builtCount != BuiltCount(player.Entity) || player.Position is not { } at || RoadPlanner.FindBase(at) is not { } zone) return;

        // The player may have gone to another base since. That one has its own plan.
        if (plan.Chains.Count + plan.Plots.Count > 0 && !IsAnyIn(plan, zone)) return;

        var items = ToKeep(plan.Chains.Where(c => c.ReplacingEntryId == 0 || c.ReplacingEntryId != plan.Untouched),
            plan.Plots.Where(p => p.ReplacingEntryId == 0 || p.ReplacingEntryId != plan.Untouched));
        Change(player, zone, at, plan => (plan.Items, plan.Needs) = (items, items.Count == 0 ? [] : Counts(needs)));
    }

    /// <summary>The same for what was planned with the Terrain tool.</summary>
    public void KeepGround(Player player, TerrainRequest ground, List<(uint Item, int Count)> needs, int builtCount)
    {
        if (builtCount != BuiltCount(player.Entity, ground: true) || player.Position is not { } at || RoadPlanner.FindBase(at) is not { } zone) return;
        if (ground.IsNothing)
        {
            Change(player, zone, at, plan => (plan.Ground, plan.GroundNeeds) = (null, []));
            return;
        }
        var (min, max) = CellsOf(zone);
        if (ground.Heights().Length == 0 || ground.OriginX > max.X || ground.OriginZ > max.Z || ground.OriginX + ground.Width <= min.X || ground.OriginZ + ground.Depth <= min.Z) return;
        var kept = new KeptGround
        {
            OriginX = ground.OriginX, OriginY = ground.OriginY, OriginZ = ground.OriginZ, Width = ground.Width, Depth = ground.Depth, Heights = ground.CompressedHeights,
        };
        Change(player, zone, at, plan => (plan.Ground, plan.GroundNeeds) = (kept, Counts(needs)));
    }

    private static List<KeptCount> Counts(IEnumerable<(uint Item, int Count)> needs) => [.. needs.Select(n => new KeptCount { Item = n.Item, Count = n.Count })];

    /// <summary>Keeps a plan again after a part of it was undone from outside its base, with what is planned there since.</summary>
    public void Restore(Player player, UndonePlan undone)
    {
        if (RoadPlanner.FindBase(undone.At) is not { } zone) return;
        var items = ToKeep(undone.Plan.Chains, undone.Plan.Plots);
        var needs = undone.Paid.GroupBy(p => p.Item).ToDictionary(g => g.Key, g => g.Sum(p => p.Count));
        if (Book(player, create: false)?.Plans.FindLast(p => IsIn(p, zone)) is { } had)
        {
            // The rest of that plan is among it, and what was to go on from the undone part.
            items.AddRange(had.Items.Where(i => (i.Replaces == 0 || registry.TryGetRecord(i.Replaces, out _)) && !items.Any(u => u.Plot == i.Plot && u.Geometry == i.Geometry)).ToList());
            foreach (var need in had.Needs) needs[need.Item] = needs.GetValueOrDefault(need.Item) + need.Count;
        }
        // Until the planner is opened there again and works it out anew.
        Change(player, zone, undone.At, plan => (plan.Items, plan.Needs) = (items, Counts(needs.Select(n => (n.Key, n.Value)))));
        log.Info($"player {player.Entity.Value}: the plan of another base is back as it was: {undone.Plan.Chains.Count} lines, {undone.Plan.Plots.Count} plots");
    }

    private static List<KeptItem> ToKeep(IEnumerable<PlannedChain> chains, IEnumerable<PlannedPlot> plots) =>
    [
        .. chains.Where(c => c.Chain.Points.Count >= 2).Select(c => new KeptItem { Style = c.StyleName, Name = c.Name, Replaces = c.ReplacingEntryId, Geometry = PlannerRegistry.Write(c) }),
        .. plots.Where(p => p.Shape.Points.Count >= 3).Select(p => new KeptItem { Plot = true, Style = p.StyleName, Name = p.Name, Replaces = p.ReplacingEntryId, Geometry = PlannerRegistry.Write(p) }),
    ];

    private static bool IsAnyIn(BlueprintPreviewRequest plan, PlayerBase zone)
    {
        var (min, max) = CellsOf(zone);
        return plan.Chains.SelectMany(c => c.Chain.Points).Concat(plan.Plots.SelectMany(p => p.Shape.Points))
            .Any(p => p.CellX >= min.X && p.CellX <= max.X && p.CellZ >= min.Z && p.CellZ <= max.Z);
    }

    private static (CellPos Min, CellPos Max) CellsOf(PlayerBase zone) =>
        (Build.CellOf(new WorldPosition(zone.Center.X - zone.Half.X, zone.Center.Y, zone.Center.Z - zone.Half.Z)),
         Build.CellOf(new WorldPosition(zone.Center.X + zone.Half.X, zone.Center.Y, zone.Center.Z + zone.Half.Z)));

    /// <summary>Changes a part of what is kept for a base. When nothing is left of it, it goes.</summary>
    private void Change(Player player, PlayerBase zone, WorldPosition at, Action<KeptPlan> change)
    {
        var had = Book(player, create: false)?.Plans.FindLast(p => IsIn(p, zone));
        var plan = new KeptPlan
        {
            X = at.X, Y = at.Y, Z = at.Z,
            Items = had?.Items ?? [],
            Needs = had?.Needs ?? [],
            Ground = had?.Ground,
            GroundNeeds = had?.GroundNeeds ?? [],
            InChests = had?.InChests ?? [],
            Chests = had?.Chests ?? 0,
        };
        change(plan);
        if (plan.Items.Count == 0 && plan.Ground is null)
        {
            if (had is not null) Drop(player, zone);
            return;
        }
        var book = Book(player, create: true)!;
        book.Plans.RemoveAll(p => IsIn(p, zone));
        book.Plans.Add(plan);
        if (book.Plans.Count > MaxPlans) book.Plans.RemoveAt(0);
        book.Working = true;
        CountAgain(player.Entity);
    }

    /// <summary>The plan of the base that the player is in was built.</summary>
    public void Built(Player player, bool ground = false)
    {
        _built[(player.Entity, ground)] = BuiltCount(player.Entity, ground) + 1;
        if (player.Position is not { } at || RoadPlanner.FindBase(at) is not { } zone) return;
        Change(player, zone, at, plan =>
        {
            if (ground) (plan.Ground, plan.GroundNeeds) = (null, []);
            else (plan.Items, plan.Needs) = ([], []);
        });
    }

    private void Drop(Player player, PlayerBase zone)
    {
        if (Book(player, create: false) is not { } book) return;
        var last = book.Plans.LastOrDefault();
        if (book.Plans.RemoveAll(p => IsIn(p, zone)) == 0) return;
        if (last != book.Plans.LastOrDefault()) book.Working = false;
        CountAgain(player.Entity);
    }

    /// <summary>The plan kept for the base that the player is in.</summary>
    public KeptPlanResult? For(Player player, uint seq)
    {
        if (player.Position is not { } at || RoadPlanner.FindBase(at) is not { } zone) return null;
        if (Book(player, create: false)?.Plans.FindLast(p => IsIn(p, zone)) is not { } plan) return null;

        var chains = new List<PlannedChain>();
        var plots = new List<PlannedPlot>();
        foreach (var kept in plan.Items)
        {
            var item = PlannerRegistry.Read(kept.Plot, kept.Style, kept.Name, kept.Geometry);
            // What it was to change may be gone by now. Then it's something new in that place.
            var replaces = kept.Replaces != 0 && registry.TryGetRecord(kept.Replaces, out _) ? kept.Replaces : 0;
            if (item?.Chain is { } chain)
            {
                chain.ReplacingEntryId = replaces;
                chains.Add(chain);
            }
            else if (item?.Plot is { } plot)
            {
                plot.ReplacingEntryId = replaces;
                plots.Add(plot);
            }
        }
        var ground = plan.Ground is { } g ? new TerrainRequest(0, false, false, g.OriginX, g.OriginY, g.OriginZ, g.Width, g.Depth, g.Heights) : null;
        log.Info($"player {player.Entity.Value}: this base has a kept plan: {chains.Count} lines, {plots.Count} plots{(ground is null ? "" : ", terrain")}");
        return chains.Count + plots.Count > 0 || ground is not null ? new KeptPlanResult(seq, chains, plots, ground) : null;
    }

    private static bool IsIn(KeptPlan plan, PlayerBase zone) => zone.Contains(new WorldPosition(plan.X, plan.Y, plan.Z));

    private KeptPlans? Book(Player player, bool create)
    {
        if (IdOf(player) is { } id)
        {
            try
            {
                if (!create) return WorldData.TryGet<KeptPlans>(Key + id, out var kept) ? kept : null;
                var plans = WorldData.Get<KeptPlans>(Key + id);
                if (_told.Add(id)) log.Info($"player {player.Entity.Value}: plans are kept with the world");
                return plans;
            }
            catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or InvalidDataException)
            {
                if (!_toldUnsaved) log.Warn($"plans can't be kept with this world, only until the player leaves: {e.Message}");
                _toldUnsaved = true;
            }
        }
        else if (create && !_toldUnsaved)
        {
            log.Warn($"player {player.Entity.Value}: neither the character nor the Steam id is known, so plans are only kept until they leave");
            _toldUnsaved = true;
        }
        if (!_unsaved.TryGetValue(player.Entity, out var book) && create) _unsaved[player.Entity] = book = new KeptPlans();
        return book;
    }

    // ---- what is missing ----

    private void CountAgain(EntityId player)
    {
        if (_watches.TryGetValue(player, out var watch)) watch.CountAt = watch.ChestsReadAt = 0;
    }

    /// <summary>Counts again when it's time to, for a player in Survival who has the list on the screen.</summary>
    /// <param name="send">Sends the list, and says whether that worked.</param>
    /// <param name="inHand">The Planner Hammer is in hand. If not, the list is pinned.</param>
    public void Follow(Player player, Func<ShoppingList, bool> send, bool inHand = true)
    {
        var now = Environment.TickCount64;
        if (!_watches.TryGetValue(player.Entity, out var watch)) _watches[player.Entity] = watch = new Watch();
        if (now < watch.CountAt) return;
        watch.CountAt = now + CountEveryMs;
        try
        {
            var plan = Current(player);
            if (watch.Plan != plan) (watch.Plan, watch.ChestsReadAt) = (plan, 0);
            var list = plan?.Needs.Count + plan?.GroundNeeds.Count > 0 ? Count(player, plan!, watch, now, inHand ? ChestsEveryMs : ChestsWhenPinnedMs) : new ShoppingList(false, false, [], []);
            if ((!list.SameAs(watch.Sent) || now - watch.SentAt > TellAgainMs) && send(list)) (watch.Sent, watch.SentAt) = (list, now);
        }
        catch (Exception e)
        {
            watch.CountAt = now + AfterErrorMs;
            log.Warn($"player {player.Entity.Value}: the shopping list couldn't be counted: {e}");
        }
    }

    /// <summary>The plan of the base that the player is in, or else the one they worked on last.</summary>
    private KeptPlan? Current(Player player)
    {
        if (Book(player, create: false) is not { Plans.Count: > 0 } book) return null;
        var here = player.Position is { } at && RoadPlanner.FindBase(at) is { } zone ? book.Plans.FindLast(p => IsIn(p, zone)) : null;
        return here ?? (book.Working ? book.Plans[^1] : null);
    }

    private ShoppingList Count(Player player, KeptPlan plan, Watch watch, long now, long chestsEveryMs)
    {
        var bag = new Dictionary<uint, int>();
        AddWhatIsIn(player.Entity, bag);
        // What went from the bag into a chest, or the other way, has to count once.
        var moved = watch.IsThere && watch.Useful.Any(i => bag.GetValueOrDefault(i) != watch.Bag.GetValueOrDefault(i));
        watch.Bag = bag;
        if (moved || now - watch.ChestsReadAt >= chestsEveryMs)
        {
            watch.ChestsReadAt = now;
            ReadChests(player, plan, watch);
        }
        int Have(uint item) => bag.GetValueOrDefault(item) + watch.Chests.GetValueOrDefault(item);

        // Blocks that the plan takes as they are aren't there to craft others from.
        var needs = plan.AllNeeds();
        var free = new Dictionary<uint, int>();
        foreach (var need in needs) free[need.Item] = Math.Max(0, Have(need.Item) - need.Count);
        int Free(uint item) => free.TryGetValue(item, out var left) ? left : Have(item);

        var stock = new Dictionary<uint, int>(free);
        var blocks = new List<ShoppingLine>();
        var wanted = new List<uint>();
        var amounts = new Dictionary<uint, int>();
        foreach (var need in needs)
        {
            var have = Have(need.Item);
            if (have >= need.Count) continue;
            var craft = recipes.PlanCraft(player, need.Item, need.Count - have, [], stock, Have);
            foreach (var (item, count) in craft.Wanted)
            {
                if (!amounts.ContainsKey(item)) wanted.Add(item);
                amounts[item] = amounts.GetValueOrDefault(item) + count;
            }
            if (!craft.CanCraft) blocks.Add(new ShoppingLine(need.Item, need.Count, have, craft is { HasRecipe: true, Learned: false }));
        }
        var toCraft = blocks.Count == 0 ? [] : wanted.Where(i => amounts[i] > Free(i)).Select(i => new ShoppingLine(i, amounts[i], Free(i))).ToList();
        return new ShoppingList(true, watch.AsLastSeen == true, blocks, toCraft);
    }

    /// <summary>What is in the chests that the plan can be built from. The game may not have them at hand while the player
    /// is far away: then what was in them last counts.</summary>
    private void ReadChests(Player player, KeptPlan plan, Watch watch)
    {
        var clock = Stopwatch.StartNew();
        var needs = plan.AllNeeds();
        var at = new WorldPosition(plan.X, plan.Y, plan.Z);
        var found = new Dictionary<uint, int>();
        var read = 0;
        foreach (var chest in planner.ChestsFor(player.Entity, at, deposit: false))
            if (AddWhatIsIn(chest, found)) read++;

        var isThere = player.Position is { } pos && RoadPlanner.FindBase(pos) is { } zone && IsIn(plan, zone);
        var lastSeen = !isThere && read < plan.Chests;
        watch.Useful = needs.SelectMany(n => recipes.InputItems(n.Item).Prepend(n.Item)).ToHashSet();
        if (lastSeen)
        {
            found = plan.InChests.ToDictionary(c => c.Item, c => c.Count);
        }
        else
        {
            plan.InChests = [.. found.Where(f => watch.Useful.Contains(f.Key)).Select(f => new KeptCount { Item = f.Key, Count = f.Value })];
            plan.Chests = read;
        }
        watch.Chests = found;
        if (watch.AsLastSeen == lastSeen && watch.IsThere == isThere) return;
        (watch.AsLastSeen, watch.IsThere) = (lastSeen, isThere);
        log.Info($"player {player.Entity.Value}: shopping list for {needs.Count} materials, {(isThere ? "in the base" : "away from the base")}, " +
                 $"{read} chests read of {plan.Chests}{(lastSeen ? ", so as last seen" : "")}, in {clock.Elapsed.TotalMilliseconds:0.0} ms");
    }

    private static bool AddWhatIsIn(EntityId owner, Dictionary<uint, int> counts)
    {
        if (Items.Read(owner) is not { } contents) return false;
        foreach (var slot in contents.Slots)
            if (slot.Count > 0) counts[slot.Item.Value] = counts.GetValueOrDefault(slot.Item.Value) + slot.Count;
        return true;
    }
}
