using System.Text;
using XRay.Content.Core;
using XRay.Content.Internal.Tables;
using XRay.Content.Types;
using Xunit;
using static XRay.Content.Tests.SyntheticSheets;

namespace XRay.Content.Tests;

/// <summary>
/// <see cref="SecurityLimits.MaxTableCells"/> stops extraction at the limit and says so.
/// </summary>
public class TableCellLimitTests
{
    private const int Rows = 5, Cols = 4;

    /// <summary>Two sheets or tables of five rows by four in every format that charges cells.</summary>
    private static (byte[] Bytes, string Mime, string File) Document(string format) => format switch
    {
        "xlsx" => (Xlsx([("One", SheetData(Rows, Cols, "p")), ("Two", SheetData(Rows, Cols, "q"))]), XlsxMime, "a.xlsx"),
        "xls" => (Xls(("One", XlsLabels(Rows, Cols, "p")), ("Two", XlsLabels(Rows, Cols, "q"))), XlsMime, "a.xls"),
        "xlsb" => (Xlsb([("One", XlsbCells(Rows, Cols, "p")), ("Two", XlsbCells(Rows, Cols, "q"))]), XlsbMime, "a.xlsb"),
        "ods" => (Ods([("One", OdsRows(Rows, Cols, "p")), ("Two", OdsRows(Rows, Cols, "q"))]), OdsMime, "a.ods"),
        "html" => (Utf8($"<html><body>{HtmlTable("p")}<p>between</p>{HtmlTable("q")}</body></html>"), "text/html", "a.html"),
        "odt" => (Zip(("content.xml", Utf8(OdtXml()))), "application/vnd.oasis.opendocument.text", "a.odt"),
        _ => throw new ArgumentException(format),
    };

    private static string HtmlTable(string prefix) => "<table>" + string.Concat(Enumerable.Range(1, Rows).Select(r =>
        "<tr>" + string.Concat(Enumerable.Range(0, Cols).Select(c => $"<td>{prefix}{r}{(char)('a' + c)}</td>")) + "</tr>")) + "</table>";

    private static string OdtXml() =>
        "<office:document-content xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\""
        + " xmlns:table=\"urn:oasis:names:tc:opendocument:xmlns:table:1.0\""
        + " xmlns:text=\"urn:oasis:names:tc:opendocument:xmlns:text:1.0\"><office:body><office:text>"
        + $"<table:table>{OdsRows(Rows, Cols, "p")}</table:table><table:table>{OdsRows(Rows, Cols, "q")}</table:table>"
        + "</office:text></office:body></office:document-content>";

    private static ExtractedDocument Extract(string format, long limit, OutputFormat? output = null)
    {
        var (bytes, mime, file) = Document(format);
        return Extract(bytes, mime, file, limit, output);
    }

    private static ExtractedDocument Extract(byte[] bytes, string mime, string file, long limit, OutputFormat? output = null)
    {
        var result = new Extractor().Extract(ExtractInput.FromBytes(bytes, mime, file), new ExtractionConfig
        {
            OutputFormat = output ?? OutputFormat.Plain,
            SecurityLimits = new SecurityLimits { MaxTableCells = limit },
        });
        Assert.Empty(result.Errors);
        return Assert.Single(result.Results);
    }

    private static List<string> Filled(ExtractedDocument doc) =>
        doc.Tables.SelectMany(t => t.Cells).SelectMany(r => r).Where(c => c.Length > 0).ToList();

    private static List<string> Expected(int count) =>
        (from p in new[] { "p", "q" }
         from r in Enumerable.Range(1, Rows)
         from c in Enumerable.Range(0, Cols)
         select $"{p}{r}{(char)('a' + c)}").Take(count).ToList();

    private static List<ProcessingWarning> LimitWarnings(ExtractedDocument doc) =>
        doc.ProcessingWarnings.Where(w => w.Message.Contains("max_table_cells")).ToList();

    public static TheoryData<string> Formats => new("xlsx", "xls", "xlsb", "ods", "html", "odt");

    [Fact]
    public void TheDefaultIsAMillion() => Assert.Equal(1_000_000, new SecurityLimits().MaxTableCells);

    [Theory]
    [MemberData(nameof(Formats))]
    public void ADocumentExactlyAtTheLimitIsWholeAndSaysNothing(string format)
    {
        var doc = Extract(format, 2 * Rows * Cols);
        Assert.Equal(Expected(40), Filled(doc));
        Assert.Empty(doc.ProcessingWarnings);
    }

    /// <summary>One cell too many costs that cell, and the warning names the limit and the place.</summary>
    [Theory]
    [MemberData(nameof(Formats))]
    public void OneCellOverTheLimitCostsOneCell(string format)
    {
        var doc = Extract(format, 2 * Rows * Cols - 1);
        Assert.Equal(Expected(39), Filled(doc));
        string message = Assert.Single(LimitWarnings(doc)).Message;
        Assert.Contains("limit of 39 table cells", message);
        Assert.Contains("first 39 filled cells", message);
        Assert.Contains("Cut short: " + (format is "html" or "odt" ? "table 2" : "sheet \"Two\" (after cell C5)"), message);
    }

