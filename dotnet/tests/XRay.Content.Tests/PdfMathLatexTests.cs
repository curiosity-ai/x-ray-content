using XRay.Content.Internal.Pdf;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Layout;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>
/// The LaTeX rebuilt from a page's glyph geometry, at the measured geometry of real pages. The cases
/// are those of <c>xberg/src/pdf/native/math_latex/tests.rs</c> and <c>refusal_tests.rs</c>.
/// </summary>
public sealed class PdfMathLatexTests
{
    private static OxTextSpan Span(string text, string font, float size, float x, float width, float baseline) => new()
    {
        Text = text, FontName = font, FontSize = size, Bbox = new OxRect(x, baseline, width, size),
    };

    private static string Delimited(string text) => string.Concat(text.Select(c => c switch
    {
        PdfMathSentinels.InlineOpen or PdfMathSentinels.InlineClose => "$",
        PdfMathSentinels.DisplayOpen or PdfMathSentinels.DisplayClose => "$$",
        _ => c.ToString(),
    }));

    private static string[] Rewrite(List<OxTextSpan> spans) =>
        PdfMathLatex.Rewrite(spans).Select(s => Delimited(s.Text)).ToArray();

    private static void AssertUntouched(List<OxTextSpan> spans) =>
        Assert.Equal(spans.Select(s => s.Text), Rewrite(spans));

    [Theory]
    [InlineData("(4)", true)]
    [InlineData("(2.13)", true)]
    [InlineData("(A.1)", true)]
    [InlineData("(3b)", true)]
    [InlineData("4", false)]
    [InlineData("(a)", false)]
    [InlineData("()", false)]
    [InlineData("(x+1)", false)]
    public void EquationNumbers(string text, bool expected) => Assert.Equal(expected, PdfMathLatex.IsEquationNumber(text));

    [Theory]
    [InlineData("=_{2}\\sqrt{1+v1}")]
    [InlineData("\\frac{}{b}")]
    [InlineData("^{x^{3}}")]
    [InlineData("a+_{3}b")]
    [InlineData("\\frac{dy}{dx")]
    [InlineData("3359.7_{-6}^{+1.3}{}_{.}{}_{.}{}_{7}{}_{V}")]
    [InlineData("{}_{9.}x^{2}y_{2}^{2}+3xy_{\\times}2c+1_{.}")]
    [InlineData("{}^{12.}16a^{2}-9b^{2}{}^{\\div}4a-3b^{.}")]
    [InlineData("4440.3\\pm1.3_{+4^{-}}^{+4.1}{}_{4}{}_{.}{}_{.}{}_{1}")]
    [InlineData("{}_{(16)}5x^{2}+8x-12")]
    public void MisreadGeometryIsNotPublished(string tex) => Assert.Null(PdfMathReliability.Publishable(tex));

    [Theory]
    [InlineData("\\frac{dy}{dx}=x^{2}+1")]
    [InlineData("e^{-ax}")]
    [InlineData("f_{j+1}'")]
    [InlineData("{}^{14}\\mathrm{C}")]
    [InlineData("{}^{2}W(\\omega)d\\omega.")]
    [InlineData("x_{1}^{2}")]
    [InlineData("K^{\\times}")]
    [InlineData("W^{\\pm}")]
    [InlineData("f^{(3)}")]
    [InlineData("x^{\\div 2}")]
    [InlineData("P_{j,j+1}^{+}")]
    [InlineData("A:={}^{-32.1699}{}^{-0.0358}{}^{-131.646}\\frac{-3.1099}{0.9281}")]
    [InlineData("{}^{X^{\\infty}}P_{r}(n)\\frac{x^{n}}{n!}=A_{1}{}^{X^{\\infty}}{}_{(n-1)!}")]
    [InlineData("(x+h)^{m}=x^{m}+\\cdot\\cdot\\cdot+{}_{n-1}x^{m-n+1}h^{n-1}")]
    [InlineData("L=-\\log_{P_{N}}\\frac{e^{sp}}{{}_{j=1}e}_{sj}")]
    [InlineData("{}^{Z}{}_{0}{}^{\\infty}f\\frac{1}{2}ax+\\frac{b}{x}")]
    public void SoundTexIsPublished(string tex) => Assert.True(PdfMathReliability.IsReliable(tex));

    [Theory]
    [InlineData("2a[8\\sin(\\omega)]_{.}", "2a[8\\sin(\\omega)].")]
    [InlineData("x{}_{,}y", "x,y")]
    [InlineData("a_{i,j}+b^{2}", "a_{i,j}+b^{2}")]
    public void PunctuationSetLowIsPunctuation(string tex, string expected) =>
        Assert.Equal(expected, PdfMathReliability.WithoutPunctuationScripts(tex));

    [Fact]
    public void TheClosingBracketComesFromTheProseAfterTheFormula()
    {
        var closing = Span(") is", "CMR10", 10f, 129.5f, 14f, 700f);
        closing.CharWidths.AddRange([4f, 3f, 3f, 4f]);
        var rewritten = PdfMathLatex.Rewrite(
        [
            Span("the", "CMR10", 10f, 90f, 15f, 700f),
            Span("G", "CMMI10", 10f, 110f, 7f, 700f),
            Span("(", "CMR10", 10f, 117f, 4f, 700f),
            Span("t", "CMMI10", 10f, 121f, 4f, 700f),
            Span("\u03C3", "CMMI7", 7f, 125f, 4f, 703.6f),
            closing,
        ]);
        Assert.Equal(["the", "$G(t^{\\sigma})$", " is"], rewritten.Select(s => Delimited(s.Text)));
        Assert.Equal(133.5f, rewritten[2].Bbox.X);
        Assert.Equal([3f, 3f, 4f], rewritten[2].CharWidths);
    }

    [Fact]
    public void AColumnOfNegativeNumbersIsNoFormula()
    {
        var spans = new List<OxTextSpan>();
        string[] values = ["3.4", "12.5", "0.7"];
        for (int row = 0; row < 3; row++)
        {
            float at = 700f - 15f * row;
            spans.Add(Span("Row", "CMR10", 10f, 100f, 20f, at));
            spans.Add(Span("\u2212", "CMSY10", 10f, 200f, 7.8f, at));
            spans.Add(Span(values[row], "CMR10", 10f, 208f, 16f, at));
            spans.Add(Span("1.25", "CMR10", 10f, 234f, 18f, at));
            spans.Add(Span("\u2212", "CMSY10", 10f, 262f, 7.8f, at));
            spans.Add(Span("4.0", "CMR10", 10f, 270f, 14f, at));
        }
        AssertUntouched(spans);
    }

    [Fact]
    public void AFormulaDrawnTwiceIsWrittenOnce()
    {
        var spans = new List<OxTextSpan>();
        foreach (float offset in new[] { 0f, 0.3f })
            spans.AddRange(
            [
                Span("z", "CMMI10", 10f, 200f + offset, 5f, 700f), Span("\u2261", "CMSY10", 10f, 208f + offset, 8f, 700f),
                Span("2", "CMR10", 10f, 219f + offset, 5f, 700f), Span("r", "CMMI10", 10f, 224f + offset, 4.5f, 700f),
                Span("2", "CMR7", 7f, 228.8f + offset, 4f, 703.6f), Span("\u2212", "CMSY10", 10f, 235f + offset, 7.8f, 700f),
                Span("1,", "CMR10", 10f, 245f + offset, 7f, 700f),
            ]);
        Assert.Equal(["$$z\\equiv2r^{2}-1,$$"], Rewrite(spans));
    }

