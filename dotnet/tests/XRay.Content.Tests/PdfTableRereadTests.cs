using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using XRay.Content.Core;
using XRay.Content.Internal.Pdf;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>
/// The page's own text beside a table that was read differently from it. Cases follow `native/table.rs`,
/// `native/table/source_members/tests.rs`, `structure/assembly.rs` and `document/tables/source_ownership/*_tests.rs`.
/// </summary>
public class PdfTableRereadTests
{
    private const float Size = 8.966376f;

    private static SegmentData Segment(string text, float x, float y, float width, bool bold = false) =>
        new() { Text = text, X = x, Y = y, Width = width, Height = Size, FontSize = Size, BaselineY = y, IsBold = bold };

    private static PdfParagraph Paragraph(params SegmentData[] lines)
    {
        var paragraph = new PdfParagraph { DominantFontSize = Size };
        foreach (var s in lines) paragraph.Lines.Add(new PdfLine { Segments = [s], BaselineY = s.Y, DominantFontSize = Size });
        return paragraph;
    }

    private static TableSpan Word(string text, double x, double y, double width, double height = Size, bool marked = false) =>
        new() { Text = text, Bbox = new PathRect(x, y, width, height), FontSize = Size, IsMarked = marked };

    private static string Text(PdfParagraph p) => PdfStructure.ParagraphPlainText(p);

    // ── Decimals of ruled columns read as one word ───────────────────────────

    private static (List<RuledCell> Cells, List<OxTextChar> Glyphs, List<PdfPath> Paths) Joined()
    {
        var cells = new List<RuledCell>
        {
            new("0.2160.338", false) { Bbox = new OxRect(0, 0, 10, 10), Spans = [Word("0.2160.338", 1, 2, 15, 4)] },
            new("", false) { Bbox = new OxRect(10, 0, 10, 10) },
        };
        var glyphs = new[] { "0.216", "0.338" }.SelectMany((value, column) => value.Select((c, i) => new OxTextChar
        {
            Char = c, OriginX = column * 10 + i + 1, OriginY = 2, Bbox = new OxRect(column * 10 + i + 1, 2, 1, 4), Mcid = 7,
        })).ToList();
        return (cells, glyphs, [Divider(10)]);
    }

    private static PdfPath Divider(double x)
    {
        var path = new PdfPath { Bbox = new PathRect(x, 0, 0, 10), Stroked = true, StrokeWidth = 1 };
        path.Operations.Add(PathOp.MoveTo(x, 0));
        path.Operations.Add(PathOp.LineTo(x, 10));
        return path;
    }

    [Fact]
    public void JoinedDecimalsAreSharedOutOverTheRulesBetweenThem()
    {
        var (cells, glyphs, paths) = Joined();
        Assert.Equal(["0.216", "0.338"], PdfRuledDecimalRows.Split(cells, 0, glyphs, paths)!.Select(w => w.Text));
        Assert.Null(PdfRuledDecimalRows.Split(cells, 0, glyphs, []));

        glyphs[7].Mcid = 8;
        Assert.Null(PdfRuledDecimalRows.Split(cells, 0, glyphs, paths));
        glyphs[7].Mcid = 7;
        foreach (var glyph in glyphs.Skip(5)) (glyph.OriginY, glyph.Bbox) = (5, new OxRect(glyph.Bbox.X, 5, 1, 4));
        Assert.Null(PdfRuledDecimalRows.Split(cells, 0, glyphs, paths));
    }

    [Fact]
    public void OnlyARowThatIsNoHeaderAndHasEmptyCellsBesideItIsRepaired()
    {
        static List<string> Restore(Action<RuledGrid>? change = null)
        {
            var (cells, glyphs, paths) = Joined();
            var table = new RuledGrid { ColCount = 2, Rows = [new RuledRow(false) { Cells = cells }] };
            change?.Invoke(table);
            PdfRuledDecimalRows.Restore(table, () => glyphs, paths);
            Assert.Equal(cells[1].Text == "0.338", table.Moved is not null);
            return cells.ConvertAll(c => c.Text);
        }
        Assert.Equal(["0.216", "0.338"], Restore());
        Assert.Equal("0.2160.338", Restore(t => t.Rows[0].IsHeader = true)[0]);
        Assert.Equal("0.2160.338", Restore(t => t.Rows[0].Cells[1].Text = "x")[0]);
        Assert.Equal("0.2160.338", Restore(t => t.Rows[0].Cells[1].Colspan = 2)[0]);
    }

