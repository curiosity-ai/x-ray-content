using System;
using System.Collections.Generic;
using System.Linq;
using XRay.Content.Internal.Pdf;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>
/// Tables whose cells are painted rather than ruled (`PdfPaintedCells`, `PdfRuledTables.Painted`). Cases and geometry
/// follow the tests of `spatial_table_detector/{filled_cells,painted_double_rule_grid,source_spanned_rows}.rs` and
/// `document/tables/source_ownership/{closed_grid,wide_admission}_tests.rs`.
/// </summary>
public class PdfPaintedTableTests
{
    private static readonly OxColor Blue = new(0.8f, 0.93f, 1f), White = OxColor.White, Black = OxColor.Black;

    private static PdfPath Path(OxColor? fill, params PathOp[] ops) => new()
    {
        Operations = ops.ToList(), Bbox = PdfPath.ComputeBbox(ops.ToList()),
        Stroked = fill is null, StrokeWidth = fill is null ? 1 : 0, Filled = fill is not null, FillColor = fill,
        StrokeColor = fill is null ? Black : null,
    };

    private static PdfPath Fill(double x, double y, double w, double h, OxColor color) => Path(color, PathOp.Rect(x, y, w, h));

    private static PdfPath Line(double x1, double y1, double x2, double y2) =>
        Path(null, PathOp.MoveTo(x1, y1), PathOp.LineTo(x2, y2));

    private static TableSpan Word(string text, double x, double y, double w, double h, double size = 9) =>
        new() { Text = text, Bbox = new PathRect(x, y, w, h), FontSize = size };

    private static List<RuledGrid> Detect(List<TableSpan> spans, List<PdfPath> paths, TableDetectionConfig? config = null) =>
        PdfRuledTables.Detect(spans, paths, config ?? TableDetectionConfig.Strict()).FindAll(t => !t.BelowThreshold);

    /// <summary>The reference's `TableDetectionConfig::default()`.</summary>
    private static TableDetectionConfig Default() => new()
    {
        ColumnTolerance = 3, RowTolerance = 2, MinTableCells = 4, MinTableColumns = 2, MaxTableColumns = 15,
    };

    private static PdfPaintedCells? Prepare(List<TableSpan> spans, List<PdfPath> paths, TableDetectionConfig? config = null) =>
        PdfPaintedCells.Prepare(spans, paths.ConvertAll(p => new RuledPath(p)), config ?? Default());

    private static string[][] Texts(RuledGrid table) =>
        table.Rows.Select(r => r.Cells.Select(c => c.Text).ToArray()).ToArray();

    // ── Paint behind the text of a cell ──────────────────────────────────────

    private static (List<TableSpan> Spans, List<PdfPath> Paths) Rows(bool decorated)
    {
        var spans = new List<TableSpan>();
        var paths = new List<PdfPath>();
        for (int row = 0; row < 4; row++)
        {
            double top = 120 - row * 24;
            foreach (var (x, w) in new[] { (0, 40), (40, 5), (45, 200) })
                paths.Add(Fill(x, top - 24, w, 24, row % 2 == 0 ? Blue : White));
            spans.Add(Word($"R{row}", 2, top - 10, 18, 8));
            spans.Add(Word($"Record {row} source", 47, top - 10, 190, 8));
            spans.Add(Word("continued", 47, top - 21, 160, 8));
        }
        for (int row = 0; decorated && row < 4; row++)
        {
            double top = 120 - row * 24;
            if (row % 2 == 1)
            {
                paths.Add(Fill(0, top - 12, 20, 12, White));
                paths.Add(Fill(45, top - 12, 192, 12, White));
                paths.Add(Fill(45, top - 24, 162, 12, White));
            }
            paths.Add(Fill(47, top - 11.5, 190, 0.7, new OxColor(0, 0, 0.93f)));
            paths.Add(Fill(47, top - 22.5, 160, 0.7, new OxColor(0, 0, 0.93f)));
        }
        return (spans, paths);
    }

