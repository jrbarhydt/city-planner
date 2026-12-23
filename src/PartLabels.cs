using Kiln;

namespace CityPlanner;

/// <summary>The names of the parts in the cross-section: on the part where it can be seen, or beside it with a pointer.</summary>
internal sealed partial class PlannerMode
{
    private readonly record struct Area(float X0, float Y0, float X1, float Y1)
    {
        public bool Meets(Area o) => X0 < o.X1 && X1 > o.X0 && Y0 < o.Y1 && Y1 > o.Y0;
    }

    private readonly List<Area> _taken = []; // what no name may lie on: the person, the numbers, names that are there already
    private readonly List<Area> _boxAreas = []; // where each box of the picture is
    private readonly HashSet<int> _named = [];

    private void DrawPartNames(Draft d, Area view, Func<float, float> toX, Func<float, float> toY)
    {
        _boxAreas.Clear();
        _named.Clear();
        foreach (var b in _editBoxes)
            _boxAreas.Add(new(Math.Max(view.X0, toX(b.X0)), Math.Max(view.Y0, toY(b.Y1)), Math.Min(view.X1, toX(b.X1)), Math.Min(view.Y1, toY(b.Y0))));
        for (var i = 0; i < _editBoxes.Count; i++)
            if (HasName(_editBoxes[i]) && NameOnPart(i)) _named.Add(_editBoxes[i].Part);
        for (var i = 0; i < _editBoxes.Count; i++)
            if (HasName(_editBoxes[i]) && _named.Add(_editBoxes[i].Part)) NameBeside(PartName(d, _editBoxes[i].Part), _editBoxes[i].Part, view);
    }

    private static bool HasName(CutBox b) => b.Part != PartNone && b.Look is not (CutLook.Support or CutLook.Post or CutLook.Lining);

    /// <summary>Draws the material and the name on a box. False when the name doesn't fit where the box can be seen.</summary>
    private bool NameOnPart(int box)
    {
        var g = _g;
        var b = _editBoxes[box];
        var at = _boxAreas[box];
        float w = at.X1 - at.X0, h = at.Y1 - at.Y0;
        if (w < 16 || h < 16) return false;
        var icon = b.Material == 0 ? 0 : Math.Min(b.Part == PartSteps ? 22 : 32, Math.Min(h - 6, w - 6));
        if (icon < 11) icon = 0;
        var item = icon > 0 ? FindMaterialItemId(b.Material) : 0;
        if (h >= 22 && b.Part != PartSteps)
        {
            var text = g.Measure(b.Name, 16.5f, bold: true);
            var wide = text + (icon > 0 ? icon + 6 : 0);
            if (FreeSpot(box, wide + 14, Math.Max(20, icon)) is { } spot)
            {
                if (icon > 0) g.ItemIcon(item, spot.X - wide / 2 + icon / 2, spot.Y, icon);
                Label(b.Name, spot.X + wide / 2 - text, spot.Y, 16.5f, GameLook.Ink, bold: true);
                return true;
            }
            if (icon > 0 && FreeSpot(box, text + 12, 20) is { } bare)
            {
                Label(b.Name, bare.X, bare.Y, 16.5f, GameLook.Ink, bold: true, align: 0.5f);
                return true;
            }
        }
        foreach (var size in (ReadOnlySpan<float>)[icon, 20, 14])
        {
            if (size == 0 || size > icon || FreeSpot(box, size + 2, size + 2) is not { } spot) continue;
            g.ItemIcon(item, spot.X, spot.Y, size);
            break;
        }
        return false;
    }

    /// <summary>The middle of a free place of this size on a box, as near to the box's own middle as there is.</summary>
    private (float X, float Y)? FreeSpot(int box, float w, float h)
    {
        var at = _boxAreas[box];
        float cx = (at.X0 + at.X1) / 2, cy = (at.Y0 + at.Y1) / 2;
        (float X, float Y)? best = null;
        var bestFar = float.MaxValue;

        // Places are tried in the middle and right beside whatever is in the way, which is where the nearest free one is.
        void Try(float x, float y)
        {
            var far = Math.Abs(x - cx) + Math.Abs(y - cy) * 1.5f;
            var spot = new Area(x - w / 2, y - h / 2, x + w / 2, y + h / 2);
            if (far >= bestFar || spot.X0 < at.X0 || spot.X1 > at.X1 || spot.Y0 < at.Y0 || spot.Y1 > at.Y1 || !IsFree(spot, box)) return;
            best = (x, y);
            bestFar = far;
        }

        Try(cx, cy);
        if (best is not null) return best;
        for (var i = 0; i < _boxAreas.Count + _taken.Count; i++)
        {
            if (i < _boxAreas.Count && !Covers(i, box)) continue;
            var o = i < _boxAreas.Count ? _boxAreas[i] : _taken[i - _boxAreas.Count];
            if (!o.Meets(at)) continue;
            foreach (var x in (ReadOnlySpan<float>)[cx, o.X0 - w / 2, o.X1 + w / 2])
            {
                Try(x, cy);
                Try(x, o.Y0 - h / 2);
                Try(x, o.Y1 + h / 2);
            }
        }
        return best;
    }

