using System.Text;
using XRay.Content.Internal.Pdf;
using XRay.Content.Internal.PdfOxide;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>
/// Nested script stacks among a page's runs: placement, paragraphs and markup. The cases are those of
/// <c>xberg/src/pdf/structure/pipeline/tests/script_stacks.rs</c> and <c>stray_scripts_tests.rs</c>.
/// </summary>
public class PdfScriptStackTests
{
    private static SegmentData Seg(string text, float x, float width, float size, float baseline) => new()
    {
        Text = text, X = x, Y = baseline, BaselineY = baseline, Width = width, Height = size, FontSize = size,
    };

    private static List<SegmentData> LongStack(int count)
    {
        var page = new List<SegmentData> { Seg("e", 100f, 4f, 10f, 100f) };
        for (int n = 0; n < count; n++) page.Add(Seg(n.ToString(), 104f + 3f * n, 3f, n % 2 == 0 ? 7f : 5f, 104.2f));
        page.Add(Seg("tail", 200f, 20f, 10f, 100f));
        return page;
    }

    private static int[] StackAt(int root, params SegmentData[] page) => PdfScriptStack.MembersAt(page, root)?.ToArray() ?? Array.Empty<int>();

    private static string Placed(params SegmentData[] page) =>
        string.Join("|", PdfScriptStack.PlaceAfterBases(page.ToList()).Select(s => s.Text));

    private static (string Text, string[] Marks) Marked(params SegmentData[] page)
    {
        var element = Assert.Single(PdfStructure.Build(new List<List<SegmentData>> { page.ToList() })!.Elements, e => e.Text.Length > 0);
        byte[] utf8 = Encoding.UTF8.GetBytes(element.Text);
        return (element.Text.Replace(" ", ""), element.Annotations.OrderBy(a => a.Start)
            .Select(a => $"{a.Kind.Which}:{Encoding.UTF8.GetString(utf8, (int)a.Start, (int)(a.End - a.Start)).Replace(" ", "")}").ToArray());
    }

    /// <summary>Two scripts of one line are spaced by the gap between them, whatever their baselines.</summary>
    [Theory]
    [InlineData(124f, "4in per cent")]
    [InlineData(125.5f, "4i n per cent")]
    public void ALoweredScriptAndTheRaisedOneAfterItAreSpacedByTheirGap(float raisedX, string expected)
    {
        var page = new List<SegmentData>
        {
            Seg("bought at 4", 60f, 60f, 12f, 100f), Seg("i", 120f, 4f, 7f, 98.5f), Seg("n", raisedX, 4f, 7f, 102.5f),
            Seg(" per cent", 131f, 40f, 12f, 100f),
        };
        var element = Assert.Single(PdfStructure.Build(new List<List<SegmentData>> { page })!.Elements, e => e.Text.Length > 0);
        Assert.Equal("bought at " + expected, element.Text);
    }

    [Fact]
    public void FindsEveryMemberOfATwoSizeStackPastASingleMarksReach() =>
        Assert.Equal(new[] { 1, 2, 3 }, StackAt(0,
            Seg("e", 100f, 4f, 10f, 100f), Seg("c", 104f, 3f, 7.5f, 104.2f),
            Seg("1", 107f, 3f, 6f, 102.6f), Seg("\u03c4", 110f, 3.7f, 7.5f, 104.2f)));

    [Fact]
    public void EndsWhereARunIsNotSmallerThanTheBase() =>
        Assert.Equal(new[] { 1, 2 }, StackAt(0,
            Seg("e", 100f, 4f, 10f, 100f), Seg("c", 104f, 3f, 7.5f, 104.2f), Seg("1", 107f, 3f, 6f, 102.6f),
            Seg("d", 110f, 5f, 10f, 100f), Seg("2", 115f, 3f, 6f, 104.2f)));

