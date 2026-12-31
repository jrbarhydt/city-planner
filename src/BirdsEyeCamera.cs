using System.Numerics;
using Kiln;

namespace CityPlanner;

/// <summary>
/// Optional live 3D bird's-eye camera mode (Cities: Skylines style) driven by <see cref="Camera.SetLocal"/>.
/// Camera lease calls run on the client world thread via <see cref="Client.Post"/>; picking, projection, and
/// 3D world-locked overlays (blueprint quads, base boundary, snap grid, and Info Views) run on the render thread
/// against <see cref="Camera.GetVisual"/> and the cached <see cref="DecodedMap"/> heightfield so overlays stay
/// pixel-locked during panning, orbiting, and zooming (never tied to the ground-level <see cref="Render.Camera"/>).
/// </summary>
internal sealed class BirdsEyeCamera : IDisposable
{
    public readonly record struct BlueprintQuad3D(
        WorldPosition C0,
        WorldPosition C1,
        WorldPosition C2,
        WorldPosition C3,
        Color Color,
        float Reach); // metres from C0 to the farthest corner

    private const double MinDistance = 10.0;
    private const double MaxDistance = 165.0;
    private const double MinPitchRad = 26.0 * Math.PI / 180.0;
    private const double MaxPitchRad = 85.5 * Math.PI / 180.0;
    private const double DefaultPitchRad = 60.0 * Math.PI / 180.0;
    private const double DefaultDistance = 42.0;
    private const long RenewIntervalMs = 45_000;
    private const long RetryDelayMs = 1_500;
    private const long ViewHoldMs = 250;

    private readonly Logger _log;
    private readonly object _gate = new();

    // Orbit state in world metres (mutated on the render thread).
    private double _targetX;
    private double _targetY;
    private double _targetZ;
    private double _yaw;       // radians; 0 = North (+Z) up on screen, East (+X) right
    private double _pitch = DefaultPitchRad;
    private double _distance = DefaultDistance;
    private bool _hasTarget;

    // Lease state (synchronized under _gate across render & client-world threads).
    private bool _wantActive;
    private bool _subscribed;
    private CameraLease? _lease;
    private bool _opInFlight;
    private bool _poseDirty;
    private CameraPose? _desiredPose;
    private long _lastRenewMs;
    private long _retryAfterMs;
    private string? _lastFailure;
    private bool _disposed;

    // The last good rendered view (render thread only).
    private CameraVisualSnapshot? _lastView;
    private long _lastViewMs;

    // Scratch buffer for 3D polylines on the render thread (avoids per-frame heap allocations).
    private readonly Vector2[] _polyScratch = new Vector2[128];

    public BirdsEyeCamera(Logger log)
    {
        _log = log;
    }

    public static bool Available =>
        Capabilities.Is("camera.service") &&
        Capabilities.Is("camera.local_pose") &&
        Capabilities.Is("camera.rendered_snapshot");

    public bool IsActive => Volatile.Read(ref _wantActive);
    public double YawRadians => _yaw;
    public double PitchDegrees => _pitch * (180.0 / Math.PI);
    public double DistanceMetres => _distance;

    /// <summary>Centers the 3D camera on the player (or base center) when first opening 3D view on a base.</summary>
    public void ResetToMap(DecodedMap map, bool preserveAngle = false)
    {
        var p = map.CellSurfaceWorldPos(map.Snapshot.PlayerCellX, map.Snapshot.PlayerCellZ);
        _targetX = p.X;
        _targetY = p.Y;
        _targetZ = p.Z;
        if (!preserveAngle)
        {
            _yaw = 0.0;
            _pitch = DefaultPitchRad;
            _distance = Math.Clamp(Math.Max(map.Width, map.Depth) * 0.22, 26.0, 68.0);
        }
        _hasTarget = true;
        if (_wantActive)
            PushPose();
    }

    /// <summary>Forgets the target (no map to look at) and lets the camera go.</summary>
    public void ClearTarget()
    {
        _hasTarget = false;
        Release();
    }

    /// <summary>Activates the 3D bird's-eye camera.</summary>
    public void Activate(DecodedMap map)
    {
        if (_disposed || !Available) return;
        EnsureSubscribed();
        if (!_hasTarget)
            ResetToMap(map);

        if (_wantActive) return;
        _wantActive = true;
        if (_hasTarget)
            PushPose();
    }

    /// <summary>Releases the 3D camera smoothly back to the game's normal camera.</summary>
    public void Release()
    {
        lock (_gate)
        {
            if (!_wantActive && _lease is null) return;
            _wantActive = false;
            _poseDirty = false;
            _retryAfterMs = 0;
            _lastFailure = null;
        }
        Client.Post(() => _ = PumpLeaseAsync());
    }

    /// <summary>Pans the camera target along the ground plane in screen-aligned coordinates (right, forward in metres).</summary>
    public void PanGround(DecodedMap map, double rightMetres, double forwardMetres)
    {
        if (!_hasTarget) ResetToMap(map);
        var sin = Math.Sin(_yaw);
        var cos = Math.Cos(_yaw);
        _targetX += cos * rightMetres + sin * forwardMetres;
        _targetZ += -sin * rightMetres + cos * forwardMetres;
        ClampTargetToMap(map);
        PushPose();
    }

    /// <summary>Orbits camera yaw and pitch smoothly.</summary>
    public void Orbit(double deltaYawRad, double deltaPitchRad)
    {
        _yaw = WrapAngle(_yaw + deltaYawRad);
        _pitch = Math.Clamp(_pitch + deltaPitchRad, MinPitchRad, MaxPitchRad);
        PushPose();
    }

    /// <summary>Zooms closer or farther along the camera's orbit arm.</summary>
    public void ZoomByFactor(double factor)
    {
        _distance = Math.Clamp(_distance * factor, MinDistance, MaxDistance);
        PushPose();
    }

    /// <summary>Snaps yaw back to North-up (0 deg).</summary>
    public void ResetNorth()
    {
        _yaw = 0.0;
        PushPose();
    }

