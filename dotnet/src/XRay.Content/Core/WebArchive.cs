using System.Text;
using XRay.Content.Internal.Web;

namespace XRay.Content.Core;

/// <summary>How <see cref="WebArchive.ToHtml"/> writes a page.</summary>
public sealed class WebArchiveHtmlOptions
{
    /// <summary>
    /// The greatest length of the document in characters, 32 million by default. Pictures, fonts and style sheets that do not fit
    /// are left out, and a page that is itself longer ends there; <see cref="WebArchive.Warnings"/> says so.
    /// </summary>
    public long MaxLength { get; set; } = 32_000_000;
}

/// <summary>
/// A web page saved in one file with its pictures and style sheets: MHTML (<c>.mht</c>, <c>.mhtml</c>) as Chrome, Edge,
/// Internet Explorer, Word and Outlook write it, and Safari's <c>.webarchive</c>.
/// </summary>
/// <remarks>
/// For its text, pass the file to <see cref="Extractor"/> like any other. This class is for showing the page:
/// <code>string html = WebArchive.Open(stream).ToHtml();</code>
/// An instance is not safe for use from several threads at once.
/// </remarks>
public sealed class WebArchive
{
    private readonly Dictionary<string, WebPart> _byAddress = new(StringComparer.Ordinal), _byId = new(StringComparer.Ordinal);
    private readonly List<string> _warnings = [];

    internal WebArchive(string format, List<WebPart> parts, WebPart page)
    {
        (Format, Parts, Page) = (format, parts, page);
        foreach (var part in parts)
        {
            // Chrome names the sheet of a style element by an identifier where an address belongs.
            if (part.Named is { } named && named.StartsWith("cid:", StringComparison.OrdinalIgnoreCase)) _byId.TryAdd(named[4..], part);
            else if (part.Named is not null) _byAddress.TryAdd(Key(part.Address), part);
            if (part.Id is { Length: > 0 } id) _byId.TryAdd(id, part);
        }
    }

    internal string Format { get; }
    internal List<WebPart> Parts { get; }
    internal WebPart Page { get; }

    /// <summary>The title the archive states, which Safari's do not; the page itself can have another.</summary>
    public string? Title { get; internal init; }

    /// <summary>Where the page was saved from: a web address, or the path of a file when a program such as Word wrote it.</summary>
    public string? Address { get; internal init; }

    /// <summary>When the page was saved, if the archive says so.</summary>
    public DateTimeOffset? Saved { get; internal init; }

    /// <summary>What the last <see cref="ToHtml"/> left out.</summary>
    public IReadOnlyList<string> Warnings => _warnings;

    /// <summary>
    /// Whether the content is a saved web page. An e-mail is not one, though it is built the same way.
    /// </summary>
    public static bool IsWebArchive(ReadOnlySpan<byte> content) => WebArchiveReader.IsSafari(content) || WebArchiveReader.IsMhtml(content);

    /// <summary>Read a saved page from a stream, which stays open.</summary>
    /// <exception cref="InvalidDataException">The content is not a saved web page, or is damaged.</exception>
    public static WebArchive Open(Stream stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var scope = Cancel.Begin(cancellationToken);
        using var memory = new MemoryStream();
        Cancel.CopyTo(stream, memory);
        return Read(memory.GetBuffer().AsSpan(0, (int)memory.Length));
    }

    /// <summary>Read a saved page.</summary>
    /// <exception cref="InvalidDataException">The content is not a saved web page, or is damaged.</exception>
    public static WebArchive Open(ReadOnlySpan<byte> content, CancellationToken cancellationToken = default)
    {
        using var scope = Cancel.Begin(cancellationToken);
        return Read(content);
    }

    internal static WebArchive Read(ReadOnlySpan<byte> content) =>
        BinaryPlist.IsBinaryPlist(content) ? WebArchiveReader.ReadSafari(content) : WebArchiveReader.ReadMhtml(content);

    /// <summary>
    /// The page as one HTML document that needs nothing else: style sheets as <c>style</c> elements, pictures and fonts as
    /// <c>data:</c> URIs, frames inside it.
    /// </summary>
    /// <remarks>
    /// Scripts, event handlers, forms' targets, plug-ins and every address that would be fetched are gone, and a content security
    /// policy in the document forbids them again. Links keep their addresses and open in a new window, if the frame the page is shown
    /// in lets them. A page comes from strangers, so show it in an <c>iframe</c> with the <c>sandbox</c> attribute all the same.
    /// </remarks>
    public string ToHtml(WebArchiveHtmlOptions? options = null, CancellationToken cancellationToken = default)
    {
        using var scope = Cancel.Begin(cancellationToken);
        Cancel.ThrowIfRequested();
        _warnings.Clear();
        long room = (options ?? new WebArchiveHtmlOptions()).MaxLength;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(room, nameof(WebArchiveHtmlOptions.MaxLength));
        return new PageWriter(this, Math.Min(room, 500_000_000), warning =>
        {
            if (!_warnings.Contains(warning)) _warnings.Add(warning);
        }).Write(Page);
    }

    /// <summary><see cref="ToHtml"/> written to a stream as UTF-8, which stays open.</summary>
    public void WriteHtml(Stream destination, WebArchiveHtmlOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        string html = ToHtml(options, cancellationToken);
        using var writer = new StreamWriter(destination, new UTF8Encoding(false), 64 * 1024, leaveOpen: true);
        for (int at = 0; at < html.Length; at += 64 * 1024)
        {
            cancellationToken.ThrowIfCancellationRequested();
            writer.Write(html.AsSpan(at, Math.Min(64 * 1024, html.Length - at)));
        }
    }

    internal WebPart? Find(string address, Uri from)
    {
        if (address.StartsWith("cid:", StringComparison.OrdinalIgnoreCase))
            return _byId.GetValueOrDefault(address[4..]) ?? _byId.GetValueOrDefault(Uri.UnescapeDataString(address[4..]));
        return _byAddress.GetValueOrDefault(Key(WebArchiveReader.Absolute(address, from)));
    }

    private static string Key(Uri address)
    {
        string whole = address.AbsoluteUri;
        int fragment = whole.IndexOf('#');
        return fragment < 0 ? whole : whole[..fragment];
    }
}
