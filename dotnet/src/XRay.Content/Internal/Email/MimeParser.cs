// Ported from crates/xberg/src/extraction/email.rs — `parse_eml_content`,
// `extract_raw_headers`, `extract_raw_date_header`, `build_metadata`, `parse_content_type`,
// `maybe_transcode_utf16`, and the `mail_parser` body/attachment classification.
// Native MIME parser (System.Net.Mail cannot parse raw MIME faithfully).
using System.Text;
using System.Text.RegularExpressions;
using XRay.Content.Core;

namespace XRay.Content.Internal.Email;

/// <summary>Parses raw .eml bytes into an <see cref="EmailExtractionResult"/>.</summary>
internal static class MimeParser
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

    /// <summary>Port of Rust `parse_eml_content`.</summary>
    internal static EmailExtractionResult ParseEmlContent(byte[] rawData)
    {
        byte[] data = MaybeTranscodeUtf16(rawData) ?? rawData;

        string latin1 = Encoding.Latin1.GetString(data);
        MimePart root = ParsePart(latin1, unterminated: false, depth: 0);
        DecodeRawHeaders(root);

        string? subject = DecodeHeaderOpt(root.GetHeader("Subject"));

        var from = AddressHeader.Parse(root.GetHeader("From"));
        string? fromEmail = null, fromName = null;
        if (from.Mailboxes.Count > 0)
        {
            fromEmail = from.Mailboxes[0].Address ?? from.Mailboxes[0].Name;
            fromName = from.Mailboxes[0].Address is null ? null : from.Mailboxes[0].Name;
        }

        var to = AddressHeader.Parse(root.GetHeader("To"));
        var cc = AddressHeader.Parse(root.GetHeader("Cc"));
        var bcc = AddressHeader.Parse(root.GetHeader("Bcc"));
        var toEmails = to.Addresses();
        var ccEmails = cc.Addresses();
        var bccEmails = bcc.Addresses();

        // Date: raw header text preferred (preserves original format).
        string? date = ExtractRawDateHeader(data);

        string? messageId = root.GetHeader("Message-ID") is { } mid
            ? EmptyToNull(HeaderDecoder.StripAngleBrackets(mid))
            : null;

        var replyToHeader = AddressHeader.Parse(root.GetHeader("Reply-To"));
        var replyTo = replyToHeader.Addresses();
        var inReplyTo = TextList(root.GetHeader("In-Reply-To"));
        var references = TextList(root.GetHeader("References"));

        var rawHeaders = ExtractRawHeaders(data);

        // Classify parts.
        List<MimePart>? textBody = new(), htmlBody = new();
        var attachmentParts = new List<MimePart>();
        if (root.IsMultipart) CollectChildren(root, false, ref textBody, ref htmlBody, attachmentParts);
        else CollectLeaf(root, null, 0, false, ref textBody, ref htmlBody, attachmentParts);

        // With no text/plain part there is no plain body, unless the message itself says it is HTML.
        bool shouldTreatAsHtml = string.Equals(root.ContentSubtype, "html", StringComparison.OrdinalIgnoreCase);
        string? plainText = null;
        if (textBody!.Exists(p => p.ContentType == "text/plain"))
            plainText = string.Join("\n\n", textBody.Where(p => p.ContentType == "text/plain").Select(p => p.DecodedText()));
        else if (shouldTreatAsHtml && textBody.Count > 0)
            plainText = string.Join("\n\n", textBody.Select(p => p.DecodedText()));

        // The HTML body is the parts a client shows, and where a text part stands between HTML
        // ones it is one of them.
        string? htmlContent = null;
        if (htmlBody!.Exists(p => p.ContentType == "text/html"))
            htmlContent = string.Join("\n\n", htmlBody.Select(p =>
                p.ContentType == "text/html" ? p.DecodedText() : TextToHtml(p.DecodedText())));
        else if (shouldTreatAsHtml)
            htmlContent = plainText;

        string content;
        if (htmlContent is not null) content = CleanHtmlContent(htmlContent);
        else if (plainText is not null) content = plainText;
        else content = "";

        var attachments = new List<EmailAttachment>();
        foreach (var part in attachmentParts)
        {
            string? filename = part.AttachmentName;
            string mimeType = ParseContentType($"{part.ContentTypeMain}/{NonEmptyOr(part.ContentSubtype, "octet-stream")}");
            byte[] bytes = part.DecodedBytes();
            attachments.Add(new EmailAttachment
            {
                Name = filename,
                Filename = filename,
                MimeType = mimeType,
                Size = bytes.Length,
                IsImage = mimeType.StartsWith("image/", StringComparison.Ordinal),
                Data = bytes,
            });
        }

        var metadata = BuildMetadata(subject, fromEmail, fromName, toEmails, ccEmails, bccEmails, date, messageId, attachments);

        if (replyTo.Count > 0) metadata["reply_to"] = string.Join(", ", replyTo);
        if (inReplyTo.Count > 0) metadata["in_reply_to"] = string.Join(", ", inReplyTo);
        if (references.Count > 0) metadata["references"] = string.Join(", ", references);

        foreach (var (k, v) in rawHeaders) metadata[k] = v;

        if (attachments.Count > 0)
        {
            var details = attachments.Select(att =>
            {
                string name = att.Filename ?? att.Name ?? "unnamed";
                string mime = att.MimeType ?? "application/octet-stream";
                int size = att.Size ?? 0;
                return $"{name}|{mime}|{size}";
            });
            metadata["attachment_details"] = string.Join("; ", details);
        }

        var result = new EmailExtractionResult
        {
            Subject = subject,
            FromEmail = fromEmail,
            ToEmails = toEmails,
            CcEmails = ccEmails,
            BccEmails = bccEmails,
            Date = date,
            MessageId = messageId,
            PlainText = plainText,
            HtmlContent = htmlContent,
            Content = content,
            Attachments = attachments,
            Metadata = metadata,
        };
        foreach (var (key, header) in new[] { ("to", to), ("cc", cc), ("bcc", bcc), ("reply_to", replyToHeader) })
            if (header.Display.Length > 0) result.AddressLines[key] = header.Display;
        return result;
    }

    // -----------------------------------------------------------------------
    // Part tree parsing
    // -----------------------------------------------------------------------

    /// <summary>
    /// Sort the parts of a multipart into the bodies a client shows and the attachments, by the
    /// algorithm of RFC 8621 §4.1.4, which is what upstream's parser uses: alternatives give their
    /// text to one body and their HTML to the other, and an inline part outside them is part of both.
    /// A list is null while the walk is inside an alternative that has already chosen the other.
    /// </summary>
    private static void CollectChildren(
        MimePart multipart, bool inAlternative, ref List<MimePart>? text, ref List<MimePart>? html, List<MimePart> attach)
    {
        bool alternative = multipart.ContentType == "multipart/alternative";
        int textLength = text?.Count ?? -1;
        int htmlLength = html?.Count ?? -1;
        for (int i = 0; i < multipart.Children.Count; i++)
        {
            var child = multipart.Children[i];
            if (child.IsMultipart)
            {
                List<MimePart>? innerText = text, innerHtml = html;
                CollectChildren(child, inAlternative || alternative, ref innerText, ref innerHtml, attach);
            }
            else CollectLeaf(child, multipart, i, inAlternative, ref text, ref html, attach);
        }

        // Only one kind was offered, so it stands in for the other.
        if (alternative && text is not null && html is not null)
        {
            int newText = text.Count - textLength, newHtml = html.Count - htmlLength;
            if (newText == 0 && newHtml > 0) text.AddRange(html.GetRange(htmlLength, newHtml));
            else if (newHtml == 0 && newText > 0) html.AddRange(text.GetRange(textLength, newText));
        }
    }

    private static void CollectLeaf(MimePart p, MimePart? parent, int index, bool inAlternative,
        ref List<MimePart>? text, ref List<MimePart>? html, List<MimePart> attach)
    {
        bool parentIsAlternative = parent?.ContentType == "multipart/alternative";

        // A part the boundary never closed is re-read raw and demoted: its media type becomes
        // "text, other" unless it was text/plain, and it stops counting as inline content. Only
        // a text/plain still holding its slot in a multipart/alternative stays in the body; every
        // other shape falls through to the attachment list.
        if (p.IsEncodingProblem)
        {
            if (p.ContentType == "text/plain" && parentIsAlternative && text is not null) text.Add(p);
            else attach.Add(p);
            return;
        }

        bool isText = p.ContentType == "text/plain";
        bool isHtml = p.ContentType == "text/html";
        // A text part with a name, after the first, is a file the sender's client showed inline.
        bool inline = (isText || isHtml)
            && !string.Equals(p.Disposition?.Trim(), "attachment", StringComparison.OrdinalIgnoreCase)
            && (index == 0 || (parent!.ContentType != "multipart/related" && p.AttachmentName is null));
        if (!inline) { attach.Add(p); return; }

        if (parentIsAlternative)
        {
            if (isText) text?.Add(p);
            else html?.Add(p);
            return;
        }
        if (inAlternative)
        {
            if (isText) html = null;
            else text = null;
        }
        text?.Add(p);
        html?.Add(p);
    }

    /// <summary>Port of mail_parser's <c>text_to_html</c>: a plain part shown among HTML ones.</summary>
    private static string TextToHtml(string text)
    {
        var sb = new StringBuilder(text.Length + 16);
        foreach (string paragraph in TextTransform.NormalizeLineEndings(text).Split("\n\n"))
        {
            string body = paragraph.Trim('\n');
            if (body.Trim().Length == 0) continue;
            sb.Append("<p>").Append(System.Net.WebUtility.HtmlEncode(body).Replace("\n", "<br>")).Append("</p>");
        }
        return sb.ToString();
    }

    /// <summary>
    /// Decode the header values that hold raw 8-bit text. Port of Rust <c>headers_in_message_charset</c>: UTF-8
    /// (RFC 6532) when the bytes are, otherwise the charset the message's parts declare, bodies
    /// first, for the mailers that write a subject as they write the body.
    /// </summary>
    private static void DecodeRawHeaders(MimePart root)
    {
        if (!root.Headers.Exists(h => h.Value.AsSpan().ContainsAnyInRange('\u0080', '\u00FF'))) return;

        Encoding? declared = null;
        var pending = new Stack<MimePart>();
        pending.Push(root);
        while (pending.Count > 0 && declared is null)
        {
            var part = pending.Pop();
            if (part.Charset is { } label && !CharsetDecoder.IsAsciiLabel(label)
                && CharsetDecoder.ResolveEncoding(label) is { CodePage: not (65001 or 1200 or 1201 or 1252) } encoding)
                declared = encoding;
            for (int i = part.Children.Count - 1; i >= 0; i--) pending.Push(part.Children[i]);
        }

        for (int i = 0; i < root.Headers.Count; i++)
        {
            var (name, value) = root.Headers[i];
            if (value.AsSpan().ContainsAnyInRange('\u0080', '\u00FF'))
                root.Headers[i] = (name, CharsetDecoder.DecodeUndeclared(Encoding.Latin1.GetBytes(value), declared));
        }
    }

    /// <summary>How deeply multiparts may nest; what is deeper is read as one undivided part.</summary>
    private const int MaxPartDepth = 64;

    private static MimePart ParsePart(string latin1, bool unterminated, int depth)
    {
        var part = new MimePart();

        int sepIdx = latin1.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        int sepLen = 4;
        if (sepIdx < 0)
        {
            sepIdx = latin1.IndexOf("\n\n", StringComparison.Ordinal);
            sepLen = 2;
        }

        string headerStr;
        string bodyStr;
        if (sepIdx < 0) { headerStr = latin1; bodyStr = ""; }
        else { headerStr = latin1.Substring(0, sepIdx); bodyStr = latin1.Substring(sepIdx + sepLen); }

        ParseHeaders(headerStr, part);

        // Content-Type.
        if (part.GetHeader("Content-Type") is { } ctRaw)
        {
            var (value, ps) = HeaderDecoder.ParseParameterized(ctRaw);
            if (value.Length > 0) part.ContentType = value;
            if (ps.TryGetValue("boundary", out var b) && b.Length > 0)
            {
                if (depth < MaxPartDepth) part.Boundary = b;
                else
                    LimitWarnings.Note("max_part_depth", "email",
                        $"Message parts nested more than {MaxPartDepth} levels deep were not taken apart, so their text may be missing.");
            }
            if (ps.TryGetValue("charset", out var cs)) part.Charset = cs;
            if (ps.TryGetValue("name", out var nm)) part.ContentTypeName = ParameterText(nm, part.Charset);
        }

        part.TransferEncoding = part.GetHeader("Content-Transfer-Encoding")?.Trim();

        if (part.GetHeader("Content-Disposition") is { } cdRaw)
        {
            var (disp, ps) = HeaderDecoder.ParseParameterized(cdRaw);
            part.Disposition = disp;
            if (ps.TryGetValue("filename", out var fn)) part.DispositionFilename = ParameterText(fn, part.Charset);
        }

        if (part.IsMultipart)
        {
            foreach (var (segment, terminated) in SplitBoundary(bodyStr, part.Boundary!))
                part.Children.Add(ParsePart(segment, unterminated: !terminated, depth + 1));
        }
        else
        {
            part.BodyLatin1 = bodyStr;
            part.IsEncodingProblem = unterminated;
        }

        return part;
    }

    /// <summary>
    /// A file name parameter as text. An RFC 2231 value is decoded already, and has characters a
    /// Latin-1 reading of the header cannot; the others may hold encoded words or raw 8-bit text.
    /// </summary>
    private static string ParameterText(string value, string? charset)
    {
        if (value.AsSpan().ContainsAnyInRange('\u0080', '\u00FF') && !value.AsSpan().ContainsAnyExceptInRange('\0', '\u00FF'))
        {
            Encoding? declared = charset is null || CharsetDecoder.IsAsciiLabel(charset) ? null : CharsetDecoder.ResolveEncoding(charset);
            value = CharsetDecoder.DecodeUndeclared(Encoding.Latin1.GetBytes(value), declared);
        }
        return HeaderDecoder.DecodeEncodedWords(value);
    }

    private static void ParseHeaders(string headerStr, MimePart part)
    {
        string? curName = null;
        var curVal = new StringBuilder();

        void Flush()
        {
            if (curName is not null)
                part.Headers.Add((curName, curVal.ToString()));
            curName = null;
            curVal.Clear();
        }

        foreach (string rawLine in headerStr.Split('\n'))
        {
            string line = rawLine.EndsWith('\r') ? rawLine[..^1] : rawLine;
            if (line.Length == 0) continue;

            if (line[0] == ' ' || line[0] == '\t')
            {
                // Folded continuation.
                if (curName is not null)
                {
                    curVal.Append(' ');
                    curVal.Append(line.Trim());
                }
                continue;
            }

            int colon = line.IndexOf(':');
            if (colon < 0)
                continue; // not a header line
            Flush();
            curName = line.Substring(0, colon).Trim();
            curVal.Append(line.Substring(colon + 1).TrimStart());
        }
        Flush();
    }

    /// <summary>
    /// Split a multipart body on its boundary, dropping preamble and epilogue. Each segment says
    /// whether a boundary actually closed it; the last one does not when the message is cut off,
    /// and it then keeps every byte to the end, trailing newline included.
    /// </summary>
    private static List<(string Segment, bool Terminated)> SplitBoundary(string body, string boundary)
    {
        string marker = "--" + boundary;
        var markerPositions = new List<int>();
        int searchFrom = 0;
        while (true)
        {
            int idx = body.IndexOf(marker, searchFrom, StringComparison.Ordinal);
            if (idx < 0) break;
            if (idx == 0 || body[idx - 1] == '\n')
                markerPositions.Add(idx);
            searchFrom = idx + marker.Length;
        }

        var segments = new List<(string Segment, bool Terminated)>();
        for (int k = 0; k < markerPositions.Count; k++)
        {
            Cancel.ThrowIfRequested();
            int start = markerPositions[k];
            int afterMarker = start + marker.Length;
            // Close delimiter "--boundary--".
            if (afterMarker + 1 < body.Length && body[afterMarker] == '-' && body[afterMarker + 1] == '-')
                break;

            int nl = body.IndexOf('\n', afterMarker);
            if (nl < 0) break; // no content follows the marker line
            int contentStart = nl + 1;

            bool terminated = k + 1 < markerPositions.Count;
            int contentEnd = terminated ? markerPositions[k + 1] : body.Length;
            int end = contentEnd;
            if (terminated)
            {
                // Strip one trailing newline (and optional CR) that belongs to the next delimiter.
                if (end > contentStart && body[end - 1] == '\n')
                {
                    end--;
                    if (end > contentStart && body[end - 1] == '\r') end--;
                }
            }
            if (end < contentStart) end = contentStart;
            segments.Add((body.Substring(contentStart, end - contentStart), terminated));
        }
        return segments;
    }

    // -----------------------------------------------------------------------
    // Address / list helpers
    // -----------------------------------------------------------------------

    private static List<string> TextList(string? headerValue)
    {
        if (headerValue is null) return new();
        // In-Reply-To / References are whitespace-separated message-ids.
        var list = new List<string>();
        foreach (var tok in headerValue.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            string id = HeaderDecoder.StripAngleBrackets(tok);
            if (id.Length > 0) list.Add(id);
        }
        return list;
    }

    private static string? DecodeHeaderOpt(string? value) =>
        value is null ? null : HeaderDecoder.DecodeEncodedWords(value);

    // -----------------------------------------------------------------------
    // Raw header scans (byte-level, independent of MIME tree) — Rust ports
    // -----------------------------------------------------------------------

    private static readonly (string Prefix, string Key)[] RawHeaderTargets =
    {
        ("content-type:", "content_type"),
        ("mime-version:", "mime_version"),
        ("x-mailer:", "x_mailer"),
        ("user-agent:", "user_agent"),
        ("list-id:", "list_id"),
        ("list-unsubscribe:", "list_unsubscribe"),
    };

    internal static Dictionary<string, string> ExtractRawHeaders(byte[] data)
    {
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        string section = HeaderSection(data, 16384);

        string? curKey = null;
        var curVal = new StringBuilder();

        foreach (string line in Lines(section))
        {
            if (line.StartsWith(' ') || line.StartsWith('\t'))
            {
                if (curKey is not null)
                {
                    curVal.Append(' ');
                    curVal.Append(line.Trim());
                }
                continue;
            }

            if (curKey is not null)
            {
                if (curVal.Length > 0) headers[curKey] = curVal.ToString();
                curKey = null;
                curVal.Clear();
            }

            string lower = line.ToLowerInvariant();
            foreach (var (prefix, key) in RawHeaderTargets)
            {
                if (lower.StartsWith(prefix, StringComparison.Ordinal))
                {
                    curKey = key;
                    curVal.Clear();
                    curVal.Append(line.Substring(prefix.Length).Trim());
                    break;
                }
            }
        }

        if (curKey is not null && curVal.Length > 0)
            headers[curKey] = curVal.ToString();

        return headers;
    }

    internal static string? ExtractRawDateHeader(byte[] data)
    {
        string headers = HeaderSection(data, 8192);

        string? dateValue = null;
        foreach (string line in Lines(headers))
        {
            string? val = StripPrefix(line, "Date:");
            if (val is not null)
            {
                dateValue = val.Trim();
            }
            else if (dateValue is not null && (line.StartsWith(' ') || line.StartsWith('\t')))
            {
                dateValue = dateValue + " " + line.Trim();
            }
            else if (dateValue is not null)
            {
                break;
            }
        }

        return EmptyToNull(dateValue);
    }

    /// <summary>
    /// The header lines as text. Only they are decoded: a body in another charset must not cost the
    /// message its date, which reading the whole message as UTF-8 did.
    /// </summary>
    private static string HeaderSection(byte[] data, int cap)
    {
        int end = data.AsSpan().IndexOf("\r\n\r\n"u8);
        if (end < 0) end = data.AsSpan().IndexOf("\n\n"u8);
        if (end < 0) end = Math.Min(data.Length, cap);
        return CharsetDecoder.DecodeUndeclared(data[..end]);
    }

    /// <summary>The unfolded value of a header in a block of raw header text, or null.</summary>
    internal static string? HeaderValue(string headers, string name)
    {
        var part = new MimePart();
        ParseHeaders(headers, part);
        return part.GetHeader(name);
    }

    // Mirrors Rust `str::lines()`: split on '\n', strip a trailing '\r'.
    private static IEnumerable<string> Lines(string s)
    {
        foreach (string raw in s.Split('\n'))
            yield return raw.EndsWith('\r') ? raw[..^1] : raw;
    }

    private static string? StripPrefix(string s, string prefix) =>
        s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? s.Substring(prefix.Length) : null;

    // -----------------------------------------------------------------------
    // build_metadata / parse_content_type / clean_html_content ports
    // -----------------------------------------------------------------------

    private static Dictionary<string, string> BuildMetadata(
        string? subject, string? fromEmail, string? fromName, List<string> to, List<string> cc, List<string> bcc,
        string? date, string? messageId, List<EmailAttachment> attachments)
    {
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        if (subject is not null) metadata["subject"] = subject;
        if (fromEmail is not null) metadata["email_from"] = fromEmail;
        if (fromName is not null) metadata["from_name"] = fromName;
        if (to.Count > 0) metadata["email_to"] = string.Join(", ", to);
        if (cc.Count > 0) metadata["email_cc"] = string.Join(", ", cc);
        if (bcc.Count > 0) metadata["email_bcc"] = string.Join(", ", bcc);
        if (date is not null) metadata["date"] = date;
        if (messageId is not null) metadata["message_id"] = messageId;

        if (attachments.Count > 0)
        {
            var names = attachments
                .Select(a => a.Name ?? a.Filename)
                .Where(n => n is not null)
                .Select(n => n!)
                .ToList();
            if (names.Count > 0) metadata["attachments"] = string.Join(", ", names);
        }
        return metadata;
    }

    internal static string ParseContentType(string contentType)
    {
        string trimmed = contentType.Trim();
        if (trimmed.Length == 0) return "application/octet-stream";
        string first = trimmed.Split(';')[0].Trim();
        if (first.Length == 0) return "application/octet-stream";
        return first.ToLowerInvariant();
    }

    private static readonly Regex ScriptRe = new("<script[^>]*>.*?</script>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex StyleRe = new("<style[^>]*>.*?</style>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex BlockTagRe = new(@"</?(?:address|article|aside|blockquote|br|dd|div|dl|dt|figcaption|figure|footer|h[1-6]|header|hr|li|main|nav|ol|p|pre|section|table|tbody|td|tfoot|th|thead|title|tr|ul)\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TagRe = new("<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex WsRe = new(@"\s+", RegexOptions.Compiled);

    /// <summary>
    /// Regex-based HTML stripping (the `html` feature's html-to-markdown path is not ported;
    /// this matches the Rust fallback). Only feeds the internal `content` field, which
    /// build_internal_document ignores whenever html_content is present.
    /// </summary>
    internal static string CleanHtmlContent(string html)
    {
        if (html.Length == 0) return "";
        string cleaned = ScriptRe.Replace(html, "");
        cleaned = StyleRe.Replace(cleaned, "");
        // A block's edge separates words even where the markup has no blank there.
        cleaned = BlockTagRe.Replace(cleaned, " ");
        cleaned = TagRe.Replace(cleaned, "");
        cleaned = System.Net.WebUtility.HtmlDecode(cleaned);
        cleaned = WsRe.Replace(cleaned, " ");
        return cleaned.Trim();
    }

    // -----------------------------------------------------------------------
    // UTF-16 transcode (BOM only; the no-BOM chardet heuristic is deferred)
    // -----------------------------------------------------------------------

    /// <summary>
    /// Port of Rust `maybe_transcode_utf16`. `mail_parser` (and this parser) expect
    /// ASCII/UTF-8 input, so UTF-16 EML files are transcoded to UTF-8 first.
    ///
    /// Detection: (1) an explicit BOM (FF FE = LE, FE FF = BE), or (2) no BOM but an
    /// alternating-null-byte pattern in the first 8 bytes — the common shape of a UTF-16
    /// file that starts with ASCII headers. Rust confirms case (2) with chardetng (accepting
    /// only a UTF-8/windows-1252 guess); lacking chardetng, we instead require the payload to
    /// decode as valid UTF-16 (throwing decoder), which rejects legacy single-byte content.
    /// </summary>
    private static byte[]? MaybeTranscodeUtf16(byte[] data)
    {
        if (data.Length < 4) return null;

        bool isLe;
        int skip;

        if (data[0] == 0xFF && data[1] == 0xFE) { isLe = true; skip = 2; }
        else if (data[0] == 0xFE && data[1] == 0xFF) { isLe = false; skip = 2; }
        else if (data.Length >= 16)
        {
            // No BOM: look for alternating null bytes across the first 8 bytes.
            bool isLeHeuristic = data[1] == 0x00 && data[3] == 0x00 && data[5] == 0x00 && data[7] == 0x00;
            bool isBeHeuristic = data[0] == 0x00 && data[2] == 0x00 && data[4] == 0x00 && data[6] == 0x00;
            if (isLeHeuristic || isBeHeuristic) { isLe = isLeHeuristic; skip = 0; }
            else return null;
        }
        else return null;

        int len = (data.Length - skip) & ~1;
        var decoder = isLe
            ? new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true)
            : new UnicodeEncoding(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true);
        try
        {
            string s = decoder.GetString(data, skip, len);
            return Utf8NoBom.GetBytes(s);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private static string NonEmptyOr(string s, string fallback) => s.Length > 0 ? s : fallback;
    private static string? EmptyToNull(string? s) => string.IsNullOrEmpty(s) ? null : s;
}
