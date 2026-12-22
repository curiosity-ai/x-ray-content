using XRay.Content.Core;
using XRay.Content.Types;
using Xunit;
using static XRay.Content.Tests.OfficeTestFiles;

namespace XRay.Content.Tests;

/// <summary>What Word shows and the DOCX extractor has to keep. Mirrors rules of <c>extraction/docx/parser.rs</c>
/// and <c>extractors/docx.rs</c>.</summary>
public class OfficeDocxTests
{
    private static string R(string text, string properties = "") =>
        $"<w:r><w:rPr>{properties}</w:rPr><w:t xml:space=\"preserve\">{text}</w:t></w:r>";

    private static string Plain(byte[] docx) => Extract(docx, DocxMime, OutputFormat.Plain).Content.Trim();
    private static string Markdown(byte[] docx) => Extract(docx, DocxMime, OutputFormat.Markdown).Content.Trim();
    private static string Cell(string content, string properties = "") => $"<w:tc><w:tcPr>{properties}</w:tcPr>{content}</w:tc>";
    private static string Row(params string[] cells) => "<w:tr>" + string.Concat(cells) + "</w:tr>";

    [Theory]
    [InlineData("<w:ins>{0}</w:ins>")]
    [InlineData("<w:moveTo>{0}</w:moveTo>")]
    [InlineData("<w:fldSimple w:instr=\"DATE\">{0}</w:fldSimple>")]
    [InlineData("<w:smartTag w:element=\"place\">{0}</w:smartTag>")]
    [InlineData("<w:sdt><w:sdtContent>{0}</w:sdtContent></w:sdt>")]
    [InlineData("<w:customXml><w:ins>{0}</w:ins></w:customXml>")]
    public void RunsInsideAWrapperAreKept(string wrapper)
    {
        string paragraph = "<w:p>" + R("before ") + string.Format(wrapper, R("inside")) + R(" after") + "</w:p>";
        Assert.Equal("before inside after", Plain(Docx(paragraph)));
    }

    [Fact]
    public void DeletedAndMovedAwayTextIsLeftOut()
    {
        string paragraph = "<w:p>" + R("kept") + "<w:del><w:r><w:delText>gone</w:delText></w:r></w:del><w:moveFrom>"
            + R("moved") + "</w:moveFrom></w:p>";
        Assert.Equal("kept", Plain(Docx(paragraph)));
    }

    [Fact]
    public void AContentControlAroundBlocksKeepsThem()
    {
        string table = "<w:tbl>" + Row(Cell(Paragraph("cell"))) + "</w:tbl>";
        string body = "<w:sdt><w:sdtContent>" + Paragraph("one") + table + Paragraph("two") + "</w:sdtContent></w:sdt>";
        Assert.Equal("one\n\ncell\n\ntwo", Plain(Docx(body)));
    }

    [Fact]
    public void ThePlaceholderOfAnEmptyContentControlIsNotText()
    {
        string control = "<w:sdt><w:sdtPr><w:showingPlcHdr/></w:sdtPr><w:sdtContent>" + R("Click to enter") + "</w:sdtContent></w:sdt>";
        Assert.Equal("Name:", Plain(Docx("<w:p>" + R("Name:") + control + "</w:p>")));
    }

    [Fact]
    public void ADeletedRowAndADeletedCellAreLeftOut()
    {
        string table = "<w:tbl>"
            + Row(Cell(Paragraph("a")), Cell(Paragraph("b")))
            + "<w:tr><w:trPr><w:del/></w:trPr>" + Cell(Paragraph("gone")) + Cell(Paragraph("too")) + "</w:tr>"
            + Row(Cell(Paragraph("c")), Cell(Paragraph("cut"), "<w:cellDel/>"))
            + "</w:tbl>";
        var extracted = Assert.Single(Extract(Docx(table), DocxMime, OutputFormat.Plain).Tables);
        Assert.Equal(new[] { new[] { "a", "b" }, new[] { "c", "" } }, extracted.Cells.Select(row => row.ToArray()));
    }

