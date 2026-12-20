using System.Globalization;
using Kiln;

namespace CityPlanner;

public enum RoadBoxKind : byte
{
    Roadway = 0,
    Median = 1,
    Curb = 2,
    Sidewalk = 3,
    Foundation = 4,
    Wall = 5,
    Custom = 6,
    Water = 7,
    Carve = 8,
}

public enum RoadZone : byte
{
    Roadway = 0,
    Water = 1,
    Median = 2,
    Curb = 3,
    Sidewalk = 4,
    Wall = 5,
    Foundation = 6,
    Carve = 7,
    PlotPad = 8,
    PlotGate = 9,
}

/// <summary>
/// One editable rectangular block in a road's 2D cross-section, measured in 0.5 m voxel cells relative to the road's
/// centerline (X = 0; negative = left, positive = right) and ground reference elevation (Y = 0).
/// </summary>
public sealed record CrossSectionBox(
    string Name,
    RoadBoxKind Kind,
    int MinX,
    int MaxX,
    int MinY,
    int MaxY,
    byte MaterialId,
    bool Mirror,
    bool FillToGround,
    bool CarveAbove)
{
    public const int MinCoordX = -24;
    public const int MaxCoordX = 24;
    public const int MinCoordY = -12;
    public const int MaxCoordY = 18;

    public int WidthCells => Math.Max(1, MaxX - MinX);
    public int HeightCells => Math.Max(1, MaxY - MinY);
    public float WidthMetres => WidthCells * 0.5f;
    public float HeightMetres => HeightCells * 0.5f;

    public bool HasDistinctMirror => Mirror && (MinX != -MaxX);

    public CrossSectionBox Clamped()
    {
        var x0 = Math.Clamp(Math.Min(MinX, MaxX), MinCoordX, MaxCoordX - 1);
        var x1 = Math.Clamp(Math.Max(MinX, MaxX), x0 + 1, MaxCoordX);
        var y0 = Math.Clamp(Math.Min(MinY, MaxY), MinCoordY, MaxCoordY - 1);
        var y1 = Math.Clamp(Math.Max(MinY, MaxY), y0 + 1, MaxCoordY);
        var safeName = string.IsNullOrWhiteSpace(Name) ? DefaultName(Kind) : Name.Trim();
        return this with { Name = safeName, MinX = x0, MaxX = x1, MinY = y0, MaxY = y1 };
    }

    public bool CoversLateral(float signedLateralCells)
    {
        if (signedLateralCells >= MinX && signedLateralCells <= MaxX)
            return true;
        if (HasDistinctMirror && signedLateralCells >= -MaxX && signedLateralCells <= -MinX)
            return true;
        return false;
    }

    public bool IsFluidOrAir => Kind is RoadBoxKind.Water or RoadBoxKind.Carve;

    public RoadZone ToPreviewZone() => Kind switch
    {
        RoadBoxKind.Roadway => RoadZone.Roadway,
        RoadBoxKind.Water => RoadZone.Water,
        RoadBoxKind.Median => RoadZone.Median,
        RoadBoxKind.Curb => RoadZone.Curb,
        RoadBoxKind.Sidewalk => RoadZone.Sidewalk,
        RoadBoxKind.Wall => RoadZone.Wall,
        RoadBoxKind.Foundation => RoadZone.Foundation,
        RoadBoxKind.Carve => RoadZone.Carve,
        _ => RoadZone.Sidewalk,
    };

    public static string DefaultName(RoadBoxKind kind) => kind switch
    {
        RoadBoxKind.Roadway => "Roadway",
        RoadBoxKind.Water => "Water",
        RoadBoxKind.Carve => "Carve",
        RoadBoxKind.Median => "Median",
        RoadBoxKind.Curb => "Curb",
        RoadBoxKind.Sidewalk => "Sidewalk",
        RoadBoxKind.Foundation => "Foundation",
        RoadBoxKind.Wall => "Wall",
        _ => "Trim",
    };

    public string Format()
    {
        var safe = Name.Replace('|', '/').Replace(';', ',').Trim();
        if (safe.Length == 0) safe = DefaultName(Kind);
        return string.Join("|",
            safe,
            ((int)Kind).ToString(CultureInfo.InvariantCulture),
            MinX.ToString(CultureInfo.InvariantCulture),
            MaxX.ToString(CultureInfo.InvariantCulture),
            MinY.ToString(CultureInfo.InvariantCulture),
            MaxY.ToString(CultureInfo.InvariantCulture),
            MaterialId.ToString(CultureInfo.InvariantCulture),
            Mirror ? "1" : "0",
            FillToGround ? "1" : "0",
            CarveAbove ? "1" : "0");
    }

    public static bool TryParse(string raw, out CrossSectionBox? box)
    {
        box = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var p = raw.Split('|');
        if (p.Length < 10) return false;
        if (!int.TryParse(p[1], CultureInfo.InvariantCulture, out var kind)) return false;
        if (!int.TryParse(p[2], CultureInfo.InvariantCulture, out var x0)) return false;
        if (!int.TryParse(p[3], CultureInfo.InvariantCulture, out var x1)) return false;
        if (!int.TryParse(p[4], CultureInfo.InvariantCulture, out var y0)) return false;
        if (!int.TryParse(p[5], CultureInfo.InvariantCulture, out var y1)) return false;
        if (!byte.TryParse(p[6], CultureInfo.InvariantCulture, out var mat)) return false;

        box = new CrossSectionBox(
            p[0],
            (RoadBoxKind)Math.Clamp(kind, 0, (int)RoadBoxKind.Carve),
            x0, x1, y0, y1, mat,
            p[7] == "1",
            p[8] == "1",
            p[9] == "1").Clamped();
        return true;
    }
}

