using System.Linq;
using XRay.Content.Core;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>Footnotes of a PDF page (xberg <c>structure/pipeline/linked_footnote.rs</c>).</summary>
public class PdfFootnoteTests
{
    private const string Tag = "/Artifact <</Type /Pagination /Attached [/Bottom]>> BDC";
    private const string Rule = Tag + " 70 90 144 0.5 re f EMC ";

    private static ExtractedDocument Extract(
        string rule = Rule, string reference = "1", string extra = "", OutputFormat? format = null, ContentFilterConfig? filter = null)
    {
        var content = new System.Text.StringBuilder("BT ");
        for (int line = 0; line < 8; line++)
            content.Append($"/F1 12 Tf 1 0 0 1 72 {700 - line * 14} Tm (The body of this page goes on for a while, line {(char)('a' + line)} of it) Tj ");
        content.Append($"/F1 12 Tf 1 0 0 1 72 500 Tm (The archive) Tj /F1 7 Tf 1 0 0 1 136.5 504.5 Tm ({reference}) Tj ")
            .Append("/F1 12 Tf 1 0 0 1 145 500 Tm (holds every record of it.) Tj ")
            .Append("/F1 6.5 Tf 1 0 0 1 70.5 76.5 Tm (1) Tj /F1 8 Tf 1 0 0 1 74.5 74 Tm (See the online catalogue.) Tj ET ").Append(rule).Append(extra);
        return new Extractor().Extract(
            ExtractInput.FromBytes(SyntheticPdf.OnePage(content.ToString()).Build(), "application/pdf"),
            new ExtractionConfig { OutputFormat = format ?? OutputFormat.Markdown, ContentFilter = filter }).Results[0];
    }

    private static bool Keeps(ExtractedDocument document) => document.Content.Contains("online catalogue");

    [Fact]
    public void AReferredNoteUnderItsRuleIsLeftOutOfMarkdown()
    {
        var document = Extract();
        Assert.False(Keeps(document));
        Assert.Contains("The archive<sup>1</sup>", document.Content);
    }

    [Fact]
    public void TheFilterKeepsFootnotesInTheText() =>
        Assert.True(Keeps(Extract(filter: new ContentFilterConfig { IncludeFootnotes = true })));

    [Fact]
    public void PlainTextKeepsFootnotes() => Assert.True(Keeps(Extract(format: OutputFormat.Plain)));

    [Theory]
    [InlineData("70 90 144 0.5 re f ")] // not tagged
    [InlineData(Tag + " 70 90 144 0.5 re S EMC ")] // not filled
    [InlineData(Tag + " 70 90 144 5 re f EMC ")] // a box
    [InlineData(Tag + " 70 90 20 0.5 re f EMC ")] // a mark
    [InlineData(Tag + " 70 200 144 0.5 re f EMC ")] // not at the foot
    [InlineData(Tag + " 70 90 144 0.5 re f 70 88 144 0.5 re f EMC ")] // two rules
    [InlineData(Tag + " q 70 90 144 0.5 re f EMC ")] // state left open
    public void WithoutOneTaggedRuleTheNoteIsText(string rule) => Assert.True(Keeps(Extract(rule)));

    [Fact]
    public void WithoutItsReferenceTheNoteIsText() => Assert.True(Keeps(Extract(reference: "2")));

    [Fact]
    public void WithOtherTextBelowTheRuleTheNoteIsText() =>
        Assert.True(Keeps(Extract(extra: "BT /F1 8 Tf 1 0 0 1 300 60 Tm (Printed in the year of the survey) Tj ET ")));
}
