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

    [Comment("Return reclaimed and undone materials to the base's Magic chests before your bag.")]
    public bool GiveBackToChests { get; set; }
}

/// <summary>World settings, saved in city-planner-server.json.</summary>
public sealed class PlannerServerConfig
{
    [Comment("Allow survival road building to pull materials from the Magic chests of your other bases, after your bag and this base.")]
    public bool OtherBases { get; set; } = true;
}
