// Ported from Rust `crates/xberg/src/extractors/odt.rs`.
// Walks content.xml / styles.xml and populates an InternalDocumentBuilder.
// Tracked-changes/revisions are intentionally omitted (InternalDocument.Revisions is
// [JsonIgnore] in the C# port) and image_kind classification is skipped.

using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using XRay.Content.Internal.MathMarkup;
using XRay.Content.Core;
using XRay.Content.Types;

namespace XRay.Content.Internal.Odf;

/// <summary>Pre-extracted image binary: raw bytes plus a normalized format string.</summary>
internal readonly record struct OdfImage(byte[] Data, string Format);

/// <summary>Native ODF (OpenDocument Text) content parser. Ports the walking logic in odt.rs.</summary>
internal static class OdfContentParser
{
    private const string WarningSource = "odt";

    /// <summary>The most one part of the package may hold, and all its pictures together. Rust:
    /// <c>MAX_ODT_MEMBER_SIZE</c>, <c>MAX_ODT_IMAGES_TOTAL_SIZE</c>.</summary>
    private const long MaxPartSize = 100L * 1024 * 1024, MaxImagesSize = 500L * 1024 * 1024;

    // ── entry point ────────────────────────────────────────────────────────

    /// <summary>Build an <see cref="InternalDocument"/> from an ODT archive. Ports `build_internal_document`.</summary>
    public static InternalDocument BuildInternalDocument(ZipArchive archive, SecurityLimits? limits = null)
    {
        var budget = new SecurityBudget(limits ?? new SecurityLimits());
        EnsureNotEncrypted(archive, limits);
        var imageData = PreExtractImages(archive);
        var formulaData = PreExtractFormulas(archive);

        var contentXml = ReadEntry(archive, "content.xml");
        if (contentXml is null)
            return new InternalDocumentBuilder("odt").Build();

        var doc = XmlLimits.Parse(contentXml, LoadOptions.PreserveWhitespace, limits);
        var root = doc.Root!;
        var styleMap = OdfStyles.BuildStyleMap(root);
        var listStyleMap = OdfStyles.BuildListStyleMap(root);
        // A named list style ("L1") is commonly declared in styles.xml's shared office:styles
        // rather than content.xml's automatic-styles. Merge those in, without letting them
        // override a same-named style content.xml already defined.
        var builder = new InternalDocumentBuilder("odt");
        XDocument? stylesDoc = null;
        if (ReadEntry(archive, "styles.xml") is { } stylesXml)
        {
            try
            {
                stylesDoc = XmlLimits.Parse(stylesXml, LoadOptions.PreserveWhitespace, limits);
                foreach (var (name, ordered) in OdfStyles.BuildListStyleMap(stylesDoc.Root!))
                    listStyleMap.TryAdd(name, ordered);
            }
            catch (System.Xml.XmlException)
            {
                builder.AddWarning(Warning("styles.xml could not be parsed as XML; any headers and footers it defines were not extracted"));
            }
        }

        foreach (var bodyChild in root.Elements())
        {
            Cancel.ThrowIfRequested();
            if (bodyChild.Name.LocalName != "body")
                continue;
            foreach (var textElem in bodyChild.Elements())
            {
                if (textElem.Name.LocalName != "text")
                    continue;
                BuildInternalElements(textElem, builder, styleMap, listStyleMap, imageData, formulaData, budget);
            }
        }

        if (stylesDoc is not null) ExtractHeadersFooters(stylesDoc.Root!, builder);
        return builder.Build();
    }

    private static ProcessingWarning Warning(string message) => new() { Source = WarningSource, Message = message };

    /// <summary>Say that a file is encrypted rather than that its XML is malformed. Ports
    /// `ensure_content_is_not_encrypted`.</summary>
    internal static void EnsureNotEncrypted(ZipArchive archive, SecurityLimits? limits)
    {
        if (ReadEntry(archive, "META-INF/manifest.xml") is not { } manifestXml) return;
        XDocument manifest;
        try { manifest = XmlLimits.Parse(manifestXml, LoadOptions.None, limits); }
        catch (System.Xml.XmlException) { return; }

        if (manifest.Descendants().Any(e => e.Name.LocalName == "file-entry"
                && OdfStyles.Attr(e, "full-path")?.TrimStart('/') == "content.xml"
                && e.Descendants().Any(d => d.Name.LocalName == "encryption-data")))
            throw new InvalidDataException("content.xml is encrypted; encrypted OpenDocument files are not supported");
    }