    [Theory]
    [InlineData("<w:cr/>", "a\nb")]
    [InlineData("<w:ptab/>", "a\tb")]
    [InlineData("<w:noBreakHyphen/>", "a-b")]
    public void SpecialRunCharactersAreText(string element, string expected)
    {
        string text = Plain(Docx("<w:p><w:r><w:t>a</w:t>" + element + "<w:t>b</w:t></w:r></w:p>")).Replace('\u2011', '-');
        Assert.Equal(expected, text);
    }

    [Fact]
    public void ANoteWithIdOneIsANoteAndFootnotesAndEndnotesDoNotClash()
    {
        static string Notes(string kind, string text) => WordPart(kind + "s",
            $"<w:{kind} w:id=\"0\" w:type=\"separator\">{Paragraph("---")}</w:{kind}><w:{kind} w:id=\"1\">{Paragraph(text)}</w:{kind}>");
        var file = Docx("<w:p>" + R("Body") + "<w:r><w:footnoteReference w:id=\"1\"/></w:r>" + R(" more")
                        + "<w:r><w:endnoteReference w:id=\"1\"/></w:r></w:p>",
            ("word/footnotes.xml", Notes("footnote", "The footnote")),
            ("word/endnotes.xml", Notes("endnote", "The endnote")));

        string markdown = Markdown(file);
        Assert.Matches(@"\[\^1\]:\s+The footnote", markdown);
        Assert.Matches(@"\[\^2\]:\s+The endnote", markdown);
        Assert.DoesNotContain("---", markdown);
        string plain = Plain(file);
        Assert.Contains("The footnote", plain);
        Assert.Contains("The endnote", plain);
    }

    private static string Numbering(params string[] levels) => WordPart("numbering",
        "<w:abstractNum w:abstractNumId=\"0\">" + string.Concat(levels.Select((level, i) => $"<w:lvl w:ilvl=\"{i}\"><w:start w:val=\"1\"/>{level}</w:lvl>"))
        + "</w:abstractNum><w:num w:numId=\"1\"><w:abstractNumId w:val=\"0\"/></w:num>");

    private static string Item(string text, int level) =>
        Paragraph(text, $"<w:numPr><w:ilvl w:val=\"{level}\"/><w:numId w:val=\"1\"/></w:numPr>");

    [Fact]
    public void ListLabelsThatAreNotTheItemsOwnNumberAreText()
    {
        var file = Docx(Item("one", 0) + Item("two", 0) + Item("under two", 1),
            ("word/numbering.xml", Numbering(
                "<w:numFmt w:val=\"upperLetter\"/><w:lvlText w:val=\"(%1)\"/>",
                "<w:numFmt w:val=\"lowerRoman\"/><w:lvlText w:val=\"%1.%2\"/>")));
        string markdown = Markdown(file);
        Assert.Contains("(A) one", markdown);
        Assert.Contains("(B) two", markdown);
        Assert.Contains("B.i under two", markdown);
    }

    [Fact]
    public void EachItemIsOrderedAsItsOwnLevelIs()
    {
        var file = Docx(Item("step", 0) + Item("detail", 1) + Item("next", 0),
            ("word/numbering.xml", Numbering(
                "<w:numFmt w:val=\"decimal\"/><w:lvlText w:val=\"%1.\"/>",
                "<w:numFmt w:val=\"bullet\"/><w:lvlText w:val=\"-\"/>")));
        Assert.Equal("1. step\n   - detail\n2. next", Markdown(file));
    }

