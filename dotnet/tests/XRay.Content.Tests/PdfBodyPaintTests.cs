using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using XRay.Content.Internal.Pdf;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Content;
using XRay.Content.Internal.PdfOxide.Text;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>Rows read from the order a page paints its text and rules in. From `document/tables/body_paint_tests.rs`.</summary>
public class PdfBodyPaintTests
{
    private static readonly TableDetectionConfig Config = TableDetectionConfig.Bordered();

    /// <summary>Three records of three cells, each one text object followed by its two column rules.</summary>
    private static string Body(string extra = "", bool splitRow = false)
    {
        var content = new StringBuilder("0 80 m 200 80 l S\n");
        int stock = 1;
        foreach (var (low, high) in new[] { (60, 80), (40, 60), (20, 40) })
        {
            content.Append(CultureInfo.InvariantCulture, $"BT /F1 8 Tf 10 {low} Td (Stock {stock}) Tj 50 0 Td (20.2) Tj ");
            content.Append(splitRow && stock == 1 ? "ET BT /F1 8 Tf 150 60 Td (30.3) Tj" : "90 0 Td (30.3) Tj").Append(" ET\n");
            foreach (int x in new[] { 50, 120 }) content.Append(CultureInfo.InvariantCulture, $"{x} {low} m {x} {high} l S\n");
            stock++;
        }
        return content.Append("0 16 m 200 16 l S 50 16 m 50 20 l S 120 16 m 120 20 l S\n").Append(extra).ToString();
    }

    private static PdfDocument Open(string content) => PdfDocument.Open(SyntheticPdf.OnePage(content).Build());

    private static List<PdfBodyPaint.Paint>? Events(string content)
    {
        var doc = Open("");
        var resources = doc.Pages[0].Get("Resources")!;
        return PdfBodyPaint.Events(
            OxContentParser.ParseContentStream(Encoding.Latin1.GetBytes(content)), OxPageExtractor.NewGlyphExtractor(doc, 0, resources));
    }

    private static List<PdfBodyPaint.Glyph> Glyphs(params (string Text, float X, float Y)[] runs) => runs.SelectMany(run => run.Text.Select((c, i) =>
        new PdfBodyPaint.Glyph(new OxTextChar
        {
            Char = c, Bbox = new OxRect(run.X + i * 3f, run.Y, 3f, 8f), FontSize = 8f, OriginX = run.X + i * 3f, OriginY = run.Y,
            AdvanceWidth = 3f, RenderedAdvance = 3f,
        }, 0))).ToList();

    private static PdfBodyPaint.Paint Line(float x, float y, float endX, float endY) =>
        new(null, new PdfBodyPaint.Rule(new OxPoint(x, y), new OxPoint(endX, endY)));

    /// <summary>A page of a labelled table with four columns, and the grid of two columns and two rows it is read as.</summary>
    private static (List<PdfBodyPaint.Paint> Events, RuledGrid Ordinary) Collapsed()
    {
        var events = PdfBodyPaint.ReadPage(Open(Body()), 0)!;
        for (int i = 0; i < events.Count; i++)
        {
            if (events[i].Line is { } rule && rule.Start.X == 120f && rule.End.X == 120f)
                events[i] = Line(100f, rule.Start.Y, 100f, rule.End.Y);
            else if (events[i].Text is { } text)
                text.AddRange(Glyphs(("40.4", 110f, text[0].Char.OriginY)));
        }
        events.InsertRange(0,
        [
            new(Glyphs(("Stock", 10, 91), ("Activity", 55, 91), ("(annual)", 55, 84), ("Other", 108, 91), ("Take", 150, 91), ("(%)", 150, 84)), null),
            Line(0, 100, 200, 100),
        ]);
        events.InsertRange(3, [Line(50, 80, 50, 100), Line(100, 80, 100, 100), Line(130, 80, 130, 100)]);
        foreach (float y in new[] { 60f, 40f, 20f, 16f })
        {
            int at = events.FindIndex(e => e.Line is { } r && r.Start.X == 100f && r.Start.Y == y);
            events.Insert(at + 1, Line(130, y, 130, y == 16f ? 20 : y + 20));
        }
        static RuledRow Row(params string[] cells) => new(false) { Cells = cells.Select(c => new RuledCell(c, false)).ToList() };
        return (events, new RuledGrid
        {
            Rows = { Row("Activity (annual)", "Other"), Row("20.2\n20.2\n20.2", "40.4\n40.4\n40.4") }, ColCount = 2, Bbox = new OxRect(0, 16, 200, 84),
        });
    }

