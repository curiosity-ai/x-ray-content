using System.Text;
using XRay.Content.Core;
using XRay.Content.Extractors;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

public class MarkupFictionBookTests
{
    private static InternalDocument Read(string body, SecurityLimits? limits = null) => new FictionBookExtractor().Extract(
        Encoding.UTF8.GetBytes($"<FictionBook xmlns:l=\"http://www.w3.org/1999/xlink\">{body}</FictionBook>"),
        "application/x-fictionbook+xml", new ExtractionConfig { SecurityLimits = limits ?? new SecurityLimits() });

    [Fact]
    public void ANoteReferenceDoesNotSplitItsParagraph()
    {
        var doc = Read("<body><p>brown <strong>fox</strong><a l:href=\"#n1\">1</a> jumps.</p></body>" +
            "<body name=\"notes\"><section id=\"n1\"><title><p>1</p></title><p>Vulpes.</p></section>" +
            "<section id=\"n2\"><title><p>Sources</p></title><p>None.</p></section></body>");
        Assert.Equal(["brown fox jumps.", "1", "Vulpes.", "Sources None."], doc.Elements.Select(e => e.Text));
        Assert.Equal(ElementKindTag.FootnoteRef, doc.Elements[1].Kind.Tag);
        Assert.Single(doc.Elements[0].Annotations);
    }

    [Fact]
    public void TheDocumentIsReadWithinItsLimits()
    {
        Assert.Equal(new string('a', 100), Read("<body><p>" + new string('a', 200) + "</p></body>", new SecurityLimits { MaxContentSize = 100 }).Elements[^1].Text);
        Assert.Throws<SecurityException>(() => Read("<body>" + string.Concat(Enumerable.Repeat("<section>", 50)) + "</body>", new SecurityLimits { MaxNestingDepth = 20, MaxXmlDepth = 20 }));
        var cut = Read("<body><table><tr><td>a</td><td>b</td></tr></table></body>", new SecurityLimits { MaxTableCells = 1 });
        Assert.Equal("a", Assert.Single(Assert.Single(cut.Tables).Cells)[0]);
        Assert.Contains("max_table_cells", Assert.Single(cut.ProcessingWarnings).Message);
    }

    [Fact]
    public void ALargeEmbeddedPictureIsNotCountedAsText() =>
        Assert.Single(Read("<body><p>text</p></body><binary id=\"c\">" + new string('A', 2 << 20) + "</binary>").Elements);
}