    /// <summary>Gutenberg 36670 p. 24, two worked lines whose exponents lie between them.</summary>
    [Fact]
    public void EachWorkedLineKeepsItsOwnExponents()
    {
        static OxTextSpan[] Row(string left, string letter, string number, string total, float at)
        {
            float leftX = left == "10" ? 90.04f : 95.54f, rightX = left == "10" ? 183.59f : 189.04f;
            return
            [
                Span(left, "FQBHCU+CMR12", 10.91f, leftX, 100.72f - leftX, at),
                Span(letter, "PDPVDU+CMMI12", 10.91f, 100.72f, 4.95f, at),
                Span("2", "GFCZPI+CMR8", 7.97f, 105.67f, 4.23f, at + 4.5f),
                Span("stands for", "FQBHCU+CMR12", 10.91f, 114.04f, 47.12f, at),
                Span(left, "FQBHCU+CMR12", 10.91f, rightX, 194.5f - rightX, at),
                Span("\u00D7", "LKAHCF+CMSY10", 10.91f, 196.92f, 8.49f, at),
                Span(number, "FQBHCU+CMR12", 10.91f, 207.83f, 5.45f, at),
                Span("2", "GFCZPI+CMR8", 7.97f, 213.29f, 4.23f, at + 4.5f),
                Span("=", "FQBHCU+CMR12", 10.91f, 221.05f, 8.49f, at),
                Span(total, "FQBHCU+CMR12", 10.91f, 238.02f, 13.94f, at),
            ];
        }
        Assert.Equal(
            ["$10c^{2}$", "stands for", "$$10\\times3^{2}=90;$$", "$5b^{2}$", "stands for", "$$5\\times4^{2}=80.$$"],
            Rewrite([.. Row("10", "c", "3", "90;", 227.26f), .. Row("5", "b", "4", "80.", 209.57f)]));
    }

    [Fact]
    public void TheExponentOfTheLineBelowStaysOnThatLine()
    {
        static OxTextSpan[] Line(string label, string inner, string tail, float at)
        {
            const string bold = "XULGOR+CMBX12", roman = "FQBHCU+CMR12", italic = "RRQMNM+CMMI12", script = "GFCZPI+CMR8";
            return
            [
                Span(label, bold, 11.96f, 184.16f, 13.19f, at), Span(" (", roman, 11.96f, 201.34f, 12.36f, at),
                Span("a", italic, 11.96f, 213.70f, 6.14f, at), Span(inner, roman, 11.96f, 219.85f, 20.27f, at),
                Span("b", italic, 11.96f, 240.12f, 4.98f, at), Span(")", roman, 11.96f, 245.09f, 4.55f, at),
                Span("2", script, 7.97f, 249.65f, 4.23f, at + 4.11f), Span("\u2212", "LKAHCF+CMSY10", 11.96f, 257.04f, 9.30f, at),
                Span(tail, roman, 11.96f, 266.33f, 14.36f, at), Span("c", italic, 11.96f, 280.69f, 5.04f, at),
                Span("2", script, 7.97f, 285.73f, 4.23f, at + 4.11f), Span(".", roman, 11.96f, 290.47f, 3.25f, at),
            ];
        }
        Assert.Equal(
            ["$$12.\\ (a+3b)^{2}-16c^{2}.$$", "$$13.\\ (a-5b)^{2}-9c^{2}.$$"],
            Rewrite([.. Line("12.", " + 3", " 16", 202.06f), .. Line("13.", " \u2212 5", " 9", 180.94f)]).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AGlyphLeftOutOfAnExponentKeepsTheFormulaUnpublished()
    {
        var pieces = new[]
        {
            Span("3409.2", "TRYITZ+CMR12", 9.96f, 100f, 27f, 400f), Span("+0", "AHUVMQ+CMR7", 6.97f, 127.5f, 7f, 403.6f),
            Span("\u22121.0", "AHUVMQ+CMR7", 6.97f, 127.5f, 11f, 397.5f), Span(".3", "AHUVMQ+CMR7", 6.97f, 134.6f, 5f, 403.6f),
        }.Select((s, i) => PdfMathPiece.Of(i, s)!).ToList();
        var formula = new PdfMathFormula
        {
            Members = pieces[..3], Anchor = 0, Display = true, Tex = "3409.2_{-1.0}^{+0}{}_{V}",
            X0 = 100f, X1 = 138.5f, Base = 400f, Size = 9.96f,
        };
        Assert.False(PdfMathReliability.HoldsEveryGlyphInside(formula, new PdfMathBaselines(pieces, new PdfMathBudget(1000))));
    }

    /// <summary>A page whose runs cost more than the budget keeps them as they are.</summary>
    [Fact]
    public void ALargePageOfMathGlyphsIsReadInBoundedTime()
    {
        var spans = new List<OxTextSpan>();
        for (int i = 0; i < 40_000; i++)
            spans.Add(Span("x", "CMMI10", 10f, i % 200 * 6f, 5f, 700f - i / 200 * 0.1f));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.NotEmpty(PdfMathLatex.Rewrite(spans));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), watch.Elapsed.ToString());
    }

    [Fact]
    public void SentinelsBecomeDelimitersWithAnAnnotationAndEmphasisInsideThemGoes()
    {
        string text = $"a {PdfMathSentinels.Wrap("x^{2}", false)} b";
        var (resolved, annotations) = PdfMathSentinels.Resolve(text,
        [
            new TextAnnotation { Start = 5, End = 6, Kind = AnnotationKind.Italic },
            new TextAnnotation { Start = 14, End = 15, Kind = AnnotationKind.Bold },
        ]);
        Assert.Equal("a $x^{2}$ b", resolved);
        Assert.Collection(annotations,
            math => { Assert.Equal((2u, 9u), (math.Start, math.End)); Assert.False(math.Kind.MathDisplay); },
            bold => Assert.Equal((10u, 11u), (bold.Start, bold.End)));
        Assert.Equal("a x^{2} b", PdfMathSentinels.Strip(text));
    }

    [Theory]
    [InlineData("60x^{2}", true, "60x2")]
    [InlineData("\\sin x\\times2", false, "sin  x \u00D7 2")]
    public void AFormulaIsComparedWithACellByWhatItPrints(string tex, bool join, string expected) =>
        Assert.Equal(expected, PdfTableCoverage.TexAsCellText(tex, join));

    [Fact]
    public void ADisplayFormulaIsABlockAndAnInlineOneStaysInItsParagraph()
    {
        static SegmentData Seg(string text, float x, float width, float y) => new()
        {
            Text = text, X = x, Y = y, BaselineY = y, Width = width, Height = 10f, FontSize = 10f,
        };
        var elements = PdfStructure.Build(new List<List<SegmentData>>
        {
            new()
            {
                Seg("The area of a circle is", 72f, 110f, 700f), Seg(PdfMathSentinels.Wrap("A=\\pi r^{2}", false), 186f, 40f, 700f),
                Seg("for a radius that is known beforehand.", 230f, 180f, 700f),
                Seg(PdfMathSentinels.Wrap("V=\\frac{4}{3}\\pi r^{3}", true), 250f, 60f, 688f),
                Seg("The volume of the ball follows in the same way here.", 72f, 250f, 676f),
            },
        })!.Elements;
        var inline = Assert.Single(elements, e => e.Text.StartsWith("The area", StringComparison.Ordinal));
        Assert.Equal("The area of a circle is $A=\\pi r^{2}$ for a radius that is known beforehand.", inline.Text);
        Assert.Equal("The area of a circle is A=\\pi r^{2} for a radius that is known beforehand.",
            inline.Attribute(InternalElement.PlainTextAttribute));
        var display = Assert.Single(elements, e => e.Kind == ElementKind.Formula);
        Assert.Equal("V=\\frac{4}{3}\\pi r^{3}", display.Text);
    }

