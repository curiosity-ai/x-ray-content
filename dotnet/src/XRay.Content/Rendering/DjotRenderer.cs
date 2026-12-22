using System.Text;
using XRay.Content.Core.Ocr;
using XRay.Content.Types;

namespace XRay.Content.Rendering;

/// <summary>
/// Renders an <see cref="InternalDocument"/> to Djot markup. Port of
/// <c>crates/xberg/src/rendering/djot.rs</c>.
/// </summary>
public static class DjotRenderer
{
    public static string Render(InternalDocument doc)
    {
        var footnotes = new FootnoteCollector(doc);
        var state = new RenderState();
        var sb = new StringBuilder(doc.Elements.Count * 80);

        // Where the text of the last block ends, while that block can take a footnote marker: a
        // reference follows the block that cites it.
        int? inlineBlockEnd = null;

        // An item is one line, and a block right after it would continue the item's paragraph.
        bool afterListItem = false;

        for (int i = 0; i < doc.Elements.Count; i++)
        {
            Cancel.Every(i, 0x3FF);
            var elem = doc.Elements[i];
            if (!RenderCommon.IsBodyElement(elem)) continue;

            var tag = elem.Kind.Tag;
            if (RenderCommon.IsContainerEnd(elem))
            {
                RenderCommon.HandleContainerEnd(elem.Kind, state);
                if (afterListItem && tag == ElementKindTag.ListEnd && state.ListDepth() == 0)
                {
                    RenderCommon.PushWithBq(sb, "\n", state.BlockquoteDepth());
                    afterListItem = false;
                }
                continue;
            }

            state.PopToDepth(elem.Depth);
            int quoteDepth = state.BlockquoteDepth();
            if (afterListItem && StartsABlock(tag))
            {
                RenderCommon.PushWithBq(sb, "\n", quoteDepth);
                afterListItem = false;
            }

            switch (tag)
            {
                case ElementKindTag.ListItem:
                    RenderCommon.PushWithBq(sb, ListItem(elem, state), quoteDepth);
                    afterListItem = true;
                    break;
                case ElementKindTag.Table:
                    if (elem.Kind.TableIndex < doc.Tables.Count)
                    {
                        var table = doc.Tables[(int)elem.Kind.TableIndex];
                        string text = table.Cells.Count > 0 ? RenderCommon.RenderTableDjot(CellsWithMarks(table)) : table.Markdown;
                        if (text.Trim().Length > 0) RenderCommon.PushWithBq(sb, text + "\n", quoteDepth);
                    }
                    break;
                case ElementKindTag.Image:
                    if (!PushImage(sb, doc, elem, quoteDepth)) continue;
                    break;
                case ElementKindTag.FootnoteRef:
                    if (!RenderCommon.HasInlineMarker(elem) && footnotes.RefNumber((uint)i) is { } number)
                    {
                        string marker = $"[^{number}]";
                        if (inlineBlockEnd is { } end)
                        {
                            sb.Insert(end, marker);
                            inlineBlockEnd = end + marker.Length;
                        }
                        else
                        {
                            RenderCommon.PushWithBq(sb, marker + "\n\n", quoteDepth);
                            inlineBlockEnd = BlockTextEnd(sb, quoteDepth);
                        }
                    }
                    break;
                case ElementKindTag.ListStart:
                    state.PushContainer(NestingKind.ListKind(elem.Kind.Ordered, 0), elem.Depth);
                    break;
                case ElementKindTag.QuoteStart:
                    state.PushContainer(NestingKind.BlockQuote, elem.Depth);
                    break;
                case ElementKindTag.GroupStart:
                    state.PushContainer(NestingKind.Group, elem.Depth);
                    break;
                default:
                    if (Block(elem, doc.SourceFormat == "xml") is { } block) RenderCommon.PushWithBq(sb, block, quoteDepth);
                    break;
            }

            switch (tag)
            {
                case ElementKindTag.Title or ElementKindTag.Heading or ElementKindTag.Paragraph or ElementKindTag.ListItem
                    or ElementKindTag.DefinitionTerm or ElementKindTag.DefinitionDescription or ElementKindTag.OcrText
                    when elem.Text.Length > 0:
                    inlineBlockEnd = BlockTextEnd(sb, quoteDepth);
                    break;
                case ElementKindTag.FootnoteRef or ElementKindTag.FootnoteDefinition or ElementKindTag.CommentRef
                    or ElementKindTag.CommentDefinition or ElementKindTag.Citation or ElementKindTag.PageBreak:
                    break;
                default:
                    inlineBlockEnd = null;
                    break;
            }
        }

        PushDefinitions(sb, doc, footnotes);

        if (doc.Annotations is { Count: > 0 } annotations)
        {
            string block = RenderCommon.RenderAnnotationsDjot(annotations);
            if (block.Length > 0)
            {
                if (HasText(sb)) sb.Append('\n');
                sb.Append(block);
            }
        }

        return RenderCommon.FinalizeOutput(sb.ToString());
    }

