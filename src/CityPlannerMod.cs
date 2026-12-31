using Kiln;

namespace CityPlanner;

/// <summary>
/// City Planner: craft the Planner Hammer at the Workbench, hold it inside a Flame Altar base, and press Tab (LT on a
/// controller) to open a top-down topographic map of your base and build roads.
/// </summary>
public sealed class CityPlannerMod : Mod
{
    private const string ChannelName = "city-planner:main";
    private const ulong StateEverySteps = 6;

    private NetChannel? _channel;
    private MaterialCatalog? _catalog;
    private RoadRecipes? _recipes;
    private BaseScanner? _scanner;
    private PlannerRegistry? _registry;
    private RoadPlanner? _planner;
    private PlanKeeper? _plans;
    private PlannerMode? _mode;
    private ModConfig<PlannerServerConfig>? _serverConfig;
    private ModConfig<PlannerClientConfig>? _clientConfig;

    // Server tick state.
    private readonly Dictionary<EntityId, PlannerState> _told = [];
    private readonly Dictionary<EntityId, byte[]> _learnedSent = [];
    private readonly HashSet<EntityId> _catalogSent = [];
    private readonly HashSet<EntityId> _scanning = [];
    private readonly HashSet<EntityId> _previewing = [];
    private readonly Dictionary<EntityId, BlueprintPreviewRequest> _queuedPreview = [];
    private readonly HashSet<EntityId> _previewingTerrain = [];
    private readonly Dictionary<EntityId, TerrainRequest> _queuedTerrain = [];
    private readonly HashSet<EntityId> _acting = [];
    private readonly Dictionary<EntityId, long> _swapHintAt = [];
    private readonly HashSet<EntityId> _pinned = []; // the shopping list stays on their screen without the hammer
    private const long SwapHintCooldownMs = 4_000;

    private static bool RunsWorld => !(Client.Available && Client.IsRemote) && World.Available;

