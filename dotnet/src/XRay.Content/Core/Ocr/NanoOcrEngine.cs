using System.Net;
using System.Text;
using NanoOcr;
using NanoOcr.Markdown;
using NanoOcr.Onnx;
using NanoOcr.Routing;

namespace XRay.Content.Core.Ocr;

/// <summary>
/// The default recognizer: NanoOCR (the C# port of Myna OCR, the <c>NanoOCR</c> package) — layout, tables,
/// formulas and 26 scripts, on the CPU, in a few hundred milliseconds to a couple of seconds a page.
/// </summary>
/// <remarks>
/// <para>
/// Its models are a 53 MB folder, not a checkpoint of gigabytes: they come from the
/// <c>NanoOCR.Models</c> package when the application references it (extracted once to a cache
/// folder), or from <see cref="OcrOptions.NanoOcrModelDirectory"/>. Nothing here downloads them; with
/// neither, the first recognition raises <see cref="OcrUnavailableException"/>.
/// </para>
/// <para>
/// Construction does no I/O; the reader is built on the first call. Every engine in the process
/// shares one <see cref="ModelProvider"/>, so each model file is parsed once per process rather
/// than once per document: the sessions are stateless between runs, which is what
/// <see cref="ModelProvider.ShareSessions"/> asks of them.
/// </para>
/// </remarks>
internal sealed class NanoOcrEngine : IOcrEngine
{
    private static readonly ModelProvider SharedModels = new() { ShareSessions = true };

    private readonly OcrOptions _options;
    private readonly bool _classify;
    private NanoOCR? _reader;
    private string? _loadFailure;

    /// <param name="options">The pass's options.</param>
    /// <param name="classify">Run the page-type model on each page (<see cref="Read"/> then carries
    /// <see cref="PageClassification"/>), for <see cref="RoutedOcrEngine"/>.</param>
    public NanoOcrEngine(OcrOptions options, bool classify = false)
    {
        _options = options;
        _classify = classify;
    }

    private NanoOCR EnsureReader()
    {
        if (_reader is not null) return _reader;
        if (_loadFailure is not null) throw new OcrUnavailableException(_loadFailure);

        var options = new NanoOcrOptions
        {
            ModelDir = _options.NanoOcrModelDirectory is { Length: > 0 } dir ? dir : null,
            Provider = SharedModels,
            ClassifyPages = _classify,
            // What the table stages measured, for RoutedOcrEngine's table escalation: no model run.
            TableQuality = _classify,
            // A standalone page of HTML wants PaddleOCR's styled tables and centred captions; this
            // text is spliced into a document being rendered, next to markdown its own extractors wrote.
            Markdown = MarkdownOptions.Default with { Pretty = false },
        };

        try
        {
            // Resolving the folder is the part that can fail for want of models; the reader itself
            // opens each model on first use.
            string models = ModelLocator.Resolve(options);
            options.SlaNet = HasSlaNet(models);
            _reader = new NanoOCR(options);
            return _reader;
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            _loadFailure =
                $"the Myna OCR models could not be found: {e.Message} Reference the NanoOCR.Models package or set "
                + "OcrOptions.NanoOcrModelDirectory; nothing here downloads them.";
            throw new OcrUnavailableException(_loadFailure, e);
        }
    }

    /// <summary>
    /// Whether SLANet_plus is in reach: in the model folder, or embedded in <c>NanoOCR.Models</c>. It gives
    /// NanoOCR's tables their structure for ~0.1 s a table and costs nothing on a page without one; the
    /// released model folder alone does not carry it, and a reader asked for it without it fails to load.
    /// </summary>
    private static bool HasSlaNet(string models)
    {
        if (File.Exists(Path.Combine(models, "slanet_plus.onnx"))) return true;
        using var embedded = ModelLocator.EmbeddedStream("slanet_plus.onnx");
        return embedded is not null;
    }

    /// <summary>
    /// Read one encoded image, or null when it cannot be decoded (one image's problem, not the document's).
    /// </summary>
    /// <exception cref="OcrUnavailableException">The models are not there.</exception>
    public OcrPage? Read(ReadOnlySpan<byte> imageBytes, CancellationToken cancellationToken)
    {
        if (imageBytes.Length == 0) return null;
        var reader = EnsureReader();
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            return reader.ConvertImage(imageBytes.ToArray());
        }
        catch (InputException)
        {
            return null;
        }
    }

    public OcrImageResult Recognize(ReadOnlySpan<byte> imageBytes, CancellationToken cancellationToken = default) =>
        Read(imageBytes, cancellationToken) is { } page ? Render(page) : OcrImageResult.Empty;

    /// <summary>The page in the shape <see cref="OcrOptions.TextFormat"/> asks for.</summary>
    public OcrImageResult Render(OcrPage page)
    {
        string text = _options.TextFormat == OcrTextFormat.Markdown
            ? page.Markdown.Trim()
            : PlainLines(page);

        return new OcrImageResult(text, page.Page.Blocks.Count);
    }

    /// <summary>
    /// The page as plain lines: each block's text, in reading order, separated by a blank line; a
    /// table as HTML, which <see cref="OcrTables"/> turns into the document's own table.
    /// </summary>
    private static string PlainLines(OcrPage page)
    {
        var blocks = new List<string>();

        foreach (var element in page.Elements)
        {
            string text = element.Kind switch
            {
                ElementKind.Table when element.Table is { } grid => TableHtml(grid),
                ElementKind.List => string.Join("\n", element.Items.Select(i => i.Trim())),
                _ => element.Text.Trim(),
            };

            if (text.Length > 0) blocks.Add(text);
        }

        return string.Join("\n\n", blocks);
    }

    private static string TableHtml(TableGrid grid)
    {
        var html = new StringBuilder("<table>");

        foreach (var row in grid.Rows)
        {
            html.Append("<tr>");
            foreach (var cell in row.Cells)
            {
                html.Append("<td");
                if (cell.ColSpan > 1) html.Append(" colspan=\"").Append(cell.ColSpan).Append('"');
                if (cell.RowSpan > 1) html.Append(" rowspan=\"").Append(cell.RowSpan).Append('"');
                html.Append('>').Append(WebUtility.HtmlEncode(cell.Text)).Append("</td>");
            }
            html.Append("</tr>");
        }

        return html.Append("</table>").ToString();
    }

    public void Dispose() => _reader = null;
}