/// <summary>
/// Freeform road cross-section composed of 1..16 editable <see cref="CrossSectionBox"/> rectangles.
/// Shared by client cutaway editor, map preview, and server multi-material builder.
/// </summary>
public sealed class RoadProfile
{
    public const int MaxBoxes = 16;

    public byte FallbackMaterial { get; }
    public List<CrossSectionBox> Boxes { get; }
    public bool LevelElevation { get; }
    public bool SealEnds { get; }

    public RoadProfile(byte fallbackMaterial, List<CrossSectionBox> boxes, bool levelElevation = false, bool sealEnds = true)
    {
        FallbackMaterial = fallbackMaterial;
        Boxes = boxes;
        LevelElevation = levelElevation;
        SealEnds = sealEnds;
    }

    public bool HasWater
    {
        get
        {
            for (var i = 0; i < Boxes.Count; i++)
                if (Boxes[i].Kind == RoadBoxKind.Water) return true;
            return false;
        }
    }

    public bool HasDetails
    {
        get
        {
            if (LevelElevation || HasWater) return true;
            if (Boxes.Count == 0) return false;
            if (Boxes.Count > 1) return true;
            var b = Boxes[0];
            return b.Kind != RoadBoxKind.Roadway || b.MinY != 0 || b.MaxY != 1 || !b.FillToGround || b.MinX != -b.MaxX;
        }
    }

    public float LeftOuterCells
    {
        get
        {
            var minX = 0f;
            foreach (var b in Boxes)
            {
                if (b.MinX < minX) minX = b.MinX;
                if (b.HasDistinctMirror && -b.MaxX < minX) minX = -b.MaxX;
            }
            return MathF.Max(1f, -minX);
        }
    }

    public float RightOuterCells
    {
        get
        {
            var maxX = 0f;
            foreach (var b in Boxes)
            {
                if (b.MaxX > maxX) maxX = b.MaxX;
                if (b.HasDistinctMirror && -b.MinX > maxX) maxX = -b.MinX;
            }
            return MathF.Max(1f, maxX);
        }
    }

    public float MaxOuterCells => MathF.Max(LeftOuterCells, RightOuterCells);

