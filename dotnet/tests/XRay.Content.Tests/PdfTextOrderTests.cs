using System.Linq;
using System.Text;
using XRay.Content;
using XRay.Content.Core;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Layout;
using XRay.Content.Internal.PdfOxide.Text;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>Reading order, accents and page selection as xberg-native-pdf 2.0.0 has them.</summary>
public class PdfTextOrderTests
{
    private static OxTextSpan Span(
        string text, float x, float y, float width, float size = 10.0f, bool bold = false, int sequence = 0, float? height = null) =>
        new()
        {
            Text = text,
            Bbox = new OxRect(x, y, width, height ?? size),
            FontSize = size,
            FontWeight = bold ? OxFontWeight.Bold : OxFontWeight.Normal,
            Sequence = sequence,
        };

    private static List<string> Order(List<OxTextSpan> spans) =>
        OxReadingOrder.OrderSpansColumnAware(spans).ConvertAll(s => s.Text);

    /// <summary>Two columns of 220 pt, 14 pt apart line by line.</summary>
    private static List<OxTextSpan> TwoColumns(int left = 12, int right = 12)
    {
        var spans = new List<OxTextSpan>();
        for (int line = 0; line < Math.Max(left, right); line++)
        {
            float y = 700.0f - line * 14.0f;
            if (line < left) spans.Add(Span($"L{line} the quick brown fox jumps over it", 50, y, 220));
            if (line < right) spans.Add(Span($"R{line} the quick brown fox jumps over it", 300, y, 220));
        }
        return spans;
    }

    [Fact]
    public void ALineSetApartBelowTheColumnsIsReadAfterBoth()
    {
        var spans = TwoColumns();
        spans.Add(Span("* note under the first column", 50, 500, 120, size: 8));
        var order = Order(spans);
        Assert.Equal("* note under the first column", order[^1]);
        Assert.StartsWith("R11", order[^2]);
    }

    [Fact]
    public void TheLastLinesOfALongerColumnStayInIt()
    {
        var order = Order(TwoColumns(left: 14));
        Assert.StartsWith("L13", order[13]);
        Assert.StartsWith("R0", order[14]);
    }

    [Fact]
    public void ACentredTitleBlockDoesNotStopTheColumnCut()
    {
        var spans = TwoColumns();
        spans.Add(Span("A title across", 180, 770, 210, size: 16));
        spans.Add(Span("The Author and the Other Author", 200, 745, 170));
        spans.Add(Span("University of Somewhere, Some Place", 190, 731, 190));
        var order = Order(spans);
        Assert.Equal("A title across", order[0]);
        Assert.StartsWith("The Author", order[1]);
        Assert.StartsWith("University", order[2]);
        Assert.Equal(Enumerable.Range(0, 12).Select(i => $"L{i}").Concat(Enumerable.Range(0, 12).Select(i => $"R{i}")),
            order.Skip(3).Select(t => t.Split(' ')[0]));
    }

    [Fact]
    public void ASubscriptStaysBesideItsSymbol()
    {
        // The subscript's baseline is lower than the line's, inside one row band.
        var spans = new List<OxTextSpan>
        {
            Span("where x", 50, 700, 40), Span("i", 90.5f, 698.5f, 3, size: 6), Span("is the i-th value", 95, 700, 80),
            Span("and nothing else here", 50, 686, 120),
        };
        Assert.Equal(new[] { "where x", "i", "is the i-th value", "and nothing else here" }, Order(spans));
    }

    [Fact]
    public void TableRowsWithNumbersOnBothSidesAreNotCutIntoColumns()
    {
        var spans = new List<OxTextSpan>();
        for (int row = 0; row < 8; row++)
        {
            float y = 700 - row * 14;
            spans.Add(Span($"Item row {row}", 50, y, 45));
            spans.Add(Span($"{row}.5", 300, y, 70));
        }
        var order = Order(spans);
        for (int row = 0; row < 8; row++)
            Assert.Equal(($"Item row {row}", $"{row}.5"), (order[row * 2], order[row * 2 + 1]));
    }

