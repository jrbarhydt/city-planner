using System.Numerics;
using Kiln;

namespace CityPlanner;

/// <summary>The build level: an elevation that everything new is built at, whatever the ground is there. A height still counts from
/// it. Each piece keeps its own, so turning the build level off moves nothing.</summary>
internal sealed partial class PlannerMode
{
    private const int MaxLevelsKept = 40;
    private const int LevelReachCells = 80; // above the highest ground and below the lowest

    private int? _buildLevel;    // the cell over the ground that it stands for
    private bool _pickingLevel;  // the next click on the map gives it

    private (int X, int Z)? _levelAt; // the cell of the map under the pointer

    private readonly record struct LevelSpot(int Level, string Of);

    private static double LevelMetres(DecodedMap map, int level) => map.Snapshot.GridOriginY + level * (double)map.Snapshot.CellSize;

    private string LevelText(int level) => _map is { } map ? $"{LevelMetres(map, level):0.0} m" : "";

    /// <summary>The level of a surface: whole cells, as what stands on it does.</summary>
    private static int LevelOver(float surfaceY) => (int)MathF.Floor(surfaceY - 0.001f) + 1;

    // ---- setting it ----

    private void SetBuildLevel(int? level)
    {
        _pickingLevel = false;
        if (_map is not { } map) return;
        if (level is { } at) level = Math.Clamp(at, LowestLevel(map), HighestLevel(map));
        if (level == _buildLevel) return;
        _buildLevel = level;
        KeepLevel(map);
        RequestBaseMapRerender();
    }

    private static int LowestLevel(DecodedMap map) => CellAt(map, map.MinElevMetres) - LevelReachCells;

    private static int HighestLevel(DecodedMap map) => CellAt(map, map.MaxElevMetres) + LevelReachCells;

    private static int CellAt(DecodedMap map, float metres) => (int)Math.Round((metres - map.Snapshot.GridOriginY) / map.Snapshot.CellSize);

    /// <summary>On: off. Off: the next click on the map gives it.</summary>
    private void ToggleBuildLevel(PlannerClientConfig s)
    {
        if (_pickingLevel) _pickingLevel = false;
        else if (_buildLevel is not null) SetBuildLevel(null);
        else PickBuildLevel(s);
    }

    private void PickBuildLevel(PlannerClientConfig s)
    {
        if (_map is null || _building) return;
        StopNodeDrag();
        CloseLayerMenu();
        _pickingLevel = true;
        if (_menuPad) UsePanel(s, PadPanel.Middle);
    }

    // ---- kept for each base ----

    private static string BaseKey(DecodedMap map) =>
        $"{(map.Snapshot.BaseMinCellX + map.Snapshot.BaseMaxCellX) / 2},{(map.Snapshot.BaseMinCellZ + map.Snapshot.BaseMaxCellZ) / 2},";

    private void KeepLevel(DecodedMap map)
    {
        var s = config.Value;
        var key = BaseKey(map);
        s.BuildLevels.RemoveAll(l => l.StartsWith(key, StringComparison.Ordinal));
        if (_buildLevel is { } level) s.BuildLevels.Add(key + level);
        if (s.BuildLevels.Count > MaxLevelsKept) s.BuildLevels.RemoveAt(0);
        SaveConfigLater();
    }

    private void RecallLevel(DecodedMap map)
    {
        var key = BaseKey(map);
        _pickingLevel = false;
        _buildLevel = config.Value.BuildLevels.Find(l => l.StartsWith(key, StringComparison.Ordinal)) is { } kept && int.TryParse(kept.AsSpan(key.Length), out var level)
            ? Math.Clamp(level, LowestLevel(map), HighestLevel(map)) : null;
    }

    // ---- what is how high ----

    /// <summary>The elevation at a place: the floor of what is on top there, a road's surface or a canal's banks. Else the ground.</summary>
    private LevelSpot? LevelAt(IReadOnlyList<MapItem> layers, int x, int z)
    {
        if (_map is not { } map) return null;
        foreach (var layer in layers)
            if (ItemOf(layer) is { } item && FloorOf(layer, map, x, z) is { } floor) return new(floor, ItemName(item));
        return map.SampleWorldSurfaceCellY(x, z) is { } ground ? new(LevelOver(ground), "the ground") : null;
    }

