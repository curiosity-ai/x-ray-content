using System.Text;
using XRay.Content.Core;
using XRay.Content.Types;
using Xunit;
using UriKind = XRay.Content.Types.UriKind;
using static XRay.Content.Tests.SyntheticSheets;

namespace XRay.Content.Tests;

/// <summary>What a sheet holds besides its values: links, comments, shapes, charts and errors.</summary>
public class SheetContentTests
{
    private const string Drawing = "xmlns:xdr=\"http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing\""
        + " xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\""
        + " xmlns:c=\"http://schemas.openxmlformats.org/drawingml/2006/chart\""
        + " xmlns:dgm=\"http://schemas.openxmlformats.org/drawingml/2006/diagram\""
        + " xmlns:mc=\"http://schemas.openxmlformats.org/markup-compatibility/2006\""
        + " xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"";

    private static ExtractedDocument Extract(byte[] bytes, string mime, string file, bool markdown = false)
    {
        var result = new Extractor().Extract(ExtractInput.FromBytes(bytes, mime, file), new ExtractionConfig
        {
            OutputFormat = markdown ? OutputFormat.Markdown : OutputFormat.Plain,
        });
        Assert.Empty(result.Errors);
        return Assert.Single(result.Results);
    }

    private static string Cell(string at, string text) => $"<c r=\"{at}\" t=\"str\"><v>{text}</v></c>";

    // ── links ───────────────────────────────────────────────────────────────

    [Fact]
    public void XlsxLinksBecomeUris()
    {
        var doc = Extract(Xlsx([("Links",
                $"<sheetData><row r=\"1\">{Cell("A1", "Site")}{Cell("B1", "Inside")}</row><row r=\"2\">"
                + "<c r=\"A2\" t=\"str\"><f>HYPERLINK(\"https://formula.example/?a=\"\"b\"\"\",\"Formula\")</f><v>Formula</v></c></row></sheetData>"
                + "<hyperlinks><hyperlink ref=\"A1\" r:id=\"rId7\" location=\"part\"/><hyperlink ref=\"B1\" location=\"Other!C3\"/></hyperlinks>")],
            ("xl/worksheets/_rels/sheet1.xml.rels", Rels(("rId7", "hyperlink", "https://example.com/x", true)))), XlsxMime, "a.xlsx");

        Assert.Equal(
            new[]
            {
                ("https://formula.example/?a=\"b\"", "Formula", UriKind.Hyperlink),
                ("https://example.com/x#part", "Site", UriKind.Hyperlink),
                ("#Other!C3", "Inside", UriKind.Anchor),
            },
            doc.Uris!.Select(u => (u.Url, u.Label!, u.Kind)));
        Assert.All(doc.Uris!, u => Assert.Equal(1u, u.Page));
        Assert.Contains("A1=https://example.com/x#part", doc.Metadata.Additional!["hyperlinks_Links"].GetString());
    }

    [Fact]
    public void XlsbLinksBecomeUris()
    {
        var doc = Extract(Xlsb([("L", [
                .. XlsbCells(1, 1, "x"),
                Record12(0x01EE, U32(0), U32(0), U32(0), U32(0), Wide("rId3"), Wide(""), Wide(""), Wide("shown"))])],
            ("xl/worksheets/_rels/sheet1.bin.rels", Utf8(Rels(("rId3", "hyperlink", "https://example.com/", true))))), XlsbMime, "a.xlsb");
        var uri = Assert.Single(doc.Uris!);
        Assert.Equal(("https://example.com/", "x1a"), (uri.Url, uri.Label));
    }

    [Fact]
    public void XlsLinksBecomeUris()
    {
        byte[] stdLink = new Guid("79EAC9D0-BAF9-11CE-8C82-00AA004BA90B").ToByteArray();
        byte[] urlMoniker = new Guid("79EAC9E0-BAF9-11CE-8C82-00AA004BA90B").ToByteArray();
        byte[] url = Encoding.Unicode.GetBytes("https://example.com/\0");
        byte[] place = Encoding.Unicode.GetBytes("Two!A1\0");
        byte[] At(int row) => [.. U16(row), .. U16(row), .. U16(0), .. U16(0)];
        var doc = Extract(Xls(("L", [
            XlsLabel(0, 0, "Site"), XlsLabel(1, 0, "Place"),
            Record(0x01B8, At(0), stdLink, U32(2), U32(3), urlMoniker, U32(url.Length), url),
            Record(0x01B8, At(1), stdLink, U32(2), U32(8), U32(place.Length / 2), place)])), XlsMime, "a.xls");
        Assert.Equal(new[] { ("https://example.com/", "Site"), ("#Two!A1", "Place") }, doc.Uris!.Select(u => (u.Url, u.Label!)));
    }

