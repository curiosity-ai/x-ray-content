namespace XRay.Content.Core;

/// <summary>
/// Signatures of the formats that are told apart by more than a fixed prefix. Port of the
/// <c>looks_like_*</c> functions of <c>vendor/xberg/crates/xberg/src/core/mime.rs</c>.
/// </summary>
internal static class MimeSniffers
{
    private const int DxfSniffBytes = 8192;
    private const int StepSniffBytes = 64 * 1024;

    /// <summary>One IGES record: 80 columns, the section letter in the 73rd.</summary>
    internal const int IgesRecord = 80, IgesSectionColumn = 72;

    internal static ReadOnlySpan<byte> BinaryDxfSentinel => "AutoCAD Binary DXF\r\n\x1a\0"u8;
    private static ReadOnlySpan<byte> Bom => [0xEF, 0xBB, 0xBF];
    private static ReadOnlySpan<byte> Blank => " \t\r\n\f"u8;

    /// <summary>File code 9994 and version 1000; the index file shares both, so the first record's number is checked.</summary>
    internal static bool IsShapefile(ReadOnlySpan<byte> b) =>
        b.Length >= 100 && b.StartsWith((ReadOnlySpan<byte>)[0, 0, 0x27, 0x0A])
        && b.Slice(28, 4).SequenceEqual((ReadOnlySpan<byte>)[0xE8, 3, 0, 0])
        && (b.Length < 104 || b.Slice(100, 4).SequenceEqual((ReadOnlySpan<byte>)[0, 0, 0, 1]));

    internal static bool IsDxf(ReadOnlySpan<byte> b) => b.StartsWith(BinaryDxfSentinel) || LooksLikeAsciiDxf(b);

    /// <summary>The group pair <c>0</c> / <c>SECTION</c>, after any <c>999</c> comments.</summary>
    private static bool LooksLikeAsciiDxf(ReadOnlySpan<byte> b)
    {
        var rest = b[..Math.Min(b.Length, DxfSniffBytes)];
        if (rest.StartsWith(Bom)) rest = rest[3..];
        rest = rest.TrimStart(Blank);
        while (NextLine(ref rest, out var code) && NextLine(ref rest, out var value))
        {
            if (code.SequenceEqual("0"u8)) return value.SequenceEqual("SECTION"u8);
            if (!code.SequenceEqual("999"u8)) return false;
        }
        return false;
    }

    private static bool NextLine(ref ReadOnlySpan<byte> rest, out ReadOnlySpan<byte> line)
    {
        line = default;
        if (rest.IsEmpty) return false;
        int end = rest.IndexOfAny((byte)'\n', (byte)'\r');
        line = (end < 0 ? rest : rest[..end]).Trim(Blank);
        rest = end < 0 ? default : rest[(end + (rest[end..].StartsWith("\r\n"u8) ? 2 : 1))..];
        return true;
    }

    /// <summary>The content without the blanks and the DOS end-of-file byte older writers append.</summary>
    internal static ReadOnlySpan<byte> TrimIgesTail(ReadOnlySpan<byte> b)
    {
        b = b.TrimEnd(Blank);
        if (!b.IsEmpty && b[^1] == 0x1A) b = b[..^1];
        return b.TrimEnd(Blank);
    }

    /// <summary>The section letter and number of a record, or a zero letter when it is not one.</summary>
    private static (byte Section, uint Number) IgesSection(ReadOnlySpan<byte> record)
    {
        if (record.Length <= IgesSectionColumn + 1 || record.Length > IgesRecord
            || record[..IgesSectionColumn].ContainsAnyExceptInRange((byte)0x20, (byte)0x7E)) return default;
        var number = record[(IgesSectionColumn + 1)..].Trim(Blank);
        return !number.IsEmpty && !number.ContainsAnyExceptInRange((byte)'0', (byte)'9') && uint.TryParse(number, out uint n)
            ? (record[IgesSectionColumn], n)
            : default;
    }

    /// <summary>A first record of the <c>S</c> section, whatever its number and whatever comes last.</summary>
    internal static bool HasIgesStart(ReadOnlySpan<byte> b)
    {
        int end = b.IndexOfAny((byte)'\n', (byte)'\r');
        var first = end < 0 ? b[..Math.Min(b.Length, IgesRecord)] : b[..end];
        return first.Length > IgesSectionColumn && first[IgesSectionColumn] == (byte)'S';
    }

