using XRay.Content.Core;
using XRay.Content.Types;
using Xunit;
using static XRay.Content.Tests.OfficeTestFiles;

namespace XRay.Content.Tests;

/// <summary>Rules of <c>extraction/pptx</c> and <c>extractors/pptx.rs</c>.</summary>
public class OfficePptxTests
{
    private const string PptxMime = "application/vnd.openxmlformats-officedocument.presentationml.presentation";

    private const string Namespaces =
        "xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" "
        + "xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\" "
        + "xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" "
        + "xmlns:m=\"http://schemas.openxmlformats.org/officeDocument/2006/math\" "
        + "xmlns:c=\"http://schemas.openxmlformats.org/drawingml/2006/chart\" "
        + "xmlns:mc=\"http://schemas.openxmlformats.org/markup-compatibility/2006\" "
        + "xmlns:p14=\"http://schemas.microsoft.com/office/powerpoint/2010/main\" "
        + "xmlns:a14=\"http://schemas.microsoft.com/office/drawing/2010/main\"";

    private static string Slide(string shapes) => $"<p:sld {Namespaces}><p:cSld><p:spTree>{shapes}</p:spTree></p:cSld></p:sld>";

    private static string R(string text, string properties = "") => $"<a:r><a:rPr{properties}/><a:t>{text}</a:t></a:r>";

    private static string Shape(string paragraphs, int x = 0, int y = 0, int cy = 100, string placeholder = "") =>
        $"<p:sp><p:nvSpPr><p:nvPr>{placeholder}</p:nvPr></p:nvSpPr><p:spPr><a:xfrm><a:off x=\"{x}\" y=\"{y}\"/><a:ext cx=\"100\" cy=\"{cy}\"/></a:xfrm></p:spPr>"
        + $"<p:txBody>{paragraphs}</p:txBody></p:sp>";

    private static string P(string runs) => $"<a:p>{runs}</a:p>";

    private static string Title(string text) => Shape(P(R(text)), placeholder: "<p:ph type=\"title\"/>");

    private static byte[] Deck(string[] slides, params (string Name, string Content)[] parts) => Zip(
    [
        ("ppt/_rels/presentation.xml.rels", Relationships(slides.Select((_, i) => ($"s{i}", "slide", $"slides/slide{i + 1}.xml")).ToArray())),
        .. slides.Select((slide, i) => ($"ppt/slides/slide{i + 1}.xml", slide)),
        .. parts,
    ]);

    private static ExtractedDocument Read(byte[] deck, OutputFormat format) => Extract(deck, PptxMime, format);

    [Fact]
    public void RunsOfAParagraphAreJoinedWithoutASpace()
    {
        var deck = Deck([Slide(Title("T") + Shape(P(R("Sum", " b=\"1\"") + R("mary", " b=\"1\" lang=\"en\"") + R(" of 2") + R("0"))))]);
        Assert.Contains("Summary of 20", Read(deck, OutputFormat.Plain).Content);
        Assert.Contains("**Summary** of 20", Read(deck, OutputFormat.Markdown).Content);
    }

