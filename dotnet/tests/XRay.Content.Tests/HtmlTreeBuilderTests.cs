using System.Text;
using XRay.Content.Internal.Html;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>The tree a page is read into: the HTML standard's rules for omitted, discarded and misnested tags.</summary>
public class HtmlTreeBuilderTests
{
    private static string Tree(string html)
    {
        var sb = new StringBuilder();
        foreach (var child in HtmlDom.Parse(html).Children) Write(child);
        return sb.ToString();

        void Write(HNode node)
        {
            if (node.Tag is null) { sb.Append(node.Text); return; }
            sb.Append(node.Tag).Append('(');
            foreach (var child in node.Children) Write(child);
            sb.Append(')');
        }
    }

    [Theory]
    [InlineData("<p>a<p>b", "p(a)p(b)")]
    [InlineData("<ul><li>a<li>b</ul>", "ul(li(a)li(b))")]
    [InlineData("<dl><dt>a<dd>b<dt>c</dl>", "dl(dt(a)dd(b)dt(c))")]
    [InlineData("<table><tr><td>a<td>b<tr><td>c</table>", "table(tr(td(a)td(b))tr(td(c)))")]
    [InlineData("<select><option>a<option>b</select>", "select(option(a)option(b))")]
    public void AnOmittedEndTagIsImplied(string html, string expected) => Assert.Equal(expected, Tree(html));

    [Theory]
    [InlineData("<p>a<div>b</div></p>", "p(a)div(b)p()")]
    [InlineData("<div>a</p>b</div>", "div(ap()b)")]
    [InlineData("<table><tr><td>a</center>b</td></tr></table>", "table(tr(td(ab)))")]
    [InlineData("<h1>a</h2>b", "h1(a)b")]
    [InlineData("<div><span>a</div>b", "div(span(a))b")]
    public void AnEndTagClosesOnlyWhatIsInScope(string html, string expected) => Assert.Equal(expected, Tree(html));

    [Theory]
    [InlineData("<p><b>a<i>b</b>c</i></p>", "p(b(ai(b))i(c))")]
    [InlineData("<b>a<p>b</b>c</p>", "b(a)p(b(b)c)")]
    [InlineData("<p><b>a</p><p>c</p>", "p(b(a))p(b(c))")]
    public void MisnestedFormattingIsReopened(string html, string expected) => Assert.Equal(expected, Tree(html));

    [Fact]
    public void ALinkEndsWhereTheNextOneStarts() =>
        Assert.Equal("p(a(x)a(y))", Tree("<p><a href=1>x<a href=2>y</a></p>"));

    [Fact]
    public void TextInATableOutsideACellStandsBeforeIt() =>
        Assert.Equal("xtable(tr(td(a)))", Tree("<table>x<tr><td>a</td></tr></table>"));

    [Fact]
    public void AFormInAFormIsNotOpened() =>
        Assert.Equal("form(ab)", Tree("<form>a<form>b</form>"));

    [Fact]
    public void ManyUnclosedFormattingElementsStayBounded()
    {
        var html = new StringBuilder();
        for (int i = 0; i < 20_000; i++) html.Append("<p><b><i>x");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var root = HtmlDom.Parse(html.ToString());
        Assert.InRange(clock.ElapsedMilliseconds, 0, 10_000);
        Assert.InRange(HtmlDom.Depth(root), 1, HtmlToMarkdown.MaxDepth + 1);
    }

    [Theory]
    [InlineData("<a href=\"/x\" aria-label=\"Home\"><span></span></a>", "[Home](/x)")]
    [InlineData("<a href=\"/x\" title=\"Go\"></a>", "[Go](/x \"Go\")")]
    [InlineData("<a href=\"/x\" aria-label=\"Home\">Start</a>", "[Start](/x)")]
    public void ALinkWithoutTextIsNamedByItsLabel(string html, string expected) =>
        Assert.Equal(expected, HtmlToMarkdown.Convert($"<p>{html}</p>").Trim());
}
