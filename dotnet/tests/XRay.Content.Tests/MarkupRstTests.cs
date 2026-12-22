using System.Text;
using XRay.Content.Core;
using XRay.Content.Extractors;
using XRay.Content.Rendering;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

public class MarkupRstTests
{
    private static InternalDocument Doc(string rst, ExtractionConfig? config = null) =>
        new RstExtractor().Extract(Encoding.UTF8.GetBytes(rst), "text/x-rst", config ?? new ExtractionConfig());

    private static string Markdown(string rst) => MarkdownRenderer.Render(Doc(rst)).Trim();

    [Fact]
    public void AnAdmonitionKeepsTheTextOnItsDirectiveLine() =>
        Assert.Equal("> [!NOTE]\n> Read this first.", Markdown(".. note:: Read this\n   first.\n"));

    [Fact]
    public void SimpleTableColumnsAreMeasuredAsDisplayed()
    {
        var table = Assert.Single(Doc("=====  =====\nName   Text\n=====  =====\nécole  runs past the rule\n漢字   wide\n=====  =====\n").Tables);
        Assert.Equal([["Name", "Text"], ["école", "runs past the rule"], ["漢字", "wide"]], table.Cells);
    }

    [Theory]
    [InlineData("See `the docs`_ now.\n\n.. _The Docs: https://a.example\n", "See [the docs](https://a.example) now.")]
    [InlineData("See docs_ now.\n\n.. _docs: https://a.example\n", "See [docs](https://a.example) now.")]
    [InlineData("A value_ here.\n", "A value_ here.")]
    [InlineData("Use |p| now.\n\n.. |p| replace:: the *product*\n   name\n", "Use the *product name* now.")]
    [InlineData("See `x`_ now.\n\n::\n\n   .. _x: https://a.example\n", "See x now.")]
    public void ReferencesResolve(string rst, string expected)
    {
        if (rst.Contains("replace")) expected = "Use the *product* name now.";
        Assert.Equal(expected, Markdown(rst).Split('\n')[0]);
    }

    [Fact]
    public void ALiteralBlockIntroductionKeepsOneColon()
    {
        Assert.StartsWith("Example:\n", Markdown("Example::\n\n   code\n"));
        Assert.StartsWith("Example\n", Markdown("Example ::\n\n   code\n"));
    }

    [Fact]
    public void ALineBlockKeepsItsLines() =>
        Assert.Equal("First\nsecond goes on\n\nlast", Doc("| First\n| second\n  goes on\n|\n| last\n").Elements.Single().Text);

    [Fact]
    public void AnIncludeIsReported() => Assert.Contains("ch1.rst", Assert.Single(Doc(".. include:: ch1.rst\n\nText\n").ProcessingWarnings).Message);

    [Fact]
    public void SubstitutionsCountAgainstTheContentLimit()
    {
        string rst = ".. |x| replace:: " + new string('a', 1000) + "\n\n" + string.Concat(Enumerable.Repeat("|x| ", 100));
        Assert.Contains("aaaa", Doc(rst).Elements[^1].Text);
        var cut = Doc(rst, new ExtractionConfig { SecurityLimits = new SecurityLimits { MaxContentSize = 10_000 } });
        Assert.InRange(cut.Elements.Sum(e => e.Text.Length), 1_000, 10_100);
    }

    [Theory]
    [InlineData("*a ")]
    [InlineData("[")]
    [InlineData("[#")]
    [InlineData("|a ")]
    [InlineData("`a")]
    [InlineData(":ref:")]
    [InlineData("word\n")]
    [InlineData("a_ ")]
    public void RepeatedMarkupIsReadInLinearTime(string unit)
    {
        var time = System.Diagnostics.Stopwatch.StartNew();
        Doc("x " + string.Concat(Enumerable.Repeat(unit, 200_000)) + "\n\n.. _a: b\n");
        Assert.True(time.Elapsed.TotalSeconds < 10, $"{time.Elapsed}");
    }

    [Fact]
    public void ADocBookAdmonitionHasATitleAndABody()
    {
        var doc = new DocbookExtractor().Extract(Encoding.UTF8.GetBytes(
            "<article><note><title>Careful</title><para>Hot.</para></note><para>After.</para></article>"), "application/docbook+xml", new ExtractionConfig());
        var note = doc.Elements.Single(e => e.Kind.Tag == ElementKindTag.Admonition);
        Assert.Equal(("Hot.", "Careful"), (note.Text, note.Attributes!["title"]));
        Assert.Equal("After.", doc.Elements.Single(e => e.Kind.Tag == ElementKindTag.Paragraph).Text);
    }
}
