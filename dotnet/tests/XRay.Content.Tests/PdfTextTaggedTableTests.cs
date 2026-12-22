using System.Linq;
using System.Text;
using XRay.Content.Core;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>Tables declared by the structure tree (xberg-native-pdf <c>structure/table_extractor.rs</c>).</summary>
public class PdfTextTaggedTableTests
{
    // Object 3 is the page; the cells are written without rules, on lines and columns too uneven to detect.
    private static ExtractedDocument Extract(string[][] rows, string head, string cell, string markInfo = "", string roles = "")
    {
        var content = new StringBuilder("BT /F1 10 Tf 72 740 Td (A sentence above the table.) Tj ET ");
        var tree = new StringBuilder();
        int mcid = 0;
        for (int r = 0; r < rows.Length; r++)
        {
            tree.Append("<</Type/StructElem/S/TR/K[");
            for (int c = 0; c < rows[r].Length; c++, mcid++)
            {
                content.Append($"/P<</MCID {mcid}>>BDC BT /F1 10 Tf {72 + c * 150 + r * 23 % 60} {700 - r * 31 - c * 9} Td ({rows[r][c]}) Tj ET EMC ");
                tree.Append($"<</Type/StructElem/S/{(r == 0 ? head : cell)}/K {mcid}>>");
            }
            tree.Append("]>>");
        }
        var pdf = SyntheticPdf.OnePage(content.ToString(), "",
            $"{markInfo}/StructTreeRoot<</Type/StructTreeRoot{roles}/K[<</Type/StructElem/S/Table/Pg 3 0 R/K[{tree}]>>]>>").Build();
        return new Extractor().Extract(ExtractInput.FromBytes(pdf, "application/pdf"), new ExtractionConfig()).Results[0];
    }

    private static readonly string[][] Rows = [["Part", "Weight"], ["Bolt", "12"], ["ca. 6 nuts", "7"]];

    [Fact]
    public void ADeclaredTableIsReadFromItsTags()
    {
        var table = Assert.Single(Extract(Rows, "TH", "TD").Tables);
        Assert.Equal(Rows, table.Cells.Select(row => row.ToArray()));
        Assert.Equal(new[] { "Part", "Weight" }, table.Columns);
        Assert.Equal(1u, table.PageNumber);
        Assert.NotNull(table.BoundingBox);
    }

    [Fact]
    public void CustomTypesAreMappedThroughTheRoleMap()
    {
        var table = Assert.Single(Extract(Rows, "Kopf", "Zelle", roles: "/RoleMap<</Kopf/TD/Zelle/TD>>").Tables);
        Assert.Equal(3, table.Cells.Count);
        Assert.Null(table.Columns);
    }

    [Fact]
    public void ALayoutTableIsNotATable()
    {
        string[][] prose =
        [
            ["The first text. It goes on.", "A second text. It goes on too."],
            ["More of the first. It ends.", "More of the second. It ends."],
        ];
        Assert.DoesNotContain(Extract(prose, "TD", "TD").Tables, t => t.Cells.Count == 2);
        Assert.DoesNotContain(Extract(Rows, "TH", "TD", "/MarkInfo<</Marked true/Suspects true>>").Tables, t => t.Columns is not null);
    }
}