    // ── recursive body walk ────────────────────────────────────────────────

    /// <summary>Ports `build_internal_elements` (revision handling dropped).</summary>
    internal static void BuildInternalElements(
        XElement parent,
        InternalDocumentBuilder builder,
        Dictionary<string, OdtStyleProps> styleMap,
        Dictionary<string, bool> listStyleMap,
        Dictionary<string, OdfImage> imageData,
        Dictionary<string, string> formulaData,
        SecurityBudget budget)
    {
        var notes = new NoteCounters();

        foreach (var node in parent.Elements())
        {
            budget.Step();
            switch (node.Name.LocalName)
            {
                case "h":
                    HandleHeading(node, builder, styleMap, formulaData, budget);
                    break;
                case "p":
                    HandleParagraph(node, builder, styleMap, imageData, formulaData, notes, budget);
                    break;
                case "frame":
                    // Anchored to the page: a child of the body rather than of a paragraph.
                    HandleFrame(node, builder, imageData, formulaData);
                    foreach (var textBox in node.Elements().Where(e => e.Name.LocalName == "text-box"))
                        BuildNested(textBox);
                    break;
                case "table":
                {
                    var (cells, firstRowIsHeader) = ExtractTableRows(node);
                    if (cells.Count > 0)
                    {
                        budget.AddCells(cells.Sum(row => (long)row.Count));
                        if (HasRepeatedContent(node))
                            builder.AddWarning(Warning("A table cell with table:number-columns-repeated and non-empty content was collapsed "
                                + "to a single cell; the extracted row is narrower than the source table and following columns may be misaligned"));
                        builder.PushTableFromCells(cells, firstRowIsHeader ? new List<string>(cells[0]) : null, null, null);
                    }
                    break;
                }
                case "list":
                    BuildList(node, builder, listStyleMap, imageData, formulaData, budget);
                    break;
                case "section":
                    BuildNested(node);
                    break;
                case "table-of-content" or "illustration-index" or "table-index" or "object-index" or "user-index"
                    or "alphabetical-index" or "bibliography":
                    if (node.Elements().FirstOrDefault(e => e.Name.LocalName == "index-body") is { } indexBody) BuildNested(indexBody);
                    break;
            }
        }

        void BuildNested(XElement container)
        {
            budget.Enter();
            BuildInternalElements(container, builder, styleMap, listStyleMap, imageData, formulaData, budget);
            budget.Leave();
        }
    }

    private sealed class NoteCounters
    {
        public uint Notes, Comments;
    }

    /// <summary>Ports `push_odt_heading`.</summary>
    private static void HandleHeading(
        XElement node,
        InternalDocumentBuilder builder,
        Dictionary<string, OdtStyleProps> styleMap,
        Dictionary<string, string> formulaData,
        SecurityBudget budget)
    {
        var line = OwnLine.Of(node);
        var inlineFormulas = line.HasText ? formulaData : null;
        var (text, annotations, uris) = CollectAnnotations(node, styleMap, inlineFormulas);
        foreach (var uri in uris)
            builder.PushUri(uri);
        (text, annotations) = AnnotatedText.Trim(text, annotations);
        if (text.Length > 0)
        {
            budget.AccountText(Encoding.UTF8.GetByteCount(text));
            byte level = byte.TryParse(OdfStyles.Attr(node, "outline-level"), out var parsed) ? parsed : (byte)1;
            uint index = builder.PushHeading(level, text, null, null);
            annotations.RemoveAll(a => a.Kind.MathDisplay is null);
            if (annotations.Count > 0) builder.SetAnnotations(index, annotations);
        }
        foreach (var (frame, inLine) in line.Frames)
            if (!(inLine && InlineFormula(frame, inlineFormulas) is not null) && FrameFormula(frame, formulaData) is { Length: > 0 } latex)
                builder.PushFormula(latex, null, null);
    }