    /// <summary>Toggles between Cities: Skylines angled overview (~60 deg) and nearly straight top-down (~84 deg).</summary>
    public void ToggleTopDownTilt()
    {
        _pitch = _pitch > 74.0 * Math.PI / 180.0
            ? DefaultPitchRad
            : 84.0 * Math.PI / 180.0;
        PushPose();
    }

    /// <summary>Called once per render frame while 3D view is active to keep the lease renewed and push any pending pose.</summary>
    public void TickActive(DecodedMap map)
    {
        if (!_wantActive || !Available) return;
        if (!_hasTarget)
            ResetToMap(map);

        var now = Environment.TickCount64;
        var needRenew = false;
        lock (_gate)
        {
            if (now < _retryAfterMs || _opInFlight)
                needRenew = false;
            else if (_lease is null || _poseDirty || now - _lastRenewMs >= RenewIntervalMs)
                needRenew = true;
        }
        if (needRenew && _hasTarget)
            PushPose();
    }

    /// <summary>Reads the latest rendered frame's logical camera snapshot for exact 3D projection and ray picking.</summary>
    public CameraVisualSnapshot? TryGetRenderedView()
    {
        if (!Available) return null;
        try
        {
            var now = Environment.TickCount64;
            var res = Camera.GetVisual();
            if (res.Ok && res.Snapshot is { } fresh)
            {
                _lastView = fresh;
                _lastViewMs = now;
                return fresh;
            }
            // A snapshot can be busy for an instant: the last one keeps the overlays in place for that frame.
            return now - _lastViewMs <= ViewHoldMs ? _lastView : null;
        }
        catch (KilnUnavailableException)
        {
            return null;
        }
    }

    /// <summary>
    /// Intersects a screen pixel ray against the cached <see cref="DecodedMap"/> heightfield on the render thread
    /// with zero server latency. Returns the hit world cell (X, Z), or null if pointing outside the base/at the sky.
    /// </summary>
    public (int WorldX, int WorldZ)? PickGroundCell(
        CameraVisualSnapshot view,
        Vector2 pixel,
        Vector2 viewportOrigin,
        Vector2 viewportSize,
        DecodedMap map)
    {
        CameraPickRay? maybeRay;
        try
        {
            maybeRay = view.PickRay(pixel, viewportOrigin, viewportSize);
        }
        catch (ArgumentException)
        {
            return null;
        }
        if (maybeRay is not { } ray) return null;
        if (ray.Direction.Y >= -0.015) return null;

        var cs = (double)map.Snapshot.CellSize;
        var gox = map.Snapshot.GridOriginX;
        var goz = map.Snapshot.GridOriginZ;
        var minElev = map.MinElevMetres - 4.0;
        var maxElev = map.MaxElevMetres + 14.0;

        // Intersect ray with horizontal slab [minElev, maxElev] to narrow our march window immediately.
        var tTop = (maxElev - ray.Origin.Y) / ray.Direction.Y;
        var tBot = (minElev - ray.Origin.Y) / ray.Direction.Y;
        var tStart = Math.Max(ray.NearMetres, Math.Min(tTop, tBot));
        var tEnd = Math.Min(Math.Min(ray.FarMetres, 450.0), Math.Max(tTop, tBot));
        if (tEnd <= tStart) return null;

        const double stepM = 0.5;
        var tPrev = tStart;
        var hitFound = false;
        double hitT = tStart;

        for (var t = tStart; t <= tEnd; t += stepM)
        {
            var p = ray.At(t);
            var cx = (int)Math.Floor((p.X - gox) / cs);
            var cz = (int)Math.Floor((p.Z - goz) / cs);
            if (map.SampleWorldSurfaceMetres(cx, cz) is { } gy && p.Y <= gy)
            {
                // Binary-refine between tPrev and t for crisp cell accuracy on steep slopes and hills.
                var lo = tPrev;
                var hi = t;
                for (var iter = 0; iter < 6; iter++)
                {
                    var mid = (lo + hi) * 0.5;
                    var mp = ray.At(mid);
                    var mcx = (int)Math.Floor((mp.X - gox) / cs);
                    var mcz = (int)Math.Floor((mp.Z - goz) / cs);
                    if (map.SampleWorldSurfaceMetres(mcx, mcz) is { } mgy && mp.Y <= mgy)
                        hi = mid;
                    else
                        lo = mid;
                }
                hitT = hi;
                hitFound = true;
                break;
            }
            tPrev = t;
        }

        WorldPosition hitPos;
        if (hitFound)
        {
            hitPos = ray.At(hitT);
        }
        else
        {
            var tPlane = (_targetY - ray.Origin.Y) / ray.Direction.Y;
            if (tPlane <= ray.NearMetres || tPlane > Math.Min(ray.FarMetres, 450.0))
                return null;
            hitPos = ray.At(tPlane);
        }

        var hitCx = (int)Math.Floor((hitPos.X - gox) / cs);
        var hitCz = (int)Math.Floor((hitPos.Z - goz) / cs);
        if (hitCx < map.Snapshot.OriginCellX || hitCx >= map.Snapshot.OriginCellX + map.Width ||
            hitCz < map.Snapshot.OriginCellZ || hitCz >= map.Snapshot.OriginCellZ + map.Depth)
            return null;

        return (hitCx, hitCz);
    }

