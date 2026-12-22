namespace XRay.Content.Rendering;

/// <summary>
/// The link and image destinations a renderer may emit. Port of
/// <c>crates/xberg/src/rendering/common/link_url.rs</c>.
/// </summary>
internal static class LinkUrl
{
    private static readonly string[] SafeSchemes = { "http", "https", "mailto", "tel", "ftp" };

    /// <summary>
    /// Whether <paramref name="url"/> may be written as a link: an allowed scheme, or a relative or
    /// fragment-only reference. Otherwise the renderer keeps the link's text and drops the link.
    /// </summary>
    public static bool IsSafeLink(string url) => IsAllowed(url, image: false);

    /// <summary><see cref="IsSafeLink"/> for an image source, which may also be a <c>data:image/</c> URI.</summary>
    public static bool IsSafeImage(string url) => IsAllowed(url, image: true);

    private static bool IsAllowed(string url, bool image)
    {
        // Browsers strip leading controls and spaces, and every tab and newline, before they read the scheme.
        int start = 0;
        while (start < url.Length && url[start] <= ' ') start++;

        // The longest prefix worth reading ends at a path, a query or a fragment.
        int end = url.AsSpan(start).IndexOfAny('/', '?', '#');
        end = end < 0 ? url.Length : start + end;

        int colon = -1;
        var scheme = new System.Text.StringBuilder();
        for (int i = start; i < end; i++)
        {
            char c = url[i];
            // A Markdown or Djot reader decodes references and escapes in a destination, so either could
            // become the scheme separator.
            if (c is '&' or '\\') return false;
            if (colon >= 0 || c is '\t' or '\n' or '\r') continue;
            if (c == ':') colon = i;
            else if (scheme.Length <= 16) scheme.Append(c);
        }
        if (colon < 0) return true;

        string name = scheme.ToString();
        if (Array.Exists(SafeSchemes, safe => name.Equals(safe, StringComparison.OrdinalIgnoreCase))) return true;
        if (!image || !name.Equals("data", StringComparison.OrdinalIgnoreCase)) return false;

        var media = new System.Text.StringBuilder();
        for (int i = colon + 1; i < url.Length && media.Length < 6; i++)
            if (url[i] is not ('\t' or '\n' or '\r')) media.Append(url[i]);
        return media.ToString().Equals("image/", StringComparison.OrdinalIgnoreCase);
    }
}
