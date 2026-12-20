using Kiln;

namespace CityPlanner;

/// <summary>
/// Procedural anti-aliased single-color UI icons (road shape/grade glyphs and mouse-button badges) generated once as
/// RGBA PNGs and uploaded via <see cref="Ui.LoadImage(byte[])"/> on the render thread.
/// </summary>
internal sealed class PlannerIcons : IDisposable
{
    private static readonly UiNineSliceOptions Stretch = new() { Stretch = true };

    private bool _loaded;
    private UiImage? _straight;
    private UiImage? _curved;
    private UiImage? _gradedSlope;
    private UiImage? _hugTerrain;
    private UiImage? _rectangle;
    private UiImage? _polygon;
    private UiImage? _mouseLeft;
    private UiImage? _mouseRight;
    private UiImage? _mouseWheel;

    public UiImage? Straight { get { EnsureLoaded(); return _straight; } }
    public UiImage? Curved { get { EnsureLoaded(); return _curved; } }
    public UiImage? GradedSlope { get { EnsureLoaded(); return _gradedSlope; } }
    public UiImage? HugTerrain { get { EnsureLoaded(); return _hugTerrain; } }
    public UiImage? Rectangle { get { EnsureLoaded(); return _rectangle; } }
    public UiImage? Polygon { get { EnsureLoaded(); return _polygon; } }
    public UiImage? MouseLeft { get { EnsureLoaded(); return _mouseLeft; } }
    public UiImage? MouseRight { get { EnsureLoaded(); return _mouseRight; } }
    public UiImage? MouseWheel { get { EnsureLoaded(); return _mouseWheel; } }

    public void EnsureLoaded()
    {
        if (!_loaded)
            LoadAll();
    }

    private void LoadAll()
    {
        _loaded = true;
        _straight = Ui.LoadImage(RenderStraight(40));
        _curved = Ui.LoadImage(RenderCurved(40));
        _gradedSlope = Ui.LoadImage(RenderGradedSlope(40));
        _hugTerrain = Ui.LoadImage(RenderHugTerrain(40));
        _rectangle = Ui.LoadImage(RenderRectangle(40));
        _polygon = Ui.LoadImage(RenderPolygon(40));
        _mouseLeft = Ui.LoadImage(RenderMouse(32, 40, MousePart.Left));
        _mouseRight = Ui.LoadImage(RenderMouse(32, 40, MousePart.Right));
        _mouseWheel = Ui.LoadImage(RenderMouse(32, 40, MousePart.Wheel));
    }

    /// <summary>Draws a tinted icon at exact screen coordinates without disturbing the ImGui layout cursor.</summary>
    public static void Draw(UiDraw ui, UiImage? icon, float x, float y, float w, float h, Color tint)
    {
        if (icon is null) return;
        if (!ui.NineSliceImage(icon, x, y, x + w, y + h, Stretch, tint, UiLayer.Window))
        {
            var cur = ui.Cursor;
            ui.SetCursor(x - cur.WindowX, y - cur.WindowY);
            ui.Image(icon, w, h);
        }
    }

    public void Dispose()
    {
        _straight?.Dispose();
        _curved?.Dispose();
        _gradedSlope?.Dispose();
        _hugTerrain?.Dispose();
        _rectangle?.Dispose();
        _polygon?.Dispose();
        _mouseLeft?.Dispose();
        _mouseRight?.Dispose();
        _mouseWheel?.Dispose();
        _straight = _curved = _gradedSlope = _hugTerrain = _rectangle = _polygon = _mouseLeft = _mouseRight = _mouseWheel = null;
        _loaded = false;
    }

    private enum MousePart { Left, Right, Wheel }

    // ---- Icon rasterizers (pure white RGB, smooth anti-aliased alpha) ----

    private static byte[] RenderStraight(int size)
    {
        const float ax = 0.20f, ay = 0.78f;
        const float bx = 0.80f, by = 0.22f;
        const float lineHalf = 0.064f;
        const float dotR = 0.118f;
        var aa = 1.25f / size;

        return Rasterize(size, size, (u, v) =>
        {
            var dLine = DistToSegment(u, v, ax, ay, bx, by) - lineHalf;
            var dA = MathF.Sqrt((u - ax) * (u - ax) + (v - ay) * (v - ay)) - dotR;
            var dB = MathF.Sqrt((u - bx) * (u - bx) + (v - by) * (v - by)) - dotR;
            return SmoothCover(MathF.Min(dLine, MathF.Min(dA, dB)), aa);
        });
    }

