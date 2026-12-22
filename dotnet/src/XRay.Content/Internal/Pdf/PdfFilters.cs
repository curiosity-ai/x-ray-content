// PDF stream filters (ISO 32000-1 §7.4): Flate, LZW, ASCIIHex, ASCII85, RunLength,
// plus PNG/TIFF predictors. Pure managed.
using System.IO.Compression;

namespace XRay.Content.Internal.Pdf;

public static class PdfFilters
{
    // What one stream, and all of them together, may expand to. Up to the cap a high ratio is allowed, and below
    // the floor any: a small stream of repeated operators compresses very well. Past the cap only a ratio
    // that ordinary drawing reaches is, so that large output takes a large file: a real page of a scatter plot
    // stores 194 MB of operators in 24 MB.
    private const long MaxRatio = 200;
    private const long OrdinaryRatio = 20;
    private const long MaxArrayBytes = 1024L * 1024 * 1024;
    private const long MinStreamBytes = 32L * 1024 * 1024;
    private const long MaxStreamBytes = 128L * 1024 * 1024;
    internal const long MinDocumentBytes = 256L * 1024 * 1024;
    internal const long MaxDocumentBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>More filters than this on one stream is not a document, it is work to be done.</summary>
    private const int MaxFilters = 16;

    internal static long ExpansionCeiling(long stored, long floor, long cap) =>
        Math.Max(Math.Clamp(stored * MaxRatio, floor, cap), stored * OrdinaryRatio);

    /// <summary>The most one decoded stream, or the joined content of one page, may hold.</summary>
    internal static long StreamCeiling(long stored) =>
        Math.Max(stored, Math.Min(ExpansionCeiling(stored, MinStreamBytes, MaxStreamBytes), MaxArrayBytes));

    /// <summary>
    /// Decode a stream's raw data by applying its /Filter chain. A stream that expands past its ceiling
    /// yields no data, like one that is corrupt, and is counted in <see cref="PdfDocument.SkippedStreams"/>.
    /// </summary>
    public static byte[] Decode(PdfStream stream, PdfDocument doc)
    {
        try
        {
            // Stored bytes are already in memory: only what a filter makes of them needs a ceiling.
            byte[] data = Decode(stream, doc, StreamCeiling(stream.RawData.LongLength));
            if (ReferenceEquals(data, stream.RawData) || doc.ChargeDecoded(stream, data.LongLength)) return data;
        }
        catch (Core.SecurityException) { }
        doc.SkippedStreams++;
        return Array.Empty<byte>();
    }

    /// <summary>
    /// Decode a stream, stopping with a <see cref="Core.SecurityException"/> as soon as a filter
    /// would produce more than <paramref name="maxBytes"/>: the guard against a few kilobytes that
    /// inflate to gigabytes.
    /// </summary>
    public static byte[] Decode(PdfStream stream, PdfDocument doc, long maxBytes)
    {
        byte[] data = stream.RawData;
        var filters = GetNameList(stream.Dict.Get("Filter") ?? stream.Dict.Get("F"), doc);
        if (filters.Count == 0)
        {
            if (data.LongLength > maxBytes) throw Core.SecurityException.ContentTooLarge(data.LongLength, maxBytes);
            return data;
        }
        if (filters.Count > MaxFilters) throw Core.SecurityException.NestingTooDeep(filters.Count, MaxFilters);
        var parms = GetDictList(stream.Dict.Get("DecodeParms") ?? stream.Dict.Get("DP"), doc, filters.Count);

        for (int i = 0; i < filters.Count; i++)
        {
            string f = filters[i];
            PdfDict? parm = i < parms.Count ? parms[i] : null;
            data = f switch
            {
                "FlateDecode" or "Fl" => ApplyPredictor(Inflate(data, maxBytes), parm, doc),
                "LZWDecode" or "LZW" => ApplyPredictor(LzwDecode(data, EarlyChange(parm, doc), maxBytes), parm, doc),
                "ASCIIHexDecode" or "AHx" => AsciiHexDecode(data),
                "ASCII85Decode" or "A85" => Ascii85Decode(data, maxBytes),
                "RunLengthDecode" or "RL" => RunLengthDecode(data, maxBytes),
                // Image filters (DCT/CCITT/JBIG2/JPX) are not decoded for text; return as-is.
                _ => data,
            };
            if (data.LongLength > maxBytes)
                throw Core.SecurityException.ContentTooLarge(data.LongLength, maxBytes);
        }
        return data;
    }

