using System.Text;
using XRay.Content.Core;
using XRay.Content.Internal.Pdf;
using XRay.Content.Internal.PdfOxide.Fonts;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>What a character code of a PDF font reads as, and how wide it is.</summary>
public class PdfTextFontTests
{
    private static readonly string Widths = "/FirstChar 0/LastChar 255/Widths[" +
        string.Join(' ', Enumerable.Repeat("500", 256)) + "]";

    /// <summary>The plain text of a page set in a font of the test's own; object 6 on are its parts.</summary>
    private static string Text(string font, string show, params object[] parts)
    {
        var pdf = new SyntheticPdf();
        pdf.Add("<</Type/Catalog/Pages 2 0 R>>");
        pdf.Add("<</Type/Pages/Kids[3 0 R]/Count 1>>");
        pdf.Add("<</Type/Page/Parent 2 0 R/MediaBox[0 0 612 792]/Resources<</Font<</F1 4 0 R>>>>/Contents 5 0 R>>");
        pdf.Add(font);
        pdf.AddStream("", $"BT /F1 12 Tf 72 700 Td {show} Tj ET");
        foreach (object part in parts)
        {
            if (part is byte[] data) pdf.AddStream("", data);
            else if (part is (string entries, string text)) pdf.AddStream(entries, text);
            else pdf.Add((string)part);
        }
        var result = new Extractor().Extract(ExtractInput.FromBytes(pdf.Build(), "application/pdf"), new ExtractionConfig());
        return result.Results.Single().Content.Trim();
    }

    private static OxFontInfo Font(string dict)
    {
        var pdf = new SyntheticPdf();
        pdf.Add("<</Type/Catalog/Pages 2 0 R>>");
        pdf.Add("<</Type/Pages/Kids[]/Count 0>>");
        pdf.Add(dict);
        PdfDocument doc = PdfDocument.Open(pdf.Build());
        return OxFontInfo.FromDict(doc.Resolve(new PdfRef(3, 0)), doc)!;
    }

    [Theory]
    [InlineData("f_i", "fi")]
    [InlineData("f_f_i.alt", "ffi")]
    [InlineData("T_h", "Th")]
    [InlineData("uni00660069", "fi")]
    [InlineData("f_nosuchglyph", "f")]
    [InlineData("A", null)]
    [InlineData("uni0041", null)]
    public void AGlyphNameOfSeveralComponentsReadsAsTheirLetters(string name, string? expected) =>
        Assert.Equal(expected, OxGlyphNames.GlyphNameComponentsToString(name));

    [Fact]
    public void LigatureNamesInDifferencesReadAsTheirLetters() =>
        Assert.Equal("office Things", Text(
            "<</Type/Font/Subtype/Type1/BaseFont/ABCDEF+Body" + Widths
            + "/Encoding<</BaseEncoding/WinAnsiEncoding/Differences[1/f_f_i 2/T_h]>>>>",
            "<6F016365200269 6E6773>"));

    [Fact]
    public void ADifferenceNamingSeveralLettersReplacesTheBaseEncoding() =>
        Assert.Equal("fit", Text(
            "<</Type/Font/Subtype/Type1/BaseFont/ABCDEF+Body" + Widths
            + "/Encoding<</BaseEncoding/WinAnsiEncoding/Differences[65/f_i]>>>>",
            "(At)"));

    [Fact]
    public void AnEmbeddedCMapGivesTheWidthsOfItsCids()
    {
        const string cmap = "begincmap\n1 begincodespacerange\n<00> <FF>\nendcodespacerange\n"
            + "1 begincidrange\n<41> <42> 7\nendcidrange\nendcmap";
        OxCidCMap map = OxCidCMap.Parse(Encoding.ASCII.GetBytes(cmap))!;
        Assert.Equal((ushort)7, map.Lookup(0x41));
        Assert.Equal((ushort)8, map.Lookup(0x42));
        Assert.Null(map.Lookup(0x43));
        Assert.Equal([1], map.CodespaceWidths.ToArray());
    }

