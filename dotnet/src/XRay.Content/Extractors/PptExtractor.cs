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
/// <see cref="PptText"/> reads, and the pictures and embedded documents of <see cref="PptObjects"/>.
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
        var live = PptPersist.Read(ppt, comp.TryReadStream("/Current User") ?? Array.Empty<byte>(), budget);
        var (slides, text) = PptText.Read(ppt, live, budget);
        var speakerNotes = text.Notes;
        if (text.Truncated)
            warnings.Add(new ProcessingWarning
            {
                Source = "ppt",
                Message = "Record stream ended with a truncated record; the remaining presentation content was not extracted",
            });

        var objects = new PptObjects(ppt, live, limits, budget, warnings);
        var images = config.NeedsImageData() && comp.TryReadStream("/Pictures") is { } pictures
            ? objects.Pictures(pictures)
            : new List<ExtractedImage>();
        var children = objects.EmbeddedDocuments(config);
        int slideCount = slides.Count;

        var doc = BuildInternalDocument(slides, images);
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


    private static InternalDocument BuildInternalDocument(List<PptSlide> slides, List<ExtractedImage> images)
    {
        var b = new InternalDocumentBuilder("ppt");
        var bySlide = images.ToLookup(image => image.PageNumber);
        foreach (var slide in slides)
        {
            Cancel.ThrowIfRequested();
            string trimmed = slide.Text.Trim();
            var lines = trimmed.Length == 0 ? Array.Empty<string>() : trimmed.Split('\n');
            var (title, titleLines) = ResolveTitle(slide, lines);
            b.PushSlide(slide.Number, title, null);

            if (titleLines == 0)
            {
                if (trimmed.Length > 0) b.PushParagraph(trimmed, new(), null, null);
            }
            else
            {
                foreach (string line in lines.Skip(titleLines))
                    if (line.Trim() is { Length: > 0 } text) b.PushParagraph(text, new(), null, null);
            }

            // The reference ties the notes to their slide: Markdown shows no definition without one.
            string notesKey = $"slide-{slide.Number}-notes";
            if (slide.Notes is not null)
                b.PushFootnoteRef(slide.Number.ToString(CultureInfo.InvariantCulture), notesKey, null);
            foreach (var table in slide.Tables) b.PushTableFromCells(table, slide.Number, null);
            foreach (var image in bySlide[slide.Number]) b.PushImage(null, image, image.PageNumber, null);
            if (slide.Notes is { } notes) b.PushFootnoteDefinition(notes, notesKey, null);
        }
        // A picture no slide shows comes last.
        foreach (var image in bySlide[null]) b.PushImage(null, image, null, null);
        return b.Build();
    }

    /// <summary>A slide's title and how many of its first lines it is: the title the file states, else a short
    /// first line with something below it.</summary>
    private static (string? Title, int Lines) ResolveTitle(PptSlide slide, string[] lines)
    {
        if (slide.Title is null)
            return lines.Length > 0 && Encoding.UTF8.GetByteCount(lines[0]) <= 80 && (lines.Length > 1 || slide.Tables.Count > 0)
                ? (lines[0], 1)
                : (null, 0);

        // A title of several paragraphs is one line.
        string title = string.Join(" ", slide.Title.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0));
        var joined = new StringBuilder();
        for (int i = 0; i < lines.Length && joined.Length < title.Length; i++)
        {
            if (joined.Length > 0) joined.Append(' ');
            if (joined.Append(lines[i].Trim()).Equals(title)) return (title, i + 1);
        }
        return (title, 0);
    }

    private static JsonElement JsonStr(string s) => JsonDocument.Parse(JsonSerializer.Serialize(s)).RootElement.Clone();
    private static JsonElement JsonNum(int n) => JsonDocument.Parse(n.ToString(System.Globalization.CultureInfo.InvariantCulture)).RootElement.Clone();
    private static JsonElement JsonArr(List<string> items) => JsonDocument.Parse(JsonSerializer.Serialize(items)).RootElement.Clone();
}
