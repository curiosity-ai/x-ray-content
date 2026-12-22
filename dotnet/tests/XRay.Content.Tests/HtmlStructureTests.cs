using System.Text;
using XRay.Content.Core;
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
}
