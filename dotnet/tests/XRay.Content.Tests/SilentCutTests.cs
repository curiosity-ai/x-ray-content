using System.Text;
using XRay.Content.Core;
using XRay.Content.Internal.Excel;
using XRay.Content.Types;
using Xunit;
using static XRay.Content.Tests.SyntheticSheets;

namespace XRay.Content.Tests;

/// <summary>Where a fixed limit leaves content out, one warning per document says which and how much.</summary>
public class SilentCutTests
{
    private static ExtractedDocument Extract(byte[] bytes, string mime, Action<ExtractionConfig>? configure = null)
    {
        var config = new ExtractionConfig();
        configure?.Invoke(config);
        var result = new Extractor().Extract(ExtractInput.FromBytes(bytes, mime), config);
        Assert.Empty(result.Errors);
        return Assert.Single(result.Results);
    }

    private static ExtractedDocument Pdf(SyntheticPdf pdf, Action<ExtractionConfig>? configure = null) =>
        Extract(pdf.Build(), "application/pdf", configure);

    private static void Warned(ExtractedDocument doc, string text) =>
        Assert.Single(doc.ProcessingWarnings, w => w.Message.Contains(text));

    private const string Hello = "BT /F1 12 Tf 72 700 Td (Hello) Tj ET";

    // ── bookmarks ───────────────────────────────────────────────────────────

    /// <summary>Bookmarks in a chain, each to a named destination, the names one to a tree node.</summary>
    private static SyntheticPdf Bookmarks(int count)
    {
        // 6 is the outline root, 7 the name tree's, then an item and a leaf for each bookmark.
        var pdf = SyntheticPdf.OnePage(Hello, catalogExtras: "/Outlines 6 0 R/Names<</Dests 7 0 R>>");
        pdf.Add("<</Type/Outlines/First 8 0 R>>");
        pdf.Add("<</Kids[" + string.Join(" ", Enumerable.Range(0, count).Select(i => $"{9 + 2 * i} 0 R")) + "]>>");
        for (int i = 0; i < count; i++)
        {
            string next = i + 1 < count ? $"/Next {10 + 2 * i} 0 R" : "";
            pdf.Add($"<</Title(b{i})/Dest(d{i:00000}){next}>>");
            pdf.Add($"<</Names[(d{i:00000})[3 0 R/Fit]]>>");
        }
        return pdf;
    }

    [Fact]
    public void ThreeThousandBookmarksAllFindTheirPage()
    {
        var doc = Pdf(Bookmarks(3000));
        var outline = ((PdfMetadata)doc.Metadata.Format!.Payload!).Outline!;
        Assert.Equal(3000, outline.Count);
        Assert.All(outline, o => Assert.Equal(1, o.Page));
        Assert.Empty(doc.ProcessingWarnings);
    }

    [Fact]
    public void BookmarksPastTenThousandAreCutWithAWarning()
    {
        var doc = Pdf(Bookmarks(10_001));
        Assert.Equal(10_000, ((PdfMetadata)doc.Metadata.Format!.Payload!).Outline!.Count);
        Warned(doc, "first 10,000 bookmarks");
    }

    [Fact]
    public void BookmarksNestedTooDeepAreReported()
    {
        var pdf = SyntheticPdf.OnePage(Hello, catalogExtras: "/Outlines 6 0 R");
        pdf.Add("<</Type/Outlines/First 7 0 R>>");
        for (int i = 0; i < 60; i++) pdf.Add($"<</Title(b{i})/Dest[3 0 R/Fit]/First {8 + i} 0 R>>");
        pdf.Add("<</Title(last)>>");
        Warned(Pdf(pdf), "Bookmarks nested more than 50");
    }

    [Fact]
    public void MoreNamedDestinationsThanAreReadAreReported()
    {
        var names = new StringBuilder("<</Names[");
        for (int i = 0; i <= 500_000; i++) names.Append("(d").Append(i).Append(")[3 0 R/Fit]");
        var pdf = SyntheticPdf.OnePage(Hello, catalogExtras: "/Outlines 6 0 R/Names<</Dests 7 0 R>>");
        pdf.Add("<</Type/Outlines/First 8 0 R>>");
        pdf.Add(names.Append("]>>").ToString());
        pdf.Add("<</Title(b)/Dest(d1)>>");
        Warned(Pdf(pdf), "more named destinations");
    }