    [Fact]
    public void AHeadingKeepsTheNumberItsStyleGivesIt()
    {
        var file = Docx(Paragraph("Scope", "<w:pStyle w:val=\"H\"/>") + Paragraph("Terms", "<w:pStyle w:val=\"H\"/>"),
            ("word/numbering.xml", Numbering("<w:numFmt w:val=\"decimal\"/><w:lvlText w:val=\"%1.\"/>")),
            ("word/styles.xml", WordPart("styles",
                "<w:style w:type=\"paragraph\" w:styleId=\"H\"><w:name w:val=\"heading 1\"/><w:pPr><w:outlineLvl w:val=\"0\"/>"
                + "<w:numPr><w:numId w:val=\"1\"/></w:numPr></w:pPr></w:style>")));
        Assert.Equal("# 1. Scope\n\n# 2. Terms", Markdown(file));
        Assert.Equal("1. Scope\n\n2. Terms", Plain(file).Replace("\nTerms", "Terms").Replace("Scope\n2.", "Scope\n\n2."));
    }

    [Fact]
    public void AnInlineEquationStaysInItsSentence()
    {
        string math = "<m:oMath><m:r><m:t>α</m:t></m:r></m:oMath>";
        var file = Docx("<w:p>" + R("where ") + math + R(" is small") + "</w:p>");
        Assert.Equal("where $\\alpha$ is small", Plain(file));
        Assert.Equal("where $\\alpha$ is small", Markdown(file));
    }

    [Fact]
    public void AGroupCharacterAndARootDegreeAreConverted()
    {
        string math = "<m:oMathPara><m:oMath><m:rad><m:deg><m:r><m:t>3</m:t></m:r></m:deg><m:e><m:r><m:t>x</m:t></m:r></m:e></m:rad>"
            + "<m:groupChr><m:e><m:r><m:t>y</m:t></m:r></m:e></m:groupChr></m:oMath></m:oMathPara>";
        Assert.Equal("\\sqrt[3]{x}\\underbrace{y}", Plain(Docx("<w:p>" + math + "</w:p>")));
    }

    [Fact]
    public void AnEquationNestedTooDeeplyIsDroppedAndTheTextStays()
    {
        string math = "<m:oMath>" + string.Concat(Enumerable.Repeat("<m:sSup><m:e>", 100)) + "<m:r><m:t>x</m:t></m:r>"
            + string.Concat(Enumerable.Repeat("</m:e></m:sSup>", 100)) + "</m:oMath>";
        Assert.Equal("a b", Plain(Docx("<w:p>" + R("a ") + math + R("b") + "</w:p>")));
    }

    [Fact]
    public void AVeryDeepPartIsRefused()
    {
        string deep = string.Concat(Enumerable.Repeat("<w:smartTag>", 1500)) + string.Concat(Enumerable.Repeat("</w:smartTag>", 1500));
        var error = Assert.Single(OfficeTestFiles.Run(Docx("<w:p>" + deep + "</w:p>"), DocxMime, OutputFormat.Plain).Errors);
        Assert.Equal("security", error.ErrorType);
    }

    [Fact]
    public void MergedCellsKeepTheirSpansAndRowsTheirWidth()
    {
        string table = "<w:tbl>"
            + Row(Cell(Paragraph("wide"), "<w:gridSpan w:val=\"2\"/>"), Cell(Paragraph("tall"), "<w:vMerge w:val=\"restart\"/>"))
            + Row(Cell(Paragraph("a")), Cell(Paragraph("b")), Cell("<w:p/>", "<w:vMerge/>"))
            + "<w:tr><w:trPr><w:gridBefore w:val=\"1\"/></w:trPr>" + Cell(Paragraph("c")) + Cell(Paragraph("d")) + "</w:tr></w:tbl>";
        var extracted = Assert.Single(Extract(Docx(table), DocxMime, OutputFormat.Plain).Tables);
        Assert.Equal(new[] { new[] { "wide", "", "tall" }, new[] { "a", "b", "" }, new[] { "", "c", "d" } }, extracted.Cells.Select(row => row.ToArray()));
        var html = Extract(Docx(table), DocxMime, OutputFormat.Html).Content;
        Assert.Contains("wide", html);
    }