    public float TotalWidthMetres
    {
        get
        {
            if (Boxes.Count == 0) return 0f;
            var lo = int.MaxValue;
            var hi = int.MinValue;
            foreach (var b in Boxes)
            {
                if (b.MinX < lo) lo = b.MinX;
                if (b.MaxX > hi) hi = b.MaxX;
                if (b.HasDistinctMirror)
                {
                    if (-b.MaxX < lo) lo = -b.MaxX;
                    if (-b.MinX > hi) hi = -b.MinX;
                }
            }
            return lo < hi ? (hi - lo) * 0.5f : 0f;
        }
    }

    public byte EffectiveMaterial(CrossSectionBox box) => box.MaterialId != 0 ? box.MaterialId : FallbackMaterial;

    /// <summary>Primary roadway box index (or 0 if none explicitly marked Roadway).</summary>
    public int PrimaryRoadIndex()
    {
        for (var i = 0; i < Boxes.Count; i++)
            if (Boxes[i].Kind == RoadBoxKind.Roadway) return i;
        return Boxes.Count > 0 ? 0 : -1;
    }

    /// <summary>Classifies a column's signed lateral distance for map preview coloring and intersection priority.</summary>
    public bool TryClassifyPreview(float signedLateralCells, out RoadZone zone)
    {
        var found = false;
        var bestZone = RoadZone.Foundation;
        var bestTop = int.MinValue;

        for (var i = 0; i < Boxes.Count; i++)
        {
            var b = Boxes[i];
            if (!b.CoversLateral(signedLateralCells)) continue;
            var z = b.ToPreviewZone();
            if (!found)
            {
                found = true;
                bestZone = z;
                bestTop = b.MaxY;
            }
            else if (z is RoadZone.Roadway or RoadZone.Water && bestZone is not (RoadZone.Roadway or RoadZone.Water) && b.MaxY >= bestTop - 2)
            {
                bestZone = z;
                bestTop = b.MaxY;
            }
            else if (b.MaxY > bestTop && bestZone is not (RoadZone.Roadway or RoadZone.Water))
            {
                bestZone = z;
                bestTop = b.MaxY;
            }
            else if (b.MaxY == bestTop && (int)z < (int)bestZone)
            {
                bestZone = z;
            }
        }

        zone = bestZone;
        return found;
    }

    public string ShortSummary()
    {
        if (!HasDetails)
            return $"Plain · {TotalWidthMetres:0.#} m";
        var floating = true;
        foreach (var b in Boxes)
            if (b.FillToGround) { floating = false; break; }
        return floating
            ? $"Floating · {TotalWidthMetres:0.#} m · {Boxes.Count} box{(Boxes.Count == 1 ? "" : "es")}"
            : $"{TotalWidthMetres:0.#} m · {Boxes.Count} box{(Boxes.Count == 1 ? "" : "es")}";
    }

    public RoadProfile Clone() => new(FallbackMaterial, Boxes.Select(b => b with { }).ToList(), LevelElevation, SealEnds);

    public static RoadProfile FromConfig(PlannerClientConfig s)
    {
        var fallback = (byte)Math.Clamp(s.SelectedMaterial, 0, 255);
        var boxes = new List<CrossSectionBox>();
        if (s.CurrentBoxes is { Count: > 0 })
        {
            foreach (var raw in s.CurrentBoxes)
                if (CrossSectionBox.TryParse(raw, out var b) && b is not null && boxes.Count < MaxBoxes)
                    boxes.Add(b);
        }

        if (boxes.Count == 0)
        {
            var half = Math.Clamp(s.RoadWidthMetres, 1, 8);
            boxes.Add(new CrossSectionBox("Roadway", RoadBoxKind.Roadway, -half, half, 0, 1, fallback,
                Mirror: false, FillToGround: true, CarveAbove: true));
        }

        return new RoadProfile(fallback, boxes, levelElevation: false, sealEnds: true);
    }

