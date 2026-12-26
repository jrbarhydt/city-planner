namespace CityPlanner;

/// <summary>
/// Detects when a planned road segment (straight or quadratic Bezier) crosses planned canal water, existing map water,
/// or (optionally) a deep dry ravine, and splits the segment cleanly into linked <c>Road -&gt; Bridge -&gt; Road</c>
/// pieces using exact De Casteljau subdivision for curves.
/// </summary>
internal static class BridgeAutoSplit
{
    public readonly record struct SplitPiece(
        RoadPoint A,
        RoadPoint? Control,
        RoadPoint B,
        bool IsBridge);

    private readonly record struct SpanRange(float T0, float T1);

    /// <summary>
    /// Inspects segment <paramref name="a"/>-&gt;<paramref name="b"/> (with optional Bezier <paramref name="control"/>)
    /// and returns 1 piece (normal road) or multiple alternating Road/Bridge pieces when crossing water or ravines.
    /// </summary>
    /// <param name="surface">How high the road's ends are. The map shows the roof of a built one, but a road goes below it.</param>
    public static List<SplitPiece> Analyze(
        RoadPoint a,
        RoadPoint? control,
        RoadPoint b,
        DecodedMap map,
        Func<int, int, float?> surface,
        RoadGeometry.MultiFootprint plannedFootprint,
        bool autoBridgeEnabled,
        bool bridgeRavines,
        float ravineDepthMetres,
        int roadHalfWidthCells = 3)
    {
        if (!autoBridgeEnabled)
            return [new SplitPiece(a, control, b, IsBridge: false)];

        float approxLenCells;
        if (control is { } c)
        {
            approxLenCells =
                MathF.Sqrt((c.CellX - a.CellX) * (c.CellX - a.CellX) + (c.CellZ - a.CellZ) * (c.CellZ - a.CellZ)) +
                MathF.Sqrt((b.CellX - c.CellX) * (b.CellX - c.CellX) + (b.CellZ - c.CellZ) * (b.CellZ - c.CellZ));
        }
        else
        {
            approxLenCells = MathF.Sqrt((b.CellX - a.CellX) * (b.CellX - a.CellX) + (b.CellZ - a.CellZ) * (b.CellZ - a.CellZ));
        }

        if (approxLenCells < 2.5f)
            return [new SplitPiece(a, control, b, IsBridge: false)];

        var samples = Math.Clamp((int)MathF.Ceiling(approxLenCells * 2f), 12, 320);
        var yA = surface(a.CellX, a.CellZ);
        var yB = surface(b.CellX, b.CellZ);
        var ravineThresholdCells = MathF.Max(2f, ravineDepthMetres * 2f);
        var checkHalf = Math.Clamp(roadHalfWidthCells, 1, 10);

        var needsWater = new bool[samples + 1];
        var needsRavine = new bool[samples + 1];
        var sampleBuilding = new bool[samples + 1];
        var anyBridge = false;
        var ox = map.Snapshot.OriginCellX;
        var oz = map.Snapshot.OriginCellZ;
        var w = map.Width;
        var d = map.Depth;

        for (var i = 0; i <= samples; i++)
        {
            var t = i / (float)samples;
            var (fx, fz) = EvalPoint(a, control, b, t);
            var (tx, tz) = EvalTangent(a, control, b, t);
            var tLen = MathF.Sqrt(tx * tx + tz * tz);
            float rx = 0f, rz = 0f;
            if (tLen > 1e-4f) { rx = tz / tLen; rz = -tx / tLen; }

            var cx = (int)MathF.Round(fx);
            var cz = (int)MathF.Round(fz);
            var lx = cx - ox;
            var lz = cz - oz;
            if (lx >= 0 && lz >= 0 && lx < w && lz < d)
                sampleBuilding[i] = map.Flags[lz * w + lx].HasFlag(TopoFlags.Building);

            // Check across the crossing road's full lateral width so wide boulevards on angled crossings
            // always start the bridge before ANY part of the roadway reaches the canal water or quay lip!
            var hitWater = IsWaterOrCanalAt(cx, cz, map, ox, oz, w, d, plannedFootprint);
            if (!hitWater && tLen > 1e-4f)
            {
                for (var lat = 2; lat <= checkHalf && !hitWater; lat += 2)
                {
                    if (IsWaterOrCanalAt((int)MathF.Round(fx + rx * lat), (int)MathF.Round(fz + rz * lat), map, ox, oz, w, d, plannedFootprint) ||
                        IsWaterOrCanalAt((int)MathF.Round(fx - rx * lat), (int)MathF.Round(fz - rz * lat), map, ox, oz, w, d, plannedFootprint))
                        hitWater = true;
                }
                if (!hitWater && checkHalf > 1)
                {
                    if (IsWaterOrCanalAt((int)MathF.Round(fx + rx * checkHalf), (int)MathF.Round(fz + rz * checkHalf), map, ox, oz, w, d, plannedFootprint) ||
                        IsWaterOrCanalAt((int)MathF.Round(fx - rx * checkHalf), (int)MathF.Round(fz - rz * checkHalf), map, ox, oz, w, d, plannedFootprint))
                        hitWater = true;
                }
            }

            if (hitWater)
            {
                needsWater[i] = true;
                anyBridge = true;
            }
            else if (bridgeRavines && yA.HasValue && yB.HasValue && t > 0.04f && t < 0.96f)
            {
                var gradedY = yA.Value + (yB.Value - yA.Value) * t;
                if (map.SampleWorldSurfaceCellY(cx, cz) is { } groundY && (gradedY - groundY) >= ravineThresholdCells)
                {
                    needsRavine[i] = true;
                    anyBridge = true;
                }
            }
        }

        if (!anyBridge)
            return [new SplitPiece(a, control, b, IsBridge: false)];

        // Filter out tiny isolated dry-ravine blips (< 3 cells = 1.5 m wide, such as a roof stairwell/hatch)
        // so they never spawn spurious bridges or pull a nearby bridge deep inside a building roof.
        var minRavineSamples = Math.Max(2, (int)MathF.Ceiling(3.0f / approxLenCells * samples));
        var needsBridge = new bool[samples + 1];
        anyBridge = false;
        for (var i = 0; i <= samples; i++)
        {
            if (needsWater[i])
            {
                needsBridge[i] = true;
                anyBridge = true;
            }
        }
        var ri = 0;
        while (ri <= samples)
        {
            if (!needsRavine[ri]) { ri++; continue; }
            var rStart = ri;
            while (ri <= samples && needsRavine[ri]) ri++;
            var rLen = ri - rStart;
            if (rLen >= minRavineSamples)
            {
                for (var k = rStart; k < ri; k++) needsBridge[k] = true;
                anyBridge = true;
            }
        }

        if (!anyBridge)
            return [new SplitPiece(a, control, b, IsBridge: false)];

        // Pad each bridge span slightly onto dry banks/promenades (2.5 cells = 1.25 m) so abutments seat solidly,
        // but stop right at the outer rim (~0.8 cells) when meeting a building roof/wall so bridges never cut through houses.
        var bankPadT = MathF.Min(0.22f, 2.5f / approxLenCells);
        var buildingPadT = MathF.Min(bankPadT, 0.8f / approxLenCells);
        var mergeGapT = MathF.Min(0.18f, 4.5f / approxLenCells);
        var rawSpans = new List<SpanRange>();
        var idx = 0;
        while (idx <= samples)
        {
            if (!needsBridge[idx]) { idx++; continue; }
            var start = idx;
            while (idx <= samples && needsBridge[idx]) idx++;
            var end = idx - 1;

            var hitsBuildingAtStart = (start > 0 && sampleBuilding[start - 1]) || (start > 1 && sampleBuilding[start - 2]);
            var hitsBuildingAtEnd = (end + 1 <= samples && sampleBuilding[end + 1]) || (end + 2 <= samples && sampleBuilding[end + 2]);
            var padLeft = hitsBuildingAtStart ? buildingPadT : bankPadT;
            var padRight = hitsBuildingAtEnd ? buildingPadT : bankPadT;

            var t0 = Math.Clamp(start / (float)samples - padLeft, 0f, 1f);
            var t1 = Math.Clamp(end / (float)samples + padRight, 0f, 1f);
            if (rawSpans.Count > 0 && t0 - rawSpans[^1].T1 <= mergeGapT)
                rawSpans[^1] = new SpanRange(rawSpans[^1].T0, MathF.Max(rawSpans[^1].T1, t1));
            else
                rawSpans.Add(new SpanRange(t0, t1));
        }

        // Snap tiny approach stubs (< 2.5 cells) straight to segment endpoints so we never create microscopic stub roads.
        var minStubT = 2.5f / approxLenCells;
        for (var i = 0; i < rawSpans.Count; i++)
        {
            var sp = rawSpans[i];
            var t0 = sp.T0 <= minStubT ? 0f : sp.T0;
            var t1 = sp.T1 >= 1f - minStubT ? 1f : sp.T1;
            rawSpans[i] = new SpanRange(t0, t1);
        }

        // Emit alternating Road / Bridge sub-pieces using exact De Casteljau subdivision for Bezier curves.
        var result = new List<SplitPiece>(rawSpans.Count * 2 + 1);
        var cursorT = 0f;
        var lastPoint = a;

        for (var i = 0; i < rawSpans.Count; i++)
        {
            var sp = rawSpans[i];
            if (sp.T0 > cursorT + 1e-4f)
            {
                var (subA, subCtrl, subB) = Subdivide(a, control, b, cursorT, sp.T0, lastPoint, snapEnd: null);
                if (subA != subB)
                {
                    result.Add(new SplitPiece(subA, subCtrl, subB, IsBridge: false));
                    lastPoint = subB;
                }
            }

            var isFinalEnd = sp.T1 >= 1f - 1e-4f;
            var (brA, brCtrl, brB) = Subdivide(a, control, b, sp.T0, sp.T1, lastPoint, snapEnd: isFinalEnd ? b : null);
            if (brA != brB)
            {
                result.Add(new SplitPiece(brA, brCtrl, brB, IsBridge: true));
                lastPoint = brB;
            }
            cursorT = sp.T1;
        }

        if (cursorT < 1f - 1e-4f)
        {
            var (tailA, tailCtrl, tailB) = Subdivide(a, control, b, cursorT, 1f, lastPoint, snapEnd: b);
            if (tailA != tailB)
                result.Add(new SplitPiece(tailA, tailCtrl, tailB, IsBridge: false));
        }

        return result.Count > 0 ? result : [new SplitPiece(a, control, b, IsBridge: false)];
    }

