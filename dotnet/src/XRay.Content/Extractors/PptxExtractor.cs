using System.Text;
using System.Text.Json;
using XRay.Content.Core;
using XRay.Content.Core.Ocr;
using XRay.Content.Internal.Ooxml;
using XRay.Content.Types;

namespace XRay.Content.Extractors;

/// <summary>
/// PowerPoint presentation extractor. Counterpart of `extractors/pptx.rs` + `extraction/pptx`.
/// </summary>
/// <remarks>
/// Upstream writes the slides into one Markdown (or plain) string and parses that string back into elements. This
/// builds the elements from the slides: the round trip lost the speaker notes in Markdown, could not tell which
/// slide a line belonged to unless the slide had a title, and took a line of text beginning "1. " for a list.
/// </remarks>
public sealed class PptxExtractor : IExtractor
{
    public IEnumerable<string> SupportedMimeTypes => new[]
    {
        "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        "application/vnd.ms-powerpoint.presentation.macroEnabled.12",
        "application/vnd.openxmlformats-officedocument.presentationml.slideshow",
        "application/vnd.openxmlformats-officedocument.presentationml.template",
        "application/vnd.ms-powerpoint.template.macroEnabled.12",
    };

    // Keys mapped to typed Metadata fields (excluded from `additional`); slide_count is dropped.
    private static readonly HashSet<string> StandardKeys = new()
    {
        "title", "subject", "created_by", "modified_by", "created_at", "modified_at", "author", "keywords",
    };

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        bool plain = config.OutputFormat.Equals(OutputFormat.Plain);
        var result = PptxReader.Read(content, config.SecurityLimits);
        var doc = BuildDocumentFromResult(result, mimeType, plain, config.SecurityLimits);
        // A slide's pictures are not part of what the reader emits, so the OCR pass would find
        // nothing to read in a deck of screenshots without this.
        OcrImageSource.AddPicturesFromZip(doc, content, config, "ppt/media/");
        return doc;
    }

    private static InternalDocument BuildDocumentFromResult(
        PptxResult result, string mimeType, bool plain, SecurityLimits? limits)
    {
        var doc = BuildInternalDocument(result.Slides, plain, limits);
        doc.MimeType = mimeType;

        var office = result.OfficeMetadata;
        string? Get(string k) => office.TryGetValue(k, out var v) ? v : null;

        var pptxMeta = new PptxMetadata
        {
            SlideCount = result.AppSlideCount,
            SlideNames = result.SlideNames,
            ImageCount = (uint)result.ImageCount,
            TableCount = (uint)result.TableCount,
        };

        List<string>? authors = Get("author") is { } a ? new List<string> { a } : null;
        List<string>? keywords = Get("keywords") is { } kw
            ? kw.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToList()
            : null;

        var additional = new Dictionary<string, JsonElement>();
        foreach (var (key, value) in office)
        {
            if (StandardKeys.Contains(key) || key == "slide_count") continue;
            if (key is "notes_count" or "hidden_slides")
                additional[key] = long.TryParse(value, out var n) ? JsonNumber(n) : JsonString(value);
            else
                additional[key] = JsonString(value);
        }

        doc.Metadata = new Metadata
        {
            Title = Get("title"),
            Subject = Get("subject"),
            Authors = authors,
            Keywords = keywords,
            CreatedAt = Get("created_at"),
            ModifiedAt = Get("modified_at"),
            CreatedBy = Get("created_by"),
            ModifiedBy = Get("modified_by"),
            Format = new FormatMetadata { FormatType = "pptx", Payload = pptxMeta },
            Additional = additional,
        };
        return doc;
    }

    /// <summary>The line that sets a slide's speaker notes apart from its text.</summary>
    private const string NotesLabel = "Notes:";

    /// <summary>
    /// The slides as elements, each carrying its slide's number as its page. For plain output everything is a
    /// paragraph, a table row included, its cells separated by tabs.
    /// </summary>
    private static InternalDocument BuildInternalDocument(List<PptxSlide> slides, bool plain, SecurityLimits? limits)
    {
        var budget = new SecurityBudget(limits ?? new SecurityLimits());
        var builder = new InternalDocumentBuilder("pptx");
        var doc = builder.Build();
        for (int i = 0; i < slides.Count; i++)
        {
            uint number = (uint)i + 1;
            int first = doc.Elements.Count;
            PushSlide(builder, slides[i], number, plain, budget);
            // The start and end of a list belong to the slide as well.
            for (int e = first; e < doc.Elements.Count; e++) doc.Elements[e].Page = number;
        }
        doc.PageCount = (uint)slides.Count;
        return doc;
    }

    private static void PushSlide(
        InternalDocumentBuilder builder, PptxSlide slide, uint number, bool plain, SecurityBudget budget)
    {
        // Nesting levels of the lists open at this point, and whether the innermost is numbered.
        var lists = new Stack<uint>();
        bool ordered = false;
        void CloseLists(uint deeperThan)
        {
            while (lists.TryPeek(out uint level) && level > deeperThan)
            {
                builder.EndList();
                lists.Pop();
            }
        }

        // Null once the text limit is reached.
        (string Text, List<TextAnnotation> Annotations)? Fit(PptxText line)
        {
            if (budget.Stopped) return null;
            var (text, annotations) = Annotate(line);
            if (!budget.TryFit(text, out string kept)) return null;
            return (kept, kept.Length == text.Length ? annotations : ContentLimit.Clip(annotations, kept));
        }

        void PushLine(PptxText line)
        {
            CloseLists(0);
            if (Fit(line) is not var (text, annotations)) return;
            builder.PushParagraph(text, annotations, number, null);
        }

        if (slide.Title is { } title)
        {
            if (plain) PushLine(title);
            else if (Fit(title) is var (text, annotations))
            {
                uint heading = builder.PushHeading(2, text, number, null);
                if (annotations.Count > 0) builder.SetAnnotations(heading, annotations);
            }
        }

        foreach (var block in slide.Blocks)
        {
            if (!budget.Continue()) break;
            switch (block.Kind)
            {
                case PptxBlockKind.Text:
                    PushLine(block.Text);
                    break;
                case PptxBlockKind.ListItem when plain:
                    foreach (var line in PptxReader.Lines(block.Text)) PushLine(line);
                    break;
                case PptxBlockKind.ListItem:
                {
                    if (Fit(PptxReader.OneLine([block.Text])) is not var (text, annotations)) break;
                    // One list inside another for each deeper level, however many levels it skips.
                    CloseLists(block.Level);
                    if (lists.TryPeek(out uint open) && open == block.Level && ordered != block.Ordered) CloseLists(block.Level - 1);
                    if (!lists.TryPeek(out open) || open < block.Level)
                    {
                        builder.PushList(block.Ordered);
                        lists.Push(block.Level);
                    }
                    ordered = block.Ordered;
                    builder.PushListItem(text, block.Ordered, annotations, number, null);
                    break;
                }
                case PptxBlockKind.Table when plain:
                    foreach (var row in block.Rows)
                    {
                        string text = string.Join('\t', row.Select(cell => cell.Plain.Trim())).Trim();
                        if (text.Length > 0) PushLine(new PptxText { Runs = { new PptxRun { Text = text } } });
                    }
                    break;
                case PptxBlockKind.Table:
                    CloseLists(0);
                    builder.PushTableFromCells(block.Rows.Select(r => r.Select(ToMarkdown).ToList()).ToList(), number, null);
                    break;
                case PptxBlockKind.Image when !plain:
                {
                    string alt = (block.ImageDescription ?? "").Replace("\r", "").Replace('\n', ' ').Trim();
                    PushLine(new PptxText { Runs = { new PptxRun { Text = $"![{alt}]({block.ImageTarget})" } } });
                    break;
                }
            }
        }

        if (slide.Notes.Count > 0)
        {
            PushLine(new PptxText { Runs = { new PptxRun { Text = NotesLabel } } });
            foreach (var line in slide.Notes) PushLine(line);
        }
        CloseLists(0);
    }

    /// <summary>
    /// A text and its formatting. Runs formatted alike are one span, or each would open and close its own
    /// markers, and a span leaves out the whitespace at its ends, where a marker is not read as one.
    /// </summary>
    private static (string Text, List<TextAnnotation> Annotations) Annotate(PptxText line)
    {
        var sb = new StringBuilder();
        var spans = new List<(int Start, int End, AnnotationKind Kind)>();
        var starts = new int[] { -1, -1, -1, -1 };

        void Update(int slot, bool on, AnnotationKind.Tag kind)
        {
            if (on)
            {
                if (starts[slot] < 0) starts[slot] = sb.Length;
                return;
            }
            if (starts[slot] < 0) return;
            int start = starts[slot], end = sb.Length;
            starts[slot] = -1;
            while (start < end && char.IsWhiteSpace(sb[start])) start++;
            while (end > start && char.IsWhiteSpace(sb[end - 1])) end--;
            if (end > start) spans.Add((start, end, new AnnotationKind { Which = kind }));
        }

        void UpdateAll(PptxRun? run)
        {
            Update(0, run?.Bold == true, AnnotationKind.Tag.Bold);
            Update(1, run?.Italic == true, AnnotationKind.Tag.Italic);
            Update(2, run?.Underline == true, AnnotationKind.Tag.Underline);
            Update(3, run?.Strike == true, AnnotationKind.Tag.Strikethrough);
        }

        foreach (var run in Trim(line))
        {
            UpdateAll(run);
            if (run.IsMath) spans.Add((sb.Length, sb.Length + run.Text.Length, AnnotationKind.InlineMath));
            sb.Append(run.Text);
        }
        UpdateAll(null);

        // Annotations count UTF-8 bytes. The offsets are looked up in one pass over the text.
        string text = sb.ToString();
        var bytes = new SortedDictionary<int, uint>();
        foreach (var (start, end, _) in spans) bytes[start] = bytes[end] = 0;
        int from = 0;
        uint offset = 0;
        foreach (int at in bytes.Keys.ToArray())
        {
            offset += (uint)Encoding.UTF8.GetByteCount(text.AsSpan(from, at - from));
            bytes[at] = offset;
            from = at;
        }
        return (text, spans.OrderBy(s => s.Start)
            .Select(s => new TextAnnotation { Start = bytes[s.Start], End = bytes[s.End], Kind = s.Kind }).ToList());
    }

    /// <summary>The runs without the whitespace around the text as a whole.</summary>
    private static List<PptxRun> Trim(PptxText text)
    {
        var runs = text.Runs.Where(r => r.Text.Length > 0).ToList();
        while (runs.Count > 0 && string.IsNullOrWhiteSpace(runs[0].Text)) runs.RemoveAt(0);
        while (runs.Count > 0 && string.IsNullOrWhiteSpace(runs[^1].Text)) runs.RemoveAt(runs.Count - 1);
        if (runs.Count == 0) return runs;
        runs[0] = runs[0].With(runs[0].Text.TrimStart());
        runs[^1] = runs[^1].With(runs[^1].Text.TrimEnd());
        return runs;
    }

    /// <summary>
    /// A table cell with its formatting as Markdown, which is how a cell holds it. The markers go inside the
    /// whitespace around a span, where they would not be read as markers; underlining has none.
    /// </summary>
    private static string ToMarkdown(PptxText cell)
    {
        var sb = new StringBuilder();
        var runs = Trim(cell);
        for (int i = 0; i < runs.Count;)
        {
            var run = runs[i];
            var text = new StringBuilder();
            for (; i < runs.Count && (runs[i].Bold, runs[i].Italic, runs[i].Strike) == (run.Bold, run.Italic, run.Strike); i++)
                text.Append(runs[i].Text);
            string span = text.ToString(), core = span.Trim();
            string marker = (run.Strike ? "~~" : "") + (run.Italic ? "*" : "") + (run.Bold ? "**" : "");
            if (core.Length == 0 || marker.Length == 0)
            {
                sb.Append(span);
                continue;
            }
            int lead = span.Length - span.TrimStart().Length;
            sb.Append(span, 0, lead).Append(marker).Append(core).Append(marker.Reverse().ToArray())
                .Append(span, lead + core.Length, span.Length - lead - core.Length);
        }
        return sb.ToString();
    }

    private static JsonElement JsonString(string s) =>
        JsonDocument.Parse(JsonSerializer.Serialize(s)).RootElement.Clone();

    private static JsonElement JsonNumber(long n) =>
        JsonDocument.Parse(n.ToString(System.Globalization.CultureInfo.InvariantCulture)).RootElement.Clone();
}