    public override void OnLoad()
    {
        PlannerHammer.Define(Log);
        _catalog = new MaterialCatalog(Log);
        _recipes = new RoadRecipes(_catalog, Log);
        _scanner = new BaseScanner(_catalog, Context.Scheduler, Log);
        _registry = new PlannerRegistry(Log);
        _serverConfig = Config.Register<PlannerServerConfig>(ConfigKind.Server);
        _planner = new RoadPlanner(_catalog, _recipes, _registry, () => _serverConfig.Value, Context.Scheduler, Log);
        _plans = new PlanKeeper(_planner, _recipes, _registry, Log);

        if (Ui.Available)
        {
            _clientConfig = Config.Register<PlannerClientConfig>(ConfigKind.Client);
            _mode = new PlannerMode(Log, _clientConfig, SendToServer, SendToServer, SendToServer, SendToServer, SendToServer, SendToServer, SendToServer, SendToServer, SendToServer, Context.Scheduler.Post);
        }

        // Register in the same order on both sides; raise the version whenever a message changes.
        _channel = Network.Channel(ChannelName, "38", maxMessageBytes: 512 * 1024)
            .Register<PlannerState>((m, _) => _mode?.OnState(m), NetDirection.ToClient)
            .Register<MaterialList>((m, _) => _mode?.OnMaterials(m), NetDirection.ToClient)
            .Register<LearnedMaterials>((m, _) => _mode?.OnLearnedMaterials(m), NetDirection.ToClient)
            .Register<MapRequest>((m, ctx) => Context.Scheduler.Post(() => _ = HandleMapRequest(ctx.Player, m)), NetDirection.ToServer)
            .Register<MapSnapshot>((m, _) => _mode?.OnMapSnapshot(m), NetDirection.ToClient)
            .Register<NetworkSnapshot>((m, _) => _mode?.OnNetworkSnapshot(m), NetDirection.ToClient)
            .Register<BlueprintPreviewRequest>((m, ctx) => Context.Scheduler.Post(() => _ = HandlePreviewRequest(ctx.Player, m)), NetDirection.ToServer)
            .Register<RoadPreviewResult>((m, _) => _mode?.OnRoadPreview(m), NetDirection.ToClient)
            .Register<BlueprintBuildRequest>((m, ctx) => Context.Scheduler.Post(() => _ = HandleBlueprintBuildRequest(ctx.Player, m)), NetDirection.ToServer)
            .Register<NetworkRemoveRequest>((m, ctx) => Context.Scheduler.Post(() => _ = HandleNetworkRemoveRequest(ctx.Player, m)), NetDirection.ToServer)
            .Register<RoadBuildResult>((m, _) => _mode?.OnRoadBuild(m), NetDirection.ToClient)
            .Register<RoadUndoRequest>((m, ctx) => Context.Scheduler.Post(() => _ = HandleRoadUndoRequest(ctx.Player, m)), NetDirection.ToServer)
            .Register<RoadUndoResult>((m, _) => _mode?.OnRoadUndo(m), NetDirection.ToClient)
            .Register<Notice>((m, _) => _mode?.OnNotice(m), NetDirection.ToClient)
            .Register<KeptPlanResult>((m, _) => _mode?.OnKeptPlan(m), NetDirection.ToClient)
            .Register<ShoppingList>((m, _) => _mode?.OnShoppingList(m), NetDirection.ToClient)
            .Register<ShoppingPin>((m, ctx) => Context.Scheduler.Post(() => Pin(ctx.Player, m.Pinned)), NetDirection.ToServer)
            .Register<NetworkLockRequest>((m, ctx) => Context.Scheduler.Post(() => HandleNetworkLockRequest(ctx.Player, m)), NetDirection.ToServer)
            .Register<NetworkRenameRequest>((m, ctx) => Context.Scheduler.Post(() => HandleNetworkRenameRequest(ctx.Player, m)), NetDirection.ToServer)
            .Register<TerrainRequest>((m, ctx) => Context.Scheduler.Post(() => _ = m.Build ? HandleTerrainBuild(ctx.Player, m) : HandleTerrainPreview(ctx.Player, m)), NetDirection.ToServer);

        Commands.Register("cityplanner", ctx =>
        {
            if (_mode is null) { ctx.Fail("Run /cityplanner in the game client."); return; }
            Client.Post(() => _mode.OpenFromCommand());
        }, CommandPermission.Everyone, usage: "", description: "opens or closes the City Planner topographic map");

        Context.Tick.Post += (in TickInfo tick) =>
        {
            if (!RunsWorld) return;
            if (tick.Step % StateEverySteps == 0) TellStates(tick.Step % (StateEverySteps * 50) == 0);
        };

        if (_mode is not null)
        {
            _mode.Load(Context.DataDirectory);
            if (Context.Files.Exists(PlannerMode.ReviewFile)) _mode.LoadReview(System.Text.Encoding.UTF8.GetString(Context.Files.ReadAllBytes(PlannerMode.ReviewFile)));
            Events.On<RenderFrameEvent>(_ => _mode.Follow());
            Events.On<RenderFrameEvent>(_mode.OnRenderFrame);
            Events.On<RenderFrameEvent>(_mode.DrawUnderShoppingList);
            Ui.Frame += _mode.DrawShoppingPanel;
        }

        Log.Info($"{Context.Info.Version} loaded (client {Client.IsClient}, data in {Context.DataDirectory})");
    }

    public override void OnUnload()
    {
        if (_mode is not null) Ui.Frame -= _mode.DrawShoppingPanel;
        _mode?.Dispose();
        _mode = null;
    }

    [Subscribe]
    private void OnPlayerLeft(PlayerLeftEvent e)
    {
        _told.Remove(e.Player.Entity);
        _learnedSent.Remove(e.Player.Entity);
        _catalogSent.Remove(e.Player.Entity);
        _scanning.Remove(e.Player.Entity);
        _previewing.Remove(e.Player.Entity);
        _queuedPreview.Remove(e.Player.Entity);
        _previewingTerrain.Remove(e.Player.Entity);
        _queuedTerrain.Remove(e.Player.Entity);
        _acting.Remove(e.Player.Entity);
        _swapHintAt.Remove(e.Player.Entity);
        _pinned.Remove(e.Player.Entity);
        _planner?.Forget(e.Player.Entity);
        _plans?.Forget(e.Player.Entity);
        _recipes?.Forget(e.Player.Entity);
    }

