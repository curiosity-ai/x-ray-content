using System.Buffers.Binary;
using System.Text;
using XRay.Content.Core;

namespace XRay.Content.Internal.Imaging;

/// <summary>
/// The text an EMF or WMF picture draws, read from its records in order and without rendering it.
/// Port of <c>extraction/metafile</c>.
/// </summary>
/// <remarks>
/// Text drawn by glyph index, or in 8-bit characters of a font whose code page is not plain ASCII, is left out and
/// reported through <see cref="Incomplete"/>. A malformed file throws <see cref="InvalidDataException"/>.
/// </remarks>
internal sealed class MetafileText
{
    private readonly StringBuilder _text = new();
    private readonly SecurityBudget _budget;
    private readonly long _maxEntity;

    public bool Incomplete { get; private set; }
    public string Text => _text.ToString();

    private MetafileText(SecurityBudget budget, SecurityLimits limits) => (_budget, _maxEntity) = (budget, limits.MaxEntityLength);

    private enum Kind { None, Emf, Wmf }

    private static Kind KindOf(ReadOnlySpan<byte> data, string format)
    {
        if (data.StartsWith((ReadOnlySpan<byte>)[1, 0, 0, 0]) && data.Length >= 44 && data.Slice(40, 4).SequenceEqual(" EMF"u8)) return Kind.Emf;
        if (data.StartsWith((ReadOnlySpan<byte>)[0xD7, 0xCD, 0xC6, 0x9A])
            || data.Length >= 6 && data[0] is 1 or 2 && data[1] == 0 && data[2] == 9 && data[3] == 0 && data[4] == 0 && data[5] is 1 or 3)
            return Kind.Wmf;
        return format.ToLowerInvariant() switch { "emf" => Kind.Emf, "wmf" => Kind.Wmf, _ => Kind.None };
    }

    public static bool IsMetafile(ReadOnlySpan<byte> data, string format) => KindOf(data, format) != Kind.None;

    public static MetafileText Read(byte[] data, string format, SecurityBudget budget, SecurityLimits limits)
    {
        var result = new MetafileText(budget, limits);
        if (KindOf(data, format) == Kind.Emf) result.ReadEmf(data);
        else result.ReadWmf(data);
        return result;
    }

    private static InvalidDataException Invalid(string reason) => new("Invalid metafile text records: " + reason);

    private static ReadOnlySpan<byte> Span(ReadOnlySpan<byte> data, long offset, long length) =>
        offset >= 0 && length >= 0 && offset + length <= data.Length
            ? data.Slice((int)offset, (int)length)
            : throw Invalid("truncated record or string");

    private static ushort U16(ReadOnlySpan<byte> data, long offset) => BinaryPrimitives.ReadUInt16LittleEndian(Span(data, offset, 2));
    private static uint U32(ReadOnlySpan<byte> data, long offset) => BinaryPrimitives.ReadUInt32LittleEndian(Span(data, offset, 4));

    private void Append(ReadOnlySpan<byte> data, Encoding encoding)
    {
        if (encoding == Encoding.ASCII && !Ascii.IsValid(data))
        {
            // The characters depend on the code page of the font that draws them.
            Incomplete = true;
            return;
        }
        string text;
        try { text = encoding.GetString(data); }
        catch (DecoderFallbackException) { throw Invalid("unpaired surrogate"); }
        if (text.Length > _maxEntity) throw Invalid("text record exceeds the configured entity length");
        if (text.Length == 0) return;
        _budget.AccountText(Encoding.UTF8.GetByteCount(text) + (_text.Length > 0 ? 1 : 0));
        if (_text.Length > 0) _text.Append('\n');
        _text.Append(text);
    }

    private static readonly Encoding Utf16 = new UnicodeEncoding(false, false, throwOnInvalidBytes: true);

    // ── EMF ([MS-EMF]) ────────────────────────────────────────────────────