    [Fact]
    public void LeaveAPageWithoutMathFontsUntouched()
    {
        List<OxTextSpan> spans =
        [
            Span("Throughout this paper, x = 2 and", "CMR10", 10.0f, 100.0f, 150.0f, 700.0f),
            Span("y2 holds.", "CMR10", 10.0f, 100.0f, 40.0f, 688.0f),
        ];
        AssertUntouched(spans);
    }

    [Fact]
    public void WriteADisplayEquationWithASuperscript()
    {
        List<OxTextSpan> spans =
        [
            Span("Throughout this paper, we use the definition", "CMR10", 10.0f, 100.0f, 200.0f, 730.0f),
            Span("z", "ABCDEF+CMMI10", 10.0f, 200.0f, 5.0f, 700.0f),
            Span("≡", "ABCDEF+CMSY10", 10.0f, 208.0f, 8.0f, 700.0f),
            Span("2", "ABCDEF+CMR10", 10.0f, 219.0f, 5.0f, 700.0f),
            Span("r", "ABCDEF+CMMI10", 10.0f, 224.0f, 4.5f, 700.0f),
            Span("2", "ABCDEF+CMR7", 7.0f, 228.8f, 4.0f, 703.6f),
            Span("−", "ABCDEF+CMSY10", 10.0f, 235.0f, 7.8f, 700.0f),
            Span("1,", "ABCDEF+CMR10", 10.0f, 245.0f, 7.0f, 700.0f),
            Span("(4)", "ABCDEF+CMR10", 10.0f, 400.0f, 13.0f, 700.0f),
        ];
        Assert.Equal(["Throughout this paper, we use the definition", "$$z\\equiv2r^{2}-1,$$", "(4)"], Rewrite(spans));
    }

    [Fact]
    public void WrapAnInlineSubscriptAndKeepTheProse()
    {
        List<OxTextSpan> spans =
        [
            Span("where", "CMR10", 10.0f, 100.0f, 25.0f, 700.0f),
            Span("δ", "CMMI10", 10.0f, 128.0f, 5.0f, 700.0f),
            Span("n,n", "CMMI7", 7.0f, 133.0f, 10.0f, 698.5f),
            Span("represents the Kronecker delta.", "CMR10", 10.0f, 146.0f, 130.0f, 700.0f),
        ];
        Assert.Equal(["where", "$\\delta_{n,n}$", "represents the Kronecker delta."], Rewrite(spans));
    }

    [Fact]
    public void StackANumeratorOverADenominator()
    {
        List<OxTextSpan> spans =
        [
            Span("x", "CMMI10", 10.0f, 200.0f, 5.0f, 700.0f),
            Span("=", "CMR10", 10.0f, 208.0f, 7.8f, 700.0f),
            Span("1", "CMR10", 10.0f, 221.0f, 5.0f, 706.8f),
            Span("2", "CMR10", 10.0f, 221.0f, 5.0f, 693.1f),
        ];
        Assert.Equal(["$$x=\\frac{1}{2}$$"], Rewrite(spans));
    }

    [Fact]
    public void KeepAFractionEqualitySetAtScriptSize()
    {
        List<OxTextSpan> spans =
        [
            Span("Exercise", "CMR10", 10.0f, 100.0f, 40.0f, 700.0f),
            Span("−", "CMSY10", 6.0f, 200.0f, 4.6f, 680.0f),
            Span("2", "CMR8", 4.2f, 207.5f, 2.1f, 682.4f),
            Span("4", "CMR8", 4.2f, 207.5f, 2.1f, 677.6f),
            Span("=", "CMR10", 6.0f, 214.0f, 4.7f, 680.0f),
            Span("−", "CMSY10", 6.0f, 222.0f, 4.6f, 680.0f),
            Span("13", "CMR8", 4.2f, 229.5f, 4.2f, 682.4f),
            Span("26", "CMR8", 4.2f, 229.5f, 4.2f, 677.6f),
            Span(".", "CMR10", 6.0f, 238.0f, 1.6f, 680.0f),
        ];
        Assert.Equal(["Exercise", "$$-\\frac{2}{4}=-\\frac{13}{26}.$$"], Rewrite(spans));
    }

    [Fact]
    public void KeepAlignedRowsAsSeparateEquations()
    {
        List<OxTextSpan> spans =
        [
            Span("a", "CMMI10", 10.0f, 200.0f, 5.0f, 700.0f),
            Span("=", "CMR10", 10.0f, 208.0f, 7.8f, 700.0f),
            Span("b", "CMMI10", 10.0f, 219.0f, 5.0f, 700.0f),
            Span("c", "CMMI10", 10.0f, 200.0f, 5.0f, 689.0f),
            Span("=", "CMR10", 10.0f, 208.0f, 7.8f, 689.0f),
            Span("d", "CMMI10", 10.0f, 219.0f, 5.0f, 689.0f),
        ];
        Assert.Equal(["$$a=b$$", "$$c=d$$"], Rewrite(spans));
    }

    [Fact]
    public void LeaveAFootnoteMarkAfterInlineMathOutsideIt()
    {
        List<OxTextSpan> spans =
        [
            Span("rules choose", "CMR10", 10.0f, 70.0f, 55.0f, 700.0f),
            Span("a", "CMMI10", 10.0f, 128.0f, 5.0f, 700.0f),
            Span(".", "CMMI10", 10.0f, 133.0f, 3.0f, 700.0f),
            Span("2", "CMR7", 7.0f, 136.0f, 4.0f, 704.0f),
            Span("We only discuss", "CMR10", 10.0f, 143.0f, 70.0f, 700.0f),
        ];
        AssertUntouched(spans);
    }

    [Fact]
    public void KeepTheSourceWhenAxisGlyphsCollide()
    {
        List<OxTextSpan> spans =
        [
            Span("x", "CMMI10", 10.0f, 200.0f, 5.0f, 700.0f),
            Span("y", "CMMI10", 10.0f, 200.5f, 5.0f, 700.0f),
            Span("=", "CMR10", 10.0f, 208.0f, 7.8f, 700.0f),
            Span("a", "CMMI10", 10.0f, 219.0f, 5.0f, 700.0f),
            Span("2", "CMR7", 7.0f, 224.0f, 4.0f, 703.6f),
        ];
        AssertUntouched(spans);
    }

    [Fact]
    public void WriteAScriptWithNoBaseOnAnEmptyBase()
    {
        List<OxTextSpan> spans =
        [
            Span("2", "CMR7", 7.0f, 204.0f, 4.0f, 703.6f),
            Span("x", "CMMI10", 10.0f, 210.0f, 5.0f, 700.0f),
            Span("=", "CMR10", 10.0f, 218.0f, 7.8f, 700.0f),
            Span("y", "CMMI10", 10.0f, 229.0f, 5.0f, 700.0f),
        ];
        Assert.Equal(["$${}^{2}x=y$$"], Rewrite(spans));
    }

    [Fact]
    public void StackANumeratorReachedThroughTheDenominatorSubscript()
    {
        List<OxTextSpan> spans =
        [
            Span("(10)", "CMR12", 11.96f, 33.56f, 20.82f, 505.95f),
            Span("y", "CMMI12", 11.96f, 57.6f, 6.37f, 505.95f),
            Span("=", "CMR12", 11.96f, 67.73f, 9.11f, 505.95f),
            Span("1", "CMR12", 11.96f, 92.27f, 5.86f, 514.03f),
            Span("log", "CMR12", 11.96f, 81.35f, 14.97f, 497.74f),
            Span("ϵ", "CMMI8", 7.97f, 96.47f, 3.43f, 494.92f),
            Span("x", "CMMI12", 11.96f, 102.38f, 6.65f, 497.74f),
        ];
        Assert.Contains(Rewrite(spans), t => t.Contains("=\\frac{1}{\\log_{\\epsilon}x}"));
    }

