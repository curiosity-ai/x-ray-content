using System.Text;
using Xunit;
using XRay.Content.Core;
using XRay.Content.Rendering;
using XRay.Content.Types;

namespace XRay.Content.Tests;

/// <summary>What the Markdown and HTML writers do with links, formulas, lists, raw blocks and literal marks.</summary>
public class MarkupWriterTests
{
    private static InternalDocument Build(Action<InternalDocumentBuilder> body, string format = "test")
    {
        var b = new InternalDocumentBuilder(format);
        body(b);
        return b.Build();
    }

    private static TextAnnotation Over(string text, AnnotationKind kind) =>
        new() { Start = 0, End = (uint)Encoding.UTF8.GetByteCount(text), Kind = kind };

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("JaVaScRiPt:alert(1)")]
    [InlineData("vbscript:x")]
    [InlineData("data:text/html,x")]
    public void ALinkWithAScriptSchemeIsWrittenAsItsText(string url)
    {
        var doc = Build(b => b.PushParagraph("click", [Over("click", new AnnotationKind { Which = AnnotationKind.Tag.Link, Url = url })], null, null));
        Assert.Equal("click\n", MarkdownRenderer.Render(doc));
        Assert.Equal("<p>click</p>\n", HtmlRenderer.Render(doc));
    }

    [Theory]
    [InlineData("https://example.com/a")]
    [InlineData("mailto:a@example.com")]
    [InlineData("#part")]
    [InlineData("../notes/a.md")]
    public void AnOrdinaryLinkIsKept(string url)
    {
        var doc = Build(b => b.PushParagraph("click", [Over("click", new AnnotationKind { Which = AnnotationKind.Tag.Link, Url = url })], null, null));
        Assert.Equal($"[click]({url})\n", MarkdownRenderer.Render(doc));
    }

    [Fact]
    public void AnnotatedMathIsWrittenAsAFormulaWithoutBackslashes()
    {
        const string text = "area $\\pi_r *r*$ here";
        var math = new TextAnnotation { Start = 5, End = 16, Kind = AnnotationKind.Math(false) };
        var doc = Build(b => b.PushParagraph(text, [math], null, null));
        // An asterisk in a formula could still pair with one outside it, so it is a reference.
        Assert.Equal("area $\\pi_r &#42;r&#42;$ here\n", MarkdownRenderer.Render(doc));
        Assert.Equal("<p>area <span data-math-style=\"inline\">\\pi_r *r*</span> here</p>\n", HtmlRenderer.Render(doc));
    }

    [Fact]
    public void SuperscriptAndSubscriptAreTagsInBothFormats()
    {
        var doc = Build(b => b.PushParagraph("x2",
            [new TextAnnotation { Start = 1, End = 2, Kind = new AnnotationKind { Which = AnnotationKind.Tag.Superscript } }], null, null));
        Assert.Equal("x<sup>2</sup>\n", MarkdownRenderer.Render(doc));
        Assert.Equal("<p>x<sup>2</sup></p>\n", HtmlRenderer.Render(doc));
    }

    private static InternalDocument Labelled(params string[] labels) => Build(b =>
    {
        b.PushList(true);
        foreach (string label in labels)
        {
            uint index = b.PushListItem("item " + label.Trim('.'), true, new(), null, null);
            b.SetListItemSourceLabel(index, label);
        }
        b.EndList();
    });

    [Fact]
    public void PrintedNumbersAreKept()
    {
        Assert.Equal("3. item 3\n4. item 4\n", MarkdownRenderer.Render(Labelled("3.", "4.")));
        string gap = MarkdownRenderer.Render(Labelled("1.", "2.", "5."));
        Assert.Contains("1. item 1\n2. item 2\n", gap);
        Assert.Contains("5. item 5\n", gap);
    }

    [Fact]
    public void LetteredClausesBetweenNumberedItemsAreParagraphs()
    {
        string markdown = MarkdownRenderer.Render(Labelled("1.", "a.", "2."));
        Assert.Contains("1. item 1\n", markdown);
        Assert.Contains("\na. item a\n", markdown);
        Assert.Contains("2. item 2\n", markdown);
    }

    [Fact]
    public void RawBlocksInARowStayOnLinesOfTheirOwnAndEndWithABlankLine()
    {
        var doc = Build(b =>
        {
            b.PushRawBlock("html", "<div>", null);
            b.PushRawBlock("html", "</div>", null);
            b.PushParagraph("after", new(), null, null);
        });
        Assert.Equal("<div>\n</div>\n\nafter\n", MarkdownRenderer.Render(doc));
    }

    [Fact]
    public void ManyAnnotationsOverTheSameTextStayBounded()
    {
        var annotations = Enumerable.Range(0, 20_000).Select(_ => Over("word", AnnotationKind.Bold)).ToList();
        string markdown = MarkdownRenderer.Render(Build(b => b.PushParagraph("word", annotations, null, null)));
        Assert.Contains("word", markdown);
        Assert.True(markdown.Length < 1000);
    }

    [Fact]
    public void CodeKeepsWhatThePassesOverTheTextWouldChange()
    {
        const string code = "a \\_ b\n<!-- note -->\n\n\n\nc = d";
        var doc = Build(b => b.PushCode(code, "txt", null, null));
        Assert.Equal("```txt\n" + code + "\n```\n", MarkdownRenderer.Render(doc));
    }
}
