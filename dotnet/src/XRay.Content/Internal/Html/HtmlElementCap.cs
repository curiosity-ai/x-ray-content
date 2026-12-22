using XRay.Content.Core;

namespace XRay.Content.Internal.Html;

/// <summary>
/// <see cref="SecurityLimits.MaxHtmlElements"/>, checked before a page is parsed and shared by every HTML
/// document of one input. Port of <c>extraction/html/element_cap.rs</c>.
/// </summary>
internal sealed class HtmlElementCap(SecurityLimits? limits)
{
    private readonly long _max = (limits ?? new SecurityLimits()).MaxHtmlElements;
    private long _seen;

    public static long CountTags(ReadOnlySpan<char> html)
    {
        long count = 0;
        int at;
        while ((at = html.IndexOf('<')) >= 0)
        {
            Cancel.Every(count, 0xFFF);
            html = html[(at + 1)..];
            if (!html.IsEmpty && (char.IsAsciiLetter(html[0]) || html[0] is '!' or '?' or '/')) count++;
        }
        return count;
    }

    public void Charge(string html)
    {
        _seen += CountTags(html);
        if (_seen > _max) throw SecurityException.TooManyHtmlElements(_seen, _max);
    }

    /// <summary>Whether a page of its own is within the limit.</summary>
    public static bool Allows(string html, SecurityLimits? limits) =>
        CountTags(html) <= (limits ?? new SecurityLimits()).MaxHtmlElements;
}
