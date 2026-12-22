using XRay.Content.Internal.Pdf;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>The structure coverage cases of Rust <c>extractors/pdf/tests.rs</c>.</summary>
public sealed class PdfStructureFidelityTests
{
    private static string Words(int count) => string.Join(" ", Enumerable.Range(0, count).Select(i => $"word{i}"));

    private static InternalDocument Document(string text)
    {
        var document = new InternalDocument("pdf");
        document.PushElement(InternalElement.TextElement(ElementKind.Paragraph, text, 0));
        return document;
    }

    [Theory]
    [InlineData(13, false)]
    [InlineData(14, true)]
    public void StructureNeedsSeventyPercentOfTheWords(int held, bool kept) =>
        Assert.Equal(kept, PdfStructureFidelity.KeepsText(Document(Words(held)), Words(20)));

    [Fact]
    public void BulletsAndDashesAreNoWords()
    {
        string native = string.Join(" ", Enumerable.Range(0, 20).Select(i => $"\u2022 word{i} \u2011"));
        Assert.True(PdfStructureFidelity.KeepsText(Document(Words(20)), native));
        Assert.False(PdfStructureFidelity.KeepsText(Document(Words(10)), native));
    }

    [Fact]
    public void FormulasAreNotCounted()
    {
        string equations = string.Join(" ", Enumerable.Range(0, 20).Select(i => $"$$({i}x+1)(x-{i})(x^{{2}}+3)$$"));
        Assert.True(PdfStructureFidelity.KeepsText(Document(Words(20)), Words(20) + " " + equations));
        Assert.False(PdfStructureFidelity.KeepsText(Document(Words(10)), Words(20) + " $$x^{2}+1$$"));
        Assert.Equal("cost $5 and more", PdfStructureFidelity.WithoutMath("cost $5 and more"));
        Assert.Equal("a   b   c", PdfStructureFidelity.WithoutMath("a $x^{2}$ b $$y$$ c"));
    }

    [Fact]
    public void AWordIsCountedAsOftenAsItIsHeld() =>
        Assert.Equal(20 / 21.0, PdfStructureFidelity.Coverage(Document(Words(20)), Words(20) + " word0"));

    [Fact]
    public void CaseAndPunctuationDoNotMatterAndCellsCount()
    {
        var document = new InternalDocument("pdf");
        document.Tables.Add(new Table { Cells = [.. new[] { Words(20).Split(' ').ToList() }] });
        Assert.Equal(1.0, PdfStructureFidelity.Coverage(document, "(" + Words(20).ToUpperInvariant().Replace(" ", ", ") + ")."));
    }

    [Fact]
    public void EachChineseCharacterIsAWord()
    {
        const string lines = "第一章 总则\n为了保护民事主体的合法权益，\n调整民事关系，维护社会和经济秩序，\n适应发展要求，制定本法。";
        string joined = lines.Replace("\n", "");
        Assert.Equal(1.0, PdfStructureFidelity.Coverage(Document(joined), lines));
        Assert.False(PdfStructureFidelity.KeepsText(Document(joined[..15]), lines));
        // A character outside the basic plane is one word too, and Latin words beside Chinese keep whole.
        Assert.Equal(20 / 21.0, PdfStructureFidelity.Coverage(Document(Words(18) + "中\U00020000"), Words(18) + " 中 \U00020000 \U00020001"));
    }

    /// <summary>Japanese in kana, Thai and Lao: a line is no word there either.</summary>
    [Theory]
    [InlineData("\u308F\u305F\u3057\u305F\u3061\u306F\u3053\u306E\u3053\u3068\u3092\n\u3088\u304F\u3057\u3089\u306A\u3044\u307E\u307E\u3064\u304B\u3044\u307E\u3059\u3002")]
    [InlineData("\u0E02\u0E49\u0E2D\u0E04\u0E27\u0E32\u0E21\u0E20\u0E32\u0E29\u0E32\u0E44\u0E17\u0E22\n\u0E44\u0E21\u0E48\u0E40\u0E27\u0E49\u0E19\u0E27\u0E23\u0E23\u0E04\u0E23\u0E30\u0E2B\u0E27\u0E48\u0E32\u0E07\u0E04\u0E33")]
    [InlineData("\u0E82\u0ECD\u0EC9\u0E84\u0EA7\u0EB2\u0EA1\u0E9E\u0EB2\u0EAA\u0EB2\u0EA5\u0EB2\u0EA7\n\u0E9A\u0ECD\u0EC8\u0EC4\u0E94\u0EC9\u0E8D\u0EB0\u0EAB\u0EC8\u0EB2\u0E87\u0EA5\u0EB0\u0EAB\u0EA7\u0EC8\u0EB2\u0E87\u0E84\u0EB3")]
    public void EachCharacterOfAScriptWithoutSpacesIsAWord(string lines)
    {
        string joined = lines.Replace("\n", "");
        Assert.Equal(1.0, PdfStructureFidelity.Coverage(Document(joined), lines));
        Assert.False(PdfStructureFidelity.KeepsText(Document(joined[..10]), lines));
    }

    [Fact]
    public void AFewWordsAreNotJudged() =>
        Assert.True(PdfStructureFidelity.KeepsText(Document("Title"), "Title and body"));
}
