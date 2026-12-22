using System.Text;
using XRay.Content.Core;
using XRay.Content.Types;
using Xunit;
using static XRay.Content.Tests.SyntheticSheets;

namespace XRay.Content.Tests;

/// <summary>
/// A document over <see cref="SecurityLimits.MaxContentSize"/> or <see cref="SecurityLimits.MaxIterations"/>
/// keeps what was read up to there, with one warning that names the limit.
/// </summary>
public class ExtractionLimitTests
{
    private const int Lines = 60;

    private static string Word(int i) => $"word{i:000}";

    private static string Join(string separator, Func<string, string> each, string? emoji = null) =>
        string.Join(separator, Enumerable.Range(1, Lines).Select(i => each(Word(i) + emoji)));

    /// <summary>Sixty short paragraphs, rows or keys in the given format.</summary>
    private static (byte[] Bytes, string Mime) Document(string format, string? tail = null) => format switch
    {
        "md" => (Utf8(Join("\n\n", w => w, tail)), "text/markdown"),
        "org" => (Utf8(Join("\n\n", w => w, tail)), "text/x-org"),
        "rst" => (Utf8(Join("\n\n", w => w, tail)), "text/x-rst"),
        "adoc" => (Utf8(Join("\n\n", w => w, tail)), "text/asciidoc"),
        "tex" => (Utf8("\\begin{document}\n" + Join("\n\n", w => w, tail) + "\n\\end{document}"), "application/x-latex"),
        "vtt" => (Utf8("WEBVTT\n\n" + Join("\n\n", w => "00:00:01.000 --> 00:00:02.000\n" + w, tail)), "text/vtt"),
        "csv" => (Utf8(Join("\n", w => w + ",x", tail)), "text/csv"),
        "html" => (Utf8("<html><body>" + Join("", w => $"<p>{w}</p>", tail) + "</body></html>"), "text/html"),
        "xml" => (Utf8("<r>" + Join("", w => $"<a>{w}</a>", tail) + "</r>"), "application/xml"),
        "json" => (Utf8("[" + Join(",", w => $"\"{w}\"", tail) + "]"), "application/json"),
        "docbook" => (Utf8("<article xmlns=\"http://docbook.org/ns/docbook\">" + Join("", w => $"<para>{w}</para>", tail) + "</article>"), "application/docbook+xml"),
        "rtf" => (Utf8("{\\rtf1\\ansi " + Join("\\par ", w => w) + "}"), "application/rtf"),
        "ipynb" => (Utf8("{\"cells\":[" + Join(",", w => $"{{\"cell_type\":\"markdown\",\"metadata\":{{}},\"source\":[\"{w}\"]}}", tail)
            + "],\"metadata\":{},\"nbformat\":4,\"nbformat_minor\":5}"), "application/x-ipynb+json"),
        "xlsx" => (Xlsx([("One", SheetData(Lines, 1, "word"))]), XlsxMime),
        "xls" => (Xls(("One", XlsLabels(Lines, 1, "word"))), XlsMime),
        "ods" => (Ods([("One", OdsRows(Lines, 1, "word"))]), OdsMime),
        "odt" => (Zip(("content.xml", Utf8("<office:document-content xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\""
            + " xmlns:text=\"urn:oasis:names:tc:opendocument:xmlns:text:1.0\"><office:body><office:text>"
            + Join("", w => $"<text:p>{w}</text:p>", tail) + "</office:text></office:body></office:document-content>"))),
            "application/vnd.oasis.opendocument.text"),
        "pptx" => (Zip(("ppt/slides/slide1.xml", Utf8("<p:sld xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\""
            + " xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\"><p:cSld><p:spTree><p:sp><p:txBody>"
            + Join("", w => $"<a:p><a:r><a:t>{w}</a:t></a:r></a:p>", tail) + "</p:txBody></p:sp></p:spTree></p:cSld></p:sld>"))),
            "application/vnd.openxmlformats-officedocument.presentationml.presentation"),
        "pdf" => (SyntheticPdf.OnePage("BT /F1 10 Tf 72 760 Td 12 TL " + Join(" ", w => $"({w}.) Tj T*") + " ET").Build(), "application/pdf"),
        _ => throw new ArgumentException(format),
    };

