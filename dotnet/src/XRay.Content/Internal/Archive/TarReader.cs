// Ported from Rust `crates/xberg/src/extraction/archive/tar.rs` (the Rust code delegates
// to the `tar` crate; here we parse the ustar/GNU header format directly).

using System.Text;
using XRay.Content.Core;

namespace XRay.Content.Internal.Archive;

internal static class TarReader
{
    private const int BlockSize = 512;

    /// <summary>Read metadata, text contents and raw bytes from a (uncompressed) TAR archive.</summary>
    /// <param name="alreadyCharged">Whether the archive's own bytes were decompressed under the budget, so that
    /// its members are not charged a second time.</param>
    public static ArchiveReadResult Read(byte[] bytes, ArchiveBudget budget, bool alreadyCharged = false)
    {
        var result = new ArchiveReadResult { Info = { Format = "TAR" } };
        ulong totalSize = 0;
        long offset = 0;
        string? pendingName = null;
        ulong? pendingSize = null;

        while (offset + BlockSize <= bytes.Length)
        {
            Cancel.ThrowIfRequested();
            int header = (int)offset;
            // A block of all zeros marks the end of the archive.
            if (IsZeroBlock(bytes, header)) break;
            if (!ChecksumMatches(bytes, header))
                throw new InvalidDataException("Failed to read TAR entry: header checksum mismatch");

            char typeFlag = (char)bytes[header + 156];
            ulong size = ParseNumber(bytes, header + 124, 12);
            if (typeFlag is not ('L' or 'K' or 'x' or 'g') && pendingSize is { } paxSize) size = paxSize;

            long dataOffset = offset + BlockSize;
            ulong available = (ulong)(bytes.Length - dataOffset);
            int length = (int)Math.Min(size, available);
            // A size past the end of the archive ends it: there is nothing after the member.
            offset = size > available ? bytes.Length : dataOffset + (long)((size + BlockSize - 1) / BlockSize * BlockSize);

            // GNU long name: the next entry's path is this entry's data.
            if (typeFlag == 'L') { pendingName = ReadString(bytes, (int)dataOffset, length); continue; }
            if (typeFlag is 'K' or 'g') continue;
            if (typeFlag == 'x')
            {
                foreach (var (key, value) in PaxRecords(bytes.AsSpan((int)dataOffset, length)))
                {
                    if (key == "path") pendingName = value;
                    else if (key == "size" && ulong.TryParse(value, out ulong parsed)) pendingSize = parsed;
                }
                continue;
            }

            string rawName = ReadString(bytes, header, 100);
            // GNU tar writes other fields where ustar has the prefix.
            string prefix = bytes[header + 262] == 0 ? ReadString(bytes, header + 345, 155) : "";
            string path = pendingName ?? (prefix.Length > 0 ? prefix + "/" + rawName : rawName);
            pendingName = null;
            pendingSize = null;

            bool isDir = typeFlag == '5' || path.EndsWith('/');
            if (!isDir) totalSize += size;
            result.Info.FileList.Add(new ArchiveFileEntry(path, size, isDir));
            if (result.Info.FileList.Count > budget.Limits.MaxFilesInArchive)
                throw new ValidationException(
                    $"TAR archive has too many files: {result.Info.FileList.Count} (max: {budget.Limits.MaxFilesInArchive})");
            if (totalSize < size || totalSize > (ulong)budget.Limits.MaxArchiveSize)
                throw new ValidationException(
                    $"TAR archive total uncompressed size exceeds limit: {totalSize} bytes (max: {budget.Limits.MaxArchiveSize} bytes)");
            if (isDir) continue;

            if (size > available) { result.Unreadable.Add(path); continue; }
            if (!alreadyCharged) budget.Charge(size, path);
            result.AddMember(path, bytes.AsSpan((int)dataOffset, length).ToArray(), budget);
        }

        if (result.Info.FileList.Count == 0)
            throw new InvalidDataException("Failed to read TAR archive: no entries");

        result.Info.FileCount = result.Info.FileList.Count;
        result.Info.TotalSize = totalSize;
        return result;
    }

    /// <summary>The records of a pax extended header: <c>length key=value\n</c>, the length counting the whole record.</summary>
    private static List<(string Key, string Value)> PaxRecords(ReadOnlySpan<byte> data)
    {
        var records = new List<(string, string)>();
        while (!data.IsEmpty)
        {
            int space = data.IndexOf((byte)' ');
            if (space <= 0 || !int.TryParse(Encoding.ASCII.GetString(data[..space]), out int length)
                || length <= space + 1 || length > data.Length) break;
            var record = data[(space + 1)..length].TrimEnd((byte)'\n');
            int equals = record.IndexOf((byte)'=');
            if (equals > 0) records.Add((Encoding.UTF8.GetString(record[..equals]), Encoding.UTF8.GetString(record[(equals + 1)..])));
            data = data[length..];
        }
        return records;
    }

    /// <summary>The sum of the header's bytes, its own field read as spaces, signed or unsigned as old tars wrote it.</summary>
    private static bool ChecksumMatches(byte[] b, int offset)
    {
        long unsigned = 0, signed = 0;
        for (int i = 0; i < BlockSize; i++)
        {
            byte value = i is >= 148 and < 156 ? (byte)' ' : b[offset + i];
            unsigned += value;
            signed += (sbyte)value;
        }
        long stored = (long)ParseNumber(b, offset + 148, 8);
        return stored == unsigned || stored == signed;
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

    /// <summary>An octal field, or GNU's big-endian binary form when its first bit is set.</summary>
    private static ulong ParseNumber(byte[] b, int offset, int len)
    {
        ulong value = 0;
        if ((b[offset] & 0x80) != 0)
        {
            for (int i = len - 8; i < len; i++) value = value << 8 | b[offset + i];
            return value;
        }
        for (int i = 0; i < len; i++)
        {
            byte c = b[offset + i];
            if (c is >= (byte)'0' and <= (byte)'7') value = value * 8 + (ulong)(c - (byte)'0');
            else if (value > 0 && c is 0 or (byte)' ') break;
        }
        return value;
    }
}