    [Fact]
    public void PaintBehindTheTextOfACellDoesNotDivideIt()
    {
        var (spans, plain) = Rows(false);
        var expected = Assert.Single(Detect(spans, plain));
        Assert.Equal(4, expected.Rows.Count);
        var actual = Assert.Single(Detect(spans, Rows(true).Paths));
        Assert.Equal(Texts(expected), Texts(actual));
        Assert.Equal("Record 0 source\ncontinued", actual.Rows[0].Cells[2].Text);
    }

    [Fact]
    public void OnlyACompleteTilingHidesThePaintInsideItsCells()
    {
        var (spans, paths) = Rows(true);
        Assert.NotNull(Prepare(spans, paths));

        var missing = new List<PdfPath>(paths);
        missing.RemoveAt(1);
        Assert.Null(Prepare(spans, missing));
        Assert.Null(Prepare(spans, [.. paths, Fill(39, 96, 8, 24, White)]));
        Assert.Null(Prepare(spans, [Fill(-10, 0, 270, 140, White), .. paths]));
    }

    [Fact]
    public void PaintThatIsNotBehindOrUnderTextKeepsTheOriginalReading()
    {
        var (spans, paths) = Rows(true);
        Assert.Null(Prepare(spans, [.. paths, Fill(60, 99, 40, 0.7, Black)]));
        Assert.Null(Prepare(spans, [.. paths, Fill(60, 98, 20, 6, White), Fill(80, 98, 20, 6, White),
            Fill(60, 104, 20, 6, White), Fill(80, 104, 20, 6, White)]));
        Assert.Null(Prepare(spans, [.. paths, Line(55, 103, 190, 103)]));
        Assert.Null(Prepare(spans, []));
    }

    [Fact]
    public void AWordOutsideEveryPaintedCellKeepsTheOriginalReading()
    {
        var (spans, paths) = Rows(true);
        Assert.Null(Prepare(spans.FindAll(s => s.Bbox.X < 40), paths));
        spans[0] = Word("R0", 2, 110, 48, 8);
        Assert.Null(Prepare(spans, paths));
    }

    [Fact]
    public void ManyCopiesOfOneFillAreNotATiling()
    {
        var (spans, paths) = Rows(true);
        Assert.Null(Prepare(spans, Enumerable.Repeat(paths[0], 1024).ToList()));
        Assert.Null(Prepare(spans, Enumerable.Repeat(paths[0], 1025).ToList()));
    }

    [Fact]
    public void AReadingOfThePaintedCellsHasToHoldTheirOwnWords()
    {
        var (spans, paths) = Rows(true);
        var prepared = Prepare(spans, paths, TableDetectionConfig.Strict())!;
        var tables = Detect(spans, prepared.Paths.ConvertAll(p => p.Source));
        Assert.True(prepared.Accepts(tables));

        var cell = tables[0].Rows[0].Cells[2];
        var original = cell.Spans[1];
        cell.Spans[1] = tables[0].Rows[1].Cells[2].Spans[1];
        Assert.False(prepared.Accepts(tables));
        cell.Spans[1] = original;
        cell.Text = "Record 0 source";
        Assert.False(prepared.Accepts(tables));
    }

    [Theory]
    [InlineData(17, 393, 43, 9, true)]
    [InlineData(17, 393, 43, 8, false)]
    [InlineData(14.9, 393, 43, 9, false)]
    [InlineData(17, 393, 43, 10.1, false)]
    [InlineData(17, 401, 43, 1, false)]
    [InlineData(17, 379, 43, 9, false)]
    [InlineData(77, 393, 43, 9, false)]
    public void AWordMayStandOutOfTheTopOfItsPaintedCell(double x, double y, double w, double h, bool owned)
    {
        var paint = new OxRect(15, 380, 60, 21);
        var word = Word("1,010.10", x, y, w, h);
        var cell = new RuledCell("1,010.10", false) { Bbox = paint, Spans = [word] };
        Assert.Equal(owned, PdfPaintedCells.Overhang(cell, paint, word, 2f) is not null);
        Assert.Null(PdfPaintedCells.Overhang(cell, new OxRect(15, 380, 61, 21), word, 2f));
    }

