using System.Collections.Generic;
using System.Linq;
using XRay.Content.Internal.Pdf;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>
/// Covers the ruled-table detector (`PdfRuledTables`): header roles, merged cells, and which
/// grids are one table. Cases follow the tests of `structure/spatial_table_detector.rs`.
/// </summary>
public class PdfRuledTableTests
{
    private const double W = 80, H = 20;

    private static PdfPath Path(PathOp[] ops, bool stroke, OxColor? fill) => new()
    {
        Operations = ops.ToList(), Bbox = PdfPath.ComputeBbox(ops.ToList()),
        Stroked = stroke, StrokeWidth = stroke ? 0.75 : 0, Filled = fill is not null, FillColor = fill,
    };

    private static PdfPath Line(double x1, double y1, double x2, double y2) =>
        Path([PathOp.MoveTo(x1, y1), PathOp.LineTo(x2, y2)], true, null);

    private static PdfPath Fill(double x, double y, double w, double h, float grey) =>
        Path([PathOp.Rect(x, y, w, h)], false, new OxColor(grey, grey, grey));

    private static TableSpan Word(string text, double x, double y, bool bold = false, double? w = null, double size = 10) =>
        new() { Text = text, Bbox = new PathRect(x, y, w ?? text.Length * 5, 10), FontSize = size, IsBold = bold };

    /// <summary>A full grid of 80 by 20 cells with its lower-left corner at a point.</summary>
    private static List<PdfPath> Grid(int columns, int rows, double x = 0, double y = 0)
    {
        var paths = new List<PdfPath>();
        for (int r = 0; r <= rows; r++) paths.Add(Line(x, y + r * H, x + columns * W, y + r * H));
        for (int c = 0; c <= columns; c++) paths.Add(Line(x + c * W, y, x + c * W, y + rows * H));
        return paths;
    }

    private static List<TableSpan> Words(string?[][] rows, double x = 0, double y = 0, int boldRows = 0)
    {
        var words = new List<TableSpan>();
        for (int r = 0; r < rows.Length; r++)
            for (int c = 0; c < rows[r].Length; c++)
                if (rows[r][c] is { } text)
                    words.Add(Word(text, x + c * W + 5, y + (rows.Length - 1 - r) * H + 5, r < boldRows));
        return words;
    }

    private static readonly string?[][] Fruit =
        [["Name", "Kind", "Unit"], ["Anvil", "Iron", "Piece"], ["Rope", "Hemp", "Metre"]];

    private static List<Table> Detect(List<TableSpan> words, List<PdfPath> paths) =>
        PdfSpatialTables.DetectPageTables(words, paths, 1, TableDetectionConfig.Strict());

    [Fact]
    public void ABoldRowOnAShadeOverAPlainBodyIsTheHeader()
    {
        var paths = Grid(3, 3);
        for (int c = 0; c < 3; c++) paths.Add(Fill(c * W, 2 * H, W, H, 0.85f));

        var table = Assert.Single(Detect(Words(Fruit, boldRows: 1), paths));
        Assert.Equal(["Name", "Kind", "Unit"], table.Columns!);

        // Without the shade, or with it painted over, the row is not declared a header.
        Assert.Null(Assert.Single(Detect(Words(Fruit, boldRows: 1), Grid(3, 3))).Columns);
        paths.Add(Fill(0, 2 * H, 3 * W, H, 1f));
        Assert.Null(Assert.Single(Detect(Words(Fruit, boldRows: 1), paths)).Columns);
    }

    [Fact]
    public void AHeaderWithNoRuleBetweenItsColumnsIsOneMergedCell()
    {
        var paths = Grid(3, 3);
        paths.RemoveAll(p => p.Bbox.Width == 0 && p.Bbox.X == 2 * W);
        paths.Add(Line(2 * W, 0, 2 * W, 2 * H));
        var words = Words([["Item", null, null], ["Anvil", "10", "12"], ["Rope", "7", "9"]]);
        words.Add(Word("Price", 1.5 * W, 2 * H + 5));

        var table = Assert.Single(Detect(words, paths));
        Assert.Equal(["Item", "Price", ""], table.Cells[0]);
        Assert.Equal(["Anvil", "10", "12"], table.Cells[1]);
        Assert.Contains(table.RetainedGrid!.Cells, c => c.Content == "Price" && c.ColSpan == 2 && c.IsHeader);
    }