    private bool Covers(int other, int box) => other > box && _editBoxes[other].Look is not (CutLook.Support or CutLook.Post);

    /// <param name="onBox">A place on this box, so only what lies over that one is in the way. -1: a place beside all of them.</param>
    private bool IsFree(Area spot, int onBox, bool line = false)
    {
        foreach (var o in _taken)
            if (o.Meets(spot)) return false;
        for (var i = onBox + 1; i < _boxAreas.Count; i++)
            if ((onBox < 0 ? _editBoxes[i].Look is not CutLook.Support && !(line && _editBoxes[i].Look == CutLook.Post) : Covers(i, onBox)) && _boxAreas[i].Meets(spot)) return false;
        return true;
    }

    /// <summary>The name in the nearest free place outside the picture's parts, with a straight line to its own.</summary>
    private void NameBeside(string name, int part, Area view)
    {
        const float h = 24, gap = 3;
        var g = _g;
        var w = g.Measure(name, 15.5f) + 16;
        foreach (var far in (ReadOnlySpan<float>)[16, 30, 46, 64, 86, 112, 142])
        for (var way = 0; way < 4; way++) // up, right, left, down
        for (var i = _editBoxes.Count - 1; i >= 0; i--)
        {
            if (_editBoxes[i].Part != part || !HasName(_editBoxes[i])) continue;
            var at = _boxAreas[i];
            if (at.X1 - at.X0 < 2 || at.Y1 - at.Y0 < 2) continue;
            foreach (var along in (ReadOnlySpan<float>)[0.5f, 0.2f, 0.8f])
            foreach (var slide in (ReadOnlySpan<float>)[0, 0.36f, -0.36f])
            {
                float px = at.X0 + (at.X1 - at.X0) * along, py = at.Y0 + (at.Y1 - at.Y0) * along;
                if (way == 0) py = at.Y0;
                else if (way == 1) px = at.X1;
                else if (way == 2) px = at.X0;
                else py = at.Y1;
                var (tx, ty) = way switch
                {
                    0 => (px + slide * w, py - far - h / 2),
                    1 => (px + far + w / 2, py + slide * h),
                    2 => (px - far - w / 2, py + slide * h),
                    _ => (px + slide * w, py + far + h / 2),
                };
                var tag = new Area(tx - w / 2, ty - h / 2, tx + w / 2, ty + h / 2);
                if (tag.X0 < view.X0 + 4 || tag.X1 > view.X1 - 4 || tag.Y0 < view.Y0 + 4 || tag.Y1 > view.Y1 - 4) continue;
                if (!IsFree(new(tag.X0 - gap, tag.Y0 - gap, tag.X1 + gap, tag.Y1 + gap), -1)) continue;
                var line = way switch
                {
                    0 => new Area(px - 0.8f, tag.Y1, px + 0.8f, py),
                    1 => new Area(px, py - 0.8f, tag.X0, py + 0.8f),
                    2 => new Area(tag.X1, py - 0.8f, px, py + 0.8f),
                    _ => new Area(px - 0.8f, py, px + 0.8f, tag.Y0),
                };
                // The end of the line has to be on a piece of the part that can be seen.
                var (ex, ey) = way switch { 0 => (px, py + 3), 1 => (px - 3, py), 2 => (px + 3, py), _ => (px, py - 3) };
                if (!IsFree(line, -1, line: true) || !IsFree(new(ex - 1, ey - 1, ex + 1, ey + 1), i)) continue;
                g.Rect(line.X0, line.Y0, line.X1 - line.X0, line.Y1 - line.Y0, GameLook.Ink.WithAlpha(190));
                g.Rect(ex - 2.5f, ey - 2.5f, 5, 5, GameLook.Ink);
                g.Box(tag.X0, tag.Y0, w, h, GameLook.Page.WithAlpha(235), _editBoxes[i].Color);
                g.Text(name, tx, ty - 1, 15.5f, GameLook.Ink, align: 0.5f);
                _taken.Add(tag);
                _taken.Add(line);
                return;
            }
        }
    }
}