    private static ExtractedDocument Extract(string format, SecurityLimits? limits, OutputFormat output, string? tail = null)
    {
        var (bytes, mime) = Document(format, tail);
        var result = new Extractor().Extract(ExtractInput.FromBytes(bytes, mime),
            new ExtractionConfig { OutputFormat = output, SecurityLimits = limits });
        Assert.Empty(result.Errors);
        return Assert.Single(result.Results);
    }

    private static (string First, string Last) Ends(string format) => format switch
    {
        "xlsx" or "xls" or "ods" => ("word1a", "word60a"),
        _ => (Word(1), Word(Lines)),
    };

    public static TheoryData<string, bool> TextFormats()
    {
        var data = new TheoryData<string, bool>();
        foreach (string f in new[] { "md", "org", "rst", "adoc", "tex", "vtt", "csv", "html", "xml", "json", "docbook", "rtf", "ipynb", "xlsx", "xls", "ods", "odt", "pptx", "pdf" })
        {
            data.Add(f, false);
            data.Add(f, true);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(TextFormats))]
    public void PastTheTextLimitTheStartIsKeptAndOneWarningSaysSo(string format, bool markdown)
    {
        var output = markdown ? OutputFormat.Markdown : OutputFormat.Plain;
        var (first, last) = Ends(format);
        var whole = Extract(format, null, output);
        Assert.Contains(last, whole.Content);
        // The PDF reader finds the letters of "word001" implausible for a language, limits or not.
        Assert.DoesNotContain(whole.ProcessingWarnings, w => w.Source != "pdf");

        var doc = Extract(format, new SecurityLimits { MaxContentSize = 200 }, output);
        Assert.Contains(first, doc.Content);
        Assert.DoesNotContain(last, doc.Content);
        string warning = Assert.Single(doc.ProcessingWarnings, w => !w.Message.Contains("implausible")).Message;
        Assert.Contains("max_content_size", warning);
        Assert.Contains("200 bytes of text", warning);
    }

    [Theory]
    [InlineData("csv")]
    [InlineData("xml")]
    [InlineData("json")]
    [InlineData("docbook")]
    [InlineData("html")]
    public void PastTheStepLimitTheStartIsKeptAndOneWarningSaysSo(string format)
    {
        var (first, last) = Ends(format);
        foreach (var output in new[] { OutputFormat.Plain, OutputFormat.Markdown })
        {
            var doc = Extract(format, new SecurityLimits { MaxIterations = 40 }, output);
            Assert.Contains(first, doc.Content);
            Assert.DoesNotContain(last, doc.Content);
            Assert.Contains("max_iterations", Assert.Single(doc.ProcessingWarnings).Message);
        }
    }

    /// <summary>Whichever byte the limit falls on, no character is cut in two.</summary>
    [Theory]
    [InlineData("md")]
    [InlineData("csv")]
    [InlineData("html")]
    [InlineData("xml")]
    [InlineData("json")]
    [InlineData("ipynb")]
    [InlineData("odt")]
    [InlineData("org")]
    [InlineData("pptx")]
    public void ACutNeverSplitsACharacter(string format)
    {
        for (int limit = 30; limit < 46; limit++)
        {
            string content = Extract(format, new SecurityLimits { MaxContentSize = limit }, OutputFormat.Plain, "\U0001F642é").Content;
            Assert.DoesNotContain('\uFFFD', content);
            // Encoding with an exception fallback refuses an unpaired surrogate.
            _ = new UTF8Encoding(false, throwOnInvalidBytes: true).GetBytes(content);
        }
    }

