using System.Globalization;
using System.Numerics;
using Kiln;

namespace CityPlanner;

/// <summary>The Terrain tool's Slope and Area: they are laid between points that are placed on the map. Also the ground cut through
/// at the pointer, and heights and sizes that are typed.</summary>
internal sealed partial class PlannerMode
{
    private const int MostCorners = 32;
    private static readonly float[] BankSizes = [0, 1, 2, 3, 4, 6, 8, 10, 12, 16, 20]; // metres

    private readonly List<Vector2> _spots = []; // the points placed so far, in world cells with fractions
    private bool _spotHeld;        // the button that placed the first one is still down
    private bool _spotByPad;
    private Vector2 _spotPressed;  // where on the screen that was
    private (TerrainPlan? Plan, TerrainShape Shape, int Points, Vector2 To, bool Closes) _laid; // the shape that shows now
    private long _laidAt;

    /// <summary>The tool in hand places points. The others are brushes.</summary>
    private bool PlacesPoints => Brush is TerrainTool.Slope or TerrainTool.Area;

    private bool IsPlacing => _spots.Count > 0;

    private bool DrawsPolygon(PlannerClientConfig s) => Brush == TerrainTool.Area && s.TerrainPolygon;

    private bool Balances(PlannerClientConfig s) => Brush == TerrainTool.Area && s.TerrainBalanced;

    private TerrainShape ShapeNow(PlannerClientConfig s) => Brush == TerrainTool.Slope
        ? new(TerrainTool.Slope, s.TerrainSlopeMetres * 2, s.TerrainBankMetres * 2)
        : new(TerrainTool.Area, 0, s.TerrainBankMetres * 2, s.TerrainBalanced ? null : LevelHeight, s.TerrainBalanced ? LevelChange.Both : (LevelChange)Math.Clamp(s.TerrainLevelChange, 0, 2));

    // ---- placing ----

    /// <summary>Places points with clicks, or a first and a last one by dragging. The shape shows on the way.</summary>
    private void PlacePoints(UiDraw ui, PlannerClientConfig s, TerrainPlan plan, MapClickAction action)
    {
        if (_building || _terrainBuiltAt != 0)
        {
            CancelStroke();
            return;
        }
        var spot = SpotToPlace(ui, s, plan);
        var letGo = _spotHeld && !(_spotByPad ? _pad.IsDown(PadButtons.A) : IsHeld(ui, UiMouseButton.Left));
        if (letGo) _spotHeld = false;
        if (action == MapClickAction.FinishChain)
        {
            if (IsPlacing) FinishOrGiveUp(s, plan);
            else if (Brush == TerrainTool.Area && !s.TerrainBalanced) TakeHeight();
            return;
        }
        if (action == MapClickAction.Shape && spot is { } at)
        {
            if (IsPlacing)
            {
                PlaceNext(s, plan, at);
            }
            else if (Brush != TerrainTool.Area || s.TerrainBalanced || LevelHeight is not null || TakeHeight())
            {
                _spots.Add(at);
                (_spotHeld, _spotByPad, _spotPressed) = (true, _g.Pad, OnScreen(at) ?? default);
            }
        }
        else if (letGo && IsPlacing && spot is { } to && OnScreen(to) is { } there && Vector2.Distance(there, _spotPressed) > 12 * _g.K)
        {
            PlaceNext(s, plan, to);
        }
        if (IsPlacing) ShowShape(s, plan, spot);
    }

    private Vector2? OnScreen(Vector2 at) => _map is { } map ? ScreenOf(map, _shownFrame, at) : null;