    private static bool IsWaterOrCanalAt(
        int cx, int cz, DecodedMap map, int ox, int oz, int w, int d,
        RoadGeometry.MultiFootprint plannedFootprint)
    {
        if (plannedFootprint.Columns is { Count: > 0 } cols && cols.TryGetValue((cx, cz), out var mc))
        {
            if (mc.Primary.Zone == RoadZone.Water || mc.Underpass is { Zone: RoadZone.Water })
                return true;
        }

        var lx = cx - ox;
        var lz = cz - oz;
        if (lx >= 0 && lz >= 0 && lx < w && lz < d && map.Flags[lz * w + lx].HasFlag(TopoFlags.Water))
            return true;

        return false;
    }

    private static (float X, float Z) EvalPoint(RoadPoint a, RoadPoint? control, RoadPoint b, float t)
    {
        if (control is { } c)
            return RoadGeometry.EvalQuad(a, c, b, t);
        return (a.CellX + (b.CellX - a.CellX) * t, a.CellZ + (b.CellZ - a.CellZ) * t);
    }

    private static (float X, float Z) EvalTangent(RoadPoint a, RoadPoint? control, RoadPoint b, float t)
    {
        if (control is { } c)
        {
            var u = 1f - t;
            return (
                2f * u * (c.CellX - a.CellX) + 2f * t * (b.CellX - c.CellX),
                2f * u * (c.CellZ - a.CellZ) + 2f * t * (b.CellZ - c.CellZ));
        }
        return (b.CellX - a.CellX, b.CellZ - a.CellZ);
    }

