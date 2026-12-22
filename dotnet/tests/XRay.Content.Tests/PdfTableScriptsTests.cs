using XRay.Content.Internal.Pdf;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Layout;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>Raised and lowered marks of PDF table cells, found again in the cell text.</summary>
public sealed class PdfTableScriptsTests
{
    private static OxTextSpan Span(string text, float x, float width, float y, float size = 10) => new()
    {
        Text = text, FontName = "Times", FontSize = size, Bbox = new OxRect(x, y, width, size),
    };

    private static Table Annotated(List<OxTextSpan> page, params List<string>[] rows)
    {
        var table = new Table { Cells = [.. rows], PageNumber = 1, BoundingBox = new BoundingBox { X0 = 90, Y0 = 600, X1 = 400, Y1 = 720 } };
        PdfTableScripts.Annotate(table, [PdfTableScripts.Of(page)]);
        return table;
    }

    private static List<(uint Row, uint Col, uint Start, uint End, AnnotationKind.Tag Kind)> Marks(Table table) =>
        table.CellAnnotations?.ConvertAll(a => (a.Row, a.Col, a.Annotation.Start, a.Annotation.End, a.Annotation.Kind.Which)) ?? [];

    [Fact]
    public void AMarkThatFollowsItsBaseInACellIsAnnotated()
    {
        List<OxTextSpan> page =
        [
            Span("Área (m", 100, 40, 700), Span("2", 140.2f, 3.5f, 704, 6.5f), Span(")", 144, 3, 700),
            Span("CO", 100, 14, 680), Span("2", 114, 3.5f, 678, 6.5f),
        ];
        var table = Annotated(page, ["Área (m2 )", "x2"], ["CO2", "2"]);
        Assert.Equal(
            [(0u, 0u, 8u, 9u, AnnotationKind.Tag.Superscript), (1u, 0u, 2u, 3u, AnnotationKind.Tag.Subscript)], Marks(table));
    }

    [Fact]
    public void TextTheTableSpellsMoreOftenThanThePageRaisesItIsLeftPlain()
    {
        List<OxTextSpan> page = [Span("Model", 100, 30, 700), Span("3", 130, 3.5f, 704, 6.5f), Span("Model3", 100, 36, 680)];
        Assert.Empty(Marks(Annotated(page, ["Model3"], ["Model3"])));
        Assert.Single(Marks(Annotated(page, ["Model3"], ["Model 4"])));
    }

    [Fact]
    public void AMarkReadAsItsOwnWordOrDrawnOutsideTheTableIsLeftPlain()
    {
        List<OxTextSpan> page = [Span("2023", 100, 20, 700), Span("e", 121, 3.5f, 704, 6.5f), Span("Notes", 100, 25, 300), Span("1", 125, 3, 304, 6.5f)];
        Assert.Empty(Marks(Annotated(page, ["2023 e", "Notes1"])));
    }

    [Fact]
    public void ATableContinuedOnTheNextPageKeepsTheMarksOfBoth()
    {
        TableCellAnnotation At(uint row) => new() { Row = row, Col = 1, Annotation = new TextAnnotation { Start = 1, End = 2, Kind = AnnotationKind.Bold } };
        var head = new Table { Cells = [["a", "b1"], ["c", "d"]], CellAnnotations = [At(0)] };
        var tail = new Table { Cells = [["e", "f1"]], CellAnnotations = [At(0)] };
        Assert.Equal([0u, 2u], PdfTableScripts.Joined(head, tail)!.Select(a => a.Row));
    }
}
