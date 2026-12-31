using System.Numerics;
using System.Text;
using Kiln;

namespace CityPlanner;

/// <summary>Names that the player gives to a road, canal, bridge or plot, in the right-click list or at the left while
/// it is being edited. The map shows them.</summary>
internal sealed partial class PlannerMode
{
    /// <summary>A name while it is being changed.</summary>
    /// <param name="inPanel">At the left, and not in the right-click list.</param>
    private sealed class PieceNaming(MapItem of, string text, bool inPanel)
    {
        public readonly bool InPanel = inPanel;
        public string Field => InPanel ? "L.piecename" : "A.name";
        public readonly MapItem Of = of;
        public readonly string Before = text;
        public string Text = text;
        public bool Typing; // the field has the keyboard
    }

    private PieceNaming? _pieceNaming;

    /// <summary>The name it was given, else "Road 2".</summary>
    private string ItemName(object item) => NameOf(item) is { Length: > 0 } own ? own : NumberName(item);

    private static string NameOf(object? item) => (item as PlannedChain)?.Name ?? (item as PlannedPlot)?.Name ?? "";

    private static void SetName(object? item, string name)
    {
        if (item is PlannedChain chain) chain.Name = name;
        else if (item is PlannedPlot plot) plot.Name = name;
    }

    private void StartNaming(MapItem layer, bool inPanel = false)
    {
        if (ItemOf(layer) is not { } item) return;
        _pieceNaming = new PieceNaming(layer, ItemName(item), inPanel);
        if (_g.Pad) _g.WantsLetters = (_pieceNaming.Field, _pieceNaming.Text, "Name", Names.MaxForPiece + 1);
    }

    /// <summary>The field for the name. True when the name is done.</summary>
    private bool DrawPieceNaming(PieceNaming naming, float x, float y, float w)
    {
        var g = _g;
        g.TextField(naming.Field, x, y, w, naming.InPanel ? 31 : 34, ref naming.Text, "Name", 18, lit: true, Names.MaxForPiece + 1, focus: !naming.Typing);
        if (g.FieldActive) naming.Typing = true;
        else return g.Pad ? _typing is null && g.WantsLetters is null : naming.Typing;
        return false;
    }

    /// <summary>What is being edited, in the bar at the left. A click on it changes the name.</summary>
    private void DrawEditedName(object item, float y, float right)
    {
        var g = _g;
        const float from = LeftX + 4, nameX = LeftX + 13;
        if (_pieceNaming is { InPanel: true } naming)
        {
            if (!DrawPieceNaming(naming, from, y + 4, right - from)) return;
            if (g.ShowFocus) g.WantFocus("L.rename");
            TakePieceName();
            return;
        }
        const float pen = 30;
        var text = $"Editing {ItemName(item)}";
        if (g.Measure(text, 19, bold: true) + pen > right - nameX) text = ItemName(item);
        var most = right - nameX - (_building ? 0 : pen);
        var nameW = Math.Min(g.Measure(text, 19, bold: true), most);
        g.Text(text, nameX, y + 19, 19, GameLook.FocusInk, bold: true, maxW: most + 1);
        if (_building) return;
        // The name and its pencil are one button.
        var hit = g.Hit("L.rename", nameX - 7, y + 4, nameW + pen + 9, 31);
        g.Tooltip("Rename");
        var lit = hit.Hovered || hit.Focused;
        if (lit) g.Rect(nameX - 7, y + 4, nameW + pen + 9, 31, GameLook.FocusInk.WithAlpha(38));
        if (hit.Focused) g.Outline(nameX - 7, y + 4, nameW + pen + 9, 31, GameLook.FocusInk, 2);
        g.Icon(Icon.Edit, nameX + nameW + 16, y + 18, 17, lit ? GameLook.FocusInk : GameLook.FocusInk.WithAlpha(170));
        if (!hit.Clicked) return;
        // One that is only selected is let go of when something else is.
        var id = ReplacingId(item);
        StartNaming(id != 0 && IsAsBuilt(id) ? new(null, id) : new(item, 0), inPanel: true);
    }

    /// <summary>Gives the piece the name that was typed. Without one it goes by its number again.</summary>
    private void TakePieceName()
    {
        if (_pieceNaming is not { } naming) return;
        _pieceNaming = null;
        var name = Names.OfPiece(naming.Text);
        if (name == naming.Before || ItemOf(naming.Of) is not { } item) return;
        if (name == NumberName(item)) name = "";
        if (name != NameOf(item)) GiveName(item, naming.Of.Planned is null ? naming.Of.Entry : ReplacingId(item), name);
    }