    private static byte[] RenderCurved(int size)
    {
        const float p0x = 0.18f, p0y = 0.80f;
        const float p1x = 0.14f, p1y = 0.16f;
        const float p2x = 0.82f, p2y = 0.22f;
        const float lineHalf = 0.064f;
        const float dotR = 0.118f;
        var aa = 1.25f / size;

        const int steps = 40;
        var xs = new float[steps + 1];
        var ys = new float[steps + 1];
        for (var i = 0; i <= steps; i++)
        {
            var t = i / (float)steps;
            var inv = 1f - t;
            xs[i] = inv * inv * p0x + 2f * inv * t * p1x + t * t * p2x;
            ys[i] = inv * inv * p0y + 2f * inv * t * p1y + t * t * p2y;
        }

        return Rasterize(size, size, (u, v) =>
        {
            var minD = float.MaxValue;
            for (var i = 0; i < steps; i++)
            {
                var d = DistToSegment(u, v, xs[i], ys[i], xs[i + 1], ys[i + 1]);
                if (d < minD) minD = d;
            }
            var dCurve = minD - lineHalf;
            var dA = MathF.Sqrt((u - p0x) * (u - p0x) + (v - p0y) * (v - p0y)) - dotR;
            var dB = MathF.Sqrt((u - p2x) * (u - p2x) + (v - p2y) * (v - p2y)) - dotR;
            return SmoothCover(MathF.Min(dCurve, MathF.Min(dA, dB)), aa);
        });
    }

    private static byte[] RenderGradedSlope(int size)
    {
        const float x0 = 0.12f, y0 = 0.76f;
        const float x1 = 0.88f, y1 = 0.24f;
        const float baseY = 0.80f;
        var aa = 1.25f / size;

        return Rasterize(size, size, (u, v) =>
        {
            var dRamp = DistToSegment(u, v, x0, y0, x1, y1) - 0.060f;
            var dBase = DistToSegment(u, v, x0, baseY, x1, baseY) - 0.036f;
            var dBack = DistToSegment(u, v, x1 - 0.02f, y1 + 0.03f, x1 - 0.02f, baseY) - 0.034f;
            var stroke = SmoothCover(MathF.Min(dRamp, MathF.Min(dBase, dBack)), aa);

            // Soft embankment fill under the straight slope.
            var fill = 0f;
            if (u >= x0 && u <= x1 - 0.02f && v <= baseY)
            {
                var rampY = y0 + (y1 - y0) * ((u - x0) / (x1 - x0));
                var below = SmoothCover(rampY - v, aa) * SmoothCover(v - baseY, aa);
                fill = below * 0.28f;
            }
            return MathF.Max(stroke, fill);
        });
    }

    private static byte[] RenderHugTerrain(int size)
    {
        const float x0 = 0.10f, x1 = 0.90f, baseY = 0.82f;
        var aa = 1.25f / size;
        const int steps = 48;
        var xs = new float[steps + 1];
        var ys = new float[steps + 1];
        for (var i = 0; i <= steps; i++)
        {
            var t = i / (float)steps;
            xs[i] = x0 + (x1 - x0) * t;
            ys[i] = EvalHillY(t);
        }

        return Rasterize(size, size, (u, v) =>
        {
            var minD = float.MaxValue;
            for (var i = 0; i < steps; i++)
            {
                var d = DistToSegment(u, v, xs[i], ys[i], xs[i + 1], ys[i + 1]);
                if (d < minD) minD = d;
            }
            var dWave = minD - 0.058f;
            var dBase = DistToSegment(u, v, x0, baseY, x1, baseY) - 0.032f;
            var stroke = SmoothCover(MathF.Min(dWave, dBase), aa);

            var fill = 0f;
            if (u >= x0 && u <= x1 && v <= baseY)
            {
                var t = (u - x0) / (x1 - x0);
                var hy = EvalHillY(t);
                var below = SmoothCover(hy - v, aa) * SmoothCover(v - baseY, aa);
                fill = below * 0.26f;
            }
            return MathF.Max(stroke, fill);
        });
    }

