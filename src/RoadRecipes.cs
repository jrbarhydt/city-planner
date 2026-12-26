using Kiln;

namespace CityPlanner;

/// <summary>
/// Server-side recipe lookup for road materials (terrain road blocks and building blocks): checks whether the player
/// has learned a recipe and computes the exact ingredient batches needed to craft any shortfall on the spot.
/// Tick thread.
/// </summary>
internal sealed class RoadRecipes(MaterialCatalog catalog, Logger log)
{
    internal readonly record struct InputSlot(uint PrimaryItem, int PrimaryCount, List<(uint Item, int Count)> Alternatives);

    private sealed record RecipeEntry(
        uint OutputItem,
        int OutputCount,
        string RecipeName,
        List<InputSlot> Inputs,
        KnowledgeQuery? Need);

    internal sealed record CraftPlan(
        bool HasRecipe,
        bool Learned,
        bool CanCraft,
        int Batches,
        int TotalProduced,
        List<(uint ItemId, int Count)> Ingredients,
        string Summary)
    {
        /// <summary>What crafting takes, also when it isn't all there.</summary>
        public List<(uint ItemId, int Count)> Wanted { get; init; } = [];
    }

    private Dictionary<uint, RecipeEntry>? _byOutput;
    private readonly HashSet<EntityId> _loggedLearned = [];

    // Mined materials that each player had since they joined.
    private readonly Dictionary<EntityId, HashSet<byte>> _had = [];

    public void Forget(EntityId player)
    {
        _loggedLearned.Remove(player);
        _had.Remove(player);
    }

    /// <summary>
    /// Material IDs from <see cref="MaterialCatalog"/> usable by <paramref name="player"/> in survival mode:
    /// craftable blocks/roads/soils whose recipe the player has learned, plus mined terrain materials (no recipe)
    /// that the player has in their bag or any accessible base's Magic chests, or had since they joined: when the last of
    /// one is used up, what is planned with it stays as it is.
    /// </summary>
    public List<byte> LearnedMaterialIds(Player player)
    {
        var map = EnsureLoaded();
        var learned = new List<byte>();
        var total = 0;
        List<EntityId>? chests = null;
        if (!_had.TryGetValue(player.Entity, out var hadBefore)) _had[player.Entity] = hadBefore = [];

        foreach (var m in catalog.All)
        {
            total++;
            if (map.TryGetValue(m.ItemId, out var entry))
            {
                if (entry.Need is not { } need || IsLearned(player, need) != false)
                    learned.Add(m.MaterialId);
                continue;
            }

            // Mined terrain materials (dirt, stone, sand, snow, etc.) have no crafting recipe — show them in survival
            // once the player actually has some in their bag or base Magic chests.
            if (!m.IsBuilding && m.ItemId != 0)
            {
                var item = new ItemId(m.ItemId);
                var has = hadBefore.Contains(m.MaterialId) || ItemLedger.Held(player.Entity, item) > 0;
                if (!has && Bases.Available)
                {
                    chests ??= AccessibleChests(player);
                    for (var i = 0; i < chests.Count; i++)
                    {
                        if (ItemLedger.Held(chests[i], item) > 0)
                        {
                            has = true;
                            break;
                        }
                    }
                }
                if (has)
                {
                    hadBefore.Add(m.MaterialId);
                    learned.Add(m.MaterialId);
                }
            }
        }

        if (_loggedLearned.Add(player.Entity))
            log.Info($"player {player.Entity.Value}: unlocked {learned.Count} of {total} materials (knowledge {(Knowledge.Available ? "on" : "off")})");

        return learned;
    }

    private static List<EntityId> AccessibleChests(Player player)
    {
        var list = new List<EntityId>();
        if (!Bases.Available) return list;
        if (player.PermissionsKnown && !player.Can(PlayerPermissions.AccessInventories))
            return list;

        foreach (var b in Bases.All)
        {
            if (Bases.MayBuildAvailable && !Bases.MayBuild(player, b).Allowed) continue;
            foreach (var chest in Bases.Storage(b.Id, deposit: false))
                list.Add(chest);
        }
        return list;
    }