    [Fact]
    public void ACodeSpaceOfMixedWidthsIsCutByItsRanges()
    {
        const string cmap = "2 begincodespacerange\n<00> <80>\n<8140> <FEFE>\nendcodespacerange\n"
            + "1 begincidchar\n<8141> 5\nendcidchar";
        OxCidCMap map = OxCidCMap.Parse(Encoding.ASCII.GetBytes(cmap))!;
        Assert.Equal(1, map.CodeLength([0x41, 0x81, 0x41], 0));
        Assert.Equal(2, map.CodeLength([0x41, 0x81, 0x41], 1));
        Assert.Equal(1, map.CodeLength([0x81], 0));
    }

    [Theory]
    [InlineData("UniGB-UCS2-H", true, false)]
    [InlineData("UniJIS-UTF16-V", true, false)]
    [InlineData("UniKS-UTF8-H", false, true)]
    [InlineData("Identity-H", false, false)]
    [InlineData("GBK-EUC-H", false, false)]
    public void ThePredefinedUnicodeCMapsAreKnownByName(string name, bool twoByte, bool utf8)
    {
        Assert.Equal(twoByte, OxUnicodeKeyedCMaps.IsTwoByte(name));
        Assert.Equal(utf8, OxUnicodeKeyedCMaps.IsUtf8(name));
    }

    [Fact]
    public void AType3GlyphThatOnlySetsItsWidthIsASpace() =>
        Assert.Equal("A A", Text(
            "<</Type/Font/Subtype/Type3/FontBBox[0 0 1000 1000]/FontMatrix[0.001 0 0 0.001 0 0]" + Widths
            + "/Encoding<</Differences[1/A 2/g2]>>/CharProcs<</A 6 0 R/g2 7 0 R>>>>",
            "<010201>", ("", "500 0 0 0 500 700 d1 0 0 500 700 re f"), ("", "500 0 d0")));

    /// <summary>
    /// TeX numbers the glyphs of a bitmap font by their codes. A text font's are read by them; a symbol
    /// font, whose numbers name no letters, keeps the placeholder.
    /// </summary>
    [Theory]
    [InlineData("97/a97 110/a110 115/a115 233/a233", "<73E96E61>", "s\u00E9na")]
    [InlineData("48/a48 49/a49 50/a50 46/a46", "<322E3031>", "2.01")]
    [InlineData("50/a50 102/a102 103/a103", "<326667>", "???")]
    [InlineData("97/g1 110/g2 115/g3", "<736E61>", "???")]
    public void TheNumberedGlyphsOfATexBitmapFontAreItsCodes(string differences, string shown, string expected) =>
        Assert.Equal(expected, Text(
            "<</Type/Font/Subtype/Type3/FontBBox[0 0 1000 1000]/FontMatrix[0.001 0 0 0.001 0 0]/FirstChar 46/LastChar 46/Widths[500]"
            + $"/Encoding<</Differences[{differences}]>>/CharProcs<<>>>>", shown));

    [Fact]
    public void AnAbsentWidthTakesTheDescriptorsMissingWidth()
    {
        OxFontInfo font = Font("<</Type/Font/Subtype/TrueType/BaseFont/Body/FirstChar 65/LastChar 66/Widths[400 /x]"
            + "/FontDescriptor<</Type/FontDescriptor/FontName/Body/Flags 32/MissingWidth 321>>>>");
        Assert.Equal(400f, font.GetGlyphWidth(65));
        Assert.Equal(0f, font.GetGlyphWidth(66));
        Assert.Equal(321f, font.GetGlyphWidth(97));
    }

    [Theory]
    [InlineData("Helvetica", 'z', 500f)]
    [InlineData("Helvetica", '#', 556f)]
    [InlineData("Helvetica", '[', 278f)]
    [InlineData("Helvetica-Bold", '%', 889f)]
    [InlineData("Times-Roman", '_', 500f)]
    [InlineData("Times-Bold", '|', 220f)]
    [InlineData("Courier", '~', 600f)]
    public void StandardFontsHaveTheirPublishedWidths(string font, char c, float width) =>
        Assert.Equal(width, Font($"<</Type/Font/Subtype/Type1/BaseFont/{font}/Encoding/WinAnsiEncoding>>").GetGlyphWidth(c));