    // ── Records between painted spacers ──────────────────────────────────────

    private static readonly (double X, double W)[] Tracks = [(10, 40), (50, 8), (58, 50), (108, 8), (116, 40)];

    private static (List<TableSpan> Spans, List<PdfPath> Paths) Bands((double X, double W)[] tracks, OxColor record, OxColor spacer)
    {
        var spans = new List<TableSpan>();
        var paths = new List<PdfPath>();
        double top = 170;
        for (int band = 0; band < 5; band++)
        {
            bool isRecord = band % 2 == 0;
            double height = isRecord ? 24 : 10;
            foreach (var (x, w) in tracks) paths.Add(Fill(x, top - height, w, height, isRecord ? record : spacer));
            if (isRecord)
            {
                spans.Add(Word("Source name", 12, top - 8, 22, 8.5, 8.5));
                spans.Add(Word("Background", 60, top - 8, 22, 8.5, 8.5));
                spans.Add(Word("continued", 60, top - 21, 22, 8.5, 8.5));
                spans.Add(Word("Ownership", 118, top - 8, 22, 8.5, 8.5));
            }
            top -= height;
        }
        return (spans, paths);
    }

    private static bool KeepsRecords(List<TableSpan> spans, List<PdfPath> paths) =>
        Detect(spans, paths, Default()) is [{ Rows.Count: 3 } table]
        && table.Rows.TrueForAll(r => r.Cells[table.ColCount / 2].Text == "Background\ncontinued");

    [Fact]
    public void RecordsBetweenPaintedSpacersStayWhole()
    {
        var (spans, paths) = Bands(Tracks, Blue, White);
        var table = Assert.Single(Detect(spans, paths, Default()));
        Assert.Equal(5, table.ColCount);
        Assert.All(Texts(table), row => Assert.Equal(["Source name", "", "Background\ncontinued", "", "Ownership"], row));
        Assert.All(table.AllCells, c => Assert.All(c.Spans, s => Assert.True(c.Bbox!.Value.ContainsRect(s.Box))));
    }

    [Fact]
    public void TheColoursAndWidthsOfTheRecordsDoNotMatter()
    {
        var narrow = Bands([(10, 48), (58, 58), (116, 40)], Blue, White);
        Assert.True(KeepsRecords(narrow.Spans, narrow.Paths));
        foreach (var record in new[] { White, new OxColor(1f, 0.91f, 0.75f) })
        {
            var (spans, paths) = Bands(Tracks, record, Blue);
            Assert.True(KeepsRecords(spans, paths));
        }
    }

    [Fact]
    public void ARuleOrTextInASpacerKeepsTheOriginalReading()
    {
        var (spans, paths) = Bands(Tracks, Blue, White);
        List<RuledPath> Ruled(params PdfPath[] more) => [.. paths.Concat(more).Select(p => new RuledPath(p))];
        var rows = Assigned(spans, paths);
        bool Preserves(List<TableSpan> words, List<RuledPath> paint) =>
            PdfPaintedCells.PreserveRecordBands(rows, words, paint, Default()) is not null;

        Assert.True(Preserves(spans, Ruled()));
        Assert.False(Preserves(spans, Ruled(Line(10, 142, 156, 142))));
        Assert.False(Preserves(spans, Ruled(Fill(10, 142, 146, 0.5, Black))));
        Assert.False(Preserves([.. spans, Word("Separate table", 12, 140, 35, 4)], Ruled()));
        Assert.False(Preserves([.. spans, Word("Independent heading", 12, 170.25, 35, 8)], Ruled()));
    }

    /// <summary>The five painted rows with their words, as the grid assigns them.</summary>
    private static List<RuledRow> Assigned(List<TableSpan> spans, List<PdfPath> paths)
    {
        var rows = new List<RuledRow>();
        for (int band = 0; band < 5; band++)
            rows.Add(new RuledRow(false)
            {
                Cells = paths.GetRange(band * 5, 5).ConvertAll(p =>
                {
                    var box = new RuledPath(p).Bbox;
                    var held = spans.FindAll(s => box.ContainsPoint(s.Box.Center));
                    return new RuledCell(PdfRuledTables.ExtractCellText(held), false) { Spans = held, Bbox = box };
                }),
            });
        return rows;
    }

