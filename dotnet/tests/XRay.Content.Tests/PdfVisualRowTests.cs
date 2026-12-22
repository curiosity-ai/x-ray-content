using XRay.Content.Internal.Pdf;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Layout;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>The rows a page's runs are printed on (Rust <c>sort_by_visual_rows</c>).</summary>
public class PdfVisualRowTests
{
    private static OxTextSpan Span(string text, float x, float y, float size) => new()
    {
        Text = text, Bbox = new OxRect(x, y, 40, size), FontSize = size,
    };

    [Theory]
    [InlineData(0f)]
    [InlineData(1f)]
    [InlineData(2f)]
    public void RunsOfDifferentSizesShareARowWhereverItLies(float shift)
    {
        var spans = new List<OxTextSpan>
        {
            Span("date", 518, 762.6f + shift, 9.6f), Span("number", 268, 760f + shift, 12.7f), Span("title", 111, 735f + shift, 9.6f),
        };
        OxSpanCompare.SortSpansByVisualRows(spans);
        Assert.Equal(new[] { "number", "date", "title" }, spans.Select(s => s.Text));
    }

    [Fact]
    public void LinesOfSmallPrintStayApart()
    {
        var spans = new List<OxTextSpan> { Span("second", 10, 97.5f, 2.5f), Span("first", 50, 100, 2.5f) };
        OxSpanCompare.SortSpansByVisualRows(spans);
        Assert.Equal(new[] { "first", "second" }, spans.Select(s => s.Text));
    }
}