    // ── Their text on the page ───────────────────────────────────────────────

    private static Table Sharing(string text, OxRect box, string[] parts, bool oneRun = false) => new()
    {
        Cells = [[.. parts]], PageNumber = 1, BoundingBox = new BoundingBox { X0 = 0, Y0 = 0, X1 = 1000, Y1 = 1000 },
        SourceReread = new() { Moved = { new(text, box, [.. parts], oneRun) } },
    };

    private static string Left(List<SegmentData> page, params Table[] tables) =>
        string.Join("|", PdfTableSources.WithoutMoved([page], [[.. tables]])[0].Select(s => s.Text));

    [Fact]
    public void ASharedOutTextLeavesThePageOnlyWholeAndForOneTable()
    {
        var box = new OxRect(445, 640, 10, Size);
        List<SegmentData> page = [Segment("other", 100, 640, 20), Segment("1.5", 445, 640, 4), Segment("2.5", 449, 640, 6)];
        Table Owner() => Sharing("1.52.5", box, ["1.5", "2.5"]);
        Assert.Equal("other", Left(page, Owner()));

        Assert.Equal("other|1.5", Left(page[..2], Owner()));
        Assert.Equal("other|1.5|2.5|2.5", Left([.. page, page[2]], Owner()));
        Assert.Equal("other|1.5|2.5", Left(page, Owner(), Owner()));

        // The table no longer prints the parts, or another one prints the text as it stands.
        var rewritten = Owner();
        rewritten.Cells = [["1.5"]];
        Assert.Equal("other|1.5|2.5", Left(page, rewritten));
        var other = new Table { Cells = [["2.5"]], SourceRuns = [new("2.5", new OxRect(449, 640, 6, Size), Size, false, false, 1, "2.5")] };
        Assert.Equal("other|1.5|2.5", Left(page, Owner(), other));
    }

    [Fact]
    public void DecimalsDrawnAsOneTextAreTakenFromThePage()
    {
        static RuledGrid Grid(bool marked = false, double second = 0) => new()
        {
            ColCount = 2,
            Rows = [new RuledRow(false) { Cells =
            [
                new("0.216", false) { Bbox = new OxRect(0, 0, 10, 12), Spans = [Word("0.216", 1, 2, 5, 8, marked)] },
                new("0.338", false) { Bbox = new OxRect(10, 0, 10, 12), Spans = [Word("0.338", 11, 2 + second, 5, 8, marked)] },
            ] }],
        };
        var moved = Assert.Single(PdfTableSources.CaptureReread(Grid())!.Moved);
        Assert.Equal("0.2160.338", moved.Text);
        Assert.Null(PdfTableSources.CaptureReread(Grid(marked: true)));
        Assert.Null(PdfTableSources.CaptureReread(Grid(second: 1)));

        var table = Sharing(moved.Text, moved.Box, ["0.216", "0.338"], oneRun: true);
        Assert.Equal("", Left([Segment("0.2160.338", 1, 2, 15)], table));
        Assert.Equal("0.2160.338", Left([Segment("0.2160.338", 1.2f, 2, 15)], table));
    }

    [Fact]
    public void JoinedDecimalsAreExtractedOnce()
    {
        var content = new StringBuilder();
        foreach (int y in new[] { 600, 620, 640, 660, 680 }) content.Append(CultureInfo.InvariantCulture, $"100 {y} m 340 {y} l S\n");
        foreach (int x in new[] { 100, 180, 260, 300, 340 }) content.Append(CultureInfo.InvariantCulture, $"{x} 600 m {x} 680 l S\n");
        string[][] rows = [["Name", "Code", "Low", "High"], ["North", "A1", "0.114", "0.225"], ["South", "B2", "", ""], ["West", "C3", "0.331", "0.447"]];
        int[] at = [105, 185, 265, 305];
        for (int r = 0; r < 4; r++)
            for (int c = 0; c < 4; c++)
                content.Append(CultureInfo.InvariantCulture, $"BT /F1 10 Tf 1 0 0 1 {at[c]} {666 - 20 * r} Tm ({rows[r][c]}) Tj ET\n");
        // Two values with no space of their own, the second pushed over the rule: 12 points of text in a 23.9 point run.
        content.Append("BT /F1 10 Tf 1 0 0 1 275.5 626 Tm (0.2160.338) Tj ET\n");
        var result = new Extractor().Extract(
            ExtractInput.FromBytes(SyntheticPdf.OnePage(content.ToString()).Build(), "application/pdf"),
            new ExtractionConfig { OutputFormat = OutputFormat.Markdown }).Results[0];
        Assert.Equal(["South", "B2", "0.216", "0.338"], Assert.Single(result.Tables!).Cells[2]);
        Assert.DoesNotContain("0.2160.338", result.Content);
    }