    [Fact]
    public void OdsLinksBecomeUris()
    {
        var doc = Extract(Ods([("L", "<table:table-row><table:table-cell office:value-type=\"string\">"
            + "<text:p>See <text:a xlink:href=\"https://example.com/\">this</text:a></text:p></table:table-cell></table:table-row>")]), OdsMime, "a.ods");
        Assert.Equal("See this", doc.Tables[0].Cells[0][0]);
        var uri = Assert.Single(doc.Uris!);
        Assert.Equal(("https://example.com/", "this"), (uri.Url, uri.Label));
    }

    // ── comments ────────────────────────────────────────────────────────────

    [Fact]
    public void XlsxCommentsFollowTheBodyAndNameTheirCell()
    {
        var file = Xlsx([("S", $"<sheetData><row r=\"1\">{Cell("A1", "value")}</row></sheetData>")],
            ("xl/worksheets/_rels/sheet1.xml.rels", Rels(("rId1", "comments", "../comments1.xml", false))),
            ("xl/comments1.xml", "<comments><authors><author>Ann</author></authors><commentList>"
                + "<comment ref=\"A1\" authorId=\"0\"><text><r><t>Ann:</t></r><r><t xml:space=\"preserve\">\ncheck this</t></r></text></comment>"
                + "</commentList></comments>"));
        var doc = Extract(file, XlsxMime, "a.xlsx");
        Assert.Contains("S!A1 (Ann): check this", doc.Content);
        Assert.True(doc.Content.IndexOf("value") < doc.Content.IndexOf("check this"));
        Assert.Contains("check this", Extract(file, XlsxMime, "a.xlsx", markdown: true).Content);
        Assert.Contains("check this", Assert.Single(doc.Pages!).Content);
    }

    /// <summary>A threaded comment is stored a second time as a note about upgrading Excel.</summary>
    [Fact]
    public void AThreadedCommentIsReadOnceWithItsReplies()
    {
        var doc = Extract(Xlsx([("S", "<sheetData/>")],
            ("xl/worksheets/_rels/sheet1.xml.rels", Rels(
                ("rId1", "comments", "/xl/comments1.xml", false),
                ("rId2", "threadedComment", "../threadedComments/t1.xml", false))),
            ("xl/_rels/workbook.xml.rels.unused", ""),
            ("xl/comments1.xml", "<comments><authors><author>tc={1}</author></authors><commentList><comment ref=\"B2\" authorId=\"0\">"
                + "<text><t>[Threaded comment] Your version of Excel ... Comment: first</t></text></comment>"
                + "<comment ref=\"C3\" authorId=\"0\"><text><t>plain note</t></text></comment></commentList></comments>"),
            ("xl/threadedComments/t1.xml", "<ThreadedComments><threadedComment ref=\"B2\" id=\"{1}\"><text>first</text></threadedComment>"
                + "<threadedComment ref=\"B2\" id=\"{2}\" parentId=\"{1}\"><text>reply</text></threadedComment></ThreadedComments>")), XlsxMime, "a.xlsx");
        Assert.DoesNotContain("Your version", doc.Content);
        Assert.Contains("S!B2: first", doc.Content);
        Assert.Contains("S!B2: reply", doc.Content);
        Assert.Contains("S!C3: plain note", doc.Content);
    }

    [Fact]
    public void XlsNotesAndShapeTextAreRead()
    {
        byte[] Obj(int kind, int id) => Record(0x005D, U16(0x15), U16(0x12), U16(kind), U16(id), new byte[14]);
        byte[][] Text(string text) =>
        [
            Record(0x01B6, new byte[10], U16(text.Length), U16(16), new byte[4]),
            Record(0x003C, [0], Encoding.Latin1.GetBytes(text[..3])),
            Record(0x003C, [1], Encoding.Unicode.GetBytes(text[3..])),
            Record(0x003C, new byte[16]),
        ];
        var doc = Extract(Xls(("S", [
            XlsLabel(0, 0, "cell"),
            Obj(6, 1), .. Text("In a box"),
            Obj(0x19, 2), .. Text("A remark"),
            Record(0x001C, U16(4), U16(1), U16(0), U16(2), U16(3), [0], Encoding.Latin1.GetBytes("Bob"))])), XlsMime, "a.xls");
        Assert.Contains("S!B5 (Bob): A remark", doc.Content);
        Assert.Contains("In a box", doc.Content);
        Assert.Equal(doc.Content.IndexOf("A remark"), doc.Content.LastIndexOf("A remark"));
    }

