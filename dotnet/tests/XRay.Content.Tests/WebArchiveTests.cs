using System.Diagnostics;
using System.Text;
using XRay.Content.Core;
using XRay.Content.Extractors;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>
/// Saved web pages, an X-Ray addition with no upstream counterpart. The corpus tests read
/// <c>test_documents/web_archive</c> and are skipped when it is absent.
/// </summary>
public sealed class WebArchiveTests
{
    private const string ChromeHead = "From: <Saved by Blink>\nSnapshot-Content-Location: https://site.example/a/page.html\nSubject: Saved\n"
        + "Date: Wed, 23 Dec 2026 09:21:56 GMT\nMIME-Version: 1.0\nContent-Type: multipart/related; type=\"text/html\"; boundary=\"b\"\n\n";
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

    private static string Part(string location, string body, string type = "text/html; charset=utf-8", string more = "") =>
        $"--b\nContent-Type: {type}\nContent-Location: {location}\n{more}\n{body}\n";

    private static string Picture(string location, string more = "") => Part(location, Png, "image/png", "Content-Transfer-Encoding: base64\n" + more);

    private static byte[] Chrome(params string[] parts) => Bytes(ChromeHead + string.Concat(parts) + "--b--\n");

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text.ReplaceLineEndings("\r\n"));

    private static byte[] Page(string html, params string[] parts) => Chrome([Part("https://site.example/a/page.html", html), .. parts]);

    private static ExtractedDocument Extract(byte[] content, OutputFormat? format = null, string name = "page.mhtml", ExtractionConfig? config = null)
    {
        config ??= new ExtractionConfig();
        config.OutputFormat = format ?? OutputFormat.Markdown;
        string mime = Mime.ResolveWithContent(name.Contains('.') ? Mime.DetectMimeType(name, checkExists: false) : null, content);
        var result = new Extractor().Extract(ExtractInput.FromBytes(content, mime, name), config);
        Assert.Empty(result.Errors);
        return Assert.Single(result.Results);
    }

    private static string Html(byte[] content, long? length = null) =>
        WebArchive.Open(content).ToHtml(length is { } l ? new WebArchiveHtmlOptions { MaxLength = l } : null);

    // ── extraction ───────────────────────────────────────────────────────────

    [Fact]
    public void ThePageIsReadLikeAnHtmlFileWithItsFullAddresses()
    {
        const string html = "<html><head><title>T</title></head><body><h1>Head</h1><p>See <a href=\"{0}\">this</a>.</p><table><tr><th>a</th></tr><tr><td>1</td></tr></table></body></html>";
        var archived = Extract(Page(string.Format(null, html, "../b.html?x=1&amp;y=2")));
        var plain = Extract(Encoding.UTF8.GetBytes(string.Format(null, html, "https://site.example/b.html?x=1&amp;y=2")), name: "page.html");

        Assert.Equal(plain.Content, archived.Content);
        Assert.Contains("[this](https://site.example/b.html?x=1&y=2)", archived.Content, StringComparison.Ordinal);
        Assert.Equal(WebArchiveExtractor.MhtmlMimeType, archived.MimeType);
        Assert.Single(archived.Tables);
        Assert.Equal("T", archived.Metadata.Title);
        Assert.Equal("https://site.example/a/page.html", archived.Metadata.Additional["page_url"].GetString());
        Assert.Equal("2026-12-23T09:21:56+00:00", archived.Metadata.Additional["saved_at"].GetString());
        Assert.Equal("2026-12-23T09:21:56Z", archived.Metadata.CreatedAt);
    }

    [Fact]
    public void PicturesAreListedAndCarryBytesOnlyWhenAsked()
    {
        byte[] page = Page("<p><img src='cid:one@x' alt='First'><img src=../p/two.png><img src=gone.png></p>",
            Picture("https://site.example/one.png", "Content-ID: <one@x>\n"), Picture("https://site.example/p/two.png"));

        var doc = Extract(page);
        Assert.Equal(["https://site.example/one.png", "https://site.example/p/two.png"], doc.Images!.Select(i => i.SourcePath));
        Assert.All(doc.Images!, i => Assert.Empty(i.Data));
        Assert.Equal(("First", 1u, "PNG"), (doc.Images![0].Description, doc.Images[0].Width, doc.Images[0].Format));
        Assert.Contains("![First](https://site.example/one.png)", doc.Content, StringComparison.Ordinal);

        Assert.All(Extract(page, config: new ExtractionConfig { ExtractImages = true }).Images!, i => Assert.Equal(Convert.FromBase64String(Png), i.Data));
    }

    [Fact]
    public void TheStartParameterNamesThePage()
    {
        byte[] page = Bytes("MIME-Version: 1.0\nContent-Type: multipart/related; boundary=b; start=\"<main@x>\"\n\n"
            + "--b\nContent-Type: text/html\n\n<title>Other</title><p>second\n--b\nContent-Type: text/html\nContent-ID: <main@x>\n\n<title>Main</title><p>first\n--b--\n");
        var doc = Extract(page, OutputFormat.Plain);
        Assert.Equal("Main", doc.Metadata.Title);
        Assert.True(doc.Content.IndexOf("first", StringComparison.Ordinal) < doc.Content.IndexOf("second", StringComparison.Ordinal));
    }

    [Fact]
    public void FramesFollowThePage()
    {
        byte[] page = Page("<title>Outer</title><p>outer</p><iframe src=in/f.html title=F></iframe>",
            Part("https://site.example/a/in/f.html", "<title>Inner</title><h2>inner</h2><a href=x.html>x</a><table><tr><th>q</th></tr><tr><td>7</td></tr></table>"));
        foreach (var format in (OutputFormat[])[OutputFormat.Markdown, OutputFormat.Html, OutputFormat.Plain])
        {
            var doc = Extract(page, format);
            string text = doc.FormattedContent ?? doc.Content;
            Assert.True(text.IndexOf("outer", StringComparison.Ordinal) < text.IndexOf("inner", StringComparison.Ordinal), text);
            Assert.DoesNotContain("title: Inner", text, StringComparison.Ordinal);
            Assert.Single(doc.Tables);
            Assert.Equal("Outer", doc.Metadata.Title);
        }
        Assert.Contains("https://site.example/a/in/x.html", Extract(page).Content, StringComparison.Ordinal);
    }

    [Fact]
    public void AMessageWithoutHtmlGivesItsText()
    {
        var doc = Extract(Bytes(ChromeHead + "--b\nContent-Type: text/plain; charset=iso-8859-2\nContent-Transfer-Encoding: quoted-printable\n\nza=BF=F3=B3=E6\n\nsecond\n--b--\n"));
        Assert.Equal("zażółć\n\nsecond", doc.Content.Trim());
        Assert.Equal("Saved", doc.Metadata.Title);
    }

    [Theory]
    [InlineData("windows-1251", "\\u041F\\u0440\\u0438\\u0432\\u0435\\u0442")]
    [InlineData("shift_jis", "\\u65E5\\u672C")]
    [InlineData("utf-16", "\\u65E5\\u672C")]
    public void ThePartNamesItsCharset(string charset, string escaped)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        string text = System.Text.RegularExpressions.Regex.Unescape(escaped);
        string body = Convert.ToBase64String(Encoding.GetEncoding(charset).GetBytes($"<p>{text}</p>"));
        var doc = Extract(Chrome(Part("https://x.example/", body, "text/html; charset=" + charset, "Content-Transfer-Encoding: base64\n")));
        Assert.Contains(text, doc.Content, StringComparison.Ordinal);
    }

    [Fact]
    public void AComponentAndACutOffFileKeepTheirText()
    {
        string whole = ChromeHead + Part("https://x.example/", "<p>before</p><x-y><template shadowmode=3D\"open\"><p>in=\nside</p></template></x-y><template>never</template><p>last", more: "Content-Transfer-Encoding: quoted-printable\n");
        var doc = Extract(Bytes(whole));
        Assert.Contains("inside", doc.Content, StringComparison.Ordinal);
        Assert.Contains("last", doc.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("never", doc.Content, StringComparison.Ordinal);
    }

    // ── detection ────────────────────────────────────────────────────────────

    [Fact]
    public void SavedPagesAreRecognised()
    {
        byte[] chrome = Page("<p>x"), word = Bytes("MIME-Version: 1.0\nContent-Type: multipart/related; boundary=\"b\"\n\nThis document is a Single File Web Page\n" + Part("file:///C:/1/a.htm", "<p>x") + "--b--\n");
        Assert.Equal(WebArchiveExtractor.MhtmlMimeType, Mime.DetectMimeTypeFromBytes(chrome));
        Assert.Equal(WebArchiveExtractor.MhtmlMimeType, Mime.DetectMimeTypeFromBytes(word));
        Assert.Equal(WebArchiveExtractor.MhtmlMimeType, Mime.DetectMimeType("a.MHT", checkExists: false));
        Assert.Equal(WebArchiveExtractor.SafariMimeType, Mime.DetectMimeType("a.webarchive", checkExists: false));
        foreach (string alias in (string[])["multipart/related", "application/x-mimearchive", "application/x-webarchive"])
            Assert.IsType<WebArchiveExtractor>(Registry.RegisterDefaults().ForMime(Mime.Normalize(alias)));
        Assert.True(WebArchive.IsWebArchive(chrome));
        Assert.False(WebArchive.IsWebArchive("bplist00 nothing of the kind"u8));
    }

    private const string Letter = "From: Ola <ola@example.com>\nTo: mina@example.com\nSubject: Letter\nDate: Mon, 2 Mar 2026 10:00:00 +0000\nMIME-Version: 1.0\n"
        + "Content-Type: multipart/related; boundary=\"b\"\n\n--b\nContent-Type: text/html\n\n<p>Dear Mina</p>\n--b--\n";

    [Fact]
    public void AnEmailStaysAnEmailWhateverItIsCalled()
    {
        Assert.NotEqual(WebArchiveExtractor.MhtmlMimeType, Mime.DetectMimeTypeFromBytes(Bytes(Letter)));
        var letter = Extract(Bytes(Letter), name: "letter.eml");
        Assert.Contains("ola@example.com", letter.Content, StringComparison.Ordinal);
        Assert.Equal(letter.Content, Extract(Bytes(Letter), name: "letter.mht").Content);
        // One whose sender is not stated is still what its name says.
        Assert.Equal("message/rfc822", Extract(Page("<p>x"), name: "page.eml").MimeType);
    }

    // ── preview ──────────────────────────────────────────────────────────────

    [Fact]
    public void ThePreviewHoldsEverythingItNeeds()
    {
        string html = Html(Page("<!DOCTYPE html><html><head><title>T</title><link rel=stylesheet href=s.css media=screen></head><body><img src=../i.png alt=\"a &amp; b\"><a href=b.html>b</a><a href=page.html#c>c</a></body></html>",
            Part("https://site.example/a/s.css", "@import 'sub/t.css' print; p { background: url( ../i.png ) }", "text/css"),
            Part("https://site.example/a/sub/t.css", "q { background: url('../../i.png') }", "text/css"), Picture("https://site.example/i.png")));

        Assert.StartsWith("<!DOCTYPE html><html><head><meta charset=\"utf-8\"><meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none';", html, StringComparison.Ordinal);
        string data = "data:image/png;base64," + Png;
        Assert.Contains($"<style media=\"screen\">@media print{{q {{ background: url(\"{data}\") }}}} p {{ background: url(\"{data}\") }}</style>", html, StringComparison.Ordinal);
        Assert.Contains($"<img src=\"{data}\" alt=\"a &amp; b\">", html, StringComparison.Ordinal);
        Assert.Contains("<a href=\"https://site.example/a/b.html\" target=\"_blank\" rel=\"noopener noreferrer\">b</a><a href=\"#c\">c</a>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ChromesSheetOfAStyleElementIsFoundByItsIdentifier() =>
        Assert.Contains("<style>h2{color:red}", Html(Page("<link rel=stylesheet href='cid:css-1@mhtml.blink' /><h2>x</h2>", Part("cid:css-1@mhtml.blink", "@charset \"utf-8\";h2{color:red}", "text/css"))), StringComparison.Ordinal);

    [Fact]
    public void FramesStandInsideThePreview()
    {
        string html = Html(Page("<frameset><frame src=f.html></frameset>", Part("https://site.example/a/f.html", "<p title='\"'>in</p><iframe src=page.html></iframe><iframe src=f.html></iframe>")));
        Assert.Contains("srcdoc=\"&lt;html>".Replace("&lt;html>", "&lt;meta", StringComparison.Ordinal), html, StringComparison.Ordinal);
        Assert.Contains("title=&quot;&amp;quot;&quot;>in", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// Each of these made a browser fetch the address or run the script when it was in a page as it is. The same list was shown in Chrome
    /// as a preview, with the policy taken out of it, and nothing was fetched.
    /// </summary>
    [Theory]
    [InlineData("<img src=\"http://evil/\">")]
    [InlineData("<img srcset=\"http://evil/ 1x\">")]
    [InlineData("<img/src=\"http://evil/\"/onerror=evil()>")]
    [InlineData("<script>fetch('http://evil/')</script>")]
    [InlineData("<ScRiPt src=http://evil/></sCrIpT >")]
    [InlineData("<svg><image href=\"http://evil/\"/><use href=\"http://evil/#a\"/><script>evil()</script></svg>")]
    [InlineData("<svg><a><animate attributeName=href to=\"javascript:evil()\"/></a></svg>")]
    [InlineData("<svg fill=\"url(http://evil/#x)\" mask=\"u\\72l(http://evil/)\"></svg>")]
    [InlineData("<style>@import \"http://evil/\"; @\\69mport 'http://evil/'; p{background:u\\72l(http://evil/)}</style>")]
    [InlineData("<style>p{background:image-set(\"http://evil/\" 1x)} i{background:url(\"http://evil/)}</style>")]
    [InlineData("<div style=\"background:u&#92;72l(http://evil/)\">")]
    [InlineData("<table background=\"http://evil/\">")]
    [InlineData("<link rel=preconnect href=http://evil/><link rel=stylesheet href=http://evil/>")]
    [InlineData("<meta http-equiv=refresh content=\"0;url=http://evil/\"><base href=\"http://evil/\">")]
    [InlineData("<iframe src=\"http://evil/\"></iframe><iframe srcdoc=\"<img src=http://evil/>\"></iframe>")]
    [InlineData("<object data=http://evil/></object><embed src=http://evil/><video src=http://evil/ poster=http://evil/></video>")]
    [InlineData("<form action=http://evil/><button formaction=http://evil/>b</button></form>")]
    [InlineData("<a href=\"java&#10;script:evil()\" ping=http://evil/>l</a>")]
    [InlineData("<a href=\" javascript:evil()\" onclick=evil()>l</a>")]
    [InlineData("<body onload=evil()><marquee onstart=evil()>")]
    [InlineData("<!--><img src=http://evil/>-->")]
    [InlineData("<!-- --!><img src=http://evil/>-->")]
    [InlineData("<template shadowrootmode=open><img src=http://evil/></template>")]
    [InlineData("<a href=file:///etc/evil>f</a>")]
    public void NothingIsFetchedOrRun(string attack)
    {
        string html = Html(Page("<p>x</p>" + attack));
        Assert.DoesNotContain("evil", html, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("<noscript><p title=\"</noscript><img src=1 onerror=evil()>\"></noscript>")]
    [InlineData("<title><img src=1 onerror=evil()></title>")]
    [InlineData("<textarea><img src=1 onerror=evil()></textarea>")]
    [InlineData("<xmp><img src=1 onerror=evil()></xmp>")]
    [InlineData("<svg><![CDATA[<img src=1 onerror=evil()>]]></svg>")]
    [InlineData("<style>a{content:\"\\3C/style><img src=1 onerror=evil()>\"}</style>")]
    [InlineData("<svg><style><img src=1 onerror=evil()></style></svg>")]
    [InlineData("<math><mtext><table><mglyph><style><!--</style><img title=\"--&gt;&lt;img src=1 onerror=evil()&gt;\"></table></math>")]
    [InlineData("<plaintext><img src=1 onerror=evil()>")]
    public void TextThatLooksLikeATagStaysText(string attack)
    {
        // A page read a second time says whether a tag came of it: one would have lost its attribute.
        string once = Html(Page(attack));
        var tokens = new Internal.Web.HtmlTokens(once);
        while (tokens.Read())
            if (tokens.Kind == Internal.Web.HtmlTokenKind.StartTag) Assert.DoesNotContain(tokens.Attributes, a => a.Name == "onerror");
    }

    [Fact]
    public void ALimitLeavesPicturesOutThenEndsThePageAndSaysSo()
    {
        byte[] page = Page("<p>start</p><img src=i.png>" + string.Concat(Enumerable.Repeat("<p>filler</p>", 300)) + "<p>end</p>",
            Part("https://site.example/a/i.png", Convert.ToBase64String([.. Convert.FromBase64String(Png), .. new byte[20_000]]), "image/png", "Content-Transfer-Encoding: base64\n"));
        var archive = WebArchive.Open(page);
        Assert.Contains("base64", archive.ToHtml(), StringComparison.Ordinal);
        Assert.Empty(archive.Warnings);

        string smaller = archive.ToHtml(new WebArchiveHtmlOptions { MaxLength = 12_000 });
        Assert.DoesNotContain("base64", smaller, StringComparison.Ordinal);
        Assert.Contains("end</p>", smaller, StringComparison.Ordinal);
        Assert.Contains("pictures", Assert.Single(archive.Warnings), StringComparison.Ordinal);

        string cut = archive.ToHtml(new WebArchiveHtmlOptions { MaxLength = 3_000 });
        Assert.InRange(cut.Length, 1_000, 3_000);
        Assert.DoesNotContain("end</p>", cut, StringComparison.Ordinal);
        Assert.Contains(archive.Warnings, w => w.Contains("end is missing", StringComparison.Ordinal));
    }

    [Fact]
    public void ThePreviewCanBeWrittenToAStreamAndCancelled()
    {
        byte[] page = Page("<p>zażółć</p>");
        using var input = new MemoryStream(page);
        var archive = WebArchive.Open(input);
        using var output = new MemoryStream();
        archive.WriteHtml(output);
        Assert.Equal(archive.ToHtml(), Encoding.UTF8.GetString(output.ToArray()));

        using var source = new CancellationTokenSource();
        source.Cancel();
        input.Position = 0;
        Assert.ThrowsAny<OperationCanceledException>(() => WebArchive.Open(input, source.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => WebArchive.Open(page, source.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => archive.ToHtml(null, source.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => archive.WriteHtml(output, null, source.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => new Extractor().Extract(ExtractInput.FromBytes(page, WebArchiveExtractor.MhtmlMimeType, "a.mht"), new ExtractionConfig(), source.Token));
    }

    // ── hostile input ────────────────────────────────────────────────────────

    [Fact]
    public void WorkDoesNotGrowOutOfProportion()
    {
        string[] pages =
        [
            Encoding.UTF8.GetString(Page(string.Concat(Enumerable.Repeat("<iframe src=f0.html></iframe>", 5_000)),
                [.. Enumerable.Range(0, 9).Select(i => Part($"https://site.example/a/f{i}.html", string.Concat(Enumerable.Repeat($"<iframe src=f{i + 1}.html></iframe>", 200)) + new string('&', 5_000)))])),
            Encoding.UTF8.GetString(Page("<style>" + string.Concat(Enumerable.Repeat("@import 's.css';", 50_000)) + "</style>",
                Part("https://site.example/a/s.css", string.Concat(Enumerable.Repeat("@import 's.css';b{c:url(d)}", 50_000)), "text/css"))),
            Encoding.UTF8.GetString(Page("<style>" + new string('(', 500_000) + "</style><a " + string.Concat(Enumerable.Repeat("q=1 ", 500_000)) + ">")),
            ChromeHead + string.Concat(Enumerable.Repeat("--b\nContent-Type: multipart/mixed; boundary=b\n\n", 50_000)) + "--b\nContent-Type: text/html\n\n<p>x",
        ];
        foreach (string page in pages)
        {
            var watch = Stopwatch.StartNew();
            try { Html(Encoding.UTF8.GetBytes(page)); }
            catch (InvalidDataException) { }
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"{watch.Elapsed}");
        }
    }

    [Fact]
    public void ADamagedPropertyListIsAParseError()
    {
        // One object, a dictionary whose only key and value are itself.
        byte[] list = [.. "bplist00"u8, 0xD1, 0, 0, 8, 0, 0, 0, 0, 0, 0, 1, 1, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 11];
        Assert.Throws<InvalidDataException>(() => WebArchive.Open(list));
        for (int i = 0; i < list.Length; i++)
            foreach (byte value in (byte[])[0, 1, 0x7F, 0xFF])
            {
                byte[] copy = [.. list];
                copy[i] = value;
                Assert.Throws<InvalidDataException>(() => WebArchive.Open(copy));
            }
    }

    // ── corpus ───────────────────────────────────────────────────────────────

    private static byte[]? Fixture(string name) =>
        ProjectExtractorTests.CorpusFolder("web_archive") is { } root ? File.ReadAllBytes(Path.Combine(root, name)) : null;

    [Theory]
    [InlineData("chrome-bridges.mhtml", "Bridges of Łódź – a survey", "| Station  | 118 m  | 1968  |", "Wind at the site: **4 m/s**", 1)]
    [InlineData("word-report.mht", "Site report", "The café bridge cost € 12–more than planned.", "| North | Good  |", 1)]
    [InlineData("ie-frames.mht", "Weather archive", "# Август", "[Данные](http://weather.example/data/aug.csv)", 0)]
    [InlineData("safari-bridges.webarchive", "Bridges in Safari", "“Stone” and steel, [the list](http://bridges.example/list.html).", "Wind: 4 m/s ↑", 1)]
    [InlineData("tika/testMHTMLFirefox.mhtml", "Aperture Framework", "a Java framework for getting data and metadata", "Etymology: Middle English", 1)]
    [InlineData("tika/testWEBARCHIVE.webarchive", "Apache Tika - Apache Tika", "## Apache Tika - a content analysis toolkit", "(http://tika.apache.org/download.html)", 3)]
    public void CorpusFilesAreRead(string name, string title, string first, string second, int pictures)
    {
        if (Fixture(name) is not { } content) return;
        var doc = Extract(content, name: "no-extension");
        Assert.Equal(title, doc.Metadata.Title);
        Assert.Contains(first, doc.Content, StringComparison.Ordinal);
        Assert.Contains(second, doc.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("must not appear", doc.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("shows no frames", doc.Content, StringComparison.Ordinal);
        Assert.Equal(pictures, doc.Images?.Count ?? 0);

        string html = Html(content);
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("src=\"http", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<link", html, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("chrome-bridges.mhtml")]
    [InlineData("ie-frames.mht")]
    [InlineData("safari-bridges.webarchive")]
    public void DamagedFilesEndInAResultOrAParseError(string name)
    {
        if (Fixture(name) is not { } whole) return;
        var random = new Random(7);
        for (int round = 0; round < 300; round++)
        {
            byte[] bytes = round % 3 == 0 ? whole[..random.Next(whole.Length)] : [.. whole];
            for (int i = 0; round % 3 != 0 && i < 1 << random.Next(8); i++) bytes[random.Next(bytes.Length)] = (byte)random.Next(256);
            try
            {
                Html(bytes);
                new WebArchiveExtractor().Extract(bytes, name.EndsWith("mht", StringComparison.Ordinal) ? WebArchiveExtractor.MhtmlMimeType : WebArchiveExtractor.SafariMimeType, new ExtractionConfig());
            }
            catch (InvalidDataException) { }
        }
    }

    [Fact]
    public void NoEmailOfTheCorpusIsTakenForAPage()
    {
        string? root = ProjectExtractorTests.CorpusFolder("email");
        if (root is null) return;
        foreach (string file in Directory.EnumerateFiles(root, "*.eml", SearchOption.AllDirectories))
        {
            byte[] content = File.ReadAllBytes(file);
            // One of them is a saved page: no sender, no way it went, a page and its picture.
            Assert.Equal(file.EndsWith("multipart-related-mhtml.eml", StringComparison.Ordinal), WebArchive.IsWebArchive(content));
            Assert.Equal("message/rfc822", Mime.ResolveWithContent("message/rfc822", content, true, file));
        }
    }
}
