using System;
using XRay.Content.Internal.Pdf;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>The encodings of a PDF text string (xberg-native-pdf <c>object.rs</c>).</summary>
public class PdfTextStringTests
{
    [Theory]
    [InlineData("FEFF004100E9", "A\u00E9")]
    [InlineData("FFFE4100E900", "A\u00E9")]
    [InlineData("EFBBBF41C3A9", "A\u00E9")]
    [InlineData("41C3A9", "A\u00E9")]
    [InlineData("41E9", "A\u00E9")]
    [InlineData("410000", "A")]
    [InlineData("FEFF001B0065006E001B0041001B00640065001B0042", "AB")]
    [InlineData("41421B656E", "AB\u001Ben")]
    public void DecodesEachEncoding(string hex, string expected) =>
        Assert.Equal(expected, PdfTextString.Decode(Convert.FromHexString(hex)));
}