    // ── Lines of a recovered table ───────────────────────────────────────────

    private static readonly BoundingBox Box = new() { X0 = 10, Y0 = 90, X1 = 110, Y1 = 120 };

    private static RuledCell Limited() => new("Technology Limited", false)
    {
        Bbox = new OxRect(10, 90, 100, 30), Spans = [Word("Technology", 20, 100, 45), Word(" Limited", 70, 100, 30)],
    };

    private static Table Recovered(bool newRoute = false) => new()
    {
        Cells = [["Technology Limited"]], PageNumber = 1, BoundingBox = Box,
        SourceReread = new() { Lines = PdfTableSources.LinesOf(Limited(), 1)!, IsNewRoute = newRoute },
    };

    private static List<PdfParagraph> Reconcile(List<SegmentData> segments, List<PdfParagraph> page, params Table[] tables)
    {
        PdfTableSources.Reconcile([page], [segments], [[.. tables]]);
        return page;
    }

    [Fact]
    public void ALineOfARecoveredCellIsAllOfItsText()
    {
        var line = Assert.Single(PdfTableSources.LinesOf(Limited(), 1)!);
        Assert.Equal("Technology Limited", line.Text);
        var small = Limited();
        small.Spans[1].FontSize = 5;
        Assert.Null(PdfTableSources.LinesOf(small, 1));
        var outside = Limited();
        outside.Bbox = new OxRect(10, 90, 80, 30);
        Assert.Null(PdfTableSources.LinesOf(outside, 1));
    }

    [Fact]
    public void OnlyWholeLinesOfARecoveredTableAreTakenFromTheText()
    {
        SegmentData[] exact = [Segment("T", 20, 100, 5), Segment("echnology Limited", 25, 100, 75)];
        static PdfParagraph Of(params SegmentData[] line) =>
            new() { Lines = [new PdfLine { Segments = [.. line], BaselineY = line[0].Y }] };
        Assert.Empty(Reconcile([.. exact], [Of(exact)], Recovered()));

        SegmentData[] words = [exact[0], Segment("echnologyLimited", 25, 100, 75)];
        Assert.Single(Reconcile([.. words], [Of(words)], Recovered()));
        Assert.Single(Reconcile([.. exact, Segment("Outside", 99, 100, 10)], [Of(exact)], Recovered()));
        SegmentData[] tagged = [Segment("T", 20, 100, 5), exact[1]];
        tagged[0].AssignedRole = 2;
        Assert.Single(Reconcile([.. tagged], [Of(tagged)], Recovered()));
    }

    [Fact]
    public void AParagraphLosesOnlyTheRecoveredLinesAtItsEnd()
    {
        SegmentData header = Segment("Fee header", 20, 130, 40), total = Segment("Technology Limited", 20, 100, 80);
        var mixed = Paragraph(header, total);
        Assert.Equal("Fee header", Text(Assert.Single(Reconcile([header, total], [mixed], Recovered()))));
        Assert.Equal(2, mixed.WordCount);
        Assert.Equal((20f, 130f, 60f, 130f + Size), mixed.BlockBbox);

        Assert.Equal("Technology Limited Fee header",
            Text(Assert.Single(Reconcile([header, total], [Paragraph(total, header)], Recovered()))));
        var heading = Paragraph(total);
        heading.HeadingLevel = 2;
        Assert.Single(Reconcile([total], [heading], Recovered()));
        Assert.Equal(2, Reconcile([total], [Paragraph(total), Paragraph(total)], Recovered()).Count);
        Assert.Single(Reconcile([total], [Paragraph(Segment("Technology Limited", 24, 100, 80))], Recovered()));
    }

