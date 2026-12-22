using XRay.Content.Internal.Pdf;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>
/// Covers `stitch_fragmented_tables` (crates/xberg/src/pdf/structure/pipeline.rs:2553-2713):
/// the pass that joins the fragments row-gap region clustering split out of one physical
/// table back into a single table on the way into the structure pipeline.
/// </summary>
public class PdfTableStitchTests
{
    private static Table Fragment(uint page, double x0, double y0, double x1, double y1, params string[][] rows)
    {
        var cells = new List<List<string>>();
        foreach (var row in rows) cells.Add(new List<string>(row));
        return new Table
        {
            Cells = cells,
            Markdown = PdfTableReconstruct.TableToMarkdown(cells),
            PageNumber = page,
            BoundingBox = new BoundingBox { X0 = x0, Y0 = y0, X1 = x1, Y1 = y1 },
        };
    }

    private static readonly List<List<SegmentData>> NoSegments = new() { new List<SegmentData>() };

    [Fact]
    public void TwoVerticallyAdjacentFragmentsCollapseIntoOneTable()
    {
        // The upper fragment's two sub-lines are one logical header row; the lower
        // fragment's two sub-lines are one logical data row.
        var upper = Fragment(1, 100, 200, 300, 240,
            new[] { "A", "", "C" },
            new[] { "", "B", "" });
        var lower = Fragment(1, 100, 160, 300, 198,
            new[] { "1", "2", "" },
            new[] { "", "", "3" });

        var stitched = PdfTableStitch.StitchFragmentedTables(new List<Table> { upper, lower }, NoSegments);

        var table = Assert.Single(stitched);
        Assert.Equal(new List<List<string>>
        {
            new() { "A", "B", "C" },
            new() { "1", "2", "3" },
        }, table.Cells);
        Assert.Equal(new List<string> { "A", "B", "C" }, table.Columns);
        Assert.Equal("| A | B | C |\n| --- | --- | --- |\n| 1 | 2 | 3 |\n", table.Markdown);
    }

    [Fact]
    public void AStitchedChainsBoundingBoxIsTheUnionOfItsFragments()
    {
        var upper = Fragment(1, 100, 200, 300, 240, new[] { "A", "B" });
        var lower = Fragment(1, 98, 160, 305, 198, new[] { "1", "2" });

        var table = Assert.Single(PdfTableStitch.StitchFragmentedTables(
            new List<Table> { upper, lower }, NoSegments));

        Assert.NotNull(table.BoundingBox);
        Assert.Equal(98, table.BoundingBox!.X0);
        Assert.Equal(160, table.BoundingBox.Y0);
        Assert.Equal(305, table.BoundingBox.X1);
        Assert.Equal(240, table.BoundingBox.Y1);
    }

    [Fact]
    public void FragmentsOrderTopmostFirstRegardlessOfInputOrder()
    {
        var upper = Fragment(1, 100, 200, 300, 240, new[] { "A", "B" });
        var lower = Fragment(1, 100, 160, 300, 198, new[] { "1", "2" });

        var table = Assert.Single(PdfTableStitch.StitchFragmentedTables(
            new List<Table> { lower, upper }, NoSegments));

        Assert.Equal(new List<string> { "A", "B" }, table.Cells[0]);
        Assert.Equal(new List<string> { "1", "2" }, table.Cells[1]);
    }

    [Fact]
    public void AWideRowGapLeavesTheFragmentsSeparate()
    {
        // 12 pt of clear space is far beyond the 4 pt continuation tolerance.
        var upper = Fragment(1, 100, 200, 300, 240, new[] { "A", "B" });
        var lower = Fragment(1, 100, 150, 300, 188, new[] { "1", "2" });

        Assert.Equal(2, PdfTableStitch.StitchFragmentedTables(
            new List<Table> { upper, lower }, NoSegments).Count);
    }

    [Fact]
    public void MisalignedEdgesLeaveTheFragmentsSeparate()
    {
        // The left edges differ by 20 pt, past the 6 pt shared-edge tolerance: two
        // unrelated tables that happen to sit close together vertically.
        var upper = Fragment(1, 100, 200, 300, 240, new[] { "A", "B" });
        var lower = Fragment(1, 120, 160, 300, 198, new[] { "1", "2" });

        Assert.Equal(2, PdfTableStitch.StitchFragmentedTables(
            new List<Table> { upper, lower }, NoSegments).Count);
    }

    [Fact]
    public void DifferentColumnCountsLeaveTheFragmentsSeparate()
    {
        var upper = Fragment(1, 100, 200, 300, 240, new[] { "A", "B" });
        var lower = Fragment(1, 100, 160, 300, 198, new[] { "1", "2", "3" });

        Assert.Equal(2, PdfTableStitch.StitchFragmentedTables(
            new List<Table> { upper, lower }, NoSegments).Count);
    }

