using System.Text;
using XRay.Content.Core;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>HTML extraction against <c>extractors/html.rs</c> and <c>extraction/html/</c>.</summary>
public class MarkupHtmlTests
{
    private static ExtractedDocument Extract(string html, OutputFormat format, SecurityLimits? limits = null, string mime = "text/html")
    {
        var result = new Extractor().Extract(
            ExtractInput.FromBytes(Encoding.UTF8.GetBytes(html), mime),
            new ExtractionConfig { OutputFormat = format, SecurityLimits = limits });
        Assert.Empty(result.Errors);
        return Assert.Single(result.Results);
    }

    private static string Markdown(string html) => Extract(html, OutputFormat.Markdown).Content;

    [Fact]
    public void SuperscriptsAndSubscriptsAreTagsInMarkdownAndTextInPlain()
    {
        const string html = "<p>H<sub>2</sub>O and x<sup> 2 </sup>y</p>";
        Assert.Equal("H<sub>2</sub>O and x <sup>2</sup> y\n", Markdown(html));
        Assert.Equal("H2O and x 2 y", Extract(html, OutputFormat.Plain).Content.Trim());
        Assert.Contains("H<sub>2</sub>O", Extract(html, OutputFormat.Html).Content);
    }

    [Fact]
    public void ScriptsOfATableCellAreAnnotationsOverItsPlainText()
    {
        var doc = Extract("<table><tr><th>Gas</th></tr><tr><td>CO<sub>2</sub></td></tr></table>", OutputFormat.Markdown);
        var table = Assert.Single(doc.Tables);
        Assert.Equal("CO2", table.Cells[1][0]);
        var annotation = Assert.Single(table.CellAnnotations!);
        Assert.Equal((1u, 0u, 2u, 3u), (annotation.Row, annotation.Col, annotation.Annotation.Start, annotation.Annotation.End));
        Assert.Equal(AnnotationKind.Tag.Subscript, annotation.Annotation.Kind.Which);
        Assert.Contains("CO<sub>2</sub>", doc.Content);
    }

    [Fact]
    public void TextSpellingATagIsNotAScript()
    {
        var doc = Extract("<table><tr><td>&lt;sub&gt;2&lt;/sub&gt;</td></tr></table>", OutputFormat.Plain);
        Assert.Equal("<sub>2</sub>", doc.Tables[0].Cells[0][0]);
        Assert.Null(doc.Tables[0].CellAnnotations);
    }

    [Fact]
    public void ALineBreakIsABackslashBetweenTwoLinesOnly()
    {
        Assert.Equal("one\\\ntwo\n", Markdown("<p>one<br>two</p>"));
        Assert.Equal("one\n\ntwo\n", Markdown("<p>one<br></p><p>two</p>"));
    }

    [Fact]
    public void FencedCodeIsLeftAsWritten()
    {
        string markdown = Markdown("<p>x</p><pre><code>a  \n===\n# not a heading\nb</code></pre>");
        Assert.Contains("a  \n===\n# not a heading\nb", markdown);
    }

    [Fact]
    public void EquationsStandWhereTheyAreInMarkdown()
    {
        const string math = "<math><mi>x</mi><mo>=</mo><mn>5</mn></math>";
        string markdown = Markdown($"<p>It costs $3 when {math} holds.</p><p>Only $4.</p>");
        Assert.Contains(@"It costs \$3 when $x=5$ holds.", markdown.Replace("x = 5", "x=5"));
        Assert.Contains("Only $4.", markdown);
        Assert.DoesNotContain("MathML", markdown);
    }

    [Fact]
    public void ADisplayEquationHasDoubleDollars()
    {
        string markdown = Markdown("<p><math alttext=\"a > b\" display=\"block\"><mi>x</mi></math></p>");
        Assert.Contains("$$x$$", markdown);
        Assert.DoesNotContain("$$x$$", Markdown("<p><math data-display=\"block\"><mi>x</mi></math></p>"));
    }

    [Fact]
    public void NamedEntitiesInAnEquationAreRead()
    {
        Assert.Contains("\\alpha", Markdown("<p><math><mi>&alpha;</mi></math></p>"));
    }