    /// <summary>The place under the pointer, on the grid when that is on. Shift keeps to a straight line, or to a square.</summary>
    private Vector2? SpotToPlace(UiDraw ui, PlannerClientConfig s, TerrainPlan plan)
    {
        if (_brushAt is not { } at) return null;
        if (IsPlacing && !_g.Pad && ui.HeldMods.HasFlag(KeyMods.Shift))
        {
            var from = _spots[^1];
            var by = at - from;
            if (Brush == TerrainTool.Area && !s.TerrainPolygon)
            {
                var side = MathF.Max(MathF.Abs(by.X), MathF.Abs(by.Y));
                by = new(by.X < 0 ? -side : side, by.Y < 0 ? -side : side);
            }
            else if (MathF.Abs(by.X) > MathF.Abs(by.Y)) by.Y = 0;
            else by.X = 0;
            at = from + by;
        }
        // An area's sides lie between cells.
        var step = s.GridEnabled ? GridStepCells(s.GridSizeMetres) : Brush == TerrainTool.Area ? 1 : 0;
        if (step > 0) at = new(MathF.Floor(at.X / step + 0.5f) * step, MathF.Floor(at.Y / step + 0.5f) * step);
        at = Vector2.Clamp(at, new(plan.OriginX, plan.OriginZ), new(plan.OriginX + plan.Width, plan.OriginZ + plan.Depth));
        return Brush == TerrainTool.Slope && GroundUnder(at) is null ? null : at;
    }

    private bool IsOnFirst(PlannerClientConfig s, Vector2 at) => DrawsPolygon(s) && _spots.Count >= 3 &&
        OnScreen(at) is { } p && OnScreen(_spots[0]) is { } first && Vector2.Distance(p, first) < 13 * _g.K;

    private void PlaceNext(PlannerClientConfig s, TerrainPlan plan, Vector2 at)
    {
        if (!DrawsPolygon(s)) FinishShape(s, plan, at);
        else if (IsOnFirst(s, at)) FinishShape(s, plan, null);
        else if (_spots.Count < MostCorners && Vector2.Distance(_spots[^1], at) >= 1) _spots.Add(at);
    }

    private Vector2[] ShapePoints(PlannerClientConfig s, Vector2? to)
    {
        if (to is not { } last) return [.. _spots];
        return Brush == TerrainTool.Area && !s.TerrainPolygon ? TerrainPlan.Rectangle(_spots[0], last) : [.. _spots, last];
    }

    /// <summary>Lays the shape as it would be with a point at the pointer.</summary>
    private void ShowShape(PlannerClientConfig s, TerrainPlan plan, Vector2? spot)
    {
        var closes = spot is { } on && IsOnFirst(s, on);
        var to = spot ?? (_laid.Plan is null ? _spots[^1] : _laid.To);
        var next = (plan, ShapeNow(s), _spots.Count, to, closes);
        if (plan.InStroke && _laid.Equals(next)) return;
        var now = Environment.TickCount64;
        if (plan.InStroke && now - _laidAt < 40) return;
        (_laid, _laidAt) = (next, now);
        plan.Lay(next.Item2, ShapePoints(s, closes ? null : to));
    }

    /// <summary>A polygon with corners enough is done. Anything else isn't yet, and goes.</summary>
    private void FinishOrGiveUp(PlannerClientConfig s, TerrainPlan plan)
    {
        if (!DrawsPolygon(s) || _spots.Count < 3 || !FinishShape(s, plan, null)) CancelStroke();
    }

    /// <param name="to">The last point, when it isn't placed yet.</param>
    private bool FinishShape(PlannerClientConfig s, TerrainPlan plan, Vector2? to)
    {
        var shape = ShapeNow(s);
        var points = ShapePoints(s, to);
        if (!plan.Lay(shape, points)) return false; // two clicks at one place
        var (from, end) = plan.ShapeHeights;
        var (name, note) = Brush == TerrainTool.Slope ? ("Slope", Steepness(points[0], points[1], from, end)) : ("Area", HeightText(end));
        var changed = plan.End(name, note);
        (_spotHeld, _laid) = (false, default);
        _spots.Clear();
        if (!changed)
        {
            SetFeedback("The ground there is like that already.", isError: false);
            return true;
        }
        _clearedTerrain = null;
        log.Info($"terrain: {name} {note}, {points.Length} points, bank {s.TerrainBankMetres:0.#} m{(Balances(s) ? ", balanced" : "")}, {plan.Steps[^1].Columns.Length} columns; " +
                 $"planned {plan.ChangedColumns} columns, {plan.DugCubicMetres:0.0} m3 dug, {plan.FilledCubicMetres:0.0} m3 filled");
        return true;
    }

    private static string Steepness(Vector2 a, Vector2 b, float from, float to) =>
        $"{MathF.Abs(to - from) / MathF.Max(1, Vector2.Distance(a, b)) * 100:0}%";

