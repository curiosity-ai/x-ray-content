// Ported from crates/xberg/src/extractors/rtf/parser/mod.rs and parser/formatting_extract.rs
// The types the RTF passes share, the formatting spans, and the annotations made from them.
// All byte offsets are UTF-8 byte offsets into the extracted text (matching Rust).

using XRay.Content.Core;
using XRay.Content.Types;

namespace XRay.Content.Internal.Rtf;

/// <summary>Metadata for a single paragraph extracted from RTF.</summary>
internal sealed class ParagraphMeta
{
    public byte HeadingLevel;       // 1-based heading level; 0 = not a heading
    public byte? ListLevel;         // list nesting level (0-based); null = not a list item
    public ushort? ListId;          // \lsN list override id
    public bool IsTable;            // table-row placeholder
    public bool Ordered;            // ordered (numbered/lettered) list item
}

/// <summary>The character formatting in force at one point of the document.</summary>
internal readonly record struct RtfCharFormat(bool Bold, bool Italic, bool Underline, bool Strikethrough, ushort ColorIndex);

/// <summary>A formatting span (byte offsets into the output text).</summary>
internal readonly record struct RtfFormattingSpan(int Start, int End, RtfCharFormat Format);

/// <summary>RTF formatting metadata extracted alongside text.</summary>
internal sealed class RtfFormattingData
{
    public List<RtfFormattingSpan> Spans = new();
    public List<string> ColorTable = new();
    public List<(int Start, int End, string Url)> Hyperlinks = new();

    /// <summary>
    /// Each footnote in reading order: where its reference stands in the text, if it has one, and its body.
    /// </summary>
    public List<(int? Offset, string Text)> Footnotes = new();
}

/// <summary>What <see cref="RtfTextPass"/> reads out of a document.</summary>
internal sealed class RtfTextResult
{
    public string Text = "";
    public List<Table> Tables = new();
    public List<RtfImage> Images = new();
    public List<ParagraphMeta> ParaMetas = new();
    public RtfFormattingData Formatting = new();
}

/// <summary>
/// Tracks formatting during the text pass, so that the offsets of a span are those of the text it covers.
/// </summary>
internal sealed class RtfFormattingTracker
{
    private readonly List<RtfCharFormat> _stack = new();
    private readonly List<RtfFormattingSpan> _spans = new();
    private int _spanStart;

    public RtfCharFormat Format { get; private set; }

    public void Push() => _stack.Add(Format);

    public void Pop(int offset)
    {
        if (_stack.Count == 0) return;
        Set(offset, _stack[^1]);
        _stack.RemoveAt(_stack.Count - 1);
    }

    public void Set(int offset, RtfCharFormat format)
    {
        if (format == Format) return;
        CloseSpan(offset);
        Format = format;
    }

    private void CloseSpan(int offset)
    {
        if (offset > _spanStart) _spans.Add(new RtfFormattingSpan(_spanStart, offset, Format));
        _spanStart = offset;
    }

    /// <summary>
    /// The spans in the offsets of the normalized text. Sibling groups such as <c>{\b pre}{\b fix}</c> close and
    /// reopen the same format, so touching spans of one format become one: the renderer would write
    /// <c>**pre****fix**</c> for two.
    /// </summary>
    public List<RtfFormattingSpan> Finish(int offset, List<(int Old, int New)> mapping)
    {
        CloseSpan(offset);
        var merged = new List<RtfFormattingSpan>(_spans.Count);
        foreach (var span in _spans)
        {
            var mapped = span with
            {
                Start = RtfFormatting.MapOffset(mapping, span.Start),
                End = RtfFormatting.MapOffset(mapping, span.End),
            };
            if (mapped.Start >= mapped.End || mapped.Format == default) continue;
            if (merged.Count > 0 && merged[^1] is var last && last.End == mapped.Start && last.Format == mapped.Format)
                merged[^1] = last with { End = mapped.End };
            else
                merged.Add(mapped);
        }
        return merged;
    }
}

internal static class RtfParser
{
    /// <summary>The colors of the <c>\colortbl</c> group as <c>#rrggbb</c>; an empty entry is the automatic color.</summary>
    public static List<string> ParseColorTable(string content)
    {
        var colors = new List<string>();
        int start = content.IndexOf("{\\colortbl", StringComparison.Ordinal);
        if (start < 0) return colors;

        string body = BalancedGroup(content, start)["{\\colortbl".Length..];
        foreach (var rawEntry in body.Split(';'))
        {
            string entry = rawEntry.Trim();
            if (entry.Length == 0)
            {
                colors.Add("");
                continue;
            }

            byte r = 0, g = 0, b = 0;
            foreach (var rawPart in entry.Split('\\'))
            {
                string part = rawPart.Trim();
                if (part.StartsWith("red", StringComparison.Ordinal)) byte.TryParse(part.AsSpan(3), out r);
                else if (part.StartsWith("green", StringComparison.Ordinal)) byte.TryParse(part.AsSpan(5), out g);
                else if (part.StartsWith("blue", StringComparison.Ordinal)) byte.TryParse(part.AsSpan(4), out b);
            }
            colors.Add($"#{r:x2}{g:x2}{b:x2}");
        }
        return colors;
    }

    /// <summary>The group that opens at <paramref name="start"/>, without its closing brace.</summary>
    public static string BalancedGroup(string content, int start)
    {
        int depth = 0;
        for (int i = start; i < content.Length; i++)
        {
            Cancel.Every(i, 0xFFFF);
            if (content[i] == '{') depth++;
            else if (content[i] == '}' && --depth == 0) return content[start..i];
        }
        return content[start..];
    }

