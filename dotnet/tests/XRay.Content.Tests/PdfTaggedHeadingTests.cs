using System.Text;
using XRay.Content.Core;
using XRay.Content.Internal.Pdf;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>Headings declared by a tagged document (<c>structure_tree_page_roles</c>).</summary>
public class PdfTaggedHeadingTests
{
    private static readonly (string Role, string Text)[] Report =
    [
        ("H1", "Opening remarks"), ("P", "The first paragraph has several words of plain body text."),
        ("Unterkapitel", "A smaller matter"), ("P", "The second paragraph has several words of plain body text."),
        ("H1", "Closing remarks"), ("P", "The third paragraph has several words of plain body text."),
    ];

    /// <summary>A page whose text is all one size, each line tagged with a structure type.</summary>
    private static string Markdown((string Role, string Text)[] lines, string markInfo)
    {
        var content = new StringBuilder();
        var kids = new StringBuilder();
        for (int i = 0; i < lines.Length; i++)
        {
            content.Append($"/P <</MCID {i}>> BDC BT /F1 11 Tf 72 {720 - i * 40} Td ({lines[i].Text}) Tj ET EMC\n");
            kids.Append($"<< /Type /StructElem /S /{lines[i].Role} /Pg 3 0 R /K {i} >> ");
        }
        string pdf = $"""
            %PDF-1.7
            1 0 obj << /Type /Catalog /Pages 2 0 R /MarkInfo << {markInfo} >> /StructTreeRoot 6 0 R >> endobj
            2 0 obj << /Type /Pages /Kids [3 0 R] /Count 1 >> endobj
            3 0 obj << /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >> endobj
            4 0 obj << /Length {content.Length} >> stream
            {content}endstream endobj
            5 0 obj << /Type /Font /Subtype /Type1 /BaseFont /Helvetica >> endobj
            6 0 obj << /Type /StructTreeRoot /RoleMap << /Unterkapitel /H2 >> /K [{kids}] >> endobj
            trailer << /Root 1 0 R /Size 7 >>
            %%EOF
            """.Replace("\r\n", "\n");
        var result = new Extractor().Extract(
            ExtractInput.FromBytes(Encoding.Latin1.GetBytes(pdf), "application/pdf"),
            new ExtractionConfig { OutputFormat = OutputFormat.Markdown });
        return Assert.Single(result.Results).Content;
    }

    [Fact]
    public void TextTaggedAsAHeadingIsOneWhateverItsSize()
    {
        string markdown = Markdown(Report, "/Marked true");
        Assert.Contains("# Opening remarks\n", markdown);
        Assert.Contains("## A smaller matter\n", markdown);
        Assert.DoesNotContain("# The first", markdown);
    }

    [Theory]
    [InlineData("/Marked true /Suspects true")]
    [InlineData("/Marked false")]
    public void AnUnreliableTreeDeclaresNoHeadings(string markInfo) =>
        Assert.DoesNotContain("#", Markdown(Report, markInfo));

    private static SegmentData Seg(string text, float size, byte? role = null, bool bold = false) =>
        new() { Text = text, FontSize = size, AssignedRole = role, IsBold = bold };

    [Fact]
    public void ABoldTitleTaggedAsNoHeadingRanksAboveTheHeadings()
    {
        List<List<SegmentData>> pages =
        [
            [Seg("The title", 20, bold: true), Seg("Part one", 14, 1), Seg("body", 11), Seg("Part two", 14, 1), Seg("body", 11)],
        ];
        Assert.Equal([(20f, (byte?)1), (14f, (byte?)2), (11f, null)], PdfTaggedHeadings.HeadingMap(pages));
        Assert.Equal((byte)2, pages[0][1].AssignedRole);
    }

    [Fact]
    public void ADocumentOfAFewBlocksHasNoTaggedHeadings()
    {
        List<List<SegmentData>> pages = [[Seg("One", 14, 1), Seg("line", 14, 1), Seg("text", 11), Seg("Two", 14, 1)]];
        Assert.Empty(PdfTaggedHeadings.HeadingMap(pages));
        Assert.All(pages[0], segment => Assert.Null(segment.AssignedRole));
    }
}
