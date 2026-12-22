using Xunit;
using XRay.Content.Internal.Pdf;
using XRay.Content.Types;

namespace XRay.Content.Tests;

/// <summary>Which words of a page become a table (`pdf/native/table.rs`, `table_core.rs`, `table_reconstruct.rs`).</summary>
public class PdfTableRegionsTests
{
    private static SegmentData Word(string text, float x, float y, float width = 0) => new()
    {
        Text = text, X = x, Y = y, Width = width > 0 ? width : text.Length * 5f, Height = 10, FontSize = 10, BaselineY = y,
    };

    private static List<SegmentData> Rows(float top, float pitch, float[] x, params string[][] rows)
    {
        var segments = new List<SegmentData>();
        for (int r = 0; r < rows.Length; r++)
            for (int c = 0; c < rows[r].Length; c++)
                if (rows[r][c].Length > 0) segments.Add(Word(rows[r][c], x[c], top - r * pitch));
        return segments;
    }

    private static List<Table> Tables(List<SegmentData> page, params PdfPath[] paths) =>
        PdfTableReconstruct.ExtractHeuristicTables(
            new List<List<SegmentData>> { page }, allowSingleColumn: false, pagePaths: new List<List<PdfPath>> { paths.ToList() });

    private static PdfPath Rule(float x0, float x1, float y)
    {
        var ops = new List<PathOp> { PathOp.MoveTo(x0, y), PathOp.LineTo(x1, y) };
        return new PdfPath { Operations = ops, Bbox = PdfPath.ComputeBbox(ops), Stroked = true, StrokeWidth = 1 };
    }

    private static readonly float[] ThreeColumns = { 60, 200, 300 };

    [Fact]
    public void RowsSpacedWiderThanTheGapSplitStayOneTable()
    {
        // 24 pt is beyond 1.8 text heights, but the rows are evenly pitched and have the same edges.
        var page = Rows(700, 24, new float[] { 60, 160, 260, 360 },
            Enumerable.Range(0, 7).Select(r => Enumerable.Range(1, 4).Select(c => $"{r + 1}{c}.5").ToArray()).ToArray());
        var table = Assert.Single(Tables(page, Rule(55, 400, 715), Rule(55, 400, 550)));
        Assert.Equal(28, table.Cells.Sum(row => row.Count(cell => cell.Length > 0)));
    }

    [Fact]
    public void LabelsAboveARuleHeadTheTableBelowIt()
    {
        var page = Rows(700, 14, ThreeColumns,
            new[] { "Alpha", "10", "20" }, new[] { "Beta", "30", "40" }, new[] { "Gamma", "50", "60" }, new[] { "Delta", "70", "80" });
        page.AddRange(Rows(726, 14, ThreeColumns, new[] { "Region", "First", "Second" }));
        Assert.Equal(new[] { "Region", "First", "Second" }, Assert.Single(Tables(page, Rule(60, 330, 720))).Cells[0]);
        Assert.DoesNotContain(Tables(page), t => t.Cells[0].Contains("Region"));
    }

    [Fact]
    public void TwoLinesOfWordsWithoutAnySignOfColumnsAreNotATable()
    {
        var page = new List<SegmentData>
        {
            Word("Signed in the city", 60, 700), Word("Witness", 300, 700),
            Word("by the parties", 60, 686), Word("of the first part named above", 60, 672),
        };
        Assert.Empty(Tables(page));
    }

    [Fact]
    public void AxisLabelsOfAChartAreNotATable()
    {
        var page = new List<SegmentData>();
        for (int i = 0; i < 6; i++) page.Add(Word((50 - 10 * i).ToString(), 60, 700 - 14 * i));
        page.Add(Word("0 10 20 30 40 50", 120, 616, 150));
        page.Add(Word("0 10 20 30 40 50", 320, 616, 150));
        Assert.Empty(Tables(page));
    }

    [Fact]
    public void ALeadingRowWithoutLabelsIsNotAHeader()
    {
        var page = Rows(700, 14, new float[] { 60, 160, 260, 360 },
            Enumerable.Range(0, 7).Select(r => Enumerable.Range(1, 4).Select(c => $"{r + 1}{c}.5").ToArray()).ToArray());
        var table = Assert.Single(Tables(page, Rule(55, 400, 715), Rule(55, 400, 610)));
        Assert.Equal("11.5", table.Cells.SelectMany(r => r).First(c => c.Length > 0));
    }

    [Fact]
    public void NumbersInFixedWidthFieldsAreOneCellEach()
    {
        Assert.True(PdfTableReconstruct.LooksLikeFortranNumber("-0.123D+02"));
        Assert.False(PdfTableReconstruct.LooksLikeFortranNumber("0.5E"));
        Assert.False(PdfTableReconstruct.LooksLikeFortranNumber("12a"));

        var line = Word("  0.1234567D+01 -0.1234567D+02", 60, 700, 180);
        line.IsMonospace = true;
        Assert.Equal(new[] { "0.1234567D+01", "-0.1234567D+02" },
            PdfTableReconstruct.SegmentsToWords(new List<SegmentData> { line }, 792).Select(w => w.Text));
        // The first two fields touch.
        line.Text = "-0.12345678D+001-0.12345678D+002  0.1234567D+03";
        Assert.Equal(3, PdfTableReconstruct.SegmentsToWords(new List<SegmentData> { line }, 792).Count);
    }