    [Fact]
    public void ACellsParagraphsAreLinesAndPlainTextHasNoMarkup()
    {
        string table = "<w:tbl>" + Row(Cell("<w:p>" + R("bold", "<w:b/>") + "</w:p>" + Paragraph("second")), Cell(Paragraph("x"))) + "</w:tbl>";
        var file = Docx(table);
        Assert.DoesNotContain("*", Plain(file));
        Assert.Contains("**bold**<br>second", Markdown(file));
    }

    [Fact]
    public void ALinkIsLabelledWithAllItsRuns()
    {
        string link = "<w:hyperlink r:id=\"l1\">" + R("two ") + R("runs", "<w:b/>") + "</w:hyperlink>";
        var document = Extract(Docx("<w:p>" + link + R(" after") + "</w:p>",
            ("word/_rels/document.xml.rels", Relationships(("l1", "hyperlink", "https://example.com/")))), DocxMime, OutputFormat.Plain);
        Assert.Equal("two runs after", document.Content.Trim());
        Assert.All(document.Uris!, uri => Assert.Equal("https://example.com/", uri.Url));
        Assert.Equal("two runs", document.Uris![0].Label);
    }

    [Fact]
    public void OnlyTheHeadersInUseAreWritten()
    {
        string section = "<w:sectPr><w:headerReference w:type=\"default\" r:id=\"h1\"/><w:headerReference w:type=\"first\" r:id=\"h2\"/></w:sectPr>";
        var file = Docx(Paragraph("Body") + section,
            ("word/_rels/document.xml.rels", Relationships(("h1", "header", "header1.xml"), ("h2", "header", "header2.xml"))),
            ("word/header1.xml", WordPart("hdr", Paragraph("Every page"))),
            ("word/header2.xml", WordPart("hdr", Paragraph("First page only"))));
        string html = Extract(file, DocxMime, OutputFormat.Html).Content;
        string plain = Plain(file);
        Assert.DoesNotContain("First page only", plain + html);
    }

    [Fact]
    public void AShapesDescriptionIsTextAndAnUndescribedPictureIsNot()
    {
        static string Drawing(string docPr, string graphic) => "<w:p><w:r><w:drawing><wp:inline>" + docPr
            + "<a:graphic><a:graphicData>" + graphic + "</a:graphicData></a:graphic></wp:inline></w:drawing></w:r></w:p>";
        var file = Docx(
            Drawing("<wp:docPr id=\"1\" name=\"Chart 1\" descr=\"Sales by region\"/>", "")
            + Drawing("<wp:docPr id=\"2\" name=\"Picture 2\"/>", "<a:blip r:embed=\"i1\"/>") + Paragraph("End"),
            ("word/_rels/document.xml.rels", Relationships(("i1", "image", "media/image1.png"))));
        string plain = Plain(file);
        Assert.Contains("Sales by region", plain);
        Assert.DoesNotContain("Picture 2", plain);
        Assert.Contains("media/image1.png", Markdown(file));
    }

    [Fact]
    public void EveryPageHasItsText()
    {
        var file = Docx(Paragraph("First") + "<w:p><w:r><w:br w:type=\"page\"/></w:r></w:p>" + Paragraph("Second"));
        var pages = Extract(file, DocxMime, OutputFormat.Plain).Pages!;
        Assert.Equal(new[] { "First", "Second" }, pages.Select(page => page.Content));
    }

    [Fact]
    public void AnArchiveOverItsLimitsIsRefusedBeforeItIsRead()
    {
        var limits = new SecurityLimits { MaxArchiveSize = 1000 };
        var error = Assert.Single(OfficeTestFiles.Run(Docx(Paragraph(new string('x', 2000))), DocxMime, OutputFormat.Plain, limits).Errors);
        Assert.Equal("security", error.ErrorType);
    }
}