    /// <summary>
    /// Pre-builds coalesced world-space blueprint quads from the planned road/canal/bridge/plot cells whenever
    /// the plan or map changes so per-frame 3D overlay rendering stays well inside the frame budget.
    /// </summary>
    public static BlueprintQuad3D[] BuildBlueprintQuads(DecodedMap? map, IReadOnlyDictionary<(int X, int Z), RoadCell>? overlay)
    {
        if (map is null || overlay is null || overlay.Count == 0)
            return [];

        var cs = (double)map.Snapshot.CellSize;
        var gox = map.Snapshot.GridOriginX;
        var goy = map.Snapshot.GridOriginY;
        var goz = map.Snapshot.GridOriginZ;
        var ox = map.Snapshot.OriginCellX;
        var oz = map.Snapshot.OriginCellZ;
        var bMinX = map.Snapshot.BaseMinCellX;
        var bMaxX = map.Snapshot.BaseMaxCellX;
        var bMinZ = map.Snapshot.BaseMinCellZ;
        var bMaxZ = map.Snapshot.BaseMaxCellZ;

        // Group cells by row Z, sort by X, and merge neighbours of matching color & elevation.
        var byRow = new Dictionary<int, List<(int X, RoadCell Cell, Color Color, double Y)>>();
        foreach (var ((cx, cz), cell) in overlay)
        {
            var lx = cx - ox;
            var lz = cz - oz;
            if (lx < 0 || lz < 0 || lx >= map.Width || lz >= map.Depth) continue;

            var flags = map.Flags[lz * map.Width + lx];
            var outside = cx < bMinX || cx > bMaxX || cz < bMinZ || cz > bMaxZ;
            var isEdge =
                !overlay.ContainsKey((cx - 1, cz)) ||
                !overlay.ContainsKey((cx + 1, cz)) ||
                !overlay.ContainsKey((cx, cz - 1)) ||
                !overlay.ContainsKey((cx, cz + 1));

            var col = BlueprintCellColor(cell, flags, outside, isEdge);
            var groundY = map.SampleWorldSurfaceMetres(cx, cz) ?? (goy + cell.SurfaceY * cs);
            var plannedY = goy + cell.SurfaceY * cs;
            // Bridges and raised/graded roads lift cleanly to their planned 3D height; canals drape onto the visible ground.
            var drawY = cell.Zone == RoadZone.Water
                ? groundY + 0.12
                : Math.Max(plannedY, groundY) + (cell.IsBridgeDeck ? 0.14 : 0.12);

            if (!byRow.TryGetValue(cz, out var row))
            {
                row = [];
                byRow[cz] = row;
            }
            row.Add((cx, cell, col, drawY));
        }

        foreach (var row in byRow.Values)
            row.Sort(static (p, q) => p.X.CompareTo(q.X));

        // Small tiles follow the ground best. A very large plan gets larger ones until it fits the render budget;
        // no part of a plan is ever left out.
        const int maxQuads = 3400;
        ReadOnlySpan<(int MaxCells, double MaxStepMetres)> levels = [(4, 0.25), (8, 0.25), (16, 0.35), (32, 0.5), (64, 1.0)];
        List<BlueprintQuad3D> quads = [];
        foreach (var (maxCells, maxStep) in levels)
        {
            quads = MergeQuads(byRow, maxCells, maxStep, gox, goz, cs);
            if (quads.Count <= maxQuads) break;
        }
        return [.. quads];
    }

    /// <summary>The line of the build level, on the ground.</summary>
    public static BlueprintQuad3D[] BuildLevelLine(DecodedMap map, int level)
    {
        var snap = map.Snapshot;
        var byRow = new Dictionary<int, List<(int X, RoadCell Cell, Color Color, double Y)>>();
        for (var z = 0; z < map.Depth; z++)
            for (var x = 0; x < map.Width; x++)
            {
                if (!TopoRenderer.IsOnLevelLine(map, level, x, z)) continue;
                int cx = x + snap.OriginCellX, cz = z + snap.OriginCellZ;
                if (!byRow.TryGetValue(cz, out var row)) byRow[cz] = row = [];
                row.Add((cx, default, TopoRenderer.LevelLine.WithAlpha(215), (map.SampleWorldSurfaceMetres(cx, cz) ?? 0) + 0.1));
            }
        // On rough ground it is long and winding: coarser there, so that it doesn't cost frames.
        const int maxQuads = 1500;
        List<BlueprintQuad3D> quads = [];
        foreach (var (maxCells, maxStep) in new[] { (4, 0.25), (8, 0.5), (16, 1.0), (64, 3.0) })
        {
            quads = MergeQuads(byRow, maxCells, maxStep, snap.GridOriginX, snap.GridOriginZ, snap.CellSize);
            if (quads.Count <= maxQuads) break;
        }
        return [.. quads];
    }

    /// <summary>The ground that is planned, where it changes: blue below the ground there is, orange above it.</summary>
    public static BlueprintQuad3D[] BuildTerrainQuads(DecodedMap map, PlannedGround? planned)
    {
        if (planned is null || !planned.Fits(map)) return [];
        var snap = map.Snapshot;
        var byRow = new Dictionary<int, List<(int X, RoadCell Cell, Color Color, double Y)>>();
        for (var z = 0; z < map.Depth; z++)
            for (var x = 0; x < map.Width; x++)
            {
                var i = z * map.Width + x;
                var by = planned.Heights[i] - map.GroundAt(i);
                if (float.IsNaN(by) || MathF.Abs(by) <= TopoRenderer.ShownChange) continue;
                if (!byRow.TryGetValue(z + snap.OriginCellZ, out var row)) byRow[z + snap.OriginCellZ] = row = [];
                row.Add((x + snap.OriginCellX, default, (by < 0 ? TopoRenderer.Dug : TopoRenderer.Filled).WithAlpha(105), snap.GridOriginY + planned.Heights[i] * snap.CellSize + 0.05));
            }
        const int maxQuads = 2500;
        List<BlueprintQuad3D> quads = [];
        foreach (var (maxCells, maxStep) in new[] { (4, 0.25), (8, 0.5), (16, 1.0), (32, 3.0) })
        {
            quads = MergeQuads(byRow, maxCells, maxStep, snap.GridOriginX, snap.GridOriginZ, snap.CellSize);
            if (quads.Count <= maxQuads) break;
        }
        return [.. quads];
    }

