using System.Text;
using XRay.Content.Core;
using XRay.Content.Extractors;
using XRay.Content.Internal.Markup;
using XRay.Content.Rendering;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

public class MarkupNotebookTests
{
    private const string Png = "iVBORw0KGgo=";

    private static InternalDocument Notebook(string cells, ExtractionConfig? config = null) => new JupyterExtractor().Extract(
        Encoding.UTF8.GetBytes("{\"cells\":[" + cells + "],\"metadata\":{},\"nbformat\":4,\"nbformat_minor\":5}"),
        "application/x-ipynb+json", config ?? new ExtractionConfig());

    private static InternalDocument Markdown(string text, ExtractionConfig? config = null) =>
        new MarkdownExtractor().Extract(Encoding.UTF8.GetBytes(text), "text/markdown", config ?? new ExtractionConfig());

    private static string[] Texts(InternalDocument doc) => doc.Elements.Where(e => e.Text.Length > 0).Select(e => e.Text).ToArray();

    [Theory]
    [InlineData("\u001b[31mred\u001b[0m", "red")]
    [InlineData(" 33%|###  | 1/3\r100%|#####| 3/3\ndone\r\n", "100%|#####| 3/3\ndone\n")]
    [InlineData("abcdef\rXY", "XYcdef")]
    [InlineData("中文字\rAB", "AB文字")]
    [InlineData("中文\rA", "A 文")]
    [InlineData("ab\rA中", "A中")]
    [InlineData("e\u0301x\rAB", "AB")]
    [InlineData("ab\u0301\rX\ncd", "Xb\u0301\ncd")]
    [InlineData("one\n\u009b1\nm two\r\nthree", "one\n two\nthree")]
    [InlineData("\u001b]8;;http://a\u001b\\link\u001b]8;;\a!", "link!")]
    [InlineData("a\r\nb\r\n 1%\r50%\r\nc", "a\nb\n50%\nc")]
    [InlineData("\u001b[", "")]
    public void TerminalTextIsWhatATerminalShows(string text, string shown) => Assert.Equal(shown, TerminalText.Render(text));

    [Fact]
    public void OutputsAreReadAsTerminalText()
    {
        var doc = Notebook("""
            {"cell_type":"code","source":"x","outputs":[
              {"output_type":"stream","text":"1%\r2%"},
              {"output_type":"execute_result","data":{"text/plain":"\u001b[1mbold\u001b[0m"}},
              {"output_type":"error","ename":"E","evalue":"v","traceback":["\u001b[0;31mline\u001b[0m"]}]}
            """);
        Assert.Equal(["x", "2%", "bold", "Error (E): v\nTraceback:\nline"], Texts(doc));
    }

    [Fact]
    public void ImagesInOutputsAndAttachmentsAreListed()
    {
        string cells = """
            {"cell_type":"markdown","source":"See ![moon](attachment:m.png)","attachments":{"m.png":{"image/png":"PNG"},"n.txt":{"text/plain":"a"}}},
            {"cell_type":"code","source":"x","metadata":{"language":"r"},"outputs":[{"output_type":"display_data","data":{"image/png":"PNG","image/svg+xml":"<svg/>"}}]}
            """.Replace("PNG", Png);
        var doc = Notebook(cells);
        Assert.Equal(["png", "png", "svg"], doc.Images.Select(i => i.Format));
        Assert.All(doc.Images, i => Assert.NotEmpty(i.Data));
        Assert.Contains("Notebook cell 0 attachment: m.png", Texts(doc));
        Assert.Contains("n.txt", Assert.Single(doc.ProcessingWarnings).Message);
        Assert.Contains("```r", MarkdownRenderer.Render(doc));
    }

