using System.Text;
using XRay.Content.Core;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>CSV limits, delimiter sampling and the Markdown of a table's cells.</summary>
public sealed class OfficeCsvTests
{
    [Fact]
    public void TheCellLimitAppliesToThePaddedTable()
    {
        byte[] csv = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("a,b\n", 50)) + new string(',', 99) + "x\n");

        Assert.Single(OfficeTestFiles.Run(csv, "text/csv", OutputFormat.Plain, new SecurityLimits { MaxTableCells = 5000 }).Errors);
        Assert.Empty(OfficeTestFiles.Run(csv, "text/csv", OutputFormat.Plain, new SecurityLimits { MaxTableCells = 5100 }).Errors);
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
