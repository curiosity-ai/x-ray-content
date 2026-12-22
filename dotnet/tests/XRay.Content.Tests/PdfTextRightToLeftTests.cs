using System;
using System.Collections.Generic;
using System.Linq;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Layout;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>
/// When the structure tree's order is kept (xberg-native-pdf <c>pipeline/reading_order/structure_tree.rs</c>).
/// </summary>
public class PdfTextRightToLeftTests
{
    private static bool Zigzags(string text, Func<int, (float X, float Y, float Width)> place, float height = 10f)
    {
        var spans = Enumerable.Range(0, 12).Select(i =>
        {
            var (x, y, width) = place(i);
            return new OxTextSpan { Text = text, FontSize = 10f, Mcid = i, Bbox = new OxRect(x, y, width, height) };
        }).ToList();
        return OxStructureOrder.McidOrderZigzagsColumns(spans, Enumerable.Range(0, 12).ToList());
    }

    [Fact]
    public void RaggedRightToLeftLinesAreOneColumn() =>
        Assert.False(Zigzags("עברית", i => (100f + i % 4 * 80f, 700f - i * 12f, 450f - i % 4 * 80f)));

    [Fact]
    public void InterleavedColumnsAreRejectedInEitherDirection()
    {
        Assert.True(Zigzags("עברית", i => (i % 2 == 0 ? 160f : 440f, 700f - i * 12f, 120f)));
        Assert.True(Zigzags("עברית", i => (i % 2 == 0 ? 160f : 440f, 700f - i / 2 * 48f - i % 2 * 22f, 120f), 20f));
        Assert.True(Zigzags("English", i => (i % 2 == 0 ? 100f : 500f, 700f - i * 12f, 50f)));
    }

    /// <summary>Words the tree already orders from the right stay; a phrase drawn left to right is turned round.</summary>
    [Fact]
    public void RightToLeftWordsReadFromTheRight()
    {
        static OxTextSpan Word(string text, float x, int mcid) =>
            new() { Text = text, FontSize = 10f, Mcid = mcid, Bbox = new OxRect(x, 700f, 40f, 10f) };
        static IEnumerable<string> Order(params OxTextSpan[] spans) =>
            OxPageOrder.PageReadingOrder([.. spans], 0, (0f, 0f, 612f, 792f), [24, 25, 26]).Select(span => span.Text);

        Assert.Equal(["הבדיקה", "שלבי", "עברית"],
            Order(Word("הבדיקה", 500f, 24), Word("שלבי", 300f, 25), Word("עברית", 100f, 26)));
        Assert.Equal(["שלבי", "הבדיקה"], Order(Word("הבדיקה", 100f, 24), Word("שלבי", 300f, 24)));
    }

    /// <summary>Six words in one line beside six in another are not two columns of lines.</summary>
    [Fact]
    public void ARowOfCellsBesideTextIsNotTwoColumns() =>
        Assert.False(Zigzags("cell", i => (i % 2 == 0 ? 100f + i : 500f + i, 700f - i % 3 * 12f, 5f)));
}
