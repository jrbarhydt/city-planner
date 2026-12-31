using System.Text;
using Kiln;

namespace CityPlanner;

/// <summary>Names that players give, and how long texts may get in messages.</summary>
internal static class Names
{
    // In bytes. Letters outside English take two or three each.
    public const int MaxPartSent = 160, MaxStyleSent = 400, MaxTextSent = 1200;

    /// <summary>The most letters in the name of one road, canal, bridge or plot.</summary>
    public const int MaxForPiece = 32;

    /// <summary>The name of one of them as it is kept. Nothing: it goes by its number.</summary>
    public static string OfPiece(string typed) => Cut(Clean(typed), MaxForPiece);

    /// <summary>A name as it can be kept: "::" divides what is kept, so no two colons in a row and none at the ends.</summary>
    public static string Clean(string name)
    {
        var made = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            var next = c is '\n' or '\r' or '\t' ? ' ' : c;
            if (next == ':' && made.Length > 0 && made[^1] == ':') continue;
            made.Append(next);
        }
        return made.ToString().Trim(':', ' ');
    }

    /// <summary>At most this many characters, and never half of one.</summary>
    public static string Cut(string text, int max)
    {
        if (text.Length <= max) return text;
        return text[..(char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)].TrimEnd();
    }

    /// <summary>Writes a text that the other side reads with the same limit.</summary>
    public static NetWriter Text(this NetWriter w, string text, int maxBytes)
    {
        int bytes = 0, end = 0;
        foreach (var letter in text.EnumerateRunes())
        {
            bytes += letter.Utf8SequenceLength;
            if (bytes > maxBytes) break;
            end += letter.Utf16SequenceLength;
        }
        return w.String(text[..end]);
    }
}
