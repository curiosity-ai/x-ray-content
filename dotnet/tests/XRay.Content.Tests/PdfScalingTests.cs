using System.Diagnostics;
using System.Globalization;
using System.Text;
using XRay.Content.Core;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Layout;
using XRay.Content.Internal.PdfOxide.Text;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>Time is measured, so nothing else runs beside it.</summary>
[CollectionDefinition(nameof(PdfScalingTests), DisableParallelization = true)]
public class PdfScalingCollection;

/// <summary>A page with ten times the rows takes about ten times as long: no step compares every run with every other.</summary>
[Collection(nameof(PdfScalingTests))]
public class PdfScalingTests
{
    private const int Rows = 400;

    /// <summary>
    /// A page of <paramref name="rows"/> lines on one tall sheet, each cell drawn on its own.
    /// </summary>
    private static byte[] Page(int rows, Func<int, IEnumerable<(double X, string Text)>> line)
    {
        double height = rows * 12 + 80;
        var content = new StringBuilder("BT /F1 10 Tf\n");
        for (int row = 0; row < rows; row++)
            foreach (var (x, text) in line(row))
                content.Append(CultureInfo.InvariantCulture, $"1 0 0 1 {x} {height - 40 - row * 12} Tm ({text}) Tj\n");
        content.Append("ET");
        return Encoding.Latin1.GetBytes(FormattableString.Invariant($"""
            %PDF-1.7
            1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj
            2 0 obj<</Type/Pages/Kids[3 0 R]/Count 1>>endobj
            3 0 obj<</Type/Page/Parent 2 0 R/MediaBox[0 0 612 {height}]/Contents 4 0 R/Resources<</Font<</F1 5 0 R>>>>>>endobj
            4 0 obj<</Length {content.Length}>>stream
            {content}
            endstream endobj
            5 0 obj<</Type/Font/Subtype/Type1/BaseFont/Helvetica>>endobj
            trailer<</Root 1 0 R>>
            """));
    }

    private static readonly string[] Names =
        "alpha river stone garden window letter morning engine paper silver market bridge forest candle".Split(' ');

    /// <summary>A label and six values.</summary>
    private static IEnumerable<(double, string)> TableRow(int row)
    {
        yield return (50, $"{Names[row % 14]} {Names[row / 3 % 14]}");
        for (int k = 0; k < 6; k++) yield return (200 + k * 55, (100 + (row * 7919 + k * 104729) % 90000).ToString(CultureInfo.InvariantCulture));
    }

    private static double Milliseconds(byte[] pdf)
    {
        double best = double.MaxValue;
        for (int i = 0; i < 3; i++)
        {
            var clock = Stopwatch.StartNew();
            var result = new Extractor().Extract(
                ExtractInput.FromBytes(pdf, "application/pdf"), new ExtractionConfig { OutputFormat = OutputFormat.Markdown });
            best = Math.Min(best, clock.Elapsed.TotalMilliseconds);
            Assert.Contains("candle", result.Results[0].Content);
        }
        return best;
    }

    [Fact]
    public void Ten_times_the_rows_of_a_table_take_a_proportional_time()
    {
        Milliseconds(Page(Rows, TableRow));
        double small = Milliseconds(Page(Rows, TableRow)), large = Milliseconds(Page(Rows * 10, TableRow));
        // Linear is 10, and up to 20 is measured, as the larger page leaves the caches.
        Assert.True(large < small * 30, $"{Rows} rows took {small:F0} ms and {Rows * 10} took {large:F0} ms");
    }

    [Fact]
    public void The_look_for_a_second_column_of_bullets_ends_where_the_text_fills_the_page()
    {
        var spans = new List<OxTextSpan>();
        for (int row = 0; row < 4000; row++)
        {
            spans.Add(Span("-", 50, row, 5));
            for (int k = 0; k < 10; k++) spans.Add(Span("word", 62 + k * 45 + row % 5, row, 40));
        }
        var before = spans.ToList();
        OxSideBySide.ReadBulletColumns(spans.GetRange(0, 400));

        var clock = Stopwatch.StartNew();
        OxSideBySide.ReadBulletColumns(spans);
        Assert.Equal(before, spans);
        Assert.True(clock.ElapsedMilliseconds < 500, $"took {clock.ElapsedMilliseconds} ms");

        static OxTextSpan Span(string text, float x, int row, float width) =>
            new() { Text = text, Bbox = new OxRect(x, 60000 - row * 12, width, 10), FontSize = 10 };
    }
}
