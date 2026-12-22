using System.Collections.Generic;
using System.Linq;
using XRay.Content.Core;
using XRay.Content.Internal.Pdf;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>Glyphs of a composite font without a Unicode value (xberg <c>extractors/pdf/unmapped_glyphs.rs</c>).</summary>
public class PdfTextLostGlyphTests
{
    /// <summary>The CMap maps the codes 0001 and 0003 to the digits 1 and 2, and says nothing of 0002.</summary>
    private const string Page = "/Resources<</Font<</F1<</Type/Font/Subtype/Type0/BaseFont/X/Encoding/Identity-H/ToUnicode 6 0 R"
        + "/DescendantFonts[<</Type/Font/Subtype/CIDFontType2/BaseFont/X/DW 500/CIDSystemInfo<</Registry(Adobe)/Ordering(Identity)/Supplement 0>>>>]>>>>>>";
    private const string CMap = "1 begincodespacerange <0000> <FFFF> endcodespacerange 2 beginbfchar <0001> <0031> <0003> <0032> endbfchar";

    [Theory]
    [InlineData("000100020003", "1 2", true)]
    [InlineData("0001000200020003", "1 2", true)]
    [InlineData("00010003", "12", false)]
    [InlineData("000200010003", "12", true)]
    public void ALostGlyphLeavesASpaceBetweenTheCharactersItStoodBetween(string codes, string expected, bool warns)
    {
        var pdf = SyntheticPdf.OnePage($"BT /F1 10 Tf 72 700 Td <{codes}> Tj ET", Page);
        Assert.Equal(6, pdf.AddStream("", CMap));
        foreach (var format in new[] { OutputFormat.Plain, OutputFormat.Markdown })
        {
            var result = new Extractor().Extract(
                ExtractInput.FromBytes(pdf.Build(), "application/pdf"), new ExtractionConfig { OutputFormat = format }).Results[0];
            Assert.Equal(expected, result.Content.Trim());
            Assert.Equal(warns, result.ProcessingWarnings.Any(warning => warning.Message == PdfLostGlyphs.Warning));
        }
    }

    [Fact]
    public void AnnotationsAndTablesFollowTheCleanedText()
    {
        var doc = new InternalDocument("pdf");
        var element = InternalElement.TextElement(ElementKind.Paragraph, "\u00E9\uFFFD\uFFFDb c \uFFFDd", 0);
        element.Annotations = new List<TextAnnotation>
        {
            new() { Start = 0, End = 2 }, new() { Start = 8, End = 9 }, new() { Start = 5, End = 15 },
        };
        doc.PushElement(element);
        doc.Tables.Add(new Table { Cells = [["1\uFFFD2", "\uFFFD"]], Markdown = "| 1\uFFFD2 | \uFFFD |" });

        Assert.Equal(7, PdfLostGlyphs.Strip(doc));
        Assert.Equal("\u00E9 b c d", element.Text);
        Assert.Equal([(0u, 2u), (3u, 4u), (2u, 7u)], element.Annotations.Select(a => (a.Start, a.End)));
        Assert.Equal(["1 2", ""], doc.Tables[0].Cells[0]);
        Assert.Equal("| 1 2 |  |", doc.Tables[0].Markdown);
    }
}