    [Fact]
    public void ATableOnATurnedPageKeepsItsColumnsAndItsPlace()
    {
        var upright = Rows(300, 14, ThreeColumns,
            new[] { "Region", "First", "Second" }, new[] { "Alpha", "10", "20" }, new[] { "Beta", "30", "40" },
            new[] { "Gamma", "50", "60" }, new[] { "Delta", "70", "80" });
        // A quarter turn puts the reading axis along the page's y axis.
        var turned = upright.ConvertAll(s => new SegmentData
        {
            Text = s.Text, X = 600 - s.Y, Y = s.X, Width = s.Width, Height = s.Height, FontSize = 10,
            BaselineY = s.X, RotationDegrees = 90,
        });
        var table = Assert.Single(Tables(turned));
        Assert.Equal(new[] { "Region", "First", "Second" }, table.Cells[0]);
        var box = table.BoundingBox!;
        Assert.InRange(box.Y0, 55, 65);
        Assert.InRange(box.Y1, 325, 335);
    }

    [Fact]
    public void WrappedDescriptionsJoinTheRowWithTheFigures()
    {
        var grid = new List<List<string>>
        {
            new() { "Bonds", "", "" },
            new() { "City of Example", "", "" }, new() { "5.0% due 2030", "100", "101" },
            new() { "State of Example", "", "" }, new() { "4.0% due 2031", "200", "202" },
            new() { "County of Example", "", "" }, new() { "3.0% due 2032", "300", "303" },
        };
        var geometry = new List<(uint, uint)>
        {
            (60, 100), (60, 130), (70, 142), (60, 154), (70, 166), (60, 178), (70, 190),
        };
        var rows = PdfTableReconstruct.CollapseWrappedFinancialRecords(grid, geometry, 5)!;
        Assert.Equal(4, rows.Count);
        Assert.Equal(new[] { "City of Example 5.0% due 2030", "100", "101" }, rows[1]);
    }

    [Fact]
    public void ACentredTitleIsLeftOutOfTheTableUnderIt()
    {
        var page = Rows(700, 14, new float[] { 60, 160, 260, 360 },
            new[] { "Region", "Spring", "Summer", "Winter" }, new[] { "Alpha Province", "10.5", "20.5", "30.5" },
            new[] { "Beta", "11.5", "21.5", "31.5" }, new[] { "Gamma and Islands", "12.5", "22.5", "32.5" },
            new[] { "Delta", "13.5", "23.5", "33.5" }, new[] { "Omega", "14.5", "24.5", "34.5" });
        page.Add(Word("Quarterly shipments of manufactured goods by region of origin and destination", 45, 718, 360));
        var table = Assert.Single(Tables(page));
        Assert.Equal(new[] { "Region", "Spring", "Summer", "Winter" }, table.Cells[0]);
        Assert.True(table.BoundingBox!.Y1 < 718);
    }

    [Fact]
    public void ShortNamesWithValuesAreATable()
    {
        Assert.True(PdfTableReconstruct.HasDefinitionShape(new List<List<string>>
        {
            new() { "Name", "Value" }, new() { "alpha", "10" }, new() { "beta", "on" }, new() { "gamma", "*" },
        }));
        // A sentence in the value column is not a value.
        Assert.False(PdfTableReconstruct.HasDefinitionShape(new List<List<string>>
        {
            new() { "Name", "Value" }, new() { "alpha", "10" }, new() { "beta", "this runs on" }, new() { "gamma", "3" },
        }));
    }

    [Fact]
    public void RuledBandsOnTheSameColumnsAreOneTable()
    {
        float[] x = { 60, 160, 260, 360 };
        string[][] Band(int from) => Enumerable.Range(from, 3)
            .Select(r => new[] { r == from ? $"Group{from}" : "", $"{r}1.5", $"{r}2.5", $"{r}3.5" }).ToArray();
        var page = Rows(700, 14, x, new[] { new[] { "Name", "First", "Second", "Third" } }.Concat(Band(1)).ToArray());
        page.AddRange(Rows(616, 14, x, Band(4)));
        page.AddRange(Rows(616 - 42, 14, x, Band(7)[0]));
        var table = Assert.Single(Tables(page, Rule(55, 400, 698), Rule(55, 400, 600)));
        Assert.Equal(new[] { "Name", "First", "Second", "Third" }, table.Cells[0]);
        Assert.Equal(table.Cells[0], table.Columns);
        Assert.Equal(8, table.Cells.Count);
        Assert.Contains(table.RetainedGrid!.Cells, cell => cell.Content == "Group1" && cell.RowSpan == 3);
    }

    [Fact]
    public void TitledTablesBelowEachOtherAreSeparate()
    {
        float[] x = { 60, 160, 260, 360 };
        string[][] Section(string a) => new[]
        {
            new[] { "Region", "Spring", "Summer", "Winter" }, new[] { $"Province {a}", "10.5", "20.5", "30.5" },
            new[] { $"Beta{a}", "11.5", "21.5", "31.5" }, new[] { $"Gamma and Islands {a}", "12.5", "22.5", "32.5" }, new[] { $"Delta{a}", "13.5", "23.5", "33.5" },
            new[] { $"Omega{a}", "14.5", "24.5", "34.5" },
        };
        var page = new List<SegmentData> { Word("Goods sent north", 60, 714) };
        page.AddRange(Rows(700, 14, x, Section("n")));
        page.Add(Word("Goods sent south", 60, 616));
        page.AddRange(Rows(602, 14, x, Section("s")));
        var tables = Tables(page);
        Assert.Equal(new[] { "Goods sent north", "Goods sent south" }, tables.Select(t => t.Cells[0][0]));
        Assert.All(tables, t => Assert.Equal(7, t.Cells.Count));
    }
}
