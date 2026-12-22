using System.Text;
using XRay.Content.Core;

namespace XRay.Content.Internal.Markup;

/// <summary>
/// Text a program wrote for a terminal, as a terminal shows it: escape sequences are dropped, and a carriage return
/// goes back to the start of the line, so what follows overwrites what was there, column by column. Ported from Rust
/// <c>JupyterExtractor::terminal_text</c>.
/// </summary>
internal static class TerminalText
{
    /// <summary>The second column of a wide character.</summary>
    private const int Tail = -1;

    public static string Render(string text)
    {
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        int control = text.AsSpan().IndexOfAny('\r', '\u001B', '\u009B');
        if (control < 0) return text;

        // The lines before the first control are what they are.
        int start = text.LastIndexOf('\n', control) + 1;
        var output = new StringBuilder(text, 0, start, text.Length);
        var line = new List<int>();
        var marks = new Dictionary<int, string>();
        int column = 0;

        void Flush()
        {
            for (int i = 0; i < line.Count; i++)
            {
                if (line[i] == Tail) continue;
                output.Append(char.ConvertFromUtf32(line[i]));
                if (marks.TryGetValue(i, out var joined)) output.Append(joined);
            }
            line.Clear();
            marks.Clear();
            column = 0;
        }

        for (int i = start; i < text.Length;)
        {
            Cancel.Every(i, 0xFFF);
            char c = text[i];
            if (c == '\r') { column = 0; i++; continue; }
            if (c == '\n') { Flush(); output.Append('\n'); i++; continue; }
            if (c is '\u001B' or '\u009B') { i = SkipEscape(text, i); continue; }

            if (!Rune.TryGetRuneAt(text, i, out var rune)) rune = Rune.ReplacementChar;
            i += char.IsHighSurrogate(c) && rune != Rune.ReplacementChar ? 2 : 1;
            int width = rune.IsAscii ? 1 : MarkupHelpers.DisplayWidth(rune);
            if (width == 0 && column > 0)
            {
                // A combining mark has no column: it joins the character before it.
                int at = line[column - 1] == Tail ? column - 2 : column - 1;
                marks[at] = marks.GetValueOrDefault(at) is { Length: < 64 } joined ? joined + rune : marks.GetValueOrDefault(at) ?? rune.ToString();
                continue;
            }

            width = Math.Max(1, width);
            // Overwriting the first column of a wide character blanks its second.
            if (column + width < line.Count && line[column + width] == Tail) line[column + width] = ' ';
            for (int k = column; k < column + width; k++)
            {
                int cell = k == column ? rune.Value : Tail;
                if (k == line.Count) line.Add(cell);
                else { line[k] = cell; marks.Remove(k); }
            }
            column += width;
        }
        Flush();
        return output.ToString();
    }

    /// <summary>The index after the escape sequence at <paramref name="i"/>.</summary>
    private static int SkipEscape(string text, int i)
    {
        bool csi = text[i++] == '\u009B';
        if (!csi)
        {
            if (i >= text.Length || text[i] is < '@' or > '_') return i;
            char kind = text[i++];
            if (kind == ']')
            {
                // An operating system command ends at BEL or at `ESC \`.
                while (i < text.Length && text[i] != '\a' && !(text[i] == '\u001B' && i + 1 < text.Length && text[i + 1] == '\\')) i++;
                return i >= text.Length ? i : i + (text[i] == '\a' ? 1 : 2);
            }
            csi = kind == '[';
        }
        if (!csi) return i;
        while (i < text.Length && text[i] is < '@' or > '~') i++;
        return Math.Min(i + 1, text.Length);
    }
}
