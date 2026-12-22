using System.Collections.Generic;
using System.Linq;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Layout;
using XRay.Content.Internal.PdfOxide.Text;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>Two-column pages read column by column, and the pages that only look like them.</summary>
public sealed class PdfTextColumnTests
{
    private const float PageWidth = 612f;
    private const string LeftLine = "left column prose with quite enough words";
    private const string RightLine = "right column prose with quite enough words";

    private static OxTextSpan Span(string text, float x, float y, float width, float size = 10f) =>
        new() { Text = text, FontSize = size, Bbox = new OxRect(x, y, width, size) };

    private static List<OxTextSpan> Columns(int rows, float top, float rightX = 320f, float rightDrop = 0f)
    {
        var spans = new List<OxTextSpan>();
        for (int row = 0; row < rows; row++)
        {
            spans.Add(Span($"{LeftLine} {row}", 60f, top - row * 12f, 230f));
            spans.Add(Span($"{RightLine} {row}", rightX, top - row * 12f - rightDrop, 230f));
        }
        return spans;
    }

    private static List<string> Reordered(List<OxTextSpan> spans)
    {
        Assert.True(OxPageAssembler.ReorderDenseTwoColumnPage(spans, PageWidth));
        return spans.Select(span => span.Text).ToList();
    }

    [Fact]
    public void ALineClosingBothColumnsStaysAfterThem()
    {
        var spans = Columns(8, 700f);
        spans.Add(Span("a note under both", 60f, 560f, 100f));

        Assert.Equal("a note under both", Reordered(spans)[^1]);
    }

    [Fact]
    public void TwoArticlesOnAPageAreReadOneAfterTheOther()
    {
        var first = Columns(8, 700f);
        var second = Columns(8, 500f);
        foreach (var span in second) span.Text = "second " + span.Text;
        first.AddRange(second);

        var texts = Reordered(first);

        Assert.All(texts.Take(16), text => Assert.DoesNotContain("second", text));
        Assert.StartsWith("second left", texts[16]);
        Assert.StartsWith("second right", texts[^1]);
    }

    /// <summary>No line of one column is level with a line of the other.</summary>
    [Fact]
    public void ColumnsThatShareNoLineAreFoundByTheEmptyStripBetweenThem()
    {
        var texts = Reordered(Columns(10, 700f, rightX: 303f, rightDrop: 6f));

        Assert.All(texts.Take(10), text => Assert.StartsWith("left", text));
    }

    [Fact]
    public void AWideMarginIsNotAGutter()
    {
        var spans = new List<OxTextSpan>();
        for (int row = 0; row < 10; row++)
        {
            spans.Add(Span($"{LeftLine} {row}", 60f, 700f - row * 12f, 200f));
            spans.Add(Span("far", 560f, 700f - row * 12f, 20f));
        }

        Assert.False(OxPageAssembler.ReorderDenseTwoColumnPage(spans, PageWidth));
    }

    [Fact]
    public void RowsOfNumbersAreNotTornApart()
    {
        var spans = new List<OxTextSpan>();
        for (int row = 0; row < 10; row++)
        {
            spans.Add(Span($"{row}1,234.5 67.8 99 {row}0 12 13 14", 60f, 700f - row * 12f, 230f));
            spans.Add(Span($"{row}5,678.9 12.3 45 {row}1 15 16 17", 320f, 700f - row * 12f, 230f));
        }

        Assert.False(OxPageAssembler.ReorderDenseTwoColumnPage(spans, PageWidth));
    }

    [Fact]
    public void AMarginNoteIsReadBeforeTheParagraphItStandsBeside()
    {
        var spans = new List<OxTextSpan>();
        for (int row = 0; row < 12; row++)
        {
            spans.Add(Span($"{LeftLine} {row}", 110f, 700f - row * 12f, 200f));
            spans.Add(Span($"{RightLine} {row}", 340f, 700f - row * 12f, 200f));
        }
        spans.Add(Span("a margin", 60f, 675f, 35f, 7f));
        spans.Add(Span("note here", 60f, 667f, 35f, 7f));

        var texts = Reordered(spans);

        Assert.Equal(new[] { "a margin", "note here" }, texts.Take(2));
    }
}
