using System.Text;
using XRay.Content.Core;
using XRay.Content.Extractors;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

public class MarkupVttTests
{
    private static InternalDocument Read(string body) =>
        new WebVttExtractor().Extract(Encoding.UTF8.GetBytes("WEBVTT\n\n" + body), "text/vtt", new ExtractionConfig());

    [Theory]
    [InlineData("it&#39;s &quot;so&quot; &apos;x&apos; &#x2014; &#150;", "it's \"so\" 'x' — –")]
    [InlineData("&amp;lt; &unknown; &#; &#0; &#xD800; & b", "&lt; &unknown; &#; &#0; &#xD800; & b")]
    [InlineData("<ruby>漢<rt>kan</rt>字<rt>ji</rt></ruby> end", "漢字 end")]
    [InlineData("<rt>kept</rt>", "kept")]
    [InlineData("<v Tom &amp; Jerry>hi", "Tom & Jerry: hi")]
    public void CueTextIsDecoded(string payload, string expected) =>
        Assert.Equal(expected, Assert.Single(Read("00:01.000 --> 00:02.000\n" + payload).Elements).Text);

    [Theory]
    [InlineData("9223372036854775807:00:00.000")]
    [InlineData("-1:00.000")]
    public void ATimestampOutOfRangeSkipsItsCue(string start)
    {
        var doc = Read($"{start} --> 00:02.000\nbad\n\n00:01.000 --> 00:02.000\ngood");
        Assert.Equal("good", Assert.Single(doc.Elements).Text);
        Assert.Single(doc.ProcessingWarnings);
    }
}
