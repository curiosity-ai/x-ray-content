using System.Buffers.Binary;
using System.Text;

namespace XRay.Content.Tests;

/// <summary>Writes a small Word 97 document: its stories as one UTF-16 piece, and the properties a test gives it.</summary>
internal sealed class DocBuilder
{
    private const int FibBase = 32, Csw = 14, Cslw = 22, Longs = FibBase + 2 + Csw * 2 + 2, Pairs = Longs + Cslw * 4 + 2;
    private const int TextOffset = 2048, Page = 512;

    /// <summary>Body, footnotes, headers, macros, comments, endnotes, text boxes, header text boxes.</summary>
    public string Body = "", Footnotes = "", Headers = "", Comments = "", Endnotes = "", TextBoxes = "", HeaderTextBoxes = "";

    /// <summary>Properties per range of the whole text; ranges in order, not overlapping.</summary>
    public readonly List<(int Start, int End, ushort Style, byte[] Properties)> Paragraphs = new();
    public readonly List<(int Start, int End, byte[] Properties)> Characters = new();

    /// <summary>Structures of the table stream by their index in the FIB.</summary>
    public readonly Dictionary<int, byte[]> Tables = new();

    /// <summary>The levels that follow the list table, which its length does not cover.</summary>
    public byte[] ListLevels = [];
    public byte[] Data = [], AfterText = [];
    public ushort Magic = 0xA5EC, Version = 0xC1, Flags = 0x0200, PieceProperties;
    public byte[] Complex = [];

    /// <summary>Characters the document declares and does not have.</summary>
    public uint UndeclaredLength;

    public static byte[] Sprm(ushort code, params byte[] operand) => [(byte)code, (byte)(code >> 8), .. operand];
    public static byte[] Longs32(params uint[] values) => values.SelectMany(BitConverter.GetBytes).ToArray();

    /// <summary>Give every paragraph of the whole text its properties, in order.</summary>
    public DocBuilder WithParagraphs(params byte[][] properties)
    {
        int start = 0;
        string text = Text;
        foreach (byte[] p in properties)
        {
            int end = start;
            while (text[end] is not ('\r' or '\a')) end++;
            Paragraphs.Add((start, ++end, 0, p));
            start = end;
        }
        return this;
    }

    private string Text => Body + Footnotes + Headers + Comments + Endnotes + TextBoxes + HeaderTextBoxes;

    /// <summary>Where the bytes of <see cref="AfterText"/> are in the document stream.</summary>
    public int AfterTextOffset => TextOffset + (Text.Length + 1) * 2;