    private static bool HasText(StringBuilder sb)
    {
        for (int i = sb.Length - 1; i >= 0; i--)
            if (!char.IsWhiteSpace(sb[i])) return true;
        return false;
    }

    /// <summary>An element whose markup depends on nothing but itself; null when it writes nothing in the flow.</summary>
    private static string? Block(InternalElement elem, bool xml)
    {
        switch (elem.Kind.Tag)
        {
            case ElementKindTag.Title:
                return $"# {DjotText.Heading(elem.Text, elem.Annotations)}\n\n";
            case ElementKindTag.Heading:
            {
                string text = DjotText.Heading(elem.Text, elem.Annotations);
                if (elem.ListItemSourceLabel is { Length: > 0 } label) text = $"{DjotText.EscapeLabel(label)} {text}";
                if (xml && elem.Attributes is not null)
                {
                    foreach (string value in RenderCommon.ReadableXmlAttributeValues(elem.Attributes))
                        text += (text.Length > 0 && !text.EndsWith(' ') ? " " : "") + DjotText.EscapeLabel(value);
                }
                return $"{new string('#', elem.Kind.Level)} {text}\n\n";
            }
            case ElementKindTag.Paragraph:
                if (elem.Annotations.Count == 0 && elem.Attribute(InternalElement.MarkdownRowLinesAttribute) is not null)
                {
                    return string.Concat(RenderCommon.SplitLines(elem.Text)
                        .Select(line => line.Trim())
                        .Where(line => line.Length > 0)
                        .Select(line => DjotText.LiteralRow(RenderCommon.NormalizeInlineText(line)) + "\n\n"));
                }
                return DjotText.Annotated(elem.Text, elem.Annotations) + "\n\n";
            case ElementKindTag.OcrText:
                // A recognition asked for as Markdown is markup already.
                return (elem.Attribute(OcrProcessor.MarkdownAttribute) is not null
                    ? elem.Text
                    : DjotText.Annotated(elem.Text, elem.Annotations)) + "\n\n";
            case ElementKindTag.Code:
                return Fenced("```" + (RenderCommon.GetLanguage(elem) ?? ""), elem.Text, "```");
            case ElementKindTag.Formula:
                return Fenced("$$", elem.Text, "$$");
            case ElementKindTag.Slide:
                return elem.Text.Length == 0 ? "\n---\n\n" : $"\n---\n\n## {DjotText.Heading(elem.Text, elem.Annotations)}\n\n";
            case ElementKindTag.DefinitionTerm:
                return DjotText.Annotated(elem.Text, elem.Annotations) + "\n";
            case ElementKindTag.DefinitionDescription:
                return $": {DjotText.Annotated(elem.Text, elem.Annotations)}\n\n";
            case ElementKindTag.Admonition:
            {
                var block = new StringBuilder("::: ").Append(RenderCommon.GetAdmonitionKind(elem)).Append('\n');
                if (RenderCommon.GetAdmonitionTitle(elem) is { } title) block.Append("**").Append(title).Append("**\n\n");
                string text = DjotText.Annotated(elem.Text, elem.Annotations);
                if (text.Length > 0) block.Append(text).Append('\n');
                return block.Append(":::\n\n").ToString();
            }
            case ElementKindTag.RawBlock when SpeakerNotes.Is(elem):
                return SpeakerNotes.Djot(elem.Text);
            case ElementKindTag.RawBlock:
                return elem.Text + (elem.Text.EndsWith('\n') ? "\n" : "\n\n");
            case ElementKindTag.MetadataBlock:
            {
                var entries = RenderCommon.ParseMetadataEntries(elem.Text);
                if (entries.Count > 0) return string.Concat(entries.Select(e => $"*{e.Key}*: {e.Value}\n")) + "\n";
                if (elem.Text.Length == 0) return "\n";
                string escaped = DjotText.EscapeLines(elem.Text);
                return escaped + (escaped.EndsWith('\n') ? "\n" : "\n\n");
            }
            default:
                return null;
        }
    }

