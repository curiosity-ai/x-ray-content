using System.Text;

namespace XRay.Content.Internal.Commonmark;

/// <summary>
/// Moves the first row of a table that opens a list item onto the item's marker line. The writer leaves
/// a blank line between the two, and an item that begins with one blank line and then another holds
/// nothing. Port of <c>crates/xberg/src/rendering/markdown/table_item_marker.rs</c>.
/// </summary>
internal static class TableItemMarker
{
    public static string Join(string input)
    {
        if (!input.Contains('|')) return input;

        string[] lines = input.Split('\n');
        var output = new List<string>(lines.Length);
        (char Char, int Length)? fence = null;
        bool changed = false;
        for (int i = 0; i < lines.Length; i++)
        {
            Cancel.Every(i, 0xFFF);
            string line = lines[i];
            fence = NextFenceState(fence, line);
            if (fence is null && i + 2 < lines.Length && RowOnMarker(line, lines[i + 1], lines[i + 2]) is { } joined)
            {
                output.Add(joined);
                changed = true;
                i += 2;
                continue;
            }
            output.Add(line);
        }
        return changed ? string.Join('\n', output) : input;
    }

    private static int Run(ReadOnlySpan<char> text, char c)
    {
        int length = text.IndexOfAnyExcept(c);
        return length < 0 ? text.Length : length;
    }

    /// <summary>The code fence that is open after <paramref name="line"/>.</summary>
    private static (char, int)? NextFenceState((char Char, int Length)? fence, string line)
    {
        if (fence is { } open)
        {
            var body = line.AsSpan().TrimStart(" >");
            int run = Run(body, open.Char);
            return run >= open.Length && body[run..].IsWhiteSpace() ? null : fence;
        }

        var content = line.AsSpan(ContainersLength(line));
        foreach (char c in "`~")
        {
            int run = Run(content, c);
            if (run >= 3 && (c == '~' || !content[run..].Contains('`'))) return (c, run);
        }
        return null;
    }

    private static int ContainersLength(string line) => ReadContainers(line, null, out _);

    /// <summary>
    /// The length of the quote markers, list markers and indentation that open a line, whether the last
    /// of them is a list marker, and the prefix a continuation line of the innermost item carries.
    /// </summary>
    private static int ReadContainers(string line, StringBuilder? continuation, out bool endsInMarker)
    {
        bool EndsAt(int index) => index == line.Length || line[index] == ' ';

        endsInMarker = false;
        int i = 0;
        while (i < line.Length)
        {
            int digits = 0;
            while (digits < 10 && i + digits < line.Length && char.IsAsciiDigit(line[i + digits])) digits++;

            int marker = 0;
            if (line[i] is '-' or '*' or '+' && EndsAt(i + 1)) marker = 1;
            else if (digits is >= 1 and <= 9 && i + digits < line.Length && line[i + digits] is '.' or ')' && EndsAt(i + digits + 1))
                marker = digits + 1;

            if (marker > 0)
            {
                continuation?.Append(' ', marker);
                endsInMarker = true;
                i += marker;
            }
            else if (line[i] is ' ' or '>')
            {
                continuation?.Append(line[i]);
                endsInMarker &= line[i] == ' ';
                i++;
            }
            else
            {
                break;
            }
        }
        return i;
    }

    private static string? RowOnMarker(string marker, string blank, string row)
    {
        if (!marker.EndsWith(' ') || !row.Contains('|')) return null;
        var continuation = new StringBuilder();
        if (ReadContainers(marker, continuation, out bool endsInMarker) != marker.Length || !endsInMarker) return null;

        string prefix = continuation.ToString();
        if (blank.TrimEnd() != prefix.TrimEnd() || !row.StartsWith(prefix, StringComparison.Ordinal)) return null;
        return row.Length > prefix.Length && row[prefix.Length] == '|' ? marker + row[prefix.Length..] : null;
    }
}
