using System.Globalization;
using System.Text;
using XRay.Content.Core;
using XRay.Content.Internal.Email;

namespace XRay.Content.Internal.Web;

/// <summary>Reads the files out of an MHTML message (RFC 2557) or a Safari web archive.</summary>
internal static class WebArchiveReader
{
    /// <summary>The base of addresses in an archive that does not say where it is from.</summary>
    internal const string NoHost = "archive.invalid";

    /// <summary>Files of one archive, and frames in frames of a Safari one.</summary>
    private const int MaxParts = 100_000, MaxFrameDepth = 32;

    private static readonly Uri NoBase = new($"http://{NoHost}/");

    // ── what is one ──────────────────────────────────────────────────────────

    public static bool IsSafari(ReadOnlySpan<byte> bytes) =>
        BinaryPlist.IsBinaryPlist(bytes) && bytes.IndexOf("WebMainResource"u8) >= 0;

    /// <summary>
    /// Whether a message is a page some program saved. Its header section says so in one of three ways: Chrome and Edge state
    /// the address of the page, they and Internet Explorer say who saved it, and Word and Excel write a header with no sender,
    /// recipient or date at all. A message that went anywhere has headers of its way.
    /// </summary>
    public static bool IsMhtml(ReadOnlySpan<byte> bytes)
    {
        var headers = Headers(bytes);
        if (headers.Count == 0 || Get(headers, "Content-Type") is not { } type) return false;
        string media = HeaderDecoder.ParseParameterized(type).Value;
        if (media is not ("multipart/related" or "multipart/alternative" or "multipart/mixed" or "text/html")) return false;
        if (WasSaved(headers)) return true;
        return media == "multipart/related" && !WasSent(headers) && Get(headers, "From") is null && Get(headers, "MIME-Version") is not null;
    }

    private static bool WasSaved(List<(string Name, string Value)> headers) =>
        Get(headers, "Snapshot-Content-Location") is not null
        || Get(headers, "From") is { } from && from.TrimStart(' ', '<', '"').StartsWith("Saved by ", StringComparison.OrdinalIgnoreCase);

    private static bool WasSent(List<(string Name, string Value)> headers)
    {
        foreach (var (name, _) in headers)
            if (name.ToLowerInvariant() is "to" or "cc" or "bcc" or "received" or "return-path" or "delivered-to" or "reply-to" or "dkim-signature" or "x-received" or "message-id") return true;
        return false;
    }

    /// <summary>A message with the name of a saved page that is a letter all the same.</summary>
    public static bool IsLetter(ReadOnlySpan<byte> bytes)
    {
        var headers = Headers(bytes);
        return !WasSaved(headers) && WasSent(headers) && Get(headers, "From") is not null;
    }

    private static string? Get(List<(string Name, string Value)> headers, string name)
    {
        foreach (var header in headers)
            if (header.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return header.Value;
        return null;
    }

    /// <summary>The header section, or nothing when the file does not start with one.</summary>
    private static List<(string Name, string Value)> Headers(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) bytes = bytes[3..];
        bytes = bytes[..Math.Min(bytes.Length, 32 * 1024)].TrimStart("\r\n"u8);
        var headers = new List<(string, string)>();
        foreach (var range in bytes.Split((byte)'\n'))
        {
            var line = bytes[range].TrimEnd((byte)'\r');
            if (line.IsEmpty) break;
            if (line[0] is (byte)' ' or (byte)'\t')
            {
                if (headers.Count > 0) headers[^1] = (headers[^1].Item1, headers[^1].Item2 + " " + Encoding.Latin1.GetString(line).Trim());
                else return headers;
                continue;
            }
            int colon = line.IndexOf((byte)':');
            if (colon <= 0 || line[..colon].ContainsAnyExceptInRange((byte)'!', (byte)'~'))
            {
                if (headers.Count == 0) return headers;
                continue;
            }
            headers.Add((Encoding.Latin1.GetString(line[..colon]), Encoding.Latin1.GetString(line[(colon + 1)..]).Trim()));
            if (headers.Count > 200) break;
        }
        return headers;
    }

    // ── MHTML ────────────────────────────────────────────────────────────────

    public static WebArchive ReadMhtml(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) bytes = bytes[3..];
        var message = MimeParser.ParsePart(Encoding.Latin1.GetString(bytes.TrimStart("\r\n"u8)), unterminated: false, depth: 0);
        if (message.Headers.Count == 0) throw new InvalidDataException("The file is not a saved web page: it has no header section");

        string? address = Clean(message.GetHeader("Snapshot-Content-Location")) ?? Clean(message.GetHeader("Content-Location"));
        var root = Base(message, address is null ? NoBase : Absolute(address, NoBase));
        var parts = new List<WebPart>();
        Collect(message, root, parts);