    // ── Painted columns over a double rule ───────────────────────────────────

    private static (List<TableSpan> Spans, List<PdfPath> Paths) DoubleRule(params string[] labels)
    {
        var spans = new List<TableSpan>();
        var paths = new List<PdfPath>();
        double y = 40;
        for (int row = 0; row < labels.Length; row++)
        {
            double height = labels.Length > 3 && row % 2 != 0 ? 16 : 12;
            for (int c = 0; c < 9; c++) paths.Add(Fill(c * 10, y, 10, height, row % 2 == 0 ? White : new OxColor(0.8f, 0.9f, 1f)));
            foreach (var (c, text) in new[] { (0, labels[row]), (2, "$"), (3, "245"), (6, "$"), (7, "15.25") })
                spans.Add(Word(text, c * 10 + 1, y + 3, 7, 6, 8));
            y += height;
        }
        paths.Add(Fill(20, 38.5, 20, 0.75, Black));
        paths.Add(Fill(20, 40, 20, 0.75, Black));
        return (spans, paths);
    }

    private static TableSpan Moved(TableSpan s, double? x = null, double? y = null, double? w = null) =>
        Word(s.Text, x ?? s.Bbox.X, y ?? s.Bbox.Y, w ?? s.Bbox.Width, s.Bbox.Height, s.FontSize);

    [Theory]
    [InlineData("Total", "Units")]
    [InlineData("Total", "Bunits", "Aunits")]
    public void PaintedAmountColumnsLoseTheirEmptyGutters(params string[] labels)
    {
        var (spans, paths) = DoubleRule(labels);
        var table = Assert.Single(Detect(spans, paths));
        Assert.Equal(5, table.ColCount);
        Assert.Equal(labels.Reverse().Select(l => new[] { l, "$", "245", "$", "15.25" }), Texts(table));
    }

    [Fact]
    public void TheCellsTakeTheirPaintedBoundsAndTheirWords()
    {
        var (spans, paths) = DoubleRule("Total", "Units");
        spans[2] = Moved(spans[2], w: 9.25);
        spans[4] = Moved(spans[4], w: 9.25);
        var table = Assert.Single(Detect(spans, paths));
        Assert.Equal(new OxRect(0, 40, 80.25f, 24), table.Bbox);
        Assert.Equal(new OxRect(30, 40, 10.25f, 12), table.Rows[1].Cells[2].Bbox);
        Assert.Equal(new OxRect(70, 40, 10.25f, 12), table.Rows[1].Cells[4].Bbox);
    }

    [Fact]
    public void WithoutTheDoubleRuleOrWithAWordAcrossACellNoColumnsAreRecovered()
    {
        void Declines(List<TableSpan> spans, List<PdfPath> paths) =>
            Assert.DoesNotContain(Detect(spans, paths), PdfRuledTables.IsRealGrid);

        var (spans, paths) = DoubleRule("Total", "Units");
        Declines(spans, paths.GetRange(0, paths.Count - 1));
        Declines([spans[0], Moved(spans[1], w: 10), .. spans.Skip(2)], paths);
        Declines([.. spans.Take(5).Select(s => Moved(s, y: 48)), .. spans.Skip(5)], paths);
        Declines([Moved(spans[0], w: 17), Moved(spans[1], x: 16, w: 11), .. spans.Skip(2)], paths);

        var three = DoubleRule("Total", "Bunits", "Aunits");
        Declines([.. three.Spans, Word("Extra", 11, 55, 7, 6, 8)], three.Paths);
    }

    [Fact]
    public void APaintedGridThatIsATableAlreadyKeepsItsColumns()
    {
        var (spans, paths) = DoubleRule("Net 2", "R-4", "X?", "10%");
        var table = Assert.Single(Detect(spans, paths));
        Assert.Equal(9, table.ColCount);
        Assert.Equal(4, table.Rows.Count);
        Assert.All(table.Rows.Where(r => r.Cells.Count > 1), r => Assert.Equal("", r.Cells[1].Text));
    }

