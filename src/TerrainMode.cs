using System.Diagnostics;
using System.Numerics;
using Kiln;

namespace CityPlanner;

/// <summary>The Terrain tool on the client: brushes on the map that plan the ground's height, and what they show. The heights
/// themselves are in <see cref="TerrainPlan"/>; its buttons and panels are in TerrainPage.cs. All of it runs on the thread that
/// draws, but for what comes from the server.</summary>
internal sealed partial class PlannerMode
{
    private const uint TerrainSeq = 0x80000000; // marks the previews of terrain, which share their answer with the city plan's

    private static readonly float[] BrushSizes = [1, 2, 3, 4, 6, 8, 10, 12, 16, 20, 24, 32, 40]; // metres
    private static readonly float[] StrokeSteps = [0.25f, 0.5f, 1, 1.5f, 2, 3, 4, 5, 6, 8, 10];
    private static readonly float[] SmoothBy = [0.2f, 0.45f, 0.85f];

    private bool _terrainMode;          // the Terrain tool is in hand
    private TerrainPlan? _terrain;
    private TerrainPlan? _clearedTerrain; // what Clear took away, until something new is planned
    private (DecodedMap? Map, object? Built) _terrainOf; // what the plan's ground was read from

    private float? _levelTo;            // Level's height, in world cells
    private string _levelToOf = "";     // and the base it is for
    private bool _pickingHeight;        // the next click on the map gives it
    private bool _strokeByPad;
    private bool _strokeTurned;         // begun with Shift, so it goes the other way
    private long _stayedAt;
    private Vector2? _brushAt;          // the pointer on the map, in world cells with fractions

    private volatile TerrainRequest? _groundToTake; // what the server kept of this base's plan, until it's on the map again
    private bool _serverHasGround;                  // the server keeps the plan that is here, as far as is known
    private volatile bool _dropTerrain;
    private long _terrainBuiltAt;       // built, and not on the map yet; 0 otherwise
    private volatile bool _buildsTerrain;

    // ---- the tool ----

    /// <summary>Clicks on the map shape the ground.</summary>
    private bool ShapesGround => _terrainMode && !_pickingLevel;

    private bool InStroke => _terrain is { InStroke: true } && !IsPlacing;

    /// <summary>The tool's options lie on the map, and there is no panel on the left.</summary>
    private bool TerrainBarShown => _terrainMode && (config.Value.TerrainBar || _panelsHidden);

    private TerrainTool Brush => (TerrainTool)Math.Clamp(config.Value.TerrainTool, 0, 5);

    private void TakeTerrain(PlannerClientConfig s)
    {
        if (_terrainMode) return;
        SetSelectMode(s, false);
        FinishActiveChain();
        FinishActivePlot();
        TakeDrawToolBack();
        _pickingLevel = false;
        _picker = Picker.None;
        _terrainMode = true;
        log.Info($"terrain tool: {MapSizeNames[(int)Size]}");
    }

    private void LeaveTerrain()
    {
        EndStroke();
        if (IsPlacing) CancelStroke();
        _pickingHeight = false;
        _valueTyping = null;
        _terrainMode = false;
    }

    private void TakeBrush(PlannerClientConfig s, TerrainTool brush)
    {
        EndStroke();
        TakeTyped();
        if (IsPlacing && Brush != brush) CancelStroke();
        _pickingHeight = false;
        if (Brush == brush) return;
        s.TerrainTool = (int)brush;
        SaveConfigLater();
    }

    private void StepBrushSize(PlannerClientConfig s, int by)
    {
        s.TerrainSizeMetres = NextOf(BrushSizes, s.TerrainSizeMetres, by);
        SaveConfigLater();
    }

    private void StepStroke(PlannerClientConfig s, int by)
    {
        s.TerrainStrokeMetres = NextOf(StrokeSteps, s.TerrainStrokeMetres, by);
        SaveConfigLater();
    }

    // ---- the height of Level and Area ----

    /// <summary>The one that was set, or else the build level.</summary>
    private float? LevelHeight => _levelTo ?? _buildLevel;

    private static double HeightMetres(DecodedMap map, float height) => map.Snapshot.GridOriginY + height * (double)map.Snapshot.CellSize;

    private string HeightText(float height) => _map is { } map ? $"{HeightMetres(map, height):0.0} m" : "";

