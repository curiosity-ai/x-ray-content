using XRay.Content.Internal.Pdf;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>
/// Headings judged by the paragraph beside them. The cases are those of
/// <c>xberg/src/pdf/structure/classify.rs</c> (change logs) and
/// <c>pipeline/section_sign_label_tests.rs</c> (section labels in a table without rules).
/// </summary>
public class PdfHeadingNeighbourTests
{
    private static SegmentData Seg(string text, float x, float y, float width, float size) => new()
    {
        Text = text, X = x, Y = y, BaselineY = y, Width = width, Height = size, FontSize = size,
    };

    // ── change logs ─────────────────────────────────────────────────────────────

    private static PdfParagraph Para(
        float size, string text, bool bold = false, byte? level = null, (float, float, float, float)? box = null) => new()
    {
        Text = text, DominantFontSize = size, IsBold = bold, HeadingLevel = level, BlockBbox = box, WordCount = text.Split(' ').Length,
        Lines = { new PdfLine { Segments = { Seg(text, 50f, 700f, 100f, size) }, BaselineY = 700f, DominantFontSize = size } },
    };

    private static byte?[] Levels(params PdfParagraph[] page)
    {
        var pages = new List<List<PdfParagraph>> { page.ToList() };
        PdfStructure.RefineHeadingHierarchy(pages);
        return pages[0].Select(p => p.HeadingLevel).ToArray();
    }

    private static PdfParagraph Body(string text) => Para(12f, text);

    [Fact]
    public void AVersionUnderTheChangeLogTitleIsOneLevelBelowIt() =>
        Assert.Equal(new byte?[] { 1, 2, 3, null }, Levels(
            Para(24f, "Project Guide", level: 1),
            Para(16f, "Recent Change Log", level: 2, box: (50f, 700f, 210f, 718f)),
            Para(12f, "v0.9.1", bold: true, box: (50.5f, 680f, 105f, 692f)),
            Para(12f, "Maintenance details follow.", bold: true)));

    [Theory]
    [InlineData(50f, 600f, 612f)]
    [InlineData(90f, 680f, 692f)]
    public void ADistantOrShiftedVersionIsNoHeading(float left, float bottom, float top) =>
        Assert.Equal(new byte?[] { 1, 2, null }, Levels(
            Para(24f, "Project Guide", level: 1),
            Para(16f, "Recent Change Log", level: 2, box: (50f, 700f, 210f, 718f)),
            Para(12f, "1.2.3", bold: true, box: (left, bottom, left + 50f, top))));

    [Fact]
    public void ATitleRunTogetherWithItsVersionIsCutInTwo()
    {
        var page = new List<PdfParagraph>
        {
            Para(24f, "Project Guide", level: 1), Para(16f, "Recent Change Log v0.9.1", bold: true, box: (50f, 664f, 210f, 696f)),
        };
        PdfStructure.RefineHeadingHierarchy(new List<List<PdfParagraph>> { page });
        Assert.Equal(new[] { "Project Guide", "Recent Change Log", "v0.9.1" }, page.Select(p => p.Text));
        Assert.Equal(new byte?[] { 1, 2, 3 }, page.Select(p => p.HeadingLevel));
        Assert.Equal((50f, 680f, 210f, 696f), page[1].BlockBbox);
        Assert.Equal((50f, 664f, 210f, 680f), page[2].BlockBbox);
    }

    [Fact]
    public void TheCutMakesNoTitleOfItsOwn() =>
        Assert.Equal(new byte?[] { 2, 3, null, null, null, null }, Levels(
            Para(16f, "Recent Change Log v0.9.1", bold: true, box: (50f, 664f, 210f, 696f)),
            Body("First body paragraph."), Body("Second body paragraph."), Body("Third body paragraph."), Body("Fourth body paragraph.")));

    [Fact]
    public void TheTitleAloneCanBeTheTitleOfTheDocument() =>
        Assert.Equal(new byte?[] { 1, null, null, null, null }, Levels(
            Para(18f, "Recent Change Log"),
            Body("First body paragraph."), Body("Second body paragraph."), Body("Third body paragraph."), Body("Fourth body paragraph.")));

    [Theory]
    [InlineData("Recent Change Log v0.9.1", 696f, false)]
    [InlineData("Recent Change Log v0.9.1", 712f, true)]
    [InlineData("Recent Change Log of 0.9.1", 712f, false)]
    [InlineData("Recent Change Log 1.2.3.4", 712f, false)]
    [InlineData("Recent Change Log 12", 712f, false)]
    [InlineData("Recent Change Log\n1.2", 696f, true)]
    public void OnlyAVersionOnALineOfItsOwnIsCut(string text, float top, bool cut)
    {
        var page = new List<PdfParagraph> { Para(16f, text, bold: true, box: (50f, 680f, 310f, top)) };
        PdfStructure.SplitCombinedChangelogHeadings(page);
        Assert.Equal(cut ? 2 : 1, page.Count);
    }

    // ── section labels ──────────────────────────────────────────────────────────

