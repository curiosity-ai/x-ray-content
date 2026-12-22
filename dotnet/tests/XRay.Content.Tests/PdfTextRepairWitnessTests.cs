using XRay.Content.Internal.Pdf;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>
/// The document-scoped witness evidence the PDF text repairs use to tell a genuine word or hyphen
/// apart from an extraction artefact that reads identically at the string layer. Ports upstream's
/// <c>fix(pdf): keep lexical hyphens attested elsewhere in the document</c> (#1543) and
/// <c>fix(pdf,docx): stop welding words …</c> (#1591).
/// </summary>
public sealed class PdfTextRepairWitnessTests
{
    private static PdfTextRepairWitnesses From(params string[] segmentTexts)
    {
        var page = new List<SegmentData>();
        foreach (var text in segmentTexts) page.Add(new SegmentData { Text = text });
        return PdfTextRepairWitnesses.Collect(new List<List<SegmentData>> { page });
    }

    /// <summary>The repair with every space of the text inferred by the extractor.</summary>
    private static string Repair(string text, PdfTextRepairWitnesses witnesses)
    {
        var spaces = new List<int>();
        for (int i = 0; i < text.Length; i++) if (text[i] == ' ') spaces.Add(i);
        return PdfTextRepair.RepairLigatureSpaces(text, witnesses, spaces);
    }

    // ── ligature-space repair (#1591) ─────────────────────────────────────────

    /// <summary>With no evidence either way, an inferred gap reads as a decomposed ligature and closes.</summary>
    [Fact]
    public void AnUnwitnessedWordBoundaryStillWelds()
    {
        Assert.Equal(
            "first efficiently significant flange",
            Repair(
                "f irst eff iciently signif icant f lange", PdfTextRepairWitnesses.Empty));

        Assert.Equal(
            "relieffor the victims",
            Repair("relief for the victims", PdfTextRepairWitnesses.Empty));
    }

    /// <summary>Between <c>of</c>/<c>if</c> and an <c>i</c>- or <c>l</c>-word an inferred space is a word
    /// boundary in English only: whose function words the text uses decides which it is.</summary>
    [Theory]
    [InlineData("la of icina del of icial", "la oficina del oficial")]
    [InlineData("uma of icina das of iciais", "uma oficina das oficiais")]
    [InlineData("il of idio della valle", "il ofidio della valle")]
    [InlineData("to jest of icjalny dokument", "to jest oficjalny dokument")]
    [InlineData("el of icial firma el acta", "el oficial firma el acta")]
    [InlineData("the of inbound call", "the of inbound call")]
    [InlineData("60% of inbound PDFs if late", "60% of inbound PDFs if late")]
    [InlineData("of lines", "of lines")]
    [InlineData("Los Angeles of inbound", "Los Angeles of inbound")]
    public void OfBeforeAnIWordWeldsInTextThatIsNotEnglish(string split, string expected) =>
        Assert.Equal(expected, Repair(split, PdfTextRepairWitnesses.Empty));

    /// <summary>A space the document encoded is a word boundary whatever the witnesses say.</summary>
    [Fact]
    public void AnEncodedSpaceIsNeverWelded()
    {
        Assert.Equal(
            "relief for the victims",
            PdfTextRepair.RepairLigatureSpaces("relief for the victims", PdfTextRepairWitnesses.Empty, null));

        // Only the second gap was inferred.
        Assert.Equal(
            "relief for first",
            PdfTextRepair.RepairLigatureSpaces("relief for f irst", PdfTextRepairWitnesses.Empty, new[] { 12 }));
    }

    [Theory]
    [InlineData("60% of inbound", "", "60% of inbound")]
    [InlineData("if local", "", "if local")]
    [InlineData("of ice", "the ofice door", "ofice")]
    public void OfAndIfKeepTheirSpaceUnlessTheJoinedWordIsWritten(string text, string elsewhere, string expected) =>
        Assert.Equal(expected, Repair(text, From(elsewhere)));