    public static RoadProfile CanalFromConfig(PlannerClientConfig s)
    {
        var fallback = (byte)Math.Clamp(s.SelectedMaterial, 0, 255);
        var boxes = new List<CrossSectionBox>();
        if (s.CurrentCanalBoxes is { Count: > 0 })
        {
            foreach (var raw in s.CurrentCanalBoxes)
                if (CrossSectionBox.TryParse(raw, out var b) && b is not null && boxes.Count < MaxBoxes)
                    boxes.Add(b);
        }

        if (boxes.Count == 0)
        {
            // Default Venetian Quay canal profile (resolved materials update cleanly when a preset is clicked).
            boxes.Add(new CrossSectionBox("Canal Bed", RoadBoxKind.Foundation, -5, 5, -5, -4, fallback, Mirror: false, FillToGround: true, CarveAbove: false));
            boxes.Add(new CrossSectionBox("Water", RoadBoxKind.Water, -4, 4, -4, 0, 0, Mirror: false, FillToGround: false, CarveAbove: true));
            boxes.Add(new CrossSectionBox("Quay Wall", RoadBoxKind.Wall, 4, 5, -5, 1, fallback, Mirror: true, FillToGround: true, CarveAbove: false));
            boxes.Add(new CrossSectionBox("Coping", RoadBoxKind.Curb, 4, 5, 1, 2, fallback, Mirror: true, FillToGround: false, CarveAbove: true));
            boxes.Add(new CrossSectionBox("Walkway", RoadBoxKind.Sidewalk, 5, 9, 0, 1, fallback, Mirror: true, FillToGround: true, CarveAbove: true));
        }

        return new RoadProfile(fallback, boxes, levelElevation: true, sealEnds: s.SealCanalEnds);
    }

    public void SaveToConfig(PlannerClientConfig s)
    {
        if (LevelElevation)
        {
            s.CurrentCanalBoxes.Clear();
            for (var i = 0; i < Math.Min(Boxes.Count, MaxBoxes); i++)
                s.CurrentCanalBoxes.Add(Boxes[i].Clamped().Format());
            s.SealCanalEnds = SealEnds;
            return;
        }

        s.CurrentBoxes.Clear();
        for (var i = 0; i < Math.Min(Boxes.Count, MaxBoxes); i++)
            s.CurrentBoxes.Add(Boxes[i].Clamped().Format());

        var primaryIdx = PrimaryRoadIndex();
        if (primaryIdx >= 0)
        {
            var primary = Boxes[primaryIdx];
            s.RoadWidthMetres = Math.Clamp((int)MathF.Round(primary.WidthMetres), 1, 8);
            if (primary.MaterialId != 0)
                s.SelectedMaterial = primary.MaterialId;
        }
    }

    /// <summary>Adjusts the primary Roadway width from the Map tab slider, shifting outer mirrored layers smoothly.</summary>
    public void SetPrimaryRoadWidthMetres(int newWidthMetres)
    {
        var idx = PrimaryRoadIndex();
        if (idx < 0) return;
        var road = Boxes[idx];
        var oldHalf = Math.Max(1, (road.MaxX - road.MinX) / 2);
        var newHalf = Math.Clamp(newWidthMetres, 1, 8);
        var delta = newHalf - oldHalf;
        if (delta == 0) return;

        Boxes[idx] = (road with { MinX = -newHalf, MaxX = newHalf }).Clamped();

        // Shift outer boxes (curbs, sidewalks, walls) outward/inward and stretch centered foundations to match.
        for (var i = 0; i < Boxes.Count; i++)
        {
            if (i == idx) continue;
            var b = Boxes[i];
            if (b.Kind == RoadBoxKind.Foundation && b.MinX < 0 && b.MaxX > 0)
            {
                Boxes[i] = (b with { MinX = b.MinX - delta, MaxX = b.MaxX + delta }).Clamped();
            }
            else if (b.MinX >= oldHalf)
            {
                Boxes[i] = (b with { MinX = b.MinX + delta, MaxX = b.MaxX + delta }).Clamped();
            }
            else if (b.MaxX <= -oldHalf)
            {
                Boxes[i] = (b with { MinX = b.MinX - delta, MaxX = b.MaxX - delta }).Clamped();
            }
        }
    }
}

