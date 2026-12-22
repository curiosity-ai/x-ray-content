using System.Text;
using XRay.Content.Types;

namespace XRay.Content.Rendering;

/// <summary>Renders an <see cref="InternalDocument"/> to plain text. Ported from `rendering/plain.rs`.</summary>
public static class PlainRenderer
{
    public static string Render(InternalDocument doc)
    {
        var sb = new StringBuilder(doc.Elements.Count * 80);
        ushort? lastHeadingDepth = null;
        var footnotes = new FootnoteCollector(doc);
        // Whether the last element written is a text block a footnote marker can stand in.
        bool afterTextBlock = false;
        // A record group sets records apart in Markdown; here it adds no indentation.
        var openGroups = new Stack<bool>();
        int openRecords = 0;

        for (int elementIndex = 0; elementIndex < doc.Elements.Count; elementIndex++)
        {
            Cancel.Every(elementIndex, 0x3FF);
            var elem = doc.Elements[elementIndex];
            if (elem.Kind.Tag == ElementKindTag.GroupStart)
            {
                openGroups.Push(elem.IsRecordGroup);
                if (elem.IsRecordGroup) openRecords++;
            }
            else if (elem.Kind.Tag == ElementKindTag.GroupEnd && openGroups.TryPop(out bool isRecord) && isRecord)
            {
                openRecords--;
            }
            if (!RenderCommon.IsBodyElement(elem)) continue;
            if (elem.Kind.IsContainerStart || elem.Kind.IsContainerEnd) continue;

            if (elem.Kind.Tag == ElementKindTag.FootnoteRef)
            {
                // A marker the paragraph already holds is not written after it as well.
                if (RenderCommon.HasInlineMarker(elem) || footnotes.RefNumber((uint)elementIndex) is not uint number) continue;
                AppendFootnoteMarker(sb, number, afterTextBlock);
                afterTextBlock = true;
                continue;
            }

            int depth = Math.Max(0, elem.Depth - openRecords);
            // A block that held images reads with their alternative text in it.
            string text = elem.Attribute(InternalElement.PlainTextAttribute) ?? elem.Text;
            afterTextBlock = text.Length > 0 && elem.Kind.Tag is (ElementKindTag.Title or ElementKindTag.Heading
                or ElementKindTag.Paragraph or ElementKindTag.ListItem or ElementKindTag.DefinitionDescription);
            if (elem.Attribute(InternalElement.ImageReferenceAttribute) is not null)
            {
                // The image stood inside a block that already names it.
                if (elem.Kind.Tag == ElementKindTag.Image && RenderCommon.ImageOcrText(doc, elem) is { } recognised)
                    sb.Append(recognised).Append("\n\n");
                continue;
            }

            switch (elem.Kind.Tag)
            {
                case ElementKindTag.Title:
                case ElementKindTag.Heading:
                case ElementKindTag.Paragraph:
                    if (text.Length > 0)
                    {
                        bool isHeading = elem.Kind.Tag == ElementKindTag.Heading;
                        if (isHeading)
                        {
                            if (lastHeadingDepth is ushort last && last <= 1 && last == depth
                                && sb.Length > 0 && !EndsWith(sb, "\n\n"))
                                sb.Append('\n');
                            lastHeadingDepth = (ushort)depth;
                        }

                        if (elem.Kind.Tag == ElementKindTag.Paragraph || (isHeading && depth > 0))
                            sb.Append(' ', 2 * depth);

                        if (!isHeading)
                        {
                            sb.Append(text).Append("\n\n");
                            break;
                        }
                        sb.Append(elem.TextWithSourceLabel);
                        var attributes = elem.PublicAttributes?
                            .Where(kv => kv.Value.Length > 0 && !RenderCommon.IsStructuralHeadingAttribute(kv.Key))
                            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                            .Select(kv => $"{kv.Key}: {kv.Value}")
                            .ToList();
                        if (attributes is { Count: > 0 })
                            sb.Append(" (").AppendJoin(", ", attributes).Append(')');
                        sb.Append('\n');
                    }
                    break;

                case ElementKindTag.ListItem:
                    // Plain text renders no marker glyph at all — this format is markers-off
                    // across the board. A literal source label (e.g. "B.", "(a)") is the one piece
                    // of list-item structure it can still carry, so it is kept as visible text.
                    if (elem.ListItemSourceLabel is { Length: > 0 } plainLabel)
                    {
                        sb.Append(plainLabel);
                        sb.Append(' ');
                    }
                    sb.Append(text);
                    sb.Append('\n');
                    break;

                case ElementKindTag.Code:
                    sb.Append(elem.Text);
                    if (!elem.Text.EndsWith('\n')) sb.Append('\n');
                    sb.Append('\n');
                    break;

                case ElementKindTag.Formula:
                    sb.Append(elem.Text);
                    sb.Append("\n\n");
                    break;

                case ElementKindTag.Table:
                    {
                        int ti = (int)elem.Kind.TableIndex;
                        if (ti >= 0 && ti < doc.Tables.Count)
                        {
                            var table = doc.Tables[ti];
                            // An extractor that already rendered canonical plain text for this
                            // table stores it on the element; prefer it over re-rendering cells.
                            string tableStr = text.Length > 0
                                ? text
                                : table.Cells.Count > 0
                                    ? RenderCommon.RenderTablePlain(table.Cells)
                                    : table.Markdown;
                            if (tableStr.Trim().Length > 0)
                            {
                                sb.Append(tableStr);
                                sb.Append('\n');
                            }
                        }
                    }
                    break;

                case ElementKindTag.Image:
                    {
                        int ii = (int)elem.Kind.ImageIndex;
                        if (ii >= 0 && ii < doc.Images.Count)
                        {
                            var img = doc.Images[ii];
                            if (img.Description is { Length: > 0 } desc)
                            {
                                sb.Append("[Image: ");
                                sb.Append(desc);
                                sb.Append("]\n\n");
                            }
                            if (RenderCommon.ImageOcrText(doc, elem) is { } ocr)
                            {
                                sb.Append(ocr);
                                sb.Append("\n\n");
                            }
                        }
                        else if (elem.Text.Trim().Length > 0)
                        {
                            // An image the extractor could not resolve (a missing archive member)
                            // still carries its alt text or caption.
                            sb.Append("[Image: ");
                            sb.Append(elem.Text.Trim());
                            sb.Append("]\n\n");
                        }
                    }
                    break;

                case ElementKindTag.FootnoteRef:
                case ElementKindTag.FootnoteDefinition:
                case ElementKindTag.CommentRef:
                case ElementKindTag.CommentDefinition:
                    // Skipped in body pass.
                    break;

                case ElementKindTag.Citation:
                    if (elem.Text.Length > 0)
                    {
                        sb.Append(elem.Text);
                        sb.Append("\n\n");
                    }
                    break;

                case ElementKindTag.PageBreak:
                    sb.Append('\n');
                    break;

                case ElementKindTag.Slide:
                    if (elem.Text.Length > 0)
                    {
                        sb.Append(elem.Text);
                        sb.Append("\n\n");
                    }
                    break;

                case ElementKindTag.DefinitionTerm:
                    sb.Append(elem.Text);
                    sb.Append(": ");
                    break;

                case ElementKindTag.DefinitionDescription:
                    sb.Append(elem.Text);
                    sb.Append("\n\n");
                    break;

                case ElementKindTag.Admonition:
                    {
                        var title = RenderCommon.GetAdmonitionTitle(elem);
                        sb.Append(title ?? RenderCommon.GetAdmonitionKind(elem));
                        sb.Append("\n\n");
                        if (elem.Text.Length > 0)
                        {
                            sb.Append(elem.Text);
                            sb.Append("\n\n");
                        }
                    }
                    break;

                case ElementKindTag.RawBlock:
                    sb.Append(elem.Text);
                    if (!elem.Text.EndsWith('\n')) sb.Append('\n');
                    sb.Append('\n');
                    break;

                case ElementKindTag.MetadataBlock:
                    {
                        var entries = RenderCommon.ParseMetadataEntries(elem.Text);
                        if (entries.Count > 0)
                        {
                            foreach (var (key, value) in entries)
                            {
                                sb.Append(key);
                                sb.Append(": ");
                                sb.Append(value);
                                sb.Append('\n');
                            }
                            sb.Append('\n');
                        }
                        else if (elem.Text.Length > 0)
                        {
                            sb.Append(elem.Text);
                            if (!elem.Text.EndsWith('\n')) sb.Append('\n');
                            sb.Append('\n');
                        }
                    }
                    break;

                case ElementKindTag.OcrText:
                    if (elem.Text.Length > 0)
                    {
                        sb.Append(elem.Text);
                        sb.Append("\n\n");
                    }
                    break;
            }
        }

        AppendDefinitions(doc, ElementKindTag.FootnoteDefinition, footnotes, sb);
        AppendDefinitions(doc, ElementKindTag.CommentDefinition, null, sb);

        // Document-level PDF annotations (only present when the extractor was asked for them).
        if (doc.Annotations is { Count: > 0 } annotations)
        {
            string block = RenderCommon.RenderAnnotationsPlain(annotations);
            if (block.Length > 0)
            {
                if (sb.ToString().AsSpan().TrimEnd().Length > 0) sb.Append("\n\n");
                sb.Append(block);
            }
        }

        // Trim trailing whitespace, no trailing newline.
        string result = sb.ToString();
        return result.Substring(0, RenderCommon.TrimEndLen(result));
    }

