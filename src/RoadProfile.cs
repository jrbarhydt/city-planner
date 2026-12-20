using System.Globalization;

namespace CityPlanner;

public enum CurbStyle : byte { None = 0, Flush = 1, Raised = 2 }
public enum MedianStyle : byte { None = 0, Flush = 1, Raised = 2 }
public enum RoadSides : byte { Both = 0, Left = 1, Right = 2 }
public enum RoadZone : byte { Roadway = 0, Median = 1, Curb = 2, Sidewalk = 3 }
public enum ProfileSlot : byte { Roadway = 0, Curb = 1, Sidewalk = 2, Median = 3, Foundation = 4 }

/// <summary>
/// Full cross-section profile of a planned road: roadway carriageway, optional curbs (flush or raised +0.5 m),
/// optional sidewalks (both/left/right), optional center trim/median, optional foundation/retaining wall material,
/// and optional drop-off safety parapet. Shared by client cutaway/overlay and server preview/builder.
/// </summary>
public readonly record struct RoadProfile(
    int RoadWidthMetres,
    byte RoadMaterial,
    CurbStyle CurbStyle,
    int CurbWidthCells,
    RoadSides CurbSides,
    byte CurbMaterial,
    bool SidewalkEnabled,
    int SidewalkWidthCells,
    RoadSides SidewalkSides,
    byte SidewalkMaterial,
    MedianStyle MedianStyle,
    int MedianWidthCells,
    byte MedianMaterial,
    byte FoundationMaterial,
    bool DropoffParapet)
{
    public int ClampedRoadWidth => Math.Clamp(RoadWidthMetres, 1, 8);
    public int ClampedCurbCells => Math.Clamp(CurbWidthCells, 1, 2);
    public int ClampedSidewalkCells => Math.Clamp(SidewalkWidthCells, 1, 8);
    public int ClampedMedianCells => Math.Clamp(MedianWidthCells, 1, 2);

    /// <summary>True when any road detail beyond a plain single-material road is configured.</summary>
    public bool HasDetails =>
        CurbStyle != CurbStyle.None ||
        SidewalkEnabled ||
        MedianStyle != MedianStyle.None ||
        FoundationMaterial != 0 ||
        DropoffParapet;

    public bool LeftCurb => CurbStyle != CurbStyle.None && CurbSides is RoadSides.Both or RoadSides.Left;
    public bool RightCurb => CurbStyle != CurbStyle.None && CurbSides is RoadSides.Both or RoadSides.Right;
    public bool LeftSidewalk => SidewalkEnabled && SidewalkSides is RoadSides.Both or RoadSides.Left;
    public bool RightSidewalk => SidewalkEnabled && SidewalkSides is RoadSides.Both or RoadSides.Right;

    public int LeftCurbCells => LeftCurb ? ClampedCurbCells : 0;
    public int RightCurbCells => RightCurb ? ClampedCurbCells : 0;
    public int LeftSidewalkCells => LeftSidewalk ? ClampedSidewalkCells : 0;
    public int RightSidewalkCells => RightSidewalk ? ClampedSidewalkCells : 0;

    /// <summary>Width of center trim/median in 0.5 m cells (0 if off or road is too narrow).</summary>
    public int EffectiveMedianCells =>
        MedianStyle == MedianStyle.None || ClampedRoadWidth < 2
            ? 0
            : Math.Min(ClampedMedianCells, ClampedRoadWidth == 2 ? 1 : 2);

    /// <summary>Half-width of the main roadway in 0.5 m cells (1 m = 2 cells, so half-width in cells == RoadWidthMetres).</summary>
    public float RoadHalfCells => ClampedRoadWidth;

    public float LeftOuterCells => RoadHalfCells + LeftCurbCells + LeftSidewalkCells;
    public float RightOuterCells => RoadHalfCells + RightCurbCells + RightSidewalkCells;
    public float MaxOuterCells => MathF.Max(LeftOuterCells, RightOuterCells);
    public float TotalWidthMetres => (LeftOuterCells + RightOuterCells) * 0.5f;

    public sbyte CurbElevationDelta => CurbStyle == CurbStyle.Raised ? (sbyte)1 : (sbyte)0;
    public sbyte SidewalkElevationDelta => CurbStyle == CurbStyle.Raised ? (sbyte)1 : (sbyte)0;
    public sbyte MedianElevationDelta => MedianStyle == MedianStyle.Raised ? (sbyte)1 : (sbyte)0;

    public byte MaterialFor(RoadZone zone) => zone switch
    {
        RoadZone.Roadway => RoadMaterial,
        RoadZone.Curb => CurbMaterial != 0 ? CurbMaterial : RoadMaterial,
        RoadZone.Sidewalk => SidewalkMaterial != 0 ? SidewalkMaterial : CurbMaterial != 0 ? CurbMaterial : RoadMaterial,
        RoadZone.Median => MedianMaterial != 0 ? MedianMaterial : CurbMaterial != 0 ? CurbMaterial : RoadMaterial,
        _ => RoadMaterial,
    };

    public byte EffectiveFoundationMaterial => FoundationMaterial != 0 ? FoundationMaterial : RoadMaterial;

    public byte EffectiveParapetMaterial =>
        CurbMaterial != 0 ? CurbMaterial : EffectiveFoundationMaterial;

    /// <summary>
    /// Classifies a signed lateral distance from the road centerline (in 0.5 m cells; negative = left, positive = right)
    /// into its cross-section zone, vertical offset in cells, and whether it lies on the outermost retaining edge.
    /// </summary>
    public bool TryClassify(float signedLateralCells, out RoadZone zone, out sbyte elevDelta, out bool isOuterEdge)
    {
        if (signedLateralCells < -LeftOuterCells || signedLateralCells > RightOuterCells)
        {
            zone = RoadZone.Roadway;
            elevDelta = 0;
            isOuterEdge = false;
            return false;
        }

        var roadHalf = RoadHalfCells;
        var absD = MathF.Abs(signedLateralCells);
        isOuterEdge = signedLateralCells < 0f
            ? -signedLateralCells >= LeftOuterCells - 1.0f
            : signedLateralCells >= RightOuterCells - 1.0f;

        if (absD <= roadHalf)
        {
            var med = EffectiveMedianCells;
            if (med > 0 && absD <= med * 0.5f)
            {
                zone = RoadZone.Median;
                elevDelta = MedianElevationDelta;
            }
            else
            {
                zone = RoadZone.Roadway;
                elevDelta = 0;
            }
            return true;
        }

        if (signedLateralCells < 0f)
        {
            var outD = -signedLateralCells - roadHalf;
            if (LeftCurbCells > 0 && outD <= LeftCurbCells)
            {
                zone = RoadZone.Curb;
                elevDelta = CurbElevationDelta;
            }
            else
            {
                zone = RoadZone.Sidewalk;
                elevDelta = SidewalkElevationDelta;
            }
            return true;
        }
        else
        {
            var outD = signedLateralCells - roadHalf;
            if (RightCurbCells > 0 && outD <= RightCurbCells)
            {
                zone = RoadZone.Curb;
                elevDelta = CurbElevationDelta;
            }
            else
            {
                zone = RoadZone.Sidewalk;
                elevDelta = SidewalkElevationDelta;
            }
            return true;
        }
    }

    public static RoadProfile FromConfig(PlannerClientConfig s) => new(
        Math.Clamp(s.RoadWidthMetres, 1, 8),
        (byte)Math.Clamp(s.SelectedMaterial, 0, 255),
        (CurbStyle)Math.Clamp(s.CurbStyle, 0, 2),
        Math.Clamp(s.CurbWidthCells, 1, 2),
        (RoadSides)Math.Clamp(s.CurbSides, 0, 2),
        (byte)Math.Clamp(s.CurbMaterial, 0, 255),
        s.SidewalkEnabled,
        Math.Clamp(s.SidewalkWidthCells, 1, 8),
        (RoadSides)Math.Clamp(s.SidewalkSides, 0, 2),
        (byte)Math.Clamp(s.SidewalkMaterial, 0, 255),
        (MedianStyle)Math.Clamp(s.MedianStyle, 0, 2),
        Math.Clamp(s.MedianWidthCells, 1, 2),
        (byte)Math.Clamp(s.MedianMaterial, 0, 255),
        (byte)Math.Clamp(s.FoundationMaterial, 0, 255),
        s.DropoffParapet);

    public void ApplyToConfig(PlannerClientConfig s, bool applyMaterials)
    {
        s.RoadWidthMetres = ClampedRoadWidth;
        s.CurbStyle = (int)CurbStyle;
        s.CurbWidthCells = ClampedCurbCells;
        s.CurbSides = (int)CurbSides;
        s.SidewalkEnabled = SidewalkEnabled;
        s.SidewalkWidthCells = ClampedSidewalkCells;
        s.SidewalkSides = (int)SidewalkSides;
        s.MedianStyle = (int)MedianStyle;
        s.MedianWidthCells = ClampedMedianCells;
        s.DropoffParapet = DropoffParapet;
        if (applyMaterials)
        {
            if (RoadMaterial != 0) s.SelectedMaterial = RoadMaterial;
            s.CurbMaterial = CurbMaterial;
            s.SidewalkMaterial = SidewalkMaterial;
            s.MedianMaterial = MedianMaterial;
            s.FoundationMaterial = FoundationMaterial;
        }
    }

    public string ShortSummary()
    {
        if (!HasDetails) return $"Plain · {ClampedRoadWidth} m";
        var parts = new List<string>(4) { $"{TotalWidthMetres:0.#} m" };
        if (CurbStyle != CurbStyle.None)
            parts.Add(CurbStyle == CurbStyle.Raised ? "Raised curb" : "Flush curb");
        if (SidewalkEnabled)
            parts.Add($"Walk {ClampedSidewalkCells * 0.5f:0.#}m");
        if (MedianStyle != MedianStyle.None)
            parts.Add(MedianStyle == MedianStyle.Raised ? "Median" : "Trim");
        return string.Join(" · ", parts);
    }
}

