using XRay.Content.Core;
using XRay.Content.Extractors;
using XRay.Content.Internal.PdfOxide.Text;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>The assembled plain text of a PDF page: hyphens, separators, and markup detection.</summary>
public sealed class PdfTextPlainTests
{
    private static string Plain(string content) => new Extractor()
        .Extract(ExtractInput.FromBytes(SyntheticPdf.OnePage(content).Build(), "application/pdf"), new ExtractionConfig())
        .Results[0].Content;

    [Theory]
    [InlineData("the soft-\nware runs", "the software runs")]
    [InlineData("the soft\u2010\nware runs", "the software runs")]
    [InlineData("the soft\u00AD\nware runs", "the software runs")]
    [InlineData("the soft- \n\n  ware runs", "the software runs")]
    // Compounds keep the hyphen, written as an ASCII one.
    [InlineData("a 24\u2010\nhour day", "a 24-hour day")]
    [InlineData("INTER\u2011\nACTIONS", "INTER-ACTIONS")]
    [InlineData("a well-\nknown fact", "a well-known fact")]
    [InlineData("price-determining; the price-\ndetermining factor", "price-determining; the price-determining factor")]
    // Nothing to join.
    [InlineData("pre-\nand post-war", "pre-\nand post-war")]
    [InlineData("range 10-\n20", "range 10-\n20")]
    [InlineData("Baden-\nWürttemberg", "Baden-\nWürttemberg")]
    [InlineData("- item\n- other", "- item\n- other")]
    [InlineData("-0-\nnext", "-0-\nnext")]
    public void AHyphenAtALineBreak(string text, string expected) =>
        Assert.Equal(expected, OxLineWrapHyphens.Rejoin(text));

    [Fact]
    public void APageRejoinsItsWrappedWords() =>
        Assert.Contains(
            "a document processing toolkit",
            Plain("BT /F1 12 Tf 72 700 Td (This is a document process-) Tj 0 -14 Td (ing toolkit for text.) Tj ET"));

    /// <summary>A raised number after a number is a reference to the note at the foot of the page.</summary>
    [Fact]
    public void ANoteReferenceAfterANumberIsNotRunIntoIt()
    {
        const string Page =
            "BT /F1 12 Tf 72 700 Td (published in 2019) Tj /F1 7 Tf 5 Ts (3) Tj 0 Ts ET "
            + "BT /F1 7 Tf 72 100 Td (3) Tj ET BT /F1 8 Tf 78 98 Td (See the annual report) Tj ET";

        Assert.Contains("2019 3", Plain(Page));
        // Without the note it is a script on the number.
        Assert.Contains("20193", Plain(Page[..Page.IndexOf("BT /F1 7 Tf 72", StringComparison.Ordinal)]));
    }

    [Theory]
    [InlineData("see <www.example.org/data/> and <www.example.org/more/>", false)]
    [InlineData("a < b and c/>d", false)]
    [InlineData("line<br/>break", true)]
    [InlineData("an <img src=\"x\" /> here", true)]
    [InlineData("<hr />", true)]
    [InlineData("<LIBRARY><SHIM NAME=\"Hacker\" /></LIBRARY>", false)]
    [InlineData("plain text", false)]
    public void OnlyARealTagMarksAPageAsHtml(string text, bool expected) =>
        Assert.Equal(expected, PdfExtractor.ContainsHtmlMarkup(text));
}