    /// <summary>Every monospace glyph has the same advance, so a gap there is a real space; and an
    /// offset recorded for a text that was edited since says nothing about the new one.</summary>
    [Fact]
    public void MonospaceTextAndEditedTextKeepTheirSpaces()
    {
        SegmentData Segment(bool monospace) => new()
        {
            Text = "shelf indices",
            IsMonospace = monospace,
            InferredSpaces = ("shelf indices", new List<int> { 5 }),
        };

        Assert.Equal("shelf indices", PdfTextRepair.RepairSegment(Segment(true), PdfTextRepairWitnesses.Empty));

        var edited = Segment(false);
        edited.Text = "shelf " + "indices!";
        Assert.Equal("shelf indices!", PdfTextRepair.RepairSegment(edited, PdfTextRepairWitnesses.Empty));

        var shifted = new SegmentData { Text = "\u0001shelf indices" };
        shifted.InferredSpaces = (shifted.Text, new List<int> { 6 });
        Assert.Equal("shelfindices", PdfTextRepair.RepairSegment(shifted, PdfTextRepairWitnesses.Empty));
    }

    /// <summary>
    /// When either fragment is attested elsewhere in the document, the space is a real word
    /// boundary and survives. The static 33-word English list this replaces only ever checked the
    /// left fragment, so "relief for" and "itself infringes" both welded.
    /// </summary>
    [Theory]
    [InlineData("relief for the victims", "the relief was granted")]
    [InlineData("itself infringes the patent", "the claim itself stands")]
    // The issue's Dutch reproducer: "bedrijf is" and "bedrijf komen" have identical gap
    // geometry, glyph height and font — only the witness tells them apart.
    [InlineData("bedrijf is gesloten", "het bedrijf komen")]
    public void AWitnessedFragmentKeepsItsWordBoundary(string text, string elsewhereInTheDocument)
    {
        var witnesses = From(elsewhereInTheDocument);

        Assert.Equal(text, Repair(text, witnesses));
    }

    /// <summary>A witness on the right fragment is equally sufficient.</summary>
    [Fact]
    public void AWitnessOnTheRightFragmentIsEnough()
    {
        var witnesses = From("follow these instructions carefully");

        Assert.Equal("of instructions", Repair("of instructions", witnesses));
    }

    /// <summary>
    /// A fragment must not witness itself: the tokens on either side of a candidate pattern are
    /// skipped when collecting, or every candidate would witness itself from its own occurrence
    /// and the repair would never fire.
    /// </summary>
    [Fact]
    public void ACandidatesOwnFragmentsAreNotEvidenceForIt()
    {
        var witnesses = From("f irst");

        Assert.DoesNotContain("irst", witnesses.Words);
        Assert.Equal("first", Repair("f irst", witnesses));
    }

    /// <summary>A single letter is too common to be evidence — the bare <c>f</c> of "f irst"
    /// would otherwise witness itself.</summary>
    [Fact]
    public void ASingleLetterIsNotAWitness()
    {
        var witnesses = From("f g h");

        Assert.False(witnesses.IsWitnessedWord("f"));
        Assert.Equal("first", Repair("f irst", witnesses));
    }

    // ── hyphen witnesses (#1543) ──────────────────────────────────────────────

    /// <summary>
    /// A hyphen appearing mid-run witnesses a genuine authored compound, because a line-wrap
    /// hyphen is by construction the <em>last</em> character of its segment.
    /// </summary>
    [Fact]
    public void AMidRunHyphenWitnessesACompound()
    {
        var witnesses = From("the price-determining factors apply");

        Assert.Contains(("price", "determining"), witnesses.Hyphens);
    }

    /// <summary>A trailing hyphen is the artefact under judgment, so it cannot witness itself.</summary>
    [Fact]
    public void ATrailingHyphenIsNotAWitness()
    {
        var witnesses = From("the soft-");

        Assert.DoesNotContain(("the", "soft"), witnesses.Hyphens);
        Assert.Empty(witnesses.Hyphens);
    }

    /// <summary>Single letters on either side are initials or bullet dashes, not compounds.</summary>
    [Fact]
    public void ASingleLetterSideDoesNotMintAWitness()
    {
        var witnesses = From("J-P Sartre and the x-axis label");

        Assert.DoesNotContain(("j", "p"), witnesses.Hyphens);
        Assert.DoesNotContain(("x", "axis"), witnesses.Hyphens);
    }

    /// <summary>Witnesses are gathered across the whole document: evidence on one page is what
    /// settles a break on another.</summary>
    [Fact]
    public void WitnessesSpanEveryPage()
    {
        var witnesses = PdfTextRepairWitnesses.Collect(new List<List<SegmentData>>
        {
            new() { new SegmentData { Text = "opening page" } },
            new() { new SegmentData { Text = "the price-determining factors" } },
        });

        Assert.Contains(("price", "determining"), witnesses.Hyphens);
        Assert.Contains("opening", witnesses.Words);
    }
}
