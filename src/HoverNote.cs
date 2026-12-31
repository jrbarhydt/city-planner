using Kiln;

namespace CityPlanner;

/// <summary>What a control says about itself while the pointer rests on it, or the focus with a controller. One small box that lies
/// over everything, beside a row or under a button, never on what it is about.</summary>
internal sealed partial class GameLook
{
    /// <param name="Title">The name of a row. A button has it on itself.</param>
    /// <param name="Each">What each choice of a row does, with its name.</param>
    /// <param name="End">What stops the value here.</param>
    /// <param name="Beside">To the side of it and not below, where the next row is.</param>
    private sealed record HoverNote(string Id, float X, float Y, float W, float H, string Title, string Text, string Key,
        (string Name, string Text)[] Each, int Chosen, int Disabled, string End, bool Beside);

    private static readonly int WaitWithPad = 450;
    private static int _wait = 350; // before the first one shows; the tests don't wait

    private HoverNote? _note;
    private string _notedId = "", _hoveredId = "";
    private long _notedAt, _noteShownAt;
    private (float X, float Y, float W, float H) _lastPlace; // of the control drawn last

    /// <summary>What the control drawn last is for, in a few words.</summary>
    /// <param name="key">Its key on the keyboard. A controller has its buttons at the bottom of the screen.</param>
    /// <param name="title">For a row: its name.</param>
    public void Tooltip(string text, string key = "", string title = "", bool beside = false)
    {
        if (_lastId.Length == 0 || text.Length == 0) return;
        if (Pad ? !IsAt(_lastId) : _hoveredId != _lastId) return;
        var (x, y, w, h) = _lastPlace;
        _note = new(_lastId, x, y, w, h, title, text, key, [], -1, -1, "", beside || title.Length > 0);
    }

    /// <summary>Whether the focus is on this control, or on the option's row that it is in. A button that only lies in another one has its own.</summary>
    private bool IsAt(string id) => At.Length > 0 && (id == At || (_row == At && IsPartOf(id, At)));

    /// <summary>What something of more than one part is for: the same wherever the pointer is on it. After its parts.</summary>
    public void TipArea(string id, float x, float y, float w, float h, string text, string key = "") =>
        TipArea(new(id, x, y, w, h, "", text, key, [], -1, -1, "", false));

    /// <summary>What an option's row is for.</summary>
    /// <param name="end">What stops the value here.</param>
    public void RowTip(string id, float x, float y, float w, string label, string text, string end = "") =>
        TipArea(new(id, x, y, w, RowHeight, label, text, "", [], -1, -1, end, true));

    /// <summary>What each choice in an option's row does.</summary>
    public void RowTip(string id, float x, float y, float w, string label, string[] names, string[] each, int chosen, int disabled) =>
        TipArea(new(id, x, y, w, RowHeight, label, "", "", [.. names.Zip(each)], chosen, disabled, "", true));

    private void TipArea(HoverNote note)
    {
        if (Inert) return;
        if (Pad)
        {
            if (IsAt(note.Id) || (At.Length > 0 && IsPartOf(At, note.Id))) _note = note;
            return;
        }
        Place(Px(note.X), Px(note.Y));
        _ui.Selectable("##" + note.Id + ".row.tip", false, Math.Max(1f, Px(note.W)), Math.Max(1f, Px(note.H)));
        if (_ui.LastItem.Hovered || (_hoveredId.Length > 0 && IsPartOf(_hoveredId, note.Id))) _note = note;
    }

    /// <summary>After everything else. A moment has to pass first, but not between one control and the next.</summary>
    /// <param name="height">Where the page ends below.</param>
    public void DrawHoverNote(float width, float height)
    {
        var now = Environment.TickCount64;
        if (_note is not { } note || (Pad && !ShowFocus))
        {
            _notedId = "";
            return;
        }
        if (_notedId != note.Id)
        {
            _notedId = note.Id;
            _notedAt = now - _noteShownAt < 300 ? 0 : now;
        }
        if (now - (Pad ? _arrivedAt : _notedAt) < (Pad ? WaitWithPad : _wait))
        {
            _note = null;
            return;
        }
        _noteShownAt = now;

        const float pad = 13, most = 286, size = 16.5f, line = 6, between = 12;
        var names = note.Each.Select(e => Measure(e.Name, size, bold: true)).DefaultIfEmpty().Max();
        var keyW = note.Key.Length > 0 && !Pad ? KeyCap(note.Key, null, 0, 0, 22, draw: false) + 10 : 0;
        var w = Math.Max(Measure(note.Title, 17.5f, bold: true), Math.Max(Measure(note.Text, size) + keyW, Measure(note.End, size)));
        foreach (var (_, text) in note.Each) w = Math.Max(w, names + between + Measure(text, size));
        w = MathF.Ceiling(Math.Min(w, most)) + 1;
        float Lines(string text, float wide) => text.Length > 0 ? WrappedHeight(text, wide, size) : 0;
        var eachW = w - names - between;
        var h = pad - 3 + (note.Title.Length > 0 ? 25 : 0) + Lines(note.Text, w - keyW) + note.Each.Sum(e => Lines(e.Text, eachW) + line)
            - (note.Each.Length > 0 ? line : 0) + (note.End.Length > 0 ? line + Lines(note.End, w) : 0) + pad - 2;

        float boxW = w + pad * 2, x, y;
        if (note.Beside)
        {
            // Past the frame of the panel, toward the middle of the screen.
            x = note.X + note.W / 2 < width / 2 ? note.X + note.W + 28 : note.X - 28 - boxW;
            y = note.Y;
        }
        else
        {
            x = note.X + (note.W - boxW) / 2;
            y = note.Y + note.H + 9;
            // The buttons at the bottom belong together, so not over the next one.
            if (y + h > height || note.Y > height * 0.65f) y = note.Y - 9 - h;
        }
        x = Math.Clamp(x, 8, Math.Max(8, width - boxW - 8));
        y = Math.Clamp(y, 8, Math.Max(8, height - h));

        var layer = _layer;
        _layer = UiLayer.Foreground;
        Note(x, y, boxW, h);
        float ix = x + pad, at = y + pad - 3;
        if (note.Title.Length > 0)
        {
            Text(note.Title, ix, at + 9, 17.5f, Ink, bold: true, maxW: w + 1);
            at += 25;
        }
        if (note.Text.Length > 0)
        {
            if (keyW > 0) KeyCap(note.Key, null, ix + w - keyW + 10, at + 10, 22);
            at += Wrapped(note.Text, ix, at, w - keyW, size, note.Title.Length > 0 ? Sub : Ink);
        }
        for (var i = 0; i < note.Each.Length; i++)
        {
            var (name, text) = note.Each[i];
            var off = i == note.Disabled;
            Text(name, ix, at + size * 0.6f, size, off ? Muted.WithAlpha(170) : i == note.Chosen ? Gold : Ink, bold: true);
            at += Wrapped(text, ix + names + between, at, eachW, size, off ? Muted : Sub) + line;
        }
        if (note.End.Length > 0) Wrapped(note.End, ix, at + line, w, size, Gold);
        _layer = layer;
    }
}