    // Merges cells of one colour and nearly one height into rectangles of at most maxCells x maxCells: runs along each
    // row, then runs with the same ends in the rows after it.
    private static List<BlueprintQuad3D> MergeQuads(
        Dictionary<int, List<(int X, RoadCell Cell, Color Color, double Y)>> byRow,
        int maxCells, double maxStep, double gox, double goz, double cs)
    {
        var quads = new List<BlueprintQuad3D>();
        var open = new Dictionary<(int X0, int X1, uint Color), MergedTile>();
        var stale = new List<(int X0, int X1, uint Color)>();

        void Emit((int X0, int X1, uint Color) key, MergedTile t)
        {
            var x0 = gox + key.X0 * cs;
            var x1 = gox + (key.X1 + 1) * cs;
            var z0 = goz + t.Z0 * cs;
            var z1 = goz + (t.Z1 + 1) * cs;
            double dx = x1 - x0, dz = z1 - z0;
            var dy = Math.Max(Math.Abs(t.RightY0 - t.LeftY0), Math.Max(Math.Abs(t.RightY1 - t.LeftY0), Math.Abs(t.LeftY1 - t.LeftY0)));
            quads.Add(new BlueprintQuad3D(
                new WorldPosition(x0, t.LeftY0, z0),
                new WorldPosition(x1, t.RightY0, z0),
                new WorldPosition(x1, t.RightY1, z1),
                new WorldPosition(x0, t.LeftY1, z1),
                t.Color,
                (float)Math.Sqrt(dx * dx + dy * dy + dz * dz)));
        }

        foreach (var cz in byRow.Keys.Order())
        {
            var row = byRow[cz];
            var i = 0;
            while (i < row.Count)
            {
                var start = row[i];
                var end = i;
                while (end + 1 < row.Count && end - i + 1 < maxCells &&
                       row[end + 1].X == row[end].X + 1 &&
                       row[end + 1].Color.Rgba == start.Color.Rgba &&
                       Math.Abs(row[end + 1].Y - start.Y) <= maxStep)
                    end++;

                var key = (start.X, row[end].X, start.Color.Rgba);
                double yL = start.Y, yR = row[end].Y;
                if (open.TryGetValue(key, out var t) && t.Z1 == cz - 1 && cz - t.Z0 < maxCells &&
                    Math.Abs(yL - t.LeftY0) <= maxStep && Math.Abs(yR - t.RightY0) <= maxStep)
                {
                    open[key] = t with { Z1 = cz, LeftY1 = yL, RightY1 = yR };
                }
                else
                {
                    if (t is not null) Emit(key, t);
                    open[key] = new MergedTile(cz, cz, yL, yR, yL, yR, start.Color);
                }
                i = end + 1;
            }

            stale.Clear();
            foreach (var (key, t) in open)
                if (t.Z1 != cz) stale.Add(key);
            foreach (var key in stale)
            {
                Emit(key, open[key]);
                open.Remove(key);
            }
        }
        foreach (var (key, t) in open) Emit(key, t);
        return quads;
    }

    private sealed record MergedTile(int Z0, int Z1, double LeftY0, double RightY0, double LeftY1, double RightY1, Color Color);

    /// <summary>
    /// Draws all world-locked 3D overlays (Info Views, Hazards, Flame Altar boundary, 3D snap grid, cursor guide rays,
    /// and planned blueprint quads) via <see cref="RenderFrameEvent.Draw"/> using <see cref="Camera.GetVisual"/> so
    /// everything sits cleanly under Kiln's sidebars and stays 100% locked during pan, orbit, and zoom.
    /// </summary>
    public void Render3DOverlays(
        RenderFrameEvent e,
        DecodedMap map,
        PlannerClientConfig s,
        BlueprintQuad3D[] blueprintQuads,
        SurfaceResourceKind[]? resourceClassLookup,
        (int WorldX, int WorldZ)? cursorCell,
        bool cardinalLocked,
        float elevMinMetres,
        float elevMaxMetres)
    {
        if (_disposed || !_wantActive) return;
        var view = TryGetRenderedView();
        if (view is null) return;

        var origin = Vector2.Zero;
        var size = new Vector2(e.Width, e.Height);
        var draw = e.Draw;

        // 1. 3D Info Views (Slope, Elevation, Resources) & Hazards heatmap draped directly over the live terrain.
        var infoView = (MapInfoView)Math.Clamp(s.MapInfoView, 0, 3);
        if (infoView != MapInfoView.Topographic || s.ShowHazards)
            Draw3DInfoView(draw, view, origin, size, map, infoView, s.ShowHazards, resourceClassLookup, elevMinMetres, elevMaxMetres);

        // 2. 3D Flame Altar base boundary hugging the terrain perimeter.
        Draw3DBaseBoundary(draw, view, origin, size, map);

        // 3. 3D terrain-hugging Snap Grid & alignment guide rays around the active cursor cell.
        if (cursorCell is { } cur)
        {
            if (s.GridEnabled)
                Draw3DSnapGrid(draw, view, origin, size, map, s.GridSizeMetres, cur.WorldX, cur.WorldZ);
            Draw3DCursorGuides(draw, view, origin, size, map, cur.WorldX, cur.WorldZ, cardinalLocked);
        }

        // 4. 3D planned roads, canals, bridges, and plots projected cleanly onto the terrain/bridge deck.
        if (blueprintQuads.Length > 0)
            Draw3DBlueprintQuads(draw, view, origin, size, blueprintQuads);
    }