    /// <summary>Exact sub-segment extraction for straight lines or quadratic Bezier curves on [t0, t1].</summary>
    private static (RoadPoint A, RoadPoint? Control, RoadPoint B) Subdivide(
        RoadPoint a, RoadPoint? control, RoadPoint b, float t0, float t1, RoadPoint startExact, RoadPoint? snapEnd)
    {
        var (bx, bz) = EvalPoint(a, control, b, t1);
        var endPt = snapEnd ?? new RoadPoint((int)MathF.Round(bx), (int)MathF.Round(bz));

        if (control is not { } c)
            return (startExact, null, endPt);

        // Quadratic Bezier blossom B(t0, t1) gives the exact control point for the sub-curve [t0, t1]:
        // C_sub = (1-t0)(1-t1)*P0 + ((1-t0)*t1 + t0*(1-t1))*P1 + t0*t1*P2.
        var u0 = 1f - t0;
        var u1 = 1f - t1;
        var w0 = u0 * u1;
        var w1 = u0 * t1 + t0 * u1;
        var w2 = t0 * t1;
        var cx = w0 * a.CellX + w1 * c.CellX + w2 * b.CellX;
        var cz = w0 * a.CellZ + w1 * c.CellZ + w2 * b.CellZ;
        var subCtrl = new RoadPoint((int)MathF.Round(cx), (int)MathF.Round(cz));

        // If sub-control is practically collinear with endpoints on a very short span, keep straight.
        var midX = (startExact.CellX + endPt.CellX) * 0.5f;
        var midZ = (startExact.CellZ + endPt.CellZ) * 0.5f;
        if (MathF.Abs(subCtrl.CellX - midX) <= 0.6f && MathF.Abs(subCtrl.CellZ - midZ) <= 0.6f)
            return (startExact, null, endPt);

        return (startExact, subCtrl, endPt);
    }
}