    private static byte[] RenderRectangle(int size)
    {
        const float x0 = 0.18f, y0 = 0.24f, x1 = 0.82f, y1 = 0.76f;
        const float lineHalf = 0.052f;
        const float dotR = 0.098f;
        var aa = 1.25f / size;

        return Rasterize(size, size, (u, v) =>
        {
            var dEdge = MathF.Min(
                MathF.Min(DistToSegment(u, v, x0, y0, x1, y0), DistToSegment(u, v, x1, y0, x1, y1)),
                MathF.Min(DistToSegment(u, v, x1, y1, x0, y1), DistToSegment(u, v, x0, y1, x0, y0))) - lineHalf;
            var dCorners = MathF.Min(
                MathF.Min(float.Hypot(u - x0, v - y0), float.Hypot(u - x1, v - y0)),
                MathF.Min(float.Hypot(u - x1, v - y1), float.Hypot(u - x0, v - y1))) - dotR;
            var stroke = SmoothCover(MathF.Min(dEdge, dCorners), aa);
            var fill = u >= x0 && u <= x1 && v >= y0 && v <= y1 ? 0.22f : 0f;
            return MathF.Max(stroke, fill);
        });
    }

    private static byte[] RenderPolygon(int size)
    {
        (float X, float Y)[] pts =
        [
            (0.50f, 0.14f),
            (0.84f, 0.38f),
            (0.72f, 0.82f),
            (0.24f, 0.80f),
            (0.16f, 0.42f),
        ];
        const float lineHalf = 0.050f;
        const float dotR = 0.090f;
        var aa = 1.25f / size;

        return Rasterize(size, size, (u, v) =>
        {
            var dEdge = float.MaxValue;
            var dVert = float.MaxValue;
            var inside = false;
            for (int i = 0, j = pts.Length - 1; i < pts.Length; j = i++)
            {
                var a = pts[i];
                var b = pts[(i + 1) % pts.Length];
                var d = DistToSegment(u, v, a.X, a.Y, b.X, b.Y);
                if (d < dEdge) dEdge = d;
                var dv = float.Hypot(u - a.X, v - a.Y);
                if (dv < dVert) dVert = dv;

                if (((pts[i].Y > v) != (pts[j].Y > v)) &&
                    (u < (pts[j].X - pts[i].X) * (v - pts[i].Y) / (pts[j].Y - pts[i].Y + 1e-6f) + pts[i].X))
                    inside = !inside;
            }
            var stroke = SmoothCover(MathF.Min(dEdge - lineHalf, dVert - dotR), aa);
            var fill = inside ? 0.22f : 0f;
            return MathF.Max(stroke, fill);
        });
    }

    private static float EvalHillY(float t)
    {
        if (t < 0.34f) return LerpCos(0.74f, 0.26f, t / 0.34f);
        if (t < 0.64f) return LerpCos(0.26f, 0.62f, (t - 0.34f) / 0.30f);
        if (t < 0.86f) return LerpCos(0.62f, 0.36f, (t - 0.64f) / 0.22f);
        return LerpCos(0.36f, 0.60f, (t - 0.86f) / 0.14f);
    }

    private static float LerpCos(float a, float b, float t)
    {
        var k = 0.5f - 0.5f * MathF.Cos(Math.Clamp(t, 0f, 1f) * MathF.PI);
        return a + (b - a) * k;
    }

