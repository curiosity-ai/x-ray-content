using System.Text;
using XRay.Content.Core;
using XRay.Content.Internal.Djot;
using XRay.Content.Internal.Markup;
using XRay.Content.Types;

namespace XRay.Content.Extractors;

/// <summary>
/// Djot markup extractor with YAML frontmatter and table support. Ported from
/// <c>crates/xberg/src/extractors/djot_format/extractor.rs</c> and
/// <c>parsing/table_extraction.rs</c>.
///
/// Uses <see cref="DjotParser"/> in place of Rust's <c>jotdown</c>
/// crate: it emits the same event stream, which this extractor walks to build the
/// <see cref="InternalDocument"/>. Frontmatter/metadata/annotation-trim/table-markdown helpers
/// are shared verbatim with <see cref="MarkdownExtractor"/> (both mirror the same Rust
/// <c>frontmatter_utils</c> / <c>annotation_utils</c>).
/// </summary>
public sealed class DjotExtractor : IExtractor
{
    public IEnumerable<string> SupportedMimeTypes => new[]
    {
        "text/djot",
        "text/x-djot",
    };

    public int Priority => 50;

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        var decoded = SourceText.Decode(content);
        string text = decoded.Text;
        var (yaml, remaining, frontmatterWarning) = MarkdownExtractor.ExtractFrontmatter(text);

        var metadata = yaml is not null ? MarkdownExtractor.ExtractMetadataFromYaml(yaml) : new Metadata();
        if (metadata.Title is null)
        {
            string? title = MarkdownExtractor.ExtractTitleFromContent(remaining);
            if (title is not null) metadata.Title = title;
        }

        var events = DjotParser.Parse(remaining);

        // Tables are parsed in place, in the same pass as everything else, so each one keeps its
        // position in the document and gets a Table *element*. Recording the table data alone —
        // which is what a separate pass and a bare `PushTable` did — left every renderer with
        // nothing to walk, and the table's content silently vanished from the output.
        var doc = BuildInternalDocument(events);
        doc.MimeType = mimeType;
        doc.Metadata = metadata;

