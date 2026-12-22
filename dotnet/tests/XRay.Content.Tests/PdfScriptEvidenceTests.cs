using XRay.Content.Internal.Pdf;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Fonts;
using XRay.Content.Internal.PdfOxide.Layout;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>
/// Raised runs the page's spans prove to have one base: the cases of Rust
/// <c>native/hierarchy/script_evidence/tests.rs</c> and <c>structure/pipeline/script_evidence/tests.rs</c>.
/// </summary>
public sealed class PdfScriptEvidenceTests
{
    private static OxTextSpan Span(string text, float x, float y, float width, float size, int sequence = 0) => new()
    {
        Text = text, Bbox = new OxRect(x, y, width, size), FontSize = size, Sequence = sequence, McidScope = OxMcidScope.Page(0),
    };

    private static OxTextSpan Mapped(string text, float x, float y, float width, float size, int sequence)
    {
        var span = Span(text, x, y, width, size, sequence);
        span.Provenance = OxMappingProvenance.ToUnicode;
        return span;
    }

    private static List<SegmentData> Collected(params OxTextSpan[] spans)
    {
        var segments = spans.Select(s => new SegmentData
        {
            Text = s.Text, X = s.Bbox.X, Y = s.Bbox.Y, BaselineY = s.Bbox.Y, Width = s.Bbox.Width, Height = s.Bbox.Height, FontSize = s.FontSize,
        }).ToArray();
        PdfScriptEvidence.Collect(spans.ToList(), segments);
        return segments.ToList();
    }

    private static int Owned(params OxTextSpan[] spans) => Collected(spans).Count(s => s.ScriptPart?.Base is not null);

    [Fact]
    public void ANumberMayStartJustInsideTheRunItWasShownAfter()
    {
        var @base = Mapped("R", 100, 700, 20, 12, 30);
        Assert.Equal(1, Owned(@base, Mapped("2", 119.96f, 704.5f, 4, 8, 31)));
        Assert.Equal(1, Owned(@base, Mapped("2", 119.96f, 704.5f, 4, 8, 32)));
        Assert.Equal(0, Owned(@base, Mapped("2", 119.96f, 704.5f, 4, 8, 33)));
        Assert.Equal(0, Owned(@base, Mapped("2", 119.9f, 704.5f, 4, 8, 31)));
        Assert.Equal(0, Owned(@base, Mapped("2", 119.96f, 704.5f, 4, 8, 32), Mapped("unrelated", 300, 600, 40, 12, 31)));
        Assert.Equal(0, Owned(@base, Mapped("2", 119.96f, 704.5f, 4, 8, 31), Mapped("a", 124.06f, 704.5f, 4, 8, 90)));
        var other = Mapped("2", 119.96f, 704.5f, 4, 8, 32);
        other.McidScope = OxMcidScope.Page(1);
        Assert.Equal(0, Owned(@base, other));
    }

    [Theory]
    [InlineData(" c", 1)]
    [InlineData("  c", 0)]
    [InlineData(" ac", 0)]
    [InlineData(" 9", 0)]
    [InlineData("c ", 0)]
    public void AnIndentedVariableOfANumberedExpressionHasAPower(string variable, int owned)
    {
        var @base = Mapped(variable, 100, 700, 20, 12, 30);
        @base.OffsetSemantic = true;
        var script = Mapped("2", 119.997f, 704.34f, 4, 8, 32);
        var label = Mapped("9.", 90, 700, 10, 12, 29);
        Assert.Equal(owned, Owned(label, @base, script, Mapped("\u2212", 127, 700, 9, 12, 33)));
        // Beside prose the letter is a list's own mark.
        Assert.Equal(0, Owned(label, @base, script, Mapped(" specimens were reviewed", 127, 700, 120, 12, 33)));
    }

    [Fact]
    public void ASignedNumberHasToBeUnbroken()
    {
        var ten = Mapped("10", 100, 700, 20, 12, 30);
        var sign = Mapped("\u2212", 119.96f, 704.5f, 4, 8, 32);
        Assert.Equal(2, Owned(ten, sign, Mapped("4", 123.96f, 704.5f, 4, 8, 33)));
        Assert.Equal(0, Owned(ten, sign, Mapped("4", 123.96f, 704.5f, 4, 8, 34)));
        Assert.Equal(0, Owned(ten, sign, Span("4", 123.96f, 704.5f, 4, 8, 33)));
    }