    private void ReadEmf(ReadOnlySpan<byte> file)
    {
        if (U32(file, 0) != 1 || U32(file, 4) < 88 || !Span(file, 40, 4).SequenceEqual(" EMF"u8)) throw Invalid("invalid EMF header");
        var data = Span(file, 0, U32(file, 48));
        var fonts = new Fonts(U16(data, 56));
        long position = 0;
        while (position < data.Length)
        {
            _budget.Step();
            uint type = U32(data, position), size = U32(data, position + 4);
            if (size < 8 || size % 4 != 0) throw Invalid("invalid EMF record size");
            var record = Span(data, position, size);
            position += size;
            switch (type)
            {
                case 14: return;                                                   // end of file
                case 82:                                                           // create a font
                    Span(record, 12, 92);
                    fonts.Create(U32(record, 8), record[35] == 0);
                    break;
                case 38 or 39 or 49 or 93 or 94 or 95 or 99 or 122: fonts.Create(U32(record, 8), null); break;
                case 37: fonts.Select(U32(record, 8), 0x8000_0000); break;
                case 40 or 101: fonts.Delete(U32(record, 8)); break;
                case 33: fonts.Save(); break;
                case 34: fonts.Restore((int)U32(record, 8)); break;
                case 83 or 96 when !fonts.IsAscii: Incomplete = true; break;       // 8-bit text
                case 83 or 84: EmfText(record, 36, 36 + DescriptorSize(record, 36), type == 84); break;
                case 96 or 97: EmfPolyText(record, type == 97); break;
                case 108: EmfSmallText(record); break;
            }
        }
        throw Invalid("missing EMF end record");
    }

    private static int DescriptorSize(ReadOnlySpan<byte> record, long offset)
    {
        int size = (U32(record, offset + 16) & 0x100) != 0 ? 24 : 40;
        Span(record, offset, size);
        return size;
    }

    private void EmfText(ReadOnlySpan<byte> record, long offset, long stringFloor, bool wide)
    {
        if ((U32(record, offset + 16) & 0x10) != 0) { Incomplete = true; return; }
        uint count = U32(record, offset + 8), at = U32(record, offset + 12);
        if (count == 0) return;
        if (at < stringFloor) throw Invalid("EMF string overlaps its record header");
        Append(Span(record, at, (long)count * (wide ? 2 : 1)), wide ? Utf16 : Encoding.ASCII);
    }

    private void EmfPolyText(ReadOnlySpan<byte> record, bool wide)
    {
        uint count = U32(record, 36);
        long end = 40;
        for (uint i = 0; i < count; i++) { _budget.Step(); end += DescriptorSize(record, end); }
        long offset = 40;
        for (uint i = 0; i < count; i++)
        {
            _budget.Step();
            EmfText(record, offset, end, wide);
            offset += DescriptorSize(record, offset);
        }
    }

    private void EmfSmallText(ReadOnlySpan<byte> record)
    {
        uint count = U32(record, 16), options = U32(record, 20);
        if ((options & 0x10) != 0) { Incomplete = true; return; }
        bool narrow = (options & 0x200) != 0;
        Append(Span(record, (options & 0x100) != 0 ? 36 : 52, (long)count * (narrow ? 1 : 2)), narrow ? Encoding.Latin1 : Utf16);
    }

    // ── WMF ([MS-WMF]) ────────────────────────────────────────────────────

