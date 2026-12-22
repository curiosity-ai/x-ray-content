using System.Text;
using XRay.Content.Core;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>CSV limits, delimiter sampling and the Markdown of a table's cells.</summary>
public sealed class OfficeCsvTests
{
    [Fact]
    public void TheCellLimitAppliesToThePaddedTable()
    {
        byte[] csv = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("a,b\n", 50)) + new string(',', 99) + "x\n");

        ExtractedDocument Read(long cells) =>
            Assert.Single(OfficeTestFiles.Run(csv, "text/csv", OutputFormat.Plain, new SecurityLimits { MaxTableCells = cells }).Results);
        // Only filled cells count, and a table that is mostly padding loses its blank columns first.
        Assert.Equal((51, 100), Size(Read(5000)));
        Assert.Empty(Read(5000).ProcessingWarnings);
        Assert.Equal((51, 3), Size(Read(1000)));
        Assert.Contains("no content was lost", Assert.Single(Read(1000).ProcessingWarnings).Message);
        // Past the limit the cells before it are kept, with a warning.
        Assert.Equal((25, 2), Size(Read(50)));
        Assert.Contains("max_table_cells", Assert.Single(Read(50).ProcessingWarnings).Message);

        static (int, int) Size(ExtractedDocument document) =>
            (Assert.Single(document.Tables).Cells.Count, document.Tables[0].Cells.Max(row => row.Count));
    }

    [Fact]
    public void ACellCannotEndItsRow()
    {
        var table = Assert.Single(OfficeTestFiles.Extract("h|1,h2\n\"a\r\nb\nc\",C:\\d\n"u8.ToArray(), "text/csv", OutputFormat.Plain).Tables);

        Assert.Equal("| h\\|1 | h2 |\n| --- | --- |\n| a<br>b<br>c | C:\\d |\n", table.Markdown);
    }

    [Fact]
    public void CommentsAndBlankLinesDoNotDecideTheDelimiter()
    {
        string csv = string.Concat(Enumerable.Repeat("# a, b, c\n\n", 12)) + "x;y\n1;2\n3;4\n";
        var table = Assert.Single(OfficeTestFiles.Extract(Encoding.UTF8.GetBytes(csv), "text/csv", OutputFormat.Plain).Tables);

        Assert.Equal(["1", "2"], table.Cells[^2]);
    }
}
