namespace CityPlanner;

// Made by tools/make_ui_sheet.py: change it there.

/// <summary>A piece of art/ui-sheet.png, in its pixels.</summary>
internal readonly record struct ArtPiece(int X, int Y, int W, int H);

internal static class ArtSheet
{
    public const int Width = 1024;
    public const int Height = 800;

    public static readonly ArtPiece Frame = new(0, 212, 200, 200);
    public static readonly ArtPiece FrameQuiet = new(204, 212, 200, 200);
    public static readonly ArtPiece Rings = new(408, 212, 300, 300);
    public static readonly ArtPiece ButtonMain = new(712, 212, 200, 96);
    public static readonly ArtPiece Button = new(712, 312, 200, 96);
    public static readonly ArtPiece ButtonDanger = new(712, 412, 200, 96);
    public static readonly ArtPiece SwitchOn = new(0, 416, 112, 52);
    public static readonly ArtPiece SwitchOff = new(116, 416, 112, 52);
    public static readonly ArtPiece Logo = new(232, 416, 88, 88);
    public static readonly ArtPiece Compass = new(324, 416, 84, 84);
    public static readonly ArtPiece Diamond = new(80, 632, 24, 24);
    public static readonly ArtPiece Person = new(112, 632, 48, 144);
    public static readonly ArtPiece FadeDown = new(2, 632, 8, 64);
    public static readonly ArtPiece FadeRight = new(12, 632, 64, 8);
    public static readonly ArtPiece ViewTopo = new(0, 516, 250, 106);
    public static readonly ArtPiece ViewSlope = new(254, 516, 250, 106);
    public static readonly ArtPiece ViewElevation = new(508, 516, 250, 106);
    public static readonly ArtPiece ViewResources = new(762, 516, 250, 106);
}

