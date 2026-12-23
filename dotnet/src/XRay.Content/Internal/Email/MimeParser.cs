// Ported from crates/xberg/src/extraction/email.rs — `parse_eml_content`,
// `extract_raw_headers`, `extract_raw_date_header`, `build_metadata`, `parse_content_type`,
// `maybe_transcode_utf16`, and the `mail_parser` body/attachment classification.
// Native MIME parser (System.Net.Mail cannot parse raw MIME faithfully).
using System.Text;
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
        string headerText = ReadHeadersInMessageCharset(root, data);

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
        string? date = ExtractRawDateHeader(headerText);

        string? messageId = root.GetHeader("Message-ID") is { } mid
            ? EmptyToNull(HeaderDecoder.StripAngleBrackets(mid))
            : null;

        var replyToHeader = AddressHeader.Parse(root.GetHeader("Reply-To"));
        var replyTo = replyToHeader.Addresses();
        var inReplyTo = TextList(root.GetHeader("In-Reply-To"));
        var references = TextList(root.GetHeader("References"));

        var rawHeaders = ExtractRawHeaders(headerText);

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
            Cancel.ThrowIfRequested();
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
            Cancel.ThrowIfRequested();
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

    /// <summary>How deeply multiparts may nest; what is deeper is read as one undivided part.</summary>
    private const int MaxPartDepth = 64;

    internal static MimePart ParsePart(string latin1, bool unterminated, int depth)
    {
        Cancel.ThrowIfRequested();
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
        }

        part.TransferEncoding = part.GetHeader("Content-Transfer-Encoding")?.Trim();

        if (part.GetHeader("Content-Disposition") is { } cdRaw)
        {
            part.Disposition = HeaderDecoder.ParseParameterized(cdRaw).Value;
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
    /// Read the headers of the message and the attachment names of its parts from the bytes they were
    /// written as, and answer the message's header section. RFC 2047 asks for encoded-words, but legacy
    /// clients write raw bytes in the charset of the body: a line that is UTF-8 is read as it, any other
    /// in the charset the message declares. Port of <c>headers_in_message_charset</c>.
    /// </summary>
    private static string ReadHeadersInMessageCharset(MimePart root, byte[] data)
    {
        var parts = new List<MimePart>();
        void Flatten(MimePart part)
        {
            parts.Add(part);
            foreach (var child in part.Children) Flatten(child);
        }
        Flatten(root);

        int end = HeaderSectionEnd(data);
        string section = Encoding.Latin1.GetString(data, 0, end);
        var legacy = new List<byte[]>();
        void Note(string latin1)
        {
            byte[] bytes = Encoding.Latin1.GetBytes(latin1);
            if (!System.Text.Unicode.Utf8.IsValid(bytes)) legacy.Add(bytes);
        }
        foreach (string line in section.Split('\n')) Note(line);
        foreach (var part in parts.Skip(1))
            foreach (var (_, value) in part.Headers) Note(value);
        var charset = legacy.Count == 0 ? null : HeaderCharset(root, parts, legacy);

        string Read(string latin1)
        {
            byte[] bytes = Encoding.Latin1.GetBytes(latin1);
            return System.Text.Unicode.Utf8.IsValid(bytes)
                ? Encoding.UTF8.GetString(bytes)
                : SourceText.DecodeWith(charset!, bytes).Text;
        }

        string text = string.Join('\n', section.Split('\n').Select(Read));
        root.Headers.Clear();
        ParseHeaders(text, root);
        foreach (var part in parts)
        {
            Cancel.ThrowIfRequested();
            if (part != root)
                for (int i = 0; i < part.Headers.Count; i++)
                    part.Headers[i] = (part.Headers[i].Name, Read(part.Headers[i].Value));
            if (part.GetHeader("Content-Type") is { } type
                && HeaderDecoder.ParseParameterized(type).Params.TryGetValue("name", out var name))
                part.ContentTypeName = HeaderDecoder.DecodeEncodedWords(name);
            if (part.GetHeader("Content-Disposition") is { } disposition
                && HeaderDecoder.ParseParameterized(disposition).Params.TryGetValue("filename", out var filename))
                part.DispositionFilename = HeaderDecoder.DecodeEncodedWords(filename);
        }
        return text;
    }

    /// <summary>
    /// The charset for raw 8-bit header lines: of those the parts declare, body parts first, the first
    /// that decodes every line without loss, windows-1252 (which decodes any byte) last. A message that
    /// declares none is read in the encoding its bytes look like.
    /// </summary>
    private static Encoding HeaderCharset(MimePart root, List<MimePart> parts, List<byte[]> legacy)
    {
        List<MimePart>? text = new(), html = new();
        if (root.IsMultipart) CollectChildren(root, false, ref text, ref html, new List<MimePart>());
        var declared = text!.Concat(html!).Concat(parts)
            .Select(part => part.Charset is { } label ? SourceText.EncodingForLabel(label) : null)
            .OfType<Encoding>().Distinct().ToList();
        if (declared.Count == 0) return SourceText.DetectEncoding(legacy.SelectMany(line => line).ToArray());
        return declared.OrderBy(encoding => encoding.CodePage == 1252 ? 1 : 0)
            .FirstOrDefault(encoding => legacy.All(line => !SourceText.DecodeWith(encoding, line).Lossy)) ?? declared[0];
    }

    /// <summary>The length of the header lines up to the first empty one (CRLF or LF).</summary>
    private static int HeaderSectionEnd(byte[] data)
    {
        int start = 0;
        while (start < data.Length)
        {
            int newline = Array.IndexOf(data, (byte)'\n', start);
            if (newline < 0) return data.Length;
            if (newline == start || (newline == start + 1 && data[start] == '\r')) return start;
            start = newline + 1;
        }
        return data.Length;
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

    internal static string? DecodeHeaderOpt(string? value) =>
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

    private static Dictionary<string, string> ExtractRawHeaders(string section)
    {
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);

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

    private static string? ExtractRawDateHeader(string headers)
    {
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

    /// <summary>
    /// The words of an HTML body, read without parsing it: scripts and styles go, and a tag separates the
    /// words on its two sides. Character references are decoded. One forward pass.
    /// </summary>
    internal static string CleanHtmlContent(string html)
    {
        html = WithoutElements(WithoutElements(html, "script"), "style");
        var text = new StringBuilder(html.Length);
        int at = 0;
        while (at < html.Length)
        {
            int open = html.IndexOf('<', at);
            int close = open < 0 ? -1 : html.IndexOf('>', open);
            if (close < 0) break;
            text.Append(html, at, open - at).Append(close == open + 1 ? "<>" : " ");
            at = close + 1;
        }
        text.Append(html, at, html.Length - at);
        return string.Join(' ', System.Net.WebUtility.HtmlDecode(text.ToString()).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static string WithoutElements(string html, string tag)
    {
        var kept = new StringBuilder(html.Length);
        int copied = 0;
        foreach (var (start, _, end) in Html.HtmlMath.Elements(html, tag))
        {
            kept.Append(html, copied, start - copied);
            copied = end;
        }
        return copied == 0 ? html : kept.Append(html, copied, html.Length - copied).ToString();
    }

    /// <summary>
    /// The HTML body to read as a page, or null when the message has none or it holds more tags than
    /// <see cref="Core.SecurityLimits.MaxHtmlElements"/>, whose <see cref="EmailExtractionResult.Content"/> is
    /// read instead (<c>extraction/email/mod.rs::clean_html_content_within</c>).
    /// </summary>
    internal static string? HtmlBodyWithin(EmailExtractionResult message, Core.SecurityLimits? limits, List<Types.ProcessingWarning> warnings)
    {
        if (message.HtmlContent is not { } html || Html.HtmlElementCap.Allows(html, limits)) return message.HtmlContent;
        long max = (limits ?? new Core.SecurityLimits()).MaxHtmlElements;
        warnings.Add(new Types.ProcessingWarning
        {
            Source = "email",
            Message = "HTML body was not converted: "
                + Core.SecurityException.TooManyHtmlElements(Html.HtmlElementCap.CountTags(html), max).Message
                + "; its tags were stripped instead",
        });
        return null;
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
