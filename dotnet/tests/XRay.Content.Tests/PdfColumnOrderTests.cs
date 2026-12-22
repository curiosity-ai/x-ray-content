using XRay.Content.Internal.Pdf;
using XRay.Content.Internal.PdfOxide.Text;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Text;
using XRay.Content.Internal.PdfOxide.Layout;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>The order in which the structure path reads the columns and bands of a page.</summary>
public sealed class PdfColumnOrderTests
{
    private int _sequence;

    private OxTextSpan Span(string text, float x, float y, float width, float size = 10f) => new()
    {
        Text = text, Bbox = new OxRect(x, y, width, size), FontSize = size, Sequence = _sequence++,
    };

    private static string[] Read(List<OxTextSpan> spans, float width = 612f, float height = 792f) =>
        PdfOxideSegments.FromPage(spans, width, height).Select(s => s.Text).ToArray();

    [Fact]
    public void ThreeProseColumnsKeepTheOrderOfTheStream()
    {
        var spans = new List<OxTextSpan>();
        for (int column = 0; column < 3; column++)
            for (int line = 0; line < 8; line++)
                spans.Add(Span($"column {column} has running words in line {line}", 40 + column * 180, 700 - line * 12, 165));
        var expected = spans.Select(s => s.Text).ToArray();
        Assert.Equal(expected, Read(spans));
    }

    [Fact]
    public void NotesWrittenAheadOfTheirColumnAreReadAfterIt()
    {
        var spans = new List<OxTextSpan>();
        for (int line = 0; line < 3; line++)
            spans.Add(Span($"note words of small type {line}", 40, 100 - line * 8, 165, 7));
        for (int column = 0; column < 3; column++)
            for (int line = 0; line < 8; line++)
                spans.Add(Span($"column {column} has running words in line {line}", 40 + column * 180, 700 - line * 12, 165));
        var read = Read(spans);
        Assert.Equal("column 0 has running words in line 0", read[0]);
        Assert.Equal("note words of small type 0", read[8]);
        Assert.Equal("column 1 has running words in line 0", read[11]);
    }

    [Fact]
    public void ACellStackedHeaderIsReadCellByCell()
    {
        var spans = new List<OxTextSpan>
        {
            Span("UW Tier", 40, 700, 40), Span("Minimum", 120, 706, 40), Span("Limit", 200, 700, 30),
            Span("Vehicle", 120, 693, 40), Span("Group", 40, 687, 40), Span("Type", 200, 687, 30), Span("Miles", 120, 680, 40),
            Span("Amount", 280, 706, 40), Span("Paid", 280, 693, 40), Span("Out", 280, 680, 40),
        };
        Assert.Equal(
            ["UW Tier", "Group", "Minimum", "Vehicle", "Miles", "Limit", "Type", "Amount", "Paid", "Out"],
            Read(spans));
    }

    [Fact]
    public void TwoListingsSideBySideAreReadOneAfterTheOther()
    {
        string[] java = ["class Point {", "int x;", "int y;", "}"];
        string[] cpp = ["struct Point {", "double x;", "double y;", "};"];
        var spans = new List<OxTextSpan>();
        for (int line = 0; line < 4; line++)
        {
            spans.Add(Span(java[line], 60, 600 - line * 14, 90));
            spans.Add(Span(cpp[line], 320, 600 - line * 14, 90));
        }
        Assert.Equal(java.Concat(cpp), Read(spans));
    }

    [Fact]
    public void BulletListsSideBySideAreReadColumnByColumn()
    {
        var spans = new List<OxTextSpan>();
        for (int line = 0; line < 4; line++)
            for (int column = 0; column < 3; column++)
                spans.Add(Span($"\u2022 item {column}{line}", 60 + column * 170, 600 - line * 14, 60));
        Assert.Equal(
            Enumerable.Range(0, 12).Select(i => $"\u2022 item {i / 4}{i % 4}"),
            Read(spans));
    }

    [Theory]
    [InlineData("\u2022 word", true)]
    [InlineData("\u2013 \u2013 word", true)]
    [InlineData("-word", false)]
    [InlineData("\u2022 12", false)]
    [InlineData("", false)]
    public void ABulletedItemIsAMarkerAndAWord(string line, bool expected) =>
        Assert.Equal(expected, OxSideBySide.OpensBulletedItem(line));

    [Fact]
    public void ColumnsSetWordByWordOnASlightlyUnevenLineAreReadDown()
    {
        // Every word is a run of its own and stands up to three points off its line.
        var spans = new List<OxTextSpan>();
        string[] words = ["several", "words", "standing", "here"];
        for (int line = 0; line < 8; line++)
            for (int side = 0; side < 2; side++)
                for (int word = 0; word < words.Length; word++)
                    spans.Add(Span($"{words[word]}{side}{line}", 60 + side * 260 + word * 52, 700 - line * 14 - word % 2 * 3, 50));
        var read = Read(spans);
        Assert.True(Array.FindLastIndex(read, s => s[^2] == '0') < Array.FindIndex(read, s => s[^2] == '1'));
    }

    [Fact]
    public void EqualValuesInTwoRowsOfATurnedTableAreBothKept()
    {
        // Lines of text turned by 90 degrees stack along the page's x axis, nine points apart here.
        var first = Span("-71.680", 310, 666, 30);
        var second = Span("-71.680", 319, 666, 30);
        first.RotationDegrees = second.RotationDegrees = 90;
        Assert.Equal(2, Read([first, second]).Length);
    }

    [Fact]
    public void AnIdentifierUpTheMarginIsReadAfterTheText()
    {
        var stamp = Span("arXiv:2001.09113v1", 20, 200, 300);
        stamp.RotationDegrees = 90;
        var spans = new List<OxTextSpan> { stamp };
        for (int line = 0; line < 6; line++) spans.Add(Span($"a line of upright text {line}", 72, 700 - line * 12, 300));
        Assert.Equal("arXiv:2001.09113v1", Read(spans)[^1]);
    }
}