    private static List<PdfBodyPaint.Glyph> TextAt(List<PdfBodyPaint.Paint> events, float y) =>
        events.First(e => e.Text is { } t && t[0].Char.OriginY == y).Text!;

    private static string[] Texts(RuledRow row) => row.Cells.Select(c => c.Text).ToArray();

    [Fact]
    public void ARecordIsTheTextObjectItsRulesFollow()
    {
        var events = PdfBodyPaint.ReadPage(Open(Body(@"BT /F1 8 Tf 10 60 Td (\(1\)) Tj 140 0 Td (\(2\)) Tj ET")), 0)!;
        var (body, _) = PdfBodyPaint.LocateBody(events)!.Value;
        Assert.Equal(3, body.ColCount);
        Assert.False(body.HasHeader);
        Assert.Equal([["Stock 1", "20.2", "30.3"], ["Stock 2", "20.2", "30.3"], ["Stock 3", "20.2", "30.3"]], body.Rows.Select(Texts));
    }

    [Fact]
    public void ACollapsedBodyIsReplacedByItsRecords()
    {
        var (events, ordinary) = Collapsed();
        Assert.True(PdfBodyPaint.MayBeCollapsed(ordinary));
        var table = PdfBodyPaint.Replacement(events, Config, ordinary)!;
        Assert.Equal(4, table.ColCount);
        Assert.True(table.HasHeader);
        Assert.Equal(ordinary.Bbox, table.Bbox);
        Assert.Equal(["Stock", "Activity (annual)", "Other", "Take (%)"], Texts(table.Rows[0]));
        Assert.Equal(["Stock 1", "20.2", "40.4", "30.3"], Texts(table.Rows[1]));
        Assert.Equal([0.0, 50.0, 100.0, 130.0, 200.0], table.ColumnBoundaries!);
    }

    [Theory]
    [InlineData(60f, "(2)", 180f, 60f)]  // a callout beside a record, in its text object
    [InlineData(91f, "(1)", 180f, 91f)]  // and beside the labels
    [InlineData(60f, "(2)", 186f, 62f)]  // one set higher, far from the cell
    public void ACalloutInTheSameTextObjectIsNoPartOfACell(float line, string note, float x, float y)
    {
        var (events, ordinary) = Collapsed();
        TextAt(events, line).AddRange(Glyphs((note, x, y)));
        Assert.Null(PdfBodyPaint.Replacement(events, Config, ordinary));
    }

    [Theory]
    [InlineData(190f, 60f)]
    [InlineData(180f, 64f)]
    [InlineData(180f, 62f)]
    public void ARaisedMarkerDoesNotTieACalloutToTheCell(float x, float y)
    {
        var (events, ordinary) = Collapsed();
        TextAt(events, 60f).AddRange(Glyphs(("3", 168f, 62f)));
        Assert.NotNull(PdfBodyPaint.Replacement(events, Config, ordinary));
        TextAt(events, 60f).AddRange(Glyphs(("(2)", x, y)));
        Assert.Null(PdfBodyPaint.Replacement(events, Config, ordinary));
    }