    // ── Wide ruled tables with merged cells ──────────────────────────────────

    private const double Cell = 20;

    private static (RuledGrid Table, List<TableSpan> Spans, List<PdfPath> Paths) Wide(
        int columns = 16, int[]? merged = null, double offset = 0, string word = "W")
    {
        merged ??= [1, 8, columns - 10, 1];
        var spans = new List<TableSpan>();
        var paths = new List<PdfPath>();
        for (int r = 0; r <= 3; r++) paths.Add(Line(0, offset + r * Cell, columns * Cell, offset + r * Cell));
        var table = new RuledGrid { ColCount = columns, Bbox = new OxRect(0, (float)offset, (float)(columns * Cell), 60) };
        for (int r = 0; r < 3; r++)
        {
            double y = offset + (2 - r) * Cell;
            int track = 0;
            var row = new RuledRow(false);
            foreach (int width in r == 1 ? merged : Enumerable.Repeat(1, columns))
            {
                var span = Word(word, track * Cell + 2, y + 2, 8, 8);
                spans.Add(span);
                row.Cells.Add(new RuledCell(word, false)
                {
                    Spans = [span], Colspan = width, Bbox = new OxRect((float)(track * Cell), (float)y, (float)(width * Cell), 20),
                });
                paths.Add(Line(track * Cell, y, track * Cell, y + Cell));
                track += width;
            }
            paths.Add(Line(track * Cell, y, track * Cell, y + Cell));
            table.Rows.Add(row);
        }
        return (table, spans, paths);
    }

    private static bool Certified((RuledGrid Table, List<TableSpan> Spans, List<PdfPath> Paths) grid) =>
        PdfRuledTables.CertifiesSourceSpannedTable(grid.Table, grid.Spans, grid.Paths.ConvertAll(p => new RuledPath(p)));

    [Fact]
    public void AMergedMiddleRowIsCertifiedOnlyWithEveryRuleDrawn()
    {
        Assert.True(Certified(Wide()));
        int rules = Wide().Paths.Count;
        for (int i = 0; i < rules; i++)
        {
            var grid = Wide();
            grid.Paths.RemoveAt(i);
            Assert.False(Certified(grid), $"certified without rule {i}");
        }
        var divided = Wide();
        divided.Paths.Add(Line(60, 20, 60, 40));
        Assert.False(Certified(divided));
    }

    [Fact]
    public void AWideTableHoldsExactlyTheWordsOnIt()
    {
        var invented = Wide();
        invented.Table.Rows[0].Cells[0].Spans.Add(Word("W", 2, 42, 8, 8));
        Assert.False(Certified(invented));
        var stray = Wide();
        stray.Spans.Add(Word("X", 2, 42, 8, 8));
        Assert.False(Certified(stray));
    }

    [Theory]
    [InlineData(15, false)]
    [InlineData(16, true)]
    [InlineData(18, true)]
    [InlineData(19, false)]
    public void OnlySixteenToEighteenColumnsAreCertified(int columns, bool certified) =>
        Assert.Equal(certified, Certified(Wide(columns)));

    [Fact]
    public void TheMiddleRowNeedsTwoMergedCells() => Assert.False(Certified(Wide(merged: [1, 14, 1])));

    [Fact]
    public void OnlyThinDarkUndashedRulesCloseACell()
    {
        static bool Closes(Action<PdfPath>? change = null, double from = 10, double to = 190, double at = 100)
        {
            var path = Line(0, 100, 200, 100);
            change?.Invoke(path);
            return PdfRuledTables.HasPaintedRule([new RuledPath(path)], false, (float)at, (float)from, (float)to);
        }
        Assert.True(Closes());
        Assert.True(Closes(p => p.StrokeColor = new OxColor(0.2f, 0.2f, 0.2f)));
        Assert.False(Closes(p => p.Dashed = true));
        Assert.False(Closes(p => p.StrokeColor = White));
        Assert.False(Closes(p => p.StrokeColor = new OxColor(1, 1, 0)));
        Assert.False(Closes(p => p.StrokeColor = new OxColor(0, 1, 0)));
        Assert.False(Closes(p => p.StrokeWidth = 3));
        Assert.False(Closes(to: 400));
        Assert.False(Closes(at: 120));
    }

