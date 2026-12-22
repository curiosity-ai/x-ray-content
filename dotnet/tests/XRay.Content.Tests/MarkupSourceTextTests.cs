using System.Text;
using Xunit;
using XRay.Content.Core;
using XRay.Content.Types;

namespace XRay.Content.Tests;

/// <summary>Byte-order marks, declared charsets and undeclared legacy encodings of text formats.</summary>
public class MarkupSourceTextTests
{
    private static byte[] In(string encoding, string text)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(encoding).GetBytes(text);
    }

    private static ExtractedDocument Extract(byte[] bytes, string mime) =>
        new Extractor().Extract(ExtractInput.FromBytes(bytes, mime), new ExtractionConfig()).Results[0];

    [Theory]
    [InlineData("shift_jis", "日本語の文章です。これはテストの文書です。")]
    [InlineData("euc-jp", "日本語の文章です。これはテストの文書です。")]
    [InlineData("gb18030", "这是一个用于测试的中文文档，内容很简单。")]
    [InlineData("big5", "這是一個用於測試的中文文件，內容很簡單。")]
    [InlineData("euc-kr", "이것은 시험용 한국어 문서입니다. 내용은 간단합니다.")]
    [InlineData("windows-1251", "Это простой документ на русском языке для проверки.")]
    [InlineData("koi8-r", "Это простой документ на русском языке для проверки.")]
    [InlineData("windows-1253", "Αυτό είναι ένα απλό ελληνικό κείμενο για δοκιμή.")]
    [InlineData("windows-1255", "זהו מסמך פשוט בעברית לצורך בדיקה של הקידוד.")]
    [InlineData("windows-1256", "هذا مستند بسيط باللغة العربية لاختبار الترميز.")]
    [InlineData("windows-1250", "Zażółć gęślą jaźń, prosty dokument po polsku.")]
    [InlineData("windows-1252", "Größe über alles: café, naïve façade – “quoted”.")]
    [InlineData("windows-1252", "résumé")]
    public void AnUndeclaredLegacyEncodingIsRecognised(string encoding, string text)
    {
        Assert.Equal(text, SourceText.Decode(In(encoding, text)).Text);
        Assert.False(SourceText.Decode(In(encoding, text)).Lossy);
    }

    [Fact]
    public void Utf8WithAStrayByteStaysUtf8AndIsReported()
    {
        byte[] bytes = [.. Encoding.UTF8.GetBytes("Überprüfung größer "), 0xE9, .. Encoding.UTF8.GetBytes(" Straße")];
        var result = Extract(bytes, "text/markdown");
        Assert.Contains("Überprüfung größer \uFFFD Straße", result.Content);
        Assert.Contains(result.ProcessingWarnings, w => w.Source == "markdown" && w.Message.Contains("not valid UTF-8"));
    }

    [Fact]
    public void AByteOrderMarkDoesNotHideTheFirstHeadingOrFrontMatter()
    {
        byte[] bytes = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("---\ntitle: Report\n---\n\n# First\n")];
        var result = Extract(bytes, "text/markdown");
        Assert.Equal("Report", result.Metadata.Title);
        Assert.Equal("First", result.Content.Trim().Split('\n')[^1]);
        Assert.Equal("Titel", Extract([0xFF, 0xFE, .. Encoding.Unicode.GetBytes("Titel")], "text/x-rst").Content.Trim());
    }

    [Fact]
    public void ANotebookWithAByteOrderMarkIsRead()
    {
        byte[] bytes = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(
            """{"cells":[{"cell_type":"markdown","metadata":{},"source":["Hello notebook"]}],"metadata":{},"nbformat":4,"nbformat_minor":5}""")];
        Assert.Contains("Hello notebook", Extract(bytes, "application/x-ipynb+json").Content);
    }

    [Fact]
    public void HtmlIsReadInTheCharsetItDeclares()
    {
        const string body = "<p>안녕하세요</p>";
        Assert.Contains("안녕하세요", Extract(In("euc-kr", "<html><head><meta charset=\"euc-kr\"></head><body>" + body), "text/html").Content);
        Assert.Contains("안녕하세요", Extract(In("euc-kr",
            "<html><head><meta http-equiv='Content-Type' content='text/html; charset=ks_c_5601-1987'></head>" + body), "text/html").Content);
        Assert.Contains("café", Extract(In("windows-1252", "<meta charset=iso-8859-1><p>café</p>"), "text/html").Content);
    }

    [Fact]
    public void XmlIsReadInTheEncodingItsDeclarationNames()
    {
        byte[] bytes = In("windows-1251", "<?xml version=\"1.0\" encoding=\"windows-1251\"?><doc><p>Привет</p></doc>");
        Assert.Contains("Привет", Extract(bytes, "application/xml").Content);
    }

    [Fact]
    public void RawEightBitMailHeadersAreReadInTheCharsetTheMessageDeclares()
    {
        byte[] bytes = In("euc-kr",
            "Subject: 회의 일정\r\nFrom: 홍길동 <hong@example.com>\r\nTo: a@example.com\r\nX-Mailer: Legacy\r\n"
            + "MIME-Version: 1.0\r\nContent-Type: text/plain; charset=\"ks_c_5601-1987\"\r\n\r\n내일 회의가 있습니다\r\n");
        var result = Extract(bytes, "message/rfc822");
        Assert.Contains("회의 일정", result.Content);
        Assert.Contains("내일 회의가 있습니다", result.Content);
        Assert.DoesNotContain("\uFFFD", result.Content);
    }

    [Fact]
    public void AnArchiveMemberInALegacyEncodingIsReadInIt()
    {
        const string text = "Это простой документ на русском языке для проверки.";
        Assert.Equal(text, XRay.Content.Internal.Archive.ZipReader.DecodeArchiveText(In("windows-1251", text)));
    }
}
