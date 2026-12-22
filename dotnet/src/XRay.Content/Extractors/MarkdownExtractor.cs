using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using XRay.Content.Core;
using XRay.Content.Internal.Commonmark;
using XRay.Content.Internal.Markup;
using XRay.Content.Internal.Yaml;
using XRay.Content.Types;

namespace XRay.Content.Extractors;

/// <summary>
/// Markdown extractor with YAML frontmatter support. Ported from
/// <c>crates/xberg/src/extractors/markdown.rs</c> (+ <c>frontmatter_utils.rs</c>,
/// <c>annotation_utils.rs</c>).
///
/// Uses <see cref="MarkdownParser"/> (a pragmatic CommonMark/GFM parser) in place of Rust's
/// pulldown-cmark; block structure, tables and frontmatter metadata match closely, though the
/// parser is not a byte-exact pulldown-cmark clone for adversarial inline edge cases.
/// </summary>
public sealed class MarkdownExtractor : IExtractor
{
    public IEnumerable<string> SupportedMimeTypes => new[]
    {
        "text/markdown",
        "text/x-markdown",
        "text/x-gfm",
        "text/x-commonmark",
        "text/x-markdown-extra",
        "text/x-multimarkdown",
        "text/x-pandoc",
        "text/x-quarto",
        // application/x-quarto is an alias of text/x-quarto in the format table, so
        // validation accepts it — but the registry resolves extractors by exact string with
        // no alias resolution, so an unclaimed alias would reach extraction and fail as an
        // unsupported format despite being advertised as supported.
        "application/x-quarto",
        "text/x-r-markdown",
    };

    public int Priority => 50;

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        // Upstream charges the input's own size against `max_content_size` before parsing, and
        // refuses a file over it. Here the text up to the limit is read, with a warning.
        content = SecurityBudget.FromConfig(config).FitInput(content);
        // Its own counter: rewriting MyST markup can add to the text.
        var budget = SecurityBudget.FromConfig(config);
        var decoded = SourceText.Decode(content);
        string text = decoded.Text;
        var (yaml, remaining, warning) = ExtractFrontmatter(text);

        var metadata = yaml is not null ? ExtractMetadataFromYaml(yaml) : new Metadata();
        if (metadata.Title is null)
        {
            string? title = ExtractTitleFromContent(remaining);
            if (title is not null) metadata.Title = title;
        }

        if (MystMarkdown.ParseNotebook(yaml, remaining, SecurityBudget.FromConfig(config)) is { } notebook)
        {
            var cells = JupyterExtractor.RenderTextNotebook(notebook, mimeType, config, budget);
            foreach (var (key, value) in cells.Metadata.Additional) metadata.Additional[key] = value;
            cells.Metadata = metadata;
            if (warning is not null) cells.ProcessingWarnings.Add(warning);
            SourceText.WarnIfLossy(cells.ProcessingWarnings, decoded, "markdown", "Markdown source");
            return cells;
        }