    [Theory]
    [InlineData("a\U0001F642b", 0, "")]
    [InlineData("a\U0001F642b", 1, "a")]
    [InlineData("a\U0001F642b", 4, "a")]
    [InlineData("a\U0001F642b", 5, "a\U0001F642")]
    [InlineData("a\U0001F642b", 6, "a\U0001F642b")]
    [InlineData("éé", 3, "é")]
    public void APrefixIsMeasuredInBytesAndEndsAtACharacter(string text, long max, string expected) =>
        Assert.Equal(expected, SecurityBudget.Utf8Prefix(text, max));

    /// <summary>A step limit below what a list needs must not leave it open for the renderers.</summary>
    [Fact]
    public void AnOpenListIsClosedWhereTheDocumentWasCut()
    {
        string notebook = "{\"cells\":[{\"cell_type\":\"markdown\",\"metadata\":{},\"source\":[\"start\\n\\n"
            + string.Concat(Enumerable.Range(1, 50).Select(i => $"- item{i:00}\\n")) + "\"]}],\"metadata\":{},\"nbformat\":4,\"nbformat_minor\":5}";
        var result = new Extractor().Extract(ExtractInput.FromBytes(Utf8(notebook), "application/x-ipynb+json"),
            new ExtractionConfig { OutputFormat = OutputFormat.Markdown, IncludeDocumentStructure = true, SecurityLimits = new SecurityLimits { MaxContentSize = 60 } });
        Assert.Empty(result.Errors);
        Assert.Contains("item02", result.Results[0].Content);
        Assert.DoesNotContain("item50", result.Results[0].Content);
    }

    /// <summary>
    /// The limits of an archived document are its own, and its archive says that it was cut: a reader
    /// of the archive's warnings would otherwise take it for complete.
    /// </summary>
    [Fact]
    public void AnArchiveNamesTheMemberThatWasCut()
    {
        byte[] inner = Zip(("cut.html", Document("html").Bytes), ("small.html", Utf8("<html><body><p>a</p></body></html>")));
        byte[] outer = Zip(("inner.zip", inner));
        var result = new Extractor().Extract(ExtractInput.FromBytes(outer, "application/zip"),
            new ExtractionConfig { SecurityLimits = new SecurityLimits { MaxContentSize = 300 } });
        Assert.Empty(result.Errors);

        var top = Assert.Single(result.Results);
        var middle = Assert.Single(top.Children!).Result;
        var cut = middle.Children!.Single(c => c.Path == "cut.html").Result;
        Assert.Contains(cut.ProcessingWarnings, w => w.Message.Contains("300 bytes of text"));
        Assert.Empty(middle.Children!.Single(c => c.Path == "small.html").Result.ProcessingWarnings);
        Assert.Contains(middle.ProcessingWarnings, w => w.Message.Contains("max_content_size") && w.Message.Contains("cut.html") && !w.Message.Contains("small.html"));
        Assert.Contains(top.ProcessingWarnings, w => w.Message.Contains("max_content_size") && w.Message.Contains("inner.zip"));
    }

    /// <summary>An attachment's text goes into the message, so the message is what has to say it was cut.</summary>
    [Fact]
    public void AMessageNamesTheAttachmentThatWasCut()
    {
        string eml = "From: a@example.com\r\nSubject: s\r\nMIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=b\r\n\r\n"
            + "--b\r\nContent-Type: text/plain\r\n\r\nbody\r\n"
            + "--b\r\nContent-Type: text/html; name=big.html\r\nContent-Disposition: attachment; filename=big.html\r\nContent-Transfer-Encoding: base64\r\n\r\n"
            + Convert.ToBase64String(Document("html").Bytes) + "\r\n--b--\r\n";
        var result = new Extractor().Extract(ExtractInput.FromBytes(Utf8(eml), "message/rfc822"),
            new ExtractionConfig { SecurityLimits = new SecurityLimits { MaxContentSize = 300 } });
        var doc = Assert.Single(result.Results);
        Assert.Contains("word001", doc.Content);
        Assert.Contains(doc.ProcessingWarnings, w => w.Message.Contains("max_content_size") && w.Message.Contains("big.html"));
    }
}