    private static List<string> GetNameList(PdfObject? o, PdfDocument doc)
    {
        o = doc.Resolve(o);
        var list = new List<string>();
        if (o is PdfName n) list.Add(n.Value);
        else if (o is PdfArray a)
            foreach (var it in a.Items)
                if (doc.Resolve(it) is PdfName nn) list.Add(nn.Value);
        return list;
    }

    private static List<PdfDict?> GetDictList(PdfObject? o, PdfDocument doc, int count)
    {
        o = doc.Resolve(o);
        var list = new List<PdfDict?>();
        if (o is PdfArray a)
            foreach (var it in a.Items) list.Add(doc.Resolve(it).AsDict());
        else if (o is PdfDict) list.Add(o.AsDict());
        else if (o is PdfNull || o is null) { }
        return list;
    }

    private static bool EarlyChange(PdfDict? parm, PdfDocument doc)
    {
        if (parm == null) return true;
        var ec = doc.Resolve(parm.Get("EarlyChange")).AsLong();
        return ec != 0;
    }

    public static byte[] Inflate(byte[] data) => Inflate(data, long.MaxValue);

    public static byte[] Inflate(byte[] data, long maxBytes)
    {
        // zlib stream: skip 2-byte header if present.
        int offset = 0;
        if (data.Length >= 2)
        {
            int cmf = data[0], flg = data[1];
            if ((cmf & 0x0F) == 8 && ((cmf << 8 | flg) % 31) == 0) offset = 2;
        }
        try
        {
            using var input = new MemoryStream(data, offset, data.Length - offset);
            using var ds = new DeflateStream(input, CompressionMode.Decompress);
            return ReadBounded(ds, maxBytes);
        }
        catch (Exception e) when (Cancel.NotCancelling && e is not Core.SecurityException)
        {
            // Retry raw (no header skip) as a fallback.
            try
            {
                using var input = new MemoryStream(data);
                using var ds = new DeflateStream(input, CompressionMode.Decompress);
                return ReadBounded(ds, maxBytes);
            }
            catch (Exception e2) when (Cancel.NotCancelling && e2 is not Core.SecurityException) { return Array.Empty<byte>(); }
        }
    }

    /// <summary>
    /// The whole of <paramref name="source"/>, giving up past <paramref name="maxBytes"/> and
    /// noticing a cancellation between chunks, so inflating a huge stream is neither unbounded nor
    /// uninterruptible. It grows in rented memory: a document has thousands of small streams.
    /// </summary>
    private static byte[] ReadBounded(Stream source, long maxBytes)
    {
        const int chunk = 81920;
        var pool = System.Buffers.ArrayPool<byte>.Shared;
        byte[] buffer = pool.Rent(chunk);
        int length = 0;
        try
        {
            int read;
            while ((read = source.Read(buffer, length, Math.Min(chunk, buffer.Length - length))) > 0)
            {
                Cancel.ThrowIfRequested();
                length += read;
                if (length > maxBytes) throw Core.SecurityException.ContentTooLarge(length, maxBytes);
                if (length < buffer.Length) continue;
                byte[] larger = pool.Rent((int)Math.Min((long)length * 2, Array.MaxLength));
                buffer.AsSpan(0, length).CopyTo(larger);
                pool.Return(buffer);
                buffer = larger;
            }
            return buffer.AsSpan(0, length).ToArray();
        }
        finally { pool.Return(buffer); }
    }