        var events = MarkdownParser.Parse(MystMarkdown.Preprocess(remaining, budget));
        // Front matter is metadata: it reaches the caller as such, and is not repeated in the body.
        var doc = BuildInternalDocument(events, null);
        doc.Metadata = metadata;
        doc.MimeType = mimeType;
        if (warning is not null) doc.ProcessingWarnings.Add(warning);
        SourceText.WarnIfLossy(doc.ProcessingWarnings, decoded, "markdown", "Markdown source");
        return doc;
    }

    // ------------------------------------------------------------------
    // build_internal_document (port of markdown.rs)
    // ------------------------------------------------------------------

    internal static InternalDocument BuildInternalDocument(List<MdEvent> events, JsonNode? yaml,
        IReadOnlyList<string>? rawJsxBlocks = null)
    {
        var b = new InternalDocumentBuilder("markdown");

        // Frontmatter as a metadata block.
        if (yaml is JsonObject map)
        {
            var entries = new List<(string, string)>();
            foreach (var kv in map)
            {
                string key = kv.Key;
                string val;
                if (kv.Value is JsonValue jv && jv.TryGetValue<string>(out var s)) val = s;
                else val = YamlValueDebug(kv.Value);
                entries.Add((key, val));
            }
            if (entries.Count > 0) b.PushMetadataBlock(entries, null);
        }

        // MDX: stripped JSX components emitted as raw blocks.
        if (rawJsxBlocks is not null)
            foreach (var jsx in rawJsxBlocks)
                if (jsx.Trim().Length > 0) b.PushRawBlock("jsx", jsx, null);

        var paragraph = new MarkdownBuffer();
        bool inParagraph = false;
        var heading = new MarkdownBuffer();
        byte headingLevel = 0;
        bool inHeading = false;
        var item = new MarkdownBuffer();
        var listStack = new List<bool>();
        // A depth, not a flag: a sublist closes its own items before the item that holds it closes,
        // and the text after the sublist still belongs to that item.
        int itemDepth = 0;
        // Per open item: whether a block (table, code, heading, formula) already follows its text. Text
        // after that block continues the item as a paragraph; as a list item it would be one item more.
        var itemHoldsBlock = new Stack<bool>();
        var codeText = new StringBuilder();
        string? codeLang = null;
        bool inCodeBlock = false;
        var tableRows = new List<List<string>>();
        var currentRow = new List<string>();
        var currentCell = new StringBuilder();
        bool inTableCell = false;
        bool inImage = false;
        var imageAlt = new StringBuilder();
        string? imageUrl = null;
        uint imageCounter = 0;
        string? footnoteDefLabel = null;
        var footnoteDefText = new StringBuilder();
        bool inDefTitle = false;
        bool inDefDesc = false;
        var defBuf = new StringBuilder();
        // The admonition each open quote is, when it is one.
        var blockQuoteStack = new List<uint?>();
        // The MyST target that names the next block.
        string? pendingAnchor = null;
        var footnoteRefs = new PendingFootnoteRefs();
        var inlineImages = new PendingInlineImages();

        // The block whose text can carry annotations, in the order upstream asks.
        MarkdownBuffer? Formatted() => inParagraph ? paragraph : inHeading ? heading : itemDepth > 0 ? item : null;

        void AppendText(string text)
        {
            if (inHeading) heading.Append(text);
            else if (inTableCell) currentCell.Append(text);
            else if (itemDepth > 0) item.Append(text);
            else if (footnoteDefLabel is not null) footnoteDefText.Append(text);
            else if (inDefTitle || inDefDesc) defBuf.Append(text);
            else if (inParagraph) paragraph.Append(text);
        }

        void Anchor(uint index)
        {
            if (pendingAnchor is null) return;
            b.SetAnchor(index, pendingAnchor);
            pendingAnchor = null;
        }

        void PushItemText()
        {
            var holder = FootnoteRefHolder.ListItem(itemDepth);
            string raw = item.ToString(), trimmed = raw.Trim();
            if (listStack.Count > 0 && (trimmed.Length > 0 || inlineImages.Contains(holder)))
            {
                var annotations = AdjustAnnotationsForTrim(item.Annotations, raw, trimmed);
                uint index = itemHoldsBlock.Count > 0 && itemHoldsBlock.Peek()
                    ? b.PushParagraph(trimmed, annotations, null, null)
                    : b.PushListItem(trimmed, listStack[^1], annotations, null, null);
                inlineImages.Flush(b, holder, index, raw);
            }
            footnoteRefs.Flush(b, holder);
            item.Clear();
        }

        // A block inside an item is pushed as it starts or ends, while the item's own text waits for the
        // end of the item, so the text goes out first or the block would stand before it.
        void FlushItemText(bool block)
        {
            if (itemDepth == 0) return;
            PushItemText();
            if (!block || itemHoldsBlock.Count == 0) return;
            itemHoldsBlock.Pop();
            itemHoldsBlock.Push(true);
        }

        int eventCounter = 0;
        foreach (var e in events)
        {
            Cancel.Every(eventCounter++, 0xFF);
            switch (e.Kind)
            {
                case MdEventKind.StartHeading:
                    FlushItemText(block: true);
                    heading.Clear();
                    headingLevel = e.Level;
                    inHeading = true;
                    break;
                case MdEventKind.EndHeading:
                {
                    inHeading = false;
                    string raw = heading.ToString(), trimmed = raw.Trim();
                    if (trimmed.Length > 0)
                    {
                        uint idx = b.PushHeading(headingLevel, trimmed, null, null);
                        Anchor(idx);
                        var anns = AdjustAnnotationsForTrim(heading.Annotations, raw, trimmed);
                        if (anns.Count > 0) b.SetAnnotations(idx, anns);
                    }
                    footnoteRefs.Flush(b, FootnoteRefHolder.Heading);
                    heading.Clear();
                    break;
                }
                case MdEventKind.StartParagraph:
                    if (itemDepth > 0)
                    {
                        if (item.Length > 0) item.Append("\n\n");
                    }
                    else if (!inHeading && footnoteDefLabel is null && !inDefDesc)
                    {
                        paragraph.Clear();
                        inParagraph = true;
                    }
                    break;
                case MdEventKind.EndParagraph:
                    if (inParagraph)
                    {
                        inParagraph = false;
                        string raw = paragraph.ToString(), trimmed = raw.Trim();
                        if (trimmed.Length > 0 || inlineImages.Contains(FootnoteRefHolder.Paragraph))
                        {
                            uint idx = b.PushParagraph(
                                trimmed, AdjustAnnotationsForTrim(paragraph.Annotations, raw, trimmed), null, null);
                            inlineImages.Flush(b, FootnoteRefHolder.Paragraph, idx, raw);
                            Anchor(idx);
                        }
                        footnoteRefs.Flush(b, FootnoteRefHolder.Paragraph);
                        paragraph.Clear();
                    }
                    break;

                case MdEventKind.StartStrong: Formatted()?.Open(AnnotationKind.Tag.Bold); break;
                case MdEventKind.EndStrong: Formatted()?.Close(AnnotationKind.Tag.Bold); break;
                case MdEventKind.StartEmphasis: Formatted()?.Open(AnnotationKind.Tag.Italic); break;
                case MdEventKind.EndEmphasis: Formatted()?.Close(AnnotationKind.Tag.Italic); break;
                case MdEventKind.StartStrikethrough: Formatted()?.Open(AnnotationKind.Tag.Strikethrough); break;
                case MdEventKind.EndStrikethrough: Formatted()?.Close(AnnotationKind.Tag.Strikethrough); break;
                // Pandoc's `^x^` and `~x~`: like emphasis, the markers are structure, not content.
                case MdEventKind.StartSuperscript: Formatted()?.Open(AnnotationKind.Tag.Superscript); break;
                case MdEventKind.EndSuperscript: Formatted()?.Close(AnnotationKind.Tag.Superscript); break;
                case MdEventKind.StartSubscript: Formatted()?.Open(AnnotationKind.Tag.Subscript); break;
                case MdEventKind.EndSubscript: Formatted()?.Close(AnnotationKind.Tag.Subscript); break;

                case MdEventKind.StartLink:
                    Formatted()?.Open(AnnotationKind.Tag.Link, e.Url, string.IsNullOrEmpty(e.LinkTitle) ? null : e.LinkTitle);
                    break;
                case MdEventKind.EndLink:
                    if (Formatted()?.Close(AnnotationKind.Tag.Link) is ({ Length: > 0 } linkUrl, var linkLabel))
                        b.PushUri(new ExtractedUri
                        {
                            Url = linkUrl,
                            Label = string.IsNullOrEmpty(linkLabel) ? null : linkLabel,
                            Kind = linkUrl.StartsWith("cite:", StringComparison.Ordinal)
                                ? UriKind.Citation
                                : MarkupHelpers.ClassifyUri(linkUrl),
                        });
                    break;

                case MdEventKind.StartCodeBlock:
                    FlushItemText(block: true);
                    codeText.Clear();
                    codeLang = NormalizeFenceLang(e.Text);
                    inCodeBlock = true;
                    break;
                case MdEventKind.EndCodeBlock:
                {
                    inCodeBlock = false;
                    string trimmed = codeText.ToString().TrimEnd();
                    if (trimmed.Length > 0) Anchor(b.PushCode(trimmed, codeLang, null, null));
                    codeText.Clear(); codeLang = null;
                    break;
                }

                // A GFM alert is an admonition, not a quote: it carries no quote container at
                // all, so its body renders as ordinary blocks alongside the kind marker.
                case MdEventKind.StartBlockQuote:
                    if (e.Text.Length > 0)
                    {
                        uint admonition = b.PushAdmonition(e.Text, null, null);
                        Anchor(admonition);
                        blockQuoteStack.Add(admonition);
                    }
                    else { b.PushQuoteStart(); blockQuoteStack.Add(null); }
                    break;
                case MdEventKind.EndBlockQuote:
                {
                    bool wasAlert = blockQuoteStack.Count > 0 && blockQuoteStack[^1] is not null;
                    if (blockQuoteStack.Count > 0) blockQuoteStack.RemoveAt(blockQuoteStack.Count - 1);
                    if (!wasAlert) b.PushQuoteEnd();
                    break;
                }

                case MdEventKind.StartList:
                    // A sublist stands inside its parent item: the parent's text goes out before it.
                    FlushItemText(block: false);
                    b.PushList(e.Ordered);
                    listStack.Add(e.Ordered);
                    break;
                case MdEventKind.EndList:
                    if (listStack.Count > 0)
                    {
                        listStack.RemoveAt(listStack.Count - 1);
                        b.EndList();
                    }
                    break;
                case MdEventKind.StartItem:
                    item.Clear();
                    itemDepth++;
                    itemHoldsBlock.Push(false);
                    break;
                case MdEventKind.EndItem:
                    PushItemText();
                    if (itemDepth > 0) itemDepth--;
                    if (itemHoldsBlock.Count > 0) itemHoldsBlock.Pop();
                    break;

                case MdEventKind.StartTable:
                    FlushItemText(block: true);
                    tableRows.Clear();
                    break;
                case MdEventKind.EndTable:
                    if (tableRows.Count > 0)
                    {
                        string md = CellsToMarkdown(tableRows);
                        var table = new Table { Cells = tableRows, Markdown = md, PageNumber = 1, Columns = new List<string>(tableRows[0]) };
                        Anchor(b.PushTable(table, null, null));
                    }
                    tableRows = new List<List<string>>();
                    footnoteRefs.Flush(b, FootnoteRefHolder.Table);
                    break;
                case MdEventKind.StartTableRow: currentRow = new List<string>(); break;
                case MdEventKind.EndTableRow:
                    if (currentRow.Count > 0) { tableRows.Add(currentRow); currentRow = new List<string>(); }
                    break;
                case MdEventKind.StartTableCell: currentCell.Clear(); inTableCell = true; break;
                case MdEventKind.EndTableCell:
                    inTableCell = false;
                    currentRow.Add(currentCell.ToString().Trim());
                    currentCell.Clear();
                    break;

                case MdEventKind.StartImage:
                    inImage = true; imageAlt.Clear(); imageUrl = e.Url;
                    break;
                case MdEventKind.EndImage:
                {
                    inImage = false;
                    string trimmed = imageAlt.ToString().Trim();
                    string? desc = trimmed.Length == 0 ? null : trimmed;
                    string? url = imageUrl is { Length: > 0 } ? imageUrl : null;

                    // Data-URI images are decoded so the emitted `Image` element's index actually
                    // resolves in `doc.Images`. Plain-URL images have no bytes to attach, and an
                    // element with an unresolvable index is silently dropped by every renderer, so
                    // their reference is preserved as visible text instead (Rust `markdown.rs`).
                    var decodedImage = url is not null && url.StartsWith("data:image/", StringComparison.Ordinal)
                        ? MarkdownUtils.DecodeDataUriImage(url, imageCounter)
                        : null;

                    // In a paragraph or list item the image's text also takes its place in the plain
                    // text of that block.
                    bool inBlockText = !inHeading && !inTableCell && !inCodeBlock && footnoteDefLabel is null
                        && !inDefTitle && !inDefDesc && (inParagraph || itemDepth > 0);
                    if (inBlockText)
                    {
                        if (inParagraph) inlineImages.Hold(FootnoteRefHolder.Paragraph, paragraph.Length, trimmed);
                        else inlineImages.Hold(FootnoteRefHolder.ListItem(itemDepth), item.Length, trimmed);
                    }

                    uint? imageElement = null;
                    if (decodedImage is not null)
                    {
                        imageCounter++;
                        decodedImage.Description = desc;
                        imageElement = b.PushImage(desc, decodedImage, null, null);
                    }
                    else
                    {
                        string display = (url, desc) switch
                        {
                            (not null, not null) => $"[Image: {desc} ({url})]",
                            (not null, null) => $"[Image: {url}]",
                            (null, not null) => $"[Image: {desc}]",
                            _ => "",
                        };
                        if (display.Length > 0)
                        {
                            imageElement = b.PushParagraph(display, new(), null, null);
                            Anchor(imageElement.Value);
                        }
                    }
                    if (inBlockText && imageElement is uint image)
                        b.SetAttribute(image, InternalElement.ImageReferenceAttribute, "true");

                    if (url is not null)
                        b.PushUri(new ExtractedUri
                        {
                            Url = url,
                            Label = desc,
                            Kind = UriKind.Image,
                        });
                    imageUrl = null;
                    imageAlt.Clear();
                    break;
                }

                case MdEventKind.StartFootnoteDefinition:
                    footnoteDefLabel = e.Text;
                    footnoteDefText.Clear();
                    break;
                case MdEventKind.EndFootnoteDefinition:
                    if (footnoteDefLabel is not null)
                    {
                        string t = footnoteDefText.ToString().Trim();
                        if (t.Length > 0) b.PushFootnoteDefinition(t, footnoteDefLabel, null);
                        footnoteDefLabel = null;
                    }
                    footnoteDefText.Clear();
                    break;

                case MdEventKind.Code:
                    if (inCodeBlock) codeText.Append(e.Text);
                    else if (inHeading) heading.AppendCode(e.Text);
                    else if (inImage) imageAlt.Append(e.Text);
                    else if (inTableCell) currentCell.Append(e.Text);
                    else if (itemDepth > 0) item.AppendCode(e.Text);
                    else if (inParagraph && footnoteDefLabel is null && !inDefTitle && !inDefDesc) paragraph.AppendCode(e.Text);
                    else AppendText(e.Text);
                    break;
                // Inline math stays in the text with its delimiters, since `$x$` reads as maths
                // wherever the text ends up. Display math is a block of its own and becomes a
                // Formula element, delimiters dropped.
                case MdEventKind.InlineMath:
                    AppendText("$" + e.Text + "$");
                    break;
                case MdEventKind.DisplayMath:
                {
                    FlushItemText(block: true);
                    string formula = e.Text.Trim();
                    if (formula.Length > 0) Anchor(b.PushFormula(formula, null, null));
                    break;
                }
                case MdEventKind.Text:
                    if (blockQuoteStack is [.., { } alert] && MystMarkdown.TryReadAdmonition(e.Text, out var kind, out var admonitionTitle, out var rest))
                    {
                        b.SetAttribute(alert, "kind", kind);
                        if (admonitionTitle.Length > 0) b.SetAttribute(alert, "title", admonitionTitle);
                        if (rest.Length > 0) AppendText(rest);
                        break;
                    }
                    if (inCodeBlock) codeText.Append(e.Text);
                    else if (inImage && !inHeading) imageAlt.Append(e.Text);
                    else AppendText(e.Text);
                    break;
                case MdEventKind.SoftBreak:
                case MdEventKind.HardBreak:
                    if (inCodeBlock) codeText.Append('\n');
                    else if (!inTableCell || inHeading) AppendText(" ");
                    break;
                case MdEventKind.FootnoteReference:
                {
                    // The reference waits for the block whose text surrounds it, in the order
                    // `AppendText` asks: renderers attach it to the block it follows.
                    FootnoteRefHolder? holder =
                        inHeading ? FootnoteRefHolder.Heading
                        : inTableCell ? FootnoteRefHolder.Table
                        : itemDepth > 0 ? FootnoteRefHolder.ListItem(itemDepth)
                        : footnoteDefLabel is not null ? null
                        : inDefTitle ? FootnoteRefHolder.DefinitionTerm
                        : inDefDesc ? FootnoteRefHolder.DefinitionDescription
                        : inParagraph ? FootnoteRefHolder.Paragraph
                        : null;
                    if (holder is { } waiting) footnoteRefs.Hold(waiting, e.Text);
                    else b.PushFootnoteRef(e.Text, e.Text, null);
                    break;
                }
                // Raw HTML goes into whichever block is currently open. Block-level HTML (e.g. a
                // bare `<div>…</div>` or an `<!-- image -->` comment between blank lines) arrives
                // with no block open at all; record it as a raw block instead of dropping it.
                case MdEventKind.Html:
                    if (MystMarkdown.ReadTarget(e.Text) is { } target) { pendingAnchor = target; break; }
                    if (inHeading || inTableCell || itemDepth > 0 || footnoteDefLabel is not null
                        || inDefTitle || inDefDesc || inParagraph)
                        AppendText(e.Text);
                    else if (e.Text.Trim() is { Length: > 0 } html)
                        b.PushRawBlock("html", html, null);
                    break;
                case MdEventKind.TaskListMarker:
                    if (itemDepth > 0) item.Append(e.Checked ? "[x] " : "[ ] ");
                    break;

                case MdEventKind.StartDefinitionListTitle:
                    inDefTitle = true; defBuf.Clear();
                    break;
                case MdEventKind.EndDefinitionListTitle:
                {
                    inDefTitle = false;
                    string term = defBuf.ToString().Trim();
                    if (term.Length > 0) b.PushDefinitionTerm(term, null);
                    footnoteRefs.Flush(b, FootnoteRefHolder.DefinitionTerm);
                    defBuf.Clear();
                    break;
                }
                case MdEventKind.StartDefinitionListDefinition:
                    inDefDesc = true; defBuf.Clear();
                    break;
                case MdEventKind.EndDefinitionListDefinition:
                {
                    inDefDesc = false;
                    string desc = defBuf.ToString().Trim();
                    if (desc.Length > 0) b.PushDefinitionDescription(desc, null);
                    footnoteRefs.Flush(b, FootnoteRefHolder.DefinitionDescription);
                    defBuf.Clear();
                    break;
                }
            }
        }
        footnoteRefs.FlushAll(b);

        return b.Build();
    }

    /// <summary>
    /// The language a fence's info string names.
    /// </summary>
    /// <remarks>
    /// An info string may carry more than the language: renderer options after a space or comma
    /// (<c>```mdx-invalid chrome=no</c>), Pandoc-style braces and a leading dot
    /// (<c>```{.python}</c>). Only the first token is the language; passing the whole string
    /// through puts the options into the rendered fence.
    /// </remarks>
    private static string? NormalizeFenceLang(string? info)
    {
        string trimmed = (info ?? "").Trim();
        if (trimmed.Length == 0) return null;

        string inner = trimmed;
        if (inner.StartsWith('{'))
        {
            inner = inner[1..];
            if (inner.EndsWith('}')) inner = inner[..^1];
        }

        string lang = inner.Split(',', ' ', '\t')[0].Trim().TrimStart('.');
        return lang.Length == 0 ? null : lang;
    }

    /// <summary>Renders a non-string YAML frontmatter value the way the Rust extractor does —
    /// <c>format!("{value:?}")</c> on a <c>serde_yaml</c> <c>Value</c>. serde_yaml implements a
    /// custom Debug: <c>Sequence [..]</c>, <c>String("..")</c>, <c>Number(n)</c>, <c>Bool(b)</c>,
    /// <c>Null</c>, and mappings as <c>{k: v}</c>.</summary>
    private static string YamlValueDebug(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return "Null";
            case JsonArray arr:
            {
                var items = arr.Select(YamlValueDebug);
                return "Sequence [" + string.Join(", ", items) + "]";
            }
            case JsonObject obj:
            {
                var kvs = obj.Select(kv => $"{YamlDebugString(kv.Key)}: {YamlValueDebug(kv.Value)}");
                return "Mapping {" + string.Join(", ", kvs) + "}";
            }
            case JsonValue v:
            {
                if (v.TryGetValue<string>(out var s)) return $"String({YamlDebugString(s)})";
                if (v.TryGetValue<bool>(out var b)) return b ? "Bool(true)" : "Bool(false)";
                return $"Number({v.ToJsonString()})";
            }
            default:
                return node.ToJsonString();
        }
    }

    /// <summary>Rust's <c>{:?}</c> string formatting: double-quoted with C-style escapes.</summary>
    private static string YamlDebugString(string s)
    {
        var sb = new StringBuilder(s.Length + 2);
        sb.Append('"');
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                case '\r': sb.Append("\\r"); break;
                default: sb.Append(c); break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    // ------------------------------------------------------------------
    // annotation_utils / frontmatter_utils ports
    // ------------------------------------------------------------------

    internal static List<TextAnnotation> AdjustAnnotationsForTrim(List<TextAnnotation> annotations, string raw, string trimmed)
    {
        uint offset = (uint)(Encoding.UTF8.GetByteCount(raw) - Encoding.UTF8.GetByteCount(raw.TrimStart()));
        uint trimmedLen = (uint)Encoding.UTF8.GetByteCount(trimmed);
        // Offsets shift left by the leading whitespace removed and are then *clamped* to the
        // trimmed length. A span that runs into the trailing whitespace still covers real words;
        // dropping it outright loses the formatting (upstream's #226). Only a span that collapses
        // to an empty range — one that lay entirely inside the whitespace — is discarded.
        return annotations.Select(a => new TextAnnotation
        {
            Start = Math.Min(a.Start >= offset ? a.Start - offset : 0, trimmedLen),
            End = Math.Min(a.End >= offset ? a.End - offset : 0, trimmedLen),
            Kind = a.Kind,
        }).Where(a => a.Start < a.End).ToList();
    }

    /// <summary>
    /// Split YAML front matter (between <c>---</c> lines) or TOML front matter (between <c>+++</c> lines)
    /// from a document. Delimiters that never close, or that hold something unreadable, leave the document
    /// as it is and say so, since a caller could not tell that from a document without front matter.
    /// Port of <c>extract_frontmatter_with_warning</c> (`extractors/frontmatter_utils.rs`).
    /// </summary>
    internal static (JsonNode? Yaml, string Remaining, ProcessingWarning? Warning) ExtractFrontmatter(string content)
    {
        if (content.StartsWith("+++", StringComparison.Ordinal))
        {
            var (toml, rest) = ExtractTomlFrontmatter(content);
            return (toml, rest, null);
        }
        if (!content.StartsWith("---", StringComparison.Ordinal)) return (null, content, null);

        int end = -1;
        for (int newline = content.IndexOf('\n', 3); newline >= 0 && newline + 1 < content.Length;
             newline = content.IndexOf('\n', newline + 1))
        {
            var line = content.AsSpan(newline + 1);
            if ((line.StartsWith("---") || line.StartsWith("...")) && (line.Length == 3 || line[3] is '\n' or '\r'))
            {
                end = newline;
                break;
            }
        }
        if (end < 0)
            return (null, content, Warn("frontmatter opening delimiter (`---`) found but no matching closing delimiter; "
                + "treating the entire document as plain content"));

        int after = content.IndexOf('\n', end + 1);
        string remaining = after < 0 ? "" : content[(after + 1)..];
        try
        {
            return YamlParser.Parse(content[3..end]) is { } yaml ? (yaml, remaining, null) : (null, content, null);
        }
        catch (Exception e) when (e is FormatException or InvalidDataException or JsonException)
        {
            return (null, content, Warn($"frontmatter delimiters found but the YAML between them failed to parse: {e.Message}"));
        }

        static ProcessingWarning Warn(string message) => new() { Source = "frontmatter", Message = message };
    }

    /// <summary>TOML front matter as Hugo and Zola write it. Port of <c>extract_toml_frontmatter</c>.</summary>
    private static (JsonNode? Toml, string Remaining) ExtractTomlFrontmatter(string content)
    {
        int open = content.IndexOf('\n');
        if (open < 0 || !content.AsSpan(3, open - 3).IsWhiteSpace()) return (null, content);
        for (int start = open + 1; start < content.Length;)
        {
            int newline = content.IndexOf('\n', start);
            int lineEnd = newline < 0 ? content.Length : newline;
            if (content.AsSpan(start, lineEnd - start).TrimEnd().SequenceEqual("+++"))
            {
                string remaining = newline < 0 ? "" : content[(newline + 1)..];
                try { return (Internal.Toml.TomlParser.Parse(content[(open + 1)..start]), remaining); }
                catch (Exception e) when (e is FormatException or InvalidDataException or JsonException) { break; }
            }
            if (newline < 0) break;
            start = newline + 1;
        }
        return (null, content);
    }

    internal static Metadata ExtractMetadataFromYaml(JsonNode yaml)
    {
        var m = new Metadata();
        string? Str(string key) => yaml[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

        if (Str("title") is string title && m.Title is null) m.Title = title;

        // `author` may be a scalar or a sequence, and the Hugo/Jekyll `authors` key is the same
        // shape; `Metadata.Authors` is the typed home for all three. Where both keys are present
        // `authors` wins for the list, while a scalar `author` still supplies `CreatedBy`.
        if (yaml["author"] is JsonNode authorValue)
        {
            if (Str("author") is string author && m.CreatedBy is null) m.CreatedBy = author;
            m.Authors ??= ScalarOrSequence(authorValue);
        }
        if (yaml["authors"] is JsonNode authorsValue && ScalarOrSequence(authorsValue) is { } authors)
            m.Authors = authors;

        if (Str("date") is string date) m.CreatedAt = date;

        if (yaml["keywords"] is JsonNode kw)
        {
            if (kw is JsonValue kv && kv.TryGetValue<string>(out var ks) && m.Keywords is null)
                m.Keywords = ks.Split(',').Select(x => x.Trim()).ToList();
            else if (kw is JsonArray ka && m.Keywords is null)
                m.Keywords = ka.Where(x => x is JsonValue jv && jv.TryGetValue<string>(out _))
                    .Select(x => x!.GetValue<string>()).ToList();
        }

        if (Str("description") is string desc) m.Subject = desc;
        if (Str("abstract") is string abs) m.AbstractText = abs;
        if (Str("subject") is string subj) m.Subject = subj;
        if (Str("category") is string cat) m.Category = cat;

        if (yaml["tags"] is JsonNode tg)
        {
            if (tg is JsonValue tv && tv.TryGetValue<string>(out var ts))
                m.Tags = ts.Split(',').Select(x => x.Trim()).ToList();
            else if (tg is JsonArray ta)
                m.Tags = ta.Where(x => x is JsonValue jv && jv.TryGetValue<string>(out _))
                    .Select(x => x!.GetValue<string>()).ToList();
        }

        if (Str("language") is string lang && m.Language is null) m.Language = lang;
        if (Str("version") is string ver) m.DocumentVersion = ver;

        // Every top-level key without a typed field above (Hugo/Jekyll/Obsidian extras like
        // `aliases`, `slug`, `draft`, or anything a document invents) is preserved rather than
        // dropped, keeping its YAML shape: a sequence stays an array, not a joined string.
        if (yaml is JsonObject obj)
        {
            foreach (var kv in obj)
            {
                if (KnownFrontmatterKeys.Contains(kv.Key)) continue;
                m.Additional[kv.Key] = JsonSerializer.SerializeToElement(kv.Value);
            }
        }
        return m;
    }

    /// <summary>Frontmatter keys that have a typed home on <see cref="Metadata"/>; everything
    /// else lands in <c>additional</c>.</summary>
    private static readonly HashSet<string> KnownFrontmatterKeys = new(StringComparer.Ordinal)
    {
        "title", "author", "authors", "date", "keywords", "description", "abstract",
        "subject", "category", "tags", "language", "version",
    };

    /// <summary>A frontmatter value read as a list of names: one entry for a scalar, its string
    /// members for a sequence, and null for anything else or an empty sequence
    /// (<c>yaml_scalar_or_sequence_to_strings</c>).</summary>
    private static List<string>? ScalarOrSequence(JsonNode value)
    {
        if (value is JsonValue v && v.TryGetValue<string>(out var s)) return new List<string> { s };
        if (value is JsonArray a)
        {
            var items = a.Where(x => x is JsonValue jv && jv.TryGetValue<string>(out _))
                .Select(x => x!.GetValue<string>()).ToList();
            return items.Count > 0 ? items : null;
        }
        return null;
    }

    internal static string? ExtractTitleFromContent(string content)
    {
        foreach (var line in RenderCommonLines(content))
        {
            if (line.StartsWith("# ", StringComparison.Ordinal))
                return line.Substring(2).Trim();
        }
        return null;
    }

    private static IEnumerable<string> RenderCommonLines(string text)
    {
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            Cancel.Every(i, 0xFFFF);
            if (text[i] == '\n')
            {
                int end = i;
                if (end > start && text[end - 1] == '\r') end--;
                yield return text.Substring(start, end - start);
                start = i + 1;
            }
        }
        if (start < text.Length)
        {
            int end = text.Length;
            if (end > start && text[end - 1] == '\r') end--;
            yield return text.Substring(start, end - start);
        }
    }

    internal static string CellsToMarkdown(List<List<string>> cells)
    {
        if (cells.Count == 0) return "";
        var md = new StringBuilder();
        md.Append('|');
        foreach (var cell in cells[0]) { md.Append(' '); md.Append(cell); md.Append(" |"); }
        md.Append('\n');
        md.Append('|');
        foreach (var _ in cells[0]) md.Append(" --- |");
        md.Append('\n');
        for (int r = 1; r < cells.Count; r++)
        {
            md.Append('|');
            foreach (var cell in cells[r]) { md.Append(' '); md.Append(cell); md.Append(" |"); }
            md.Append('\n');
        }
        return md.ToString();
    }

    private static UriKind ClassifyUri(string url)
    {
        if (url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) return UriKind.Email;
        if (url.StartsWith("#", StringComparison.Ordinal)) return UriKind.Anchor;
        return UriKind.Hyperlink;
    }
}
