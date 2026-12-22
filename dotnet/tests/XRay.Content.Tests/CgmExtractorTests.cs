using System.Text;
using XRay.Content.Core;
using XRay.Content.Extractors;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>
/// The CGM extractor, an X-Ray addition with no upstream counterpart. X-Ray.Cgm has its own tests for
/// the format; these are about the document made from it.
/// </summary>
public sealed class CgmExtractorTests
{
    private const string Drawing =
        "BEGMF 'some CAD program'; MFVERSION 4; MFDESC 'ProfileId:WebCGM'; FONTLIST 'Helvetica';"
        + "BEGPIC 'sheet'; VDCEXT (0,0) (1000,1000); BEGPICBODY; CHARHEIGHT 20;"
        + "BEGAPS 'p1' 'grobject' STLIST; APSATTR 'name' \"14 1 'Pump'\"; APSATTR 'screentip' \"14 1 'Feeds the boiler'\";"
        + "APSATTR 'linkuri' \"14 3 'https://example.com/pump' 'Parts' ''\"; BEGAPSBODY; CIRCLE (500,500) 100; ENDAPS;"
        + "TEXT (100,900) FINAL 'Cooling circuit'; TEXT (100,100) FINAL 'Sheet 1'; ENDPIC;";

    private static ExtractedDocument Extract(string clearText, OutputFormat format)
    {
        var result = new Extractor().Extract(
            ExtractInput.FromBytes(Encoding.Latin1.GetBytes(clearText), CgmExtractor.MimeType, "ICN-0001.cgm"),
            new ExtractionConfig { OutputFormat = format });
        Assert.Empty(result.Errors);
        return Assert.Single(result.Results);
    }

    [Fact]
    public void TextAndObjectsBecomeADocument()
    {
        var doc = Extract(Drawing + "ENDMF;", OutputFormat.Markdown);

        Assert.Equal("# ICN-0001\n\nCooling circuit\n\nSheet 1\n\n- Pump: Feeds the boiler\n", doc.Content);
        Assert.Equal("some CAD program", doc.Metadata.Additional["metafile_name"].GetString());
        var uri = Assert.Single(doc.Uris!);
        Assert.Equal(("https://example.com/pump", "Parts"), (uri.Url, uri.Label));
    }

    [Fact]
    public void SeveralPicturesHaveAHeadingEach()
    {
        var doc = Extract(Drawing + "BEGPIC ''; BEGPICBODY; TEXT (0,0) FINAL 'second'; ENDPIC; ENDMF;", OutputFormat.Markdown);

        Assert.Contains("## sheet\n", doc.Content, StringComparison.Ordinal);
        Assert.Contains("## Picture 2\n\nsecond", doc.Content, StringComparison.Ordinal);
    }

    [Fact]
    public void MetafilesAreDetectedAndRoutedToTheCgmExtractor()
    {
        byte[] clear = Encoding.Latin1.GetBytes(Drawing);
        byte[] binary = [0x00, 0x22, 0x01, (byte)'a', 0x10, 0x22, 0x00, 0x01];

        Assert.Equal(CgmExtractor.MimeType, Mime.DetectMimeTypeFromBytes(clear));
        Assert.Equal(CgmExtractor.MimeType, Mime.DetectMimeTypeFromBytes(binary));
        Assert.Equal(CgmExtractor.MimeType, Mime.DetectMimeType("ICN-0001.CGM", checkExists: false));
        Assert.IsType<CgmExtractor>(Registry.RegisterDefaults().ForMime(CgmExtractor.MimeType));
        Assert.NotEqual(CgmExtractor.MimeType, Mime.DetectMimeTypeFromBytes(Encoding.BigEndianUnicode.GetBytes("2 pumps")));
    }

    [Fact]
    public void AMalformedDocumentIsAParsingError() =>
        Assert.Throws<InvalidDataException>(() => new CgmExtractor().Extract("nothing"u8, CgmExtractor.MimeType, new ExtractionConfig()));
}