    private void Draw3DInfoView(
        RenderDraw draw,
        CameraVisualSnapshot view,
        Vector2 origin,
        Vector2 size,
        DecodedMap map,
        MapInfoView infoView,
        bool showHazards,
        SurfaceResourceKind[]? resourceClassLookup,
        float elevMinMetres,
        float elevMaxMetres)
    {
        var cs = (double)map.Snapshot.CellSize;
        var gox = map.Snapshot.GridOriginX;
        var goz = map.Snapshot.GridOriginZ;
        var ox = map.Snapshot.OriginCellX;
        var oz = map.Snapshot.OriginCellZ;
        var w = map.Width;
        var d = map.Depth;
        var heights = map.HeightsQ;
        var mats = map.Materials;
        var flags = map.Flags;

        // Adaptive patch size based on camera altitude so total quads stay fast (~350-650 quads max).
        var step = _distance > 95.0 ? 8 : _distance > 58.0 ? 6 : _distance > 32.0 ? 4 : 3;
        var radiusCells = Math.Clamp((int)(_distance * 2.3), 48, 152);
        var centerLx = (int)Math.Floor((_targetX - gox) / cs) - ox;
        var centerLz = (int)Math.Floor((_targetZ - goz) / cs) - oz;

        var minLx = Math.Max(0, ((centerLx - radiusCells) / step) * step);
        var maxLx = Math.Min(w - step, centerLx + radiusCells);
        var minLz = Math.Max(0, ((centerLz - radiusCells) / step) * step);
        var maxLz = Math.Min(d - step, centerLz + radiusCells);

        // Ensure at most ~850 sampled patches even at wide view distances.
        while (step < 14 && ((maxLx - minLx) / step + 1) * ((maxLz - minLz) / step + 1) > 850)
        {
            step += 2;
            minLx = Math.Max(0, ((centerLx - radiusCells) / step) * step);
            minLz = Math.Max(0, ((centerLz - radiusCells) / step) * step);
            maxLx = Math.Min(w - step, centerLx + radiusCells);
            maxLz = Math.Min(d - step, centerLz + radiusCells);
        }

        var elevSpan = Math.Max(1f, elevMaxMetres - elevMinMetres);
        var onlyHazards = infoView == MapInfoView.Topographic;
        Span<Vector2> pts = stackalloc Vector2[4];

        for (var lz = minLz; lz <= maxLz; lz += step)
        {
            var czMid = Math.Min(d - 1, lz + step / 2);
            for (var lx = minLx; lx <= maxLx; lx += step)
            {
                var cxMid = Math.Min(w - 1, lx + step / 2);
                var idx = czMid * w + cxMid;
                var hq = heights[idx];
                if (hq == 0) continue;

                var mat = mats[idx];
                var f = flags[idx];
                var resKind = resourceClassLookup is not null
                    ? resourceClassLookup[mat]
                    : TopoRenderer.DefaultClassifyResource(mat);

                // In Topographic+Hazards or Resources view, check sub-cells too so small lava/ore veins don't hide between stride steps.
                if (resKind == SurfaceResourceKind.None && (onlyHazards || infoView == MapInfoView.Resources))
                {
                    var foundMat = mat;
                    for (var sz = lz; sz < lz + step && sz < d && resKind == SurfaceResourceKind.None; sz += 2)
                    {
                        var rowOff = sz * w;
                        for (var sx = lx; sx < lx + step && sx < w; sx += 2)
                        {
                            var sm = mats[rowOff + sx];
                            var sk = resourceClassLookup is not null
                                ? resourceClassLookup[sm]
                                : TopoRenderer.DefaultClassifyResource(sm);
                            if (onlyHazards ? sk == SurfaceResourceKind.HazardLava : sk != SurfaceResourceKind.None)
                            {
                                resKind = sk;
                                foundMat = sm;
                                break;
                            }
                        }
                    }
                    mat = foundMat;
                }

                Color? tileColor = null;
                if (showHazards && resKind == SurfaceResourceKind.HazardLava)
                {
                    tileColor = mat == 16
                        ? new Color(228, 64, 164, 155)
                        : new Color(246, 96, 42, 160);
                }
                else if (infoView == MapInfoView.Slope)
                {
                    if (f.HasFlag(TopoFlags.Water))
                    {
                        tileColor = new Color(56, 132, 196, 108);
                    }
                    else if (f.HasFlag(TopoFlags.Building))
                    {
                        tileColor = new Color(212, 216, 224, 68);
                    }
                    else
                    {
                        var hL = SampleLocalQ(heights, w, d, cxMid - 1, czMid, hq);
                        var hR = SampleLocalQ(heights, w, d, cxMid + 1, czMid, hq);
                        var hS = SampleLocalQ(heights, w, d, cxMid, czMid - 1, hq);
                        var hN = SampleLocalQ(heights, w, d, cxMid, czMid + 1, hq);
                        var dzdx = (hR - hL) * 0.125f;
                        var dzdz = (hN - hS) * 0.125f;
                        var slopePct = MathF.Sqrt(dzdx * dzdx + dzdz * dzdz) * 100f;
                        var (sr, sg, sb) = TopoRenderer.SlopeColor(slopePct);
                        tileColor = new Color(sr, sg, sb, 106);
                    }
                }
                else if (infoView == MapInfoView.Elevation)
                {
                    if (f.HasFlag(TopoFlags.Water))
                    {
                        tileColor = new Color(46, 114, 178, 112);
                    }
                    else
                    {
                        var elevNorm = Math.Clamp((map.ElevMetresFromQ(hq) - elevMinMetres) / elevSpan, 0f, 1f);
                        var (er, eg, eb) = TopoRenderer.ElevationRamp(elevNorm);
                        tileColor = new Color(er, eg, eb, 106);
                    }
                }
                else if (infoView == MapInfoView.Resources)
                {
                    tileColor = resKind switch
                    {
                        SurfaceResourceKind.OreOrMineral => new Color(248, 184, 54, 150),
                        SurfaceResourceKind.Luminous => new Color(68, 232, 244, 150),
                        SurfaceResourceKind.FertileSoil => new Color(118, 214, 88, 105),
                        SurfaceResourceKind.Bedrock => new Color(42, 46, 56, 105),
                        _ => null,
                    };
                }

                if (tileColor is not { } col) continue;

                var wx0 = ox + lx;
                var wz0 = oz + lz;
                var wx1 = ox + Math.Min(w, lx + step);
                var wz1 = oz + Math.Min(d, lz + step);
                var y00 = CornerElevMetres(map, lx, lz, hq) + 0.08;
                var y10 = CornerElevMetres(map, Math.Min(w - 1, lx + step), lz, hq) + 0.08;
                var y11 = CornerElevMetres(map, Math.Min(w - 1, lx + step), Math.Min(d - 1, lz + step), hq) + 0.08;
                var y01 = CornerElevMetres(map, lx, Math.Min(d - 1, lz + step), hq) + 0.08;

                var c0 = new WorldPosition(gox + wx0 * cs, y00, goz + wz0 * cs);
                var c1 = new WorldPosition(gox + wx1 * cs, y10, goz + wz0 * cs);
                var c2 = new WorldPosition(gox + wx1 * cs, y11, goz + wz1 * cs);
                var c3 = new WorldPosition(gox + wx0 * cs, y01, goz + wz1 * cs);

                DrawProjectedQuad(draw, view, origin, size, c0, c1, c2, c3, col, pts);
            }
        }
    }

