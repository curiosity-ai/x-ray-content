// Ported from crates/xberg/src/extraction/email.rs (EmailExtractionResult / EmailAttachment
// data model and the `mail_parser::Message` accessors used by parse_eml_content).
// Native MIME parser — System.Net.Mail is insufficient for this.
namespace XRay.Content.Internal.Email;

/// <summary>A single MIME part (leaf or multipart container) in the parsed tree.</summary>
internal sealed class MimePart
{
    /// <summary>Unfolded headers in order (name kept verbatim, value unfolded).</summary>
    public List<(string Name, string Value)> Headers { get; } = new();

    /// <summary>Lower-cased "type/subtype" (defaults to "text/plain" when absent).</summary>
    public string ContentType { get; set; } = "text/plain";
    public string ContentTypeMain => ContentType.Split('/')[0];
    public string ContentSubtype
    {
        get
        {
            int i = ContentType.IndexOf('/');
            return i >= 0 ? ContentType[(i + 1)..] : "";
        }
    }

    public string? Boundary { get; set; }
    public string? Charset { get; set; }
    public string? ContentTypeName { get; set; }
    public string? TransferEncoding { get; set; }
    public string? Disposition { get; set; }
    public string? DispositionFilename { get; set; }

    public bool IsMultipart => ContentType.StartsWith("multipart/", StringComparison.Ordinal) && Boundary is not null;

    /// <summary>Child parts (multipart only).</summary>
    public List<MimePart> Children { get; } = new();

    /// <summary>Raw body of a leaf, preserved as a Latin-1 string (each char == one byte).</summary>
    public string BodyLatin1 { get; set; } = "";

    /// <summary>
    /// The part sits inside a multipart whose boundary never closes it, so its body ran to the
    /// end of the message. The transfer decoder gives up on such a part and the raw bytes are
    /// kept instead, which is also what demotes the part out of the message body.
    /// </summary>
    public bool IsEncodingProblem { get; set; }

    public string? GetHeader(string name)
    {
        foreach (var (n, v) in Headers)
            if (string.Equals(n, name, StringComparison.OrdinalIgnoreCase))
                return v;
        return null;
    }

    /// <summary>The best attachment filename: Content-Disposition filename, then Content-Type name.</summary>
    public string? AttachmentName => DispositionFilename ?? ContentTypeName;

    /// <summary>
    /// Transfer-decoded bytes of this leaf part. Where the decode gave up, base64 is read as far as it goes and
    /// anything else stays raw.
    /// </summary>
    public byte[] DecodedBytes() =>
        !IsEncodingProblem ? ContentTransferDecoder.Decode(TransferEncoding, BodyLatin1)
        : string.Equals(TransferEncoding?.Trim(), "base64", StringComparison.OrdinalIgnoreCase) ? ContentTransferDecoder.RecoverBase64(BodyLatin1)
        : ContentTransferDecoder.Latin1Bytes(BodyLatin1);

    /// <summary>Transfer- + charset-decoded text of this leaf part.</summary>
    public string DecodedText()
    {
        byte[] bytes = DecodedBytes();
        string? charset = Charset;
        // An HTML part that goes undeclared may still name its charset in a <meta> tag.
        if (charset is null && ContentType == "text/html")
        {
            string head = System.Text.Encoding.Latin1.GetString(bytes, 0, Math.Min(bytes.Length, 1024));
            var m = MetaCharset.Match(head);
            if (m.Success) charset = m.Groups[1].Value;
        }
        return CharsetDecoder.Decode(charset, bytes);
    }

    private static readonly System.Text.RegularExpressions.Regex MetaCharset = new(
        "<meta\\b[^>]*?charset\\s*=\\s*[\"']?([A-Za-z0-9_-]+)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
}

/// <summary>Attachment metadata + data. Mirrors Rust `EmailAttachment`.</summary>
internal sealed class EmailAttachment
{
    public string? Name { get; set; }
    public string? Filename { get; set; }
    public string? MimeType { get; set; }
    public int? Size { get; set; }
    public bool IsImage { get; set; }
    public byte[]? Data { get; set; }
}

/// <summary>Result of parsing an .eml message. Mirrors Rust `EmailExtractionResult`.</summary>
internal sealed class EmailExtractionResult
{
    public string? Subject { get; set; }
    public string? FromEmail { get; set; }
    public List<string> ToEmails { get; set; } = new();
    public List<string> CcEmails { get; set; } = new();
    public List<string> BccEmails { get; set; } = new();
    /// <summary>
    /// The recipient headers as text, names and groups included, by lower-case header name. The
    /// lists above hold addresses only, as upstream's do.
    /// </summary>
    public Dictionary<string, string> AddressLines { get; } = new(StringComparer.Ordinal);

    public string? Date { get; set; }
    public string? MessageId { get; set; }
    public string? PlainText { get; set; }
    public string? HtmlContent { get; set; }
    public string Content { get; set; } = "";
    public List<EmailAttachment> Attachments { get; set; } = new();

    /// <summary>
    /// Messages attached as Message objects rather than as bytes, fully parsed, flattened across
    /// every nesting depth. An `.msg` may carry another `.msg` inside it, and such an attachment
    /// has no binary stream to extract — only a storage to descend into.
    /// </summary>
    public List<EmailExtractionResult> NestedEmbeddedMessages { get; set; } = new();

    /// <summary>Ordered raw string metadata (matches the Rust HashMap contents; order irrelevant).</summary>
    public Dictionary<string, string> Metadata { get; set; } = new(StringComparer.Ordinal);
}