    private void TakePointBack()
    {
        if (_spots.Count <= 1)
        {
            CancelStroke();
            return;
        }
        _spots.RemoveAt(_spots.Count - 1);
        _spotHeld = false;
    }

    // ---- its settings ----

    private static float NextOf(float[] steps, float value, int by)
    {
        if (by > 0)
        {
            foreach (var step in steps)
                if (step > value + 0.001f) return step;
            return steps[^1];
        }
        for (var i = steps.Length - 1; i >= 0; i--)
            if (steps[i] < value - 0.001f) return steps[i];
        return steps[0];
    }

    private void SetSlopeWidth(PlannerClientConfig s, float metres)
    {
        s.TerrainSlopeMetres = Math.Clamp(metres, BrushSizes[0], BrushSizes[^1]);
        SaveConfigLater();
    }

    private void SetBank(PlannerClientConfig s, float metres)
    {
        s.TerrainBankMetres = Math.Clamp(metres, BankSizes[0], BankSizes[^1]);
        SaveConfigLater();
    }

    private void SetBalanced(PlannerClientConfig s, bool on)
    {
        if (s.TerrainBalanced == on) return;
        // It goes on from the height that shows.
        if (!on && IsPlacing && _terrain is { } plan && _laid.Plan is not null) _levelTo = plan.ShapeHeights.To;
        s.TerrainBalanced = on;
        SaveConfigLater();
    }

    // ---- typing a value ----

    private sealed class ValueTyping(string of, string text, Action<double> take)
    {
        public readonly string Of = of;
        public readonly Action<double> Take = take;
        public string Text = text;
        public bool Typing; // the field has the keyboard
    }

    private ValueTyping? _valueTyping;

    /// <summary>A stepper whose value can be clicked to type it.</summary>
    private void DrawTypedStepper(TerrainOption o, float x, float y, float w, float h, string tip = "")
    {
        var g = _g;
        if (_valueTyping is { } typing && typing.Of == o.Id)
        {
            g.TextField($"{o.Id}.value", x, y, w, h, ref typing.Text, o.Label, 18, lit: true, 9, focus: !typing.Typing);
            if (g.FieldActive) typing.Typing = true;
            else if (g.Pad ? _typing is null && g.WantsLetters is null : typing.Typing)
            {
                TakeTyped();
                if (g.ShowFocus) g.WantFocus(o.Id);
            }
            return;
        }
        var step = g.Stepper(o.Id, x, y, w, h, o.Value, o.Less, o.More, tip: tip, types: o.Type is not null);
        if (step != 0) o.Do(step);
        else if (g.ValuePressed && o.Type is { } take)
        {
            _valueTyping = new ValueTyping(o.Id, NumberIn(o.Value) is { } now ? $"{now:0.##}" : "", take);
            if (g.Pad) g.WantsLetters = ($"{o.Id}.value", _valueTyping.Text, $"{o.Label} in metres", 9);
        }
    }

    private void TakeTyped()
    {
        if (_valueTyping is not { } typed) return;
        _valueTyping = null;
        if (NumberIn(typed.Text) is { } value) typed.Take(value);
    }

