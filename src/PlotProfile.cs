using System.Globalization;
using Kiln;

namespace CityPlanner;

/// <summary>One planned building plot on the map (axis-aligned rectangle or freeform polygon).</summary>
public sealed class PlotShape
{
    public bool IsRectangle { get; set; }
    public List<RoadPoint> Points { get; }
    public int GateEdgeIndex { get; set; }

    public PlotShape(bool isRectangle, List<RoadPoint>? points = null, int gateEdgeIndex = 0)
    {
        IsRectangle = isRectangle;
        Points = points ?? [];
        GateEdgeIndex = gateEdgeIndex;
    }

    public static PlotShape FromRectangle(RoadPoint a, RoadPoint b, int gateEdgeIndex = 0)
    {
        var x0 = Math.Min(a.CellX, b.CellX);
        var x1 = Math.Max(a.CellX, b.CellX);
        var z0 = Math.Min(a.CellZ, b.CellZ);
        var z1 = Math.Max(a.CellZ, b.CellZ);
        return new PlotShape(true,
        [
            new(x0, z0),
            new(x1, z0),
            new(x1, z1),
            new(x0, z1),
        ], gateEdgeIndex);
    }

    public PlotShape Clone() => new(IsRectangle, [.. Points], GateEdgeIndex);
}

/// <summary>One planned building plot paired with its own profile snapshot so mixed plot styles can coexist in one blueprint.</summary>
public sealed class PlannedPlot(PlotProfile profile, PlotShape shape, string styleName = "", long replacingEntryId = 0)
{
    public PlotProfile Profile { get; set; } = profile;
    public PlotShape Shape { get; } = shape;
    public string StyleName { get; set; } = styleName;
    /// <summary>When non-zero, building this plot updates/replaces an existing built Network entry cleanly.</summary>
    public long ReplacingEntryId { get; set; } = replacingEntryId;

    public PlannedPlot Clone() => new(Profile.Clone(), Shape.Clone(), StyleName, ReplacingEntryId);
}

/// <summary>
/// Full specification of a building plot: interior leveled pad, optional retaining foundation underneath,
/// terrace elevation offset, perimeter cross-section boxes (walls, hedges, curbs, walkways, moats), and entrance gate width.
/// </summary>
public sealed class PlotProfile
{
    public const int MaxPerimeterBoxes = 12;
    public const int MinOffsetCells = -12;
    public const int MaxOffsetCells = 16;
    public const int MaxGateCells = 12;

    public byte FallbackMaterial { get; }
    public byte PadMaterial { get; set; }
    public byte PadFoundationMaterial { get; set; }
    public int PadThicknessCells { get; set; }
    public bool FillPadToGround { get; set; }
    public bool CarvePadAbove { get; set; }
    public int ElevationOffsetCells { get; set; }
    public int GateWidthCells { get; set; }
    public List<CrossSectionBox> PerimeterBoxes { get; }

    public PlotProfile(
        byte fallbackMaterial,
        byte padMaterial,
        byte padFoundationMaterial,
        int padThicknessCells,
        bool fillPadToGround,
        bool carvePadAbove,
        int elevationOffsetCells,
        int gateWidthCells,
        List<CrossSectionBox> perimeterBoxes)
    {
        FallbackMaterial = fallbackMaterial;
        PadMaterial = padMaterial;
        PadFoundationMaterial = padFoundationMaterial;
        PadThicknessCells = Math.Clamp(padThicknessCells, 1, 4);
        FillPadToGround = fillPadToGround;
        CarvePadAbove = carvePadAbove;
        ElevationOffsetCells = Math.Clamp(elevationOffsetCells, MinOffsetCells, MaxOffsetCells);
        GateWidthCells = Math.Clamp(gateWidthCells, 0, MaxGateCells);
        PerimeterBoxes = perimeterBoxes;
    }

    public byte EffectivePadMaterial => PadMaterial != 0 ? PadMaterial : FallbackMaterial;
    public byte EffectiveFoundationMaterial => PadFoundationMaterial != 0 ? PadFoundationMaterial : EffectivePadMaterial;
    public byte EffectivePerimeterMaterial(CrossSectionBox box) => box.MaterialId != 0 ? box.MaterialId : EffectiveFoundationMaterial;

    public bool HasWater
    {
        get
        {
            for (var i = 0; i < PerimeterBoxes.Count; i++)
                if (PerimeterBoxes[i].Kind == RoadBoxKind.Water) return true;
            return false;
        }
    }

    public float MaxOuterCells
    {
        get
        {
            var max = 1f;
            for (var i = 0; i < PerimeterBoxes.Count; i++)
                if (PerimeterBoxes[i].MaxX > max) max = PerimeterBoxes[i].MaxX;
            return max;
        }
    }

