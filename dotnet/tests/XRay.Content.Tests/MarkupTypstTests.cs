using System.Text;
using XRay.Content.Core;
using XRay.Content.Extractors;
using XRay.Content.Internal.Markup;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

public class MarkupTypstTests
{
    private static InternalDocument Doc(string typst) =>
        new TypstExtractor().Extract(Encoding.UTF8.GetBytes(typst), "text/x-typst", new ExtractionConfig());

    [Theory]
    [InlineData("a // b\nc", "a \nc")]
    [InlineData("a\n  // b\nc", "a\nc")]
    [InlineData("a\r\n// b\r\nc", "a\r\nc")]
    [InlineData("a /* b /* c */ d */ e", "a e")]
    [InlineData("see https://a.example/b // c", "see https://a.example/b ")]
    [InlineData("`a // b` // c", "`a // b` ")]
    [InlineData("```c\n// b\n```\n// c\nd", "```c\n// b\n```\nd")]
    [InlineData("#let u = \"http://a\" // b\nc", "#let u = \"http://a\" \nc")]
    [InlineData("\"x // y\"", "\"x ")]
    [InlineData("#f(\"a//b\", [see http://c // d\n]) \"x\" // y", "#f(\"a//b\", [see http://c \n]) \"x\" ")]
    [InlineData("$ a \"//\" b // c\n$ d", "$ a \"//\" b \n$ d")]
    [InlineData("#if x [a] else { \"//\" } say \"hi // b\"", "#if x [a] else { \"//\" } say \"hi ")]
    [InlineData(@"\// a", @"\// a")]
    public void CommentsAreRemovedOnlyWhereTheyAreComments(string source, string expected) =>
        Assert.Equal(expected, TypstComments.Strip(source));

    [Fact]
    public void AFigureWithATableHasTheTable()
    {
        var doc = Doc("#figure(\n  #table(columns: 2, table.header([A], [B]), [1], [2]),\n  caption: [Totals],\n)\n");
        Assert.Equal([["A", "B"], ["1", "2"]], Assert.Single(doc.Tables).Cells);
        Assert.Equal("Totals", doc.Elements[^1].Text);
    }

    [Theory]
    [InlineData(@"5 \* 3 \#1 \u{1F600} \u{zz}", "5 * 3 #1 \U0001F600 \\u{zz}")]
    [InlineData("*b* #link(\"https://a\")[c] `d`", "b c d")]
    public void EscapesAreTheirCharacters(string typst, string text) => Assert.Equal(text, Assert.Single(Doc(typst).Elements).Text);

    [Fact]
    public void AnIncludeIsReported() => Assert.Contains("ch1.typ", Assert.Single(Doc("#include \"ch1.typ\"\n").ProcessingWarnings).Message);

    [Theory]
    [InlineData("#link(\"a")]
    [InlineData("#link(\"a\")[")]
    [InlineData("#cite(<")]
    [InlineData("keywords:(")]
    [InlineData("*a ")]
    [InlineData("/*")]
    [InlineData("//\n")]
    [InlineData("#f([")]
    [InlineData("[")]
    [InlineData("`` ")]
    [InlineData("```` ``` ")]
    public void RepeatedMarkupIsReadInLinearTime(string unit)
    {
        var time = System.Diagnostics.Stopwatch.StartNew();
        Doc("x " + string.Concat(Enumerable.Repeat(unit, 100_000)) + " // a");
        Assert.True(time.Elapsed.TotalSeconds < 10, $"{time.Elapsed}");
    }
}
