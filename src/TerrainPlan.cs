namespace CityPlanner;

/// <summary>What the brush does to the ground.</summary>
internal enum TerrainTool : byte
{
    Raise = 0,
    Level = 1,
    Smooth = 2,
    Restore = 3,
    Slope = 4,
    Area = 5,
}

/// <summary>How the brush falls off towards its rim.</summary>
internal enum BrushEdge : byte
{
    Hard = 0,
    Medium = 1,
    Soft = 2,
}

/// <summary>What Level may do: change all of the ground, only take away, or only add.</summary>
internal enum LevelChange : byte
{
    Both = 0,
    OnlyDig = 1,
    OnlyFill = 2,
}

/// <summary>One stroke's settings.</summary>
/// <param name="Radius">Half of the brush's size, in cells.</param>
/// <param name="Amount">Raise: how far one stroke goes, in cells; below 0 lowers. Smooth: how strongly, 0 to 1.</param>
/// <param name="Target">Level: the height to come to, in world cells.</param>
internal readonly record struct TerrainBrush(TerrainTool Tool, float Radius, BrushEdge Edge, bool Square, float Amount, float Target = 0, LevelChange Change = LevelChange.Both)
{
    /// <summary>How much of the full change a place gets that is <paramref name="dx"/>, <paramref name="dz"/> cells from the middle.</summary>
    public float WeightAt(float dx, float dz)
    {
        var d = (Square ? MathF.Max(MathF.Abs(dx), MathF.Abs(dz)) : MathF.Sqrt(dx * dx + dz * dz)) / Radius;
        if (d >= 1) return 0;
        var t = Math.Clamp((1 - d) / Falloff, 0, 1);
        return t * t * (3 - 2 * t);
    }

    /// <summary>The part of the radius in which the change runs out.</summary>
    public float Falloff => Edge switch { BrushEdge.Hard => 0.12f, BrushEdge.Medium => 0.55f, _ => 1f };
}

/// <summary>One stroke that was made, and what the ground was planned to be before it.</summary>
/// <param name="Note">How much, in words.</param>
internal sealed record TerrainStep(TerrainTool Tool, string Name, int[] Columns, float[] Before, string Note = "");

/// <summary>
/// The heights that the ground of a base will have, planned before anything is built. Heights are in world cells:
/// 40.5 is the middle of cell 40. Knows nothing of the game or the screen; the render thread changes it.
/// </summary>
internal sealed partial class TerrainPlan
{
    /// <summary>A smaller difference than this isn't a change.</summary>
    public const float Least = 1f / 64;
    private const int RoomBelow = 2, RoomAbove = 188; // in the scanned height, from its lowest cell
    private const float CubicMetresPerCell = 0.125f;

    public int OriginX { get; }
    public int OriginY { get; }
    public int OriginZ { get; }
    public int Width { get; }
    public int Depth { get; }

    /// <summary>The ground as it is.</summary>
    public float[] Ground { get; }
    /// <summary>The ground as planned.</summary>
    public float[] Now { get; }
    /// <summary>What no stroke changes: buildings, what the planner built, bedrock and the like.</summary>
    public bool[] Keep { get; }

    public List<TerrainStep> Steps { get; } = [];
    /// <summary>Goes up with every change.</summary>
    public int Version { get; private set; }
    public int ChangedColumns { get; private set; }
    public float DugCubicMetres { get; private set; }
    public float FilledCubicMetres { get; private set; }
    public bool IsEmpty => ChangedColumns == 0;

    // The stroke under way.
    private readonly float[] _from;
    private readonly float[] _mask;
    private readonly List<int> _touched = [];
    private TerrainBrush _brush;
    private float _lastX, _lastZ;

    public bool InStroke { get; private set; }

    public TerrainPlan(int originX, int originY, int originZ, int width, int depth, float[] ground, bool[] keep)
    {
        (OriginX, OriginY, OriginZ, Width, Depth, Ground, Keep) = (originX, originY, originZ, width, depth, ground, keep);
        Now = (float[])ground.Clone();
        _from = new float[ground.Length];
        _mask = new float[ground.Length];
    }

    public float Lowest => OriginY + RoomBelow;
    public float Highest => OriginY + RoomAbove;

    /// <summary>The place of a world column in the arrays, or -1 outside.</summary>
    public int At(int cellX, int cellZ)
    {
        int x = cellX - OriginX, z = cellZ - OriginZ;
        return x < 0 || z < 0 || x >= Width || z >= Depth ? -1 : z * Width + x;
    }

    public bool IsChanged(int column) => MathF.Abs(Now[column] - Ground[column]) > Least;

    // ---- strokes ----