    // ── attachments, annotations, form fields, labels, pages ────────────────

    private static SyntheticPdf Attachments(int count, bool nodePerFile)
    {
        var pdf = SyntheticPdf.OnePage(Hello, catalogExtras: "/Names<</EmbeddedFiles 6 0 R>>");
        string Pair(int i) => $"(f{i:0000}) <</Type/Filespec/F(f{i:0000}.txt)/EF<</F {7 + i} 0 R>>>>";
        pdf.Add(nodePerFile
            ? "<</Kids[" + string.Concat(Enumerable.Range(0, count).Select(i => $"<</Names[{Pair(i)}]>>")) + "]>>"
            : "<</Names[" + string.Join(" ", Enumerable.Range(0, count).Select(Pair)) + "]>>");
        for (int i = 0; i < count; i++) pdf.AddStream("/Type/EmbeddedFile", $"file {i}");
        return pdf;
    }

    [Fact]
    public void AttachedFilesPastTheFileLimitAreNamed()
    {
        var doc = Pdf(Attachments(4, false), c => c.SecurityLimits = new SecurityLimits { MaxFilesInArchive = 2 });
        Assert.Equal(2, doc.Attachments!.Count);
        var warning = Assert.Single(doc.ProcessingWarnings, w => w.Message.Contains("max_files_in_archive", StringComparison.OrdinalIgnoreCase) || w.Message.Contains("MaxFilesInArchive"));
        Assert.Contains("f0002.txt, f0003.txt", warning.Message);
    }

    [Fact]
    public void AListOfAttachedFilesCutShortIsReported()
    {
        var doc = Pdf(Attachments(510, true));
        Assert.Equal(499, doc.Attachments!.Count);
        Warned(doc, "list of embedded files");
    }

    private static string Links(int count) =>
        string.Concat(Enumerable.Repeat("<</Subtype/Link/Rect[0 0 1 1]/A<</S/URI/URI(http://e.com)>>>>", count));

    [Fact]
    public void AnnotationsPastThePageLimitAreReportedOnce()
    {
        var doc = Pdf(SyntheticPdf.OnePage(Hello, $"/Annots[{Links(20_001)}]"),
            c => c.Pdf = new PdfOptions { ExtractAnnotations = true });
        Assert.Equal(20_000, doc.Annotations!.Count);
        Warned(doc, "first 20,000 annotations of a page");
        Assert.DoesNotContain(doc.ProcessingWarnings, w => w.Message.Contains("more."));
    }

    [Fact]
    public void AnnotationsPastTheDocumentLimitAreReported()
    {
        const int pages = 12;
        var pdf = new SyntheticPdf();
        pdf.Add("<</Type/Catalog/Pages 2 0 R>>");
        pdf.Add($"<</Type/Pages/Kids[{string.Join(" ", Enumerable.Range(4, pages).Select(n => $"{n} 0 R"))}]/Count {pages}>>");
        pdf.Add($"[{Links(20_000)}]");
        for (int i = 0; i < pages; i++) pdf.Add("<</Type/Page/Parent 2 0 R/MediaBox[0 0 612 792]/Annots 3 0 R>>");
        var doc = Pdf(pdf, c => c.Pdf = new PdfOptions { ExtractAnnotations = true });
        Warned(doc, "from page 11 on");
    }

    [Fact]
    public void FormFieldsNestedTooDeepAreReported()
    {
        var pdf = SyntheticPdf.OnePage(Hello, catalogExtras: "/AcroForm<</Fields[6 0 R]>>");
        for (int i = 0; i < 40; i++) pdf.Add($"<</T(f{i})/Kids[{7 + i} 0 R]>>");
        pdf.Add("<</T(last)/FT/Tx/V(lost)>>");
        Warned(Pdf(pdf), "Form fields nested more than 32");
    }

