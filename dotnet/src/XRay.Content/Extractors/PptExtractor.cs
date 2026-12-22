using System.Text.Json;
using XRay.Content.Core;
using XRay.Content.Internal.Cfb;
using XRay.Content.Internal.Ppt;
using XRay.Content.Types;

namespace XRay.Content.Extractors;

/// <summary>
/// Native PowerPoint 97-2003 binary (.ppt) extractor. Counterpart of <c>extractors/ppt.rs</c> +
/// <c>extraction/ppt/mod.rs</c>: <see cref="PptReader"/> reads the slides, in presentation order, and this class
/// lays each one out as a slide title, its paragraphs and its speaker notes.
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

        var slides = PptReader.Read(ppt, comp.TryReadStream("/Current User"), out var warnings);
        int slideCount = slides.Count;
        var speakerNotes = slides.Where(s => s.Notes is not null).Select(s => s.Notes!).ToList();

        var doc = BuildInternalDocument(slides);
        doc.MimeType = mimeType;
        foreach (var message in warnings)
            doc.ProcessingWarnings.Add(new ProcessingWarning { Source = "ppt", Message = message });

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
    private static InternalDocument BuildInternalDocument(List<PptSlide> slides)
    {
        var b = new InternalDocumentBuilder("ppt");
        foreach (var slide in slides)
        {
            Cancel.ThrowIfRequested();
            var lines = slide.Texts.SelectMany(Lines).ToList();
            string? title = slide.Title is { } marked ? string.Join(" ", Lines(marked)) : null;

            // A title drawn as an ordinary text box is not marked as one: a short first line stands in for it.
            if (title is null && lines.Count > 1 && lines[0].Length <= 80)
            {
                title = lines[0];
                lines.RemoveAt(0);
            }

            b.PushSlide(slide.Number, title, slide.Number);
            foreach (var line in lines) b.PushParagraph(line, new(), slide.Number, null);
            if (slide.Notes is { } notes)
            {
                b.PushParagraph(NotesLabel, new(), slide.Number, null);
                foreach (var line in Lines(notes)) b.PushParagraph(line, new(), slide.Number, null);
            }
        }
        return b.Build();
    }

    /// <summary>The line that sets a slide's speaker notes apart from its text, as in a .pptx.</summary>
    private const string NotesLabel = "Notes:";

    private static IEnumerable<string> Lines(string text) =>
        text.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0);

    private static JsonElement JsonStr(string s) => JsonDocument.Parse(JsonSerializer.Serialize(s)).RootElement.Clone();
    private static JsonElement JsonNum(int n) => JsonDocument.Parse(n.ToString(System.Globalization.CultureInfo.InvariantCulture)).RootElement.Clone();
    private static JsonElement JsonArr(List<string> items) => JsonDocument.Parse(JsonSerializer.Serialize(items)).RootElement.Clone();
}
