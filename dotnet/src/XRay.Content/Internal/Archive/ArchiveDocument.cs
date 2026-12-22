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

    [ThreadStatic] private static ArchiveBudget? _budget;

    /// <summary>
    /// Reads an archive and builds its document under the extraction's one budget: the enclosing archive's,
    /// or a new one when this is the outermost.
    /// </summary>
    public static InternalDocument Extract(
        ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config, Func<byte[], ArchiveBudget, ArchiveReadResult> read) =>
        WithBudget(content, config, (bytes, budget) => Build(read(bytes, budget), mimeType, config, budget));

    /// <summary>Runs a reader of archives under the extraction's one budget.</summary>
    public static InternalDocument WithBudget(
        ReadOnlySpan<byte> content, ExtractionConfig config, Func<byte[], ArchiveBudget, InternalDocument> extract)
    {
        var outer = _budget;
        _budget ??= new ArchiveBudget(config.SecurityLimits ?? new SecurityLimits());
        try
        {
            return extract(content.ToArray(), _budget);
        }
        finally
        {
            _budget = outer;
        }
    }

    private readonly record struct FileDetail(string Path, ulong Size, bool IsDir);

    private static InternalDocument Build(
        ArchiveReadResult read, string mimeType, ExtractionConfig config, ArchiveBudget budget)
    {
        var info = read.Info;
        string format = info.Format;
        var warnings = new List<ProcessingWarning>();
        var children = ExtractChildren(read, config, budget, warnings);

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
            builder.PushParagraph($"=== {path} ===\n{content}", new(), null, null);

        var doc = builder.Build();
        doc.Children = children.Count == 0 ? null : children;
        foreach (var w in warnings) doc.ProcessingWarnings.Add(w);
        return doc;
    }

    /// <summary>Every member extracted through the public pipeline, bounded by the nesting depth and the budget.</summary>
    internal static List<ArchiveEntry> ExtractChildren(
        ArchiveReadResult read, ExtractionConfig config, ArchiveBudget budget, List<ProcessingWarning> warnings)
    {
        var children = new List<ArchiveEntry>();
        void Warn(string message) => warnings.Add(new ProcessingWarning { Source = "archive", Message = message });

        if (read.Unreadable.Count > 0)
            Warn($"Skipped {read.Unreadable.Count} archive {Entries(read.Unreadable.Count)} that could not be read: "
                + NameList(read.Unreadable));

        if (_depth < MaxArchiveDepth && read.FileBytes.Count > 0)
        {
            int entryIndex = 0;
            var filtered = new List<string>();
            foreach (var (path, bytes) in read.FileBytes)
            {
                Cancel.Every(entryIndex++, 0x07);
                string? mime = IsBookkeeping(path) ? null : DetectChildMime(path, bytes);
                if (mime is null || mime == Mime.OctetStream) { filtered.Add(path); continue; }

                if (TryExtractChild(path, bytes, mime, config, "archive_recursive_extraction", warnings) is not { } entry)
                    continue;
                if (budget.ChargeOutput(entry.Result.Content) is { } refused)
                {
                    Warn($"Skipped '{path}' and the remaining archive entries: extracted output across nested archives "
                        + $"exceeds the max_content_size budget ({refused})");
                    break;
                }
                children.Add(entry);
            }
            if (filtered.Count > 0)
            {
                filtered.Sort(StringComparer.Ordinal);
                Warn($"Filtered {filtered.Count} bookkeeping/binary {Entries(filtered.Count)} (e.g. .DS_Store, __MACOSX, "
                    + $"__pycache__, .pyc) from archive children: {NameList(filtered)}");
            }
        }
        return children;
    }

    private static string Entries(int count) => count == 1 ? "entry" : "entries";

    /// <summary>The first ten names (<c>core/diagnostics.rs::format_entry_list</c>).</summary>
    private static string NameList(List<string> names) => names.Count <= 10
        ? string.Join(", ", names)
        : $"{string.Join(", ", names.Take(10))}, and {names.Count - 10} more";

    /// <summary>Whether a path is a file an operating system or a tool keeps for itself (<c>is_archive_metadata_path</c>).</summary>
    private static bool IsBookkeeping(string path)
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
        if (_depth >= MaxArchiveDepth) return null;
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

    /// <summary>The MIME type of a child: what its bytes say, unless that is only "text"; else what its name says.</summary>
    internal static string? DetectChildMime(string path, byte[] bytes)
    {
        string? detected = Mime.DetectMimeTypeFromBytes(bytes);
        if (detected is not null && detected != Mime.OctetStream && detected != "text/plain") return detected;
        return Mime.DetectMimeType(path, checkExists: false) ?? detected;
    }
}