    private static void HandleParagraph(
        XElement node,
        InternalDocumentBuilder builder,
        Dictionary<string, OdtStyleProps> styleMap,
        Dictionary<string, OdfImage> imageData,
        Dictionary<string, string> formulaData,
        NoteCounters counters,
        SecurityBudget budget)
    {
        var markers = new List<(string Marker, string Key)>();

        // Images, and formulas that stand on a line of their own. A formula in the paragraph's
        // sentence is written there.
        var line = OwnLine.Of(node);
        var inlineFormulas = line.HasText ? formulaData : null;
        var inLine = line.Frames.Where(f => f.InLine).Select(f => f.Frame).ToHashSet();
        foreach (var frame in node.Descendants().Where(e => e.Name.LocalName == "frame"))
            if (!inLine.Contains(frame) || InlineFormula(frame, inlineFormulas) is null)
                HandleFrame(frame, builder, imageData, formulaData);

        foreach (var note in node.Descendants().Where(e => e.Name.LocalName == "note"))
        {
            var noteId = OdfStyles.Attr(note, "id");
            // The key prefix carries the note class (#118): "fn" for a footnote, "en" for an
            // endnote. Both the ref and the definition are keyed identically, which is the only
            // thing that tells the two classes apart: no ElementKind distinguishes them.
            string keyPrefix = NoteLabel(note) == "endnote" ? "en" : "fn";

            foreach (var noteChild in note.Elements())
            {
                string text = ExtractNodeText(noteChild)?.Trim() ?? "";
                if (text.Length == 0) continue;
                if (noteChild.Name.LocalName == "note-citation")
                {
                    counters.Notes++;
                    markers.Add((text, keyPrefix + (noteId ?? counters.Notes.ToString())));
                }
                else if (noteChild.Name.LocalName == "note-body")
                {
                    if (noteId is null && counters.Notes == 0) counters.Notes++;
                    uint definition = builder.PushFootnoteDefinition(text, keyPrefix + (noteId ?? counters.Notes.ToString()), null);
                    builder.SetLayer(definition, ContentLayer.Footnote);
                }
            }
        }

        foreach (var comment in node.Descendants().Where(e => e.Name.LocalName == "annotation"))
        {
            string body = string.Join("\n", comment.Elements().Where(e => e.Name.LocalName == "p")
                .Select(p => ExtractNodeText(p)?.Trim()).Where(t => !string.IsNullOrEmpty(t)));
            if (body.Length == 0) continue;
            counters.Comments++;
            string key = "cmt" + (OdfStyles.Attr(comment, "name") ?? counters.Comments.ToString());
            string? creator = comment.Elements().Where(e => e.Name.LocalName == "creator").Select(NodeText).FirstOrDefault()?.Trim();
            markers.Add((string.IsNullOrEmpty(creator) ? $"comment {counters.Comments}" : creator, key));
            uint definition = builder.PushFootnoteDefinition(body, key, null);
            builder.SetLayer(definition, ContentLayer.Footnote);
        }

        var (paraText, annotations, paraUris) = CollectAnnotations(node, styleMap, inlineFormulas);
        var paragraph = new StringBuilder(paraText);
        foreach (var uri in paraUris)
            builder.PushUri(uri);

        // Caption paragraphs nested in draw:frame > draw:text-box, missed by CollectAnnotations.
        foreach (var caption in node.Elements().Where(e => e.Name.LocalName == "frame")
                     .Elements().Where(e => e.Name.LocalName == "text-box").Elements().Where(e => e.Name.LocalName == "p"))
        {
            var (text, _, captionUris) = CollectAnnotations(caption, styleMap, null);
            foreach (var uri in captionUris)
                builder.PushUri(uri);
            text = text.Trim();
            if (text.Length == 0) continue;
            if (paragraph.Length > 0) paragraph.Append('\n');
            paragraph.Append(text);
        }

        var (trimmed, kept) = AnnotatedText.Trim(paragraph.ToString(), annotations);
        if (trimmed.Length > 0)
        {
            budget.AccountText(Encoding.UTF8.GetByteCount(trimmed));
            builder.PushParagraph(trimmed, kept, null, null);
        }
        foreach (var (marker, key) in markers) builder.PushFootnoteRef(marker, key, null);
    }

    private static string NoteLabel(XElement note) => OdfStyles.Attr(note, "note-class") == "endnote" ? "endnote" : "footnote";

    // ── frames and formulas ────────────────────────────────────────────────

    /// <summary>The LaTeX of the formula object a frame holds, or null when it holds none.</summary>
    private static string? FrameFormula(XElement frame, Dictionary<string, string> formulaData)
    {
        foreach (var child in frame.Elements())
            if (child.Name.LocalName == "object" && OdfStyles.Attr(child, "href") is { } href
                && formulaData.TryGetValue(TrimStartStr(href, "./"), out var latex))
                return latex.Trim();
        return null;
    }