    private void Draw3DBaseBoundary(RenderDraw draw, CameraVisualSnapshot view, Vector2 origin, Vector2 size, DecodedMap map)
    {
        var x0 = map.Snapshot.BaseMinCellX;
        var x1 = map.Snapshot.BaseMaxCellX + 1;
        var z0 = map.Snapshot.BaseMinCellZ;
        var z1 = map.Snapshot.BaseMaxCellZ + 1;

        var backCol = new Color(12, 16, 26, 145);
        var goldCol = new Color(236, 198, 108, 225);

        DrawTerrainPolyline(draw, view, origin, size, map, x0, z0, x1, z0, stepCells: 4, 0.16, backCol, 4.6f);
        DrawTerrainPolyline(draw, view, origin, size, map, x1, z0, x1, z1, stepCells: 4, 0.16, backCol, 4.6f);
        DrawTerrainPolyline(draw, view, origin, size, map, x1, z1, x0, z1, stepCells: 4, 0.16, backCol, 4.6f);
        DrawTerrainPolyline(draw, view, origin, size, map, x0, z1, x0, z0, stepCells: 4, 0.16, backCol, 4.6f);

        DrawTerrainPolyline(draw, view, origin, size, map, x0, z0, x1, z0, stepCells: 4, 0.16, goldCol, 2.2f);
        DrawTerrainPolyline(draw, view, origin, size, map, x1, z0, x1, z1, stepCells: 4, 0.16, goldCol, 2.2f);
        DrawTerrainPolyline(draw, view, origin, size, map, x1, z1, x0, z1, stepCells: 4, 0.16, goldCol, 2.2f);
        DrawTerrainPolyline(draw, view, origin, size, map, x0, z1, x0, z0, stepCells: 4, 0.16, goldCol, 2.2f);
    }

    private void Draw3DSnapGrid(
        RenderDraw draw,
        CameraVisualSnapshot view,
        Vector2 origin,
        Vector2 size,
        DecodedMap map,
        float gridSizeMetres,
        int centerX,
        int centerZ)
    {
        var stepCells = Math.Max(1, (int)MathF.Round(gridSizeMetres * 2f));
        var radiusSteps = Math.Clamp((int)Math.Round(18.0 / Math.Max(0.5, gridSizeMetres)), 4, 11);
        var snapX = (int)MathF.Round(centerX / (float)stepCells) * stepCells;
        var snapZ = (int)MathF.Round(centerZ / (float)stepCells) * stepCells;
        var span = radiusSteps * stepCells;
        var segStep = Math.Max(2, stepCells);

        for (var i = -radiusSteps; i <= radiusSteps; i++)
        {
            var fade = 1f - Math.Abs(i) / (float)(radiusSteps + 1);
            var alpha = (byte)Math.Clamp((int)(fade * 66f), 16, 66);
            var col = new Color(255, 255, 255, alpha);

            var gx = snapX + i * stepCells;
            DrawTerrainPolyline(draw, view, origin, size, map, gx, snapZ - span, gx, snapZ + span, segStep, 0.10, col, 1.1f);
            var gz = snapZ + i * stepCells;
            DrawTerrainPolyline(draw, view, origin, size, map, snapX - span, gz, snapX + span, gz, segStep, 0.10, col, 1.1f);
        }
    }

    private void Draw3DCursorGuides(
        RenderDraw draw,
        CameraVisualSnapshot view,
        Vector2 origin,
        Vector2 size,
        DecodedMap map,
        int curX,
        int curZ,
        bool cardinalLocked)
    {
        var col = cardinalLocked
            ? new Color(246, 214, 128, 145)
            : new Color(190, 228, 255, 92);
        const int span = 32;
        DrawTerrainPolyline(draw, view, origin, size, map, curX - span, curZ, curX + span, curZ, stepCells: 4, 0.15, col, cardinalLocked ? 1.8f : 1.3f);
        DrawTerrainPolyline(draw, view, origin, size, map, curX, curZ - span, curX, curZ + span, stepCells: 4, 0.15, col, cardinalLocked ? 1.8f : 1.3f);
    }

    private static void Draw3DBlueprintQuads(
        RenderDraw draw,
        CameraVisualSnapshot view,
        Vector2 origin,
        Vector2 size,
        BlueprintQuad3D[] quads)
    {
        Span<Vector2> pts = stackalloc Vector2[4];
        var focalPx = size.Y / (2f * MathF.Tan(view.FieldOfViewDegrees * MathF.PI / 360f));
        for (var i = 0; i < quads.Length; i++)
        {
            var q = quads[i];
            // One corner tells when the whole quad is off screen: at twice its reach or more, no other corner can be
            // farther away than this margin.
            var first = view.Project(q.C0, origin, size);
            if (first.Pixel is { } p && first.DepthMetres >= 2f * q.Reach)
            {
                var perMetre = 2f * q.Reach / first.DepthMetres;
                var marginX = perMetre * (focalPx + MathF.Abs(p.X - size.X * 0.5f));
                var marginY = perMetre * (focalPx + MathF.Abs(p.Y - size.Y * 0.5f));
                if (p.X < -marginX || p.X > size.X + marginX || p.Y < -marginY || p.Y > size.Y + marginY) continue;
            }
            DrawProjectedQuad(draw, view, origin, size, q.C0, q.C1, q.C2, q.C3, q.Color, pts);
        }
    }