    /// <summary>How high it is where a road starts, for one that stays that high. Its own height isn't in it.</summary>
    private int? FloorAtStart(PlannedChain road)
    {
        if (_map is not { } map || road.Chain.Points.Count == 0) return null;
        var (x, z) = (road.Chain.Points[0].CellX, road.Chain.Points[0].CellZ);
        if (FindNetworkItem(road.ReplacingEntryId) is { Chain: { } built } item && FloorOf(new(null, item.EntryId), map, x, z) is { } floor)
            return built.Level is not null || built.LevelEnds ? floor - built.HeightCells : floor;
        var there = new List<MapItem>();
        FindLayers(x, z, 0.5f, there);
        there.RemoveAll(l => l.Planned is PlannedChain c && (ReferenceEquals(c, road) || _line.Contains(c)));
        return LevelAt(there, x, z)?.Level;
    }

    private int? FloorOf(MapItem layer, DecodedMap map, int x, int z)
    {
        switch (ItemOf(layer))
        {
            case PlannedChain { Level: { } level } chain:
                return level + chain.HeightCells;
            case PlannedPlot { Level: { } level } plot:
                return plot.Profile.IsPond ? level : level + plot.Profile.ElevationOffsetCells;
            case PlannedChain chain when layer.Planned is not null:
            {
                var index = _chains.IndexOf(chain);
                var own = _footprint.Columns?.Where(q => q.Value.Primary.ChainIndex == index).Select(q => (q.Key, q.Value.Primary.SurfaceY));
                return Nearest(own, x, z) is { } y ? LevelOver(y) : null;
            }
            case PlannedPlot plot when layer.Planned is not null:
            {
                var index = _plots.IndexOf(plot);
                if (_plotFootprint.Columns is not { } floors) return null;
                foreach (var col in floors.Values)
                    if (col.PlotIndex == index && col.InsidePlot && !col.Inner) return plot.Profile.IsPond ? col.GroundY + plot.Profile.WaterDownCells + 1 : col.PadY + 1;
                return null;
            }
            case PlannedChain chain when RoadGeometry.IsPlainRoad(chain.Profile) || chain.Profile.IsBridge:
                return Nearest(BuiltHeights(layer.Entry, chain, map), x, z) is { } lane ? LevelOver(lane) : null;
            case { } built:
                return Middle(BuiltHeights(layer.Entry, built, map).Select(o => o.Y));
            default:
                return null;
        }

        static float? Nearest(IEnumerable<((int X, int Z) Key, float Y)>? columns, int x, int z)
        {
            float? best = null;
            var least = long.MaxValue;
            foreach (var (key, y) in columns ?? [])
            {
                long dx = key.X - x, dz = key.Z - z;
                if (dx * dx + dz * dz is var far && far >= least) continue;
                (least, best) = (far, y);
            }
            return best;
        }

        // Houses on a plot are higher than its floor, but hardly cover most of it.
        static int? Middle(IEnumerable<float> heights)
        {
            var sorted = heights.Order().ToList();
            return sorted.Count > 0 ? LevelOver(sorted[(sorted.Count - 1) / 2]) : null;
        }
    }

    private (long Entry, object Item, DecodedMap Map, List<((int X, int Z) Key, float Y)> Heights)? _builtHeights;

    /// <summary>How high something built lies, from what the map shows there, without what stands out of it. The last one is kept, as it is
    /// asked for in every frame while the pointer is on it.</summary>
    private List<((int X, int Z) Key, float Y)> BuiltHeights(long entry, object item, DecodedMap map)
    {
        if (_builtHeights is { } kept && kept.Entry == entry && ReferenceEquals(kept.Item, item) && ReferenceEquals(kept.Map, map)) return kept.Heights;
        var surface = RoadSurface(map);
        var heights = new List<((int X, int Z) Key, float Y)>();
        void Add((int X, int Z) key, int above)
        {
            int lx = key.X - map.Snapshot.OriginCellX, lz = key.Z - map.Snapshot.OriginCellZ;
            if (lx < 0 || lz < 0 || lx >= map.Width || lz >= map.Depth || map.Flags[lz * map.Width + lx].HasFlag(TopoFlags.Water)) return;
            if (surface(key.X, key.Z) is { } top) heights.Add((key, top - above));
        }
        if (item is PlannedChain chain)
        {
            foreach (var (key, col) in RoadGeometry.RasterizeMulti([chain], (_, _) => 0f).Columns ?? [])
                if (col.Primary.Zone != RoadZone.Water) Add(key, RoadGeometry.TopCells(chain.Profile, col.Primary));
        }
        else if (item is PlannedPlot plot)
        {
            foreach (var (key, col) in PlotGeometry.RasterizeMulti([plot], (_, _) => 0f).Columns ?? [])
                if (plot.Profile.IsPond ? !col.InsidePlot : col is { InsidePlot: true, Part: PlotPart.None, Zone: RoadZone.PlotPad }) Add(key, 0);
        }
        _builtHeights = (entry, item, map, heights);
        return heights;
    }