    /// <summary>To the next half metre, where blocks begin and end.</summary>
    private void StepLevelHeight(int by)
    {
        if (Brush == TerrainTool.Area) SetBalanced(config.Value, false);
        if (LevelHeight is not { } height || _terrain is not { } plan) return;
        var next = by > 0 ? MathF.Floor(height + 0.01f) + 1 : MathF.Ceiling(height - 0.01f) - 1;
        _levelTo = Math.Clamp(next, plan.Lowest, plan.Highest);
    }

    private void TypeLevelHeight(double metres)
    {
        if (_terrain is not { } plan || _map is not { } map) return;
        if (Brush == TerrainTool.Area) SetBalanced(config.Value, false);
        _levelTo = Math.Clamp((float)((metres - map.Snapshot.GridOriginY) / map.Snapshot.CellSize), plan.Lowest, plan.Highest);
    }

    /// <summary>Takes the height at the pointer: the ground as planned, or what stands there.</summary>
    private bool TakeHeight()
    {
        if (_brushAt is not { } at || _map is not { } map || _terrain is not { } plan) return false;
        var i = plan.At((int)MathF.Floor(at.X), (int)MathF.Floor(at.Y));
        if (i < 0 || map.HeightsQ[i] == 0) return false;
        _pickingHeight = false;
        // As it is shown, in tenths of a metre.
        var height = plan.HeightBefore(at) ?? plan.Now[i];
        if (Brush == TerrainTool.Area) SetBalanced(config.Value, false);
        _levelTo = MathF.Round(height * map.Snapshot.CellSize * 10) / 10 / map.Snapshot.CellSize;
        return true;
    }

    // ---- strokes ----

    /// <summary>The brush under the pointer: goes on with a stroke, ends it, or begins one.</summary>
    private void ShapeGround(UiDraw ui, PlannerClientConfig s, MapClickAction action)
    {
        if (_terrain is not { } plan) return;
        if (InStroke)
        {
            if (!(_strokeByPad ? _pad.IsDown(PadButtons.A) : IsHeld(ui, UiMouseButton.Left)))
            {
                EndStroke();
                return;
            }
            var now = Environment.TickCount64;
            var before = plan.Version;
            if (_brushAt is { } on) plan.MoveTo(on.X, on.Y);
            if (plan.Version != before) _stayedAt = now;
            else if (now - _stayedAt > 90)
            {
                plan.Stay();
                _stayedAt = now;
            }
            return;
        }

        if (action == MapClickAction.FinishChain)
        {
            if (_pickingHeight) _pickingHeight = false;
            else if (PlacesPoints) PlacePoints(ui, s, plan, action);
            else if (Brush == TerrainTool.Level) TakeHeight();
            return;
        }
        // This click only ends the typing.
        if (_valueTyping is { Typing: true } && action == MapClickAction.Shape) action = MapClickAction.None;
        if (PlacesPoints && !_pickingHeight)
        {
            PlacePoints(ui, s, plan, action);
            return;
        }
        if (action != MapClickAction.Shape || _brushAt is not { } at || _building || _terrainBuiltAt != 0) return;
        if (_pickingHeight)
        {
            TakeHeight();
            return;
        }
        if (Brush == TerrainTool.Level && LevelHeight is null && !TakeHeight()) return;

        _strokeTurned = !_g.Pad && ui.HeldMods.HasFlag(KeyMods.Shift);
        var amount = Brush == TerrainTool.Smooth ? SmoothBy[Math.Clamp(s.TerrainSmoothing, 0, 2)] : s.TerrainStrokeMetres * 2 * (Lowers(s, _strokeTurned) ? -1 : 1);
        _strokeByPad = _padDragging = _g.Pad;
        _stayedAt = Environment.TickCount64;
        (_strokePictures, _slowestPicture) = (0, 0);
        plan.Begin(new TerrainBrush(Brush, s.TerrainSizeMetres, (BrushEdge)Math.Clamp(s.TerrainEdge, 0, 2), s.TerrainSquare, amount, LevelHeight ?? 0,
            (LevelChange)Math.Clamp(s.TerrainLevelChange, 0, 2)), at.X, at.Y);
        _clearedTerrain = null;
    }

    private static bool Lowers(PlannerClientConfig s, bool turned) => s.TerrainLowers != turned;

