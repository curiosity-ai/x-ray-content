using System.Collections.Generic;
using System.Linq;
using XRay.Content.Internal.Pdf;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>
/// Covers the tables read between horizontal rules that no grid took, and the words of merged cells in the tier that
/// reads rules which never meet. Cases follow `rotation_and_merging.rs` and `merged_span_source_tests.rs`.
/// </summary>
public class PdfLeftoverRuleTests
{
    private static PdfPath Line(double x1, double y1, double x2, double y2)
    {
        List<PathOp> ops = [PathOp.MoveTo(x1, y1), PathOp.LineTo(x2, y2)];
        return new PdfPath { Operations = ops, Bbox = PdfPath.ComputeBbox(ops), Stroked = true, StrokeWidth = 0.75 };
    }

    private static TableSpan Word(string text, double x, double y, double? width = null) =>
        new() { Text = text, Bbox = new PathRect(x, y, width ?? text.Length * 5, 10), FontSize = 10 };

    private static IEnumerable<TableSpan> Rows(string[][] rows, double top) =>
        rows.SelectMany((row, r) => row.Select((text, c) => Word(text, 60 + c * 100, top - 12.5 - r * 15)));

    private static readonly string[][] Hardware =
        [["Item", "Qty", "Price"], ["Bolt", "40", "0.10"], ["Nut", "40", "0.05"], ["Washer", "80", "0.02"]];

    private static readonly string[][] Regions =
        [["Region", "Sales", "Growth"], ["Northland", "120", "3.1"], ["Eastmark", "95", "2.4"], ["Southvale", "88", "1.9"]];

    private static (List<TableSpan> Words, List<PdfPath> Paths) Grid()
    {
        var paths = Enumerable.Range(0, 5).Select(i => Line(50, 750 - i * 15, 350, 750 - i * 15)).ToList();
        paths.AddRange(new[] { 50.0, 150, 250, 350 }.Select(x => Line(x, 690, x, 750)));
        return (Rows(Hardware, 750).ToList(), paths);
    }

    private static List<Table> Detect(List<TableSpan> words, List<PdfPath> paths) =>
        PdfSpatialTables.DetectPageTables(words, paths, 1, TableDetectionConfig.Strict());

    [Fact]
    public void ATableWithRulesAboveAndBelowIsReadBesideAGrid()
    {
        var (words, paths) = Grid();
        words.AddRange(Rows(Regions, 600));
        paths.AddRange(new[] { 600.0, 585, 540 }.Select(y => Line(50, y, 350, y)));

        var tables = Detect(words, paths);
        Assert.Equal(2, tables.Count);
        Assert.Contains(tables, t => t.Cells.Select(r => string.Join('|', r)).SequenceEqual(Regions.Select(r => string.Join('|', r))));
    }

    [Fact]
    public void ATableRuledUnderEveryRowIsOneTable()
    {
        var (words, paths) = Grid();
        words.AddRange(Rows(Regions, 600));
        paths.AddRange(Enumerable.Range(0, 5).Select(i => Line(50, 600 - i * 15, 350, 600 - i * 15)));

        Assert.Equal(4, Detect(words, paths).Single(t => t.Cells[0][0] == "Region").Cells.Count);
    }

    [Fact]
    public void TwoGroupsOfRowsBetweenRulesAreOneTable()
    {
        var (words, paths) = Grid();
        words.AddRange(Rows([.. Regions, ["Westmoor", "71", "1.2"]], 600).Select(w => Word(w.Text, w.Bbox.X, w.Bbox.Y, 45)));
        paths.AddRange(new[] { 600.0, 555, 525 }.Select(y => Line(50, y, 350, y)));

        Assert.Equal(5, Detect(words, paths).Single(t => t.Cells[0][0] == "Region").Cells.Count);
    }

