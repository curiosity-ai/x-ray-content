using System.Text;
using XRay.Content.Core;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>The pages of a document that flows, given by a layout engine (<see cref="ExtractionConfig.PageTexts"/>).</summary>
public sealed class PageTextsTests
{
    private static ExtractedDocument Extract(string markdown, params string[] pageTexts) =>
        Assert.Single(new Extractor(Registry.RegisterDefaults()).Extract(
            ExtractInput.FromBytes(Encoding.UTF8.GetBytes(markdown), "text/markdown"),
            new ExtractionConfig { OutputFormat = OutputFormat.Markdown, RenderPagesInOutputFormat = true, PageTexts = pageTexts }).Results);

    private static string[] Pages(ExtractedDocument document) =>
        document.Pages!.Select(p => (p.FormattedContent ?? "").ReplaceLineEndings("\n").Trim()).ToArray();

    [Fact]
    public void EveryElementIsOnThePageItsTextIsOn()
    {
        var document = Extract("# Alpha\n\nFirst words.\n\n## Beta\n\n- one item\n- two items\n",
            "Alpha\nFirst words.", "Beta\n• one item\n• two items");

        Assert.Equal(new[] { 1u, 2u }, document.Pages!.Select(p => p.PageNumber));
        Assert.Equal("# Alpha\n\nFirst words.", Pages(document)[0]);
        Assert.StartsWith("## Beta", Pages(document)[1]);
        Assert.Contains("two items", Pages(document)[1]);
        Assert.Equal(2u, document.Metadata.Pages!.TotalCount);
    }

    [Fact]
    public void AParagraphIsCutWhereItsPageEndsAndTheDocumentKeepsItWhole()
    {
        const string text = "The quick brown fox jumps over the lazy dog while **eleven bold wizards** watch.";
        var document = Extract(text, "The quick brown fox jumps over", "the lazy dog while eleven bold wizards watch.");

        Assert.Equal(new[] { "The quick brown fox jumps over", "the lazy dog while **eleven bold wizards** watch." }, Pages(document));
        Assert.Equal(text, document.Content.Trim());
    }

    [Fact]
    public void ATableIsCutBetweenRowsAndItsHeaderRepeated()
    {
        var document = Extract("| Name | Size |\n| --- | --- |\n| apple | small |\n| melon | large |\n",
            "Name Size apple small", "melon large");

        Assert.DoesNotContain("melon", Pages(document)[0]);
        Assert.Contains("| Name | Size |", Pages(document)[1]);
        Assert.Contains("| melon | large |", Pages(document)[1]);
        Assert.DoesNotContain("apple", document.Pages![1].Content);
        Assert.Single(document.Tables);
    }

    /// <summary>The cells of a tall row run side by side: the page order has the start of both before the end of either.</summary>
    [Fact]
    public void ARowTallerThanAPageIsCutInItsCells()
    {
        var document = Extract("| Left | Right |\n| --- | --- |\n| red orange yellow green | north east south west |\n",
            "Left Right red orange north east", "yellow green south west");

        Assert.Contains("| red orange | north east |", Pages(document)[0]);
        Assert.Contains("| yellow green | south west |", Pages(document)[1]);
    }

    [Fact]
    public void WordsOnlyOneSideHasDisplaceNothing()
    {
        var document = Extract("Opening sentence here.\n\n$$x^2 + y^2$$\n\nClosing remark there.",
            "Watermark Opening sentence here.", "Closing remark there. Footer");

        Assert.Contains("Opening", Pages(document)[0]);
        Assert.Contains("Closing", Pages(document)[1]);
        Assert.Equal(1, Pages(document).Count(p => p.Contains("y^2")));
    }

    /// <summary>No word occurs once, so only the order of all of them says where the break is.</summary>
    [Fact]
    public void RepeatedWordsAreTold()
    {
        var document = Extract("yes no\n\nyes yes\n\nno no\n\nyes no", "yes no yes yes", "no no yes no");

        Assert.Equal(new[] { "yes no\n\nyes yes", "no no\n\nyes no" }, Pages(document));
    }

    [Fact]
    public void ABlankPageIsAPageAllTheSame()
    {
        var document = Extract("Before it.\n\nAfter this.", "Before it.", "", "After this.");

        Assert.Equal(3, document.Pages!.Count);
        Assert.Contains("After this.", Pages(document)[2]);
    }

    [Fact]
    public void ANoteIsOnThePageThatCitesIt()
    {
        var document = Extract("Claim one[^a].\n\nClaim two stands alone.\n\n[^a]: Proof of it.", "Claim one1.", "Claim two stands alone.\n1 Proof of it.");

        Assert.Contains("Proof of it.", Pages(document)[0]);
        Assert.DoesNotContain("Proof of it.", Pages(document)[1]);
    }

    [Fact]
    public void PagesOfAnotherDocumentAreReported()
    {
        var document = Extract("Something about gardening and tools.", "Quarterly results of shipping company.");

        Assert.Contains(document.ProcessingWarnings, w => w.Source == "page_texts");
        Assert.Contains("gardening", string.Concat(Pages(document)));
    }

    [Fact]
    public void WithoutPageTextsNothingChanges()
    {
        var document = Assert.Single(new Extractor(Registry.RegisterDefaults()).Extract(
            ExtractInput.FromBytes("# Alpha\n\nText."u8.ToArray(), "text/markdown"),
            new ExtractionConfig { OutputFormat = OutputFormat.Markdown, RenderPagesInOutputFormat = true }).Results);

        Assert.Null(document.Pages);
    }
}
