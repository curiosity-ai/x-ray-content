using XRay.Content.Core;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>White text on a page: dropped where nothing else is painted under it.</summary>
public sealed class PdfTextWhiteTests
{
    private const string Black = "BT 0 g /F1 12 Tf 72 700 Td (visible) Tj ET ";
    private const string White = "BT 1 g /F1 12 Tf 72 600 Td (hidden) Tj ET";

    private static ExtractedDocument Extract(string content, bool keep = false, string pageExtras = "") =>
        new Extractor().Extract(
            ExtractInput.FromBytes(SyntheticPdf.OnePage(content, pageExtras).Build(), "application/pdf"),
            new ExtractionConfig { Pdf = new PdfOptions { KeepWhiteText = keep } }).Results[0];

    [Fact]
    public void WhiteTextOnBarePaperIsDroppedAndReported()
    {
        var document = Extract(Black + White);

        Assert.Contains("visible", document.Content);
        Assert.DoesNotContain("hidden", document.Content);
        var warning = Assert.Single(document.ProcessingWarnings, w => w.Source == "pdf_white_text");
        Assert.Contains("1 (1)", warning.Message);
    }

    [Fact]
    public void TheOptionKeepsIt()
    {
        var document = Extract(Black + White, keep: true);

        Assert.Contains("hidden", document.Content);
        Assert.DoesNotContain(document.ProcessingWarnings, w => w.Source == "pdf_white_text");
    }

    [Theory]
    // On a dark box, on a line, on an image, and under a clip that paints nothing.
    [InlineData("0 0 0.5 rg 60 590 200 30 re f ", true)]
    [InlineData("0 G 20 w 60 604 m 260 604 l S ", true)]
    [InlineData("q 200 0 0 30 60 590 cm BI /W 1 /H 1 /BPC 8 /CS /G ID x EI Q ", true)]
    [InlineData("60 590 200 30 re W n ", false)]
    // White on white, and a box elsewhere.
    [InlineData("1 1 1 rg 60 590 200 30 re f ", false)]
    [InlineData("0 g 60 100 200 30 re f ", false)]
    // A colour that cannot be told keeps every text.
    [InlineData("/Sh0 sh ", true)]
    [InlineData("/Cs1 cs 0.2 scn ", true)]
    [InlineData("/DeviceGray cs 0.2 sc 60 100 20 20 re f ", true)]
    public void WhatIsPaintedUnderItDecides(string paint, bool kept) =>
        Assert.Equal(kept, Extract("q " + paint + "Q " + Black + White).Content.Contains("hidden"));

    [Theory]
    [InlineData("0 0 0 0 k", false)]
    [InlineData("0 0 0 1 k", true)]
    [InlineData("1 1 0.9 rg", true)]
    [InlineData("3 Tr 1 g", true)]
    public void OnlyWhiteFillsCount(string state, bool kept) =>
        Assert.Equal(kept, Extract(Black + "BT " + state + " /F1 12 Tf 72 600 Td (hidden) Tj ET").Content.Contains("hidden"));

    /// <summary>Large diagonal text over upright text is a watermark; in the body size it is a label.</summary>
    [Theory]
    [InlineData(48, "visible body text that outweighs it", false)]
    [InlineData(12, "visible body text that outweighs it", true)]
    [InlineData(48, "less", true)]
    public void ADiagonalWatermarkIsLeftOut(int size, string body, bool kept)
    {
        string content = Extract($"BT /F1 12 Tf 72 700 Td ({body}) Tj ET "
            + $"BT /F1 {size} Tf 0.7071 0.7071 -0.7071 0.7071 150 300 Tm (SPECIMEN) Tj ET").Content;

        Assert.Contains(body, content);
        Assert.Equal(kept, content.Contains("SPECIMEN"));
    }

    [Fact]
    public void AFormPaintsForTheTextOverIt() =>
        Assert.Contains("hidden", WithForm(
            "/BBox [0 0 200 30] /Matrix [1 0 0 1 60 590]", "0 g 0 0 200 30 re f", Black + "/Fm0 Do " + White));

    /// <summary>§8.10.1 paints a form as if inside q … Q: neither an open q nor a spare Q leaves it.</summary>
    [Theory]
    [InlineData("q q 3 0 0 3 0 0 cm")]
    [InlineData("Q Q Q")]
    public void AFormLeavesTheCallersStateAlone(string operators)
    {
        string content = WithForm(
            "/BBox [0 0 600 800]",
            "BT /F1 9 Tf 10 10 Td (in form) Tj ET " + operators,
            "q 1 0 0 1 0 20 cm q /Fm0 Do BT /F1 12 Tf 72 700 Td (first) Tj ET Q Q "
            + "BT /F1 12 Tf 100 720 Td (same line) Tj ET");

        Assert.Contains("first same line", content);
    }

    /// <summary>The form binds /F1 to a font that reads "a" as "b"; the page's /F1 is back after it.</summary>
    [Fact]
    public void AFormsFontDoesNotOutliveIt()
    {
        string content = WithForm(
            "/BBox [0 0 600 800] /Resources << /Font << /F1 7 0 R >> >>",
            "BT /F1 12 Tf 72 500 Td (a) Tj ET",
            "/F1 12 Tf /Fm0 Do BT 72 700 Td (banana) Tj ET");

        Assert.Contains("banana", content);
        Assert.DoesNotContain("bbnbnb", content);
    }

    private static string WithForm(string formEntries, string form, string content)
    {
        var pdf = new SyntheticPdf();
        pdf.Add("<</Type/Catalog/Pages 2 0 R>>");
        pdf.Add("<</Type/Pages/Kids[3 0 R]/Count 1>>");
        pdf.Add("<</Type/Page/Parent 2 0 R/MediaBox[0 0 612 792]/Contents 5 0 R"
            + "/Resources<</Font<</F1 4 0 R>>/XObject<</Fm0 6 0 R>>>>>>");
        pdf.Add("<</Type/Font/Subtype/Type1/BaseFont/Helvetica>>");
        pdf.AddStream("", content);
        pdf.AddStream("/Type/XObject/Subtype/Form" + formEntries, form);
        pdf.Add("<</Type/Font/Subtype/Type1/BaseFont/Helvetica/Encoding<</Type/Encoding/Differences[97/b]>>>>");
        return new Extractor()
            .Extract(ExtractInput.FromBytes(pdf.Build(), "application/pdf"), new ExtractionConfig())
            .Results[0].Content;
    }
}