    [Fact]
    public void ABodyColumnPastTheHeaderRuleStaysInTheTable()
    {
        var (words, paths) = Grid();
        paths.AddRange([Line(50, 600, 350, 600), Line(60, 585, 360, 585), Line(70, 540, 370, 540)]);
        string[][] rows = [["Code", "Name", "Rate"], ["A1", "Alpha", "1.5", "X7"], ["B2", "Beta", "2.5", "Y7"], ["C3", "Gamma", "3.5", "Z7"]];
        double[] xs = [80, 180, 280, 345];
        for (int r = 0; r < rows.Length; r++)
            for (int c = 0; c < rows[r].Length; c++) words.Add(Word(rows[r][c], xs[c], r == 0 ? 589 : 586 - r * 12, 20));

        Assert.Contains(Detect(words, paths), t => t.Cells.Exists(r => r.Exists(c => c.Contains("Z7"))));
    }

    [Theory]
    [InlineData(0)] // two rows
    [InlineData(1)] // sentences
    [InlineData(2)] // a bulleted list
    [InlineData(3)] // text that runs on past the rules
    [InlineData(4)] // a listing with its letters spaced out
    [InlineData(5)] // a rule between the columns
    public void OtherTextBetweenRulesIsNoTable(int variant)
    {
        var (words, paths) = Grid();
        string[][] rows = variant switch
        {
            0 => Regions[..2],
            1 => [["The first", "clause ends. Then", "another"], ["one goes", "on over", "the line"], ["until it", "comes to", "an end."]],
            2 => [["\u2022", "First point", "Alpha"], ["\u2022", "Second point", "Beta"], ["\u2022", "Third point", "Gamma"]],
            4 => [["s", "e", "g"], ["f", "a", "u"], ["l", "t", "s"], ["o", "n", "e"]],
            _ => Regions,
        };
        words.AddRange(Rows(rows, 600));
        double bottom = 600 - rows.Length * 15;
        paths.AddRange([Line(50, 600, 350, 600), Line(50, bottom, 350, bottom)]);
        if (variant == 3) for (int r = 0; r < 4; r++) words.Add(Word("open and close again", 380, 587.5 - r * 15, 120));
        if (variant == 5) paths.Add(Line(150, bottom, 150, 600));

        Assert.Equal("Item", Assert.Single(Detect(words, paths)).Cells[0][0]);
    }

    [Fact]
    public void ANarrowPitchOfNumbersKeepsItsColumns()
    {
        var (words, paths) = Grid();
        paths.AddRange([Line(50, 600, 350, 600), Line(50, 510, 350, 510)]);
        for (int r = 0; r < 6; r++)
            for (int c = 0; c < 8; c++) words.Add(Word($"0.{r}{c}", 60 + c * 24, 587.5 - r * 15, 15));

        Assert.Equal(8, Detect(words, paths).Single(t => t.Cells[0][0] == "0.00").Cells[0].Count);
    }

    // ── Merged cells of rules that never meet ────────────────────────────────

    /// <summary>Three columns and rows, with no rule between rows one and two of the middle column.</summary>
    private static List<PdfPath> OpenGrid()
    {
        var paths = new[] { 0.0, 20, 60 }.Select(y => Line(0, y, 240, y)).ToList();
        paths.AddRange([Line(0, 40, 79, 40), Line(161, 40, 240, 40)]);
        for (int c = 0; c <= 3; c++) paths.Add(Line(c * 80, 0, c * 80, 60));
        return paths;
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("Heading", "Heading\nFigure")]
    public void ACellMergedDownKeepsTheWordsItCoversUnlessItIsEmpty(string? anchor, string expected)
    {
        List<TableSpan> words =
        [
            Word("Name", 10, 45), Word("Unit", 170, 45), Word("Anvil", 10, 25), Word("Figure", 90, 25), Word("Piece", 170, 25),
            Word("Rope", 10, 5), Word("Hemp", 90, 5), Word("Metre", 170, 5),
        ];
        if (anchor is not null) words.Add(Word(anchor, 90, 45));

        var table = Assert.Single(PdfSpatialTables.DetectTablesInClusters(words, OpenGrid(), TableDetectionConfig.Bordered()));
        Assert.Equal(expected, table.Rows[0].Cells[1].Text);
        Assert.Equal(2, table.Rows[0].Cells[1].Rowspan);
    }
}
