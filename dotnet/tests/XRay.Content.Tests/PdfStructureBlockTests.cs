using XRay.Content.Internal.Pdf;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>Code listings, bibliographies and chart legends in the PDF structure pipeline.</summary>
public sealed class PdfStructureBlockTests
{
    private const float Advance = 6f;

    private static SegmentData Seg(string text, float x, float y, bool mono = false, float size = 10f) => new()
    {
        Text = text, X = x, Y = y, BaselineY = y, Width = text.Length * Advance, Height = 10, FontSize = size, IsMonospace = mono,
    };

    /// <summary>A line number set right-aligned at x = 80, a shade off the code's baseline.</summary>
    private static SegmentData Number(int value, float y, float size = 10f) => Seg($"{value}", 80 - $"{value}".Length * Advance, y + 1, size: size);

    private static SegmentData Code(string text, int column, float y) => Seg(text, 90 + column * Advance, y, mono: true);

    private static List<string> Listings(IEnumerable<SegmentData> segments) =>
        PdfNumberedListing.Split(segments.ToList()).Where(c => c.Listing is not null).Select(c => c.Listing!.Text).ToList();

    private static List<SegmentData> Rows(string[] code, float pitch = 12f, float numberSize = 10f) =>
        code.SelectMany((text, i) => text.Length == 0
            ? new[] { Number(i + 1, 700 - i * pitch, numberSize) }
            : new[] { Number(i + 1, 700 - i * pitch, numberSize), Code(text, 0, 700 - i * pitch) }).ToList();

    [Fact]
    public void ANumberedListingKeepsItsLinesIndentationAndWrappedLines()
    {
        Assert.Equal(["1 defmodule GitHub do\n2\n3   # pass options to the\n      parameter\n4 end"], Listings(
        [
            Seg("Here is an example:", 60, 730), Number(1, 700), Code("defmodule GitHub", 0, 700), Code("do", 17, 700), Number(2, 688),
            Number(3, 676), Code("# pass options to the", 2, 676), Code("parameter", 4, 664), Number(4, 652), Code("end", 0, 652),
            Seg("The prose resumes.", 60, 620),
        ]));
        Assert.Equal(["1 config :app, port:\n      8080\n2 end"], Listings(
            [Number(1, 700), Code("config :app, port:", 0, 700), Code("8080", 4, 688), Number(2, 676), Code("end", 0, 676)]));
    }

    [Fact]
    public void ANumberedRowWithoutCodeStaysInADoubleSpacedListing() =>
        Assert.Equal(["1 def run do\n2 def run do\n3\n4 def run do"], Listings(Rows(["def run do", "def run do", "", "def run do"], 24f, 6f)));

    [Fact]
    public void ExcerptsApartOnThePageAreTwoListings() =>
        Assert.Equal(2, Listings(new[] { (1, 700f), (2, 688f), (3, 676f), (4, 500f), (5, 488f), (6, 476f) }
            .SelectMany(r => new[] { Number(r.Item1, r.Item2), Code("def run do", 0, r.Item2) })).Count);

    [Fact]
    public void NumberedTextThatIsNoCodeIsNoListing()
    {
        Assert.Empty(Listings(Rows(["All rights reserved.", "No entry allowed.", "Please try again."])));
        Assert.Empty(Listings(Rows(["Introduction"])));
        Assert.Empty(Listings(Rows(["", "", "", ""])));
        Assert.Empty(Listings(Rows(
        [
            "for the purpose of enabling a provider to originate or terminate",
            "telecommunication services within the local exchange. Except for",
            "access service to a person who is not a provider.",
        ])));
    }

    [Fact]
    public void ANarrowGlyphDoesNotPadALineWithoutBound()
    {
        var squeezed = Code("def abc", 0, 700);
        squeezed.Width = 4e-6f;
        Assert.InRange(Assert.Single(Listings([Number(1, 700), squeezed, Code("=", 2, 700)])).Length, 1, 530);
    }

    [Fact]
    public void ALongNumberedColumnThatIsNoCodeIsReadInBoundedTime()
    {
        var page = Enumerable.Range(0, 60_000).SelectMany(i => new[] { Number(i, -i * 12f), Code("word", 0, -i * 12f) }).ToList();
        foreach (var segment in page) if (!segment.IsMonospace) segment.X = 80 - segment.Width;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Empty(Listings(page));
        Assert.InRange(clock.ElapsedMilliseconds, 0, 10_000);
    }

    private static List<InternalElement> Elements(IEnumerable<SegmentData> page) =>
        PdfStructure.Build(new List<List<SegmentData>> { page.ToList() })!.Elements.Where(e => e.Text.Length > 0).ToList();

    [Fact]
    public void AListingIsOneCodeElement()
    {
        var code = Assert.Single(Elements(Rows(["def run do", "#default :ok", "end"])));
        Assert.Equal(ElementKindTag.Code, code.Kind.Tag);
        Assert.Equal("1 def run do\n2 #default :ok\n3 end", code.Text);
    }