    public float MinInnerCells
    {
        get
        {
            var min = 0f;
            for (var i = 0; i < PerimeterBoxes.Count; i++)
                if (PerimeterBoxes[i].MinX < min) min = PerimeterBoxes[i].MinX;
            return min;
        }
    }

    public float ElevationOffsetMetres => ElevationOffsetCells * 0.5f;
    public float GateWidthMetres => GateWidthCells * 0.5f;

    public bool TryClassifyPerimeterPreview(float signedEdgeDistCells, bool inGate, out RoadZone zone)
    {
        var found = false;
        var bestZone = RoadZone.Foundation;
        var bestTop = int.MinValue;

        for (var i = 0; i < PerimeterBoxes.Count; i++)
        {
            var b = PerimeterBoxes[i];
            if (signedEdgeDistCells < b.MinX || signedEdgeDistCells > b.MaxX) continue;
            if (inGate && !b.IsFluidOrAir && b.MaxY > 1) continue;

            var z = b.ToPreviewZone();
            if (!found || b.MaxY > bestTop || (b.MaxY == bestTop && (int)z < (int)bestZone))
            {
                found = true;
                bestZone = z;
                bestTop = b.MaxY;
            }
        }

        if (inGate && signedEdgeDistCells >= MinInnerCells - 0.5f && signedEdgeDistCells <= MaxOuterCells + 0.5f)
        {
            zone = RoadZone.PlotGate;
            return true;
        }

        zone = bestZone;
        return found;
    }

    public bool ContentEquals(PlotProfile other) =>
        FallbackMaterial == other.FallbackMaterial && FormatData() == other.FormatData();

    public PlotProfile Clone() => new(
        FallbackMaterial,
        PadMaterial,
        PadFoundationMaterial,
        PadThicknessCells,
        FillPadToGround,
        CarvePadAbove,
        ElevationOffsetCells,
        GateWidthCells,
        PerimeterBoxes.Select(b => b with { }).ToList());

    public string FormatData()
    {
        var header = string.Join(",",
            PadMaterial.ToString(CultureInfo.InvariantCulture),
            PadFoundationMaterial.ToString(CultureInfo.InvariantCulture),
            PadThicknessCells.ToString(CultureInfo.InvariantCulture),
            FillPadToGround ? "1" : "0",
            CarvePadAbove ? "1" : "0",
            ElevationOffsetCells.ToString(CultureInfo.InvariantCulture),
            GateWidthCells.ToString(CultureInfo.InvariantCulture));
        var boxes = string.Join(";", PerimeterBoxes.Take(MaxPerimeterBoxes).Select(b => b.Clamped().Format()));
        return $"{header}##{boxes}";
    }

    public static bool TryParseData(string raw, byte fallbackMaterial, out PlotProfile? profile)
    {
        profile = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var sep = raw.IndexOf("##", StringComparison.Ordinal);
        if (sep <= 0) return false;

        var h = raw[..sep].Split(',');
        if (h.Length < 7) return false;
        if (!byte.TryParse(h[0], CultureInfo.InvariantCulture, out var padMat)) return false;
        if (!byte.TryParse(h[1], CultureInfo.InvariantCulture, out var foundMat)) return false;
        if (!int.TryParse(h[2], CultureInfo.InvariantCulture, out var padThick)) return false;
        var fillGround = h[3] == "1";
        var carveAbove = h[4] == "1";
        if (!int.TryParse(h[5], CultureInfo.InvariantCulture, out var elevOff)) return false;
        if (!int.TryParse(h[6], CultureInfo.InvariantCulture, out var gateW)) return false;

        var boxes = new List<CrossSectionBox>();
        var boxPart = raw[(sep + 2)..];
        if (!string.IsNullOrWhiteSpace(boxPart))
        {
            foreach (var tok in boxPart.Split(';', StringSplitOptions.RemoveEmptyEntries))
                if (CrossSectionBox.TryParse(tok, out var b) && b is not null && boxes.Count < MaxPerimeterBoxes)
                    boxes.Add(b with { Mirror = false });
        }

        profile = new PlotProfile(fallbackMaterial, padMat, foundMat, padThick, fillGround, carveAbove, elevOff, gateW, boxes);
        return true;
    }