    private static void DrawProjectedQuad(
        RenderDraw draw,
        CameraVisualSnapshot view,
        Vector2 origin,
        Vector2 size,
        WorldPosition c0,
        WorldPosition c1,
        WorldPosition c2,
        WorldPosition c3,
        Color color,
        Span<Vector2> pts)
    {
        var pr0 = view.Project(c0, origin, size);
        if (!pr0.WithinDepth || pr0.Pixel is not { } p0) return;
        var pr1 = view.Project(c1, origin, size);
        if (!pr1.WithinDepth || pr1.Pixel is not { } p1) return;
        var pr2 = view.Project(c2, origin, size);
        if (!pr2.WithinDepth || pr2.Pixel is not { } p2) return;
        var pr3 = view.Project(c3, origin, size);
        if (!pr3.WithinDepth || pr3.Pixel is not { } p3) return;

        // Cheap screen-bounds reject so off-screen quads don't waste draw calls.
        var minX = MathF.Min(MathF.Min(p0.X, p1.X), MathF.Min(p2.X, p3.X));
        var maxX = MathF.Max(MathF.Max(p0.X, p1.X), MathF.Max(p2.X, p3.X));
        if (maxX < 0f || minX > size.X) return;
        var minY = MathF.Min(MathF.Min(p0.Y, p1.Y), MathF.Min(p2.Y, p3.Y));
        var maxY = MathF.Max(MathF.Max(p0.Y, p1.Y), MathF.Max(p2.Y, p3.Y));
        if (maxY < 0f || minY > size.Y) return;

        // RenderDraw.FillPolygon expects clockwise screen winding (positive 2D cross product when Y goes down).
        var cross = (p1.X - p0.X) * (p2.Y - p0.Y) - (p1.Y - p0.Y) * (p2.X - p0.X);
        if (cross >= 0f)
        {
            pts[0] = p0;
            pts[1] = p1;
            pts[2] = p2;
            pts[3] = p3;
        }
        else
        {
            pts[0] = p0;
            pts[1] = p3;
            pts[2] = p2;
            pts[3] = p1;
        }
        draw.FillPolygon(pts, color);
    }

    private void DrawTerrainPolyline(
        RenderDraw draw,
        CameraVisualSnapshot view,
        Vector2 origin,
        Vector2 size,
        DecodedMap map,
        int ax,
        int az,
        int bx,
        int bz,
        int stepCells,
        double yOffsetMetres,
        Color color,
        float thickness)
    {
        var dx = bx - ax;
        var dz = bz - az;
        var maxDelta = Math.Max(Math.Abs(dx), Math.Abs(dz));
        var segs = Math.Clamp((maxDelta + stepCells - 1) / Math.Max(1, stepCells), 1, _polyScratch.Length - 1);

        var count = 0;
        for (var i = 0; i <= segs; i++)
        {
            var cx = ax + (dx * i) / segs;
            var cz = az + (dz * i) / segs;
            var wp = map.CellSurfaceWorldPos(cx, cz, yOffsetMetres);
            var pr = view.Project(wp, origin, size);
            if (pr.WithinDepth && pr.Pixel is { } px &&
                px.X >= -size.X && px.X <= size.X * 2f &&
                px.Y >= -size.Y && px.Y <= size.Y * 2f)
            {
                _polyScratch[count++] = px;
            }
            else
            {
                if (count >= 2)
                    draw.Polyline(_polyScratch.AsSpan(0, count), color, thickness);
                count = 0;
            }
        }
        if (count >= 2)
            draw.Polyline(_polyScratch.AsSpan(0, count), color, thickness);
    }

    private static int SampleLocalQ(ushort[] heights, int w, int d, int lx, int lz, int fallback)
    {
        if (lx < 0 || lz < 0 || lx >= w || lz >= d) return fallback;
        var v = heights[lz * w + lx];
        return v > 0 ? v : fallback;
    }

    private static double CornerElevMetres(DecodedMap map, int lx, int lz, int fallbackQ)
    {
        var cx = Math.Clamp(lx, 0, map.Width - 1);
        var cz = Math.Clamp(lz, 0, map.Depth - 1);
        var hq = map.HeightsQ[cz * map.Width + cx];
        return map.ElevMetresFromQ(hq > 0 ? hq : fallbackQ);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _wantActive = false;
        if (_subscribed)
        {
            _subscribed = false;
            try { Camera.Changed -= OnCameraChanged; } catch { }
        }
        CameraLease? lease;
        lock (_gate)
        {
            lease = _lease;
            _lease = null;
        }
        if (lease is { } active)
            Client.Post(() => _ = SafeEndAsync(active));
    }

    private void ClampTargetToMap(DecodedMap map)
    {
        var cs = (double)map.Snapshot.CellSize;
        var minX = map.Snapshot.GridOriginX + (map.Snapshot.OriginCellX - 24) * cs;
        var maxX = map.Snapshot.GridOriginX + (map.Snapshot.OriginCellX + map.Width + 24) * cs;
        var minZ = map.Snapshot.GridOriginZ + (map.Snapshot.OriginCellZ - 24) * cs;
        var maxZ = map.Snapshot.GridOriginZ + (map.Snapshot.OriginCellZ + map.Depth + 24) * cs;
        _targetX = Math.Clamp(_targetX, minX, maxX);
        _targetZ = Math.Clamp(_targetZ, minZ, maxZ);

        var cx = (int)Math.Floor((_targetX - map.Snapshot.GridOriginX) / cs);
        var cz = (int)Math.Floor((_targetZ - map.Snapshot.GridOriginZ) / cs);
        if (map.SampleWorldSurfaceMetres(cx, cz) is { } gy)
            _targetY += (gy - _targetY) * 0.25; // smooth vertical ground-following so panning over hills never jerks
    }

    private CameraPose BuildCurrentPose()
    {
        var horiz = _distance * Math.Cos(_pitch);
        var vert = _distance * Math.Sin(_pitch);
        var eye = new WorldPosition(
            _targetX - Math.Sin(_yaw) * horiz,
            _targetY + vert,
            _targetZ - Math.Cos(_yaw) * horiz);
        var target = new WorldPosition(_targetX, _targetY, _targetZ);
        return CameraPose.LookAt(eye, target, Vector3.UnitY);
    }

    private void PushPose()
    {
        if (_disposed || !_wantActive || !_hasTarget) return;
        var pose = BuildCurrentPose();
        var shouldPost = false;
        lock (_gate)
        {
            _desiredPose = pose;
            _poseDirty = true;
            shouldPost = !_opInFlight && Environment.TickCount64 >= _retryAfterMs;
        }
        if (shouldPost)
            Client.Post(() => _ = PumpLeaseAsync());
    }

    private void EnsureSubscribed()
    {
        if (_subscribed) return;
        try
        {
            Camera.Changed += OnCameraChanged;
            _subscribed = true;
        }
        catch { }
    }

    private void OnCameraChanged(CameraChange change)
    {
        if (change.Kind != CameraChangeKind.Ended) return;
        lock (_gate)
        {
            if (_lease is { } cur && cur.Value == change.Lease.Value)
            {
                _lease = null;
                if (change.EndReason is not CameraEndReason.Released and not CameraEndReason.WorldStopped)
                    _log.Info($"3D camera ended externally ({change.EndReason}: {change.Reason ?? change.ReasonCode.ToString()})");
            }
        }
    }

