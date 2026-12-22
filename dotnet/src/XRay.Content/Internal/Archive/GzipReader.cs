// Ported from Rust `crates/xberg/src/extraction/archive/gzip.rs`.
// Gzip decompression + embedded-TAR detection (.tar.gz delegates to the TAR reader).

using System.IO.Compression;
using System.Text;

namespace XRay.Content.Internal.Archive;

internal static class GzipReader
{
    /// <summary>Decompress a gzip stream and extract metadata/text/bytes. If the decompressed
    /// payload is a TAR archive, delegates to <see cref="TarReader"/>; Rust keeps the outer
    /// "GZIP" format label for .tar.gz, so we do too.</summary>
    public static ArchiveReadResult Read(byte[] bytes, ArchiveBudget budget)
    {
        string filename = ReadGzipFilename(bytes) ?? "compressed_content";
        byte[] decompressed;
        using (var input = new MemoryStream(bytes, writable: false))
        using (var gzip = new GZipStream(input, CompressionMode.Decompress))
            decompressed = budget.Read(gzip, filename);

        if (TarReader.IsTarArchive(decompressed))
        {
            var tar = TarReader.Read(decompressed, budget, alreadyCharged: true);
            tar.Info.Format = "GZIP";
            return tar;
        }

        ulong size = (ulong)decompressed.Length;

        var result = new ArchiveReadResult
        {
            Info = new ArchiveInfo
            {
                Format = "GZIP",
                FileList = { new ArchiveFileEntry(filename, size, false) },
                FileCount = 1,
                TotalSize = size,
            },
        };
        result.FileBytes.Add(new KeyValuePair<string, byte[]>(filename, decompressed));

        string? text = ZipReader.TryDecodeUtf8(decompressed);
        if (text is not null)
            result.AddText(filename, text, budget);

        return result;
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