/// <summary>Named road cross-section preset (built-in or saved by the player).</summary>
internal sealed record RoadPreset(string Name, RoadProfile Profile, bool BuiltIn, bool ApplyMaterials)
{
    public static readonly RoadPreset[] BuiltIns =
    [
        new("Plain Road",
            new RoadProfile(3, 0, CurbStyle.None, 1, RoadSides.Both, 0, false, 3, RoadSides.Both, 0, MedianStyle.None, 1, 0, 0, false),
            BuiltIn: true, ApplyMaterials: false),
        new("Cobble Street",
            new RoadProfile(3, 0, CurbStyle.Flush, 1, RoadSides.Both, 0, true, 3, RoadSides.Both, 0, MedianStyle.None, 1, 0, 0, false),
            BuiltIn: true, ApplyMaterials: false),
        new("City Avenue",
            new RoadProfile(4, 0, CurbStyle.Raised, 1, RoadSides.Both, 0, true, 4, RoadSides.Both, 0, MedianStyle.None, 1, 0, 0, true),
            BuiltIn: true, ApplyMaterials: false),
        new("Grand Boulevard",
            new RoadProfile(6, 0, CurbStyle.Raised, 1, RoadSides.Both, 0, true, 4, RoadSides.Both, 0, MedianStyle.Raised, 2, 0, 0, true),
            BuiltIn: true, ApplyMaterials: false),
    ];

