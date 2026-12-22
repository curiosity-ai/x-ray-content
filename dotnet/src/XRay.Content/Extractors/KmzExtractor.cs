// Ported from Rust `crates/xberg/src/extractors/kmz.rs`.

using XRay.Content.Core;
using XRay.Content.Types;

namespace XRay.Content.Extractors;

/// <summary>KMZ: the main KML document of the archive, <c>doc.kml</c> or else the first <c>.kml</c> at its root.</summary>
public sealed class KmzExtractor : IExtractor
{
    public IEnumerable<string> SupportedMimeTypes => [Mime.KmzMimeType];

    public int Priority => 60;

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        var limits = config.SecurityLimits ?? new SecurityLimits();
        using var archive = ZipBombValidator.OpenValidated(new MemoryStream(content.ToArray(), writable: false), limits);
        var main = archive.GetEntry("doc.kml")
            ?? archive.Entries.FirstOrDefault(e => e.FullName.AsSpan().IndexOfAny('/', '\\') < 0
                && e.FullName.EndsWith(".kml", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException("KMZ archive contains no root-level `.kml` document");

        var doc = new XmlExtractor().Extract(ZipBombValidator.ReadBounded(main, limits.MaxArchiveSize), Mime.KmlMimeType, config);
        doc.MimeType = mimeType;
        doc.Metadata.Additional["kmz_main_document"] = System.Text.Json.JsonSerializer.SerializeToElement(main.FullName);
        return doc;
    }
}
