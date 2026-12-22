using System.IO.Compression;
using System.Text;
using Xunit;
using XRay.Content.Core;

namespace XRay.Content.Tests;

/// <summary>Content detection as upstream 2.0's <c>core/mime.rs</c> does it.</summary>
public class MarkupMimeTests
{
    private static string? Detect(string text) => Mime.DetectMimeTypeFromBytes(Encoding.UTF8.GetBytes(text));

    private static string Iges(char section, int number, string text = "") => $"{text,-72}{section}{number,7}";

    [Theory]
    [InlineData("<gpx xmlns=\"http://www.topografix.com/GPX/1/1\"/>", "application/gpx+xml")]
    [InlineData("<?xml version=\"1.0\"?>\n<gpx version='1.0' xmlns = 'http://www.topografix.com/GPX/1/0'/>", "application/gpx+xml")]
    [InlineData("<kml xmlns=\"http://www.opengis.net/kml/2.2\"/>", "application/vnd.google-earth.kml+xml")]
    [InlineData("<gml:Point xmlns:gml=\"http://www.opengis.net/gml/3.2\"/>", "application/gml+xml")]
    [InlineData("<wfs:FeatureCollection xmlns:wfs=\"w\" xmlns:gml=\"http://www.opengis.net/gml\"/>", "application/gml+xml")]
    [InlineData("<?xml version=\"1.0\"?><html xmlns=\"http://www.w3.org/1999/xhtml\"/>", "application/xhtml+xml")]
    [InlineData("<gpx other=\"xmlns='http://www.topografix.com/GPX/1/1'\"/>", "application/xml")]
    [InlineData("{\"type\":\"FeatureCollection\",\"features\":[]}", "application/geo+json")]
    [InlineData("{\"type\":\"FeatureCollection\"}", "application/json")]
    [InlineData("999\ncomment\n  0\nSECTION\n  2\nHEADER\n", "image/vnd.dxf")]
    [InlineData("0\nPOINT\n", "text/plain")]
    [InlineData("/* c */ ISO-10303-21;\nHEADER;\nFILE_SCHEMA(('IFC4'));\nENDSEC;", "application/x-ifc")]
    [InlineData("ISO-10303-21;\nHEADER;\nFILE_SCHEMA(('AP203'));\nENDSEC;'IFC4'", "model/step")]
    public void ContentNamesTheFormat(string content, string expected) => Assert.Equal(expected, Detect(content));

    [Fact]
    public void IgesIsRecognisedWholeAndByItsHead()
    {
        string file = string.Join("\n", Iges('S', 1, "BM a part"), Iges('G', 1, "1H,,1H;;"), Iges('D', 1), Iges('D', 2), Iges('P', 1), Iges('T', 1));
        Assert.Equal(Mime.IgesMimeType, Detect(file));
        Assert.Equal(Mime.IgesMimeType, Detect(file.Replace("\n", "")));
        Assert.True(MimeSniffers.LooksLikeIgesHead(Encoding.ASCII.GetBytes(file)));
        Assert.Equal("text/plain", Detect(string.Join("\n", Iges('S', 1), Iges('S', 2))));
    }

    [Fact]
    public void ALongJsonFileNamedTxtIsJson()
    {
        string json = "[" + string.Join(",", Enumerable.Range(0, 5000)) + "]";
        Assert.Equal("application/json", Mime.ResolveWithContent("text/plain", Encoding.UTF8.GetBytes(json)));
        Assert.Equal("text/plain", Mime.ResolveWithContent("text/plain", Encoding.UTF8.GetBytes("[see] " + new string('x', 9000))));
    }

    [Fact]
    public void LegacyEncodedBytesAreText()
    {
        Assert.Equal("text/plain", Mime.DetectMimeTypeFromBytes(Encoding.Latin1.GetBytes("Résumé of the \x93year\x94")));
        Assert.Null(Mime.DetectMimeTypeFromBytes(new byte[] { 1, 2, 0xFF, 0, 0x81 }));
    }

    private static byte[] Zip(params (string Name, string Content)[] entries)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, content) in entries)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(content);
            }
        return stream.ToArray();
    }

    [Fact]
    public void PackagesAreTypedByWhatTheyDeclare()
    {
        Assert.Equal("application/vnd.oasis.opendocument.text",
            Mime.DetectMimeTypeFromBytes(Zip(("mimetype", "application/vnd.oasis.opendocument.text"), ("word/document.xml", ""))));
        Assert.Equal(Mime.KmzMimeType, Mime.DetectMimeTypeFromBytes(Zip(("doc.kml", ""), ("files/icon.png", ""))));
        Assert.Equal("application/zip", Mime.DetectMimeTypeFromBytes(Zip(("doc.kml", ""), ("readme.txt", ""))));
        Assert.Equal(Mime.ShapefileZipMimeType, Mime.DetectMimeTypeFromBytes(Zip(("Roads.shp", ""), ("roads.dbf", ""), ("roads.shx", ""))));
        // The names appear in a member's text, not in the directory.
        Assert.Equal("application/zip", Mime.DetectMimeTypeFromBytes(Zip(("notes.txt", "word/document.xml"))));
        string types = "<Types xmlns=\"t\"><Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.ms-excel.sheet.macroEnabled.main+xml\"/></Types>";
        Assert.Equal("application/vnd.ms-excel.sheet.macroEnabled.12", Mime.DetectMimeTypeFromBytes(Zip(("[Content_Types].xml", types))));
    }

    [Fact]
    public void AMacroEnabledExtensionKeepsItsType() =>
        Assert.Equal("application/vnd.ms-excel.sheet.macroEnabled.12",
            Mime.ResolveWithContent("application/vnd.ms-excel.sheet.macroEnabled.12", Zip(("xl/workbook.xml", ""))));

    [Theory]
    [InlineData("Text/Markdown; charset=utf-8", "text/markdown")]
    [InlineData("application/x-tex", "application/x-latex")]
    [InlineData("text/x-shellscript", "text/x-source-code")]
    [InlineData("application/vnd.apple.numbers", "application/x-iwork-numbers-sffnumbers")]
    [InlineData("application/x-unheard-of", "application/x-unheard-of")]
    public void ACallersTypeIsNormalised(string given, string expected) => Assert.Equal(expected, Mime.Normalize(given));

    [Fact]
    public void OctetStreamFromTheCallerIsDetectedAgain()
    {
        var result = new Extractor().Extract(
            ExtractInput.FromBytes(Encoding.UTF8.GetBytes("<html><body><h1>Title</h1></body></html>"), "application/octet-stream"),
            new ExtractionConfig { OutputFormat = OutputFormat.Markdown });
        Assert.Contains("# Title", result.Results[0].Content);
    }

    [Fact]
    public void ATextFileNamedDotIsAGraph()
    {
        byte[] graph = Encoding.UTF8.GetBytes("digraph g { a -> b; }\n");
        Assert.Equal(Mime.CodeMimeType, Mime.ResolveWithContent("application/msword", graph, true, "g.dot"));
        Assert.Equal(Mime.CodeMimeType, Mime.DetectMimeType("f.baml", checkExists: false));
    }
}
