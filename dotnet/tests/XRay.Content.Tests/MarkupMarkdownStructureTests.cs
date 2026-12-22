using System.Text;
using Xunit;
using XRay.Content.Core;
using XRay.Content.Types;

namespace XRay.Content.Tests;

/// <summary>List nesting, footnotes, inline images and front matter of Markdown sources.</summary>
public class MarkupMarkdownStructureTests
{
    private static ExtractedDocument Extract(string text, OutputFormat? format = null, string mime = "text/markdown") =>
        new Extractor().Extract(ExtractInput.FromBytes(Encoding.UTF8.GetBytes(text), mime),
            new ExtractionConfig { OutputFormat = format ?? OutputFormat.Plain, IncludeDocumentStructure = true }).Results[0];

    private static string Markdown(string text) => Extract(text, OutputFormat.Markdown).Content;

    [Fact]
    public void ANestedListKeepsItsItemsInOrderAndItsLevels()
    {
        const string source = "- one\n  - inner a\n  - inner b\n- two\n";
        Assert.Equal("one\ninner a\ninner b\ntwo", Extract(source).Content);
        Assert.Equal("- one\n  - inner a\n  - inner b\n- two\n", Markdown(source));
    }

    [Fact]
    public void TextAfterANestedListStaysInItsItem()
    {
        string plain = Extract("- one\n\n  - inner\n\n  after\n- two\n").Content;
        Assert.Equal(new[] { "one", "inner", "after", "two" }, plain.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public void AnItemThatHoldsACodeBlockKeepsItsTextBeforeIt()
    {
        string plain = Extract("1. run\n\n   ```sh\n   make\n   ```\n\n   then wait\n2. stop\n").Content;
        Assert.Equal(new[] { "run", "make", "then wait", "stop" },
            plain.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim()));
    }

    [Fact]
    public void PlainTextMarksFootnotesWhereTheyStandAndListsThemAfterTheBody()
    {
        const string source = "# Title[^t]\n\nFirst claim.[^a] More.\n\n- item[^b]\n\n[^a]: Note A.\n[^b]: Note B.\n[^t]: Note T.\n[^x]: Unused.\n";
        Assert.Equal(
            "Title[^1]\nFirst claim. More.[^2]\n\nitem[^3]\n\n[^2]: Note A.\n\n[^3]: Note B.\n\n[^1]: Note T.\n\nUnused.",
            Extract(source).Content);
    }

    [Fact]
    public void AnImageInsideAParagraphReadsAsItsAlternativeTextThere()
    {
        Assert.Equal("See the logo here.", Extract("See ![the logo](logo.png) here.\n").Content);
        Assert.Equal("alt only", Extract("![alt only](a.png)\n").Content);
        Assert.Contains(Extract("See ![the logo](logo.png) here.\n").Uris!, uri => uri.Url == "logo.png" && uri.Kind == XRay.Content.Types.UriKind.Image);
    }

    [Fact]
    public void FrontMatterIsMetadataAndNotBodyText()
    {
        var yaml = Extract("---\ntitle: Report\ndraft: true\n---\n\nBody.\n");
        Assert.Equal("Report", yaml.Metadata.Title);
        Assert.Equal("Body.", yaml.Content);
        var toml = Extract("+++\ntitle = \"Post\"\n+++\nBody.\n");
        Assert.Equal("Post", toml.Metadata.Title);
        Assert.Equal("Body.", toml.Content);
    }

    [Fact]
    public void FrontMatterThatNeverClosesIsReported()
    {
        var result = Extract("---\ntitle: Report\n\nBody.\n");
        Assert.Contains(result.ProcessingWarnings, warning => warning.Source == "frontmatter");
        Assert.Contains("Body.", result.Content);
    }

    [Fact]
    public void InternalRenderingAttributesDoNotReachTheDocumentStructure()
    {
        var result = Extract("See ![the logo](logo.png) here.\n");
        Assert.DoesNotContain("xberg:internal", System.Text.Json.JsonSerializer.Serialize(result.Document));
    }
}
