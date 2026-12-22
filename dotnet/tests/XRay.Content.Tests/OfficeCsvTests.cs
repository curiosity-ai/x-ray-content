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

        // A CSV past the limit is read as text, with a warning.
        ExtractedDocument Read(long cells) =>
            Assert.Single(OfficeTestFiles.Run(csv, "text/csv", OutputFormat.Plain, new SecurityLimits { MaxTableCells = cells }).Results);
        Assert.Contains("max_table_cells", Assert.Single(Read(5000).ProcessingWarnings).Message);
        Assert.Empty(Read(5000).Tables);
        Assert.Single(Read(5100).Tables);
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
