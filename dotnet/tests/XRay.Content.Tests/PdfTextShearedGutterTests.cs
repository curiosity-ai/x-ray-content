using System.Collections.Generic;
using System.Linq;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Text;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>The gutter of a page that holds slanted text (xberg <c>pdf/native/text/sheared_gutter_tests.rs</c>).</summary>
public class PdfTextShearedGutterTests
{
    private const int Rows = 12;
    private const string Prose =
        "the committee reviewed the annual report and approved the budget for the coming fiscal year after a long review of the audit findings ";

    private static OxTextSpan Span(string text, float x, int row, float width) => new()
    {
        Text = text, FontSize = 10f, Bbox = new OxRect(x, 700f - row * 14f, width, 10f),
    };

    private static string Words(float width) =>
        string.Concat(Enumerable.Repeat(Prose, 2)).Substring(0, (int)(width / 3f)).Trim();

    private static List<OxTextSpan> Columns(string? left = null)
    {
        var spans = new List<OxTextSpan>();
        for (int row = 0; row < Rows; row++)
        {
            float end = row % 2 == 0 ? 285f : 295f, start = row % 2 == 0 ? 305f : 313f;
            float from = left is null ? 60f : 270f;
            if (left is not null) end = 292f;
            spans.Add(Span(left ?? Words(end - from), from, row, end - from));
            spans.Add(Span(Words(550f - start), start, row, 550f - start));
        }
        spans[0].Sheared = true;
        return spans;
    }

    private static float Recover(List<OxTextSpan> spans, float split = 420f, float pageWidth = 612f) =>
        OxDenseColumns.RecoverSplitInsideAColumn(
            spans, OxDenseColumns.GroupIntoLines(spans, OxDenseColumns.SortedTopToBottom(spans)), pageWidth, split);

    [Fact]
    public void ASplitInsideAColumnMovesToTheSharedGap()
    {
        Assert.InRange(Recover(Columns()), 295f, 305f);

        var crossedOnce = Columns();
        crossedOnce.Add(Span("a heading set across the gutter of the page", 200f, Rows, 200f));
        Assert.InRange(Recover(crossedOnce), 295f, 305f);
    }

    [Fact]
    public void ASplitIsKeptWithoutEvidenceForAnother()
    {
        var upright = Columns();
        upright[0].Sheared = false;
        Assert.Equal(420f, Recover(upright));
        Assert.Equal(560f, Recover(Columns(), 560f));
        Assert.Equal(420f, Recover(Columns("12.5")));

        var crossedTwice = Columns();
        crossedTwice.Add(Span("a heading set across the gutter of the page", 200f, Rows, 200f));
        crossedTwice.Add(Span("a heading set across the gutter of the page", 200f, Rows + 1, 200f));
        Assert.Equal(420f, Recover(crossedTwice));
        Assert.Equal(420f, Recover(Columns(), pageWidth: 40_000f));
    }
}
