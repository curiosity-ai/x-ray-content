// Ported from Rust `crates/xberg/src/extractors/archive.rs` (`TarExtractor`).

using XRay.Content.Core;
using XRay.Content.Internal.Archive;
using XRay.Content.Types;

namespace XRay.Content.Extractors;

/// <summary>Extracts file lists and text content from TAR archives.</summary>
public sealed class TarExtractor : IExtractor
{
    public IEnumerable<string> SupportedMimeTypes => new[]
    {
        "application/x-tar",
        "application/tar",
        "application/x-gtar",
        "application/x-ustar",
    };

    public int Priority => 50;

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        return ArchiveDocument.Extract(content, mimeType, config, static (bytes, budget) => TarReader.Read(bytes, budget));
    }
}