    /// <summary>A built one has its new name at once, also while it is being changed.</summary>
    private void GiveName(object item, long entry, string name)
    {
        SetName(item, name);
        if (entry != 0)
        {
            if (FindNetworkItem(entry) is { } built) SetName((object?)built.Chain ?? built.Plot, name);
            foreach (var c in _chains) if (c.ReplacingEntryId == entry) c.Name = name;
            foreach (var p in _plots) if (p.ReplacingEntryId == entry) p.Name = name;
            var request = new NetworkRenameRequest(entry, name);
            Client.Post(() => requestRename(request));
        }
        // The server keeps the plan with its names.
        if (!IsAsBuilt(entry) && (entry == 0 || IsEntryBeingEdited(entry))) OnPlanEdited(immediatePreview: true, recompositePng: false);
    }

    // ---- on the map ----

    /// <summary>All that have a name: what is planned, and what is built and isn't being changed.</summary>
    private IEnumerable<object> Named()
    {
        foreach (var built in _networkItems)
        {
            var item = (object?)built.Chain ?? built.Plot;
            if (NameOf(item).Length > 0 && (!IsEntryBeingEdited(built.EntryId) || IsAsBuilt(built.EntryId))) yield return item!;
        }
        foreach (var c in _chains)
            if (c.Name.Length > 0 && !IsAsBuilt(c.ReplacingEntryId)) yield return c;
        foreach (var p in _plots)
            if (p.Name.Length > 0 && !IsAsBuilt(p.ReplacingEntryId)) yield return p;
    }

    private readonly MapNamePictures _namePictures = new();

    /// <summary>The names, as on a printed map: on the road and along it, in one color. One that has no room is left out until there is
    /// some, except that of what is selected.</summary>
    private void DrawNames(DecodedMap map, in MapFrame f)
    {
        if (!config.Value.ShowNames) return;
        var g = _g;
        var size = NameSize(map, f);
        var selected = FindNetworkItem(ReplacingId(_edited)) is { } b ? (object?)b.Chain ?? b.Plot : null;
        bool IsLit(object item) => ReferenceEquals(item, _edited) || ReferenceEquals(item, selected);
        // What a name has to leave free: the other names, and the points of what is selected.
        var taken = new List<(Vector2 At, float Radius)>();
        var frame = f;
        if (_edited is PlannedChain { Chain: { } points })
            foreach (var p in points.Points)
                if (OnMap(map, frame, p.CellX, p.CellZ) is { } at) taken.Add((at, 9 * g.K));

        foreach (var item in Named().OrderBy(o => IsLit(o) ? 0 : o is PlannedPlot ? 2 : 1))
        {
            var name = NameOf(item).Normalize(NormalizationForm.FormC);
            if (_namePictures.Letters is not { } letters || !letters.CanWrite(name))
            {
                // Letters that the mod has no shapes of, such as Chinese ones.
                if (MiddleOf(item) is var (cx, cz) && OnMap(map, frame, cx, cz) is { } at) g.Text(name, at.X / g.K, at.Y / g.K, size / g.K * 0.8f, GameLook.MapName, bold: true, align: 0.5f);
                continue;
            }
            var (middles, wide) = letters.Measure(name);
            (MapLetter[] Letters, Vector2 At)? first = null;
            var isDone = false;
            foreach (var (made, at, isGood) in PlacesFor(item, name, middles, wide, size, IsLit(item) ? size * 0.5f + 8 * g.K : 0, map, frame))
            {
                bool Fits(MapLetter l) => frame.Has(at + l.At - new Vector2(size / 2)) && frame.Has(at + l.At + new Vector2(size / 2));
                first ??= (made, at);
                if (!isGood || !Array.TrueForAll(made, Fits) || Array.Exists(made, l => taken.Exists(t => Vector2.Distance(t.At, at + l.At) < t.Radius + size * 0.5f))) continue;
                Write(item, made, at);
                isDone = true;
                break;
            }
            if (isDone || !IsLit(item) || first is not var (best, place) || !frame.Has(place)) continue;
            // Moved into the map where it would stick out.
            float left = place.X - frame.X + best.Min(l => l.At.X) - size / 2, right = frame.X + frame.W - place.X - best.Max(l => l.At.X) - size / 2;
            float above = place.Y - frame.Y + best.Min(l => l.At.Y) - size / 2, below = frame.Y + frame.H - place.Y - best.Max(l => l.At.Y) - size / 2;
            Write(item, best, place + new Vector2(left < 0 ? -left : Math.Min(0, right), above < 0 ? -above : Math.Min(0, below)));
        }

        void Write(object item, MapLetter[] made, Vector2 at)
        {
            foreach (var l in made) taken.Add((at + l.At, size * 0.5f));
            _namePictures.Draw(g, item, made, at, size, GameLook.MapName);
        }
    }

