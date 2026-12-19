using Kiln;

namespace CityPlanner;

/// <summary>
/// Recorded item transactions for a road build or undo: every take/give is tracked so a failure midway can roll back
/// cleanly without losing or duplicating items. Tick thread.
/// </summary>
internal sealed class ItemLedger(Logger log)
{
    private readonly List<(EntityId Owner, ItemId Item, int Count, bool Given)> _moves = [];

    /// <summary>
    /// Takes <paramref name="count"/> of <paramref name="item"/> from the player's bag first, then from
    /// <paramref name="chests"/>. Returns 0 when paid in full, &gt; 0 for the shortfall, or -1 if the game refused a take.
    /// </summary>
    public async Task<int> Take(EntityId player, IReadOnlyList<EntityId> chests, ItemId item, int count)
    {
        if (count <= 0) return 0;
        var sources = new List<(EntityId Owner, int Have)> { (player, Held(player, item)) };
        foreach (var chest in chests) sources.Add((chest, Held(chest, item)));
        var have = sources.Sum(s => s.Have);
        if (have < count) return count - have;

        var mark = _moves.Count;
        var left = count;
        foreach (var (owner, held) in sources)
        {
            if (left == 0) break;
            var take = Math.Min(held, left);
            if (take == 0) continue;
            var r = await Items.Take(owner, item, take);
            if (r.Status != ItemsStatus.Done)
            {
                log.Warn($"taking {take} x {item} from entity {owner.Value} failed: {r.Message}");
                await RollbackTo(mark);
                return -1;
            }
            _moves.Add((owner, item, take, false));
            left -= take;
        }
        return 0;
    }

    /// <summary>
    /// Returns <paramref name="count"/> of <paramref name="item"/> to the player's bag and <paramref name="chests"/>.
    /// When <paramref name="chestsFirst"/> is true, fills chests that already hold the item first, then other chests,
    /// then the player's bag. Returns how many could not fit anywhere.
    /// </summary>
    public async Task<int> Put(EntityId player, IReadOnlyList<EntityId> chests, ItemId item, int count, bool chestsFirst, bool notify = true)
    {
        if (count <= 0) return 0;
        var left = count;
        var order = chestsFirst
            ? chests.OrderBy(c => Held(c, item) > 0 ? 0 : 1).Append(player)
            : chests.Prepend(player);

        foreach (var owner in order)
        {
            if (left == 0) break;
            var r = await Items.Give(owner, item, left, null, owner == player && notify ? GiveOptions.Notify : GiveOptions.None);
            if (r.Done <= 0) continue;
            _moves.Add((owner, item, r.Done, true));
            left -= r.Done;
        }
        return left;
    }

    public Task Rollback() => RollbackTo(0);

    private async Task RollbackTo(int mark)
    {
        for (var i = _moves.Count - 1; i >= mark; i--)
        {
            var (owner, item, n, given) = _moves[i];
            if (given)
            {
                var r = await Items.Take(owner, item, n);
                if (r.Status != ItemsStatus.Done)
                    log.Warn($"rollback take {n} x {item} from entity {owner.Value} failed: {r.Message}");
            }
            else
            {
                var r = await Items.Give(owner, item, n, null, GiveOptions.None);
                if (r.Done < n)
                    log.Warn($"rollback give {n} x {item} to entity {owner.Value} returned only {r.Done}: {r.Message}");
            }
        }
        _moves.RemoveRange(mark, _moves.Count - mark);
    }

    public static int Held(EntityId owner, ItemId item) =>
        Items.Read(owner)?.Slots.Where(s => s.Item == item).Sum(s => s.Count) ?? 0;
}