    /// <summary>The formula of a frame that sits in its line like a character.</summary>
    private static string? InlineFormula(XElement node, Dictionary<string, string>? formulaData) =>
        formulaData is not null && node.Name.LocalName == "frame" && OdfStyles.Attr(node, "anchor-type") == "as-char"
            ? FrameFormula(node, formulaData)
            : null;

    /// <summary>
    /// What stands on a paragraph's own line: whether it has words, or only an equation's number and
    /// punctuation, in which case its formula is a displayed one. Ports `OwnLine` / `walk_own_line`.
    /// </summary>
    private sealed class OwnLine
    {
        private readonly StringBuilder _marks = new();
        private bool _worded;

        public List<(XElement Frame, bool InLine)> Frames { get; } = new();

        public bool HasText
        {
            get
            {
                var marks = _marks.ToString().AsSpan().Trim(".,;:");
                return _worded || !(marks.IsEmpty || IsEquationNumber(marks));
            }
        }

        public static OwnLine Of(XElement node)
        {
            var line = new OwnLine();
            line.Walk(node, inLine: true);
            return line;
        }

        private void Walk(XElement node, bool inLine)
        {
            foreach (var child in node.Nodes())
            {
                if (child is XText text)
                {
                    if (inLine) Read(text.Value);
                    continue;
                }
                if (child is not XElement e || e.Name.LocalName is "note" or "annotation" or "page-number" or "page-count") continue;
                if (e.Name.LocalName == "frame")
                {
                    _worded |= inLine && _marks.ToString().AsSpan().IndexOfAny(",;:") >= 0;
                    Frames.Add((e, inLine));
                }
                Walk(e, inLine && e.Name.LocalName is not ("frame" or "text-box"));
            }
        }

        private void Read(string text)
        {
            foreach (char c in text)
            {
                if (_worded) return;
                if (char.IsWhiteSpace(c)) continue;
                if (char.IsAsciiDigit(c) || c is '.' or ',' or ';' or ':' or '(' or ')' or '[' or ']') _marks.Append(c);
                else _worded = true;
            }
        }

        private static bool IsEquationNumber(ReadOnlySpan<char> text) =>
            text.Length > 2 && (text[0], text[^1]) is ('(', ')') or ('[', ']') && char.IsAsciiDigit(text[1])
            && text[1..^1].IndexOfAnyExcept("0123456789.") < 0;
    }

    /// <summary>Emit a frame's formula, or its images. Ports `handle_odt_frame`.</summary>
    private static void HandleFrame(
        XElement frame, InternalDocumentBuilder builder, Dictionary<string, OdfImage> imageData, Dictionary<string, string> formulaData)
    {
        if (FrameFormula(frame, formulaData) is { } formula)
        {
            if (formula.Length > 0) builder.PushFormula(formula, null, null);
            return;
        }

        foreach (var imageNode in frame.Descendants())
        {
            // A captioned figure nests a frame inside this one, and the inner frame owns its image.
            if (imageNode.Name.LocalName != "image"
                || imageNode.Ancestors().First(a => a.Name.LocalName == "frame") != frame) continue;

            var href = OdfStyles.Attr(imageNode, "href");
            // svg:title, svg:desc or text:p, else the frame's own title attribute.
            var description = ExtractFrameDescription(frame) ?? OdfStyles.Attr(frame, "title");

            uint index;
            if (href is not null && imageData.TryGetValue(href, out var img))
            {
                index = builder.PushImage(description, new ExtractedImage
                {
                    Data = img.Data,
                    Format = img.Format,
                    ImageIndex = 0,
                    IsMask = false,
                    Description = description,
                    SourcePath = href,
                }, null, null);
            }
            else
            {
                index = builder.PushElement(InternalElement.TextElement(ElementKind.Image(0), description ?? href ?? "", 0));
                if (href is not null)
                    builder.AddWarning(Warning($"Image reference '{href}' could not be resolved to embedded image data (expected under "
                        + "Pictures/); a text placeholder was extracted instead of the image"));
            }
            if (href is not null) builder.SetAttributes(index, new Dictionary<string, string> { ["src"] = href });
        }
    }

