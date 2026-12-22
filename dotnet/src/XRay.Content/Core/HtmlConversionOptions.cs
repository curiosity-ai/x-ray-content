using System.Text.Json.Serialization;

namespace XRay.Content.Core;

/// <summary>
/// Choices for reading an HTML page, a subset of html-to-markdown's <c>ConversionOptions</c>. The defaults are
/// upstream's.
/// </summary>
public sealed class HtmlConversionOptions
{
    /// <summary>
    /// What <c>&lt;u&gt;</c> and <c>&lt;ins&gt;</c> text is written between in Markdown, such as <c>__</c> or
    /// <c>&lt;u&gt;</c>, which closes with its end tag. Empty, the default, keeps the text and drops the underline.
    /// </summary>
    [JsonPropertyName("underline_symbol")]
    public string UnderlineSymbol { get; set; } = "";

    /// <summary>What becomes of images and links whose address is an inline <c>data:</c> URL, and of <c>&lt;svg&gt;</c>.</summary>
    [JsonPropertyName("inline_data_media")]
    public InlineDataMedia InlineDataMedia { get; set; }
}

/// <summary>Port of html-to-markdown's <c>InlineDataMedia</c>.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<InlineDataMedia>))]
public enum InlineDataMedia
{
    /// <summary>Write the <c>data:</c> URL as the destination, payload included.</summary>
    [JsonStringEnumMemberName("keep")] Keep,

    /// <summary>Write the alternative text, or the title of an <c>&lt;svg&gt;</c>, without a destination.</summary>
    [JsonStringEnumMemberName("alt_text_only")] AltTextOnly,

    /// <summary>Write nothing for the element.</summary>
    [JsonStringEnumMemberName("drop_element")] DropElement,
}
