using System.Text;
using XRay.Content.Core;
using XRay.Content.Extractors;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>
/// What a message's headers and parts say, through the encodings mailers write them in: recipient
/// names, raw and encoded header text, undeclared bodies, file names, and which parts are the text.
/// </summary>
public class EmailDecodingTests
{
    private const string Eml = "message/rfc822";

    private static ExtractedDocument Extract(byte[] data, string mime = Eml, OutputFormat? format = null)
    {
        var config = new ExtractionConfig { OutputFormat = format ?? OutputFormat.Plain };
        var result = new Extractor().Extract(ExtractInput.FromBytes(data, mime, mime == Eml ? "m.eml" : "m.msg"), config);
        Assert.Empty(result.Errors);
        return result.Results[0];
    }

    private static string Text(string eml, Encoding? encoding = null) =>
        Extract((encoding ?? Encoding.UTF8).GetBytes(eml.ReplaceLineEndings("\r\n"))).Content.ReplaceLineEndings("\n");

    private static EmailMetadata Meta(string eml) =>
        Assert.IsType<EmailMetadata>(Extract(Encoding.UTF8.GetBytes(eml)).Metadata.Format!.Payload);

    // ── recipients ──

    [Fact]
    public void RecipientsKeepTheirNames()
    {
        string text = Text("""
            From: a@example.com
            To: John Doe <john@example.com>, "Zoë Q." <zoe@example.com>, bare@example.com
            Cc: carol@example.com (Carol C.)
            Bcc: =?utf-8?b?Wm/Dqw==?= <z@example.com>
            Reply-To: Help Desk <help@example.com>

            Body.
            """);
        Assert.Contains("To: John Doe <john@example.com>, Zoë Q. <zoe@example.com>, bare@example.com\n", text);
        Assert.Contains("CC: Carol C. <carol@example.com>\n", text);
        Assert.Contains("BCC: Zoë <z@example.com>\n", text);
        Assert.Contains("Reply-To: Help Desk <help@example.com>\n", text);
    }

    /// <summary>The metadata lists hold addresses, as upstream's do.</summary>
    [Fact]
    public void AnEncodedCommaDoesNotSplitARecipient()
    {
        const string eml = "From: =?utf-8?q?Roe=2C_Jane?= <jane@example.com>\r\nTo: =?utf-8?q?Doe=2C_John?= <john@example.com>, b@example.com\r\n\r\nBody.";
        var meta = Meta(eml);
        Assert.Equal(["john@example.com", "b@example.com"], meta.ToEmails);
        Assert.Equal("jane@example.com", meta.FromEmail);
        Assert.Equal("Roe, Jane", meta.FromName);
        Assert.Contains("To: \"Doe, John\" <john@example.com>, b@example.com", Text(eml));
    }

    /// <summary>Port of upstream's address test, with what a reader is shown.</summary>
    [Fact]
    public void GroupsAreFlattenedInOrder()
    {
        const string eml = "From: s@example.com\r\n"
            + "To: solo@example.com, Team: Alice <alice@example.com>, Bob <bob@example.com>;, tail@example.com\r\n"
            + "Bcc: undisclosed-recipients:;, Secret: Dave <dave@example.com>;, bcc@example.com\r\n\r\nBody";
        var meta = Meta(eml);
        Assert.Equal(["solo@example.com", "alice@example.com", "bob@example.com", "tail@example.com"], meta.ToEmails);
        Assert.Equal(["dave@example.com", "bcc@example.com"], meta.BccEmails);
        Assert.Contains("To: solo@example.com, Team: Alice <alice@example.com>, Bob <bob@example.com>;, tail@example.com", Text(eml));
    }

    [Theory]
    [InlineData("\"unclosed <a@example.com>", "a@example.com")]
    [InlineData("a@example.com (unclosed", "a@example.com(unclosed")]
    [InlineData("<a@example.com", "a@example.com")]
    [InlineData(",,;;::<>()\"\"", null)]
    public void BrokenAddressListsAreRead(string header, string? address)
    {
        var parsed = Internal.Email.AddressHeader.Parse(header);
        if (address is null) return;
        Assert.Equal(address, parsed.Addresses().Single().Replace(" ", ""));
    }

    // ── header text ──

    [Fact]
    public void RawUtf8HeadersAreRead()
    {
        string text = Text("From: Jürgen <j@example.com>\nTo: Zoë <z@example.com>\nSubject: Grüße 日本\n\nBody.");
        Assert.Contains("Subject: Grüße 日本", text);
        Assert.Contains("From: Jürgen <j@example.com>", text);
        Assert.Contains("To: Zoë <z@example.com>", text);
    }