    private void EndStroke()
    {
        if (_strokeByPad) _padDragging = false;
        _strokeByPad = false;
        if (IsPlacing || _terrain is not { InStroke: true } plan) return;
        var s = config.Value;
        var (name, note) = Brush switch
        {
            TerrainTool.Raise => (Lowers(s, _strokeTurned) ? "Lower" : "Raise", $"{s.TerrainStrokeMetres:0.##} m"),
            TerrainTool.Level => ("Level", HeightText(LevelHeight ?? 0)),
            TerrainTool.Smooth => ("Smooth", Smoothings[Math.Clamp(s.TerrainSmoothing, 0, 2)]),
            _ => ("Restore", ""),
        };
        if (!plan.End(name, note)) return;
        log.Info($"terrain: {name} {note}, brush {s.TerrainSizeMetres:0.#} m {(BrushEdge)s.TerrainEdge}, {plan.Steps[^1].Columns.Length} columns; planned {plan.ChangedColumns} columns, " +
                 $"{plan.DugCubicMetres:0.0} m3 dug, {plan.FilledCubicMetres:0.0} m3 filled; {_strokePictures} pictures during it, the slowest {_slowestPicture:0} ms");
    }

    private void CancelStroke()
    {
        if (_strokeByPad) _padDragging = false;
        _strokeByPad = _spotHeld = false;
        _spots.Clear();
        _laid = default;
        _terrain?.Cancel();
    }

    // ---- undo, clear, build ----

    private int TerrainSteps => _terrain?.Steps.Count ?? 0;
    private bool CanUndoTerrain => IsPlacing || TerrainSteps > 0 || _clearedTerrain is not null;

    private void UndoTerrain()
    {
        if (_building || _terrainBuiltAt != 0 || InStroke) return;
        if (IsPlacing)
        {
            TakePointBack();
            return;
        }
        if (TerrainSteps == 0 && _clearedTerrain is { } was)
        {
            _terrain = was;
            _clearedTerrain = null;
            return;
        }
        _terrain?.Undo();
    }

    private void ClearTerrain()
    {
        if (IsPlacing)
        {
            CancelStroke();
            return;
        }
        if (_building || _terrainBuiltAt != 0 || InStroke || TerrainSteps == 0 || _terrain is not { } plan) return;
        _clearedTerrain = plan;
        _terrain = new TerrainPlan(plan.OriginX, plan.OriginY, plan.OriginZ, plan.Width, plan.Depth, plan.Ground, plan.Keep);
    }

    private bool CanBuildTerrain => !_building && _terrainBuiltAt == 0 && _terrain is { IsEmpty: false, InStroke: false } &&
        _terrainPreview is { Ok: true } p && p.CellsToPlace + p.CellsToCarve > 0 && (p.Creative || _state?.Creative == true || p.AllAffordable);

    private void TriggerBuildTerrain()
    {
        if (_awaitingOpenScan || !CanBuildTerrain || _terrain is not { } plan) return;
        if (_terrainAsking && _state?.Creative != true)
        {
            SetFeedback("Still working out what it takes. Try again in a moment.", isError: false);
            return;
        }
        if (TerrainRequest.Of(plan, 0, build: true, config.Value.GiveBackToChests) is not { } request) return;
        request = request with { Seq = StartWork(plan: false, terrain: true) };
        SetFeedback("Shaping the ground...", isError: false);
        Client.Post(() => requestTerrain(request));
    }

    // ---- each frame ----

    private volatile RoadPreviewResult? _terrainPreview;
    private volatile bool _terrainAsking;   // the preview is for the plan as it was before the last change
    private volatile bool _askTerrainAgain;
    private int _terrainSeq;
    private long _terrainDue;
    private (TerrainPlan? Plan, int Version) _terrainAsked;

    private void OnTerrainPreview(RoadPreviewResult result)
    {
        if ((result.Seq & ~TerrainSeq) != (uint)Volatile.Read(ref _terrainSeq)) return;
        _terrainPreview = result;
        _terrainAsking = false;
    }

