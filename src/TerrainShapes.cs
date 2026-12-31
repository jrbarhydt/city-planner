using System.Numerics;

namespace CityPlanner;

/// <summary>What is laid between placed points: an even slope from the first to the second, or an area at one height.</summary>
/// <param name="Width">Slope: how wide it is, in cells.</param>
/// <param name="Bank">How far the ground around it runs out to it, in cells.</param>
/// <param name="Height">Area: the height to come to, in world cells. Null: as much is dug as filled.</param>
internal readonly record struct TerrainShape(TerrainTool Tool, float Width, float Bank, float? Height = null, LevelChange Change = LevelChange.Both);

/// <summary>Slopes and areas. While their points are placed they are laid again and again, as a stroke that isn't ended yet.</summary>
internal sealed partial class TerrainPlan
{
    /// <summary>The height that the shape laid last came to, or the slope's at its start and its end.</summary>
    public (float From, float To) ShapeHeights { get; private set; }

    /// <summary>The planned height at a place, without what the shape under way does there. Null outside.</summary>
    public float? HeightBefore(Vector2 at)
    {
        var i = At((int)MathF.Floor(at.X), (int)MathF.Floor(at.Y));
        return i < 0 ? null : _mask[i] > 0 ? _from[i] : Now[i];
    }

    /// <summary>Lays a slope or an area, in place of the one that is under way. Its points are in world cells, with fractions.</summary>
    /// <param name="points">A slope's two ends, or an area's corners in their order.</param>
    /// <returns>False when the points make no shape. Then nothing is changed.</returns>
    public bool Lay(TerrainShape shape, IReadOnlyList<Vector2> points)
    {
        if (InStroke) TakeBack();
        InStroke = true;
        _brush = new TerrainBrush(shape.Tool, 1, BrushEdge.Hard, false, 0, shape.Height ?? 0, shape.Change);
        var laid = shape.Tool == TerrainTool.Slope ? LaySlope(shape, points) : LayArea(shape, points);
        Count();
        return laid;
    }

    private bool LaySlope(TerrainShape shape, IReadOnlyList<Vector2> points)
    {
        if (points.Count < 2 || HeightBefore(points[0]) is not { } from || HeightBefore(points[1]) is not { } to) return false;
        Vector2 a = points[0], along = points[1] - a;
        var length = along.Length();
        if (length < 1) return false;
        along /= length;
        ShapeHeights = (from, to);
        Weigh(SlopeOutline(a, points[1], shape.Width), shape.Bank);
        foreach (var i in _touched)
        {
            var t = Math.Clamp(Vector2.Dot(MiddleOf(i) - a, along) / length, 0, 1);
            Bring(i, _from[i] + (from + (to - from) * t - _from[i]) * _mask[i]);
        }
        return true;
    }

    private bool LayArea(TerrainShape shape, IReadOnlyList<Vector2> points)
    {
        if (points.Count < 3 || AreaOf(points) < 1) return false;
        Weigh(points, shape.Bank);
        if (_touched.Count == 0) return false;
        if (shape.Height is null)
        {
            // Where the sum of all that is dug and filled comes to nothing, the banks included.
            double sum = 0, weights = 0;
            foreach (var i in _touched)
            {
                sum += (double)_mask[i] * _from[i];
                weights += _mask[i];
            }
            _brush = _brush with { Target = (float)(sum / weights), Change = LevelChange.Both };
        }
        ShapeHeights = (_brush.Target, _brush.Target);
        foreach (var i in _touched) Bring(i, Levelled(_from[i], _mask[i]));
        return true;
    }

    private void Bring(int i, float height) => Now[i] = Math.Clamp(height, MathF.Min(Lowest, _from[i]), MathF.Max(Highest, _from[i]));

    private Vector2 MiddleOf(int i) => new(OriginX + i % Width + 0.5f, OriginZ + i / Width + 0.5f);

    /// <summary>The four corners of a slope between two points.</summary>
    public static Vector2[] SlopeOutline(Vector2 a, Vector2 b, float width)
    {
        var along = b - a;
        if (along.LengthSquared() < 1e-6f) return [];
        var side = new Vector2(-along.Y, along.X) / along.Length() * (width / 2);
        return [a + side, b + side, b - side, a - side];
    }

    /// <summary>The corners of a rectangle between two that are opposite.</summary>
    public static Vector2[] Rectangle(Vector2 a, Vector2 b) => [a, new(b.X, a.Y), b, new(a.X, b.Y)];

    /// <summary>How large it is, in cells.</summary>
    public static float AreaOf(IReadOnlyList<Vector2> corners)
    {
        float twice = 0;
        for (int i = 0, j = corners.Count - 1; i < corners.Count; j = i++) twice += corners[j].X * corners[i].Y - corners[i].X * corners[j].Y;
        return MathF.Abs(twice) / 2;
    }

    /// <summary>Notes the columns in a shape and on its bank, each with how much of the change it gets.</summary>
    private void Weigh(IReadOnlyList<Vector2> corners, float bank)
    {
        Vector2 low = corners[0], high = low;
        foreach (var c in corners) (low, high) = (Vector2.Min(low, c), Vector2.Max(high, c));
        int x0 = Math.Max(0, (int)MathF.Floor(low.X - bank) - OriginX), x1 = Math.Min(Width - 1, (int)MathF.Ceiling(high.X + bank) - OriginX);
        int z0 = Math.Max(0, (int)MathF.Floor(low.Y - bank) - OriginZ), z1 = Math.Min(Depth - 1, (int)MathF.Ceiling(high.Y + bank) - OriginZ);
        for (var z = z0; z <= z1; z++)
            for (var x = x0; x <= x1; x++)
            {
                var i = z * Width + x;
                if (Keep[i]) continue;
                var outside = DistanceTo(corners, MiddleOf(i));
                var t = outside <= 0 ? 1 : bank <= 0 ? 0 : 1 - outside / bank;
                if (t <= 0) continue;
                _from[i] = Now[i];
                _mask[i] = t * t * (3 - 2 * t);
                _touched.Add(i);
            }
    }

    /// <summary>How far a place is from a shape, 0 inside.</summary>
    private static float DistanceTo(IReadOnlyList<Vector2> corners, Vector2 at)
    {
        var inside = false;
        var nearest = float.MaxValue;
        for (int i = 0, j = corners.Count - 1; i < corners.Count; j = i++)
        {
            Vector2 a = corners[j], b = corners[i], side = b - a, to = at - a;
            if (a.Y > at.Y != b.Y > at.Y && at.X < a.X + side.X * (at.Y - a.Y) / side.Y) inside = !inside;
            var length = side.LengthSquared();
            var t = length < 1e-9f ? 0 : Math.Clamp(Vector2.Dot(to, side) / length, 0, 1);
            nearest = MathF.Min(nearest, (to - side * t).LengthSquared());
        }
        return inside ? 0 : MathF.Sqrt(nearest);
    }
}
