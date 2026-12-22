using System.Text;
using System.Text.Json;
using XRay.Content.Core;
using XRay.Content.Core.Ocr;
using XRay.Content.Internal.Ooxml;
using XRay.Content.Types;

namespace XRay.Content.Extractors;

/// <summary>
/// PowerPoint presentation extractor. Ports `extractors/pptx.rs` + `extraction/pptx`.
/// Reads each slide into parts and builds an <see cref="InternalDocument"/> from them, as the Rust
/// <c>build_internal_document</c> does.
/// </summary>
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
        var result = PptxReader.Extract(content, plain, injectPlaceholders: true, config.SecurityLimits);
        var doc = BuildDocumentFromResult(result, mimeType, plain, SecurityBudget.FromConfig(config));
        // A slide's pictures are not part of what the reader emits, so the OCR pass would find
        // nothing to read in a deck of screenshots without this.
        OcrImageSource.AddPicturesFromZip(doc, content, config, "ppt/media/");
        return doc;
    }

    private static InternalDocument BuildDocumentFromResult(PptxResult result, string mimeType, bool plain, SecurityBudget budget)
    {
        var doc = BuildInternalDocument(result, plain, budget);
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
        foreach (var link in result.Hyperlinks) doc.PushUri(link);
        doc.ProcessingWarnings.AddRange(result.Warnings);
        SetPages(doc, result);
        return doc;
    }

    /// <summary>A slide is a page. Its speaker notes are on the page, not in the text of the slide.
    /// Rust: <c>ContentBuilder::end_slide</c>.</summary>
    private static void SetPages(InternalDocument doc, PptxResult result)
    {
        if (result.Slides.Count == 0) return;
        doc.RenderPrebuiltPages = true;
        doc.PrebuiltPages = result.Slides.Select(slide => new PageContent
        {
            PageNumber = slide.Number,
            Content = slide.Content,
            Tables = doc.Tables.Where(table => table.PageNumber == slide.Number).ToList(),
            IsBlank = slide.Content.Where(c => !char.IsWhiteSpace(c)).Take(3).Count() < 3
                && slide.Parts.All(part => part.ImageTarget is null),
            SpeakerNotes = slide.Notes,
            SectionName = slide.Section,
        }).ToList();
    }

    /// <summary>Ports Rust <c>PptxExtractor::build_internal_document</c>.</summary>
    private static InternalDocument BuildInternalDocument(PptxResult result, bool plain, SecurityBudget budget)
    {
        var slides = new SlideBuilder(result.Formulas, plain, budget);
        foreach (var slide in result.Slides)
        {
            Cancel.ThrowIfRequested();
            foreach (var part in slide.Parts) slides.Add(part, slide.Number);
        }
        // A deck with no title at all is marked as slides once.
        if (!slides.SawTitle && result.SlideCount > 0) slides.Builder.PushSlide(1, null, 1);
        return slides.Builder.Build();
    }

    private sealed class SlideBuilder(List<(string Latex, bool Display)> formulas, bool plain, SecurityBudget budget)
    {
        public readonly InternalDocumentBuilder Builder = new("pptx");
        public bool SawTitle { get; private set; }

        // The delimited forms of the deck's equations, longest first. Matching the exact strings the
        // converter produced keeps author text that merely holds a `$` out of the formulas.
        private readonly List<(string Form, string Latex)> _forms = formulas
            .Select(f => (Form: f.Display ? $"$${f.Latex}$$" : $"${f.Latex}$", f.Latex))
            .Distinct().OrderByDescending(f => f.Form.Length).ToList();
        private readonly HashSet<string> _latex = formulas.Select(f => f.Latex).ToHashSet(StringComparer.Ordinal);

        public void Add(PptxSlidePart part, uint slide)
        {
            budget.Step();
            if (part.Table is { } cells) AddTable(cells, part.FirstRowIsHeader, slide);
            else if (part.ImageTarget is { } target) AddParagraph($"![{part.Text}]({target})", slide);
            else AddText(part.Text, slide);
        }

        private void AddTable(List<List<string>> cells, bool firstRowIsHeader, uint slide)
        {
            foreach (var row in cells)
            {
                budget.Step();
                budget.AddCells(row.Count);
                foreach (string cell in row) budget.AccountText(Encoding.UTF8.GetByteCount(cell));
            }
            if (cells.Count > 0) Builder.PushTableFromCells(cells, firstRowIsHeader ? new List<string>(cells[0]) : null, slide, null);
        }

        private void AddParagraph(string text, uint slide)
        {
            budget.AccountText(Encoding.UTF8.GetByteCount(text));
            Builder.PushParagraph(text, new(), slide, null);
        }

        private void AddFormulas(List<string> latex, uint slide)
        {
            foreach (string formula in latex)
            {
                budget.AccountText(Encoding.UTF8.GetByteCount(formula));
                Builder.PushFormula(formula, slide, null);
            }
        }

        private void AddText(string content, uint slide)
        {
            foreach (var block in content.Split("\n\n"))
            {
                budget.Step();
                string trimmed = block.Trim();
                if (trimmed.Length == 0) continue;

                if (trimmed.StartsWith("# ", StringComparison.Ordinal))
                {
                    SawTitle = true;
                    var (titleText, titleFormulas) = SplitMath(trimmed[2..]);
                    AddFormulas(titleFormulas, slide);
                    string title = titleText.Trim();
                    if (title.Length == 0) continue;
                    budget.AccountText(Encoding.UTF8.GetByteCount(title));
                    Builder.PushHeading(2, title, slide, null);
                    continue;
                }

                if (trimmed.StartsWith('|'))
                {
                    var cells = ParseMarkdownTable(trimmed);
                    if (cells.Count > 0) Builder.PushTableFromCells(cells, slide, null);
                    continue;
                }

                AddLines(trimmed, slide);
            }
        }

        private void AddLines(string block, uint slide)
        {
            bool? inList = null; // null = no list open, else ordered flag
            foreach (var line in SplitLines(block))
            {
                var (text, formulas) = SplitMath(line);
                string lt = text.Trim();
                bool? ordered = null;
                if (lt.StartsWith("- ", StringComparison.Ordinal)) (ordered, lt) = (false, lt[2..]);
                else if (StripOrderedPrefix(lt) is { } rest) (ordered, lt) = (true, rest);

                if (ordered != inList)
                {
                    if (inList is not null) Builder.EndList();
                    if (ordered is { } kind) Builder.PushList(kind);
                    inList = ordered;
                }

                AddFormulas(formulas, slide);
                if (ordered is { } item)
                {
                    budget.AccountText(Encoding.UTF8.GetByteCount(lt));
                    Builder.PushListItem(lt, item, new(), slide, null);
                }
                else if (lt.Length > 0)
                {
                    AddParagraph(lt, slide);
                }
            }
            if (inList is not null) Builder.EndList();
        }

        /// <summary>
        /// Take the equations out of a line, in order. Plain text carries no delimiters, so there only a
        /// line that is exactly one equation becomes it, and an equation among words stays among them.
        /// Rust: <c>split_line_math</c>.
        /// </summary>
        private (string Text, List<string> Formulas) SplitMath(string line)
        {
            var found = new List<string>();
            if (_forms.Count == 0) return (line, found);
            if (plain)
            {
                if (!_latex.Contains(line.Trim())) return (line, found);
                found.Add(line.Trim());
                return ("", found);
            }

            var text = new StringBuilder();
            int copied = 0, at = line.IndexOf('$');
            while (at >= 0)
            {
                Cancel.ThrowIfRequested();
                var match = _forms.FirstOrDefault(f => string.CompareOrdinal(line, at, f.Form, 0, f.Form.Length) == 0);
                if (match.Form is null)
                {
                    at = line.IndexOf('$', at + 1);
                    continue;
                }
                text.Append(line, copied, at - copied);
                found.Add(match.Latex);
                copied = at + match.Form.Length;
                at = copied < line.Length ? line.IndexOf('$', copied) : -1;
            }
            if (found.Count == 0) return (line, found);
            text.Append(line, copied, line.Length - copied);
            return (string.Join(' ', text.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), found);
        }
    }

    private static string? StripOrderedPrefix(string line)
    {
        int i = 0;
        while (i < line.Length && line[i] is >= '0' and <= '9') i++;
        if (i == 0 || i + 2 > line.Length) return null;
        if (line[i] == '.' && line[i + 1] == ' ') return line[(i + 2)..];
        return null;
    }

    private static List<List<string>> ParseMarkdownTable(string tableText)
    {
        var cells = new List<List<string>>();
        foreach (var line in SplitLines(tableText))
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0) continue;
            if (trimmed.Contains("---")) continue;
            var row = trimmed.Trim('|').Split('|').Select(c => c.Trim()).ToList();
            if (row.Count > 0) cells.Add(row);
        }
        return cells;
    }

    // Rust `str::lines()`: split on '\n', strip a trailing '\r'.
    private static IEnumerable<string> SplitLines(string s)
    {
        foreach (var line in s.Split('\n'))
            yield return line.EndsWith('\r') ? line[..^1] : line;
    }

    private static JsonElement JsonString(string s) =>
        JsonDocument.Parse(JsonSerializer.Serialize(s)).RootElement.Clone();

    private static JsonElement JsonNumber(long n) =>
        JsonDocument.Parse(n.ToString(System.Globalization.CultureInfo.InvariantCulture)).RootElement.Clone();
}