        string? start = message.GetHeader("Content-Type") is { } type && HeaderDecoder.ParseParameterized(type).Params.TryGetValue("start", out var id)
            ? HeaderDecoder.StripAngleBrackets(id) : null;
        var main = (start is null ? null : parts.Find(p => p.Id == start && p.IsHtml))
            ?? parts.Find(p => p.IsHtml) ?? parts.Find(p => p.Type == "text/plain")
            ?? throw new InvalidDataException("The saved web page holds no page");
        return new WebArchive("mhtml", parts, main)
        {
            Title = MimeParser.DecodeHeaderOpt(message.GetHeader("Subject"))?.Trim() is { Length: > 0 } subject ? subject : null,
            Address = address ?? (main.Address.Host == NoHost ? null : main.Address.AbsoluteUri),
            Saved = Date(message.GetHeader("Date")),
        };
    }

    private static void Collect(MimePart part, Uri root, List<WebPart> parts)
    {
        Cancel.ThrowIfRequested();
        if (part.IsMultipart)
        {
            foreach (var child in part.Children) Collect(child, Base(child, root), parts);
            return;
        }
        if (parts.Count >= MaxParts)
        {
            LimitWarnings.Note("web_parts", "web-archive", $"The page has more than {MaxParts} files; the rest were not read.");
            return;
        }
        string? location = Clean(part.GetHeader("Content-Location"));
        // A part cut off at the end of the file still holds what came before, so it is decoded whatever the parser thought of it.
        parts.Add(new WebPart(part.ContentType, part.Charset, location is null ? root : Absolute(location, root), location,
            part.GetHeader("Content-ID") is { } id ? HeaderDecoder.StripAngleBrackets(id) : null,
            () => ContentTransferDecoder.Decode(part.TransferEncoding, part.BodyLatin1)));
    }

    private static Uri Base(MimePart part, Uri outer) => Clean(part.GetHeader("Content-Base")) is { } given ? Absolute(given, outer) : outer;

    /// <summary>An address may be folded over lines, wherever the line was full, and may be an encoded word.</summary>
    private static string? Clean(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return null;
        if (header.Contains("=?", StringComparison.Ordinal)) header = MimeParser.DecodeHeaderOpt(header) ?? header;
        header = header.Trim().Trim('"', '<', '>');
        // Word writes the path of a folder with blanks in it, which are part of the name.
        return header.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ? header : header.Replace(" ", "", StringComparison.Ordinal);
    }

    internal static Uri Absolute(string address, Uri root) =>
        Uri.TryCreate(address, System.UriKind.Absolute, out var whole) && whole.Scheme.Length > 1 && !(whole.IsFile && address.StartsWith('/')) ? whole
        : Uri.TryCreate(root, address, out var joined) ? joined : root;

    private static DateTimeOffset? Date(string? header)
    {
        if (header is null) return null;
        int comment = header.IndexOf('(');
        if (comment >= 0) header = header[..comment];
        header = header.Trim();
        return DateTimeOffset.TryParse(header, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
            // The add-on for Firefox writes the date as a script does.
            || DateTimeOffset.TryParseExact(header, "ddd MMM d yyyy HH:mm:ss 'GMT'zzz", CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out date) ? date : null;
    }

    // ── Safari ───────────────────────────────────────────────────────────────

    public static WebArchive ReadSafari(ReadOnlySpan<byte> bytes)
    {
        var parts = new List<WebPart>();
        var main = Frame(BinaryPlist.Open(bytes.ToArray()), parts, 0) ?? throw new InvalidDataException("The web archive holds no page");
        return new WebArchive("webarchive", parts, main) { Address = main.Named };
    }

    private static WebPart? Frame(BinaryPlist.Node archive, List<WebPart> parts, int depth)
    {
        if (depth > MaxFrameDepth) return null;
        var main = archive["WebMainResource"] is { } resource ? Resource(resource, NoBase) : null;
        if (main is not null) parts.Add(main);
        foreach (var other in archive["WebSubresources"]?.Items ?? [])
        {
            if (parts.Count >= MaxParts) break;
            if (Resource(other, main?.Address ?? NoBase) is { } part) parts.Add(part);
        }
        foreach (var frame in archive["WebSubframeArchives"]?.Items ?? [])
        {
            if (parts.Count >= MaxParts) break;
            Frame(frame, parts, depth + 1);
        }
        return main;
    }

    private static WebPart? Resource(BinaryPlist.Node resource, Uri root)
    {
        if (resource["WebResourceData"]?.Data is not { } data) return null;
        string? address = resource["WebResourceURL"]?.Text;
        string type = (resource["WebResourceMIMEType"]?.Text ?? "").Trim().ToLowerInvariant();
        return new WebPart(type.Length == 0 ? "text/html" : type, resource["WebResourceTextEncodingName"]?.Text,
            address is null ? root : Absolute(address, root), address, null, data.ToArray);
    }
}
