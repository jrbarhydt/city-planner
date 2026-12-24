using Kiln;

namespace CityPlanner;

/// <summary>Letters on the screen, for typing a name or a search with a controller.</summary>
internal sealed partial class PlannerMode
{
    private sealed class LetterEntry(string id, string text, string title, int max)
    {
        public readonly string Id = id, Title = title;
        public readonly int Max = max;
        public string Text = text;
        public bool? Capitals; // null: a capital at the start of each word
    }

    private static readonly string[] LetterRows = ["1234567890", "QWERTYUIOP", "ASDFGHJKL'", "ZXCVBNM-&,"];

    private LetterEntry? _typing;

    /// <summary>True while the letters are open: they get all of the controller.</summary>
    private bool HandleLetters(bool back, bool delete, bool space, bool done)
    {
        if (_g.WantsLetters is { } field)
        {
            _g.WantsLetters = null;
            _typing = new LetterEntry(field.Id, field.Text, field.Hint, field.Max);
            _g.WantFocus("K.Q");
            return true;
        }
        if (_typing is not { } t) return false;
        if (delete) DeleteLetter();
        if (space) TypeLetter(' ');
        if (back || done) FinishLetters(keep: !back);
        return true;
    }

    private void FinishLetters(bool keep)
    {
        if (_typing is not { } t) return;
        _typing = null;
        if (keep) _g.Letters = (t.Id, t.Text.Trim());
        _g.WantFocus(t.Id);
    }

    private void DeleteLetter()
    {
        if (_typing is { Text.Length: > 0 } t) t.Text = t.Text[..^1];
    }

    private bool TypesCapitals => _typing is { } t && (t.Capitals ?? (t.Text.Length == 0 || t.Text[^1] == ' '));

    private void TypeLetter(char letter)
    {
        if (_typing is not { } t || t.Text.Length + 1 >= t.Max) return;
        t.Text += TypesCapitals ? char.ToUpperInvariant(letter) : char.ToLowerInvariant(letter);
    }

    private void DrawLetters()
    {
        if (_typing is not { } t) return;
        var g = _g;
        var ui = g.Ui;
        g.Group = (int)PadPanel.Letters;
        g.Place(0, 0);
        ui.BeginChild("K", ui.Width, ui.Height, UiChildFlags.None, UiWindowFlags.NoScrollbar | UiWindowFlags.NoScrollWithMouse);
        g.Rect(0, 0, _w, _h, new Color(8, 11, 18, 150));

        const float key = 58, gap = 6, w = key * 10 + gap * 9 + 56, h = 452;
        float x = (_w - w) / 2 + 28, y = (_h - h) / 2, iw = w - 56;
        g.Frame(x - 28, y, w, h, lit: true);
        g.Text(t.Title, x, y + 36, 18, GameLook.Sub);
        g.Box(x, y + 56, iw, 48, GameLook.Field, GameLook.Gold);
        var shown = g.Text(t.Text, x + 14, y + 79, 22, GameLook.Ink, maxW: iw - 30);
        g.Rect(x + 16 + shown, y + 66, 2, 28, GameLook.Gold);

        var capitals = TypesCapitals;
        var top = y + 120;
        foreach (var row in LetterRows)
        {
            for (var i = 0; i < row.Length; i++)
            {
                var letter = capitals ? row[i] : char.ToLowerInvariant(row[i]);
                if (g.Button($"K.{row[i]}", x + i * (key + gap), top, key, 50, letter.ToString(), size: 21)) TypeLetter(row[i]);
            }
            top += 50 + gap;
        }
        const float third = key * 3 + gap * 2;
        if (g.Button("K.shift", x, top, third, 50, capitals ? "Small Letters" : "Capitals", size: 18)) t.Capitals = !capitals;
        if (g.Button("K.space", x + third + gap, top, key * 2 + gap, 50, "Space", pad: UiPadButton.FaceTop, size: 18)) TypeLetter(' ');
        if (g.Button("K.delete", x + third + key * 2 + gap * 3, top, key * 2 + gap, 50, "Delete", pad: UiPadButton.FaceLeft, size: 18)) DeleteLetter();
        if (g.Button("K.done", x + iw - third, top, third, 50, "Done", GameLook.Look.Main, pad: UiPadButton.Menu, size: 19)) FinishLetters(keep: true);
        ui.EndChild();
    }
}