    /// <summary>Cells are kept in reading order, across a row before the next one.</summary>
    [Theory]
    [MemberData(nameof(Formats))]
    public void TheLimitCutsInReadingOrderAndNamesWhatIsMissing(string format)
    {
        var doc = Extract(format, 6);
        Assert.Equal(Expected(6), Filled(doc));
        string message = Assert.Single(LimitWarnings(doc)).Message;
        Assert.Contains("Cut short: " + (format is "html" or "odt" ? "table 1" : "sheet \"One\" (after cell B2)"), message);
        Assert.Contains("Left out: " + (format is "html" or "odt" ? "table" : "sheet \"Two\""), message);
        Assert.Contains("p2b", doc.Content);
        Assert.DoesNotContain("p2c", doc.Content);
        Assert.DoesNotContain("q1a", doc.Content);
    }

    /// <summary>HTML converts straight to markdown, a second road the cut has to reach.</summary>
    [Theory]
    [MemberData(nameof(Formats))]
    public void MarkdownIsCutTheSame(string format)
    {
        var doc = Extract(format, 6, OutputFormat.Markdown);
        Assert.Contains("p2b", doc.Content);
        Assert.DoesNotContain("p2c", doc.Content);
        Assert.DoesNotContain("q1a", doc.Content);
    }

    [Theory]
    [InlineData("xlsx")]
    [InlineData("xls")]
    [InlineData("xlsb")]
    [InlineData("ods")]
    public void TheMetadataStillDescribesTheWholeWorkbook(string format)
    {
        var doc = Extract(format, 3);
        var excel = Assert.IsType<ExcelMetadata>(doc.Metadata.Format!.Payload);
        Assert.Equal(2u, excel.SheetCount);
        Assert.Equal(new[] { "One", "Two" }, excel.SheetNames);
    }

    /// <summary>A sheet that ends exactly where the limit does is not reported as cut.</summary>
    [Theory]
    [InlineData("xlsx")]
    [InlineData("xls")]
    [InlineData("xlsb")]
    [InlineData("ods")]
    public void ASheetThatFillsTheLimitIsWholeAndTheNextOneIsLeftOut(string format)
    {
        string message = Assert.Single(LimitWarnings(Extract(format, Rows * Cols))).Message;
        Assert.DoesNotContain("Cut short", message);
        Assert.Contains("Left out: sheet \"Two\"", message);
    }

    /// <summary>Nothing was left out where nothing was there.</summary>
    [Fact]
    public void AnEmptySheetPastTheLimitIsNotCalledLeftOut()
    {
        var doc = Extract(Xlsx([("One", SheetData(Rows, Cols, "p")), ("Blank", "<sheetData/>")]), XlsxMime, "a.xlsx", Rows * Cols);
        Assert.Empty(doc.ProcessingWarnings);
    }

    [Fact]
    public void ACsvKeepsItsRowsUpToTheLimitAndCountsThemAll()
    {
        string text = string.Concat(Enumerable.Range(1, 40).Select(r => $"n{r},m{r}\n"));
        var doc = Extract(Utf8(text), "text/csv", "a.csv", 7);
        Assert.Equal(new[] { "n1", "m1", "n2", "m2", "n3", "m3", "n4" }, Filled(doc));
        Assert.Contains("the table (after 4 rows)", Assert.Single(LimitWarnings(doc)).Message);
        var csv = Assert.IsType<CsvMetadata>(doc.Metadata.Format!.Payload);
        Assert.Equal(40u, csv.RowCount);
        Assert.Equal(2u, csv.ColumnCount);
    }

    // ── blanks ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Two cells at opposite corners of a sheet are two cells. The seventeen billion between them
    /// neither use up the limit nor get allocated.
    /// </summary>
    [Theory]
    [InlineData("xlsx")]
    [InlineData("xls")]
    [InlineData("xlsb")]
    [InlineData("ods")]
    public void ASheetWithOneFarCellKeepsBothCells(string format)
    {
        var (bytes, mime, file) = format switch
        {
            "xlsx" => (Xlsx([("Far", "<sheetData><row r=\"1\"><c r=\"A1\" t=\"str\"><v>near</v></c></row>"
                + "<row r=\"1048576\"><c r=\"XFD1048576\" t=\"str\"><v>far</v></c></row></sheetData>")]), XlsxMime, "a.xlsx"),
            "xls" => (Xls(("Far", [XlsLabel(0, 0, "near"), XlsLabel(65535, 255, "far")])), XlsMime, "a.xls"),
            "xlsb" => (Xlsb([("Far", [
                Record12(0, U32(0), new byte[13]), Record12(6, U32(0), U32(0), Wide("near")),
                Record12(0, U32(1048575), new byte[13]), Record12(6, U32(16383), U32(0), Wide("far"))])]), XlsbMime, "a.xlsb"),
            _ => (Ods([("Far", $"<table:table-row>{OdsCell("near")}</table:table-row>"
                + "<table:table-row table:number-rows-repeated=\"1048574\"><table:table-cell table:number-columns-repeated=\"16384\"/></table:table-row>"
                + $"<table:table-row><table:table-cell table:number-columns-repeated=\"16383\"/>{OdsCell("far")}</table:table-row>")]), OdsMime, "a.ods"),
        };
        var doc = Extract(bytes, mime, file, 1_000_000);
        Assert.Equal(new[] { "near", "far" }, Filled(doc));
        Assert.Contains("no content was lost", Assert.Single(doc.ProcessingWarnings).Message);
    }

