using System.IO.Compression;
using System.Text;
using XRay.Content.Core;
using XRay.Content.Extractors;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>
/// Which slide a .pptx says a text belongs to, and what its text looks like: slide order, notes, chart links,
/// pages and formatting.
/// </summary>
public class PptxContentTests
{
    private const string PptxMime = "application/vnd.openxmlformats-officedocument.presentationml.presentation";
    private const string OfficeRels = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    private const string Namespaces =
        "xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\" " +
        "xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" " +
        "xmlns:a14=\"http://schemas.microsoft.com/office/drawing/2010/main\" " +
        "xmlns:m=\"http://schemas.openxmlformats.org/officeDocument/2006/math\" " +
        "xmlns:mc=\"http://schemas.openxmlformats.org/markup-compatibility/2006\" " +
        "xmlns:c=\"http://schemas.openxmlformats.org/drawingml/2006/chart\" " +
        "xmlns:r=\"" + OfficeRels + "\"";

    private static byte[] Zip(IEnumerable<(string Name, string Content)> parts)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, content) in parts)
            {
                using var s = zip.CreateEntry(name).Open();
                s.Write(Encoding.UTF8.GetBytes(content));
            }
        return ms.ToArray();
    }

    private static string Rels(params (string Id, string Type, string Target)[] rels) =>
        "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
        string.Concat(rels.Select(r => $"<Relationship Id=\"{r.Id}\" Type=\"{OfficeRels}/{r.Type}\" Target=\"{r.Target}\"/>")) +
        "</Relationships>";

    /// <summary>A deck showing the numbered slide parts in the order given.</summary>
    private static byte[] Deck((int Part, string Shapes)[] slides, params (string, string)[] parts)
    {
        var all = new List<(string, string)>
        {
            ("ppt/presentation.xml", $"<p:presentation {Namespaces}><p:sldIdLst>" +
                string.Concat(slides.Select((s, i) => $"<p:sldId id=\"{256 + i}\" r:id=\"rId{s.Part}\"/>")) +
                "</p:sldIdLst></p:presentation>"),
            ("ppt/_rels/presentation.xml.rels", Rels(slides.OrderBy(s => s.Part)
                .Select(s => ($"rId{s.Part}", "slide", $"slides/slide{s.Part}.xml")).ToArray())),
        };
        foreach (var (part, shapes) in slides)
            all.Add(($"ppt/slides/slide{part}.xml", $"<p:sld {Namespaces}><p:cSld><p:spTree>{shapes}</p:spTree></p:cSld></p:sld>"));
        return Zip(all.Concat(parts));
    }

    private static byte[] OneSlide(string shapes, params (string, string)[] parts) => Deck([(1, shapes)], parts);

    private static string Run(string text, string properties = "") => $"<a:r><a:rPr {properties}/><a:t>{text}</a:t></a:r>";

    private static string Shape(string paragraphs, string placeholder = "") =>
        "<p:sp><p:nvSpPr><p:nvPr>" + (placeholder.Length > 0 ? $"<p:ph type=\"{placeholder}\"/>" : "") +
        $"</p:nvPr></p:nvSpPr><p:txBody>{paragraphs}</p:txBody></p:sp>";

    private static string Para(string text) => $"<a:p>{Run(text)}</a:p>";

    private static string NotesPage(string text) =>
        $"<p:notes {Namespaces}><p:cSld><p:spTree>{Shape(Para("77"), "sldNum")}{Shape(text, "body")}</p:spTree></p:cSld></p:notes>";

    private static ExtractedDocument Extract(byte[] pptx, OutputFormat format)
    {
        var doc = new PptxExtractor().Extract(pptx, PptxMime, new ExtractionConfig { OutputFormat = format });
        return Derive.DeriveExtractionResult(doc, includeDocumentStructure: false, format);
    }

    private static string[] Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    [Fact]
    public void SlidesFollowThePresentationNotTheirPartNumbers()
    {
        var pptx = Deck([(3, Shape(Para("Opening"), "title")), (1, Shape(Para("Middle"), "title")), (2, Shape(Para("End"), "title"))]);

        Assert.Equal(new[] { "Opening", "Middle", "End" }, Lines(Extract(pptx, OutputFormat.Plain).Content));
    }

    [Fact]
    public void NotesGoWithTheSlideWhoseRelationshipNamesThem()
    {
        var pptx = Deck([(1, Shape(Para("One"), "title")), (2, Shape(Para("Two"), "title"))],
            ("ppt/slides/_rels/slide1.xml.rels", Rels(("rId9", "notesSlide", "../notesSlides/notesSlide2.xml"))),
            ("ppt/slides/_rels/slide2.xml.rels", Rels(("rId9", "notesSlide", "/ppt/notesSlides/notesSlide7.xml"))),
            ("ppt/notesSlides/notesSlide2.xml", NotesPage(Para("About one"))),
            ("ppt/notesSlides/notesSlide7.xml", NotesPage(Para("About two") + Para("More"))));

        var document = Extract(pptx, OutputFormat.Plain);

        Assert.Equal(new[] { "About one", "About two\nMore" }, document.Pages!.Select(page => page.SpeakerNotes));
        Assert.Equal(new[] { "One", "About one", "Two", "About two", "More" }, Lines(document.Content));
    }

    [Fact]
    public void NotesAreOnTheirPageInEveryFormat()
    {
        var pptx = OneSlide(Shape(Para("Title"), "title") + Shape(Para("Body")),
            ("ppt/slides/_rels/slide1.xml.rels", Rels(("rId9", "notesSlide", "../notesSlides/notesSlide1.xml"))),
            ("ppt/notesSlides/notesSlide1.xml", NotesPage(Para("Speak up"))));

        foreach (var format in new[] { OutputFormat.Plain, OutputFormat.Markdown })
            Assert.Equal("Speak up", Assert.Single(Extract(pptx, format).Pages!).SpeakerNotes);
        Assert.Equal("## Title\n\nBody\n\n<!-- Speaker notes:\nSpeak up\n-->", Extract(pptx, OutputFormat.Markdown).Content.Trim());
    }

    [Fact]
    public void NotesCannotEndTheirCommentAndKeepTheirCharacters()
    {
        var pptx = Deck([(1, Shape(Para("One"), "title")), (2, Shape(Para("Two"), "title"))],
            ("ppt/slides/_rels/slide1.xml.rels", Rels(("rId9", "notesSlide", "../notesSlides/notesSlide1.xml"))),
            ("ppt/notesSlides/notesSlide1.xml", NotesPage(Para("A --&gt; B, a_b and *c*") + Para("&lt;!-- x --&gt;"))));

        Assert.Equal(
            "## One\n\n<!-- Speaker notes:\nA --&gt; B, a_b and *c*\n<!-- x --&gt;\n-->\n\n## Two",
            Extract(pptx, OutputFormat.Markdown).Content.Trim());
    }

    [Fact]
    public void ASlideWithNothingButNotesIsABlankPage()
    {
        var pptx = OneSlide("",
            ("ppt/slides/_rels/slide1.xml.rels", Rels(("rId9", "notesSlide", "../notesSlides/notesSlide1.xml"))),
            ("ppt/notesSlides/notesSlide1.xml", NotesPage(Para("Speak up"))));

        var page = Assert.Single(Extract(pptx, OutputFormat.Plain).Pages!);
        Assert.Equal("", page.Content.Trim());
        Assert.True(page.IsBlank);
        Assert.Equal("Speak up", page.SpeakerNotes);
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("markdown")]
    public void EverySlideIsAPageWithItsOwnText(string format)
    {
        string list = Shape("<a:p><a:pPr><a:buChar char=\"-\"/></a:pPr>" + Run("Item") + "</a:p>");
        var pptx = Deck([(1, Shape(Para("First"), "title") + list), (2, ""), (3, Shape(Para(new string('x', 120))))]);

        var pages = Extract(pptx, OutputFormat.FromString(format)).Pages!;

        Assert.Equal(new uint[] { 1, 2, 3 }, pages.Select(p => p.PageNumber));
        Assert.Equal(new[] { "First\n\nItem", "", new string('x', 120) }, pages.Select(p => p.Content));
    }

    [Theory]
    [InlineData("../charts/chart1.xml")]
    [InlineData("/ppt/charts/chart1.xml")]
    public void AChartLinkMayBeRelativeOrAbsolute(string target)
    {
        var pptx = OneSlide(
            "<p:graphicFrame><a:graphic><a:graphicData uri=\"http://schemas.openxmlformats.org/drawingml/2006/chart\">" +
            "<c:chart r:id=\"rId2\"/></a:graphicData></a:graphic></p:graphicFrame>",
            ("ppt/slides/_rels/slide1.xml.rels", Rels(("rId2", "chart", target))),
            ("ppt/charts/chart1.xml", $"<c:chartSpace {Namespaces}><c:v>12.5</c:v></c:chartSpace>"));

        Assert.Equal("12.5", Extract(pptx, OutputFormat.Plain).Content.Trim());
    }

    [Fact]
    public void FormattingMarkersStayOnTheirLineAndUnderlineIsNotEscaped()
    {
        var pptx = OneSlide(Shape(Para("Title"), "title") +
            Shape("<a:p>" + Run("Bold ", "b=\"1\"") + Run("still", "b=\"1\"") + Run(" plain") + "</a:p>" +
                  "<a:p>" + Run("Ünder ", "u=\"sng\"") + Run("line") + "</a:p>"));

        string text = Extract(pptx, OutputFormat.Markdown).Content;

        Assert.Contains("**Bold still** plain\n", text);
        Assert.DoesNotContain("\\<", text);
        Assert.Contains("<u>Ünder</u> line", text);
    }

    [Fact]
    public void BoldLinesStayLines()
    {
        var pptx = OneSlide(Shape(Para("T"), "title") + Shape("<a:p>" + Run("One", "b=\"1\"") + "</a:p>") + Shape("<a:p>" + Run("Two", "b=\"1\"") + "</a:p>"));

        Assert.Equal("## T\n\n**One**\n\n**Two**", Extract(pptx, OutputFormat.Markdown).Content.Trim());
    }

    [Fact]
    public void ACellsMarkersHugItsText()
    {
        static string Cell(string paragraphs) => $"<a:tc><a:txBody>{paragraphs}</a:txBody></a:tc>";
        var pptx = OneSlide(
            "<p:graphicFrame><a:graphic><a:graphicData uri=\"http://schemas.openxmlformats.org/drawingml/2006/table\"><a:tbl><a:tr>" +
            Cell("<a:p>" + Run("Un", "b=\"1\"") + Run("it ", "b=\"1\"") + Run("(m)") + "</a:p>") + Cell(Para("a|b") + Para("--- c")) +
            "</a:tr></a:tbl></a:graphicData></a:graphic></p:graphicFrame>");

        var tables = Extract(pptx, OutputFormat.Markdown).Tables!;

        Assert.Equal(new[] { "**Unit** (m)", "a|b --- c" }, tables[0].Cells[0]);
    }

    [Fact]
    public void ATableOverTheCellLimitKeepsWhatFits()
    {
        string row = $"<a:tr><a:tc><a:txBody>{Para("a")}</a:txBody></a:tc><a:tc><a:txBody>{Para("b")}</a:txBody></a:tc></a:tr>";
        var pptx = OneSlide(
            "<p:graphicFrame><a:graphic><a:graphicData uri=\"http://schemas.openxmlformats.org/drawingml/2006/table\"><a:tbl>" +
            row + row + "</a:tbl></a:graphicData></a:graphic></p:graphicFrame>" + Shape(Para("After")));

        var doc = new PptxExtractor().Extract(pptx, PptxMime, new ExtractionConfig { SecurityLimits = new SecurityLimits { MaxTableCells = 2 } });

        Assert.Equal(new[] { "a", "b" }, Assert.Single(Assert.Single(doc.Tables).Cells));
        Assert.Contains(doc.Elements, e => e.Text == "After");
        Assert.Contains(doc.ProcessingWarnings, w => w.Message.Contains("max_table_cells"));
    }

    [Fact]
    public void AWordSplitOverRunsStaysAWord()
    {
        var pptx = OneSlide(Shape("<a:p>" + Run("Implem") + Run("entation", "i=\"1\"") + "</a:p>"));

        Assert.Equal("Implementation", Extract(pptx, OutputFormat.Plain).Content.Trim());
    }

    [Fact]
    public void ALineThatStartsWithANumberIsNotAList()
    {
        var pptx = OneSlide(Shape(Para("Agenda"), "title") + Shape(Para("1. Welcome")));

        Assert.Equal(new[] { "Agenda", "1. Welcome" }, Lines(Extract(pptx, OutputFormat.Plain).Content));
    }

    [Fact]
    public void DeeperListItemsNest()
    {
        static string Item(int level, string text) =>
            $"<a:p><a:pPr lvl=\"{level}\"><a:buChar char=\"-\"/></a:pPr>{Run(text)}</a:p>";
        var pptx = OneSlide(Shape(Para("T"), "title") + Shape(Item(1, "a") + Item(3, "b") + Item(1, "c")));

        Assert.Equal("## T\n\n- a\n  - b\n- c", Extract(pptx, OutputFormat.Markdown).Content.Trim());
    }

    [Fact]
    public void AShapeWithAnEquationIsReadFromTheChoiceThatHoldsIt()
    {
        var pptx = OneSlide("<mc:AlternateContent><mc:Choice Requires=\"a14\">" +
            Shape("<a:p>" + Run("Area ") + "<a14:m><m:oMath><m:r><m:t>x+1</m:t></m:r></m:oMath></a14:m>" + Run(" here") + "</a:p>") +
            "</mc:Choice><mc:Fallback>" + Shape(Para("stand-in")) + "</mc:Fallback></mc:AlternateContent>");

        Assert.Equal("Area x+1 here", Extract(pptx, OutputFormat.Plain).Content.Trim());
    }
}