    /// <summary>
    /// Stops Enshrouded's native Construction Hammer building mode from overwriting the Planner Hammer in a hotbar slot
    /// with a vanilla blueprint (e.g. Foundation), which otherwise permanently turns the Planner Hammer back into a
    /// regular Construction Hammer on exit/reload. CreateBuildingItemAction layout: version (0..3), selectedIndex (4), itemId (8..11).
    /// </summary>
    [Subscribe]
    private void OnClientAction(PlayerClientActionEvent e)
    {
        if (!RunsWorld || e.Name != "createBuildingItemAction" || e.Payload.Length < 12) return;
        int index = e.Payload[4];
        uint requested = BitConverter.ToUInt32(e.Payload, 8);
        if (PlannerHammer.Is(requested)) return;

        var entry = BarEntry(e.Player, index);
        var targetsHammer = entry is { IsEmpty: false }
            ? PlannerHammer.Is(entry.Item.Value)
            : PlannerHammer.Is(e.Player.HeldItem.Id);
        if (!targetsHammer) return;

        var requestedName = Items.DisplayName(new ItemId(requested)) ?? $"0x{requested:x8}";
        if (!e.CanCancel)
        {
            Log.Warn($"player {e.Player.Entity.Value}: could not cancel createBuildingItemAction on Planner Hammer " +
                     $"(bar {index}, requested {requestedName} 0x{requested:x8})");
            return;
        }
        Log.Info($"player {e.Player.Entity.Value}: blocked createBuildingItemAction on Planner Hammer " +
                 $"(bar {index}, requested {requestedName} 0x{requested:x8})");
        e.Cancel();

        var now = Environment.TickCount64;
        if (!_swapHintAt.TryGetValue(e.Player.Entity, out var last) || now - last >= SwapHintCooldownMs)
        {
            _swapHintAt[e.Player.Entity] = now;
            _channel?.SendTo(e.Player.Entity, new Notice("Planner Hammer: use Tab / LT to open City Planner (change key in Kiln > Keys).", (byte)ToastKind.Info));
        }
    }

    private static InventorySlot? BarEntry(Player player, int hotbar)
    {
        if (hotbar < 0) return null;
        if (!World.TryRead<Ecs.SlotSelection>(player.Entity, "SlotSelection", out var s)) return null;
        uint b0 = s.actionbarEntityIds[0].id;
        uint b1 = s.actionbarEntityIds[1].id;
        var slots = Items.Read(player.Entity)?.Slots ?? [];
        var page0 = slots.Where(x => x.Slot.Inventory.Value == b0 && b0 != 0).OrderBy(x => x.Slot.Index).ToList();
        var page1 = slots.Where(x => x.Slot.Inventory.Value == b1 && b1 != 0).OrderBy(x => x.Slot.Index).ToList();
        if (page0.Count == 0) return null;
        return hotbar < page0.Count ? page0[hotbar] : hotbar - page0.Count < page1.Count ? page1[hotbar - page0.Count] : null;
    }

    // ---- Server tick ----

    private void Pin(EntityId player, bool pinned)
    {
        if (pinned && Players.Find(player) is not null) _pinned.Add(player);
        else _pinned.Remove(player);
        Log.Info($"player {player.Value}: shopping list {(pinned ? "pinned" : "only with the hammer in hand")}");
    }