    [Fact]
    public void ACodeWordStaysInItsSentence()
    {
        var text = string.Join(" ", Elements(
        [
            Seg("additions to", 90, 700), Seg("cat;", 162.5f, 700, true), Seg("name like", 90, 688), Seg("linenumber", 144.5f, 688, true),
            Seg("the diff", 205, 688),
        ]).Select(e => e.Text));
        Assert.Equal("additions to cat; name like linenumber the diff", text);
        Assert.Contains("4 git clone", Assert.Single(Elements([Seg("4", 90, 700), Seg("git clone https://example.org/tool", 96, 700, true)])).Text);
    }

    private static PdfParagraph Paragraph(string text, byte? level = null) => new()
    {
        Lines = [new PdfLine { Segments = [Seg(text, 72, 700)], BaselineY = 700 }], HeadingLevel = level, WordCount = text.Split(' ').Length,
    };

    private static List<(bool Item, string Text)> Marked(params PdfParagraph[] page)
    {
        var pages = new List<List<PdfParagraph>> { page.ToList() };
        PdfStructure.MarkAuthorYearBibliographyEntries(pages);
        return pages[0].ConvertAll(p => (p.IsListItem, PdfStructure.ParagraphPlainText(p)));
    }

    [Fact]
    public void AuthorYearEntriesAreListItems() => Assert.Equal(
        [
            (false, "We thank the referees, Smith, J., for comments in 2021."), (false, "7 References"),
            (true, "Alaei, Saeed, Hu Fu, and Azarakhsh Malekian (2019): “Efficient computation of auctions,” and its appendix."),
            (true, "Avramov, D., Cheng, S., 2022. Sustainable investing."), (true, "[Behrmann et al., 2022] Nadine Behrmann. Unified supervision."),
            (false, "Appendix A"), (false, "Proof, Lemma 1 holds for every n in 2020 cases."),
        ],
        Marked(
            Paragraph("We thank the referees, Smith, J., for comments in 2021."), Paragraph("7 References", 2),
            Paragraph("Alaei, Saeed, Hu Fu, and Azarakhsh Malekian (2019):"), Paragraph("“Efficient computation of auctions,”"),
            Paragraph("and its appendix."), Paragraph("Avramov, D., Cheng, S., 2022. Sustainable investing."),
            Paragraph("[Behrmann et al., 2022] Nadine Behrmann. Unified supervision."), Paragraph("Appendix A", 2),
            Paragraph("Proof, Lemma 1 holds for every n in 2020 cases.")));

    [Fact]
    public void AnEntryTakesOneCapitalisedContinuation()
    {
        var marked = Marked(
            Paragraph("References", 1), Paragraph("Avramov, D., 2021. One."), Paragraph("Avramov, D., 2022. Two."), Paragraph("Avramov, D., 2023. Three."),
            Paragraph("Entries with an asterisk are included."), Paragraph("Further reading is on the website."));
        Assert.Equal((true, "Avramov, D., 2023. Three. Entries with an asterisk are included."), marked[3]);
        Assert.Equal((false, "Further reading is on the website."), marked[4]);
    }

    [Fact]
    public void TwoEntriesAreNoBibliography() =>
        Assert.DoesNotContain(Marked(Paragraph("References", 1), Paragraph("Avramov, D., 2021. One."), Paragraph("Avramov, D., 2022. Two.")), p => p.Item);

    [Theory]
    [InlineData("VII. REFERENCES", true)]
    [InlineData("Bibliography:", true)]
    [InlineData("Cross References to Rules", false)]
    public void BibliographyTitles(string title, bool expected) => Assert.Equal(expected, PdfStructure.IsBibliographyTitle(title));

    private static PdfParagraph Legend(bool item, params SegmentData[] rows) => new()
    {
        IsListItem = item, Lines = rows.Select(r => new PdfLine { Segments = [r], BaselineY = r.BaselineY }).ToList(),
    };

    [Theory]
    [InlineData("* 3, North coast", 1)]
    [InlineData("* 7, North coast", 0)] // the row above does not count up to the label
    public void ARaisedLetterJoinsItsLegendRow(string above, int joined)
    {
        var marker = Seg("A", 72, 663.5f, size: 6f);
        marker.Width = 4;
        var page = new List<PdfParagraph>
        {
            Legend(true, Seg("* 2, Harbour", 72, 684), Seg(above, 72, 672)), Legend(false, marker), Legend(false, Seg(" 4, Old town and hills", 76, 660)),
            Legend(true, Seg("* 4a, Station", 72, 648), Seg("* 5, Airport", 72, 636)),
        };
        PdfChartLegend.ReattachMarkers(page);
        Assert.Equal(4 - joined, page.Count);
        if (joined == 1) Assert.Equal("A  4, Old town and hills", PdfStructure.ParagraphPlainText(page[1]));
    }
}