    /// <summary>Keeps the plan on the map that is there, and the picture and the costs with the plan.</summary>
    private void PumpTerrain()
    {
        if (_dropTerrain)
        {
            _dropTerrain = false;
            DropTerrain();
            _levelTo = null;
        }
        if (_awaitingOpenScan || _map is not { } map) return;

        // The plan stays until the map with what was built is there, so that the ground doesn't jump back meanwhile.
        if (Interlocked.Read(ref _terrainBuiltAt) is not 0 and var builtAt && (!ReferenceEquals(_terrainOf.Map, map) || Environment.TickCount64 - builtAt > 20_000)) DropTerrain();
        if (_terrain is null && !_terrainMode && _groundToTake is null)
        {
            if (_planned is not null) RequestBaseMapRerender(); // it's still on the picture
            return;
        }

        var items = _networkItems;
        if (_terrain is null || !ReferenceEquals(_terrainOf.Map, map) || !ReferenceEquals(_terrainOf.Built, items))
        {
            var next = PlanFor(map);
            if (_terrain is { } old && old.IsOf(next)) next.TakeOver(old);
            else
            {
                _serverHasGround = false; // that was another base's
                CancelStroke();
            }
            (_terrain, _clearedTerrain, _terrainOf) = (next, null, (map, items));
            if (BaseKey(map) is var key && key != _levelToOf) (_levelTo, _levelToOf) = (null, key);
        }
        if (_groundToTake is { } kept)
        {
            _groundToTake = null;
            // A plan that was emptied before the server knew stays empty.
            if (_terrain.IsEmpty && !_serverHasGround && _terrain.Take(kept))
            {
                _serverHasGround = true;
                log.Info($"the terrain plan of this base is back: {_terrain.ChangedColumns} columns");
            }
        }
        DrawTerrainPicture(map, _terrain);
        AskForTerrain(_terrain);
    }

    private void DropTerrain()
    {
        CancelStroke();
        (_terrain, _clearedTerrain, _terrainPreview, _terrainAsking, _terrainAsked) = (null, null, null, false, default);
        _serverHasGround = false;
        Interlocked.Increment(ref _terrainSeq);
        Interlocked.Exchange(ref _terrainBuiltAt, 0);
    }

    /// <summary>Asks what the plan takes, a moment after its last change. The server also keeps it for later.</summary>
    /// <param name="atOnce">The menu closes.</param>
    private void AskForTerrain(TerrainPlan plan, bool atOnce = false)
    {
        // One that is being built, or was, would be kept as if it were still to do.
        if (plan.InStroke || _building || Interlocked.Read(ref _terrainBuiltAt) != 0) return;
        if (_askTerrainAgain)
        {
            _askTerrainAgain = false;
            _terrainAsked = default;
        }
        if (!ReferenceEquals(_terrainAsked.Plan, plan) || _terrainAsked.Version != plan.Version)
        {
            _terrainAsked = (plan, plan.Version);
            Interlocked.Increment(ref _terrainSeq); // what is still on its way is for the plan before
            _terrainAsking = !plan.IsEmpty;
            _terrainDue = plan.IsEmpty ? 0 : Environment.TickCount64 + 160;
            if (plan.IsEmpty)
            {
                _terrainPreview = null;
                if (_serverHasGround) Client.Post(() => requestTerrain(TerrainRequest.Nothing(TerrainSeq)));
                _serverHasGround = false;
            }
        }
        if (_terrainDue == 0 || (!atOnce && Environment.TickCount64 < _terrainDue)) return;
        _terrainDue = 0;
        if (TerrainRequest.Of(plan, (uint)Interlocked.Increment(ref _terrainSeq) | TerrainSeq, build: false, config.Value.GiveBackToChests) is not { } request) return;
        _serverHasGround = true;
        Client.Post(() => requestTerrain(request));
    }

    // ---- the ground of a map ----

    private TerrainPlan PlanFor(DecodedMap map)
    {
        var snap = map.Snapshot;
        var ground = new float[map.Width * map.Depth];
        var keep = new bool[ground.Length];
        for (var i = 0; i < ground.Length; i++)
        {
            int x = i % map.Width + snap.OriginCellX, z = i / map.Width + snap.OriginCellZ;
            var there = map.HeightsQ[i] != 0;
            ground[i] = there ? map.GroundAt(i) : snap.OriginCellY;
            keep[i] = !there || (map.Flags[i] & TopoFlags.Building) != 0 || RoadPlanner.IsUnbreakable(map.Materials[i]) ||
                      x < snap.BaseMinCellX || x > snap.BaseMaxCellX || z < snap.BaseMinCellZ || z > snap.BaseMaxCellZ;
        }
        void KeepAround(int cx, int cz, int reach)
        {
            for (var z = Math.Max(0, cz - snap.OriginCellZ - reach); z <= Math.Min(map.Depth - 1, cz - snap.OriginCellZ + reach); z++)
                for (var x = Math.Max(0, cx - snap.OriginCellX - reach); x <= Math.Min(map.Width - 1, cx - snap.OriginCellX + reach); x++)
                    keep[z * map.Width + x] = true;
        }
        foreach (var (x, z) in BuiltColumns(map)) KeepAround(x, z, 0);
        // What stands on the ground would hang in the air, or be buried.
        foreach (var m in snap.Markers)
            if (m.Kind == MapMarkerKind.Altar) KeepAround(m.CellX, m.CellZ, 4);
            else if (m.IsLandmark) KeepAround(m.CellX, m.CellZ, 2);
        return new TerrainPlan(snap.OriginCellX, snap.OriginCellY, snap.OriginCellZ, map.Width, map.Depth, ground, keep);
    }

