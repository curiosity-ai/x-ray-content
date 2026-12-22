using System.Text.Json.Serialization;

namespace XRay.Content.Core;

/// <summary>
/// Which running headers and footers are part of the text, for DOC, DOCX, ODT, RTF, HWPX, WordPerfect, HTML and EPUB.
/// Port of the parts of upstream's <c>ContentFilterConfig</c> (<c>core/config/content_filter.rs</c>) that these formats
/// read. A PDF consults <see cref="IncludeFootnotes"/> alone.
/// </summary>
public sealed class ContentFilterConfig
{
    /// <summary>
    /// Write the header text of an office document after its body, each distinct header once, and keep a page's
    /// <c>&lt;header&gt;</c> elements. False drops both.
    /// </summary>
    [JsonPropertyName("include_headers")]
    public bool IncludeHeaders { get; set; }

    /// <summary>The same for footers and <c>&lt;footer&gt;</c>.</summary>
    [JsonPropertyName("include_footers")]
    public bool IncludeFooters { get; set; }

    /// <summary>
    /// Keep a PDF's footnotes in the text of Markdown, HTML and Djot output. By default a short note under a rule at the
    /// foot of its page, which one superscript above refers to, is left out of that text and stays among the elements on
    /// the footnote layer. Plain text always keeps it.
    /// </summary>
    [JsonPropertyName("include_footnotes")]
    public bool IncludeFootnotes { get; set; }
}