    public string Format()
    {
        var safeName = Name.Replace('|', '/').Trim();
        var p = Profile;
        return string.Join("|",
            safeName,
            p.ClampedRoadWidth.ToString(CultureInfo.InvariantCulture),
            p.RoadMaterial.ToString(CultureInfo.InvariantCulture),
            ((int)p.CurbStyle).ToString(CultureInfo.InvariantCulture),
            p.ClampedCurbCells.ToString(CultureInfo.InvariantCulture),
            ((int)p.CurbSides).ToString(CultureInfo.InvariantCulture),
            p.CurbMaterial.ToString(CultureInfo.InvariantCulture),
            p.SidewalkEnabled ? "1" : "0",
            p.ClampedSidewalkCells.ToString(CultureInfo.InvariantCulture),
            ((int)p.SidewalkSides).ToString(CultureInfo.InvariantCulture),
            p.SidewalkMaterial.ToString(CultureInfo.InvariantCulture),
            ((int)p.MedianStyle).ToString(CultureInfo.InvariantCulture),
            p.ClampedMedianCells.ToString(CultureInfo.InvariantCulture),
            p.MedianMaterial.ToString(CultureInfo.InvariantCulture),
            p.FoundationMaterial.ToString(CultureInfo.InvariantCulture),
            p.DropoffParapet ? "1" : "0");
    }

    public static bool TryParse(string raw, out RoadPreset? preset)
    {
        preset = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var parts = raw.Split('|');
        if (parts.Length < 16) return false;
        var name = parts[0].Trim();
        if (name.Length == 0) return false;
        if (!int.TryParse(parts[1], CultureInfo.InvariantCulture, out var rw)) return false;
        if (!byte.TryParse(parts[2], CultureInfo.InvariantCulture, out var rm)) return false;
        if (!int.TryParse(parts[3], CultureInfo.InvariantCulture, out var cs)) return false;
        if (!int.TryParse(parts[4], CultureInfo.InvariantCulture, out var cw)) return false;
        if (!int.TryParse(parts[5], CultureInfo.InvariantCulture, out var cside)) return false;
        if (!byte.TryParse(parts[6], CultureInfo.InvariantCulture, out var cm)) return false;
        var swOn = parts[7] == "1";
        if (!int.TryParse(parts[8], CultureInfo.InvariantCulture, out var sw)) return false;
        if (!int.TryParse(parts[9], CultureInfo.InvariantCulture, out var swside)) return false;
        if (!byte.TryParse(parts[10], CultureInfo.InvariantCulture, out var swm)) return false;
        if (!int.TryParse(parts[11], CultureInfo.InvariantCulture, out var ms)) return false;
        if (!int.TryParse(parts[12], CultureInfo.InvariantCulture, out var mw)) return false;
        if (!byte.TryParse(parts[13], CultureInfo.InvariantCulture, out var mm)) return false;
        if (!byte.TryParse(parts[14], CultureInfo.InvariantCulture, out var fm)) return false;
        var parapet = parts[15] == "1";

        var profile = new RoadProfile(
            Math.Clamp(rw, 1, 8), rm,
            (CurbStyle)Math.Clamp(cs, 0, 2), Math.Clamp(cw, 1, 2), (RoadSides)Math.Clamp(cside, 0, 2), cm,
            swOn, Math.Clamp(sw, 1, 8), (RoadSides)Math.Clamp(swside, 0, 2), swm,
            (MedianStyle)Math.Clamp(ms, 0, 2), Math.Clamp(mw, 1, 2), mm,
            fm, parapet);
        preset = new RoadPreset(name, profile, BuiltIn: false, ApplyMaterials: true);
        return true;
    }
}
