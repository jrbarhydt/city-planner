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
    private PlannerMode? _mode;
    private ModConfig<PlannerServerConfig>? _serverConfig;
    private ModConfig<PlannerClientConfig>? _clientConfig;

    // Server tick state.
    private readonly Dictionary<EntityId, PlannerState> _told = [];
    private readonly Dictionary<EntityId, byte[]> _learnedSent = [];
    private readonly HashSet<EntityId> _catalogSent = [];
    private readonly HashSet<EntityId> _scanning = [];
    private readonly HashSet<EntityId> _previewing = [];
    private readonly Dictionary<EntityId, object> _queuedPreview = [];
    private readonly HashSet<EntityId> _acting = [];
    private readonly Dictionary<EntityId, long> _swapHintAt = [];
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

        if (Ui.Available)
        {
            _clientConfig = Config.Register<PlannerClientConfig>(ConfigKind.Client);
            _mode = new PlannerMode(Log, _clientConfig, SendToServer, SendToServer, SendToServer, SendToServer, SendToServer, Context.Scheduler.Post);
        }

        // Register in the same order on both sides; raise the version whenever a message changes.
        _channel = Network.Channel(ChannelName, "15", maxMessageBytes: 512 * 1024)
            .Register<PlannerState>((m, _) => _mode?.OnState(m), NetDirection.ToClient)
            .Register<MaterialList>((m, _) => _mode?.OnMaterials(m), NetDirection.ToClient)
            .Register<LearnedMaterials>((m, _) => _mode?.OnLearnedMaterials(m), NetDirection.ToClient)
            .Register<MapRequest>((m, ctx) => Context.Scheduler.Post(() => _ = HandleMapRequest(ctx.Player, m)), NetDirection.ToServer)
            .Register<MapSnapshot>((m, _) => _mode?.OnMapSnapshot(m), NetDirection.ToClient)
            .Register<NetworkSnapshot>((m, _) => _mode?.OnNetworkSnapshot(m), NetDirection.ToClient)
            .Register<RoadPreviewRequest>((m, ctx) => Context.Scheduler.Post(() => _ = HandlePreviewRequest(ctx.Player, m)), NetDirection.ToServer)
            .Register<PlotPreviewRequest>((m, ctx) => Context.Scheduler.Post(() => _ = HandlePreviewRequest(ctx.Player, m)), NetDirection.ToServer)
            .Register<BlueprintPreviewRequest>((m, ctx) => Context.Scheduler.Post(() => _ = HandlePreviewRequest(ctx.Player, m)), NetDirection.ToServer)
            .Register<RoadPreviewResult>((m, _) => _mode?.OnRoadPreview(m), NetDirection.ToClient)
            .Register<RoadBuildRequest>((m, ctx) => Context.Scheduler.Post(() => _ = HandleRoadBuildRequest(ctx.Player, m)), NetDirection.ToServer)
            .Register<PlotBuildRequest>((m, ctx) => Context.Scheduler.Post(() => _ = HandlePlotBuildRequest(ctx.Player, m)), NetDirection.ToServer)
            .Register<BlueprintBuildRequest>((m, ctx) => Context.Scheduler.Post(() => _ = HandleBlueprintBuildRequest(ctx.Player, m)), NetDirection.ToServer)
            .Register<NetworkRemoveRequest>((m, ctx) => Context.Scheduler.Post(() => _ = HandleNetworkRemoveRequest(ctx.Player, m)), NetDirection.ToServer)
            .Register<RoadBuildResult>((m, _) => _mode?.OnRoadBuild(m), NetDirection.ToClient)
            .Register<RoadUndoRequest>((m, ctx) => Context.Scheduler.Post(() => _ = HandleRoadUndoRequest(ctx.Player, m)), NetDirection.ToServer)
            .Register<RoadUndoResult>((m, _) => _mode?.OnRoadUndo(m), NetDirection.ToClient)
            .Register<Notice>((m, _) => _mode?.OnNotice(m), NetDirection.ToClient);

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
            Events.On<RenderFrameEvent>(_ => _mode.Follow());
            Events.On<RenderFrameEvent>(_mode.OnRenderFrame);
        }

        Log.Info($"{Context.Info.Version} loaded (client {Client.IsClient}, data in {Context.DataDirectory})");
    }

    public override void OnUnload()
    {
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
        _acting.Remove(e.Player.Entity);
        _swapHintAt.Remove(e.Player.Entity);
        _planner?.Forget(e.Player.Entity);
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

    private void TellStates(bool refreshLearned)
    {
        foreach (var player in Players.All)
        {
            var state = new PlannerState(
                player.HeldItem.Id,
                PlannerHammer.Id,
                Creative.IsOn(player.Entity),
                _planner!.UndoCount(player.Entity));

            if (!_told.TryGetValue(player.Entity, out var had) || had != state)
                if (_channel!.SendTo(player.Entity, state)) _told[player.Entity] = state;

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

    private async Task HandleMapRequest(EntityId playerId, MapRequest request)
    {
        if (!_scanning.Add(playerId)) return;
        try
        {
            if (Players.Find(playerId) is not { } player) return;
            if (!_catalogSent.Contains(playerId))
            {
                var items = _catalog!.All;
                if (items.Count > 0 && _channel!.SendTo(playerId, new MaterialList([.. items])))
                    _catalogSent.Add(playerId);
            }
            SendLearnedIfChanged(player);

            var snapshot = await _scanner!.ScanAsync(player, request.Seq);
            _channel!.SendTo(playerId, snapshot);
            if (snapshot.Ok)
                _channel!.SendTo(playerId, _planner!.GetNetworkForPlayer(player));
        }
        catch (Exception e)
        {
            Log.Warn($"map scan failed for player {playerId.Value}: {e}");
            _channel!.SendTo(playerId, new MapSnapshot(request.Seq, false, "Could not scan the base terrain. See kiln.log.", "", 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0.5f, [], []));
        }
        finally
        {
            _scanning.Remove(playerId);
        }
    }

    private async Task HandlePreviewRequest(EntityId playerId, object request)
    {
        if (!_previewing.Add(playerId))
        {
            _queuedPreview[playerId] = request;
            return;
        }
        try
        {
            var current = request;
            while (true)
            {
                if (Players.Find(playerId) is not { } player) return;
                RoadPreviewResult result = current switch
                {
                    RoadPreviewRequest rr => await _planner!.PreviewAsync(player, rr),
                    PlotPreviewRequest pr => await _planner!.PreviewPlotsAsync(player, pr),
                    BlueprintPreviewRequest br => await _planner!.PreviewBlueprintAsync(player, br),
                    _ => new RoadPreviewResult(0, false, "Unknown preview request.", false, 0, 0, 0, 0, 0, 0, 0f, 0f, false, false, "", []),
                };
                _channel!.SendTo(playerId, result);

                if (_queuedPreview.Remove(playerId, out var next))
                    current = next;
                else
                    break;
            }
        }
        catch (Exception e)
        {
            var seq = request switch { RoadPreviewRequest rr => rr.Seq, PlotPreviewRequest pr => pr.Seq, BlueprintPreviewRequest br => br.Seq, _ => 0u };
            Log.Warn($"preview failed for player {playerId.Value}: {e}");
            _channel!.SendTo(playerId, new RoadPreviewResult(seq, false, "Preview failed. See kiln.log.", false, 0, 0, 0, 0, 0, 0, 0f, 0f, false, false, "", []));
        }
        finally
        {
            _previewing.Remove(playerId);
            _queuedPreview.Remove(playerId);
        }
    }

    private async Task HandleRoadBuildRequest(EntityId playerId, RoadBuildRequest request)
    {
        if (!_acting.Add(playerId))
        {
            _channel!.SendTo(playerId, new RoadBuildResult(request.Seq, false, "Another build or undo is still finishing.", 0, 0, 0, _planner!.UndoCount(playerId)));
            return;
        }
        try
        {
            if (Players.Find(playerId) is not { } player) return;
            var result = await _planner!.BuildAsync(player, request);
            _channel!.SendTo(playerId, result);
        }
        catch (Exception e)
        {
            Log.Warn($"road build failed for player {playerId.Value}: {e}");
            _channel!.SendTo(playerId, new RoadBuildResult(request.Seq, false, "Build failed. See kiln.log.", 0, 0, 0, _planner!.UndoCount(playerId)));
        }
        finally
        {
            _acting.Remove(playerId);
        }
    }

    private async Task HandlePlotBuildRequest(EntityId playerId, PlotBuildRequest request)
    {
        if (!_acting.Add(playerId))
        {
            _channel!.SendTo(playerId, new RoadBuildResult(request.Seq, false, "Another build or undo is still finishing.", 0, 0, 0, _planner!.UndoCount(playerId)));
            return;
        }
        try
        {
            if (Players.Find(playerId) is not { } player) return;
            var result = await _planner!.BuildPlotsAsync(player, request);
            _channel!.SendTo(playerId, result);
        }
        catch (Exception e)
        {
            Log.Warn($"plot build failed for player {playerId.Value}: {e}");
            _channel!.SendTo(playerId, new RoadBuildResult(request.Seq, false, "Plot build failed. See kiln.log.", 0, 0, 0, _planner!.UndoCount(playerId)));
        }
        finally
        {
            _acting.Remove(playerId);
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
            if (Players.Find(playerId) is not { } player) return;
            var result = await _planner!.BuildBlueprintAsync(player, request);
            _channel!.SendTo(playerId, result);
            if (result.Ok)
                _channel!.SendTo(playerId, _planner!.GetNetworkForPlayer(player));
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

    private async Task HandleNetworkRemoveRequest(EntityId playerId, NetworkRemoveRequest request)
    {
        if (!_acting.Add(playerId))
        {
            _channel!.SendTo(playerId, new RoadBuildResult(request.Seq, false, "Another build or undo is still finishing.", 0, 0, 0, _planner!.UndoCount(playerId)));
            return;
        }
        try
        {
            if (Players.Find(playerId) is not { } player) return;
            var result = await _planner!.RemoveNetworkItemAsync(player, request);
            _channel!.SendTo(playerId, result);
            if (result.Ok)
                _channel!.SendTo(playerId, _planner!.GetNetworkForPlayer(player));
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

    private async Task HandleRoadUndoRequest(EntityId playerId, RoadUndoRequest request)
    {
        if (!_acting.Add(playerId))
        {
            _channel!.SendTo(playerId, new RoadUndoResult(request.Seq, false, "Another road build or undo is still finishing.", _planner!.UndoCount(playerId)));
            return;
        }
        try
        {
            if (Players.Find(playerId) is not { } player) return;
            var result = await _planner!.UndoAsync(player, request);
            _channel!.SendTo(playerId, result);
            if (result.Ok)
                _channel!.SendTo(playerId, _planner!.GetNetworkForPlayer(player));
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
    }
}
