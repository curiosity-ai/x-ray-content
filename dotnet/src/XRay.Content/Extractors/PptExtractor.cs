using System.Globalization;
using System.Text;
using System.Text.Json;
using XRay.Content.Core;
using XRay.Content.Internal.Cfb;
using XRay.Content.Internal.Ppt;
using XRay.Content.Types;

namespace XRay.Content.Extractors;

/// <summary>
/// Native PowerPoint 97-2003 binary (.ppt) extractor. Ports <c>extractors/ppt.rs</c>: writes the slides
/// <see cref="PptReader"/> reads, and the pictures and embedded documents of <see cref="PptObjects"/>.
/// </summary>
public sealed class PptExtractor : IExtractor
{
    public IEnumerable<string> SupportedMimeTypes => new[] { "application/vnd.ms-powerpoint" };
    public int Priority => 60;

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        var comp = CompoundFile.Open(content);

        var meta = new OleUtil.OleMetadata();
        if (comp.TryReadStream("/\x05SummaryInformation") is { } si) OleUtil.ParseSummaryInfo(si, meta);

        byte[] ppt = comp.TryReadStream("/PowerPoint Document")
            ?? throw new InvalidDataException("Failed to open stream 'PowerPoint Document'");
        if (ppt.Length == 0) throw new InvalidDataException("PowerPoint Document stream is empty");

        var warnings = new List<ProcessingWarning>();
        var limits = config.SecurityLimits ?? new SecurityLimits();
        var budget = SecurityBudget.FromConfig(config);
        var slides = PptReader.Read(ppt, comp.TryReadStream("/Current User"), out var live, out var problems);
        warnings.AddRange(problems.Select(message => new ProcessingWarning { Source = "ppt", Message = message }));
        var speakerNotes = slides.Where(slide => slide.Notes is not null).Select(slide => slide.Notes!).ToList();

        var objects = new PptObjects(ppt, live, limits, budget, warnings);
        var images = config.NeedsImageData() && comp.TryReadStream("/Pictures") is { } pictures
            ? objects.Pictures(pictures)
            : new List<ExtractedImage>();
        var children = objects.EmbeddedDocuments(config);
        int slideCount = slides.Count;

        var doc = BuildInternalDocument(slides, images, budget);
        ContentLimit.Apply(doc, limits);
        budget.Cells.Report(warnings, "ppt");
        if (children.Count > 0) doc.Children = children;
        doc.MimeType = mimeType;
        doc.ProcessingWarnings.AddRange(warnings);

        var additional = new Dictionary<string, JsonElement>
        {
            ["slide_count"] = JsonNum(slideCount),
            ["extraction_method"] = JsonStr("native_ole"),
        };
        if (speakerNotes.Count > 0)
            additional["speaker_notes"] = JsonArr(speakerNotes);

        PageStructure? pages = slideCount > 0 ? new PageStructure
        {
            TotalCount = (uint)slideCount,
            UnitType = PageUnitType.Slide,
            Pages = Enumerable.Range(1, slideCount).Select(n => (object)new PageInfoDto((uint)n)).ToList(),
        } : null;

        List<string>? authors = meta.Author is { } a ? new List<string> { a } : null;
        doc.Metadata = new Metadata
        {
            Title = meta.Title,
            Subject = meta.Subject,
            Authors = authors,
            CreatedBy = meta.Author,
            ModifiedBy = meta.LastAuthor,
            Pages = pages,
            Additional = additional,
        };
        return doc;
    }

    /// <summary>
    /// Every element carries its slide's number as its page, so the slides can be told apart in
    /// <see cref="ExtractedDocument.Pages"/>.
    /// </summary>
    private static InternalDocument BuildInternalDocument(List<PptSlide> slides, List<ExtractedImage> images, SecurityBudget budget)
    {
        var b = new InternalDocumentBuilder("ppt");
        var bySlide = images.ToLookup(image => image.PageNumber);
        foreach (var slide in slides)
        {
            Cancel.ThrowIfRequested();
            var lines = slide.Texts.SelectMany(Lines).ToList();
            // A title of several paragraphs is one line.
            string? title = slide.Title is { } marked ? string.Join(" ", Lines(marked)) : null;

            // A title drawn as an ordinary text box is not marked as one: a short first line with something below it
            // stands in for it.
            if (title is null && lines.Count + slide.Tables.Count > 1 && lines.Count > 0 && Encoding.UTF8.GetByteCount(lines[0]) <= 80)
            {
                title = lines[0];
                lines.RemoveAt(0);
            }

            b.PushSlide(slide.Number, title, slide.Number);
            foreach (var line in lines) b.PushParagraph(line, new(), slide.Number, null);

            // The reference ties the notes to their slide: Markdown shows no definition without one.
            string notesKey = $"slide-{slide.Number}-notes";
            if (slide.Notes is not null)
                b.PushFootnoteRef(slide.Number.ToString(CultureInfo.InvariantCulture), notesKey, null);
            foreach (var table in slide.Tables)
            {
                var cells = budget.Cells.Fit(table, $"a table on slide {slide.Number}");
                if (cells.Count > 0) b.PushTableFromCells(cells, slide.Number, null);
            }
            foreach (var image in bySlide[slide.Number]) b.PushImage(null, image, image.PageNumber, null);
            if (slide.Notes is { } notes) b.PushFootnoteDefinition(notes, notesKey, slide.Number);
        }
        // A picture no slide shows comes last.
        foreach (var image in bySlide[null]) b.PushImage(null, image, null, null);
        return b.Build();
    }

    private static IEnumerable<string> Lines(string text) =>
        text.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0);

    private static JsonElement JsonStr(string s) => JsonDocument.Parse(JsonSerializer.Serialize(s)).RootElement.Clone();
    private static JsonElement JsonNum(int n) => JsonDocument.Parse(n.ToString(System.Globalization.CultureInfo.InvariantCulture)).RootElement.Clone();
    private static JsonElement JsonArr(List<string> items) => JsonDocument.Parse(JsonSerializer.Serialize(items)).RootElement.Clone();
}