    public byte[] Build()
    {
        string text = Text + "\r";
        var word = new List<byte>(new byte[TextOffset]);
        foreach (char c in text) word.AddRange(BitConverter.GetBytes(c));
        word.AddRange(AfterText);
        var table = new List<byte>(new byte[8]);

        var header = new byte[TextOffset];
        U16(header, 0, Magic);
        U16(header, 2, Version);
        U16(header, 0x0A, Flags);
        U16(header, FibBase, Csw);
        U16(header, FibBase + 2 + Csw * 2, Cslw);
        string[] stories = [Body, Footnotes, Headers, "", Comments, Endnotes, TextBoxes, HeaderTextBoxes];
        for (int i = 0; i < stories.Length; i++) U32(header, Longs + (3 + i) * 4, (uint)stories[i].Length + (i == 0 ? UndeclaredLength : 0));

        if (Paragraphs.Count > 0) Pair(13, Properties(Paragraphs.Select(p =>
        {
            byte[] istd = BitConverter.GetBytes(p.Style);
            byte[] all = [.. istd, .. p.Properties];
            // cb counts words and includes itself; an odd length is written with a leading zero.
            return (p.Start, p.End, all.Length % 2 != 0 ? (byte[])[(byte)((all.Length + 1) / 2), .. all] : [0, (byte)(all.Length / 2), .. all]);
        }).ToList(), 13));
        if (Characters.Count > 0)
            Pair(12, Properties(Characters.Select(c => (c.Start, c.End, (byte[])[(byte)c.Properties.Length, .. c.Properties])).ToList(), 1));
        foreach (var (index, bytes) in Tables)
        {
            Pair(index, bytes);
            if (index == 73) table.AddRange(ListLevels);
        }
        Pair(33, [.. Complex, 2, .. Longs32(20, 0, (uint)text.Length + UndeclaredLength), 0, 0, .. Longs32(TextOffset), .. BitConverter.GetBytes(PieceProperties)]);

        header.CopyTo(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(word));
        return CfbBuilder.Build(("WordDocument", word.ToArray()), ("1Table", table.ToArray()), ("Data", Data));

        void Pair(int index, byte[] bytes)
        {
            U32(header, Pairs + index * 8, (uint)table.Count);
            U32(header, Pairs + index * 8 + 4, (uint)bytes.Length);
            table.AddRange(bytes);
        }

        // One formatted disk page per property list, and the table that points at it.
        byte[] Properties(List<(int Start, int End, byte[] Record)> runs, int descriptor)
        {
            while (word.Count % Page != 0) word.Add(0);
            var filled = new List<(int Start, int End, byte[]? Record)>();
            int at = 0;
            foreach (var (start, end, record) in runs)
            {
                if (start > at) filled.Add((at, start, null));
                filled.Add((start, end, record));
                at = end;
            }
            var page = new byte[Page];
            int free = Page - 1;
            for (int i = 0; i < filled.Count; i++)
            {
                U32(page, i * 4, Offset(filled[i].Start));
                if (filled[i].Record is not { } record) continue;
                free = (free - record.Length) & ~1;
                record.CopyTo(page, free);
                page[4 * (filled.Count + 1) + i * descriptor] = (byte)(free / 2);
            }
            U32(page, filled.Count * 4, Offset(at));
            page[^1] = (byte)filled.Count;
            byte[] index = Longs32(Offset(0), Offset(at), (uint)(word.Count / Page));
            word.AddRange(page);
            return index;
        }
    }

    private static uint Offset(int position) => (uint)(TextOffset + position * 2);
    private static void U16(byte[] buffer, int at, int value) => BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(at), (ushort)value);
    private static void U32(byte[] buffer, int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(at), value);

    /// <summary>An OfficeArt or PowerPoint record.</summary>
    public static byte[] Record(int version, int instance, int type, params byte[][] content)
    {
        byte[] body = content.SelectMany(c => c).ToArray();
        return [.. BitConverter.GetBytes((ushort)(version | instance << 4)), .. BitConverter.GetBytes((ushort)type), .. Longs32((uint)body.Length), .. body];
    }

    /// <summary>One list level.</summary>
    public static byte[] ListLevel(int start, byte format, string template, byte flags = 0, byte restartLimit = 0)
    {
        var level = new byte[28];
        U32(level, 0, (uint)start);
        level[4] = format;
        level[5] = flags;
        level[26] = restartLimit;
        return [.. level, .. BitConverter.GetBytes((ushort)template.Length), .. Encoding.Unicode.GetBytes(template)];
    }

    /// <summary>One list of these levels, the rest bullets, and the list index 1 that names it.</summary>
    public DocBuilder WithList(params byte[][] levels)
    {
        var list = new byte[28];
        U32(list, 0, 77);
        Tables[73] = [1, 0, .. list];
        ListLevels = Enumerable.Range(0, 9).SelectMany(i => i < levels.Length ? levels[i] : ListLevel(1, 23, "\u00B7")).ToArray();
        Tables[74] = [.. Longs32(1, 77, 0, 0, 0), .. Longs32(0)];
        return this;
    }

    public static byte[] InList(byte level) => [.. Sprm(0x460B, 1, 0), .. Sprm(0x260A, level)];
}