    private static byte[] RenderMouse(int w, int h, MousePart highlight)
    {
        // Work in aspect-corrected coordinates centered on (0, 0), height in [-0.5, 0.5].
        var aspect = w / (float)h;
        var aa = 1.25f / h;
        const float halfW = 0.30f;
        const float halfH = 0.43f;
        const float cornerR = 0.26f;
        const float splitY = -0.04f; // horizontal line separating top buttons from lower palm

        return Rasterize(w, h, (u, v) =>
        {
            var x = (u - 0.5f) * aspect;
            var y = v - 0.5f;

            var sdBody = SdRoundedBox(x, y, halfW, halfH, cornerR);
            var insideBody = SmoothCover(sdBody, aa);
            if (insideBody <= 0f) return 0f;

            // Crisp outer border ring.
            var outline = SmoothCover(MathF.Abs(sdBody) - 0.040f, aa);

            // Horizontal divider & top vertical split inside body.
            var hDiv = SmoothCover(MathF.Abs(y - splitY) - 0.022f, aa) * SmoothCover(sdBody + 0.02f, aa);
            var vDiv = y < splitY
                ? SmoothCover(MathF.Abs(x) - 0.022f, aa) * SmoothCover(sdBody + 0.02f, aa)
                : 0f;

            // Subtle translucent body fill so the mouse silhouette reads cleanly on dark bars.
            var alpha = MathF.Max(insideBody * 0.15f, MathF.Max(outline, MathF.Max(hDiv, vDiv) * 0.88f));

            // Scroll wheel pill (hollow or filled depending on highlight).
            var sdWheel = SdRoundedBox(x, y + 0.21f, 0.052f, 0.105f, 0.045f);

            if (highlight == MousePart.Left)
            {
                var leftFill = SmoothCover(sdBody + 0.048f, aa)
                    * SmoothCover(x + 0.038f, aa)
                    * SmoothCover(y - (splitY - 0.036f), aa);
                // Carve slight separation around the wheel.
                leftFill *= 1f - SmoothCover(sdWheel - 0.032f, aa);
                alpha = MathF.Max(alpha, leftFill);
                alpha = MathF.Max(alpha, SmoothCover(MathF.Abs(sdWheel) - 0.022f, aa) * 0.85f);
            }
            else if (highlight == MousePart.Right)
            {
                var rightFill = SmoothCover(sdBody + 0.048f, aa)
                    * SmoothCover(-x + 0.038f, aa)
                    * SmoothCover(y - (splitY - 0.036f), aa);
                rightFill *= 1f - SmoothCover(sdWheel - 0.032f, aa);
                alpha = MathF.Max(alpha, rightFill);
                alpha = MathF.Max(alpha, SmoothCover(MathF.Abs(sdWheel) - 0.022f, aa) * 0.85f);
            }
            else if (highlight == MousePart.Wheel)
            {
                // Highlighted solid scroll wheel with a clear dark halo gap around it.
                var halo = SmoothCover(sdWheel - 0.035f, aa);
                alpha *= 1f - halo * 0.85f;
                var wheelFill = SmoothCover(sdWheel - 0.014f, aa);
                alpha = MathF.Max(alpha, wheelFill);
            }

            return Math.Clamp(alpha, 0f, 1f);
        });
    }

    private static byte[] Rasterize(int w, int h, Func<float, float, float> evalAlpha)
    {
        var rgba = new byte[w * h * 4];
        for (var py = 0; py < h; py++)
        {
            var v = (py + 0.5f) / h;
            for (var px = 0; px < w; px++)
            {
                var u = (px + 0.5f) / w;
                var a = Math.Clamp(evalAlpha(u, v), 0f, 1f);
                var o = (py * w + px) * 4;
                rgba[o] = 255;
                rgba[o + 1] = 255;
                rgba[o + 2] = 255;
                rgba[o + 3] = (byte)MathF.Round(a * 255f);
            }
        }
        return PngEncoder.EncodeRgba(w, h, rgba);
    }

    private static float SmoothCover(float signedDist, float aa)
    {
        if (signedDist <= -aa) return 1f;
        if (signedDist >= aa) return 0f;
        var t = (aa - signedDist) / (2f * aa);
        return t * t * (3f - 2f * t);
    }

    private static float DistToSegment(float px, float py, float ax, float ay, float bx, float by)
    {
        var dx = bx - ax;
        var dy = by - ay;
        var lenSq = dx * dx + dy * dy;
        if (lenSq <= 1e-8f) return MathF.Sqrt((px - ax) * (px - ax) + (py - ay) * (py - ay));
        var t = Math.Clamp(((px - ax) * dx + (py - ay) * dy) / lenSq, 0f, 1f);
        var cx = ax + t * dx;
        var cy = ay + t * dy;
        return MathF.Sqrt((px - cx) * (px - cx) + (py - cy) * (py - cy));
    }

    private static float SdRoundedBox(float px, float py, float halfW, float halfH, float r)
    {
        var qx = MathF.Abs(px) - (halfW - r);
        var qy = MathF.Abs(py) - (halfH - r);
        var outX = MathF.Max(qx, 0f);
        var outY = MathF.Max(qy, 0f);
        return MathF.Sqrt(outX * outX + outY * outY) + MathF.Min(MathF.Max(qx, qy), 0f) - r;
    }
}
