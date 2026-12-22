using System.Linq;
using XRay.Content.Core;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>Text drawn by form XObjects and /PlacedPDF regions.</summary>
public sealed class PdfTextFormTests
{
    /// <summary>The tag is judged with the text its form draws, and may be written with escapes.</summary>
    [Theory]
    [InlineData("/PlacedPDF", 60, true)]
    [InlineData("/Placed#50DF", 60, true)]
    [InlineData("/PlacedPDF", 2, false)]
    [InlineData("/Placed#50DF", 2, false)]
    public void APlacedFormIsKeptWhenItIsThePage(string tag, int lines, bool kept)
    {
        string form = "BT /F1 8 Tf 10 TL 20 780 Td " + string.Concat(Enumerable.Range(0, lines)
            .Select(i => $"(placed body line {i} of the article) Tj T* ")) + "ET";
        string content = WithForm(form, tag + " BMC /Fm0 Do EMC BT /F1 8 Tf 20 20 Td (footer) Tj ET");

        Assert.Contains("footer", content);
        Assert.Equal(kept, content.Contains("placed body line 1 of the article"));
    }

    /// <summary>Two placements whose scales agree to a thousandth are still two placements.</summary>
    [Fact]
    public void SmallScalesDoNotShareAPlacement()
    {
        string content = WithForm(
            "BT /F1 10000 Tf 100000 0 Td (x) Tj ET",
            "q 0.0012 0 0 0.0012 0 700 cm /Fm0 Do Q q 0.0014 0 0 0.0014 0 700 cm /Fm0 Do Q");

        Assert.Equal(2, content.Count(c => c == 'x'));
    }

    private static string WithForm(string form, string content)
    {
        var pdf = new SyntheticPdf();
        pdf.Add("<</Type/Catalog/Pages 2 0 R>>");
        pdf.Add("<</Type/Pages/Kids[3 0 R]/Count 1>>");
        pdf.Add("<</Type/Page/Parent 2 0 R/MediaBox[0 0 612 792]/Contents 5 0 R"
            + "/Resources<</Font<</F1 4 0 R>>/XObject<</Fm0 6 0 R>>>>>>");
        pdf.Add("<</Type/Font/Subtype/Type1/BaseFont/Helvetica>>");
        pdf.AddStream("", content);
        pdf.AddStream("/Type/XObject/Subtype/Form/BBox[0 0 1000000 1000000]/Resources<</Font<</F1 4 0 R>>>>", form);
        return new Extractor()
            .Extract(ExtractInput.FromBytes(pdf.Build(), "application/pdf"), new ExtractionConfig())
            .Results[0].Content;
    }
}