    [Theory]
    [InlineData("st", 1, 1)]
    [InlineData("nd", 1, 0)]
    [InlineData("st", 2, 0)]
    public void AnOrdinalMayTouchItsNumber(string suffix, int sequence, int owned) =>
        Assert.Equal(owned, Owned(Mapped("1", 117.746f, 661.49f, 5.47945f, 10.9589f, 0),
            Mapped(suffix, 123.225006f, 665.449f, 5.1166906f, 7.6712f, sequence)));

    [Fact]
    public void AScriptWithTwoPossibleBasesOrNoneIsLeftAlone()
    {
        var author = Span("Author", 100, 700, 40, 12);
        var mark = Span("1", 140, 704.5f, 4, 8);
        Assert.Equal(1, Owned(author, mark));
        Assert.Equal(0, Owned(author, Span("Author", 100, 700, 40, 12), mark));
        Assert.Equal(0, Owned(author, Span("1", 350, 704.5f, 4, 8)));
        Assert.Equal(0, Owned(author, Span("1", 140, 720, 4, 8)));
        Assert.Equal(0, Owned(author, Span("2", 140, 697, 4, 8)));
        Assert.Equal(0, Owned(Span("1", 89.537994f, 674.801f, 4.234514f, 7.9701f), Span("University", 94.27f, 670.463f, 86.85453f, 11.9552f)));
    }

    [Fact]
    public void AScriptOfSeveralRunsIsOwnedWholeOrNotAtAll()
    {
        Assert.Equal(3, Owned(Span("Author", 100, 700, 40, 12),
            Span("1", 140, 704.5f, 4, 8), Span(",", 144, 704.5f, 2, 8), Span("2", 146, 704.5f, 4, 8)));
        // The point stands a hair off the line of the digits.
        Assert.Equal(0, Owned(Span("10", 100, 700, 20, 12),
            Span("2", 120, 704.5f, 0.25f, 8), Span(".", 120.25f, 704.50006f, 0.25f, 8), Span("58", 120.5f, 704.5f, 0.5f, 8)));
        var turned = Span("2", 144, 704.5f, 4, 8);
        turned.Mirrored = true;
        Assert.Equal(0, Owned(Span("A", 100, 700, 40, 12), Span("1", 140, 704.5f, 4, 8), turned));
    }

    [Fact]
    public void ANumeratorOverADenominatorIsNoExponent() =>
        Assert.Equal(0, Owned(Span("sin(", 100, 700, 40, 12), Span("ω", 140, 704.5f, 4, 8),
            Span("2", 140, 695.5f, 4, 8), Span(")", 145, 700, 3, 12)));

    [Fact]
    public void TheMarkOfANoteIsNoPowerOfTheNumberBeforeIt() =>
        Assert.Equal(0, Owned(Span("Parameter 1", 100, 700, 40, 12), Span("2", 140, 704.5f, 4, 8),
            Span("2", 100, 300, 4, 8), Span("Independent footnote body", 108, 300, 100, 8)));

    private static PdfParagraph Para(params SegmentData[] segments) =>
        new() { Lines = { new PdfLine { Segments = segments.ToList() } } };

    [Fact]
    public void AProvedScriptMovesBehindItsBase()
    {
        var s = Collected(Span("e", 98.647f, 312.025f, 4.44f, 10), Span("2", 103.744f, 316.121f, 4, 8));
        var paragraphs = new List<PdfParagraph> { Para(s[1]), Para(s[0]) };
        PdfScriptEvidence.Attach(paragraphs);
        var line = Assert.Single(paragraphs).Lines[0].Segments;
        Assert.Equal(new[] { "e", "2" }, line.Select(x => x.Text));
        Assert.Equal(PdfScripts.Kind.Superscript, PdfScripts.Of(line)[1].Kind);
        Assert.True(PdfScriptPart.Joins(line[0], line[1]));
    }

    [Fact]
    public void AScriptWhoseBaseWasEditedOrIsInTheFooterStays()
    {
        var s = Collected(Span("e", 98.647f, 312.025f, 4.44f, 10), Span("2", 103.744f, 316.121f, 4, 8));
        var footer = Para(s[0]);
        footer.IsPageFurniture = true;
        var paragraphs = new List<PdfParagraph> { Para(s[1]), footer };
        PdfScriptEvidence.Attach(paragraphs);
        Assert.Equal(2, paragraphs.Count);
        footer.IsPageFurniture = false;
        s[0].Text = "e!";
        PdfScriptEvidence.Attach(paragraphs);
        Assert.Equal(2, paragraphs.Count);
    }
}
