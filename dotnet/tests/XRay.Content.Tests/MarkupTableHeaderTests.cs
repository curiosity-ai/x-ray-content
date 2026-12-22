using System.Text;
using System.Text.Json;
using XRay.Content.Core;
using XRay.Content.Rendering;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>The declared header row of a table (upstream <c>types/tables.rs</c>).</summary>
public class MarkupTableHeaderTests
{
    private static Table Grid(params string[][] rows) => new() { Cells = rows.Select(r => r.ToList()).ToList() };

    private static ExtractedDocument Extract(string text, string mime, OutputFormat format) =>
        new Extractor().Extract(ExtractInput.FromBytes(Encoding.UTF8.GetBytes(text), mime),
            new ExtractionConfig { OutputFormat = format, IncludeDocumentStructure = true }).Results[0];

    [Fact]
    public void AHeaderIsDeclaredByColumnsNamingTheFirstRow()
    {
        var table = Grid(["A", "B"], ["1", "2"]);
        Assert.False(table.HasHeaderRow);

        table.Columns = ["A", " B "];
        Assert.True(table.HasHeaderRow);

        table.Columns = ["A", "C"];
        Assert.False(table.HasHeaderRow);

        table.Columns = ["A"];
        Assert.False(table.HasHeaderRow);

        table.Columns = ["A", "B"];
        table.HasHeader = false;
        Assert.False(table.HasHeaderRow);
    }

    [Fact]
    public void ARowOfEmptyLabelsIsNotAHeader()
    {
        var table = Grid(["", ""], ["1", "2"]);
        table.Columns = ["", ""];
        Assert.False(table.HasHeaderRow);
    }

    [Fact]
    public void HasHeaderIsWrittenToJsonOnlyWhenFalse()
    {
        var table = Grid(["A"]);
        Assert.DoesNotContain("has_header", JsonSerializer.Serialize(table));

        table.HasHeader = false;
        string json = JsonSerializer.Serialize(table);
        Assert.Contains("\"has_header\":false", json);
        Assert.False(JsonSerializer.Deserialize<Table>(json)!.HasHeader);
        Assert.True(JsonSerializer.Deserialize<Table>("{\"cells\":[[\"A\"]]}")!.HasHeader);
    }

    [Fact]
    public void ACellLineBreakBecomesBrInMarkdownAndASpaceInDjot()
    {
        var cells = Grid(["A", "B"], ["one\r\ntwo", "x|y"]).Cells;
        Assert.Equal("| A | B |\n| --- | --- |\n| one<br>two | x\\|y |\n", RenderCommon.RenderTableMarkdown(cells));
        Assert.Contains("| one two |", RenderCommon.RenderTableDjot(cells));
    }

    [Fact]
    public void AnnotatedCellsKeepTheirPlainTextAndAreRenderedWithTheirScripts()
    {
        var table = Grid(["x2", "H2O"], ["1", "2"]);
        table.CellAnnotations =
        [
            new() { Row = 0, Col = 0, Annotation = new() { Start = 1, End = 2, Kind = new() { Which = AnnotationKind.Tag.Superscript } } },
            new() { Row = 0, Col = 1, Annotation = new() { Start = 1, End = 2, Kind = new() { Which = AnnotationKind.Tag.Subscript } } },
        ];
        var doc = new InternalDocument { SourceFormat = "docx" };
        doc.PushTable(table);
        doc.PushElement(new InternalElement { Kind = ElementKind.Table(0) });

        Assert.Contains("x<sup>2</sup>", HtmlRenderer.Render(doc));
        Assert.Contains("H<sub>2</sub>O", HtmlRenderer.Render(doc));
        Assert.Contains("x2 H2O", PlainRenderer.Render(doc));
    }

    [Fact]
    public void HtmlWritesThOnlyForADeclaredHeader()
    {
        const string bare = "<table><tr><td>a</td><td>b</td></tr><tr><td>c</td><td>d</td></tr></table>";
        const string headed = "<table><tr><th>a</th><th>b</th></tr><tr><td>c</td><td>d</td></tr></table>";

        Assert.Equal("<table>\n<tbody>\n<tr>\n<td>a</td>\n<td>b</td>\n</tr>\n<tr>\n<td>c</td>\n<td>d</td>\n</tr>\n</tbody>\n</table>\n",
            Extract(bare, "text/html", OutputFormat.Html).Content);
        string html = Extract(headed, "text/html", OutputFormat.Html).Content;
        Assert.Contains("<thead>\n<tr><th>a</th><th>b</th></tr>\n</thead>", html);
        Assert.Contains("<tbody>\n<tr><td>c</td><td>d</td></tr>\n</tbody>", html);
    }

    [Fact]
    public void AnHtmlTableKeepsItsSpansInHtmlOutputAndInTheStructure()
    {
        const string source = "<table><tr><th>k</th><th>v</th></tr><tr><td rowspan=2>a</td><td>1</td></tr><tr><td>2</td></tr></table>";
        var result = Extract(source, "text/html", OutputFormat.Html);
        Assert.Contains("<td rowspan=\"2\">a</td>", result.Content);

        var grid = result.Document!.Nodes.Select(n => n.Content.Grid).First(g => g is not null)!;
        Assert.Contains(grid.Cells, c => c is { Content: "a", RowSpan: 2, IsHeader: false });
        Assert.Contains(grid.Cells, c => c is { Content: "k", IsHeader: true });
    }

    [Fact]
    public void ARowHeaderColumnLeavesMarkdownWithAnEmptyHeaderRowWhenTheFirstRowIsData()
    {
        const string source = "<table><tr><td>a</td><td>1</td></tr><tr><th>b</th><td>2</td></tr></table>";
        var result = Extract(source, "text/html", OutputFormat.Markdown);
        Assert.False(result.Tables[0].HasHeader);
        Assert.StartsWith("|", result.Tables[0].Markdown);
        Assert.Contains("|  |  |\n| --- | --- |\n| a | 1 |", result.Tables[0].Markdown);
    }

    [Fact]
    public void ATypstHeaderCallDeclaresTheHeaderWhereverItIsWritten()
    {
        const string source = "#table(\n  columns: 2,\n  [1], [2],\n  // table.header()\n  table.header([A], [B]),\n)\n";
        var table = Extract(source, "application/x-typst", OutputFormat.Markdown).Tables[0];
        Assert.Equal(["A", "B"], table.Columns!);
        Assert.Equal(["A", "B"], table.Cells[0]);
        Assert.True(table.HasHeaderRow);
    }

    [Fact]
    public void ATypstTableWithoutAHeaderCallHasNoHeader()
    {
        const string source = "#table(\n  columns: 2,\n  [table.header()], [value],\n  [Alice], [30],\n)\n";
        var result = Extract(source, "application/x-typst", OutputFormat.Markdown);
        Assert.False(result.Tables[0].HasHeader);
        Assert.Null(result.Tables[0].Columns);
        Assert.Contains("|  |  |\n| --- | --- |\n| table.header() | value |", result.Content);
    }
}
