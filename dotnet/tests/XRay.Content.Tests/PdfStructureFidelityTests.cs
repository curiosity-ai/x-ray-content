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
    public void AFewWordsAreNotJudged() =>
        Assert.True(PdfStructureFidelity.KeepsText(Document("Title"), "Title and body"));
}