    [Fact]
    public void FormFieldsAndChoicesPastTheirLimitsAreReported()
    {
        var fields = new StringBuilder("<</T(c)/FT/Ch/Opt[").Insert(0, "/AcroForm<</Fields[")
            .Append(string.Concat(Enumerable.Repeat("(o)", 10_001))).Append("]>>");
        for (int i = 0; i < 100_000; i++) fields.Append("<</T(a)/FT/Btn>>");
        var doc = Pdf(SyntheticPdf.OnePage(Hello, catalogExtras: fields.Append("]>>").ToString()));
        Assert.Equal(100_000, doc.FormFields!.Count);
        Warned(doc, "first 100,000 form fields");
        Warned(doc, "first 10,000 choices");
    }

    [Fact]
    public void PageLabelsCutShortAreReported()
    {
        string tree = "<</Nums[0<</P(" + new string('x', 2000) + ")>>]>>";
        for (int i = 0; i < 60; i++) tree = $"<</Kids[{tree}]>>";
        Warned(Pdf(SyntheticPdf.OnePage(Hello, catalogExtras: "/PageLabels" + tree)), "Page labels nested");
        Warned(Pdf(SyntheticPdf.OnePage(Hello,
            catalogExtras: "/PageLabels<</Nums[0<</P(" + new string('x', 2000) + ")>>]>>")), "page label was cut");
    }

    [Fact]
    public void PagesTooDeepInThePageTreeAreReported()
    {
        const int levels = 110;
        var pdf = new SyntheticPdf();
        pdf.Add("<</Type/Catalog/Pages 2 0 R>>");
        pdf.Add($"<</Type/Pages/Kids[3 0 R 4 0 R]/Count 2>>");
        pdf.Add("<</Type/Page/Parent 2 0 R/MediaBox[0 0 612 792]>>");
        for (int i = 0; i < levels; i++) pdf.Add($"<</Type/Pages/Kids[{5 + i} 0 R]/Count 1>>");
        pdf.Add("<</Type/Page/MediaBox[0 0 612 792]>>");
        Warned(Pdf(pdf), "levels of the page tree");
    }

    // ── page content ────────────────────────────────────────────────────────

    [Fact]
    public void TextPastTheInstructionLimitIsReported()
    {
        string many = string.Concat(Enumerable.Repeat("0 Tc\n", 1_000_001));
        var doc = Pdf(SyntheticPdf.OnePage($"BT /F1 12 Tf 72 700 Td (Hello) Tj {many} (lost) Tj ET"));
        Assert.Contains("Hello", doc.Content);
        Assert.DoesNotContain("lost", doc.Content);
        Warned(doc, "first 1,000,000 instructions");
    }

    [Fact]
    public void ContentThatStopsMakingSenseIsReported()
    {
        var doc = Pdf(SyntheticPdf.OnePage($"BT /F1 12 Tf 72 700 Td (Hello) Tj {new string(')', 1100)} (lost) Tj ET"));
        Assert.Contains("Hello", doc.Content);
        Assert.DoesNotContain("lost", doc.Content);
        Warned(doc, "stopped making sense");
    }

    [Fact]
    public void ALongTextStringIsReported()
    {
        var doc = Pdf(SyntheticPdf.OnePage($"BT /F1 1 Tf 72 700 Td ({new string('a', 40_000)}) Tj ET"));
        Warned(doc, "first 32,767 bytes of a text string");
    }

    private static SyntheticPdf Forms(int count, Func<int, string> resources, Func<int, string> content, string page)
    {
        var pdf = new SyntheticPdf();
        pdf.Add("<</Type/Catalog/Pages 2 0 R>>");
        pdf.Add("<</Type/Pages/Kids[3 0 R]/Count 1>>");
        pdf.Add("<</Type/Page/Parent 2 0 R/MediaBox[0 0 612 792]/Contents 5 0 R/Resources<</Font<</F1 4 0 R>>/XObject<<"
            + string.Concat(Enumerable.Range(0, count).Select(i => $"/X{i} {6 + i} 0 R")) + ">>>>>>");
        pdf.Add("<</Type/Font/Subtype/Type1/BaseFont/Helvetica>>");
        pdf.AddStream("", page);
        for (int i = 0; i < count; i++)
            pdf.AddStream($"/Type/XObject/Subtype/Form/BBox[0 0 612 792]/Resources<</Font<</F1 4 0 R>>{resources(i)}>>", content(i), flate: true);
        return pdf;
    }

