using System.Text;
using XRay.Content.Types;

namespace XRay.Content.Rendering;

/// <summary>
/// Text as Djot: inline markup, and the escapes that keep source text from opening a block or an
/// attribute. Port of the text half of <c>crates/xberg/src/rendering/djot.rs</c>.
/// </summary>
internal static class DjotText
{
    /// <summary>Annotated text at the start of a block.</summary>
    public static string Annotated(string text, IReadOnlyList<TextAnnotation> annotations) =>
        EscapeBlockPrefix(Inline(text, annotations));

    /// <summary>Text on several lines, none of which may open a block.</summary>
    public static string EscapeLines(string text)
    {
        var escaped = new StringBuilder(text.Length);
        int start = 0;
        while (start < text.Length)
        {
            int end = text.IndexOf('\n', start);
            end = end < 0 ? text.Length : end + 1;
            escaped.Append(EscapeBlockPrefix(text[start..end]));
            start = end;
        }
        return escaped.ToString();
    }

    /// <summary>
    /// The text of a title or heading. It stands after its <c>#</c> marks, so it opens no block, but a
    /// leading <c>{</c> still opens an attribute unless it starts a mark this writer made.
    /// </summary>
    public static string Heading(string text, IReadOnlyList<TextAnnotation> annotations)
    {
        string inline = Inline(text, annotations);
        if (!inline.AsSpan().TrimStart().StartsWith("{") || OpensWithMark(text, annotations)) return inline;
        string escaped = EscapeBlockPrefix(inline);
        int at = 0;
        while (at < escaped.Length && char.IsWhiteSpace(escaped[at])) at++;
        return at < escaped.Length && escaped[at] == '{' ? escaped.Insert(at, "\\") : escaped;
    }

    private static bool OpensWithMark(string text, IReadOnlyList<TextAnnotation> annotations)
    {
        // Text loses its control characters, so a NUL at the start can only be the one written here.
        string probe = InlineWith(text, annotations, (span, kind) =>
            kind.Which is AnnotationKind.Tag.Strikethrough or AnnotationKind.Tag.Highlight ? "\0" + Span(span, kind) : Span(span, kind));
        return probe.AsSpan().TrimStart().StartsWith("\0");
    }

    public static string Inline(string text, IReadOnlyList<TextAnnotation> annotations) => InlineWith(text, annotations, Span);

    private static string InlineWith(string text, IReadOnlyList<TextAnnotation> annotations, Func<string, AnnotationKind, string> markup) =>
        NestedInline.Render(
            text,
            annotations,
            (span, kind) => TexText.AnnotatedMath(span, kind) is { } math ? MathSpan(math.Tex, math.Display)
                : kind.Which == AnnotationKind.Tag.Code ? markup(span, kind)
                : null,
            markup,
            RenderCommon.NormalizeInlineText);

    private static string Span(string span, AnnotationKind kind) => kind.Which switch
    {
        AnnotationKind.Tag.Bold => $"*{span}*",
        AnnotationKind.Tag.Italic => $"_{span}_",
        AnnotationKind.Tag.Code => $"`{span}`",
        AnnotationKind.Tag.Strikethrough => $"{{-{span}-}}",
        AnnotationKind.Tag.Underline => $"[{span}]{{.underline}}",
        AnnotationKind.Tag.Subscript => $"~{span}~",
        AnnotationKind.Tag.Superscript => $"^{span}^",
        AnnotationKind.Tag.Highlight => $"{{={span}=}}",
        AnnotationKind.Tag.Link when LinkUrl.IsSafeLink(kind.Url ?? "") =>
            kind.Title is { } title ? $"[{span}]({kind.Url} \"{title}\")" : $"[{span}]({kind.Url})",
        _ => span,
    };

    private static string MathSpan(string tex, bool display)
    {
        int run = 0, longest = 0;
        foreach (char c in tex)
        {
            run = c == '`' ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }
        string fence = new('`', longest + 1);
        return (display ? "$$" : "$") + fence + (tex[0] == '`' ? " " : "") + tex + (tex[^1] == '`' ? " " : "") + fence;
    }

