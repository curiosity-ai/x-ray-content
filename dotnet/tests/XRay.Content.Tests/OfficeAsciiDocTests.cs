using System.Text;
using XRay.Content.Core;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>AsciiDoc tables, breaks, numbered items and inline macros.</summary>
public sealed class OfficeAsciiDocTests
{
    private static ExtractedDocument Read(string source, OutputFormat? format = null, SecurityLimits? limits = null) =>
        OfficeTestFiles.Extract(Encoding.UTF8.GetBytes(source), "text/asciidoc", format ?? OutputFormat.Plain, limits);

    private static string Grid(string source) => string.Join("/", Assert.Single(Read(source).Tables).Cells.Select(r => string.Join(",", r)));

    [Theory]
    [InlineData("[cols=3]\n|===\n|a\n|b\n|c\n|d\n|===", "a,b,c/d")]
    [InlineData("[cols=\"1;2\"]\n|===\n|a\n|b\n|c\n|===", "a,b/c")]
    [InlineData("[cols=\"2*,1\"]\n|===\n|a\n|b\n|c\n|===", "a,b,c")]
    [InlineData("[cols=\"2147483647*,2147483647*\"]\n|===\n|a |b\n|===", "a,b")]
    [InlineData("[cols=99999999999]\n|===\n|a |b\n|===", "a/b")]
    public void ColumnsAreCounted(string source, string expected) => Assert.Equal(expected, Grid(source));

    [Theory]
    [InlineData("|===\n|a |b |c\n3+|wide\n|d |e |f\n|===", "a,b,c/wide,,/d,e,f")]
    [InlineData("|===\n|a |b\n.2+|tall |1\n|2\n|===", "a,b/tall,1/,2")]
    [InlineData("|===\n|a 2+|b\nh|c 2*|d\n|===", "a,b,/c,d,d")]
    [InlineData("|===\n|a \\| b |c\n|===", "a | b,c")]
    [InlineData("|===\n|a |b\nmore | of b\n|===", "a,b more | of b")]
    [InlineData("|===\n|C 1+1 |b\n|===", "C 1+1,b")]
    public void CellSpecifiersPlaceTheCells(string source, string expected) => Assert.Equal(expected, Grid(source));

    [Fact]
    public void SpansAndCopiesStopAtTheCellLimit()
    {
        var limits = new SecurityLimits { MaxTableCells = 10 };
        var copies = Read("|===\n1000000*|a\n|===\n", limits: limits);
        var span = Read("|===\n1000000.1000000+|a |b\n|===\n", limits: limits);
        var rows = Read("|===\n" + string.Concat(Enumerable.Repeat("|a |b\n", 9)) + "|===\n\nAfter\n", limits: limits);

        Assert.Equal(10, copies.Tables[0].Cells.Sum(r => r.Count));
        Assert.Equal([["a", "b"]], span.Tables[0].Cells);
        Assert.Equal(5, rows.Tables[0].Cells.Count);
        Assert.Contains("After", rows.Content, StringComparison.Ordinal);
        foreach (var result in new[] { copies, span, rows })
            Assert.Contains(result.ProcessingWarnings, w => w.Message.Contains("10-cell limit", StringComparison.Ordinal));
    }

    [Fact]
    public void BreaksAreNotText()
    {
        var doc = OfficeTestFiles.Extract(Encoding.UTF8.GetBytes("One\n\n<<<\n\n'''\n\nTwo\n<<<\n"), "text/asciidoc", OutputFormat.Plain);

        Assert.Equal("One\n\n\nTwo <<<", doc.Content.Trim());
    }

    [Fact]
    public void NumberedItemsKeepTheirNumber()
    {
        string text = Read("3. third\n4. fourth\nwraps\n\nIt began in\n2024. Then it grew.\n\n14. März 2024\n").Content;

        Assert.Equal(["3. third", "4. fourth wraps", "It began in 2024. Then it grew.", "14. März 2024"],
            text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0));
    }

    [Theory]
    [InlineData("see <<sec>> and <<sec,the section>>", "see sec and the section")]
    [InlineData("see xref:sec[] and xref:a.adoc[A]", "see sec and A")]
    [InlineData("a +++*b*+++ pass:[_c_] pass:q,a[{v}] pass:[{v}] {v}", "a *b* _c_ 1 {v} 1")]
    [InlineData("\\*not bold* \\{v}", "*not bold* {v}")]
    [InlineData("bypass:[x] 1 << 2 >> 3 <<a b>>", "bypass:[x] 1 << 2 >> 3 <<a b>>")]
    [InlineData("one +\ntwo\nthree", "one\ntwo three")]
    public void InlineMacrosShowTheirText(string line, string expected) =>
        Assert.Equal(expected, Read(":v: 1\n\n" + line + "\n").Content.Trim());

    [Fact]
    public void AnnotationsCountUtf8BytesAfterAMacro()
    {
        string markdown = Read("é <<x,ü>> *bold* https://a.b[é]\n", OutputFormat.Markdown).Content;

        Assert.Equal("é ü **bold** [é](https://a.b)", markdown.Trim());
    }

    [Theory]
    [InlineData("stem:[")]
    [InlineData("<<")]
    [InlineData("link:")]
    [InlineData("+++a ")]
    [InlineData("xref:a[ ")]
    [InlineData("*a _b `c ")]
    [InlineData("http://a[ ")]
    public void UnfinishedMacrosAreReadOnce(string macro)
    {
        string source = string.Concat(Enumerable.Repeat(macro, 200_000));
        var watch = System.Diagnostics.Stopwatch.StartNew();

        Read(source);

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"took {watch.Elapsed}");
    }

    [Fact]
    public void AttributeValuesCountTowardsTheTextLimit()
    {
        string source = ":v: " + new string('x', 5000) + "\n\n" + string.Concat(Enumerable.Repeat("{v}", 5000));
        var result = OfficeTestFiles.Run(Encoding.UTF8.GetBytes(source), "text/asciidoc", OutputFormat.Plain,
            new SecurityLimits { MaxContentSize = 1_000_000 });

        Assert.Empty(result.Errors);
        var doc = Assert.Single(result.Results);
        Assert.InRange(doc.Content.Length, 1, 1_000_100);
        Assert.Contains(doc.ProcessingWarnings, w => w.Message.Contains("max_content_size"));
    }
}
