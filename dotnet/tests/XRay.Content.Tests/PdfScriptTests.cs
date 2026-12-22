using System.Text;
using XRay.Content.Internal.Pdf;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>Superscripts and subscripts of a PDF paragraph.</summary>
public sealed class PdfScriptTests
{
    private static SegmentData Seg(string text, float x, float y, float width, float size = 10f, bool bold = false, bool italic = false) => new()
    {
        Text = text, X = x, Y = y, BaselineY = y, Width = width, Height = size, FontSize = size, IsBold = bold, IsItalic = italic,
    };

    private static (string Text, string[] Marks) Marked(params SegmentData[] page)
    {
        var element = PdfStructure.Build(new List<List<SegmentData>> { page.ToList() })!.Elements.Single(e => e.Text.Length > 0);
        byte[] utf8 = Encoding.UTF8.GetBytes(element.Text);
        return (element.Text, element.Annotations.OrderBy(a => a.Start)
            .Select(a => $"{a.Kind.Which}:{Encoding.UTF8.GetString(utf8, (int)a.Start, (int)(a.End - a.Start))}").ToArray());
    }

    [Fact]
    public void ARaisedAndALoweredRunAreMarkedAndJoinTheirBase()
    {
        var (text, marks) = Marked(
            Seg("The rate is 10", 72, 700, 60), Seg("\u22124", 132.5f, 703.5f, 7, 6.5f),
            Seg("for CO", 143, 700, 28), Seg("2", 171.2f, 698.5f, 3, 6.5f), Seg("in air at this height.", 178, 700, 90));
        Assert.Equal("The rate is 10\u22124 for CO2 in air at this height.", text);
        Assert.Equal(new[] { "Superscript:\u22124", "Subscript:2" }, marks);
    }

    [Fact]
    public void EmphasisAfterAMultiByteCharacterCoversItsOwnWords()
    {
        var (text, marks) = Marked(
            Seg("Die Größe für", 72, 700, 60), Seg("alle Räume", 135, 700, 50, bold: true), Seg("gilt.", 188, 700, 20));
        Assert.Equal("Die Größe für alle Räume gilt.", text);
        Assert.Equal(new[] { "Bold:alle Räume" }, marks);
    }

    [Fact]
    public void AnItalicWordWrappedAtAHyphenKeepsItsEmphasis()
    {
        var (text, marks) = Marked(
            Seg("We measured the", 72, 700, 300), Seg("infor-", 375, 700, 30, italic: true),
            Seg("mation", 72, 688, 30, italic: true), Seg("of each station twice a day.", 105, 688, 150));
        Assert.Equal("We measured the information of each station twice a day.", text);
        Assert.Equal(new[] { "Italic:information" }, marks);
    }

    [Fact]
    public void ASmallerWordOnTheSameBaselineIsNoScript() =>
        Assert.Empty(Marked(Seg("Results of the", 72, 700, 60), Seg("small survey were kept.", 135, 700, 90, 7f)).Marks);

    private static TextAnnotation Note(string text, string part, AnnotationKind.Tag kind)
    {
        int at = text.IndexOf(part, StringComparison.Ordinal), start = Encoding.UTF8.GetByteCount(text[..at]);
        return new() { Start = (uint)start, End = (uint)(start + Encoding.UTF8.GetByteCount(part)), Kind = new() { Which = kind } };
    }

    [Fact]
    public void TheScriptsOfAFormulaAreWrittenIntoItsSource()
    {
        const string text = "E = mc2 + a1";
        Assert.Equal("E = mc^{2} + a_{1}", PdfScripts.AsTex(text, new()
        {
            Note(text, "2", AnnotationKind.Tag.Superscript), Note(text, "1", AnnotationKind.Tag.Subscript),
        }));
        Assert.Null(PdfScripts.AsTex(text, new() { Note(text, "E", AnnotationKind.Tag.Superscript) }));
        const string both = "xi2";
        Assert.Equal("x_{i}^{2}", PdfScripts.AsTex(both, new()
        {
            Note(both, "i", AnnotationKind.Tag.Subscript), Note(both, "2", AnnotationKind.Tag.Superscript),
        }));
    }

    [Fact]
    public void AnOperatorRunJoinsTheScriptAfterIt()
    {
        const string text = "2\u2212 m";
        var notes = new List<TextAnnotation>
        {
            Note(text, "\u2212", AnnotationKind.Tag.Superscript), Note(text, "m", AnnotationKind.Tag.Superscript),
        };
        PdfScripts.MergeAdjacent(text, notes);
        Assert.Equal("2^{\u2212 m}", PdfScripts.AsTex(text, notes));
        Assert.Single(notes);
    }
}