    public static TheoryData<string, SegmentData[]> NoStacks() => new()
    {
        { "a sub and a sup of one size", new[] { Seg("x", 100f, 5f, 10f, 100f), Seg("i", 105f, 3f, 7f, 97f), Seg("2", 105f, 3.5f, 7f, 104.2f) } },
        { "a pair of footnote markers", new[] { Seg("word", 100f, 20f, 10f, 100f), Seg("1", 120f, 3.5f, 6f, 104.2f), Seg("2", 123.5f, 3.5f, 6f, 104.2f) } },
        { "a list marker", new[] { Seg("A", 100f, 6f, 10f, 100f), Seg("\u2022", 106f, 3f, 7f, 104.2f), Seg("1", 109f, 3f, 5f, 104.2f) } },
        { "water", new[] { Seg("H", 100f, 7f, 10f, 100f), Seg("2", 107f, 3.5f, 7f, 98.5f), Seg("O", 110.5f, 7f, 10f, 100f) } },
        { "sulfate", new[] { Seg("SO", 100f, 14f, 10f, 100f), Seg("4", 114f, 3.5f, 7f, 98.5f), Seg("2\u2212", 114f, 6f, 5f, 103f) } },
        { "a lone raised mark", new[] { Seg("e", 100f, 4f, 10f, 100f), Seg("c", 104f, 3f, 7.5f, 104.2f), Seg("tail", 107f, 20f, 10f, 100f) } },
        { "the body of a sum", new[] { Seg("\u2211", 100f, 12f, 16f, 100f), Seg("k", 112f, 4f, 10f, 97f), Seg("km", 116f, 9f, 7f, 98f), Seg("!", 125f, 3f, 10f, 103f) } },
        { "text after a large bracket", new[] { Seg(")", 100f, 4f, 15f, 100f), Seg("2", 104f, 6f, 12f, 101f), Seg("\u2212", 110f, 4f, 7f, 106.4f), Seg("m", 114f, 4f, 7f, 106.4f) } },
        { "a piece of a large bracket", new[] { Seg("\u00b5", 100f, 5f, 10f, 100f), Seg("\u239e", 105.2f, 2.2f, 4.97f, 104.1f), Seg("2", 107.8f, 4f, 8f, 104.1f) } },
        { "a fraction in an exponent", new[] { Seg("x", 100f, 5f, 10f, 100f), Seg("\u2212", 105f, 3f, 7f, 104f), Seg("1", 108.5f, 3f, 5f, 107f), Seg("2", 108.5f, 3f, 5f, 101.5f) } },
    };

    [Theory]
    [MemberData(nameof(NoStacks))]
    public void IsNoStack(string what, SegmentData[] page)
    {
        Assert.True(StackAt(0, page).Length == 0, what);
        Assert.Equal(string.Join("|", page.Select(s => s.Text)), Placed(page));
    }

    [Fact]
    public void MembersListedAheadOfTheirBaseGoDirectlyBehindIt() =>
        Assert.Equal("e|c|1|tail", Placed(
            Seg("c", 104f, 3f, 7.5f, 104.2f), Seg("1", 107f, 3f, 6f, 102.6f), Seg("e", 100f, 4f, 10f, 100f), Seg("tail", 112f, 20f, 10f, 100f)));

    [Fact]
    public void LoweredMembersReadBeforeRaisedOnes() =>
        Assert.Equal("e|\u03b8|c|1|tail", Placed(
            Seg("e", 100f, 4f, 10f, 100f), Seg("\u03b8", 104f, 3f, 7f, 96.8f), Seg("c", 104.5f, 3f, 7.5f, 104.2f),
            Seg("1", 107.5f, 3f, 5f, 103f), Seg("tail", 112f, 20f, 10f, 100f)));

    [Fact]
    public void ATurnedRunLeavesThePageAsItIs()
    {
        var turned = Seg("e", 300f, 4f, 10f, 100f);
        turned.RotationDegrees = 90f;
        Assert.Equal("c|1|e|e", Placed(
            Seg("c", 104f, 3f, 7.5f, 104.2f), Seg("1", 107f, 3f, 6f, 102.6f), Seg("e", 100f, 4f, 10f, 100f), turned));
    }

    [Fact]
    public void AnExponentWithAnIndexOnATwoGlyphBase()
    {
        var stack = Assert.Single(PdfScriptStack.StacksOf(new[]
        {
            Seg("(", 65.41f, 4.24f, 10.91f, 76.24f), Seg("an", 69.65f, 17.05f, 10.91f, 76.24f), Seg("1", 75.42f, 4.23f, 7.97f, 74.60f),
            Seg("s", 86.70f, 3.92f, 7.97f, 80.74f), Seg("1", 90.61f, 3.65f, 5.98f, 79.63f), Seg("+", 97.69f, 8.49f, 10.91f, 76.24f),
        }));
        Assert.Equal(1, stack.Base);
        Assert.Equal(new[] { 3, 4 }, stack.Members);
    }