    /// <summary>A paragraph whose lines stand at (x, width, baseline).</summary>
    private static PdfParagraph Placed(string text, params (float X, float Width, float Baseline)[] lines) => new()
    {
        DominantFontSize = 11f,
        Lines = lines.Select(l => new PdfLine
        {
            Segments = { Seg(text, l.X, l.Baseline, l.Width, 11f) }, BaselineY = l.Baseline, DominantFontSize = 11f,
        }).ToList(),
    };

    private static IEnumerable<PdfParagraph> Row(float baseline, params (float X, string Text)[] cells) =>
        cells.Select(c => Placed(c.Text, (c.X, 30f, baseline)));

    private static PdfParagraph Label(string text, float x, float baseline)
    {
        var label = Placed(text, (x, 30f, baseline));
        label.HeadingLevel = 2;
        return label;
    }

    private static bool StaysHeading(float x, params IEnumerable<PdfParagraph>[] others)
    {
        var page = others.SelectMany(o => o).Prepend(Label("\u00a7 12", x, 498f)).ToList();
        PdfStructure.DemoteSectionLabelCells(page);
        return page[0].HeadingLevel == 2;
    }

    private static IEnumerable<PdfParagraph> Neighbours => Row(498f, (72f, "A"), (330f, "Filed"));

    [Theory]
    [InlineData(200f, 72f, false)]
    [InlineData(201f, 71f, false)]
    [InlineData(202f, 72f, true)]
    [InlineData(201.5f, 72f, true)]
    [InlineData(200f, 74f, true)]
    public void ACellNeedsARowThatLinesUpWithItAndANeighbour(float label, float neighbour, bool heading) =>
        Assert.Equal(heading, StaysHeading(200f, Neighbours, Row(520f, (label, "Section"), (neighbour, "Item"))));

    [Fact]
    public void WithoutARowInItsColumnTheLabelStaysAHeading()
    {
        Assert.True(StaysHeading(200f, Neighbours));
        Assert.True(StaysHeading(200f, Neighbours, Row(520f, (200f, "Section"))));
        Assert.True(StaysHeading(200f, Neighbours, Row(520f, (72f, "Item"), (330f, "Note"))));
    }

    [Theory]
    [InlineData(520f, 542f)]
    [InlineData(476f, 454f)]
    public void OnlyTheNearestRowOfTheColumnConfirmsACell(float near, float far)
    {
        var aligned = Row(far, (200f, "Section"), (72f, "Item")).ToArray();
        Assert.False(StaysHeading(200f, Neighbours, aligned));
        Assert.True(StaysHeading(200f, Neighbours, aligned, Row(near, (199.5f, "Title"))));
    }

    [Fact]
    public void AParagraphCountsOnceAndOnlyWithinTheBaselineTolerance()
    {
        var header = Row(520f, (72f, "Item"), (200f, "Section"), (330f, "Note")).ToArray();
        Assert.False(StaysHeading(200f, header, Row(497.5f, (72f, "A")), Row(498.5f, (330f, "Filed"))));
        Assert.True(StaysHeading(200f, header, Row(497f, (72f, "A")), Row(498.5f, (330f, "Filed"))));
        Assert.True(StaysHeading(200f, header, new[] { Placed("A Filed", (72f, 10f, 498f), (330f, 30f, 498f)) }));
    }

    [Fact]
    public void BesideColumnsOfTextTheLabelStaysAHeading()
    {
        static PdfParagraph Column(float x) =>
            Placed("text", (x, 100f, 512f), (x, 100f, 498f), (x, 100f, 484f), (x, 100f, 470f));
        var below = Row(440f, (200f, "Item"), (72f, "Left"), (330f, "Right")).ToArray();
        Assert.True(StaysHeading(200f, new[] { Column(72f), Column(330f) }, below));
        // The cells of two rows joined in one paragraph lie apart, and still stand as rows.
        Assert.False(StaysHeading(200f, new[] { Placed("Filed B", (330f, 30f, 498f), (72f, 10f, 440f)), Column(400f) }, below));
    }

    [Fact]
    public void LabelsOnOneBaselineReadTheRowsOfTheirOwnColumn()
    {
        var page = new List<PdfParagraph> { Label("\u00a7 1", 100f, 500f), Label("\u00a7 2", 300f, 500f) };
        page.AddRange(Row(500f, (200f, "Section"), (400f, "Filed")));
        page.AddRange(Row(520f, (100f, "Item"), (200f, "Section")));
        page.AddRange(Row(540f, (300f, "Item"), (350f, "Section")));
        PdfStructure.DemoteSectionLabelCells(page);
        Assert.Equal(new byte?[] { null, 2 }, page.Take(2).Select(p => p.HeadingLevel));
    }

    [Fact]
    public void ManyLabelsOnOneBaselineOfTextColumnsAreReadInBoundedTime()
    {
        static PdfParagraph Column(string text, float x) => Placed(text, (x, 30f, 498f), (x, 30f, 484f));
        var page = new List<PdfParagraph>();
        for (int i = 0; i < 4_000; i++)
        {
            page.Add(Column("\u00a7 12", -40f * (i + 1)));
            page[^1].HeadingLevel = 2;
        }
        for (int i = 0; i < 40_000; i++) page.Add(Column("text of a column", 40f * i));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        PdfStructure.DemoteSectionLabelCells(page);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5));
        Assert.All(page.Take(4_000), label => Assert.Equal((byte?)2, label.HeadingLevel));
    }
}
