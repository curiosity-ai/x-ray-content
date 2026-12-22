using System;
using System.Collections.Generic;
using System.Linq;
using XRay.Content.Internal.Pdf;
using XRay.Content.Internal.PdfOxide;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>Columns no rule closes. The value columns follow the tests of <c>native/table/open_columns.rs</c>.</summary>
public class PdfOpenColumnsTests
{
    private const float RowHeight = 12f, Top = 700f;

    private static TableSpan Word(string text, double x, double y, double width) =>
        new() { Text = text, Bbox = new PathRect(x, y, width, 8), FontSize = 8 };

    private static float Baseline(int row) => Top - (row + 1) * RowHeight + 2;

    private static PdfPath Line(double x0, double y0, double x1, double y1)
    {
        var path = new PdfPath { Bbox = new PathRect(x0, y0, x1 - x0, y1 - y0), Stroked = true, StrokeWidth = 0.5 };
        path.Operations.Add(PathOp.MoveTo(x0, y0));
        path.Operations.Add(PathOp.LineTo(x1, y1));
        return path;
    }

    private static RuledCell Cell(string text, float x, int row) => new(text, row == 0)
    {
        Bbox = new OxRect(x, Top - (row + 1) * RowHeight, 50, RowHeight), Spans = [Word(text, x + 2, Baseline(row), 20)],
    };

    private static RuledGrid Grid(string[][] rows)
    {
        float height = rows.Length * RowHeight;
        return new RuledGrid
        {
            ColCount = rows[0].Length, HasHeader = true, Bbox = new OxRect(100, Top - height, 50 * rows[0].Length, height),
            ColumnBoundaries = Enumerable.Range(0, rows[0].Length + 1).Select(i => 100.0 + 50 * i).ToArray(),
            Rows = rows.Select((texts, row) => new RuledRow(row == 0) { Cells = texts.Select((t, i) => Cell(t, 100 + 50 * i, row)).ToList() }).ToList(),
        };
    }

    private static RuledGrid Rates(int rows) => Grid(
        [["Age", "Rate"], .. Enumerable.Range(1, rows).Select(row => new[] { $"{30 + row}", $"{10 + row}.00" })]);

    private static List<TableSpan> OpenWords(int rows)
    {
        List<TableSpan> words = [Word("Factor", 222, Baseline(0), 22), Word("LifeBP", 262, Baseline(0), 22)];
        for (int row = 1; row <= rows; row++)
        {
            words.Add(Word($"1.{row:00}", 225, Baseline(row), 16));
            words.Add(Word("1.00", 265, Baseline(row), 16));
        }
        return words;
    }

    private static string Text(RuledGrid table) =>
        string.Join("\n", table.Rows.Select(row => string.Join("|", row.Cells.Select(c => c.Text))));

    [Fact]
    public void ValuesWithoutRulesBesideATableBecomeItsColumns()
    {
        var table = Rates(4);
        PdfOpenColumns.Restore(table, OpenWords(4), []);

        Assert.Equal("Age|Rate|Factor|LifeBP\n31|11.00|1.01|1.00\n32|12.00|1.02|1.00\n33|13.00|1.03|1.00\n34|14.00|1.04|1.00", Text(table));
        Assert.Equal(4, table.ColCount);
        Assert.Equal((100f, 284f), (table.Bbox!.Value.X, table.Bbox.Value.Right));
        Assert.Equal([100, 150, 200, 241, 281], table.ColumnBoundaries!);
        Assert.True(table.Rows[0].Cells[3].IsHeader);
    }

    [Fact]
    public void ValuesJoinPastASpanningCellAndAHeaderInTheTopMargin()
    {
        var table = Rates(4);
        table.Rows[1].Cells.Add(new RuledCell { Rowspan = 4, Bbox = new OxRect(200, Top - 5 * RowHeight, 0, 4 * RowHeight) });
        var bounds = table.Bbox!.Value;
        table.Bbox = new OxRect(bounds.X, bounds.Y, bounds.Width, bounds.Height + 20);

        PdfOpenColumns.Restore(table, [.. OpenWords(4), Word("Multiplier", 222, Top + 8, 50)], []);

        Assert.Equal(4, table.ColCount);
        Assert.Equal("Multiplier Factor", table.Rows[0].Cells[2].Text);
        Assert.Equal("1.00", table.Rows[3].Cells[^1].Text);
    }

