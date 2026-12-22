using System.Collections.Generic;
using System.Linq;
using XRay.Content.Internal.Pdf;
using XRay.Content.Internal.PdfOxide;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>
/// Covers the header rows of tables with decimals: records stay in the body and centred version numbers under a
/// painted heading are labels. Cases follow `rules_and_record_roles.rs`.
/// </summary>
public class PdfDecimalHeaderTests
{
    public enum Paint { Plain, Grouped, Shaded, ShadedGroup, BoldGroup }

    private static readonly (double Offset, double Width)[] RightAligned = [(28, 20), (28, 20)];
    private static readonly (double Offset, double Width)[] Centered = [(15, 20), (28, 20)];

    private static readonly string[][] Versions =
    [
        ["Group", "Code", "Rates", "", "West"], ["Version", "Build", "1.0", "1.1", "2.0"], ["Latency", "p95", "0.924", "0.863", "0.985"],
        ["Latency", "p99", "0.930", "0.888", "0.988"], ["Latency", "max", "0.937", "0.906", "1.001"],
    ];

    private static PdfPath Path(params PathOp[] ops) =>
        new() { Operations = ops.ToList(), Bbox = PdfPath.ComputeBbox(ops.ToList()), Stroked = true, StrokeWidth = 1, StrokeColor = new OxColor(0, 0, 0) };

    private static (List<TableSpan> Words, List<PdfPath> Paths) Table(
        string[][] rows, int? heavyAfter, Paint paint, (double Offset, double Width)[] ink, double? point = null, bool meets = false)
    {
        bool grouped = paint is Paint.Grouped or Paint.ShadedGroup or Paint.BoldGroup;
        double top = 500 + rows.Length * 20;
        var paths = Enumerable.Range(0, rows.Length + 1)
            .Select(r => Path(PathOp.MoveTo(100, 500 + r * 20), PathOp.LineTo(350, 500 + r * 20))).ToList();
        if (heavyAfter is { } heavy) paths[rows.Length - heavy - 1].StrokeWidth = 2.5;
        for (int c = 0; c <= 5; c++)
            paths.Add(Path(PathOp.MoveTo(100 + c * 50, 500), PathOp.LineTo(100 + c * 50, grouped && c == 3 ? top - (meets ? 20 : 21) : top)));
        if (paint is Paint.Shaded or Paint.ShadedGroup)
        {
            var fill = Path(PathOp.Rect(100, top - 40, 250, 40));
            (fill.Stroked, fill.Filled, fill.StrokeWidth, fill.FillColor) = (false, true, 0, new OxColor(0.8f, 0.8f, 0.8f));
            paths.Insert(0, fill);
        }

        var words = new List<TableSpan>();
        for (int r = 0; r < rows.Length; r++)
            for (int c = 0; c < 5; c++)
            {
                string text = rows[r][c];
                if (text.Length == 0) continue;
                bool value = text.Contains('.');
                var (offset, width) = value ? ink[r == 1 ? 0 : 1] : (5, 20);
                double x = 100 + c * 50 + offset;
                bool bold = paint == Paint.BoldGroup && r <= 1 && c == 1;
                words.Add(new TableSpan
                {
                    Text = text, Bbox = new PathRect(x, top - r * 20 - 15, width, 10), FontSize = 10,
                    IsBold = bold, Font = bold ? "Helvetica-Bold" : "Helvetica",
                    PointX = value ? (float)(point is { } at ? 100 + c * 50 + at : x + text.IndexOf('.') * width / text.Length) : null,
                });
            }
        return (words, paths);
    }

    private static bool[] Roles(string[][] rows, int? heavyAfter, Paint paint, (double, double)[] ink, double? point = null)
    {
        var (words, paths) = Table(rows, heavyAfter, paint, ink, point);
        return Assert.Single(PdfSpatialTables.DetectTablesInClusters(words, paths, TableDetectionConfig.Bordered()))
            .Rows.Select(r => r.IsHeader).ToArray();
    }

    private static bool[] First(int header, int rows) => Enumerable.Range(0, rows).Select(r => r < header).ToArray();

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    public void RuledDecimalRecordsAreTheBody(int? heavyAfter)
    {
        string[][] years = [["Year", "Code", "BI", "PD", "MP"], ["1998", "AB", "0.924", "0.863", "0.985"], ["1999", "AB", "0.930", "0.888", "0.988"]];
        Assert.Equal(First(1, 3), Roles(years, heavyAfter, Paint.Plain, RightAligned));

        string[][] labels = [["Group", "Code", "North", "South", "West"], ["Year", "Type", "2022", "2023", "2024"], .. years[1..]];
        Assert.Equal(First(2, 4), Roles(labels, heavyAfter, Paint.Plain, RightAligned));
    }

