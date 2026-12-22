using System.Text;
using XRay.Content.Core;
using XRay.Content.Internal.MathMarkup;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

public class MarkupMathTests
{
    private static string Latex(string body) => MathMl.ConvertMathmlStrToLatex($"<math>{body}</math>").Trim();

    [Theory]
    [InlineData("<mmultiscripts><mi>C</mi><mprescripts/><mn>6</mn><mn>14</mn></mmultiscripts>", "{}_{6}^{14}C")]
    [InlineData("<mmultiscripts><mi>R</mi><mi>i</mi><none/><none/><mi>j</mi></mmultiscripts>", "R_{i}{}^{j}")]
    [InlineData("<munderover><mo>&#x2211;</mo><mi>a</mi><mi>b</mi></munderover>", "\\sum_{a}^{b}")]
    [InlineData("<munderover><mo>&#x222B;</mo><mi>a</mi><mi>b</mi></munderover>", "\\int\\limits_{a}^{b}")]
    [InlineData("<munder><mi>lim</mi><mi>n</mi></munder>", "\\lim_{n}")]
    [InlineData("<munderover><mi>x</mi><mi>a</mi><mi>b</mi></munderover>", "\\overset{b}{\\underset{a}{x}}")]
    [InlineData("<mover><mi>x</mi><mo>&#xAF;</mo></mover>", "\\bar{x}")]
    [InlineData("<mover accent='false'><mi>x</mi><mo>&#xAF;</mo></mover>", "\\overset{\\bar{}}{x}")]
    [InlineData("<mover><mrow><mi>x</mi><mi>y</mi></mrow><mo>&#xAF;</mo></mover>", "\\overline{xy}")]
    [InlineData("<munder><mo movablelimits='false'>&#x2211;</mo><mi>a</mi></munder>", "\\sum\\limits_{a}")]
    [InlineData("<mi>sin</mi><mo>&#x2061;</mo><mi>x</mi>", "sin x")]
    [InlineData("<mfenced><mi>a</mi><mo>&#x2062;</mo><mi>b</mi></mfenced>", "\\left(a b\\right)")]
    public void PresentationMathIsWrittenAsTex(string mathMl, string expected) => Assert.Equal(expected, Latex(mathMl));

    [Theory]
    [InlineData(@"\(x\)", "x")]
    [InlineData("$$$$", "")]
    [InlineData("$$", "$$")]
    [InlineData("$a$ and $b$", "$a$ and $b$")]
    public void DelimitersComeOff(string source, string expected) => Assert.Equal(expected, MathMl.StripMathDelimiters(source));

    [Theory]
    [InlineData("mrow")]
    [InlineData("mover")]
    [InlineData("msup")]
    [InlineData("set")]
    public void DeeplyNestedMathIsReadInTime(string element)
    {
        const int depth = 20_000;
        string open = string.Concat(Enumerable.Repeat($"<{element}>", depth)), close = string.Concat(Enumerable.Repeat($"</{element}>", depth));
        Assert.Contains("x", Latex(open + "<mi>x</mi>" + close));
    }

    private static ExtractedDocument Jats(string body, OutputFormat? format = null) => Assert.Single(new Extractor().Extract(
        ExtractInput.FromBytes(Encoding.UTF8.GetBytes($"<article><body>{body}</body></article>"), "application/x-jats+xml"),
        new ExtractionConfig { OutputFormat = format ?? OutputFormat.Plain }).Results);

    [Fact]
    public void JatsInlineMarkupStaysInItsWord()
    {
        Assert.Equal("The CO2 level (in x)", Jats("<p>The CO<sub>2</sub> level\n   (<italic> in </italic>x)</p>").Content.Trim().Replace("( ", "("));
        Assert.Contains("H<sub>2</sub>O", Jats("<p>H<sub>2</sub>O</p>", OutputFormat.Markdown).Content);
        Assert.Contains("CO2 uptake", Jats("<sec><title>CO<sub>2</sub> uptake</title></sec>").Content);
    }

    [Fact]
    public void JatsRowsOutsideHeadAndBodyAreRead()
    {
        var table = Assert.Single(Jats("<table><tr><td>a</td><td>b</td></tr><tfoot><tr><td>c</td><td>d</td></tr></tfoot></table>").Tables!);
        Assert.Equal(["c", "d"], table.Cells[1]);
    }
}
