namespace CityPlanner;

/// <summary>
/// What one column of a plot gets built of: pad, wall parts, moat, stairs and posts. It only knows the ground it is told
/// about, so it needs no world.
/// </summary>
internal sealed class PlotColumn
{
    /// <summary>What goes in each cell: a material and, for terrain, how full it is. Material 0 is dug out.</summary>
    public readonly Dictionary<int, (byte Material, byte Fill)> Cells = new(32);

    /// <summary>The ground between these is taken away, but for <see cref="Cells"/>. Lo above Hi: none.</summary>
    public int CarveLo, CarveHi;

    /// <summary>Water between these, the last one left out, where the cells are dug out.</summary>
    public int WaterLo, WaterHi;

    /// <summary>Where a building of the player's would be in the way.</summary>
    public int CheckLo, CheckHi;

    private int _minY, _maxY, _deepest;
    private bool _hangs;
    private Func<int, bool> _solid = null!;

    /// <param name="solid">Whether a cell between <paramref name="minY"/> and <paramref name="maxY"/> has ground or a building in it now.</param>
    /// <param name="deepest">How far down the space under it gets filled.</param>
    /// <param name="hangs">A pond in a plot that isn't filled down to the ground.</param>
    public void Build(PlotColumnEntry col, PlotProfile p, int minY, int maxY, Func<int, bool> solid, int deepest = RoadGeometry.MaxEmbankmentCells, bool hangs = false)
    {
        Cells.Clear();
        CarveLo = WaterLo = CheckLo = int.MaxValue;
        CarveHi = WaterHi = CheckHi = int.MinValue;
        (_minY, _maxY, _solid, _deepest, _hangs) = (minY, maxY, solid, deepest, hangs);

        if (col.Part == PlotPart.Pond)
        {
            Pond(col, p);
            return;
        }
        if (col.Part == PlotPart.Laid && p.Layout is { } layout)
        {
            Laid(col, p, layout);
            return;
        }
        if (col.Part == PlotPart.Walk && p.Walk is { } walk)
        {
            Pad(col.PadY, p);
            Put(col.PadY, walk[Fill.Tiles]);
            Over(col, p);
            return;
        }
        if (col.InsidePlot && col.Part != PlotPart.Step) Pad(col.PadY, p);
        foreach (var box in p.PerimeterBoxes)
        {
            if (!PlotProfile.Owns(box, col.SignedEdgeDistCells, col.Shift) || (p.IsPond && box.IsFluidOrAir)) continue;
            if (box.IsFluidOrAir ? col.Part is PlotPart.Post or PlotPart.StepWall : col.Part == PlotPart.Step || (col.InGate && box.MaxY > 1)) continue;
            Part(col, p, box);
            // A pool on a slope is cut into the higher ground, all the way up.
            if (p.IsPond && p.CarvePadAbove && col.NaturalY > col.PadY) Clear(col.PadY + box.MaxY, col.NaturalY);
        }
        var overMoat = Lining(col, p);

        var y = (int)MathF.Floor(col.SurfaceY);
        var foundation = p.EffectiveFoundationMaterial;
        var crossing = foundation >= 128 ? foundation : p.EffectiveStepMaterial;
        switch (col.Part)
        {
            case PlotPart.Step when overMoat:
                Put(y, crossing);
                ClearAbove(y, p);
                break;
            case PlotPart.Step:
                Step(col.SurfaceY, p);
                break;
            case PlotPart.StepWall:
                var side = p.HighestPart is { } wall ? p.EffectivePerimeterMaterial(wall) : foundation;
                for (var at = y; at <= col.PartTop; at++) Put(at, side);
                FillDown(y - 1, side);
                if (p.CarvePadAbove) ClearAbove(col.PartTop, p);
                break;
            case PlotPart.Post when p.HighestPart is { } highest:
                var body = highest;
                foreach (var b in p.PerimeterBoxes)
                    if (b.Kind == RoadBoxKind.Wall && (body.Kind != RoadBoxKind.Wall || b.HeightCells > body.HeightCells)) body = b;
                for (var at = y; at < col.PartTop; at++) Put(at, p.EffectivePerimeterMaterial(body));
                Put(col.PartTop, p.EffectivePerimeterMaterial(highest));
                FillDown(y - 1, p.EffectivePerimeterMaterial(body));
                break;
            case PlotPart.None when col.InGate:
                ClearAbove(y, p);
                // Never lower than the ground, or the crossing would lie in the water.
                if (overMoat) Put(Math.Max(y, col.GroundY), crossing);
                break;
        }
        Over(col, p);
    }