    [Fact]
    public void AStackListedAheadOfItsBaseIsOneMarkedParagraph()
    {
        var (text, marks) = Marked(
            Seg("c", 104f, 3f, 7.5f, 104.2f), Seg("1", 107f, 3f, 6f, 102.6f), Seg("e", 100f, 4f, 10f, 100f), Seg("\u03c4", 110f, 3.7f, 7.5f, 104.2f));
        Assert.Equal("ec1\u03c4", text);
        Assert.NotEmpty(marks);
    }

    [Fact]
    public void ThePlusOfASubscriptStaysOutOfTheExponentOfTheBase()
    {
        var (text, marks) = Marked(
            Seg("\u03b3", 100f, 7f, 10f, 100f), Seg("j", 107f, 3f, 6f, 104.3f), Seg("K", 107.2f, 4.6f, 6f, 96f),
            Seg("+", 111.9f, 3f, 4.2f, 97.5f), Seg("tail", 120f, 20f, 10f, 100f));
        Assert.StartsWith("\u03b3jK+", text);
        Assert.Equal(new[] { "Superscript:j", "Subscript:K", "Superscript:+" }, marks);
    }

    [Fact]
    public void AnExponentStaysBeforeASubscriptThatStartsAfterIt()
    {
        var (text, marks) = Marked(
            Seg("E", 100f, 8.67f, 11.96f, 100f), Seg("n", 109.37f, 5.14f, 7.97f, 104.34f),
            Seg("C", 114.31f, 4.98f, 9.96f, 97.01f), Seg("tail", 130f, 20f, 11.96f, 100f));
        Assert.StartsWith("EnC", text);
        Assert.Equal(new[] { "Superscript:n", "Subscript:C" }, marks);
    }

    [Theory]
    [InlineData(8, 8)]
    [InlineData(9, 0)]
    public void EightMembersAreMarkedAndNineAreNot(int count, int marked)
    {
        var page = LongStack(count);
        Assert.Equal(marked, StackAt(0, page.ToArray()).Length);
        Assert.Equal(string.Join("|", page.Select(s => s.Text)), Placed(page.ToArray()));
        int characters = PdfStructure.Build(new List<List<SegmentData>> { page })!.Elements
            .SelectMany(e => e.Annotations.Select(a => Encoding.UTF8.GetString(
                Encoding.UTF8.GetBytes(e.Text), (int)a.Start, (int)(a.End - a.Start))))
            .Sum(t => t.Count(c => !char.IsWhiteSpace(c)));
        Assert.Equal(marked, characters);
    }

    // ── ink extents ─────────────────────────────────────────────────────────────

    /// <summary>NIST SP 811 p. 18: ` m` is padded with character spacing far past its glyph.</summary>
    private static SegmentData[] PaddedUnit(bool measured, float moved = 0f)
    {
        var unit = Seg(" m", 338.04f, 96.01f, 10.02f, 386.34f);
        if (measured) unit.InkXRange = (383.40f, 391.20f, unit.X, unit.Width);
        unit.X += moved;
        return new[] { unit, Seg("\u2212", 391.14f, 3.65f, 6.48f, 390.84f), Seg("1", 394.80f, 3.24f, 6.48f, 390.84f) };
    }

    [Fact]
    public void AnExponentStandsAtTheInkOfABasePaddedPastIt()
    {
        Assert.True(PdfScripts.IsEdgePlaced(PaddedUnit(true)[0], PaddedUnit(true)[1]));
        var (text, marks) = Marked(PaddedUnit(true));
        Assert.Equal("m\u22121", text);
        Assert.Equal(new[] { "Superscript:\u22121" }, marks);
    }

    [Fact]
    public void InkMeasuredForAnotherExtentIsNotRead()
    {
        Assert.False(PdfScripts.IsEdgePlaced(PaddedUnit(false)[0], PaddedUnit(false)[1]));
        Assert.False(PdfScripts.IsEdgePlaced(PaddedUnit(true, 0.5f)[0], PaddedUnit(true)[1]));
    }
}