    /// <summary>Begins a stroke at a place in world cells (with fractions).</summary>
    public void Begin(TerrainBrush brush, float x, float z)
    {
        if (InStroke) End("");
        _brush = brush with { Radius = MathF.Max(0.75f, brush.Radius) };
        InStroke = true;
        (_lastX, _lastZ) = (x, z);
        Dab(x, z);
        Count();
    }

    /// <summary>Goes on to a place. The brush also works on the way there.</summary>
    public void MoveTo(float x, float z)
    {
        if (!InStroke) return;
        float dx = x - _lastX, dz = z - _lastZ;
        var far = MathF.Sqrt(dx * dx + dz * dz);
        var every = MathF.Max(0.5f, _brush.Radius / 5);
        if (far < every) return;
        var steps = (int)(far / every);
        for (var i = 1; i <= steps; i++) Dab(_lastX + dx * (i * every / far), _lastZ + dz * (i * every / far));
        (_lastX, _lastZ) = (_lastX + dx * (steps * every / far), _lastZ + dz * (steps * every / far));
        Count();
    }

    /// <summary>Works on at the same place. Only smoothing does more that way.</summary>
    public void Stay()
    {
        if (!InStroke || _brush.Tool != TerrainTool.Smooth) return;
        Dab(_lastX, _lastZ);
        Count();
    }

    /// <summary>Ends the stroke. It becomes a step under <paramref name="name"/>, unless it changed nothing.</summary>
    public bool End(string name, string note = "")
    {
        if (!InStroke) return false;
        InStroke = false;
        var columns = new List<int>(_touched.Count);
        var before = new List<float>(_touched.Count);
        foreach (var i in _touched)
        {
            if (MathF.Abs(Now[i] - Ground[i]) <= Least) Now[i] = Ground[i];
            if (Now[i] != _from[i])
            {
                columns.Add(i);
                before.Add(_from[i]);
            }
            _mask[i] = 0;
        }
        _touched.Clear();
        Count();
        if (columns.Count == 0) return false;
        Steps.Add(new TerrainStep(_brush.Tool, name, [.. columns], [.. before], note));
        return true;
    }

    /// <summary>Gives the stroke under way up.</summary>
    public void Cancel()
    {
        if (!InStroke) return;
        InStroke = false;
        TakeBack();
        Count();
    }

    private void TakeBack()
    {
        foreach (var i in _touched) (Now[i], _mask[i]) = (_from[i], 0);
        _touched.Clear();
    }

    public bool Undo()
    {
        Cancel();
        if (Steps.Count == 0) return false;
        var last = Steps[^1];
        Steps.RemoveAt(Steps.Count - 1);
        for (var i = 0; i < last.Columns.Length; i++) Now[last.Columns[i]] = last.Before[i];
        Count();
        return true;
    }

    public void Clear()
    {
        Cancel();
        Steps.Clear();
        Array.Copy(Ground, Now, Now.Length);
        Count();
    }

    private void Dab(float x, float z)
    {
        var r = _brush.Radius;
        int x0 = Math.Max(0, (int)MathF.Floor(x - r) - OriginX), x1 = Math.Min(Width - 1, (int)MathF.Ceiling(x + r) - OriginX);
        int z0 = Math.Max(0, (int)MathF.Floor(z - r) - OriginZ), z1 = Math.Min(Depth - 1, (int)MathF.Ceiling(z + r) - OriginZ);
        for (var cz = z0; cz <= z1; cz++)
            for (var cx = x0; cx <= x1; cx++)
            {
                var i = cz * Width + cx;
                if (Keep[i]) continue;
                var w = _brush.WeightAt(OriginX + cx + 0.5f - x, OriginZ + cz + 0.5f - z);
                if (w <= 0) continue;
                if (_mask[i] == 0)
                {
                    _from[i] = Now[i];
                    _touched.Add(i);
                }
                // Going over a place again in one stroke doesn't change it more. Smoothing does.
                else if (_brush.Tool != TerrainTool.Smooth && w <= _mask[i]) continue;
                _mask[i] = MathF.Max(_mask[i], w);
                var h = _brush.Tool switch
                {
                    TerrainTool.Raise => _from[i] + _brush.Amount * w,
                    TerrainTool.Level => Levelled(_from[i], w),
                    TerrainTool.Smooth => Now[i] + (Around(cx, cz) - Now[i]) * _brush.Amount * w,
                    _ => _from[i] + (Ground[i] - _from[i]) * w,
                };
                // Ground that lies outside already may stay there, but goes no further.
                Now[i] = Math.Clamp(h, MathF.Min(Lowest, _from[i]), MathF.Max(Highest, _from[i]));
            }
    }

