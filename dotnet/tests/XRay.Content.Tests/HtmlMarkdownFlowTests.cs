using XRay.Content.Internal.Html;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>Line breaks, rules, code and marked text where they stand in a block (html-to-markdown-rs <c>converter</c>).</summary>
public class HtmlMarkdownFlowTests
{
    private static string Md(string html) => HtmlToMarkdown.Convert(html).TrimEnd('\n');

    [Theory]
    [InlineData("<p>a<br>b</p>", "a\\\nb")]
    [InlineData("<p>a<br><br>b</p>", "a\\\n\\\nb")]
    [InlineData("<p>a<br></p><p>b</p>", "a\n\nb")]
    [InlineData("<ul><li>a<br>b</li></ul>", "- a\\\n  b")]
    [InlineData("<ul><li><a href=\"/x\">a<br>b</a></li></ul>", "- [a\\\n  b](/x)")]
    public void ALineBreakIsABackslashAndNothingAtTheEndOfABlock(string html, string expected) => Assert.Equal(expected, Md(html));

    [Theory]
    [InlineData("<p>a<b><br>b</b></p>", "a\\\n**b**")]
    [InlineData("<p>a<b> b </b>c</p>", "a **b** c")]
    [InlineData("<p><b><br>b</b></p>", "**b**")]
    [InlineData("<b><p>a</p><p>b</p></b>", "**a**\n\n**b**")]
    public void MarksStandAroundTheTextOfABlock(string html, string expected) => Assert.Equal(expected, Md(html));

    [Theory]
    [InlineData("<ul><li><hr>a</li></ul>", "- ___")]
    [InlineData("<ul><li>a<hr></li></ul>", "- a\n\n  ---")]
    [InlineData("<p>a</p><hr><p>b</p>", "a\n\n---\n\nb")]
    public void ARuleInAnItemStandsAtItsColumn(string html, string expected) => Assert.StartsWith(expected, Md(html));

    [Fact]
    public void CodeInAnItemStandsAtItsColumn() =>
        Assert.Equal("- a\n\n  ```\n  x\n  y\n  ```", Md("<ul><li>a<pre>x\ny</pre></li></ul>"));

    [Fact]
    public void AnItemIsATaskOnlyWhenItStartsWithACheckbox()
    {
        Assert.Equal("- [x] a", Md("<ul><li><input type=checkbox checked> a</li></ul>"));
        Assert.DoesNotContain("[ ]", Md("<ul><li>a <input type=checkbox></li></ul>"));
    }

    [Theory]
    [InlineData("<p>a<span style=\"display:none\">(<span>b</span>)</span>c</p>", "ac")]
    [InlineData("<p>a<span style=\"font-size:0\">b</span>c</p>", "ac")]
    [InlineData("<p>a<span style=\"font-size:0px\">b<i style=\"font-size:12px\">c</i></span></p>", "ab*c*")]
    public void HiddenTextEndsWhereItsElementEnds(string html, string expected) => Assert.Equal(expected, Md(html));

    [Fact]
    public void ManyUnclosedHiddenElementsAreReadInLinearTime()
    {
        string html = string.Concat(Enumerable.Repeat("<div hidden><i style=\"font-size:0\">x", 50_000));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        HtmlToMarkdown.StripHiddenElements(html);
        Assert.InRange(clock.ElapsedMilliseconds, 0, 5_000);
    }

    [Fact]
    public void AScriptCountsItsTagsInTheWidthOfAColumn() =>
        Assert.Equal("| a             |\n| ------------- |\n| H<sub>2</sub> |", Md("<table><tr><th>a</th></tr><tr><td>H<sub>2</sub></td></tr></table>"));

    [Fact]
    public void ALinkToItsOwnPageWithoutWordsIsNotWritten() =>
        Assert.Equal("ab", Md("<p>a<a href=\"#x\"></a>b</p>"));

    [Fact]
    public void BlocksOfACellAreWrittenOnItsLine()
    {
        Assert.Contains("| `a   b` |", Md("<table><tr><td><pre>\n  a\n    b\n</pre></td></tr></table>"));
        Assert.Contains("| x y |", Md("<table><tr><td>x<blockquote><p>y</p></blockquote></td></tr></table>"));
    }

    [Theory]
    [InlineData("<p><a href=\"/a–b\">x</a></p>", "[x](/a%E2%80%93b)")]
    [InlineData("<p><a href=\"#a–b\">x</a></p>", "[x](#a–b)")]
    [InlineData("<p><a href=\"/a?b=1&amp;amp;c\">x</a></p>", "[x](/a?b=1&amp;amp;c)")]
    public void AnAddressReadsBackAsItWas(string html, string expected) => Assert.Equal(expected, Md(html));

    [Fact]
    public void ANoBreakSpaceBetweenElementsStays() =>
        Assert.Equal("[a](x)\u00A0[b](y)", Md("<p><a href=x>a</a>\n&nbsp;\n<a href=y>b</a></p>"));

    [Fact]
    public void AnEmptyBlockLeavesAnItemAsItWas() => Assert.Equal("- a b", Md("<ul><li>a <div></div>b</li></ul>"));
}