    private void TellStates(bool refreshLearned)
    {
        foreach (var player in Players.All)
        {
            var state = new PlannerState(
                player.HeldItem.Id,
                PlannerHammer.Id,
                Creative.IsOn(player.Entity),
                _planner!.UndoCount(player.Entity),
                _pinned.Contains(player.Entity));

            if (!_told.TryGetValue(player.Entity, out var had) || had != state)
                if (_channel!.SendTo(player.Entity, state)) _told[player.Entity] = state;

            var inHand = PlannerHammer.Is(state.Held);
            if (!state.Creative && (inHand || state.Pinned))
                _plans!.Follow(player, list => _channel!.SendTo(player.Entity, list), inHand);

            if (!_catalogSent.Contains(player.Entity))
            {
                var items = _catalog!.All;
                if (items.Count > 0 && _channel!.SendTo(player.Entity, new MaterialList([.. items])))
                    _catalogSent.Add(player.Entity);
            }

            if (refreshLearned || !_learnedSent.ContainsKey(player.Entity))
                SendLearnedIfChanged(player);
        }
    }

    private void SendLearnedIfChanged(Player player)
    {
        var learned = _recipes!.LearnedMaterialIds(player);
        var arr = learned.ToArray();
        if (_learnedSent.TryGetValue(player.Entity, out var had) && had.AsSpan().SequenceEqual(arr))
            return;
        if (_channel!.SendTo(player.Entity, new LearnedMaterials(learned)))
            _learnedSent[player.Entity] = arr;
    }

    private const string NotFound = "The server doesn't see you in the world yet. Try again in a moment.";

    private static MapSnapshot NoMap(uint seq, string why) => new(seq, false, why, "", 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0.5f, [], []);

    private void SendBuiltItems(Player player)
    {
        foreach (var part in NetworkSnapshot.InParts(_planner!.GetNetworkForPlayer(player))) _channel!.SendTo(player.Entity, part);
    }

    private async Task HandleMapRequest(EntityId playerId, MapRequest request)
    {
        if (!_scanning.Add(playerId)) return;
        try
        {
            if (Players.Find(playerId) is not { } player)
            {
                _channel!.SendTo(playerId, NoMap(request.Seq, NotFound));
                return;
            }
            if (!_catalogSent.Contains(playerId))
            {
                var items = _catalog!.All;
                if (items.Count > 0 && _channel!.SendTo(playerId, new MaterialList([.. items])))
                    _catalogSent.Add(playerId);
            }
            SendLearnedIfChanged(player);

            var snapshot = await _scanner!.ScanAsync(player, request.Seq);
            if (snapshot.Ok)
            {
                // The plan is drawn without what is built of it, so that comes first.
                SendBuiltItems(player);
                if (_plans!.For(player, request.Seq) is { } plan) _channel!.SendTo(playerId, plan);
            }
            _channel!.SendTo(playerId, snapshot);
        }
        catch (Exception e)
        {
            Log.Warn($"map scan failed for player {playerId.Value}: {e}");
            _channel!.SendTo(playerId, NoMap(request.Seq, "Could not scan the base terrain. See kiln.log."));
        }
        finally
        {
            _scanning.Remove(playerId);
        }
    }

    private async Task HandlePreviewRequest(EntityId playerId, BlueprintPreviewRequest request)
    {
        if (!_previewing.Add(playerId))
        {
            _queuedPreview[playerId] = request;
            return;
        }
        var current = request;
        try
        {
            while (true)
            {
                if (Players.Find(playerId) is not { } player) return;
                var built = _plans!.BuiltCount(playerId);
                if (current.Chains.Count + current.Plots.Count == 0)
                {
                    _plans.Keep(player, current, [], built);
                }
                else
                {
                    var (result, needs) = await _planner!.PreviewBlueprintAsync(player, current);
                    _channel!.SendTo(playerId, result);
                    _plans.Keep(player, current, needs, built);
                }

                if (_queuedPreview.Remove(playerId, out var next))
                    current = next;
                else
                    break;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"preview failed for player {playerId.Value}: {e}");
            _channel!.SendTo(playerId, new RoadPreviewResult(current.Seq, false, "Preview failed. See kiln.log.", false, 0, 0, 0, 0, 0, 0, 0f, 0f, false, false, "", []));
        }
        finally
        {
            _previewing.Remove(playerId);
            _queuedPreview.Remove(playerId);
        }
    }