    [Fact]
    public void FragmentsOnDifferentPagesAreNeverStitched()
    {
        var first = Fragment(1, 100, 200, 300, 240, new[] { "A", "B" });
        var second = Fragment(2, 100, 160, 300, 198, new[] { "1", "2" });

        var stitched = PdfTableStitch.StitchFragmentedTables(
            new List<Table> { first, second }, new List<List<SegmentData>> { new(), new() });

        Assert.Equal(2, stitched.Count);
    }

    [Fact]
    public void AFragmentWithoutABoundingBoxPassesThroughAheadOfThePagedOnes()
    {
        var unbboxed = new Table
        {
            Cells = new List<List<string>> { new() { "x" } },
            Markdown = "| x |\n| --- |\n",
            PageNumber = 1,
        };
        var upper = Fragment(1, 100, 200, 300, 240, new[] { "A", "B" });
        var lower = Fragment(1, 100, 160, 300, 198, new[] { "1", "2" });

        var stitched = PdfTableStitch.StitchFragmentedTables(
            new List<Table> { upper, unbboxed, lower }, NoSegments);

        Assert.Equal(2, stitched.Count);
        Assert.Null(stitched[0].BoundingBox);
        Assert.Equal(2, stitched[1].Cells.Count);
    }

    [Fact]
    public void ColumnwiseMergeJoinsEveryNonEmptyCellInRowOrder()
    {
        var merged = PdfTableReconstruct.MergeRowsColumnwise(new List<List<string>>
        {
            new() { "one", "  ", "x" },
            new() { "two", "b", "" },
        }, 3);

        Assert.Equal(new List<string> { "one two", "b", "x" }, merged);
    }

    [Fact]
    public void ColumnwiseMergeTruncatesRowsWiderThanTheColumnCount()
    {
        var merged = PdfTableReconstruct.MergeRowsColumnwise(new List<List<string>>
        {
            new() { "a", "b", "c", "d" },
        }, 2);

        Assert.Equal(new List<string> { "a", "b" }, merged);
    }

    [Fact]
    public void ATrailingRowThatNeverBecameAFragmentIsRecoveredFromThePageSegments()
    {
        // Two fragments stitch into header + one data row; a third band of words sits
        // just below the chain, inside its column span, and is pulled in as a data row.
        var upper = Fragment(1, 100, 200, 300, 240, new[] { "A", "B" });
        var lower = Fragment(1, 100, 160, 300, 198, new[] { "1", "2" });

        var segments = new List<SegmentData>
        {
            new() { Text = "3", X = 100, Y = 140, Width = 20, Height = 10, FontSize = 10, BaselineY = 140 },
            new() { Text = "4", X = 260, Y = 140, Width = 20, Height = 10, FontSize = 10, BaselineY = 140 },
        };

        var table = Assert.Single(PdfTableStitch.StitchFragmentedTables(
            new List<Table> { upper, lower }, new List<List<SegmentData>> { segments }));

        Assert.Equal(3, table.Cells.Count);
        Assert.Equal(new List<string> { "3", "4" }, table.Cells[2]);
        // The recovered band's bottom edge becomes the chain's new floor.
        Assert.Equal(140.0, table.BoundingBox!.Y0);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(90f)]
    [InlineData(180f)]
    [InlineData(-90f)]
    [InlineData(45f)]
    public void FragmentsOfATurnedTableAreJoinedInTheOrderTheyRead(float degrees)
    {
        var tables = new List<Table>();
        var segments = new List<SegmentData>();
        foreach (var (bottom, top, rows) in new[]
                 {
                     (90.0, 110.0, new[] { new[] { "H1", "H2" }, ["H3", "H4"] }),
                     (70.0, 89.0, new[] { new[] { "a", "b" }, ["c", "d"] }),
                 })
        {
            var table = Fragment(1, 100, bottom, 300, top, rows);
            table.BoundingBox = PdfStructure.TurnBox(table.BoundingBox!, degrees);
            tables.Add(table);
            float radians = degrees * System.MathF.PI / 180f, sin = System.MathF.Sin(radians), cos = System.MathF.Cos(radians);
            float advance = 110f, cross = (float)bottom + 5f;
            segments.Add(new SegmentData
            {
                Text = "row", X = advance * cos - cross * sin, Y = advance * sin + cross * cos, BaselineY = advance * sin + cross * cos,
                Width = 100, Height = 10, FontSize = 10, RotationDegrees = degrees,
            });
        }

        if (degrees == 45f)
        {
            // Not a quarter turn: the box would grow with every turn, so it is left alone.
            Assert.Same(tables[0], Assert.Single(PdfTableStitch.StitchFragmentedTables([tables[0]], [segments])));
            return;
        }
        var stitched = Assert.Single(PdfTableStitch.StitchFragmentedTables(tables, [segments]));
        Assert.Equal([["H1 H3", "H2 H4"], ["a c", "b d"]], stitched.Cells);
        var expected = PdfStructure.TurnBox(new BoundingBox { X0 = 100, Y0 = 70, X1 = 300, Y1 = 110 }, degrees);
        Assert.Equal(expected.X0, stitched.BoundingBox!.X0, 0.01);
        Assert.Equal(expected.Y0, stitched.BoundingBox.Y0, 0.01);
        Assert.Equal(expected.X1, stitched.BoundingBox.X1, 0.01);
        Assert.Equal(expected.Y1, stitched.BoundingBox.Y1, 0.01);
    }

