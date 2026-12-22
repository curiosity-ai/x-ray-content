using System.Text;
using XRay.Content.Core;
using XRay.Content.Extractors;
using XRay.Content.Internal.Html;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>The document structure and the Markdown of a page, against html-to-markdown-rs 4.1.1.</summary>
public class HtmlStructureTests
{
    private static ExtractedDocument Extract(string html, OutputFormat format)
    {
        var result = new Extractor().Extract(
            ExtractInput.FromBytes(Encoding.UTF8.GetBytes(html), "text/html"), new ExtractionConfig { OutputFormat = format });
        Assert.Empty(result.Errors);
        return Assert.Single(result.Results);
    }

    private static string Markdown(string html) => Extract(html, OutputFormat.Markdown).Content;
    private static string Plain(string html) => Extract(html, OutputFormat.Plain).Content.Trim();
    private static string Html(string html) => Extract(html, OutputFormat.Html).Content;

    [Theory]
    [InlineData("<ul><li>one</li><li>two</li></ul>")]
    [InlineData("<h3>one</h3><h4>two</h4>")]
    [InlineData("one<ul><li>two</li></ul>")]
    [InlineData("<p>one</p><p>two</p>")]
    public void BlocksOfATableCellAreSeparatedWithoutATag(string cell)
    {
        string page = $"<table><tr><th>A</th><th>B</th></tr><tr><td>{cell}</td><td>x</td></tr></table>";
        Assert.Contains("one two", Markdown(page));
        foreach (string content in new[] { Markdown(page), Plain(page), Html(page) })
        {
            Assert.DoesNotContain("<br", content);
            Assert.DoesNotContain("&lt;", content);
            Assert.DoesNotContain("onetwo", content);
        }
    }

    private static InternalDocument Document(string html) =>
        new HtmlExtractor().Extract(Encoding.UTF8.GetBytes(html), "text/html", new ExtractionConfig { OutputFormat = OutputFormat.Html });

    /// <summary>A paragraph is its words, with the markup beside them.</summary>
    [Fact]
    public void ParagraphsCarryAnnotationsInsteadOfMarkdown()
    {
        var paragraph = Assert.Single(Document("<p>See <a href=\"/a?x=1&amp;y=2\">the <b>page</b></a> &amp; H<sub>2</sub>O.</p>").Elements);
        Assert.Equal("See the page & H2O.", paragraph.Text);
        Assert.Contains(paragraph.Annotations, a => a.Kind!.Which == AnnotationKind.Tag.Link && a.Kind.Url == "/a?x=1&y=2" && a is { Start: 4, End: 12 });
        Assert.Contains(paragraph.Annotations, a => a.Kind!.Which == AnnotationKind.Tag.Bold && a is { Start: 8, End: 12 });
        Assert.Contains(paragraph.Annotations, a => a.Kind!.Which == AnnotationKind.Tag.Subscript && a is { Start: 16, End: 17 });
    }

    [Fact]
    public void HtmlOutputHasLinksNotMarkdown()
    {
        string html = Html("<div>Go to <a href=\"/home\">home</a></div><ul><li>an <em>item</em></li></ul>");
        Assert.Contains("<a href=\"/home\">home</a>", html);
        Assert.Contains("<em>item</em>", html);
        Assert.DoesNotContain("](", html);
    }

    [Fact]
    public void TheIndentationOfASourceLineIsNotText() =>
        Assert.Equal("one\ntwo\nthree", Assert.Single(Document("<p>one\n      two\n\t three</p>").Elements).Text);

    [Fact]
    public void AnXmlDeclarationIsNotText() =>
        Assert.Equal("Hello", Plain("<?xml version=\"1.0\"?><html><body><p>Hello</p></body></html>"));

    [Theory]
    [InlineData("&copy 2024 &#146;", "\u00a9 2024 \u2019")]
    [InlineData("&amp;amp;", "&amp;")]
    [InlineData("&nosuch; &#x41", "&nosuch; A")]
    [InlineData("&#0; &#xD800; &#99999999999;", "\ufffd \ufffd \ufffd")]
    public void ReferencesAreReadAsHtmlReadsThem(string source, string expected) => Assert.Equal(expected, HtmlReferences.Text(source));

    [Theory]
    [InlineData("?a=1&copy=2", "?a=1&copy=2")]
    [InlineData("?a=1&amp;b=2", "?a=1&b=2")]
    [InlineData("&copy", "\u00a9")]
    public void ANameInAnAddressIsNotAReference(string source, string expected) => Assert.Equal(expected, HtmlReferences.Attribute(source));

    [Theory]
    [InlineData("<math><mfrac><mi>a</mi><mrow><mi>b</mi><mo>+</mo><mn>1</mn></mrow></mfrac></math>", "a/(b+1)")]
    [InlineData("<math>\n  <msup>\n <mi>x</mi>\n <mn>2</mn>\n </msup>\n</math>", "x^2")]
    [InlineData("<math><semantics><mi>p</mi><annotation>\\TeX</annotation></semantics></math>", "p")]
    public void AFormulaInATextIsOneLine(string math, string expected) =>
        Assert.Equal($"is {expected} here", Document($"<p>is {math} here</p>").Elements[0].Text);

    /// <summary>Rows of different lengths do not make a table a layout, and a short row is filled up.</summary>
    [Fact]
    public void AShortRowIsFilledUp() =>
        Assert.Contains("| a | b |\n| --- | --- |\n| c |   |", Markdown("<table><tr><td>a</td><td>b</td></tr><tr><td>c</td></tr></table>"));

    /// <summary>The pictures and links of a table that only places them stay pictures and links.</summary>
    [Fact]
    public void ALayoutTableKeepsItsPictures()
    {
        string cells = string.Concat(Enumerable.Range(1, 3).Select(i => $"<td><a href=\"/{i}\"><img src=\"{i}.png\" alt=\"p{i}\"></a></td>"));
        Assert.Contains("- [![p1](1.png)](/1) [![p2](2.png)](/2) [![p3](3.png)](/3)", Markdown($"<table><tr>{cells}</tr></table>"));
    }

    /// <summary>A table that only frames another adds no table of its own.</summary>
    [Fact]
    public void AFrameTableIsItsContent() =>
        Assert.Equal("Before\n\n| a | b |\n| --- | --- |\n| c | d |",
            Markdown("<table><tr><td>Before<table><tr><td>a</td><td>b</td></tr><tr><td>c</td><td>d</td></tr></table></td></tr></table>")
                .Trim());

    [Fact]
    public void ATableInACellIsText()
    {
        string md = Markdown("<table><tr><th>A</th><th>B</th></tr><tr><td>x<table><tr><td>1</td><td>2</td></tr><tr><td>3</td></tr></table>y</td><td>z</td></tr></table>");
        Assert.Contains("| x 1 2 3 y | z", md);
    }

    [Fact]
    public void ALazyPictureHasItsAddress() =>
        Assert.Contains("![cat](/cat.jpg)", Markdown("<p>A <img data-src=\"/cat.jpg\" alt=\"cat\" title=\"\"></p>"));
}
