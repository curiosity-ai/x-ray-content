using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using XRay.Content.Core;
using XRay.Content.Internal.Pdf;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>
/// Chinese, Japanese, Thai, Lao, Burmese and Khmer, which are written without spaces between words, and Korean, which is not. The
/// documents are <c>pdf/asian-scripts/</c> of the corpus, each beside the text it was made from.
/// </summary>
public sealed class PdfAsianScriptTests
{
    private const string Helvetica = "/Resources<</Font<</F1<</Type/Font/Subtype/Type1/BaseFont/Helvetica>>>>>>";

    private static string Plain(string content) =>
        new Extractor().Extract(
            ExtractInput.FromBytes(SyntheticPdf.OnePage(content, Helvetica).Build(), "application/pdf"), new ExtractionConfig())
            .Results[0].Content.Trim();

    /// <summary>A Thai syllable is drawn glyph by glyph under one /ActualText. Helvetica at 10: a and b are 5.56 wide.</summary>
    [Theory]
    [InlineData("5.56 0 Td (b) Tj EMC 5.56 0 Td (c) Tj", "XYc")]
    [InlineData("5.56 0 Td (b) Tj EMC 11 0 Td (c) Tj", "XY c")]
    [InlineData("5.56 2 Td (b) Tj EMC 5.56 -2 Td (c) Tj", "XYc")]
    [InlineData("5.56 0 Td (b) Tj -1 0 Td (b) Tj EMC 6.56 0 Td (c) Tj", "XYc")]
    [InlineData("1 0 0 1 77.56 700 Tm (b) Tj EMC 1 0 0 1 83.12 700 Tm (c) Tj", "XYc")]
    public void AReplacementIsAsWideAsAllItsGlyphs(string rest, string text) =>
        Assert.Equal(text, Plain($"BT /F1 10 Tf 1 0 0 1 72 700 Tm /Span<</ActualText(XY)>>BDC (a) Tj {rest} ET"));

    [Theory]
    [InlineData("\u0E20\u0E32\u0E29\u0E32", "\u0E44\u0E17\u0E22", true)]
    [InlineData("\u0E9E\u0EB2\u0EAA\u0EB2", "\u0EA5\u0EB2\u0EA7", true)]
    [InlineData("\u307E\u3057\u305F\u3002", "\u305D\u306E", true)]
    [InlineData("\u8BA2\u5355\uFF0C", "\u5408\u540C", true)]
    [InlineData("\u1797\u17B6\u179F\u17B6", "\u1781\u17D2\u1798\u17C2\u179A", true)]
    [InlineData("\u1019\u103C\u1014\u103A\u1019\u102C", "\u1005\u102C", true)]
    [InlineData("\uD55C\uAD6D", "\uC5B4", false)]
    [InlineData("\u0E44\u0E17\u0E22", "PDF", false)]
    [InlineData("word", "next", false)]
    public void ALineWrapsWithoutASpaceWhereTheScriptHasNone(string last, string first, bool joined)
    {
        SegmentData Run(string text, float x, float y) =>
            new() { Text = text, X = x, Y = y, Width = 40, Height = 10, FontSize = 10, BaselineY = y };
        Assert.Equal(joined, PdfSegmentSpacing.WrapsWithoutSpace(Run(last, 200, 700), last, Run(first, 72, 685), first));
        // A drawn space stays, and within a line the gap decides.
        Assert.False(PdfSegmentSpacing.WrapsWithoutSpace(Run(last + " ", 200, 700), last, Run(first, 72, 685), first));
        Assert.False(PdfSegmentSpacing.WrapsWithoutSpace(Run(last, 72, 700), last, Run(first, 200, 700), first));
    }

    [Theory]
    [InlineData("zh")]
    [InlineData("ja")]
    [InlineData("ja-kana")]
    [InlineData("th")]
    [InlineData("lo")]
    [InlineData("vi")]
    [InlineData("ja-vertical")]
    [InlineData("ja-vertical", "-narrow")]
    public void TheMarkdownIsTheTextItWasMadeFrom(string name, string suffix = "")
    {
        if (Read(name, suffix) is not var (source, blocks)) return;
        Assert.Equal(new[] { source[0] }.Concat(Sections(source)), blocks.Where(b => b.StartsWith('#')).Select(b => b.TrimStart('#', ' ')));
        var text = blocks.Select(b => b.TrimStart('#', ' ')).ToArray();
        Assert.Equal(string.Concat(source), string.Concat(text));
        // Each of the three page breaks at most may split a paragraph.
        Assert.InRange(text.Count(source.Contains), source.Length - 3, source.Length);
    }

