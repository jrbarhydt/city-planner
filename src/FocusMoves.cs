using Kiln;

namespace CityPlanner;

/// <summary>The button focus, for a controller and the arrow keys. Kiln's own would go to whatever is nearest, also in another
/// panel; here the page says which controls it may go to, and an option's row is one stop, whose value left and right
/// change.</summary>
internal sealed partial class GameLook
{
    /// <summary>A control that the focus can be on, where it was drawn last.</summary>
    /// <param name="Adjusts">Left and right change its value.</param>
    /// <param name="Area">The scrolling part it is in, or -1.</param>
    /// <param name="Group">The panel it was drawn in.</param>
    public readonly record struct Spot(string Id, float X, float Y, float W, float H, bool Enabled, bool Adjusts, int Area, int Group);

    private readonly record struct ScrollArea(string Id, float Y, float H)
    {
        public bool Shows(Spot s) => s.Y + s.H > Y + 4 && s.Y < Y + H - 4;
    }

    private readonly List<Spot> _spots = [];
    private readonly List<ScrollArea> _areas = [];
    private int _area = -1;
    private string _row = "";        // the option's row that is being drawn
    private string[] _wanted = [];   // where the focus shall go: the first one of these that is on the page
    private int _wantedFrames;
    private Spot? _last;             // the control with the focus, as it was drawn last
    private float _column;           // up and down keep to this place across
    private string _press = "";
    private int _nudge;
    private bool _follow;            // scroll to the focus
    private string _scrollArea = "";
    private float _scrollBy;
    private float? _center;          // scroll so that this is in the middle
    private long _arrivedAt;
    private string _tip = "";

    /// <summary>The panel that is being drawn: what is drawn now belongs to it.</summary>
    public int Group { get; set; }

    /// <summary>The panel of the control with the focus, -1 without one.</summary>
    public int FocusGroup => ShowFocus && At.Length > 0 && _last is { } at ? at.Group : -1;

    /// <summary>The control with the focus. Empty: none yet.</summary>
    public string At { get; private set; } = "";

    /// <summary>The same, but only while the focus shows.</summary>
    public string FocusAt => ShowFocus ? At : "";

    /// <summary>The focus is on its way to a control.</summary>
    public bool FocusWanted => _wanted.Length > 0;

    private Spot? Find(string id)
    {
        if (id.Length == 0) return null;
        foreach (var s in _spots)
            if (s.Id == id) return s;
        return null;
    }

    private void Go(Spot to, bool keepColumn = false)
    {
        if (to.Id != At) _arrivedAt = Environment.TickCount64;
        At = to.Id;
        _last = to;
        if (!keepColumn) _column = to.X + to.W / 2;
        _follow = true;
        _wanted = [];
    }

    /// <summary>Moves the focus to a control, or to the next one named here when that one isn't on the page.</summary>
    public void WantFocus(params string[] ids)
    {
        _wanted = ids.Where(id => id.Length > 0).ToArray();
        _wantedFrames = 0;
        At = "";
        _last = null;
    }

    /// <summary>Before <see cref="Begin"/>, with what the last frame has drawn: takes the focus where it was asked for, and
    /// off a control that has gone.</summary>
    /// <param name="here">Which controls it may be on.</param>
    public void SettleFocus(Func<Spot, bool> here)
    {
        if (_wanted.Length > 0)
        {
            foreach (var id in _wanted)
            {
                if (Find(id) is not { } to || !here(to)) continue;
                Go(to);
                return;
            }
            // What was asked for may only show in the next frame.
            if (++_wantedFrames < 3) return;
            _wanted = [];
        }
        if (Find(At) is { } same && here(same))
        {
            _last = same;
            return;
        }
        // The nearest one to where it was, or the first one.
        Spot? best = null;
        var least = float.MaxValue;
        foreach (var s in _spots)
        {
            if (!s.Enabled || !here(s)) continue;
            var far = _last is { } was ? Math.Abs(s.X + s.W / 2 - was.X - was.W / 2) + Math.Abs(s.Y + s.H / 2 - was.Y - was.H / 2) * 2 : s.Y * 4 + s.X;
            if (far >= least) continue;
            least = far;
            best = s;
        }
        if (best is { } next) Go(next);
        else At = "";
    }

    /// <summary>One step with the D-pad, the stick or an arrow key; down is +1. On an option's row left and right change it.</summary>
    public void MoveFocus(int dx, int dy, Func<Spot, bool> here)
    {
        if (Find(At) is not { } at) return;
        if (at.Area >= 0 && !_areas[at.Area].Shows(at))
        {
            // It was scrolled away: on from what can be seen.
            Spot? seen = null;
            foreach (var s in _spots)
                if (s.Area == at.Area && s.Enabled && here(s) && _areas[s.Area].Shows(s) && (seen is null || at.Y > s.Y)) seen = s;
            if (seen is { } go)
            {
                Go(go);
                return;
            }
        }
        if (dy == 0 && at.Adjusts)
        {
            _nudge = dx;
            return;
        }
        // First inside the list it is in, then beyond its edge.
        if (at.Area >= 0 && Beside(at, at.Y, at.Y + at.H, dx, dy, s => s.Area == at.Area && here(s)) is { } inList)
        {
            Go(inList, keepColumn: dx == 0);
            return;
        }
        var (top, bottom) = at.Area >= 0 ? (_areas[at.Area].Y, _areas[at.Area].Y + _areas[at.Area].H) : (at.Y, at.Y + at.H);
        if (Beside(at, top, bottom, dx, dy, s => (s.Area < 0 || (s.Area != at.Area && _areas[s.Area].Shows(s))) && here(s)) is { } next)
            Go(next, keepColumn: dx == 0);
    }