    [Fact]
    public void AGroupTitleOverBoldLeafLabelsMakesBothRowsHeaders()
    {
        var paths = Grid(3, 4);
        paths.RemoveAll(p => p.Bbox.Width == 0 && p.Bbox.X == 2 * W);
        paths.Add(Line(2 * W, 0, 2 * W, 3 * H));
        var words = Words([[null, null, null], ["Item", "Low", "High"], ["Anvil", "10", "12"], ["Rope", "7", "9"]], boldRows: 2);
        words.Add(Word("Price", 1.5 * W, 3 * H + 5, bold: true));

        var table = Assert.Single(Detect(words, paths));
        var headers = table.RetainedGrid!.Cells.Where(c => c.IsHeader).Select(c => c.Row).Distinct().Order();
        Assert.Equal([0u, 1u], headers);
        Assert.Null(table.Columns);
    }

    [Fact]
    public void TwoOutlinedGridsOfDifferentWidthsStayTwoTables()
    {
        var paths = Grid(3, 3, 0, 3 * H + 10);
        paths.AddRange(Grid(4, 3));
        var words = Words(Fruit, 0, 3 * H + 10);
        words.AddRange(Words([["A", "B", "C", "D"], ["One", "Two", "Three", "Four"], ["Five", "Six", "Seven", "Eight"]]));

        var tables = Detect(words, paths);
        Assert.Equal(2, tables.Count);
        Assert.Contains(tables, t => t.Cells.Count == 3 && t.Cells[0].SequenceEqual(["Name", "Kind", "Unit"]));
        Assert.Contains(tables, t => t.Cells.Count == 3 && t.Cells[0].SequenceEqual(["A", "B", "C", "D"]));
    }

    [Fact]
    public void AHeaderThatStartsOverBeginsAnotherTable()
    {
        string?[][] Year(string first) =>
        [
            ["Fund", "Low", "High", "Mean"], ["Name", "Rate", "Rate", "Rate"],
            [first, "1.5", "2.5", "2.0"], ["Total", "3.5", "4.5", "4.0"],
        ];
        var paths = Grid(4, 4, 0, 4 * H + 10);
        paths.AddRange(Grid(4, 4));
        var words = Words(Year("North"), 0, 4 * H + 10);
        words.AddRange(Words(Year("South")));

        var tables = Detect(words, paths);
        Assert.Equal(["North", "South"], tables.Select(t => t.Cells[2][0]));
        Assert.All(tables, t => Assert.Equal(4, t.Cells.Count));
    }

    [Fact]
    public void PiecesOfOneStackedGridComeOutInReadingOrder()
    {
        var paths = Grid(3, 3, 0, 3 * H + 10);
        paths.AddRange(Grid(3, 3));
        var words = Words(Fruit, 0, 3 * H + 10);
        words.AddRange(Words([["Nail", "Steel", "Box"], ["Tar", "Pitch", "Barrel"], ["Sail", "Canvas", "Sheet"]]));

        var table = Assert.Single(Detect(words, paths));
        Assert.Equal(["Name", "Anvil", "Rope", "Nail", "Tar", "Sail"], table.Cells.Select(r => r[0]));
    }

    [Fact]
    public void ATitleAcrossTheTableOverALabelRowStartsATableOfItsOwn()
    {
        static RuledRow Row(params (string Text, int Span)[] cells) => new(false)
        {
            Cells = cells.Select(c => new RuledCell(c.Text, false) { Colspan = c.Span }).ToList(),
        };
        var grid = new RuledGrid
        {
            ColCount = 2,
            Rows =
            [
                Row(("Item", 1), ("Count", 1)), Row(("Anvil", 1), ("3", 1)),
                Row(("Second warehouse", 2)), Row(("Item", 1), ("Count", 1)), Row(("Rope", 1), ("5", 1)),
            ],
        };
        Assert.Equal([2, 3], PdfRuledTables.SplitTitledSections(grid).Select(t => t.Rows.Count));

        // The same row with no labels under it is a row of the table.
        grid.Rows[3] = Row(("4", 1), ("5", 1));
        Assert.Single(PdfRuledTables.SplitTitledSections(grid));
    }

