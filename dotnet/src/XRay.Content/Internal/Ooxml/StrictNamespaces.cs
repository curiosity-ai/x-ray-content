using System.Text.RegularExpressions;
using XRay.Content.Core;

namespace XRay.Content.Internal.Ooxml;

/// <summary>
/// Maps the namespaces of a strict ISO 29500 part to their transitional counterparts, so a reader needs
/// to know one set only. Port of <c>normalize_strict_namespaces</c> (<c>extraction/ooxml_constants.rs</c>).
/// </summary>
internal static partial class StrictNamespaces
{
    private const string StrictRoot = "purl.oclc.org/ooxml/";

    private static readonly Dictionary<string, string> Transitional = new(StringComparer.Ordinal)
    {
        ["http://purl.oclc.org/ooxml/presentationml/main"] = "http://schemas.openxmlformats.org/presentationml/2006/main",
        ["http://purl.oclc.org/ooxml/drawingml/main"] = "http://schemas.openxmlformats.org/drawingml/2006/main",
        ["http://purl.oclc.org/ooxml/drawingml/chart"] = "http://schemas.openxmlformats.org/drawingml/2006/chart",
        ["http://purl.oclc.org/ooxml/drawingml/diagram"] = "http://schemas.openxmlformats.org/drawingml/2006/diagram",
        ["http://purl.oclc.org/ooxml/drawingml/table"] = "http://schemas.openxmlformats.org/drawingml/2006/table",
        ["http://purl.oclc.org/ooxml/officeDocument/relationships"] = "http://schemas.openxmlformats.org/officeDocument/2006/relationships",
        ["http://purl.oclc.org/ooxml/officeDocument/math"] = "http://schemas.openxmlformats.org/officeDocument/2006/math",
    };

    // Comments, CDATA and processing instructions match first and are kept; in text, `<` is escaped, so
    // a tag starts only where markup does.
    [GeneratedRegex("""<!--.*?-->|<!\[CDATA\[.*?\]\]>|<\?.*?\?>|<(?:[^<>"']|"[^"]*"|'[^']*')*>""",
        RegexOptions.Singleline | RegexOptions.NonBacktracking)]
    private static partial Regex Markup();

    [GeneratedRegex("""(["'])(http://purl\.oclc\.org/ooxml/[^"']*)\1""")]
    private static partial Regex StrictValue();

    public static string ToTransitional(string xml)
    {
        if (!xml.Contains(StrictRoot, StringComparison.Ordinal)) return xml;
        return Markup().Replace(xml, tag =>
        {
            Cancel.ThrowIfRequested();
            if (tag.ValueSpan.StartsWith("<!") || tag.ValueSpan.StartsWith("<?") || !tag.ValueSpan.Contains(StrictRoot, StringComparison.Ordinal))
                return tag.Value;
            return StrictValue().Replace(tag.Value, value =>
                Transitional.TryGetValue(value.Groups[2].Value, out var known)
                    ? value.Groups[1].Value + known + value.Groups[1].Value
                    : value.Value);
        });
    }
}
