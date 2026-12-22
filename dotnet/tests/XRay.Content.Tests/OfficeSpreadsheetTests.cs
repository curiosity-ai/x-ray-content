using XRay.Content.Core;
using XRay.Content.Internal.Excel;
using XRay.Content.Types;
using Xunit;
using static XRay.Content.Tests.OfficeTestFiles;

namespace XRay.Content.Tests;

/// <summary>Rules of <c>extraction/excel</c> and <c>extractors/excel.rs</c>.</summary>
public class OfficeSpreadsheetTests
{
    private const string XlsxMime = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    private const string OdsMime = "application/vnd.oasis.opendocument.spreadsheet";
    private const string Main = "xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"";

    /// <summary>A workbook of sheets given as <c>sheetData</c> content; <c>null</c> is a sheet whose part is missing.</summary>
    private static byte[] Workbook(string?[] sheets, bool date1904 = false, string formats = "", params (string, string)[] parts) => Zip(
    [
        ("xl/workbook.xml", $"<workbook {Main} xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">"
            + (date1904 ? "<workbookPr date1904=\"1\"/>" : "")
            + "<sheets>" + string.Concat(sheets.Select((_, i) => $"<sheet name=\"S{i + 1}\" sheetId=\"{i + 1}\" r:id=\"r{i + 1}\"/>")) + "</sheets></workbook>"),
        ("xl/_rels/workbook.xml.rels", Relationships(sheets.Select((_, i) => ($"r{i + 1}", "worksheet", $"worksheets/sheet{i + 1}.xml")).ToArray())),
        ("xl/styles.xml", $"<styleSheet {Main}><numFmts>{formats}</numFmts><cellXfs><xf numFmtId=\"0\"/><xf numFmtId=\"14\"/><xf numFmtId=\"200\"/></cellXfs></styleSheet>"),
        .. sheets.Select((data, i) => ($"xl/worksheets/sheet{i + 1}.xml", data)).Where(s => s.data is not null)
            .Select(s => (s.Item1, $"<worksheet {Main}><sheetData>{s.data}</sheetData></worksheet>")),
        .. parts,
    ]);

    private static ExtractedDocument Read(byte[] file, OutputFormat? format = null, SecurityLimits? limits = null) =>
        Extract(file, XlsxMime, format ?? OutputFormat.Plain, limits);

    private static string[][] Cells(ExtractedDocument document, int table = 0) =>
        document.Tables[table].Cells.Select(row => row.ToArray()).ToArray();

    [Theory]
    [InlineData(false, "1", "1/1/1900")]
    [InlineData(false, "45292", "1/1/2024")]
    [InlineData(true, "43830", "1/1/2024")]
    [InlineData(true, "0", "1/1/1904")]
    public void ADateIsReadInTheDateSystemOfTheWorkbook(bool date1904, string serial, string date) =>
        Assert.Equal(date, Cells(Read(Workbook([$"<row r=\"1\"><c r=\"A1\" s=\"1\"><v>{serial}</v></c></row>"], date1904)))[0][0]);

    [Theory]
    [InlineData("[h]:mm:ss", 1.5, "36:00:00")]
    [InlineData("[h]:mm", -0.25, "-6:00")]
    [InlineData("[mm]:ss", 0.0625, "90:00")]
    [InlineData("[ss]", 0.001, "86")]
    [InlineData("mm:ss.0", 0.00001, "00:00.8")]
    public void ALengthOfTimeCountsPastADay(string format, double value, string text) =>
        Assert.Equal(text, ExcelNumberFormat.Apply(format, value));

    [Theory]
    [InlineData("m/d/yyyy", 45292, "2024-01-01")]
    [InlineData("m/d/yyyy h:mm", 45292.5, "2024-01-01 12:00:00")]
    [InlineData("h:mm", 0.5, "12:00:00")]
    [InlineData("[h]:mm", 1.25, "30:00:00")]
    [InlineData("0.00", 1.25, null)]
    public void WithoutNumberFormatsADateStillReadsAsOne(string format, double value, string? text) =>
        Assert.Equal(text, ExcelNumberFormat.ApplyIsoDate(format, value, date1904: false));

