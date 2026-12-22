using System.Text;
using XRay.Content.Core;
using XRay.Content.Internal.PdfOxide.Content;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>Reading a page's content stream, with and without the prescan of streams over 256 KB.</summary>
public class PdfTextContentParserTests
{
    private const string FontBody =
        "<</Type/Font/Subtype/Type1/BaseFont/Helvetica/Encoding/WinAnsiEncoding>>";

    /// <summary>Operators that carry no text, enough to pass the prescan's threshold.</summary>
    private static readonly string Filler = string.Concat(Enumerable.Repeat("0.5 w 1 i\n", 30_000));

    /// <summary>The plain text of a page with fonts F1 and F2, a form Fm0 and a graphics state that sets F1.</summary>
    private static string Text(string content)
    {
        var pdf = new SyntheticPdf();
        pdf.Add("<</Type/Catalog/Pages 2 0 R>>");
        pdf.Add("<</Type/Pages/Kids[3 0 R]/Count 1>>");
        pdf.Add("<</Type/Page/Parent 2 0 R/MediaBox[0 0 612 792]/Resources<</Font<</F1 4 0 R/F#32 4 0 R>>"
            + "/ExtGState<</GS1 7 0 R/GS2<</LW 1>>/GS3<</Font[4 0 R]>>>>/XObject<</Fm0 6 0 R>>>>/Contents 5 0 R>>");
        pdf.Add(FontBody);
        pdf.AddStream("", content);
        pdf.AddStream("/Type/XObject/Subtype/Form/BBox[0 0 612 792]/Resources<</Font<</F1 4 0 R>>>>",
            "BT /F1 12 Tf 72 500 Td (inside the form) Tj ET");
        pdf.Add("<</Font[4 0 R 12]>>");
        var result = new Extractor().Extract(ExtractInput.FromBytes(pdf.Build(), "application/pdf"), new ExtractionConfig());
        return result.Results.Single().Content.Trim();
    }

    private static List<OxOperator> TextOnly(string content, Func<string, bool>? gs = null)
    {
        var ops = new List<OxOperator>();
        OxContentParser.ParseAndExecuteTextOnly(Encoding.Latin1.GetBytes(content), op =>
        {
            ops.Add(op);
            return true;
        }, gs);
        return ops;
    }

    private static List<OxOperator> All(string content) =>
        OxContentParser.ParseContentStream(Encoding.Latin1.GetBytes(content));

    private static List<string> Shown(IEnumerable<OxOperator> ops) =>
        ops.OfType<OxOperator.Tj>().Select(t => Encoding.Latin1.GetString(t.Text)).ToList();

    [Theory]
    [InlineData("/GS1 gs", "set by a state")]
    [InlineData("/F1 12 Tf /GS2 gs", "set by a state")]
    [InlineData("/F1 12 Tf /GS3 gs", "set by a state")]
    public void AGraphicsStateWithAFontSetsIt(string select, string expected)
    {
        Assert.Equal(expected, Text($"BT {select} 72 700 Td (set by a state) Tj ET"));
        Assert.Equal(expected, Text(Filler + select + "\n" + Filler + "BT 72 700 Td (set by a state) Tj ET"));
    }

    [Fact]
    public void AFontSetInAGraphicsStateEndsWithIt() =>
        Assert.Equal("one\n\ntwo", Text("BT /F1 12 Tf 72 700 Td (one) Tj ET q /GS1 gs Q BT 72 600 Td (two) Tj ET"));

    [Theory]
    [InlineData("/Fm0 Do")]
    [InlineData("/Fm0\0Do")]
    [InlineData("/Fm0 % the figure\nDo")]
    [InlineData("/Fm#30 Do")]
    public void AFormInALargeStreamIsFoundByItsName(string invoke)
    {
        Assert.Equal("inside the form", Text(Filler + invoke + "\n" + Filler));
        Assert.Equal("inside the form", Text("q 1 0 0 1 0 0 cm\n" + Filler + invoke + "\n" + Filler + "Q"));
    }

    [Fact]
    public void ADoInACommentIsNoOperator() =>
        Assert.DoesNotContain(TextOnly(Filler + "% /Fm0 Do\n" + Filler), op => op is OxOperator.Do);

    [Fact]
    public void ManyFiguresDoNotHideTheOneTextObject()
    {
        string figures = string.Concat(Enumerable.Repeat("q /Im0 Do Q\n", 80));
        Assert.Equal("caption", Text(Filler + figures + "BT /F1 12 Tf 72 700 Td (caption) Tj ET\n" + figures));
    }

    [Fact]
    public void TextStateSetFarBeforeALargeStreamsTextStaysInForce()
    {
        string setup = "2 Tc 3 Tw 90 Tz 14 TL 1 Ts 3 Tr 0.5 0.25 0 rg /F1 9 Tf 1 0 0 1 5 6 cm\n";
        List<OxOperator> ops = TextOnly(setup + Filler + "BT (x) Tj ET");
        int bt = ops.FindIndex(op => op is OxOperator.BeginText);
        List<OxOperator> before = ops[..bt];
        Assert.Contains(new OxOperator.Tf("F1", 9), before);
        Assert.Contains(new OxOperator.Tc(2), before);
        Assert.Contains(new OxOperator.Tw(3), before);
        Assert.Contains(new OxOperator.Tz(90), before);
        Assert.Contains(new OxOperator.TL(14), before);
        Assert.Contains(new OxOperator.Ts(1), before);
        Assert.Contains(new OxOperator.Tr(3), before);
        Assert.Contains(new OxOperator.SetFillRgb(0.5f, 0.25f, 0), before);
        Assert.Contains(new OxOperator.Cm(1, 0, 0, 1, 5, 6), before);
    }

