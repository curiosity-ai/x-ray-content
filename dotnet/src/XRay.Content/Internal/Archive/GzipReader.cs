// Ported from Rust `crates/xberg/src/extraction/archive/gzip.rs`.
// Gzip decompression + embedded-TAR detection (.tar.gz delegates to the TAR reader).

using System.IO.Compression;
using System.Text;
using XRay.Content.Core;

namespace XRay.Content.Internal.Archive;

internal static class GzipReader
{
    /// <summary>Decompress a gzip stream and extract metadata/text/bytes. If the decompressed
    /// payload is a TAR archive, delegates to <see cref="TarReader"/>; Rust keeps the outer
    /// "GZIP" format label for .tar.gz, so we do too.</summary>
    /// <remarks>
    /// Past the size limit the start of the payload is kept, with a warning; upstream refuses the file.
    /// The ratio limit is not applied: a gzip holds one file, and a log of a few megabytes compresses
    /// better than that limit allows.
    /// </remarks>
    public static ArchiveReadResult Read(byte[] bytes, ArchiveBudget budget, SecurityLimits? limits)
    {
        string filename = ReadGzipFilename(bytes) ?? "compressed_content";
        byte[] decompressed = Decompress(bytes, filename, budget, out bool cut);

        if (TarReader.IsTarArchive(decompressed))
        {
            var tar = TarReader.Read(decompressed, budget, limits);
            tar.Info.Format = "GZIP";
            return tar;
        }

        ulong size = (ulong)decompressed.Length;
        budget.TryTakeFile(1);
        var result = new ArchiveReadResult
        {
            Info = new ArchiveInfo
            {
                Format = "GZIP",
                FileList = { new ArchiveFileEntry(filename, size, false) },
                FileCount = 1,
                TotalSize = size,
            },
            Text = new SecurityBudget(limits ?? new SecurityLimits()),
        };
        result.FileBytes = new[] { new KeyValuePair<string, byte[]>(filename, decompressed) };

        // The cut may have gone through a character, which is no reason to call the text binary.
        string? text = ZipReader.TryDecodeUtf8(cut ? WholeCharacters(decompressed) : decompressed);
        if (text is not null) result.AddText(filename, text);

        return result;
    }

    private static ReadOnlySpan<byte> WholeCharacters(byte[] data)
    {
        // The last lead byte, if the sequence it opens is longer than what follows it.
        for (int back = 1; back <= Math.Min(3, data.Length); back++)
        {
            byte b = data[^back];
            if ((b & 0xC0) == 0x80) continue;
            int needed = b >= 0xF0 ? 4 : b >= 0xE0 ? 3 : b >= 0xC0 ? 2 : 1;
            return needed > back ? data.AsSpan(0, data.Length - back) : data;
        }
        return data;
    }

    /// <summary>
    /// Decompress up to what the size limit leaves, so a few kilobytes of gzip cannot inflate to
    /// gigabytes; cancellable between chunks.
    /// </summary>
    private static byte[] Decompress(byte[] bytes, string filename, ArchiveBudget budget, out bool cut)
    {
        using var input = new MemoryStream(bytes, writable: false);
        using var gz = new GZipStream(input, CompressionMode.Decompress);
        // The trailer has the size, modulo 4 GiB and of the last member only: a hint and no more.
        long declared = bytes.Length >= 4 ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(bytes.Length - 4)) : 0;
        cut = !ArchiveBudget.ReadBounded(
            gz, budget.BytesLeft, ArchiveBudget.SizeHint(declared, bytes.Length), out byte[] data);
        budget.Charge(data.Length);
        if (cut) budget.NoteCut(filename, data.Length);
        return data;
    }

    /// <summary>Extract the original filename from the gzip header (FNAME flag), if present.</summary>
    private static string? ReadGzipFilename(byte[] b)
    {
        // Header: ID1 ID2 CM FLG MTIME(4) XFL OS, then optional fields.
        if (b.Length < 10 || b[0] != 0x1F || b[1] != 0x8B) return null;
        byte flg = b[3];
        int pos = 10;

        const int FEXTRA = 1 << 2, FNAME = 1 << 3, FCOMMENT = 1 << 4, FHCRC = 1 << 1;

        if ((flg & FEXTRA) != 0)
        {
            if (pos + 2 > b.Length) return null;
            int xlen = b[pos] | (b[pos + 1] << 8);
            pos += 2 + xlen;
        }
        if ((flg & FNAME) != 0)
        {
            int start = pos;
            while (pos < b.Length && b[pos] != 0) pos++;
            if (pos > start && pos <= b.Length)
                return Encoding.UTF8.GetString(b, start, pos - start);
        }
        _ = FCOMMENT; _ = FHCRC;
        return null;
    }
}