    [Fact]
    public void AGeneralNumberHasFifteenSignificantDigits() =>
        Assert.Equal(["0.3", "0.0000001", "123456789012346000000"], Cells(Read(Workbook([
            "<row r=\"1\"><c r=\"A1\"><v>0.30000000000000004</v></c><c r=\"B1\"><v>1E-7</v></c><c r=\"C1\"><v>1.2345678901234568E20</v></c></row>"])))[0]);

    [Fact]
    public void AFormulaWithoutASavedResultIsShown()
    {
        var document = Read(Workbook([
            "<row r=\"1\"><c r=\"A1\"><v>1</v></c><c r=\"B1\"><f t=\"shared\" si=\"0\" ref=\"B1:B2\">A1*$C$1+LOG10(2)&amp;\"A1\"</f></c><c r=\"C1\" t=\"str\"><f>T(A9)</f><v></v></c></row>"
            + "<row r=\"2\"><c r=\"A2\"><v>2</v></c><c r=\"B2\"><f t=\"shared\" si=\"0\"/></c></row>"]));
        Assert.Equal(new[] { new[] { "1", "=A1*$C$1+LOG10(2)&\"A1\"", "" }, new[] { "2", "=A2*$C$1+LOG10(2)&\"A1\"", "" } }, Cells(document));
        Assert.Contains("2 formula cells", Assert.Single(document.ProcessingWarnings!).Message);
    }

    [Fact]
    public void CellsAtOppositeCornersDoNotBuildTheGridBetweenThem()
    {
        var document = Read(Workbook([
            "<row r=\"1\"><c r=\"A1\"><v>1</v></c></row><row r=\"1048576\"><c r=\"XFD1048576\"><v>2</v></c></row>",
            "<row r=\"1\"><c r=\"A1\"><v>3</v></c></row>"]));
        Assert.Equal([["1", ""], ["", "2"]], Cells(document));
        Assert.Equal([["3"]], Cells(document, 1));
        Assert.Contains("no content was lost: sheet \"S1\"", Assert.Single(document.ProcessingWarnings!).Message);
    }

    [Fact]
    public void ASheetOverTheLimitKeepsTheCellsThatFit()
    {
        string row(int r) => $"<row r=\"{r}\"><c r=\"A{r}\"><v>{r}</v></c><c r=\"B{r}\"><f>A{r}</f><v>{r}</v></c></row>";
        var document = Read(Workbook([row(1) + row(2) + row(3), row(1), "<row r=\"1\"><c r=\"A1\"><v>9</v></c></row>"]),
            limits: new SecurityLimits { MaxTableCells = 5 });
        Assert.Equal(new[] { new[] { "1", "1" }, new[] { "2", "2" }, new[] { "3", "" } }, Cells(document));
        Assert.Equal("A1=A1; A2=A2", document.Metadata.Additional["formulas_S1"].GetString());
        Assert.Single(document.Tables);
        Assert.EndsWith("Cut short: sheet \"S1\" (after cell A3). Left out: sheet \"S2\", sheet \"S3\". Raise the limit to extract the rest.",
            Assert.Single(document.ProcessingWarnings!).Message);
    }

    [Fact]
    public void AMissingWorksheetIsNamed()
    {
        var document = Read(Workbook([null, "<row r=\"1\"><c r=\"A1\"><v>1</v></c></row>"]));
        Assert.Contains("'S1' could not be processed", Assert.Single(document.ProcessingWarnings!).Message);
        Assert.Equal("S2", Assert.Single(document.Pages!).SheetName);
    }