    private static float PixelsToACell(DecodedMap map, in MapFrame f) => f.W / ((f.U1 - f.U0) * map.Width);

    /// <summary>In steps, so that the names aren't drawn anew in every frame of a zoom.</summary>
    private static float InSteps(float pixels) => MathF.Pow(2, MathF.Round(MathF.Log2(pixels) * 4) / 4);

    /// <summary>How large the names are, in pixels. They grow with the map, but slower than it does.</summary>
    private float NameSize(DecodedMap map, in MapFrame f)
    {
        if (_active3DView is not null) return MathF.Max(12, 18 * _g.K);
        var close = InSteps(PixelsToACell(map, f)) / _g.K / 10; // 1 is where a road of 4 m is 80 units wide
        return MathF.Max(12, Math.Clamp(23 * MathF.Pow(close, 0.45f), 14, 28) * _g.K);
    }

    private Vector2? OnMap(DecodedMap map, in MapFrame f, float x, float z)
    {
        if (_active3DView is not null)
            return WorldCellToScreen(map, (int)MathF.Round(x), (int)MathF.Round(z), f.X, f.Y, f.W, f.H, f.U0, f.V0, f.U1, f.V1, out var px, out var py) ? new(px, py) : null;
        // Not cut to whole cells, so that a name lies in the middle of its road.
        var u = (x - map.Snapshot.OriginCellX + 0.5f) / map.Width;
        var v = 1f - (z - map.Snapshot.OriginCellZ + 0.5f) / map.Depth;
        return new(f.X + (u - f.U0) / (f.U1 - f.U0) * f.W, f.Y + (v - f.V0) / (f.V1 - f.V0) * f.H);
    }

    /// <summary>Where a name can go, the best place first: along a road from its middle outward, level in a plot. The 3D view has it level too.</summary>
    /// <param name="above">How far over the middle of a road. What is selected has a bright line there.</param>
    private IEnumerable<(MapLetter[] Letters, Vector2 At, bool IsGood)> PlacesFor(object item, string name, float[] middles, float wide, float size, float above, DecodedMap map, MapFrame f)
    {
        var line = (item as PlannedChain)?.Chain;
        var pixels = PixelsToACell(map, f);
        if (line is null || _active3DView is not null)
        {
            if (MiddleOf(item) is not var (cx, cz) || OnMap(map, f, cx, cz) is not { } at) yield break;
            var level = new MapLetter[name.Length];
            for (var i = 0; i < level.Length; i++) level[i] = new(name[i], new(middles[i] * size, 0), 0);
            var room = item is PlannedPlot { Shape.Points: { Count: > 0 } corners } ? (corners.Max(p => p.CellX) - corners.Min(p => p.CellX)) * pixels : float.MaxValue;
            foreach (var step in StepsAside)
                yield return (level, at + new Vector2(0, step * size), _active3DView is not null || wide * size < room * 1.5f);
            yield break;
        }
        var pieces = RoadGeometry.PiecesOf(line);
        if (pieces.Count == 0) yield break;
        var scale = InSteps(pixels);
        float length = pieces[^1].Arc1, half = wide * size / 2 / scale;
        foreach (var part in PartsOfTheWay)
        {
            var arc = length * part;
            var isInside = arc - half > 0 && arc + half < length;
            // A short road has its name over its middle, past both ends.
            if (part != 0.5f && !isInside) continue;
            var middle = PlaceOn(pieces, arc);
            if (OnMap(map, f, middle.X, middle.Y) is not { } at) continue;
            var (made, isStraight) = Along(pieces, arc, name, middles, size, above, scale);
            yield return (made, at, isStraight && half < length * 0.75f);
        }
    }