    /// <summary>
    /// Emit one list, ordered or not according to its own declared style.
    /// </summary>
    /// <remarks>A nested list resolves its own style name rather than inheriting its parent's: a
    /// numbered outline commonly alternates numbered and bulleted levels.</remarks>
    private static void BuildList(
        XElement listNode, InternalDocumentBuilder builder, Dictionary<string, bool> listStyleMap,
        Dictionary<string, OdfImage> imageData, Dictionary<string, string> formulaData, SecurityBudget budget)
    {
        string? styleName = OdfStyles.Attr(listNode, "style-name");
        bool ordered = styleName is not null && listStyleMap.TryGetValue(styleName, out bool o) && o;

        builder.PushList(ordered);
        foreach (var item in listNode.Elements())
        {
            if (item.Name.LocalName != "list-item")
                continue;
            foreach (var child in item.Elements())
            {
                switch (child.Name.LocalName)
                {
                    case "p":
                    case "h":
                    {
                        var text = ExtractNodeText(child);
                        if (text is not null)
                        {
                            var trimmed = text.Trim();
                            if (trimmed.Length > 0)
                                builder.PushListItem(trimmed, ordered, new List<TextAnnotation>(), null, null);
                        }
                        foreach (var frame in child.Descendants().Where(e => e.Name.LocalName == "frame"))
                            HandleFrame(frame, builder, imageData, formulaData);
                        break;
                    }
                    case "list":
                        budget.Enter();
                        BuildList(child, builder, listStyleMap, imageData, formulaData, budget);
                        budget.Leave();
                        break;
                }
            }
        }
        builder.EndList();
    }

    /// <summary>Ports `extract_odt_internal_headers_footers`. Reads styles.xml header/footer paragraphs.</summary>
    private static void ExtractHeadersFooters(XElement root, InternalDocumentBuilder builder)
    {
        foreach (var node in DescendantsAndSelf(root))
        {
            if (node.Name.LocalName == "header")
            {
                var text = ExtractNodeText(node);
                var trimmed = text?.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                {
                    uint idx = builder.PushParagraph(trimmed, new List<TextAnnotation>(), null, null);
                    builder.SetLayer(idx, ContentLayer.Header);
                }
            }
            else if (node.Name.LocalName == "footer")
            {
                var text = ExtractNodeText(node);
                var trimmed = text?.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                {
                    uint idx = builder.PushParagraph(trimmed, new List<TextAnnotation>(), null, null);
                    builder.SetLayer(idx, ContentLayer.Footer);
                }
            }
        }
    }

    // ── text / annotation collection ───────────────────────────────────────

    /// <summary>Ports `collect_odt_annotations`. Byte offsets are UTF-8 byte lengths (Rust `str::len`).</summary>
    private static (string Text, List<TextAnnotation> Annotations, List<ExtractedUri> Uris) CollectAnnotations(
        XElement node,
        Dictionary<string, OdtStyleProps> styleMap,
        Dictionary<string, string>? inlineFormulas)
    {
        var text = new StringBuilder();
        int byteLen = 0;
        var annotations = new List<TextAnnotation>();
        var uris = new List<ExtractedUri>();

        CollectInlineRun(node, styleMap, inlineFormulas, text, ref byteLen, annotations, uris);

        // Fallback: no children produced text → use the node's own direct text.
        if (text.Length == 0)
        {
            var own = NodeText(node);
            if (own is not null)
                text.Append(own);
        }

        return (text.ToString(), annotations, uris);
    }