    private void ReadWmf(ReadOnlySpan<byte> file)
    {
        var data = file.StartsWith((ReadOnlySpan<byte>)[0xD7, 0xCD, 0xC6, 0x9A]) ? Span(file, 22, file.Length - 22) : file;
        if (U16(data, 0) is not (1 or 2) || U16(data, 2) != 9 || U16(data, 4) is not (0x100 or 0x300)) throw Invalid("invalid WMF header");
        data = Span(data, 0, U32(data, 6) * 2L);
        var fonts = new Fonts(U16(data, 10));
        long position = 18;
        while (position < data.Length)
        {
            _budget.Step();
            long size = U32(data, position) * 2L;
            if (size < 6) throw Invalid("invalid WMF record size");
            var record = Span(data, position, size);
            position += size;
            switch (U16(record, 4))
            {
                case 0: return;
                case 0x02FB:
                    Span(record, 6, 18);
                    fonts.CreateNext(record[19] == 0);
                    break;
                case 0x02FA or 0x02FC or 0x00F7 or 0x01F9 or 0x06FF or 0x0142: fonts.CreateNext(null); break;
                case 0x012D: fonts.Select(U16(record, 6), 0x8000); break;
                case 0x01F0: fonts.Delete(U16(record, 6)); break;
                case 0x001E: fonts.Save(); break;
                case 0x0127: fonts.Restore((short)U16(record, 6)); break;
                case 0x0521 or 0x0A32 when !fonts.IsAscii: Incomplete = true; break;
                case 0x0521: Append(Span(record, 8, StringLength(record, 6)), Encoding.ASCII); break;
                case 0x0A32:
                    int options = U16(record, 12);
                    if ((options & 0x10) != 0) Incomplete = true;
                    else Append(Span(record, (options & 6) != 0 ? 22 : 14, StringLength(record, 10)), Encoding.ASCII);
                    break;
            }
        }
        throw Invalid("missing WMF end record");
    }

    private static int StringLength(ReadOnlySpan<byte> record, int offset) =>
        (short)U16(record, offset) is >= 0 and var count ? count : throw Invalid("negative WMF string length");

    /// <summary>The object table, for the one question it answers here: whether the selected font's characters are ASCII.</summary>
    private sealed class Fonts(int handles)
    {
        private enum Slot : byte { Free, Other, AsciiFont, OtherFont }

        private readonly Slot[] _objects = new Slot[handles];
        private readonly SortedSet<int> _free = new(Enumerable.Range(0, handles));
        private readonly List<bool> _saved = new();

        public bool IsAscii { get; private set; } = true;

        /// <param name="handle">The slot to fill.</param>
        /// <param name="asciiFont">Whether the font's character set is ASCII; null for an object that is not a font.</param>
        public void Create(uint handle, bool? asciiFont)
        {
            if (handle >= _objects.Length) throw Invalid("invalid font object handle");
            if (!_free.Remove((int)handle)) throw Invalid("object handle already allocated");
            _objects[handle] = asciiFont switch { null => Slot.Other, true => Slot.AsciiFont, false => Slot.OtherFont };
        }

        /// <summary>WMF objects take the lowest free slot.</summary>
        public void CreateNext(bool? asciiFont)
        {
            if (_free.Count == 0) throw Invalid("WMF object table exhausted");
            Create((uint)_free.Min, asciiFont);
        }

        public void Select(uint handle, uint stockBit)
        {
            if ((handle & stockBit) != 0)
            {
                uint stock = handle & ~stockBit;
                if (stock is 11 or 12) IsAscii = true;
                else if (stock is 10 or 13 or 14 or 16 or 17) IsAscii = false;
                return;
            }
            switch (handle < _objects.Length ? _objects[handle] : Slot.Free)
            {
                case Slot.Free: throw Invalid("selection of missing metafile object");
                case Slot.AsciiFont: IsAscii = true; break;
                case Slot.OtherFont: IsAscii = false; break;
            }
        }

        public void Delete(uint handle)
        {
            if (handle >= _objects.Length || !_free.Add((int)handle)) throw Invalid("deletion of missing metafile object");
            _objects[handle] = Slot.Free;
        }

        public void Save() => _saved.Add(IsAscii);

        public void Restore(int level)
        {
            long index = level < 0 ? (long)_saved.Count + level : level - 1L;
            if (index < 0 || index >= _saved.Count) throw Invalid("missing saved metafile context");
            IsAscii = _saved[(int)index];
            _saved.RemoveRange((int)index, _saved.Count - (int)index);
        }
    }
}
