using XRay.Content.Core;

namespace XRay.Content.Internal.Imaging;

/// <summary>
/// The directory structure of a TIFF or BigTIFF: its frames, and a copy of one frame as a file of its own.
/// Port of <c>extraction/image_tiff.rs</c>.
/// </summary>
/// <remarks>
/// Upstream re-encodes each frame as PNG, which needs a decoder for every TIFF compression. Here a frame keeps the
/// pixels it was stored with: its directory and the strips or tiles it names are copied into a new file.
/// </remarks>
internal sealed class TiffFile
{
    public const int DefaultMaxFrames = 1_000;
    private const int MaxEntries = 4096;

    private readonly ReadOnlyMemory<byte> _bytes;
    private readonly bool _bigEndian;
    private readonly bool _big;

    private TiffFile(ReadOnlyMemory<byte> bytes, bool bigEndian, bool big) => (_bytes, _bigEndian, _big) = (bytes, bigEndian, big);

    /// <summary>One directory entry whose value bytes lie wholly inside the file.</summary>
    public readonly record struct Entry(ushort Type, int Count, int Data);

    public int PointerWidth => _big ? 8 : 4;
    private int CountWidth => _big ? 8 : 2;
    private int EntrySize => _big ? 20 : 12;
    private int HeaderSize => _big ? 16 : 8;
    private int HeaderPointer => _big ? 8 : 4;