    [Fact]
    public void ReadALineOfPlusSignsBetweenFractionsAsTheirAxis()
    {
        List<OxTextSpan> spans =
        [
            Span("x", "CMMI12", 11.96f, 43.36f, 6.65f, 77.60f),
            Span("+ 1", "CMR12", 11.96f, 52.66f, 17.63f, 77.60f),
            Span("x", "CMMI12", 11.96f, 87.09f, 6.65f, 77.60f),
            Span("−", "CMSY10", 11.96f, 96.40f, 9.30f, 77.60f),
            Span("3", "CMR12", 11.96f, 108.35f, 5.86f, 77.60f),
            Span("x", "CMMI12", 11.96f, 131.02f, 6.65f, 77.60f),
            Span("+ 5", "CMR12", 11.96f, 140.32f, 17.62f, 77.60f),
            Span("1.", "CMBX12", 11.96f, 23.90f, 10.47f, 69.52f),
            Span("+", "CMR12", 11.96f, 74.14f, 9.11f, 69.52f),
            Span("+", "CMR12", 11.96f, 118.06f, 9.11f, 69.52f),
            Span(".", "CMR12", 11.96f, 159.14f, 3.25f, 69.52f),
            Span("2", "CMR12", 11.96f, 53.90f, 5.86f, 61.32f),
            Span("5", "CMR12", 11.96f, 97.73f, 5.85f, 61.32f),
            Span("10", "CMR12", 11.96f, 138.63f, 11.72f, 61.32f),
        ];
        Assert.Equal(["$$1.\\ \\frac{x+1}{2}+\\frac{x-3}{5}+\\frac{x+5}{10}.$$"], Rewrite(spans));
    }

    [Fact]
    public void ReadAFullSizeRowWrittenAsAScriptOfNothingApart()
    {
        List<OxTextSpan> spans =
        [
            Span("K", "CMMI9", 8.97f, 100.0f, 7.8f, 507.84f),
            Span("∗", "CMSY6", 5.98f, 107.8f, 3.8f, 511.5f),
            Span("[3361]", "CMR9", 8.97f, 112.0f, 18.0f, 507.84f),
            Span("3356", "CMR9", 8.97f, 140.0f, 18.43f, 514.11f),
            Span("+3", "CMR6", 5.98f, 158.43f, 9.24f, 518.03f),
            Span("−", "CMSY6", 5.98f, 158.43f, 5.75f, 511.83f),
            Span("7", "CMR6", 5.98f, 164.18f, 3.65f, 511.83f),
        ];
        Assert.Equal(["$$K^{*}[3361]$$", "$$3356_{-7}^{+3}$$"], Rewrite(spans));
    }

    [Fact]
    public void KeepARunOutOfAColumnHeadItCovers()
    {
        List<OxTextSpan> spans =
        [
            Span("a", "CMMI10", 9.96f, 315.10f, 5.27f, 168.64f),
            Span("3", "CMR7", 6.97f, 320.37f, 3.97f, 167.15f),
            Span("(", "CMR7", 6.97f, 304.34f, 3.11f, 154.82f),
            Span("1", "CMR7", 6.97f, 307.45f, 3.97f, 154.82f),
            Span("−", "CMSY7", 6.97f, 311.42f, 6.23f, 154.82f),
            Span("2", "CMR7", 6.97f, 317.65f, 3.98f, 154.82f),
            Span("α", "CMMI7", 6.97f, 321.62f, 5.18f, 154.82f),
            Span("F", "CMMI5", 4.98f, 326.80f, 4.32f, 153.82f),
            Span(")", "CMR7", 6.97f, 332.48f, 3.12f, 154.82f),
            Span("16", "CMR7", 6.97f, 316.00f, 7.95f, 146.56f),
        ];
        Assert.Equal(["$$a_{3}$$", "$$(1-2\\alpha_{F})$$", "16"], Rewrite(spans));
    }

    [Fact]
    public void LetANumeratorJoinItsRelationFromTheRight()
    {
        List<OxTextSpan> spans =
        [
            Span("(", "CMR10", 10.0f, 60.0f, 3.9f, 106.8f),
            Span("a", "CMMI10", 10.0f, 63.9f, 5.3f, 106.8f),
            Span(")", "CMR10", 10.0f, 69.2f, 3.9f, 106.8f),
            Span("−", "CMSY10", 10.0f, 75.3f, 7.8f, 106.8f),
            Span("b", "CMMI10", 10.0f, 85.3f, 4.3f, 106.8f),
            Span("c", "CMMI10", 10.0f, 76.0f, 6.0f, 93.2f),
            Span("=", "CMR10", 10.0f, 100.0f, 7.8f, 100.0f),
            Span("y", "CMMI10", 10.0f, 110.0f, 5.0f, 100.0f),
        ];
        Assert.Equal(["$$\\frac{(a)-b}{c}=y$$"], Rewrite(spans));
    }

    [Fact]
    public void StartANumeratorAfterTheExponentBeforeIt()
    {
        List<OxTextSpan> spans =
        [
            Span("(", "CMR10", 10.91f, 232.94f, 4.25f, 91.62f),
            Span("−", "CMSY10", 10.91f, 237.19f, 8.48f, 91.62f),
            Span("1)", "CMR10", 10.91f, 245.67f, 9.70f, 91.62f),
            Span("n", "CMMI8", 7.97f, 255.37f, 5.14f, 95.58f),
            Span("x", "CMMI10", 10.91f, 262.20f, 6.24f, 99.00f),
            Span("n", "CMMI8", 7.97f, 268.43f, 5.14f, 102.96f),
            Span("n", "CMMI10", 10.91f, 263.35f, 6.54f, 84.13f),
            Span("!", "CMR10", 10.91f, 269.89f, 3.03f, 84.13f),
        ];
        Assert.Equal(["$$(-1)^{n}\\frac{x^{n}}{n!}$$"], Rewrite(spans));
    }

    [Fact]
    public void KeepTwoNumbersAWideGapApartAsTwo()
    {
        List<OxTextSpan> spans =
        [
            Span("1", "CMR12", 11.96f, 100.0f, 5.86f, 82.18f),
            Span("3", "CMR12", 11.96f, 117.0f, 5.86f, 82.18f),
            Span("a", "CMMI12", 11.96f, 122.86f, 6.14f, 82.18f),
            Span("2", "CMR8", 7.97f, 129.0f, 4.23f, 86.51f),
        ];
        Assert.Equal(["$$1\\;3a^{2}$$"], Rewrite(spans));
    }

    [Fact]
    public void WriteTheDegreeOfARadical()
    {
        List<OxTextSpan> spans =
        [
            Span("y", "RRQMNM+CMMI12", 11.96f, 78.27f, 5.71f, 429.39f),
            Span("=", "TRYITZ+CMR12", 11.96f, 87.73f, 9.11f, 429.39f),
            Span("p", "QTXDXT+CMEX10", 11.96f, 100.80f, 11.96f, 439.37f),
            Span("3", "PXXQUV+CMR7", 6.97f, 103.47f, 3.97f, 436.0f),
            Span("x", "RRQMNM+CMMI12", 11.96f, 114.0f, 6.65f, 429.39f),
        ];
        Assert.Equal(["$$y=\\sqrt[3]{x}$$"], Rewrite(spans));
    }

    [Fact]
    public void WriteARadicalInsideANumerator()
    {
        List<OxTextSpan> spans =
        [
            Span("y", "RRQMNM+CMMI12", 11.96f, 78.27f, 5.71f, 429.39f),
            Span("=", "TRYITZ+CMR12", 11.96f, 87.73f, 9.11f, 429.39f),
            Span("p", "QTXDXT+CMEX10", 11.96f, 102.0f, 11.96f, 440.0f),
            Span("x", "RRQMNM+CMMI12", 11.96f, 114.0f, 6.65f, 437.0f),
            Span("2", "TRYITZ+CMR12", 11.96f, 105.0f, 5.85f, 421.0f),
        ];
        Assert.Equal(["$$y=\\frac{\\sqrt{x}}{2}$$"], Rewrite(spans));
    }

