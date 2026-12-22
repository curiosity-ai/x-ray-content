// Ported from crates/xberg/src/extractors/odp.rs (OdpExtractor + extract_content).

using XRay.Content.Internal.Archive;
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

        InternalDocument doc;
        using (var archive = new ZipPackage(bytes, config.SecurityLimits))
        {
            doc = OdfPresentationParser.BuildInternalDocument(archive, config.SecurityLimits);
        }
        doc.MimeType = mimeType;

        // A presentation's meta.xml uses the same ODF schema as a text document's.
        OdtProperties props;
        using (var metaArchive = new ZipPackage(bytes, config.SecurityLimits))
        {
            props = OdfMetadata.Extract(metaArchive);
        }

        doc.Metadata = OdtExtractor.BuildMetadata(props);
        OcrImageSource.AddPicturesFromZip(doc, bytes, config, "Pictures/");
        return doc;
    }
}