/// <summary>Named road cross-section preset (built-in with curated materials or player-saved custom preset).</summary>
internal sealed record RoadPreset(string Name, List<CrossSectionBox> Boxes, bool BuiltIn)
{
    public readonly record struct BuiltInSpec(string Name, string Description, Func<Func<string[], bool, byte>, List<CrossSectionBox>> Build);

    public static readonly BuiltInSpec[] BuiltInSpecs =
    [
        new("Plain Road", "3 m dirt road", pick =>
        [
            new("Roadway", RoadBoxKind.Roadway, -3, 3, 0, 1,
                pick(["Dirt Road", "Smooth Stone Road", "Rocky Stone Road"], true),
                Mirror: false, FillToGround: true, CarveAbove: true),
        ]),
        new("Cobble Street", "3 m stone road + flush curbs + sidewalks", pick =>
        {
            var roadMat = pick(["Rocky Stone Road", "Smooth Stone Road", "Dirt Road"], true);
            var curbMat = pick(["Refined Stone Block", "Rough Stone Block", "Stone"], false);
            var walkMat = pick(["Weathered Stone Block", "Refined Stone Block", "Rough Stone Block"], false);
            var wallMat = pick(["Rough Stone Block", "Stone", "Refined Stone Block"], false);
            return
            [
                new("Foundation", RoadBoxKind.Foundation, -7, 7, -2, 0, wallMat, Mirror: false, FillToGround: true, CarveAbove: false),
                new("Roadway", RoadBoxKind.Roadway, -3, 3, 0, 1, roadMat, Mirror: false, FillToGround: false, CarveAbove: true),
                new("Curb", RoadBoxKind.Curb, 3, 4, 0, 1, curbMat, Mirror: true, FillToGround: false, CarveAbove: true),
                new("Sidewalk", RoadBoxKind.Sidewalk, 4, 7, 0, 1, walkMat, Mirror: true, FillToGround: false, CarveAbove: true),
            ];
        }),
        new("City Avenue", "4 m avenue + raised curbs + sidewalks + wall", pick =>
        {
            var roadMat = pick(["Smooth Stone Road", "Rocky Stone Road", "Dirt Road"], true);
            var curbMat = pick(["Fancy Stone Block", "Refined Stone Block", "Rough Stone Block"], false);
            var walkMat = pick(["Refined Stone Block", "Weathered Stone Block", "Rough Stone Block"], false);
            var wallMat = pick(["Rough Stone Block", "Castle Wall Block", "Stone"], false);
            return
            [
                new("Foundation", RoadBoxKind.Foundation, -9, 9, -2, 0, wallMat, Mirror: false, FillToGround: true, CarveAbove: false),
                new("Roadway", RoadBoxKind.Roadway, -4, 4, 0, 1, roadMat, Mirror: false, FillToGround: false, CarveAbove: true),
                new("Curb", RoadBoxKind.Curb, 4, 5, 0, 2, curbMat, Mirror: true, FillToGround: false, CarveAbove: true),
                new("Sidewalk", RoadBoxKind.Sidewalk, 5, 9, 0, 2, walkMat, Mirror: true, FillToGround: false, CarveAbove: true),
            ];
        }),
        new("Grand Boulevard", "6 m boulevard + flower median + sidewalks", pick =>
        {
            var roadMat = pick(["Smooth Stone Road", "Limestone Road", "Rocky Stone Road"], true);
            var medMat = pick(["Flower Soil", "Farm Soil", "Fertile Springlands Dirt", "Springlands Dirt"], false);
            var curbMat = pick(["Fancy Stone Block", "Refined Stone Block", "Rough Stone Block"], false);
            var walkMat = pick(["Refined Stone Block", "Weathered Stone Block", "Rough Stone Block"], false);
            var wallMat = pick(["Rough Stone Block", "Castle Wall Block", "Stone"], false);
            return
            [
                new("Foundation", RoadBoxKind.Foundation, -11, 11, -2, 0, wallMat, Mirror: false, FillToGround: true, CarveAbove: false),
                new("Roadway", RoadBoxKind.Roadway, -6, 6, 0, 1, roadMat, Mirror: false, FillToGround: false, CarveAbove: true),
                new("Planter Median", RoadBoxKind.Median, -1, 1, 0, 2, medMat, Mirror: false, FillToGround: false, CarveAbove: true),
                new("Curb", RoadBoxKind.Curb, 6, 7, 0, 2, curbMat, Mirror: true, FillToGround: false, CarveAbove: true),
                new("Sidewalk", RoadBoxKind.Sidewalk, 7, 11, 0, 2, walkMat, Mirror: true, FillToGround: false, CarveAbove: true),
            ];
        }),
        new("Elevated Bridge", "4 m floating stone bridge + side parapets", pick =>
        {
            var deckMat = pick(["Refined Stone Block", "Rough Stone Block", "Smooth Stone Road"], false);
            var wallMat = pick(["Fancy Stone Block", "Refined Stone Block", "Rough Stone Block"], false);
            return
            [
                new("Bridge Deck", RoadBoxKind.Roadway, -4, 4, 4, 5, deckMat, Mirror: false, FillToGround: false, CarveAbove: true),
                new("Parapet", RoadBoxKind.Wall, 4, 5, 4, 7, wallMat, Mirror: true, FillToGround: false, CarveAbove: false),
            ];
        }),
    ];

