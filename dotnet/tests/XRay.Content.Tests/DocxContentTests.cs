using System.IO.Compression;
using System.Text;
using XRay.Content.Core;
using XRay.Content.Extractors;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>
/// Text that WordprocessingML holds in places other than a plain <c>w:p/w:r/w:t</c>: wrapped in content controls,
/// written as an element, drawn in shapes or charts, or in a notes part.
/// </summary>
public class DocxContentTests
{
    private const string DocxMime = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

    private const string Namespaces =
        "xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\" " +
        "xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" " +
        "xmlns:mc=\"http://schemas.openxmlformats.org/markup-compatibility/2006\" " +
        "xmlns:wp=\"http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing\" " +
        "xmlns:wps=\"http://schemas.microsoft.com/office/word/2010/wordprocessingShape\" " +
        "xmlns:wpg=\"http://schemas.microsoft.com/office/word/2010/wordprocessingGroup\" " +
        "xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" " +
        "xmlns:c=\"http://schemas.openxmlformats.org/drawingml/2006/chart\" " +
        "xmlns:v=\"urn:schemas-microsoft-com:vml\" " +
        "xmlns:m=\"http://schemas.openxmlformats.org/officeDocument/2006/math\"";

    private static byte[] Docx(string body, params (string Name, string Content)[] parts)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, content) in parts.Prepend(
                ("word/document.xml", $"<w:document {Namespaces}><w:body>{body}</w:body></w:document>")))
            {
                using var s = zip.CreateEntry(name).Open();
                s.Write(Encoding.UTF8.GetBytes(content));
            }
        return ms.ToArray();
    }

    private static string Render(byte[] docx, OutputFormat format)
    {
        var doc = new DocxExtractor().Extract(docx, DocxMime, new ExtractionConfig { OutputFormat = format });
        return Derive.DeriveExtractionResult(doc, includeDocumentStructure: false, format).Content.Trim();
    }

    private static string Plain(string body, params (string, string)[] parts) =>
        Render(Docx(body, parts), OutputFormat.Plain);

    private static string Markdown(string body, params (string, string)[] parts) =>
        Render(Docx(body, parts), OutputFormat.Markdown);

    private static string Run(string text) => $"<w:r><w:t xml:space=\"preserve\">{text}</w:t></w:r>";

    private static string Para(string text) => $"<w:p>{Run(text)}</w:p>";

    private static string Notes(string kind, params string[] notes) =>
        $"<w:{kind}s {Namespaces}>{string.Concat(notes)}</w:{kind}s>";

    private static string Note(string kind, int id, string text, string type = "") =>
        $"<w:{kind} {type} w:id=\"{id}\">{Para(text)}</w:{kind}>";

    private static int Count(string text, string part) => text.Split(part).Length - 1;

    // ── wrappers ───────────────────────────────────────────────────────────────

    [Fact]
    public void BlocksInsideContentControlsAreRead()
    {
        string text = Plain(
            "<w:sdt><w:sdtPr/><w:sdtContent>" + Para("Outer") +
            "<w:sdt><w:sdtContent>" + Para("Nested") + "</w:sdtContent></w:sdt>" +
            "<w:tbl><w:tr><w:tc>" + Para("Cell") + "</w:tc></w:tr></w:tbl>" +
            "</w:sdtContent></w:sdt><w:customXml>" + Para("Custom") + "</w:customXml>" + Para("After"));

        Assert.Equal(new[] { "Outer", "Nested", "Cell", "Custom", "After" },
            text.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public void RunsInsideWrappersKeepTheirPlace()
    {
        string text = Plain("<w:p>" + Run("a ") +
            "<w:sdt><w:sdtContent>" + Run("b ") + "</w:sdtContent></w:sdt>" +
            "<w:smartTag>" + Run("c ") + "</w:smartTag>" +
            "<w:ins w:id=\"1\">" + Run("d ") + "</w:ins>" +
            "<w:del w:id=\"2\"><w:r><w:delText>gone </w:delText></w:r></w:del>" +
            "<w:fldSimple w:instr=\"TITLE\">" + Run("e ") + "</w:fldSimple>" +
            "<w:bdo w:val=\"rtl\">" + Run("f") + "</w:bdo></w:p>");

        Assert.Equal("a b c d e f", text);
    }

    [Fact]
    public void RowsAndCellsInsideContentControlsAreRead()
    {
        string docx =
            "<w:tbl><w:tr><w:tc>" + Para("h1") + "</w:tc><w:tc>" + Para("h2") + "</w:tc></w:tr>" +
            "<w:sdt><w:sdtContent><w:tr><w:tc>" + Para("a") + "</w:tc>" +
            "<w:sdt><w:sdtContent><w:tc><w:sdt><w:sdtContent>" + Para("b") + "</w:sdtContent></w:sdt></w:tc></w:sdtContent></w:sdt>" +
            "</w:tr></w:sdtContent></w:sdt></w:tbl>";

        var doc = new DocxExtractor().Extract(Docx(docx), DocxMime, new ExtractionConfig());

        Assert.Equal(new[] { "h1|h2", "a|b" }, doc.Tables[0].Cells.Select(r => string.Join('|', r)));
    }

    // ── characters written as elements ─────────────────────────────────────────

    [Fact]
    public void NonBreakingHyphensAndSymbolsAreCharacters()
    {
        string text = Plain("<w:p><w:r><w:noBreakHyphen/><w:t xml:space=\"preserve\">14 </w:t>" +
            "<w:sym w:font=\"Symbol\" w:char=\"F0B0\"/><w:t xml:space=\"preserve\">C, 2 </w:t>" +
            "<w:sym w:font=\"Symbol\" w:char=\"F0B4\"/><w:t xml:space=\"preserve\"> 3, </w:t>" +
            "<w:sym w:font=\"Symbol\" w:char=\"F02D\"/><w:t xml:space=\"preserve\">1 </w:t>" +
            "<w:sym w:font=\"Wingdings\" w:char=\"F0FC\"/>" +
            "<w:sym w:font=\"Unknown Font\" w:char=\"0041\"/><w:sym w:font=\"Symbol\" w:char=\"zz\"/></w:r></w:p>");

        Assert.Equal("\u201114 °C, 2 × 3, −1 ✓A\uFFFD", text);
    }

    [Fact]
    public void CarriageReturnsAndPositionedTabsSeparateWords()
    {
        Assert.Equal("one\ttwo\nthree",
            Plain("<w:p><w:r><w:t>one</w:t><w:ptab/><w:t>two</w:t><w:cr/><w:t>three</w:t></w:r></w:p>"));
    }

    // ── notes ──────────────────────────────────────────────────────────────────

    [Fact]
    public void NotesNumberedZeroAndOneAreNotes()
    {
        string body = "<w:p>" + Run("First") + "<w:r><w:footnoteReference w:id=\"0\"/></w:r>" +
                      Run(" second") + "<w:r><w:footnoteReference w:id=\"1\"/></w:r></w:p>";
        var part = ("word/footnotes.xml", Notes("footnote",
            Note("footnote", 5, "RULE", "w:type=\"separator\""),
            Note("footnote", 0, "Note zero"), Note("footnote", 1, "Note one")));

        string text = Plain(body, part);

        Assert.StartsWith("First[^1] second[^2]", text);
        Assert.Contains("Note zero", text);
        Assert.Contains("Note one", text);
        Assert.DoesNotContain("RULE", text);
    }

    [Fact]
    public void EachMarkerPointsAtItsOwnNoteAndIsWrittenOnce()
    {
        string body = "<w:p>" + Run("Alpha") + "<w:r><w:footnoteReference w:id=\"7\"/></w:r>" +
                      Run(" beta") + "<w:r><w:endnoteReference w:id=\"7\"/></w:r>" + Run(" gamma") + "</w:p>";
        var parts = new[]
        {
            ("word/footnotes.xml", Notes("footnote", Note("footnote", 7, "The footnote"))),
            ("word/endnotes.xml", Notes("endnote", Note("endnote", 7, "The endnote"))),
        };

        string text = Markdown(body, parts);

        Assert.StartsWith("Alpha[^1] beta[^2] gamma\n", text);
        Assert.Matches(@"\[\^1\]:\s+The footnote", text);
        Assert.Matches(@"\[\^2\]:\s+The endnote", text);
        Assert.Equal(2, Count(text, "[^1]"));
        Assert.Equal(2, Count(text, "[^2]"));
    }

    [Fact]
    public void ANoteReferredToFromATableHasItsNumber()
    {
        string body = "<w:tbl><w:tr><w:tc><w:p>" + Run("Cell") +
            "<w:r><w:footnoteReference w:id=\"3\"/></w:r></w:p></w:tc></w:tr></w:tbl>" +
            "<w:p>" + Run("Text") + "<w:r><w:footnoteReference w:id=\"2\"/></w:r></w:p>";
        var part = ("word/footnotes.xml", Notes("footnote",
            Note("footnote", 2, "From the text"), Note("footnote", 3, "From the table")));

        string text = Markdown(body, part);

        Assert.Contains("Cell[^1]", text);
        Assert.Contains("Text[^2]", text);
        Assert.Matches(@"\[\^1\]:\s+From the table", text);
        Assert.Matches(@"\[\^2\]:\s+From the text", text);
    }

    // ── drawings ───────────────────────────────────────────────────────────────

    private static string Box(string text) =>
        "<wps:wsp><wps:txbx><w:txbxContent>" + text + "</w:txbxContent></wps:txbx></wps:wsp>";

    private static string Drawing(string graphic) =>
        "<w:r><w:drawing><wp:inline><a:graphic><a:graphicData>" + graphic + "</a:graphicData></a:graphic></wp:inline></w:drawing></w:r>";

    [Fact]
    public void EveryBoxOfAGroupIsReadOnce()
    {
        string group = "<wpg:wgp>" + Box(Para("Director")) + Box(Para("Finance") + Para("Payroll")) + Box(Para("Legal")) + "</wpg:wgp>";
        string text = Plain("<w:p><mc:AlternateContent><mc:Choice Requires=\"wpg\">" + Drawing(group) +
            "</mc:Choice><mc:Fallback><w:r><w:pict><v:group><v:textbox><w:txbxContent>" + Para("Director") +
            "</w:txbxContent></v:textbox></v:group></w:pict></w:r></mc:Fallback></mc:AlternateContent></w:p>");

        Assert.Equal(new[] { "Director", "Finance", "Payroll", "Legal" },
            text.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public void EveryBoxOfAVmlGroupIsRead()
    {
        string text = Plain("<w:p><w:r><w:pict><v:group>" +
            "<v:shape><v:textbox><w:txbxContent>" + Para("Left") + "</w:txbxContent></v:textbox></v:shape>" +
            "<v:shape><v:textbox><w:txbxContent>" + Para("Right") + "</w:txbxContent></v:textbox></v:shape>" +
            "</v:group></w:pict></w:r></w:p>");

        Assert.Equal(new[] { "Left", "Right" }, text.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public void ABoxAnchoredInACellIsReadOnceInThatCell()
    {
        string drawing = "<mc:AlternateContent><mc:Choice Requires=\"wps\">" + Drawing(Box(Para("Boxed"))) +
            "</mc:Choice><mc:Fallback><w:r><w:pict><v:textbox><w:txbxContent>" + Para("Boxed") +
            "</w:txbxContent></v:textbox></w:pict></w:r></mc:Fallback></mc:AlternateContent>";
        var doc = new DocxExtractor().Extract(
            Docx("<w:tbl><w:tr><w:tc>" + Para("Left") + "</w:tc><w:tc><w:p>" + Run("Cell") + drawing + "</w:p></w:tc></w:tr></w:tbl>"),
            DocxMime, new ExtractionConfig());

        Assert.Equal(new[] { "Left", "Cell\nBoxed" }, doc.Tables[0].Cells[0]);
        Assert.DoesNotContain(doc.Elements, e => e.Text.Contains("Boxed"));
    }

    [Theory]
    [InlineData("charts/chart1.xml")]
    [InlineData("/word/charts/chart1.xml")]
    public void ChartTextIsRead(string target)
    {
        string text = Plain("<w:p>" + Drawing("<c:chart r:id=\"rId4\"/>") + "</w:p>",
            ("word/_rels/document.xml.rels",
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                "<Relationship Id=\"rId4\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/chart\" " +
                $"Target=\"{target}\"/></Relationships>"),
            ("word/charts/chart1.xml",
                $"<c:chartSpace {Namespaces}><c:chart><c:title><c:tx><c:rich><a:p><a:r><a:t>Sales</a:t></a:r></a:p></c:rich></c:tx></c:title>" +
                "<c:plotArea><c:ser><c:cat><c:strCache><c:pt><c:v>North</c:v></c:pt></c:strCache></c:cat>" +
                "<c:val><c:numCache><c:pt><c:v>42.5</c:v></c:pt></c:numCache></c:val></c:ser></c:plotArea></c:chart></c:chartSpace>"));

        Assert.Equal("Sales\nNorth, 42.5", text);
    }

    // ── headings, equations ────────────────────────────────────────────────────

    [Fact]
    public void OutlineLevelTenIsBodyText()
    {
        string styles = $"<w:styles {Namespaces}>" +
            "<w:style w:styleId=\"Base\"><w:name w:val=\"heading 1\"/><w:pPr><w:outlineLvl w:val=\"0\"/></w:pPr></w:style>" +
            "<w:style w:styleId=\"Body\"><w:name w:val=\"Body\"/><w:basedOn w:val=\"Base\"/><w:pPr><w:outlineLvl w:val=\"9\"/></w:pPr></w:style></w:styles>";
        static string Styled(string style, string text) =>
            $"<w:p><w:pPr><w:pStyle w:val=\"{style}\"/></w:pPr>{Run(text)}</w:p>";

        Assert.Equal("# A heading\n\nBody text",
            Markdown(Styled("Base", "A heading") + Styled("Body", "Body text"), ("word/styles.xml", styles)));
    }

    [Fact]
    public void AnInlineEquationStaysInItsSentence()
    {
        string body = "<w:p>" + Run("Let ") + "<m:oMath><m:r><m:t>x+1</m:t></m:r></m:oMath>" + Run(" be even.") + "</w:p>";

        Assert.Equal("Let $x+1$ be even.", Plain(body));
        Assert.Equal("Let $x+1$ be even.", Markdown(body));
    }

    [Fact]
    public void ADisplayEquationIsABlock()
    {
        string body = Para("Before") +
            "<w:p><m:oMathPara><m:oMath><m:r><m:t>x+1</m:t></m:r></m:oMath></m:oMathPara></w:p>";

        Assert.Equal("Before\n\n$$\nx+1\n$$", Markdown(body));
    }
}