    [Fact]
    public void ValuesJoinRowsCutFromOneRuledCell()
    {
        var table = Rates(4);
        foreach (var row in table.Rows.Skip(1))
            row.Cells.Add(new RuledCell { Bbox = new OxRect(200, Top - 5 * RowHeight, 0, 4 * RowHeight) });

        PdfOpenColumns.Restore(table, OpenWords(4), []);

        Assert.Equal(["1.01", "1.00"], table.Rows[1].Cells.TakeLast(2).Select(c => c.Text));
        Assert.Equal(["1.04", "1.00"], table.Rows[4].Cells.TakeLast(2).Select(c => c.Text));
    }

    [Fact]
    public void ValuesThatAreRuledOffFarAwayOrOutOfLineStayText()
    {
        static int Columns(List<TableSpan> words, params PdfPath[] paths)
        {
            var table = Rates(4);
            PdfOpenColumns.Restore(table, words, [.. paths]);
            return table.ColCount;
        }
        Assert.Equal(4, Columns(OpenWords(4)));
        Assert.Equal(2, Columns(OpenWords(4), Line(215, Top - 60, 215, Top)));
        Assert.Equal(2, Columns([.. OpenWords(4), Word("1.50", 245, Baseline(2), 16)]));
        Assert.Equal(2, Columns(OpenWords(4).ConvertAll(w => Word(w.Text, w.Bbox.X + 200, w.Bbox.Y, w.Bbox.Width))));
        Assert.Equal(2, Columns(OpenWords(2)));
    }

    // ── Years ────────────────────────────────────────────────────────────────

    private static RuledGrid Years() => Grid([["CY 2023", "CY 2024", "CY 2025"], ["$1.00", "$2.00", "$3.00"], ["4.00", "5.00", "6.00"]]);

    private static List<TableSpan> YearWords() =>
    [
        Word("CY", 255, Baseline(0), 10), Word("2026", 267, Baseline(0), 20),
        Word("Physician", 20, Baseline(1), 30), Word("fees", 52, Baseline(1), 16), Word("$", 255, Baseline(1), 4), Word("7.00", 260, Baseline(1), 16),
        Word("Drugs", 20, Baseline(2), 20), Word("8.00", 260, Baseline(2), 16),
    ];

    private static List<PdfPath> HeaderRules() => [Line(20, Top, 300, Top), Line(20, Top - RowHeight, 300, Top - RowHeight)];

    [Fact]
    public void TheLabelsAndTheLastYearJoinThreeRuledYears()
    {
        var table = Years();
        PdfOpenColumns.Restore(table, YearWords(), HeaderRules());

        Assert.Equal("|CY 2023|CY 2024|CY 2025|CY 2026\nPhysician fees|$1.00|$2.00|$3.00|$7.00\nDrugs|4.00|5.00|6.00|8.00", Text(table));
        Assert.Equal(5, table.ColCount);
        Assert.Equal(300f, table.Bbox!.Value.Right);
        Assert.Equal(6, table.ColumnBoundaries!.Length);
    }

    [Fact]
    public void YearsThatDoNotFollowOrAreNotUnderOneRuleAreLeftAlone()
    {
        static int Columns(Action<RuledGrid, List<TableSpan>, List<PdfPath>> change)
        {
            var (table, words, paths) = (Years(), YearWords(), HeaderRules());
            change(table, words, paths);
            PdfOpenColumns.RestoreYears(table, words, paths);
            return table.ColCount;
        }
        Assert.Equal(5, Columns((_, _, _) => { }));
        Assert.Equal(3, Columns((_, words, _) => words[1].Text = "2027"));
        Assert.Equal(3, Columns((table, _, _) => table.Rows[0].Cells[1].Spans[0].Text = "CY 2022"));
        Assert.Equal(3, Columns((_, _, paths) => paths.RemoveAt(1)));
        Assert.Equal(3, Columns((_, _, paths) => paths.Add(Line(10, Top, 310, Top))));
        Assert.Equal(3, Columns((_, words, _) => words.RemoveAt(words.Count - 1)));
        Assert.Equal(3, Columns((_, words, _) => words[^1].Text = "none"));
        Assert.Equal(3, Columns((_, words, _) => words[4].Text = "about"));
        Assert.Equal(3, Columns((table, _, _) => table.Rows[2].Cells[0].Colspan = 2));
    }
}