    [Fact]
    public void TheOperandsOfAMarkedContentSequenceStayWithTheirRegion()
    {
        // The matrix is wrapped onto the line the BDC stands on.
        List<OxOperator> ops = TextOnly(
            "q\n" + Filler + "2 0 0 2 0\n10 cm /P <</MCID 0>> BDC\nBT (x) Tj ET\nEMC\n" + Filler + "Q");
        Assert.Contains(new OxOperator.Cm(2, 0, 0, 2, 0, 10), ops);
        Assert.DoesNotContain(ops, op => op is OxOperator.Cm { F: not 10 });
        Assert.Contains(ops, op => op is OxOperator.BeginMarkedContentDict { Tag: "P" });
    }

    [Fact]
    public void ARestoreInsideARegionKeepsTheStateBeforeIt()
    {
        List<OxOperator> ops = TextOnly(
            "1 0 0 1 1 1 cm q 3 0 0 3 0 0 cm\n" + Filler + "BT (in) Tj ET Q\nBT (out) Tj ET");
        Assert.Equal(["in", "out"], Shown(ops));
        int saves = ops.Count(op => op is OxOperator.SaveState), restores = ops.Count(op => op is OxOperator.RestoreState);
        Assert.Equal(saves, restores);
    }

    [Theory]
    [InlineData("9 9 1 0 0 1 5 6 cm")]
    [InlineData("BT 9 9 1 0 0 1 5 6 Tm ET")]
    [InlineData("9 0 0 1 rg")]
    [InlineData("BT /Old 1 /F1 12 Tf ET")]
    [InlineData("BT 7 4 5 Td ET")]
    public void SurplusOperandsBeforeAnOperatorAreNotRead(string content)
    {
        OxOperator op = All(content).Single(o => o is not (OxOperator.BeginText or OxOperator.EndText));
        OxOperator expected = op switch
        {
            OxOperator.Cm => new OxOperator.Cm(1, 0, 0, 1, 5, 6),
            OxOperator.Tm => new OxOperator.Tm(1, 0, 0, 1, 5, 6),
            OxOperator.SetFillRgb => new OxOperator.SetFillRgb(0, 0, 1),
            OxOperator.Tf => new OxOperator.Tf("F1", 12),
            _ => new OxOperator.Td(4, 5),
        };
        Assert.Equal(expected, op);
        Assert.Contains(expected, TextOnly(content));
    }

    [Fact]
    public void EscapesInNamesAreResolvedInEveryPass()
    {
        Assert.Equal("F2", All("BT /F#32 12 Tf ET").OfType<OxOperator.Tf>().Single().Font);
        Assert.Equal("F2", TextOnly("BT /F#32 12 Tf (x) Tj ET").OfType<OxOperator.Tf>().Single().Font);
        Assert.Equal("read", Text("BT /F#32 12 Tf 72 700 Td (read) Tj ET"));
    }

    [Theory]
    [InlineData("BT /F1 12 Tf 72 700 Td [(one) % ( a ] bracket\n (two)] TJ ET")]
    [InlineData("BT /F1 12 Tf 72 700 Td [(one)% )\n(two)] TJ ET % ( \n")]
    [InlineData("% ET (\nBT % ET\n/F1 12 Tf 72 700 Td [(one)(two)] TJ ET")]
    public void CommentsReadAsWhiteSpace(string content) => Assert.Equal("onetwo", Text(content));

    [Theory]
    [InlineData("(stray\nBT /F1 12 Tf 72 700 Td\n(after) Tj ET", "after")]
    [InlineData("BT /F1 12 Tf 72 700 Td (first) Tj\n(never closed\n0 -20 Td\n(after) Tj ET", "after")]
    [InlineData("BT /F1 12 Tf 72 700 Td (first) Tj\n<< /Broken (x\n0 -20 Td\n(after) Tj ET", "after")]
    public void ReadingGoesOnAtTheFirstWholeOperatorAfterAnUnclosedString(string content, string expected)
    {
        Assert.Contains(expected, Text(content));
        Assert.Contains(expected, Text(Filler + content));
    }

    [Fact]
    public void AStringThatClosesIsNeverCut()
    {
        List<OxOperator> ops = All("BT (a line\n0 -20 Td\nand its end) Tj ET");
        Assert.Equal("a line\n0 -20 Td\nand its end", Assert.Single(Shown(ops)));
        Assert.DoesNotContain(ops, op => op is OxOperator.Td);
    }

    [Fact]
    public void OperandsBeforeAnUnclosedStringDoNotJoinTheNextOperator()
    {
        List<OxOperator> ops = All("7 8 (never closed\n1 0 0 rg\n");
        Assert.Contains(new OxOperator.SetFillRgb(1, 0, 0), ops);
    }

    [Fact]
    public void ManyUnclosedStringsAreReadInBoundedTime()
    {
        string openers = string.Concat(Enumerable.Repeat("( <</A [\n", 60_000));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        TextOnly(openers + "BT (x) Tj ET");
        All(openers);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), watch.Elapsed.ToString());
    }
}
