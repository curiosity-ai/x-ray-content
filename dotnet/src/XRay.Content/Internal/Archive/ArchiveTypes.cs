// Ported from Rust `crates/xberg/src/extraction/archive/mod.rs`.
// Shared archive model types + the text-file extension allow-list.

using XRay.Content.Core;

namespace XRay.Content.Internal.Archive;

/// <summary>Information about a single file in an archive (Rust `ArchiveEntry`).</summary>
internal readonly record struct ArchiveFileEntry(string Path, ulong Size, bool IsDir);

/// <summary>Archive metadata extracted from an archive file (Rust `ArchiveMetadata`).</summary>
internal sealed class ArchiveInfo
{
    public string Format { get; set; } = "";
    public List<ArchiveFileEntry> FileList { get; set; } = new();
    public int FileCount { get; set; }
    public ulong TotalSize { get; set; }
}

/// <summary>What an archive read pass produces.</summary>
/// <remarks>
/// <see cref="FileBytes"/> reads each entry when it is reached, so it can be walked once, and
/// <see cref="TextContents"/> is complete only after that.
///
/// <see cref="TextContents"/> and <see cref="FileBytes"/> preserve the archive's
/// stored order (a <see cref="List{T}"/> of key/value pairs) rather than a hash map;
/// the Rust source uses an <c>AHashMap</c> whose iteration order is nondeterministic,
/// so byte-exact <c>plain</c>/<c>json</c> parity on multi-text-file archives is not
/// achievable — see PORT_NOTES.
/// </remarks>
internal sealed class ArchiveReadResult
{
    public ArchiveInfo Info { get; set; } = new();
    public List<KeyValuePair<string, string>> TextContents { get; set; } = new();
    public IEnumerable<KeyValuePair<string, byte[]>> FileBytes { get; set; } = Array.Empty<KeyValuePair<string, byte[]>>();

    /// <summary>Entries the listing names whose content could not be read. Complete after the walk as well.</summary>
    public List<string> Unreadable { get; } = new();

    /// <summary>Bounds <see cref="TextContents"/>, which goes into the archive's own text.</summary>
    public SecurityBudget Text { get; init; } = new(new SecurityLimits());

    /// <summary>Add an entry to <see cref="TextContents"/> if its name says it is text.</summary>
    public void AddText(string path, byte[] raw)
    {
        if (ArchiveConstants.IsTextFile(path) && !Text.Stopped) AddText(path, ZipReader.DecodeArchiveText(raw));
    }

    public void AddText(string path, string text)
    {
        text = Text.Fit(text);
        if (text.Length > 0 || !Text.Stopped) TextContents.Add(new(path, text));
    }
}

internal static class ArchiveConstants
{
    /// <summary>The extensions of the members whose text the archive's own document carries (<c>TEXT_EXTENSIONS</c>).</summary>
    public static readonly string[] TextExtensions =
    {
        ".txt", ".md", ".markdown", ".json", ".jsonl", ".ndjson", ".xml", ".html", ".htm", ".csv", ".tsv", ".log",
        ".yaml", ".yml", ".toml", ".ini", ".cfg", ".conf", ".properties", ".env", ".rst", ".adoc", ".tex", ".sql",
        ".rs", ".py", ".js", ".mjs", ".cjs", ".ts", ".tsx", ".jsx", ".go", ".java", ".kt", ".rb", ".php", ".c", ".h",
        ".cpp", ".cc", ".hpp", ".cs", ".swift", ".sh", ".bash", ".zsh", ".ps1", ".css", ".scss", ".less", ".svg",
        ".gitignore",
    };

    public static bool IsTextFile(string path)
    {
        string lower = path.ToLowerInvariant();
        foreach (var ext in TextExtensions)
            if (lower.EndsWith(ext, StringComparison.Ordinal))
                return true;
        return false;
    }
}
