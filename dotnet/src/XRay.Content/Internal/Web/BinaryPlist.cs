using System.Buffers.Binary;
using System.Text;
using XRay.Content.Core;

namespace XRay.Content.Internal.Web;

/// <summary>
/// Reads a binary property list, the format of Safari's web archives. Written from its published layout: eight bytes of
/// magic, the objects, a table of their offsets, and a trailer of 32 bytes. Objects are read when asked for.
/// </summary>
internal sealed class BinaryPlist
{
    /// <summary>A list whose objects refer to each other may describe far more than it holds, so the reading is counted.</summary>
    private const int MaxReads = 1_000_000;

    private readonly byte[] _data;
    private readonly int _offsetSize, _referenceSize, _count, _table;
    private int _reads;

    private BinaryPlist(byte[] data, int offsetSize, int referenceSize, int count, int table) =>
        (_data, _offsetSize, _referenceSize, _count, _table) = (data, offsetSize, referenceSize, count, table);

    public static bool IsBinaryPlist(ReadOnlySpan<byte> bytes) => bytes.StartsWith("bplist00"u8);

    /// <summary>The object everything hangs off. Throws <see cref="InvalidDataException"/> when the list is damaged.</summary>
    public static Node Open(byte[] data)
    {
        if (!IsBinaryPlist(data) || data.Length < 40) throw Damaged();
        var trailer = data.AsSpan(data.Length - 32);
        int offsetSize = trailer[6], referenceSize = trailer[7];
        ulong count = BinaryPrimitives.ReadUInt64BigEndian(trailer[8..]), top = BinaryPrimitives.ReadUInt64BigEndian(trailer[16..]),
            table = BinaryPrimitives.ReadUInt64BigEndian(trailer[24..]);
        if (offsetSize is < 1 or > 8 || referenceSize is < 1 or > 8 || count == 0 || top >= count
            || table > (ulong)data.Length - 32 || count > ((ulong)data.Length - 32 - table) / (ulong)offsetSize) throw Damaged();
        var list = new BinaryPlist(data, offsetSize, referenceSize, (int)count, (int)table);
        return new Node(list, (int)top);
    }

    private static InvalidDataException Damaged() => new("The binary property list is damaged");

    private long Number(long at, int size)
    {
        if (at < 0 || at > _data.Length - size) throw Damaged();
        ulong value = 0;
        for (int i = 0; i < size; i++) value = value << 8 | _data[at + i];
        return value > long.MaxValue ? throw Damaged() : (long)value;
    }

    /// <summary>The type, the length and where the content of an object starts.</summary>
    private (int Type, int Length, int Start) Head(int index)
    {
        Cancel.Every(++_reads, 0xFFF);
        if (_reads > MaxReads) throw Damaged();
        long at = Number(_table + (long)index * _offsetSize, _offsetSize);
        int marker = (int)Number(at, 1), type = marker >> 4;
        long length = marker & 0xF, start = at + 1;
        if (length == 15 && type is >= 4 and not 8)
        {
            int size = (int)Number(start, 1);
            if (size >> 4 != 1 || (size & 0xF) > 3) throw Damaged();
            size = 1 << (size & 0xF);
            length = Number(start + 1, size);
            start += 1 + size;
        }
        return length > _data.Length ? throw Damaged() : (type, (int)length, (int)start);
    }

    private ReadOnlyMemory<byte> Bytes(int start, long length) =>
        start > _data.Length || length > _data.Length - start ? throw Damaged() : _data.AsMemory(start, (int)length);

    private Node Reference(int start, long position)
    {
        long index = Number(start + position * _referenceSize, _referenceSize);
        return index < _count ? new Node(this, (int)index) : throw Damaged();
    }

    /// <summary>One object. Asking it for a kind it is not gives null or nothing.</summary>
    internal readonly struct Node(BinaryPlist list, int index)
    {
        public string? Text
        {
            get
            {
                var (type, length, start) = list.Head(index);
                return type switch
                {
                    5 => Encoding.Latin1.GetString(list.Bytes(start, length).Span),
                    6 => Encoding.BigEndianUnicode.GetString(list.Bytes(start, length * 2L).Span),
                    _ => null,
                };
            }
        }

        public ReadOnlyMemory<byte>? Data
        {
            get
            {
                var (type, length, start) = list.Head(index);
                return type == 4 ? list.Bytes(start, length) : null;
            }
        }

        public IEnumerable<Node> Items
        {
            get
            {
                var (type, length, start) = list.Head(index);
                if (type != 10) yield break;
                for (int i = 0; i < length; i++) yield return list.Reference(start, i);
            }
        }

        /// <summary>The value of a key of a dictionary.</summary>
        public Node? this[string key]
        {
            get
            {
                var (type, length, start) = list.Head(index);
                if (type != 13) return null;
                for (int i = 0; i < length; i++)
                    if (list.Reference(start, i).Text == key) return list.Reference(start, (long)length + i);
                return null;
            }
        }
    }
}