    [Fact]
    public void AHeadingOfTheOtherColumnIsNotJoinedWithThisOnes()
    {
        var spans = new List<OxTextSpan>
        {
            Span("Left heading that", 50, 730, 150, size: 14, bold: true), Span("Right heading that", 300, 730, 150, size: 14, bold: true),
            Span("wraps once", 50, 714, 90, size: 14, bold: true), Span("wraps too", 300, 714, 90, size: 14, bold: true),
        };
        spans.AddRange(TwoColumns());
        var order = Order(spans);
        Assert.Equal(new[] { "Left heading that", "wraps once" }, order.Take(2));
        Assert.Equal(14, order.IndexOf("Right heading that"));
        Assert.Equal(15, order.IndexOf("wraps too"));
    }

    [Fact]
    public void ManySpansOnOneLineAreOrderedQuickly()
    {
        var spans = new List<OxTextSpan>();
        for (int i = 0; i < 30_000; i++) spans.Add(Span("ab", i * 3 % 9001, 100 + i % 7, 1, size: i % 2 == 0 ? 10 : 6, sequence: i));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(spans.Count, Order(spans).Count);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"{watch.Elapsed}");
    }

    [Theory]
    [InlineData("7", true)]
    [InlineData("12.", true)]
    [InlineData("(a)", true)]
    [InlineData("[7]", true)]
    [InlineData("word", false)]
    [InlineData("1234", false)]
    [InlineData("", false)]
    [InlineData("()", false)]
    public void LabelMarkers(string text, bool expected) => Assert.Equal(expected, OxReadingOrder.IsLabelMarker(text));

    [Theory]
    [InlineData("1.234,5", true)]
    [InlineData("0.5", true)]
    [InlineData("5", false)]
    [InlineData("1..2", false)]
    [InlineData("1.", false)]
    public void DecimalValues(string text, bool expected) => Assert.Equal(expected, OxReadingOrder.IsDecimalValue(text));

    [Fact]
    public void AValueCentredOnItsLabelIsReadAfterIt()
    {
        var spans = new List<OxTextSpan>();
        for (int row = 0; row < 4; row++)
        {
            float y = 700 - row * 40;
            spans.Add(Span($"value {row}a", 150, y + 6, 50));
            spans.Add(Span($"Label {row}:", 50, y, 40));
            spans.Add(Span($"value {row}b", 150, y - 6, 50));
        }
        OxKeyValueRows.Reorder(spans);
        Assert.Equal(
            Enumerable.Range(0, 4).SelectMany(row => new[] { $"Label {row}:", $"value {row}a", $"value {row}b" }),
            spans.Select(s => s.Text));
    }

    [Fact]
    public void RowsWhoseValuesFollowTheirLabelsKeepTheirOrder()
    {
        var spans = new List<OxTextSpan>();
        for (int row = 0; row < 5; row++)
        {
            spans.Add(Span($"Label {row}:", 50, 700 - row * 20, 40));
            spans.Add(Span($"value {row}", 150, 700 - row * 20, 50));
        }
        var before = spans.ConvertAll(s => s.Text);
        OxKeyValueRows.Reorder(spans);
        Assert.Equal(before, spans.ConvertAll(s => s.Text));
    }

    private static char? Combining(char c) => c switch { '~' => '\u0303', '¨' => '\u0308', _ => null };

    private static OxTextSpan Advanced(string text, float x, float width, params float[] advances)
    {
        var span = Span(text, x, 700, width);
        span.CharWidths.AddRange(advances);
        return span;
    }

    [Fact]
    public void ATildeBeforeAWordIsNotAnAccent()
    {
        var spans = OxSpacingAccents.Fold(
            new List<OxTextSpan> { Advanced("~half", 50, 27, 6, 6, 6, 3, 6) }, Array.Empty<OxTextChar>(), Combining);
        Assert.Equal("~half", Assert.Single(spans).Text);
    }

    [Fact]
    public void AnAccentDrawnBackOverThePreviousLetterJoinsIt()
    {
        // (Fro)(¨hlich): the accent starts where the o does.
        var spans = OxSpacingAccents.Fold(
            new List<OxTextSpan> { Advanced("Fro", 50, 16, 6, 4, 6), Advanced("¨hlich", 60.5f, 32, 5, 6, 3, 3, 5, 6) },
            Array.Empty<OxTextChar>(), Combining);
        Assert.Equal(new[] { "Frö", "hlich" }, spans.Select(s => s.Text));
        Assert.Equal(3, spans[0].CharWidths.Count);
        Assert.Equal(65.5f, spans[1].Bbox.X);
    }

    [Fact]
    public void AnAccentWithTheLetterUnderItComposes()
    {
        var spans = OxSpacingAccents.Fold(
            new List<OxTextSpan> { Advanced("¨uber", 50, 20, 0, 5, 5, 5, 5) }, Array.Empty<OxTextChar>(), Combining);
        Assert.Equal("über", Assert.Single(spans).Text);
        Assert.Equal(new float[] { 5, 5, 5, 5 }, spans[0].CharWidths);
    }

    private static byte[] Pages(int count)
    {
        var pdf = new SyntheticPdf();
        pdf.Add("<</Type/Catalog/Pages 2 0 R>>");
        pdf.Add($"<</Type/Pages/Count {count}/Kids[{string.Join(" ", Enumerable.Range(0, count).Select(i => $"{4 + i * 2} 0 R"))}]>>");
        pdf.Add("<</Type/Font/Subtype/Type1/BaseFont/Helvetica>>");
        for (int i = 0; i < count; i++)
        {
            pdf.Add($"<</Type/Page/Parent 2 0 R/MediaBox[0 0 612 792]/Resources<</Font<</F1 3 0 R>>>>/Contents {5 + i * 2} 0 R>>");
            pdf.AddStream("", $"BT /F1 12 Tf 72 700 Td (Text of page {i + 1}) Tj ET");
        }
        return pdf.Build();
    }

    [Fact]
    public void ThePageLimitKeepsTheFirstPagesAndSaysSo()
    {
        var config = new ExtractionConfig { Pdf = new PdfOptions { PageLimit = 2 } };
        var result = new Extractor().Extract(ExtractInput.FromBytes(Pages(5), "application/pdf"), config).Results[0];
        Assert.Contains("Text of page 2", result.Content);
        Assert.DoesNotContain("Text of page 3", result.Content);
        var warning = Assert.Single(result.ProcessingWarnings, w => w.Source == "pdf_page_limit");
        Assert.Equal("Limited extraction to pages 1 through 2 of 5 PDF pages and skipped pages 3 through 5", warning.Message);
        Assert.Equal(5u, ((PdfMetadata)result.Metadata.Format!.Payload!).PageCount);
    }

    [Fact]
    public void APageLimitPastTheEndChangesNothing()
    {
        var config = new ExtractionConfig { Pdf = new PdfOptions { PageLimit = 9 } };
        var result = new Extractor().Extract(ExtractInput.FromBytes(Pages(2), "application/pdf"), config).Results[0];
        Assert.Contains("Text of page 2", result.Content);
        Assert.DoesNotContain(result.ProcessingWarnings, w => w.Source == "pdf_page_limit");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnnotationsCanStayOutOfTheContent(bool inContent)
    {
        byte[] pdf = SyntheticPdf.OnePage("BT /F1 12 Tf 72 700 Td (Body) Tj ET",
            "/Annots [<< /Type /Annot /Subtype /Text /Rect [72 600 90 618] /Contents (A reviewer note) >>]").Build();
        var config = new ExtractionConfig { Pdf = new PdfOptions { ExtractAnnotations = true, AnnotationsInContent = inContent } };
        var result = new Extractor().Extract(ExtractInput.FromBytes(pdf, "application/pdf"), config).Results[0];
        Assert.Single(result.Annotations!);
        Assert.Equal(inContent, result.Content.Contains("A reviewer note"));
    }
}
