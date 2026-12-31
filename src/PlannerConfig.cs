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

    [Comment("Use the live 3D bird's-eye camera view instead of the 2D topographic map (toggle with M).")]
    public bool View3D { get; set; }

    [Comment("Active map Info View lens: 0 = Topographic, 1 = Slope / Buildability, 2 = Elevation Heatmap, 3 = Resources.")]
    public int MapInfoView { get; set; }

    [Comment("Automatically scale the Elevation Info View color ramp to the scanned base's full height range.")]
    public bool ElevationRangeAuto { get; set; } = true;

    [Comment("Custom minimum elevation (metres) for the Elevation Info View when Auto is off.")]
    public float ElevationMinMetres { get; set; }

    [Comment("Custom maximum elevation (metres) for the Elevation Info View when Auto is off.")]
    public float ElevationMaxMetres { get; set; } = 100f;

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

    [Comment("Show previously built City Planner roads, canals, bridges, and plots as editable network edges on the map.")]
    public bool ShowNetwork { get; set; } = true;

    [Comment("Show the names that you gave roads, canals, bridges and plots on the map.")]
    public bool ShowNames { get; set; } = true;

    [Comment("Default road width in metres (1 to 8).")]
    public int RoadWidthMetres { get; set; } = 4;

    [Comment("Which sizes of the built-in styles the current road and bridge were last brought up to.")]
    public int StyleSizes { get; set; }

    [Comment("Follow existing terrain elevation instead of grading smooth slopes between waypoints (plain roads only).")]
    public bool HugTerrain { get; set; }

    [Comment("How far new roads are above or below the ground, in cells of 0.5 m (-12 to 16).")]
    public int RoadHeightCells { get; set; }

    [Comment("Raised and sunken roads stay at their height up to the ends, instead of leading to the ground there.")]
    public bool RoadLevelEnds { get; set; }

    [Comment("New roads are flat over their whole length: at the build level, or as high as where they start.")]
    public bool RoadFlat { get; set; }

    [Comment("The build level of each base that has one: the middle of the base and the elevation, in cells of 0.5 m.")]
    public List<string> BuildLevels { get; set; } = [];

    [Comment("How far the water of new canals is above or below the ground, in cells of 0.5 m (-12 to 16).")]
    public int CanalHeightCells { get; set; }

    [Comment("Draw curved Bezier road segments instead of straight segments.")]
    public bool CurvedRoads { get; set; }

    [Comment("Last selected primary road voxel material id (0 = pick the first road material).")]
    public int SelectedMaterial { get; set; }

    [Comment("Name of the last selected road preset (empty if customized).")]
    public string ActivePreset { get; set; } = "Plain Road, Dirt";

    [Comment("Active freeform road cross-section boxes edited in the Road Details cutaway.")]
    public List<string> CurrentBoxes { get; set; } = [];

    [Comment("Saved custom road cross-section presets (including materials and box geometry).")]
    public List<string> CustomPresets { get; set; } = [];

    [Comment("Name of the last selected canal preset (empty if customized).")]
    public string ActiveCanalPreset { get; set; } = "Venetian Quay, Stone";

    [Comment("Active freeform canal & quay cross-section boxes edited in Canal Details.")]
    public List<string> CurrentCanalBoxes { get; set; } = [];

    [Comment("Saved custom canal & quay presets (including materials and box geometry).")]
    public List<string> CustomCanalPresets { get; set; } = [];

    [Comment("Seal open canal ends with waterproof quay walls so water stays inside (turn off to join a lake or river).")]
    public bool SealCanalEnds { get; set; } = true;

    [Comment("Name of the last selected bridge preset (empty if customized).")]
    public string ActiveBridgePreset { get; set; } = "Arch Bridge, Stone";

    [Comment("Active bridge cross-section boxes edited in Bridge Details.")]
    public List<string> CurrentBridgeBoxes { get; set; } = [];

    [Comment("Saved custom bridge presets (including cross-section boxes, arch, clearance, and piers).")]
    public List<string> CustomBridgePresets { get; set; } = [];

    [Comment("How far a bridge's deck rises above its banks, in cells of 0.5 m (0 to 16).")]
    public int BridgeDeckClearanceCells { get; set; } = 2;

    [Comment("Bridge mid-span parabolic arch rise in 0.5 m voxel cells (0 = flat deck, up to 8).")]
    public int BridgeArchRiseCells { get; set; } = 4;

    [Comment("Spacing between bridge support piers in 0.5 m cells (0 = clear span / no piers, 6 to 24).")]
    public int BridgePierSpacingCells { get; set; } = 16;

    [Comment("Longitudinal thickness of bridge support piers in 0.5 m cells (1 to 4).")]
    public int BridgePierWidthCells { get; set; } = 2;

    [Comment("Override voxel material id for bridge piers & underside vault (0 = match bridge deck/wall).")]
    public int BridgePierMaterialId { get; set; }

    [Comment("Shape curved stone vaults underneath bridge spans between piers and abutments.")]
    public bool BridgeVaultedUnderside { get; set; } = true;

    [Comment("Automatically split roads crossing planned canals or existing water into Road -> Bridge -> Road.")]
    public bool AutoBridgeEnabled { get; set; } = true;

    [Comment("Automatically adjust auto-bridge deck width to match the crossing road's roadway width.")]
    public bool AutoBridgeMatchWidth { get; set; } = true;

    [Comment("Also auto-bridge when a road crosses a deep dry ravine or terrain drop.")]
    public bool AutoBridgeRavines { get; set; }

    [Comment("Minimum terrain drop below graded road line (in metres) that triggers a ravine auto-bridge.")]
    public float AutoBridgeRavineDepthMetres { get; set; } = 3.5f;

    [Comment("Draw freeform multi-corner polygon plots instead of axis-aligned rectangles.")]
    public bool PolygonPlots { get; set; }

    [Comment("Name of the last selected building plot preset (empty if customized).")]
    public string ActivePlotPreset { get; set; } = "Walled Estate, Stone";

    [Comment("Active building plot pad & perimeter configuration edited in Plot Details.")]
    public string CurrentPlotProfile { get; set; } = "";

    [Comment("Saved custom building plot presets (including pad, terrace offset, gate width, and perimeter boxes).")]
    public List<string> CustomPlotPresets { get; set; } = [];

    [Comment("Saved ponds of your own, to put in plots.")]
    public List<string> CustomInteriors { get; set; } = [];

    [Comment("In Survival, show what your plan still needs while you hold the Planner Hammer.")]
    public bool ShowShoppingList { get; set; } = true;

    [Comment("Pin the shopping list: it stays on the screen without the Planner Hammer in your hand too, until the plan is built or cleared.")]
    public bool PinShoppingList { get; set; }

    [Comment("The Terrain tool's Large Map View: its options are in a bar on the map instead of the panel on the left.")]
    public bool TerrainBar { get; set; }

    [Comment("The Terrain tool's brush used last: 0 = Raise, 1 = Level, 2 = Smooth, 3 = Restore, 4 = Slope, 5 = Area.")]
    public int TerrainTool { get; set; }

    [Comment("How wide the Terrain tool's brush is, in metres (1 to 40).")]
    public float TerrainSizeMetres { get; set; } = 12f;

    [Comment("The edge of the Terrain tool's brush: 0 = Hard, 1 = Medium, 2 = Soft.")]
    public int TerrainEdge { get; set; } = 1;

    [Comment("The Terrain tool's brush is square instead of round.")]
    public bool TerrainSquare { get; set; }

    [Comment("How far one stroke of the Terrain tool raises or lowers the ground, in metres (0.25 to 10).")]
    public float TerrainStrokeMetres { get; set; } = 2f;

    [Comment("The Terrain tool's Raise lowers the ground. Shift does the other one.")]
    public bool TerrainLowers { get; set; }

    [Comment("How strongly the Terrain tool smooths: 0 = Light, 1 = Medium, 2 = Strong.")]
    public int TerrainSmoothing { get; set; } = 1;

    [Comment("What the Terrain tool's Level and Area do: 0 = digs and fills, 1 = only digs, 2 = only fills.")]
    public int TerrainLevelChange { get; set; }

    [Comment("How wide the Terrain tool's Slope is, in metres (1 to 40).")]
    public float TerrainSlopeMetres { get; set; } = 4f;

    [Comment("How far the ground around the Terrain tool's Slope or Area runs out to meet it, in metres (0 to 20).")]
    public float TerrainBankMetres { get; set; } = 3f;

    [Comment("The Terrain tool's Area has as many corners as you click. Off: it is a rectangle.")]
    public bool TerrainPolygon { get; set; }

    [Comment("The Terrain tool's Area comes to the height where as much is dug as filled. Off: to the height that is set.")]
    public bool TerrainBalanced { get; set; } = true;

    [Comment("Show the ground cut through at the pointer while the Terrain tool is in hand.")]
    public bool ShowGroundCut { get; set; } = true;

    [Comment("Return reclaimed and undone materials to the base's Magic chests before your bag.")]
    public bool GiveBackToChests { get; set; }

    [Comment("Favorite materials (voxel material ids), in the order they were marked.")]
    public List<int> FavoriteMaterials { get; set; } = [];

    [Comment("Materials used last on the Details page (voxel material ids), the newest first.")]
    public List<int> RecentMaterials { get; set; } = [];

    [Comment("Saved variants of styles: the tool, the style, the variant's name and the material of each part.")]
    public List<string> CustomVariants { get; set; } = [];

    [Comment("Which built-in style each saved style was made from: the tool, the style, that one, the variant it was saved in, and the variants it doesn't have.")]
    public List<string> StyleOrigins { get; set; } = [];

    [Comment("Favorite styles, for example \"Roads: City Avenue\".")]
    public List<string> FavoriteStyles { get; set; } = [];

    [Comment("Favorite variants of styles, for example \"Roads: Street, Lantern\".")]
    public List<string> FavoriteVariants { get; set; } = [];

    [Comment("Styles and variants that were renamed: the tool, the old name and the new one. What was built before keeps its style that way.")]
    public List<string> RenamedStyles { get; set; } = [];

    [Comment("The variant last used of each style, for example \"Roads: Street, Lantern\".")]
    public List<string> StyleVariants { get; set; } = [];
}

/// <summary>World settings, saved in city-planner-server.json.</summary>
public sealed class PlannerServerConfig
{
    [Comment("Allow survival road building to pull materials from the Magic chests of your other bases, after your bag and this base.")]
    public bool OtherBases { get; set; } = true;
}
