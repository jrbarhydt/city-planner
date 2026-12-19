using Kiln;

namespace CityPlanner;

/// <summary>
/// Client half of City Planner: tracks the held item, claims Tab / LT while the Planner Hammer is held, captures
/// mouse wheel zoom while the menu is open, and manages the topographic map texture and snapshots.
/// </summary>
internal sealed partial class PlannerMode(
    Logger log,
    ModConfig<PlannerClientConfig> config,
    Action<MapRequest> requestMap,
    Action<Action> onTick) : IDisposable
{
    private volatile PlannerState? _state;
    private volatile IReadOnlyList<RoadMaterial>? _materials;
    private volatile DecodedMap? _map;
    private volatile string? _scanStatus;
    private volatile bool _scanning;
    private volatile bool _configDirty;

    // Written on the main thread when a new PNG is ready, picked up and uploaded on the render thread.
    private volatile byte[]? _pendingPng;
    private bool _pendingContours;
    private UiImage? _mapImage;
    private int _renderedSeq;
    private bool _renderedContours;

    private KeyBinding? _openKey;
    private KeyListener? _wheelListener;
    private UiScreen? _menu;
    private long _openedAt;
    private int _wheelNotches;
    private int _mapSeq;

    // Diagnostics so we only log transitions.
    private bool? _gameInputLogged;
    private (uint Own, uint Server)? _heldLogged;
    private bool _menuPad;

    private uint Held => GameInput.Available && GameInput.HeldItem is { } own ? own.Value : _state?.Held ?? 0;

    private bool HoldingHammer =>
        Held is var h and not 0 &&
        (PlannerHammer.Is(h) || (_state is { PlannerHammerId: not 0 } s && h == s.PlannerHammerId));

    public void Load(string dataDir)
    {
        _openKey = KeyBindings.Register("city-planner.open", "Tab", OnOpenKey, "Planner Hammer: open the City Planner menu");
        _openKey.Enabled = false;
        PadHints.GiveDefault(log, dataDir, _openKey, "Pad:LT");
        PadHints.Start(log);

        try
        {
            _wheelListener = KeyInput.Listen(p =>
            {
                if (!p.Down || !p.Captured || _menu is not { IsOpen: true }) return false;
                if (p.VirtualKey == 0x100) Interlocked.Increment(ref _wheelNotches);
                else if (p.VirtualKey == 0x101) Interlocked.Decrement(ref _wheelNotches);
                return false;
            }, KeyListenFlags.Mouse);
        }
        catch (Exception e)
        {
            log.Info($"wheel listener unavailable ({e.GetType().Name}: {e.Message})");
        }

        LoadMenu();
    }

    public void Dispose()
    {
        _wheelListener?.Dispose();
        _wheelListener = null;
        _mapImage?.Dispose();
        _mapImage = null;
    }

    public void OnState(PlannerState state)
    {
        _state = state;
        Follow();
    }

    public void OnMaterials(MaterialList list)
    {
        _materials = list.Items;
        var s = config.Value;
        if (s.SelectedMaterial == 0 && list.Items.Count > 0)
        {
            s.SelectedMaterial = list.Items[0].MaterialId;
            _configDirty = true;
        }
        log.Info($"client received {list.Items.Count} road materials");
    }

    public void OnMapSnapshot(MapSnapshot snapshot)
    {
        if (snapshot.Seq != (uint)Volatile.Read(ref _mapSeq))
            return;

        _scanning = false;
        if (!snapshot.Ok)
        {
            _map = null;
            _scanStatus = snapshot.Message;
            log.Info($"map scan refused: {snapshot.Message}");
            return;
        }

        var decoded = new DecodedMap(snapshot);
        _map = decoded;
        _scanStatus = null;
        ResetViewToMap(decoded);

        var showContours = config.Value.ShowContours;
        _pendingContours = showContours;
        _pendingPng = TopoRenderer.RenderPng(decoded, showContours, log);
        _renderedSeq = (int)snapshot.Seq;
        _renderedContours = showContours;
    }

    public void OnNotice(Notice notice)
    {
        log.Info($"server says: {notice.Text}");
        Hud.Toast(notice.Text, (ToastKind)notice.Kind);
    }

    public void OpenFromCommand()
    {
        if (_menu is not { } menu) return;
        if (menu.IsOpen) menu.Close();
        else OpenMenu();
    }

    /// <summary>Called on render frames and server state updates so Tab / LT tracks the held hammer immediately.</summary>
    public void Follow()
    {
        var available = GameInput.Available;
        if (_gameInputLogged != available)
        {
            _gameInputLogged = available;
            log.Info(available ? "held item: read in this game (GameInput)" : $"held item: from the server ({Capabilities.Why("client.game_input")})");
        }

        var both = (GameInput.HeldItem?.Value ?? 0, _state?.Held ?? 0);
        if (_heldLogged != both)
        {
            _heldLogged = both;
            log.Info($"held: client {NameOfItem(both.Item1)}, server {NameOfItem(both.Item2)}");
        }

        var ours = HoldingHammer;
        if (_openKey is { } key && key.Enabled != ours)
        {
            key.Enabled = ours;
            log.Info($"Tab {(ours ? "taken by Planner Hammer" : "returned to game")}");
        }
    }

    private void OnOpenKey()
    {
        if (_menu is not { } menu) return;
        if (menu.IsOpen)
        {
            if (Environment.TickCount64 - Interlocked.Read(ref _openedAt) > 250)
                menu.Close();
            return;
        }
        OpenMenu();
    }

    private void OpenMenu()
    {
        if (_menu is not { } menu || menu.IsOpen) return;
        Interlocked.Exchange(ref _openedAt, Environment.TickCount64);
        Interlocked.Exchange(ref _wheelNotches, 0);
        RequestFreshMap();
        menu.Open();
    }

    private void RequestFreshMap()
    {
        var seq = (uint)Interlocked.Increment(ref _mapSeq);
        _scanning = true;
        _scanStatus = "Scanning base topography...";
        Client.Post(() => requestMap(new MapRequest(seq)));
    }

    private void RequestContourRerender()
    {
        if (_map is not { } map) return;
        var showContours = config.Value.ShowContours;
        _pendingContours = showContours;
        _pendingPng = TopoRenderer.RenderPng(map, showContours, log);
        _renderedContours = showContours;
    }

    private void SaveConfigLater()
    {
        _configDirty = true;
    }

    private static string NameOfItem(uint itemId)
    {
        if (itemId == 0) return "nothing";
        if (PlannerHammer.Is(itemId)) return "Planner Hammer";
        return Items.DisplayName(new ItemId(itemId)) ?? $"0x{itemId:x8}";
    }

    public void OnRenderFrame(RenderFrameEvent e)
    {
        Follow();
    }
}
