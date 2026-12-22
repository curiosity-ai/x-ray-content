using System.Text;
using XRay.Content.Core;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

public class MarkupHtmlOptionsTests
{
    private static ExtractedDocument Extract(string html, HtmlConversionOptions? options = null) =>
        new Extractor().Extract(ExtractInput.FromBytes(Encoding.UTF8.GetBytes($"<html><body>{html}</body></html>"), "text/html"),
            new ExtractionConfig { OutputFormat = OutputFormat.Markdown, Html = options }).Results[0];

    private static string Markdown(string html, HtmlConversionOptions? options = null) => Extract(html, options).Content.Trim();

    [Theory]
    [InlineData("", "a new word")]
    [InlineData("__", "a __new__ word")]
    [InlineData("<span class=\"underline\">", "a <span class=\"underline\">new</span> word")]
    public void UnderlinedTextIsWrittenInTheSymbolOfTheOptions(string symbol, string expected)
    {
        var options = new HtmlConversionOptions { UnderlineSymbol = symbol };
        Assert.Equal(expected, Markdown("<p>a <u>new</u> word</p>", options));
        Assert.Equal(expected, Markdown("<p>a <ins>new</ins> word</p>", options));
    }

    [Theory]
    [InlineData(InlineDataMedia.Keep, "a ![dot](data:image/png;base64,AA==) b ![pic](p.png)")]
    [InlineData(InlineDataMedia.AltTextOnly, "a dot b ![pic](p.png)")]
    [InlineData(InlineDataMedia.DropElement, "a b ![pic](p.png)")]
    public void InlineDataImagesFollowTheOptions(InlineDataMedia choice, string expected) => Assert.Equal(expected, Markdown(
        "<p>a <img alt=\"dot\" src=\"data:image/png;base64,AA==\"> b <img alt=\"pic\" src=\"p.png\"></p>",
        new HtmlConversionOptions { InlineDataMedia = choice }).Replace("  ", " "));

    [Theory]
    [InlineData("a<a href=\"u\"><b> </b></a>b", "a [](u)b")]
    [InlineData("a<a href=\"u\"> </a>b", "a [](u)b")]
    [InlineData("a<a href=\"u\"> x </a>b", "a [x](u) b")]
    [InlineData("a <a href=\"u\"> x </a> b", "a [x](u) b")]
    public void WhiteSpaceAtTheEndsOfALinkSeparatesTheWordsAroundIt(string html, string expected) =>
        Assert.Equal(expected, Markdown($"<p>{html}</p>"));

    [Fact]
    public void ATableKeepsItsHeaderCellsNextToOneTheConversionLeavesOut()
    {
        var table = Assert.Single(Extract("<nav><table><tr><td>n</td></tr></table></nav>"
            + "<table><tr><th>H</th><th>G</th></tr><tr><td>1</td><td>2</td></tr></table>").Tables!);
        Assert.Equal(["H", "G"], table.Cells[0]);
        Assert.True(table.HasHeaderRow);
    }

    [Theory]
    [InlineData(null, null, "Top\n\nBody\n\nLow")]
    [InlineData(true, false, "Top\n\nBody")]
    [InlineData(false, true, "Body\n\nLow")]
    public void PageHeadersAndFootersFollowTheContentFilter(bool? headers, bool? footers, string expected)
    {
        var filter = headers is null ? null : new ContentFilterConfig { IncludeHeaders = headers.Value, IncludeFooters = footers!.Value };
        foreach (var format in new[] { OutputFormat.Plain, OutputFormat.Markdown })
            Assert.Equal(expected, new Extractor().Extract(
                ExtractInput.FromBytes("<header><p>Top</p></header><p>Body</p><footer><p>Low</p></footer>"u8.ToArray(), "text/html"),
                new ExtractionConfig { OutputFormat = format, ContentFilter = filter }).Results[0].Content.Trim());
    }

    [Theory]
    [InlineData(true, false, "Body\n\nTop")]
    [InlineData(false, true, "Body\n\nLow")]
    [InlineData(false, false, "Body")]
    public void RtfHeadersAndFootersFollowTheBodyWhenIncluded(bool headers, bool footers, string expected) =>
        Assert.Equal(expected, new Extractor().Extract(
            ExtractInput.FromBytes(@"{\rtf1{\header Top\par}{\footer Low\par}Body\par}"u8.ToArray(), "application/rtf"),
            new ExtractionConfig { ContentFilter = new() { IncludeHeaders = headers, IncludeFooters = footers } }).Results[0].Content.Trim());

    [Fact]
    public void ALineBreakIsABackslash() => Assert.Equal("one\\\ntwo", Markdown("<p>one<br>two</p>"));
}