    [Fact]
    public void CenteredVersionNumbersOnAPaintedBandAreLabels()
    {
        Assert.Equal(First(2, 5), Roles(Versions, 1, Paint.ShadedGroup, Centered));
        Assert.Equal(First(2, 5), Roles(Versions, null, Paint.ShadedGroup, Centered));
        Assert.Equal(First(2, 3), Roles(Versions[..3], null, Paint.ShadedGroup, Centered));

        string[][] plain = [["Group", "Code", "North", "South", "West"], .. Versions[1..]];
        Assert.Equal(First(2, 5), Roles(plain, 1, Paint.Shaded, Centered));
        Assert.Equal(First(1, 5), Roles(plain, null, Paint.Plain, Centered));
        Assert.Equal(First(1, 5), Roles(plain, 1, Paint.Shaded, RightAligned));
    }

    [Theory]
    [InlineData(Paint.Grouped, "p50")]
    [InlineData(Paint.BoldGroup, "Median")]
    public void ACenteredRecordUnderAGroupHeadingWithNoPaintIsTheBody(Paint paint, string stub)
    {
        string[][] rows = [Versions[0], ["Latency", stub, "0.9", "0.8", "0.9"], .. Versions[2..4]];
        Assert.Equal(First(1, 4), Roles(rows, null, paint, Centered));
        Assert.Equal(First(1, 4), Roles(rows, 1, paint, Centered));
    }

    [Theory]
    [InlineData(28, 20)]
    [InlineData(4, 44)]
    [InlineData(-1, 52)]
    public void AFirstRecordOfAnyWidthIsTheBody(double offset, double width) =>
        Assert.Equal(First(1, 5), Roles(Versions, 1, Paint.ShadedGroup, [(offset, width), (28, 20)]));

    [Fact]
    public void ValuesAlignedOnTheirPointAreRecords() =>
        Assert.Equal(First(1, 5), Roles(Versions, 1, Paint.ShadedGroup, Centered, point: 25));

    [Theory]
    [InlineData(Paint.ShadedGroup, true)]
    [InlineData(Paint.Grouped, false)]
    public void AGridWhoseRulesMeetKeepsItsDecimalLabels(Paint paint, bool labels)
    {
        var (words, paths) = Table(Versions, null, paint, Centered, meets: true);
        var table = Assert.Single(PdfRuledTables.Detect(words, paths, TableDetectionConfig.Bordered()));
        Assert.Equal(labels, table.Rows[1].IsHeader);
        Assert.False(table.Rows[2].IsHeader);
    }

    // ── Declared roles (`tagged_decimal_roles.rs`) ───────────────────────────

    [Theory]
    [InlineData(1, "TH", true)]
    [InlineData(2, "TH", false)]
    [InlineData(1, "TD", false)]
    [InlineData(0, "TH", false)]
    public void OneDeclaredTableSettlesWhetherDecimalsAreHeaders(int declared, string secondRow, bool header)
    {
        var content = new System.Text.StringBuilder("0 G 1 w ");
        foreach (int y in new[] { 40, 60, 80, 100 }) content.Append($"20 {y} m 170 {y} l S ");
        foreach (int x in new[] { 20, 70, 120, 170 }) content.Append($"{x} 40 m {x} 100 l S ");
        var tree = new System.Text.StringBuilder("<</S/Table/Pg 3 0 R/K[");
        string[][] rows = [["Group", "East", "West"], ["Version", "1.0", "2.0"], ["Body", "0.95", "0.85"]];
        for (int r = 0; r < 3; r++)
        {
            tree.Append("<</S/TR/K[");
            for (int c = 0; c < 3; c++)
            {
                tree.Append($"<</S/{(r == 0 ? "TH" : r == 1 ? secondRow : "TD")}/K {r * 3 + c}>>");
                content.Append($"/Span<</MCID {r * 3 + c}>>BDC BT /F1 8 Tf 1 0 0 1 {24 + 50 * c} {85 - 20 * r} Tm ({rows[r][c]}) Tj ET EMC\n");
            }
            tree.Append("]>>");
        }
        tree.Append("]>>");
        string tables = string.Concat(System.Linq.Enumerable.Repeat(tree.ToString(), declared));
        var pdf = SyntheticPdf.OnePage(content.ToString(), catalogExtras: "/StructTreeRoot 6 0 R/MarkInfo<</Marked true>>");
        pdf.Add($"<</Type/StructTreeRoot/K<</S/Document/K[{tables}]>>>>");

        var result = new Core.Extractor().Extract(Core.ExtractInput.FromBytes(pdf.Build(), "application/pdf"), new Core.ExtractionConfig());
        var table = Assert.Single(result.Results[0].Tables);
        Assert.Equal(["Version", "1.0", "2.0"], table.Cells[1]);
        Assert.Equal(header, table.RetainedGrid?.Cells.Exists(c => c.Row == 1 && c.Col == 1 && c.IsHeader) == true);
    }
}
