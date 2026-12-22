using System.Text;
using XRay.Content.Core;
using XRay.Content.Internal.Pdf;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>
/// Text the page shows and the structured output dropped: paragraphs that repeat, text in the box of
/// a table that does not hold it, citations of an arXiv paper, and pages past the time limit.
/// </summary>
public class PdfLostTextTests
{
    /// <summary>A document of text lines, each with its place, on one page per array.</summary>
    private static byte[] Pdf(params (double X, double Y, string Text)[][] pages)
    {
        var sb = new StringBuilder("%PDF-1.7\n1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj\n");
        sb.Append($"2 0 obj<</Type/Pages/Kids[{string.Join(' ', pages.Select((_, i) => $"{10 + 2 * i} 0 R"))}]/Count {pages.Length}>>endobj\n");
        sb.Append("5 0 obj<</Type/Font/Subtype/Type1/BaseFont/Helvetica>>endobj\n");
        for (int i = 0; i < pages.Length; i++)
        {
            string content = string.Concat(pages[i].Select(l =>
                FormattableString.Invariant($"BT /F1 11 Tf {l.X} {l.Y} Td ({l.Text}) Tj ET\n")));
            sb.Append($"{10 + 2 * i} 0 obj<</Type/Page/Parent 2 0 R/MediaBox[0 0 612 792]/Contents {11 + 2 * i} 0 R/Resources<</Font<</F1 5 0 R>>>>>>endobj\n");
            sb.Append($"{11 + 2 * i} 0 obj<</Length {content.Length}>>stream\n{content}\nendstream endobj\n");
        }
        sb.Append("trailer<</Root 1 0 R>>\n");
        return Encoding.Latin1.GetBytes(sb.ToString());
    }

    private static ExtractedDocument Extract(byte[] pdf, OutputFormat? format = null, XRayOptions? options = null)
    {
        var config = new ExtractionConfig { OutputFormat = format ?? OutputFormat.Markdown };
        if (options is not null) config.Options = options;
        var result = new Extractor().Extract(ExtractInput.FromBytes(pdf, "application/pdf"), config);
        Assert.Empty(result.Errors);
        return result.Results[0];
    }

    private static int Count(string text, string part) => text.Split(part).Length - 1;

    // ── time limit ──

    [Fact]
    public void PagesPastTheTimeLimitAreReported()
    {
        byte[] pdf = Pdf([(72, 700, "Page one.")], [(72, 700, "Page two.")], [(72, 700, "Page three.")]);
        var spent = Extract(pdf, OutputFormat.Plain, new XRayOptions { PdfBaseSeconds = 0, PdfMillisecondsPerPage = 0 });
        var warning = Assert.Single(spent.ProcessingWarnings);
        Assert.Equal("pdf", warning.Source);
        Assert.Contains("time limit", warning.Message);
        Assert.Contains("pages 1 to 3 were not read", warning.Message);

        foreach (var options in new[] { new XRayOptions(), new XRayOptions { PdfMaxSecondsPerDocument = 0 } })
        {
            var whole = Extract(pdf, OutputFormat.Plain, options);
            Assert.Contains("Page three.", whole.Content);
            Assert.Empty(whole.ProcessingWarnings);
        }
    }
}
