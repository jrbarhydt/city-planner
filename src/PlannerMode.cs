using System.Numerics;
using System.Runtime.CompilerServices;
using Kiln;

namespace CityPlanner;

/// <summary>What there are styles of. Interiors, which lie in plots, have no tab of their own: they go with <see cref="Plots"/>.</summary>
internal enum PlannerTool : byte { Roads = 0, Canals = 1, Bridges = 2, Plots = 3, Interiors = 4 }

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
    Action<ShoppingPin> requestPin,
    Action<NetworkLockRequest> requestLock,
    Action<NetworkRenameRequest> requestRename,
    Action<TerrainRequest> requestTerrain,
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
    private volatile byte[]? _plainPixels; // the base pixels that the last picture shows with no plan on them
    private volatile byte[]? _pendingPng;
    private UiImage? _mapImage;
    private (int, int, int, int) _mapImageOf; // the place and size of the map that it shows
    private readonly PlannerIcons _icons = new();
    private readonly BirdsEyeCamera _cam3D = new(log);
    private sealed record CellCoord(int X, int Z);
    private volatile BirdsEyeCamera.BlueprintQuad3D[] _blueprintQuads3D = []; // the plan's, and the line of the build level
    private BirdsEyeCamera.BlueprintQuad3D[] _levelQuads3D = [];
    private BirdsEyeCamera.BlueprintQuad3D[] _terrainQuads3D = [];
    private volatile SurfaceResourceKind[]? _resourceClassLookup;
    private volatile CellCoord? _cursor3D;
    private volatile bool _cursor3DCardinal;
    private CameraVisualSnapshot? _active3DView;
    private Vector2 _viewOrigin3D;
    private Vector2 _viewSize3D;
    private bool _orbiting3D;
    private Vector2 _orbitLastPointer;
    private readonly Queue<(UiImage Image, (int, int, int, int) Of, ulong Since)> _retiredImages = [];
    private bool _renderedContours;

    private enum SelectedPlanKind : byte { None = 0, Chain = 1, Plot = 2 }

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
    private long _hoverNetworkEntryId;
    private SelectedPlanKind _hoverPlanEdgeKind;
    private int _hoverPlanEdgeIdx = -1;
    private long _loadedUntouchedEntryId;
    private bool _styleEditedSinceSelect;
    private readonly List<PlannedChain> _line = []; // the pieces of the line being drawn, or just drawn: a road and its bridges
    private volatile List<BuiltNetworkItem> _networkItems = [];
    private List<BuiltNetworkItem> _networkParts = []; // of a list that is still coming
    private volatile RoadPreviewResult? _preview;
    private volatile bool _previewLoading;
    private int _previewSeq;
    private long _previewDueMs;

    // Build / undo state.
    private volatile bool _building;
    private long _workUntilMs;           // when to stop waiting for the server's answer
    private volatile bool _buildsPlan;   // whether what is being done is the plan, and not deleting something built
    private uint? _worldSession;
    private volatile int _undoCount;
    private volatile string? _actionFeedback;
    private volatile bool _actionFeedbackError;
    private long _actionFeedbackUntilMs;
    private sealed record LastBuild(string Message, bool Ok);
    private volatile LastBuild? _lastBuild; // shown in the Plan panel until the next one
    private int _buildSeq;
    private volatile bool _clearPlanOnNextFrame;
    private volatile KeptPlanResult? _keptPlan; // what the server kept of this base's plan, until it's back on the map
    private bool _serverHasPlan;                // the server keeps the plan that is here, as far as is known

    private KeyBinding? _openKey;
    private KeyListener? _inputListener;
    private UiScreen? _menu;
    private long _openedAt;
    private int _wheelNotches;          // turned since the last frame
    private int _wheel;                 // in this frame, for the page that is there
    private int _panKeys;
    private volatile bool _deleteKeyPressed;
    private volatile bool _buildKeyPressed;
    private volatile bool _escPressed;
    private volatile bool _closeRequested; // from a key or a command. The menu closes itself, on the thread that draws it
    private bool _escHeld; // window thread: Esc closed something here, so the game doesn't get the rest of that press
    private volatile bool _backKeyPressed; // the mouse's back button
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
                    else if (p.Captured && !p.TextInput && !_behind && _menu is { IsOpen: true })
                        Interlocked.Or(ref _panKeys, panBit);
                    return false;
                }

                if (p.VirtualKey == 0x1B)
                {
                    if (!p.Down)
                    {
                        _escHeld = false;
                        return false;
                    }
                    if (p.Repeat) return _escHeld;
                    if (!p.Captured || p.TextInput || _behind || _menu is not { IsOpen: true }) return false;
                    _escHeld = true;
                    _escPressed = true;
                    return true;
                }

                if (!p.Down || !p.Captured || _behind || _menu is not { IsOpen: true }) return false;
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
                if (p.VirtualKey == 0x05 && !p.Repeat)
                {
                    _backKeyPressed = true;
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
        RegisterShoppingPanel();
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
        _pictures.Dispose();
        _namePictures.Dispose();
        _g.Dispose();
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
            _askTerrainAgain = true;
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

    /// <summary>Once: the road and bridge last used get the new, wider size of the built-in style they came from, and the names
    /// of built-in styles are the new ones.</summary>
    private static bool WidenKeptStyles(PlannerClientConfig s)
    {
        const int current = 6;
        if (s.StyleSizes >= current) return false;
        var before = s.StyleSizes;
        s.StyleSizes = current;
        // The plot in hand is from before there were stairs. They only show where the plot is higher or lower than the ground.
        if (before < 2 && PlotProfile.TryParseData(s.CurrentPlotProfile, 0, out var plot) && plot is not null)
        {
            plot.Steps = GateSteps.Stairs;
            plot.SaveToConfig(s);
        }
        if (s.CurrentBoxes.Count == 0)
        {
            if (before < 1 && s.RoadWidthMetres == 3) s.RoadWidthMetres = 4;
        }
        else if (RoadProfile.FromConfig(s) is var road && RoadPreset.WidenKeptStyle(road, before))
            road.SaveToConfig(s);
        if (s.CurrentBridgeBoxes.Count > 0 && RoadProfile.BridgeFromConfig(s) is var bridge && RoadPreset.WidenKeptStyle(bridge, before))
            bridge.SaveToConfig(s);
        MovePonds(s);
        UseNewStyleNames(s);
        return true;
    }

    /// <summary>Ponds were styles of plots before they were something that lies in a plot. Those that the player saved, their variants
    /// and favorites, and the one in hand move along.</summary>
    private static void MovePonds(PlannerClientConfig s)
    {
        const string plots = "Plots", interiors = "Interiors";
        foreach (var raw in s.CustomPlotPresets.ToList())
        {
            if (!PlotPreset.TryParse(raw, 0, out var saved) || saved is not { Profile.IsPond: true }) continue;
            s.CustomPlotPresets.Remove(raw);
            s.CustomInteriors.Add(raw);
        }
        List<string> ponds = [.. s.CustomInteriors.Select(SavedName)];
        bool IsPond(string name) => IsOwnName(s, PlannerTool.Interiors, name, 1)
            || ponds.Exists(o => PlanStyle.Starts(name, o)) || (PlanStyle.Named(PlotPreset.BuiltInInteriors, name)?.Style is PlotStyle { IsPond: true } && !IsOwnName(s, PlannerTool.Plots, name, 1));

        // From the newest: what a pond was called before is a name of it too.
        for (var i = s.RenamedStyles.Count - 1; i >= 0; i--)
        {
            if (s.RenamedStyles[i].Split("::") is not [plots, var was, var name] || !IsPond(name)) continue;
            ponds.Add(was);
            s.RenamedStyles[i] = $"{interiors}::{was}::{name}";
        }
        foreach (var list in (List<string>[])[s.CustomVariants, s.StyleOrigins])
            Replace(list, kept => kept.Split("::") is [plots, var style, ..] && IsPond(style), kept => interiors + kept[plots.Length..]);
        foreach (var list in (List<string>[])[s.FavoriteStyles, s.FavoriteVariants, s.StyleVariants])
            Replace(list, kept => kept.StartsWith($"{plots}: ", StringComparison.Ordinal) && IsPond(kept[(plots.Length + 2)..]), kept => interiors + kept[plots.Length..]);

        if (!PlotProfile.TryParseData(s.CurrentPlotProfile, 0, out var now) || now is null) return;
        s.ActivePlotPreset = now.TakeInteriorFrom(s.ActivePlotPreset);
        now.SaveToConfig(s);
    }

    private void EnsureSelectedMaterialAllowed()
    {
        var all = _materials;
        if (all is null || all.Count == 0) return;
        var s = config.Value;
        var changed = WidenKeptStyles(s);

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
            var defaultSpec = RoadPreset.CanalBuiltInSpecs.First(p => p.Name == "Venetian Quay");
            var canalBoxes = RoadPreset.ResolveBuiltIn(defaultSpec, defaultSpec.Variants[0], all, IsMaterialAllowed, (byte)Math.Clamp(s.SelectedMaterial, 0, 255));
            var canalProfile = new RoadProfile((byte)Math.Clamp(s.SelectedMaterial, 0, 255), canalBoxes, levelElevation: true, sealEnds: s.SealCanalEnds);
            canalProfile.SaveToConfig(s);
            s.ActiveCanalPreset = defaultSpec.NameWith(defaultSpec.Variants[0]);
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

        // Seed default Arch Bridge preset on first load, or sanitize Survival unlocks.
        if (s.CurrentBridgeBoxes.Count == 0)
        {
            var defaultBrSpec = RoadPreset.BridgeBuiltInSpecs.First(p => p.Name == "Arch Bridge");
            var brBoxes = RoadPreset.ResolveBuiltIn(defaultBrSpec, defaultBrSpec.Variants[0], all, IsMaterialAllowed, (byte)Math.Clamp(s.SelectedMaterial, 0, 255));
            var brProfile = new RoadProfile((byte)Math.Clamp(s.SelectedMaterial, 0, 255), brBoxes, levelElevation: false, sealEnds: false, bridge: defaultBrSpec.Bridge ?? new BridgeSpec());
            brProfile.SaveToConfig(s);
            s.ActiveBridgePreset = defaultBrSpec.NameWith(defaultBrSpec.Variants[0]);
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
            var defaultPlotSpec = PlotPreset.BuiltInSpecs.First(p => p.Name == "Walled Estate");
            var plotProfile = PlotPreset.ResolveBuiltIn(defaultPlotSpec, defaultPlotSpec.Variants[0], all, IsMaterialAllowed, (byte)Math.Clamp(s.SelectedMaterial, 0, 255));
            plotProfile.SaveToConfig(s);
            s.ActivePlotPreset = defaultPlotSpec.NameWith(defaultPlotSpec.Variants[0]);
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
                if (b.MaterialId != 0 && !IsMaterialAllowed(b.MaterialId)) // a moat's is the stone around it
                {
                    plotProfile.PerimeterBoxes[i] = b with { MaterialId = 0 };
                    plotChanged = true;
                }
            }
            if (plotProfile.StepMaterial != 0 && !IsMaterialAllowed(plotProfile.StepMaterial))
            {
                plotProfile.StepMaterial = 0;
                plotChanged = true;
            }
            if (plotProfile.Pond is { } pond)
            {
                byte Allowed(byte material) => material == 0 || IsMaterialAllowed(material) ? material : (byte)0;
                var bed = Allowed(pond.PadMaterial);
                var next = pond.With(pond.FallbackMaterial, bed == 0 ? (byte)Math.Clamp(s.SelectedMaterial, 0, 255) : bed, Allowed(pond.PadFoundationMaterial), 0,
                    [.. pond.PerimeterBoxes.Select(b => b with { MaterialId = Allowed(b.MaterialId) })], null, null);
                if (!next.ContentEquals(pond))
                {
                    plotProfile.Pond = next;
                    plotChanged = true;
                }
            }
            if (plotProfile.Layout is { } layout)
                foreach (var fill in InteriorLayout.WithBlocks)
                    if (layout[fill] != 0 && !IsMaterialAllowed(layout[fill]))
                    {
                        layout[fill] = 0;
                        plotChanged = true;
                    }
            if (plotProfile.Walk is { } walk)
                foreach (var fill in CoveredWalk.WithBlocks)
                    if (walk[fill] != 0 && !IsMaterialAllowed(walk[fill]))
                    {
                        walk[fill] = 0;
                        plotChanged = true;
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
            if (_awaitingOpenScan || _scanning) RequestFreshMap();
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
        // What was just built is in this map, and no longer planned. The thread that draws forgets it once it sees the map.
        var built = Interlocked.Read(ref _terrainBuiltAt) != 0;
        _map = decoded;
        _scanStatus = null;
        if (!sameBase)
        {
            // The plan of the other base stays with the server.
            _planToTake = null;
            _clearPlanOnNextFrame = true;
            ResetViewToMap(decoded);
            RecallLevel(decoded);
        }
        _awaitingOpenScan = false;

        var cfg = config.Value;
        if (!sameBase && !cfg.ElevationRangeAuto &&
            (cfg.ElevationMaxMetres < decoded.MinElevMetres || cfg.ElevationMinMetres > decoded.MaxElevMetres))
        {
            cfg.ElevationRangeAuto = true;
        }
        _renderedContours = cfg.ShowContours;
        ShowPlannedGround(decoded, built ? null : _planned);
        _levelQuads3D = _buildLevel is { } level ? BirdsEyeCamera.BuildLevelLine(decoded, level) : [];
        var overlayCols = sameBase && !_clearPlanOnNextFrame ? CurrentOverlayColumns() : null;
        DrawMapPicture(decoded, overlayCols, logTiming: true);
        _blueprintQuads3D = Quads3D(decoded, overlayCols);
        if (sameBase && !_clearPlanOnNextFrame && HasAnyActivePlan())
            SchedulePreview(immediate: true);
    }

    public void OnNetworkSnapshot(NetworkSnapshot snapshot)
    {
        if (snapshot.First) _networkParts = [];
        _networkParts.AddRange(snapshot.Items);
        if (!snapshot.Last) return;
        var items = _networkParts;
        _networkParts = [];
        FollowRenames(config.Value, items);
        UseNewStyleNames(config.Value, items);
        _networkItems = items;
        _builtItemsChanged = true;
    }

    public void OnKeptPlan(KeptPlanResult plan) => _keptPlan = plan;

    /// <summary>Puts the plan that the server kept on the map again, unless there is one already.</summary>
    private void TakeKeptPlan()
    {
        if (_keptPlan is not { } kept || _map is not { } map || map.Snapshot.Seq != kept.Seq) return;
        _keptPlan = null;
        _groundToTake = kept.Ground;
        if (TotalWaypointCount() > 0 || kept.Chains.Count + kept.Plots.Count == 0) return;
        _chains.AddRange(kept.Chains);
        _plots.AddRange(kept.Plots);
        _serverHasPlan = true;
        log.Info($"the plan of this base is back: {kept.Chains.Count} lines, {kept.Plots.Count} plots");
        OnPlanEdited(immediatePreview: true);
    }

    public void OnRoadPreview(RoadPreviewResult result)
    {
        if ((result.Seq & TerrainSeq) != 0)
        {
            OnTerrainPreview(result);
            return;
        }
        if (result.Seq != (uint)Volatile.Read(ref _previewSeq))
            return;
        _preview = result;
        _previewLoading = false;
    }

    public void OnRoadBuild(RoadBuildResult result)
    {
        if (result.Seq != (uint)Volatile.Read(ref _buildSeq))
            return;
        _building = false;
        _undoCount = result.UndoCount;
        SetFeedback(result.Message, isError: !result.Ok);
        _lastBuild = new LastBuild(result.Message, result.Ok);
        if (_menu is not { IsOpen: true })
            Hud.Toast(result.Message, result.Ok ? ToastKind.Success : ToastKind.Warning);

        if (result.Ok)
        {
            if (_buildsPlan)
            {
                _clearPlanOnNextFrame = true;
                if (result.Rest is { } rest) _planToTake = new PlanToTake(rest, KeepOthers: false, GoesOn: true);
            }
            if (_buildsTerrain) Interlocked.Exchange(ref _terrainBuiltAt, Environment.TickCount64);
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
        _lastBuild = new LastBuild(result.Message, result.Ok);
        if (_menu is not { IsOpen: true })
            Hud.Toast(result.Message, result.Ok ? ToastKind.Success : ToastKind.Warning);

        if (result.Ok)
        {
            if (result.Plan is { } before) _planToTake = new PlanToTake(before, KeepOthers: true, result.GoesOn);
            RequestFreshMap();
        }
    }

    /// <summary>Something for the server couldn't be sent, so there is no answer to wait for.</summary>
    public void OnNotSent()
    {
        _scanning = false;
        if (_building) StopWaiting("The server can't be reached right now.");
    }

    private uint StartWork(bool plan, bool terrain = false)
    {
        _buildsPlan = plan;
        _buildsTerrain = terrain;
        Interlocked.Exchange(ref _workUntilMs, Environment.TickCount64 + 180_000); // far longer than the largest build takes
        _building = true;
        return (uint)Interlocked.Increment(ref _buildSeq);
    }

    private void StopWaiting(string why)
    {
        _building = false;
        SetFeedback(why, isError: true);
        log.Info($"stopped waiting for the server: {why}");
    }

    /// <summary>What belongs to the world the player was in, and answers that won't come any more.</summary>
    private void FollowWorld()
    {
        var session = Client.ClientWorldSession;
        if (_worldSession is { } last && last != session)
        {
            _building = false;
            _scanning = false;
            _lastBuild = null;
            _undoCount = 0;
            _networkItems = [];
            _map = null;
            _basePixels = null;
            _keptPlan = null;
            _planToTake = null;
            _shopping = null;
            _shopDone = false;
            _clearPlanOnNextFrame = true;
            _planned = null;
            _groundToTake = null;
            _dropTerrain = true;
        }
        _worldSession = session;
        if (_building && Environment.TickCount64 > Interlocked.Read(ref _workUntilMs))
            StopWaiting("The server didn't answer. Refresh the map to see what is built.");
    }

    public void OnNotice(Notice notice)
    {
        log.Info($"server says: {notice.Text}");
        Hud.Toast(notice.Text, (ToastKind)notice.Kind);
    }

    public void OpenFromCommand()
    {
        if (_menu is not { } menu) return;
        if (menu.IsOpen) _closeRequested = true;
        else OpenMenu();
    }

    /// <summary>Called on render frames and server state updates so Tab / LT tracks the held hammer immediately.</summary>
    public void Follow()
    {
        FollowWorld();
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

        TellPinned();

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
            if (!_behind && Environment.TickCount64 - Interlocked.Read(ref _openedAt) > 250)
                _closeRequested = true;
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
        ShowPlannedGround(map, PlannedNow(map));
        _levelQuads3D = _buildLevel is { } level ? BirdsEyeCamera.BuildLevelLine(map, level) : [];
        RecomputeFootprintAndComposite(map, logTiming: true);
    }

    /// <summary>The map with the planned ground, for the flat map and for the 3D view.</summary>
    private void ShowPlannedGround(DecodedMap map, PlannedGround? planned)
    {
        _planned = planned;
        _basePixels = RenderBase(map, planned, _resourceClassLookup = BuildResourceClassLookup());
        _terrainQuads3D = BirdsEyeCamera.Available ? BirdsEyeCamera.BuildTerrainQuads(map, planned) : [];
    }

    /// <summary>The map without a city plan on it. Also called from other threads than the one that draws.</summary>
    private byte[] RenderBase(DecodedMap map, PlannedGround? planned, SurfaceResourceKind[] resLookup)
    {
        var cfg = config.Value;
        var (elevMin, elevMax) = ActiveElevationRange(map, cfg);
        return TopoRenderer.RenderBasePixels(
            map,
            cfg.ShowContours,
            (MapInfoView)Math.Clamp(cfg.MapInfoView, 0, 3),
            cfg.ShowHazards,
            m => resLookup[m],
            elevMin,
            elevMax,
            _buildLevel,
            planned);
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

    private void SelectBuiltNetworkItem(long entryId)
    {
        if (FindNetworkItem(entryId) is not { } item) return;
        LoadBuiltNetworkItemForEdit(item);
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

    private bool IsSelectedBuiltItem()
    {
        if (_selPlanKind == SelectedPlanKind.Chain && _selPlanIdx >= 0 && _selPlanIdx < _chains.Count)
            return _chains[_selPlanIdx].ReplacingEntryId != 0;
        if (_selPlanKind == SelectedPlanKind.Plot && _selPlanIdx >= 0 && _selPlanIdx < _plots.Count)
            return _plots[_selPlanIdx].ReplacingEntryId != 0;
        return false;
    }

    /// <summary>The whole plan is one built item that was clicked and not changed: there is nothing to build.</summary>
    private bool IsOnlyUntouchedBuiltEdit() =>
        _loadedUntouchedEntryId != 0 && _chains.Count + _plots.Count == 1 &&
        (_chains.Count == 1 ? _chains[0].ReplacingEntryId : _plots[0].ReplacingEntryId) == _loadedUntouchedEntryId;

    private void SetActiveTool(PlannerTool next)
    {
        // Choosing a tool, also the one in hand, means drawing something new.
        if (IsEditing) EndEditing(config.Value);
        _selectMode = false;
        LeaveTerrain();
        _drawTool = null;
        if (_tool == next) return;
        // Finish any open chain or polygon smoothly when switching tools so mixed blueprints flow effortlessly.
        FinishActiveChain();
        FinishActivePlot();
        _tool = next;
        _picker = Picker.None;
        CancelNodeDrag();
        CancelCutawayDrag();
    }

    private void SelectPlanItem(SelectedPlanKind kind, int idx)
    {
        _selPlanKind = kind;
        _selPlanIdx = idx;
        _styleEditedSinceSelect = false;
    }

    /// <summary>Selects a planned item for editing, and takes a built one that was only looked at out of the plan again.</summary>
    private void SelectAndSyncPlanItem(SelectedPlanKind kind, int idx)
    {
        object item = kind == SelectedPlanKind.Plot ? _plots[idx] : _chains[idx];
        if (_loadedUntouchedEntryId != 0 && ReplacingId(item) != _loadedUntouchedEntryId)
        {
            DiscardUntouchedLoadedEdit();
            idx = item is PlannedPlot plot ? _plots.IndexOf(plot) : _chains.IndexOf((PlannedChain)item);
            OnPlanEdited(immediatePreview: true, onlyLooked: true);
        }
        SelectPlanItem(kind, idx);
        HoldTool(ToolOf(item));
    }

    private void ClearPlanSelection()
    {
        _selPlanKind = SelectedPlanKind.None;
        _selPlanIdx = -1;
        _styleEditedSinceSelect = false;
    }

    private void LoadBuiltNetworkItemForEdit(BuiltNetworkItem built)
    {
        if (_building || built.Locked) return;
        // If the player clicked a previous built edge just to inspect without modifying it, put it back cleanly.
        DiscardUntouchedLoadedEdit();
        FinishActiveChain();
        FinishActivePlot();

        if (built.Plot is { } pp)
        {
            var clone = pp.Clone();
            clone.ReplacingEntryId = built.EntryId;
            _plots.Add(clone);
            HoldTool(PlannerTool.Plots);
            SelectPlanItem(SelectedPlanKind.Plot, _plots.Count - 1);
        }
        else if (built.Chain is { } pc)
        {
            var clone = pc.Clone();
            clone.ReplacingEntryId = built.EntryId;
            clone.Reach = PlannedChain.Whole;
            _chains.Add(clone);
            HoldTool(ToolOf(clone.Profile));
            SelectPlanItem(SelectedPlanKind.Chain, _chains.Count - 1);
        }
        else
        {
            return;
        }
        _loadedUntouchedEntryId = built.EntryId;
        OnPlanEdited(immediatePreview: true, onlyLooked: true);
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
            name = _plots[_selPlanIdx].Label;
            _plots.RemoveAt(_selPlanIdx);
        }

        if (entryId == 0) return;
        if (_loadedUntouchedEntryId == entryId) _loadedUntouchedEntryId = 0;
        CancelNodeDrag();
        ClearPlanSelection();
        DropFinished();
        OnPlanEdited(immediatePreview: false);

        var seq = StartWork(plan: false);
        SetFeedback($"Removing {name}...", isError: false);
        var req = new NetworkRemoveRequest(seq, entryId, config.Value.GiveBackToChests);
        Client.Post(() => requestNetworkRemove(req));
    }

    private void DeleteSelectedPlanItem()
    {
        if (IsSelectedBuiltItem())
        {
            if (!_building) RemoveSelectedBuiltItemFromWorld();
            return;
        }
        CancelSelectedPlanItem();
    }

    private void CancelSelectedPlanItem()
    {
        CancelNodeDrag();
        if (IsJustDrawn && _selPlanKind == SelectedPlanKind.Chain)
        {
            // The whole line goes, with the bridges in it.
            _chains.RemoveAll(_line.Contains);
            _line.Clear();
            _activeChain = null;
            _pendingBend = null;
            ClearPlanSelection();
            DropFinished();
            OnPlanEdited(immediatePreview: true);
            return;
        }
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
            DropFinished();
            OnPlanEdited(immediatePreview: true);
        }
        else if (_selPlanKind == SelectedPlanKind.Plot && _selPlanIdx >= 0 && _selPlanIdx < _plots.Count)
        {
            if (_plots[_selPlanIdx].ReplacingEntryId == _loadedUntouchedEntryId)
                _loadedUntouchedEntryId = 0;
            _plots.RemoveAt(_selPlanIdx);
            ClearPlanSelection();
            DropFinished();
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
        if (_building || !HasAnyActivePlan() || (IsOnlyUntouchedBuiltEdit() && !_chains.Any(IsPartBuilt))) return false;
        if (_preview is not { Ok: true } p) return false;
        if (p.CellsToPlace == 0 && p.CellsToCarve == 0 && p.WaterCellsToFill == 0) return false;
        if (p.Creative || _state?.Creative == true) return true;
        return p.AllAffordable || p.Stage is not null;
    }

    private bool WillCraftOnBuild()
    {
        if (_preview is not { Ok: true } p) return false;
        if (p.Creative || _state?.Creative == true) return false;
        return p.AllAffordable && p.AnyNeedsCraft;
    }

    private void TriggerBuildRoad()
    {
        // Just after opening, the plan on the map may be another base's.
        if (_awaitingOpenScan || !CanBuildNow()) return;
        // What the button says is for the plan as it was before the last change.
        if (_previewLoading && StageNow() is not null)
        {
            SetFeedback("Still working out how much you can build. Try again in a moment.", isError: false);
            return;
        }
        var s = config.Value;
        // The rest of a built one that was clicked is worth building, also if nothing was changed.
        if (_loadedUntouchedEntryId != 0 && _chains.Any(c => IsOnlyUntouched(c) && IsPartBuilt(c))) _loadedUntouchedEntryId = 0;
        EndEditing(s);

        var chainCopy = new List<PlannedChain>(_chains.Count);
        foreach (var pc in _chains)
            if (pc.Chain.Points.Count >= 2) chainCopy.Add(pc.Clone());

        var plotCopy = new List<PlannedPlot>(_plots.Count);
        foreach (var pp in _plots)
            if (pp.Shape.Points.Count >= 3) plotCopy.Add(pp.Clone());

        if (chainCopy.Count == 0 && plotCopy.Count == 0) return;

        var seq = StartWork(plan: true);
        var hasRoads = chainCopy.Any(c => !c.Profile.HasWater && !c.Profile.LevelElevation && !c.Profile.IsBridge);
        var hasCanals = chainCopy.Any(c => c.Profile.HasWater || c.Profile.LevelElevation);
        var hasBridges = chainCopy.Any(c => c.Profile.IsBridge);
        var hasPlots = plotCopy.Count > 0;
        var kinds = (hasRoads ? 1 : 0) + (hasCanals ? 1 : 0) + (hasBridges ? 1 : 0) + (hasPlots ? 1 : 0);
        var verb = _chains.Any(IsChange) || _plots.Any(IsChange) ? "Rebuilding" : "Building";
        SetFeedback(kinds > 1 ? $"{verb} city plan..." : hasBridges ? $"{verb} bridge..." : hasCanals ? $"{verb} canal..." : hasPlots ? $"{verb} plot..." : $"{verb} road...", isError: false);

        var req = new BlueprintBuildRequest(seq, s.GiveBackToChests, chainCopy, plotCopy, Part: StageNow() is not null);
        Client.Post(() => requestBuild(req));
    }

    private void TriggerUndoBuild()
    {
        if (_building || _undoCount <= 0) return;
        _cleared = null;
        var seq = StartWork(plan: false);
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
            if (_chains.Count >= RoadWire.MaxChains) return;
            var chain = new RoadChain();
            chain.Points.Add(pt);
            var prof = ActiveProfile(s).Clone();
            _activeChain = new PlannedChain(prof, false, chain, StyleLabel(s, _tool), heightCells: HeightFor(s, _tool), level: _buildLevel);
            if (_tool == PlannerTool.Roads) GiveGround(s, _activeChain);
            _chains.Add(_activeChain);
            _line.Clear();
            _line.Add(_activeChain);
            ClearPlanSelection();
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
                tail, segControl, pt, map, RoadLine(map, _activeChain), _footprint,
                s.AutoBridgeEnabled, s.AutoBridgeRavines, s.AutoBridgeRavineDepthMetres,
                roadHalfWidthCells: (int)MathF.Ceiling(_activeChain.Profile.MaxOuterCells));

            if (pieces.Count > 1 || (pieces.Count == 1 && pieces[0].IsBridge))
            {
                var roadProf = _activeChain.Profile;
                var (roadHug, roadHeight, roadLevelEnds, roadLevel) = (_activeChain.HugTerrain, _activeChain.HeightCells, _activeChain.LevelEnds, _activeChain.Level);
                var roadStyle = _activeChain.StyleName;
                var bridgeProfBase = RoadProfile.BridgeFromConfig(s);
                if (s.AutoBridgeMatchWidth)
                    bridgeProfBase = bridgeProfBase.WithAutoWidth(roadProf.RoadwayHalfCells());
                var bridgeStyle = StyleLabel(s, PlannerTool.Bridges);

                var currentRoad = _activeChain;

                for (var pi = 0; pi < pieces.Count; pi++)
                {
                    var piece = pieces[pi];
                    if (!piece.IsBridge)
                    {
                        if (pi == 0 && currentRoad is not null && currentRoad.Chain.Points.Count < RoadWire.MaxPointsPerChain)
                        {
                            currentRoad.Chain.Points.Add(piece.B);
                            currentRoad.Chain.Controls.Add(piece.Control);
                        }
                        else if (_chains.Count < RoadWire.MaxChains)
                        {
                            var rc = new RoadChain([piece.A, piece.B], [piece.Control]);
                            currentRoad = new PlannedChain(roadProf.Clone(), roadHug, rc, roadStyle, heightCells: roadHeight, levelEnds: roadLevelEnds, level: roadLevel);
                            _chains.Add(currentRoad);
                            _line.Add(currentRoad);
                        }
                    }
                    else
                    {
                        // If the active road only had 1 anchor point (bridge started immediately at tail), drop the empty 1-pt stub.
                        if (pi == 0 && currentRoad is not null && currentRoad.Chain.Points.Count < 2)
                            _chains.Remove(currentRoad);
                        currentRoad = null;

                        if (_chains.Count < RoadWire.MaxChains)
                        {
                            var bc = new RoadChain([piece.A, piece.B], [piece.Control]);
                            var bridgeChain = new PlannedChain(bridgeProfBase.Clone(), hugTerrain: false, bc, bridgeStyle, level: roadLevel);
                            _chains.Add(bridgeChain);
                            _line.Add(bridgeChain);
                        }
                    }
                }

                // Keep the trailing Road chain active so the player can seamlessly keep clicking past the bridge!
                _activeChain = currentRoad;
                if (currentRoad is null) EditJustDrawn();
                OnPlanEdited(immediatePreview: true);
                return;
            }
        }

        if (active.Points.Count >= RoadWire.MaxPointsPerChain) return;
        active.Points.Add(pt);
        active.Controls.Add(segControl);
        OnPlanEdited(immediatePreview: true);
    }

    /// <param name="edit">Keep what was drawn selected, so a change of style goes to it.</param>
    private bool FinishActiveChain(bool edit = false)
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
        if (edit) EditJustDrawn();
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

            var styleName = StyleLabel(s, PlannerTool.Plots);
            _plots.Add(new PlannedPlot(PlotProfile.FromConfig(s).Clone(), PlotShape.FromRectangle(a, pt), styleName, level: _buildLevel));
            _activePlotPoints.Clear();
            EditJustDrawn();
            OnPlanEdited(immediatePreview: true);
            return;
        }

        // Polygon mode: clicking near the first corner after 3+ vertices closes the polygon cleanly.
        if (_activePlotPoints.Count >= 3)
        {
            var first = _activePlotPoints[0];
            if (Math.Abs(pt.CellX - first.CellX) <= 2 && Math.Abs(pt.CellZ - first.CellZ) <= 2)
            {
                FinishActivePlot(edit: true);
                return;
            }
        }
        if (_activePlotPoints.Count == 0 && _plots.Count >= PlotWire.MaxPlots) return;
        if (_activePlotPoints.Count > 0 && _activePlotPoints[^1] == pt) return;
        if (_activePlotPoints.Count >= PlotWire.MaxPointsPerPlot) return;
        _activePlotPoints.Add(pt);
    }

    private bool FinishActivePlot(bool edit = false)
    {
        if (_activePlotPoints.Count >= 3)
        {
            var poly = new PlotShape(false, [.. _activePlotPoints]);
            _activePlotPoints.Clear();
            if (PlotGeometry.PolygonAreaCells(poly.Points) >= 1f)
            {
                var s = config.Value;
                var styleName = StyleLabel(s, PlannerTool.Plots);
                _plots.Add(new PlannedPlot(PlotProfile.FromConfig(s).Clone(), poly, styleName, level: _buildLevel));
                if (edit) EditJustDrawn();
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

    /// <summary>Whether the plan has something to take back. If not, Ctrl+Z undoes the last build.</summary>
    private bool HasPlanToUndo() => CanUndoClear || (TotalWaypointCount() > 0 && !IsOnlyUntouchedBuiltEdit() && !UndoesPart);

    /// <summary>The plan is what is left after a part was built, so that part is what there is to take back.</summary>
    private bool UndoesPart => _asLeft && _undoCount > 0 && _activePlotPoints.Count == 0 && _pendingBend is null;

    private void UndoLastPoint()
    {
        if (_building) return;
        CancelNodeDrag();
        if (CanUndoClear)
        {
            UndoClear();
            return;
        }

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

        if (IsEditing) EndEditing(config.Value);
        if ((_tool == PlannerTool.Plots && TakeLastPlot()) || TakeLastPoint() || TakeLastPlot() || _chains.Count + _plots.Count > 0)
        {
            ClearPlanSelection();
            DropFinished();
            OnPlanEdited(immediatePreview: true);
        }

        // What is finished is only in the plan for the others, and goes with the last of them.
        bool TakeLastPlot()
        {
            var i = _plots.FindLastIndex(p => BuiltPart(p) == 0);
            if (i >= 0) _plots.RemoveAt(i);
            return i >= 0;
        }

        bool TakeLastPoint()
        {
            while (_chains.FindLastIndex(c => BuiltPart(c) == 0 || IsPartBuilt(c)) is >= 0 and var i)
            {
                var last = _chains[i].Chain;
                var hadPoints = last.Points.Count > 0;
                // A built one that is being changed goes back to how it is built.
                var isBuilt = _chains[i].ReplacingEntryId != 0;
                if (hadPoints && !isBuilt)
                {
                    last.Points.RemoveAt(last.Points.Count - 1);
                    if (last.Controls.Count > 0)
                        last.Controls.RemoveAt(last.Controls.Count - 1);
                }
                if (isBuilt || last.Points.Count < 2)
                    _chains.RemoveAt(i);
                if (isBuilt || hadPoints) return true;
            }
            return false;
        }
    }

    private (List<PlannedChain> Chains, List<PlannedPlot> Plots)? _cleared; // what Clear took away, until something is built or undone
    private bool CanUndoClear => _cleared is not null && TotalWaypointCount() == 0;

    private void ClearRoadPlan()
    {
        if (_building || TotalWaypointCount() == 0) return;
        DiscardUntouchedLoadedEdit();
        var chains = _chains.Where(c => c.Chain.Points.Count >= 2).ToList();
        List<PlannedPlot> plots = [.. _plots];
        ClearRoadPlanInternal(rerender: true, allTools: true);
        DropKeptPlan();
        if (chains.Count + plots.Count > 0) _cleared = (chains, plots);
    }

    private void UndoClear()
    {
        if (_cleared is not { } was) return;
        _cleared = null;
        _chains.AddRange(was.Chains);
        _plots.AddRange(was.Plots);
        OnPlanEdited(immediatePreview: true);
    }

    private void ClearRoadPlanInternal(bool rerender, bool allTools = true)
    {
        CancelNodeDrag();
        ClearPlanSelection();
        _loadedUntouchedEntryId = 0;
        _cleared = null;
        _asLeft = false;
        _line.Clear();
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
        if (rerender && _map is { } map) DrawMapPicture(map, null);
        _blueprintQuads3D = [.. _levelQuads3D, .. _terrainQuads3D];
    }

    private BirdsEyeCamera.BlueprintQuad3D[] Quads3D(DecodedMap map, IReadOnlyDictionary<(int X, int Z), RoadCell>? overlay) =>
        [.. BirdsEyeCamera.BuildBlueprintQuads(map, overlay), .. _levelQuads3D, .. _terrainQuads3D];

    private void RebuildCombinedFootprint(DecodedMap map)
    {
        _builtItemsChanged = false;
        CompareWithBuilt();
        var surface = SurfaceWithoutEdited(map);
        _plotFootprint = _plots.Count > 0 ? PlotGeometry.RasterizeMulti(_plots, surface, levels: true) : default;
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
        _footprint = default;
        if (_chains.Count > 0)
        {
            var roads = new List<PlannedChain>();
            foreach (var item in _networkItems)
                if (item.Chain is { } road && RoadGeometry.IsPlainRoad(road.Profile) && !IsEntryBeingEdited(item.EntryId))
                    roads.Add(road);
            _footprint = RoadGeometry.RasterizeMulti(_chains, surface, isOpenCanalEnd: isOpenCanalEnd, meet: roads, levels: true, plots: _plots);
            _footprint = RoadGeometry.JoinBuiltRoads(_footprint, _chains, roads, surface);
        }

        var totalCols = (_plotFootprint.Columns?.Count ?? 0) + (_footprint.Columns?.Count ?? 0);
        if (totalCols == 0)
        {
            _combinedOverlay = null;
            return;
        }

        var built = BuiltColumns(map);
        var merged = new Dictionary<(int X, int Z), RoadCell>(totalCols);
        // What is built already isn't shown as planned.
        if (_plotFootprint.Columns is not null)
        {
            var there = _plots.Select(BuiltColumnsOf).ToArray();
            foreach (var (key, pcol) in _plotFootprint.Columns)
                if (there[pcol.PlotIndex]?.Invoke(key) != true)
                    merged[key] = new RoadCell(pcol.SurfaceY, pcol.SignedEdgeDistCells, pcol.Zone, false, OnBuilt: built.Contains(key));
        }
        if (_footprint.Columns is not null)
        {
            var there = _chains.Select(BuiltColumnsOf).ToArray();
            foreach (var (key, mcol) in _footprint.Columns)
            {
                if (there[mcol.Primary.ChainIndex]?.Invoke(key) == true) merged.Remove(key);
                else merged[key] = mcol.Primary with { OnBuilt = built.Contains(key) };
            }
        }
        _combinedOverlay = merged;
    }

    /// <summary>The surface on the map, without what the built items that are being edited were raised or sunken by: the new
    /// ones stand on the ground that was there before. And without the roofs of the others, as new roads go below those.</summary>
    private Func<int, int, float?> SurfaceWithoutEdited(DecodedMap map)
    {
        var lift = new Dictionary<(int X, int Z), float>();
        foreach (var item in _networkItems)
        {
            if (!IsEntryBeingEdited(item.EntryId))
            {
                AddRoof(lift, item);
                continue;
            }
            if (item.Chain is { HeightCells: not 0 } chain && RoadGeometry.RasterizeMulti([chain], (_, _) => 0f).Columns is { } road)
                foreach (var (key, col) in road) lift[key] = col.Primary.SurfaceY;
            if (item.Plot is { Profile: { ElevationOffsetCells: not 0 } or { Pond: not null } or { Layout: not null } or { Walk: not null } } plot && PlotGeometry.RasterizeMulti([plot], (_, _) => 0f).Columns is { } pad)
                foreach (var (key, col) in pad) lift[key] = col.Over is { } over ? col.PadY + over[^1].To + 1 : plot.Profile.IsPond || col.Inner || col.Part == PlotPart.Laid ? col.SurfaceY : plot.Profile.ElevationOffsetCells;
        }
        return Lowered(map, lift);
    }

    private static Func<int, int, float?> Lowered(DecodedMap map, Dictionary<(int X, int Z), float> by) =>
        by.Count == 0 ? map.SampleWorldSurfaceCellY : (x, z) => map.SampleWorldSurfaceCellY(x, z) - by.GetValueOrDefault((x, z));

    private readonly ConditionalWeakTable<object, Dictionary<(int X, int Z), float>> _roofsOfBuilt = [];

    /// <summary>Adds how high the posts, arches and roof of a built road stand above the road itself, and those in a plot above its floor.
    /// Kept for each, as every change to the plan asks for all of them.</summary>
    private void AddRoof(Dictionary<(int X, int Z), float> lift, BuiltNetworkItem item)
    {
        if (item.Plot is not { Profile.HasRoofs: true } && !(item.Chain is { } road && road.Profile.Boxes.Exists(road.Profile.StandsOnRoad))) return;
        foreach (var (key, above) in _roofsOfBuilt.GetValue((object?)item.Plot ?? item.Chain!, _ => RoofOf(item))) lift[key] = above;
    }

    private static Dictionary<(int X, int Z), float> RoofOf(BuiltNetworkItem item)
    {
        var lift = new Dictionary<(int X, int Z), float>();
        if (item.Plot is { Profile.HasRoofs: true } plot && PlotGeometry.RasterizeMulti([plot], (_, _) => 0f).Columns is { } floor)
            foreach (var (key, at) in floor)
                if (at.Over is { } over) lift[key] = over[^1].To - at.FloorTop;
        if (item.Chain is not { } road || !road.Profile.Boxes.Exists(road.Profile.StandsOnRoad) ||
            PartSpans.Lay(RoadGeometry.RasterizeMulti([road], (_, _) => 0f), [road]).Columns is not { } columns) return lift;
        foreach (var (key, col) in columns)
            if (PartSpans.RoofOver(road.Profile, col.Primary) is > 0 and var above) lift[key] = above;
        return lift;
    }

    private (DecodedMap Map, object Items, Func<int, int, float?> At)? _roadSurface;

    /// <summary>The surface on the map without the roofs of built roads: where a road that ends at one meets it. Kept, as it
    /// is asked for in every frame while a road is drawn.</summary>
    private Func<int, int, float?> RoadSurface(DecodedMap map)
    {
        var items = _networkItems;
        if (_roadSurface is { } kept && ReferenceEquals(kept.Map, map) && ReferenceEquals(kept.Items, items)) return kept.At;
        var lift = new Dictionary<(int X, int Z), float>();
        foreach (var item in items) AddRoof(lift, item);
        var surface = Lowered(map, lift);
        _roadSurface = (map, items, surface);
        return surface;
    }

    /// <summary>How high a road's ends are, for the bridges on it.</summary>
    private Func<int, int, float?> RoadLine(DecodedMap map, PlannedChain road) => road.Level is { } level ? (_, _) => level : RoadSurface(map);

    private HashSet<(int X, int Z)> _builtColumns = [];
    private object? _builtColumnsFor;

    /// <summary>Where City Planner has built before. The map shows it as buildings, but a new plan may cut it.</summary>
    private HashSet<(int X, int Z)> BuiltColumns(DecodedMap map)
    {
        var items = _networkItems;
        if (ReferenceEquals(_builtColumnsFor, items)) return _builtColumns;
        _builtColumnsFor = items;
        _builtColumns = [];
        var chains = new List<PlannedChain>();
        var plots = new List<PlannedPlot>();
        foreach (var item in items)
        {
            if (item.Chain is { } chain) chains.Add(chain);
            if (item.Plot is { } plot) plots.Add(plot);
        }
        if (chains.Count > 0 && RoadGeometry.RasterizeMulti(chains, map.SampleWorldSurfaceCellY, levels: true).Columns is { } a) _builtColumns.UnionWith(a.Keys);
        if (plots.Count > 0 && PlotGeometry.RasterizeMulti(plots, map.SampleWorldSurfaceCellY, levels: true).Columns is { } b) _builtColumns.UnionWith(b.Keys);
        return _builtColumns;
    }

    /// <param name="onlyLooked">A built item was clicked or let go, and nothing changed.</param>
    private void OnPlanEdited(bool immediatePreview, bool recompositePng = true, bool onlyLooked = false)
    {
        if (!onlyLooked) _asLeft = false;
        if (IsDraggingHandle) _dragChanged = true;
        if (_map is { } map)
        {
            RebuildCombinedFootprint(map);
            if (recompositePng) DrawMapPicture(map, _combinedOverlay);
            _blueprintQuads3D = Quads3D(map, _combinedOverlay);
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
            DropKeptPlan();
        }
    }

    /// <summary>The player took the plan away, so the server doesn't keep it either.</summary>
    private void DropKeptPlan()
    {
        if (!_serverHasPlan) return;
        if (_awaitingOpenScan)
        {
            _dropWhenMapIsHere = true;
            return;
        }
        _serverHasPlan = false;
        var req = new BlueprintPreviewRequest((uint)Volatile.Read(ref _previewSeq), [], []);
        Client.Post(() => requestPreview(req));
    }

    private void RecomputeFootprintAndComposite(DecodedMap map, bool logTiming)
    {
        RebuildCombinedFootprint(map);
        DrawMapPicture(map, _combinedOverlay, logTiming);
        _blueprintQuads3D = Quads3D(map, _combinedOverlay);
    }

    /// <summary>Makes the map's picture with the plan on it. Without a plan the one that is there stays.</summary>
    private void DrawMapPicture(DecodedMap map, IReadOnlyDictionary<(int X, int Z), RoadCell>? plan, bool logTiming = false)
    {
        Interlocked.Increment(ref _mapPictureNo);
        if (_basePixels is not { } pixels) return;
        var plain = plan is null || plan.Count == 0;
        if (plain && ReferenceEquals(_plainPixels, pixels)) return;
        _pendingPng = TopoRenderer.EncodeWithOverlay(map, pixels, plan, log, logTiming);
        _plainPixels = plain ? pixels : null;
    }

    private void SchedulePreview(bool immediate)
    {
        var now = Environment.TickCount64;
        _previewDueMs = immediate ? now : now + 160;
        _previewLoading = true;
    }

    private void PumpDebouncedPreview()
    {
        // The server keeps a plan for the base that the player is in. Until the map of it is there, this may be the plan of
        // the one before, so nothing is sent or taken.
        if (_awaitingOpenScan && _map is not null) return;
        if (_clearPlanOnNextFrame)
        {
            _clearPlanOnNextFrame = false;
            _serverHasPlan = _dropWhenMapIsHere = false;
            ClearRoadPlanInternal(rerender: false, allTools: true);
        }
        if (_map is null) return;
        if (_dropWhenMapIsHere)
        {
            _dropWhenMapIsHere = false;
            if (_keptPlan is { } kept) _keptPlan = kept with { Chains = [], Plots = [] }; // sent before the server knew
            DropKeptPlan();
        }
        TakePlan();
        TakeKeptPlan();
        if (_builtItemsChanged)
        {
            _builtItemsChanged = false;
            if (_map is { } map && (_chains.Any(c => c.ReplacingEntryId != 0) || _plots.Any(p => p.ReplacingEntryId != 0)))
                RecomputeFootprintAndComposite(map, logTiming: false);
        }

        if (_previewDueMs != 0 && Environment.TickCount64 >= _previewDueMs) SendPreview();
    }

    private void SendPreview()
    {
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

        _serverHasPlan = true;
        // The rest of a built one is a plan, also if it was only clicked: it can be built, and the list shows what it takes.
        var untouched = _chains.Any(c => IsOnlyUntouched(c) && IsPartBuilt(c)) ? 0 : _loadedUntouchedEntryId;
        var req = new BlueprintPreviewRequest(seq, chainCopy, plotCopy, untouched);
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
