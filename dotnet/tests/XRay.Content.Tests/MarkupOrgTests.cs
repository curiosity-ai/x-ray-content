using System.Text;
using XRay.Content.Core;
using XRay.Content.Extractors;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

public class MarkupOrgTests
{
    private static InternalDocument Doc(string org) =>
        new OrgExtractor().Extract(Encoding.UTF8.GetBytes(org), "text/x-org", new ExtractionConfig());

    private static (ElementKindTag, string)[] Elements(string org) => Doc(org).Elements.Select(e => (e.Kind.Tag, e.Text)).ToArray();

    [Fact]
    public void FixedWidthLinesAreAnExampleBlock()
    {
        Assert.Equal([(ElementKindTag.Paragraph, "Output:"), (ElementKindTag.Code, "$ ls\n  a.txt\n\ndone"), (ElementKindTag.Paragraph, "After.")],
            Elements("Output:\n: $ ls\n:   a.txt\n:\n: done\nAfter.\n"));
        Assert.Equal([ElementKindTag.ListStart, ElementKindTag.ListItem, ElementKindTag.Code, ElementKindTag.ListItem, ElementKindTag.ListEnd],
            Elements("- one\n  : code\n- two\n").Select(e => e.Item1));
    }

    [Theory]
    [InlineData("* TODO [#A] Ship it :work:", "Ship it")]
    [InlineData("* [#12] Ship it", "Ship it")]
    [InlineData("* [#65] Ship it", "[#65] Ship it")]
    [InlineData("* [#A]Ship it", "[#A]Ship it")]
    public void HeadingsDropPriorityCookies(string org, string heading) => Assert.Equal((ElementKindTag.Heading, heading), Elements(org)[0]);

    [Fact]
    public void CommentsAreNotText()
    {
        Assert.Equal([(ElementKindTag.Paragraph, "A"), (ElementKindTag.Paragraph, "#tag b")],
            Elements("# note\nA\n# note\n#+begin_comment\nhidden\n#+END_COMMENT\n#tag b\n"));
        Assert.Contains(Elements("#+BEGIN_COMMENT\nkept\n"), e => e.Item2.Contains("kept"));
    }

    [Fact]
    public void CaptionsAndNamesAttachToTheNextTable()
    {
        var table = Doc("Text\n\n#+CAPTION: Totals\n#+CAPTION: by year\n#+NAME: tab\n| a | b |\n").Elements.Single(e => e.Kind.Tag == ElementKindTag.Table);
        Assert.Equal("Totals by year", table.Attributes!["caption"]);
        Assert.Equal("tab", table.Anchor);
        Assert.Null(Doc("#+CAPTION: x\ntext\n| a |\n").Elements.Single(e => e.Kind.Tag == ElementKindTag.Table).Attributes);
    }

    [Fact]
    public void AnIncludeIsReported() => Assert.Contains("ch1.org", Assert.Single(Doc("Text\n\n#+INCLUDE: \"ch1.org\"\n").ProcessingWarnings).Message);

    [Theory]
    [InlineData("[[")]
    [InlineData("[[a]] ")]
    [InlineData("[[a][b]] ")]
    [InlineData("*a ")]
    [InlineData("#+BEGIN_COMMENT\n")]
    public void RepeatedMarkupIsReadInLinearTime(string unit)
    {
        var time = System.Diagnostics.Stopwatch.StartNew();
        Doc("x " + string.Concat(Enumerable.Repeat(unit, 200_000)));
        Assert.True(time.Elapsed.TotalSeconds < 10, $"{time.Elapsed}");
    }
}