    [Theory]
    [InlineData(200, 2)]
    [InlineData(198, 1)]
    public void RuledTablesThatShareABorderStayApart(double top, int count)
    {
        Table upper = Fragment(1, 100, 200, 300, 240, ["A", "B"]), lower = Fragment(1, 100, 160, 300, top, ["1", "2"]);
        upper.IsRuled = lower.IsRuled = true;
        Assert.Equal(count, PdfTableStitch.StitchFragmentedTables([upper, lower], NoSegments).Count);
    }

    // ── A letterhead is no table (`pdf/table_normalize.rs`) ──────────────────

    [Theory]
    [InlineData("NORTHLAND|NATIONAL INSURANCE COMPANY;Select -- Plan A,B, C, & D|;|State Experience", 700, false, true)]
    [InlineData("NORTHLAND|NATIONAL INSURANCE COMPANY;Plan A1|;|State Experience", 700, false, true)]
    [InlineData("NORTHLAND|NATIONAL INSURANCE COMPANY;Plan A1|;|State Experience", 700, true, false)]
    [InlineData("Plan A|120.00;Detail|;|Note", 700, false, false)]
    [InlineData("Name|Amount;Alpha|;|Beta;Gamma|Delta", 700, false, false)]
    [InlineData("Policy Holder|Benefit;Jane Doe|;|Covered", 380, false, false)]
    public void ATwoColumnLetterheadIsNoTable(string cells, double top, bool ruled, bool letterhead)
    {
        var table = Fragment(1, 0, top - 60, 500, top, System.Linq.Enumerable.ToArray(
            System.Linq.Enumerable.Select(cells.Split(';'), row => row.Split('|'))));
        table.IsRuled = ruled;
        Assert.Equal(letterhead, PdfTableNormalize.IsPageLetterhead(table, 792));
    }

    // ── A complete table keeps its rows ──────────────────────────────────────

    private static SegmentData Printed(string text, float y) => new()
    {
        Text = text, X = 10, Y = y, BaselineY = y, Width = 80, Height = 10, FontSize = 10,
    };

    private static List<Table> WithCompleteTable(bool complete, double bottom, double top, params SegmentData[] segments)
    {
        var last = Fragment(1, 0, bottom, 100, top, ["g", "h"], ["i", "j"]);
        last.IsComplete = complete;
        return PdfTableStitch.StitchFragmentedTables(
        [
            Fragment(1, 0, 90, 100, 110, ["H1", "H2"], ["a", "b"]), Fragment(1, 0, 70, 100, 90, ["c", "d"], ["e", "f"]), last,
        ], [[.. segments]]);
    }

    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 1)]
    public void CompleteTablesAreNotJoined(bool complete, int count)
    {
        Table upper = Fragment(1, 0, 90, 100, 110, ["H1", "H2"], ["H3", "H4"]), lower = Fragment(1, 0, 70, 100, 90, ["a", "b"], ["c", "d"]);
        upper.IsComplete = lower.IsComplete = complete;
        var stitched = PdfTableStitch.StitchFragmentedTables([upper, lower], NoSegments);
        Assert.Equal(count, stitched.Count);
        if (complete) Assert.Equal([upper.Cells, lower.Cells], System.Linq.Enumerable.Select(stitched, t => t.Cells));
    }

    [Fact]
    public void TheRowsOfACompleteTableAreNotTakenByTheOneAbove()
    {
        SegmentData[] rows = [Printed("12 34", 50), Printed("56 78", 40)];
        var stitched = WithCompleteTable(true, 30, 60, rows);
        Assert.Equal(2, stitched.Count);
        Assert.Equal([["H1 a", "H2 b"], ["c e", "d f"]], stitched[0].Cells);

        Assert.True(WithCompleteTable(false, 30, 60, rows)[0].Cells.Count > 2);
    }

    [Fact]
    public void OnlyTheRowAboveACompleteTableIsRecovered()
    {
        foreach (var stitched in new[]
                 {
                     WithCompleteTable(true, 10, 50, Printed("12 34", 58), Printed("56 78", 40)),
                     WithCompleteTable(true, 40, 50, Printed("12 34", 58), Printed("56 78", 40), Printed("90 11", 26)),
                 })
        {
            Assert.Equal(2, stitched.Count);
            Assert.Equal([["H1 a", "H2 b"], ["c e", "d f"], ["12", "34"]], stitched[0].Cells);
            Assert.Equal(58, stitched[0].BoundingBox!.Y0);
        }
    }
}
