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

    [Fact]
    public void AParagraphThatRepeatsOnAPageIsKept()
    {
        const string question = "Describe the condition of the item in your own words.";
        string markdown = Extract(Pdf([
            (72, 720, "Section one covers the roof and the walls of the house."),
            (72, 680, question),
            (72, 600, "Section two covers the garden and everything that grows in it."),
            (72, 560, question),
            (72, 520, question),
        ])).Content;
        Assert.Equal(3, Count(markdown, question));
    }

    /// <summary>Some producers draw a line twice in the same place to make it bold.</summary>
    [Fact]
    public void AParagraphDrawnTwiceInOnePlaceIsOne()
    {
        const string line = "This line is drawn twice in the same place.";
        string markdown = Extract(Pdf([
            (72, 720, "An ordinary paragraph stands above it on the page."), (72, 680, line), (72, 680, line)])).Content;
        Assert.Equal(1, Count(markdown, line));
    }

    [Fact]
    public void ACitationOfAnArxivPaperIsText()
    {
        string markdown = Extract(Pdf([
            (72, 720, "The method follows earlier work by the same group of authors."),
            (72, 680, "[11] J. Doe, A short title, arXiv:2107.09275 [hep-ph]."),
            (72, 100, "arXiv:2312.13591v2 [hep-ph] 6 Dec 2023"),
        ])).Content;
        Assert.Contains("A short title, arXiv:2107.09275", markdown);
        Assert.DoesNotContain("2312.13591", markdown);
    }

    /// <summary>
    /// A producer that places every glyph rounds, and the metrics of a standard font are the real ones,
    /// so a gap of a hundred-thousandth of a point is no word space.
    /// </summary>
    [Fact]
    public void GlyphsPlacedOneByOneInAStandardFontMakeWords()
    {
        var widths = new Dictionary<char, int>
            { ['S'] = 667, ['u'] = 556, ['p'] = 556, ['l'] = 222, ['i'] = 222, ['e'] = 556, ['r'] = 333, [' '] = 278, ['T'] = 611, ['o'] = 556, ['.'] = 278, ['E'] = 667 };
        double x = 72;
        var glyphs = new List<(double, double, string)>();
        foreach (char c in "Supplier S.E. To Supplier")
        {
            glyphs.Add((Math.Round(x, 5), 700, c.ToString()));
            x += widths[c] * 11 / 1000.0 - 0.00001;
        }
        Assert.Equal("Supplier S.E. To Supplier", Extract(Pdf([.. glyphs]), OutputFormat.Plain).Content.Trim());
    }

    // ── table areas ──

    private static SegmentData Segment(float x, float y, string text, float width = 0) =>
        new() { X = x, Y = y, BaselineY = y, Width = width > 0 ? width : text.Length * 5f, Height = 10, FontSize = 10, Text = text };

    private static Table Grid(params string[][] cells) => new()
    {
        Cells = [.. cells.Select(r => r.ToList())],
        BoundingBox = new BoundingBox { X0 = 0, Y0 = 0, X1 = 500, Y1 = 500 },
    };

    private static List<string> Kept(Table table, params SegmentData[] segments) =>
        [.. PdfTableCoverage.Uncarried([.. segments], PdfTableCoverage.Of([table])).Select(s => s.Text)];

    /// <summary>Upstream's cases: what the grid holds is not repeated, what it does not hold is kept.</summary>
    [Fact]
    public void OnlyTextTheTableHoldsIsLeftToIt()
    {
        var table = Grid(["Site", "Samples", "Status"], ["01", "6", "Complete"], ["02", "1,250", "Under review"]);
        Assert.Empty(Kept(table, Segment(10, 400, "Site Samples Status"), Segment(10, 380, "01 6 Complete"),
            Segment(10, 360, "1,250"), Segment(60, 360, "Under"), Segment(90, 360, "review")));
        Assert.Equal(["Escalation", "Complete-pending-review", "03"],
            Kept(table, Segment(300, 400, "Escalation"), Segment(300, 380, "Complete-pending-review"), Segment(10, 340, "03")));
        // Every word is in the table, but no row holds them together.
        Assert.Equal(["Site 02 Complete"], Kept(table, Segment(10, 300, "Site 02 Complete")));
        // A number that only appears where two cells meet.
        Assert.Equal(["021"], Kept(table, Segment(10, 300, "021")));
        // Outside the table.
        Assert.Equal(["Complete"], Kept(table, Segment(10, 600, "Complete")));
    }

    [Fact]
    public void AWordSplitByKerningIsStillTheTables()
    {
        var table = Grid(["Body Temperature", "37.5"]);
        Assert.Empty(Kept(table, Segment(10, 400, "Body T", 30), Segment(39, 400, "emperature", 50), Segment(200, 400, "37.5")));
    }

    [Fact]
    public void ALargeTableIsMatchedInReasonableTime()
    {
        const int rows = 4000;
        var table = Grid([.. Enumerable.Range(0, rows).Select(r => new[] { $"name {r}", $"{r}.5", "some more text in here" })]);
        var segments = Enumerable.Range(0, rows).Select(r => Segment(10, 400, $"name {r} {r}.5")).ToArray();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Empty(Kept(table, segments));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"{clock.Elapsed}");
    }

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