    public static PlotProfile FromConfig(PlannerClientConfig s)
    {
        var fallback = (byte)Math.Clamp(s.SelectedMaterial, 0, 255);
        if (TryParseData(s.CurrentPlotProfile, fallback, out var parsed) && parsed is not null)
            return parsed;

        return new PlotProfile(
            fallback,
            padMaterial: fallback,
            padFoundationMaterial: fallback,
            padThicknessCells: 1,
            fillPadToGround: true,
            carvePadAbove: true,
            elevationOffsetCells: 0,
            gateWidthCells: 4,
            perimeterBoxes:
            [
                new("Base Wall", RoadBoxKind.Foundation, 0, 1, -2, 1, fallback, Mirror: false, FillToGround: true, CarveAbove: false),
                new("Perimeter Wall", RoadBoxKind.Wall, 0, 1, 1, 5, fallback, Mirror: false, FillToGround: false, CarveAbove: true),
                new("Coping", RoadBoxKind.Curb, 0, 1, 5, 6, fallback, Mirror: false, FillToGround: false, CarveAbove: false),
            ]);
    }

    public void SaveToConfig(PlannerClientConfig s)
    {
        s.CurrentPlotProfile = FormatData();
    }
}

/// <summary>Named building plot preset (built-in curated material presets or player-saved custom plot presets).</summary>
internal sealed record PlotPreset(string Name, PlotProfile Profile, bool BuiltIn)
{
    public readonly record struct BuiltInSpec(string Name, string Description, Func<Func<string[], bool, byte>, PlotProfile> Build);

    public static readonly BuiltInSpec[] BuiltInSpecs =
    [
        new("House Plot", "Flat grass/dirt build pad + stone foundation + low border curb", pick =>
        {
            var padMat = pick(["Lush Grass", "Springlands Dirt", "Dirt", "Smooth Stone Road"], false);
            var foundMat = pick(["Rough Stone Block", "Stone", "Refined Stone Block"], false);
            var curbMat = pick(["Refined Stone Block", "Rough Stone Block", "Weathered Stone Block"], false);
            return new PlotProfile(
                padMat, padMat, foundMat,
                padThicknessCells: 1,
                fillPadToGround: true,
                carvePadAbove: true,
                elevationOffsetCells: 0,
                gateWidthCells: 0,
                perimeterBoxes:
                [
                    new("Border Curb", RoadBoxKind.Curb, 0, 1, 0, 1, curbMat, Mirror: false, FillToGround: true, CarveAbove: true),
                ]);
        }),
        new("Walled Estate", "Flat yard + 2 m stone perimeter wall + coping + 2 m entrance gate", pick =>
        {
            var padMat = pick(["Lush Grass", "Springlands Dirt", "Farm Soil", "Dirt"], false);
            var foundMat = pick(["Rough Stone Block", "Stone", "Refined Stone Block"], false);
            var wallMat = pick(["Weathered Stone Block", "Castle Wall Block", "Rough Stone Block"], false);
            var capMat = pick(["Fancy Stone Block", "Refined Stone Block", "Rough Stone Block"], false);
            return new PlotProfile(
                wallMat, padMat, foundMat,
                padThicknessCells: 1,
                fillPadToGround: true,
                carvePadAbove: true,
                elevationOffsetCells: 0,
                gateWidthCells: 4,
                perimeterBoxes:
                [
                    new("Retaining Base", RoadBoxKind.Foundation, 0, 1, -2, 1, foundMat, Mirror: false, FillToGround: true, CarveAbove: false),
                    new("Estate Wall", RoadBoxKind.Wall, 0, 1, 1, 5, wallMat, Mirror: false, FillToGround: false, CarveAbove: true),
                    new("Wall Coping", RoadBoxKind.Curb, 0, 1, 5, 6, capMat, Mirror: false, FillToGround: false, CarveAbove: false),
                ]);
        }),
        new("Cobbled Plaza", "Stone-paved courtyard + raised border curb + 1 m outer apron + 3 m gate", pick =>
        {
            var padMat = pick(["Smooth Stone Road", "Rocky Stone Road", "Refined Stone Block"], true);
            var foundMat = pick(["Rough Stone Block", "Stone", "Refined Stone Block"], false);
            var curbMat = pick(["Fancy Stone Block", "Refined Stone Block", "Rough Stone Block"], false);
            var apronMat = pick(["Weathered Stone Block", "Refined Stone Block", "Rough Stone Block"], false);
            return new PlotProfile(
                padMat, padMat, foundMat,
                padThicknessCells: 1,
                fillPadToGround: true,
                carvePadAbove: true,
                elevationOffsetCells: 0,
                gateWidthCells: 6,
                perimeterBoxes:
                [
                    new("Plaza Curb", RoadBoxKind.Curb, 0, 1, 0, 2, curbMat, Mirror: false, FillToGround: true, CarveAbove: true),
                    new("Outer Apron", RoadBoxKind.Sidewalk, 1, 3, 0, 1, apronMat, Mirror: false, FillToGround: true, CarveAbove: true),
                ]);
        }),
        new("Fenced Garden", "Rich flower/farm soil pad + low rustic border wall + 2 m garden gate", pick =>
        {
            var padMat = pick(["Flower Soil", "Farm Soil", "Fertile Springlands Dirt", "Springlands Dirt"], false);
            var foundMat = pick(["Springlands Dirt", "Dirt", "Rough Stone Block"], false);
            var fenceMat = pick(["Rough Wood Block", "Half-Timbered Block", "Foliage", "Rough Stone Block"], false);
            var trimMat = pick(["Refined Wood Block", "Rough Wood Block", "Rough Stone Block"], false);
            return new PlotProfile(
                fenceMat, padMat, foundMat,
                padThicknessCells: 1,
                fillPadToGround: true,
                carvePadAbove: true,
                elevationOffsetCells: 0,
                gateWidthCells: 4,
                perimeterBoxes:
                [
                    new("Garden Border", RoadBoxKind.Wall, 0, 1, 0, 2, fenceMat, Mirror: false, FillToGround: true, CarveAbove: true),
                    new("Top Rail", RoadBoxKind.Curb, 0, 1, 2, 3, trimMat, Mirror: false, FillToGround: false, CarveAbove: false),
                ]);
        }),
        new("Terraced Citadel", "Raised +1.5 m stone platform + retaining walls + parapet + 3 m gate", pick =>
        {
            var padMat = pick(["Refined Stone Block", "Smooth Stone Road", "Weathered Stone Block"], false);
            var foundMat = pick(["Castle Wall Block", "Citywall Block", "Rough Stone Block"], false);
            var wallMat = pick(["Castle Wall Block", "Citywall Block", "Refined Stone Block"], false);
            var capMat = pick(["Fancy Stone Block", "Refined Stone Block", "Rough Stone Block"], false);
            return new PlotProfile(
                wallMat, padMat, foundMat,
                padThicknessCells: 2,
                fillPadToGround: true,
                carvePadAbove: true,
                elevationOffsetCells: 3,
                gateWidthCells: 6,
                perimeterBoxes:
                [
                    new("Retaining Wall", RoadBoxKind.Foundation, 0, 2, -4, 1, foundMat, Mirror: false, FillToGround: true, CarveAbove: false),
                    new("Parapet Wall", RoadBoxKind.Wall, 0, 1, 1, 6, wallMat, Mirror: false, FillToGround: false, CarveAbove: true),
                    new("Battlement Cap", RoadBoxKind.Curb, 0, 1, 6, 7, capMat, Mirror: false, FillToGround: false, CarveAbove: false),
                ]);
        }),
    ];