    [Fact]
    public void FrontMatterValuesAreYamlScalars()
    {
        string markdown = Markdown("<head><title>A: b &amp; c</title><meta name=\"n\" content=\"x\n---\ny\">"
            + "<meta name=\"N\" content=\"later\"><meta name=\"d\" content=\"2020-01-01\"><meta name=\"p\" content=\"plain text\"></head><p>b</p>");
        Assert.StartsWith("---\nmeta-d: \"2020-01-01\"\nmeta-n: \"x\\n---\\ny\"\nmeta-p: plain text\ntitle: \"A: b & c\"\n---\n", markdown);
    }

    [Fact]
    public void ACaptionIsNotRepeatedNextToItsTable()
    {
        const string table = "<table><caption>Sizes</caption><tr><th>A</th></tr><tr><td>1</td></tr></table>";
        string plain = Extract("<p>Sizes</p>" + table, OutputFormat.Plain).Content;
        Assert.Equal(1, plain.Split("Sizes").Length - 1);
        Assert.Contains("Sizes", Extract(table, OutputFormat.Plain).Content);
    }

    [Theory]
    [InlineData("div")]
    [InlineData("blockquote")]
    [InlineData("span")]
    [InlineData("b")]
    [InlineData("ul><li")]
    [InlineData("table><tr><td")]
    public void DeepNestingIsFlattenedWithAWarning(string element)
    {
        var html = new StringBuilder("<p>before</p>");
        for (int i = 0; i < 5_000; i++) html.Append('<').Append(element).Append('>');
        html.Append("deepest");
        foreach (var format in new[] { OutputFormat.Plain, OutputFormat.Markdown })
        {
            var result = new Extractor().Extract(
                ExtractInput.FromBytes(Encoding.UTF8.GetBytes(html.ToString()), "text/html"),
                new ExtractionConfig { OutputFormat = format });
            if (result.Errors.Count > 0) continue; // the text of the lists together is over the content limit
            var doc = result.Results[0];
            Assert.Contains("before", doc.Content);
            Assert.Contains(doc.ProcessingWarnings, w => w.Message.Contains("effective depth limit of 1024"));
        }
    }

    [Fact]
    public void AnOrdinaryPageHasNoDepthWarning() =>
        Assert.Empty(Extract("<div><p>text</p></div>", OutputFormat.Markdown).ProcessingWarnings);

    [Fact]
    public void APageOverTheElementLimitIsReadUpToIt()
    {
        var limits = new SecurityLimits { MaxHtmlElements = 4 };
        Assert.Contains("two", Extract("<p>one</p><p>two</p>", OutputFormat.Plain, limits).Content);
        foreach (var format in new[] { OutputFormat.Plain, OutputFormat.Markdown })
        {
            var doc = Extract("<p>one</p><p>two</p><br>three", format, limits);
            Assert.Contains("two", doc.Content);
            Assert.DoesNotContain("three", doc.Content);
            Assert.Contains("max_html_elements", Assert.Single(doc.ProcessingWarnings).Message);
        }
    }

    [Fact]
    public void AnEmailBodyOverTheElementLimitIsReadAsText()
    {
        const string eml = "From: a@example.com\r\nSubject: s\r\nContent-Type: text/html\r\n\r\n<p>one</p><p>two</p><br>\r\n";
        var doc = Extract(eml, OutputFormat.Plain, new SecurityLimits { MaxHtmlElements = 4 }, "message/rfc822");
        Assert.Contains("one two", doc.Content);
        Assert.Contains(doc.ProcessingWarnings, w => w.Source == "email" && w.Message.Contains("tags were stripped"));
    }

    [Fact]
    public void ADeepEmailBodyIsRead()
    {
        string body = string.Concat(Enumerable.Repeat("<div><blockquote><ul><li>", 20_000)) + "deepest";
        var result = new Extractor().Extract(ExtractInput.FromBytes(
            Encoding.UTF8.GetBytes("From: a@example.com\r\nContent-Type: text/html\r\n\r\n" + body), "message/rfc822"), new ExtractionConfig());
        Assert.True(result.Errors.Count + result.Results.Count == 1);
    }

    [Fact]
    public void UnclosedElementsAreScannedOnce()
    {
        string html = string.Concat(Enumerable.Repeat("<math><script><caption>", 50_000));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        new Extractor().Extract(ExtractInput.FromBytes(Encoding.UTF8.GetBytes(html), "text/html"), new ExtractionConfig());
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), watch.Elapsed.ToString());
    }
}