    [Fact]
    public void APageWithNoOtherTableRecoversItsWideOne()
    {
        var page = new OxRect(0, 0, 612, 792);
        static RuledGrid? Recover((RuledGrid, List<TableSpan> Spans, List<PdfPath> Paths) grid, OxRect? bounds) =>
            PdfRuledTables.RecoverWideTable(grid.Spans, grid.Paths, TableDetectionConfig.Bordered(), () => bounds);

        var table = Recover(Wide(), page);
        Assert.NotNull(table);
        Assert.Equal(16, table.ColCount);
        Assert.Equal([1, 8, 6, 1], table.Rows[1].Cells.Select(c => c.Colspan));

        Assert.Null(Recover(Wide(), null));
        Assert.Null(Recover(Wide(), new OxRect(400, 0, 212, 792)));
        Assert.Null(Recover(Wide(word: "word"), page));
        var (first, second) = (Wide(), Wide(offset: 200));
        first.Spans.AddRange(second.Spans);
        first.Paths.AddRange(second.Paths);
        Assert.Null(Recover(first, page));
    }

    private static readonly string Rules = string.Concat(Enumerable.Repeat("0 0 m 10 0 l S\n", 21));

    [Theory]
    [InlineData("", "BT 0 g /F1 10 Tf (x) Tj ET", true)]
    [InlineData("q", "BT /F1 10 Tf (x) Tj ET Q", true)]
    [InlineData("", "BT 0.1 0.2 0.3 rg 0 Tr /F1 10 Tf (x) Tj ET", true)]
    [InlineData("", "BT 0.9 g /F1 10 Tf (x) Tj ET", false)]
    [InlineData("", "BT 0 1 0 rg /F1 10 Tf (x) Tj ET", false)]
    [InlineData("", "BT 3 Tr /F1 10 Tf (x) Tj ET", false)]
    [InlineData("", "BT /F2 10 Tf (x) Tj ET", false)]
    [InlineData("", "BT /F1 10 Tf", false)]
    [InlineData("", "0 0 m", false)]
    [InlineData("", "0 0 10 10 re f", false)]
    [InlineData("Q", "", false)]
    [InlineData("q", "", false)]
    [InlineData("/Span BMC", "", false)]
    [InlineData("/OC BMC", "EMC", false)]
    public void APageOfPlainStrokesAndDarkTextHidesNothing(string before, string after, bool plain) =>
        Assert.Equal(plain, PdfPlainPage.IsPlain(
            System.Text.Encoding.ASCII.GetBytes($"{before}\n{Rules}{after}\n"), font => font == "F1"));

    [Fact]
    public void AWideTableOfAPlainPageIsExtracted()
    {
        var grid = Wide();
        var content = new System.Text.StringBuilder();
        foreach (var path in grid.Paths)
            content.Append(System.Globalization.CultureInfo.InvariantCulture,
                $"{path.Operations[0].X1 + 50} {path.Operations[0].Y1 + 300} m {path.Operations[1].X1 + 50} {path.Operations[1].Y1 + 300} l S\n");
        foreach (var span in grid.Spans)
            content.Append(System.Globalization.CultureInfo.InvariantCulture,
                $"BT /F1 8 Tf 1 0 0 1 {span.Bbox.X + 52} {span.Bbox.Y + 303} Tm (W) Tj ET\n");

        static List<Table> Tables(string content) => new XRay.Content.Core.Extractor().Extract(
            XRay.Content.Core.ExtractInput.FromBytes(SyntheticPdf.OnePage(content).Build(), "application/pdf"),
            new XRay.Content.Core.ExtractionConfig()).Results[0].Tables;
        var table = Assert.Single(Tables(content.ToString()));
        Assert.All(table.Cells, row => Assert.Equal(16, row.Count));
        Assert.Equal(3, table.Cells.Count);
        Assert.Contains(table.RetainedGrid!.Cells, c => c.ColSpan == 8);
        Assert.Empty(Tables("0 0 10 10 re W n\n" + content));
    }