    /// <summary>
    /// The address a <c>\fldinst</c> instruction links to: the first argument of <c>HYPERLINK</c>, and the bookmark
    /// its <c>\l</c> switch names.
    /// </summary>
    public static string? HyperlinkUrl(string instruction)
    {
        var text = instruction.AsSpan().Trim();
        if (!text.StartsWith("HYPERLINK", StringComparison.Ordinal)) return null;
        text = text["HYPERLINK".Length..].TrimStart();

        string url = text.Length > 0 && text[0] != '\\' ? Argument(ref text) : "";
        while (text.Length > 1 && text[0] == '\\')
        {
            char name = text[1];
            text = text[2..].TrimStart();
            string value = name is 'l' or 'o' or 't' && text.Length > 0 && text[0] != '\\' ? Argument(ref text) : "";
            if (name == 'l' && value.Length > 0) url += "#" + value;
        }
        return url.Length == 0 ? null : url;

        static string Argument(ref ReadOnlySpan<char> rest)
        {
            bool quoted = rest[0] == '"';
            if (quoted) rest = rest[1..];
            int end = rest.IndexOf(quoted ? '"' : ' ');
            if (end < 0) end = rest.Length;
            string argument = rest[..end].Trim().ToString();
            rest = rest[Math.Min(end + 1, rest.Length)..].TrimStart();
            return argument;
        }
    }

    /// <summary>
    /// The spans and links that overlap the bytes from <paramref name="paraStart"/> to
    /// <paramref name="paraEnd"/>, in offsets of that range.
    /// </summary>
    public static List<TextAnnotation> SpansToAnnotations(int paraStart, int paraEnd, RtfFormattingData formatting)
    {
        var annotations = new List<TextAnnotation>();
        var spans = formatting.Spans;
        for (int i = FirstEndingAfter(spans.Count, k => spans[k].End, paraStart); i < spans.Count && spans[i].Start < paraEnd; i++)
        {
            var span = spans[i];
            uint start = (uint)(Math.Max(span.Start, paraStart) - paraStart);
            uint end = (uint)(Math.Min(span.End, paraEnd) - paraStart);
            if (start >= end) continue;

            void Add(AnnotationKind kind) => annotations.Add(new TextAnnotation { Start = start, End = end, Kind = kind });
            if (span.Format.Bold) Add(AnnotationKind.Bold);
            if (span.Format.Italic) Add(AnnotationKind.Italic);
            if (span.Format.Underline) Add(new AnnotationKind { Which = AnnotationKind.Tag.Underline });
            if (span.Format.Strikethrough) Add(new AnnotationKind { Which = AnnotationKind.Tag.Strikethrough });
            if (span.Format.ColorIndex > 0 && span.Format.ColorIndex < formatting.ColorTable.Count
                && formatting.ColorTable[span.Format.ColorIndex] is { Length: > 0 } color && color != "#000000")
                Add(new AnnotationKind { Which = AnnotationKind.Tag.Color, Value = color });
        }

        var links = formatting.Hyperlinks;
        for (int i = FirstEndingAfter(links.Count, k => links[k].End, paraStart); i < links.Count && links[i].Start < paraEnd; i++)
        {
            uint start = (uint)(Math.Max(links[i].Start, paraStart) - paraStart);
            uint end = (uint)(Math.Min(links[i].End, paraEnd) - paraStart);
            if (start < end)
                annotations.Add(new TextAnnotation { Start = start, End = end, Kind = new AnnotationKind { Which = AnnotationKind.Tag.Link, Url = links[i].Url, Title = null } });
        }

        return annotations;
    }

    /// <summary>Spans and links are in text order, so the first one of a paragraph is searched for.</summary>
    private static int FirstEndingAfter(int count, Func<int, int> end, int offset)
    {
        int low = 0, high = count;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (end(middle) <= offset) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    /// <summary>
    /// The binary payload of each <c>\binN</c>, written as hexadecimal digits. A payload is arbitrary bytes, which the
    /// decoding of the document as text would change, and which may hold braces and backslashes.
    /// </summary>
    public static byte[]? ExpandBinaryPayloads(ReadOnlySpan<byte> content, SecurityBudget budget)
    {
        MemoryStream? output = null;
        int copied = 0, index = 0;
        while (true)
        {
            Cancel.ThrowIfRequested();
            int found = content[index..].IndexOf("\\bin"u8);
            if (found < 0) break;
            index += found;

            int backslashes = 0;
            while (index - backslashes > copied && content[index - backslashes - 1] == '\\') backslashes++;
            int cursor = index + 4;
            long count = 0;
            while (cursor < content.Length && content[cursor] is >= (byte)'0' and <= (byte)'9' && count <= int.MaxValue)
                count = count * 10 + (content[cursor++] - '0');
            bool counted = cursor > index + 4;
            if (cursor < content.Length && content[cursor] == ' ') cursor++;
            if (backslashes % 2 == 1 || !counted || count > content.Length - cursor)
            {
                index += backslashes % 2 == 1 ? 1 : 4;
                continue;
            }

            budget.AccountText((int)count);
            output ??= new MemoryStream(content.Length);
            output.Write(content[copied..index]);
            output.WriteByte((byte)' ');
            foreach (byte value in content.Slice(cursor, (int)count))
            {
                output.WriteByte((byte)"0123456789abcdef"[value >> 4]);
                output.WriteByte((byte)"0123456789abcdef"[value & 15]);
            }
            copied = index = cursor + (int)count;
        }

        output?.Write(content[copied..]);
        return output?.ToArray();
    }
}