internal static class Icon
{
    public static readonly ArtPiece Road = new(2, 2, 48, 48);
    public static readonly ArtPiece Canal = new(54, 2, 48, 48);
    public static readonly ArtPiece Bridge = new(106, 2, 48, 48);
    public static readonly ArtPiece Plot = new(158, 2, 48, 48);
    public static readonly ArtPiece Straight = new(210, 2, 48, 48);
    public static readonly ArtPiece Curved = new(262, 2, 48, 48);
    public static readonly ArtPiece Width = new(314, 2, 48, 48);
    public static readonly ArtPiece Autowidth = new(366, 2, 48, 48);
    public static readonly ArtPiece Graded = new(418, 2, 48, 48);
    public static readonly ArtPiece Hug = new(470, 2, 48, 48);
    public static readonly ArtPiece Autobridge = new(522, 2, 48, 48);
    public static readonly ArtPiece Ravine = new(574, 2, 48, 48);
    public static readonly ArtPiece Depth = new(626, 2, 48, 48);
    public static readonly ArtPiece Details = new(678, 2, 48, 48);
    public static readonly ArtPiece Sealed = new(730, 2, 48, 48);
    public static readonly ArtPiece Open = new(782, 2, 48, 48);
    public static readonly ArtPiece Rect = new(834, 2, 48, 48);
    public static readonly ArtPiece Polygon = new(886, 2, 48, 48);
    public static readonly ArtPiece Offset = new(938, 2, 48, 48);
    public static readonly ArtPiece Gate = new(2, 54, 48, 48);
    public static readonly ArtPiece Map2d = new(54, 54, 48, 48);
    public static readonly ArtPiece View3d = new(106, 54, 48, 48);
    public static readonly ArtPiece Plus = new(158, 54, 48, 48);
    public static readonly ArtPiece Minus = new(210, 54, 48, 48);
    public static readonly ArtPiece Fit = new(262, 54, 48, 48);
    public static readonly ArtPiece Refresh = new(314, 54, 48, 48);
    public static readonly ArtPiece Grid = new(366, 54, 48, 48);
    public static readonly ArtPiece Contours = new(418, 54, 48, 48);
    public static readonly ArtPiece Camera = new(470, 54, 48, 48);
    public static readonly ArtPiece Topdown = new(522, 54, 48, 48);
    public static readonly ArtPiece Angled = new(574, 54, 48, 48);
    public static readonly ArtPiece Topo = new(626, 54, 48, 48);
    public static readonly ArtPiece Slope = new(678, 54, 48, 48);
    public static readonly ArtPiece Elevation = new(730, 54, 48, 48);
    public static readonly ArtPiece Resources = new(782, 54, 48, 48);
    public static readonly ArtPiece Network = new(834, 54, 48, 48);
    public static readonly ArtPiece Trees = new(886, 54, 48, 48);
    public static readonly ArtPiece Landmarks = new(938, 54, 48, 48);
    public static readonly ArtPiece Crops = new(2, 106, 48, 48);
    public static readonly ArtPiece Rocks = new(54, 106, 48, 48);
    public static readonly ArtPiece Hazards = new(106, 106, 48, 48);
    public static readonly ArtPiece Flame = new(158, 106, 48, 48);
    public static readonly ArtPiece Bench = new(210, 106, 48, 48);
    public static readonly ArtPiece Chest = new(262, 106, 48, 48);
    public static readonly ArtPiece Bed = new(314, 106, 48, 48);
    public static readonly ArtPiece Undo = new(366, 106, 48, 48);
    public static readonly ArtPiece Clear = new(418, 106, 48, 48);
    public static readonly ArtPiece Undobuild = new(470, 106, 48, 48);
    public static readonly ArtPiece Hammer = new(522, 106, 48, 48);
    public static readonly ArtPiece Trash = new(574, 106, 48, 48);
    public static readonly ArtPiece Edit = new(626, 106, 48, 48);
    public static readonly ArtPiece Check = new(678, 106, 48, 48);
    public static readonly ArtPiece Close = new(730, 106, 48, 48);
    public static readonly ArtPiece Star = new(782, 106, 48, 48);
    public static readonly ArtPiece Starfull = new(834, 106, 48, 48);
    public static readonly ArtPiece Recent = new(886, 106, 48, 48);
    public static readonly ArtPiece Clearance = new(938, 106, 48, 48);
    public static readonly ArtPiece Arch = new(2, 158, 48, 48);
    public static readonly ArtPiece Piers = new(54, 158, 48, 48);
    public static readonly ArtPiece Vault = new(106, 158, 48, 48);
    public static readonly ArtPiece Warnt = new(158, 158, 48, 48);
    public static readonly ArtPiece Craft = new(210, 158, 48, 48);
    public static readonly ArtPiece Bag = new(262, 158, 48, 48);
    public static readonly ArtPiece House = new(314, 158, 48, 48);
    public static readonly ArtPiece Down = new(366, 158, 48, 48);
    public static readonly ArtPiece Left = new(418, 158, 48, 48);
    public static readonly ArtPiece Right = new(470, 158, 48, 48);
    public static readonly ArtPiece Layers = new(522, 158, 48, 48);
    public static readonly ArtPiece Plan = new(574, 158, 48, 48);
    public static readonly ArtPiece Info = new(626, 158, 48, 48);
    public static readonly ArtPiece Pointer = new(678, 158, 48, 48);
    public static readonly ArtPiece Save = new(730, 158, 48, 48);
    public static readonly ArtPiece Search = new(782, 158, 48, 48);
    public static readonly ArtPiece Copy = new(834, 158, 48, 48);
    public static readonly ArtPiece Center = new(886, 158, 48, 48);
    public static readonly ArtPiece Mirror = new(938, 158, 48, 48);
    public static readonly ArtPiece Fill = new(172, 640, 48, 48);
    public static readonly ArtPiece Space = new(224, 640, 48, 48);
    public static readonly ArtPiece Ground = new(276, 640, 48, 48);
    public static readonly ArtPiece Stairs = new(328, 640, 48, 48);
    public static readonly ArtPiece Variant = new(380, 640, 48, 48);
    public static readonly ArtPiece Pin = new(432, 640, 48, 48);
    public static readonly ArtPiece Lock = new(484, 640, 48, 48);
    public static readonly ArtPiece Unlock = new(536, 640, 48, 48);
    public static readonly ArtPiece Names = new(588, 640, 48, 48);
    public static readonly ArtPiece Terrain = new(640, 640, 48, 48);
    public static readonly ArtPiece Raise = new(692, 640, 48, 48);
    public static readonly ArtPiece Lower = new(744, 640, 48, 48);
    public static readonly ArtPiece Level = new(796, 640, 48, 48);
    public static readonly ArtPiece Smooth = new(848, 640, 48, 48);
    public static readonly ArtPiece Restore = new(900, 640, 48, 48);
    public static readonly ArtPiece Ramp = new(952, 640, 48, 48);
    public static readonly ArtPiece Area = new(172, 692, 48, 48);
    public static readonly ArtPiece Bank = new(224, 692, 48, 48);
    public static readonly ArtPiece Balance = new(276, 692, 48, 48);
    public static readonly ArtPiece Height = new(328, 692, 48, 48);
    public static readonly ArtPiece Pick = new(380, 692, 48, 48);
    public static readonly ArtPiece Strength = new(432, 692, 48, 48);
    public static readonly ArtPiece Size = new(484, 692, 48, 48);
    public static readonly ArtPiece Edge = new(536, 692, 48, 48);
    public static readonly ArtPiece Shape = new(588, 692, 48, 48);
    public static readonly ArtPiece Fullscreen = new(640, 692, 48, 48);
    public static readonly ArtPiece Shrink = new(692, 692, 48, 48);
}