    /// <summary>In narrow columns nearly every line ends inside a phrase. A phrase space at a wrap is not drawn, so none is asked for.</summary>
    [Theory]
    [InlineData("zh")]
    [InlineData("ja")]
    [InlineData("ja-kana")]
    [InlineData("th")]
    [InlineData("lo")]
    [InlineData("km")]
    [InlineData("km", "")]
    [InlineData("my")]
    [InlineData("my", "")]
    public void WrappedLinesAddNoSpace(string name, string suffix = "-narrow")
    {
        if (Read(name, suffix) is not var (source, blocks)) return;
        Assert.Equal(3, blocks.Count(b => b.StartsWith('#')));
        Assert.True(blocks.Sum(b => b.TrimStart('#', ' ').Count(c => c == ' ')) <= source.Sum(p => p.Count(c => c == ' ')));
        Assert.Equal(WithoutSpace(source), WithoutSpace(blocks.Select(b => b.TrimStart('#', ' '))));
    }

    /// <summary>
    /// Columns of a vertical font read right to left, and one longer than its distance to the left edge is on the page.
    /// </summary>
    [Theory]
    [InlineData("<{0}{1}> Tj")]
    [InlineData("[<{0}> 60 <{1}>] TJ")]
    [InlineData("[<{0}> -200 <{1}>] TJ")]
    [InlineData("<{0}> Tj <{1}> Tj")]
    public void VerticalColumnsReadFromTheRight(string show)
    {
        const string font = "/Resources<</Font<</F1<</Type/Font/Subtype/Type0/BaseFont/X/Encoding/Identity-V/ToUnicode 6 0 R"
            + "/DescendantFonts[<</Type/Font/Subtype/CIDFontType2/BaseFont/X/CIDSystemInfo<</Registry(Adobe)/Ordering(Identity)/Supplement 0>>/DW 1000>>]>>>>>>";
        const string map = "begincmap 1 begincodespacerange <0000> <FFFF> endcodespacerange\n2 beginbfrange\n<0000> <001F> <4E00>\n<0020> <003F> <5200>\nendbfrange endcmap";
        string Column(int first)
        {
            string Codes(int from, int count) => string.Concat(Enumerable.Range(from, count).Select(i => i.ToString("X4")));
            return string.Format(show, Codes(first, 12), Codes(first + 12, 18));
        }
        var pdf = SyntheticPdf.OnePage(
            $"BT /F1 12 Tf 1 0 0 1 200 700 Tm {Column(0)} 1 0 0 1 180 700 Tm {Column(0x20)} ET", font);
        pdf.AddStream("", map);
        string text = new Extractor().Extract(
            ExtractInput.FromBytes(pdf.Build(), "application/pdf"), new ExtractionConfig()).Results[0].Content;
        string Expected(int start) => string.Concat(Enumerable.Range(start, 30).Select(c => (char)c));
        Assert.Equal(Expected(0x4E00) + Expected(0x5200), string.Concat(text.Where(c => !char.IsWhiteSpace(c))));
    }

    /// <summary>Korean wraps inside a word too, and the page does not say where: the space stays, the headings and letters are right.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("-narrow")]
    public void KoreanKeepsItsHeadingsAndLetters(string suffix)
    {
        if (Read("ko", suffix) is not var (source, blocks)) return;
        Assert.Equal(3, blocks.Count(b => b.StartsWith('#')));
        Assert.Equal(WithoutSpace(source), WithoutSpace(blocks.Select(b => b.TrimStart('#', ' '))));
    }

    private static string WithoutSpace(IEnumerable<string> text) => string.Concat(text).Replace(" ", "");

    /// <summary>The headings after the title: the lines that occur once and are not the title.</summary>
    private static IEnumerable<string> Sections(string[] source) =>
        source.Skip(1).GroupBy(line => line).Where(g => g.Count() == 1).Select(g => g.Key);

    private static (string[] Source, string[] Blocks)? Read(string name, string suffix = "")
    {
        var roots = new List<string> { CorpusPresenceTests.CorpusRoot };
        if (Environment.GetEnvironmentVariable("XRAY_TEST_DOCUMENTS") is { Length: > 0 } env) roots.Add(env);
        string? folder = roots.Select(r => Path.Combine(r, "pdf", "asian-scripts")).FirstOrDefault(Directory.Exists);
        if (folder is null) return null;
        var markdown = new Extractor().Extract(
            ExtractInput.FromUri(Path.Combine(folder, name + suffix + ".pdf")),
            new ExtractionConfig { OutputFormat = OutputFormat.Markdown }).Results[0].Content;
        return (File.ReadAllLines(Path.Combine(folder, name + ".txt")),
            markdown.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }
}