    private async Task PumpLeaseAsync()
    {
        while (true)
        {
            bool want;
            CameraLease? lease;
            CameraPose? pose;
            lock (_gate)
            {
                if (_opInFlight) return;
                want = _wantActive && !_disposed;
                lease = _lease;
                pose = _desiredPose;

                if (!want)
                {
                    if (lease is null) return;
                    _opInFlight = true;
                }
                else
                {
                    if (pose is null || (!_poseDirty && lease is not null) || Environment.TickCount64 < _retryAfterMs)
                        return;
                    _poseDirty = false;
                    _opInFlight = true;
                }
            }

            try
            {
                if (!want && lease is { } endLease)
                {
                    await SafeEndAsync(endLease);
                    lock (_gate)
                    {
                        if (_lease is { } cur && cur.Value == endLease.Value)
                            _lease = null;
                        _opInFlight = false;
                    }
                    continue;
                }

                if (want && pose is { } targetPose)
                {
                    var path = new CameraPath([new CameraKey(TimeSpan.Zero, targetPose)]);
                    if (lease is null)
                    {
                        var req = new CameraOverride(
                            Path: path,
                            Duration: TimeSpan.FromSeconds(120),
                            Priority: 100,
                            Blend: new CameraBlend(TimeSpan.FromMilliseconds(220), TimeSpan.FromMilliseconds(220)));
                        var res = await Camera.SetLocal(req);
                        lock (_gate)
                        {
                            if (res.Ok)
                            {
                                _lease = res.Lease;
                                _lastRenewMs = Environment.TickCount64;
                                _lastFailure = null;
                                _log.Info($"3D bird's-eye camera active (lease {res.Lease.Value})");
                            }
                            else
                            {
                                if (res.MayHaveApplied && res.Lease.Value != 0)
                                    _lease = res.Lease;
                                NoteFailure($"SetLocal refused ({res.ReasonCode}: {res.Reason})");
                            }
                            _opInFlight = false;
                        }
                    }
                    else
                    {
                        var req = new CameraOverride(
                            Path: path,
                            Duration: TimeSpan.FromSeconds(120),
                            Priority: 100,
                            Blend: new CameraBlend(TimeSpan.Zero, TimeSpan.FromMilliseconds(200)));
                        var res = await Camera.Update(lease.Value, req, CameraUpdateTiming.Restart);
                        lock (_gate)
                        {
                            if (res.Ok)
                            {
                                _lastRenewMs = Environment.TickCount64;
                                _lastFailure = null;
                            }
                            else
                            {
                                // A refused update leaves the lease running: keep it, or nothing could end it any more.
                                if (res.ReasonCode == CameraReason.UnknownLease)
                                    _lease = null;
                                NoteFailure($"Update refused ({res.ReasonCode}: {res.Reason})");
                            }
                            _opInFlight = false;
                        }
                    }
                }
                else
                {
                    lock (_gate) { _opInFlight = false; }
                    return;
                }
            }
            catch (Exception e)
            {
                // Keep the lease: Changed clears it when it ends, and Release still has to end it.
                lock (_gate)
                {
                    NoteFailure($"{e.GetType().Name}: {e.Message}");
                    _opInFlight = false;
                    if (_wantActive || _disposed) return;
                }
            }
        }
    }

    // Under _gate: hold off the next try, and log each reason once until the camera works again.
    private void NoteFailure(string what)
    {
        _poseDirty = true;
        _retryAfterMs = Environment.TickCount64 + RetryDelayMs;
        if (_disposed || _lastFailure == what) return;
        _lastFailure = what;
        _log.Warn($"3D camera: {what}; trying again every {RetryDelayMs / 1000.0:0.#} s");
    }

    private async Task SafeEndAsync(CameraLease lease)
    {
        try
        {
            await Camera.End(lease);
        }
        catch (Exception e)
        {
            _log.Info($"3D camera End note ({e.GetType().Name}: {e.Message})");
        }
    }

    private static double WrapAngle(double rad)
    {
        while (rad > Math.PI) rad -= 2.0 * Math.PI;
        while (rad < -Math.PI) rad += 2.0 * Math.PI;
        return rad;
    }

    private static Color BlueprintCellColor(RoadCell cell, TopoFlags flags, bool outside, bool isEdge)
    {
        if (outside)
            return new Color(216, 86, 86, isEdge ? (byte)205 : (byte)128);
        if (flags.HasFlag(TopoFlags.Building) && !cell.IsBridgeDeck && !cell.OnBuilt)
            return new Color(242, 94, 74, isEdge ? (byte)215 : (byte)150);
        if (cell.IsBridgeDeck)
        {
            if (cell.IsBridgePier)
                return new Color(248, 216, 152, 200);
            if (cell.Zone == RoadZone.Wall)
                return new Color(236, 168, 114, isEdge ? (byte)220 : (byte)175);
            return new Color(228, 152, 94, isEdge ? (byte)210 : (byte)155);
        }
        return cell.Zone switch
        {
            RoadZone.Water => new Color(56, 186, 242, isEdge ? (byte)215 : (byte)162),
            RoadZone.Curb => new Color(248, 242, 228, isEdge ? (byte)215 : (byte)172),
            RoadZone.Sidewalk => new Color(176, 204, 236, isEdge ? (byte)205 : (byte)140),
            RoadZone.Median => new Color(154, 222, 138, 162),
            RoadZone.Wall => new Color(216, 184, 236, isEdge ? (byte)215 : (byte)172),
            RoadZone.Foundation => new Color(156, 164, 180, 125),
            RoadZone.Carve => new Color(120, 130, 146, 115),
            RoadZone.PlotPad => isEdge
                ? new Color(168, 236, 176, 200)
                : new Color(112, 204, 142, 122),
            RoadZone.PlotGate => new Color(118, 236, 255, 220),
            _ => isEdge
                ? new Color(255, 242, 188, 210)
                : new Color(238, 198, 104, 145),
        };
    }
}