    [Fact]
    public void XlsbCommentsAreRead()
    {
        var doc = Extract(Xlsb([("S", XlsbCells(1, 1, "x"))],
            ("xl/worksheets/_rels/sheet1.bin.rels", Utf8(Rels(("rId1", "comments", "../comments1.bin", false)))),
            ("xl/comments1.bin", [.. Record12(0x0278, Wide("Ann")),
                .. Record12(0x027B, U32(0), U32(1), U32(1), U32(2), U32(2), new byte[16]),
                .. Record12(0x027D, [0], Wide("binary note"))])), XlsbMime, "a.xlsb");
        Assert.Contains("S!C2 (Ann): binary note", doc.Content);
    }

    [Fact]
    public void OdsAnnotationsAreCommentsAndNotCellText()
    {
        var doc = Extract(Ods([("S", "<table:table-row><table:table-cell office:value-type=\"string\"><office:annotation>"
            + "<dc:creator>Ann</dc:creator><dc:date>2024-01-01</dc:date><text:p>look</text:p></office:annotation><text:p>cell</text:p>"
            + "</table:table-cell></table:table-row>")]), OdsMime, "a.ods");
        Assert.Equal("cell", doc.Tables[0].Cells[0][0]);
        Assert.Contains("S!A1 (Ann): look", doc.Content);
    }

    // ── shapes and charts ───────────────────────────────────────────────────

    private static string Shape(string text, string attributes = "") =>
        $"<xdr:sp {attributes}><xdr:nvSpPr><xdr:cNvPr id=\"2\" name=\"s\"/></xdr:nvSpPr><xdr:txBody>"
        + string.Concat(text.Split('|').Select(p => $"<a:p><a:r><a:t>{p}</a:t></a:r></a:p>")) + "</xdr:txBody></xdr:sp>";

    private static byte[] WithDrawing(string anchors, params (string Name, string Xml)[] parts) =>
        Xlsx([("Data", $"<sheetData><row r=\"1\">{Cell("A1", "cell")}</row></sheetData><drawing r:id=\"rId1\"/>")],
            [("xl/worksheets/_rels/sheet1.xml.rels", Rels(("rId1", "drawing", "../drawings/drawing1.xml", false))),
             ("xl/drawings/drawing1.xml", $"<xdr:wsDr {Drawing}><xdr:twoCellAnchor>{anchors}</xdr:twoCellAnchor></xdr:wsDr>"),
             .. parts]);

    [Fact]
    public void ShapeTextIsReadThroughGroupsAndAlternates()
    {
        var doc = Extract(WithDrawing(
            Shape("Box one|second line")
            + $"<xdr:grpSp><xdr:grpSp>{Shape("Nested")}</xdr:grpSp></xdr:grpSp>"
            + $"<mc:AlternateContent><mc:Choice Requires=\"a14\">{Shape("Chosen")}</mc:Choice><mc:Fallback>{Shape("Not supported")}</mc:Fallback></mc:AlternateContent>"
            + Shape("cell", "textlink=\"Data!$A$1\"")
            + Shape("Elsewhere", "textlink=\"[1]Data!$A$1\"")), XlsxMime, "a.xlsx", markdown: true);
        Assert.Equal(new[] { "Box one\nsecond line", "Nested", "Chosen", "Elsewhere" },
            doc.Pages![0].Content.Split("\n\n").Where(b => !b.StartsWith('|') && !b.StartsWith('#')));
        Assert.Contains("Nested", doc.Content);
    }

    private static string Chart(string reference) =>
        $"<c:chartSpace {Drawing}><c:chart><c:title><c:tx><c:rich><a:p><a:r><a:t>Growth</a:t></a:r></a:p></c:rich></c:tx></c:title><c:plotArea><c:barChart>"
        + "<c:ser><c:tx><c:strRef><c:f>Data!$B$1</c:f><c:strCache><c:pt idx=\"0\"><c:v>Revenue</c:v></c:pt></c:strCache></c:strRef></c:tx>"
        + $"<c:cat><c:strRef><c:f>{reference}</c:f><c:strCache><c:pt idx=\"0\"><c:v>North</c:v></c:pt><c:pt idx=\"1\"><c:v>South</c:v></c:pt></c:strCache></c:strRef></c:cat>"
        + $"<c:val><c:numRef><c:f>{reference}</c:f><c:numCache><c:formatCode>0%</c:formatCode><c:pt idx=\"0\"><c:v>0.41</c:v></c:pt><c:pt idx=\"1\"><c:v>0.59</c:v></c:pt></c:numCache></c:numRef></c:val></c:ser>"
        + "</c:barChart><c:valAx><c:title><c:tx><c:rich><a:p><a:r><a:t>Share</a:t></a:r></a:p></c:rich></c:tx></c:title></c:valAx></c:plotArea></c:chart></c:chartSpace>";