    // ---- the picture ----

    /// <param name="No">The number of the map picture made before it.</param>
    private sealed record TerrainPicture(DecodedMap Map, int No, PlannedGround? Planned, byte[] Base, byte[] Png, bool Plain, BirdsEyeCamera.BlueprintQuad3D[] Quads, double Ms);

    private volatile TerrainPicture? _terrainPicture;
    private volatile PlannedGround? _planned; // the one on the map's picture
    private volatile bool _drawingTerrain;
    private int _mapPictureNo;                // goes up with every other picture that is made
    private (TerrainPlan? Plan, int Version) _terrainDrawn;
    private long _terrainDrawnAt;
    private int _strokePictures;
    private double _slowestPicture;

    private PlannedGround? PlannedNow(DecodedMap map)
    {
        if (_terrain is not { IsEmpty: false } plan) return null;
        var heights = new float[plan.Now.Length];
        for (var i = 0; i < heights.Length; i++) heights[i] = plan.IsChanged(i) ? plan.Now[i] : float.NaN;
        var planned = new PlannedGround(plan.OriginX, plan.OriginZ, plan.Width, plan.Depth, heights);
        return planned.Fits(map) ? planned : null;
    }

    /// <summary>Draws the planned ground beside the frames, one picture at a time. During a stroke there is always one under way.</summary>
    private void DrawTerrainPicture(DecodedMap map, TerrainPlan plan)
    {
        if (_terrainPicture is { } done)
        {
            _terrainPicture = null;
            _strokePictures++;
            _slowestPicture = Math.Max(_slowestPicture, done.Ms);
            if (ReferenceEquals(done.Map, map) && done.No == Volatile.Read(ref _mapPictureNo))
            {
                (_planned, _basePixels, _plainPixels, _terrainQuads3D) = (done.Planned, done.Base, done.Plain ? done.Base : null, done.Quads);
                _pendingPng = done.Png;
                if (!plan.InStroke || Is3DViewActive(config.Value)) _blueprintQuads3D = Quads3D(map, CurrentOverlayColumns());
            }
            else
            {
                _terrainDrawn = default; // another picture was made meanwhile
            }
        }
        if (_drawingTerrain || (ReferenceEquals(_terrainDrawn.Plan, plan) && _terrainDrawn.Version == plan.Version)) return;
        var now = Environment.TickCount64;
        if (now - _terrainDrawnAt < 70) return;
        _terrainDrawnAt = now;
        _terrainDrawn = (plan, plan.Version);
        var planned = PlannedNow(map);
        if (planned is null && _planned is null) return;

        _drawingTerrain = true;
        var no = Volatile.Read(ref _mapPictureNo);
        var overlay = CurrentOverlayColumns();
        var lookup = _resourceClassLookup ??= BuildResourceClassLookup();
        Task.Run(() =>
        {
            try
            {
                var sw = Stopwatch.StartNew();
                var pixels = RenderBase(map, planned, lookup);
                var png = TopoRenderer.EncodeWithOverlay(map, pixels, overlay, log);
                var quads = BirdsEyeCamera.Available ? BirdsEyeCamera.BuildTerrainQuads(map, planned) : [];
                _terrainPicture = new(map, no, planned, pixels, png, overlay is null, quads, sw.Elapsed.TotalMilliseconds);
            }
            catch (Exception e)
            {
                log.Warn($"terrain picture: {e.GetType().Name}: {e.Message}");
            }
            finally
            {
                _drawingTerrain = false;
            }
        });
    }
}