    // ── Closed grids of short texts ──────────────────────────────────────────

    private static readonly double[] EdgesX = [62.6, 205.9, 333.8, 528.3], EdgesY = [615.9, 636.7, 657.4, 678.1, 698.9];

    private static List<PdfPath> CellRules()
    {
        var rules = new List<PdfPath>();
        for (int r = 0; r < 4; r++)
            for (int c = 0; c < 3; c++)
            {
                double left = EdgesX[c], right = EdgesX[c + 1], bottom = EdgesY[r], top = EdgesY[r + 1];
                rules.AddRange([Line(left, top, right, top), Line(left, bottom, right, bottom),
                    Line(left, bottom, left, top), Line(right, bottom, right, top)]);
            }
        return rules;
    }

    private static int Tables(string[][] cells, List<PdfPath> rules)
    {
        var words = new List<TableSpan>();
        for (int r = 0; r < 4; r++)
            for (int c = 0; c < 3; c++)
                words.Add(Word(cells[r][c], EdgesX[c] + 5, EdgesY[3 - r] + 6, 100, 9));
        return PdfSpatialTables.DetectPageTables(words, rules, 1, TableDetectionConfig.Bordered()).Count;
    }

    [Fact]
    public void AGridDrawnClosedMayStartItsCellsInLowerCase()
    {
        string[][] cells =
        [
            ["Haushaltsgröße", "Bearbeitungszeit", "Hinweis"],
            ["1 Person", "ca. 6 Wochen", "bei vollständigen Unterlagen"],
            ["2–3 Personen", "ca. 7 Wochen", "–"],
            ["4 Personen und mehr", "ca. 8 Wochen", "Nachweise für jedes Mitglied"],
        ];
        Assert.Equal(1, Tables(cells, CellRules()));
        string[][] prose =
        [
            ["When the request", "reaches the office,", "it is logged,"],
            ["then a clerk", "reviews it,", "and the result"],
            ["is sent back", "to the applicant;", "after that,"],
            ["the file", "is archived;", "nothing else,"],
        ];
        Assert.Equal(0, Tables(prose, CellRules()));
    }

    [Fact]
    public void AGridWithoutOneSideOfACellKeepsTheLowerCaseSignal()
    {
        float[] x = [62.6f, 205.9f, 333.8f, 528.3f], y = [615.9f, 636.7f, 657.4f, 678.1f, 698.9f];
        var table = new RuledGrid { ColCount = 3 };
        var rules = new List<PdfPath>();
        for (int r = 3; r >= 0; r--)
        {
            var row = new RuledRow(r == 3);
            for (int c = 0; c < 3; c++)
            {
                row.Cells.Add(new RuledCell(c > 0 ? "ca. 6 Wochen" : "Person", r == 3) { Bbox = new OxRect(x[c], y[r], x[c + 1] - x[c], y[r + 1] - y[r]) });
                rules.Add(Line(x[c], y[r + 1], x[c + 1], y[r + 1]));
                rules.Add(Line(x[c], y[r], x[c + 1], y[r]));
                rules.Add(Line(x[c], y[r], x[c], y[r + 1]));
                rules.Add(Line(x[c + 1], y[r], x[c + 1], y[r + 1]));
            }
            table.Rows.Add(row);
        }
        Assert.True(PdfRuledTables.LooksLikeProse(table));
        Assert.False(PdfRuledTables.LooksLikeProse(table, closedGrid: true));
        Assert.True(PdfRuledTables.EveryCellClosed(table, rules.ConvertAll(p => new RuledPath(p))));
        // Each neighbour draws the side once.
        Assert.Equal(2, rules.RemoveAll(p => p.Operations[0].X1 == x[2] && p.Operations[1].X1 == x[2] && p.Operations[0].Y1 == y[2]));
        Assert.False(PdfRuledTables.EveryCellClosed(table, rules.ConvertAll(p => new RuledPath(p))));
    }
}
