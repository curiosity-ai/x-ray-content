using System.Text;
using System.Text.Json;
using XRay.Content.Core;
using XRay.Content.Internal;
using XRay.Content.Internal.Cfb;
using XRay.Content.Internal.Doc;
using XRay.Content.Types;

namespace XRay.Content.Extractors;

/// <summary>
/// Native Word 97-2003 binary (.doc) extractor. Ports <c>extractors/doc.rs</c>: turns the paragraphs, notes,
/// tables and pictures <see cref="DocReader"/> finds into document elements. Word 6/95 documents give text only.
/// </summary>
public sealed class DocExtractor : IExtractor
{
    public IEnumerable<string> SupportedMimeTypes => new[] { "application/msword" };

    // Higher than the default so it wins over any generic handler for application/msword.
    public int Priority => 60;

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        var comp = CompoundFile.Open(content);

        var meta = new OleUtil.OleMetadata();
        if (comp.TryReadStream("/\x05SummaryInformation") is { } si) OleUtil.ParseSummaryInfo(si, meta);
        if (comp.TryReadStream("/\x05DocumentSummaryInformation") is { } dsi) OleUtil.ParseSummaryInfo(dsi, meta);

        byte[] wordDoc = comp.TryReadStream("/WordDocument")
            ?? throw new InvalidDataException("Failed to open stream 'WordDocument'");
        if (wordDoc.Length < 12) throw new InvalidDataException("WordDocument stream too short");

        int magic = OleUtil.U16(wordDoc, 0), version = OleUtil.U16(wordDoc, 2), flags = OleUtil.U16(wordDoc, 0x0A);
        if (magic is not (0xA5EC or 0xA5DC))
            throw new InvalidDataException($"Invalid DOC magic number: 0x{magic:X4}, expected 0xA5DC or 0xA5EC");

        bool readPictures = config.NeedsImageData();
        var budget = SecurityBudget.FromConfig(config);
        var warnings = new List<string>();
        DocContent extracted;
        if (magic == 0xA5DC || version is >= 0x65 and <= 0x68)
        {
            if ((flags & 0x0004) != 0)
                throw new InvalidDataException(
                    "Fast-saved Word 6/95 documents are not supported; save the document without fast-save history and retry");
            if (readPictures) warnings.Add("Embedded pictures in DOC Word 6/95 documents are not extracted");
            extracted = new DocContent { PlainText = DocPlainText.Word6(wordDoc) };
        }
        else
        {
            byte[] tableStream = comp.TryReadStream((flags & 0x0200) != 0 ? "/1Table" : "/0Table") ?? Array.Empty<byte>();
            extracted = DocReader.Read(
                comp, wordDoc, tableStream, readPictures, config.SecurityLimits ?? new SecurityLimits(), budget, warnings);
        }

        var doc = new InternalDocument("doc") { MimeType = mimeType };

        var additional = new Dictionary<string, JsonElement>();
        if (meta.RevisionNumber is { } rev) additional["revision"] = JsonStr(rev);
        additional["extraction_method"] = JsonStr("native_ole");

        List<string>? authors = meta.Author is { } a ? new List<string> { a } : null;
        doc.Metadata = new Metadata
        {
            Title = meta.Title,
            Subject = meta.Subject,
            Authors = authors,
            CreatedBy = meta.Author,
            ModifiedBy = meta.LastAuthor,
            Additional = additional,
        };

        foreach (string warning in warnings.Distinct())
            doc.ProcessingWarnings.Add(new ProcessingWarning { Source = "doc", Message = warning });
        foreach (var picture in extracted.Pictures) doc.Images.Add(picture.Image);

        if (extracted.PlainText is { } text)
        {
            PushBlankLineChunks(doc, budget.Fit(text));
        }
        else
        {
            PushParagraphElements(doc, extracted, budget);
            PushSubdocuments(doc, extracted.Subdocuments);
            budget.Cells.Report(doc.ProcessingWarnings, "doc");
        }

