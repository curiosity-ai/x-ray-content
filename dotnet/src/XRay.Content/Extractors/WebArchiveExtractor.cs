// Saved web page extractor. No Rust source: this format is an X-Ray addition beyond upstream xberg, which reads an .mht as
// the e-mail it is built like, and has nothing for a .webarchive.

using System.Globalization;
using System.Text;
using System.Text.Json;
using XRay.Content.Core;
using XRay.Content.Internal.Imaging;
using XRay.Content.Internal.Web;
using XRay.Content.Types;

namespace XRay.Content.Extractors;

/// <summary>
/// Web pages saved in one file: MHTML (<c>.mht</c>, <c>.mhtml</c>) and Safari's <c>.webarchive</c>. The page is read by
/// <see cref="HtmlExtractor"/>, so it gives what the same page as an <c>.html</c> file would, and the pages of its frames follow.
/// </summary>
public sealed class WebArchiveExtractor : IExtractor
{
    public const string MhtmlMimeType = "application/x-mimearchive";
    public const string SafariMimeType = "application/x-webarchive";

    public IEnumerable<string> SupportedMimeTypes => [MhtmlMimeType, SafariMimeType];

    public int Priority => 50;

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        // A letter saved under the name of a page has a sender and a date to show.
        if (mimeType == MhtmlMimeType && WebArchiveReader.IsLetter(content))
            return new EmailExtractor().Extract(content, "message/rfc822", config);

        var archive = WebArchive.Read(content);
        var pictures = new List<(WebPart Part, string? Description)>();
        var doc = Page(archive, archive.Page, config, pictures);
        // A workbook is a page of frames with a page per sheet, so every page counts, whatever leads to it.
        var frames = archive.Page.IsHtml ? archive.Parts.Where(p => p.IsHtml && p != archive.Page).ToList() : [];
        if (frames.Count > 0) doc = WithFrames(archive, doc, frames, config, pictures);