    [Fact]
    public void KeepTheScriptsOfARadicandInsideTheRadical()
    {
        List<OxTextSpan> spans =
        [
            Span("y", "RRQMNM+CMMI12", 11.96f, 78.27f, 5.71f, 429.39f),
            Span("=", "TRYITZ+CMR12", 11.96f, 87.73f, 9.11f, 429.39f),
            Span("p", "QTXDXT+CMEX10", 11.96f, 100.80f, 11.96f, 439.37f),
            Span("3", "PXXQUV+CMR7", 6.97f, 103.47f, 3.97f, 436.0f),
            Span("x", "RRQMNM+CMMI12", 11.96f, 114.0f, 6.65f, 429.39f),
            Span("2", "PXXQUV+CMR7", 6.97f, 121.0f, 3.97f, 433.5f),
        ];
        Assert.Equal(["$$y=\\sqrt[3]{x^{2}}$$"], Rewrite(spans));
    }

    [Fact]
    public void NestConsecutiveRadicals()
    {
        List<OxTextSpan> spans =
        [
            Span("y", "RRQMNM+CMMI12", 11.96f, 78.27f, 5.71f, 429.39f),
            Span("=", "TRYITZ+CMR12", 11.96f, 87.73f, 9.11f, 429.39f),
            Span("p", "QTXDXT+CMEX10", 11.96f, 100.80f, 11.96f, 439.37f),
            Span("p", "QTXDXT+CMEX10", 11.96f, 112.76f, 11.96f, 439.37f),
            Span("x", "RRQMNM+CMMI12", 11.96f, 124.72f, 6.65f, 429.39f),
        ];
        Assert.Equal(["$$y=\\sqrt{\\sqrt{x}}$$"], Rewrite(spans));
    }

    [Fact]
    public void ReadTheDegreeOfAWideRadicalByItsLeftEdge()
    {
        List<OxTextSpan> spans =
        [
            Span("y", "RRQMNM+CMMI12", 11.96f, 78.27f, 5.71f, 429.39f),
            Span("=", "TRYITZ+CMR12", 11.96f, 87.73f, 9.11f, 429.39f),
            Span("q", "QTXDXT+CMEX10", 11.96f, 100.8f, 20.0f, 439.37f),
            Span("3", "PXXQUV+CMR7", 6.97f, 103.47f, 3.97f, 436.0f),
            Span("x", "RRQMNM+CMMI12", 11.96f, 122.0f, 6.65f, 429.39f),
        ];
        Assert.Equal(["$$y=\\sqrt[3]{x}$$"], Rewrite(spans));
    }

    [Fact]
    public void TakeTheOperatorLineBetweenTwoFractionRowsAsTheAxis()
    {
        List<OxTextSpan> spans =
        [
            Span("a", "PDPVDU+CMMI12", 11.96f, 210.34f, 6.14f, 416.54f),
            Span("2", "GFCZPI+CMR8", 7.97f, 216.49f, 4.23f, 420.1f),
            Span("\u2212", "LKAHCF+CMSY10", 11.96f, 223.88f, 9.30f, 416.54f),
            Span(" 100", "FQBHCU+CMR12", 11.96f, 233.18f, 20.21f, 416.54f),
            Span("10.", "XULGOR+CMBX12", 11.96f, 184.16f, 17.19f, 408.45f),
            Span("a", "PDPVDU+CMMI12", 11.96f, 273.32f, 6.14f, 416.54f),
            Span(" \u2212", "LKAHCF+CMSY10", 11.96f, 279.47f, 11.95f, 416.54f),
            Span(" 3", "FQBHCU+CMR12", 11.96f, 291.42f, 8.51f, 416.54f),
            Span("\u00D7", "LKAHCF+CMSY10", 11.96f, 257.24f, 9.30f, 408.45f),
            Span(".", "FQBHCU+CMR12", 11.96f, 304.05f, 3.25f, 408.45f),
            Span("a", "PDPVDU+CMMI12", 11.96f, 216.20f, 6.14f, 400.25f),
            Span("2", "GFCZPI+CMR8", 7.97f, 222.34f, 4.23f, 403.8f),
            Span("\u2212", "LKAHCF+CMSY10", 11.96f, 229.73f, 9.30f, 400.25f),
            Span(" 9", "FQBHCU+CMR12", 11.96f, 239.03f, 8.51f, 400.25f),
            Span("a", "PDPVDU+CMMI12", 11.96f, 270.39f, 6.14f, 400.25f),
            Span(" \u2212", "LKAHCF+CMSY10", 11.96f, 276.54f, 11.95f, 400.25f),
            Span(" 10", "FQBHCU+CMR12", 11.96f, 288.49f, 14.36f, 400.25f),
        ];
        Assert.Equal(["$$10.\\ \\frac{a^{2}-100}{a^{2}-9}\\times\\frac{a-3}{a-10}.$$"], Rewrite(spans));
    }

    [Fact]
    public void ReadATallRadicalOverALetterAsThePlainGroup()
    {
        List<OxTextSpan> spans =
        [
            Span("y", "RRQMNM+CMMI12", 11.96f, 78.27f, 5.71f, 429.39f),
            Span("=", "TRYITZ+CMR12", 11.96f, 87.73f, 9.11f, 429.39f),
            Span("r", "QTXDXT+CMEX10", 11.96f, 100.8f, 11.96f, 439.37f),
            Span("x", "RRQMNM+CMMI12", 11.96f, 114.0f, 6.65f, 429.39f),
        ];
        Assert.Equal(["y", "=", "√", "x"], Rewrite(spans));
    }

    [Fact]
    public void KeepAnExponentThatEndsBeforeTheRadicalSign()
    {
        List<OxTextSpan> spans =
        [
            Span("z", "RRQMNM+CMMI12", 11.96f, 60.0f, 5.5f, 429.39f),
            Span("=", "TRYITZ+CMR12", 11.96f, 68.0f, 9.11f, 429.39f),
            Span("x", "RRQMNM+CMMI12", 11.96f, 80.0f, 6.65f, 429.39f),
            Span("2", "PXXQUV+CMR7", 6.97f, 87.0f, 3.97f, 433.5f),
            Span("p", "QTXDXT+CMEX10", 11.96f, 95.0f, 11.96f, 439.37f),
            Span("y", "RRQMNM+CMMI12", 11.96f, 107.0f, 5.71f, 429.39f),
        ];
        Assert.Equal(["$$z=x^{2}\\sqrt{y}$$"], Rewrite(spans));
    }

    [Fact]
    public void ReadADegreeHungOnTheGlyphBeforeTheSignAsThePlainGroup()
    {
        List<OxTextSpan> spans =
        [
            Span("z", "RRQMNM+CMMI12", 11.96f, 60.0f, 5.5f, 429.39f),
            Span("=", "TRYITZ+CMR12", 11.96f, 68.0f, 9.11f, 429.39f),
            Span("3", "TRYITZ+CMR12", 11.96f, 80.0f, 5.85f, 429.39f),
            Span("3", "PXXQUV+CMR7", 6.97f, 86.0f, 3.97f, 436.0f),
            Span("p", "QTXDXT+CMEX10", 11.96f, 88.0f, 11.96f, 439.37f),
            Span("y", "RRQMNM+CMMI12", 11.96f, 102.0f, 5.71f, 429.39f),
        ];
        Assert.Equal(["$$z=3^{{}_{3}p}y$$"], Rewrite(spans));
    }

