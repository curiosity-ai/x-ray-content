// Fixtures mirror the Rust unit tests in crates/xberg-native-pdf/src/extractors/text/tests/artifact_and_dedup.rs
// unless a test says otherwise.
using System.Collections.Generic;
using System.Linq;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Text;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>Runs drawn over themselves, and the scripts an assembled line keeps.</summary>
public class PdfTextOrderRuleTests
{
    private static OxTextSpan Span(string text, float x, float y, float width, float height, float fontSize = 8f, float rotation = 0f) =>
        new() { Text = text, Bbox = new OxRect(x, y, width, height), FontSize = fontSize, FontName = "F1", RotationDegrees = rotation };

    private static List<string> Deduplicated(params OxTextSpan[] spans)
    {
        var extractor = new OxTextExtractor(OxTextExtractionConfig.New());
        extractor.Spans.AddRange(spans);
        extractor.DeduplicateOverlappingSpans();
        return extractor.Spans.ConvertAll(s => s.Text);
    }

    [Fact]
    public void TurnedGlyphsOneAdvanceApartAreKeptAndAnOverprintIsNot()
    {
        Assert.Equal(["l", "l"], Deduplicated(Span("l", 100, 300, 8, 1.776f, rotation: 90), Span("l", 100, 301.776f, 8, 1.776f, rotation: 90)));
        Assert.Equal(["l"], Deduplicated(Span("l", 100, 300, 8, 1.776f, rotation: 90), Span("l", 100, 300.2f, 8, 1.776f, rotation: 90)));
    }

    [Fact]
    public void ACopyOfTheLatestPositionIsDroppedPastTheHistoryLimit()
    {
        var spans = Enumerable.Range(0, 40).Select(i => Span("Total", 100, 10 + 30 * i, 20, 8)).ToList();
        spans.Add(Span("Total", 100, 1400, 20, 8));
        spans.Add(Span("Total", 100, 1401.5f, 20, 8));
        Assert.Equal(41, Deduplicated([.. spans]).Count);
    }

    [Fact]
    public void ARepeatOfTheLastKeptSpanIsDroppedAndARepeatPastAnotherSpanIsKept()
    {
        Assert.Equal(["a", "l"], Deduplicated(
            Span("a", 200, 500, 8, 1.776f, rotation: 90), Span("l", 100, 299.5f, 8, 1.776f, rotation: 90), Span("l", 100.5f, 300.49f, 8, 1.776f, rotation: 90)));
        Assert.Equal(["l", "m", "l"], Deduplicated(
            Span("l", 100, 299.5f, 8, 1.776f, rotation: 90), Span("m", 100.5f, 300.49f, 8, 1.776f, rotation: 90), Span("l", 101, 300.49f, 8, 1.776f, rotation: 90)));
    }

    /// <summary>A table cell's empty column drawn twice: one space glyph, not two (treasury-frusg-fy2025).</summary>
    [Fact]
    public void AShortRunDrawnTwiceIsKeptOnceThoughOtherTextLiesBetween() =>
        Assert.Equal([" ", "x"], Deduplicated(Span(" ", 490.56f, 638.64f, 2.5f, 9), Span("x", 300, 638.64f, 5, 9), Span(" ", 490.56f, 638.64f, 2.5f, 9)));

    /// <summary>
    /// Rust `spans_overlap_on_cross_axis` (native/text.rs) asks only for overlapping boxes. The port asks more of a glyph
    /// of the text's own size, which is one of the neighbouring row.
    /// </summary>
    [Fact]
    public void ALoweredScriptIsReadAfterItsBaseAndAGlyphOfTheNextRowInItsOwnPlace()
    {
        string Text(float size) => string.Join(' ', OxPageAssembler.AssemblePageText(
            [Span("log", 100, 100, 15, 10, 10), Span("below", 100, 80, 25, 10, 10), Span("n", 115, 93, 4, size, size)]).Text.Split((char[]?)null, System.StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal("logn below", Text(8));
        Assert.Equal("log below n", Text(10));
    }
}
