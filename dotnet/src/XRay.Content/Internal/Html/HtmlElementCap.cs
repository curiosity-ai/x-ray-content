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

    /// <summary>Whether a page went over the limit. The rest of the input is then left out.</summary>
    public bool Reached => _seen > _max;

    /// <summary>
    /// The page, or its start up to the limit, which a warning then says. Upstream refuses the page; a parser of
    /// HTML reads the start of one as well as the whole.
    /// </summary>
    public string Fit(string html)
    {
        if (Reached) return "";
        long tags = CountTags(html);
        if (tags <= _max - _seen)
        {
            _seen += tags;
            return html;
        }
        int at = -1;
        while (true)
        {
            at = html.IndexOf('<', at + 1);
            Cancel.Every(_seen, 0xFFF);
            if (at + 1 < html.Length && (char.IsAsciiLetter(html[at + 1]) || html[at + 1] is '!' or '?' or '/') && ++_seen > _max) break;
        }
        LimitWarnings.Note("max_html_elements", "security_limits",
            $"Extraction stopped at the limit of {LimitWarnings.Number(_max)} HTML tags (max_html_elements); what came before was "
            + "kept. Raise the limit to extract the rest.");
        return html[..at];
    }

    /// <summary>Whether a page of its own is within the limit.</summary>
    public static bool Allows(string html, SecurityLimits? limits) =>
        CountTags(html) <= (limits ?? new SecurityLimits()).MaxHtmlElements;
}
