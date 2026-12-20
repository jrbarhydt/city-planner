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

    [Comment("Default road width in metres (1 to 8).")]
    public int RoadWidthMetres { get; set; } = 3;

    [Comment("Follow existing terrain elevation instead of grading smooth slopes between waypoints.")]
    public bool HugTerrain { get; set; }

    [Comment("Draw curved Bezier road segments instead of straight segments.")]
    public bool CurvedRoads { get; set; }

    [Comment("Last selected road voxel material id (0 = pick the first road material).")]
    public int SelectedMaterial { get; set; }

    [Comment("Curb style: 0 = None, 1 = Flush, 2 = Raised (+0.5 m).")]
    public int CurbStyle { get; set; }

    [Comment("Curb width in 0.5 m blocks (1 = 0.5 m, 2 = 1.0 m).")]
    public int CurbWidthCells { get; set; } = 1;

    [Comment("Curb sides: 0 = Both, 1 = Left only, 2 = Right only.")]
    public int CurbSides { get; set; }

    [Comment("Curb voxel material id (0 = match road material).")]
    public int CurbMaterial { get; set; }

    [Comment("Enable sidewalks outside the curbs.")]
    public bool SidewalkEnabled { get; set; }

    [Comment("Sidewalk width in 0.5 m blocks (1 = 0.5 m up to 8 = 4.0 m).")]
    public int SidewalkWidthCells { get; set; } = 3;

    [Comment("Sidewalk sides: 0 = Both, 1 = Left only, 2 = Right only.")]
    public int SidewalkSides { get; set; }

    [Comment("Sidewalk voxel material id (0 = match curb or road material).")]
    public int SidewalkMaterial { get; set; }

    [Comment("Center trim/median style: 0 = None, 1 = Flush, 2 = Raised (+0.5 m).")]
    public int MedianStyle { get; set; }

    [Comment("Center trim/median width in 0.5 m blocks (1 = 0.5 m, 2 = 1.0 m).")]
    public int MedianWidthCells { get; set; } = 1;

    [Comment("Center trim/median voxel material id (0 = match curb or road material).")]
    public int MedianMaterial { get; set; }

    [Comment("Foundation / retaining wall material id under embankments (0 = match road material).")]
    public int FoundationMaterial { get; set; }

    [Comment("Place a low +0.5 m stone parapet along the outer edge where terrain drops sharply below the road.")]
    public bool DropoffParapet { get; set; }

    [Comment("Saved custom road cross-section presets.")]
    public List<string> CustomPresets { get; set; } = [];

    [Comment("Return reclaimed and undone materials to the base's Magic chests before your bag.")]
    public bool GiveBackToChests { get; set; }
}

/// <summary>World settings, saved in city-planner-server.json.</summary>
public sealed class PlannerServerConfig
{
    [Comment("Allow survival road building to pull materials from the Magic chests of your other bases, after your bag and this base.")]
    public bool OtherBases { get; set; } = true;
}