    [Fact]
    public void TheGridHasToHoldTheSameValuesInTheSamePlace()
    {
        var (events, ordinary) = Collapsed();
        TextAt(events, 40f).First(g => g.Char.Char == '0' && g.Char.OriginX is >= 60f and < 100f).Char.Char = '1';
        ordinary.Rows[1].Cells[0].Text = "20.2\n21.2\n20.2";
        Assert.NotNull(PdfBodyPaint.Replacement(events, Config, ordinary));

        ordinary.Rows[1].Cells[0].Text = "21.2\n20.2\n20.2";
        Assert.Null(PdfBodyPaint.Replacement(events, Config, ordinary));

        ordinary.Rows[1].Cells[0].Text = "20.2\n21.2\n20.2";
        ordinary.Bbox = new OxRect(0, 116, 200, 84);
        Assert.Null(PdfBodyPaint.Replacement(events, Config, ordinary));
    }

    [Fact]
    public void OtherTextOnTheTableLeavesTheGridAlone()
    {
        var (events, ordinary) = Collapsed();
        events.Add(new(Glyphs(("(1)", 170f, 60f)), null));
        Assert.Null(PdfBodyPaint.Replacement(events, Config, ordinary));

        (events, ordinary) = Collapsed();
        var labels = events[0].Text!;
        var second = labels.FindAll(g => g.Char.OriginY == 84f);
        labels.RemoveAll(g => g.Char.OriginY == 84f);
        events.Insert(1, new(second, null));
        Assert.Null(PdfBodyPaint.Replacement(events, Config, ordinary));
    }

    [Fact]
    public void ARecordShownInTwoTextObjectsIsNotRead()
    {
        Assert.Null(PdfBodyPaint.LocateBody(PdfBodyPaint.ReadPage(Open(Body(splitRow: true)), 0)!));

        string content = Body();
        int at = content.IndexOf("ET\n50 60", System.StringComparison.Ordinal);
        Assert.Null(PdfBodyPaint.LocateBody(Events(content.Insert(at + 3, @"BT /F1 8 Tf 150 60 Td (\(1\)) Tj ET "))!));
    }

    [Theory]
    [InlineData("0 0 10 10 re W n")]
    [InlineData("/Im1 Do")]
    [InlineData("Q")]
    [InlineData("q")]
    [InlineData("BT 3 Tr ET")]
    [InlineData("/P <</MCID 0>> BDC EMC")]
    [InlineData("/Gs1 gs")]
    public void PaintThatCouldBeHiddenIsNotRead(string extra) => Assert.Null(PdfBodyPaint.ReadPage(Open(Body(extra)), 0));

    [Fact]
    public void AGridOfNoCandidateIsNotLookedInto()
    {
        var (_, ordinary) = Collapsed();
        ordinary.Rows[1].Cells[0].Text = "20.2\n20.2";
        Assert.False(PdfBodyPaint.MayBeCollapsed(ordinary));
        ordinary.Rows[1].Cells[0].Text = "20.2\n20.2\n20.2";
        ordinary.Rows[1].Cells[1].Colspan = 2;
        Assert.False(PdfBodyPaint.MayBeCollapsed(ordinary));
    }

    [Theory]
    [InlineData("", "30.3 3")]
    [InlineData(" (4) Tj", "30.3 34")]
    [InlineData(" [(4)] TJ", "30.3 34")]
    [InlineData(" [0 (4)] TJ", "30.3 34")]
    [InlineData(" [(4) 0 (5)] TJ", "30.3 345")]
    [InlineData(" 1 0 0 1 179 62 Tm (4) Tj", null)]
    [InlineData(" 7 0 Td (4) Tj", null)]
    public void RaisedTextFollowsOnlyInItsOwnRun(string suffix, string? expected) =>
        Assert.Equal(expected, Cell($"(3) Tj{suffix}"));

    [Theory]
    [InlineData("(3) Tj [-300 (4)] TJ")]
    [InlineData("[(3) -300 (4)] TJ")]
    [InlineData("[(3) -300] TJ (4) Tj")]
    [InlineData("(3) Tj [-100 -200 (4)] TJ")]
    [InlineData("(3) Tj [-300] TJ (4) Tj")]
    public void ADisplacementInATextArrayStartsARun(string raised) => Assert.Null(Cell(raised));