    /// <summary>The bed goes up to the waterline, and the shore is above it.</summary>
    private void Pond(PlotColumnEntry col, PlotProfile p)
    {
        int top = col.PadY, level = col.GroundY;
        byte MaterialAt(int y) => y >= level ? p.EffectiveFoundationMaterial : p.EffectivePadMaterial;
        for (var y = col.PartTop; y <= top; y++)
        {
            // The part of the highest cell that is filled makes the slope smooth. On blocks it would leave holes.
            var fill = 255f;
            if (y == top && MaterialAt(y - 1) < 128)
                fill = col.AsItWas ? MathF.Max(64f, (col.SurfaceY - top) * 255f) : MathF.Max(136f, 136f + (col.SurfaceY - top) * 119f);
            Put(y, MaterialAt(y), (byte)Math.Min(255, (int)MathF.Round(fill)));
        }
        FillDown(col.PartTop - 1, p.EffectivePadMaterial);

        foreach (var box in p.PerimeterBoxes)
            if (!box.IsFluidOrAir && box.OwnsLateral(col.SignedEdgeDistCells))
                for (var y = top + box.MinY; y < top + box.MaxY; y++) Put(y, p.EffectivePerimeterMaterial(box));

        for (var y = top + 1; y < level; y++)
            if (!Cells.ContainsKey(y)) Set(y, 0, 0);
        if (top + 1 < level)
        {
            WaterLo = Math.Max(_minY, top + 1);
            WaterHi = Math.Min(_maxY + 1, level);
        }
        if (p.CarvePadAbove && col.NaturalY > top) Clear(top + 1, col.NaturalY);
    }

    /// <summary>What a layout has here: another block in the floor, something on it, or water in it.</summary>
    private void Laid(PlotColumnEntry col, PlotProfile p, InteriorLayout layout)
    {
        int pad = col.PadY, top = col.PartTop;
        byte Block(Fill fill) => layout[fill] is not 0 and var own ? own : p.EffectivePadMaterial;
        if (col.Lay is Fill.Water or Fill.Shore)
        {
            byte MaterialAt(int y) => Block(y >= col.Level ? Fill.Shore : Fill.PondBed);
            for (var y = col.Low; y <= top; y++)
            {
                // As in a pond: how full the highest cell is makes the slope smooth.
                var full = y < top || MaterialAt(y - 1) >= 128;
                Put(y, MaterialAt(y), full ? (byte)255 : (byte)Math.Clamp((int)MathF.Round(136f + (col.SurfaceY + 1 - top) * 119f), 136, 255));
            }
            if (p.FillPadToGround) FillDown(col.Low - 1, Block(Fill.PondBed));
            else
                for (var y = col.Low - 1; y >= PadBottom(pad, p) - p.FoundationCells; y--) Put(y, p.EffectiveFoundationMaterial);
            for (var y = top + 1; y <= pad || y < col.Level; y++) Set(y, 0, 0);
            if (col.IsLaidWater) (WaterLo, WaterHi) = (Math.Max(_minY, top + 1), Math.Min(_maxY + 1, col.Level));
            if (p.CarvePadAbove) Clear(pad + 1, pad + PlotGeometry.HeadroomCells(p));
            Over(col, p);
            return;
        }
        for (var y = col.Low; y < pad; y++) Put(y, p.EffectiveFoundationMaterial);
        Pad(pad, p);
        // A hedge grows out of the ground, and a gravestone stands on the floor.
        Put(pad, Block(col.Lay switch { Fill.Hedge => Fill.Soil, Fill.Stone => layout.Floor, _ => col.Lay }));
        for (var y = pad + 1; y <= top; y++) Put(y, Block(col.Lay));
        Over(col, p);
    }

    /// <summary>What stands over a column is of the layout or of the covered walk. For no fill it is the plot's own wall.</summary>
    public static byte MaterialOver(PlotColumnEntry col, PlotProfile p, Fill fill)
    {
        if (col.Part != PlotPart.Laid && fill != Fill.None) return p.EffectiveWalkMaterial(fill);
        var own = col.Part == PlotPart.Laid ? p.Layout?[fill] ?? 0 : p.WalkWall is { } wall ? p.EffectivePerimeterMaterial(wall) : (byte)0;
        return own != 0 ? own : p.EffectiveFoundationMaterial;
    }

    /// <summary>Posts, walls and roofs. Whatever ground is between them goes, however high they are.</summary>
    private void Over(PlotColumnEntry col, PlotProfile p)
    {
        if (col.Over is not { Length: > 0 } parts) return;
        foreach (var part in parts)
            for (var y = part.From; y <= part.To; y++) Put(col.PadY + y, MaterialOver(col, p, part.Fill));
        Clear(Math.Max(col.PadY, col.PartTop) + 1, col.PadY + parts[^1].To + 1);
    }

    private static int PadBottom(int top, PlotProfile p) => top - Math.Clamp(p.PadThicknessCells, 1, 4) + 1;