    private float Levelled(float from, float weight) => _brush.Change switch
    {
        LevelChange.OnlyDig when _brush.Target >= from => from,
        LevelChange.OnlyFill when _brush.Target <= from => from,
        _ => from + (_brush.Target - from) * weight,
    };

    /// <summary>The middle height of the ground around a place. What stands there doesn't count, its height isn't the ground's.</summary>
    private float Around(int cx, int cz)
    {
        float sum = 0;
        var n = 0;
        for (var dz = -3; dz <= 3; dz += 3)
            for (var dx = -3; dx <= 3; dx += 3)
            {
                int x = cx + dx, z = cz + dz;
                if (x < 0 || z < 0 || x >= Width || z >= Depth) continue;
                var i = z * Width + x;
                if (Keep[i]) continue;
                sum += Now[i];
                n++;
            }
        return n == 0 ? Now[cz * Width + cx] : sum / n;
    }

    private void Count()
    {
        double dug = 0, filled = 0;
        var changed = 0;
        for (var i = 0; i < Now.Length; i++)
        {
            var by = Now[i] - Ground[i];
            if (MathF.Abs(by) <= Least) continue;
            changed++;
            if (by < 0) dug -= by;
            else filled += by;
        }
        ChangedColumns = changed;
        DugCubicMetres = (float)(dug * CubicMetresPerCell);
        FilledCubicMetres = (float)(filled * CubicMetresPerCell);
        Version++;
    }

    // ---- a new map, and the way to the server ----

    /// <summary>
    /// Takes over what was planned on an earlier map of the same place: what was changed keeps its planned height, the rest is
    /// the ground as it is now. Nothing comes over from another place.
    /// </summary>
    public void TakeOver(TerrainPlan old)
    {
        old.Cancel();
        if (!old.IsOf(this) || old.Steps.Count == 0) return;
        for (var i = 0; i < Now.Length; i++)
            if (old.IsChanged(i) && !Keep[i]) Now[i] = MathF.Abs(old.Now[i] - Ground[i]) <= Least ? Ground[i] : old.Now[i];
        foreach (var step in old.Steps)
        {
            var before = new float[step.Before.Length];
            for (var k = 0; k < before.Length; k++)
            {
                var i = step.Columns[k];
                before[k] = Keep[i] || MathF.Abs(step.Before[k] - old.Ground[i]) <= Least ? Ground[i] : step.Before[k];
            }
            Steps.Add(step with { Before = before });
        }
        Count();
        if (IsEmpty) Steps.Clear();
    }

    /// <summary>Both are for the same base.</summary>
    public bool IsOf(TerrainPlan other) => OriginX == other.OriginX && OriginZ == other.OriginZ && Width == other.Width && Depth == other.Depth;

    /// <summary>Takes heights that were kept, as one step. False when they change nothing here.</summary>
    public bool Take(TerrainRequest kept)
    {
        Cancel();
        var heights = kept.Heights();
        var columns = new List<int>();
        var before = new List<float>();
        for (var k = 0; k < heights.Length; k++)
        {
            if (heights[k] is not { } height || At(kept.OriginX + k % kept.Width, kept.OriginZ + k / kept.Width) is not (>= 0 and var i) || Keep[i]) continue;
            if (MathF.Abs(height - Ground[i]) <= Least) continue;
            columns.Add(i);
            before.Add(Now[i]);
            Now[i] = height;
        }
        if (columns.Count == 0) return false;
        Steps.Add(new TerrainStep(TerrainTool.Restore, "Planned before", [.. columns], [.. before]));
        Count();
        return true;
    }

    /// <summary>The bounds of what is changed, as places in the arrays. Null when nothing is.</summary>
    public (int X0, int Z0, int X1, int Z1)? ChangedBounds()
    {
        int x0 = int.MaxValue, z0 = int.MaxValue, x1 = -1, z1 = -1;
        for (var z = 0; z < Depth; z++)
            for (var x = 0; x < Width; x++)
                if (IsChanged(z * Width + x))
                    (x0, z0, x1, z1) = (Math.Min(x0, x), Math.Min(z0, z), Math.Max(x1, x), Math.Max(z1, z));
        return x1 < 0 ? null : (x0, z0, x1, z1);
    }

    /// <summary>The highest cell with ground in it for a height, and how full it is (1 to 255).</summary>
    public static (int Cell, byte Fill) CellOf(float height)
    {
        var cell = (int)MathF.Ceiling(height) - 1;
        var fill = (int)MathF.Round((height - cell) * 255);
        return fill < 1 ? (cell - 1, (byte)255) : (cell, (byte)Math.Min(fill, 255));
    }

    /// <summary>The height of a column whose highest cell with ground in it is this full.</summary>
    public static float HeightOf(int cell, byte fill) => cell + fill / 255f;
}