    [Fact]
    public void APageHoldsItsSheetInTheOutputFormat()
    {
        var file = Workbook(["<row r=\"1\"><c r=\"A1\" t=\"str\"><v>a|b</v></c></row><row r=\"2\"><c r=\"A2\"><v>5</v></c></row>", ""]);
        var plain = Read(file).Pages!;
        Assert.Equal(["S1", "a|b", "5"], plain[0].Content.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        Assert.Equal("S2", plain[1].Content);
        Assert.Equal("## S1\n\n| a\\|b |\n| --- |\n| 5 |\n", Read(file, OutputFormat.Markdown).Pages![0].Content);
    }

    [Theory]
    [InlineData("A1:B2", "", true)]
    [InlineData("A1:B2", " headerRowCount=\"0\"", false)]
    [InlineData("A2:B3", "", false)]
    public void ATableOfTheSheetDeclaresTheHeader(string range, string attributes, bool header)
    {
        var file = Workbook(["<row r=\"1\"><c r=\"A1\" t=\"str\"><v>Name</v></c><c r=\"B1\" t=\"str\"><v>City</v></c></row><row r=\"2\"><c r=\"A2\"><v>1</v></c><c r=\"B2\"><v>2</v></c></row>"],
            parts: [("xl/worksheets/_rels/sheet1.xml.rels", Relationships(("t", "table", "../tables/table1.xml"))),
                ("xl/tables/table1.xml", $"<table {Main} ref=\"{range}\"{attributes}><tableColumns><tableColumn name=\"Name\"/><tableColumn name=\"City\"/></tableColumns></table>")]);
        Assert.Equal(header ? ["Name", "City"] : null, Read(file).Tables[0].Columns);
    }

    [Fact]
    public void HiddenCellsAreLeftOutOnRequest()
    {
        static string row(int r, string attributes = "") => $"<row r=\"{r}\"{attributes}>" + string.Concat("ABCD".Select(c => $"<c r=\"{c}{r}\"><v>{r}</v></c>")) + "</row>";
        byte[] file = Zip(
            ("xl/workbook.xml", $"<workbook {Main} xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"A\" r:id=\"r1\"/><sheet name=\"B\" state=\"hidden\" r:id=\"r1\"/></sheets></workbook>"),
            ("xl/_rels/workbook.xml.rels", Relationships(("r1", "worksheet", "worksheets/sheet1.xml"))),
            ("xl/worksheets/sheet1.xml", $"<worksheet {Main}><cols><col min=\"2\" max=\"2\" hidden=\"1\"/></cols><sheetData>{row(1)}{row(2, " hidden=\"1\"")}{row(3)}</sheetData>"
                + "<mergeCells count=\"1\"><mergeCell ref=\"C3:D3\"/></mergeCells></worksheet>"));
        Assert.Equal([2, 3], [Read(file).Tables.Count, Read(file).Tables[0].Cells.Count]);

        var result = new Extractor().Extract(ExtractInput.FromBytes(file, XlsxMime),
            new ExtractionConfig { Options = new XRayOptions { ExcelVisibleCellsOnly = true } }).Results[0];
        Assert.Equal(new[] { new[] { "1", "1", "1" }, new[] { "3", "3", "" } }, Assert.Single(result.Tables).Cells.Select(r => r.ToArray()));
        Assert.Equal("B", result.Metadata.Additional["hidden_sheets"].GetString());
    }

    private static ExtractedDocument Ods(string rows, SecurityLimits? limits = null) => Extract(Zip(("content.xml",
        "<office:document-content xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\" xmlns:table=\"urn:oasis:names:tc:opendocument:xmlns:table:1.0\" "
        + "xmlns:text=\"urn:oasis:names:tc:opendocument:xmlns:text:1.0\"><office:body><office:spreadsheet><table:table table:name=\"T\">"
        + rows + "</table:table></office:spreadsheet></office:body></office:document-content>")), OdsMime, OutputFormat.Plain, limits);

    [Fact]
    public void AnOdsRepeatCountIsBounded()
    {
        var document = Ods("<table:table-row><table:table-cell office:value-type=\"float\" office:value=\"1\"/></table:table-row>"
            + "<table:table-row table:number-rows-repeated=\"1048575\"><table:table-cell table:number-columns-repeated=\"16384\" office:value-type=\"float\" office:value=\"2\"/></table:table-row>");
        Assert.Equal(1_000_000, Cells(document).Sum(row => row.Count(cell => cell.Length > 0)));
        Assert.Contains("Cut short: sheet", Assert.Single(document.ProcessingWarnings!).Message);
    }

    [Fact]
    public void AnOdsCellHasNoFileIndentationAndShowsAFormulaWithoutResult()
    {
        var document = Ods("<table:table-header-rows><table:table-row>\n  <table:table-cell office:value-type=\"string\">\n    <text:p>one<text:s text:c=\"2\"/>two</text:p>\n    <text:p>three</text:p>\n  </table:table-cell>\n"
            + "  <table:table-cell table:formula=\"of:=SUM([.A1])\"/>\n</table:table-row></table:table-header-rows>");
        Assert.Equal(["one  two\nthree", "=SUM([.A1])"], Cells(document)[0]);
    }
}
