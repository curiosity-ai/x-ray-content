using XRay.Content.Core;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Text;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>Right-to-left pages read in the order of their structure tree (Rust <c>native/hierarchy.rs</c>).</summary>
public sealed class PdfRtlOrderTests
{
    private static OxTextSpan Span(string text, float x, float y, float width) =>
        new() { Text = text, Bbox = new OxRect(x, y, width, 12), FontSize = 12 };

    [Fact]
    public void AGapBetweenTwoRunsOfARightToLeftLineIsASpace()
    {
        var spans = new List<OxTextSpan>
        {
            Span("שלבי", 507, 552, 37), Span("הבדיקה", 449, 552, 54), Span("מחובר", 410, 552, 39), Span("שורה", 380, 530, 20),
        };
        OxRtlOrder.KeepWordBoundaries(spans);
        Assert.Equal(["שלבי ", "הבדיקה", "מחובר", "שורה"], spans.ConvertAll(s => s.Text));
    }

    [Fact]
    public void ASpaceRunLeavesItsSpaceAndLeftToRightRunsStay()
    {
        var spans = new List<OxTextSpan> { Span("שלבי", 507, 552, 37), Span(" ", 503, 552, 4), Span("a", 300, 552, 5), Span("b", 200, 552, 5) };
        OxRtlOrder.KeepWordBoundaries(spans);
        Assert.Equal(["שלבי ", " ", "a", "b"], spans.ConvertAll(s => s.Text));
    }

    /// <summary>The tags give a Hebrew line first to last from the right; its boxes alone read it from the left.</summary>
    [Fact]
    public void TheMarkdownOfATaggedPageFollowsItsTags()
    {
        // The font's codes A and B are Hebrew letters; the number between them is Latin.
        var pdf = SyntheticPdf.OnePage("""
            /Span<</MCID 0>>BDC BT /F1 12 Tf 1 0 0 1 300 700 Tm (AAA) Tj ET EMC
            /Span<</MCID 1>>BDC BT /F1 12 Tf 1 0 0 1 260 700 Tm (17) Tj ET EMC
            /Span<</MCID 2>>BDC BT /F1 12 Tf 1 0 0 1 200 700 Tm (BBB) Tj ET EMC
            """, "/StructParents 0/Resources<</Font<</F1 6 0 R>>>>", "/MarkInfo<</Marked true>>/StructTreeRoot 8 0 R");
        pdf.Add("<</Type/Font/Subtype/Type1/BaseFont/Helvetica/ToUnicode 7 0 R>>");
        pdf.AddStream("", """
            /CIDInit /ProcSet findresource begin 12 dict begin begincmap
            1 begincodespacerange <00> <FF> endcodespacerange
            4 beginbfchar <41> <05D0> <42> <05D1> <31> <0031> <37> <0037> endbfchar
            endcmap end end
            """);
        pdf.Add("<</Type/StructTreeRoot/K 9 0 R/ParentTree 10 0 R>>");
        pdf.Add("<</Type/StructElem/S/P/P 8 0 R/Pg 3 0 R/K[0 1 2]>>");
        pdf.Add("<</Nums[0[9 0 R 9 0 R 9 0 R]]>>");
        var result = new Extractor().Extract(
            ExtractInput.FromBytes(pdf.Build(), "application/pdf"), new ExtractionConfig { OutputFormat = OutputFormat.Markdown });
        Assert.Equal("אאא 17 בבב", Assert.Single(result.Results).Content.Trim());
    }
}