    /// <summary>A source label as literal text: a <c>*%1*</c> numbering format is not emphasis.</summary>
    public static string EscapeLabel(string label)
    {
        var escaped = new StringBuilder(label.Length);
        int dots = 0;
        foreach (char c in label)
        {
            char ch = c is '\r' or '\n' ? ' ' : c; // a line break would end the heading line
            dots = ch == '.' ? dots + 1 : 0;
            if (ch is '\\' or '`' or '*' or '_' or '~' or '^' or '[' or ']' or '{' or '}' or '<' || dots == 3)
            {
                escaped.Append('\\');
                dots = 0;
            }
            escaped.Append(ch);
        }
        return escaped.ToString();
    }

    /// <summary>A line of a source that carried no Djot markup, with every mark in it escaped.</summary>
    public static string LiteralRow(string text)
    {
        var (rowStart, rowEnd) = LiteralRowPrefix(text);
        var escaped = new StringBuilder(text.Length + 8);
        char previous = '\0';
        int dots = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            char next = i + 1 < text.Length ? text[i + 1] : '\0';
            bool escape = (i >= rowStart && i < rowEnd)
                || c is '\\' or '`' or '*' or '_' or '{' or '}' or '[' or ']' or '^' or '~' or '<' or '"' or '\''
                || (c == '.' && dots == 2)
                || (c == '-' && (previous == '-' || next == '-'))
                || (c == ':' && next != '\0' && !char.IsWhiteSpace(next))
                || (c is '+' or '=' or '-' && previous == '{');
            if (escape) escaped.Append('\\');
            escaped.Append(c);
            previous = c;
            dots = escape || c != '.' ? 0 : dots + 1;
        }
        return escaped.ToString();
    }

    private static (int Start, int End) LiteralRowPrefix(string line)
    {
        if (line.Length == 0) return (0, 0);
        int at = 0;
        if (char.IsAsciiLetterOrDigit(line[0]) || line[0] >= 0x80 || char.IsWhiteSpace(line[0]))
        {
            at = line.AsSpan().IndexOfAny('.', ')');
            if (at < 0 || !IsListLabel(line.AsSpan(0, at)) || (at + 1 < line.Length && !char.IsWhiteSpace(line[at + 1]))) return (0, 0);
        }
        else if (line[0] == '#')
        {
            int marks = Run(line, 0, '#');
            if (marks < line.Length && !char.IsWhiteSpace(line[marks])) return (0, 0); // a hashtag
        }
        return (at, at + Run(line, at, line[at]));
    }

    /// <summary>
    /// Escapes what would make the first line of a block of prose another kind of block: a heading, a
    /// list item, a quote, a fence, a table row, a definition or an attribute.
    /// </summary>
    private static string EscapeBlockPrefix(string text)
    {
        int lineEnd = text.IndexOf('\n');
        var line = lineEnd < 0 ? text.AsSpan() : text.AsSpan(0, lineEnd);
        int indent = 0;
        while (indent < line.Length && char.IsWhiteSpace(line[indent])) indent++;
        line = line[indent..];
        if (line.IsEmpty) return text;

        int prefixEnd = 0;
        while (prefixEnd < line.Length && !char.IsWhiteSpace(line[prefixEnd])) prefixEnd++;
        var prefix = line[..prefixEnd];
        if (!char.IsAsciiLetterOrDigit(prefix[0]) && prefix[0] >= 0x80
            || char.IsAsciiLetterOrDigit(prefix[0]) && prefix[^1] is not ('.' or ')'))
        {
            return text;
        }

        int escapeTo;
        if (line[0] == '{')
        {
            escapeTo = AttributesEnd(line);
            if (escapeTo == 0) return text;
        }
        else if (line[0] == '[')
        {
            // Escaping the bracket itself could make the label's own marks active.
            int close = line.IndexOf("]:");
            if (close <= 0) return text;
            string escapedLabel = text.Insert(indent + close + 1, "\\");
            return line[1] == '^' ? escapedLabel.Insert(indent + 1, "\\") : escapedLabel;
        }
        else if (IsThematicBreak(line))
        {
            escapeTo = line.Length;
        }
        else
        {
            char first = line[0];
            int run = Run(line, 0, first);
            bool followedByBlank = prefixEnd == run;
            escapeTo = first switch
            {
                '#' when followedByBlank => prefixEnd,
                '>' when prefixEnd == 1 => 1,
                '-' or '+' or '*' or ':' or '^' when prefixEnd == 1 => 1,
                '`' or '~' when run >= 3 && line[run..].IndexOf(first) < 0 => run,
                ':' when run >= 3 && IsDivClass(line[run..]) => run,
                '|' when line.TrimEnd() is [_, .., '|'] => 1,
                _ when IsListMarker(prefix) => prefixEnd,
                _ => 0,
            };
            if (escapeTo == 0) return text;
        }

        var escaped = new StringBuilder(text.Length + escapeTo);
        escaped.Append(text, 0, indent);
        bool alreadyEscaped = false;
        for (int i = indent; i < indent + escapeTo; i++)
        {
            char c = text[i];
            if (char.IsAscii(c) && (char.IsPunctuation(c) || char.IsSymbol(c)) && c != '\\' && !alreadyEscaped) escaped.Append('\\');
            escaped.Append(c);
            alreadyEscaped = c == '\\' && !alreadyEscaped;
        }
        return escaped.Append(text, indent + escapeTo, text.Length - indent - escapeTo).ToString();
    }

    private static int Run(ReadOnlySpan<char> text, int from, char c)
    {
        int end = from;
        while (end < text.Length && text[end] == c) end++;
        return end - from;
    }

    /// <summary>What may follow a div fence: nothing or one word.</summary>
    private static bool IsDivClass(ReadOnlySpan<char> rest) => rest.Trim().IndexOfAny(' ', '\t') < 0;

    private static bool IsThematicBreak(ReadOnlySpan<char> line)
    {
        int marks = 0;
        foreach (char c in line)
        {
            if (c is '*' or '-') marks++;
            else if (!char.IsWhiteSpace(c)) return false;
        }
        return marks >= 3;
    }

    private static bool IsListMarker(ReadOnlySpan<char> prefix)
    {
        if (prefix.Length < 2 || prefix[^1] is not ('.' or ')')) return false;
        bool open = prefix[0] == '(';
        if (open && prefix[^1] != ')') return false;
        return IsListLabel(prefix[(open ? 1 : 0)..^1]);
    }

    /// <summary>A decimal number, a single letter or a roman numeral: the labels Djot opens a list with.</summary>
    private static bool IsListLabel(ReadOnlySpan<char> label) =>
        !label.IsEmpty
        && (label.IndexOfAnyExceptInRange('0', '9') < 0
            || (label.Length == 1 && char.IsAsciiLetter(label[0]))
            || label.IndexOfAnyExcept("ivxlcdm") < 0
            || label.IndexOfAnyExcept("IVXLCDM") < 0);

    /// <summary>Where the attribute specifiers that start a line end; 0 when it starts with none.</summary>
    private static int AttributesEnd(ReadOnlySpan<char> line)
    {
        int end = 0;
        int at = 0;
        while (at < line.Length && line[at] == '{')
        {
            int close = AttributeEnd(line, at);
            if (close < 0) break;
            end = at = close;
            while (at < line.Length && char.IsWhiteSpace(line[at])) at++;
        }
        return end;
    }

    private static int AttributeEnd(ReadOnlySpan<char> line, int open)
    {
        static bool IsName(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or ':';

        int i = open + 1;
        while (i < line.Length)
        {
            char c = line[i];
            if (c == '}') return i + 1;
            if (char.IsWhiteSpace(c))
            {
                i++;
            }
            else if (c == '%')
            {
                int close = line[(i + 1)..].IndexOfAny('%', '}');
                if (close < 0) return -1;
                i += close + (line[i + 1 + close] == '%' ? 2 : 1);
            }
            else if (c is '.' or '#')
            {
                int start = ++i;
                while (i < line.Length && !char.IsWhiteSpace(line[i]) && line[i] != '}') i++;
                if (i == start) return -1;
            }
            else
            {
                int start = i;
                while (i < line.Length && IsName(line[i])) i++;
                if (i == start || i >= line.Length || line[i] != '=') return -1;
                i++;
                if (i < line.Length && line[i] == '"')
                {
                    i++;
                    while (i < line.Length && line[i] != '"') i += line[i] == '\\' ? 2 : 1;
                    if (i >= line.Length) return -1;
                    i++;
                }
                else
                {
                    start = i;
                    while (i < line.Length && IsName(line[i])) i++;
                    if (i == start) return -1;
                }
            }
        }
        return -1;
    }
}