    private static string Fenced(string opening, string text, string closing) =>
        $"{opening}\n{text}{(text.EndsWith('\n') ? "" : "\n")}{closing}\n\n";

    /// <summary>
    /// A decimal source label is the marker Djot opens an ordered list with; any other is written as text
    /// behind a bullet. Every ordered item counts, so one without a label keeps the position it holds.
    /// </summary>
    private static string ListItem(InternalElement elem, RenderState state)
    {
        string indent = new(' ', 2 * Math.Max(0, state.ListDepth() - 1));
        string? label = elem.ListItemSourceLabel is { Length: > 0 } given ? given : null;
        string marker = "- ";
        if (elem.Kind.Ordered)
        {
            uint position = state.NextListNumber();
            if (label is null) marker = $"{position}. ";
            else if (RenderCommon.DecimalOrdinal(label) is { } ordinal) (marker, label) = ($"{ordinal}. ", null);
        }
        return indent + marker + (label is null ? "" : label + " ") + DjotText.Annotated(elem.Text, elem.Annotations) + "\n";
    }

    private static bool PushImage(StringBuilder sb, InternalDocument doc, InternalElement elem, int quoteDepth)
    {
        var image = elem.Kind.ImageIndex < doc.Images.Count ? doc.Images[(int)elem.Kind.ImageIndex] : null;
        string description = image?.Description ?? elem.Text;
        if (image is null && description.Length == 0) return false;

        string url = image is null ? ""
            : image.Data.Length > 0 ? $"image_{elem.Kind.ImageIndex}.{image.Format}"
            : image.SourcePath is { } path && LinkUrl.IsSafeImage(path) ? path
            : "";
        RenderCommon.PushWithBq(sb, $"![{description}]({url})\n\n", quoteDepth);
        if (RenderCommon.ImageOcrText(doc, elem) is { } recognised)
            RenderCommon.PushWithBq(sb, DjotText.EscapeLines(recognised) + "\n\n", quoteDepth);
        return true;
    }

    /// <summary>The footnote, citation and comment definitions, after the body.</summary>
    private static void PushDefinitions(StringBuilder sb, InternalDocument doc, FootnoteCollector footnotes)
    {
        if (footnotes.Definitions.Count > 0)
        {
            sb.Append('\n');
            foreach (var entry in footnotes.Definitions)
                sb.Append($"[^{entry.Number}]: {DjotText.Annotated(entry.Text, entry.Annotations)}\n\n");
        }
        foreach (var elem in doc.Elements)
        {
            if (elem.Kind.Tag == ElementKindTag.Citation)
                sb.Append($"[^{elem.Anchor ?? "?"}]: {DjotText.EscapeLines(elem.Text)}\n\n");
        }
        foreach (var elem in doc.Elements)
        {
            if (elem.Kind.Tag == ElementKindTag.CommentDefinition)
                sb.Append($"[^{elem.Anchor ?? "?"}]: {DjotText.Annotated(elem.Text, elem.Annotations)}\n\n");
        }
    }

    private static bool StartsABlock(ElementKindTag tag) => tag is not (ElementKindTag.ListItem or ElementKindTag.ListStart
        or ElementKindTag.FootnoteRef or ElementKindTag.FootnoteDefinition or ElementKindTag.CommentRef
        or ElementKindTag.CommentDefinition or ElementKindTag.Citation or ElementKindTag.PageBreak);

    /// <summary>The offset just past the last block's text: before its closing newlines and, in a quote, before the
    /// quoted blank line after it.</summary>
    private static int BlockTextEnd(StringBuilder sb, int quoteDepth)
    {
        int end = TrimNewlines(sb, sb.Length);
        if (quoteDepth == 0) return end;
        while (true)
        {
            int lineStart = end;
            while (lineStart > 0 && sb[lineStart - 1] != '\n' && end - lineStart <= 2 * quoteDepth) lineStart--;
            bool blankQuote = end - lineStart == 2 * quoteDepth && (lineStart == 0 || sb[lineStart - 1] == '\n');
            for (int i = lineStart; blankQuote && i < end; i++) blankQuote = sb[i] == ((i - lineStart) % 2 == 0 ? '>' : ' ');
            if (!blankQuote) return end;
            end = TrimNewlines(sb, lineStart);
        }
    }

    private static int TrimNewlines(StringBuilder sb, int end)
    {
        while (end > 0 && sb[end - 1] == '\n') end--;
        return end;
    }

    // ---- table cells -----------------------------------------------------