    [Fact]
    public void NotCloseASmallRadicalAfterTheFirstTermOfItsRadicand()
    {
        List<OxTextSpan> spans =
        [
            Span("r", "RRQMNM+CMMI12", 11.96f, 60.0f, 5.0f, 429.39f),
            Span("=", "TRYITZ+CMR12", 11.96f, 68.0f, 9.11f, 429.39f),
            Span("p", "QTXDXT+CMEX10", 11.96f, 80.0f, 11.96f, 439.37f),
            Span("x", "RRQMNM+CMMI12", 11.96f, 92.0f, 6.65f, 429.39f),
            Span("2", "PXXQUV+CMR7", 6.97f, 99.0f, 3.97f, 433.5f),
            Span("+", "TRYITZ+CMR12", 11.96f, 105.0f, 9.11f, 429.39f),
            Span("y", "RRQMNM+CMMI12", 11.96f, 116.0f, 5.71f, 429.39f),
            Span("2", "PXXQUV+CMR7", 6.97f, 122.0f, 3.97f, 433.5f),
        ];
        Assert.Equal(["r", "=", "√", "x", "2", "+", "y", "2"], Rewrite(spans));
    }

    [Fact]
    public void ReadARadicalSignKeptAsSourceTextAsTheSign()
    {
        List<OxTextSpan> spans =
        [
            Span("Hence", "TRYITZ+CMR12", 11.96f, 20.0f, 30.0f, 429.39f),
            Span("=", "TRYITZ+CMR12", 11.96f, 56.0f, 9.11f, 429.39f),
            Span("p", "QTXDXT+CMEX10", 11.96f, 68.0f, 11.96f, 439.37f),
            Span("p ", "TRYITZ+CMR12", 11.96f, 140.0f, 8.0f, 429.39f),
        ];
        Assert.Equal(["Hence", "=", "√", "p "], Rewrite(spans));
    }

    [Fact]
    public void LeaveAPageWhoseExtensionGlyphsAreNotRadicalsUntouched()
    {
        List<OxTextSpan> spans =
        [
            Span("Let", "TRYITZ+CMR12", 11.96f, 60.0f, 18.0f, 429.39f),
            Span("P", "QTXDXT+CMEX10", 11.96f, 90.0f, 11.96f, 429.39f),
            Span("hold", "TRYITZ+CMR12", 11.96f, 120.0f, 22.0f, 429.39f),
        ];
        AssertUntouched(spans);
    }

    [Fact]
    public void TakeATextFontTimesBetweenTwoFractionRowsAsTheAxis()
    {
        List<OxTextSpan> spans =
        [
            Span("a", "PDPVDU+CMMI12", 11.96f, 210.34f, 6.14f, 416.54f),
            Span("2", "GFCZPI+CMR8", 7.97f, 216.49f, 4.23f, 420.1f),
            Span("\u2212", "LKAHCF+CMSY10", 11.96f, 223.88f, 9.30f, 416.54f),
            Span(" 100", "FQBHCU+CMR12", 11.96f, 233.18f, 20.21f, 416.54f),
            Span("10.", "XULGOR+CMBX12", 11.96f, 184.16f, 17.19f, 408.45f),
            Span("a", "PDPVDU+CMMI12", 11.96f, 273.32f, 6.14f, 416.54f),
            Span(" \u2212", "LKAHCF+CMSY10", 11.96f, 279.47f, 11.95f, 416.54f),
            Span(" 3", "FQBHCU+CMR12", 11.96f, 291.42f, 8.51f, 416.54f),
            Span("\u00D7", "FQBHCU+CMR12", 11.96f, 257.24f, 9.30f, 408.45f),
            Span(".", "FQBHCU+CMR12", 11.96f, 304.05f, 3.25f, 408.45f),
            Span("a", "PDPVDU+CMMI12", 11.96f, 216.20f, 6.14f, 400.25f),
            Span("2", "GFCZPI+CMR8", 7.97f, 222.34f, 4.23f, 403.8f),
            Span("\u2212", "LKAHCF+CMSY10", 11.96f, 229.73f, 9.30f, 400.25f),
            Span(" 9", "FQBHCU+CMR12", 11.96f, 239.03f, 8.51f, 400.25f),
            Span("a", "PDPVDU+CMMI12", 11.96f, 270.39f, 6.14f, 400.25f),
            Span(" \u2212", "LKAHCF+CMSY10", 11.96f, 276.54f, 11.95f, 400.25f),
            Span(" 10", "FQBHCU+CMR12", 11.96f, 288.49f, 14.36f, 400.25f),
        ];
        Assert.Equal(["$$10.\\ \\frac{a^{2}-100}{a^{2}-9}\\times\\frac{a-3}{a-10}.$$"], Rewrite(spans));
    }

    [Fact]
    public void KeepARadicalThatOverlapsTheGlyphAfterIt()
    {
        List<OxTextSpan> spans =
        [
            Span("y", "RRQMNM+CMMI12", 10.0f, 0.0f, 4.0f, 100.0f),
            Span("=", "TRYITZ+CMR12", 10.0f, 6.0f, 4.0f, 100.0f),
            Span("p", "QTXDXT+CMEX10", 10.0f, 12.0f, 10.0f, 100.0f),
            Span("x", "RRQMNM+CMMI12", 10.0f, 20.0f, 6.0f, 100.0f),
        ];
        Assert.Equal(["$$y=\\sqrt{x}$$"], Rewrite(spans));
    }

    [Fact]
    public void NotTakeAScriptAsTheArgumentOfATallRadical()
    {
        List<OxTextSpan> spans =
        [
            Span("y", "RRQMNM+CMMI12", 10.0f, 0.0f, 4.0f, 100.0f),
            Span("=", "TRYITZ+CMR12", 10.0f, 6.0f, 4.0f, 100.0f),
            Span("r", "QTXDXT+CMEX10", 10.0f, 12.0f, 10.0f, 100.0f),
            Span("t", "RRQMNM+CMMI12", 5.0f, 19.0f, 3.0f, 106.0f),
            Span("a", "RRQMNM+CMMI12", 10.0f, 24.0f, 6.0f, 106.0f),
            Span("b", "RRQMNM+CMMI12", 10.0f, 24.0f, 6.0f, 94.0f),
        ];
        Assert.Equal(["$$y=\\sqrt{\\frac{ta}{b}}$$"], Rewrite(spans));
    }

    [Fact]
    public void TakeATextFontDivisionBetweenTwoFractionRowsAsTheAxis()
    {
        List<OxTextSpan> spans =
        [
            Span("a", "PDPVDU+CMMI12", 11.96f, 210.34f, 6.14f, 416.54f),
            Span("2", "GFCZPI+CMR8", 7.97f, 216.49f, 4.23f, 420.1f),
            Span("\u2212", "LKAHCF+CMSY10", 11.96f, 223.88f, 9.30f, 416.54f),
            Span(" 100", "FQBHCU+CMR12", 11.96f, 233.18f, 20.21f, 416.54f),
            Span("10.", "XULGOR+CMBX12", 11.96f, 184.16f, 17.19f, 408.45f),
            Span("a", "PDPVDU+CMMI12", 11.96f, 273.32f, 6.14f, 416.54f),
            Span(" \u2212", "LKAHCF+CMSY10", 11.96f, 279.47f, 11.95f, 416.54f),
            Span(" 3", "FQBHCU+CMR12", 11.96f, 291.42f, 8.51f, 416.54f),
            Span("\u00F7", "FQBHCU+CMR12", 11.96f, 257.24f, 9.30f, 408.45f),
            Span(".", "FQBHCU+CMR12", 11.96f, 304.05f, 3.25f, 408.45f),
            Span("a", "PDPVDU+CMMI12", 11.96f, 216.20f, 6.14f, 400.25f),
            Span("2", "GFCZPI+CMR8", 7.97f, 222.34f, 4.23f, 403.8f),
            Span("\u2212", "LKAHCF+CMSY10", 11.96f, 229.73f, 9.30f, 400.25f),
            Span(" 9", "FQBHCU+CMR12", 11.96f, 239.03f, 8.51f, 400.25f),
            Span("a", "PDPVDU+CMMI12", 11.96f, 270.39f, 6.14f, 400.25f),
            Span(" \u2212", "LKAHCF+CMSY10", 11.96f, 276.54f, 11.95f, 400.25f),
            Span(" 10", "FQBHCU+CMR12", 11.96f, 288.49f, 14.36f, 400.25f),
        ];
        Assert.Equal(["$$10.\\ \\frac{a^{2}-100}{a^{2}-9}\\div\\frac{a-3}{a-10}.$$"], Rewrite(spans));
    }

