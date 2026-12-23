using System.Numerics;
using Kiln;

namespace CityPlanner;

/// <summary>
/// Client half of City Planner: tracks the held item, claims Tab / LT while the Planner Hammer is held, captures
/// mouse wheel zoom and WASD panning while the menu is open, and manages topographic map textures, road plans, builds,
/// and session undo.
/// </summary>
internal sealed partial class PlannerMode(
    Logger log,
    ModConfig<PlannerClientConfig> config,
    Action<MapRequest> requestMap,
    Action<BlueprintPreviewRequest> requestPreview,
    Action<BlueprintBuildRequest> requestBuild,
    Action<NetworkRemoveRequest> requestNetworkRemove,
    Action<RoadUndoRequest> requestUndo,
    Action<Action> onTick) : IDisposable
{
    private const int PanBitW = 1 << 0;
    private const int PanBitS = 1 << 1;
    private const int PanBitA = 1 << 2;
    private const int PanBitD = 1 << 3;

    private volatile PlannerState? _state;
    private volatile IReadOnlyList<RoadMaterial>? _materials;
    private volatile HashSet<byte>? _learnedMaterials;
    private volatile DecodedMap? _map;
    private volatile string? _scanStatus;
    private volatile bool _scanning;
    private volatile bool _configDirty;

    // Cached base topographic RGBA pixels for the current (map, contours) so road footprint updates composite fast.
    private byte[]? _basePixels;
    private volatile byte[]? _pendingPng;
    private UiImage? _mapImage;
    private readonly PlannerIcons _icons = new();
    private readonly BirdsEyeCamera _cam3D = new(log);
    private sealed record CellCoord(int X, int Z);
    private volatile BirdsEyeCamera.BlueprintQuad3D[] _blueprintQuads3D = [];
    private volatile SurfaceResourceKind[]? _resourceClassLookup;
    private volatile CellCoord? _cursor3D;
    private volatile bool _cursor3DCardinal;
    private CameraVisualSnapshot? _active3DView;
    private Vector2 _viewOrigin3D;
    private Vector2 _viewSize3D;
    private bool _orbiting3D;
    private Vector2 _orbitLastPointer;
    private readonly Queue<(UiImage Image, ulong FreeAtFrame)> _retiredImages = [];
    private bool _renderedContours;

    private enum PlannerTool : byte { Roads = 0, Canals = 1, Bridges = 2, Plots = 3 }
    private enum SelectedPlanKind : byte { None = 0, Chain = 1, Plot = 2, BuiltNetwork = 3 }

    // Unified multi-style blueprint plan state (mutated on the render thread inside DrawMenu).
    private PlannerTool _tool = PlannerTool.Roads;
    private readonly List<PlannedChain> _chains = [];
    private PlannedChain? _activeChain;
    private RoadPoint? _pendingBend;
    private RoadGeometry.MultiFootprint _footprint;
    private readonly List<PlannedPlot> _plots = [];
    private readonly List<RoadPoint> _activePlotPoints = [];
    private PlotGeometry.PlotFootprint _plotFootprint;
    private Dictionary<(int X, int Z), RoadCell>? _combinedOverlay;
    private SelectedPlanKind _selPlanKind;
    private int _selPlanIdx = -1;
    private long _selNetworkEntryId;
    private long _hoverNetworkEntryId;
    private SelectedPlanKind _hoverPlanEdgeKind;
    private int _hoverPlanEdgeIdx = -1;
    private long _loadedUntouchedEntryId;
    private bool _styleEditedSinceSelect;
    private volatile bool _autoBuildAfterPreview;
    private volatile bool _triggerBuildOnNextFrame;
    private volatile List<BuiltNetworkItem> _networkItems = [];
    private volatile RoadPreviewResult? _preview;
    private volatile bool _previewLoading;
    private int _previewSeq;
    private long _previewDueMs;

    // Build / undo state.
    private volatile bool _building;
    private volatile int _undoCount;
    private volatile string? _actionFeedback;
    private volatile bool _actionFeedbackError;
    private long _actionFeedbackUntilMs;
    private int _buildSeq;
    private volatile bool _clearPlanOnNextFrame;

    private KeyBinding? _openKey;
    private KeyListener? _inputListener;
    private UiScreen? _menu;
    private long _openedAt;
    private int _wheelNotches;
    private int _panKeys;
    private volatile bool _deleteKeyPressed;
    private volatile bool _buildKeyPressed;
    private volatile bool _arrowFocus; // the arrow keys moved the button focus: Space presses that button instead of building
    private int _mapSeq;
    private volatile bool _awaitingOpenScan; // until the scan asked for on opening answers, _map may be another base's

    // Diagnostics so we only log transitions.
    private bool? _gameInputLogged;
    private (uint Own, uint Server)? _heldLogged;
    private bool _menuPad;

    private uint Held => GameInput.Available && GameInput.HeldItem is { } own ? own.Value : _state?.Held ?? 0;

    private bool HoldingHammer =>
        Held is var h and not 0 &&
        (PlannerHammer.Is(h) || (_state is { PlannerHammerId: not 0 } s && h == s.PlannerHammerId));

    private static bool InPlay =>
        !Ui.Screens.Available || Ui.Screens.Current is { InGame: true, Hud: HudScreen.InGame or HudScreen.NoUi };

    private bool Is3DViewActive(PlannerClientConfig s) =>
        _tab == PlannerTab.Map && s.View3D && BirdsEyeCamera.Available;

    public void Load(string dataDir)
    {
        _openKey = KeyBindings.Register("city-planner.open", "Tab", OnOpenKey, "Planner Hammer: open the City Planner menu");
        _openKey.Enabled = false;
        PadHints.GiveDefault(log, dataDir, _openKey, "Pad:LT");
        PadHints.Start(log);
        _ = Content.LoadVoxelMaterialsAsync();

        try
        {
            _inputListener = KeyInput.Listen(p =>
            {
                // Always clear pan key bits on key release so focus/close changes never leave a key stuck.
                var panBit = p.VirtualKey switch
                {
                    0x57 => PanBitW, // W
                    0x53 => PanBitS, // S
                    0x41 => PanBitA, // A
                    0x44 => PanBitD, // D
                    _ => 0,
                };
                if (panBit != 0)
                {
                    if (!p.Down)
                        Interlocked.And(ref _panKeys, ~panBit);
                    else if (p.Captured && !p.TextInput && _menu is { IsOpen: true })
                        Interlocked.Or(ref _panKeys, panBit);
                    return false;
                }

                if (!p.Down || !p.Captured || _menu is not { IsOpen: true }) return false;
                if (p.VirtualKey == 0x2E && !p.Repeat && !p.TextInput)
                {
                    _deleteKeyPressed = true;
                    return false;
                }
                if (p.VirtualKey == 0x20 && !p.Repeat && !p.TextInput)
                {
                    _buildKeyPressed = true;
                    return false;
                }
                if (p.VirtualKey is >= 0x25 and <= 0x28 && !p.TextInput)
                {
                    _arrowFocus = true;
                    return false;
                }
                if (p.VirtualKey == 0x100) Interlocked.Increment(ref _wheelNotches);
                else if (p.VirtualKey == 0x101) Interlocked.Decrement(ref _wheelNotches);
                return false;
            }, KeyListenFlags.Mouse);
        }
        catch (Exception e)
        {
            log.Info($"input listener unavailable ({e.GetType().Name}: {e.Message})");
        }

        LoadMenu();
        if (Ui.Screens.Available)
            Ui.Screens.Changed += (_, _) => Follow();
    }

    public void Dispose()
    {
        _cam3D.Dispose();
        _inputListener?.Dispose();
        _inputListener = null;
        _mapImage?.Dispose();
        _mapImage = null;
        _icons.Dispose();
        while (_retiredImages.Count > 0)
            _retiredImages.Dequeue().Image.Dispose();
    }

    public void OnState(PlannerState state)
    {
        var creativeChanged = _state is { } prev && prev.Creative != state.Creative;
        _state = state;
        _undoCount = state.UndoCount;
        Follow();
        if (creativeChanged)
        {
            EnsureSelectedMaterialAllowed();
            if (HasAnyActivePlan())
                SchedulePreview(immediate: true);
        }
    }

    public void OnMaterials(MaterialList list)
    {
        _materials = list.Items;
        EnsureSelectedMaterialAllowed();
        log.Info($"client received {list.Items.Count} road materials");
    }

    public void OnLearnedMaterials(LearnedMaterials learned)
    {
        _learnedMaterials = [.. learned.MaterialIds];
        EnsureSelectedMaterialAllowed();
        log.Info($"client received {learned.MaterialIds.Count} learned road materials");
    }

    private bool IsMaterialAllowed(byte materialId)
    {
        if (_state?.Creative == true) return true;
        return _learnedMaterials is not { } learned || learned.Contains(materialId);
    }

    private void EnsureSelectedMaterialAllowed()
    {
        var all = _materials;
        if (all is null || all.Count == 0) return;
        var s = config.Value;
        var changed = false;

        if (s.SelectedMaterial == 0 || !IsMaterialAllowed((byte)s.SelectedMaterial))
        {
            foreach (var m in all)
            {
                if (!IsMaterialAllowed(m.MaterialId)) continue;
                s.SelectedMaterial = m.MaterialId;
                changed = true;
                break;
            }
        }

        // In Survival mode, reset any unlearned box material back to 0 (matches primary road material).
        if (s.CurrentBoxes.Count > 0)
        {
            var profile = RoadProfile.FromConfig(s);
            var boxChanged = false;
            var primaryIdx = profile.PrimaryRoadIndex();
            for (var i = 0; i < profile.Boxes.Count; i++)
            {
                var b = profile.Boxes[i];
                if (!b.IsFluidOrAir && b.MaterialId != 0 && !IsMaterialAllowed(b.MaterialId))
                {
                    var replacement = i == primaryIdx ? (byte)Math.Clamp(s.SelectedMaterial, 0, 255) : (byte)0;
                    profile.Boxes[i] = b with { MaterialId = replacement };
                    boxChanged = true;
                }
            }
            if (boxChanged)
            {
                profile.SaveToConfig(s);
                changed = true;
            }
        }

        // Seed default Venetian Quay canal preset with waterproof stone materials on first load, or sanitize Survival unlocks.
        if (s.CurrentCanalBoxes.Count == 0)
        {
            var defaultSpec = RoadPreset.CanalBuiltInSpecs.Length > 1 ? RoadPreset.CanalBuiltInSpecs[1] : RoadPreset.CanalBuiltInSpecs[0];
            var canalBoxes = RoadPreset.ResolveBuiltIn(defaultSpec, all, IsMaterialAllowed, (byte)Math.Clamp(s.SelectedMaterial, 0, 255));
            var canalProfile = new RoadProfile((byte)Math.Clamp(s.SelectedMaterial, 0, 255), canalBoxes, levelElevation: true, sealEnds: s.SealCanalEnds);
            canalProfile.SaveToConfig(s);
            s.ActiveCanalPreset = defaultSpec.Name;
            changed = true;
        }
        else
        {
            var canalProfile = RoadProfile.CanalFromConfig(s);
            var canalChanged = false;
            for (var i = 0; i < canalProfile.Boxes.Count; i++)
            {
                var b = canalProfile.Boxes[i];
                if (!b.IsFluidOrAir && b.MaterialId != 0 && !IsMaterialAllowed(b.MaterialId))
                {
                    canalProfile.Boxes[i] = b with { MaterialId = 0 };
                    canalChanged = true;
                }
            }
            if (canalChanged)
            {
                canalProfile.SaveToConfig(s);
                changed = true;
            }
        }

        // Seed default Stone Arch Bridge preset on first load, or sanitize Survival unlocks.
        if (s.CurrentBridgeBoxes.Count == 0)
        {
            var defaultBrSpec = RoadPreset.BridgeBuiltInSpecs.Length > 2 ? RoadPreset.BridgeBuiltInSpecs[2] : RoadPreset.BridgeBuiltInSpecs[0];
            var brBoxes = RoadPreset.ResolveBuiltIn(defaultBrSpec, all, IsMaterialAllowed, (byte)Math.Clamp(s.SelectedMaterial, 0, 255));
            var brProfile = new RoadProfile((byte)Math.Clamp(s.SelectedMaterial, 0, 255), brBoxes, levelElevation: false, sealEnds: false, bridge: defaultBrSpec.Bridge ?? new BridgeSpec());
            brProfile.SaveToConfig(s);
            s.ActiveBridgePreset = defaultBrSpec.Name;
            changed = true;
        }
        else
        {
            var brProfile = RoadProfile.BridgeFromConfig(s);
            var brChanged = false;
            for (var i = 0; i < brProfile.Boxes.Count; i++)
            {
                var b = brProfile.Boxes[i];
                if (!b.IsFluidOrAir && b.MaterialId != 0 && !IsMaterialAllowed(b.MaterialId))
                {
                    brProfile.Boxes[i] = b with { MaterialId = 0 };
                    brChanged = true;
                }
            }
            if (brProfile.Bridge is { PierMaterialId: not 0 } brSpec && !IsMaterialAllowed(brSpec.PierMaterialId))
            {
                s.BridgePierMaterialId = 0;
                brChanged = true;
            }
            if (brChanged)
            {
                brProfile.SaveToConfig(s);
                changed = true;
            }
        }

        // Seed default Walled Estate plot preset with unlocked materials on first load, or sanitize Survival unlocks.
        if (string.IsNullOrWhiteSpace(s.CurrentPlotProfile))
        {
            var defaultPlotSpec = PlotPreset.BuiltInSpecs.Length > 1 ? PlotPreset.BuiltInSpecs[1] : PlotPreset.BuiltInSpecs[0];
            var plotProfile = PlotPreset.ResolveBuiltIn(defaultPlotSpec, all, IsMaterialAllowed, (byte)Math.Clamp(s.SelectedMaterial, 0, 255));
            plotProfile.SaveToConfig(s);
            s.ActivePlotPreset = defaultPlotSpec.Name;
            changed = true;
        }
        else
        {
            var plotProfile = PlotProfile.FromConfig(s);
            var plotChanged = false;
            if (plotProfile.PadMaterial != 0 && !IsMaterialAllowed(plotProfile.PadMaterial))
            {
                plotProfile.PadMaterial = (byte)Math.Clamp(s.SelectedMaterial, 0, 255);
                plotChanged = true;
            }
            if (plotProfile.PadFoundationMaterial != 0 && !IsMaterialAllowed(plotProfile.PadFoundationMaterial))
            {
                plotProfile.PadFoundationMaterial = 0;
                plotChanged = true;
            }
            for (var i = 0; i < plotProfile.PerimeterBoxes.Count; i++)
            {
                var b = plotProfile.PerimeterBoxes[i];
                if (!b.IsFluidOrAir && b.MaterialId != 0 && !IsMaterialAllowed(b.MaterialId))
                {
                    plotProfile.PerimeterBoxes[i] = b with { MaterialId = 0 };
                    plotChanged = true;
                }
            }
            if (plotChanged)
            {
                plotProfile.SaveToConfig(s);
                changed = true;
            }
        }

        if (changed)
        {
            _configDirty = true;
            if (HasAnyActivePlan()) SchedulePreview(immediate: true);
        }
    }

    public void OnMapSnapshot(MapSnapshot snapshot)
    {
        if (snapshot.Seq != (uint)Volatile.Read(ref _mapSeq))
        {
            // The server drops a request made while it still scans for an older one: ask again, or the 3D view would wait forever.
            if (_awaitingOpenScan) RequestFreshMap();
            return;
        }

        _scanning = false;
        if (!snapshot.Ok)
        {
            _map = null;
            _basePixels = null;
            _scanStatus = snapshot.Message;
            _awaitingOpenScan = false;
            _cam3D.ClearTarget();
            log.Info($"map scan refused: {snapshot.Message}");
            return;
        }

        var prev = _map;
        var sameBase = prev is not null &&
            prev.Snapshot.BaseMinCellX == snapshot.BaseMinCellX &&
            prev.Snapshot.BaseMaxCellX == snapshot.BaseMaxCellX &&
            prev.Snapshot.BaseMinCellZ == snapshot.BaseMinCellZ &&
            prev.Snapshot.BaseMaxCellZ == snapshot.BaseMaxCellZ;

        var decoded = new DecodedMap(snapshot);
        _map = decoded;
        _scanStatus = null;
        if (!sameBase)
        {
            _clearPlanOnNextFrame = true;
            ResetViewToMap(decoded);
        }
        _awaitingOpenScan = false;

        var cfg = config.Value;
        if (!sameBase && !cfg.ElevationRangeAuto &&
            (cfg.ElevationMaxMetres < decoded.MinElevMetres || cfg.ElevationMinMetres > decoded.MaxElevMetres))
        {
            cfg.ElevationRangeAuto = true;
        }
        _renderedContours = cfg.ShowContours;
        var resLookup = BuildResourceClassLookup();
        _resourceClassLookup = resLookup;
        var (elevMin, elevMax) = ActiveElevationRange(decoded, cfg);
        _basePixels = TopoRenderer.RenderBasePixels(
            decoded,
            cfg.ShowContours,
            (MapInfoView)Math.Clamp(cfg.MapInfoView, 0, 3),
            cfg.ShowHazards,
            m => resLookup[m],
            elevMin,
            elevMax);
        var overlayCols = sameBase && !_clearPlanOnNextFrame ? CurrentOverlayColumns() : null;
        _pendingPng = TopoRenderer.EncodeWithOverlay(decoded, _basePixels, overlayCols, log, logTiming: true);
        _blueprintQuads3D = BirdsEyeCamera.BuildBlueprintQuads(decoded, overlayCols);
        if (sameBase && !_clearPlanOnNextFrame && HasAnyActivePlan())
            SchedulePreview(immediate: true);
    }

    public void OnNetworkSnapshot(NetworkSnapshot snapshot)
    {
        _networkItems = snapshot.Items;
        if (_selPlanKind == SelectedPlanKind.BuiltNetwork && !snapshot.Items.Any(i => i.EntryId == _selNetworkEntryId))
            ClearPlanSelection();
    }

    public void OnRoadPreview(RoadPreviewResult result)
    {
        if (result.Seq != (uint)Volatile.Read(ref _previewSeq))
            return;
        _preview = result;
        _previewLoading = false;
        if (_autoBuildAfterPreview)
        {
            _autoBuildAfterPreview = false;
            var hasChanges = result.CellsToPlace > 0 || result.CellsToCarve > 0 || result.WaterCellsToFill > 0;
            var affordable = result.Creative || _state?.Creative == true || result.AllAffordable;
            if (result.Ok && hasChanges && affordable)
                _triggerBuildOnNextFrame = true;
        }
    }

    public void OnRoadBuild(RoadBuildResult result)
    {
        if (result.Seq != (uint)Volatile.Read(ref _buildSeq))
            return;
        _building = false;
        _undoCount = result.UndoCount;
        SetFeedback(result.Message, isError: !result.Ok);
        if (_menu is not { IsOpen: true })
            Hud.Toast(result.Message, result.Ok ? ToastKind.Success : ToastKind.Warning);

        if (result.Ok)
        {
            _clearPlanOnNextFrame = true;
            RequestFreshMap();
        }
    }

    public void OnRoadUndo(RoadUndoResult result)
    {
        if (result.Seq != (uint)Volatile.Read(ref _buildSeq))
            return;
        _building = false;
        _undoCount = result.UndoCount;
        SetFeedback(result.Message, isError: !result.Ok);
        if (_menu is not { IsOpen: true })
            Hud.Toast(result.Message, result.Ok ? ToastKind.Success : ToastKind.Warning);

        if (result.Ok)
            RequestFreshMap();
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

        var inPlay = InPlay;
        var ours = HoldingHammer && inPlay;
        if (_openKey is { } key && key.Enabled != ours)
        {
            key.Enabled = ours;
            var why = !inPlay ? $"screen {Ui.Screens.Current.Hud}" : HoldingHammer ? "holding Planner Hammer" : "other item";
            log.Info($"Tab {(ours ? "taken by Planner Hammer" : "returned to game")} ({why})");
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
        Interlocked.Exchange(ref _panKeys, 0);
        _awaitingOpenScan = true;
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

    private static (float Min, float Max) ActiveElevationRange(DecodedMap map, PlannerClientConfig s)
    {
        if (s.ElevationRangeAuto || s.ElevationMaxMetres <= s.ElevationMinMetres + 0.5f)
            return (map.MinElevMetres, MathF.Max(map.MinElevMetres + 2f, map.MaxElevMetres));
        return (s.ElevationMinMetres, s.ElevationMaxMetres);
    }

    private void RequestBaseMapRerender()
    {
        if (_map is not { } map) return;
        var cfg = config.Value;
        _renderedContours = cfg.ShowContours;
        var resLookup = BuildResourceClassLookup();
        _resourceClassLookup = resLookup;
        var (elevMin, elevMax) = ActiveElevationRange(map, cfg);
        _basePixels = TopoRenderer.RenderBasePixels(
            map,
            cfg.ShowContours,
            (MapInfoView)Math.Clamp(cfg.MapInfoView, 0, 3),
            cfg.ShowHazards,
            m => resLookup[m],
            elevMin,
            elevMax);
        RecomputeFootprintAndComposite(map, logTiming: true);
    }

    private SurfaceResourceKind[] BuildResourceClassLookup()
    {
        var table = new SurfaceResourceKind[256];
        for (var i = 1; i < 128; i++)
        {
            var mat = (byte)i;
            var baseKind = TopoRenderer.DefaultClassifyResource(mat);
            if (baseKind != SurfaceResourceKind.None)
            {
                table[i] = baseKind;
                continue;
            }
            var name = ResolveMaterialName(mat);
            if (name.Contains("Lava", StringComparison.OrdinalIgnoreCase))
                table[i] = SurfaceResourceKind.HazardLava;
            else if (name.Contains("Luminous", StringComparison.OrdinalIgnoreCase) || name.Contains("Mycelium", StringComparison.OrdinalIgnoreCase))
                table[i] = SurfaceResourceKind.Luminous;
            else if (name.Contains("Farm Soil", StringComparison.OrdinalIgnoreCase) || name.Contains("Flower Soil", StringComparison.OrdinalIgnoreCase) || name.Contains("Fertile", StringComparison.OrdinalIgnoreCase))
                table[i] = SurfaceResourceKind.FertileSoil;
            else if (name.Contains("Ore", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("Clay", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("Salt", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("Amber", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("Fossil", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("Flint", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("Coal", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("Sulfur", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("Sulphur", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("Lapis", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("Amethyst", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("Obsidian", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("Silver", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("Gold", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("Copper", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("Tin", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("Iron", StringComparison.OrdinalIgnoreCase))
                table[i] = SurfaceResourceKind.OreOrMineral;
        }
        return table;
    }

    // ---- Road plan mutations & build/undo dispatch (render thread) ----

    private bool HasAnySegments()
    {
        foreach (var pc in _chains)
            if (pc.Chain.Points.Count >= 2) return true;
        return false;
    }

    private bool HasAnyPlots()
    {
        foreach (var pp in _plots)
            if (pp.Shape.Points.Count >= 3) return true;
        return false;
    }

    private bool HasAnyActivePlan() => HasAnySegments() || HasAnyPlots();

    private int TotalWaypointCount()
    {
        var n = (_pendingBend.HasValue ? 1 : 0) + _activePlotPoints.Count;
        foreach (var pc in _chains) n += pc.Chain.Points.Count;
        foreach (var pp in _plots) n += pp.Shape.Points.Count;
        return n;
    }

    private IReadOnlyDictionary<(int X, int Z), RoadCell>? CurrentOverlayColumns() =>
        _combinedOverlay is { Count: > 0 } ? _combinedOverlay : null;

    private RoadProfile ActiveProfile(PlannerClientConfig s) => _tool switch
    {
        PlannerTool.Canals => RoadProfile.CanalFromConfig(s),
        PlannerTool.Bridges => RoadProfile.BridgeFromConfig(s),
        _ => RoadProfile.FromConfig(s),
    };

    private string ActiveStyleLabel(PlannerClientConfig s) => _tool switch
    {
        PlannerTool.Canals => string.IsNullOrWhiteSpace(s.ActiveCanalPreset) ? "Custom Canal" : s.ActiveCanalPreset,
        PlannerTool.Bridges => string.IsNullOrWhiteSpace(s.ActiveBridgePreset) ? "Custom Bridge" : s.ActiveBridgePreset,
        PlannerTool.Plots => string.IsNullOrWhiteSpace(s.ActivePlotPreset) ? "Custom Plot" : s.ActivePlotPreset,
        _ => string.IsNullOrWhiteSpace(s.ActivePreset) ? "Custom Road" : s.ActivePreset,
    };

    private static string ActiveBridgeStyleLabel(PlannerClientConfig s) =>
        string.IsNullOrWhiteSpace(s.ActiveBridgePreset) ? "Custom Bridge" : s.ActiveBridgePreset;

    private bool HasAnyReplacement()
    {
        foreach (var pc in _chains)
            if (pc.ReplacingEntryId != 0) return true;
        foreach (var pp in _plots)
            if (pp.ReplacingEntryId != 0) return true;
        return false;
    }

    private bool IsEntryBeingEdited(long entryId)
    {
        if (entryId == 0) return false;
        foreach (var pc in _chains)
            if (pc.ReplacingEntryId == entryId) return true;
        foreach (var pp in _plots)
            if (pp.ReplacingEntryId == entryId) return true;
        return false;
    }

    private BuiltNetworkItem? FindNetworkItem(long entryId)
    {
        if (entryId == 0) return null;
        var items = _networkItems;
        for (var i = 0; i < items.Count; i++)
            if (items[i].EntryId == entryId) return items[i];
        return null;
    }

    private void SelectBuiltNetworkItem(PlannerClientConfig s, long entryId)
    {
        if (FindNetworkItem(entryId) is not { } item) return;
        LoadBuiltNetworkItemForEdit(s, item, restyleImmediately: false);
    }

    private void MarkSelectedEditTouched()
    {
        if (_selPlanKind == SelectedPlanKind.Chain && _selPlanIdx >= 0 && _selPlanIdx < _chains.Count &&
            _chains[_selPlanIdx].ReplacingEntryId == _loadedUntouchedEntryId)
            _loadedUntouchedEntryId = 0;
        else if (_selPlanKind == SelectedPlanKind.Plot && _selPlanIdx >= 0 && _selPlanIdx < _plots.Count &&
            _plots[_selPlanIdx].ReplacingEntryId == _loadedUntouchedEntryId)
            _loadedUntouchedEntryId = 0;
    }

    private void DiscardUntouchedLoadedEdit()
    {
        var id = _loadedUntouchedEntryId;
        if (id == 0) return;
        _loadedUntouchedEntryId = 0;

        for (var i = _chains.Count - 1; i >= 0; i--)
        {
            if (_chains[i].ReplacingEntryId == id)
            {
                if (ReferenceEquals(_chains[i], _activeChain)) { _activeChain = null; _pendingBend = null; }
                _chains.RemoveAt(i);
                if (_selPlanKind == SelectedPlanKind.Chain && _selPlanIdx == i) ClearPlanSelection();
                else if (_selPlanKind == SelectedPlanKind.Chain && _selPlanIdx > i) _selPlanIdx--;
                return;
            }
        }
        for (var i = _plots.Count - 1; i >= 0; i--)
        {
            if (_plots[i].ReplacingEntryId == id)
            {
                _plots.RemoveAt(i);
                if (_selPlanKind == SelectedPlanKind.Plot && _selPlanIdx == i) ClearPlanSelection();
                else if (_selPlanKind == SelectedPlanKind.Plot && _selPlanIdx > i) _selPlanIdx--;
                return;
            }
        }
    }

    private bool SelectedMatchesKind(DetailsKind kind)
    {
        if (_selPlanKind != SelectedPlanKind.Chain || _selPlanIdx < 0 || _selPlanIdx >= _chains.Count)
            return false;
        var prof = _chains[_selPlanIdx].Profile;
        return kind switch
        {
            DetailsKind.Bridge => prof.IsBridge,
            DetailsKind.Canal => !prof.IsBridge && (prof.LevelElevation || prof.HasWater),
            _ => !prof.IsBridge && !prof.LevelElevation && !prof.HasWater,
        };
    }

    private bool IsSelectedStyleChanged(PlannerClientConfig s, out string activeStyleName)
    {
        activeStyleName = "";
        if (_selPlanKind == SelectedPlanKind.Chain && _selPlanIdx >= 0 && _selPlanIdx < _chains.Count)
        {
            var pc = _chains[_selPlanIdx];
            if (pc.Profile.IsBridge)
            {
                var cand = RoadProfile.BridgeFromConfig(s);
                activeStyleName = ActiveBridgeStyleLabel(s);
                return !pc.Profile.ContentEquals(cand) || !pc.StyleName.Equals(activeStyleName, StringComparison.OrdinalIgnoreCase);
            }
            if (pc.Profile.LevelElevation || pc.Profile.HasWater)
            {
                var cand = RoadProfile.CanalFromConfig(s);
                activeStyleName = string.IsNullOrWhiteSpace(s.ActiveCanalPreset) ? "Custom Canal" : s.ActiveCanalPreset;
                return !pc.Profile.ContentEquals(cand) || !pc.StyleName.Equals(activeStyleName, StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                var cand = RoadProfile.FromConfig(s);
                var candHug = s.HugTerrain && !cand.HasDetails;
                activeStyleName = string.IsNullOrWhiteSpace(s.ActivePreset) ? "Custom Road" : s.ActivePreset;
                return !pc.Profile.ContentEquals(cand) || pc.HugTerrain != candHug || !pc.StyleName.Equals(activeStyleName, StringComparison.OrdinalIgnoreCase);
            }
        }
        if (_selPlanKind == SelectedPlanKind.Plot && _selPlanIdx >= 0 && _selPlanIdx < _plots.Count)
        {
            var pp = _plots[_selPlanIdx];
            var cand = PlotProfile.FromConfig(s);
            activeStyleName = string.IsNullOrWhiteSpace(s.ActivePlotPreset) ? "Custom Plot" : s.ActivePlotPreset;
            return !pp.Profile.ContentEquals(cand) || !pp.StyleName.Equals(activeStyleName, StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    private bool IsSelectedBuiltItem()
    {
        if (_selPlanKind == SelectedPlanKind.Chain && _selPlanIdx >= 0 && _selPlanIdx < _chains.Count)
            return _chains[_selPlanIdx].ReplacingEntryId != 0;
        if (_selPlanKind == SelectedPlanKind.Plot && _selPlanIdx >= 0 && _selPlanIdx < _plots.Count)
            return _plots[_selPlanIdx].ReplacingEntryId != 0;
        return false;
    }

    private void ApplyStyleAndMaybeRebuild(PlannerClientConfig s, bool rebuildIfBuilt)
    {
        var shouldAutoBuild = rebuildIfBuilt && IsSelectedBuiltItem();
        RestyleSelectedPlanItem(s);
        if (shouldAutoBuild)
            _autoBuildAfterPreview = true;
    }

    private bool CanApplyStyle(PlannerClientConfig s, out string activeStyleName)
    {
        if (!_styleEditedSinceSelect)
        {
            activeStyleName = "";
            return false;
        }
        return IsSelectedStyleChanged(s, out activeStyleName);
    }

    /// <summary>
    /// True when the entire active plan consists solely of one clicked built Network item that hasn't been dragged
    /// or restyled yet — so the primary button offers "Edit Bridge" / "Edit Road" / etc. instead of "Update Plan".
    /// </summary>
    private bool IsOnlyUntouchedBuiltEdit(out string editLabel, out PlannerTab targetTab)
    {
        editLabel = "";
        targetTab = PlannerTab.Map;
        if (_loadedUntouchedEntryId == 0) return false;

        if (_chains.Count == 1 && _plots.Count == 0 && _chains[0].ReplacingEntryId == _loadedUntouchedEntryId)
        {
            var prof = _chains[0].Profile;
            if (prof.IsBridge) { editLabel = "Edit Bridge"; targetTab = PlannerTab.BridgeDetails; }
            else if (prof.LevelElevation || prof.HasWater) { editLabel = "Edit Canal"; targetTab = PlannerTab.CanalDetails; }
            else { editLabel = "Edit Road"; targetTab = PlannerTab.RoadDetails; }
            return true;
        }
        if (_plots.Count == 1 && _chains.Count == 0 && _plots[0].ReplacingEntryId == _loadedUntouchedEntryId)
        {
            editLabel = "Edit Plot";
            targetTab = PlannerTab.PlotDetails;
            return true;
        }
        return false;
    }

    private void SetActiveTool(PlannerTool next)
    {
        if (_tool == next) return;
        // Finish any open chain or polygon smoothly when switching tools so mixed blueprints flow effortlessly.
        FinishActiveChain();
        FinishActivePlot();
        _tool = next;
        _roadDropdownOpen = false;
        CancelNodeDrag();
        CancelCutawayDrag();
    }

    private void SelectPlanItem(SelectedPlanKind kind, int idx)
    {
        _selPlanKind = kind;
        _selPlanIdx = idx;
        _selNetworkEntryId = 0;
        _styleEditedSinceSelect = false;
    }

    private void SelectAndSyncPlanItem(SelectedPlanKind kind, int idx)
    {
        SelectPlanItem(kind, idx);
        if (kind == SelectedPlanKind.Chain && idx >= 0 && idx < _chains.Count)
        {
            var prof = _chains[idx].Profile;
            _tool = prof.IsBridge
                ? PlannerTool.Bridges
                : (prof.LevelElevation || prof.HasWater)
                    ? PlannerTool.Canals
                    : PlannerTool.Roads;
        }
        else if (kind == SelectedPlanKind.Plot && idx >= 0 && idx < _plots.Count)
        {
            _tool = PlannerTool.Plots;
        }
        _roadDropdownOpen = false;
    }

    private void AdjustWidthFromMap(PlannerClientConfig s, DetailsKind detKind, int deltaHalfCells)
    {
        var updatedSelected = false;
        if (SelectedMatchesKind(detKind) && _selPlanIdx >= 0 && _selPlanIdx < _chains.Count)
        {
            var sel = _chains[_selPlanIdx];
            if (sel.Profile.AdjustChannelWidthCells(deltaHalfCells))
            {
                updatedSelected = true;
                MarkSelectedEditTouched();
                OnPlanEdited(immediatePreview: true);
            }
        }

        var cfgProf = detKind switch
        {
            DetailsKind.Canal => RoadProfile.CanalFromConfig(s),
            DetailsKind.Bridge => RoadProfile.BridgeFromConfig(s),
            _ => RoadProfile.FromConfig(s),
        };
        if (cfgProf.AdjustChannelWidthCells(deltaHalfCells))
        {
            cfgProf.SaveToConfig(s);
            SaveConfigLater();
            if (!updatedSelected && HasAnyActivePlan())
                OnPlanEdited(immediatePreview: true);
        }
    }

    private void ClearPlanSelection()
    {
        _selPlanKind = SelectedPlanKind.None;
        _selPlanIdx = -1;
        _selNetworkEntryId = 0;
        _styleEditedSinceSelect = false;
    }

    private void RestyleSelectedPlanItem(PlannerClientConfig s)
    {
        if (_selPlanKind == SelectedPlanKind.Chain && _selPlanIdx >= 0 && _selPlanIdx < _chains.Count)
        {
            var pc = _chains[_selPlanIdx];
            var isBridge = pc.Profile.IsBridge;
            var isCanal = !isBridge && (pc.Profile.LevelElevation || pc.Profile.HasWater);
            if (isBridge)
            {
                pc.Profile = RoadProfile.BridgeFromConfig(s).Clone();
                pc.HugTerrain = false;
                pc.StyleName = ActiveBridgeStyleLabel(s);
            }
            else if (isCanal)
            {
                pc.Profile = RoadProfile.CanalFromConfig(s).Clone();
                pc.HugTerrain = false;
                pc.StyleName = string.IsNullOrWhiteSpace(s.ActiveCanalPreset) ? "Custom Canal" : s.ActiveCanalPreset;
            }
            else
            {
                pc.Profile = RoadProfile.FromConfig(s).Clone();
                pc.HugTerrain = s.HugTerrain && !pc.Profile.HasDetails;
                pc.StyleName = string.IsNullOrWhiteSpace(s.ActivePreset) ? "Custom Road" : s.ActivePreset;
            }
            _styleEditedSinceSelect = false;
            MarkSelectedEditTouched();
            OnPlanEdited(immediatePreview: true);
        }
        else if (_selPlanKind == SelectedPlanKind.Plot && _selPlanIdx >= 0 && _selPlanIdx < _plots.Count)
        {
            var pp = _plots[_selPlanIdx];
            pp.Profile = PlotProfile.FromConfig(s).Clone();
            pp.StyleName = string.IsNullOrWhiteSpace(s.ActivePlotPreset) ? "Custom Plot" : s.ActivePlotPreset;
            _styleEditedSinceSelect = false;
            MarkSelectedEditTouched();
            OnPlanEdited(immediatePreview: true);
        }
        else if (_selPlanKind == SelectedPlanKind.BuiltNetwork && FindNetworkItem(_selNetworkEntryId) is { } built)
        {
            LoadBuiltNetworkItemForEdit(s, built, restyleImmediately: true);
        }
    }

    private void LoadBuiltNetworkItemForEdit(PlannerClientConfig s, BuiltNetworkItem built, bool restyleImmediately)
    {
        if (_building) return;
        if (IsEntryBeingEdited(built.EntryId))
        {
            // Already loaded in edit mode — select it directly.
            for (var i = 0; i < _chains.Count; i++)
                if (_chains[i].ReplacingEntryId == built.EntryId) { SelectPlanItem(SelectedPlanKind.Chain, i); return; }
            for (var i = 0; i < _plots.Count; i++)
                if (_plots[i].ReplacingEntryId == built.EntryId) { SelectPlanItem(SelectedPlanKind.Plot, i); return; }
            return;
        }

        // If the player clicked a previous built edge just to inspect without modifying it, put it back cleanly.
        DiscardUntouchedLoadedEdit();
        FinishActiveChain();
        FinishActivePlot();

        if (built.Plot is { } pp)
        {
            var clone = pp.Clone();
            clone.ReplacingEntryId = built.EntryId;
            if (restyleImmediately)
            {
                clone.Profile = PlotProfile.FromConfig(s).Clone();
                clone.StyleName = string.IsNullOrWhiteSpace(s.ActivePlotPreset) ? "Custom Plot" : s.ActivePlotPreset;
            }
            _plots.Add(clone);
            _tool = PlannerTool.Plots;
            SelectPlanItem(SelectedPlanKind.Plot, _plots.Count - 1);
            _loadedUntouchedEntryId = restyleImmediately ? 0 : built.EntryId;
            OnPlanEdited(immediatePreview: true);
        }
        else if (built.Chain is { } pc)
        {
            var clone = pc.Clone();
            clone.ReplacingEntryId = built.EntryId;
            if (clone.Profile.IsBridge)
            {
                _tool = PlannerTool.Bridges;
                if (restyleImmediately)
                {
                    clone.Profile = RoadProfile.BridgeFromConfig(s).Clone();
                    clone.StyleName = ActiveBridgeStyleLabel(s);
                }
            }
            else if (clone.Profile.LevelElevation || clone.Profile.HasWater)
            {
                _tool = PlannerTool.Canals;
                if (restyleImmediately)
                {
                    clone.Profile = RoadProfile.CanalFromConfig(s).Clone();
                    clone.StyleName = string.IsNullOrWhiteSpace(s.ActiveCanalPreset) ? "Custom Canal" : s.ActiveCanalPreset;
                }
            }
            else
            {
                _tool = PlannerTool.Roads;
                if (restyleImmediately)
                {
                    clone.Profile = RoadProfile.FromConfig(s).Clone();
                    clone.HugTerrain = s.HugTerrain && !clone.Profile.HasDetails;
                    clone.StyleName = string.IsNullOrWhiteSpace(s.ActivePreset) ? "Custom Road" : s.ActivePreset;
                }
            }
            _chains.Add(clone);
            SelectPlanItem(SelectedPlanKind.Chain, _chains.Count - 1);
            _loadedUntouchedEntryId = restyleImmediately ? 0 : built.EntryId;
            OnPlanEdited(immediatePreview: true);
        }
    }

    private void RemoveSelectedBuiltItemFromWorld()
    {
        if (_building) return;
        long entryId = 0;
        var name = "built item";

        if (_selPlanKind == SelectedPlanKind.Chain && _selPlanIdx >= 0 && _selPlanIdx < _chains.Count && _chains[_selPlanIdx].ReplacingEntryId != 0)
        {
            entryId = _chains[_selPlanIdx].ReplacingEntryId;
            name = _chains[_selPlanIdx].StyleName;
            if (ReferenceEquals(_chains[_selPlanIdx], _activeChain)) { _activeChain = null; _pendingBend = null; }
            _chains.RemoveAt(_selPlanIdx);
        }
        else if (_selPlanKind == SelectedPlanKind.Plot && _selPlanIdx >= 0 && _selPlanIdx < _plots.Count && _plots[_selPlanIdx].ReplacingEntryId != 0)
        {
            entryId = _plots[_selPlanIdx].ReplacingEntryId;
            name = _plots[_selPlanIdx].StyleName;
            _plots.RemoveAt(_selPlanIdx);
        }
        else if (_selPlanKind == SelectedPlanKind.BuiltNetwork && _selNetworkEntryId != 0)
        {
            entryId = _selNetworkEntryId;
            name = FindNetworkItem(entryId)?.StyleName ?? "built item";
        }

        if (entryId == 0) return;
        if (_loadedUntouchedEntryId == entryId) _loadedUntouchedEntryId = 0;
        CancelNodeDrag();
        ClearPlanSelection();
        OnPlanEdited(immediatePreview: false);

        var seq = (uint)Interlocked.Increment(ref _buildSeq);
        _building = true;
        SetFeedback($"Removing {name}...", isError: false);
        var req = new NetworkRemoveRequest(seq, entryId, config.Value.GiveBackToChests);
        Client.Post(() => requestNetworkRemove(req));
    }

    private void DeleteSelectedPlanItem()
    {
        if (IsSelectedBuiltItem() || (_selPlanKind == SelectedPlanKind.BuiltNetwork && _selNetworkEntryId != 0))
        {
            if (!_building) RemoveSelectedBuiltItemFromWorld();
            return;
        }
        CancelSelectedPlanItem();
    }

    private void CancelSelectedPlanItem()
    {
        CancelNodeDrag();
        if (_selPlanKind == SelectedPlanKind.Chain && _selPlanIdx >= 0 && _selPlanIdx < _chains.Count)
        {
            if (_chains[_selPlanIdx].ReplacingEntryId == _loadedUntouchedEntryId)
                _loadedUntouchedEntryId = 0;
            if (ReferenceEquals(_chains[_selPlanIdx], _activeChain))
            {
                _activeChain = null;
                _pendingBend = null;
            }
            _chains.RemoveAt(_selPlanIdx);
            ClearPlanSelection();
            OnPlanEdited(immediatePreview: true);
        }
        else if (_selPlanKind == SelectedPlanKind.Plot && _selPlanIdx >= 0 && _selPlanIdx < _plots.Count)
        {
            if (_plots[_selPlanIdx].ReplacingEntryId == _loadedUntouchedEntryId)
                _loadedUntouchedEntryId = 0;
            _plots.RemoveAt(_selPlanIdx);
            ClearPlanSelection();
            OnPlanEdited(immediatePreview: true);
        }
    }

    private bool MoveChainAnchorWithWelds(int chainIdx, int ptIdx, RoadPoint moved)
    {
        if (chainIdx < 0 || chainIdx >= _chains.Count) return false;
        var chain = _chains[chainIdx].Chain;
        if (ptIdx < 0 || ptIdx >= chain.Points.Count) return false;
        var oldPt = chain.Points[ptIdx];
        if (oldPt == moved) return false;
        chain.Points[ptIdx] = moved;
        if (_chains[chainIdx].ReplacingEntryId == _loadedUntouchedEntryId)
            _loadedUntouchedEntryId = 0;

        // If dragging an endpoint where a Bridge meets a Road (or two chains share an abutment), keep them welded together!
        var isEndpoint = ptIdx == 0 || ptIdx == chain.Points.Count - 1;
        if (isEndpoint)
        {
            for (var ci = 0; ci < _chains.Count; ci++)
            {
                if (ci == chainIdx) continue;
                var other = _chains[ci].Chain;
                if (other.Points.Count == 0) continue;
                if (other.Points[0] == oldPt) other.Points[0] = moved;
                if (other.Points.Count > 1 && other.Points[^1] == oldPt) other.Points[^1] = moved;
            }
        }
        return true;
    }

    private bool CanBuildNow()
    {
        if (_building || !HasAnyActivePlan()) return false;
        if (_preview is not { Ok: true } p) return false;
        if (p.CellsToPlace == 0 && p.CellsToCarve == 0 && p.WaterCellsToFill == 0) return false;
        if (p.Creative || _state?.Creative == true) return true;
        return p.AllAffordable;
    }

    private bool WillCraftOnBuild()
    {
        if (_preview is not { Ok: true } p) return false;
        if (p.Creative || _state?.Creative == true) return false;
        return p.AllAffordable && p.AnyNeedsCraft;
    }

    private void TriggerBuildRoad()
    {
        if (!CanBuildNow()) return;
        var s = config.Value;

        var chainCopy = new List<PlannedChain>(_chains.Count);
        foreach (var pc in _chains)
            if (pc.Chain.Points.Count >= 2) chainCopy.Add(pc.Clone());

        var plotCopy = new List<PlannedPlot>(_plots.Count);
        foreach (var pp in _plots)
            if (pp.Shape.Points.Count >= 3) plotCopy.Add(pp.Clone());

        if (chainCopy.Count == 0 && plotCopy.Count == 0) return;

        var seq = (uint)Interlocked.Increment(ref _buildSeq);
        _building = true;
        var hasRoads = chainCopy.Any(c => !c.Profile.HasWater && !c.Profile.LevelElevation && !c.Profile.IsBridge);
        var hasCanals = chainCopy.Any(c => c.Profile.HasWater || c.Profile.LevelElevation);
        var hasBridges = chainCopy.Any(c => c.Profile.IsBridge);
        var hasPlots = plotCopy.Count > 0;
        var kinds = (hasRoads ? 1 : 0) + (hasCanals ? 1 : 0) + (hasBridges ? 1 : 0) + (hasPlots ? 1 : 0);
        var verb = HasAnyReplacement() ? "Rebuilding" : "Building";
        SetFeedback(kinds > 1 ? $"{verb} city plan..." : hasBridges ? $"{verb} bridge..." : hasCanals ? $"{verb} canal..." : hasPlots ? $"{verb} plot..." : $"{verb} road...", isError: false);

        var req = new BlueprintBuildRequest(seq, s.GiveBackToChests, chainCopy, plotCopy);
        Client.Post(() => requestBuild(req));
    }

    private void TriggerUndoBuild()
    {
        if (_building || _undoCount <= 0) return;
        var seq = (uint)Interlocked.Increment(ref _buildSeq);
        _building = true;
        SetFeedback("Undoing last build...", isError: false);
        var req = new RoadUndoRequest(seq, config.Value.GiveBackToChests);
        Client.Post(() => requestUndo(req));
    }

    private void SetFeedback(string message, bool isError)
    {
        _actionFeedback = message;
        _actionFeedbackError = isError;
        _actionFeedbackUntilMs = Environment.TickCount64 + 6500;
    }

    private void AddWaypoint(RoadPoint pt, bool joinsNode = false)
    {
        if (_building) return;
        var s = config.Value;
        if (_activeChain is null)
        {
            if (_chains.Count >= RoadPreviewRequest.MaxChains) return;
            var chain = new RoadChain();
            chain.Points.Add(pt);
            var prof = ActiveProfile(s).Clone();
            var hug = _tool == PlannerTool.Roads && s.HugTerrain && !prof.HasDetails;
            _activeChain = new PlannedChain(prof, hug, chain, ActiveStyleLabel(s));
            _chains.Add(_activeChain);
            SelectPlanItem(SelectedPlanKind.Chain, _chains.Count - 1);
            _pendingBend = null;
            OnPlanEdited(immediatePreview: false, recompositePng: false);
            return;
        }

        var active = _activeChain.Chain;
        if (active.Points[^1] == pt) return;

        RoadPoint? segControl = null;
        if (s.CurvedRoads)
        {
            // Clicking a node before placing a bend joins it with a straight piece.
            if (_pendingBend is null && !joinsNode)
            {
                _pendingBend = pt;
                return;
            }
            segControl = _pendingBend;
            _pendingBend = null;
        }
        else
        {
            _pendingBend = null;
        }

        // Auto-Bridge 3-way split (Road -> Bridge -> Road) when a road segment crosses planned canals, existing water, or deep ravines.
        if (_tool == PlannerTool.Roads && !_activeChain.Profile.IsBridge && _map is { } map && s.AutoBridgeEnabled)
        {
            var tail = active.Points[^1];
            var pieces = BridgeAutoSplit.Analyze(
                tail, segControl, pt, map, _footprint,
                s.AutoBridgeEnabled, s.AutoBridgeRavines, s.AutoBridgeRavineDepthMetres,
                roadHalfWidthCells: (int)MathF.Ceiling(_activeChain.Profile.MaxOuterCells));

            if (pieces.Count > 1 || (pieces.Count == 1 && pieces[0].IsBridge))
            {
                var roadProf = _activeChain.Profile;
                var roadHug = _activeChain.HugTerrain;
                var roadStyle = _activeChain.StyleName;
                var bridgeProfBase = RoadProfile.BridgeFromConfig(s);
                if (s.AutoBridgeMatchWidth)
                    bridgeProfBase = bridgeProfBase.WithAutoWidth(roadProf.RoadwayHalfCells());
                var bridgeStyle = ActiveBridgeStyleLabel(s);

                var currentRoad = _activeChain;
                var firstBridgeIdx = -1;

                for (var pi = 0; pi < pieces.Count; pi++)
                {
                    var piece = pieces[pi];
                    if (!piece.IsBridge)
                    {
                        if (pi == 0 && currentRoad is not null && currentRoad.Chain.Points.Count < RoadPreviewRequest.MaxPointsPerChain)
                        {
                            currentRoad.Chain.Points.Add(piece.B);
                            currentRoad.Chain.Controls.Add(piece.Control);
                        }
                        else if (_chains.Count < RoadPreviewRequest.MaxChains)
                        {
                            var rc = new RoadChain([piece.A, piece.B], [piece.Control]);
                            currentRoad = new PlannedChain(roadProf.Clone(), roadHug, rc, roadStyle);
                            _chains.Add(currentRoad);
                        }
                    }
                    else
                    {
                        // If the active road only had 1 anchor point (bridge started immediately at tail), drop the empty 1-pt stub.
                        if (pi == 0 && currentRoad is not null && currentRoad.Chain.Points.Count < 2)
                            _chains.Remove(currentRoad);
                        currentRoad = null;

                        if (_chains.Count < RoadPreviewRequest.MaxChains)
                        {
                            var bc = new RoadChain([piece.A, piece.B], [piece.Control]);
                            var bridgeChain = new PlannedChain(bridgeProfBase.Clone(), hugTerrain: false, bc, bridgeStyle);
                            _chains.Add(bridgeChain);
                            if (firstBridgeIdx < 0) firstBridgeIdx = _chains.Count - 1;
                        }
                    }
                }

                // Keep the trailing Road chain active so the player can seamlessly keep clicking past the bridge!
                _activeChain = currentRoad;
                if (firstBridgeIdx >= 0)
                    SelectPlanItem(SelectedPlanKind.Chain, firstBridgeIdx);
                else if (_chains.Count > 0)
                    SelectPlanItem(SelectedPlanKind.Chain, _chains.Count - 1);

                OnPlanEdited(immediatePreview: true);
                return;
            }
        }

        if (active.Points.Count >= RoadPreviewRequest.MaxPointsPerChain) return;
        active.Points.Add(pt);
        active.Controls.Add(segControl);
        OnPlanEdited(immediatePreview: true);
    }

    private bool FinishActiveChain()
    {
        if (_pendingBend is not null)
        {
            _pendingBend = null;
            return true;
        }
        if (_activeChain is null) return false;
        if (_activeChain.Chain.Points.Count < 2)
        {
            _chains.Remove(_activeChain);
            if (_selPlanKind == SelectedPlanKind.Chain && _selPlanIdx >= _chains.Count)
                ClearPlanSelection();
        }
        _activeChain = null;
        OnPlanEdited(immediatePreview: false);
        return true;
    }

    private void AddPlotPoint(RoadPoint pt)
    {
        if (_building) return;
        var s = config.Value;
        if (!s.PolygonPlots)
        {
            if (_activePlotPoints.Count == 0)
            {
                if (_plots.Count >= PlotWire.MaxPlots) return;
                _activePlotPoints.Add(pt);
                return;
            }

            var a = _activePlotPoints[0];
            if (Math.Abs(pt.CellX - a.CellX) < 1 || Math.Abs(pt.CellZ - a.CellZ) < 1)
                return;

            var styleName = string.IsNullOrWhiteSpace(s.ActivePlotPreset) ? "Custom Plot" : s.ActivePlotPreset;
            _plots.Add(new PlannedPlot(PlotProfile.FromConfig(s).Clone(), PlotShape.FromRectangle(a, pt), styleName));
            SelectPlanItem(SelectedPlanKind.Plot, _plots.Count - 1);
            _activePlotPoints.Clear();
            OnPlanEdited(immediatePreview: true);
            return;
        }

        // Polygon mode: clicking near the first corner after 3+ vertices closes the polygon cleanly.
        if (_activePlotPoints.Count >= 3)
        {
            var first = _activePlotPoints[0];
            if (Math.Abs(pt.CellX - first.CellX) <= 2 && Math.Abs(pt.CellZ - first.CellZ) <= 2)
            {
                FinishActivePlot();
                return;
            }
        }
        if (_activePlotPoints.Count == 0 && _plots.Count >= PlotWire.MaxPlots) return;
        if (_activePlotPoints.Count > 0 && _activePlotPoints[^1] == pt) return;
        if (_activePlotPoints.Count >= PlotWire.MaxPointsPerPlot) return;
        _activePlotPoints.Add(pt);
    }

    private bool FinishActivePlot()
    {
        if (_activePlotPoints.Count >= 3)
        {
            var poly = new PlotShape(false, [.. _activePlotPoints]);
            _activePlotPoints.Clear();
            if (PlotGeometry.PolygonAreaCells(poly.Points) >= 1f)
            {
                var s = config.Value;
                var styleName = string.IsNullOrWhiteSpace(s.ActivePlotPreset) ? "Custom Plot" : s.ActivePlotPreset;
                _plots.Add(new PlannedPlot(PlotProfile.FromConfig(s).Clone(), poly, styleName));
                SelectPlanItem(SelectedPlanKind.Plot, _plots.Count - 1);
                OnPlanEdited(immediatePreview: true);
            }
            return true;
        }
        if (_activePlotPoints.Count > 0)
        {
            _activePlotPoints.Clear();
            return true;
        }
        return false;
    }

    private void UndoLastPoint()
    {
        if (_building) return;
        CancelNodeDrag();

        if (_activePlotPoints.Count > 0)
        {
            _activePlotPoints.RemoveAt(_activePlotPoints.Count - 1);
            return;
        }
        if (_pendingBend is not null)
        {
            _pendingBend = null;
            return;
        }
        if (_activeChain is { Chain.Points.Count: > 0 })
        {
            var ch = _activeChain.Chain;
            ch.Points.RemoveAt(ch.Points.Count - 1);
            if (ch.Controls.Count > 0)
                ch.Controls.RemoveAt(ch.Controls.Count - 1);
            if (ch.Points.Count == 0)
            {
                _chains.Remove(_activeChain);
                _activeChain = null;
                ClearPlanSelection();
            }
            OnPlanEdited(immediatePreview: true);
            return;
        }

        if (_tool == PlannerTool.Plots && _plots.Count > 0)
        {
            _plots.RemoveAt(_plots.Count - 1);
            if (_selPlanKind == SelectedPlanKind.Plot && _selPlanIdx >= _plots.Count)
                ClearPlanSelection();
            OnPlanEdited(immediatePreview: true);
            return;
        }

        while (_chains.Count > 0)
        {
            var last = _chains[^1].Chain;
            if (last.Points.Count > 0)
            {
                last.Points.RemoveAt(last.Points.Count - 1);
                if (last.Controls.Count > 0)
                    last.Controls.RemoveAt(last.Controls.Count - 1);
                if (last.Points.Count < 2)
                    _chains.RemoveAt(_chains.Count - 1);
                if (_selPlanKind == SelectedPlanKind.Chain && _selPlanIdx >= _chains.Count)
                    ClearPlanSelection();
                OnPlanEdited(immediatePreview: true);
                return;
            }
            _chains.RemoveAt(_chains.Count - 1);
        }

        if (_plots.Count > 0)
        {
            _plots.RemoveAt(_plots.Count - 1);
            if (_selPlanKind == SelectedPlanKind.Plot && _selPlanIdx >= _plots.Count)
                ClearPlanSelection();
            OnPlanEdited(immediatePreview: true);
        }
    }

    private void ClearRoadPlan() => ClearRoadPlanInternal(rerender: true, allTools: true);

    private void ClearRoadPlanInternal(bool rerender, bool allTools = true)
    {
        CancelNodeDrag();
        ClearPlanSelection();
        _loadedUntouchedEntryId = 0;
        _autoBuildAfterPreview = false;
        _triggerBuildOnNextFrame = false;
        if (allTools || _tool != PlannerTool.Plots)
        {
            _chains.Clear();
            _activeChain = null;
            _pendingBend = null;
            _footprint = default;
        }
        if (allTools || _tool == PlannerTool.Plots)
        {
            _plots.Clear();
            _activePlotPoints.Clear();
            _plotFootprint = default;
        }
        _combinedOverlay = null;
        _preview = null;
        _previewLoading = false;
        _previewDueMs = 0;
        Interlocked.Increment(ref _previewSeq);
        if (rerender && _map is { } map && _basePixels is not null)
            _pendingPng = TopoRenderer.EncodeWithOverlay(map, _basePixels, null, log);
        _blueprintQuads3D = [];
    }

    private void RebuildCombinedFootprint(DecodedMap map)
    {
        _plotFootprint = _plots.Count > 0 ? PlotGeometry.RasterizeMulti(_plots, map.SampleWorldSurfaceCellY) : default;
        Func<RoadPoint, bool>? isOpenCanalEnd = null;
        if (_chains.Count > 0 && _chains.Any(c => c.Profile.HasWater || c.Profile.LevelElevation))
        {
            isOpenCanalEnd = pt =>
            {
                // Open canal end if within 6 cells (3 m) of existing map water, so 2D preview matches server join behavior.
                for (var dz = -6; dz <= 6; dz += 2)
                {
                    for (var dx = -6; dx <= 6; dx += 2)
                    {
                        var lx = pt.CellX + dx - map.Snapshot.OriginCellX;
                        var lz = pt.CellZ + dz - map.Snapshot.OriginCellZ;
                        if (lx >= 0 && lz >= 0 && lx < map.Width && lz < map.Depth &&
                            (map.Flags[lz * map.Width + lx] & TopoFlags.Water) != 0)
                            return true;
                    }
                }
                return false;
            };
        }
        _footprint = _chains.Count > 0 ? RoadGeometry.RasterizeMulti(_chains, map.SampleWorldSurfaceCellY, isOpenCanalEnd: isOpenCanalEnd) : default;

        var totalCols = (_plotFootprint.Columns?.Count ?? 0) + (_footprint.Columns?.Count ?? 0);
        if (totalCols == 0)
        {
            _combinedOverlay = null;
            return;
        }

        var merged = new Dictionary<(int X, int Z), RoadCell>(totalCols);
        if (_plotFootprint.Columns is not null)
        {
            foreach (var (key, pcol) in _plotFootprint.Columns)
                merged[key] = new RoadCell(pcol.SurfaceY, pcol.SignedEdgeDistCells, pcol.Zone, false);
        }
        if (_footprint.Columns is not null)
        {
            foreach (var (key, mcol) in _footprint.Columns)
                merged[key] = mcol.Primary;
        }
        _combinedOverlay = merged;
    }

    private void OnPlanEdited(bool immediatePreview, bool recompositePng = true)
    {
        if (_map is { } map)
        {
            RebuildCombinedFootprint(map);
            if (recompositePng && _basePixels is { } basePx)
                _pendingPng = TopoRenderer.EncodeWithOverlay(map, basePx, _combinedOverlay, log, logTiming: false);
            _blueprintQuads3D = BirdsEyeCamera.BuildBlueprintQuads(map, _combinedOverlay);
        }

        if (HasAnyActivePlan())
        {
            SchedulePreview(immediatePreview);
        }
        else
        {
            _preview = null;
            _previewLoading = false;
            _previewDueMs = 0;
            Interlocked.Increment(ref _previewSeq);
        }
    }

    private void RecomputeFootprintAndComposite(DecodedMap map, bool logTiming)
    {
        RebuildCombinedFootprint(map);
        if (_basePixels is { } basePx)
            _pendingPng = TopoRenderer.EncodeWithOverlay(map, basePx, _combinedOverlay, log, logTiming);
        _blueprintQuads3D = BirdsEyeCamera.BuildBlueprintQuads(map, _combinedOverlay);
    }

    private void SchedulePreview(bool immediate)
    {
        var now = Environment.TickCount64;
        _previewDueMs = immediate ? now : now + 160;
        _previewLoading = true;
    }

    private void PumpDebouncedPreview()
    {
        if (_clearPlanOnNextFrame)
        {
            _clearPlanOnNextFrame = false;
            ClearRoadPlanInternal(rerender: false, allTools: true);
        }
        if (_triggerBuildOnNextFrame)
        {
            _triggerBuildOnNextFrame = false;
            TriggerBuildRoad();
        }

        var due = _previewDueMs;
        if (due == 0 || Environment.TickCount64 < due) return;
        _previewDueMs = 0;

        if (!HasAnyActivePlan())
        {
            _preview = null;
            _previewLoading = false;
            return;
        }

        var seq = (uint)Interlocked.Increment(ref _previewSeq);
        var chainCopy = new List<PlannedChain>(_chains.Count);
        foreach (var pc in _chains)
            if (pc.Chain.Points.Count >= 2) chainCopy.Add(pc.Clone());

        var plotCopy = new List<PlannedPlot>(_plots.Count);
        foreach (var pp in _plots)
            if (pp.Shape.Points.Count >= 3) plotCopy.Add(pp.Clone());

        if (chainCopy.Count == 0 && plotCopy.Count == 0)
        {
            _preview = null;
            _previewLoading = false;
            return;
        }

        var req = new BlueprintPreviewRequest(seq, chainCopy, plotCopy);
        Client.Post(() => requestPreview(req));
    }

    private void SaveConfigLater() => _configDirty = true;

    private static readonly Dictionary<byte, string> UnnamedMaterialNames = new()
    {
        [5] = "Bedrock",
        [16] = "Shroud Lava",
        [34] = "Lava",
        [129] = "Blue (unused)",
        [131] = "Green (unused)",
        [134] = "White (unused)",
        [137] = "Red Planks (unused)",
        [139] = "Crate (unused)",
        [156] = "Red (unused)",
    };

    private string ResolveMaterialName(byte materialId)
    {
        if (materialId == 0) return "Air";
        if (UnnamedMaterialNames.TryGetValue(materialId, out var fixedName))
            return fixedName;

        var itemId = FindMaterialItemId(materialId);
        if (itemId != 0 && Items.DisplayName(new ItemId(itemId)) is { Length: > 0 } itemName)
            return itemName;

        if (Content.TryGetVoxelMaterials() is { Available: true } vox && vox.Get(materialId) is { } vm)
        {
            if (!string.IsNullOrEmpty(vm.Label)) return vm.Label;
            if (!string.IsNullOrEmpty(vm.DisplayName)) return vm.DisplayName;
            if (!string.IsNullOrEmpty(vm.Name)) return vm.Name;
        }

        return $"Mat {materialId}";
    }

    private static string NameOfItem(uint itemId)
    {
        if (itemId == 0) return "nothing";
        if (PlannerHammer.Is(itemId)) return "Planner Hammer";
        return Items.DisplayName(new ItemId(itemId)) ?? $"0x{itemId:x8}";
    }

    /// <summary>Draws the 3D overlays. Its own handler: Kiln turns a slow one off for good, and <see cref="Follow"/>
    /// has to keep running.</summary>
    public void OnRenderFrame(RenderFrameEvent e)
    {
        if (_menu is { IsOpen: true } && !_awaitingOpenScan && _map is { } map)
        {
            var s = config.Value;
            if (Is3DViewActive(s))
            {
                var cur = _cursor3D;
                var (elevMin, elevMax) = ActiveElevationRange(map, s);
                _cam3D.Render3DOverlays(
                    e, map, s, _blueprintQuads3D, _resourceClassLookup,
                    cur is not null ? (cur.X, cur.Z) : null, _cursor3DCardinal,
                    elevMin, elevMax);
            }
        }
    }
}