    private void Pad(int top, PlotProfile p)
    {
        var bottom = PadBottom(top, p);
        for (var y = bottom; y <= top; y++) Put(y, p.EffectivePadMaterial);
        var under = bottom - p.FoundationCells;
        for (var y = under; y < bottom; y++) Put(y, p.EffectiveFoundationMaterial);
        if (p.FillPadToGround) FillDown(under - 1, p.EffectiveFoundationMaterial);
        if (p.CarvePadAbove) Clear(top + 1, top + PlotGeometry.HeadroomCells(p));
    }

    private void Part(PlotColumnEntry col, PlotProfile p, CrossSectionBox box)
    {
        // A moat stays in the ground when the pad is raised or lowered.
        var from = box.IsFluidOrAir ? col.GroundY : col.PadY;
        int lo = from + box.MinY, hi = from + box.MaxY - 1;
        if (box.IsFluidOrAir)
        {
            for (var y = lo; y <= hi; y++) Set(y, 0, 0);
            if (box.Kind == RoadBoxKind.Water)
            {
                WaterLo = Math.Min(WaterLo, Math.Max(_minY, lo));
                WaterHi = Math.Max(WaterHi, Math.Min(_maxY, hi) + 1);
            }
        }
        else
        {
            var material = p.EffectivePerimeterMaterial(box);
            for (var y = lo; y <= hi; y++) Put(y, material);
            if (box.FillToGround) FillDown(lo - 1, material);
        }
        if (box.CarveAbove) Clear(hi + 1, hi + RoadGeometry.HeadroomCells);
    }

    /// <summary>The walls and bed of a moat. True where the column is over the water or those walls.</summary>
    private bool Lining(PlotColumnEntry col, PlotProfile p)
    {
        var over = false;
        foreach (var b in p.PerimeterBoxes)
        {
            if (b.Kind != RoadBoxKind.Water || p.IsPond) continue;
            var bed = col.GroundY + b.MinY - 1;
            var rim = Math.Max(col.GroundY + b.MaxY - 1, col.GroundY);
            var material = p.LiningMaterial(b);
            if (PlotProfile.Owns(b, col.SignedEdgeDistCells, col.Shift))
            {
                over = true;
                // A post stands on the bed.
                var top = col.Part is PlotPart.Post or PlotPart.StepWall ? Math.Max(bed, (int)MathF.Floor(col.SurfaceY) - 1) : bed;
                for (var y = bed; y <= top; y++) PutIfFree(y, material);
                FillDown(bed - 1, material);
            }
            else if (PlotProfile.IsLining(b, col.SignedEdgeDistCells, col.Shift))
            {
                over = true;
                for (var y = bed; y <= rim; y++) PutIfFree(y, material);
                FillDown(bed - 1, material);
                if (b.CarveAbove && col.SignedEdgeDistCells > b.MaxX) ClearAbove(rim, p);
            }
        }
        return over;
    }

    private void Step(float surface, PlotProfile p)
    {
        var y = (int)MathF.Floor(surface);
        var material = p.EffectiveStepMaterial;
        var slopes = p.Steps == GateSteps.Ramp && material < 128;
        Put(y, material, slopes ? (byte)Math.Clamp((int)MathF.Round(136f + (surface - y) * 119f), 136, 255) : (byte)255);
        if (slopes) Put(y - 1, material);
        FillDown(slopes ? y - 2 : y - 1, slopes ? material : p.EffectiveFoundationMaterial);
        ClearAbove(y, p);
    }

    private void Set(int y, byte material, byte fill)
    {
        CheckLo = Math.Min(CheckLo, y);
        CheckHi = Math.Max(CheckHi, y);
        if (y >= _minY && y <= _maxY) Cells[y] = (material, fill);
    }

    private void Put(int y, byte material, byte fill = 255)
    {
        if (material != 0) Set(y, material, material >= 128 ? (byte)0 : fill);
    }

    private void PutIfFree(int y, byte material)
    {
        if (!Cells.ContainsKey(y)) Put(y, material);
    }

    /// <summary>From here down to the ground.</summary>
    private void FillDown(int y, byte material)
    {
        if (_hangs) return;
        for (var end = Math.Max(_minY, y - _deepest + 1); y >= end; y--)
        {
            if (y > _maxY || Cells.ContainsKey(y)) continue;
            if (_solid(y)) break;
            Put(y, material);
        }
    }

    private void ClearAbove(int y, PlotProfile p) =>
        Clear(y + 1, y + PlotGeometry.HeadroomCells(p) + Math.Max(0, p.ElevationOffsetCells));

    private void Clear(int lo, int hi)
    {
        CarveLo = Math.Min(CarveLo, lo);
        CarveHi = Math.Max(CarveHi, hi);
        CheckHi = Math.Max(CheckHi, hi);
    }
}
