using System.Linq;
using System.Text;
using XRay.Content.Core;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>
/// Covers whole pages with ruled tables: headings over several columns, on their own shade or none
/// (`pdf_grouped_table_headers.rs`), and a cell whose bullet is a text object of its own.
/// </summary>
public class PdfGroupedHeadingTests
{
    private static Types.ExtractedDocument Extract(string content, OutputFormat? format = null) => new Extractor()
        .Extract(ExtractInput.FromBytes(SyntheticPdf.OnePage(content).Build(), "application/pdf"),
            new ExtractionConfig { OutputFormat = format ?? OutputFormat.Plain, IncludeDocumentStructure = true }).Results[0];

    private static string Page(double? padding, bool filledRules, int headingOffset)
    {
        var content = new StringBuilder();
        if (padding is { } inset)
        {
            content.Append("0.8 g ");
            foreach (int x in new[] { 50, 190, 330 })
                content.Append(System.FormattableString.Invariant($"{x} 660 140 24 re f {x + inset} 660.5 {140 - 2 * inset} 23 re f "));
        }
        content.Append("0 g 0.5 w ");
        foreach (int y in new[] { 600, 620, 640, 660, 684 })
            content.Append(filledRules ? $"50 {y} 420 0.5 re f " : $"50 {y} m 470 {y} l S ");
        foreach (int x in new[] { 50, 120, 190, 260, 330, 400, 470 })
        {
            int top = x is 120 or 260 or 400 ? 660 : 684;
            content.Append(filledRules ? $"{x} 600 0.5 {top - 600} re f " : $"{x} 600 m {x} {top} l S ");
        }
        foreach (var (x, text) in new[] { (58, "First"), (198, "Second"), (338, "Third") })
            content.Append($"BT /F1 10 Tf {x + headingOffset} 669 Td ({text}) Tj ET ");
        foreach (int y in new[] { 605, 625, 645 })
            for (int c = 0; c < 6; c++) content.Append($"BT /F1 10 Tf {58 + c * 70} {y} Td (R{y}C{c}) Tj ET ");
        return content.ToString();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0.0)]
    [InlineData(4.0)]
    [InlineData(8.0)]
    public void HeadingsOverSeveralColumnsAreKept(double? padding)
    {
        foreach (int offset in new[] { 0, 85 })
            foreach (bool filled in new[] { false, true })
            {
                var result = Extract(Page(padding, filled, offset));
                var table = Assert.Single(result.Tables);
                Assert.Equal(["First", "", "Second", "", "Third", ""], table.Cells[0]);
                Assert.Equal(new[] { 645, 625, 605 }.Select(y => string.Join('|', Enumerable.Range(0, 6).Select(c => $"R{y}C{c}"))),
                    table.Cells.Skip(1).Select(row => string.Join('|', row)));
                var headers = table.RetainedGrid!.Cells.Where(c => c.Row == 0).Select(c => (c.Content, (int)c.Col, (int)c.ColSpan));
                Assert.Equal([("First", 0, 2), ("Second", 2, 2), ("Third", 4, 2)], headers);
            }
    }

    [Fact]
    public void AShortWordAfterABulletOfItsOwnKeepsItsPlace()
    {
        var content = new StringBuilder("0.5 w ");
        foreach (int y in new[] { 600, 640, 660 }) content.Append($"50 {y} m 450 {y} l S ");
        foreach (int x in new[] { 50, 250, 450 }) content.Append($"{x} 600 m {x} 660 l S ");
        content.Append("BT /F1 10 Tf 58 646 Td (Body) Tj ET BT /F1 10 Tf 258 646 Td (Members) Tj ET BT /F1 10 Tf 58 620 Td (Board) Tj ET ");
        content.Append("BT /F1 10 Tf 258 626 Td (\\267) Tj ET BT /F1 10 Tf 264 626 Td (IT Steering Group) Tj ET ");
        content.Append("BT /F1 10 Tf 258 610 Td (\\267) Tj ET BT /F1 10 Tf 264 610 Td (AU Llama Group) Tj ET ");

        var result = Extract(content.ToString(), OutputFormat.Markdown);
        string cell = Assert.Single(result.Tables).Cells[1][1];
        Assert.Contains("IT Steering Group", cell);
        Assert.Contains("AU Llama Group", cell);
        Assert.Equal(2, result.Content.Split("Steering").Length);
        Assert.Equal(2, result.Content.Split("Llama").Length);
    }
}
