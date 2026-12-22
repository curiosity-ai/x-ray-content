// Ported from Rust `crates/xberg/src/extraction/archive/tar.rs` (the Rust code delegates
// to the `tar` crate; here we parse the ustar/GNU header format directly).

using System.Text;
using XRay.Content.Core;

namespace XRay.Content.Internal.Archive;

internal static class TarReader
{
    private const int BlockSize = 512;

    /// <summary>
    /// List an (uncompressed) TAR archive, and copy its entries out one at a time as the result is walked.
    /// </summary>
    /// <remarks>
    /// Entries are slices of a file that is in memory already, so there is no compression ratio, and
    /// their size is held against the limit here alone and not taken from what other archives share: a
    /// <c>.tar.gz</c> would pay for the same bytes twice.
    /// </remarks>
    public static ArchiveReadResult Read(byte[] bytes, ArchiveBudget budget, SecurityLimits? limits)
    {
        limits ??= new SecurityLimits();
        var result = new ArchiveReadResult { Info = { Format = "TAR" }, Text = new SecurityBudget(limits) };
        var entries = Scan(bytes);
        if (entries.Count == 0) throw new InvalidDataException("Failed to read TAR archive: no entries");

        foreach (var entry in entries)
            if (!entry.IsDir) result.Info.TotalSize += entry.Size;
        foreach (var entry in entries)
        {
            if (!budget.TryTakeFile(entries.Count)) break;
            result.Info.FileList.Add(new ArchiveFileEntry(entry.Path, entry.Size, entry.IsDir));
        }
        result.Info.FileCount = entries.Count;
        result.FileBytes = ReadEntries(bytes, entries.Take(result.Info.FileList.Count), result, budget, limits.MaxArchiveSize);
        return result;
    }

    private readonly record struct TarEntry(string Path, ulong Size, bool IsDir, int DataOffset);

    private static List<TarEntry> Scan(byte[] bytes)
    {
        var entries = new List<TarEntry>();
        long offset = 0;
        string? pendingLongName = null;

        while (offset + BlockSize <= bytes.Length)
        {
            Cancel.ThrowIfRequested();
            int header = (int)offset;
            // A block of all zeros marks the end of the archive.
            if (IsZeroBlock(bytes, header))
                break;

            string rawName = ReadString(bytes, header, 100);
            string prefix = ReadString(bytes, header + 345, 155);
            char typeFlag = (char)bytes[header + 156];
            ulong size = ParseOctal(bytes, header + 124, 12);

            // Twelve octal digits are 64 GiB, more than an int holds.
            int dataOffset = header + BlockSize;
            offset = dataOffset + (long)((size + BlockSize - 1) / BlockSize) * BlockSize;

            // GNU long-name entry: the following entry's real path is this block's data.
            if (typeFlag == 'L')
            {
                pendingLongName = ReadString(bytes, dataOffset, (int)Math.Min(size, (ulong)(bytes.Length - dataOffset)));
                continue;
            }
            // Pax extended headers / global headers: skip (path resolution not needed here).
            if (typeFlag == 'x' || typeFlag == 'g')
                continue;

            string path = pendingLongName ?? (prefix.Length > 0 ? prefix + "/" + rawName : rawName);
            pendingLongName = null;

            bool isDir = typeFlag == '5' || path.EndsWith("/", StringComparison.Ordinal);
            entries.Add(new TarEntry(path, size, isDir, dataOffset));
        }
        return entries;
    }

    private static IEnumerable<KeyValuePair<string, byte[]>> ReadEntries(
        byte[] bytes, IEnumerable<TarEntry> entries, ArchiveReadResult result, ArchiveBudget budget, long maxBytes)
    {
        long left = maxBytes;
        foreach (var entry in entries)
        {
            Cancel.ThrowIfRequested();
            if (entry.IsDir) continue;
            if (entry.Size == 0 || entry.Size > (ulong)(bytes.Length - entry.DataOffset))
            {
                yield return new(entry.Path, Array.Empty<byte>());
                continue;
            }
            if ((long)entry.Size > left)
            {
                budget.NoteTooLarge(entry.Path);
                continue;
            }
            left -= (long)entry.Size;
            byte[] data = bytes.AsSpan(entry.DataOffset, (int)entry.Size).ToArray();
            result.AddText(entry.Path, data);
            yield return new(entry.Path, data);
        }
    }

    /// <summary>Detects a TAR archive by the "ustar" magic at offset 257.</summary>
    public static bool IsTarArchive(byte[] data) =>
        data.Length > 262
        && data[257] == (byte)'u' && data[258] == (byte)'s' && data[259] == (byte)'t'
        && data[260] == (byte)'a' && data[261] == (byte)'r';

    private static bool IsZeroBlock(byte[] b, int offset)
    {
        for (int i = 0; i < BlockSize; i++)
            if (b[offset + i] != 0) return false;
        return true;
    }

    private static string ReadString(byte[] b, int offset, int len)
    {
        int end = offset;
        int limit = offset + len;
        while (end < limit && b[end] != 0) end++;
        return Encoding.UTF8.GetString(b, offset, end - offset);
    }

    private static ulong ParseOctal(byte[] b, int offset, int len)
    {
        ulong value = 0;
        for (int i = 0; i < len; i++)
        {
            byte c = b[offset + i];
            if (c == 0 || c == (byte)' ') continue;
            if (c < (byte)'0' || c > (byte)'7') continue;
            value = value * 8 + (ulong)(c - (byte)'0');
        }
        return value;
    }
}
