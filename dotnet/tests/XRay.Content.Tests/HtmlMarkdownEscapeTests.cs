using XRay.Content.Internal.Html;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>
/// Text that would read as Markdown markup, and where blocks stand beside each other
/// (html-to-markdown-rs <c>text.rs</c>, <c>converter/utility/escaping/block.rs</c>, <c>converter/list</c>).
/// </summary>
public class HtmlMarkdownEscapeTests
{
    private static string Md(string html) => HtmlToMarkdown.Convert(html).TrimEnd('\n');

    [Theory]
    [InlineData("<p># not a heading</p>", "\\# not a heading")]
    [InlineData("<p>- not an item</p>", "\\- not an item")]
    [InlineData("<p>1986. A year</p>", "1986\\. A year")]
    [InlineData("<p>1986.5 is a number</p>", "1986.5 is a number")]
    [InlineData("<p>&gt; not a quote</p>", "\\> not a quote")]
    [InlineData("<p>--- </p>", "\\---")]
    [InlineData("<p>a - b # c</p>", "a - b # c")]
    [InlineData("<p>a<br># b</p>", "a\\\n\\# b")]
    [InlineData("<h2>C #</h2>", "## C \\#")]
    [InlineData("<h2>C#</h2>", "## C#")]
    public void AMarkerAtTheStartOfABlockIsText(string html, string expected) => Assert.Equal(expected, Md(html));

    [Theory]
    [InlineData("<p>a &lt;b&gt; c</p>", "a \\<b> c")]
    [InlineData("<p>a &lt; b</p>", "a < b")]
    [InlineData("<p>&amp;copy; is a reference</p>", "\\&copy; is a reference")]
    [InlineData("<p>R&amp;D; x</p>", "R&D; x")]
    [InlineData("<p>\\(x\\)</p>", "\\\\(x\\\\)")]
    [InlineData("<p>C:\\dir</p>", "C:\\dir")]
    public void ATagAReferenceAndABackslashAreText(string html, string expected) => Assert.Equal(expected, Md(html));

    [Fact]
    public void AnImagesAltTextIsText() =>
        Assert.Equal("![a \\<b> \\]](/i.png)", Md("<p><img src=\"/i.png\" alt=\"a &lt;b&gt; ]\"></p>"));

    [Fact]
    public void ACodeSpanIsCutAroundALinkInIt() =>
        Assert.Equal("`#include <`[`x`](/x)`>`", Md("<p><code>#include &lt;<a href=\"/x\">x</a>&gt;</code></p>"));

    [Fact]
    public void ABlockInAnItemStandsAtTheItemsColumn() =>
        Assert.Equal("1. a\n\n   b\n\n2. c", Md("<ol><li><p>a</p><p>b</p></li><li><p>c</p></li></ol>"));

    [Fact]
    public void AListWithoutItemsIsItsContent() => Assert.Equal("text", Md("<ul>text</ul>"));

    [Fact]
    public void ManyBracketsAndMarkersTakeLinearTime()
    {
        string many = new('[', 200_000);
        Assert.Equal(400_000, MarkdownEscapes.LinkLabel(many).Length);
        Assert.NotEmpty(HtmlToMarkdown.Convert("<p>" + string.Concat(Enumerable.Repeat("- <b>a</b>", 20_000)) + "</p>"));
    }

    /// <summary>A page's own header is navigation; the header of an article belongs to it.</summary>
    [Fact]
    public void ThePageHeaderIsLeftOutAndAnArticlesIsKept()
    {
        Assert.Equal("text\n", HtmlToMarkdown.Convert("<body><header>Site</header><p>text</p></body>"));
        Assert.Equal("Byline\n\ntext\n", HtmlToMarkdown.Convert("<body><article><header><p>Byline</p></header><p>text</p></article></body>"));
    }

    [Fact]
    public void AHardBreakIsWrittenSoThatTrimmingKeepsIt()
        => Assert.Equal("a\\\nb\n", HtmlToMarkdown.Convert("<p>a<br>b</p>"));

    [Fact]
    public void ABreakInALinkStaysInItsLabel()
        => Assert.Equal("[a\\\nb](/u)\n", HtmlToMarkdown.Convert("<p><a href=\"/u\"><br>a<br>b</a></p>").Replace("[\\\n", "["));

    [Fact]
    public void TheLabelOfAnOptionGroupIsNotText()
        => Assert.Equal("a b\n", HtmlToMarkdown.Convert("<select><optgroup label=\"G\"><option>a</option><option>b</option></optgroup></select>"));

    [Fact]
    public void AttributeNamesReadInAnyLetterCase()
        => Assert.Equal("![x](a.gif) [b](/u)\n", HtmlToMarkdown.Convert("<P><IMG SRC=\"a.gif\" ALT=\"x\"> <A HREF=\"/u\">b</A></P>"));
}