    public static readonly BuiltInSpec[] CanalBuiltInSpecs =
    [
        new("Simple Canal", "3 m water channel + stone quay walls + flush coping", pick =>
        {
            var bedMat = pick(["Rough Stone Block", "Refined Stone Block", "Underwater Mud", "Stone"], false);
            var wallMat = pick(["Rough Stone Block", "Refined Stone Block", "Castle Wall Block"], false);
            var capMat = pick(["Refined Stone Block", "Fancy Stone Block", "Rough Stone Block"], false);
            return
            [
                new("Canal Bed", RoadBoxKind.Foundation, -4, 4, -4, -3, bedMat, Mirror: false, FillToGround: true, CarveAbove: false),
                new("Water", RoadBoxKind.Water, -3, 3, -3, 0, 0, Mirror: false, FillToGround: false, CarveAbove: true),
                new("Quay Wall", RoadBoxKind.Wall, 3, 4, -4, 0, wallMat, Mirror: true, FillToGround: true, CarveAbove: false),
                new("Coping", RoadBoxKind.Curb, 3, 4, 0, 1, capMat, Mirror: true, FillToGround: false, CarveAbove: true),
            ];
        }),
        new("Venetian Quay", "4 m canal + raised coping + 2 m stone promenades", pick =>
        {
            var bedMat = pick(["Rough Stone Block", "Refined Stone Block", "Underwater Mud", "Stone"], false);
            var wallMat = pick(["Weathered Stone Block", "Rough Stone Block", "Castle Wall Block"], false);
            var capMat = pick(["Fancy Stone Block", "Refined Stone Block", "Rough Stone Block"], false);
            var walkMat = pick(["Refined Stone Block", "Smooth Stone Road", "Weathered Stone Block"], false);
            return
            [
                new("Canal Bed", RoadBoxKind.Foundation, -5, 5, -5, -4, bedMat, Mirror: false, FillToGround: true, CarveAbove: false),
                new("Water", RoadBoxKind.Water, -4, 4, -4, 0, 0, Mirror: false, FillToGround: false, CarveAbove: true),
                new("Quay Wall", RoadBoxKind.Wall, 4, 5, -5, 1, wallMat, Mirror: true, FillToGround: true, CarveAbove: false),
                new("Coping", RoadBoxKind.Curb, 4, 5, 1, 2, capMat, Mirror: true, FillToGround: false, CarveAbove: true),
                new("Promenade", RoadBoxKind.Sidewalk, 5, 9, 0, 1, walkMat, Mirror: true, FillToGround: true, CarveAbove: true),
            ];
        }),
        new("Harbor Quay", "5 m canal + low towpath shelf + stepped stone quay wall", pick =>
        {
            var bedMat = pick(["Rough Stone Block", "Underwater Mud", "Stone"], false);
            var wallMat = pick(["Castle Wall Block", "Citywall Block", "Rough Stone Block"], false);
            var shelfMat = pick(["Weathered Stone Block", "Refined Stone Block", "Rough Stone Block"], false);
            var capMat = pick(["Fancy Stone Block", "Refined Stone Block", "Rough Stone Block"], false);
            return
            [
                new("Canal Bed", RoadBoxKind.Foundation, -6, 6, -5, -4, bedMat, Mirror: false, FillToGround: true, CarveAbove: false),
                new("Water", RoadBoxKind.Water, -5, 5, -4, 0, 0, Mirror: false, FillToGround: false, CarveAbove: true),
                new("Lower Quay", RoadBoxKind.Wall, 5, 6, -5, 1, wallMat, Mirror: true, FillToGround: true, CarveAbove: false),
                new("Towpath", RoadBoxKind.Sidewalk, 6, 8, 0, 1, shelfMat, Mirror: true, FillToGround: true, CarveAbove: true),
                new("Upper Quay", RoadBoxKind.Wall, 8, 9, 0, 3, wallMat, Mirror: true, FillToGround: true, CarveAbove: false),
                new("Coping", RoadBoxKind.Curb, 8, 9, 3, 4, capMat, Mirror: true, FillToGround: false, CarveAbove: true),
            ];
        }),
        new("Stone Aqueduct", "Floating 3 m elevated aqueduct channel with stone walls", pick =>
        {
            var wallMat = pick(["Refined Stone Block", "Castle Wall Block", "Rough Stone Block"], false);
            var capMat = pick(["Fancy Stone Block", "Refined Stone Block", "Rough Stone Block"], false);
            return
            [
                new("Trough Bed", RoadBoxKind.Foundation, -4, 4, 3, 4, wallMat, Mirror: false, FillToGround: false, CarveAbove: false),
                new("Water", RoadBoxKind.Water, -3, 3, 4, 6, 0, Mirror: false, FillToGround: false, CarveAbove: true),
                new("Trough Wall", RoadBoxKind.Wall, 3, 4, 4, 6, wallMat, Mirror: true, FillToGround: false, CarveAbove: false),
                new("Coping", RoadBoxKind.Curb, 3, 4, 6, 7, capMat, Mirror: true, FillToGround: false, CarveAbove: false),
            ];
        }),
    ];

