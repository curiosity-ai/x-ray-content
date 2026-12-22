using System.Buffers.Binary;
using XRay.Content.Core;
using XRay.Content.Types;

namespace XRay.Content.Internal;

/// <summary>One record header of an OfficeArt or PowerPoint record tree. Offsets are into the stream it was read from.</summary>
internal readonly record struct ArtRecord(int Version, int Instance, int Type, int Start, int End)
{
    public bool IsContainer => Version == 0x0F;
    public int HeaderStart => Start - 8;
}

/// <summary>What a picture's OfficeArt records hold: an image, no picture at all, or one that is malformed
/// or in another format than JPEG and PNG.</summary>
internal readonly record struct ArtPicture(string? Format, int Start, int End, bool Unsupported)
{
    public static readonly ArtPicture Empty = default;
    public static readonly ArtPicture Unreadable = new(null, 0, 0, true);
    public bool IsImage => Format is not null;
}

/// <summary>
/// OfficeArt ([MS-ODRAW]) records, shared by the legacy Word and PowerPoint formats. A PowerPoint record has
/// the same header, so the walkers also serve the <c>PowerPoint Document</c> stream. Ports
/// <c>extraction/office_art.rs</c>.
/// </summary>
internal static class OfficeArt
{
    public const int DrawingGroup = 0xF000, BlipStore = 0xF001, Drawing = 0xF002, GroupContainer = 0xF003,
        ShapeContainer = 0xF004, FileBlock = 0xF007, ShapeRecord = 0xF00A;

    /// <summary>1-based index into the blip store of the picture a shape displays.</summary>
    private const int PictureProperty = 0x0104;

    private const int FirstBlip = 0xF018, LastBlip = 0xF117;
    private const int DelayOffset = 28, NameLengthOffset = 33, FileBlockLength = 36;

    /// <summary>Real trees are under a dozen levels deep.</summary>
    private const int MaxDepth = 16;

    public static uint? U32(ReadOnlySpan<byte> data, long offset) =>
        offset >= 0 && offset + 4 <= data.Length ? BinaryPrimitives.ReadUInt32LittleEndian(data[(int)offset..]) : null;

    /// <summary>The record at <paramref name="at"/>, or null when it would run past <paramref name="end"/>.</summary>
    public static ArtRecord? RecordAt(ReadOnlySpan<byte> data, long at, int end)
    {
        end = Math.Min(end, data.Length);
        if (at < 0 || at + 8 > end) return null;
        var header = data.Slice((int)at, 8);
        int versionInstance = BinaryPrimitives.ReadUInt16LittleEndian(header);
        long contentEnd = at + 8 + BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        if (contentEnd > end) return null;
        return new ArtRecord(versionInstance & 0xF, versionInstance >> 4,
            BinaryPrimitives.ReadUInt16LittleEndian(header[2..]), (int)at + 8, (int)contentEnd);
    }

    /// <summary>The records directly between two offsets. One that does not fit ends the list.</summary>
    public static List<ArtRecord> Children(ReadOnlySpan<byte> data, int start, int end)
    {
        var records = new List<ArtRecord>();
        for (long at = start; RecordAt(data, at, end) is { } record; at = record.End)
        {
            Cancel.Every(records.Count, 0xFFF);
            records.Add(record);
        }
        return records;
    }

    /// <summary>Every record between two offsets in stream order, containers followed by what they hold.</summary>
    public static void Collect(ReadOnlySpan<byte> data, int start, int end, List<ArtRecord> records, int depth = 0)
    {
        if (depth > MaxDepth)
        {
            LimitWarnings.Note("max_drawing_depth", "office_art",
                $"Drawing records nested more than {MaxDepth} levels deep were not read; pictures or embedded documents may be missing.");
            return;
        }
        for (long at = start; RecordAt(data, at, end) is { } record; at = record.End)
        {
            Cancel.Every(records.Count, 0xFFF);
            records.Add(record);
            if (record.IsContainer) Collect(data, record.Start, record.End, records, depth + 1);
        }
    }

    /// <summary>The value of a property in a shape's own property tables, or null.</summary>
    public static uint? ShapeProperty(ReadOnlySpan<byte> data, ArtRecord shape, int property)
    {
        foreach (var record in Children(data, shape.Start, shape.End))
            if (TableProperty(data, record, property) is { } value) return value;
        return null;
    }

    /// <summary>The non-zero picture index a property table sets, or null.</summary>
    public static uint? PictureIndex(ReadOnlySpan<byte> data, ArtRecord table) =>
        TableProperty(data, table, PictureProperty) is { } index and not 0 ? index : null;

    private static uint? TableProperty(ReadOnlySpan<byte> data, ArtRecord table, int property)
    {
        // A shape whose properties overflow the primary table spills into the other two.
        if (table.Type is not (0xF00B or 0xF121 or 0xF122)) return null;
        int at = table.Start;
        for (int i = 0; i < table.Instance && at + 6 <= table.End; i++, at += 6)
            if ((BinaryPrimitives.ReadUInt16LittleEndian(data[at..]) & 0x3FFF) == property)
                return BinaryPrimitives.ReadUInt32LittleEndian(data[(at + 2)..]);
        return null;
    }

