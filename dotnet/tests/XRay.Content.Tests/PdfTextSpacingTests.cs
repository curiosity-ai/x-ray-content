using System.Linq;
using System.Text;
using XRay.Content.Core;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>
/// Where one word ends and the next begins, when the producer says it with the pen: a Tm per word, a negative Tc taken
/// back by TJ offsets, a space shown on top of a ligature. After xberg-native-pdf 2.0.0
/// <c>extractors/text/{advance,adaptive_spacing,tj_arrays,redraw}.rs</c>.
/// </summary>
public class PdfTextSpacingTests
{
    private const string Fonts =
        "/Resources << /Font << /F1 << /Type /Font /Subtype /Type1 /BaseFont /Helvetica >> "
        + "/F2 << /Type /Font /Subtype /Type1 /BaseFont /Courier >> "
        + "/F3 << /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding << /Type /Encoding /Differences [1 /fi] >> >> >> >>";

    private static string Text(string content)
    {
        var pdf = new SyntheticPdf();
        pdf.Add("<</Type/Catalog/Pages 2 0 R>>");
        pdf.Add("<</Type/Pages/Kids[3 0 R]/Count 1>>");
        pdf.Add("<</Type/Page/Parent 2 0 R/MediaBox[0 0 612 792]/Contents 4 0 R" + Fonts + ">>");
        pdf.AddStream("", content);
        return new Extractor()
            .Extract(ExtractInput.FromBytes(pdf.Build(), "application/pdf"), new ExtractionConfig())
            .Results[0].Content.Trim();
    }

    [Fact]
    public void ATmPerWordPartsTheWords()
    {
        // Helvetica at 12 pt: "Total" is 26.68 pt wide and a space 3.34 pt.
        Assert.Equal("Total due now", Text(
            "BT /F1 12 Tf 1 0 0 1 72 700 Tm (Total) Tj 1 0 0 1 102.02 700 Tm (due) Tj 1 0 0 1 125.37 700 Tm (now) Tj ET"));
    }

    [Fact]
    public void ATmPerLetterKeepsTheWordWhole()
    {
        // T 7.33, o 6.67, t 3.33, a 6.67, l 2.67, each placed where the one before it ended.
        Assert.Equal("Total", Text(
            "BT /F1 12 Tf 1 0 0 1 72 700 Tm (T) Tj 1 0 0 1 79.33 700 Tm (o) Tj 1 0 0 1 86 700 Tm (t) Tj "
            + "1 0 0 1 89.34 700 Tm (a) Tj 1 0 0 1 96.01 700 Tm (l) Tj ET"));
    }

    [Fact]
    public void ATmPerLetterOfTrackedTextKeepsTheWordWhole()
    {
        // 3 pt of tracking on every letter is nearly a space, yet it is the usual distance here.
        Assert.Equal("TOTAL", Text(
            "BT /F1 12 Tf 1 0 0 1 72 700 Tm (T) Tj 1 0 0 1 82.33 700 Tm (O) Tj 1 0 0 1 94.66 700 Tm (T) Tj "
            + "1 0 0 1 104.99 700 Tm (A) Tj 1 0 0 1 116 700 Tm (L) Tj ET"));
    }

    [Fact]
    public void OffsetsThatTakeANegativeTcBackAreNoWordGaps()
    {
        // -1.8 Tc at 12 pt pulls each glyph back by 150 units and every offset gives them back.
        Assert.Equal("Total", Text("BT /F1 12 Tf -1.8 Tc 72 700 Td [(T) -150 (o) -150 (t) -150 (a) -150 (l)] TJ ET"));
        // The offset of a real gap gives back the same and adds the space.
        Assert.Equal("Tot al", Text("BT /F1 12 Tf -1.8 Tc 72 700 Td [(T) -150 (o) -150 (t) -450 (a) -150 (l)] TJ ET"));
        // Without the tracking the same offset is a gap.
        Assert.Contains(" ", Text("BT /F1 12 Tf 72 700 Td [(Tot) -300 (al)] TJ ET"));
    }

    [Fact]
    public void LetterSpacingOfAFixedPitchFontIsNoWordGap()
    {
        Assert.Equal("CODE", Text("BT /F2 12 Tf 72 700 Td [(C) -200 (O) -200 (D) -200 (E)] TJ ET"));
        Assert.Equal("CO DE", Text("BT /F2 12 Tf 72 700 Td [(C) -200 (O) -600 (D) -200 (E)] TJ ET"));
    }

    [Fact]
    public void ASpaceShownOverALigatureIsNoSpace()
    {
        // The fi glyph is 500 units wide; the pen goes back 278 and shows a 278-unit space on top of it.
        Assert.Equal("Define", Text("BT /F3 12 Tf 72 700 Td [(De) (\\001) 278 ( ) (ne)] TJ ET"));
    }

    [Fact]
    public void AStretchedTmContinuesTheRun()
    {
        // The second Tm squeezes the glyphs and starts where the first run ended.
        Assert.Equal("Table", Text("BT /F1 12 Tf 1 0 0 1 72 700 Tm (Ta) Tj 0.9 0 0 1 86.004 700 Tm (ble) Tj ET"));
    }

    [Fact]
    public void ARunDrawnOverItselfIsReadOnce()
    {
        string word = "1 0 0 1 72 700 Tm (Total) Tj ";
        Assert.Equal("Total", Text("BT /F1 12 Tf " + word + word + "ET"));

        var content = new StringBuilder("BT /F1 12 Tf ");
        float x = 72;
        foreach ((string letter, float width) in new[] { ("T", 7.33f), ("o", 6.67f), ("n", 6.67f), ("e", 6.67f) })
        {
            // Each letter twice, 0.2 pt apart, to look bold.
            foreach (float at in new[] { x, x + 0.2f })
            {
                content.Append(System.FormattableString.Invariant($"1 0 0 1 {at} 700 Tm ({letter}) Tj "));
            }
            x += width;
        }
        Assert.Equal("Tone", Text(content + "ET"));
    }

    [Fact]
    public void WideTrackingMakesOneWordOfEachLetter()
    {
        Assert.Equal("A B C", Text("BT /F1 12 Tf 30 Tc 72 700 Td [(ABC)] TJ ET"));
    }

    [Fact]
    public void ATurnedLabelDrawnWordByWordIsOneLine()
    {
        // A label at 45 degrees: the second word is shown where the first left the pen.
        Assert.Equal("Net sales", Text(
            "BT /F1 12 Tf 0.7071 0.7071 -0.7071 0.7071 200 400 Tm [(Net) -300 (sales)] TJ ET").Replace("\n", "|"));
    }

    [Fact]
    public void HalfTurnedTextKeepsItsOrder()
    {
        Assert.Equal("Total due", Text("BT /F1 12 Tf -1 0 0 -1 300 700 Tm (Total due) Tj ET"));
    }

    [Fact]
    public void AnIndexDrawnLaterDoesNotLandBehindItsNeighbours()
    {
        // "x" and "y" leave a gap for the index, which the producer draws last.
        string text = Text("BT /F1 12 Tf 72 700 Td (x) Tj 9.5 0 Td (y) Tj ET BT /F1 6 Tf 78.2 698 Td (1) Tj ET");
        Assert.DoesNotContain("xy", text);
        Assert.Equal("x1y", string.Concat(text.Where(c => !char.IsWhiteSpace(c))));
    }
}