    [Fact]
    public void ShapesInARowReadLeftToRight()
    {
        var deck = Deck([Slide(Title("T") + Shape(P(R("right")), 500, 1000) + Shape(P(R("left")), 0, 1010) + Shape(P(R("below")), 0, 2000))]);
        Assert.Equal(["T", "left", "right", "below"],
            Read(deck, OutputFormat.Plain).Content.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    private static string Table(int y, string properties, params string[][] rows) =>
        $"<p:graphicFrame><p:xfrm><a:off x=\"0\" y=\"{y}\"/><a:ext cx=\"100\" cy=\"100\"/></p:xfrm><a:graphic>"
        + $"<a:graphicData uri=\"http://schemas.openxmlformats.org/drawingml/2006/table\"><a:tbl><a:tblPr{properties}/>"
        + string.Concat(rows.Select(row => "<a:tr>" + string.Concat(row.Select(cell => $"<a:tc><a:txBody>{cell}</a:txBody></a:tc>")) + "</a:tr>"))
        + "</a:tbl></a:graphicData></a:graphic></p:graphicFrame>";

    [Fact]
    public void ATableHasThePlaceOfItsFrameAndItsDeclaredHeader()
    {
        var deck = Deck([Slide(
            Table(5000, " firstRow=\"1\"", [P(R("A|B")), P(R("C"))], [P(R("one")) + P(R("two")), P(R("3"))])
            + Title("T") + Shape(P(R("before")), 0, 1000))]);
        foreach (var format in new[] { OutputFormat.Plain, OutputFormat.Markdown })
        {
            var document = Read(deck, format);
            var table = Assert.Single(document.Tables);
            Assert.Equal(new[] { new[] { "A|B", "C" }, new[] { "one two", "3" } }, table.Cells.Select(row => row.ToArray()));
            Assert.Equal(["A|B", "C"], table.Columns!);
            Assert.True(document.Content.IndexOf("before", StringComparison.Ordinal) < document.Content.IndexOf("one two", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void ATitleIsAHeadingWhateverTheOutputFormat()
    {
        var document = new XRay.Content.Extractors.PptxExtractor().Extract(Deck([Slide(Title("Plans"))]), PptxMime, new ExtractionConfig());
        Assert.Equal("Plans", Assert.Single(document.Elements, e => e.Kind.Tag == ElementKindTag.Heading).Text);
    }

    [Fact]
    public void NotesBelongToTheSlideThatNamesThemAndToItsPage()
    {
        static string Notes(string text) => $"<p:notes {Namespaces}><p:cSld><p:spTree>{Shape(P(R(text)))}</p:spTree></p:cSld></p:notes>";
        var deck = Deck([Slide(Title("One")), Slide(Title("Two"))],
            ("ppt/slides/_rels/slide2.xml.rels", Relationships(("n", "notesSlide", "../notesSlides/notesSlide1.xml"))),
            ("ppt/notesSlides/notesSlide1.xml", Notes("Say this")),
            ("ppt/presentation.xml", $"<p:presentation {Namespaces}><p:sldIdLst><p:sldId id=\"256\"/><p:sldId id=\"257\"/></p:sldIdLst>"
                + "<p:extLst><p:ext><p14:sectionLst><p14:section name=\"End\"><p14:sectionSldIdLst><p14:sldId id=\"257\"/></p14:sectionSldIdLst></p14:section></p14:sectionLst></p:ext></p:extLst></p:presentation>"));
        var document = Read(deck, OutputFormat.Plain);
        Assert.EndsWith("Two\nSay this", document.Content.Trim());
        Assert.Equal([null, "Say this"], document.Pages!.Select(page => page.SpeakerNotes));
        Assert.Equal([null, "End"], document.Pages!.Select(page => page.SectionName));
        Assert.Equal(["One", "Two"], document.Pages!.Select(page => page.Content));
    }

    [Theory]
    [InlineData("<m:oMath><m:r><m:t>v</m:t></m:r></m:oMath>")]
    [InlineData("<a14:m><m:oMath><m:r><m:t>v</m:t></m:r></m:oMath></a14:m>")]
    [InlineData("<mc:AlternateContent><mc:Choice><a14:m><m:oMath><m:r><m:t>v</m:t></m:r></m:oMath></a14:m></mc:Choice><mc:Fallback><a:r><a:t>[image]</a:t></a:r></mc:Fallback></mc:AlternateContent>")]
    public void AnEquationIsRead(string math)
    {
        var deck = Deck([Slide(Title("T") + Shape(P(R("Speed") + math + R("in metres"))))]);
        Assert.Contains("Speed v in metres", Read(deck, OutputFormat.Plain).Content);
        string markdown = Read(deck, OutputFormat.Markdown).Content;
        Assert.Contains("Speed in metres", markdown);
        Assert.Matches(@"\$\$\s*v\s*\$\$", markdown);
        Assert.DoesNotContain("[image]", markdown);
    }

    [Fact]
    public void ChartNumbersHaveNoBinaryNoiseAndCategoriesStayAsWritten()
    {
        var deck = Deck([Slide(Title("T") + "<p:graphicFrame><a:graphic><a:graphicData uri=\"http://schemas.openxmlformats.org/drawingml/2006/chart\"><c:chart r:id=\"c\"/></a:graphicData></a:graphic></p:graphicFrame>")],
            ("ppt/slides/_rels/slide1.xml.rels", Relationships(("c", "chart", "../charts/chart1.xml"))),
            ("ppt/charts/chart1.xml", $"<c:chartSpace {Namespaces}><c:ser><c:cat><c:numCache><c:pt><c:v>2020.0</c:v></c:pt></c:numCache></c:cat>"
                + "<c:val><c:numCache><c:pt><c:v>4.2999999999999998</c:v></c:pt><c:pt><c:v>1E-7</c:v></c:pt></c:numCache></c:val></c:ser></c:chartSpace>"));
        Assert.Contains("2020.0, 4.3, 0.0000001", Read(deck, OutputFormat.Plain).Content);
    }

    [Fact]
    public void AStrictPackageKeepsItsTables()
    {
        string slide = Slide(Title("T") + Table(100, "", [P(R("cell"))]))
            .Replace("http://schemas.openxmlformats.org/drawingml/2006/", "http://purl.oclc.org/ooxml/drawingml/")
            .Replace("http://schemas.openxmlformats.org/presentationml/2006/", "http://purl.oclc.org/ooxml/presentationml/");
        Assert.Equal("cell", Assert.Single(Read(Deck([slide]), OutputFormat.Plain).Tables).Cells[0][0]);
    }

    [Fact]
    public void AnUnreadableSlideKeepsItsNumberAndLeavesAWarning()
    {
        var document = Read(Deck(["<broken", Slide(Title("Two"))]), OutputFormat.Plain);
        Assert.Contains("slide 1", Assert.Single(document.ProcessingWarnings!).Message);
        Assert.Equal("Two", document.Pages!.Single(page => page.PageNumber == 2).Content);
    }

    [Fact]
    public void ALinkIsListedWithItsLabel()
    {
        var deck = Deck([Slide(Title("T") + Shape(P("<a:r><a:rPr><a:hlinkClick r:id=\"l\"/></a:rPr><a:t>site</a:t></a:r>")))],
            ("ppt/slides/_rels/slide1.xml.rels", Relationships(("l", "hyperlink", "https://example.com/"))));
        var uri = Assert.Single(Read(deck, OutputFormat.Plain).Uris!);
        Assert.Equal(("https://example.com/", "site"), (uri.Url, uri.Label));
    }
}
