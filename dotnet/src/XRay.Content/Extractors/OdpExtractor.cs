// Ported from crates/xberg/src/extractors/odp.rs (OdpExtractor + extract_content).

using XRay.Content.Core;
using XRay.Content.Core.Ocr;
using XRay.Content.Internal.Odf;
using XRay.Content.Types;

namespace XRay.Content.Extractors;

/// <summary>
/// Native ODP (OpenDocument Presentation) extractor. Mirrors Rust <c>OdpExtractor</c>.
/// </summary>
public sealed class OdpExtractor : IExtractor
{
    public IEnumerable<string> SupportedMimeTypes =>
        new[] { "application/vnd.oasis.opendocument.presentation" };

    public int Priority => 60;

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        byte[] bytes = content.ToArray();

        using var stream = new MemoryStream(bytes, writable: false);
        using var archive = ZipBombValidator.OpenValidated(stream, config.SecurityLimits);
        var doc = OdfPresentationParser.BuildInternalDocument(archive, config.SecurityLimits);
        doc.MimeType = mimeType;

        // meta.xml has the same schema in every ODF format.
        var props = OdfMetadata.Extract(archive);

        doc.Metadata = OdtExtractor.BuildMetadata(props);
        OcrImageSource.AddPicturesFromZip(doc, bytes, config, "Pictures/");
        return doc;
    }
}