        AddPictures(doc, pictures, config);
        doc.Metadata.Title ??= archive.Title;
        if (archive.Saved is { } saved) doc.Metadata.CreatedAt ??= saved.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        Add("web_archive", archive.Format);
        Add("page_url", archive.Address);
        Add("saved_at", archive.Saved?.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture));
        if (frames.Count > 0) Add("frame_count", frames.Count);
        doc.MimeType = mimeType;
        return doc;

        void Add(string key, object? value)
        {
            if (value is not null) doc.Metadata.Additional[key] = JsonSerializer.SerializeToElement(value, Json.Options);
        }
    }

    private static InternalDocument Page(WebArchive archive, WebPart page, ExtractionConfig config, List<(WebPart, string?)> pictures)
    {
        if (page.IsHtml) return new HtmlExtractor().Extract(Encoding.UTF8.GetBytes(WithAddresses(archive, page, pictures)), "text/html", config);
        var builder = new InternalDocumentBuilder("web-archive");
        foreach (string paragraph in page.Text().ReplaceLineEndings("\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
            if (paragraph.Trim() is { Length: > 0 } text) builder.PushParagraph(text, [], null, null);
        var doc = builder.Build();
        ContentLimit.Apply(doc, config.SecurityLimits);
        return doc;
    }

    private static InternalDocument WithFrames(
        WebArchive archive, InternalDocument main, List<WebPart> frames, ExtractionConfig config, List<(WebPart, string?)> pictures)
    {
        var builder = new InternalDocumentBuilder("html");
        var markdown = main.PreRenderedContent is null ? null : new StringBuilder(main.PreRenderedContent);
        builder.AppendDocument(main);
        builder.Warnings.AddRange(main.ProcessingWarnings);
        foreach (var frame in frames)
        {
            Cancel.ThrowIfRequested();
            var inner = Page(archive, frame, config, pictures);
            builder.Warnings.AddRange(inner.ProcessingWarnings);
            // What a page says about itself belongs at the start of a document, not in the middle of one.
            inner.Elements.RemoveAll(e => e.Kind.Tag == ElementKindTag.MetadataBlock);
            if (inner.Elements.Count == 0) continue;
            builder.AppendDocument(inner);
            // Where one had to be cut, all of it is rendered from the elements.
            if (inner.PreRenderedContent is null) markdown = null;
            else if (WithoutHeader(inner.PreRenderedContent).Trim() is { Length: > 0 } text) markdown = Join(markdown, text + "\n");
        }
        var doc = builder.Build();
        doc.Metadata = main.Metadata;
        int before = doc.Elements.Count;
        ContentLimit.Apply(doc, config.SecurityLimits);
        doc.PreRenderedContent = doc.Elements.Count == before ? markdown?.ToString() : null;
        return doc;
    }

    private static string WithoutHeader(string markdown)
    {
        if (!markdown.StartsWith("---\n", StringComparison.Ordinal)) return markdown;
        int end = markdown.IndexOf("\n---\n", 3, StringComparison.Ordinal);
        return end < 0 ? markdown : markdown[(end + 5)..];
    }

    private static StringBuilder? Join(StringBuilder? markdown, string next)
    {
        if (markdown is null) return null;
        while (markdown.Length > 0 && markdown[^1] == '\n') markdown.Length--;
        if (markdown.Length > 0) markdown.Append("\n\n");
        return markdown.Append(next);
    }

    /// <summary>
    /// The page with its links and pictures at their full addresses, which a page in a file of its own would lack, and the
    /// insides of components in place. All else is left as it is.
    /// </summary>
    private static string WithAddresses(WebArchive archive, WebPart page, List<(WebPart, string?)> pictures)
    {
        string html = page.Html();
        var links = new PageLinks(archive, page, html);
        var output = new StringBuilder(html.Length);
        var templates = new Stack<bool>();
        int copied = 0;
        var tokens = new HtmlTokens(html);
        for (int i = 0; tokens.Read(); i++)
        {
            Cancel.Every(i, 0xFF);
            // What a browser without frames would show, when the archive has the frames.
            if (tokens.Kind == HtmlTokenKind.RawText && tokens.Name == "noframes" && archive.Parts.Count(p => p.IsHtml) > 1)
                Replace(tokens.Start, tokens.End, "");
            if (tokens.Name == "template" && tokens.Kind is HtmlTokenKind.StartTag or HtmlTokenKind.EndTag)
            {
                bool start = tokens.Kind == HtmlTokenKind.StartTag;
                bool shadow = start ? (tokens.Value("shadowrootmode") ?? tokens.Value("shadowmode")) is not null : templates.TryPop(out bool open) && open;
                if (start) templates.Push(shadow);
                if (shadow) Replace(tokens.Start, tokens.End, start ? "<div>" : "</div>");
                continue;
            }
            if (tokens.Kind != HtmlTokenKind.StartTag || tokens.Name is not ("a" or "area" or "img" or "iframe" or "frame")) continue;
            string name = tokens.Name is "a" or "area" ? "href" : "src";
            foreach (var attribute in tokens.Attributes)
            {
                if (attribute.Name != name || attribute.Length == 0) continue;
                string value = tokens.Value(attribute);
                if (tokens.Name == "img" && links.Find(value) is { } part) pictures.Add((part, tokens.Value("alt")));
                string address = links.Original(value);
                if (address != value) Replace(attribute.Start, attribute.Start + attribute.Length, Quoted(address));
            }
        }
        return copied == 0 ? html : output.Append(html, copied, html.Length - copied).ToString();

        void Replace(int from, int to, string with)
        {
            output.Append(html, copied, from - copied).Append(with);
            copied = to;
        }

        // The value may stand in quotes of either kind or in none.
        static string Quoted(string value) => value.Replace("&", "&amp;", StringComparison.Ordinal).Replace("\"", "%22", StringComparison.Ordinal)
            .Replace("'", "%27", StringComparison.Ordinal).Replace("<", "%3C", StringComparison.Ordinal).Replace(">", "%3E", StringComparison.Ordinal).Replace(" ", "%20", StringComparison.Ordinal);
    }

    /// <summary>
    /// The pictures of the page, each once. The page's text already says where each stands, so no element refers to them. The bytes are only
    /// there when something asked for them.
    /// </summary>
    private static void AddPictures(InternalDocument doc, List<(WebPart Part, string? Description)> pictures, ExtractionConfig config)
    {
        var seen = new HashSet<WebPart>();
        bool bytes = config.NeedsImageData();
        foreach (var (part, description) in pictures)
        {
            Cancel.ThrowIfRequested();
            if (!seen.Add(part)) continue;
            ImageHeader? header = null;
            try { header = ImageHeader.Read(part.Bytes); }
            catch (Exception e) when (Cancel.NotCancelling && e is InvalidDataException or ArgumentException or IndexOutOfRangeException or OverflowException) { }
            if (header is null && !part.IsImage) continue;
            doc.PushImage(new ExtractedImage
            {
                Data = bytes ? part.Bytes : [],
                Format = header?.Format ?? (part.Type == "image/svg+xml" ? "SVG" : part.Type["image/".Length..].ToUpperInvariant()),
                ImageIndex = (uint)doc.Images.Count,
                Width = header is { Width: > 0 } ? (uint)header.Value.Width : null,
                Height = header is { Height: > 0 } ? (uint)header.Value.Height : null,
                Description = string.IsNullOrWhiteSpace(description) ? null : description,
                SourcePath = part.Named ?? part.Id,
            });
        }
        // The text a picture is recognised to hold goes into the elements, which a page converted beforehand would hide.
        if (config.Ocr?.Mode == OcrMode.AllImages && doc.Images.Count > 0) doc.PreRenderedContent = null;
    }
}
