// Ported from Rust `crates/xberg/src/extraction/archive/zip.rs`.
// ZIP metadata + text/byte extraction via System.IO.Compression.

using System.IO.Compression;
using System.Text;
using XRay.Content.Core;

namespace XRay.Content.Internal.Archive;

internal static class ZipReader
{
    /// <summary>List a ZIP archive, and read its entries one at a time as the result is walked.</summary>
    /// <remarks>
    /// One at a time because the limit on them all together is 2 GiB. An entry over a limit is left out
    /// with a warning (see <see cref="ArchiveBudget"/>); upstream refuses the archive on what its
    /// directory declares.
    /// </remarks>
    public static ArchiveReadResult Read(byte[] bytes, ArchiveBudget budget, SecurityLimits? limits)
    {
        var result = new ArchiveReadResult { Info = { Format = "ZIP" }, Text = new SecurityBudget(limits ?? new SecurityLimits()) };
        using (var archive = Open(bytes))
        {
            bool listing = true;
            int index = 0;
            foreach (var entry in archive.Entries)
            {
                Cancel.Every(index++, 0xFF);
                bool isDir = IsDirectory(entry);
                ulong size = isDir ? 0 : (ulong)entry.Length;
                result.Info.TotalSize += size;
                listing = listing && budget.TryTakeFile(archive.Entries.Count);
                if (listing) result.Info.FileList.Add(new ArchiveFileEntry(entry.FullName, size, isDir));
            }
            result.Info.FileCount = archive.Entries.Count;
        }
        result.FileBytes = ReadEntries(bytes, result, budget);
        return result;
    }

    private static IEnumerable<KeyValuePair<string, byte[]>> ReadEntries(
        byte[] bytes, ArchiveReadResult result, ArchiveBudget budget)
    {
        using var archive = Open(bytes);
        foreach (var entry in archive.Entries.Take(result.Info.FileList.Count))
        {
            Cancel.ThrowIfRequested();
            if (IsDirectory(entry)) continue;
            string path = entry.FullName;
            if (budget.IsSuspicious(path, entry.CompressedLength, entry.Length)) continue;
            if (entry.Length > budget.BytesLeft)
            {
                budget.NoteTooLarge(path);
                continue;
            }

            byte[] raw;
            using (var stream = entry.Open())
            {
                bool whole = ArchiveBudget.ReadBounded(stream, budget.BytesLeft,
                    ArchiveBudget.SizeHint(entry.Length, entry.CompressedLength), out raw);
                budget.Charge(raw.Length);
                if (!whole)
                {
                    budget.NoteTooLarge(path);
                    continue;
                }
            }
            result.AddText(path, raw);
            yield return new(path, raw);
        }
    }

    private static ZipArchive Open(byte[] bytes) =>
        new(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);

    private static bool IsDirectory(ZipArchiveEntry entry) => entry.FullName.EndsWith('/');

    /// <summary>Decode as UTF-8, returning null when the bytes are not valid UTF-8
    /// (mirrors Rust `read_to_string`/`String::from_utf8` which reject invalid UTF-8).</summary>
    internal static string? TryDecodeUtf8(ReadOnlySpan<byte> data)
    {
        try
        {
            var enc = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            return enc.GetString(data);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>
    /// Port of `decode_archive_text`. A member that reaches here has already been judged
    /// textual by its extension, so failing to decode it is not grounds for dropping it —
    /// the bytes are substituted and the member still appears.
    /// </summary>
    internal static string DecodeArchiveText(byte[] data)
    {
        string text = TryDecodeUtf8(data) ?? Encoding.UTF8.GetString(data);
        return text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;
    }
}