    /// <summary>
    /// Ports `collect_inline_run`: walk a paragraph's inline children, flattening their text and
    /// recording byte-offset annotations.
    /// </summary>
    /// <remarks>
    /// Recursion is the point — reading only an element's first text child drops everything past
    /// one level of nesting, so a span inside a span, or a link wrapping a styled span, lost its
    /// tail (upstream #93/#94). It is also why a caption paragraph inside a `draw:text-box` is
    /// picked up here as well as by the caller's dedicated caption pass.
    /// </remarks>
    private static void CollectInlineRun(
        XElement node,
        Dictionary<string, OdtStyleProps> styleMap,
        Dictionary<string, string>? inlineFormulas,
        StringBuilder text,
        ref int byteLen,
        List<TextAnnotation> annotations,
        List<ExtractedUri> uris)
    {
        foreach (var child in node.Nodes())
        {
            if (child is XElement el)
            {
                if (InlineFormula(el, inlineFormulas) is { } latex)
                {
                    if (latex.Length == 0) continue;
                    uint from = (uint)byteLen;
                    text.Append('$').Append(latex).Append('$');
                    byteLen += Encoding.UTF8.GetByteCount(latex) + 2;
                    annotations.Add(new TextAnnotation { Start = from, End = (uint)byteLen, Kind = AnnotationKind.Math(false) });
                    continue;
                }
                switch (el.Name.LocalName)
                {
                    case "span":
                    {
                        uint start = (uint)byteLen;
                        CollectInlineRun(el, styleMap, inlineFormulas, text, ref byteLen, annotations, uris);
                        uint end = (uint)byteLen;
                        if (end == start)
                            continue;

                        var styleName = OdfStyles.Attr(el, "style-name");
                        if (styleName is not null && styleMap.TryGetValue(styleName, out var props))
                        {
                            if (props.Bold)
                                annotations.Add(Ann(start, end, AnnotationKind.Tag.Bold));
                            if (props.Italic)
                                annotations.Add(Ann(start, end, AnnotationKind.Tag.Italic));
                            if (props.Underline)
                                annotations.Add(Ann(start, end, AnnotationKind.Tag.Underline));
                            if (props.Strikethrough)
                                annotations.Add(Ann(start, end, AnnotationKind.Tag.Strikethrough));
                            if (props.Color is not null)
                                annotations.Add(new TextAnnotation
                                {
                                    Start = start,
                                    End = end,
                                    Kind = new AnnotationKind { Which = AnnotationKind.Tag.Color, Value = props.Color },
                                });
                            if (props.FontSize is not null)
                                annotations.Add(new TextAnnotation
                                {
                                    Start = start,
                                    End = end,
                                    Kind = new AnnotationKind { Which = AnnotationKind.Tag.FontSize, Value = props.FontSize },
                                });
                        }
                        break;
                    }
                    case "tab":
                        text.Append('\t');
                        byteLen += 1;
                        break;
                    case "s":
                        text.Append(' ', SpaceRun(el));
                        byteLen += SpaceRun(el);
                        break;
                    case "line-break":
                        text.Append('\n');
                        byteLen += 1;
                        break;
                    case "note":
                    case "annotation":
                    case "annotation-end":
                        // Footnotes, endnotes and comments become their own elements.
                        break;
                    case "page-number":
                    case "page-count":
                        // A pagination field caches whatever the authoring application last
                        // displayed there; with no layout pass there is nothing to resolve it to,
                        // and the cached value can be the editor's own placeholder (upstream #69).
                        break;
                    case "a":
                    {
                        int charStart = text.Length;
                        uint start = (uint)byteLen;
                        CollectInlineRun(el, styleMap, inlineFormulas, text, ref byteLen, annotations, uris);
                        uint end = (uint)byteLen;
                        if (end == start)
                            continue;
                        var linkText = text.ToString(charStart, text.Length - charStart);
                        var url = OdfStyles.Attr(el, "href") ?? "";
                        if (url.Length > 0)
                        {
                            annotations.Add(new TextAnnotation
                            {
                                Start = start,
                                End = end,
                                Kind = new AnnotationKind { Which = AnnotationKind.Tag.Link, Url = url, Title = null },
                            });
                            var kind = url.StartsWith('#') ? UriKind.Anchor
                                : url.StartsWith("mailto:", StringComparison.Ordinal) ? UriKind.Email
                                : UriKind.Hyperlink;
                            uris.Add(new ExtractedUri { Url = url, Label = linkText, Page = null, Kind = kind });
                        }
                        break;
                    }
                    default:
                    {
                        // An unknown wrapper (`text:ruby`, `text:meta`, a `draw:frame` holding a
                        // caption) is descended into rather than dropped.
                        // A formula in a drawing is its own element.
                        CollectInlineRun(el, styleMap, el.Name.LocalName is "frame" or "text-box" ? null : inlineFormulas,
                            text, ref byteLen, annotations, uris);
                        break;
                    }
                }
            }
            else if (child is XText xt)
            {
                text.Append(xt.Value);
                byteLen += Encoding.UTF8.GetByteCount(xt.Value);
            }
        }
    }

    /// <summary>The spaces a <c>text:s</c> stands for: XML collapses a run of them.</summary>
    private static int SpaceRun(XElement s) =>
        Math.Clamp(int.TryParse(OdfStyles.Attr(s, "c"), out int count) ? count : 1, 1, 256);