    [Fact]
    public void StandardFontPunctuationIsMeasuredByItsEncoding()
    {
        OxFontInfo font = Font("<</Type/Font/Subtype/Type1/BaseFont/Helvetica/Encoding/WinAnsiEncoding>>");
        Assert.Equal(1000f, font.GetGlyphWidth(151));
        Assert.Equal(222f, font.GetGlyphWidth(146));
        Assert.Equal(350f, font.GetGlyphWidth(149));
        Assert.Equal(333f, font.GetGlyphWidth(180));
    }

    [Theory]
    [InlineData("ABCDEF+CMBX10", true)]
    [InlineData("ABCDEF+CMR10", false)]
    [InlineData("ABCDEF+CMMIB10", true)]
    [InlineData("AdvP4C4E74.B", true)]
    [InlineData("SFBX1000", true)]
    public void AFontNameTellsItsWeight(string name, bool bold)
    {
        OxFontInfo font = Font($"<</Type/Font/Subtype/Type1/BaseFont/{name}"
            + "/FontDescriptor<</Type/FontDescriptor/FontName/X/Flags 4/StemV 70>>>>");
        Assert.Equal(bold, font.IsBold());
    }

    [Fact]
    public void ARegularStyleNameOutranksAHeavyStem()
    {
        OxFontInfo font = Font("<</Type/Font/Subtype/TrueType/BaseFont/Body-Regular"
            + "/FontDescriptor<</Type/FontDescriptor/FontName/X/Flags 32/StemV 160>>>>");
        Assert.False(font.IsBold());
    }

    [Theory]
    [InlineData('\uF8EB', '⎛')]
    [InlineData('\uF8EE', '⎡')]
    [InlineData('\uF8F4', '⎪')]
    [InlineData('\uF8F6', '⎞')]
    [InlineData('\uF8FE', '⎭')]
    [InlineData('A', 'A')]
    public void SymbolBracketPiecesLeaveThePrivateUseArea(char from, char to) =>
        Assert.Equal(to, OxFontTables.SymbolBracket(from));

    private static OxCMap CMap(string body) => OxCMap.ParseToUnicodeCMap(Encoding.ASCII.GetBytes(body));

    [Fact]
    public void ABfRangeArrayMayRunOverSeveralLines()
    {
        OxCMap map = CMap("2 beginbfrange\n<01> <03> [\n<0061>\n<0062> % second\n<0063> ] <05> <05> <0065>\n<07> <07> <0067>\nendbfrange");
        Assert.Equal("abc", map.Get(1) + map.Get(2) + map.Get(3));
        Assert.Equal("e", map.Get(5));
        Assert.Equal("g", map.Get(7));
    }

    [Fact]
    public void AnInvalidBfRangeArrayEntryKeepsItsPlace()
    {
        OxCMap map = CMap("1 beginbfrange\n<01> <03> [<0061> <zz> <0063>]\nendbfrange");
        Assert.Equal("a", map.Get(1));
        Assert.Null(map.Get(2));
        Assert.Equal("c", map.Get(3));
    }

    [Fact]
    public void ACMapSectionInACommentIsNotRead()
    {
        OxCMap map = CMap("% beginbfchar\n1 beginbfchar\n<01> <0061>\n% <01> <0062>\nendbfchar\n");
        Assert.Equal("a", map.Get(1));
    }

    [Fact]
    public void PdfDocEncodingHasItsAccentsAndTheEuro()
    {
        Assert.Equal('\u20AC', OxEncodingTables.PdfDocEncodingLookup(0xA0));
        Assert.Equal('\u02D8', OxFontTables.PdfDocEncodingLookup(0x18));
        Assert.Equal('\u02DC', OxFontTables.PdfDocEncodingLookup(0x1F));
        Assert.Equal('\n', OxFontTables.PdfDocEncodingLookup(0x0A));
    }

    [Fact]
    public void AToUnicodeControlCharacterYieldsToTheGlyphName() =>
        Assert.Equal("a-b", Text(
            "<</Type/Font/Subtype/Type1/BaseFont/ABCDEF+Body" + Widths
            + "/Encoding<</Differences[1/a/hyphen/b]>>/ToUnicode 6 0 R>>",
            "<010203>",
            ("", "begincmap\n1 begincodespacerange\n<00> <FF>\nendcodespacerange\n3 beginbfchar\n<01> <0061>\n<02> <0002>\n<03> <0062>\nendbfchar\nendcmap")));
}