    [Fact]
    public void FormsNestedTooDeepAreReported()
    {
        var doc = Pdf(Forms(12, i => i < 11 ? $"/XObject<</N {7 + i} 0 R>>" : "",
            i => $"BT /F1 12 Tf 72 {700 - 20 * i} Td (level{i}) Tj ET" + (i < 11 ? " /N Do" : ""), "/X0 Do"));
        Assert.Contains("level9", doc.Content);
        Assert.DoesNotContain("level10", doc.Content);
        Warned(doc, "nested more than 10 levels");
    }

    [Fact]
    public void FormsPastThePageLimitAreReported()
    {
        // Text of its own keeps the page from being read as a figure, whose forms are not visited.
        string page = string.Concat(Enumerable.Range(0, 60).Select(_ => "BT ET "))
            + string.Concat(Enumerable.Range(0, 501).Select(i => $"/X{i} Do "));
        var doc = Pdf(Forms(501, _ => "", i => $"BT /F1 6 Tf {20 + i % 10 * 55} {780 - i / 10 * 12} Td (t{i}.) Tj ET", page));
        Assert.Contains("t499.", doc.Content);
        Assert.DoesNotContain("t500.", doc.Content);
        Warned(doc, "more than 500 pieces");
    }

    /// <summary>One form of 1 MB drawn a hundred times is 100 MB of content to go through.</summary>
    [Fact]
    public void ReusedContentPastThePageBudgetIsReported()
    {
        string page = Hello + string.Concat(Enumerable.Repeat(" /X0 Do", 100));
        Warned(Pdf(Forms(1, _ => "", _ => "BT ET" + new string(' ', 1 << 20), page)), "of more than 64 MB");
    }

    /// <summary>Stopping in a drawing loses no text, and a map of a million strokes is ordinary.</summary>
    [Fact]
    public void ADrawingPastTheInstructionLimitIsNotReported()
    {
        string many = string.Concat(Enumerable.Repeat("q Q\n", 600_000));
        Assert.DoesNotContain(Pdf(SyntheticPdf.OnePage(Hello + " " + many)).ProcessingWarnings, w => w.Message.Contains("instructions"));
    }

    // ── the rest ────────────────────────────────────────────────────────────

    private static List<ProcessingWarning> Recorded(Action action)
    {
        using var scope = LimitWarnings.Begin();
        action();
        var warnings = new List<ProcessingWarning>();
        scope.MoveTo(warnings, out _);
        return warnings;
    }

    [Fact]
    public void LinksPastTheirLimitAreReported()
    {
        var doc = new InternalDocument("test");
        var warnings = Recorded(() =>
        {
            for (int i = 0; i < 100_005; i++) doc.PushUri(new ExtractedUri { Url = "http://e.com" });
        });
        Assert.Equal(100_000, doc.Uris.Count);
        Assert.Contains("first 100,000 links", Assert.Single(warnings).Message);
    }

    [Theory]
    [InlineData(200, false)]
    [InlineData(201, true)]
    public void FormulasPastTheirLimitAreReported(int count, bool warned)
    {
        string body = "<sheetData>" + string.Concat(Enumerable.Range(1, count).Select(r => $"<row r=\"{r}\"><c r=\"A{r}\"><f>1+{r}</f><v>{r + 1}</v></c></row>")) + "</sheetData>";
        var doc = Extract(Xlsx([("S", body), ("T", body)]), XlsxMime);
        Assert.Equal(warned ? 1 : 0, doc.ProcessingWarnings.Count(w => w.Message.Contains("first 200 formulas")));
    }

    [Theory]
    [InlineData(1, 100_001)]
    [InlineData(257, 1)]
    public void AChartsDataPastItsLimitIsReported(int series, int points)
    {
        var chart = new SheetChart();
        for (int s = 0; s < series; s++)
        {
            var one = new ChartSeries { Name = "s", OnlyInChart = true };
            for (int p = 0; p < points; p++) one.Values[p] = "1";
            chart.Series.Add(one);
        }
        Assert.Contains("data of a chart was cut", Assert.Single(Recorded(() => chart.DataTable())).Message);
    }