    /// <summary>
    /// The text of a node and everything below it. Blocks inside it (a cell's paragraphs, a nested
    /// list or table) are separated by line breaks. Ports `extract_node_text`.
    /// </summary>
    internal static string? ExtractNodeText(XElement node)
    {
        var sb = new StringBuilder();
        bool any = false;
        void Block(string? text)
        {
            text = text?.Trim();
            if (string.IsNullOrEmpty(text)) return;
            if (any) sb.Append('\n');
            sb.Append(text);
            any = true;
        }

        foreach (var child in node.Nodes())
        {
            Cancel.ThrowIfRequested();
            if (child is XText xt)
            {
                sb.Append(xt.Value);
                any = true;
                continue;
            }
            if (child is not XElement el) continue;
            switch (el.Name.LocalName)
            {
                case "tab" or "s" or "line-break":
                    if (el.Name.LocalName == "s") sb.Append(' ', SpaceRun(el));
                    else sb.Append(el.Name.LocalName == "tab" ? '\t' : '\n');
                    any = true;
                    break;
                // A comment's body is not part of the text it annotates. A pagination field carries
                // its last-rendered value as text (a slide master's page number placeholder reads
                // "<number>"), which is not something anyone wrote.
                case "annotation" or "annotation-end" or "page-number" or "page-count":
                    break;
                case "note":
                    Block(NoteInline(el));
                    break;
                case "p" or "h" or "list" or "list-item":
                    Block(ExtractNodeText(el));
                    break;
                case "table":
                    Block(string.Join("\n", ExtractTableCells(el).Select(row => string.Join(" | ", row))));
                    break;
                default:
                    if (ExtractNodeText(el) is { } text)
                    {
                        sb.Append(text);
                        any = true;
                    }
                    break;
            }
        }
        return any ? sb.ToString() : null;
    }

    /// <summary>A note where notes cannot be elements of their own: <c>[footnote 1: text]</c>. Ports
    /// `extract_note_inline`.</summary>
    private static string? NoteInline(XElement note)
    {
        string? Part(string name) =>
            note.Elements().FirstOrDefault(e => e.Name.LocalName == name) is { } part && ExtractNodeText(part)?.Trim() is { Length: > 0 } text ? text : null;

        string label = NoteLabel(note);
        return (Part("note-citation"), Part("note-body")) switch
        {
            ({ } citation, { } body) => $"[{label} {citation}: {body}]",
            (null, { } body) => $"[{label}: {body}]",
            ({ } citation, null) => $"[{label} {citation}]",
            _ => null,
        };
    }

    /// <summary>Ports `extract_frame_description`: svg:title, then svg:desc, then text:p children.</summary>
    private static string? ExtractFrameDescription(XElement frame)
    {
        foreach (var child in frame.Elements())
        {
            if (child.Name.LocalName == "title")
            {
                var t = NodeText(child)?.Trim();
                if (!string.IsNullOrEmpty(t))
                    return t;
            }
        }
        foreach (var child in frame.Elements())
        {
            if (child.Name.LocalName == "desc")
            {
                var t = NodeText(child)?.Trim();
                if (!string.IsNullOrEmpty(t))
                    return t;
            }
        }
        foreach (var child in frame.Elements())
        {
            if (child.Name.LocalName == "p")
            {
                var t = ExtractNodeText(child)?.Trim();
                if (!string.IsNullOrEmpty(t))
                    return t;
            }
        }
        return null;
    }

    // ── tables ─────────────────────────────────────────────────────────────

    /// <summary>Ports `extract_table_cells`. Handles direct rows and table-header-rows containers.</summary>
    internal static List<List<string>> ExtractTableCells(XElement tableNode) => ExtractTableRows(tableNode).Rows;

    private static (List<List<string>> Rows, bool FirstRowIsHeader) ExtractTableRows(XElement tableNode)
    {
        var rows = new List<List<string>>();
        bool firstRowIsHeader = false;
        foreach (var (rowNode, inHeader) in RowsOf(tableNode))
        {
            if (ExtractRowCells(rowNode) is not { } row) continue;
            firstRowIsHeader |= inHeader && rows.Count == 0;
            rows.Add(row);
        }
        return (rows, firstRowIsHeader);
    }

    private static IEnumerable<(XElement Row, bool InHeader)> RowsOf(XElement tableNode)
    {
        foreach (var child in tableNode.Elements())
        {
            if (child.Name.LocalName == "table-row") yield return (child, false);
            else if (child.Name.LocalName == "table-header-rows")
                foreach (var row in child.Elements().Where(e => e.Name.LocalName == "table-row")) yield return (row, true);
        }
    }

