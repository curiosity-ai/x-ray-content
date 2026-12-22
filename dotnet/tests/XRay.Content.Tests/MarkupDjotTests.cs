using System.Diagnostics;
using System.Text;
using XRay.Content.Core;
using XRay.Content.Extractors;
using XRay.Content.Internal.Djot;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

public class MarkupDjotTests
{
    private static InternalDocument Read(string djot) =>
        new DjotExtractor().Extract(Encoding.UTF8.GetBytes(djot), "text/djot", new ExtractionConfig());

    private static string Paragraph(string djot) => Assert.Single(Read(djot).Elements, e => e.Kind.Tag == ElementKindTag.Paragraph).Text;

    /// <summary>The element kinds and texts, e.g. <c>ListItem:a</c>.</summary>
    private static string[] Shape(string djot) =>
        [.. Read(djot).Elements.Select(e => e.Text.Length == 0 ? e.Kind.Tag.ToString() : $"{e.Kind.Tag}:{e.Text}")];

    [Theory]
    [InlineData("It's \"quoted\" and 'single'.", "It’s “quoted” and ‘single’.")]
    [InlineData("a -- b --- c ... d", "a – b — c … d")]
    [InlineData("a-b, `x--y`", "a-b, x--y")]
    [InlineData("\\*not strong\\* a\\ b", "*not strong* a\u00A0b")]
    [InlineData("one\ntwo\\\nthree", "one two\nthree")]
    [InlineData("a word{.cls} and [span]{#id key=\"v\"}", "a word and span")]
    [InlineData("H~2~O, x^2^, {=marked=} {+new+}", "H2O, x2, marked new")]
    [InlineData("**a* b", "*a b")]
    [InlineData("$`x^2` costs \\$5", "$x^2$ costs $5")]
    [InlineData("a * b _ c [d] (e) {f", "a * b _ c [d] (e) {f")]
    [InlineData("raw `<b>`{=html} done", "raw <b> done")]
    public void InlineMarkupReadsAsItsText(string djot, string expected) => Assert.Equal(expected, Paragraph(djot));

    [Fact]
    public void EmphasisCrossesALineBreak()
    {
        var element = Read("a *b\nc* d").Elements[0];
        Assert.Equal("a b c d", element.Text);
        var bold = Assert.Single(element.Annotations);
        Assert.Equal((2u, 5u), (bold.Start, bold.End));
    }

    [Fact]
    public void ReferencesResolveToDefinitionsAndHeadings()
    {
        var doc = Read("# My Title\n\n[site][ref] [My Title][] [ref][] <https://a.example/> <me@a.example>\n\n[ref]: https://b.example/\n   path");
        Assert.Equal(["https://b.example/path", "#My-Title", "https://b.example/path", "https://a.example/", "me@a.example"], doc.Uris.Select(u => u.Url));
    }

    [Fact]
    public void ImageDescriptionsKeepLineBreaks()
    {
        var doc = Read("![a\nb](x.png)\nThe caption.");
        Assert.Equal("a b", doc.Elements[0].Text);
        Assert.Equal("The caption.", doc.Elements[1].Text);
        Assert.Equal(RelationshipKind.Caption, Assert.Single(doc.Relationships).Kind);
    }

    [Fact]
    public void ListsNestAndJoinTheirParagraphs() => Assert.Equal(
        ["ListStart", "ListItem:a", "ListStart", "ListItem:b c", "ListEnd", "ListEnd", "ListStart", "ListItem:done", "ListEnd"],
        Shape("- a\n\n  1. b\n\n     c\n\n- [x] done"));

    [Fact]
    public void ALetterThatIsARomanDigitContinuesALetteredList() =>
        Assert.Equal(["ListStart", "ListItem:x", "ListItem:y", "ListItem:z", "ListEnd"], Shape("h. x\ni. y\nj. z"));

    [Fact]
    public void TermsAndDescriptions() =>
        Assert.Equal(["DefinitionTerm:term", "DefinitionDescription:what it is"], Shape(": term\n\n  what it is"));

    [Fact]
    public void TheBlocksOfAFootnoteStayApart()
    {
        var note = Assert.Single(Read("Text[^a].\n\n[^a]: One\n  two\\\n  three\n\n  Four\n").Elements, e => e.Kind.Tag == ElementKindTag.FootnoteDefinition);
        Assert.Equal("One two\nthree\n\nFour", note.Text);
    }

    [Fact]
    public void ATableInAFootnoteLeavesItsCaptionThere()
    {
        var doc = Read("T[^a].\n\n[^a]: Note\n\n  | a |\n  |---|\n  | 1 |\n\n  ^ Cap\n");
        Assert.Equal("Note\n\nCap", Assert.Single(doc.Elements, e => e.Kind.Tag == ElementKindTag.FootnoteDefinition).Text);
        Assert.Single(doc.Tables);
        Assert.DoesNotContain(doc.Elements, e => e.Kind.Tag == ElementKindTag.Paragraph && e.Text == "Cap");
    }

    [Fact]
    public void AnEmptyTableDropsItsCaptionAndTheReferencesInIt() =>
        Assert.Equal(["Paragraph:x"], Shape("|---|\n^ Cap[^a]\n\nx"));

    [Fact]
    public void RawBlocksDivsAndAttributes() => Assert.Equal(
        ["RawBlock:<b>", "GroupStart", "Paragraph:in", "Code::::", "GroupEnd"],
        Shape("{.x}\n``` =html\n<b>\n```\n\n::: note\nin\n\n```\n:::\n```\n:::"));

    [Fact]
    public void RepeatedAndNestedMarkupIsReadInLinearTime()
    {
        string[] inputs =
        [
            string.Concat(Enumerable.Repeat("[", 200_000)), string.Concat(Enumerable.Repeat("*a _b ", 60_000)),
            string.Concat(Enumerable.Repeat("[a](", 60_000)), string.Concat(Enumerable.Repeat("[a][", 60_000)),
            string.Concat(Enumerable.Repeat("{a='", 60_000)), string.Concat(Enumerable.Repeat("`a``", 60_000)),
            "*" + string.Concat(Enumerable.Repeat("[a * ", 60_000)), string.Concat(Enumerable.Repeat("# \n", 60_000)),
            string.Concat(Enumerable.Repeat("> ", 20_000)) + "x", string.Concat(Enumerable.Repeat("- ", 20_000)) + "x",
            string.Concat(Enumerable.Repeat("\"'a", 60_000)), string.Concat(Enumerable.Repeat("{%", 60_000)) + "}",
        ];
        foreach (string input in inputs)
        {
            var watch = Stopwatch.StartNew();
            DjotExtractor.BuildInternalDocument(DjotParser.Parse(input));
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"{input[..6]} took {watch.Elapsed}");
        }
    }
}