    private Spot? Beside(Spot at, float top, float bottom, int dx, int dy, Func<Spot, bool> may)
    {
        const float over = 5; // how far two neighbours may overlap
        Spot? best = null;
        var least = float.MaxValue;
        if (dy != 0)
        {
            // The nearest row, and in it what is nearest to the column.
            float Gap(Spot s) => dy > 0 ? s.Y - bottom : top - s.Y - s.H;
            Spot? row = null;
            foreach (var s in _spots)
                if (s.Enabled && s.Id != at.Id && may(s) && Gap(s) >= -over && (row is not { } r || Gap(s) < Gap(r))) row = s;
            if (row is not { } nearest) return null;
            foreach (var s in _spots)
            {
                if (!s.Enabled || s.Id == at.Id || !may(s) || Gap(s) < -over) continue;
                if (s.Y >= nearest.Y + nearest.H * 0.6f || s.Y + s.H <= nearest.Y + nearest.H * 0.4f) continue;
                var far = Math.Max(0, Math.Max(s.X - _column, _column - s.X - s.W)) * 10 + Math.Abs(s.X + s.W / 2 - _column);
                if (far >= least) continue;
                least = far;
                best = s;
            }
            return best;
        }
        foreach (var s in _spots)
        {
            if (!s.Enabled || s.Id == at.Id || !may(s) || s.Y >= at.Y + at.H || s.Y + s.H <= at.Y) continue;
            var gap = dx > 0 ? s.X - at.X - at.W : at.X - s.X - s.W;
            if (gap < -over) continue;
            var far = gap * 4 + Math.Abs(s.Y + s.H / 2 - at.Y - at.H / 2);
            if (far >= least) continue;
            least = far;
            best = s;
        }
        return best;
    }

    /// <summary>Presses the control with the focus in the frame that is drawn next.</summary>
    public void Press() => _press = At;

    /// <summary>Scrolls the list with the focus, or else the first list that is there.</summary>
    public void ScrollFocused(float by, Func<Spot, bool> here)
    {
        var area = Find(At) is { Area: >= 0 } at ? at.Area : _spots.FindIndex(s => s.Area >= 0 && here(s)) is var i and >= 0 ? _spots[i].Area : -1;
        if (area < 0) return;
        _scrollArea = _areas[area].Id;
        _scrollBy = by;
    }

    private bool TakePress(string id)
    {
        if (_press.Length == 0 || _press != id) return false;
        _press = "";
        return true;
    }

    /// <summary>-1 or 1 when left or right was pressed on this row.</summary>
    private int TakeNudge(string id)
    {
        if (_nudge == 0 || At != id) return 0;
        var by = _nudge;
        _nudge = 0;
        return by;
    }

    private void AddSpot(string id, float x, float y, float w, float h, bool enabled, bool adjusts) =>
        _spots.Add(new Spot(id, x, y, w, h, enabled, adjusts, _area, Group));

    private void BeginFocus()
    {
        _spots.Clear();
        _areas.Clear();
        _area = -1;
        _row = "";
        _tip = "";
    }

    /// <summary>After everything was drawn: what nothing took is over.</summary>
    public void EndFocus()
    {
        _press = "";
        _nudge = 0;
        _scrollArea = "";
        _scrollBy = 0;
        _follow = false;
    }

    /// <summary>In a scrolling part: puts this in its middle.</summary>
    public void ScrollTo(float y, float h) => _center = y + h / 2;

    /// <summary>Scrolls the part that ends here to the focus, if that has just moved.</summary>
    private void ScrollToFocus()
    {
        var area = _areas[_area];
        var c = _ui.Cursor;
        var by = 0f;
        if (_center is { } middle)
        {
            by = middle - area.Y - area.H / 2;
            _center = null;
        }
        else if (_follow && ShowFocus && Find(At) is { } at && at.Area == _area)
        {
            // With some room around it, so that what comes next shows too.
            var room = Math.Min(48, Math.Max(0, (area.H - at.H) / 2));
            if (at.Y < area.Y + room) by = at.Y - area.Y - room;
            else if (at.Y + at.H > area.Y + area.H - room) by = at.Y + at.H - area.Y - area.H + room;
        }
        else if (_scrollArea == area.Id)
        {
            by = _scrollBy;
        }
        if (MathF.Abs(by) < 0.5f) return;
        // The call puts the cursor's place in the middle of the part.
        _ui.SetCursor(0, Math.Max(0, c.ScrollY + by * K) + c.WindowHeight / 2);
        _ui.Spacing();
        _ui.ScrollHere(0.5f);
    }

    /// <summary>What the control with the focus is for, once the focus has stayed on it for a moment.</summary>
    public void DrawFocusTip(float width, float height)
    {
        if (!Pad || !ShowFocus || _tip.Length == 0 || Find(At) is not { } at || Environment.TickCount64 - _arrivedAt < 450) return;
        float w = Math.Min(340, Measure(_tip, 17) + 1), h = WrappedHeight(_tip, w + 1, 17);
        var x = Math.Clamp(at.X + at.W / 2 - w / 2 - 12, 8, width - w - 32);
        var y = at.Y + at.H + 10;
        if (y + h + 18 > height) y = at.Y - h - 28;
        // A part of its own, or the lists would lie over it.
        Place(Px(x), Px(y));
        _ui.BeginChild("Tip", Px(w + 24), Px(h + 18), UiChildFlags.None, UiWindowFlags.NoScrollbar | UiWindowFlags.NoScrollWithMouse);
        Note(x, y, w + 24, h + 18);
        Wrapped(_tip, x + 12, y + 8, w + 1, 17, Ink);
        _ui.EndChild();
    }
}