    /// <summary>Whether a cell with text stands for several columns, which the grid shows once.</summary>
    private static bool HasRepeatedContent(XElement tableNode) =>
        RowsOf(tableNode).SelectMany(r => r.Row.Elements()).Any(cell => cell.Name.LocalName == "table-cell"
            && uint.TryParse(OdfStyles.Attr(cell, "number-columns-repeated"), out uint repeated) && repeated > 1
            && !string.IsNullOrWhiteSpace(ExtractNodeText(cell)));

    private static List<string>? ExtractRowCells(XElement rowNode)
    {
        var rowCells = new List<string>();
        foreach (var cellNode in rowNode.Elements())
        {
            if (cellNode.Name.LocalName != "table-cell")
                continue;
            var cellText = ExtractNodeText(cellNode) ?? "";
            rowCells.Add(cellText.Trim());
        }
        return rowCells.Count == 0 ? null : rowCells;
    }

    // ── image / formula pre-extraction ─────────────────────────────────────

    /// <summary>Ports `pre_extract_images`. Maps <c>Pictures/*</c> href → (bytes, format).</summary>
    internal static Dictionary<string, OdfImage> PreExtractImages(ZipArchive archive)
    {
        var images = new Dictionary<string, OdfImage>();
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName;
            if (!name.StartsWith("Pictures/", StringComparison.Ordinal))
                continue;

            int dot = name.LastIndexOf('.');
            var ext = dot >= 0 ? name[(dot + 1)..].ToLowerInvariant() : "";
            var format = ext switch
            {
                "jpg" or "jpeg" => "jpeg",
                "png" => "png",
                "gif" => "gif",
                "webp" => "webp",
                "svg" => "svg",
                "bmp" => "bmp",
                "tiff" or "tif" => "tiff",
                _ => "png",
            };

            var buf = ZipBombValidator.ReadBounded(entry, MaxPartSize);
            total += buf.Length;
            if (total > MaxImagesSize) throw SecurityException.ContentTooLarge(total, MaxImagesSize);
            if (buf.Length > 0)
                images[name] = new OdfImage(buf, format);
        }
        return images;
    }

    /// <summary>Ports `pre_extract_formulas`. Maps embedded object dirs → the formula's LaTeX.</summary>
    internal static Dictionary<string, string> PreExtractFormulas(ZipArchive archive)
    {
        var formulas = new Dictionary<string, string>();
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName;
            if (!name.EndsWith("/content.xml", StringComparison.Ordinal) || name == "content.xml")
                continue;

            string xml = ReadText(entry);

            if (!xml.Contains("math", StringComparison.Ordinal))
                continue;

            var text = MathMl.ConvertMathmlStrToLatex(xml);
            if (text.Length == 0)
                continue;

            var dir = name[..^"/content.xml".Length];
            formulas[dir] = text;
            formulas[dir + "/"] = text;
        }
        return formulas;
    }

    // ── small helpers ──────────────────────────────────────────────────────

    /// <summary>
    /// Mirrors roxmltree <c>Node::text()</c> for an element: the value of the first child node
    /// when that child is a text (or CDATA) node, otherwise null.
    /// </summary>
    internal static string? NodeText(XElement el)
    {
        var first = el.FirstNode;
        return first is XText t ? t.Value : null;
    }

    private static IEnumerable<XElement> DescendantsAndSelf(XElement el)
    {
        yield return el;
        foreach (var d in el.Descendants())
            yield return d;
    }

    private static TextAnnotation Ann(uint start, uint end, AnnotationKind.Tag tag) =>
        new() { Start = start, End = end, Kind = new AnnotationKind { Which = tag } };

    // Mirrors Rust `str::trim_start_matches`: strips every leading occurrence of the prefix.
    private static string TrimStartStr(string s, string prefix)
    {
        while (prefix.Length > 0 && s.StartsWith(prefix, StringComparison.Ordinal))
            s = s[prefix.Length..];
        return s;
    }

    internal static string? ReadEntry(ZipArchive archive, string name)
    {
        var entry = archive.GetEntry(name);
        if (entry is null)
            return null;
        return ReadText(entry);
    }

    private static string ReadText(ZipArchiveEntry entry)
    {
        using var reader = new StreamReader(new MemoryStream(ZipBombValidator.ReadBounded(entry, MaxPartSize), writable: false));
        return Cancel.ReadToEnd(reader);
    }
}