    private static readonly float[] PartsOfTheWay = [0.5f, 0.42f, 0.58f, 0.34f, 0.66f, 0.26f, 0.74f, 0.18f, 0.82f, 0.1f, 0.9f];
    private static readonly int[] StepsAside = [0, -1, 1, -2, 2]; // lines up or down

    /// <summary>The place so many cells along a line. Past its ends it goes straight on.</summary>
    private static Vector2 PlaceOn(List<(float X0, float Z0, float X1, float Z1, float Arc0, float Arc1)> pieces, float arc)
    {
        var at = pieces.FindIndex(p => arc <= p.Arc1);
        var (x0, z0, x1, z1, a0, a1) = pieces[at < 0 ? pieces.Count - 1 : at];
        return Vector2.Lerp(new(x0, z0), new(x1, z1), (arc - a0) / (a1 - a0));
    }

    /// <summary>The letters along a line, from left to right, or upward where it runs straight up. In a sharp corner they aren't straight enough to read.</summary>
    private static (MapLetter[] Letters, bool IsStraight) Along(List<(float X0, float Z0, float X1, float Z1, float Arc0, float Arc1)> pieces, float arc, string name, float[] middles, float size, float above, float scale)
    {
        Vector2 On(float a) => PlaceOn(pieces, a) * new Vector2(scale, -scale);
        var middle = On(arc);
        var reach = 0.6f * size / scale; // to both sides, which rounds the corners off
        Vector2 from = On(arc + middles[0] * size / scale - reach), to = On(arc + middles[^1] * size / scale + reach);
        var way = to - from;
        var back = MathF.Abs(way.X) < 0.02f * way.Length() ? way.Y > 0 : way.X < 0;
        var made = new MapLetter[name.Length];
        var isStraight = true;
        for (var i = 0; i < made.Length; i++)
        {
            var a = arc + (back ? -1 : 1) * middles[i] * size / scale;
            Vector2 before = On(a - reach), after = On(a + reach), run = back ? before - after : after - before;
            var angle = run.LengthSquared() > 0 ? MathF.Atan2(run.Y, run.X) : 0;
            made[i] = new(name[i], (before + On(a) * 2 + after) / 4 - middle + new Vector2(MathF.Sin(angle), -MathF.Cos(angle)) * above, angle);
            if (i > 0 && MathF.Abs(MathF.IEEERemainder(angle - made[i - 1].Angle, MathF.Tau)) > 0.5f) isStraight = false;
        }
        return (made, isStraight);
    }

    /// <summary>Halfway along a line, or a place inside a plot.</summary>
    private static (int X, int Z)? MiddleOf(object item)
    {
        if (item is PlannedChain { Chain: { } line })
        {
            if (line.Points.Count < 2) return null;
            var pieces = RoadGeometry.PiecesOf(line);
            if (pieces.Count == 0) return null;
            var half = pieces[^1].Arc1 / 2;
            var p = pieces.Find(o => o.Arc1 >= half);
            var t = p.Arc1 - p.Arc0 > 1e-3f ? (half - p.Arc0) / (p.Arc1 - p.Arc0) : 0;
            return ((int)MathF.Round(p.X0 + (p.X1 - p.X0) * t), (int)MathF.Round(p.Z0 + (p.Z1 - p.Z0) * t));
        }
        if (item is not PlannedPlot { Shape.Points: { Count: >= 3 } points }) return null;
        // Its middle may lie outside, so along the line through it the widest part inside.
        var cz = (points.Min(q => q.CellZ) + points.Max(q => q.CellZ)) / 2f + 0.01f;
        var cuts = new List<float>();
        for (var i = 0; i < points.Count; i++)
        {
            var (a, b) = (points[i], points[(i + 1) % points.Count]);
            if (a.CellZ > cz != b.CellZ > cz) cuts.Add(a.CellX + (cz - a.CellZ) / (b.CellZ - a.CellZ) * (b.CellX - a.CellX));
        }
        cuts.Sort();
        (float From, float To) best = (points[0].CellX, points[0].CellX);
        for (var i = 0; i + 1 < cuts.Count; i += 2)
            if (cuts[i + 1] - cuts[i] > best.To - best.From) best = (cuts[i], cuts[i + 1]);
        return ((int)MathF.Round((best.From + best.To) / 2), (int)MathF.Round(cz));
    }
}