    /// <summary>Old mailers write the subject as they write the body.</summary>
    [Fact]
    public void RawHeadersInTheBodysCharsetAreRead()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var korean = Encoding.GetEncoding(949);
        string text = Text("From: a@example.com\nDate: Mon, 15 Jan 2024 15:15:15 +0000\nSubject: 안녕하세요\nContent-Type: text/plain; charset=\"ks_c_5601-1987\"\n\n본문입니다", korean);
        Assert.Contains("Subject: 안녕하세요", text);
        Assert.Contains("본문입니다", text);
        // The message is not UTF-8, which used to cost it its date.
        Assert.Contains("Date: Mon, 15 Jan 2024 15:15:15 +0000", text);
    }

    [Theory]
    [InlineData("=?UTF-8?B?5pel5pys6Kqe4w==?=\r\n =?UTF-8?B?ga7jg4bjgrnjg4jku7blkI3jgafjgZk=?=", "日本語のテスト件名です")]
    [InlineData("=?utf-8?Q?caf=C3?= =?UTF-8?Q?=A9_au_lait?=", "café au lait")]
    [InlineData("=?utf-8*en?Q?h=C3=A9?= there", "hé there")]
    [InlineData("=?iso-8859-1?Q?=E9?= =?utf-8?Q?=C3=A8?=", "éè")]
    [InlineData("=?utf-8?Q?a?= and =?utf-8?Q?b?=", "a and b")]
    [InlineData("=?utf-8?Q?a?= =?broken", "a =?broken")]
    public void EncodedWordsAreJoinedBeforeTheyAreDecoded(string subject, string expected) =>
        Assert.Contains($"Subject: {expected}\n", Text($"From: a@example.com\r\nSubject: {subject}\r\n\r\nBody."));

    // ── bodies ──

    [Theory]
    [InlineData("")]
    [InlineData("Content-Type: text/plain; charset=us-ascii\n")]
    [InlineData("Content-Type: text/plain\n")]
    public void ABodyWithoutATrueCharsetIsReadByItsBytes(string type)
    {
        Assert.Contains("déjà vu", Text($"From: a@example.com\n{type}\ndéjà vu", Encoding.Latin1));
        Assert.Contains("déjà vu", Text($"From: a@example.com\n{type}\ndéjà vu", Encoding.UTF8));
    }

    [Fact]
    public void AnHtmlBodyMayNameItsOwnCharset()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Assert.Contains("Привет", Text("From: a@example.com\nContent-Type: text/html\n\n<html><head><meta http-equiv=\"Content-Type\" content=\"text/html; charset=windows-1251\"></head><body>Привет</body></html>",
            Encoding.GetEncoding(1251)));
    }

    /// <summary>Port of upstream's recovery: stray characters are skipped, sentences are left alone.</summary>
    [Theory]
    [InlineData("SGVs*bG8g\r\nd29y!bGQ=\r\n-- footer", "Hello world")]
    [InlineData("SGVsbG8gd29ybGQ=", "Hello world")]
    [InlineData("This was never base64", "This was never base64")]
    public void DamagedBase64IsStillDecoded(string body, string expected) =>
        Assert.Contains(expected, Text($"From: a@example.com\r\nContent-Type: text/plain\r\nContent-Transfer-Encoding: base64\r\n\r\n{body}"));

    // ── file names ──

    [Theory]
    [InlineData("filename*=utf-8''r%C3%A9sum%C3%A9.pdf", "résumé.pdf")]
    [InlineData("filename*0*=utf-8''%E9%95%B7;\r\n filename*1*=%E3%81%84%E5%90;\r\n filename*2*=%8D.txt", "長い名.txt")]
    [InlineData("filename*0=\"long \"; filename*1=\"name.txt\"", "long name.txt")]
    [InlineData("filename=\"fallback.txt\"; filename*=iso-8859-1'de'%FCber.txt", "über.txt")]
    [InlineData("filename=\"a; \\\"b\\\".txt\"", "a; \"b\".txt")]
    [InlineData("filename=\"C:\\docs\\x.txt\"", "C:\\docs\\x.txt")]
    [InlineData("filename=Grüße.txt", "Grüße.txt")]
    [InlineData("filename*999999999999=x; filename=ok.txt", "ok.txt")]
    public void AttachmentNamesAreRead(string parameter, string expected) =>
        Assert.Equal(expected, Assert.Single(Meta(
            "From: a@example.com\r\nContent-Type: multipart/mixed; boundary=B\r\n\r\n--B\r\nContent-Type: text/plain\r\n\r\nHi.\r\n"
            + $"--B\r\nContent-Type: application/octet-stream\r\nContent-Disposition: attachment; {parameter}\r\n\r\nx\r\n--B--").Attachments));

    // ── which parts are the text ──

    private static string Mixed(string type, params (string Type, string Body)[] parts) =>
        $"From: a@example.com\nContent-Type: multipart/{type}; boundary=B\n\n"
        + string.Concat(parts.Select(p => $"--B\nContent-Type: {p.Type}\n\n{p.Body}\n")) + "--B--\n";

    [Fact]
    public void APlainPartBesideAnHtmlPartIsKept()
    {
        string text = Text(Mixed("mixed", ("text/html", "<p>The html.</p>"), ("text/plain", "A <note>\nin two lines."), ("text/html", "<p>Last.</p>")));
        int html = text.IndexOf("The html."), note = text.IndexOf("A <note>\nin two lines."), last = text.IndexOf("Last.");
        Assert.True(html >= 0 && note > html && last > note, text);
    }

    [Fact]
    public void AnAlternativeIsStillShownOnce()
    {
        string text = Text(Mixed("alternative", ("text/plain", "Plain version."), ("text/html", "<p>Html version.</p>")));
        Assert.Contains("Html version.", text);
        Assert.DoesNotContain("Plain version.", text);
    }

    /// <summary>A named text part beside an HTML body was neither shown nor listed.</summary>
    [Fact]
    public void ANamedInlineTextPartIsAnAttachment()
    {
        string text = Text(Mixed("mixed", ("text/html", "<p>See below.</p>"), ("text/plain; name=log.txt", "The log.")));
        Assert.Contains("log.txt", text);
        Assert.Contains("The log.", text);
    }

    [Fact]
    public void DeeplyNestedPartsDoNotOverflowTheStack()
    {
        var sb = new StringBuilder("From: a@example.com\r\n");
        for (int i = 0; i < 20_000; i++) sb.Append($"Content-Type: multipart/mixed; boundary=b{i}\r\n\r\n--b{i}\r\n");
        sb.Append("\r\nx");
        var thread = new Thread(() => Extract(Encoding.ASCII.GetBytes(sb.ToString())), 1 << 20);
        thread.Start();
        thread.Join();
    }

    // ── what a client does not show ──

    [Theory]
    [InlineData("<html><head><title>Tab name</title><style type=\"text/css\">p { color: red }</style></head><body><p>Hello.</p></body></html>")]
    [InlineData("<html><head><STYLE>p { color: red }</STYLE ></head><body><script>var x = 'red';</script><p>Hello.</p></body></html>")]
    [InlineData("<html><head><meta name=\"generator\" content=\"red\"></head><body><p>Hello.</p></body></html>")]
    public void StylesScriptsAndTheHeadAreNotText(string html)
    {
        string text = Text($"From: a@example.com\nContent-Type: text/html\n\n{html}");
        Assert.Contains("Hello.", text);
        Assert.DoesNotContain("red", text);
        Assert.DoesNotContain("Tab name", text);
    }

    [Fact]
    public void AnUnclosedTitleDoesNotSwallowTheBody() =>
        Assert.Contains("Hello.", Text("From: a@example.com\nContent-Type: text/html\n\n<html><head><title>Oops</head><body><p>Hello.</p><svg><title>Icon</title></svg></body></html>"));

    // ── MSG ──

    private static byte[] Msg(params (int Id, string Value)[] properties) => CfbBuilder.Build(
        [.. properties.Select(p => ($"__substg1.0_{p.Id:X4}001F", Encoding.Unicode.GetBytes(p.Value))),
         ("__properties_version1.0", new byte[32])]);

    private const string Directory = "/O=EXAMPLE/OU=EXCHANGE ADMINISTRATIVE GROUP/CN=RECIPIENTS/CN=JANE";

    [Theory]
    [InlineData(0x5D01, "jane@example.com")]
    [InlineData(0x5D02, "jane@example.com")]
    [InlineData(0x007D, "Received: by x\r\nFrom: Jane Roe\r\n <jane@example.com>\r\nTo: b@example.com\r\n")]
    public void AnExchangeSenderHasItsSmtpAddress(int id, string value)
    {
        string text = Extract(Msg((0x0037, "Hi"), (0x0C1A, "Jane Roe"), (0x0C1F, Directory), (0x1000, "Body."), (id, value)),
            "application/vnd.ms-outlook").Content;
        Assert.Contains("From: Jane Roe <jane@example.com>", text);
        Assert.DoesNotContain("ADMINISTRATIVE", text);
    }

    [Fact]
    public void AnExchangePathStaysWhenItIsAllThereIs() =>
        Assert.Contains(Directory, Extract(Msg((0x0037, "Hi"), (0x0C1F, Directory), (0x1000, "Body.")),
            "application/vnd.ms-outlook").Content);

    [Fact]
    public void AnUnclosedCommentDoesNotHideAClosedOne()
    {
        var parsed = Internal.Email.AddressHeader.Parse("(a a@b.c (note)");
        Assert.Contains("a@b.c", parsed.Display);
        Assert.DoesNotContain("note)", parsed.Display);
    }

    /// <summary>
    /// Each of these made the parser read the rest of the header again for every character. Four
    /// million of them took hours then and take well under a second now, so the wide limit is safe.
    /// </summary>
    [Theory]
    [InlineData("(", "")]
    [InlineData("<", "")]
    [InlineData("\\\"", "\"")]
    [InlineData(":", "a@b ")]
    public async Task AHeaderOfOpenersTakesLinearTime(string unit, string start)
    {
        string header = start + string.Concat(Enumerable.Repeat(unit, 4_000_000 / unit.Length));
        var parse = Task.Run(() => Internal.Email.AddressHeader.Parse(header));
        Assert.Same(parse, await Task.WhenAny(parse, Task.Delay(TimeSpan.FromSeconds(60))));
    }
}
