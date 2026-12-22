using System.Text;
using XRay.Content.Core;
using XRay.Content.Internal.DocTags;
using XRay.Content.Types;

namespace XRay.Content.Extractors;

/// <summary>
/// Docling DocTags extractor, ported from Rust <c>extractors/doctags.rs</c> — a thin adapter over
/// <c>DocTagsParser</c>, which holds the parsing itself.
/// </summary>
public sealed class DocTagsExtractor : IExtractor
{
    public IEnumerable<string> SupportedMimeTypes =>
        new[] { DocTagsMime.MimeType, DocTagsMime.ApplicationMimeType };

    public int Priority => 50;

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        content = SecurityBudget.FromConfig(config).FitInput(content);
        var doc = DocTagsParser.Parse(Encoding.UTF8.GetString(content));
        doc.MimeType = mimeType;
        return doc;
    }
}
