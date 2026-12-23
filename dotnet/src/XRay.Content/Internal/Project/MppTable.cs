// Derived from OfficeIMO.Project (MIT, Copyright (c) 2022 Evotec): Native/ProjectNativeTable.cs.
// Changed: reading only; the streams come from this package's compound file reader; a field, value or record that
// cannot be read is left out and counted instead of failing the file. See README.md.

using XRay.Content.Core;
using XRay.Content.Internal.Cfb;

namespace XRay.Content.Internal.Project;

/// <summary>Where the file keeps one field of a table's records. The file itself says it, in a field map.</summary>
internal sealed class MppField
{
    public uint Id, Mask;
    public int Offset, Source, Type, Size, Position;
    public bool Secondary;

    /// <summary>The value is in the table's variable data, not in its fixed records.</summary>
    public bool IsVariable => Source is 0 or 4 or 6 or 23;
    public bool IsFixed => Source == 10;
    public bool IsFlag => Source is 18 or 19 or 22;
}

/// <summary>
/// One table (tasks, resources, assignments or links): fixed records, a bitmap per record that says which fields it
/// has, and variable values addressed by record and field.
/// </summary>
internal sealed partial class MppTable
{
    private const uint Magic = 0xFADFADBA;

    /// <summary>More fields than any version of Project has.</summary>
    private const int MaxFields = 8192;

    public readonly Dictionary<uint, MppField> Fields = [];
    public readonly List<MppRecord> Records = [];

    /// <summary>Values and records the file refers to and does not have.</summary>
    public int Unreadable { get; private set; }

    public bool IsLegacy8 { get; }

    private readonly Dictionary<(int Uid, uint Field), MppValue> _variable = [];
    private readonly CompoundFile _file;
    private readonly string _prefix;

    public MppTable(CompoundFile file, string root, string table, MppValue primaryMap, MppValue? extendedMap, int version)
    {
        _file = file;
        _prefix = root + "/" + table + "/";
        ReadMap(primaryMap, secondary: false);
        int primaryFields = Fields.Count;
        if (extendedMap is { } extended) ReadMap(extended, secondary: true);
        ReadVariable(version);

        byte[] fixedBytes = Stream("FixedData") ?? [];
        var data = new MppValue(fixedBytes);
        var meta = new MppValue(Stream("FixedMeta") ?? throw new InvalidDataException("The Project file has no records in " + table));
        if (meta.Length < 16 || meta.UInt32() != Magic) throw new InvalidDataException("The Project file's record index in " + table + " is damaged");

        int width = 9 + primaryMap.Length / 28 / 8;
        int count = Count(meta, width, out int stride);

        byte[]? secondMetaBytes = Stream("Fixed2Meta"), secondBytes = Stream("Fixed2Data");
        MppValue? secondMeta = null;
        int secondStride = 0;
        if (secondMetaBytes is { Length: > 16 } && secondBytes is not null)
        {
            var candidate = new MppValue(secondMetaBytes);
            int secondWidth = 9 + (Fields.Count - primaryFields) / 8;
            if (candidate.UInt32() == Magic && Count(candidate, secondWidth, out secondStride) > 0) secondMeta = candidate;
        }

        int mainSize = Extent(secondary: false), secondSize = Extent(secondary: true);
        for (int i = 0; i < count; i++)
        {
            Cancel.Every(i, 0xFF);
            var flags = meta.Slice(16 + i * stride, stride);
            // Deleted and reserved rows keep a short record that is not one of the plan's.
            if ((flags.UInt16() & 6) != 0) continue;
            if (data.Clip(flags.Int32(4), mainSize) is not { Length: > 0 } record) { Unreadable++; continue; }
            MppValue? second = null, secondFlags = null;
            if (secondMeta is { } index && 16 + (long)(i + 1) * secondStride <= index.Length)
            {
                var part = index.Slice(16 + i * secondStride, secondStride);
                second = new MppValue(secondBytes!).Clip(part.Int32(4), secondSize);
                if (second is not null) secondFlags = part;
            }
            Records.Add(new MppRecord(this, record, flags, second, secondFlags));
        }
    }

    private int Extent(bool secondary) => Fields.Values.Where(f => f.IsFixed && f.Secondary == secondary)
        .Select(f => f.Offset + f.Size).DefaultIfEmpty(0).Max();

    /// <summary>
    /// How many records an index has, and how wide its entries are. The entries hold a bit per field, so their width
    /// follows from the map; a producer can leave old entries after the ones it counts, or use a wider entry.
    /// </summary>
    private static int Count(MppValue meta, int width, out int stride)
    {
        int payload = meta.Length - 16, declared = meta.Int32(8);
        stride = width;
        if (declared <= 0 || payload < 8) return 0;
        bool regular = payload % width == 0 && payload / width >= declared;
        if (!regular && payload % declared == 0 && payload / declared is >= 8 and <= 4096) stride = payload / declared;
        return Math.Min(declared, payload / stride);
    }