    private static byte[] ApplyPredictor(byte[] data, PdfDict? parm, PdfDocument doc)
    {
        if (parm == null) return data;
        int predictor = (int)(doc.Resolve(parm.Get("Predictor")).AsLong() ?? 1);
        if (predictor <= 1) return data;
        int colors = (int)(doc.Resolve(parm.Get("Colors")).AsLong() ?? 1);
        int bpc = (int)(doc.Resolve(parm.Get("BitsPerComponent")).AsLong() ?? 8);
        int columns = (int)(doc.Resolve(parm.Get("Columns")).AsLong() ?? 1);
        if (colors <= 0 || bpc is <= 0 or > 32 || columns <= 0 || data.Length == 0) return data;
        // A row is never longer than the data there is, whatever /Columns and /Colors say.
        long rowBits = Math.Min((long)colors * bpc, int.MaxValue) * columns;
        int rowLen = (int)Math.Min((rowBits + 7) / 8, data.Length);
        int bytesPerPixel = (int)Math.Min(((long)colors * bpc + 7) / 8, rowLen);

        if (predictor == 2)
        {
            // TIFF predictor 2 (only handle 8-bit).
            if (bpc == 8)
            {
                var outp = (byte[])data.Clone();
                for (int r = 0; r + rowLen <= outp.Length; r += rowLen)
                    for (int i = bytesPerPixel; i < rowLen; i++)
                        outp[r + i] = (byte)(outp[r + i] + outp[r + i - bytesPerPixel]);
                return outp;
            }
            return data;
        }

        // PNG predictors (>=10): each row prefixed by a filter-type byte.
        var result = new List<byte>(data.Length);
        byte[] prev = new byte[rowLen];
        int pos = 0;
        int rowTick = 0;
        while (pos + 1 + rowLen <= data.Length + rowLen && pos < data.Length)
        {
            Cancel.Every(rowTick++, 0x3FF);
            int ft = data[pos++];
            int avail = Math.Min(rowLen, data.Length - pos);
            if (avail <= 0) break;
            byte[] cur = new byte[rowLen];
            Array.Copy(data, pos, cur, 0, avail);
            pos += avail;
            for (int i = 0; i < rowLen; i++)
            {
                int a = i >= bytesPerPixel ? cur[i - bytesPerPixel] : 0;
                int b = prev[i];
                int c = i >= bytesPerPixel ? prev[i - bytesPerPixel] : 0;
                int x = cur[i];
                int val = ft switch
                {
                    0 => x,
                    1 => x + a,
                    2 => x + b,
                    3 => x + (a + b) / 2,
                    4 => x + Paeth(a, b, c),
                    _ => x,
                };
                cur[i] = (byte)(val & 0xFF);
            }
            result.AddRange(cur);
            prev = cur;
        }
        return result.ToArray();
    }

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        return pb <= pc ? b : c;
    }

    private static void EnsureWithin(long size, long maxBytes)
    {
        if (size > maxBytes) throw Core.SecurityException.ContentTooLarge(size, maxBytes);
    }

    /// <summary>Codes are at most 12 bits, so nothing can name an entry past this one.</summary>
    private const int MaxLzwCodes = 4096;

    public static byte[] LzwDecode(byte[] data, bool earlyChange, long maxBytes = long.MaxValue)
    {
        var outp = new List<byte>();
        var table = new List<byte[]>(4096);
        void Reset()
        {
            table.Clear();
            for (int i = 0; i < 256; i++) table.Add(new[] { (byte)i });
            table.Add(Array.Empty<byte>()); // 256 clear
            table.Add(Array.Empty<byte>()); // 257 eod
        }
        Reset();
        int codeWidth = 9;
        int bitBuffer = 0, bitCount = 0;
        int pos = 0;
        byte[]? prev = null;
        int ec = earlyChange ? 1 : 0;

        int cancelTick = 0;
        while (pos < data.Length || bitCount >= codeWidth)
        {
            Cancel.Every(cancelTick++, 0xFFFF);
            while (bitCount < codeWidth && pos < data.Length)
            {
                bitBuffer = (bitBuffer << 8) | data[pos++];
                bitCount += 8;
            }
            if (bitCount < codeWidth) break;
            int code = (bitBuffer >> (bitCount - codeWidth)) & ((1 << codeWidth) - 1);
            bitCount -= codeWidth;

            if (code == 256) { Reset(); codeWidth = 9; prev = null; continue; }
            if (code == 257) break;

            byte[] entry;
            if (code < table.Count) entry = table[code];
            else if (prev != null) { entry = new byte[prev.Length + 1]; Array.Copy(prev, entry, prev.Length); entry[prev.Length] = prev[0]; }
            else break;

            EnsureWithin((long)outp.Count + entry.Length, maxBytes);
            outp.AddRange(entry);
            if (prev != null && table.Count < MaxLzwCodes)
            {
                var newEntry = new byte[prev.Length + 1];
                Array.Copy(prev, newEntry, prev.Length);
                newEntry[prev.Length] = entry[0];
                table.Add(newEntry);
            }
            prev = entry;

            if (table.Count + ec >= (1 << codeWidth) && codeWidth < 12) codeWidth++;
        }
        return outp.ToArray();
    }

    public static byte[] AsciiHexDecode(byte[] data)
    {
        var outp = new List<byte>();
        int hi = -1;
        foreach (byte b in data)
        {
            if (b == (byte)'>') break;
            int v;
            if (b >= (byte)'0' && b <= (byte)'9') v = b - (byte)'0';
            else if (b >= (byte)'a' && b <= (byte)'f') v = b - (byte)'a' + 10;
            else if (b >= (byte)'A' && b <= (byte)'F') v = b - (byte)'A' + 10;
            else continue;
            if (hi < 0) hi = v;
            else { outp.Add((byte)((hi << 4) | v)); hi = -1; }
        }
        if (hi >= 0) outp.Add((byte)(hi << 4));
        return outp.ToArray();
    }

    public static byte[] Ascii85Decode(byte[] data, long maxBytes = long.MaxValue)
    {
        var outp = new List<byte>();
        var tuple = new int[5];
        int count = 0;
        int i = 0;
        // Skip optional <~ prefix.
        if (data.Length >= 2 && data[0] == (byte)'<' && data[1] == (byte)'~') i = 2;
        for (; i < data.Length; i++)
        {
            EnsureWithin(outp.Count, maxBytes);
            byte b = data[i];
            if (b == (byte)'~') break;
            if (b == (byte)'z' && count == 0) { outp.Add(0); outp.Add(0); outp.Add(0); outp.Add(0); continue; }
            if (b < (byte)'!' || b > (byte)'u') continue; // whitespace/other
            tuple[count++] = b - (byte)'!';
            if (count == 5)
            {
                long val = 0;
                for (int k = 0; k < 5; k++) val = val * 85 + tuple[k];
                outp.Add((byte)(val >> 24));
                outp.Add((byte)(val >> 16));
                outp.Add((byte)(val >> 8));
                outp.Add((byte)val);
                count = 0;
            }
        }
        if (count > 0)
        {
            for (int k = count; k < 5; k++) tuple[k] = 84;
            long val = 0;
            for (int k = 0; k < 5; k++) val = val * 85 + tuple[k];
            for (int k = 0; k < count - 1; k++) outp.Add((byte)(val >> (24 - k * 8)));
        }
        return outp.ToArray();
    }

    public static byte[] RunLengthDecode(byte[] data, long maxBytes = long.MaxValue)
    {
        var outp = new List<byte>();
        int i = 0;
        int runTick = 0;
        while (i < data.Length)
        {
            Cancel.Every(runTick++, 0xFFFF);
            EnsureWithin(outp.Count, maxBytes);
            int len = data[i++];
            if (len == 128) break;
            if (len < 128)
            {
                for (int k = 0; k <= len && i < data.Length; k++) outp.Add(data[i++]);
            }
            else
            {
                if (i >= data.Length) break;
                byte val = data[i++];
                for (int k = 0; k < 257 - len; k++) outp.Add(val);
            }
        }
        return outp.ToArray();
    }
}
