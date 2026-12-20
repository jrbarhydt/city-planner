using Kiln;

namespace CityPlanner;

/// <summary>Client settings, saved in city-planner-client.json and shown on Kiln's Settings page.</summary>
public sealed class PlannerClientConfig
{
    [Comment("Show the snap grid over the topographic map.")]
    public bool GridEnabled { get; set; } = true;

    [Comment("Grid spacing in metres: 0.5, 1, 2, 4 or 8 (1 block = 0.5 m).")]
    public float GridSizeMetres { get; set; } = 2f;

    [Comment("Draw elevation contour lines on the topographic map.")]
    public bool ShowContours { get; set; } = true;

    [Comment("Keep the right-side Map Options drawer expanded on the Map tab.")]
    public bool MapOptionsOpen { get; set; } = true;

    [Comment("Active map Info View lens: 0 = Topographic, 1 = Slope / Buildability, 2 = Elevation Heatmap, 3 = Resources.")]
    public int MapInfoView { get; set; }

    [Comment("Show standing tree trunk markers on the topographic map.")]
    public bool ShowTrees { get; set; } = true;

    [Comment("Show base landmark markers (Flame Altar, workstations, storage chests, beds, feeders) on the map.")]
    public bool ShowLandmarks { get; set; } = true;

    [Comment("Show player-planted crops and garden markers on the map.")]
    public bool ShowCrops { get; set; } = true;

    [Comment("Show large rocks, giant mushrooms, ruined trees, and surface obstacles on the map.")]
    public bool ShowObstacles { get; set; }

    [Comment("Highlight lava and shroud lava hazard zones on the map.")]
    public bool ShowHazards { get; set; } = true;

    [Comment("Default road width in metres (1 to 8).")]
    public int RoadWidthMetres { get; set; } = 3;

    [Comment("Follow existing terrain elevation instead of grading smooth slopes between waypoints (plain roads only).")]
    public bool HugTerrain { get; set; }

    [Comment("Draw curved Bezier road segments instead of straight segments.")]
    public bool CurvedRoads { get; set; }

    [Comment("Last selected primary road voxel material id (0 = pick the first road material).")]
    public int SelectedMaterial { get; set; }

    [Comment("Name of the last selected road preset (empty if customized).")]
    public string ActivePreset { get; set; } = "Plain Road";

    [Comment("Active freeform road cross-section boxes edited in the Road Details cutaway.")]
    public List<string> CurrentBoxes { get; set; } = [];

    [Comment("Saved custom road cross-section presets (including materials and box geometry).")]
    public List<string> CustomPresets { get; set; } = [];

    [Comment("Name of the last selected canal preset (empty if customized).")]
    public string ActiveCanalPreset { get; set; } = "Venetian Quay";

    [Comment("Active freeform canal & quay cross-section boxes edited in Canal Details.")]
    public List<string> CurrentCanalBoxes { get; set; } = [];

    [Comment("Saved custom canal & quay presets (including materials and box geometry).")]
    public List<string> CustomCanalPresets { get; set; } = [];

    [Comment("Seal open canal ends with waterproof quay walls so water stays inside (turn off to join a lake or river).")]
    public bool SealCanalEnds { get; set; } = true;

    [Comment("Draw freeform multi-corner polygon plots instead of axis-aligned rectangles.")]
    public bool PolygonPlots { get; set; }

    [Comment("Name of the last selected building plot preset (empty if customized).")]
    public string ActivePlotPreset { get; set; } = "Walled Estate";

    [Comment("Active building plot pad & perimeter configuration edited in Plot Details.")]
    public string CurrentPlotProfile { get; set; } = "";

    [Comment("Saved custom building plot presets (including pad, terrace offset, gate width, and perimeter boxes).")]
    public List<string> CustomPlotPresets { get; set; } = [];

    [Comment("Return reclaimed and undone materials to the base's Magic chests before your bag.")]
    public bool GiveBackToChests { get; set; }
}

/// <summary>World settings, saved in city-planner-server.json.</summary>
public sealed class PlannerServerConfig
{
    [Comment("Allow survival road building to pull materials from the Magic chests of your other bases, after your bag and this base.")]
    public bool OtherBases { get; set; } = true;
}