    private Dictionary<uint, RecipeEntry> EnsureLoaded()
    {
        if (_byOutput is { Count: > 0 }) return _byOutput;
        if (!Content.Ready) return [];

        var roadItems = catalog.All.Select(m => m.ItemId).ToHashSet();
        if (roadItems.Count == 0) return [];

        var map = new Dictionary<uint, RecipeEntry>();
        foreach (var recipe in Content.Recipes)
        {
            foreach (var output in recipe.Outputs)
            {
                var item = output.Item.Value;
                if (item == 0 || !roadItems.Contains(item) || map.ContainsKey(item))
                    continue;

                var inputs = new List<InputSlot>();
                var valid = true;
                foreach (var inp in recipe.Inputs)
                {
                    var cnt = Math.Max(1, inp.Count);
                    if (inp.Category == 0)
                    {
                        if (inp.Item.Value != 0)
                            inputs.Add(new InputSlot(inp.Item.Value, cnt, []));
                        continue;
                    }

                    var alts = CategoryOptions(inp.Category, cnt);
                    if (alts.Count == 0)
                    {
                        valid = false;
                        break;
                    }
                    inputs.Add(new InputSlot(alts[0].Item, alts[0].Count, alts.Skip(1).ToList()));
                }

                if (!valid || inputs.Count == 0) continue;

                var outCount = Math.Max(1, output.Count);
                map[item] = new RecipeEntry(item, outCount, recipe.Name, inputs, ReadRequirement(recipe));
            }
        }

        if (map.Count > 0)
        {
            _byOutput = map;
            log.Info($"road recipes: indexed {map.Count} craftable road/block recipes");
        }
        return map;
    }

    /// <summary>Everything that a recipe for this item can take.</summary>
    public IEnumerable<uint> InputItems(uint outputItemId) =>
        EnsureLoaded().TryGetValue(outputItemId, out var entry)
            ? entry.Inputs.SelectMany(slot => slot.Alternatives.Select(a => a.Item).Prepend(slot.PrimaryItem))
            : [];

    /// <param name="countOf">How many of an item there are, when that is known without looking in <paramref name="chests"/>.</param>
    public CraftPlan PlanCraft(Player player, uint outputItemId, int shortfall, IReadOnlyList<EntityId> chests, Dictionary<uint, int>? sharedStock = null,
        Func<uint, int>? countOf = null)
    {
        if (shortfall <= 0)
            return new CraftPlan(true, true, true, 0, 0, [], "");

        var map = EnsureLoaded();
        if (!map.TryGetValue(outputItemId, out var entry))
            return new CraftPlan(false, false, false, 0, 0, [], "No crafting recipe for this material.");

        var learned = entry.Need is not { } need || IsLearned(player, need) != false;
        var freeCraft = Rules.Available && TryFreeCrafting(player.Entity);
        if (!learned && !freeCraft)
            return new CraftPlan(true, false, false, 0, 0, [], "Recipe not learned yet.");

        var batches = (shortfall + entry.OutputCount - 1) / entry.OutputCount;
        var totalProduced = batches * entry.OutputCount;

        if (freeCraft)
        {
            var extraFree = totalProduced > shortfall ? $" (+{totalProduced - shortfall} extra)" : "";
            return new CraftPlan(true, true, true, batches, totalProduced, [], $"Craft {totalProduced}{extraFree} (free)");
        }

        // Snapshot available stock across bag + allowed chests so multi-material road crafts never double-spend ingredients.
        var stock = sharedStock ?? new Dictionary<uint, int>();
        int GetStock(uint itemId)
        {
            if (stock.TryGetValue(itemId, out var had)) return had;
            var total = countOf?.Invoke(itemId) ?? ItemLedger.Held(player.Entity, new ItemId(itemId));
            if (countOf is null)
                foreach (var chest in chests)
                    total += ItemLedger.Held(chest, new ItemId(itemId));
            stock[itemId] = total;
            return total;
        }

        var takeTotals = new Dictionary<uint, int>();
        var missing = new List<string>();
        var localDeduct = new Dictionary<uint, int>();
        var wanted = new List<(uint ItemId, int Count)>();
        int Left(uint itemId) => Math.Max(0, GetStock(itemId) - localDeduct.GetValueOrDefault(itemId));

        foreach (var slot in entry.Inputs)
        {
            var pickedItem = 0u;
            var pickedNeed = 0;

            var primaryNeed = slot.PrimaryCount * batches;
            if (GetStock(slot.PrimaryItem) - localDeduct.GetValueOrDefault(slot.PrimaryItem) >= primaryNeed)
            {
                pickedItem = slot.PrimaryItem;
                pickedNeed = primaryNeed;
            }
            else
            {
                foreach (var (altItem, altCount) in slot.Alternatives)
                {
                    var altNeed = altCount * batches;
                    if (GetStock(altItem) - localDeduct.GetValueOrDefault(altItem) >= altNeed)
                    {
                        pickedItem = altItem;
                        pickedNeed = altNeed;
                        break;
                    }
                }
            }

            if (pickedItem == 0)
            {
                // What is missing is told for the option that the most is there of.
                var (best, bestNeed) = (slot.PrimaryItem, primaryNeed);
                foreach (var (altItem, altCount) in slot.Alternatives)
                    if ((long)Left(altItem) * bestNeed > (long)Left(best) * altCount * batches) (best, bestNeed) = (altItem, altCount * batches);
                wanted.Add((best, bestNeed));
                var lack = Math.Max(1, bestNeed - Left(best));
                var name = Items.DisplayName(new ItemId(best)) ?? $"0x{best:x8}";
                missing.Add($"{lack} {name}");
                continue;
            }

            wanted.Add((pickedItem, pickedNeed));
            localDeduct[pickedItem] = localDeduct.GetValueOrDefault(pickedItem) + pickedNeed;
            takeTotals[pickedItem] = takeTotals.GetValueOrDefault(pickedItem) + pickedNeed;
        }

        if (missing.Count > 0)
        {
            return new CraftPlan(true, true, false, batches, totalProduced, [],
                $"To craft {totalProduced}, need {string.Join(", ", missing)} more") { Wanted = wanted };
        }

        // Commit ingredient reservations into sharedStock only when this material's craft succeeds.
        foreach (var (item, count) in localDeduct)
            stock[item] = Math.Max(0, stock[item] - count);

        var ingredients = takeTotals.Select(kv => (kv.Key, kv.Value)).ToList();
        var ingSummary = string.Join(", ", ingredients.Select(i =>
            $"{i.Value} {Items.DisplayName(new ItemId(i.Key)) ?? $"0x{i.Key:x8}"}"));
        var extra = totalProduced > shortfall ? $" (+{totalProduced - shortfall} extra)" : "";
        return new CraftPlan(true, true, true, batches, totalProduced, ingredients,
            $"Craft {totalProduced}{extra}: {ingSummary}") { Wanted = wanted };
    }

