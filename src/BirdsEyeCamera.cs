using System.Numerics;
using Kiln;

namespace CityPlanner;

/// <summary>
/// Optional live 3D bird's-eye camera mode (Cities: Skylines style) driven by <see cref="Camera.SetLocal"/> and
/// rendered with translucent depth-tested 3D blueprint overlays via <see cref="Render.CreateFaces"/>.
/// Camera lease calls run on the client world thread via <see cref="Client.Post"/>; picking and projection run
/// synchronously on the render thread against the cached <see cref="DecodedMap"/> heightfield for zero-latency aim.
/// </summary>
internal sealed class BirdsEyeCamera : IDisposable
{
    private const double MinDistance = 10.0;
    private const double MaxDistance = 165.0;
    private const double MinPitchRad = 26.0 * Math.PI / 180.0;
    private const double MaxPitchRad = 85.5 * Math.PI / 180.0;
    private const double DefaultPitchRad = 60.0 * Math.PI / 180.0;
    private const double DefaultDistance = 42.0;
    private const long RenewIntervalMs = 45_000;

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
    private bool _disposed;

    // Depth-tested 3D blueprint overlay + base boundary ribbon.
    private WorldFaceBatch? _blueprintBatch;
    private WorldFaceBatch? _boundaryBatch;
    private bool _facesVisible;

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
        RebuildBaseBoundaryFaces(map);
        if (_wantActive)
            PushPose(force: true);
    }

    /// <summary>Activates the 3D bird's-eye camera and shows the 3D blueprint overlays.</summary>
    public void Activate(DecodedMap? map)
    {
        if (_disposed || !Available) return;
        EnsureSubscribed();
        if (map is not null && !_hasTarget)
            ResetToMap(map);
        else if (map is not null && _boundaryBatch is null)
            RebuildBaseBoundaryFaces(map);

        var wasActive = _wantActive;
        _wantActive = true;
        SetFacesVisible(true);
        if (_hasTarget)
            PushPose(force: !wasActive);
    }

    /// <summary>Releases the 3D camera smoothly back to the game's normal camera and hides 3D overlays.</summary>
    public void Release()
    {
        SetFacesVisible(false);
        lock (_gate)
        {
            if (!_wantActive && _lease is null) return;
            _wantActive = false;
            _poseDirty = false;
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
        PushPose(force: false);
    }

    /// <summary>Orbits camera yaw and pitch smoothly.</summary>
    public void Orbit(double deltaYawRad, double deltaPitchRad)
    {
        _yaw = WrapAngle(_yaw + deltaYawRad);
        _pitch = Math.Clamp(_pitch + deltaPitchRad, MinPitchRad, MaxPitchRad);
        PushPose(force: false);
    }

    /// <summary>Zooms closer or farther along the camera's orbit arm.</summary>
    public void ZoomByFactor(double factor)
    {
        _distance = Math.Clamp(_distance * factor, MinDistance, MaxDistance);
        PushPose(force: false);
    }

    /// <summary>Snaps yaw back to North-up (0 deg).</summary>
    public void ResetNorth()
    {
        _yaw = 0.0;
        PushPose(force: false);
    }

    /// <summary>Toggles between Cities: Skylines angled overview (~58 deg) and nearly straight top-down (~84 deg).</summary>
    public void ToggleTopDownTilt()
    {
        _pitch = _pitch > 74.0 * Math.PI / 180.0
            ? DefaultPitchRad
            : 84.0 * Math.PI / 180.0;
        PushPose(force: false);
    }

    /// <summary>Called once per render frame while 3D view is active to keep the lease renewed and push any pending pose.</summary>
    public void TickActive(DecodedMap? map)
    {
        if (!_wantActive || !Available) return;
        if (map is not null && !_hasTarget)
            ResetToMap(map);

        var now = Environment.TickCount64;
        var needRenew = false;
        lock (_gate)
        {
            if (_lease is not null && now - _lastRenewMs >= RenewIntervalMs)
                needRenew = true;
            else if (_lease is null && !_opInFlight && _hasTarget)
                needRenew = true;
        }
        if (needRenew && _hasTarget)
            PushPose(force: true);
    }

    /// <summary>Reads the latest rendered frame's logical camera snapshot for exact 3D projection and ray picking.</summary>
    public CameraVisualSnapshot? TryGetRenderedView()
    {
        if (!Available) return null;
        try
        {
            var res = Camera.GetVisual();
            return res.Ok ? res.Snapshot : null;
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
            // Fallback plane intersection at target height if aiming near void/cliff edge inside base bounds.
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

    /// <summary>Updates the depth-tested 3D translucent blueprint overlay from the active planned columns.</summary>
    public void UpdateBlueprintFaces(DecodedMap? map, IReadOnlyDictionary<(int X, int Z), RoadCell>? overlay)
    {
        if (_disposed) return;
        if (map is null || overlay is null || overlay.Count == 0)
        {
            if (_blueprintBatch is not null)
            {
                try { _blueprintBatch.SetFaces(ReadOnlySpan<WorldFace>.Empty); }
                catch { }
            }
            return;
        }

        var cs = map.Snapshot.CellSize;
        var origin = new WorldPosition(
            map.Snapshot.GridOriginX + map.Snapshot.OriginCellX * cs,
            map.Snapshot.GridOriginY + map.Snapshot.OriginCellY * cs,
            map.Snapshot.GridOriginZ + map.Snapshot.OriginCellZ * cs);

        var maxFaces = Math.Min(overlay.Count, 32_000);
        var faces = new List<WorldFace>(maxFaces);
        var stride = overlay.Count > maxFaces ? (overlay.Count / maxFaces) + 1 : 1;
        var idx = 0;
        var cellYOrig = map.Snapshot.OriginCellY;
        var cellXOrig = map.Snapshot.OriginCellX;
        var cellZOrig = map.Snapshot.OriginCellZ;

        foreach (var ((cx, cz), cell) in overlay)
        {
            if (stride > 1 && (idx++ % stride) != 0) continue;
            var rx = (cx - cellXOrig) * cs;
            var rz = (cz - cellZOrig) * cs;
            // Lift face slightly above the planned elevation (or terrain) so it never z-fights the ground.
            var surfCellY = cell.SurfaceY;
            var groundCellY = map.SampleWorldSurfaceCellY(cx, cz) ?? surfCellY;
            var drawCellY = cell.Zone == RoadZone.Water
                ? MathF.Min(surfCellY, groundCellY + 0.15f)
                : MathF.Max(surfCellY, groundCellY) + 0.12f;
            var ry = (drawCellY - cellYOrig) * cs;

            var col = ZoneFaceColor(cell.Zone);
            faces.Add(new WorldFace(
                new Vector3(rx, ry, rz),
                new Vector3(0f, 0f, cs),
                new Vector3(cs, 0f, 0f),
                col));
        }

        var opts = new WorldFaceOptions
        {
            Origin = origin,
            Depth = WorldFaceDepth.TestedOrPlain,
            OccludedAlpha = 0.22f,
            DepthBias = 0.08f,
            DepthBiasPerMetre = 0.002f,
            CullBackFaces = false,
            Hidden = !_facesVisible,
            Priority = 10,
        };

        try
        {
            if (_blueprintBatch is null || _blueprintBatch.State != WorldFaceBatchState.Live)
            {
                _blueprintBatch?.Dispose();
                _blueprintBatch = Render.CreateFaces(faces.ToArray(), opts, "City Planner 3D Blueprint");
            }
            else
            {
                _blueprintBatch.SetOptions(opts);
                _blueprintBatch.SetFaces(faces.ToArray());
            }
        }
        catch (Exception e)
        {
            _log.Info($"3D blueprint faces unavailable ({e.GetType().Name}: {e.Message})");
        }
    }

    public void RebuildBaseBoundaryFaces(DecodedMap map)
    {
        if (_disposed) return;
        var cs = map.Snapshot.CellSize;
        var origin = new WorldPosition(
            map.Snapshot.GridOriginX + map.Snapshot.OriginCellX * cs,
            map.Snapshot.GridOriginY + map.Snapshot.OriginCellY * cs,
            map.Snapshot.GridOriginZ + map.Snapshot.OriginCellZ * cs);

        var x0 = map.Snapshot.BaseMinCellX;
        var x1 = map.Snapshot.BaseMaxCellX;
        var z0 = map.Snapshot.BaseMinCellZ;
        var z1 = map.Snapshot.BaseMaxCellZ;
        var faces = new List<WorldFace>(512);
        var borderCol = new Color(236, 198, 108, 120);
        const int segCells = 4;

        void AddEdgeRibbon(int ax, int az, int bx, int bz)
        {
            var dx = bx - ax;
            var dz = bz - az;
            var steps = Math.Max(1, Math.Max(Math.Abs(dx), Math.Abs(dz)) / segCells);
            for (var i = 0; i < steps; i++)
            {
                var cx0 = ax + dx * i / steps;
                var cz0 = az + dz * i / steps;
                var cx1 = ax + dx * (i + 1) / steps;
                var cz1 = az + dz * (i + 1) / steps;
                var y0 = map.SampleWorldSurfaceCellY(cx0, cz0) ?? map.Snapshot.PlayerCellY;
                var rx = (cx0 - map.Snapshot.OriginCellX) * cs;
                var ry = (y0 - map.Snapshot.OriginCellY) * cs + 0.08f;
                var rz = (cz0 - map.Snapshot.OriginCellZ) * cs;
                var ex = (cx1 - cx0) * cs;
                var ez = (cz1 - cz0) * cs;
                faces.Add(new WorldFace(
                    new Vector3(rx, ry, rz),
                    new Vector3(ex, 0f, ez),
                    new Vector3(0f, 1.4f, 0f),
                    borderCol));
            }
        }

        AddEdgeRibbon(x0, z0, x1 + 1, z0);
        AddEdgeRibbon(x1 + 1, z0, x1 + 1, z1 + 1);
        AddEdgeRibbon(x1 + 1, z1 + 1, x0, z1 + 1);
        AddEdgeRibbon(x0, z1 + 1, x0, z0);

        var opts = new WorldFaceOptions
        {
            Origin = origin,
            Depth = WorldFaceDepth.TestedOrPlain,
            OccludedAlpha = 0.16f,
            DepthBias = 0.05f,
            DepthBiasPerMetre = 0.001f,
            CullBackFaces = false,
            Hidden = !_facesVisible,
            Priority = 5,
        };

        try
        {
            if (_boundaryBatch is null || _boundaryBatch.State != WorldFaceBatchState.Live)
            {
                _boundaryBatch?.Dispose();
                _boundaryBatch = Render.CreateFaces(faces.ToArray(), opts, "City Planner 3D Base Border");
            }
            else
            {
                _boundaryBatch.SetOptions(opts);
                _boundaryBatch.SetFaces(faces.ToArray());
            }
        }
        catch (Exception e)
        {
            _log.Info($"3D base boundary faces unavailable ({e.GetType().Name}: {e.Message})");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _wantActive = false;
        SetFacesVisible(false);
        try { _blueprintBatch?.Dispose(); } catch { }
        try { _boundaryBatch?.Dispose(); } catch { }
        _blueprintBatch = null;
        _boundaryBatch = null;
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

    private void SetFacesVisible(bool visible)
    {
        _facesVisible = visible;
        try
        {
            if (_blueprintBatch is { State: WorldFaceBatchState.Live } bp)
                bp.SetOptions(bp.Options with { Hidden = !visible });
            if (_boundaryBatch is { State: WorldFaceBatchState.Live } bd)
                bd.SetOptions(bd.Options with { Hidden = !visible });
        }
        catch { }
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

    private void PushPose(bool force)
    {
        if (_disposed || !_wantActive || !_hasTarget) return;
        var pose = BuildCurrentPose();
        var shouldPost = false;
        lock (_gate)
        {
            _desiredPose = pose;
            _poseDirty = true;
            if (!_opInFlight || force)
                shouldPost = !_opInFlight;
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
                    if (pose is null || (!_poseDirty && lease is not null))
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
                                _log.Info($"3D bird's-eye camera active (lease {res.Lease.Value})");
                            }
                            else
                            {
                                if (res.MayHaveApplied && res.Lease.Value != 0)
                                    _lease = res.Lease;
                                _log.Warn($"3D camera SetLocal refused ({res.ReasonCode}: {res.Reason})");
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
                            }
                            else
                            {
                                _lease = null;
                                _log.Info($"3D camera Update refused ({res.ReasonCode}: {res.Reason}); will reacquire");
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
                _log.Warn($"3D camera error ({e.GetType().Name}: {e.Message})");
                lock (_gate)
                {
                    _lease = null;
                    _opInFlight = false;
                }
                return;
            }
        }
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

    private static Color ZoneFaceColor(RoadZone zone) => zone switch
    {
        RoadZone.Water => new Color(46, 178, 244, 155),
        RoadZone.Roadway => new Color(242, 198, 96, 145),
        RoadZone.Curb => new Color(255, 224, 138, 175),
        RoadZone.Sidewalk => new Color(196, 206, 224, 130),
        RoadZone.Wall => new Color(224, 156, 86, 170),
        RoadZone.Median => new Color(138, 212, 126, 150),
        RoadZone.Foundation => new Color(160, 148, 132, 110),
        RoadZone.PlotPad => new Color(96, 216, 134, 115),
        RoadZone.PlotGate => new Color(76, 198, 248, 185),
        _ => new Color(220, 200, 140, 125),
    };
}