    private void ReadMap(MppValue map, bool secondary)
    {
        int entries = map.Length / 28;
        if (entries > MaxFields) throw new InvalidDataException("The Project file's field map is damaged");
        int primary = Fields.Count;
        for (int i = 0; i < entries; i++)
        {
            var entry = map.Slice(i * 28, 28);
            var field = new MppField
            {
                Mask = entry.UInt32(),
                Offset = entry.Int32(4),
                Source = entry.Int32(8),
                Id = entry.UInt32(12),
                Type = entry.UInt16(20),
                Size = entry.UInt16(22),
                Secondary = secondary,
                Position = i - (secondary ? primary : 0),
            };
            // The extended map repeats the primary one before its own fields.
            if (field.Position < 0 || field.IsFixed && (field.Offset is < 0 or > 1024 * 1024 || field.Size == 0)) continue;
            Fields.TryAdd(field.Id, field);
        }
    }

    private void ReadVariable(int version)
    {
        var meta = new MppValue(Stream("VarMeta") ?? []);
        var data = new MppValue(Stream("Var2Data") ?? []);
        if (meta.Length < 24) return;
        if (meta.UInt32() != Magic) throw new InvalidDataException("The Project file's value index is damaged");
        bool packed = version == 9;
        int stride = packed ? 8 : 12;
        var packedFields = new Dictionary<uint, uint>();
        if (packed)
            foreach (var field in Fields.Values)
                if (field.IsVariable) packedFields.TryAdd((uint)(field.Offset >> 16) & 255, field.Id);

        int count = Math.Min((meta.Length - 24) / stride, Math.Max(0, meta.Int32(8)));
        for (int i = 0; i < count; i++)
        {
            Cancel.Every(i, 0xFFF);
            var entry = meta.Slice(24 + i * stride, stride);
            uint uid = entry.UInt32(), fieldId;
            if (packed)
            {
                if (!packedFields.TryGetValue(uid >> 24, out fieldId)) continue;
                uid &= 0x00FFFFFF;
            }
            else
            {
                fieldId = entry.UInt32(8);
            }
            int offset = entry.Int32(4);
            if (offset < 0 || offset > data.Length - 4) { Unreadable++; continue; }
            int length = data.Int32(offset);
            if (length < 0 || length > data.Length - offset - 4) { Unreadable++; continue; }
            _variable.TryAdd(((int)uid, fieldId), data.Slice(offset + 4, length));
        }
    }

    public MppValue? Variable(int uid, uint field) => _variable.TryGetValue((uid, field), out var value) ? value : null;

    private byte[]? Stream(string name) => _file.TryReadStream(_prefix + name);
}

/// <summary>One row of a table. A field it does not have, or that does not fit, is null.</summary>
internal sealed class MppRecord
{
    private readonly MppTable _table;
    private readonly MppValue _data, _flags;
    private readonly MppValue? _second, _secondFlags;

    /// <summary>The key of the record's variable values.</summary>
    public int Uid;

    public MppRecord(MppTable table, MppValue data, MppValue flags, MppValue? second, MppValue? secondFlags)
    {
        _table = table;
        _data = data;
        _flags = flags;
        _second = second;
        _secondFlags = secondFlags;
    }

    public MppValue? Value(uint id)
    {
        if (_table.Fields.TryGetValue(id, out var field) && field.IsFixed)
        {
            if (!Present(field)) return null;
            var data = field.Secondary ? _second : _data;
            return data is { } d && field.Offset <= d.Length - field.Size ? d.Slice(field.Offset, field.Size) : null;
        }
        return _table.Variable(Uid, id);
    }

    private bool Present(MppField field)
    {
        int at = 8 + field.Position / 8;
        return (field.Secondary ? _secondFlags : _flags) is { } flags && at < flags.Length
            && (flags.Byte(at) & (1 << (field.Position % 8))) != 0;
    }

    public bool? Boolean(uint id)
    {
        if (!_table.Fields.TryGetValue(id, out var field) || !field.IsFlag) return null;
        if (!_table.IsLegacy8) return Present(field);
        return Present(field) && field.Offset <= _data.Length - 4 ? (_data.UInt32(field.Offset) & field.Mask) != 0 : null;
    }

    public int? Integer(uint id) => Value(id) switch
    {
        { Length: 2 } v => v.Int16(),
        { Length: >= 4 } v => v.Int32(),
        _ => null,
    };

    public string? Text(uint id) => Value(id) is { Length: > 1 } v && v.Text() is { Length: > 0 } text ? text : null;

    public DateTime? Date(uint id) => Value(id)?.Date();

    public decimal? Number(uint id)
    {
        if (Value(id) is not { } value) return null;
        // Project 98 has whole numbers where the later versions have floating point.
        if (value.Length == 4) return _table.IsLegacy8 ? value.Int32() : null;
        if (value.Length == 6) return _table.IsLegacy8 ? value.UInt32() | ((long)value.Int16(4) << 32) : null;
        if (value.Length != 8) return null;
        double number = value.Double();
        return double.IsFinite(number) && Math.Abs(number) < 1e24 ? (decimal)number : null;
    }
}