    private List<(uint Item, int Count)> CategoryOptions(uint category, int baseCount)
    {
        try
        {
            var cat = Stations.Category(category);
            if (cat is null) return [];
            var result = new List<(uint, int)>();
            foreach (var o in cat.Options)
            {
                if (o.Item.Value == 0) continue;
                var scaled = (int)Math.Max(1, Math.Ceiling(baseCount * (o.Scaling > 0 ? o.Scaling : 1f)));
                result.Add((o.Item.Value, scaled));
            }
            return result;
        }
        catch (Exception e)
        {
            log.Info($"road recipes: category {category:x8} unreadable ({e.Message})");
            return [];
        }
    }

    private static KnowledgeQuery? ReadRequirement(ContentEntry recipe)
    {
        const string at = "knowledgeRequirement.";
        try
        {
            var id = (uint)recipe.Get(at + "knowledgeOrQueryId").Integer;
            if (id == 0) return null;
            var type = recipe.Get(at + "type");
            var compare = recipe.Get(at + "compareOperator");
            var t = MatchEnum(type.Name, type.Integer,
                [("Bool", KnowledgeQueryType.SimpleBool), ("Count", KnowledgeQueryType.SimpleCount),
                 ("Flag", KnowledgeQueryType.SimpleFlag), ("Extern", KnowledgeQueryType.Extern), ("Query", KnowledgeQueryType.Extern)]);
            var c = MatchEnum(compare.Name, compare.Integer,
                [("Greater", KnowledgeCompare.GreaterThan), ("Less", KnowledgeCompare.LessThan), ("Equal", KnowledgeCompare.Equals)]);
            var value = (uint)recipe.Get(at + "compareValue").Integer;
            var explicitPlayer = recipe.Get(at + "isExplicitPlayerKnowledgeQuery").Bool;
            return new KnowledgeQuery(id, t, c, value, explicitPlayer);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static T MatchEnum<T>(string? name, long value, (string Word, T Value)[] words) where T : struct, Enum
    {
        if (name is not null)
            foreach (var (word, v) in words)
                if (name.Contains(word, StringComparison.OrdinalIgnoreCase)) return v;
        return (T)Enum.ToObject(typeof(T), value);
    }

    private static bool? IsLearned(Player player, KnowledgeQuery need)
    {
        try { return Knowledge.Available ? Knowledge.TryQuery(player.Entity, need, KnowledgeMode.Player) : null; }
        catch (Exception) { return null; }
    }

    private static bool TryFreeCrafting(EntityId player)
    {
        try { return Rules.Of(player).FreeCrafting; }
        catch (Exception) { return false; }
    }
}
