// Derived from OfficeIMO.Project (MIT, Copyright (c) 2022 Evotec): Native/ProjectNativeValue.cs.
// Changed: reading only; a damaged value reads as absent instead of failing the file. See README.md.

using System.Buffers.Binary;
using System.Text;
using XRay.Content.Core;

namespace XRay.Content.Internal.Project;

/// <summary>A range of a stream's bytes. Everything is little endian, and nothing is read outside the range.</summary>
internal readonly struct MppValue
{
    private readonly byte[] _bytes;
    private readonly int _offset;

    public int Length { get; }

    public MppValue(byte[] bytes) : this(bytes, 0, bytes.Length) { }

    public MppValue(byte[] bytes, int offset, int length)
    {
        if (offset < 0 || length < 0 || offset > bytes.Length - length)
            throw new InvalidDataException("A value of the Project file lies outside its stream");
        _bytes = bytes;
        _offset = offset;
        Length = length;
    }

    public ReadOnlySpan<byte> Span => _bytes.AsSpan(_offset, Length);

    public MppValue Slice(int offset, int length)
    {
        if (offset < 0 || length < 0 || offset > Length - length)
            throw new InvalidDataException("A record of the Project file is cut short");
        return new MppValue(_bytes, _offset + offset, length);
    }

    /// <summary>As much of the range as there is; null when it starts outside.</summary>
    public MppValue? Clip(int offset, int length) =>
        offset < 0 || length < 0 || offset > Length ? null : new MppValue(_bytes, _offset + offset, Math.Min(length, Length - offset));

    public byte Byte(int offset) => Slice(offset, 1).Span[0];
    public ushort UInt16(int offset = 0) => BinaryPrimitives.ReadUInt16LittleEndian(Slice(offset, 2).Span);
    public short Int16(int offset = 0) => (short)UInt16(offset);
    public uint UInt32(int offset = 0) => BinaryPrimitives.ReadUInt32LittleEndian(Slice(offset, 4).Span);
    public int Int32(int offset = 0) => (int)UInt32(offset);
    public double Double(int offset = 0) => BinaryPrimitives.ReadDoubleLittleEndian(Slice(offset, 8).Span);

    /// <summary>UTF-16 text up to its terminator.</summary>
    public string Text()
    {
        string text = Encoding.Unicode.GetString(Span[..(Length & ~1)]);
        int end = text.IndexOf('\0');
        return end < 0 ? text : text[..end];
    }

    /// <summary>
    /// The days since the end of 1983 are in the high word, the tenths of a minute since midnight in the low one.
    /// </summary>
    public DateTime? Date()
    {
        if (Length < 4) return null;
        uint value = UInt32();
        if (value is uint.MaxValue or 0) return null;
        int tenths = (int)(value & 0xFFFF);
        if (tenths > 14400 || value >> 16 == 0xFFFF) return null;
        return new DateTime(1983, 12, 31).AddDays(value >> 16).AddTicks(tenths * (TimeSpan.TicksPerMinute / 10));
    }
}

/// <summary>The numbered properties of a <c>Props</c> stream. They are not an OLE property set.</summary>
internal static class MppProperties
{
    /// <param name="legacyExternal">Project 98 keeps some values after the list and marks them in their entry.</param>
    public static Dictionary<uint, MppValue> Read(byte[] bytes, bool legacyExternal = false)
    {
        var all = new MppValue(bytes);
        if (bytes.Length < 16) throw new InvalidDataException("A property list of the Project file is cut short");
        int declared = all.Int32();
        if (declared < 12 || declared > bytes.Length - 4 || declared != all.Int32(4))
            throw new InvalidDataException("A property list of the Project file has no valid length");
        declared += 4;
        var input = all.Slice(0, declared);
        // The count is a word: older producers put flags in the word after it.
        int count = input.UInt16(12);
        var result = new Dictionary<uint, MppValue>(Math.Min(count, bytes.Length / 12));
        int offset = 16, externalOffset = declared;
        for (int i = 0; i < count && offset <= declared - 12; i++)
        {
            Cancel.Every(i, 0xFF);
            int length = input.Int32(offset);
            uint key = input.UInt32(offset + 4);
            if (length < 0) break;
            if (legacyExternal && input.Int32(offset + 8) == 0x10000)
            {
                if (length > bytes.Length - 4 || externalOffset > bytes.Length - length - 4) break;
                result.TryAdd(key, all.Slice(externalOffset, length + 4));
                externalOffset += length + 4;
                offset += 16;
            }
            else
            {
                if (length > declared - offset - 12) break;
                result.TryAdd(key, input.Slice(offset + 12, length));
                offset += 12 + length + (length & 1);
            }
        }
        return result;
    }
}