    /// <summary>
    /// Write a footnote marker at the end of the text block just written, before its line breaks, or as a
    /// paragraph of its own after a block that cannot hold one (a table, a code block).
    /// </summary>
    private static void AppendFootnoteMarker(StringBuilder sb, uint number, bool afterTextBlock)
    {
        if (!afterTextBlock)
        {
            sb.Append("[^").Append(number).Append("]\n\n");
            return;
        }
        int breaks = 0;
        while (breaks < sb.Length && sb[sb.Length - 1 - breaks] == '\n') breaks++;
        sb.Length -= breaks;
        sb.Append("[^").Append(number).Append(']').Append('\n', breaks);
    }

    /// <summary>
    /// Write the notes or comments after the body, a referenced note with the number its marker has.
    /// </summary>
    private static void AppendDefinitions(
        InternalDocument doc, ElementKindTag kind, FootnoteCollector? footnotes, StringBuilder sb)
    {
        bool any = false;
        foreach (var elem in doc.Elements)
        {
            if (elem.Kind.Tag != kind || elem.Layer != ContentLayer.Footnote) continue;
            if (!any) sb.Append('\n');
            any = true;
            if (elem.Anchor is { } anchor && footnotes?.AnchorNumber(anchor) is uint number)
                sb.Append("[^").Append(number).Append("]: ");
            sb.Append(elem.Text).Append("\n\n");
        }
    }

    private static bool EndsWith(StringBuilder sb, string suffix)
    {
        if (sb.Length < suffix.Length) return false;
        for (int i = 0; i < suffix.Length; i++)
            if (sb[sb.Length - suffix.Length + i] != suffix[i]) return false;
        return true;
    }
}
