using System.Collections.Generic;
using System.Linq;
using XRay.Content.Internal.Pdf;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>
/// Covers the glyphs of a table's words that stay behind in the text beside it. Cases follow the tests of
/// `reconcile_certified_table_paragraphs` (`pdf/structure/assembly.rs`) and of `source_members.rs`.
/// </summary>
public class PdfTableSourcesTests
{
    private static SegmentData Glyph(string text, float x, float y, float width) =>
        new() { Text = text, X = x, Y = y, Width = width, Height = 12, FontSize = 12, BaselineY = y };

    private static PdfParagraph Paragraph(params SegmentData[] lines)
    {
        var paragraph = new PdfParagraph { DominantFontSize = 12, WordCount = lines.Length };
        foreach (var segment in lines) paragraph.Lines.Add(new PdfLine { Segments = [segment], BaselineY = segment.Y, DominantFontSize = 12 });
        paragraph.BlockBbox = (lines.Min(s => s.X), lines.Min(s => s.Y), lines.Max(s => s.X + s.Width), lines.Max(s => s.Y + s.Height));
        return paragraph;
    }

    private static Table TableOf(string cell, SegmentData[] pieces, bool overhangs)
    {
        var box = pieces.Skip(1).Aggregate(Box(pieces[0]), (all, s) => all.Union(Box(s)));
        string word = string.Concat(pieces.Select(p => p.Text));
        return new Table
        {
            Cells = [[cell]], PageNumber = 1, BoundingBox = new BoundingBox { X0 = 12, Y0 = 0, X1 = 115, Y1 = 402 },
            SourceRuns = [new PdfTableSources.Run(word, box, 12, false, overhangs, 1, cell)],
        };
        static OxRect Box(SegmentData s) => new(s.X, s.Y, s.Width, s.Height);
    }

    private static string Text(PdfParagraph p) => string.Join(" ", p.Lines.SelectMany(l => l.Segments).Select(s => s.Text));

    [Theory]
    [InlineData("0.6", "0.6 0.4", 0, true)]
    [InlineData("-0.5", "-0.5 0.4", 0, true)]
    [InlineData("-0.5", "0 5 0.4", 0, false)]
    [InlineData("%", "0.4", 0, false)]
    [InlineData("0.6", "0.6 0.4", 1, false)] // the table's words are not known
    [InlineData("0.6", "0.6 0.4", 2, false)] // the label reaches the table
    [InlineData("0.6", "0.6 0.4", 3, false)] // the label is set in italics
    [InlineData("0.6", "0.6 0.4", 4, false)] // the leftover digit is drawn twice
    [InlineData("0.6", "0.6 0.4", 5, false)] // the rest of the word is still in the text
    public void ATickLabelKeepsItsTextWithoutTheDigitOfTheTableBesideIt(string tick, string cell, int variant, bool repaired)
    {
        SegmentData whole = Glyph("0", 97, 10, 5), rest = Glyph(".4", 102, 10, 8), label = Glyph(tick, 0, 20, 10);
        var table = TableOf(cell, [whole, rest], overhangs: false);
        var page = new List<PdfParagraph> { Paragraph(label, whole) };
        if (variant == 1) table.SourceRuns = null;
        if (variant == 2) label.Width = 12;
        if (variant == 3) label.IsItalic = true;
        if (variant == 4) page.Add(Paragraph(whole));
        if (variant == 5) page.Add(Paragraph(rest));

        PdfTableSources.Reconcile([page], [[label, whole, rest]], [[table]]);
        Assert.Equal(repaired ? tick : tick + " 0", Text(page[0]));
        if (repaired) Assert.Equal((0f, 20f, 10f, 32f), page[0].BlockBbox);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("%")]
    [InlineData("-")]
    [InlineData("$")]
    [InlineData("\u2212")]
    [InlineData("\u0e51")]
    public void AGlyphLeftFromAWordThatStandsOutOfItsPaintedCellIsRemoved(string glyph)
    {
        SegmentData number = Glyph("10.1", 85, 390, 23), orphan = Glyph(glyph, 108, 390, 5), other = Glyph("1", 60, 390, 5);
        string cell = "10.1" + glyph;
        var page = new List<PdfParagraph> { Paragraph(orphan), Paragraph(other) };
        PdfTableSources.Reconcile([page], [[number, orphan, other]], [[TableOf(cell, [number, orphan], overhangs: true)]]);
        Assert.Equal(["1"], page.Select(Text));

        // Nothing says that a word inside its cell left the glyph behind, nor that a rewritten table printed it.
        foreach (var table in new[] { TableOf(cell, [number, orphan], overhangs: false), TableOf(cell, [number, orphan], overhangs: true) })
        {
            if (table.SourceRuns![0].Overhangs) table.Cells = [["other"]];
            page = [Paragraph(orphan), Paragraph(other)];
            PdfTableSources.Reconcile([page], [[number, orphan, other]], [[table]]);
            Assert.Equal(2, page.Count);
        }
    }

    [Fact]
    public void OnlyWordsInsideTheirCellAreRecorded()
    {
        static TableSpan Word(string text, double x, double width) => new() { Text = text, Bbox = new PathRect(x, 2, width, 8), FontSize = 8 };
        static RuledCell Cell(float x, params TableSpan[] words) =>
            new() { Text = string.Join(" ", words.Select(w => w.Text)), Spans = [.. words], Bbox = new OxRect(x, 0, 50, 12) };
        var merged = Cell(150, Word("Wide", 152, 20));
        merged.Rowspan = 2;
        var table = new RuledGrid { Rows = [new RuledRow(false) { Cells = [Cell(0, Word("In", 2, 10)), Cell(50, Word("Out", 90, 20)), merged] }], ColCount = 3 };
        Assert.Equal("In", Assert.Single(PdfTableSources.Capture(table)!).Text);
    }
}