    public static TiffFile? Open(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length < 8) return null;
        var head = bytes.Span;
        bool bigEndian;
        if (head[0] == 'I' && head[1] == 'I') bigEndian = false;
        else if (head[0] == 'M' && head[1] == 'M') bigEndian = true;
        else return null;
        int magic = bigEndian ? head[2] << 8 | head[3] : head[3] << 8 | head[2];
        return magic is 42 or 43 ? new TiffFile(bytes, bigEndian, magic == 43) : null;
    }

    /// <summary>An unsigned integer of 1, 2, 4 or 8 bytes, or null when it is not all in the file.</summary>
    public ulong? Read(long at, int width)
    {
        if (at < 0 || at > _bytes.Length - width) return null;
        ulong value = 0;
        var raw = _bytes.Span.Slice((int)at, width);
        for (int i = 0; i < width; i++) value |= (ulong)raw[i] << ((_bigEndian ? width - 1 - i : i) * 8);
        return value;
    }

    public ReadOnlySpan<byte> Slice(int at, int length) => _bytes.Span.Slice(at, length);

    public ulong FirstDirectory => Read(HeaderPointer, PointerWidth) ?? 0;

    /// <summary>The offset of each readable frame directory, and why the walk stopped short of the last one, if it did.</summary>
    public (List<ulong> Offsets, string? Broken) Walk(int maxFrames)
    {
        var offsets = new List<ulong>();
        var seen = new HashSet<ulong>();
        ulong next = FirstDirectory;
        while (true)
        {
            if (next == 0) return (offsets, offsets.Count == 0 ? "the file has no image directory" : null);
            if (seen.Contains(next)) return (offsets, "directory links form a cycle");
            if (offsets.Count >= maxFrames) return (offsets, null);
            seen.Add(next);
            if (next > int.MaxValue || Read((long)next, CountWidth) is not { } count)
                return (offsets, "directory offset is past the end of the file");
            if (count > (ulong)_bytes.Length) return (offsets, "directory entry count is too large");
            if (Read((long)next + CountWidth + (long)count * EntrySize, PointerWidth) is not { } link)
                return (offsets, "directory is cut off by the end of the file");
            offsets.Add(next);
            next = link;
        }
    }

    public static int TypeSize(ushort type) => type switch
    {
        1 or 2 or 6 or 7 => 1,
        3 or 8 => 2,
        4 or 9 or 11 or 13 => 4,
        5 or 10 or 12 or 16 or 17 or 18 => 8,
        _ => 0,
    };

    /// <summary>The entries of a directory whose type is known and whose values lie in the file, the first of each tag.</summary>
    public SortedDictionary<ushort, Entry> Directory(ulong offset)
    {
        var entries = new SortedDictionary<ushort, Entry>();
        if (offset > int.MaxValue || Read((long)offset, CountWidth) is not { } declared || declared > MaxEntries) return entries;
        for (int i = 0; i < (int)declared; i++)
        {
            long at = (long)offset + CountWidth + (long)i * EntrySize;
            if (Read(at, 2) is not { } tag || Read(at + 2, 2) is not { } type || Read(at + 4, PointerWidth) is not { } count) break;
            int size = TypeSize((ushort)type);
            if (size == 0 || count == 0 || count > (ulong)(_bytes.Length / size)) continue;
            long field = at + 4 + PointerWidth;
            ulong data = (long)count * size <= PointerWidth ? (ulong)field : Read(field, PointerWidth) ?? ulong.MaxValue;
            if (data > (ulong)_bytes.Length || (long)data + (long)count * size > _bytes.Length) continue;
            entries.TryAdd((ushort)tag, new Entry((ushort)type, (int)count, (int)data));
        }
        return entries;
    }

    public ulong? Unsigned(Entry entry, int index) =>
        index < entry.Count ? Read(entry.Data + (long)index * TypeSize(entry.Type), TypeSize(entry.Type)) : null;

    /// <summary>A SHORT, LONG or LONG8 tag of one value.</summary>
    public ulong? Scalar(SortedDictionary<ushort, Entry> directory, ushort tag) =>
        directory.TryGetValue(tag, out var entry) && entry.Count == 1 && entry.Type is 3 or 4 or 16 ? Unsigned(entry, 0) : null;

    /// <summary>
    /// The frame at <paramref name="offset"/> as a TIFF holding nothing else, or null when its pixels cannot be found,
    /// or are more than <paramref name="maxBytes"/>.
    /// </summary>
    public byte[]? ExtractFrame(ulong offset, long maxBytes)
    {
        var directory = Directory(offset);
        bool tiled = directory.ContainsKey(324);
        ushort offsetsTag = (ushort)(tiled ? 324 : 273), countsTag = (ushort)(tiled ? 325 : 279);
        if (!directory.TryGetValue(offsetsTag, out var offsets) || !directory.TryGetValue(countsTag, out var counts)
            || counts.Count != offsets.Count || offsets.Type is not (3 or 4 or 16) || counts.Type is not (3 or 4 or 16)) return null;

        // Pointers to other directories (Exif, GPS, sub-images), and the tables the first JPEG-in-TIFF kept apart.
        foreach (ushort pointer in new ushort[] { 330, 34665, 34853, 40965 }) directory.Remove(pointer);
        if (directory.ContainsKey(513) || directory.ContainsKey(519)) return null;

        long total = 0;
        var parts = new (int At, int Length)[offsets.Count];
        for (int i = 0; i < parts.Length; i++)
        {
            Cancel.Every(i, 0xFFF);
            if (Unsigned(offsets, i) is not { } at || Unsigned(counts, i) is not { } length
                || at > (ulong)_bytes.Length || length > (ulong)_bytes.Length - at) return null;
            total += (long)length;
            if (total > maxBytes) return null;
            parts[i] = ((int)at, (int)length);
        }

        ushort pointerType = (ushort)(_big ? 16 : 4);
        long position = HeaderSize + CountWidth + (long)directory.Count * EntrySize + PointerWidth;
        var placed = new Dictionary<ushort, long>();
        foreach (var (tag, entry) in directory)
        {
            long size = (long)entry.Count * (tag == offsetsTag ? PointerWidth : TypeSize(entry.Type));
            if (size <= PointerWidth) continue;
            placed[tag] = position;
            position += size + (size & 1);
        }
        long pixels = position;
        if (pixels + total > Math.Min(maxBytes, _big ? Array.MaxLength : int.MaxValue / 2)) return null;

        var output = new byte[pixels + total];
        _bytes.Span[..HeaderSize].CopyTo(output);
        Write(output, HeaderPointer, PointerWidth, (ulong)HeaderSize);
        Write(output, HeaderSize, CountWidth, (ulong)directory.Count);
        long slot = HeaderSize + CountWidth;
        foreach (var (tag, entry) in directory)
        {
            bool isOffsets = tag == offsetsTag;
            Write(output, slot, 2, tag);
            Write(output, slot + 2, 2, isOffsets ? pointerType : entry.Type);
            Write(output, slot + 4, PointerWidth, (ulong)entry.Count);
            long value = slot + 4 + PointerWidth;
            if (placed.TryGetValue(tag, out long outside))
            {
                Write(output, value, PointerWidth, (ulong)outside);
                value = outside;
            }
            if (isOffsets)
            {
                long at = pixels;
                foreach (var (_, length) in parts)
                {
                    Write(output, value, PointerWidth, (ulong)at);
                    value += PointerWidth;
                    at += length;
                }
            }
            else Slice(entry.Data, entry.Count * TypeSize(entry.Type)).CopyTo(output.AsSpan((int)value));
            slot += EntrySize;
        }
        long target = pixels;
        foreach (var (at, length) in parts)
        {
            Slice(at, length).CopyTo(output.AsSpan((int)target));
            target += length;
        }
        return output;
    }

    private void Write(byte[] output, long at, int width, ulong value)
    {
        for (int i = 0; i < width; i++) output[at + i] = (byte)(value >> ((_bigEndian ? width - 1 - i : i) * 8));
    }
}
