using XRay.Content.Internal.Pdf;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Layout;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>Scripts that reading order set apart from the line they belong to.</summary>
public sealed class PdfStrayScriptsTests
{
    private static SegmentData Seg(string text, float x, float width, float y, float size) => new()
    {
        Text = text, X = x, Y = y, BaselineY = y, Width = width, Height = size, FontSize = size,
    };

    private static PdfParagraph Para(params SegmentData[] segments) => new()
    {
        DominantFontSize = segments[0].FontSize,
        Lines = { new PdfLine { Segments = segments.ToList(), BaselineY = segments[0].BaselineY, DominantFontSize = segments[0].FontSize } },
        BlockBbox = (segments.Min(s => s.X), segments.Min(s => s.Y), segments.Max(s => s.X + s.Width), segments.Max(s => s.Y + s.Height)),
    };

    private static OxTextSpan Span(string text, float x, float width, float y, float size) => new()
    {
        Text = text, Bbox = new OxRect(x, y, width, size), FontSize = size,
    };

    /// <summary>NIST SP 800-22 p. 115 at its measured geometry.</summary>
    [Fact]
    public void TheIndicesAndTheExponentOfARuleStandInItsLine()
    {
        var elements = PdfStructure.Build(new List<List<SegmentData>>
        {
            new()
            {
                Seg("numbers) in the sequence via the rule:", 72.0f, 167.41f, 239.04f, 10.92f),
                Seg("2", 286.09f, 5.22f, 218.88f, 6.96f),
                Seg("x", 248.55f, 4.84f, 213.83f, 10.92f),
                Seg("= x", 269.09f, 15.03f, 213.84f, 10.92f),
                Seg("mod p", 292.34f, 27.16f, 213.84f, 10.92f),
                Seg(", for i ≥ 0.", 319.53f, 43.91f, 213.84f, 10.92f),
                Seg("D.3", 72.0f, 17.07f, 187.44f, 10.92f),
                Seg("i+1", 253.42f, 11.89f, 212.28f, 6.96f),
                Seg("i", 284.15f, 1.93f, 212.28f, 6.96f),
                Seg("Quadratic Congruential Generator II (QCG-II)", 136.8f, 232.22f, 187.44f, 10.92f),
                Seg("The input parameter to the QCG-II is fixed in code.", 72.0f, 374.57f, 162.96f, 10.92f),
            },
        })!.Elements;
        var rule = Assert.Single(elements, e => e.Text.Contains("mod p"));
        Assert.Contains("xi+1 = x", rule.Text);
        Assert.DoesNotContain(elements, e => e.Text is "2" or "i" or "i+1");
    }

    [Fact]
    public void ARunSetInItsOwnParagraphJoinsTheBaseItIsRaisedOver()
    {
        var paragraphs = new List<PdfParagraph>
        {
            Para(Seg("8", 131f, 3f, 503.8f, 6f)),
            Para(Seg("The product is 2 to the 10", 72f, 58.5f, 500f, 10f)),
        };
        PdfStrayScripts.Join(paragraphs);
        var line = Assert.Single(paragraphs).Lines[0];
        Assert.Equal(new[] { "The product is 2 to the 10", "8" }, line.Segments.Select(s => s.Text));
    }

    [Fact]
    public void ANumberFarFromAnyTextStaysWhereItIs()
    {
        var paragraphs = new List<PdfParagraph>
        {
            Para(Seg("8", 400f, 3f, 503.8f, 6f)),
            Para(Seg("The product is 2 to the 10", 72f, 58.5f, 500f, 10f)),
        };
        PdfStrayScripts.Join(paragraphs);
        Assert.Equal(2, paragraphs.Count);
    }

    [Fact]
    public void ARaisedMarkIsOrderedOnItsBaseLineAndKeepsItsHeight()
    {
        var mark = Span("2", 100f, 3f, 503.3f, 6.5f);
        var spans = new List<OxTextSpan> { mark, Span("as shown", 72f, 28f, 500f, 10f), Span("before.", 106f, 30f, 500f, 10f) };
        float ordered = 0;
        PdfScriptOrder.OrderOnBaseLines(spans, page => ordered = page.Single(s => s.Text == "2").Bbox.Y);
        Assert.Equal(500f, ordered);
        Assert.Equal(503.3f, mark.Bbox.Y);
        Assert.Equal(new[] { "as shown", "2", "before." }, spans.Select(s => s.Text));
    }

    [Theory]
    [InlineData("3", true)]
    [InlineData("4", false)]
    public void ARaisedNumberAfterAYearIsANoteMarkWhenThePageHasThatNote(string number, bool boundary)
    {
        var baseSpan = Span("was published in 2019", 72f, 100f, 500f, 10f);
        var script = Span(number, 172f, 3f, 503.5f, 6.5f);
        script.TextRise = 0.35f;
        var notes = PdfNumericNotes.Collect(new List<OxTextSpan>
        {
            baseSpan, script, Span("3", 72f, 3f, 101f, 6f), Span("See the annual report of that year.", 76f, 120f, 100f, 8f),
        });
        Assert.Equal(boundary, notes.NeedsBoundary(baseSpan, script, null));
    }
}
