// Derived from OfficeIMO.Project (MIT, Copyright (c) 2022 Evotec): Native/ProjectNativeTable.Legacy8.cs.
// Changed: reading only; a value that cannot be read is left out and counted. See README.md.

using XRay.Content.Core;
using XRay.Content.Internal.Cfb;

namespace XRay.Content.Internal.Project;

internal sealed partial class MppTable
{
    /// <summary>
    /// A table of Project 98: fixed records whose descriptor is a property list, and a stream of 36-byte blocks for
    /// the values that do not fit, addressed by the complement of their position.
    /// </summary>
    public MppTable(CompoundFile file, string root, string table, MppValue descriptor)
    {
        _file = file;
        _prefix = root + "/" + table + "/";
        IsLegacy8 = true;
        var layout = MppProperties.Read(descriptor.Span.ToArray());
        if (!layout.TryGetValue(1, out var map) || !layout.TryGetValue(5, out var widthValue) || !layout.TryGetValue(7, out var presenceValue)
            || !layout.TryGetValue(6, out var stateValue))
            throw new InvalidDataException("The Project 98 file's description of " + table + " is incomplete");
        int width = widthValue.Int32(), presence = presenceValue.Int32(), stateOffset = stateValue.Int32();
        int fieldCount = map.Length / 24, flagBytes = (fieldCount + 7) / 8;
        if (fieldCount > MaxFields || width is < 4 or > 1024 * 1024 || presence < 0 || presence > width - flagBytes
            || stateOffset < 0 || stateOffset > width - 4)
            throw new InvalidDataException("The Project 98 file's description of " + table + " is damaged");

        var deferred = new List<MppField>();
        var indirect = new HashSet<uint>();
        for (int i = 0; i < fieldCount; i++)
        {
            var entry = map.Slice(i * 24, 24);
            int type = entry.UInt16(16), attributes = entry.Int32(12);
            var field = new MppField
            {
                Id = entry.UInt32(8),
                Position = i,
                Offset = entry.UInt16(4),
                Size = entry.UInt16(18),
                Type = type,
                Source = type == 100 ? 18 : (attributes & 128) != 0 ? 4 : 10,
                Mask = type == 100 ? 1u << (entry.UInt16(20) & 31) : 0,
            };
            if (!Fields.TryAdd(field.Id, field)) continue;
            if (field.Source == 4) deferred.Add(field);
            if ((attributes & 160) == 128) indirect.Add(field.Id);
        }

        byte[] fixedBytes = Stream("FixFix   0") ?? throw new InvalidDataException("The Project 98 file has no records in " + table);
        byte[] blocks = Stream("FixDeferFix   0") ?? [];
        // Every block is in one chain, so all chains together are no longer than the stream.
        long budget = blocks.Length;
        for (int offset = 0; offset <= fixedBytes.Length - width; offset += width)
        {
            Cancel.ThrowIfRequested();
            var data = new MppValue(fixedBytes, offset, width);
            int uid = data.Int32();
            if (uid < 0) continue;
            uint state = data.UInt32(stateOffset);
            if ((state & 6) != 0) continue;
            // The first layout of Project 98 keeps a deleted row's number and marks it with a state of its own.
            if (state == 1 && uid > 0 && (table == "TBkndTask" && width == 316 && stateOffset == 272
                || table == "TBkndAssn" && width == 204 && stateOffset == 168)) continue;

            var flags = new byte[8 + flagBytes];
            data.Slice(presence, flagBytes).Span.CopyTo(flags.AsSpan(8));
            var indexed = new Dictionary<int, MppValue>();
            if (layout.TryGetValue(8, out var indexedAt) && indexedAt.Int32() is >= 0 and var at && at <= width - 4 && data.Int32(at) is < 0 and var list)
                ReadIndexed(ReadChain(blocks, ~list, ref budget), indexed);

            foreach (var field in deferred)
            {
                if ((flags[8 + field.Position / 8] & (1 << (field.Position % 8))) == 0) continue;
                byte[]? bytes;
                if (indexed.TryGetValue(field.Position, out var value))
                {
                    if (!indirect.Contains(field.Id)) { _variable.TryAdd((uid, field.Id), value); continue; }
                    if (value.Length < 4 || value.Int32() is -1 or 0) continue;
                    bytes = ReadChain(blocks, ~value.Int32(), ref budget);
                }
                else
                {
                    if (field.Offset > width - 4 || data.Int32(field.Offset) is -1 or 0) continue;
                    bytes = ReadChain(blocks, ~data.Int32(field.Offset), ref budget);
                }
                if (bytes is null) { Unreadable++; continue; }
                _variable.TryAdd((uid, field.Id), new MppValue(bytes));
            }
            Records.Add(new MppRecord(this, data, new MppValue(flags), null, null) { Uid = uid });
        }
    }

    private static void ReadIndexed(byte[]? bytes, Dictionary<int, MppValue> values)
    {
        if (bytes is null) return;
        var entries = new MppValue(bytes);
        for (int at = 0; at <= entries.Length - 8;)
        {
            int length = entries.Int32(at), position = entries.Int32(at + 4);
            if (length < 0 || length > entries.Length - at - 8) return;
            values.TryAdd(position, entries.Slice(at + 8, length));
            at += 8 + length + (length & 1);
        }
    }

    /// <summary>A value of the block stream: each block names the next, and the first one gives the length.</summary>
    private static byte[]? ReadChain(byte[] blocks, int start, ref long budget)
    {
        if (start < 4 || start > blocks.Length - 8) return null;
        var stream = new MppValue(blocks);
        int length = stream.Int32(start + 4);
        if (length < 0 || length > budget) return null;
        budget -= length;
        var result = new byte[length];
        int written = 0, offset = start, header = 8;
        while (written < length)
        {
            // The bytes left to write bound the walk, so a chain that runs in a circle ends too.
            int take = Math.Min(36 - header, length - written);
            if (offset < 4 || offset > blocks.Length - header - take) return null;
            stream.Slice(offset + header, take).Span.CopyTo(result.AsSpan(written));
            written += take;
            offset = stream.Int32(offset);
            header = 4;
        }
        return result;
    }
}
