using System.Linq;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Text;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>The order plain text shares with the structured output (xberg <c>pdf/native/hierarchy.rs</c>).</summary>
public class PdfTextFlowTests
{
    private static OxTextSpan Span(string text, float x, float y, float width, float size = 10.0f, int sequence = 0, float rotation = 0) =>
        new()
        {
            Text = text, Bbox = new OxRect(x, y, width, size), FontSize = size, Sequence = sequence, RotationDegrees = rotation,
        };

    private static List<string> Order(List<OxTextSpan> spans, float width = 612, float height = 792)
    {
        OxTextFlowOrder.Order(spans, width, height);
        return spans.ConvertAll(s => s.Text);
    }

    [Fact]
    public void ATableIsReadRowByRow()
    {
        var spans = new List<OxTextSpan>();
        for (int row = 0; row < 6; row++)
            for (int column = 0; column < 3; column++)
                spans.Add(Span($"r{row}c{column}", 60 + column * 180, 700 - row * 14, 40));
        var expected = spans.ConvertAll(s => s.Text);
        Assert.Equal(expected, Order(spans));
    }

    [Fact]
    public void TwoPagesOnOneSheetAreReadOneAfterTheOther()
    {
        var spans = new List<OxTextSpan>();
        for (int line = 0; line < 8; line++)
        {
            spans.Add(Span($"left {line}", 60, 500 - line * 14, 280));
            // Set on another leading, so no row runs across the sheet.
            spans.Add(Span($"right {line}", 450, 493.3f - line * 17.9f, 280));
        }
        Assert.Equal(
            Enumerable.Range(0, 8).Select(i => $"left {i}").Concat(Enumerable.Range(0, 8).Select(i => $"right {i}")),
            Order(spans, 792, 612));
    }

    [Fact]
    public void AStampInTheMarginIsReadAfterTheText()
    {
        var spans = new List<OxTextSpan> { Span("arXiv:1234.5678", 20, 300, 120, rotation: 90) };
        for (int line = 0; line < 4; line++) spans.Add(Span($"line {line}", 72, 400 - line * 14, 300));
        Assert.Equal("arXiv:1234.5678", Order(spans)[^1]);
    }

    [Fact]
    public void AHeaderSetOverThreeLinesIsReadColumnByColumn()
    {
        var spans = new List<OxTextSpan>
        {
            Span("Number", 100, 700, 30), Span("Share", 300, 700, 30),
            Span("Name", 40, 696, 30), Span("Total", 200, 696, 30),
            Span("of items", 100, 692, 30), Span("of sales", 300, 692, 30),
        };
        Assert.Equal(new[] { "Name", "Number", "of items", "Total", "Share", "of sales" }, Order(spans));
    }

    [Fact]
    public void TwoListingsSideBySideAreReadOneAfterTheOther()
    {
        string[] left = { "void a() {", "x = 1;", "y = 2;", "}" }, right = { "void b() {", "p = 3;", "q = 4;", "}" };
        var spans = new List<OxTextSpan>();
        for (int i = 0; i < 4; i++)
        {
            spans.Add(Span(left[i], 60, 700 - i * 12, 80));
            spans.Add(Span(right[i], 320, 700 - i * 12, 80));
        }
        Assert.Equal(left.Concat(right), Order(spans));
    }

    [Fact]
    public void ColumnsOfBulletsAreReadOneAfterTheOther()
    {
        var spans = new List<OxTextSpan>();
        for (int i = 0; i < 4; i++)
        {
            spans.Add(Span($"• left {i}", 60, 700 - i * 12, 60));
            spans.Add(Span($"• right {i}", 320, 700 - i * 12, 60));
        }
        Assert.Equal(
            Enumerable.Range(0, 4).Select(i => $"• left {i}").Concat(Enumerable.Range(0, 4).Select(i => $"• right {i}")),
            Order(spans));
    }

    [Theory]
    [InlineData("• item", true)]
    [InlineData("– – item", true)]
    [InlineData("-word", false)]
    [InlineData("• 12", false)]
    [InlineData("•", false)]
    [InlineData("", false)]
    public void BulletedItems(string line, bool expected) => Assert.Equal(expected, OxSideBySide.OpensBulletedItem(line));

    [Fact]
    public void TwoCopiesOfAFormWrittenOneAfterTheOtherKeepThatOrder()
    {
        string[] labels = { "Name", "Street", "City", "Country", "Phone", "Date", "Signature", "Amount", "Reference" };
        var written = new List<OxTextSpan>();
        foreach (float x in new[] { 40.0f, 160.0f })
            foreach (string label in labels)
                written.Add(Span(label, x, 700 - (written.Count % labels.Length) * 20, 50, sequence: written.Count));
        var rows = written.OrderByDescending(s => s.Bbox.Y).ThenBy(s => s.Bbox.X).ToList();
        Assert.Equal(labels.Concat(labels), Order(rows));
    }

    [Fact]
    public void AHeaderWrittenTwiceSplitsTheTableUnderIt()
    {
        var spans = new List<OxTextSpan>
        {
            Span("Title of the table", 200, 730, 100),
            Span("Element name", 60, 700, 70), Span("Value", 200, 700, 30),
            Span("Element name", 330, 700, 70), Span("Value", 470, 700, 30),
        };
        for (int i = 0; i < 5; i++)
        {
            spans.Add(Span($"the left entry {(char)('a' + i)}", 60, 680 - i * 14, 90));
            spans.Add(Span($"{i}.1", 200, 680 - i * 14, 20));
            spans.Add(Span($"the right entry {(char)('a' + i)}", 330, 680 - i * 14, 90));
            spans.Add(Span($"{i}.2", 470, 680 - i * 14, 20));
        }
        var order = Order(spans);
        Assert.Equal(new[] { "Title of the table", "Element name", "Value", "the left entry a", "0.1" }, order.Take(5));
        Assert.Equal(new[] { "Element name", "Value", "the right entry a", "0.2" }, order.Skip(13).Take(4));
    }

    [Fact]
    public void ADotInAnotherFontStaysBetweenItsWords()
    {
        var spans = new List<OxTextSpan>
        {
            Span("•", 161, 702, 4, size: 6), Span("Terms of the service ", 60, 700, 100), Span("Privacy", 166, 700, 40),
        };
        Assert.Equal(new[] { "Terms of the service ", "•", "Privacy" }, Order(spans));
    }

    [Fact]
    public void APageOfManyMarkedRowsIsOrderedQuickly()
    {
        var spans = new List<OxTextSpan>();
        for (int i = 0; i < 10_000; i++) spans.Add(Span(i % 2 == 0 ? "- x {" : "y;", i % 8 * 70, 790 - i / 8 * 0.6f, 20, sequence: i));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Order(spans);
        Assert.True(watch.Elapsed < System.TimeSpan.FromSeconds(30), $"{watch.Elapsed}");
    }
}