    public static PlotProfile ResolveBuiltIn(
        BuiltInSpec spec,
        IReadOnlyList<RoadMaterial>? catalog,
        Func<byte, bool> isAllowed,
        byte fallbackMaterial)
    {
        byte Pick(string[] preferredNames, bool preferRoad)
        {
            if (catalog is null || catalog.Count == 0)
                return fallbackMaterial;

            foreach (var wanted in preferredNames)
            {
                foreach (var m in catalog)
                {
                    if (!isAllowed(m.MaterialId)) continue;
                    var disp = Items.DisplayName(new ItemId(m.ItemId));
                    if (disp is not null && disp.Contains(wanted, StringComparison.OrdinalIgnoreCase))
                        return m.MaterialId;
                }
            }

            foreach (var m in catalog)
            {
                if (!isAllowed(m.MaterialId)) continue;
                if (preferRoad ? m.IsRoadTerrain : m.IsBuilding)
                    return m.MaterialId;
            }
            foreach (var m in catalog)
                if (isAllowed(m.MaterialId)) return m.MaterialId;

            return fallbackMaterial;
        }

        return spec.Build(Pick);
    }

    public string Format()
    {
        var safeName = Name.Replace("::", ":").Replace('\n', ' ').Trim();
        return $"{safeName}::{Profile.FormatData()}";
    }

    public static bool TryParse(string raw, byte fallbackMaterial, out PlotPreset? preset)
    {
        preset = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var sep = raw.IndexOf("::", StringComparison.Ordinal);
        if (sep <= 0) return false;
        var name = raw[..sep].Trim();
        if (name.Length == 0) return false;
        if (!PlotProfile.TryParseData(raw[(sep + 2)..], fallbackMaterial, out var prof) || prof is null)
            return false;

        preset = new PlotPreset(name, prof, BuiltIn: false);
        return true;
    }
}
