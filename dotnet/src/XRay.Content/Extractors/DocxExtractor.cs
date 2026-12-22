using System.Globalization;
using System.Text;
using System.Text.Json;
using XRay.Content.Core;
using XRay.Content.Core.Ocr;
using XRay.Content.Internal.Ooxml;
using XRay.Content.Rendering;
using XRay.Content.Types;

namespace XRay.Content.Extractors;

/// <summary>
/// Word document extractor. Ports `extractors/docx.rs` `build_internal_document` over a
/// DOCX parsed by <see cref="DocxReader"/>: emits headings/paragraphs/lists/tables/images and
/// header/footer/footnote layers, plus core/app/custom metadata (<see cref="DocxMetadata"/>).
/// </summary>
public sealed class DocxExtractor : IExtractor
{
    public IEnumerable<string> SupportedMimeTypes => new[]
    {
        "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        "application/docx",
        "application/vnd.ms-word.document.macroEnabled.12",
        "application/vnd.openxmlformats-officedocument.wordprocessingml.template",
        "application/vnd.ms-word.template.macroEnabled.12",
    };

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        using var pkg = new OoxmlPackage(content, config.SecurityLimits);
        var budget = SecurityBudget.FromConfig(config);
        var doc = DocxReader.Parse(pkg, budget);
        var internalDoc = BuildInternalDocument(doc);
        PopulateImages(doc, internalDoc);
        // Relationship targets are `word/`-relative ("media/image1.png"), which is the shape
        // `SourcePath` carries; the package wants the part name.
        OcrImageSource.AttachBytes(internalDoc, config, path =>
            PathSafety.ResolveContainerEntry("word", path) is { } part ? pkg.ReadBytes(part) : null);
        internalDoc.MimeType = mimeType;
        internalDoc.Metadata = BuildMetadata(pkg);
        internalDoc.ProcessingWarnings.AddRange(doc.Warnings);
        budget.Cells.Report(internalDoc.ProcessingWarnings, "docx");
        SetPages(doc, internalDoc);
        return internalDoc;
    }

    // ── build_internal_document (docx.rs) ──────────────────────────────────────
    private static InternalDocument BuildInternalDocument(DocxDocument doc) => new BodyBuilder(doc).Build();

    /// <summary>Turns the parsed document into elements. Ports <c>build_internal_document</c>.</summary>
    private sealed class BodyBuilder(DocxDocument doc)
    {
        private readonly InternalDocumentBuilder _builder = new("docx");
        private uint _page = 1;

        // The list open now: Word restates list and level on each paragraph, and never closes one.
        private long? _listId;
        private long _listLevel;
        private long _openLists;

        // A table of contents precedes the headings it points at, so links wait for the whole body.
        private readonly Dictionary<string, uint> _bookmarks = new(StringComparer.Ordinal);
        private readonly List<(uint Source, string Bookmark, RelationshipKind Kind)> _bookmarkLinks = new();
        private readonly Dictionary<uint, string> _listLabels = new();

        public InternalDocument Build()
        {
            uint drawingIndex = 0;
            foreach (var element in doc.Elements)
            {
                Cancel.ThrowIfRequested();
                switch (element.Kind)
                {
                    case DocElementKind.Paragraph: AddParagraph(element.Paragraph!); break;
                    case DocElementKind.Table: AddTable(element.Table!); break;
                    case DocElementKind.Drawing: AddDrawing(element.Drawing!, drawingIndex++); break;
                    case DocElementKind.PageBreak:
                        _builder.PushPageBreak(_page);
                        _page++;
                        break;
                }
            }
            CloseLists();

            // Word stores first-page, even-page and default variants as separate parts, often copies of
            // each other: each distinct text is written once, after the body.
            AddHeaderFooters(doc.ActiveHeaders, ContentLayer.Header);
            AddHeaderFooters(doc.ActiveFooters, ContentLayer.Footer);

            foreach (var note in doc.Footnotes)
                AddDefinition(note, new DocxNoteRef(note.Id, false).Key, _builder.PushFootnoteDefinition);
            foreach (var note in doc.Endnotes)
                AddDefinition(note, new DocxNoteRef(note.Id, true).Key, _builder.PushFootnoteDefinition);
            // A comment has the same shape as a footnote (a marker in the body and a definition
            // elsewhere), but a reader needs to tell a reviewer's remark from an authored note, so it
            // gets its own kind.
            foreach (var comment in doc.Comments)
                AddDefinition(comment, "cmt" + comment.Id, _builder.PushCommentDefinition);

            // The runs of one link share its bookmark, so a pair arrives once per run.
            foreach (var (source, bookmark, kind) in _bookmarkLinks.Distinct())
                _builder.PushRelationship(
                    source,
                    _bookmarks.TryGetValue(bookmark, out uint target)
                        ? RelationshipTarget.FromIndex(target)
                        : RelationshipTarget.FromKey(bookmark),
                    kind);

            var result = _builder.Build();
            AttachListLabels(result);
            return result;
        }

        private void CloseLists()
        {
            for (; _openLists > 0; _openLists--) _builder.EndList();
            _listId = null;
        }

        private void AddParagraph(DocxParagraph para)
        {
            var (text, annotations, formulas) = CollectRuns(para.Runs);
            if (text.Length == 0 && formulas.Count == 0)
            {
                CloseLists();
                // References with no text of their own follow the block before them.
                AddNoteRefs(para.NoteRefs);
                return;
            }

            bool hasText = text.AsSpan().Trim().Length > 0;
            byte? headingLevel = DocxReader.ResolveHeadingLevel(para.StyleId);
            uint? index = null;
            bool formulasLast = false;
            if (headingLevel is { } level)
            {
                CloseLists();
                if (hasText)
                {
                    index = AddHeading(para, level, text, annotations);
                    // References join the block before them, so the equations of a heading come after.
                    formulasLast = true;
                }
                else index = AddFormulas(formulas);
            }
            else if (IsQuoteStyle(para.StyleId))
            {
                CloseLists();
                _builder.PushQuoteStart();
                index = AddFormulas(formulas);
                if (hasText) index = _builder.PushParagraph(text, annotations, _page, null);
                _builder.PushQuoteEnd();
            }
            else if (para.NumId is { } listId)
            {
                index = AddFormulas(formulas);
                if (hasText) index = AddListItem(para, listId, text, annotations);
            }
            else
            {
                CloseLists();
                index = AddFormulas(formulas);
                if (hasText) index = _builder.PushParagraph(text, annotations, _page, null);
            }

            if (index is { } element)
            {
                Describe(element, para);
                AddLinks(element, para);
            }
            AddNoteRefs(para.NoteRefs);
            foreach (var commentId in ScanMarkers(text, "[cmt:"))
                if (commentId.Length > 0) _builder.PushCommentRef(commentId, "cmt" + commentId, _page);
            if (formulasLast) AddFormulas(formulas);
        }

        private uint AddHeading(DocxParagraph para, byte level, string text, List<TextAnnotation> annotations)
        {
            uint heading = _builder.PushHeading(level, text, _page, null);
            if (annotations.Count > 0) _builder.SetAnnotations(heading, annotations);
            if (para.ListLabel is { } label) _builder.SetListItemSourceLabel(heading, label);
            // Word has nine heading levels and Markdown six.
            if (level == 6 && DocxReader.ResolveOutlineLevel(para.StyleId) is >= 6 and <= 8 and var outline)
                _builder.SetAttribute(heading, InternalElement.SourceHeadingLevelAttribute,
                    (outline + 1).ToString(CultureInfo.InvariantCulture));
            return heading;
        }

        private uint AddListItem(DocxParagraph para, long listId, string text, List<TextAnnotation> annotations)
        {
            long level = para.NumLevel ?? 0;
            bool isOrdered = doc.NumberingOrdered.TryGetValue((listId, level), out var ordered) && ordered;
            if (_listId != listId)
            {
                CloseLists();
                _builder.PushList(isOrdered);
                _listId = listId;
                _openLists = 1;
            }
            else if (level > _listLevel)
            {
                for (long i = _listLevel; i < level; i++, _openLists++) _builder.PushList(isOrdered);
            }
            else
            {
                for (long i = level; i < _listLevel && _openLists > 0; i++, _openLists--) _builder.EndList();
            }
            _listLevel = level;

            uint item = _builder.PushListItem(text, isOrdered, annotations, _page, null);
            if (para.ListLabel is { } label) _listLabels[item] = label;
            return item;
        }

        /// <summary>
        /// Attach the label Word paints to each list item, except a plain <c>N.</c> on the Nth item of
        /// its list, which is what a renderer writes anyway (<c>attach_word_list_labels</c>).
        /// </summary>
        private void AttachListLabels(InternalDocument document)
        {
            var positions = new Stack<int>();
            for (int i = 0; i < document.Elements.Count; i++)
            {
                var element = document.Elements[i];
                switch (element.Kind.Tag)
                {
                    case ElementKindTag.ListStart: positions.Push(0); break;
                    case ElementKindTag.ListEnd: positions.TryPop(out _); break;
                    case ElementKindTag.ListItem:
                        int? position = positions.TryPop(out int before) ? before + 1 : null;
                        if (position is { } counted) positions.Push(counted);
                        if (!_listLabels.TryGetValue((uint)i, out var label)) break;
                        if (!element.Kind.Ordered || label != $"{position}.") element.SetListItemSourceLabel(label);
                        break;
                }
            }
        }

        /// <summary>Emit display equations. Returns the first one's index.</summary>
        private uint? AddFormulas(List<string> formulas)
        {
            uint? first = null;
            foreach (var formula in formulas)
            {
                uint index = _builder.PushFormula(formula, _page, null);
                first ??= index;
            }
            return first;
        }

        private void Describe(uint element, DocxParagraph para)
        {
            if (DocxReader.ResolveStyleName(para.StyleId) is { } styleName)
                _builder.SetAttribute(element, InternalElement.StyleNameAttribute, styleName);
            if (para.InTableOfContents) _builder.SetAttribute(element, InternalElement.TocEntryAttribute, "true");
            foreach (var bookmark in para.Bookmarks ?? new()) _bookmarks.TryAdd(bookmark, element);
        }

        private void AddLinks(uint element, DocxParagraph para)
        {
            for (int i = 0; i < para.Runs.Count; i++)
            {
                var run = para.Runs[i];
                if (run.MathLatex is not null || run.Text.Length == 0 || run.HyperlinkUrl is not { } url) continue;

                if (url.StartsWith('#'))
                    _bookmarkLinks.Add((element, url[1..],
                        para.InTableOfContents ? RelationshipKind.TocEntry : RelationshipKind.InternalLink));
                // A link of several runs is labelled with all of them, at its first run.
                string label = run.Text;
                if (para.LinkRanges?.FirstOrDefault(range => range.Start == i) is { End: > 0 } link)
                    label = string.Concat(para.Runs.Take(link.End).Skip(link.Start).Select(r => r.Text));
                _builder.PushUri(new ExtractedUri { Url = url, Label = label, Kind = UriKind.Hyperlink });
            }
        }

        /// <summary>Emit note references. Their markers are in the text, where the author put them.</summary>
        private void AddNoteRefs(List<DocxNoteRef>? refs)
        {
            foreach (var note in refs ?? new())
                _builder.SetAttribute(_builder.PushFootnoteRef(note.Id, note.Key, _page), RenderCommon.InlineMarkerAttribute, "true");
        }

        private void AddTable(DocxTable table)
        {
            CloseLists();
            if (!string.IsNullOrEmpty(table.Caption)) _builder.PushParagraph(table.Caption!, new(), _page, null);
            if (DocxTables.Convert(table) is { } converted)
            {
                uint index = _builder.PushTable(converted, _page, null);
                converted.PageNumber = _page;
                // The cells hold Markdown (links, emphasis); plain output takes the same grid as text.
                _builder.SetAttribute(index, InternalElement.PlainTextAttribute, RenderCommon.RenderTablePlain(
                    DocxTables.Grid(table, p => DocxRuns.ToText(p.Runs, delimitMath: true))));
            }
            AddNoteRefs(table.NoteRefs);
        }

        private void AddDrawing(DocxDrawing drawing, uint index)
        {
            // A drawn shape has no picture, so no image element carries its description; what the
            // author wrote about it is a paragraph in its place. A text box is one paragraph too: its
            // inner paragraphs are layout and must not become headings or list items.
            string? description = drawing.ImageRid is null && drawing.HasDescription
                && drawing.Description!.Any(char.IsLetterOrDigit) ? drawing.Description : null;
            foreach (var text in drawing.TextBoxes.Prepend(description))
            {
                if (string.IsNullOrWhiteSpace(text)) continue;
                CloseLists();
                _builder.PushParagraph(text, new(), _page, null);
            }
            if (drawing.ImageRid is null) return;

            CloseLists();
            var element = InternalElement.TextElement(ElementKind.Image(index), drawing.Description ?? "", 0);
            element.Page = _page;
            element.Bbox = AnchorBox(drawing);
            if (doc.ImageRelationships.TryGetValue(drawing.ImageRid, out var path)) element.SetAttribute("image_uri", path);
            if (drawing.Extent is { } extent)
            {
                element.SetAttribute("width_inches", (extent.Cx / 914_400.0).ToString("F2", CultureInfo.InvariantCulture));
                element.SetAttribute("height_inches", (extent.Cy / 914_400.0).ToString("F2", CultureInfo.InvariantCulture));
            }
            // Without a description the image carries only its shape name ("Picture 1"), which is not
            // document text.
            if (!drawing.HasDescription) element.SetAttribute(InternalElement.ImageReferenceAttribute, "true");
            _builder.PushElement(element);
        }

        private static BoundingBox? AnchorBox(DocxDrawing drawing)
        {
            const double EmuPerPoint = 914_400.0 / 72.0;
            if (drawing.Offset is not { } at) return null;
            var (cx, cy) = drawing.Extent ?? (0, 0);
            if (at is (0, 0) && cx == 0 && cy == 0) return null;
            return new BoundingBox
            {
                X0 = at.X / EmuPerPoint,
                Y0 = at.Y / EmuPerPoint,
                X1 = ((double)at.X + cx) / EmuPerPoint,
                Y1 = ((double)at.Y + cy) / EmuPerPoint,
            };
        }

        private void AddHeaderFooters(List<DocxHeaderFooter> parts, ContentLayer layer)
        {
            var written = new HashSet<string>(StringComparer.Ordinal);
            foreach (var part in parts)
            {
                var (text, annotations) = DocxRuns.JoinMarkdown(part.Paragraphs, "\n");
                if (text.Length > 0 && written.Add("p:" + text))
                    _builder.SetLayer(_builder.PushParagraph(text, annotations, null, null), layer);
                foreach (var table in part.Tables)
                {
                    if (DocxTables.Convert(table) is not { } converted) continue;
                    if (!written.Add("t:" + JsonSerializer.Serialize(converted.Cells))) continue;
                    _builder.SetLayer(_builder.PushTable(converted, null, null), layer);
                }
            }
        }

        private void AddDefinition(DocxNote note, string key, Func<string, string, uint?, uint> push)
        {
            var (text, annotations) = DocxRuns.JoinMarkdown(note.Paragraphs, " ");
            if (text.Length == 0) return;
            uint index = push(text, key, null);
            if (annotations.Count > 0) _builder.SetAnnotations(index, annotations);
            _builder.SetLayer(index, ContentLayer.Footnote);
        }
    }

    /// <summary>Build one <see cref="ExtractedImage"/> per drawing (index = image_index) so the
    /// renderers can resolve alt text / source path. Mirrors the Rust extractor's placeholder images.</summary>
    private static void PopulateImages(DocxDocument doc, InternalDocument internalDoc)
    {
        var pageNumbers = DrawingPageNumbers(doc);
        for (int i = 0; i < doc.Drawings.Count; i++)
        {
            var d = doc.Drawings[i];
            string? sourcePath = d.ImageRid is not null && doc.ImageRelationships.TryGetValue(d.ImageRid, out var t) ? t : null;
            string format = sourcePath is not null && sourcePath.Contains('.')
                ? sourcePath[(sourcePath.LastIndexOf('.') + 1)..].ToLowerInvariant()
                : "png";
            internalDoc.Images.Add(new ExtractedImage
            {
                ImageIndex = (uint)i,
                Description = d.Description,
                Format = format,
                SourcePath = sourcePath,
                PageNumber = pageNumbers[i],
            });
        }
    }

    /// <summary>
    /// The 1-based page each drawing appears on, in drawing order.
    /// </summary>
    /// <remarks>
    /// Derived by walking the parsed element list, the way table page numbers are. Upstream used
    /// to search the rendered markdown for an <c>![alt](image_N)</c> placeholder, but every
    /// drawing renders to the same target, so the per-image key it asked for never existed and
    /// every image was reported as page 1 (xberg-io/xberg#1546). Walking the elements is also
    /// independent of whether placeholders were rendered at all.
    /// </remarks>
    private static uint[] DrawingPageNumbers(DocxDocument doc)
    {
        var pages = new uint[doc.Drawings.Count];
        Array.Fill(pages, 1u);
        uint currentPage = 1;
        int drawingIndex = 0;
        foreach (var el in doc.Elements)
        {
            switch (el.Kind)
            {
                case DocElementKind.PageBreak:
                    currentPage++;
                    break;
                case DocElementKind.Drawing:
                    if (drawingIndex < pages.Length) pages[drawingIndex] = currentPage;
                    drawingIndex++;
                    break;
            }
        }
        return pages;
    }

    // ── pages, from the form feeds of the plain text ───────────────────────────
    /// <summary>Set <c>metadata.pages</c> and one <see cref="PageContent"/> per page.</summary>
    private static void SetPages(DocxDocument doc, InternalDocument result)
    {
        string text = BuildPlainText(doc);
        var boundaries = new List<object>();
        var infos = new List<object>();
        result.PrebuiltPages = new();
        result.RenderPrebuiltPages = true;

        uint page = 1;
        int byteStart = 0;
        foreach (string content in text.Split('\f'))
        {
            Cancel.ThrowIfRequested();
            int byteEnd = byteStart + Encoding.UTF8.GetByteCount(content);
            boundaries.Add(new BoundaryDto(byteStart, byteEnd, page));
            infos.Add(new PageInfoDto(page));
            byteStart = byteEnd + 1;

            var tables = result.Tables.Where(table => table.PageNumber == page).ToList();
            var images = result.Images.Where(image => image.PageNumber == page).Select(image => image.ImageIndex).ToList();
            result.PrebuiltPages.Add(new PageContent
            {
                PageNumber = page,
                Content = TrimBlankLines(content),
                Tables = tables,
                ImageIndices = images,
                IsBlank = content.Where(c => !char.IsWhiteSpace(c)).Take(3).Count() < 3 && tables.Count == 0 && images.Count == 0,
            });
            page++;
        }
        if (infos.Count == 1 && text.Length == 0) return;

        result.Metadata.Pages = new PageStructure
        {
            TotalCount = (uint)infos.Count,
            UnitType = PageUnitType.Page,
            Boundaries = boundaries,
            Pages = infos,
        };
    }

    /// <summary>The text without the blank lines around it; the indentation of its first line stays.</summary>
    private static string TrimBlankLines(string text)
    {
        string trimmed = text.TrimEnd();
        int start = trimmed.Length - trimmed.AsSpan().TrimStart().Length;
        int lineStart = start == 0 ? 0 : trimmed.LastIndexOf('\n', start - 1) + 1;
        return trimmed[lineStart..];
    }

    private sealed record BoundaryDto(int ByteStart, int ByteEnd, uint PageNumber);

    /// <summary>Ports `Document::to_plain_text` (used for page-boundary computation).</summary>
    private static string BuildPlainText(DocxDocument doc)
    {
        var sb = new StringBuilder();
        void EnsureBlank()
        {
            if (sb.Length == 0) return;
            if (sb.Length >= 2 && sb[^1] == '\n' && sb[^2] == '\n') return;
            if (sb[^1] != '\n') sb.Append('\n');
            sb.Append('\n');
        }

        foreach (var el in doc.Elements)
        {
            switch (el.Kind)
            {
                case DocElementKind.Paragraph:
                    var para = el.Paragraph!;
                    var t = DocxRuns.ToText(para.Runs);
                    if (t.Length == 0) break;
                    EnsureBlank();
                    if (para.ListLabel is { } label && DocxReader.ResolveHeadingLevel(para.StyleId) is not null)
                        sb.Append(label).Append(' ');
                    sb.Append(t);
                    break;
                case DocElementKind.Table:
                    EnsureBlank();
                    if (el.Table!.Caption is { } caption) sb.Append(caption).Append("\n\n");
                    foreach (var row in DocxTables.Grid(el.Table, p => DocxRuns.ToText(p.Runs)))
                        sb.AppendJoin('\t', row).Append('\n');
                    break;
                case DocElementKind.Drawing:
                    if (el.Drawing!.HasDescription) { EnsureBlank(); sb.Append(el.Drawing.Description); }
                    foreach (string box in el.Drawing.TextBoxes) { EnsureBlank(); sb.Append(box); }
                    break;
                case DocElementKind.PageBreak:
                    sb.Append('\f');
                    break;
            }
        }

        int nextNumber = doc.NoteNumbers.Count + 1;
        AppendNotes(sb, doc, doc.Footnotes, isEndnote: false, ref nextNumber);
        AppendNotes(sb, doc, doc.Endnotes, isEndnote: true, ref nextNumber);
        return sb.ToString().Trim();
    }

    /// <summary>Notes under their reading-order numbers; one nothing refers to is numbered after them.</summary>
    private static void AppendNotes(StringBuilder sb, DocxDocument doc, List<DocxNote> notes, bool isEndnote, ref int nextNumber)
    {
        if (notes.Count == 0) return;
        sb.Append("\n\n");
        foreach (var note in notes)
        {
            string text = string.Join(" ", note.Paragraphs.Select(p => DocxRuns.ToText(p.Runs)));
            if (text.Length == 0) continue;
            int number = doc.NoteNumbers.TryGetValue(new DocxNoteRef(note.Id, isEndnote).Key, out int known) ? known : nextNumber++;
            sb.Append($"{number}: {text}\n");
        }
    }

    private static bool IsQuoteStyle(string? style)
    {
        if (style is null) return false;
        var lower = style.ToLowerInvariant();
        return lower is "quote" or "blockquote" or "intenseq" or "intensequote" || lower.Contains("quote");
    }

    /// <summary>
    /// Yield the payload of every <c>{prefix}…]</c> marker in <paramref name="text"/>, scanning
    /// left to right and resuming after each closing bracket. An unterminated marker ends the scan.
    /// </summary>
    private static IEnumerable<string> ScanMarkers(string text, string prefix)
    {
        int searchStart = 0;
        while (searchStart <= text.Length)
        {
            int start = text.IndexOf(prefix, searchStart, StringComparison.Ordinal);
            if (start < 0) yield break;
            int end = text.IndexOf(']', start);
            if (end < 0) yield break;
            yield return text[(start + prefix.Length)..end];
            searchStart = end + 1;
        }
    }

    /// <summary>
    /// The text of a paragraph's runs, its note markers in place, with inline equations in place as
    /// <c>$latex$</c>, the formatting as annotations, and the display equations, which become elements
    /// of their own. Ports Rust <c>collect_run_annotations</c>; offsets are UTF-8 byte offsets,
    /// matching the Rust <c>String::len()</c> the renderers expect.
    /// </summary>
    private static (string Text, List<TextAnnotation> Annotations, List<string> Formulas) CollectRuns(List<DocxRun> runs)
    {
        var text = new StringBuilder();
        var annotations = new List<TextAnnotation>();
        var formulas = new List<string>();
        uint offset = 0;

        foreach (var run in runs)
        {
            if (run.MathLatex is { Length: > 0 } display && run.MathDisplay)
            {
                formulas.Add(display);
                continue;
            }
            if (run.MathLatex is { } inline)
            {
                if (inline.Length > 0) Append("$" + inline + "$", AnnotationKind.Math(display: false));
                continue;
            }
            foreach (var (piece, noteLabel) in DocxRuns.Pieces(run))
            {
                if (noteLabel is null) AppendFormatted(run, piece);
                else Append(piece, AnnotationKind.NoteReference(noteLabel));
            }
        }

        MergeAdjacentAnnotations(annotations);
        return (text.ToString(), annotations, formulas);

        void Append(string piece, AnnotationKind? kind)
        {
            uint start = offset;
            text.Append(piece);
            offset += (uint)Encoding.UTF8.GetByteCount(piece);
            if (kind is not null) annotations.Add(new TextAnnotation { Start = start, End = offset, Kind = kind });
        }

        void AppendFormatted(DocxRun run, string piece)
        {
            uint start = offset;
            Append(piece, null);
            uint end = offset;

            void Add(AnnotationKind kind) =>
                annotations.Add(new TextAnnotation { Start = start, End = end, Kind = kind });

            if (run.Bold) Add(new AnnotationKind { Which = AnnotationKind.Tag.Bold });
            if (run.Italic) Add(new AnnotationKind { Which = AnnotationKind.Tag.Italic });
            if (run.Underline) Add(new AnnotationKind { Which = AnnotationKind.Tag.Underline });
            if (run.Strike) Add(new AnnotationKind { Which = AnnotationKind.Tag.Strikethrough });
            if (run.Subscript) Add(new AnnotationKind { Which = AnnotationKind.Tag.Subscript });
            if (run.Superscript) Add(new AnnotationKind { Which = AnnotationKind.Tag.Superscript });
            if (run.FontSize is { } sz)
            {
                double pts = sz / 2.0;
                string value = pts == Math.Floor(pts)
                    ? $"{(uint)pts}pt"
                    : pts.ToString("0.0", CultureInfo.InvariantCulture) + "pt";
                Add(new AnnotationKind { Which = AnnotationKind.Tag.FontSize, Value = value });
            }
            if (run.FontColor is { } color)
                Add(new AnnotationKind { Which = AnnotationKind.Tag.Color, Value = "#" + color });
            if (run.Highlight) Add(new AnnotationKind { Which = AnnotationKind.Tag.Highlight });
            if (run.HyperlinkUrl is { } url)
                Add(new AnnotationKind { Which = AnnotationKind.Tag.Link, Url = url, Title = null });
        }
    }

    /// <summary>
    /// Merge adjacent or overlapping annotations of the same kind. Consecutive runs with the
    /// same formatting each produce their own annotation; without merging the markdown renderer
    /// would close and immediately reopen markers (<c>**a****b**</c> instead of <c>**ab**</c>).
    /// </summary>
    private static void MergeAdjacentAnnotations(List<TextAnnotation> annotations)
    {
        if (annotations.Count < 2) return;

        static int KindKey(AnnotationKind k) => k.Which switch
        {
            AnnotationKind.Tag.Bold => 0,
            AnnotationKind.Tag.Italic => 1,
            AnnotationKind.Tag.Underline => 2,
            AnnotationKind.Tag.Strikethrough => 3,
            AnnotationKind.Tag.Subscript => 4,
            AnnotationKind.Tag.Superscript => 5,
            AnnotationKind.Tag.Highlight => 6,
            AnnotationKind.Tag.Code => 7,
            AnnotationKind.Tag.Link => 8,
            _ => 255,
        };

        // Simple kinds match by discriminant; links match only on identical url + title.
        static bool SameKindForMerge(AnnotationKind a, AnnotationKind b) => a.Which == b.Which && a.Which switch
        {
            AnnotationKind.Tag.Bold or AnnotationKind.Tag.Italic or AnnotationKind.Tag.Underline
                or AnnotationKind.Tag.Strikethrough or AnnotationKind.Tag.Subscript
                or AnnotationKind.Tag.Superscript or AnnotationKind.Tag.Highlight
                or AnnotationKind.Tag.Code => true,
            AnnotationKind.Tag.Link => a.Url == b.Url && a.Title == b.Title,
            _ => false,
        };

        static bool IsMergeable(AnnotationKind k) => KindKey(k) != 255;

        // Stable sort by (kind, start) so same-kind runs land next to each other in text order.
        var sorted = annotations
            .Select((a, i) => (a, i))
            .OrderBy(t => KindKey(t.a.Kind))
            .ThenBy(t => t.a.Start)
            .ThenBy(t => t.i)
            .Select(t => t.a)
            .ToList();

        var merged = new List<TextAnnotation>(sorted.Count);
        int p = 0;
        while (p < sorted.Count)
        {
            var ann = sorted[p];
            if (IsMergeable(ann.Kind))
            {
                int q = p + 1;
                while (q < sorted.Count && SameKindForMerge(sorted[q].Kind, ann.Kind) && sorted[q].Start <= ann.End)
                {
                    ann.End = Math.Max(ann.End, sorted[q].End);
                    q++;
                }
                merged.Add(ann);
                p = q;
            }
            else
            {
                merged.Add(ann);
                p++;
            }
        }

        annotations.Clear();
        annotations.AddRange(merged);
    }

    // ── metadata ───────────────────────────────────────────────────────────────
    private static Metadata BuildMetadata(OoxmlPackage pkg)
    {
        var core = OfficeMetadata.ExtractCore(pkg);
        var app = OfficeMetadata.ExtractApp(pkg);
        var custom = OfficeMetadata.ExtractCustom(pkg);

        var additional = new Dictionary<string, JsonElement>();
        void AddNum(string key, int? v) { if (v is not null) additional[key] = JsonNumber(v.Value); }
        void AddStr(string key, string? v) { if (v is not null) additional[key] = JsonString(v); }

        AddNum("page_count", app.Pages);
        AddNum("word_count", app.Words);
        AddNum("character_count", app.Characters);
        AddNum("line_count", app.Lines);
        AddNum("paragraph_count", app.Paragraphs);
        AddStr("template", app.Template);
        AddStr("company", app.Company);
        AddNum("total_editing_time_minutes", app.TotalTime);
        AddStr("application", app.Application);
        AddStr("revision", core.Revision);
        AddStr("category", core.Category);
        AddStr("content_status", core.ContentStatus);
        AddStr("description", core.Description);
        // #230: surface both the raw DocSecurity value and the decoded ECMA-376 flags so a
        // consumer can tell a read-only-recommended or password-protected document apart
        // without knowing the bit layout.
        if (app.DocSecurity is { } docSecurity)
        {
            additional[OfficeMetadata.DocSecurityKey] = JsonNumber(docSecurity);
            foreach (var (key, value) in OfficeMetadata.DecodeDocSecurityFlags(docSecurity))
                additional[key] = JsonBool(value);
        }
        // Custom properties also surface as `custom_<name>` entries in `additional`.
        foreach (var (k, v) in custom) additional["custom_" + k] = v;

        var docxMeta = new DocxMetadata
        {
            CoreProperties = CoreToElement(core),
            AppProperties = AppToElement(app),
            CustomProperties = custom.Count > 0 ? custom : new(),
        };

        List<string>? keywords = core.Keywords is { } kw
            ? kw.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToList()
            : null;

        return new Metadata
        {
            Title = core.Title,
            Subject = core.Subject,
            Authors = core.Creator is { } c ? new List<string> { c } : null,
            Keywords = keywords,
            Language = core.Language,
            CreatedAt = core.Created,
            ModifiedAt = core.Modified,
            CreatedBy = core.Creator,
            ModifiedBy = core.LastModifiedBy,
            Format = new FormatMetadata { FormatType = "docx", Payload = docxMeta },
            Additional = additional,
        };
    }

    private static JsonElement CoreToElement(CoreProperties c) => DictToElement(new()
    {
        ["title"] = c.Title, ["subject"] = c.Subject, ["creator"] = c.Creator, ["keywords"] = c.Keywords,
        ["description"] = c.Description, ["last_modified_by"] = c.LastModifiedBy, ["revision"] = c.Revision,
        ["created"] = c.Created, ["modified"] = c.Modified, ["category"] = c.Category,
        ["content_status"] = c.ContentStatus, ["language"] = c.Language, ["identifier"] = c.Identifier,
        ["version"] = c.Version, ["last_printed"] = c.LastPrinted,
    });

    private static JsonElement AppToElement(AppProperties a) => DictToElement(new()
    {
        ["application"] = a.Application, ["app_version"] = a.AppVersion, ["template"] = a.Template,
        ["total_time"] = a.TotalTime, ["pages"] = a.Pages, ["words"] = a.Words, ["characters"] = a.Characters,
        ["characters_with_spaces"] = a.CharactersWithSpaces, ["lines"] = a.Lines, ["paragraphs"] = a.Paragraphs,
        ["company"] = a.Company, ["doc_security"] = a.DocSecurity, ["scale_crop"] = a.ScaleCrop,
        ["links_up_to_date"] = a.LinksUpToDate, ["shared_doc"] = a.SharedDoc, ["hyperlinks_changed"] = a.HyperlinksChanged,
    });

    /// <summary>Serialize a key→value map to a JsonElement, omitting null values (canonicalizer
    /// strips nulls on both sides, so non-null-only is equivalent).</summary>
    private static JsonElement DictToElement(Dictionary<string, object?> map)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            foreach (var (k, v) in map)
            {
                if (v is null) continue;
                w.WritePropertyName(k);
                switch (v)
                {
                    case string s: w.WriteStringValue(s); break;
                    case int n: w.WriteNumberValue(n); break;
                    case bool bo: w.WriteBooleanValue(bo); break;
                    default: w.WriteStringValue(v.ToString()); break;
                }
            }
            w.WriteEndObject();
        }
        return JsonDocument.Parse(stream.ToArray()).RootElement.Clone();
    }

    private static JsonElement JsonString(string s) =>
        JsonDocument.Parse(JsonSerializer.Serialize(s)).RootElement.Clone();

    private static JsonElement JsonNumber(int n) =>
        JsonDocument.Parse(n.ToString(System.Globalization.CultureInfo.InvariantCulture)).RootElement.Clone();

    private static JsonElement JsonBool(bool b) =>
        JsonDocument.Parse(b ? "true" : "false").RootElement.Clone();
}
