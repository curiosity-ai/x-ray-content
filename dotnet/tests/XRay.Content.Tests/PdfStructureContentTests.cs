using XRay.Content.Internal.Pdf;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>Text of a PDF page that the structure pipeline must neither rewrite nor drop.</summary>
public sealed class PdfStructureContentTests
{
    private static SegmentData Seg(string text, float x, float y, float size = 12f, float rotation = 0f, float? width = null) =>
        new()
        {
            Text = text,
            X = x,
            Y = y,
            Width = width ?? text.Length * 5f,
            Height = size,
            FontSize = size,
            BaselineY = y,
            RotationDegrees = rotation,
        };

    private static List<string> Texts(params SegmentData[] page) =>
        PdfStructure.Build(new List<List<SegmentData>> { page.ToList() })!.Elements.Select(e => e.Text).ToList();

    private static string Text(params SegmentData[] page) => string.Join("\n", Texts(page));

    [Theory]
    [InlineData("The ratio a:b is fixed for every aMb pair")]
    [InlineData("The office staff only works on Monday")]
    public void LettersAroundAColonOrACapitalAreKept(string text) => Assert.Contains(text, Text(Seg(text, 72, 700)));

    [Fact]
    public void ARepeatedParagraphInAnotherPlaceIsKept()
    {
        const string refrain = "Repeat the measurement as described above.";
        string text = Text(
            Seg(refrain, 72, 700), Seg("A different paragraph stands between the two.", 72, 640), Seg(refrain, 72, 580));
        Assert.Equal(3, text.Split("Repeat the measurement").Length);
    }

    [Fact]
    public void AParagraphNamingAnArxivPaperIsKept()
    {
        string text = Text(
            Seg("We follow the method of Smith, arXiv:2301.12345, in this section.", 72, 700),
            Seg("The results are compared with the earlier ones below.", 72, 640));
        Assert.Contains("Smith, arXiv:2301.12345, in this section", text);
    }

    [Fact]
    public void MultiplicationDotsDoNotSplitAParagraphIntoItems()
    {
        var texts = Texts(Seg("The torque is F \u00B7 d and the power is F \u00B7 v for all cases.", 72, 700));
        Assert.Contains(texts, t => t.Contains("F \u00B7 d and the power is F \u00B7 v", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("а) в трета алинея датата се заменя", "а)")]
    [InlineData("Ú. v. EÚ sa mení takto", "Ú.")]
    public void AListLabelInAnyScriptIsWrittenOnce(string text, string label)
    {
        var item = PdfStructure.Build(new List<List<SegmentData>> { new() { Seg(text, 72, 700) } })!.Elements
            .Single(e => e.Kind.Tag == ElementKindTag.ListItem);
        Assert.Equal(text, item.TextWithSourceLabel);
        Assert.Equal(text[(label.Length + 1)..], item.Text);
    }

    [Fact]
    public void KoreanWordsKeepTheirSpaceAcrossALineBreak()
    {
        string text = Text(Seg("이 문서는 한국어 문장을", 72, 700, width: 400), Seg("포함하고 있습니다 그리고", 72, 686, width: 400));
        Assert.Contains("문장을 포함하고", text);
    }

    [Fact]
    public void ChineseLinesJoinWithoutASpace()
    {
        string text = Text(Seg("这是一个用来测试的中文", 72, 700, width: 400), Seg("段落包含两行文字", 72, 686, width: 400));
        Assert.Contains("中文段落", text);
    }

    [Theory]
    [InlineData("\u27A2 First point of the list")]
    [InlineData("\u2022 First point of the list")]
    public void AnArrowOrADotOpensAListItem(string text)
    {
        var doc = PdfStructure.Build(new List<List<SegmentData>> { new() { Seg(text, 72, 700) } })!;
        Assert.Contains(doc.Elements, e => e.Kind.Discriminant().StartsWith("list_item", StringComparison.Ordinal));
    }

    [Fact]
    public void AGermanDateDoesNotOpenAnOrderedList() =>
        Assert.Contains("14. März: Sitzung", Text(Seg("14. März: Sitzung des Ausschusses in Berlin", 72, 700)));

    private static OxTextSpan Span(string text, float x, float y, OxArtifactType? artifact = null, float size = 10f) =>
        new() { Text = text, Bbox = new OxRect(x, y, text.Length * 5f, size), FontSize = size, ArtifactType = artifact };

    private static string PageText(params OxTextSpan[] spans) =>
        string.Join("|", PdfOxideSegments.FromPage(spans, 612, 792).Select(s => s.Text));

    /// <summary>A pagination tag without a subtype is a running line only in a margin band.</summary>
    [Fact]
    public void AnUntypedPaginationTagIsReadByItsPosition()
    {
        string text = PageText(
            Span("Running head", 72, 760, OxArtifactType.UntypedPagination),
            Span("Body text under the tag", 72, 400, OxArtifactType.UntypedPagination),
            Span("Page 3", 300, 30, OxArtifactType.UntypedPagination),
            Span("Tagged header in the body", 72, 380, OxArtifactType.Pagination));
        Assert.Equal("Body text under the tag", text);
    }

    [Fact]
    public void ATableReachingIntoTheMarginKeepsItsLines()
    {
        var spans = new List<OxTextSpan>();
        for (int row = 0; row < 5; row++)
            for (int col = 0; col < 3; col++)
                spans.Add(Span($"r{row}c{col}", 72 + col * 100, 120 - row * 14,
                    120 - row * 14 < 79 ? OxArtifactType.UntypedPagination : null));
        string text = PageText(spans.ToArray());
        Assert.Contains("r4c2", text);
        Assert.Contains("r3c0", text);
    }

    [Fact]
    public void ADiagonalWatermarkOverTextIsDropped()
    {
        var watermark = Seg("DRAFT COPY", 100, 200, size: 60, rotation: 45);
        var label = Seg("slanted", 300, 200, size: 12, rotation: 45);
        var body = Seg("The body of the page outweighs the watermark.", 72, 700);
        Assert.Equal(new[] { label, body }, PdfOxideSegments.WithoutObliqueWatermarks(new() { watermark, label, body }));

        var turned = Seg("A page that is itself set on the diagonal, at length", 72, 300, size: 20, rotation: 45);
        var folio = Seg("12", 300, 30);
        Assert.Equal(2, PdfOxideSegments.WithoutObliqueWatermarks(new() { turned, folio }).Count);
    }
}