    private async Task HandleBlueprintBuildRequest(EntityId playerId, BlueprintBuildRequest request)
    {
        if (!_acting.Add(playerId))
        {
            _channel!.SendTo(playerId, new RoadBuildResult(request.Seq, false, "Another build or undo is still finishing.", 0, 0, 0, _planner!.UndoCount(playerId)));
            return;
        }
        try
        {
            if (Players.Find(playerId) is not { } player)
            {
                _channel!.SendTo(playerId, new RoadBuildResult(request.Seq, false, NotFound, 0, 0, 0, 0));
                return;
            }
            var result = await _planner!.BuildBlueprintAsync(player, request);
            if (result.Ok)
            {
                // The player may have closed the planner, and then doesn't ask what the rest takes.
                var rest = result.Rest is { } left ? new BlueprintPreviewRequest(request.Seq, [.. left.Chains.Select(c => c.Clone())], [.. left.Plots.Select(p => p.Clone())]) : null;
                var needs = rest is null ? [] : await NeedsOf(player, rest);
                _plans!.Built(player);
                if (rest is not null) _plans.Keep(player, rest, needs, _plans.BuiltCount(playerId));
                SendBuiltItems(player);
            }
            _channel!.SendTo(playerId, result);
        }
        catch (Exception e)
        {
            Log.Warn($"blueprint build failed for player {playerId.Value}: {e}");
            _channel!.SendTo(playerId, new RoadBuildResult(request.Seq, false, "Build failed. See kiln.log.", 0, 0, 0, _planner!.UndoCount(playerId)));
        }
        finally
        {
            _acting.Remove(playerId);
        }
    }

    private async Task HandleTerrainPreview(EntityId playerId, TerrainRequest request)
    {
        if (!_previewingTerrain.Add(playerId))
        {
            _queuedTerrain[playerId] = request;
            return;
        }
        var current = request;
        try
        {
            while (Players.Find(playerId) is { } player)
            {
                var built = _plans!.BuiltCount(playerId, ground: true);
                if (current.IsNothing)
                {
                    _plans.KeepGround(player, current, [], built);
                }
                else
                {
                    var (result, needs) = await _planner!.PreviewTerrainAsync(player, current);
                    _channel!.SendTo(playerId, result);
                    _plans.KeepGround(player, current, needs, built);
                }
                if (!_queuedTerrain.Remove(playerId, out var next)) break;
                current = next;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"terrain preview failed for player {playerId.Value}: {e}");
            _channel!.SendTo(playerId, new RoadPreviewResult(current.Seq, false, "Preview failed. See kiln.log.", false, 0, 0, 0, 0, 0, 0, 0f, 0f, false, false, "", []));
        }
        finally
        {
            _previewingTerrain.Remove(playerId);
            _queuedTerrain.Remove(playerId);
        }
    }

    private async Task HandleTerrainBuild(EntityId playerId, TerrainRequest request)
    {
        if (!_acting.Add(playerId))
        {
            _channel!.SendTo(playerId, new RoadBuildResult(request.Seq, false, "Another build or undo is still finishing.", 0, 0, 0, _planner!.UndoCount(playerId)));
            return;
        }
        try
        {
            if (Players.Find(playerId) is not { } player)
            {
                _channel!.SendTo(playerId, new RoadBuildResult(request.Seq, false, NotFound, 0, 0, 0, 0));
                return;
            }
            var result = await _planner!.BuildTerrainAsync(player, request);
            if (result.Ok) _plans!.Built(player, ground: true);
            _channel!.SendTo(playerId, result);
        }
        catch (Exception e)
        {
            Log.Warn($"terrain build failed for player {playerId.Value}: {e}");
            _channel!.SendTo(playerId, new RoadBuildResult(request.Seq, false, "Build failed. See kiln.log.", 0, 0, 0, _planner!.UndoCount(playerId)));
        }
        finally
        {
            _acting.Remove(playerId);
        }
    }