    private static byte[] WithChart(string reference) => WithDrawing(
        "<xdr:graphicFrame><a:graphic><a:graphicData><c:chart r:id=\"rId5\"/></a:graphicData></a:graphic></xdr:graphicFrame>",
        ("xl/drawings/_rels/drawing1.xml.rels", Rels(("rId5", "chart", "../charts/chart1.xml", false))),
        ("xl/charts/chart1.xml", Chart(reference)));

    /// <summary>The numbers a chart copies from cells are not said twice.</summary>
    [Fact]
    public void AChartOverCellsGivesItsWordsOnly()
    {
        var doc = Extract(WithChart("Data!$B$2:$B$3"), XlsxMime, "a.xlsx");
        Assert.Contains("Chart: Growth", doc.Content);
        Assert.Contains("Share", doc.Content);
        Assert.Contains("Revenue", doc.Content);
        Assert.DoesNotContain("41%", doc.Content);
        Assert.Single(doc.Tables);
    }

    [Theory]
    [InlineData("[1]Sales!$B$2:$B$3")]
    [InlineData("#REF!")]
    [InlineData("'[Other book.xlsx]Data'!$B$2")]
    public void AChartOverDataNoCellHoldsBringsItAsATable(string reference)
    {
        var doc = Extract(WithChart(reference), XlsxMime, "a.xlsx");
        Assert.Equal(new[] { "|Revenue", "North|41%", "South|59%" }, doc.Tables[1].Cells.Select(r => string.Join('|', r)));
    }

    /// <summary>A chart in a BIFF sheet caches its data in cell records, which are not the sheet's.</summary>
    [Fact]
    public void AnXlsChartDoesNotOverwriteTheCells()
    {
        byte[] Text(string text) => Record(0x100D, U16(0), [(byte)text.Length, 0], Encoding.Latin1.GetBytes(text));
        var doc = Extract(Xls(("S", [
            XlsLabel(0, 0, "real"), XlsLabel(0, 1, "cells"),
            Record(0x0809, U16(0x0600), U16(0x0020), new byte[12]),
            Record(0x1003, new byte[12]), Text("Income"),
            Record(0x1025, new byte[32]), Text("Yearly"), Record(0x1027, U16(1), U16(0), U16(0)),
            Record(0x1065, U16(1)),
            Record(0x0203, U16(0), U16(0), U16(0), BitConverter.GetBytes(77.0)),
            Record(0x000A)])), XlsMime, "a.xls");
        Assert.Equal(new[] { "real", "cells" }, doc.Tables[0].Cells[0]);
        Assert.Contains("Chart: Yearly", doc.Content);
        Assert.Contains("Income", doc.Content);
        Assert.DoesNotContain("77", doc.Content);
    }

    // ── values ──────────────────────────────────────────────────────────────

    [Fact]
    public void ErrorCellsReadAsExcelShowsThem()
    {
        var expected = new[] { "#DIV/0!", "#N/A", "#REF!" };
        Assert.Equal(expected, Extract(Xlsx([("S", "<sheetData><row r=\"1\">" + string.Concat(expected.Select((e, i) =>
            $"<c r=\"{(char)('A' + i)}1\" t=\"e\"><v>{e}</v></c>")) + "</row></sheetData>")]), XlsxMime, "a.xlsx").Tables[0].Cells[0]);

        int[] codes = [0x07, 0x2A, 0x17];
        Assert.Equal(expected, Extract(Xls(("S", codes.Select((code, c) =>
            Record(0x0205, U16(0), U16(c), U16(0), [(byte)code, 1])).ToArray())), XlsMime, "a.xls").Tables[0].Cells[0]);
        Assert.Equal(expected, Extract(Xlsb([("S", [Record12(0, U32(0), new byte[13]), .. codes.Select((code, c) =>
            Record12(3, U32(c), U32(0), [(byte)code]))])]), XlsbMime, "a.xlsb").Tables[0].Cells[0]);
        Assert.Equal(expected, Extract(Ods([("S", "<table:table-row>" + string.Concat(expected.Select(e =>
            "<table:table-cell table:formula=\"of:=x\" office:value-type=\"string\" office:string-value=\"\" calcext:value-type=\"error\">"
            + $"<text:p>{e}</text:p></table:table-cell>")) + "</table:table-row>")]), OdsMime, "a.ods").Tables[0].Cells[0]);
    }