    /// <summary>
    /// The cells with their scripts, underlines and strikethroughs written as Djot marks. A cell that has
    /// any escapes its own <c>^</c>, <c>~</c> and strikethrough braces, so they cannot pair with the marks;
    /// nothing is written inside its code spans (<c>cells_with_djot_scripts</c>).
    /// </summary>
    private static IReadOnlyList<List<string>> CellsWithMarks(Table table)
    {
        if (table.CellAnnotations is not { Count: > 0 } annotations) return table.Cells;
        var marked = table.Cells.Select(row => row.ToList()).ToList();
        foreach (var cell in annotations.GroupBy(a => (a.Row, a.Col)))
        {
            if (cell.Key.Row >= marked.Count || cell.Key.Col >= marked[(int)cell.Key.Row].Count) continue;
            var row = marked[(int)cell.Key.Row];
            row[(int)cell.Key.Col] = MarkCell(row[(int)cell.Key.Col], cell.Select(a => a.Annotation));
        }
        return marked;
    }

    private static string MarkCell(string cell, IEnumerable<TextAnnotation> annotations)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(cell);
        var code = CodeSpans(utf8);
        var markers = new List<(int At, bool Opens, uint Nesting, int Order, string Text)>();
        int index = 0;
        foreach (var annotation in annotations)
        {
            index++;
            (string open, string close) = annotation.Kind.Which switch
            {
                AnnotationKind.Tag.Superscript => ("^", "^"),
                AnnotationKind.Tag.Subscript => ("~", "~"),
                AnnotationKind.Tag.Underline => ("[", "]{.underline}"),
                AnnotationKind.Tag.Strikethrough => ("{-", "-}"),
                _ => ("", ""),
            };
            if (open.Length == 0 || annotation.Start >= annotation.End || annotation.End > utf8.Length) continue;
            if (code.Exists(range => range.Start < annotation.End && annotation.Start < range.End)) continue;
            markers.Add(((int)annotation.End, false, uint.MaxValue - annotation.Start, index, close));
            markers.Add(((int)annotation.Start, true, uint.MaxValue - annotation.End, int.MaxValue - index, open));
        }
        if (markers.Count == 0) return cell;
        markers.Sort();

        var output = new List<byte>(utf8.Length + markers.Count * 2);
        int pending = 0;
        int span = 0;
        bool escaped = false;
        for (int i = 0; i < utf8.Length; i++)
        {
            for (; pending < markers.Count && markers[pending].At <= i; pending++)
                output.AddRange(Encoding.ASCII.GetBytes(markers[pending].Text));
            while (span < code.Count && code[span].End <= i) span++;
            byte c = utf8[i];
            byte next = i + 1 < utf8.Length ? utf8[i + 1] : (byte)0;
            if (escaped || (span < code.Count && code[span].Start <= i))
            {
                escaped = false;
            }
            else if (c == '\\' && IsPunctuation(next) && (pending >= markers.Count || markers[pending].At != i + 1))
            {
                escaped = true;
            }
            else if (c is (byte)'^' or (byte)'~' or (byte)'\\' || (c == '-' && next == '}') || (c == '{' && next == '-'))
            {
                output.Add((byte)'\\');
            }
            output.Add(c);
        }
        for (; pending < markers.Count; pending++) output.AddRange(Encoding.ASCII.GetBytes(markers[pending].Text));
        return Encoding.UTF8.GetString(output.ToArray());
    }

    private static bool IsPunctuation(byte b) =>
        b is >= (byte)'!' and <= (byte)'/' or >= (byte)':' and <= (byte)'@' or >= (byte)'[' and <= (byte)'`' or >= (byte)'{' and <= (byte)'~';

    /// <summary>The backtick code spans, delimiters included; an unclosed run opens one to the end, as Djot reads it.</summary>
    private static List<(int Start, int End)> CodeSpans(byte[] text)
    {
        int Run(int from)
        {
            int end = from;
            while (end < text.Length && text[end] == '`') end++;
            return end - from;
        }

        var spans = new List<(int, int)>();
        int i = 0;
        while (i < text.Length)
        {
            if (text[i] == '\\' && i + 1 < text.Length && IsPunctuation(text[i + 1]))
            {
                i += 2;
                continue;
            }
            if (text[i] != '`')
            {
                i++;
                continue;
            }
            int width = Run(i);
            int end = text.Length;
            for (int close = i + width; close < text.Length;)
            {
                int other = Run(close);
                if (other == width)
                {
                    end = close + other;
                    break;
                }
                close += Math.Max(1, other);
            }
            spans.Add((i, end));
            i = end;
        }
        return spans;
    }
}