    private async Task<List<(uint Item, int Count)>> NeedsOf(Player player, BlueprintPreviewRequest plan)
    {
        try
        {
            return (await _planner!.PreviewBlueprintAsync(player, plan)).Needs;
        }
        catch (Exception e)
        {
            Log.Warn($"player {player.Entity.Value}: what the rest of the plan takes couldn't be worked out: {e}");
            return [];
        }
    }

    private async Task HandleNetworkRemoveRequest(EntityId playerId, NetworkRemoveRequest request)
    {
        if (!_acting.Add(playerId))
        {
            _channel!.SendTo(playerId, new RoadBuildResult(request.Seq, false, "Another build or undo is still finishing.", 0, 0, 0, _planner!.UndoCount(playerId)));
            return;
        }
        try
        {
            if (Players.Find(playerId) is not { } player)
            {
                _channel!.SendTo(playerId, new RoadBuildResult(request.Seq, false, NotFound, 0, 0, 0, 0));
                return;
            }
            var result = await _planner!.RemoveNetworkItemAsync(player, request);
            _channel!.SendTo(playerId, result);
            if (result.Ok)
                SendBuiltItems(player);
        }
        catch (Exception e)
        {
            Log.Warn($"network remove failed for player {playerId.Value}: {e}");
            _channel!.SendTo(playerId, new RoadBuildResult(request.Seq, false, "Remove failed. See kiln.log.", 0, 0, 0, _planner!.UndoCount(playerId)));
        }
        finally
        {
            _acting.Remove(playerId);
        }
    }

    private void HandleNetworkLockRequest(EntityId playerId, NetworkLockRequest request)
    {
        if (Players.Find(playerId) is not { } player) return;
        // A build that is under way may be replacing it.
        var refusal = _acting.Contains(playerId) ? "Another build or undo is still finishing." : _planner!.LockNetworkItem(player, request);
        if (refusal is not null) _channel!.SendTo(playerId, new Notice(refusal, 2));
        SendBuiltItems(player);
    }

    private void HandleNetworkRenameRequest(EntityId playerId, NetworkRenameRequest request)
    {
        if (Players.Find(playerId) is not { } player) return;
        // A build that is under way may be replacing it, and would bring the old name back.
        var refusal = _acting.Contains(playerId) ? "Another build or undo is still finishing." : _planner!.RenameNetworkItem(player, request);
        if (refusal is not null) _channel!.SendTo(playerId, new Notice(refusal, 2));
        SendBuiltItems(player);
    }

    private async Task HandleRoadUndoRequest(EntityId playerId, RoadUndoRequest request)
    {
        if (!_acting.Add(playerId))
        {
            _channel!.SendTo(playerId, new RoadUndoResult(request.Seq, false, "Another road build or undo is still finishing.", _planner!.UndoCount(playerId)));
            return;
        }
        try
        {
            if (Players.Find(playerId) is not { } player)
            {
                _channel!.SendTo(playerId, new RoadUndoResult(request.Seq, false, NotFound, 0));
                return;
            }
            var result = await _planner!.UndoAsync(player, request);
            if (result.Elsewhere is { } plan)
                _plans!.Restore(player, plan);
            if (result.Ok)
                SendBuiltItems(player);
            _channel!.SendTo(playerId, result);
        }
        catch (Exception e)
        {
            Log.Warn($"road undo failed for player {playerId.Value}: {e}");
            _channel!.SendTo(playerId, new RoadUndoResult(request.Seq, false, "Road undo failed. See kiln.log.", _planner!.UndoCount(playerId)));
        }
        finally
        {
            _acting.Remove(playerId);
        }
    }

    // ---- Client ----

    private void SendToServer<T>(T message) where T : INetMessage<T>
    {
        if (_channel!.SendToServer(message)) return;
        Log.Info($"not sent ({typeof(T).Name}): server channel unavailable");
        _mode?.OnNotSent();
    }
}
