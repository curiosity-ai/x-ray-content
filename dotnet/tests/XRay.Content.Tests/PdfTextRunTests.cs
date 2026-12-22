using System.Linq;
using XRay.Content.Core;
using XRay.Content.Internal.Pdf;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Text;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>Where one drawn run ends and the next begins.</summary>
public class PdfTextRunTests
{
    private const string Helvetica = "/Resources<</Font<</F1<</Type/Font/Subtype/Type1/BaseFont/Helvetica>>>>>>";

    private static string Plain(string content, string page = Helvetica) =>
        new Extractor().Extract(
            ExtractInput.FromBytes(SyntheticPdf.OnePage(content, page).Build(), "application/pdf"), new ExtractionConfig())
            .Results[0].Content.Trim();

    /// <summary>Helvetica at 10: w 7.22, o 5.56, r 3.33, d 5.56; each glyph is placed a rounding error early.</summary>
    [Fact]
    public void GlyphsPlacedOneByOneATinyOverlapApartAreOneWord() =>
        Assert.Equal("word", Plain(
            "BT /F1 10 Tf 1 0 0 1 72 700 Tm (w) Tj 1 0 0 1 79.21 700 Tm (o) Tj 1 0 0 1 84.77 700 Tm (r) Tj 1 0 0 1 88.09 700 Tm (d) Tj ET"));

    [Fact]
    public void ValuesDrawnRightToLeftDoNotFuse() =>
        Assert.Equal(new[] { "16", "5.55" }, Plain(
            "BT /F1 10 Tf 1 0 0 1 300 700 Tm (5.55) Tj 1 0 0 1 100 700 Tm (16) Tj ET").Split((char[]?)null, System.StringSplitOptions.RemoveEmptyEntries).Order());

    [Fact]
    public void ValuesStayWithTheirLabelsAcrossAWideGutter()
    {
        string content = "BT /F1 10 Tf " + string.Concat(Enumerable.Range(0, 6).Select(i =>
            $"1 0 0 1 60 {700 - i * 14} Tm (Label {i}) Tj 1 0 0 1 500 {700 - i * 14} Tm ({i}.50) Tj ")) + "ET";
        var lines = Plain(content).Split('\n', System.StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(Enumerable.Range(0, 6).Select(i => $"Label {i} {i}.50"), lines);
    }

    /// <summary>Two characters of three bytes each under a UTF-8 CMap advance the pen by two widths.</summary>
    [Fact]
    public void AUtf8CMapAdvancesOncePerCharacter()
    {
        const string page = "/Resources<</Font<</F1<</Type/Font/Subtype/Type0/BaseFont/X/Encoding/UniJIS-UTF8-H/DescendantFonts["
            + "<</Type/Font/Subtype/CIDFontType0/BaseFont/X/DW 1000/CIDSystemInfo<</Registry(Adobe)/Ordering(Japan1)/Supplement 4>>>>]>>>>>>";
        var pdf = PdfDocument.Open(SyntheticPdf.OnePage("BT /F1 10 Tf 72 700 Td <E38182E38184> Tj ET", page).Build());
        var span = Assert.Single(OxPageExtractor.ExtractPageText(pdf, 0).Spans);
        Assert.Equal(2, span.Text.Length);
        Assert.Equal(20.0f, span.Bbox.Width, 0.1f);
    }

    [Fact]
    public void ARebuiltLineSeparatesWordsByTheirOwnSize()
    {
        OxTextSpan Glyph(string text, float x, float y) =>
            new() { Text = text, Bbox = new OxRect(x, y, 5, 10), FontSize = 10 };
        // Glyphs listed band by band: every line's odd glyphs stand a point higher.
        var spans = new List<OxTextSpan>();
        for (int line = 0; line < 4; line++)
        {
            float y = 700 - line * 20;
            spans.Add(Glyph("b", 105, y + 1));
            spans.Add(Glyph("d", 117, y + 1));
            spans.Add(Glyph("a", 100, y));
            spans.Add(Glyph("c", 112, y));
        }
        Assert.Equal("ab cd", OxPageAssembler.Assemble(spans, 612).Text.Split('\n')[0]);
    }
}