        return doc;
    }

    /// <summary>
    /// Whether a chunk looks like a heading, by shape rather than by style.
    /// </summary>
    /// <remarks>
    /// Used only for documents whose style sheet declares no heading style at all. Deriving
    /// headings purely from <c>istd</c> would delete all 13 headings from one reporter document
    /// and all 12 from another, because both style their headings as bold <c>Normal</c>. Half the
    /// corpus does. Shape is the only signal those documents carry (xberg-io/xberg#1553).
    /// </remarks>
    private static bool LooksLikeHeading(string text, string? next) =>
        !text.Contains('\n')
        && Encoding.UTF8.GetByteCount(text) <= 80
        && !text.EndsWith('.') && !text.EndsWith(':') && !text.EndsWith(';')
        && next is { Length: > 0 } && Encoding.UTF8.GetByteCount(next) > Encoding.UTF8.GetByteCount(text);

    /// <summary>
    /// Write the text outside the body after it, the way the DOCX extractor does: headers and footers on their
    /// own layers, one paragraph per line; each note and comment as one definition; text boxes as body text.
    /// </summary>
    private static void PushSubdocuments(InternalDocument doc, List<DocSubdocument> subdocuments)
    {
        int footnotes = 0, endnotes = 0, comments = 0;
        foreach (var (story, lines) in subdocuments)
        {
            Cancel.ThrowIfRequested();
            string? anchor = story switch
            {
                DocStoryKind.Footnote => $"fn{++footnotes}",
                DocStoryKind.Endnote => $"en{++endnotes}",
                DocStoryKind.Comment => $"cmt{++comments}",
                _ => null,
            };
            var layer = story switch
            {
                DocStoryKind.Header or DocStoryKind.HeaderFooter => ContentLayer.Header,
                DocStoryKind.Footer => ContentLayer.Footer,
                DocStoryKind.TextBox => ContentLayer.Body,
                _ => ContentLayer.Footnote,
            };
            if (anchor is null)
            {
                foreach (var (text, annotations) in lines) Push(ElementKind.Paragraph, text, annotations);
                continue;
            }

            var note = new AnnotatedText();
            foreach (var (text, annotations) in lines)
            {
                if (note.Length > 0) note.Append(" ");
                note.AppendAnnotated(text, annotations);
            }
            Push(story == DocStoryKind.Comment ? ElementKind.CommentDefinition : ElementKind.FootnoteDefinition,
                note.ToString(), note.Annotations);

            void Push(ElementKind kind, string text, List<TextAnnotation> annotations)
            {
                var element = InternalElement.TextElement(kind, text, 0);
                element.Annotations = annotations;
                element.Layer = layer;
                element.Anchor = anchor;
                doc.PushElement(element);
            }
        }
    }

    /// <summary>Emit one element per blank-line-separated chunk.</summary>
    /// <remarks>
    /// Only reachable for documents that carry no paragraph properties, where Word's own
    /// paragraph boundaries are not available. It merges any two paragraphs not separated by a
    /// blank line, which is why it is no longer the main path.
    /// </remarks>
    private static void PushBlankLineChunks(InternalDocument doc, string content)
    {
        var chunks = content.Split("\n\n");
        for (int i = 0; i < chunks.Length; i++)
        {
            string trimmed = chunks[i].Trim();
            if (trimmed.Length == 0) continue;
            string? next = i + 1 < chunks.Length ? chunks[i + 1].Trim() : null;
            var kind = LooksLikeHeading(trimmed, next) ? ElementKind.Heading(2) : ElementKind.Paragraph;
            doc.PushElement(InternalElement.TextElement(kind, trimmed, 0));
        }
    }

    /// <summary>
    /// Emit one element per Word paragraph, so a list-bound paragraph becomes a list item inside
    /// a list container — the shape the DOCX path already produces for <c>w:numPr</c>.
    /// </summary>
    /// <remarks>
    /// Consecutive bound paragraphs share a container. A change of nesting depth opens or closes
    /// nested containers, and a change of <em>kind</em> at the same depth closes and reopens: a
    /// document can move from a numbered run straight into a bulleted one at the same level, and
    /// merging those would label half the items wrongly.
    /// </remarks>
    private static void PushParagraphElements(InternalDocument doc, DocContent content, SecurityBudget budget)
    {
        var paragraphs = content.Paragraphs;
        var pictures = content.Pictures;
        // The switch is "does this document EMIT styled headings", which is narrower than either
        // alternative that looks right.
        //
        // Not "does the style sheet define headings": nearly every Word style sheet defines
        // heading 1..9 whether or not the author applied one, so that answers yes almost always.
        //
        // And not merely "does any paragraph carry a heading style": a list-bound paragraph is
        // emitted as a list item regardless of its style, matching the DOCX path's handling of
        // `w:numPr`. `simple.doc` is the case — its one Heading 1 paragraph is also list-bound,
        // so counting it flipped the document into styled mode and suppressed every heading
        // while emitting none, leaving it with no heading structure at all.
        bool styledHeadings = paragraphs.Any(p => p is { HeadingLevel: not null, List: null, Table: null });

        // One entry per open container, holding whether it is ordered.
        var open = new List<bool>();

        var table = new DocTableBuilder(budget.Cells);
        int picture = 0;

        for (int i = 0; i < paragraphs.Count; i++)
        {
            Cancel.ThrowIfRequested();
            var paragraph = paragraphs[i];
            int firstPicture = picture;
            for (; picture < pictures.Count && pictures[picture].Paragraph == i; picture++)
            {
                if (!pictures[picture].Standalone) continue;
                table.Flush(doc);
                CloseLists(doc, open, 0);
                PushPicture(doc, pictures[picture]);
            }

            if (paragraph.Table is { } mark)
            {
                CloseLists(doc, open, 0);
                table.Add(paragraph, mark);
                continue;
            }
            table.Flush(doc);

            string text = paragraph.Content;
            if (text.Length == 0) continue;

            if (paragraph.List is not { } list)
            {
                CloseLists(doc, open, 0);
                var kind = HeadingKind(paragraphs, i, text, styledHeadings) is { } level
                    ? ElementKind.Heading(level)
                    : ElementKind.Paragraph;
                PushRuns(doc, kind, paragraph, pictures.GetRange(firstPicture, picture - firstPicture));
                continue;
            }

            int depth = list.Level + 1;
            CloseLists(doc, open, depth);
            if (open.Count == depth && open[^1] != list.Ordered) CloseLists(doc, open, depth - 1);
            while (open.Count < depth)
            {
                doc.PushElement(InternalElement.TextElement(
                    ElementKind.ListStart(list.Ordered), "", (ushort)Math.Min(open.Count, ushort.MaxValue)));
                open.Add(list.Ordered);
            }

            var item = InternalElement.TextElement(ElementKind.ListItem(list.Ordered), text, (ushort)open.Count);
            // A list closed at a heading opens again after it, so the renderers cannot count the number.
            if (list.Label is { } label) item.SetListItemSourceLabel(label);
            item.Annotations = paragraph.Annotations;
            doc.PushElement(item);
        }

        table.Flush(doc);
        CloseLists(doc, open, 0);
        for (; picture < pictures.Count; picture++) PushPicture(doc, pictures[picture]);
    }

    private static void PushPicture(InternalDocument doc, DocPicture picture) =>
        doc.PushElement(InternalElement.TextElement(ElementKind.Image(picture.Image.ImageIndex), "", 0));

    /// <summary>Write a paragraph, cut where its pictures are.</summary>
    private static void PushRuns(InternalDocument doc, ElementKind kind, DocParagraph paragraph, List<DocPicture> pictures)
    {
        int from = 0;
        uint fromByte = 0;
        foreach (var picture in pictures.Where(p => !p.Standalone))
        {
            PushRun(picture.Offset);
            PushPicture(doc, picture);
        }
        PushRun(paragraph.Content.Length);

        void PushRun(int to)
        {
            if (to <= from) return;
            string text = paragraph.Content[from..to];
            var element = InternalElement.TextElement(kind, text, 0);
            uint toByte = fromByte + (uint)Encoding.UTF8.GetByteCount(text);
            foreach (var a in paragraph.Annotations)
                if (a.Start < toByte && a.End > fromByte)
                    element.Annotations.Add(new TextAnnotation
                    {
                        Start = Math.Max(a.Start, fromByte) - fromByte, End = Math.Min(a.End, toByte) - fromByte, Kind = a.Kind,
                    });
            doc.PushElement(element);
            (from, fromByte) = (to, toByte);
        }
    }

    /// <summary>Decide whether a paragraph is a heading, and at what level.</summary>
    /// <remarks>
    /// The two signals are not interchangeable and neither is usable alone. A document that
    /// declares heading styles is taken at its word — <c>istd</c> is what Word itself renders
    /// from, and the shape heuristic invents headings there (1 detected against 7 declared in one
    /// corpus document). A document that declares none has nothing to be taken at its word about,
    /// and falls back to shape. The switch is per <em>document</em>, not per paragraph:
    /// per-paragraph fallback would re-add the invented headings alongside the declared ones,
    /// which is the worst of both (xberg-io/xberg#1553).
    /// </remarks>
    private static byte? HeadingKind(List<DocParagraph> paragraphs, int index, string text, bool styledHeadings)
    {
        if (styledHeadings) return paragraphs[index].HeadingLevel;
        string? next = index + 1 < paragraphs.Count ? paragraphs[index + 1].Content.Trim() : null;
        // The shape heuristic has no notion of depth; it only ever claimed h2.
        return LooksLikeHeading(text, next is { Length: > 0 } ? next : null) ? (byte)2 : null;
    }

    /// <summary>Close open list containers until only <paramref name="target"/> remain.</summary>
    private static void CloseLists(InternalDocument doc, List<bool> open, int target)
    {
        while (open.Count > target)
        {
            open.RemoveAt(open.Count - 1);
            doc.PushElement(InternalElement.TextElement(
                ElementKind.ListEnd, "", (ushort)Math.Min(open.Count, ushort.MaxValue)));
        }
    }

    private static JsonElement JsonStr(string s) =>
        JsonDocument.Parse(JsonSerializer.Serialize(s)).RootElement.Clone();
}