        if (frontmatterWarning is not null) doc.ProcessingWarnings.Add(frontmatterWarning);
        SourceText.WarnIfLossy(doc.ProcessingWarnings, decoded, "djot", "Djot source");
        return doc;
    }

    /// <summary>Text being collected for one block, with its annotations in UTF-8 offsets.</summary>
    private sealed class Run
    {
        internal readonly StringBuilder Text = new();
        internal readonly List<TextAnnotation> Annotations = [];
        internal uint Bytes { get; private set; }

        internal void Append(string text)
        {
            Text.Append(text);
            Bytes += (uint)Encoding.UTF8.GetByteCount(text);
        }

        internal void Clear()
        {
            Text.Clear();
            Annotations.Clear();
            Bytes = 0;
        }

        /// <summary>The trimmed text and its annotations, and nothing left behind.</summary>
        internal (string Text, List<TextAnnotation> Annotations) Take()
        {
            string raw = Text.ToString(), trimmed = raw.Trim();
            var annotations = MarkdownExtractor.AdjustAnnotationsForTrim([.. Annotations], raw, trimmed);
            Clear();
            return (trimmed, annotations);
        }
    }

    /// <summary>Port of <c>build_internal_document</c>.</summary>
    internal static InternalDocument BuildInternalDocument(List<DjotEvent> events)
    {
        var b = new InternalDocumentBuilder("djot");
        Run paragraph = new(), heading = new(), item = new(), term = new(), details = new();
        bool inParagraph = false, inHeading = false, inTerm = false, inDetails = false;
        bool inCode = false, inRaw = false, inMath = false, inImage = false, inFootnote = false, inCell = false, inCaption = false;
        int itemDepth = 0;
        var lists = new Stack<bool>();
        StringBuilder code = new(), raw = new(), math = new(), alt = new(), footnote = new(), cell = new(), caption = new();
        string codeLanguage = "", rawFormat = "", footnoteLabel = "";
        var rows = new List<List<string>>();
        var row = new List<string>();
        uint? figure = null;
        bool figureDisqualified = false;
        var references = new PendingFootnoteRefs();
        var spans = new List<(DjotEventKind Kind, uint Start, string? Url, int TextStart)>();

        // The block whose text is being collected, in the order upstream asks.
        Run? Current() => inHeading ? heading : itemDepth > 0 ? item : inTerm ? term : inDetails ? details : inParagraph ? paragraph : null;
        Run? Annotated() => inParagraph ? paragraph : inHeading ? heading : itemDepth > 0 ? item : null;

        void FlushItem()
        {
            if (lists.Count > 0 && item.Text.ToString().AsSpan().Trim().Length > 0)
            {
                var (text, annotations) = item.Take();
                b.PushListItem(text, lists.Peek(), annotations, null, null);
            }
            references.Flush(b, FootnoteRefHolder.ListItem(itemDepth));
            item.Clear();
            spans.Clear();
        }

        void OpenSpan(DjotEventKind kind, string? url = null)
        {
            if (Annotated() is { } run) spans.Add((kind, run.Bytes, url, run.Text.Length));
        }

        void CloseSpan(DjotEventKind kind, AnnotationKind annotation)
        {
            int at = spans.FindLastIndex(span => span.Kind == kind);
            if (at < 0) return;
            var (_, start, url, textStart) = spans[at];
            spans.RemoveAt(at);
            if (Annotated() is not { } run) return;
            bool any = start < run.Bytes;
            if (any) run.Annotations.Add(new TextAnnotation { Start = start, End = run.Bytes, Kind = annotation });
            if (!string.IsNullOrEmpty(url))
                b.PushUri(MarkupHelpers.Hyperlink(url, any ? run.Text.ToString(textStart, run.Text.Length - textStart) : null));
        }

        int counter = 0;
        foreach (var e in events)
        {
            Cancel.Every(counter++, 0xFF);
            if (inFootnote) SeparateFootnoteBlock(e.Kind, footnote);
            switch (e.Kind)
            {
                case DjotEventKind.StartHeading:
                    heading.Clear();
                    spans.Clear();
                    inHeading = true;
                    break;
                case DjotEventKind.EndHeading:
                {
                    inHeading = false;
                    var (text, annotations) = heading.Take();
                    if (text.Length > 0)
                    {
                        uint index = b.PushHeading(e.Level, text, null, null);
                        if (annotations.Count > 0) b.SetAnnotations(index, annotations);
                    }
                    references.Flush(b, FootnoteRefHolder.Heading);
                    break;
                }

                // The paragraphs of a list item share its text: a space keeps their words apart.
                case DjotEventKind.StartParagraph when itemDepth > 0:
                    if (item.Text.Length > 0 && !char.IsWhiteSpace(item.Text[^1])) item.Append(" ");
                    break;
                case DjotEventKind.StartParagraph when !inHeading && !inTerm && !inDetails:
                    paragraph.Clear();
                    inParagraph = true;
                    figure = null;
                    figureDisqualified = false;
                    break;
                case DjotEventKind.EndParagraph when inParagraph:
                {
                    inParagraph = false;
                    var (text, annotations) = paragraph.Take();
                    if (text.Length > 0)
                    {
                        uint index = b.PushParagraph(text, annotations, null, null);
                        if (figure is { } image && !figureDisqualified)
                            b.PushRelationship(index, RelationshipTarget.FromIndex(image), RelationshipKind.Caption);
                    }
                    references.Flush(b, FootnoteRefHolder.Paragraph);
                    break;
                }

                case DjotEventKind.StartStrong or DjotEventKind.StartEmphasis or DjotEventKind.StartDelete or DjotEventKind.StartVerbatim:
                    OpenSpan(e.Kind);
                    break;
                case DjotEventKind.StartLink:
                    OpenSpan(e.Kind, e.Url);
                    break;
                case DjotEventKind.EndStrong:
                    CloseSpan(DjotEventKind.StartStrong, AnnotationKind.Bold);
                    break;
                case DjotEventKind.EndEmphasis:
                    CloseSpan(DjotEventKind.StartEmphasis, AnnotationKind.Italic);
                    break;
                case DjotEventKind.EndDelete:
                    CloseSpan(DjotEventKind.StartDelete, new AnnotationKind { Which = AnnotationKind.Tag.Strikethrough });
                    break;
                case DjotEventKind.EndVerbatim:
                    CloseSpan(DjotEventKind.StartVerbatim, new AnnotationKind { Which = AnnotationKind.Tag.Code });
                    break;
                case DjotEventKind.EndLink:
                    CloseSpan(DjotEventKind.StartLink, new AnnotationKind { Which = AnnotationKind.Tag.Link, Url = e.Url });
                    break;

                case DjotEventKind.StartCodeBlock:
                    code.Clear();
                    codeLanguage = e.Text;
                    inCode = true;
                    break;
                case DjotEventKind.EndCodeBlock:
                {
                    inCode = false;
                    string text = code.ToString().TrimEnd();
                    if (text.Length > 0) b.PushCode(text, codeLanguage.Length == 0 ? null : codeLanguage, null, null);
                    code.Clear();
                    break;
                }
                case DjotEventKind.StartRawBlock:
                    raw.Clear();
                    rawFormat = e.Text;
                    inRaw = true;
                    break;
                case DjotEventKind.EndRawBlock:
                {
                    inRaw = false;
                    string text = raw.ToString().Trim();
                    if (text.Length > 0) b.PushRawBlock(rawFormat, text, null);
                    raw.Clear();
                    break;
                }

                case DjotEventKind.StartBlockquote:
                    b.PushQuoteStart();
                    break;
                case DjotEventKind.EndBlockquote:
                    b.PushQuoteEnd();
                    break;
                case DjotEventKind.StartDiv:
                    b.PushGroupStart(e.Text.Length == 0 ? null : e.Text, null);
                    break;
                case DjotEventKind.EndDiv:
                    b.PushGroupEnd();
                    break;

                case DjotEventKind.StartTerm:
                    inTerm = true;
                    term.Clear();
                    break;
                case DjotEventKind.EndTerm:
                {
                    inTerm = false;
                    string text = term.Take().Text;
                    if (text.Length > 0) b.PushDefinitionTerm(text, null);
                    references.Flush(b, FootnoteRefHolder.DefinitionTerm);
                    break;
                }
                case DjotEventKind.StartDetails:
                    inDetails = true;
                    details.Clear();
                    break;
                case DjotEventKind.EndDetails:
                {
                    inDetails = false;
                    string text = details.Take().Text;
                    if (text.Length > 0) b.PushDefinitionDescription(text, null);
                    references.Flush(b, FootnoteRefHolder.DefinitionDescription);
                    break;
                }

                // A list inside an item comes after the text the item has so far.
                case DjotEventKind.StartList:
                    if (itemDepth > 0) FlushItem();
                    b.PushList(e.Flag);
                    lists.Push(e.Flag);
                    break;
                case DjotEventKind.EndList when lists.TryPop(out _):
                    b.EndList();
                    break;
                case DjotEventKind.StartListItem:
                    item.Clear();
                    spans.Clear();
                    itemDepth++;
                    break;
                case DjotEventKind.EndListItem:
                    FlushItem();
                    itemDepth = Math.Max(0, itemDepth - 1);
                    break;

                case DjotEventKind.StartMath when e.Flag:
                    inMath = true;
                    math.Clear();
                    break;
                case DjotEventKind.EndMath when e.Flag:
                {
                    inMath = false;
                    string text = math.ToString().Trim();
                    if (text.Length > 0) b.PushFormula(text, null, null);
                    math.Clear();
                    break;
                }
                case DjotEventKind.StartMath or DjotEventKind.EndMath:
                    Current()?.Append("$");
                    break;

                case DjotEventKind.StartImage:
                    inImage = true;
                    alt.Clear();
                    break;
                case DjotEventKind.EndImage:
                {
                    inImage = false;
                    string text = alt.ToString().Trim();
                    alt.Clear();
                    var kind = ElementKind.Image(uint.MaxValue);
                    uint index = b.PushElement(new InternalElement
                    {
                        Id = InternalElementId.Generate(kind.Discriminant(), text, null, 0),
                        Kind = kind,
                        Text = text,
                        Layer = ContentLayer.Body,
                    });
                    // An image that opens a paragraph and is followed by text is a figure with its caption.
                    if (inParagraph)
                    {
                        if (figure is null && !figureDisqualified && paragraph.Text.ToString().AsSpan().Trim().Length == 0) figure = index;
                        else figureDisqualified = true;
                    }
                    if (!string.IsNullOrEmpty(e.Url))
                        b.PushUri(new ExtractedUri { Url = e.Url, Label = text.Length == 0 ? null : text, Kind = UriKind.Image });
                    break;
                }

                case DjotEventKind.StartFootnote:
                    inFootnote = true;
                    footnoteLabel = e.Text;
                    footnote.Clear();
                    break;
                case DjotEventKind.EndFootnote when inFootnote:
                {
                    inFootnote = false;
                    string text = footnote.ToString().Trim();
                    if (text.Length > 0) b.PushFootnoteDefinition(text, footnoteLabel, null);
                    footnote.Clear();
                    break;
                }
                case DjotEventKind.FootnoteReference:
                {
                    // Held until the block that has the text around it is pushed.
                    FootnoteRefHolder? holder = inCaption ? FootnoteRefHolder.TableCaption
                        : inCell ? FootnoteRefHolder.Table
                        : inFootnote ? null
                        : inHeading ? FootnoteRefHolder.Heading
                        : itemDepth > 0 ? FootnoteRefHolder.ListItem(itemDepth)
                        : inTerm ? FootnoteRefHolder.DefinitionTerm
                        : inDetails ? FootnoteRefHolder.DefinitionDescription
                        : inParagraph ? FootnoteRefHolder.Paragraph : null;
                    if (holder is { } known) references.Hold(known, e.Text);
                    else b.PushFootnoteRef(e.Text, e.Text, null);
                    break;
                }

                case DjotEventKind.StartCaption:
                    inCaption = true;
                    break;
                case DjotEventKind.EndCaption:
                    inCaption = false;
                    if (inFootnote)
                    {
                        footnote.Append(caption.ToString().Trim());
                        caption.Clear();
                    }
                    break;
                case DjotEventKind.StartTableRow:
                    row = [];
                    break;
                case DjotEventKind.EndTableRow when row.Count > 0:
                    rows.Add(row);
                    break;
                case DjotEventKind.StartTableCell:
                    inCell = true;
                    cell.Clear();
                    break;
                case DjotEventKind.EndTableCell:
                    inCell = false;
                    row.Add(cell.ToString().Trim());
                    break;
                case DjotEventKind.EndTable when rows.Count > 0:
                {
                    uint index = b.PushTableFromCells(rows, null, null);
                    rows = [];
                    references.Flush(b, FootnoteRefHolder.Table);
                    string text = caption.ToString().Trim();
                    caption.Clear();
                    if (text.Length > 0)
                        b.PushRelationship(b.PushParagraph(text, [], null, null), RelationshipTarget.FromIndex(index), RelationshipKind.Caption);
                    references.Flush(b, FootnoteRefHolder.TableCaption);
                    break;
                }
                case DjotEventKind.EndTable:
                    // A table without rows is not pushed, and neither is what belongs to it.
                    caption.Clear();
                    references.Discard(FootnoteRefHolder.TableCaption);
                    break;

                case DjotEventKind.Str:
                    // An image in a caption or a cell keeps its description there too.
                    if (inImage && (inCaption || inCell)) alt.Append(e.Text);
                    if (inCaption) caption.Append(e.Text);
                    else if (inCell) cell.Append(e.Text);
                    else if (inImage) alt.Append(e.Text);
                    else if (inFootnote) footnote.Append(e.Text);
                    else if (inCode) code.Append(e.Text);
                    else if (inRaw) raw.Append(e.Text);
                    else if (inMath) math.Append(e.Text);
                    else Current()?.Append(e.Text);
                    break;
                case DjotEventKind.Softbreak or DjotEventKind.Hardbreak:
                {
                    string space = e.Kind == DjotEventKind.Softbreak ? " " : "\n";
                    if (inCaption)
                    {
                        caption.Append(space);
                        if (inImage) alt.Append(space);
                    }
                    else if (inImage) alt.Append(space);
                    else if (inFootnote) footnote.Append(space);
                    else Current()?.Append(space);
                    break;
                }
            }
        }
        references.FlushAll(b);
        return b.Build();
    }

    /// <summary>The blocks of a footnote are set apart by an empty line.</summary>
    private static void SeparateFootnoteBlock(DjotEventKind kind, StringBuilder text)
    {
        if (text.Length == 0 || kind is not (DjotEventKind.StartParagraph or DjotEventKind.StartHeading or DjotEventKind.StartListItem
            or DjotEventKind.StartTerm or DjotEventKind.StartDetails or DjotEventKind.StartCaption)) return;
        if (text[^1] != '\n') text.Append('\n');
        if (text.Length < 2 || text[^2] != '\n') text.Append('\n');
    }
}
