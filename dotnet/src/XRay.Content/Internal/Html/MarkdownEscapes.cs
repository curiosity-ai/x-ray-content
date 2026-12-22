using System.Text;

namespace XRay.Content.Internal.Html;

/// <summary>
/// The characters of running text a Markdown reader would take for markup. Port of html-to-markdown-rs
/// <c>text.rs::escape</c> with every optional escape off, and <c>converter/utility/escaping{,/block}.rs</c>.
/// </summary>
internal static class MarkdownEscapes
{
    private const int MaxEntityName = 32;

    /// <summary>The longest line prefix read back for a list marker; a longer one is text.</summary>
    private const int MaxPrefix = 256;

    private static bool IsPunctuation(char c) => c < 128 && char.IsPunctuation(c) || c is '$' or '+' or '<' or '=' or '>' or '^' or '`' or '|' or '~';

    /// <summary>Escapes a backslash that would escape what follows it, a tag and a character reference.</summary>
    internal static string Text(string text, bool asterisks = false)
    {
        if (text.AsSpan().IndexOfAny("\\<&") < 0 && !(asterisks && text.Contains('*'))) return text;
        var escaped = new StringBuilder(text.Length + 8);
        for (int i = 0; i < text.Length; i++)
        {
            bool needs = text[i] switch
            {
                '\\' => i + 1 >= text.Length || text[i + 1] is '\n' or '\r' || IsPunctuation(text[i + 1]),
                '<' => OpensTag(text, i),
                '&' => OpensReference(text, i),
                '*' => asterisks,
                _ => false,
            };
            if (needs) escaped.Append('\\');
            escaped.Append(text[i]);
        }
        return escaped.ToString();
    }

    private static bool OpensTag(string text, int at)
    {
        var rest = text.AsSpan(at + 1);
        if (rest.IsEmpty) return false;
        switch (rest[0])
        {
            case '?': return true;
            case '!':
                return rest.StartsWith("!--") || rest.StartsWith("![CDATA[") || rest.Length > 1 && char.IsAsciiLetter(rest[1]);
        }
        bool closing = rest[0] == '/';
        if (closing) rest = rest[1..];
        if (rest.IsEmpty || !char.IsAsciiLetter(rest[0])) return false;
        int end = 1;
        while (end < rest.Length && (char.IsAsciiLetterOrDigit(rest[end]) || rest[end] == '-')) end++;
        return end < rest.Length && (rest[end] is '>' or ' ' or '\t' or '\n' or '\r' or '\f' || rest[end] == '/' && !closing);
    }

    private static bool OpensReference(string text, int at)
    {
        int start = at + 1, end = start;
        if (start < text.Length && text[start] == '#')
        {
            start++;
            bool hex = start < text.Length && text[start] is 'x' or 'X';
            if (hex) start++;
            end = start;
            while (end < text.Length && (hex ? char.IsAsciiHexDigit(text[end]) : char.IsAsciiDigit(text[end]))) end++;
            return end > start && end < text.Length && text[end] == ';';
        }
        while (end < text.Length && end - start <= MaxEntityName && char.IsAsciiLetterOrDigit(text[end])) end++;
        if (end == start || end - start > MaxEntityName || end >= text.Length || text[end] != ';') return false;
        string reference = text.Substring(at, end + 1 - at);
        return HtmlReferences.Text(reference) != reference;
    }

    /// <summary>A link's label: brackets that would end it or open a link of their own, and a line that would open a block.</summary>
    internal static string LinkLabel(string text) => ContinuationLines(Brackets(text));

    /// <summary>An image's alt text, which is text and not markup; a blank line in it becomes a character reference.</summary>
    internal static string ImageAlt(string text)
    {
        string escaped = Text(text);
        if (text.Contains('\n'))
        {
            var lines = escaped.Split('\n');
            var joined = new StringBuilder(escaped.Length + 8);
            for (int i = 0; i < lines.Length; i++)
            {
                joined.Append(lines[i]);
                if (i + 1 < lines.Length) joined.Append(i + 2 < lines.Length && lines[i + 1].AsSpan().Trim(" \t").IsEmpty ? "&#10;" : "\n");
            }
            escaped = joined.ToString();
        }
        return LinkLabel(escaped);
    }