    /// <summary>A first record <c>S</c> 1 and a last record <c>T</c>.</summary>
    internal static bool LooksLikeIges(ReadOnlySpan<byte> b)
    {
        // The first record decides nearly every file without looking for the last one.
        int firstEnd = b[..Math.Min(b.Length, IgesRecord + 2)].IndexOfAny((byte)'\n', (byte)'\r');
        if (IgesSection(b[..Math.Min(b.Length, firstEnd < 0 ? IgesRecord : firstEnd)]) != ((byte)'S', 1u)) return false;
        var trimmed = TrimIgesTail(b);
        int lastBreak = trimmed.LastIndexOfAny((byte)'\n', (byte)'\r');
        if (lastBreak < 0 && trimmed.Length % IgesRecord != 0) return false;
        var last = lastBreak < 0 ? trimmed[^Math.Min(IgesRecord, trimmed.Length)..] : trimmed[(lastBreak + 1)..];
        return last.Length > IgesSectionColumn && last[IgesSectionColumn] == (byte)'T';
    }

    /// <summary>The same for the head of a longer file: sections S, G, D, P in order, numbered without a gap, a G among them.</summary>
    internal static bool LooksLikeIgesHead(ReadOnlySpan<byte> b)
    {
        bool fixedLength = TrimIgesTail(b).IndexOfAny((byte)'\n', (byte)'\r') < 0;
        int seen = 0, rank = -1;
        uint number = 0;
        bool global = false;
        while (seen < 16)
        {
            ReadOnlySpan<byte> record;
            if (fixedLength)
            {
                if (b.Length < IgesRecord) break;
                record = b[..IgesRecord];
                b = b[IgesRecord..];
            }
            else
            {
                int end = b.IndexOfAny((byte)'\n', (byte)'\r');
                if (end < 0) break;
                record = b[..end];
                b = b[(end + 1)..];
                if (record.IsEmpty && seen > 0) continue;
            }
            var (section, n) = IgesSection(record);
            int order = section == 0 ? -1 : "SGDP"u8.IndexOf(section);
            bool valid = seen == 0 ? order == 0 && n == 1 : order == rank ? n == number + 1 : order > rank && n == 1;
            if (!valid) return false;
            global |= section == (byte)'G';
            (rank, number) = (order, n);
            seen++;
        }
        return seen >= 4 && global;
    }

    /// <summary>
    /// The type of an ISO 10303-21 exchange file, after an optional BOM and comments: IFC when its header names
    /// an <c>IFC*</c> schema, else STEP; null for anything else.
    /// </summary>
    internal static string? StepFamily(ReadOnlySpan<byte> b)
    {
        var rest = b[..Math.Min(b.Length, StepSniffBytes)];
        if (rest.StartsWith(Bom)) rest = rest[3..];
        rest = rest.TrimStart(Blank);
        while (rest.StartsWith("/*"u8))
        {
            int end = rest[2..].IndexOf("*/"u8);
            if (end < 0) return null;
            rest = rest[(end + 4)..].TrimStart(Blank);
        }
        if (!rest.StartsWith("ISO-10303-21;"u8)) return null;
        string header = System.Text.Encoding.Latin1.GetString(rest).ToUpperInvariant();
        int stop = header.IndexOf("ENDSEC", StringComparison.Ordinal);
        if (stop >= 0) header = header[..stop];
        int at = header.IndexOf("FILE_SCHEMA", StringComparison.Ordinal);
        if (at < 0) return Mime.StepMimeType;
        int semicolon = header.IndexOf(';', at);
        return header[at..(semicolon < 0 ? header.Length : semicolon)].Contains("'IFC", StringComparison.Ordinal)
            ? Mime.IfcMimeType
            : Mime.StepMimeType;
    }

    /// <summary>
    /// Whether bytes that are not UTF-8 are text in a legacy single-byte encoding: no NUL, and at least 95 %
    /// of them printable in Windows-1252, which leaves five bytes undefined.
    /// </summary>
    internal static bool LooksLikeLegacyText(ReadOnlySpan<byte> b)
    {
        if (b.IsEmpty || b.Contains((byte)0)) return false;
        long printable = 0;
        foreach (byte c in b)
            if (c is 9 or 10 or 13 or (>= 0x20 and <= 0x7E) or >= 0xA0
                || c >= 0x80 && c is not (0x81 or 0x8D or 0x8F or 0x90 or 0x9D)) printable++;
        return printable >= 0.95 * b.Length;
    }
}
