using XRay.Content.Internal.Pdf;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>Where the PDF structure pipeline ends a paragraph, and what it reads as a heading or
/// a running head.</summary>
public sealed class PdfStructureParagraphTests
{
    private const string Prose = "The committee reviewed the measurements and agreed on the schedule";

    private static SegmentData Seg(
        string text, float x, float y, float size = 10f, float? width = null, bool bold = false, bool italic = false) => new()
    {
        Text = text, X = x, Y = y, BaselineY = y, Width = width ?? text.Length * size * 0.5f, Height = size,
        FontSize = size, IsBold = bold, IsItalic = italic,
    };

    private static List<InternalElement> Elements(params SegmentData[] page) =>
        PdfStructure.Build(new List<List<SegmentData>> { page.ToList() })!.Elements.Where(e => e.Text.Length > 0).ToList();

    private static byte? Level(InternalElement element) => element.Kind.Tag switch
    {
        ElementKindTag.Heading => element.Kind.Level,
        ElementKindTag.Title => 1,
        _ => null,
    };

    /// <summary>Wrapped lines of one paragraph, 12 points apart, down from <paramref name="top"/>.</summary>
    private static IEnumerable<SegmentData> Block(float top, int lines, string text = Prose, float x = 72) =>
        Enumerable.Range(0, lines).Select(i => Seg((i == 0 ? text : text.ToLowerInvariant()) + (i == lines - 1 ? "." : ""), x, top - 12 * i, width: 400));

    [Fact]
    public void SpaceThatRecursBetweenParagraphsEndsThem()
    {
        // 18 points between paragraphs over 12 points of leading: less than a line and a half.
        var page = Block(700, 3).Concat(Block(658, 3)).Concat(Block(616, 3)).ToArray();
        Assert.Equal(3, Elements(page).Count);
    }

    [Fact]
    public void ALargerFolioTakesNoHeadingLevel()
    {
        // The folio's size falls in the cluster of the title's, so the title is level 1, not 2.
        var page = new List<SegmentData> { Seg("207", 500, 760, 22), Seg("Annual Review", 72, 760, 20), Seg("Scope of Work", 72, 720, 16) };
        page.AddRange(Block(690, 10));
        page.AddRange(new[] { Seg("Measured in the spring of last year.", 72, 540, 9), Seg("a", 72, 510, 6) });
        Assert.Equal(new byte?[] { 1, 2 }, Elements(page.ToArray())
            .Where(e => e.Text is "Annual Review" or "Scope of Work").Select(Level));
    }

    [Fact]
    public void AScriptStaysInItsParagraph()
    {
        var elements = Elements(
            Seg("The area is 25 m", 72, 700, width: 80), Seg("2", 152, 703.5f, 6f, 3f), Seg("in every room of it.", 158, 700),
            Seg("and the volume is not given for any of them", 72, 688));
        Assert.Contains("in every room", Assert.Single(elements).Text);
    }

    [Fact]
    public void ABulletDeliveredAfterItsTextOpensTheItem()
    {
        var elements = Elements(
            Seg("First point of the agenda", 90, 700), Seg("\u2022", 72, 700, width: 4),
            Seg("Second point of the agenda", 90, 676), Seg("\u2022", 72, 676, width: 4));
        Assert.Equal(new[] { "First point of the agenda", "Second point of the agenda" },
            elements.Where(e => e.Kind.Tag == ElementKindTag.ListItem).Select(e => e.Text));
    }

    [Theory]
    [InlineData("Artikel 12 Betaling", true)]
    [InlineData("Appendix A Tables", true)]
    [InlineData("Artikel 12 van de wet is van toepassing", false)]
    [InlineData("3.2 Results", true)]
    [InlineData("2.5 = x + y", false)]
    [InlineData("I = V / R", false)]
    public void AKeywordOrANumberMakesASectionHeading(string text, bool expected) =>
        Assert.Equal(expected, PdfStructure.IsNumberedSectionHeading(text));

    [Theory]
    [InlineData("2 Methods", 1)]
    [InlineData("3.1.2 Data", 3)]
    [InlineData("A.2 Proof", 2)]
    [InlineData("2026 Budget", null)]
    [InlineData("3.14", null)]
    public void ASectionNumberHasADepth(string text, int? depth) => Assert.Equal(depth, PdfStructure.SectionNumberDepth(text));

    [Fact]
    public void NumberedHeadingsAreLevelledByTheirNumber()
    {
        var page = new List<SegmentData>();
        float y = 760;
        foreach (string title in new[] { "1 Scope", "1.1 Purpose of this", "2 Terms", "3 Methods", "3.1 Data and sources" })
        {
            page.Add(Seg(title, 72, y, 14f, bold: true));
            page.AddRange(Block(y - 30, 4));
            y -= 110;
        }
        var headings = Elements(page.ToArray()).Where(e => Level(e) is not null).ToDictionary(e => e.Text, Level);
        Assert.Equal((byte)2, headings["1 Scope"]);
        Assert.Equal((byte)3, headings["1.1 Purpose of this"]);
        Assert.Equal((byte)2, headings["3 Methods"]);
    }

    [Fact]
    public void ACaptionOrAFolioInAHeadingFontIsNoHeading()
    {
        var page = new[] { Seg("TABLE 1", 72, 740, 14f, bold: true), Seg("12345", 300, 700, 14f, bold: true) }
            .Concat(Block(650, 6)).Concat(Block(550, 6)).ToArray();
        Assert.DoesNotContain(Elements(page), e => Level(e) is not null);
    }

    [Fact]
    public void AWrappedBoldTitleInBodySizeIsOneHeading()
    {
        var page = new List<SegmentData>();
        float y = 760;
        for (int i = 0; i < 3; i++)
        {
            string section = "ABC"[i].ToString();
            page.Add(Seg($"Background of the proposal and of case {section}", 72, y, bold: true, width: 390));
            page.Add(Seg("with its later changes", 72, y - 12, bold: true));
            page.AddRange(Block(y - 40, 4));
            y -= 130;
        }
        var headings = Elements(page.ToArray()).Where(e => Level(e) is not null).Select(e => e.Text).ToList();
        Assert.Equal(3, headings.Count);
        Assert.Equal("Background of the proposal and of case A with its later changes", headings[0]);
    }

    [Fact]
    public void ANumberedRunningHeadIsRemovedFromEveryPage()
    {
        var pages = Enumerable.Range(1, 5).Select(i => Block(600, 5, $"{Prose} on day {"abcde"[i - 1]}")
            .Prepend(Seg($"Annual Report of the Agency {i * 7}", 72, 770, 8f)).ToList()).ToList();
        string text = string.Join("\n", PdfStructure.Build(pages)!.Elements.Select(e => e.Text));
        Assert.DoesNotContain("Annual Report", text);
        Assert.Contains("on day e", text);
    }

    [Fact]
    public void ALineRepeatedInTheBodyOfThePagesIsKept()
    {
        var pages = Enumerable.Range(1, 6).Select(i => Block(600, 5, $"{Prose} on day {"abcdef"[i - 1]}")
            .Append(Seg("Signature of the applicant:", 72, 400)).ToList()).ToList();
        Assert.Equal(6, PdfStructure.Build(pages)!.Elements.Count(e => e.Text.Contains("Signature of the applicant")));
    }
}