    [Fact]
    public void ShapesGroupedTooDeepAreReported()
    {
        const string ns = "xmlns:xdr=\"http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\"";
        string shape = "<xdr:sp><xdr:txBody><a:p><a:r><a:t>lost</a:t></a:r></a:p></xdr:txBody></xdr:sp>";
        for (int i = 0; i < 70; i++) shape = $"<xdr:grpSp>{shape}</xdr:grpSp>";
        var doc = Extract(Xlsx([("S", "<sheetData><row r=\"1\"><c r=\"A1\"><v>1</v></c></row></sheetData><drawing r:id=\"rId1\"/>")],
            ("xl/worksheets/_rels/sheet1.xml.rels", Rels(("rId1", "drawing", "../drawings/drawing1.xml", false))),
            ("xl/drawings/drawing1.xml", $"<xdr:wsDr {ns}><xdr:twoCellAnchor>{shape}</xdr:twoCellAnchor></xdr:wsDr>")), XlsxMime);
        Warned(doc, "Shapes grouped more than 64");
    }

    [Fact]
    public void AnOdsCellNestedTooDeepIsReported()
    {
        string spans = string.Concat(Enumerable.Repeat("<text:span>", 300)) + "lost" + string.Concat(Enumerable.Repeat("</text:span>", 300));
        var doc = Extract(Ods([("S", "<table:table-row><table:table-cell office:value-type=\"string\"><text:p>kept" + spans + "</text:p></table:table-cell></table:table-row>")]), OdsMime);
        Assert.Contains("kept", doc.Content);
        Warned(doc, "levels deep inside a cell");
    }

    /// <summary>
    /// The multiparts of a message are taken apart to a fixed depth. What is deeper keeps the message
    /// readable and is reported.
    /// </summary>
    [Fact]
    public void MessagePartsNestedTooDeepAreReported()
    {
        string part = "Content-Type: text/plain\r\n\r\nbottom\r\n";
        for (int i = 70; i >= 1; i--)
            part = $"Content-Type: multipart/mixed; boundary=b{i:00}\r\n\r\n--b{i:00}\r\n{part}\r\n--b{i:00}--\r\n";
        Warned(Extract(Utf8("From: a@example.com\r\nSubject: s\r\nMIME-Version: 1.0\r\n" + part), "message/rfc822"), "Message parts nested more than 64");
    }

    [Fact]
    public void PresentationShapesGroupedTooDeepAreReported()
    {
        const string ns = "xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\"";
        static string Shape(string text) => $"<p:sp><p:txBody><a:p><a:r><a:t>{text}</a:t></a:r></a:p></p:txBody></p:sp>";
        string deep = Shape("lost");
        for (int i = 0; i < 70; i++) deep = $"<p:grpSp>{deep}</p:grpSp>";
        var doc = Extract(Zip(("ppt/slides/slide1.xml", Utf8($"<p:sld {ns}><p:cSld><p:spTree>{Shape("kept")}{deep}</p:spTree></p:cSld></p:sld>"))),
            "application/vnd.openxmlformats-officedocument.presentationml.presentation");
        Assert.Contains("kept", doc.Content);
        Assert.DoesNotContain("lost", doc.Content);
        Warned(doc, "Shapes grouped more than 64");
    }

    [Fact]
    public void TextBoxesNestedTooDeepInACellAreReported()
    {
        const string ns = "xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"";
        string content = "<w:p><w:r><w:t>box10</w:t></w:r></w:p>";
        for (int i = 9; i >= 0; i--)
            content = $"<w:p><w:r><w:t>box{i}</w:t></w:r><w:r><w:pict><w:txbxContent>{content}</w:txbxContent></w:pict></w:r></w:p>";
        var doc = Extract(Zip(("word/document.xml", Utf8($"<w:document {ns}><w:body><w:tbl><w:tr><w:tc>{content}</w:tc></w:tr></w:tbl></w:body></w:document>"))),
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document");
        Assert.Contains("box8", doc.Content);
        Assert.DoesNotContain("box9", doc.Content);
        Warned(doc, "Text boxes nested more than 8");
    }
}
