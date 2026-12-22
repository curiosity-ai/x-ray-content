using System.Buffers.Binary;
using System.Text;
using XRay.Content.Core;
using XRay.Content.Types;
using static XRay.Content.Internal.Geo.SummaryText;

namespace XRay.Content.Internal.Geo;

/// <summary>
/// The dBASE table beside a shapefile: its fields and the rows not marked as deleted. Ported from Rust `parse_dbf` in
/// `extractors/shapefile.rs`, which reads the table apart from the DBF extractor: fields as they are stored, no memo file.
/// </summary>
internal sealed class AttributeTable
{
    private const int MaxFields = 2046, HeaderLength = 32, DescriptorLength = 32, MaxCellBytes = 256;

    private readonly record struct Field(string Name, byte Type, int Length, byte Decimals);

    private readonly List<Field> _fields = [];
    private readonly List<List<string>> _rows = [];
    private long _declared, _available;
    private int _deleted;
    private bool _truncated, _latin1;

    private long Live => _available - _deleted;

    private static string TypeName(byte code) => (char)code switch
    {
        'C' => "Character",
        'N' => "Numeric",
        'F' => "Float",
        'D' => "Date",
        'L' => "Logical",
        'M' => "Memo",
        'G' => "General",
        'B' => "Binary",
        'I' => "Integer",
        'Y' => "Currency",
        'T' => "DateTime",
        'O' => "Double",
        '+' => "Autoincrement",
        var other => $"Unknown ({other})",
    };

    /// <summary>UTF-8, or else ISO-8859-1: the file's code page is not recorded reliably.</summary>
    private static string Decode(ReadOnlySpan<byte> bytes, ref bool latin1)
    {
        if (System.Text.Unicode.Utf8.IsValid(bytes)) return Clip(Encoding.UTF8.GetString(bytes), MaxCellBytes);
        latin1 = true;
        return Clip(Encoding.Latin1.GetString(bytes), MaxCellBytes);
    }

    /// <summary>Each row kept is charged to the budget's table cells; past the limit records are only counted.</summary>
    public static AttributeTable Parse(ReadOnlySpan<byte> content, SecurityBudget budget)
    {
        if (content.Length < 12) throw new InvalidDataException("dBASE file is shorter than its header");
        int headerLength = BinaryPrimitives.ReadUInt16LittleEndian(content[8..]);
        int recordLength = BinaryPrimitives.ReadUInt16LittleEndian(content[10..]);
        if (headerLength < HeaderLength + 1 || headerLength > content.Length)
            throw new InvalidDataException("dBASE header length is outside the file");
        if (recordLength == 0) throw new InvalidDataException("dBASE record length is zero");

        var table = new AttributeTable { _declared = BinaryPrimitives.ReadUInt32LittleEndian(content[4..]) };
        table.ReadFields(content[..headerLength]);
        if (table._fields.Sum(f => f.Length) + 1 > recordLength)
            throw new InvalidDataException("dBASE field lengths exceed the record length");

        var body = content[headerLength..];
        table._available = Math.Min(table._declared, body.Length / recordLength);
        for (int i = 0; i < table._available; i++)
        {
            Cancel.Every(i, 0xFFF);
            var record = body.Slice(i * recordLength, recordLength);
            if (record[0] == '*') { table._deleted++; continue; }
            if (table._fields.Count == 0 || table._truncated) continue;
            if (!budget.TryAddCells(table._rows.Count == 0 ? 2 * table._fields.Count : table._fields.Count))
            {
                table._truncated = true;
                LimitWarnings.MarkReached("max_table_cells");
                continue;
            }
            int at = 1;
            var row = new List<string>(table._fields.Count);
            foreach (var field in table._fields)
            {
                row.Add(Decode(record.Slice(at, field.Length), ref table._latin1));
                at += field.Length;
            }
            table._rows.Add(row);
        }
        return table;
    }

    private void ReadFields(ReadOnlySpan<byte> header)
    {
        bool ignored = false;
        for (int at = HeaderLength; ; at += DescriptorLength)
        {
            if (at >= header.Length) throw new InvalidDataException("dBASE field descriptors are not terminated");
            if (header[at] == 0x0D) return;
            if (at + DescriptorLength > header.Length) throw new InvalidDataException("dBASE field descriptor extends past the header");
            if (_fields.Count >= MaxFields) throw new InvalidDataException($"dBASE file declares more than {MaxFields} fields");
            var descriptor = header.Slice(at, DescriptorLength);
            var name = descriptor[..11];
            if (name.IndexOf((byte)0) is >= 0 and var end) name = name[..end];
            _fields.Add(new Field(Decode(name, ref ignored), descriptor[11], descriptor[16], descriptor[17]));
        }
    }

    public void Push(InternalDocumentBuilder builder, byte level)
    {
        builder.PushHeading(level, "Attributes", null, null);
        builder.PushMetadataBlock([("Records", Live.ToString()), ("Fields", _fields.Count.ToString())], null);
        if (_fields.Count > 0)
        {
            var rows = new List<List<string>> { new() { "Field", "Type", "Length", "Decimals" } };
            rows.AddRange(_fields.Select(f => new List<string> { f.Name, TypeName(f.Type), f.Length.ToString(), f.Decimals.ToString() }));
            builder.PushHeading((byte)(level + 1), "Fields", null, null);
            builder.PushTableFromCells(rows, null, null);
        }
        if (_rows.Count > 0)
        {
            var rows = new List<List<string>>(_rows.Count + 1) { _fields.Select(f => f.Name).ToList() };
            rows.AddRange(_rows);
            builder.PushHeading((byte)(level + 1), "Rows", null, null);
            builder.PushTableFromCells(rows, null, null);
        }
        if (_available < _declared)
            Warn(builder, "shapefile", $"dBASE header declares {_declared} records but only {_available} are present");
        if (_truncated)
            Warn(builder, "shapefile", $"Listed {_rows.Count} of {Live} attribute rows; security_limits.max_table_cells reached");
        if (_latin1) Warn(builder, "shapefile", "Non-UTF-8 attribute text was decoded as ISO-8859-1");
    }

    public Dictionary<string, object?> Metadata() => new()
    {
        ["record_count"] = Live,
        ["deleted_record_count"] = _deleted,
        ["fields"] = _fields.Select(f => new Dictionary<string, object?>
        {
            ["name"] = f.Name, ["type"] = TypeName(f.Type), ["length"] = f.Length, ["decimals"] = f.Decimals,
        }).ToList(),
    };
}