    [Theory]
    [InlineData(11.0, 20.0, true)]
    [InlineData(10.0, 20.0, false)]
    [InlineData(5.0, 20.0, false)]
    [InlineData(11.0, double.PositiveInfinity, false)]
    [InlineData(20.0, 11.0, false)]
    [InlineData(null, null, false)]
    public void BesideASecondTableOnlyANewRecoveredOneThatLiesClearCounts(double? left, double? right, bool counts)
    {
        static BoundingBox At(double x0, double x1) => new() { X0 = x0, Y0 = 0, X1 = x1, Y1 = 10 };
        var recovered = Recovered(newRoute: true);
        recovered.BoundingBox = At(0, 10);
        var other = new Table { BoundingBox = left is { } l ? At(l, right!.Value) : null };
        Assert.Equal(counts ? recovered : null, PdfTableSources.RecoveredTable([other, recovered]));
        Assert.Equal(counts ? recovered : null, PdfTableSources.RecoveredTable([recovered, other]));

        other.SourceRuns = [];
        Assert.Null(PdfTableSources.RecoveredTable([recovered, other]));
        other.SourceRuns = null;
        recovered.SourceReread!.IsNewRoute = false;
        Assert.Null(PdfTableSources.RecoveredTable([recovered, other]));
        Assert.Equal(recovered, PdfTableSources.RecoveredTable([recovered]));
    }

    // ── The line over the labels of a recovered table ────────────────────────

    private static List<PdfParagraph> Band()
    {
        static PdfParagraph Of(string text, float x, float y, float width, bool bold)
        {
            var paragraph = Paragraph(Segment(text, x, y, width, bold));
            if (bold) paragraph.HeadingLevel = 2;
            return paragraph;
        }
        return [Of("Name", 10, 80, 10, true), Of("Companies:", 10, 100, 135, false), Of("Background", 60, 80, 10, true), Of("Ownership", 120, 80, 10, true)];
    }

    [Fact]
    public void TheIntroducingLineComesBeforeTheLabelsOfEveryColumn()
    {
        List<(float, float)> tracks = [(0, 40), (50, 100), (110, 150)];
        var bounds = new BoundingBox { X0 = 0, Y0 = 0, X1 = 150, Y1 = 75 };
        var total = Segment("Total", 5, 20, 20);
        Table Table() => new()
        {
            Cells = [["Total"]], PageNumber = 1, BoundingBox = bounds,
            SourceReread = new() { Tracks = tracks, Lines = { new("Total", new OxRect(5, 20, 20, Size), Size, false, false, 1, "Total") } },
        };
        Assert.Equal(["Companies:", "Name", "Background", "Ownership"], Reconcile([total], Band(), Table()).Select(Text));
        // Without a line of the table found on the page nothing shows that the table is drawn there.
        Assert.Equal("Name", Text(Reconcile([], Band(), Table())[0]));

        Assert.True(PdfTableSources.IsHeaderBand(Band(), tracks, bounds));
        foreach (var change in new Action<List<PdfParagraph>>[]
        {
            p => p.RemoveAt(3),
            p => p[3].Lines[0].Segments[0].X = 65,
            p => p[0].Lines.Add(p[2].Lines[0]),
            p => p.Add(Paragraph(Segment("Other body text", 10, 120, 40))),
        })
        {
            var page = Band();
            change(page);
            Assert.False(PdfTableSources.IsHeaderBand(page, tracks, bounds));
        }
    }

    // ── Rules that cannot be a table, and pages read whole ───────────────────

    private static PdfPath Rule(double x0, double y0, double x1, double y1)
    {
        var path = new PdfPath { Bbox = new PathRect(x0, y0, x1 - x0, y1 - y0), Stroked = true, StrokeWidth = 1 };
        path.Operations.Add(PathOp.MoveTo(x0, y0));
        path.Operations.Add(PathOp.LineTo(x1, y1));
        return path;
    }

    [Fact]
    public void AFewHorizontalRulesCannotBoundACell()
    {
        var bordered = TableDetectionConfig.Bordered();
        List<PdfPath> rules = [Rule(20, 380, 280, 380), Rule(20, 20, 280, 20)];
        Assert.True(PdfSpatialTables.CannotBoundACell([], bordered));
        Assert.True(PdfSpatialTables.CannotBoundACell(rules, bordered));
        Assert.False(PdfSpatialTables.CannotBoundACell([.. rules, Rule(100, 30, 100, 370)], bordered));
        Assert.False(PdfSpatialTables.CannotBoundACell([.. rules, Rule(20, 310, 280, 310), Rule(20, 230, 280, 230)], bordered));
    }

