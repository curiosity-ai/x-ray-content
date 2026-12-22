using System.Text;
using XRay.Content.Internal.Pdf;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>Cross-reference tables and page trees that do not match the file they describe.</summary>
public class PdfTextDocumentTests
{
    private const string Objects =
        "1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n"
        + "2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 400] >>\nendobj\n"
        + "3 0 obj\n<< /Type /Page /Parent 2 0 R /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>\nendobj\n"
        + "4 0 obj\n<< /Length 44 >>\nstream\nBT /F1 12 Tf 72 300 Td (Found the text) Tj ET\nendstream\nendobj\n"
        + "5 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>\nendobj\n";

    private static string Plain(string pdf) => Plain(Encoding.Latin1.GetBytes(pdf));

    private static string Plain(byte[] pdf) =>
        new XRay.Content.Core.Extractor().Extract(
            XRay.Content.Core.ExtractInput.FromBytes(pdf, "application/pdf"), new XRay.Content.Core.ExtractionConfig()).Results[0].Content;

    private static int At(string pdf, int number) => pdf.IndexOf($"{number} 0 obj", StringComparison.Ordinal);

    /// <summary>An xref stream over objects 0 to 6, <paramref name="rows"/> of its rows present.</summary>
    private static string WithXrefStream(int rows, string size = "7")
    {
        string pdf = "%PDF-1.5\n" + Objects;
        int start = pdf.Length;
        var data = new StringBuilder();
        for (int n = 0; n < rows; n++)
        {
            int at = n == 0 ? 0 : n == 6 ? start : At(pdf, n);
            data.Append((char)(n == 0 ? 0 : 1)).Append((char)(at >> 8)).Append((char)(at & 0xFF)).Append('\0');
        }
        return pdf + $"6 0 obj\n<< /Type /XRef /Size {size} /W [1 2 1] /Root 1 0 R /Length {data.Length} >>\nstream\n"
            + data + $"\nendstream\nendobj\nstartxref\n{start}\n%%EOF";
    }

    [Theory]
    [InlineData(7)]
    [InlineData(4)]
    [InlineData(2)]
    public void AnXrefStreamShorterThanItDeclaresIsRebuiltFromTheObjects(int rows) =>
        Assert.Contains("Found the text", Plain(WithXrefStream(rows)));

    private static string WithTable(string objects, Func<int, string, (int Offset, char Type)> entry, int count = 5)
    {
        string pdf = "%PDF-1.4\n" + objects;
        var table = new StringBuilder($"xref\n0 {count + 1}\n0000000000 65535 f \n");
        for (int n = 1; n <= count; n++)
        {
            var (offset, type) = entry(n, pdf);
            table.Append($"{offset:D10} 00000 {type} \n");
        }
        return pdf + table + $"trailer\n<< /Size {count + 1} /Root 1 0 R >>\nstartxref\n{pdf.Length}\n%%EOF";
    }

    [Fact]
    public void AnEntryThatPointsAtAnotherObjectIsLookedUpInTheFile() =>
        Assert.Contains("Found the text", Plain(WithTable(Objects, (n, pdf) => (At(pdf, n == 4 ? 5 : n), 'n'))));

    [Fact]
    public void AnObjectListedAsFreeIsStillRead() =>
        Assert.Contains("Found the text", Plain(WithTable(Objects, (n, pdf) => (At(pdf, n), n == 4 ? 'f' : 'n'))));

    [Fact]
    public void AnObjectWithNoHeaderAnywhereIsNull()
    {
        var pdf = PdfDocument.Open(Encoding.Latin1.GetBytes(WithTable(Objects, (n, s) => (At(s, n), 'n'))));
        Assert.True(pdf.LoadObject(99, 0) is null or PdfNull);
    }

    [Fact]
    public void AReferenceToNothingDoesNotHideTheInheritedValue()
    {
        string objects = Objects.Replace("/Contents 4 0 R", "/MediaBox 90 0 R /Contents 4 0 R");
        var pdf = PdfDocument.Open(Encoding.Latin1.GetBytes(WithTable(objects, (n, s) => (At(s, n), 'n'))));
        Assert.Equal((0, 0, 300, 400), pdf.GetPageMediaBox(0));
    }

    [Fact]
    public void TheNearestAncestorSuppliesAnInheritedValue()
    {
        string objects = Objects.Replace("/Parent 2 0 R /Contents", "/Parent 6 0 R /Contents").Replace("[3 0 R]", "[6 0 R]")
            + "6 0 obj\n<< /Type /Pages /Parent 2 0 R /Kids [3 0 R] /Count 1 /MediaBox [500 600 0 0] >>\nendobj\n";
        var pdf = PdfDocument.Open(Encoding.Latin1.GetBytes(WithTable(objects, (n, s) => (At(s, n), 'n'), 6)));
        Assert.Equal((0, 0, 500, 600), pdf.GetPageMediaBox(0));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(9, 3)]
    public void PagesOutsideTheTreeAreReadUpToTheDeclaredCount(int declared, int expected)
    {
        string objects = Objects.Replace("/Count 1", $"/Count {declared}")
            + "6 0 obj\n<< /Type /Page /Parent 2 0 R /Contents 4 0 R >>\nendobj\n"
            + "7 0 obj\n<< /Parent 2 0 R /Contents 4 0 R >>\nendobj\n";
        var pdf = PdfDocument.Open(Encoding.Latin1.GetBytes(WithTable(objects, (n, s) => (At(s, n), 'n'), 7)));
        Assert.Equal(expected, pdf.PageCount);
        Assert.Equal((0, 0, 300, 400), pdf.GetPageMediaBox(expected - 1));
    }
}
