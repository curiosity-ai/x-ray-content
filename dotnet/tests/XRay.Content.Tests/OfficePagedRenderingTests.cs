using XRay.Content.Core;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>Lists and quotes that cross a page in <see cref="ExtractionConfig.RenderPagesInOutputFormat"/>.</summary>
public sealed class OfficePagedRenderingTests
{
    private static List<string> Pages(Action<InternalDocumentBuilder> build, OutputFormat? format = null)
    {
        var builder = new InternalDocumentBuilder("docx");
        build(builder);
        return Derive.DeriveExtractionResult(builder.Build(), includeDocumentStructure: false, format ?? OutputFormat.Markdown,
            htmlOutput: null, renderPagesInOutputFormat: true).Pages!.Select(p => p.FormattedContent!.Trim()).ToList();
    }

    private static void Item(InternalDocumentBuilder b, string text, uint page, bool ordered = true) =>
        b.PushListItem(text, ordered, new(), page, null);

    [Fact]
    public void AnOrderedListGoesOnCountingOnTheNextPage()
    {
        void Build(InternalDocumentBuilder b)
        {
            b.PushList(true);
            Item(b, "one", 1);
            Item(b, "two", 1);
            Item(b, "three", 2);
            b.PushList(true);
            Item(b, "inner", 2);
            Item(b, "inner two", 3);
            b.EndList();
            Item(b, "four", 3);
            b.EndList();
            b.PushList(true);
            Item(b, "other", 3);
            b.EndList();
        }

        var markdown = Pages(Build);

        Assert.Equal("1. one\n2. two", markdown[0]);
        Assert.StartsWith("3. three", markdown[1], StringComparison.Ordinal);
        Assert.Contains("   1. inner", markdown[1], StringComparison.Ordinal);
        Assert.Equal("2. inner two\n\n<!-- end list -->\n\n4. four\n\n<!-- end list -->\n\n1. other", markdown[2]);
        Assert.Contains("<ol start=\"3\">", Pages(Build, OutputFormat.Html)[1], StringComparison.Ordinal);
    }

    [Fact]
    public void AQuoteIsAQuoteOnEveryPageItIsOn()
    {
        var pages = Pages(b =>
        {
            b.PushQuoteStart();
            b.PushParagraph("a", new(), 1, null);
            b.PushParagraph("b", new(), 2, null);
            b.PushQuoteEnd();
            b.PushParagraph("c", new(), 2, null);
        });

        Assert.Equal(["> a", "> b\n\nc"], pages);
    }
}