    private static string Brackets(string text)
    {
        if (text.AsSpan().IndexOfAny('[', ']') < 0) return text;
        var marks = new HashSet<int>();
        var open = new Stack<int>();
        int backslashes = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\\') { backslashes++; continue; }
            bool escaped = backslashes % 2 == 1;
            backslashes = 0;
            if (escaped) continue;
            if (c == '[') open.Push(i);
            else if (c == ']')
            {
                if (!open.TryPop(out int start)) marks.Add(i);
                else if (i + 1 < text.Length && text[i + 1] is '(' or '[' && !(start > 0 && text[start - 1] == '!'))
                {
                    marks.Add(start);
                    marks.Add(i);
                }
            }
        }
        marks.UnionWith(open);
        if (marks.Count == 0) return text;
        var result = new StringBuilder(text.Length + marks.Count);
        for (int i = 0; i < text.Length; i++)
        {
            if (marks.Contains(i)) result.Append('\\');
            result.Append(text[i]);
        }
        return result.ToString();
    }

    private static string ContinuationLines(string text)
    {
        if (!text.Contains('\n')) return text;
        var lines = text.Split('\n');
        for (int i = 1; i < lines.Length; i++)
            if (OpenerInLine(lines[i], fresh: false) is { } at) lines[i] = lines[i].Insert(at, "\\");
        return string.Join('\n', lines);
    }

    /// <summary>A run of <c>#</c> that ends a heading's text would close the heading.</summary>
    internal static string Heading(string text)
    {
        int run = text.AsSpan().TrimEnd('#').Length;
        return run < text.Length && (run == 0 || text[run - 1] is ' ' or '\t') ? text.Insert(run, "\\") : text;
    }

    /// <summary>Whether a line would open a block in the middle of a paragraph.</summary>
    internal static bool LineOpensBlock(string line) => OpenerInLine(line, fresh: false) is not null;

    /// <summary>
    /// Escapes the marker the text written from <paramref name="from"/> opens a block with, when it starts a
    /// paragraph or a list item (<c>escape_block_start</c>).
    /// </summary>
    internal static void BlockStart(StringBuilder buffer, int from, bool inListItem, bool followedByInline)
    {
        int at = from;
        while (at > 0 && buffer[at - 1] is ' ' or '\t') at--;
        if (at > 0 && (char.IsAsciiLetter(buffer[at - 1]) || buffer[at - 1] == '\f')) return;

        int lineStart = from;
        while (lineStart > 0 && buffer[lineStart - 1] != '\n')
            if (from - --lineStart > MaxPrefix) return;
        string prefix = buffer.ToString(lineStart, from - lineStart);
        int start;
        if (inListItem) start = ItemContentStart(prefix) is { } offset ? lineStart + offset : from;
        else if (prefix.AsSpan().Trim().IsEmpty || IsUnfinishedMarker(prefix)) start = lineStart;
        else return;

        string line = FirstLine(buffer, start);
        if (followedByInline && OpenerInLine(line + "x", fresh: true) is null) return;
        if (ContinuesParagraph(buffer, from)) return;
        if (OpenerInLine(line, fresh: true) is { } opener) buffer.Insert(start + opener, "\\");
    }

    /// <summary>
    /// Escapes the marker that would interrupt the paragraph the text written from <paramref name="from"/> goes on
    /// with on a new line (<c>escape_continuation_line_start</c>).
    /// </summary>
    internal static void ContinuationLineStart(StringBuilder buffer, int from)
    {
        if (ContinuesParagraph(buffer, from) && OpenerInLine(FirstLine(buffer, from), fresh: false) is { } at) buffer.Insert(from + at, "\\");
    }

    /// <summary>Whether the text before a position ends a line that holds something.</summary>
    private static bool ContinuesParagraph(StringBuilder buffer, int from)
    {
        int at = from;
        while (at > 0 && buffer[at - 1] is ' ' or '\t') at--;
        if (at == 0 || buffer[at - 1] != '\n') return false;
        for (at -= 2; at >= 0 && buffer[at] != '\n'; at--)
            if (!char.IsWhiteSpace(buffer[at])) return true;
        return false;
    }

    private static string FirstLine(StringBuilder buffer, int from)
    {
        int end = from;
        while (end < buffer.Length && buffer[end] != '\n') end++;
        return buffer.ToString(from, end - from);
    }

    private static bool IsUnfinishedMarker(string prefix)
    {
        var (length, column) = Indent(prefix);
        int digits = Digits(prefix, length);
        return column < 4 && digits is >= 1 and <= 9 && length + digits + 1 == prefix.Length && prefix[^1] is '.' or ')';
    }

    /// <summary>Where the content after the list markers of a line starts.</summary>
    private static int? ItemContentStart(string line)
    {
        int at = Indent(line).Length;
        bool found = false;
        while (at < line.Length)
        {
            int marker = 1;
            if (line[at] is not ('-' or '*' or '+'))
            {
                int digits = Digits(line, at);
                if (digits == 0 || at + digits >= line.Length || line[at + digits] is not ('.' or ')')) break;
                marker = digits + 1;
            }
            int next = at + marker;
            while (next < line.Length && line[next] is ' ' or '\t') next++;
            if (next == at + marker) break;
            found = true;
            at = next;
        }
        return found ? at : null;
    }

    private static int Digits(string text, int from)
    {
        int end = from;
        while (end < text.Length && char.IsAsciiDigit(text[end])) end++;
        return end - from;
    }

    private static (int Length, int Column) Indent(string line)
    {
        int length = 0, column = 0;
        for (; length < line.Length && line[length] is ' ' or '\t'; length++)
            column += line[length] == ' ' ? 1 : 4 - column % 4;
        return (length, column);
    }

    /// <summary>Where the marker that opens a block stands in a line; null when the line opens none.</summary>
    private static int? OpenerInLine(string line, bool fresh)
    {
        var (indent, column) = Indent(line);
        if (column >= 4 || indent >= line.Length) return null;
        string rest = indent == 0 ? line : line[indent..];
        int? at = fresh ? FreshOpener(rest) : Opener(rest);
        return at + indent;
    }

    /// <summary>At the start of a paragraph a tag and a line of <c>=</c> open nothing, and any number starts a list.</summary>
    private static int? FreshOpener(string rest)
    {
        if (rest[0] is not ('<' or '=') && Opener(rest) is { } at) return at;
        int delimiter = 0;
        if (rest[0] is not ('-' or '*' or '+'))
        {
            delimiter = Digits(rest, 0);
            if (delimiter is 0 or > 9 || delimiter >= rest.Length || rest[delimiter] is not ('.' or ')')) return null;
        }
        return delimiter + 1 == rest.Length || rest[delimiter + 1] is ' ' or '\t' ? delimiter : null;
    }

    private static int? Opener(string rest)
    {
        char c = rest[0];
        bool opens = c switch
        {
            '>' => true,
            '#' => IsHeading(rest),
            '`' or '~' => IsFence(rest),
            '=' => IsUnderline(rest),
            '-' => IsUnderline(rest) || IsRule(rest) || IsBullet(rest),
            '*' => IsRule(rest) || IsBullet(rest),
            '+' => IsBullet(rest),
            '_' => IsRule(rest),
            '<' => OpensHtmlBlock(rest),
            _ => false,
        };
        if (opens) return 0;
        // Only a list that starts at one interrupts a paragraph.
        int digits = Digits(rest, 0);
        return digits is >= 1 and <= 9 && rest[digits - 1] == '1' && rest.AsSpan(0, digits - 1).IndexOfAnyExcept('0') < 0
            && digits + 2 < rest.Length && rest[digits] is '.' or ')' && rest[digits + 1] is ' ' or '\t'
            && !rest.AsSpan(digits + 2).Trim().IsEmpty
            ? digits
            : null;
    }

    private static bool IsHeading(string rest)
    {
        int hashes = rest.Length - rest.AsSpan().TrimStart('#').Length;
        return hashes <= 6 && (hashes == rest.Length || rest[hashes] is ' ' or '\t' or '\r');
    }

    private static bool IsFence(string rest)
    {
        int run = rest.Length - rest.AsSpan().TrimStart(rest[0]).Length;
        return run >= 3 && (rest[0] != '`' || rest.IndexOf('`', run) < 0);
    }

    private static bool IsUnderline(string rest) => rest.AsSpan().TrimEnd().IndexOfAnyExcept(rest[0]) < 0;

    private static bool IsRule(string rest)
    {
        int count = 0;
        foreach (char c in rest)
        {
            if (c == rest[0]) count++;
            else if (c is not (' ' or '\t' or '\r')) return false;
        }
        return count >= 3;
    }

    private static bool IsBullet(string rest) => rest.Length > 2 && rest[1] is ' ' or '\t' && !rest.AsSpan(2).Trim().IsEmpty;

    private static bool OpensHtmlBlock(string rest)
    {
        var after = rest.AsSpan(1);
        if (after.StartsWith("!--") || after.StartsWith("?") || after.StartsWith("![CDATA[") || after.Length > 1 && after[0] == '!' && char.IsAsciiLetter(after[1]))
            return true;
        bool closing = after.StartsWith("/");
        if (closing) after = after[1..];
        int end = 0;
        while (end < after.Length && char.IsAsciiLetterOrDigit(after[end])) end++;
        if (end == 0) return false;
        var tail = after[end..];
        if (!(tail.IsEmpty || tail[0] == '>' || tail.StartsWith("/>") || char.IsWhiteSpace(tail[0]))) return false;
        string name = after[..end].ToString().ToLowerInvariant();
        return BlockTags.Contains(name) || !closing && name is "pre" or "script" or "style" or "textarea";
    }

    private static readonly HashSet<string> BlockTags = new(StringComparer.Ordinal)
    {
        "address", "article", "aside", "base", "basefont", "blockquote", "body", "caption", "center", "col", "colgroup",
        "dd", "details", "dialog", "dir", "div", "dl", "dt", "fieldset", "figcaption", "figure", "footer", "form", "frame",
        "frameset", "h1", "h2", "h3", "h4", "h5", "h6", "head", "header", "hr", "html", "iframe", "legend", "li", "link",
        "main", "menu", "menuitem", "nav", "noframes", "ol", "optgroup", "option", "p", "param", "search", "section",
        "summary", "table", "tbody", "td", "tfoot", "th", "thead", "title", "tr", "track", "ul",
    };
}
