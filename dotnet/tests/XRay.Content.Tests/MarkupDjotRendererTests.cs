using System.Text;
using Xunit;
using XRay.Content.Core;
using XRay.Content.Rendering;
using XRay.Content.Types;

namespace XRay.Content.Tests;

/// <summary>The Djot writer, and the URL and math rules of the styled HTML writer.</summary>
public class MarkupDjotRendererTests
{
    private static string Djot(Action<InternalDocumentBuilder> body)
    {
        var b = new InternalDocumentBuilder("test");
        body(b);
        return DjotRenderer.Render(b.Build());
    }

    private static string Styled(Action<InternalDocumentBuilder> body)
    {
        var b = new InternalDocumentBuilder("test");
        body(b);
        return new StyledHtmlRenderer(new HtmlOutputConfig { EmbedCss = false }).Render(b.Build());
    }

    private static TextAnnotation Mark(uint start, uint end, AnnotationKind.Tag kind, string? url = null) =>
        new() { Start = start, End = end, Kind = new AnnotationKind { Which = kind, Url = url } };

    [Theory]
    [InlineData("# not a heading", "\\# not a heading")]
    [InlineData("- not an item", "\\- not an item")]
    [InlineData("1. not an item", "1\\. not an item")]
    [InlineData("iv) not an item", "iv\\) not an item")]
    [InlineData("> not a quote", "\\> not a quote")]
    [InlineData("* * *", "\\* \\* \\*")]
    [InlineData("| a | b |", "\\| a | b |")]
    [InlineData("{.note} text", "\\{\\.note\\} text")]
    [InlineData("[^1]: no note", "[\\^1]\\: no note")]
    [InlineData("#tag is text", "#tag is text")]
    [InlineData("{braces} are text", "{braces} are text")]
    [InlineData("3.5 is a number", "3.5 is a number")]
    [InlineData("Note: text", "Note: text")]
    public void ProseDoesNotOpenAnotherBlock(string text, string expected) =>
        Assert.Equal(expected + "\n", Djot(b => b.PushParagraph(text, new(), null, null)));

    [Fact]
    public void InlineMarksNestAndUseDjotSyntax()
    {
        string djot = Djot(b => b.PushParagraph("a b2 u", [Mark(0, 4, AnnotationKind.Tag.Bold), Mark(3, 4, AnnotationKind.Tag.Superscript),
            Mark(5, 6, AnnotationKind.Tag.Underline)], null, null));
        Assert.Equal("*a b^2^* [u]{.underline}\n", djot);
    }

    [Fact]
    public void MathUsesDollarsAndBackticks()
    {
        string djot = Djot(b => b.PushParagraph("so $x_1$",
            [new TextAnnotation { Start = 3, End = 8, Kind = AnnotationKind.Math(false) }], null, null));
        Assert.Equal("so $`x_1`\n", djot);
    }

    [Fact]
    public void NestedListsAreIndentedAndTheBlockAfterAListIsSetApart()
    {
        string djot = Djot(b =>
        {
            b.PushList(true);
            b.PushListItem("one", true, new(), null, null);
            b.PushList(false);
            b.PushListItem("inner", false, new(), null, null);
            b.EndList();
            b.PushListItem("two", true, new(), null, null);
            b.EndList();
            b.PushParagraph("after", new(), null, null);
        });
        Assert.Equal("1. one\n  - inner\n2. two\n\nafter\n", djot);
    }

    [Fact]
    public void AFootnoteMarkerJoinsTheBlockItFollows()
    {
        string djot = Djot(b =>
        {
            b.PushParagraph("Claim.", new(), null, null);
            b.PushFootnoteRef("n", "n", null);
            b.PushParagraph("Next.", new(), null, null);
            b.PushFootnoteDefinition("Source.", "n", null);
        });
        Assert.Equal("Claim.[^1]\n\nNext.\n\n\n[^1]: Source.\n", djot);
    }

    [Fact]
    public void ALinkWithAScriptSchemeIsWrittenAsItsText()
    {
        void Body(InternalDocumentBuilder b) =>
            b.PushParagraph("click", [Mark(0, 5, AnnotationKind.Tag.Link, "javascript:alert(1)")], null, null);
        Assert.Equal("click\n", Djot(Body));
        Assert.DoesNotContain("javascript", Styled(Body));
        Assert.Contains("href=\"https:&#x2f;&#x2f;x.org\"",
            Styled(b => b.PushParagraph("click", [Mark(0, 5, AnnotationKind.Tag.Link, "https://x.org")], null, null)));
    }

    [Fact]
    public void CellScriptsAreMarkedAndLiteralMarksEscaped()
    {
        var table = new Table
        {
            Cells = [["x2 a^b"]],
            CellAnnotations = [new TableCellAnnotation { Row = 0, Col = 0, Annotation = Mark(1, 2, AnnotationKind.Tag.Superscript) }],
        };
        Assert.Contains("x^2^ a\\^b", Djot(b => b.PushTable(table, null, null)));
    }
}
