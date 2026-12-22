using XRay.Content.Core;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>How the blocks of a page, of a list item and of a cell stand beside the text around them.</summary>
public class HtmlBlockFlowTests
{
    private static string Extract(string html, OutputFormat format) =>
        new Extractor().Extract(ExtractInput.FromBytes(System.Text.Encoding.UTF8.GetBytes(html), "text/html"),
            new ExtractionConfig { OutputFormat = format }).Results[0].Content.TrimEnd('\n');

    private static string Markdown(string html) => Extract("<html><body>" + html + "</body></html>", OutputFormat.Markdown);
    private static string Plain(string html) => Extract("<html><body>" + html + "</body></html>", OutputFormat.Plain);
    private static string Json(string html) => Extract("<html><body>" + html + "</body></html>", OutputFormat.Json);

    [Fact]
    public void ATableInAParagraphIsReadOnce()
    {
        const string html = "<p>before<table><tr><td>cell</td></tr></table> after</p>";
        Assert.Equal("cell\n\nbefore after", Plain(html));
    }

    [Fact]
    public void TextAfterABlockOfAnItemStaysInTheItem()
    {
        Assert.Equal("- two\n  * n1\n\n  tail", Markdown("<ul><li>two<ul><li>n1</li></ul>tail</li></ul>"));
        Assert.Equal("- c\n\n  **d**", Markdown("<ul><li><div>c</div><b>d</b></li></ul>"));
    }

    [Fact]
    public void AHeadingAndAQuoteInAnItemBeginTheirOwnLine()
    {
        Assert.Equal("- q\n  ### H\n  i", Markdown("<ul><li>q<h3>H</h3>i</li></ul>"));
        Assert.Equal("- after\n  > one\n  >\n  > two\n\n  z", Markdown("<ul><li>after<blockquote><p>one</p><p>two</p></blockquote>z</li></ul>"));
    }

    [Fact]
    public void APageWrittenInsideOneFormIsThePage()
    {
        Assert.Equal("NTSB: **S**\n\ntext", Markdown("<form method=post><center>NTSB: <b>S</b></center><p>text</p></form>"));
        Assert.Equal("text", Markdown("<form><p>search</p></form><p>text</p>"));
    }

    [Fact]
    public void ARuleInACellIsFollowedByTheBlockAfterIt()
    {
        Assert.Contains("--- Q z", Json("<table><tr><td><hr><blockquote>Q</blockquote>z</td><td>x</td></tr></table>"));
    }

    [Theory]
    [InlineData("<h2><img src=\"p.jpg\" alt=\"Photo\">DEA</h2>", "## Photo DEA")]
    [InlineData("<h2>DEA<img src=\"p.jpg\" alt=\"Photo\"></h2>", "## DEA Photo")]
    [InlineData("<h2><img src=\"p.jpg\" alt=\"Photo\">, 1999</h2>", "## Photo, 1999")]
    public void TheWordsOfAPictureStandApartFromTheTextBesideIt(string html, string expected) =>
        Assert.Equal(expected, Markdown(html));

    [Fact]
    public void ASpaceEndingAnElementIsKeptBesideAWordOnly()
    {
        Assert.Equal("the *name* spp.", Markdown("<p>the <i>name </i> spp.</p>"));
        Assert.Equal("the name spp.", Plain("<p>the <i>name </i> spp.</p>"));
    }

    [Fact]
    public void TheTextOfANestedTableIsInThePlainTextOfItsCell()
    {
        Assert.Equal("a i1 i2 i3 c z", Plain("<table><tr><td>a<table><tr><td>i1</td><td>i2</td></tr><tr><td>i3</td></tr></table>c</td><td>z</td></tr></table>"));
        Assert.Equal("a b", Plain("<table><tr><td><div>a</div> <div> b</div></td></tr></table>").Replace("  ", "!"));
    }

    [Fact]
    public void ACellHoldsTextWithoutTheEscapesOfMarkdown()
    {
        Assert.Contains("\"template<typename T>\"", Json("<table><tr><td>template&lt;typename T></td><td>x</td></tr></table>"));
        Assert.Contains("\"x+1\"", Json("<table><tr><td><math><mi>x</mi><mo>+</mo><mn>1</mn></math></td><td>x</td></tr></table>"));
    }