    [Fact]
    public void ValueColumnsInsideOneRuledColumnAreSplitAtTheirGutters()
    {
        const int rows = 7;
        var paths = new List<PdfPath>();
        for (int r = 0; r <= rows; r++) paths.Add(Line(0, r * H, 400, r * H));
        foreach (double x in new double[] { 0, 100, 200, 400 }) paths.Add(Line(x, 0, x, rows * H));
        var words = new List<TableSpan>
        {
            Word("Item", 5, (rows - 1) * H + 5), Word("Kind", 105, (rows - 1) * H + 5), Word("Prices", 280, (rows - 1) * H + 5),
        };
        for (int r = 1; r < rows; r++)
        {
            double y = (rows - 1 - r) * H + 5;
            words.Add(Word("Row " + (char)('a' + r), 5, y));
            words.Add(Word("Kind", 105, y));
            for (int c = 0; c < 3; c++) words.Add(Word($"{r}.{c}5", 210 + c * 65, y));
        }

        var table = Assert.Single(Detect(words, paths));
        Assert.Equal(["Row b", "Kind", "1.05", "1.15", "1.25"], table.Cells[1]);
        Assert.Contains(table.RetainedGrid!.Cells, c => c.Content == "Prices" && c.ColSpan == 3);
    }

    [Fact]
    public void AScriptIsReadOnTheRowOfItsWord()
    {
        var cell = new RuledCell("", false)
        {
            Spans = [Word("m", 10, 100, w: 8), Word("2", 18, 104, w: 4, size: 6), Word("area", 30, 100, w: 20)],
        };
        Assert.Equal("m 2 area", PdfRuledTables.TextInReadingOrder(cell));
    }

    [Fact]
    public void APageWhoseRulesNeedTooMuchWorkHasNoRuledTables()
    {
        var words = Words(Fruit);
        Assert.NotEmpty(PdfRuledTables.Detect(words, Grid(3, 3), TableDetectionConfig.Strict()));
        Assert.Empty(PdfRuledTables.Detect(words, Grid(3, 3), TableDetectionConfig.Strict(), new RuledWork(20)));
    }

    [Fact]
    public void ARuledGridKeepsItsPageFromTheTextGridAroundIt()
    {
        // Six rows of four columns without rules; the last three rows of the page are a ruled grid.
        var content = new System.Text.StringBuilder("BT /F1 10 Tf ");
        for (int r = 0; r < 6; r++)
            for (int c = 0; c < 4; c++)
                content.Append($"1 0 0 1 {80 + c * 80 + (c > 0 ? 40 : 0)} {700 - r * 14} Tm ({(r == 0 ? new[] { "Item", "Count", "Price", "Total" }[c] : c == 0 ? "Blue part " + r : $"{r * 7 + c}.{c}5")}) Tj ");
        content.Append("ET ");
        string text = content.ToString();
        var rules = new System.Text.StringBuilder(text);
        for (int r = 0; r <= 3; r++) rules.Append($"75 {626 + r * 14} m 435 {626 + r * 14} l S ");
        for (int c = 0; c <= 4; c++) rules.Append($"{75 + (c > 0 ? 40 : 0) + c * 80} 626 m {75 + (c > 0 ? 40 : 0) + c * 80} 668 l S ");

        static List<Table> Tables(string content) => new XRay.Content.Core.Extractor().Extract(
            XRay.Content.Core.ExtractInput.FromBytes(SyntheticPdf.OnePage(content).Build(), "application/pdf"),
            new XRay.Content.Core.ExtractionConfig()).Results[0].Tables;

        Assert.Equal(6, Assert.Single(Tables(text)).Cells.Count);
        var ruled = Assert.Single(Tables(rules.ToString()));
        Assert.Equal(["Blue part 3", "Blue part 4", "Blue part 5"], ruled.Cells.Select(r => r[0]));
    }

    [Fact]
    public void ARectangleOverTheWholePageIsNotATableRule()
    {
        // An A4 page: its background, a cell, and a thin bar across the page.
        List<PdfPath> paths = [Fill(0, 0, 595, 842, 0.9f), Fill(100, 100, 80, 20, 0.9f), Fill(0, 50, 595, 1, 0.1f)];

        Assert.Equal(paths.Skip(1), RuledPath.WithoutPageFrames(paths, 595, 842));
        Assert.Equal(paths, RuledPath.WithoutPageFrames(paths, 0, 0));
    }
}