    [Fact]
    public void NotCloseARadicandBeforeADecimalPoint()
    {
        List<OxTextSpan> spans =
        [
            Span("y", "RRQMNM+CMMI12", 11.96f, 60.0f, 5.71f, 429.39f),
            Span("=", "TRYITZ+CMR12", 11.96f, 68.0f, 9.11f, 429.39f),
            Span("p", "QTXDXT+CMEX10", 11.96f, 80.0f, 11.96f, 439.37f),
            Span("2", "TRYITZ+CMR12", 11.96f, 92.0f, 5.85f, 429.39f),
            Span(".", "RRQMNM+CMMI12", 11.96f, 98.0f, 3.25f, 429.39f),
            Span("5", "TRYITZ+CMR12", 11.96f, 102.0f, 5.85f, 429.39f),
        ];
        Assert.Equal(["y", "=", "√", "2", ".", "5"], Rewrite(spans));
    }

    [Fact]
    public void NotReadATallSignThatCarriesItsOwnScript()
    {
        List<OxTextSpan> spans =
        [
            Span("y", "RRQMNM+CMMI12", 10.0f, 0.0f, 4.0f, 100.0f),
            Span("=", "TRYITZ+CMR12", 10.0f, 6.0f, 4.0f, 100.0f),
            Span("r", "QTXDXT+CMEX10", 10.0f, 12.0f, 10.0f, 100.0f),
            Span("t", "RRQMNM+CMMI12", 5.0f, 12.0f, 4.0f, 106.0f),
            Span("a", "RRQMNM+CMMI12", 10.0f, 24.0f, 6.0f, 106.0f),
            Span("b", "RRQMNM+CMMI12", 10.0f, 24.0f, 6.0f, 94.0f),
        ];
        Assert.Equal(["$$y=r^{t}\\frac{a}{b}$$"], Rewrite(spans));
    }

    [Fact]
    public void TakeAProblemLabelLevelWithAFractionBarAsTheAxis()
    {
        List<OxTextSpan> spans =
        [
            Span("3", "TRYITZ+CMR12", 11.96f, 94.64f, 5.85f, 527.64f),
            Span("x", "RRQMNM+CMMI12", 11.96f, 100.50f, 6.65f, 527.64f),
            Span("2", "PSEHXM+CMR8", 7.97f, 107.15f, 4.23f, 531.75f),
            Span("+ 2", "TRYITZ+CMR12", 11.96f, 114.54f, 17.61f, 527.64f),
            Span("x", "RRQMNM+CMMI12", 11.96f, 132.15f, 6.65f, 527.64f),
            Span("+ 1", "TRYITZ+CMR12", 11.96f, 141.46f, 17.61f, 527.64f),
            Span("(15)", "TRYITZ+CMR12", 11.96f, 47.71f, 20.81f, 519.55f),
            Span(". ", "TRYITZ+CMR12", 11.96f, 179.35f, 6.24f, 519.55f),
            Span("(", "TRYITZ+CMR12", 11.96f, 75.57f, 4.55f, 511.35f),
            Span("x", "RRQMNM+CMMI12", 11.96f, 80.12f, 6.65f, 511.35f),
            Span("+ 2)(", "TRYITZ+CMR12", 11.96f, 89.43f, 26.72f, 511.35f),
            Span("x", "RRQMNM+CMMI12", 11.96f, 116.15f, 6.65f, 511.35f),
            Span("2", "PSEHXM+CMR8", 7.97f, 122.80f, 4.23f, 515.46f),
            Span("+", "TRYITZ+CMR12", 11.96f, 130.19f, 9.11f, 511.35f),
            Span("x", "RRQMNM+CMMI12", 11.96f, 141.95f, 6.65f, 511.35f),
            Span("+ 1)", "TRYITZ+CMR12", 11.96f, 151.26f, 22.16f, 511.35f),
            Span("2", "PSEHXM+CMR8", 7.97f, 173.42f, 4.23f, 515.46f),
        ];
        Assert.Equal(["$$(15)\\frac{3x^{2}+2x+1}{(x+2)(x^{2}+x+1)^{2}}.$$"], Rewrite(spans));
    }

    [Fact]
    public void NotHangAProblemLabelOnAFormulaAsAScript()
    {
        List<OxTextSpan> spans =
        [
            Span("(18)", "TRYITZ+CMR12", 11.96f, 232.69f, 20.81f, 477.56f),
            Span(".", "TRYITZ+CMR12", 11.96f, 338.92f, 3.25f, 477.56f),
            Span("(", "TRYITZ+CMR12", 11.96f, 260.55f, 4.55f, 469.36f),
            Span("x", "RRQMNM+CMMI12", 11.96f, 265.10f, 6.65f, 469.36f),
            Span("3", "PSEHXM+CMR8", 7.97f, 271.75f, 4.23f, 473.47f),
            Span("−", "CLCCHF+CMSY10", 11.96f, 279.14f, 9.30f, 469.36f),
            Span("8)(", "TRYITZ+CMR12", 11.96f, 291.10f, 14.96f, 469.36f),
            Span("x", "RRQMNM+CMMI12", 11.96f, 306.05f, 6.65f, 469.36f),
            Span("−", "CLCCHF+CMSY10", 11.96f, 315.36f, 9.30f, 469.36f),
            Span("2)", "TRYITZ+CMR12", 11.96f, 327.32f, 10.41f, 469.36f),
        ];
        AssertUntouched(spans);
    }

    [Fact]
    public void KeepAProblemLabelApartFromALeadingCoefficient()
    {
        List<OxTextSpan> spans =
        [
            Span("14.", "XULGOR+CMBX12", 11.96f, 184.16f, 13.19f, 400.0f),
            Span(" 16", "TRYITZ+CMR12", 11.96f, 201.34f, 12.36f, 400.0f),
            Span("c", "RRQMNM+CMMI12", 11.96f, 213.70f, 5.04f, 400.0f),
            Span("2", "GFCZPI+CMR8", 7.97f, 218.74f, 4.23f, 404.11f),
            Span(".", "TRYITZ+CMR12", 11.96f, 223.5f, 3.25f, 400.0f),
        ];
        Assert.Equal(["$$14.\\ 16c^{2}.$$"], Rewrite(spans));
    }

