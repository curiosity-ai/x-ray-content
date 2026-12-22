// Ported from Rust `crates/xberg/src/extractors/archive.rs` (`build_archive_doc_inner` +
// `build_archive_doc`). Builds the archive InternalDocument and — bounded by a recursion
// depth guard — extracts each child through the public pipeline into `Children`.

using System.Text;
using System.Text.Json;
using XRay.Content.Core;
using XRay.Content.Types;

namespace XRay.Content.Internal.Archive;

internal static class ArchiveDocument
{
    /// <summary>Rust default `max_archive_depth`.</summary>
    private const int MaxArchiveDepth = 3;

    [ThreadStatic] private static int _depth;

    private readonly record struct FileDetail(string Path, ulong Size, bool IsDir);

    public static InternalDocument Build(ArchiveReadResult read, ArchiveBudget budget, string mimeType, ExtractionConfig config)
    {
        var info = read.Info;
        string format = info.Format;

        // Recursively extract children through the public pipeline, bounded by MaxArchiveDepth.
        var children = new List<ArchiveEntry>();
        var warnings = new List<ProcessingWarning>();
        var filtered = new SortedSet<string>(StringComparer.Ordinal);
        // Walking the entries is what reads them, so it happens at any depth. Past the last
        // level TryExtractChild extracts none of them and has the warning say so.
        int entryIndex = 0;
        foreach (var (path, bytes) in read.FileBytes)
        {
            Cancel.Every(entryIndex++, 0x07);
            if (IsBookkeeping(path)) { filtered.Add(path); continue; }
            string? mime = DetectChildMime(path, bytes);
            if (mime is null || mime == Mime.OctetStream || !budget.HasRoomForText(path)) continue;

            if (TryExtractChild(path, bytes, mime, config, "archive_recursive_extraction", warnings) is { } entry)
            {
                children.Add(entry);
                budget.ChargeText(entry.Result.Content.Length);
            }
        }

        var archiveMeta = new ArchiveMetadata
        {
            Format = format,
            FileCount = (uint)info.FileCount,
            FileList = info.FileList.Select(e => e.Path).ToList(),
            TotalSize = info.TotalSize,
            CompressedSize = null,
        };

        var files = info.FileList.Select(e => new FileDetail(e.Path, e.Size, e.IsDir)).ToList();
        var additional = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["files"] = JsonSerializer.SerializeToElement(files, Json.Options),
        };

        var builder = new InternalDocumentBuilder(format.ToLowerInvariant());
        builder.SetMimeType(mimeType);
        builder.SetMetadata(new Metadata
        {
            Format = new FormatMetadata { FormatType = "archive", Payload = archiveMeta },
            Additional = additional,
        });

        // Archive summary paragraph.
        string summary = $"{format} Archive ({info.FileCount} files, {info.TotalSize} bytes)";
        builder.PushParagraph(summary, new(), null, null);

        // File listing paragraph.
        var fileList = new StringBuilder("Files:\n");
        foreach (var entry in info.FileList)
            fileList.Append("- ").Append(entry.Path).Append(" (").Append(entry.Size).Append(" bytes)\n");
        builder.PushParagraph(fileList.ToString(), new(), null, null);

        // Text file contents.
        foreach (var (path, content) in read.TextContents)
        {
            // Upstream keeps these here and filters the children only. A resource fork is binary
            // whatever its name ends in, so it is no more text than it is a child; the listing has it.
            if (IsBookkeeping(path)) { filtered.Add(path); continue; }
            builder.PushParagraph($"=== {path} ===\n{content}", new(), null, null);
        }
        if (filtered.Count > 0)
            warnings.Add(new ProcessingWarning
            {
                Source = "archive_extraction",
                Message = $"Left out {filtered.Count} file(s) that belong to an operating system or a tool, not to the contents: "
                    + string.Join(", ", filtered.Take(10)) + (filtered.Count > 10 ? ", ..." : ""),
            });

        var doc = builder.Build();
        doc.Children = children.Count == 0 ? null : children;
        foreach (var w in warnings) doc.ProcessingWarnings.Add(w);
        return doc;
    }

    /// <summary>
    /// Port of <c>is_archive_metadata_path</c>: macOS's <c>__MACOSX/</c> and <c>._name</c> resource forks and
    /// <c>.DS_Store</c>, Windows's <c>Thumbs.db</c> and <c>desktop.ini</c>, and Python's compiled files.
    /// </summary>
    internal static bool IsBookkeeping(string path)
    {
        string[] parts = path.Split('/', '\\');
        string name = parts[^1];
        return parts.Contains("__MACOSX") || parts.Contains("__pycache__")
            || name is ".DS_Store" or "Thumbs.db" or "desktop.ini"
            || name.StartsWith("._", StringComparison.Ordinal)
            || name.EndsWith(".pyc", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".pyo", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Extract one child document through the public pipeline, one archive level deeper. A child
    /// that fails — or exceeds the recursion depth — becomes a warning on the parent and no entry;
    /// a cancellation is never absorbed.
    /// </summary>
    /// <returns>The entry, or null when the child could not be extracted.</returns>
    internal static ArchiveEntry? TryExtractChild(
        string path, byte[] bytes, string mime, ExtractionConfig config, string warningSource,
        List<ProcessingWarning> warnings)
    {
        if (_depth >= MaxArchiveDepth)
        {
            LimitWarnings.NoteItem("max_archive_depth", warningSource,
                $"Files nested more than {MaxArchiveDepth} levels deep (max_archive_depth) are not extracted", path);
            return null;
        }
        Cancel.ThrowIfRequested();
        _depth++;
        try
        {
            var result = Extractor.Shared.Extract(ExtractInput.FromBytes(bytes, mime, path), config);
            var childDoc = result.Results.FirstOrDefault();
            if (result.Errors.Count > 0 || childDoc is null)
            {
                string msg = result.Errors.Count > 0 ? result.Errors[0].Message : "no result";
                warnings.Add(new ProcessingWarning { Source = warningSource, Message = $"Failed to extract '{path}': {msg}" });
                return null;
            }
            LimitWarnings.NoteChild(warningSource, path, childDoc);
            return new ArchiveEntry { Path = path, MimeType = mime, Result = childDoc };
        }
        catch (Exception ex) when (Cancel.NotCancelling)
        {
            warnings.Add(new ProcessingWarning { Source = warningSource, Message = $"Failed to extract '{path}': {ex.Message}" });
            return null;
        }
        finally
        {
            _depth--;
        }
    }

    /// <summary>The MIME type of a child: what its bytes say, else what its name says.</summary>
    internal static string? DetectChildMime(string path, byte[] bytes)
    {
        string? detected = Mime.DetectMimeTypeFromBytes(bytes);
        if (detected is not null && detected != Mime.OctetStream) return detected;
        return Mime.DetectMimeType(path, checkExists: false);
    }
}