    /// <summary>A number under a format with more places than it has shows no binary noise.</summary>
    [Fact]
    public void AFormatDoesNotInventDigits()
    {
        Assert.Equal("0.03000000000000000000", Internal.Excel.ExcelNumberFormat.Apply("0.00000000000000000000", 0.03));
        Assert.Equal("1.01", Internal.Excel.ExcelNumberFormat.Apply("0.00", 1.005));
        Assert.Equal("10.00", Internal.Excel.ExcelNumberFormat.Apply("0.00", 9.999));
        Assert.Equal("0.3", Internal.Excel.ExcelNumberFormat.General(0.1 + 0.2));
        Assert.Equal("17976931348623157" + new string('0', 292), Internal.Excel.ExcelNumberFormat.General(double.MaxValue));
    }

    /// <summary>
    /// The 1904 system counts from another day, and the 1900 one has a 29 February that never was.
    /// </summary>
    [Fact]
    public void DatesFollowTheWorkbooksCalendar()
    {
        Assert.Equal("1900-01-01", Internal.Excel.ExcelNumberFormat.Apply("yyyy-mm-dd", 1));
        Assert.Equal("1900-03-01", Internal.Excel.ExcelNumberFormat.Apply("yyyy-mm-dd", 61));

        byte[] Book(string properties) => Xlsx(
            [("S", "<sheetData><row r=\"1\"><c r=\"A1\" s=\"0\"><v>100</v></c></row></sheetData>")],
            ("xl/styles.xml", "<styleSheet><numFmts><numFmt numFmtId=\"200\" formatCode=\"yyyy-mm-dd\"/></numFmts>"
                + "<cellXfs><xf numFmtId=\"200\"/></cellXfs></styleSheet>"),
            ("xl/workbook.xml", "<workbook xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">"
                + $"<workbookPr {properties}/><sheets><sheet name=\"S\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>"));
        Assert.Equal("1900-04-09", Extract(Book(""), XlsxMime, "a.xlsx").Tables[0].Cells[0][0]);
        Assert.Equal("1904-04-10", Extract(Book("date1904=\"1\""), XlsxMime, "a.xlsx").Tables[0].Cells[0][0]);
    }

    [Fact]
    public void ThePhoneticReadingOfAStringIsNotPartOfIt()
    {
        var doc = Extract(Xlsx([("S", "<sheetData><row r=\"1\"><c r=\"A1\" t=\"s\"><v>0</v></c></row></sheetData>")],
            ("xl/sharedStrings.xml", "<sst><si><t>図書</t><rPh sb=\"0\" eb=\"2\"><t>トショ</t></rPh></si></sst>")), XlsxMime, "a.xlsx");
        Assert.Equal("図書", doc.Tables[0].Cells[0][0]);
    }

    /// <summary>A sheet cut off mid-way keeps what came before, and says that it is not whole.</summary>
    [Fact]
    public void ADamagedSheetKeepsTheCellsBeforeTheDamage()
    {
        var doc = Extract(Xlsx([("S", $"<sheetData><row r=\"1\">{Cell("A1", "kept")}</row><row r=\"2\"><broken")]), XlsxMime, "a.xlsx");
        Assert.Equal("kept", doc.Tables[0].Cells[0][0]);
        Assert.Contains("not well-formed", Assert.Single(doc.ProcessingWarnings).Message);
    }

    /// <summary>LibreOffice's pretty printing puts line breaks between elements that are not text.</summary>
    [Fact]
    public void OdsIndentationIsNotCellText()
    {
        var doc = Extract(Ods([("S", "\n <table:table-row>\n  <table:table-cell office:value-type=\"string\">\n   <text:p>one\n     two<text:s text:c=\"2\"/>x</text:p>\n   <text:p>b</text:p>\n  </table:table-cell>\n </table:table-row>\n")]), OdsMime, "a.ods");
        Assert.Equal("one two  x\nb", doc.Tables[0].Cells[0][0]);
    }

    // ── container by content ────────────────────────────────────────────────

    [Fact]
    public void AWorkbookNamedXlsIsReadAsWhatItIs()
    {
        var doc = Extract(Xlsx([("S", $"<sheetData><row r=\"1\">{Cell("A1", "modern")}</row></sheetData>")]), XlsMime, "old.xls");
        Assert.Contains("modern", doc.Content);
        Assert.Contains("odf", Extract(Ods([("S", OdsRows(1, 1, "odf"))]), XlsMime, "old.xls").Content);
        Assert.Contains("bin", Extract(Xlsb([("S", XlsbCells(1, 1, "bin"))]), XlsMime, "old.xls").Content);
    }
}