    [Fact]
    public void TakeTheOpeningBracketFromTheProseBeforeAnInlineFormula()
    {
        List<OxTextSpan> spans =
        [
            Span("Therefore (", "TRYITZ+CMR12", 11.96f, 40.0f, 54.0f, 400.0f),
            Span("x", "RRQMNM+CMMI12", 11.96f, 94.5f, 6.65f, 400.0f),
            Span(" + 3", "TRYITZ+CMR12", 11.96f, 101.2f, 20.0f, 400.0f),
            Span("y", "RRQMNM+CMMI12", 11.96f, 121.2f, 5.85f, 400.0f),
            Span(")", "TRYITZ+CMR12", 11.96f, 127.1f, 4.55f, 400.0f),
            Span("2", "GFCZPI+CMR8", 7.97f, 131.7f, 4.23f, 404.11f),
            Span(" is the square", "TRYITZ+CMR12", 11.96f, 140.0f, 70.0f, 400.0f),
        ];
        Assert.Contains("$(x+3y)^{2}$", string.Join('|', Rewrite(spans)));
    }

    [Fact]
    public void NotHangASignOnAScriptAcrossASmallerBaseRowGlyph()
    {
        List<OxTextSpan> spans =
        [
            Span("x", "RRQMNM+CMMI12", 11.96f, 100.0f, 6.0f, 700.0f),
            Span("i", "CMMI8", 7.97f, 106.5f, 3.0f, 698.0f),
            Span("y", "CMMI8", 7.97f, 110.0f, 4.0f, 700.0f),
            Span("+", "CMR6", 5.98f, 113.5f, 5.6f, 700.0f),
        ];
        Assert.Equal(["$$x_{i}y+$$"], Rewrite(spans));
    }

    [Fact]
    public void WriteADegreeOfARadicalOverAMultiGlyphRadicand()
    {
        List<OxTextSpan> spans =
        [
            Span("y", "RRQMNM+CMMI12", 11.96f, 78.27f, 5.71f, 429.39f),
            Span("=", "TRYITZ+CMR12", 11.96f, 87.73f, 9.11f, 429.39f),
            Span("p", "QTXDXT+CMEX10", 11.96f, 100.80f, 11.96f, 439.37f),
            Span("3", "PXXQUV+CMR7", 6.97f, 103.47f, 3.97f, 436.0f),
            Span("log", "TRYITZ+CMR12", 11.96f, 112.76f, 14.96f, 429.39f),
            Span("x", "RRQMNM+CMMI12", 11.96f, 133.79f, 6.65f, 429.39f),
            Span(".", "TRYITZ+CMR12", 11.96f, 143.77f, 3.25f, 429.39f),
        ];
        Assert.Equal(["$$y=\\sqrt[3]{\\log x}.$$"], Rewrite(spans));
    }

    [Fact]
    public void WriteAFractionSetAtASuperscriptHeight()
    {
        List<OxTextSpan> spans =
        [
            Span("x", "RRQMNM+CMMI12", 11.96f, 105.00f, 6.65f, 429.39f),
            Span("1", "PXXQUV+CMR7", 6.97f, 112.00f, 3.97f, 437.06f),
            Span("3", "PXXQUV+CMR7", 6.97f, 112.00f, 3.97f, 430.68f),
        ];
        Assert.Equal(["$$x^{\\frac{1}{3}}$$"], Rewrite(spans));
    }

    [Fact]
    public void SplitARowAtAWordBetweenItsFormulas()
    {
        List<OxTextSpan> spans =
        [
            Span("a", "RRQMNM+CMMI12", 10.0f, 100.0f, 5.0f, 700.0f),
            Span("=", "TRYITZ+CMR12", 10.0f, 106.0f, 7.8f, 700.0f),
            Span("b", "RRQMNM+CMMI12", 10.0f, 114.0f, 5.0f, 700.0f),
            Span("2", "CMR7", 7.0f, 119.0f, 4.0f, 704.0f),
            Span("and", "TRYITZ+CMR12", 10.0f, 126.0f, 20.0f, 700.0f),
            Span("c", "RRQMNM+CMMI12", 10.0f, 149.0f, 5.0f, 700.0f),
            Span("=", "TRYITZ+CMR12", 10.0f, 155.0f, 7.8f, 700.0f),
            Span("d", "RRQMNM+CMMI12", 10.0f, 163.0f, 5.0f, 700.0f),
            Span("2", "CMR7", 7.0f, 168.0f, 4.0f, 704.0f),
        ];
        Assert.Equal(["$a=b^{2}$", "and", "$c=d^{2}$"], Rewrite(spans));
    }

    [Fact]
    public void KeepADecimalPointInsideADegreeRadical()
    {
        List<OxTextSpan> spans =
        [
            Span("y", "RRQMNM+CMMI12", 11.96f, 78.27f, 5.71f, 429.39f),
            Span("=", "TRYITZ+CMR12", 11.96f, 87.73f, 9.11f, 429.39f),
            Span("p", "QTXDXT+CMEX10", 11.96f, 100.80f, 11.96f, 439.37f),
            Span("3", "PXXQUV+CMR7", 6.97f, 103.47f, 3.97f, 436.0f),
            Span("1", "TRYITZ+CMR12", 11.96f, 112.76f, 5.85f, 429.39f),
            Span(".", "TRYITZ+CMR12", 11.96f, 118.61f, 3.25f, 429.39f),
            Span("25", "TRYITZ+CMR12", 11.96f, 121.86f, 9.0f, 429.39f),
        ];
        Assert.Equal(["$$y=\\sqrt[3]{1.25}$$"], Rewrite(spans));
    }

    [Fact]
    public void KeepASentencePointOutsideADegreeRadical()
    {
        List<OxTextSpan> spans =
        [
            Span("y", "RRQMNM+CMMI12", 11.96f, 78.27f, 5.71f, 429.39f),
            Span("=", "TRYITZ+CMR12", 11.96f, 87.73f, 9.11f, 429.39f),
            Span("p", "QTXDXT+CMEX10", 11.96f, 100.80f, 11.96f, 439.37f),
            Span("3", "PXXQUV+CMR7", 6.97f, 103.47f, 3.97f, 436.0f),
            Span("x", "RRQMNM+CMMI12", 11.96f, 112.76f, 6.65f, 429.39f),
            Span(".", "TRYITZ+CMR12", 11.96f, 120.0f, 3.25f, 429.39f),
        ];
        Assert.Equal(["$$y=\\sqrt[3]{x}.$$"], Rewrite(spans));
    }

    [Fact]
    public void KeepTheWordSpacesInsideOneRunOfAFractionPart()
    {
        List<OxTextSpan> spans =
        [
            Span("Participant Rate", "ABCDEF+CambriaMath", 11.0f, 100.0f, 85.5f, 700.0f),
            Span("=", "ABCDEF+CambriaMath", 11.0f, 188.5f, 5.5f, 700.0f),
            Span("students reaching proficiency", "ABCDEF+CambriaMath", 8.0f, 200.0f, 112.8f, 708.0f),
            Span("number of students tested", "ABCDEF+CambriaMath", 8.0f, 200.0f, 95.2f, 692.0f),
        ];
        Assert.Equal(["$$Participant\\ Rate=\\frac{students\\ reaching\\ proficiency}{number\\ of\\ students\\ tested}$$"], Rewrite(spans));
    }

    [Fact]
    public void PlainTextWritesAFormulaBetweenDollarsWithItsScriptWhereItWasDrawn()
    {
        // The page's reading holds the exponent on its base's baseline.
        List<OxTextSpan> spans = [Span("Let", "CMR10", 10, 100, 14, 700), Span("x", "CMMI10", 10, 118, 5.7f, 700), Span("2", "CMR7", 7, 123.7f, 4, 700)];
        var drawn = new Dictionary<(float X, float Y, float Size), float> { [(123.7f, 700f, 7f)] = 703.6f };
        Assert.Equal(["Let", "$x^{2}$"], PdfMathLatex.RewriteForPlainText(spans, drawn).Select(s => s.Text));
        List<OxTextSpan> prose = [Span("Let", "Times", 10, 100, 14, 700)];
        Assert.Same(prose, PdfMathLatex.RewriteForPlainText(prose, drawn));
    }
}
