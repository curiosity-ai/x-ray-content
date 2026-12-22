using System.Text.Json;
using System.Xml;
using XRay.Content.Extractors;
using XRay.Content.Types;

namespace XRay.Content.Core;

/// <summary>
/// Reads a text-like document as plain text when its own format could not be parsed, or when it ran into
/// a limit that plain text has no use for. Port of `core/extractor/lenient.rs`.
/// </summary>
/// <remarks>Plain text expands no entity and builds no table, so a limit that stopped the parse is not
/// weakened by reading the document this way.</remarks>
internal static class ParseFallback
{
    private const string WarningSource = "parse-fallback";

    private static readonly HashSet<string> ParseRecoverable = new(StringComparer.Ordinal)
    {
        "application/json", "text/json", "application/csl+json", Mime.GeoJsonMimeType, "application/vnd.geo+json",
        "application/x-ndjson", "application/jsonl", "application/x-jsonlines",
        "application/yaml", "application/x-yaml", "text/yaml", "text/x-yaml",
        "application/toml", "text/toml",
        "application/xml", "text/xml", Mime.KmlMimeType, "application/gpx+xml", "application/gml+xml",
        "image/svg+xml", "application/x-endnote+xml", Mime.OdgFlatMimeType,
    };

    private static readonly HashSet<string> LimitRecoverable =
        new(ParseRecoverable, StringComparer.Ordinal) { "text/csv", "text/tab-separated-values" };

    /// <summary>The warning to attach when <paramref name="error"/> may be recovered, else null.</summary>
    public static string? Reason(Exception error, string mimeType, ExtractionConfig config)
    {
        if (config.StrictParse) return null;
        switch (error)
        {
            case JsonException or FormatException or XmlException or InvalidDataException when ParseRecoverable.Contains(mimeType):
                return $"structured parsing of {mimeType} failed ({error.Message}); the content was extracted as plain text";
            case SecurityException security when LimitRecoverable.Contains(mimeType):
                string? limit = security.Violation switch
                {
                    SecurityViolation.EntityTooLong => "security_limits.max_entity_length",
                    SecurityViolation.TooManyCells => "security_limits.max_table_cells",
                    SecurityViolation.ContentTooLarge => "security_limits.max_content_size",
                    _ => null,
                };
                return limit is null ? null : $"{security.Message}; `{limit}` tripped, so the content was extracted as plain text";
            default:
                return null;
        }
    }

    public static InternalDocument ExtractPlainText(byte[] content, string mimeType, ExtractionConfig config, string reason)
    {
        long max = Math.Max(0, (config.SecurityLimits ?? new SecurityLimits()).MaxContentSize);
        bool truncated = content.Length > max;
        int length = truncated ? (int)max : content.Length;
        // Do not end inside a UTF-8 sequence.
        if (truncated)
            for (int back = 0; back < 3 && length > 0 && (content[length] & 0xC0) == 0x80; back++) length--;

        var doc = new PlainTextExtractor().Extract(content.AsSpan(0, length), mimeType, config);
        doc.ProcessingWarnings.Add(new ProcessingWarning { Source = WarningSource, Message = reason });
        if (truncated)
            doc.ProcessingWarnings.Add(new ProcessingWarning
            {
                Source = WarningSource,
                Message = $"the plain-text content was truncated to {max} bytes (`security_limits.max_content_size`)",
            });
        return doc;
    }
}