    [Theory]
    [InlineData("hide-input", "out")]
    [InlineData("remove_output", "in")]
    [InlineData("hide-cell", "")]
    [InlineData("other", "in,out")]
    public void TagsHideParts(string tag, string expected)
    {
        string cell = """{"cell_type":"code","source":"in","metadata":{"tags":["TAG"]},"outputs":[{"output_type":"stream","text":"out"}]}""".Replace("TAG", tag);
        Assert.Equal(expected, string.Join(",", Texts(Notebook(cell))));
        Assert.Equal("in,out", string.Join(",", Texts(Notebook(cell, new ExtractionConfig { ApplyNotebookCellTags = false }))));
    }

    [Theory]
    [InlineData(JupyterCellRendering.Source, "in")]
    [InlineData(JupyterCellRendering.Outputs, "out")]
    public void ACallerChoosesSourceOrOutputs(JupyterCellRendering rendering, string expected) => Assert.Equal([expected], Texts(Notebook(
        """{"cell_type":"code","source":"in","outputs":[{"output_type":"stream","text":"out"}]}""",
        new ExtractionConfig { JupyterCellRendering = rendering })));

    [Fact]
    public void SavedExpressionsAreInTheText() => Assert.Equal(["a is 42, b is {eval}b"], Texts(Notebook("""
        {"cell_type":"markdown","source":"a is {eval}`a`, b is {eval}`b`","metadata":{"user_expressions":[
          {"expression":"a","result":{"status":"ok","data":{"text/plain":"42"}}},
          {"expression":"b","result":{"status":"error","data":{"text/plain":"no"}}}]}}
        """)));

    [Fact]
    public void MystDirectivesAreTheBlocksTheyName()
    {
        var doc = Markdown("""
            (start)=
            # Title

            :::{warning} Don't *do* it
            Body with {ref}`the title <start>`.
            :::

            ```{math}
            :label: eq
            a = b
            ```

            ```{figure} a.png
            :alt: Alt
            Caption
            ```

            ```{unknown}
            kept
            ```
            """);
        Assert.Equal("start", doc.Elements[0].Anchor);
        var admonition = doc.Elements.Single(e => e.Kind.Tag == ElementKindTag.Admonition);
        Assert.Equal("warning", admonition.Attributes!["kind"]);
        Assert.Equal("Don't *do* it", admonition.Attributes["title"]);
        Assert.Contains("Body with the title.", Texts(doc));
        Assert.Equal("eq", doc.Elements.Single(e => e.Kind.Tag == ElementKindTag.Formula).Anchor);
        Assert.Contains("[Image: Alt (a.png)]", Texts(doc));
        Assert.Contains("Caption", Texts(doc));
        Assert.Equal("kept", doc.Elements.Single(e => e.Kind.Tag == ElementKindTag.Code).Text);
    }

    [Fact]
    public void AMystNotebookIsANotebook()
    {
        var doc = Markdown("---\ntitle: T\nkernelspec:\n  name: python3\n  language: python\n---\n# H\n\n"
            + "```{code-cell} ipython3\n:tags: [hide-output]\nprint(1)\n```\n\ntext\n");
        Assert.Equal(["H", "print(1)", "text"], Texts(doc));
        Assert.Equal("T", doc.Metadata.Title);
        Assert.Equal(3, doc.Metadata.Additional["cell_count"].GetInt32());
        Assert.Contains("```ipython3", MarkdownRenderer.Render(doc));
    }

    [Theory]
    [InlineData(":::{note}\n")]
    [InlineData("```{note}\n")]
    [InlineData("{ref}`")]
    [InlineData("::::{note}\n:::{tip}\n")]
    [InlineData("(a)=\n")]
    public void RepeatedDirectivesAreReadInBoundedTime(string unit)
    {
        var time = System.Diagnostics.Stopwatch.StartNew();
        // Quoting 64 nested admonitions may reach the limit on produced text instead.
        try { Markdown(string.Concat(Enumerable.Repeat(unit, 20_000))); }
        catch (SecurityException) { }
        Assert.True(time.Elapsed.TotalSeconds < 20, $"{time.Elapsed}");
    }
}
