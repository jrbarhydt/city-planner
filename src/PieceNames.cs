using System.Numerics;
using Kiln;

namespace CityPlanner;

/// <summary>Names that the player gives to a road, canal, bridge or plot, in the right-click list. The map shows them.</summary>
internal sealed partial class PlannerMode
{
    /// <summary>A row of the right-click list while its name is being changed.</summary>
    private sealed class PieceNaming(MapItem of, string text)
    {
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

    private void StartNaming(MapItem layer)
    {
        if (ItemOf(layer) is not { } item) return;
        _pieceNaming = new PieceNaming(layer, ItemName(item));
        if (_g.Pad) _g.WantsLetters = ("A.name", _pieceNaming.Text, "Name", Names.MaxForPiece + 1);
    }

    /// <summary>The field for the name, in the row. True when the name is done.</summary>
    private bool DrawPieceNaming(PieceNaming naming, float x, float y, float w)
    {
        var g = _g;
        g.TextField("A.name", x, y, w, 34, ref naming.Text, "Name", 18, lit: true, Names.MaxForPiece + 1, focus: !naming.Typing);
        if (g.FieldActive) naming.Typing = true;
        else return g.Pad ? _typing is null && g.WantsLetters is null : naming.Typing;
        return false;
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
    private IEnumerable<(object Item, bool Planned)> Named()
    {
        foreach (var built in _networkItems)
        {
            var item = (object?)built.Chain ?? built.Plot;
            if (NameOf(item).Length > 0 && (!IsEntryBeingEdited(built.EntryId) || IsAsBuilt(built.EntryId))) yield return (item!, false);
        }
        foreach (var c in _chains)
            if (c.Name.Length > 0 && !IsAsBuilt(c.ReplacingEntryId)) yield return (c, true);
        foreach (var p in _plots)
            if (p.Name.Length > 0 && !IsAsBuilt(p.ReplacingEntryId)) yield return (p, true);
    }

    private void DrawNames(DecodedMap map, in MapFrame f)
    {
        if (!config.Value.ShowNames) return;
        var g = _g;
        const float size = 17, high = 26, gap = 3;
        var taken = new List<Vector4>();
        var selected = FindNetworkItem(ReplacingId(_edited)) is { } b ? (object?)b.Chain ?? b.Plot : null;
        foreach (var (item, planned) in Named())
        {
            if (MiddleOf(item) is not var (cx, cz)) continue;
            if (!WorldCellToScreen(map, cx, cz, f.X, f.Y, f.W, f.H, f.U0, f.V0, f.U1, f.V1, out var px, out var py)) continue;
            var name = NameOf(item);
            var wide = g.Measure(name, size, bold: true) + 18;
            var x = Math.Clamp(px / g.K - wide / 2, f.X / g.K + 4, Math.Max(f.X / g.K + 4, (f.X + f.W) / g.K - 4 - wide));
            // Beside the points of what is selected, and not over another name.
            var at = py / g.K - high / 2 - (ReferenceEquals(item, _edited) || ReferenceEquals(item, selected) ? 30 : 0);
            var y = at;
            for (var step = 1; step < 8 && taken.Exists(t => x < t.Z && x + wide > t.X && y < t.W && y + high > t.Y); step++)
                y = at + (step + 1) / 2 * (step % 2 == 0 ? -1 : 1) * (high + gap);
            y = Math.Clamp(y, f.Y / g.K + 4, Math.Max(f.Y / g.K + 4, (f.Y + f.H) / g.K - 4 - high));
            taken.Add(new(x, y, x + wide, y + high));
            g.Box(x, y, wide, high, GameLook.Tip.WithAlpha(215), planned ? GameLook.Gold : GameLook.Edge);
            g.Text(name, x + 9, y + high / 2 - 1, size, planned ? GameLook.Gold : GameLook.Ink, bold: true);
        }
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