    private static int? LevelOf(object? item) => item is PlannedChain chain ? chain.Level : (item as PlannedPlot)?.Level;

    private void GiveLevel(object item, int? level)
    {
        if (item is PlannedPlot plot) plot.Level = level;
        if (item is not PlannedChain chain) return;
        if (level is null ? chain.IsFlat : chain.Level is null && chain.HeightCells == 0) chain.LevelEnds = false;
        if (level is not null) chain.HugTerrain = false;
        chain.Level = level;
        if (ReferenceEquals(item, _edited) && ToolOf(item) == PlannerTool.Roads) LoadGround(config.Value, chain);
    }

    /// <summary>Whether the build level, or the own one of what is selected, decides instead of the ground.</summary>
    private bool HasLevel => _edited is { } item ? LevelOf(item) is not null : _buildLevel is not null;

    // ---- giving it to what is there ----

    /// <summary>Brings a piece to an elevation, or back to the ground. A built one is changed as with the options: it is built again.</summary>
    private void MoveToLevel(MapItem layer, int? level)
    {
        if (_building || IsLocked(layer)) return;
        Select(layer);
        if (SelectedItem() is not { } item || LevelOf(item) == level) return;
        GiveLevel(item, level);
        MarkSelectedEditTouched();
        OnPlanEdited(immediatePreview: true);
    }

    /// <summary>All that is planned and not built yet.</summary>
    private List<object> UnbuiltPlans() => [.. _chains.Where(c => c.ReplacingEntryId == 0), .. _plots.Where(p => p.ReplacingEntryId == 0)];

    private void MovePlansTo(int level)
    {
        if (_building) return;
        var plans = UnbuiltPlans();
        if (plans.Count == 0) return;
        foreach (var item in plans) GiveLevel(item, level);
        OnPlanEdited(immediatePreview: true);
        SetFeedback($"{(plans.Count == 1 ? "1 plan is" : $"{plans.Count} plans are")} at {LevelText(level)} now.", isError: false);
    }

    // ---- in the bar under the map ----

    private const float LevelW = 300;

    private void DrawBuildLevel(PlannerClientConfig s, float x, float y, bool enabled)
    {
        var g = _g;
        const float h = 34, side = 34, label = 134;
        g.Rect(x - 12, y + 8, 1, 30, GameLook.Rule);
        y += 6;
        if (_buildLevel is not { } level || _pickingLevel)
        {
            var text = _pickingLevel ? "Click the ground or a piece" : "Build level: off";
            if (g.Toggle("B.level", x, y, LevelW - 12, h, Icon.Elevation, text, _pickingLevel, enabled)) ToggleBuildLevel(s);
            g.Tooltip(_pickingLevel ? "Stop" : "Pick the build level", "L");
            return;
        }
        if (g.Toggle("B.level", x, y, label, h, Icon.Elevation, "Build level", true, enabled)) ToggleBuildLevel(s);
        g.Tooltip("Turn off", "L");
        x += label + 4;
        if (g.IconButton("B.level.less", x, y, side, h, Icon.Minus, enabled: enabled && _map is { } a && level > LowestLevel(a), size: 16)) SetBuildLevel(level - 1);
        g.Tooltip("Lower by 0.5 m");
        x += side;
        const float value = LevelW - 12 - label - 4 - side * 2;
        var hit = g.Hit("B.level.pick", x, y, value, h, enabled);
        g.Rect(x, y, value, h, hit.Hovered ? GameLook.Hover : GameLook.Field);
        g.Outline(x, y, value, h, GameLook.FieldEdge);
        if (hit.Focused) g.Outline(x, y, value, h, GameLook.Gold, 2);
        g.Text(LevelText(level), x + value / 2, y + h / 2, 17.5f, GameLook.Gold, align: 0.5f, maxW: value - 6);
        g.Tooltip("Pick another");
        if (hit.Clicked) PickBuildLevel(s);
        x += value;
        if (g.IconButton("B.level.more", x, y, side, h, Icon.Plus, enabled: enabled && _map is { } b && level < HighestLevel(b), size: 16)) SetBuildLevel(level + 1);
        g.Tooltip("Higher by 0.5 m");
    }

    /// <summary>What a click would take, while the build level is picked.</summary>
    private string PickLevelTag(int x, int z) =>
        LevelAt(_under, x, z) is { } spot ? $"Build level {LevelText(spot.Level)}, {spot.Of}" : "";
}