    private static byte[] Deflate(byte[] content)
    {
        using var stream = new MemoryStream();
        using (var zlib = new ZLibStream(stream, CompressionLevel.Optimal, leaveOpen: true)) zlib.Write(content);
        return stream.ToArray();
    }

    [Fact]
    public void AStreamIsWholeWhenItsContentIsAllOfIt()
    {
        byte[] content = "0 0 m 1 1 l S"u8.ToArray(), raw = Deflate(content);
        Assert.True(PdfPlainPage.IsWhole(content, content, false));
        Assert.False(PdfPlainPage.IsWhole(content, "0 0 m 1 1 l T"u8, false));
        Assert.True(PdfPlainPage.IsWhole(raw, content, true));
        Assert.False(PdfPlainPage.IsWhole(raw, content.AsSpan(..^2), true));
        Assert.False(PdfPlainPage.IsWhole(raw, "0 0 m 1 1 l T"u8, true));
        Assert.False(PdfPlainPage.IsWhole([.. raw, .. "garbage"u8], content, true));
        Assert.False(PdfPlainPage.IsWhole(raw.AsSpan(..^2), content, true));
    }

    [Theory]
    [InlineData("", "", "", false, true)]
    [InlineData("", "", "", true, true)]
    [InlineData("/CropBox[0 0 612 792]", "", "", false, true)]
    [InlineData("/CropBox[0 0 300 300]", "", "", false, false)]
    [InlineData("/Annots[]", "", "", false, false)]
    [InlineData("/Group<</S/Transparency>>", "", "", false, false)]
    [InlineData("/UserUnit 2", "", "", false, false)]
    [InlineData("/Rotate 90", "", "", false, false)]
    [InlineData("", "/ExtGState<</G<</CA 0>>>>", "", false, false)]
    [InlineData("", "/ColorSpace<</C/DeviceGray>>", "", false, false)]
    [InlineData("", "/Properties<<>>", "", false, false)]
    [InlineData("", "", "/DecodeParms<<>>", false, false)]
    public void APageIsPlainOnlyWithNothingThatCouldHideAPart(string page, string resources, string stream, bool flate, bool plain) =>
        Assert.Equal(plain, Bounds(page, resources, stream, flate));

    [Fact]
    public void ACompositeFontOrAnArrayOfContentsOrALongPageIsNotPlain()
    {
        Assert.False(Bounds(font: "Type0"));
        Assert.False(Bounds(contents: "[5 0 R]"));
        Assert.True(Bounds(flate: true, padding: 32 * 1024));
        Assert.False(Bounds(padding: 64 * 1024));
        Assert.False(Bounds(flate: true, padding: 64 * 1024));
    }

    private static bool Bounds(
        string page = "", string resources = "", string stream = "", bool flate = false, string font = "Type1", string contents = "5 0 R", int padding = 0)
    {
        var content = new StringBuilder().Insert(0, "0 0 m 10 0 l S\n", 21).Append("BT /F1 10 Tf (x) Tj ET\n");
        var random = new Random(1);
        for (int length = 0; length < padding; length += 63)
            content.Append("% ").Append(Convert.ToHexString(Enumerable.Range(0, 30).Select(_ => (byte)random.Next(256)).ToArray())).Append('\n');
        var pdf = new SyntheticPdf();
        pdf.Add("<</Type/Catalog/Pages 2 0 R>>");
        pdf.Add("<</Type/Pages/Kids[3 0 R]/Count 1>>");
        pdf.Add($"<</Type/Page/Parent 2 0 R/MediaBox[0 0 612 792]/Resources<</Font<</F1 4 0 R>>{resources}>>/Contents {contents}{page}>>");
        pdf.Add($"<</Type/Font/Subtype/{font}/BaseFont/Helvetica>>");
        pdf.AddStream(stream, content.ToString(), flate);
        var bounds = PdfPlainPage.Bounds(PdfDocument.Open(pdf.Build()), 0);
        if (bounds is { } b) Assert.Equal((612f, 792f), (b.Width, b.Height));
        return bounds is not null;
    }
}