    /// <summary>What each shape of a drawing displays, by shape id.</summary>
    /// <returns>A picture index; 0 for a shape without a picture; -1 for a group that holds one.</returns>
    public static Dictionary<uint, long> ShapePictures(byte[] data, ArtRecord drawing, SecurityBudget budget)
    {
        var records = new List<ArtRecord>();
        Collect(data, drawing.Start, drawing.End, records);
        var pictures = new List<int>();
        foreach (var record in records)
            if (PictureIndex(data, record) is not null) pictures.Add(record.Start);

        bool HoldsPicture(ArtRecord group)
        {
            int first = pictures.BinarySearch(group.Start);
            if (first < 0) first = ~first;
            return first < pictures.Count && pictures[first] < group.End;
        }

        var shapes = new Dictionary<uint, long>();
        for (int i = 0; i < records.Count; i++)
        {
            budget.Step();
            if (records[i].Type != ShapeContainer) continue;
            var children = Children(data, records[i].Start, records[i].End);
            int own = children.FindIndex(r => r.Type == ShapeRecord);
            if (own < 0 || children[own].End - children[own].Start < 8) continue;

            uint id = U32(data, children[own].Start)!.Value;
            bool isGroup = (data[children[own].Start + 4] & 1) != 0;
            // A group's own shape is the first record of its container.
            long picture = isGroup
                ? i > 0 && records[i - 1].Type == GroupContainer && HoldsPicture(records[i - 1]) ? -1 : 0
                : ShapeProperty(data, records[i], PictureProperty) ?? 0;
            shapes.TryAdd(id, picture);
        }
        return shapes;
    }

    /// <summary>The file blocks of a drawing group's blip store, which picture indices count from 1.</summary>
    public static List<ArtRecord> FileBlocks(ReadOnlySpan<byte> data, ArtRecord drawingGroup)
    {
        foreach (var record in Children(data, drawingGroup.Start, drawingGroup.End))
            if (record.Type == BlipStore) return Children(data, record.Start, record.End);
        return new List<ArtRecord>();
    }

    /// <summary>Where a file block says its picture starts in the delay stream, or null.</summary>
    public static uint? Delay(ReadOnlySpan<byte> data, ArtRecord block) =>
        block.Type == FileBlock && block.End - block.Start >= DelayOffset + 4 ? U32(data, block.Start + DelayOffset) : null;

    /// <summary>
    /// The picture of a file block: the one it holds, else the record at its offset in the delay stream.
    /// </summary>
    public static (ArtPicture Picture, byte[] Stream) BlockPicture(
        byte[] data, ArtRecord block, byte[] delayStream, SecurityBudget budget)
    {
        var held = FindPicture(data, block.HeaderStart, block.End, budget);
        if (held.IsImage || held.Unsupported) return (held, data);
        if (Delay(data, block) is not { } delay) return (ArtPicture.Unreadable, data);
        // The block says its picture is not in the delay stream.
        if (delay == uint.MaxValue) return (ArtPicture.Empty, data);
        return RecordAt(delayStream, delay, delayStream.Length) is { Type: >= FirstBlip and <= LastBlip } record
            ? (FindPicture(delayStream, record.HeaderStart, record.End, budget), delayStream)
            : (ArtPicture.Unreadable, data);
    }

    /// <summary>The first JPEG or PNG in a run of records, their containers and file blocks included.</summary>
    public static ArtPicture FindPicture(ReadOnlySpan<byte> data, int start, int end, SecurityBudget budget, int depth = 0)
    {
        if (depth > MaxDepth) return ArtPicture.Unreadable;
        var found = ArtPicture.Empty;
        while (start < end)
        {
            budget.Step();
            if (RecordAt(data, start, end) is not { } record) return ArtPicture.Unreadable;
            if (record.IsContainer || record.Type == FileBlock)
            {
                int from = record.Start;
                if (record.Type == FileBlock)
                {
                    if (record.End - record.Start < FileBlockLength) return ArtPicture.Unreadable;
                    from += FileBlockLength + data[record.Start + NameLengthOffset];
                }
                var inner = from <= record.End ? FindPicture(data, from, record.End, budget, depth + 1) : ArtPicture.Unreadable;
                if (inner.IsImage) return inner;
                if (inner.Unsupported) found = inner;
            }
            else if (RasterFormat(record.Type) is "jpeg" or "png")
            {
                int from = record.Start + PictureHeaderLength(record.Instance);
                return from < record.End
                    ? new ArtPicture(RasterFormat(record.Type), from, record.End, false)
                    : ArtPicture.Unreadable;
            }
            else if (record.Type is >= FirstBlip and <= LastBlip)
            {
                found = ArtPicture.Unreadable;
            }
            start = record.End;
        }
        return found;
    }

    /// <summary>The format of a raster picture record, or null for a metafile and any other record.</summary>
    public static string? RasterFormat(int recordType) => recordType switch
    {
        0xF01D or 0xF02A => "jpeg",
        0xF01E => "png",
        0xF01F => "dib",
        _ => null,
    };

    /// <summary>One or two 16-byte ids, told apart by the low bit of the instance, and a tag byte.</summary>
    public static int PictureHeaderLength(int instance) => (instance & 1) != 0 ? 33 : 17;
}
