using System.Text;
using XRay.Content.Core;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

public class MarkupLatexTests
{
    private static ExtractedDocument Extract(string body, OutputFormat? format = null, string preamble = "") =>
        Assert.Single(new Extractor().Extract(
            ExtractInput.FromBytes(Encoding.UTF8.GetBytes(preamble + "\\begin{document}\n" + body + "\n\\end{document}\n"), "application/x-latex"),
            new ExtractionConfig { OutputFormat = format ?? OutputFormat.Plain }).Results);

    [Theory]
    [InlineData(@"Schr\""odinger", "Schrödinger")]
    [InlineData(@"Erd\H{o}s and Fran\c cois", "Erdős and François")]
    [InlineData(@"Stra\ss e, {\o}re, na\""{\i}ve", "Straße, øre, naïve")]
    [InlineData(@"see~Fig. 1 at \url{http://a.b/~me}", "see\u00a0Fig. 1 at http://a.b/~me")]
    [InlineData(@"math $\bar{x}_{\c c}$ stays", @"math $\bar{x}_{\c c}$ stays")]
    [InlineData(@"\textbf{a \{ b} c", "a { b c")]
    public void SymbolsAreDecoded(string source, string expected) => Assert.Equal(expected, Extract(source).Content.Trim());

    [Fact]
    public void WrappedSourceLinesAreOneParagraph() =>
        Assert.Equal("one two three\n\nfour", Extract("one\ntwo % note\n% whole line\nth%\nree\n\nfour").Content.Trim());

    [Fact]
    public void ReferencesStayInPlace()
    {
        var doc = Extract("As shown in \\cite{knuth} and \\ref{fig}.");
        Assert.Equal("As shown in knuth and fig.", doc.Content.Trim());
    }

    [Fact]
    public void AHeadingTitleMayWrap()
    {
        string markdown = Extract("\\section{A long\n  title}\ntext", OutputFormat.Markdown).Content;
        Assert.Contains("# A long title\n\ntext", markdown);
    }

    [Fact]
    public void ATitleKeepsNoCommands()
    {
        var doc = Extract("x", preamble: "\\title{On \\emph{Things}\\thanks{a grant} \\\\[2ex] Now}\n\\author{A \\and B}\n");
        Assert.Equal("On Things Now", doc.Metadata.Title);
        Assert.Equal("A, B", doc.Metadata.CreatedBy);
    }

    [Fact]
    public void WhatIsLeftOutIsReported()
    {
        var doc = Extract("\\input{chapter1}\n\\begin{figure}\n\\caption{c}\n\\end{figure}");
        Assert.Contains(doc.ProcessingWarnings, w => w.Message.Contains("\\input{chapter1}"));
        Assert.Contains(doc.ProcessingWarnings, w => w.Message.Contains("without \\includegraphics"));
    }

    [Theory]
    [InlineData("\\textbf{")]
    [InlineData("\\begin{a}\n")]
    [InlineData("\\begin{itemize}\n\\item x\n")]
    [InlineData("\\footnote{a}")]
    [InlineData("\\verb|\\a[")]
    [InlineData("\\section{a\n")]
    [InlineData("\\ref{")]
    public void RepeatedConstructsAreReadInTime(string part)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Extract(string.Concat(Enumerable.Repeat(part, 20_000)));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), watch.Elapsed.ToString());
    }
}
