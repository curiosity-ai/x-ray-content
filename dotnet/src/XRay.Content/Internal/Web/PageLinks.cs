using XRay.Content.Core;

namespace XRay.Content.Internal.Web;

/// <summary>What the addresses in one file of an archive refer to.</summary>
internal sealed class PageLinks
{
    private readonly WebArchive _archive;
    private readonly Uri _page, _base;

    /// <param name="file">The page or the sheet the addresses are in.</param>
    /// <param name="html">The page, for its <c>base</c> element; null for a sheet.</param>
    public PageLinks(WebArchive archive, WebPart file, string? html)
    {
        (_archive, _page, _base) = (archive, file.Address, file.Address);
        if (html is null || !html.Contains("<base", StringComparison.OrdinalIgnoreCase)) return;
        for (var tokens = new HtmlTokens(html); tokens.Read();)
        {
            if (tokens.Kind != HtmlTokenKind.StartTag) continue;
            if (tokens.Name == "body") return;
            if (tokens.Name != "base" || tokens.Value("href") is not { } href) continue;
            _base = WebArchiveReader.Absolute(href.Trim(), file.Address);
            return;
        }
    }

    /// <summary>The file at an address, or null when the archive does not hold it.</summary>
    public WebPart? Find(string? address)
    {
        address = address is null ? null : Plain(address);
        return string.IsNullOrEmpty(address) || address.StartsWith('#') ? null : _archive.Find(address, _base);
    }

    /// <summary>
    /// The full address of a link, <c>#name</c> for a place in this page, or null for one that runs a program or leads to a file
    /// of the machine the page was saved on.
    /// </summary>
    public string? Link(string address)
    {
        address = Plain(address);
        if (address.StartsWith('#')) return address;
        if (Full(address) is not { } full) return null;
        if (full.Fragment.Length > 1 && SamePage(full)) return full.Fragment;
        return full.Scheme is "http" or "https" or "mailto" or "tel" or "ftp" && full.Host != WebArchiveReader.NoHost ? full.AbsoluteUri : null;
    }

    /// <summary>The full address as an extraction states it: the one written, where nothing is known about where the page was.</summary>
    public string Original(string address)
    {
        string trimmed = Plain(address);
        if (trimmed.Length == 0 || trimmed.StartsWith('#') || trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return address;
        if (trimmed.StartsWith("cid:", StringComparison.OrdinalIgnoreCase)) return Find(trimmed)?.Named ?? address;
        // Chrome writes the page's address before every place in it.
        if (Full(trimmed) is { Fragment.Length: > 1 } place && SamePage(place)) return place.Fragment;
        // An address that is whole stays as it was written, not as this class would spell it.
        if (Uri.TryCreate(trimmed, System.UriKind.Absolute, out _) && !trimmed.StartsWith('/')) return address;
        return Full(trimmed) is { Scheme: "http" or "https" } full && full.Host != WebArchiveReader.NoHost ? full.AbsoluteUri : address;
    }

    /// <summary>The ends of lines and tabs inside an address are no part of it to a browser, even in <c>java script:</c>.</summary>
    private static string Plain(string address) => address.AsSpan().ContainsAny('\t', '\n', '\r')
        ? address.Replace("\t", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal).Replace("\r", "", StringComparison.Ordinal).Trim()
        : address.Trim();

    private bool SamePage(Uri address) => address.GetLeftPart(UriPartial.Query) == _page.GetLeftPart(UriPartial.Query);

    private Uri? Full(string address)
    {
        if (Uri.TryCreate(address, System.UriKind.Absolute, out var whole) && !address.StartsWith('/')) return whole;
        return Uri.TryCreate(_base, address, out var joined) ? joined : null;
    }
}
