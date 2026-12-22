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

    /// <summary>A running head whose smaller date is raised to share the cap line of the number before it.</summary>
    [Fact]
    public void ASmallerRaisedValueStaysOnItsRow() =>
        Assert.Equal("2024/1306 8.5.2024", Plain(
            "BT /F1 9.554 Tf 1 0 0 1 518.74 762.633 Tm (8.5.2024) Tj /F1 12.74 Tf 1 0 0 1 268.61 760.025 Tm (2024/1306) Tj ET"));

    /// <summary>Two turned lines whose words share a page y a word gap apart (xberg span_merging.rs).</summary>
    [Fact]
    public void RunsTurnedByAnyAngleDoNotJoinAcrossThePage()
    {
        var pdf = PdfDocument.Open(SyntheticPdf.OnePage(
            "BT /F1 10 Tf 0.866 0.5 -0.5 0.866 100 500 Tm (one) Tj 0.866 0.5 -0.5 0.866 119 500 Tm (two) Tj ET", Helvetica).Build());
        Assert.Equal(new[] { "one", "two" },
            OxPageExtractor.ExtractPageText(pdf, 0).Spans.Select(span => span.Text.Trim()).Order());
    }

    /// <summary>A scan's invisible words, each at the corner of its own box (xberg ocr_layer_rows.rs).</summary>
    [Fact]
    public void WordsOfAnOcrLayerSizedByTheirBoxesShareOneLine()
    {
        string[] words = ["over", "divided", "areas", "all", "property"];
        string Page(bool jitter) => "BT 3 Tr " + string.Concat(Enumerable.Range(0, 6).SelectMany(line => words.Select((word, i) =>
        {
            double size = jitter ? 8.4 + (i * 3 + line) % 10 * 0.62 : 10, drop = jitter && i % 2 == 1 ? 2.5 : 0;
            return System.FormattableString.Invariant($"/F1 {size} Tf 1 0 0 1 {60 + words.Take(i).Sum(w => w.Length * 7 + 1)} {700 - line * 24 - drop} Tm ({word}) Tj ");
        }))) + "ET";
        var pdf = PdfDocument.Open(SyntheticPdf.OnePage(Page(true), Helvetica).Build());
        var spans = OxPageExtractor.ExtractPageText(pdf, 0).Spans;
        Assert.Equal(6, spans.Select(span => span.Bbox.Y).Distinct().Count());
        Assert.All(spans.GroupBy(span => span.Bbox.Y), line => Assert.Single(line.Select(span => span.FontSize).Distinct()));
        Assert.Equal(Plain(Page(false)).Split((char[]?)null, System.StringSplitOptions.RemoveEmptyEntries),
            Plain(Page(true)).Split((char[]?)null, System.StringSplitOptions.RemoveEmptyEntries));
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
