// Ported from Rust `crates/xberg/src/extractors/archive.rs` (`SevenZExtractor`) +
// `extraction/archive/sevenz.rs` (the `sevenz-rust2` crate is replaced by the managed
// Internal/SevenZip reader: 7z container parsing + LZMA/LZMA2 decoding).

using XRay.Content.Core;
using XRay.Content.Internal.Archive;
using XRay.Content.Internal.SevenZip;
using XRay.Content.Types;

namespace XRay.Content.Extractors;

/// <summary>Extracts file lists and text content from 7z archives, and recursively
/// extracts each child through the public pipeline into <c>Children</c>.</summary>
public sealed class SevenZipExtractor : IExtractor
{
    public IEnumerable<string> SupportedMimeTypes => new[] { "application/x-7z-compressed" };

    public int Priority => 50;

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        using var scope = ArchiveBudget.Enter(config.SecurityLimits);
        var read = SevenZipReader.Read(content.ToArray(), scope.Budget, config.SecurityLimits);
        return ArchiveDocument.Build(read, scope.Budget, mimeType, config);
    }
}
