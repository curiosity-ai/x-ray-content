using System.Text.Json;
using XRay.Content.Core;
using XRay.Content.Internal.Pdf;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Fonts;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>
/// The page frames and the unmapped pages of the metadata: Rust <c>types/coordinate_frame.rs</c> and
/// <c>pdf/scan_detect.rs</c>.
/// </summary>
public sealed class PdfPageFactsTests
{
    private static ExtractedDocument Extract(string pageExtras, string content)
    {
        var result = new Extractor().Extract(
            ExtractInput.FromBytes(SyntheticPdf.OnePage(content, pageExtras).Build(), "application/pdf"),
            new ExtractionConfig());
        return Assert.Single(result.Results);
    }

    private static string Frames(string pageExtras) =>
        Extract(pageExtras, "BT /F1 12 Tf 72 700 Td (Hello) Tj ET").Metadata.Additional["pdf_page_coordinate_frames"].GetRawText();

    // A key written twice takes its last value, so the extras replace the page's own MediaBox.
    [Fact]
    public void AFrameHasTheOriginOfItsPageAndTheUnturnedExtent() => Assert.Equal(
        """[{"page_number":1,"origin_x":-10.0,"origin_y":20.0,"width":610.0,"height":780.0,"unit":"point","origin":"bottom_left","clockwise_rotation":270}]""",
        Frames("/MediaBox[-10 20 600 800]/Rotate -90"));

    [Theory]
    [InlineData("/Rotate 45")]
    [InlineData("/Rotate/Left")]
    [InlineData("/MediaBox[0 0 0 800]")]
    public void APageThatCannotBeDescribedHasNoFrame(string extras) => Assert.Equal("[]", Frames(extras));

    private static OxTextSpan Span(string text, OxMappingProvenance? provenance) => new() { Text = text, Provenance = provenance };

    [Theory]
    [InlineData(32, 32, true)]
    [InlineData(31, 33, false)]
    [InlineData(63, 0, false)]
    public void APageIsUnmappedWhenHalfOfEnoughTextIs(int unmapped, int mapped, bool listed)
    {
        var pdf = PdfDocument.Open(SyntheticPdf.OnePage("").Build());
        pdf.MappingCounts[0] = PdfPageFacts.MappingCounts(
        [
            Span(new string('a', unmapped) + "  \n", OxMappingProvenance.Fallback),
            Span(new string('b', mapped), OxMappingProvenance.ToUnicode),
        ]);
        Assert.Equal(listed ? [1u] : [], PdfPageFacts.UnmappedPages(pdf));
    }

    [Fact]
    public void TextOfAnUnknownFontCountsAsMapped() =>
        Assert.Equal((0, 3), PdfPageFacts.MappingCounts([Span("a b c", null)]));

    [Fact]
    public void AnOrdinaryDocumentListsNoUnmappedPages()
    {
        var pdf = Assert.IsType<PdfMetadata>(Extract("", "BT /F1 12 Tf 72 700 Td (Hello) Tj ET").Metadata.Format!.Payload);
        Assert.Empty(pdf.FabricatedTextPages!);
        Assert.Empty(pdf.ScannedPages!);
    }
}