    /// <summary>Builds a built-in preset by resolving preferred materials from the loaded catalog (respecting survival unlocks).</summary>
    public static List<CrossSectionBox> ResolveBuiltIn(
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

            // Fallback: pick first allowed road or building block so Survival presets always use unlocked materials.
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
        var serializedBoxes = string.Join(";", Boxes.Take(RoadProfile.MaxBoxes).Select(b => b.Clamped().Format()));
        return $"{safeName}::{serializedBoxes}";
    }

    public static bool TryParse(string raw, out RoadPreset? preset)
    {
        preset = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var sep = raw.IndexOf("::", StringComparison.Ordinal);
        if (sep <= 0) return false;
        var name = raw[..sep].Trim();
        if (name.Length == 0) return false;

        var boxTokens = raw[(sep + 2)..].Split(';', StringSplitOptions.RemoveEmptyEntries);
        var boxes = new List<CrossSectionBox>(boxTokens.Length);
        foreach (var tok in boxTokens)
        {
            if (CrossSectionBox.TryParse(tok, out var b) && b is not null && boxes.Count < RoadProfile.MaxBoxes)
                boxes.Add(b);
        }
        if (boxes.Count == 0) return false;

        preset = new RoadPreset(name, boxes, BuiltIn: false);
        return true;
    }
}