    /// <summary>An ordinary sheet with gaps keeps its shape: positions carry meaning.</summary>
    [Fact]
    public void AModeratelySparseSheetKeepsItsBlanks()
    {
        var doc = Extract(Xlsx([("S", "<sheetData><row r=\"1\"><c r=\"A1\" t=\"str\"><v>a</v></c></row>"
            + "<row r=\"100\"><c r=\"Z100\" t=\"str\"><v>z</v></c></row></sheetData>")]), XlsxMime, "a.xlsx", 1_000_000);
        var cells = Assert.Single(doc.Tables).Cells;
        Assert.Equal(100, cells.Count);
        Assert.Equal("z", cells[99][25]);
        Assert.Empty(doc.ProcessingWarnings);
    }

    /// <summary>
    /// A long diagonal has as many columns as rows, so even without blank rows and columns its grid
    /// is quadratic. It is cut where the grid stops fitting, with a warning.
    /// </summary>
    [Fact]
    public void ADiagonalIsCutBeforeItsGridExplodes()
    {
        var allowance = new CellAllowance(1000);
        var rows = Enumerable.Range(0, 1000).Select(r =>
        {
            var row = Enumerable.Repeat("", 1000).ToList();
            row[r] = $"d{r}";
            return row;
        }).ToList();
        var kept = allowance.Fit(rows, "it");
        Assert.InRange(kept.Sum(r => (long)r.Count), 1, 1000 + 4 * 1000);
        Assert.Equal("d0", kept[0][0]);
        var warnings = new List<ProcessingWarning>();
        allowance.Report(warnings, "test");
        Assert.Contains("too far apart", Assert.Single(warnings).Message);
    }

    /// <summary>A value repeated over a whole sheet is written out only as far as the limit.</summary>
    /// <summary>Cells holding an empty string fill nothing, so no limit counts them.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("end")]
    public void ARepeatedRowOfEmptyOdsCellsCostsNothingPerRepetition(string last)
    {
        string blank = "<table:table-cell office:value-type=\"string\" office:string-value=\"\"/>";
        string body = $"<table:table-row>{OdsCell("start")}</table:table-row>"
            + string.Concat(Enumerable.Repeat("<table:table-row table:number-rows-repeated=\"1048576\">"
                + string.Concat(Enumerable.Repeat(blank + "<table:table-cell/>", 5_000)) + "</table:table-row>", 20))
            + (last.Length == 0 ? "" : $"<table:table-row>{OdsCell(last)}</table:table-row>");
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var filled = Filled(Extract(Ods([("E", body)]), OdsMime, "a.ods", 20_000));

        Assert.Contains("start", filled);
        Assert.Equal(last.Length > 0, filled.Contains("end"));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"took {watch.Elapsed}");
    }

    [Fact]
    public void ARepeatedOdsValueStopsAtTheLimit()
    {
        var bytes = Ods([("R", "<table:table-row table:number-rows-repeated=\"1048576\">"
            + "<table:table-cell office:value-type=\"string\" table:number-columns-repeated=\"16384\"><text:p>v</text:p></table:table-cell>"
            + "</table:table-row>")]);
        Assert.Equal(20_000, Filled(Extract(bytes, OdsMime, "a.ods", 20_000)).Count);
    }

    /// <summary>The text of the cells has a limit of its own, which cuts the same way.</summary>
    [Fact]
    public void TheContentLimitCutsToo()
    {
        var (bytes, mime, file) = Document("xlsx");
        var result = new Extractor().Extract(ExtractInput.FromBytes(bytes, mime, file), new ExtractionConfig
        {
            SecurityLimits = new SecurityLimits { MaxContentSize = 30 },
        });
        Assert.Empty(result.Errors);
        var doc = Assert.Single(result.Results);
        Assert.Equal(Expected(10), Filled(doc));
        Assert.Contains("max_content_size", Assert.Single(doc.ProcessingWarnings).Message);
    }

    [Fact]
    public void AMillionCellsFitTheDefaultLimits()
    {
        var sb = new StringBuilder();
        for (int r = 0; r < 100_001; r++) sb.Append("1,2,3,4,5,6,7,8,9,0\n");
        var doc = Extract(Utf8(sb.ToString()), "text/csv", "a.csv", new SecurityLimits().MaxTableCells);
        Assert.Equal(100_000, Assert.Single(doc.Tables).Cells.Count);
        Assert.Single(LimitWarnings(doc));
    }
}
