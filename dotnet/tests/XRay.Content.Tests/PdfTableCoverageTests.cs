using XRay.Content.Internal.Pdf;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>What a table takes out of a PDF page's text, and where the text goes on.</summary>
public sealed class PdfTableCoverageTests
{
    private static SegmentData Seg(string text, float x, float y, float width, float size = 10f) => new()
    {
        Text = text, X = x, Y = y, BaselineY = y, Width = width, Height = size, FontSize = size,
    };

    private static Table Grid(BoundingBox box, params string[][] rows) => new()
    {
        Cells = rows.Select(r => r.ToList()).ToList(), PageNumber = 1, BoundingBox = box,
        Markdown = string.Join("\n", rows.Select(r => "| " + string.Join(" | ", r) + " |")),
    };

    private static BoundingBox Box(double left, double bottom, double right, double top) =>
        new() { X0 = left, Y0 = bottom, X1 = right, Y1 = top };

    private static string[] Uncarried(Table table, params SegmentData[] page) =>
        PdfTableCoverage.Uncarried(page.ToList(), PdfTableCoverage.Of([table])).Select(s => s.Text).ToArray();

    [Fact]
    public void ARunInsideTheBoxThatNoCellHoldsStaysInTheText()
    {
        var table = Grid(Box(70, 600, 300, 720), ["Station", "Depth"], ["North", "12.5"]);
        Assert.Equal(new[] { "Measured in spring by two people" }, Uncarried(table,
            Seg("Station", 72, 700, 40), Seg("Depth", 200, 700, 30), Seg("North", 72, 680, 30), Seg("12.5", 200, 680, 20),
            Seg("Measured in spring by two people", 72, 660, 180)));
    }

    [Fact]
    public void ARunAcrossTheCellsOfARowIsCarried()
    {
        var table = Grid(Box(70, 600, 300, 720), ["North shore", "12.5", "40"], ["South shore", "13", "41"]);
        Assert.Empty(Uncarried(table, Seg("North shore 12.5 40", 72, 700, 150), Seg("South shore 13 41", 72, 680, 150)));
    }

    [Fact]
    public void ARunMostlyOutsideTheBoxStaysInTheText()
    {
        var table = Grid(Box(70, 600, 300, 720), ["North shore", "12.5"]);
        Assert.Equal(new[] { "North shore" }, Uncarried(table, Seg("North shore", 72, 717, 60)));
    }

    [Fact]
    public void ANumberIsNotCarriedByOneWithADecimalPoint()
    {
        var table = Grid(Box(70, 600, 300, 720), ["Depth", "4.5"], ["Width", "9"]);
        Assert.Equal(new[] { "45" }, Uncarried(table, Seg("45", 150, 660, 12)));
    }

    [Fact]
    public void ANumberDrawnInThreePiecesIsCarriedWhole()
    {
        var table = Grid(Box(70, 600, 300, 720), ["Depth", "14.25"], ["Width", "9"]);
        Assert.Empty(Uncarried(table, Seg("14", 150, 660, 10), Seg(".", 160, 660, 3), Seg("25", 163, 660, 10)));
    }

    [Fact]
    public void AWordDrawnInTwoTouchingPiecesIsCarriedWhole()
    {
        var table = Grid(Box(70, 600, 300, 720), ["Efficiency", "9"]);
        Assert.Empty(Uncarried(table, Seg("Effi", 80, 660, 18), Seg("ciency", 98, 660, 30)));
    }

    [Theory]
    [InlineData("Total of 1,250.75 units", "total,of,1,250.75,units")]
    [InlineData("Coffee (b), 12,5", "coffee,b,12,5")]
    public void TokensKeepNumbersWhole(string text, string expected) =>
        Assert.Equal(expected, string.Join(",", PdfTableCoverage.Tokens.Split(text)));

    private static InternalDocument Build(params SegmentData[] page) =>
        PdfStructure.Build(new List<List<SegmentData>> { page.ToList() })!;

    [Fact]
    public void ATableGoesBetweenTheParagraphsAroundIt()
    {
        var table = Grid(Box(70, 560, 300, 640), ["North", "12.5"], ["South", "13.5"]);
        var page = new List<SegmentData>
        {
            Seg("The first survey covered both shores of the lake.", 72, 700, 300),
            Seg("North", 72, 620, 30), Seg("12.5", 200, 620, 20), Seg("South", 72, 580, 30), Seg("13.5", 200, 580, 20),
            Seg("The second survey was made in the autumn of that year.", 72, 500, 300),
        };
        var document = PdfStructure.Build(new List<List<SegmentData>> { page }, ruledTables: new() { table })!;
        Assert.Equal(new[] { ElementKindTag.Paragraph, ElementKindTag.Table, ElementKindTag.Paragraph },
            document.Elements.Select(e => e.Kind.Tag));
    }

    [Fact]
    public void TheWrappedRestOfAListItemStaysInTheItem()
    {
        var document = Build(
            Seg("\u2022 The gauge is read every morning before the", 72, 700, 250),
            Seg("boats leave the harbour for the day", 82, 686, 200),
            Seg("\u2022 The log is signed by the keeper", 72, 672, 200));
        Assert.Equal(new[] { "The gauge is read every morning before the boats leave the harbour for the day",
                "The log is signed by the keeper" },
            document.Elements.Where(e => e.Kind.Tag == ElementKindTag.ListItem).Select(e => e.Text));
    }
}
