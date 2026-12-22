using System.Reflection;
using Xunit;
using XRay.Content.Internal.Pdf;
using XRay.Content.Internal.PdfOxide.Content;
using XRay.Content.Internal.PdfOxide.Layout;

namespace XRay.Content.Tests;

/// <summary>What the PDF reader's faster paths must keep equal to the plain ones.</summary>
public class PdfFastPathTests
{
    [Fact]
    public void CopyFromTakesEveryFieldOfAGraphicsState()
    {
        var fields = typeof(OxGraphicsState).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotEmpty(fields);
        var from = new OxGraphicsState();
        foreach (var field in fields) field.SetValue(from, Other(field.FieldType));

        var to = new OxGraphicsState();
        to.CopyFrom(from);

        foreach (var field in fields) Assert.Equal(field.GetValue(from), field.GetValue(to));
    }

    private static object Other(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(string)) return "changed";
        if (type == typeof(bool)) return true;
        if (type == typeof(byte)) return (byte)7;
        if (type == typeof(float)) return 7.5f;
        if (type == typeof(XRay.Content.Internal.PdfOxide.OxMatrix)) return new XRay.Content.Internal.PdfOxide.OxMatrix(2f, 3f, 4f, 5f, 6f, 7f);
        if (type == typeof((float, float, float))) return (0.1f, 0.2f, 0.3f);
        if (type == typeof((float, float, float, float))) return (0.1f, 0.2f, 0.3f, 0.4f);
        if (type == typeof(IReadOnlyList<float>)) return new[] { 7f };
        if (type == typeof(IReadOnlyList<(string, float)>)) return new[] { ("Ink", 7f) };
        throw new InvalidOperationException($"A graphics state has a field of type {type}: give it a value here.");
    }

    [Fact]
    public void AStateNobodyLookedAtStillCountsAndRestores()
    {
        var stack = new OxGraphicsStateStack();
        stack.Current.FontSize = 9f;
        stack.Save();
        stack.Save();
        Assert.Equal(3, stack.Depth);
        Assert.Equal(9f, stack.Seen.FontSize);

        stack.Current.FontSize = 10f;
        stack.Restore();
        Assert.Equal(9f, stack.Current.FontSize);
        stack.Save();
        Assert.Equal(9f, stack.Current.FontSize);
        stack.Restore();
        stack.Restore();
        stack.Restore();
        Assert.Equal(1, stack.Depth);
        Assert.Equal(9f, stack.Current.FontSize);
    }

    [Fact]
    public void AFormThatLeavesSavesOpenReturnsToItsCallersState()
    {
        var stack = new OxGraphicsStateStack();
        stack.Save();
        stack.Current.FontSize = 9f;
        stack.Save();
        var outer = stack.BeginForm();
        stack.Save();
        stack.Save();
        stack.EndForm(outer);
        Assert.Equal(3, stack.Depth);
        Assert.Equal(9f, stack.Current.FontSize);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-0")]
    [InlineData("+12")]
    [InlineData("-.5")]
    [InlineData("7.")]
    [InlineData("0.1")]
    [InlineData("595.276")]
    [InlineData("123456789012345")]
    [InlineData("0.00000012345678")]
    [InlineData("99999.9999999999")]
    public void APlainNumberReadsAsTheGeneralParserReadsIt(string text)
    {
        Assert.True(PdfLexer.TryParsePlain(System.Text.Encoding.ASCII.GetBytes(text), out double value));
        Assert.Equal(BitConverter.DoubleToInt64Bits(PdfLexer.ParseLenientDouble(text)), BitConverter.DoubleToInt64Bits(value));
    }

    [Theory]
    [InlineData("")]
    [InlineData("-")]
    [InlineData(".")]
    [InlineData("1.2.3")]
    [InlineData("--5")]
    [InlineData("12-3")]
    [InlineData("1e5")]
    [InlineData("1234567890123456")]
    [InlineData("0.000000000012345")]
    public void AnythingElseIsLeftToTheGeneralParser(string text) =>
        Assert.False(PdfLexer.TryParsePlain(System.Text.Encoding.ASCII.GetBytes(text), out _));

    [Fact]
    public void SortKeysOrderAsTheFloatComparisonDoes()
    {
        float[] values = [3f, float.NaN, -1.5f, 0f, -0f, float.PositiveInfinity, 1e-30f, float.NegativeInfinity, -1e-30f, 3f, float.NaN];
        var expected = Enumerable.Range(0, values.Length).ToList();
        expected.Sort((a, b) => OxSpanCompare.SafeFloatCmp(values[a], values[b]) is var c and not 0 ? c : a.CompareTo(b));

        var keys = values.Select(OxSpanCompare.SortKey).ToArray();
        Array.Sort(keys);

        Assert.Equal(expected, keys.Select(key => (int)key));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(17)]
    [InlineData(64)]
    [InlineData(1000)]
    public void TheMergeSortIsStable(int count)
    {
        var random = new Random(count);
        var items = Enumerable.Range(0, count).Select(i => (Key: random.Next(count / 3 + 1), Index: i)).ToList();
        var expected = items.OrderBy(item => item.Key).ToList();

        OxSpanCompare.SortStable(items, (a, b) => a.Key.CompareTo(b.Key));

        Assert.Equal(expected, items);
    }
}