    [Theory]
    [InlineData("<b>a</b><strong>b</strong>", "**ab**")]
    [InlineData("<i>a</i><em>b</em>", "*ab*")]
    [InlineData("<b>a</b> <b>b</b>", "**a** **b**")]
    [InlineData("<code>a</code><kbd>b</kbd>", "`ab`")]
    public void MarksThatTouchAreJoined(string html, string expected) =>
        Assert.Equal(expected, Markdown("<p>" + html + "</p>"));

    [Fact]
    public void AnAddressBrokenOverLinesIsOneLine() =>
        Assert.Equal("a [k](<x  y>)", Markdown("<p>a <a href=\"x\n y\">k</a></p>"));

    [Fact]
    public void ALineBreakThatEndsThePageBreaksNothing()
    {
        Assert.Equal("line1", Markdown("<p>line1<br><b> </b></p>"));
        Assert.Equal("text", Markdown("text<br>"));
    }

    [Fact]
    public void ALinkHoldingOnlyACommentIsNamedByItsAddress() =>
        Assert.Contains("(http://a.example/x)", Markdown("<p>see <a href=\"http://a.example/x\"><!-- logo --></a></p>"));

    [Fact]
    public void ALinkAroundAScriptKeepsWhatItSays() =>
        Assert.Equal("ab", Markdown("<p>a<script>x()</script>b</p>"));

    [Fact]
    public void ADrawingKeepsItsPictureAndItsStyle()
    {
        string markdown = Markdown("<svg><style><![CDATA[.a>b{}]]></style><image xlink:href=\"c.jpg\"/><rect x=\"1\"/></svg>");
        string data = markdown[(markdown.IndexOf("base64,", StringComparison.Ordinal) + 7)..markdown.LastIndexOf(')')];
        Assert.Equal("<svg><style>.a&gt;b{}</style><image xlink:href=\"c.jpg\" /><rect x=\"1\" /></svg>",
            System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(data)));
    }

    private static string Mail(string headers, string html) =>
        new Extractor().Extract(ExtractInput.FromBytes(System.Text.Encoding.ASCII.GetBytes(
            "From: a@example.com\r\n" + headers + "MIME-Version: 1.0\r\nContent-Type: text/html; charset=utf-8\r\n\r\n" + html), "message/rfc822"),
            new ExtractionConfig { OutputFormat = OutputFormat.Json }).Results[0].Content;

    [Fact]
    public void ACellBesideARowspanOfAMailKeepsItsColumn()
    {
        string json = Mail("Subject: t\r\n", "<table><tr><td rowspan=2>a</td><td>b</td></tr><tr><td>c</td></tr></table>");
        Assert.Contains("[\"\",\"c\"]", json);
    }

    [Fact]
    public void AHeaderCutInsideACharacterIsDecodedWhole() =>
        Assert.Contains("caf\u00e9 bar", Mail("Subject: =?UTF-8?Q?caf=C3?=\r\n =?utf-8?Q?=A9_bar?=\r\n", "<p>x</p>"));

    [Theory]
    [InlineData("alt", "caption", "alt. caption")]
    [InlineData("same", " same ", "same")]
    [InlineData(null, "caption", "caption")]
    [InlineData(" ", "", null)]
    public void AFigureSaysItsAlternativeTextAndItsCaption(string? alt, string? caption, string? expected) =>
        Assert.Equal(expected, Internal.Markup.MarkupHelpers.FigureText(alt, caption));

    [Fact]
    public void ANestedTableOfABookStaysInItsCell()
    {
        var nodes = Internal.Epub.EpubHtmlStructure.BuildDocumentStructure(
            "<body><table><tr><td>a<table><tr><td>i</td><td>j</td></tr></table>b</td><td>c</td></tr></table><p>after</p></body>");
        var cells = nodes.Single(n => n.Content.Grid is not null).Content.Grid!.Cells;
        Assert.Equal(["a  i jb", "c"], cells.Select(c => c.Content));
    }

    [Fact]
    public void TheLanguageOfABodyOpenedEarlyIsKept() =>
        Assert.Equal("EN-US", new Extractor().Extract(ExtractInput.FromBytes(System.Text.Encoding.UTF8.GetBytes(
            "<html><head><o:SmartTagType name=\"place\"/></head><body lang=EN-US><p>a</p></body></html>"), "text/html"),
            new ExtractionConfig()).Results[0].Metadata.Language);
}