    private static string? Cell(string raised)
    {
        var paint = Assert.Single(Events($"BT /F1 8 Tf 1 0 0 1 150 60 Tm (30.3) Tj 1 0 0 1 172 62 Tm {raised} ET")!);
        return PdfBodyPaint.RowFrom(paint.Text!, [], 60f, 80f)?.Cells[0].Text;
    }

    [Theory]
    [InlineData("1 0 0 1 153 60 Tm (4) Tj")]
    [InlineData("3 0 Td (4) Tj")]
    [InlineData("3 0 TD (4) Tj")]
    [InlineData("T* (4) Tj")]
    [InlineData("(4) '")]
    [InlineData("0 0 (4) \"")]
    [InlineData("2 Ts (4) Tj")]
    [InlineData("q 1 0 0 1 3 0 cm (4) Tj Q")]
    [InlineData("q Q (4) Tj")]
    public void MovingThePenStartsARun(string between)
    {
        var text = Assert.Single(Events($"BT /F1 8 Tf 1 0 0 1 150 60 Tm (3) Tj {between} ET")!).Text!;
        Assert.Equal("34", string.Concat(text.Select(g => g.Char.Char)));
        Assert.NotEqual(text[0].Run, text[1].Run);
    }

    /// <summary>A page whose rules run between its columns only, five columns and four records.</summary>
    private static string RuledPage(bool replaceable)
    {
        int[] axes = [120, 220, 320, 420];
        string[] labels = ["Stock", "Annual", "Estimated", "Combined", "Share"];
        var c = new StringBuilder("BT /F1 10 Tf 1 0 0 1 50 706 Tm (Stock) Tj");
        for (int i = 0; i < 4; i++) c.Append(CultureInfo.InvariantCulture, $" 1 0 0 1 {axes[i] + 10} 706 Tm ({labels[i + 1]}) Tj");
        c.Append(" ET\n40 720 m 500 720 l S\n40 700 m 500 700 l S\n");
        void Dividers(int low, int high) { foreach (int x in axes) c.Append(CultureInfo.InvariantCulture, $"{x} {low} m {x} {high} l S\n"); }
        Dividers(700, 720);
        for (int r = 0; r < 4; r++)
        {
            int low = 680 - 20 * r;
            c.Append(CultureInfo.InvariantCulture, $"BT /F1 10 Tf 1 0 0 1 50 {low + 6} Tm (Bay {r + 1}) Tj");
            for (int i = 0; i < 4; i++) c.Append(CultureInfo.InvariantCulture, $" 1 0 0 1 {axes[i] + 10} {low + 6} Tm ({r + 1}{i}.5) Tj");
            c.Append(" ET\n");
            if (!replaceable && r == 1) c.Append("0 0 m 1 1 l 2 2 l S\n");
            Dividers(low, low + 20);
        }
        c.Append("40 616 m 500 616 l S\n");
        Dividers(616, 620);
        return c.ToString();
    }

    [Fact]
    public void APageWithRulesBetweenItsColumnsOnlyKeepsItsRecords()
    {
        static List<List<string>> Read(bool replaceable)
        {
            var input = XRay.Content.Core.ExtractInput.FromBytes(SyntheticPdf.OnePage(RuledPage(replaceable)).Build(), "application/pdf");
            var result = new XRay.Content.Core.Extractor().Extract(input, new XRay.Content.Core.ExtractionConfig());
            return Assert.Single(result.Results[0].Tables!).Cells;
        }

        var cells = Read(replaceable: true);
        Assert.Equal(5, cells.Count);
        Assert.Equal(["Stock", "Annual", "Estimated", "Combined", "Share"], cells[0]);
        Assert.Equal(["Bay 2", "20.5", "21.5", "22.5", "23.5"], cells[2]);

        // With anything else painted between two records, the grid stays as its rules show it.
        Assert.Equal([["Annual", "Estimated", "Combined"], ["10.5 20.5 30.5 40.5", "11.5 21.5 31.5 41.5", "12.5 22.5 32.5 42.5"]], Read(replaceable: false));
    }
}