    /// <summary>The number in a text such as "74.5 m", with a point or a comma. Null when there is none.</summary>
    private static double? NumberIn(string text)
    {
        var number = text.Trim().TrimEnd('m', 'M', ' ').Replace(',', '.');
        return double.TryParse(number, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    // ---- the points on the map ----

    private void DrawPlacing(UiDraw ui, PlannerClientConfig s, Vector2 at)
    {
        var line = new Color(255, 216, 74);
        var rim = new Color(12, 14, 20, 200);
        if (IsPlacing)
        {
            var to = _laid.Plan is null ? at : _laid.To;
            var corners = Brush == TerrainTool.Slope ? TerrainPlan.SlopeOutline(_spots[0], to, s.TerrainSlopeMetres * 2) : ShapePoints(s, _laid.Closes ? null : to);
            foreach (var (color, half) in new[] { (rim, 2.6f), (line, 1.2f) })
                for (var i = 0; i < corners.Length; i++)
                    if (corners.Length > 2 || i == 0) Edge(corners[i], corners[(i + 1) % corners.Length], color, half);
            for (var i = 0; i < _spots.Count; i++)
                if (OnScreen(_spots[i]) is { } p) Knob(p, i == 0 && _laid.Closes ? 8 : 5);
            if (OnScreen(to) is { } end && !_laid.Closes) Knob(end, 4);
        }

        void Knob(Vector2 p, float half)
        {
            ui.DrawRect(UiLayer.Window, p.X - half - 1.5f, p.Y - half - 1.5f, p.X + half + 1.5f, p.Y + half + 1.5f, rim, 0, 0);
            ui.DrawRect(UiLayer.Window, p.X - half, p.Y - half, p.X + half, p.Y + half, line, 0, 0);
        }

        // Straight ones are one rectangle, the others a row of dots. On the ground in 3D, too.
        void Edge(Vector2 a, Vector2 b, Color color, float half)
        {
            if (OnScreen(a) is { } p && OnScreen(b) is { } q && _active3DView is null)
            {
                if (MathF.Abs(p.X - q.X) < 1 || MathF.Abs(p.Y - q.Y) < 1)
                {
                    var (low, high) = (Vector2.Min(p, q), Vector2.Max(p, q));
                    ui.DrawRect(UiLayer.Window, low.X - half, low.Y - half, high.X + half, high.Y + half, color, 0, 0);
                    return;
                }
                var dots = Math.Clamp((int)(Vector2.Distance(p, q) / 2.5f), 2, 500);
                for (var i = 0; i <= dots; i++)
                    if (Vector2.Lerp(p, q, i / (float)dots) is var d) ui.DrawRect(UiLayer.Window, d.X - half, d.Y - half, d.X + half, d.Y + half, color, half, 0);
                return;
            }
            if (_active3DView is null) return;
            var steps = Math.Clamp((int)(Vector2.Distance(a, b) * 1.5f), 4, 200);
            for (var i = 0; i <= steps; i++)
                if (OnScreen(Vector2.Lerp(a, b, i / (float)steps)) is { } d) ui.DrawRect(UiLayer.Window, d.X - half - 0.5f, d.Y - half - 0.5f, d.X + half + 0.5f, d.Y + half + 0.5f, color, half, 0);
        }
    }

    /// <summary>What the tag at the pointer says while a shape is placed.</summary>
    private (string Text, string Note) PlacingTag(PlannerClientConfig s)
    {
        if (_laid.Plan is not { } plan) return ("", "");
        Vector2 a = _spots[^1], to = _laid.To;
        var length = $"{Vector2.Distance(a, to) / 2:0.0} m";
        if (Brush == TerrainTool.Slope) return (Steepness(a, to, plan.ShapeHeights.From, plan.ShapeHeights.To), $"{length} long");
        if (s.TerrainPolygon) return _spots.Count + (_laid.Closes ? 0 : 1) < 3 ? (length, "") : (length, $"at {HeightText(plan.ShapeHeights.To)}");
        return ($"{MathF.Abs(to.X - a.X) / 2:0.#} \u00d7 {MathF.Abs(to.Y - a.Y) / 2:0.#} m", $"at {HeightText(plan.ShapeHeights.To)}");
    }

    // ---- the ground, cut through ----

    private Vector2? _cutAt; // where the pointer was last
    private const float CutMetres = 40;

    /// <summary>The ground cut through at the pointer, from west to east, or along the slope that is placed: as it is and as planned.</summary>
    private void DrawGroundCut(PlannerClientConfig s, float x, float y, float w, float h)
    {
        var g = _g;
        g.Box(x, y, w, h, GameLook.Dark, GameLook.FieldEdge);
        if (_brushAt is { } on) _cutAt = on;
        if (_cutAt is not { } middle || _terrain is not { } plan || _map is not { } map || plan.Now.Length != map.HeightsQ.Length)
        {
            g.Text(g.Pad ? "Point at the ground" : "Point at the map", x + w / 2, y + h / 2, 16.5f, GameLook.Muted, align: 0.5f);
            return;
        }
        var along = Vector2.UnitX;
        var span = CutMetres * 2;
        if (Brush == TerrainTool.Slope && IsPlacing && _laid.Plan is not null && Vector2.Distance(_spots[0], _laid.To) is >= 1 and var length)
        {
            along = (_laid.To - _spots[0]) / length;
            middle = (_spots[0] + _laid.To) / 2;
            span = MathF.Max(span, length + s.TerrainBankMetres * 4 + 8);
        }

        const float each = 3;
        var count = (int)((w - 2) / each);
        Span<float> now = stackalloc float[count], was = stackalloc float[count];
        float low = float.MaxValue, high = float.MinValue;
        for (var i = 0; i < count; i++)
        {
            var at = middle + along * ((i + 0.5f) / count - 0.5f) * span;
            now[i] = Height(plan.Now, at);
            was[i] = Height(plan.Ground, at);
            if (float.IsNaN(now[i])) continue;
            low = MathF.Min(low, MathF.Min(now[i], was[i]));
            high = MathF.Max(high, MathF.Max(now[i], was[i]));
        }
        if (low > high) return;
        // As high as it is wide, unless there is more to show.
        const float words = 21; // above it
        var room = h - words - 2;
        var tall = MathF.Max(span * room / w, high - low + 4);
        var floor = (low + high - tall) / 2;
        float Y(float height) => y + h - 1 - (height - floor) / tall * room;
        var before = float.NaN;
        for (var i = 0; i < count; i++)
        {
            if (float.IsNaN(now[i]))
            {
                before = float.NaN;
                continue;
            }
            float px = x + 1 + i * each, top = Y(now[i]), old = Y(was[i]), solid = MathF.Max(top, old);
            g.Rect(px, solid, each, y + h - 1 - solid, CutEarth);
            if (top > old + 0.5f) g.Rect(px, old, each, top - old, TopoRenderer.Dug);
            else if (old > top + 0.5f) g.Rect(px, top, each, old - top, TopoRenderer.Filled);
            float from = MathF.Min(top, float.IsNaN(before) ? top : before), to = MathF.Max(top, float.IsNaN(before) ? top : before);
            g.Rect(px, from - 1, each, to - from + 2, GameLook.Ink);
            before = top;
        }
        if (Brush == TerrainTool.Level && LevelHeight is { } level && Y(level) is var ly && ly > y + words && ly < y + h - 2)
            for (var dx = 4f; dx < w - 8; dx += 12) g.Rect(x + dx, ly - 0.5f, 6, 1.5f, GameLook.Gold);
        if (along == Vector2.UnitX)
        {
            g.Rect(x + w / 2 - 0.5f, y + 1, 1.5f, h - 2, GameLook.Ink.WithAlpha(90));
            g.Text("W", x + 9, y + 13, 14, GameLook.Muted);
            g.Text("E", x + w - 9, y + 13, 14, GameLook.Muted, align: 1);
        }
        g.Text($"{span / 2:0} m", x + w / 2 + 8, y + 13, 14, GameLook.Muted);

        // Between the middles of the cells around, so that a gentle slope has no steps.
        float Height(float[] heights, Vector2 at)
        {
            float fx = at.X - plan.OriginX - 0.5f, fz = at.Y - plan.OriginZ - 0.5f;
            int cx = (int)MathF.Floor(fx), cz = (int)MathF.Floor(fz);
            var i = plan.At((int)MathF.Floor(at.X), (int)MathF.Floor(at.Y));
            if (i < 0 || map.HeightsQ[i] == 0) return float.NaN;
            float sum = 0, weights = 0;
            for (var dz = 0; dz < 2; dz++)
                for (var dx = 0; dx < 2; dx++)
                {
                    int px = cx + dx, pz = cz + dz;
                    if (px < 0 || pz < 0 || px >= plan.Width || pz >= plan.Depth || map.HeightsQ[pz * plan.Width + px] == 0) continue;
                    var weight = (dx == 0 ? 1 - (fx - cx) : fx - cx) * (dz == 0 ? 1 - (fz - cz) : fz - cz);
                    sum += heights[pz * plan.Width + px] * weight;
                    weights += weight;
                }
            return weights <= 0 ? heights[i] : sum / weights;
        }
    }

    private static readonly Color CutEarth = new(90, 81, 64);
}
