using System.Buffers.Binary;
using XRay.Content.Core;
using XRay.Content.Types;
using static XRay.Content.Internal.Geo.SummaryText;

namespace XRay.Content.Internal.Geo;

/// <summary>
/// The records of an ESRI <c>.shp</c>: type, parts, points and bounding box of each, without their coordinates. Ported from
/// Rust `extractors/shapefile.rs`.
/// </summary>
internal sealed class ShapeFile
{
    private const int HeaderLength = 100, RecordHeaderLength = 8, Columns = 8, MultiPatch = 31;
    private const double NoData = -1e38;

    private enum Layout { Null, Point, MultiPoint, Parts }

    private readonly record struct ShapeType(string Name, Layout Layout, bool HasZ, bool HasM);

    private readonly record struct Feature(uint Number, string Type, int? Parts, int? Points, double[]? Bounds);

    private ShapeType _type;
    private readonly double[] _bounds = new double[8];
    private readonly List<Feature> _features = [];
    private int _records, _nulls;
    private long _points;
    private bool _truncated;
    private string? _warning;

    private bool HasM => _type.HasM && _bounds[6] > NoData && _bounds[7] > NoData;

    private static ShapeType? TypeOf(int code) => code switch
    {
        0 => new("Null", Layout.Null, false, false),
        1 => new("Point", Layout.Point, false, false),
        3 => new("PolyLine", Layout.Parts, false, false),
        5 => new("Polygon", Layout.Parts, false, false),
        8 => new("MultiPoint", Layout.MultiPoint, false, false),
        11 => new("PointZ", Layout.Point, true, true),
        13 => new("PolyLineZ", Layout.Parts, true, true),
        15 => new("PolygonZ", Layout.Parts, true, true),
        18 => new("MultiPointZ", Layout.MultiPoint, true, true),
        21 => new("PointM", Layout.Point, false, true),
        23 => new("PolyLineM", Layout.Parts, false, true),
        25 => new("PolygonM", Layout.Parts, false, true),
        28 => new("MultiPointM", Layout.MultiPoint, false, true),
        MultiPatch => new("MultiPatch", Layout.Parts, true, true),
        _ => null,
    };

    /// <summary>
    /// Reads the records. Each one listed is charged to the budget's table cells; past the limit they are only counted.
    /// </summary>
    public static ShapeFile Parse(ReadOnlySpan<byte> content, SecurityBudget budget)
    {
        if (content.Length < HeaderLength)
            throw new InvalidDataException($"Shapefile is {content.Length} bytes, shorter than its {HeaderLength}-byte header");
        if (BinaryPrimitives.ReadUInt32BigEndian(content) != 9994) throw new InvalidDataException("Not a shapefile: file code is not 9994");
        if (BinaryPrimitives.ReadUInt32LittleEndian(content[28..]) != 1000)
            throw new InvalidDataException("Unsupported shapefile version (expected 1000)");
        int code = BinaryPrimitives.ReadInt32LittleEndian(content[32..]);
        var file = new ShapeFile { _type = TypeOf(code) ?? throw new InvalidDataException($"Unknown shapefile shape type {code}") };
        for (int i = 0; i < 8; i++) file._bounds[i] = Double(content, 36 + i * 8);

        // The declared length counts 16-bit words. Where the file is shorter, the bytes present are read.
        long limit = BinaryPrimitives.ReadUInt32BigEndian(content[24..]) * 2L;
        if (limit > content.Length)
            file._warning = $"Header declares {limit} bytes but the file holds {content.Length}; reading the bytes present";
        if (limit < HeaderLength || limit > content.Length) limit = content.Length;

        long offset = HeaderLength;
        while (offset + RecordHeaderLength <= limit)
        {
            Cancel.Every(file._records, 0xFFF);
            var header = content[(int)offset..];
            long start = offset + RecordHeaderLength, end = start + BinaryPrimitives.ReadUInt32BigEndian(header[4..]) * 2L;
            if (end > limit || end - start < 4) { file.Stop(offset, "record extends past the end of the file"); break; }
            if (Read(content[(int)start..(int)end], code, BinaryPrimitives.ReadUInt32BigEndian(header)) is not { } feature)
            {
                file.Stop(offset, "record content is malformed");
                break;
            }
            file._records++;
            if (feature.Type == "Null") file._nulls++;
            file._points += feature.Points ?? 0;
            if (!file._truncated && budget.TryAddCells(file._features.Count == 0 ? 2 * Columns : Columns)) file._features.Add(feature);
            else if (!file._truncated)
            {
                file._truncated = true;
                LimitWarnings.MarkReached("max_table_cells");
            }
            offset = end;
        }
        return file;
    }

    /// <summary>Keeps what was read when later records are malformed; fails when nothing was readable.</summary>
    private void Stop(long offset, string reason)
    {
        if (_records == 0) throw new InvalidDataException($"Invalid shapefile: first record at byte {offset}: {reason}");
        _warning = $"Stopped after {_records} records: the record at byte {offset}: {reason}";
    }

    private static double Double(ReadOnlySpan<byte> bytes, int at) => BinaryPrimitives.ReadDoubleLittleEndian(bytes[at..]);

    private static Feature? Read(ReadOnlySpan<byte> record, int fileCode, uint number)
    {
        int code = BinaryPrimitives.ReadInt32LittleEndian(record);
        if (code == 0) return new Feature(number, "Null", null, null, null);
        if (code != fileCode || TypeOf(code) is not { } type) return null;
        if (type.Layout == Layout.Point)
        {
            if (record.Length < 20) return null;
            double x = Double(record, 4), y = Double(record, 12);
            return new Feature(number, type.Name, null, 1, [x, y, x, y]);
        }
        bool hasParts = type.Layout == Layout.Parts;
        int pointsAt = hasParts ? 40 : 36;
        if (record.Length < pointsAt + 4) return null;
        int parts = hasParts ? BinaryPrimitives.ReadInt32LittleEndian(record[36..]) : 0;
        int points = BinaryPrimitives.ReadInt32LittleEndian(record[pointsAt..]);
        if (points < 0 || parts < 0) return null;

        // The prefix, the part indexes, a MultiPatch's part types, the XY points and the Z block; the M block may be left out.
        long required = pointsAt + 4 + (long)parts * (code == MultiPatch ? 8 : 4) + points * 16L + (type.HasZ ? points * 8L + 16 : 0);
        if (required > record.Length) return null;
        return new Feature(number, type.Name, hasParts ? parts : null, points,
            [Double(record, 4), Double(record, 12), Double(record, 20), Double(record, 28)]);
    }

    private string DescribeBounds()
    {
        string Range(int low, int high) => $"{NumberText.Shortest(_bounds[low])} to {NumberText.Shortest(_bounds[high])}";
        string text = $"X {Range(0, 2)}, Y {Range(1, 3)}";
        if (_type.HasZ) text += $", Z {Range(4, 5)}";
        if (HasM) text += $", M {Range(6, 7)}";
        return text;
    }

    public void Push(InternalDocumentBuilder builder, CoordinateSystem? crs, byte level)
    {
        builder.PushHeading(level, "Geometry", null, null);
        var entries = new List<(string, string)>
        {
            ("Geometry type", _type.Name), ("Features", _records.ToString()), ("Bounding box", DescribeBounds()),
        };
        if (crs is not null) entries.Add(("CRS", crs.Label));
        builder.PushMetadataBlock(entries, null);
        if (_features.Count > 0)
        {
            var rows = new List<List<string>>(_features.Count + 1)
            {
                new() { "Record", "Type", "Parts", "Points", "X min", "Y min", "X max", "Y max" },
            };
            foreach (var f in _features)
            {
                var row = new List<string>(Columns) { f.Number.ToString(), f.Type, f.Parts?.ToString() ?? "", f.Points?.ToString() ?? "" };
                for (int i = 0; i < 4; i++) row.Add(f.Bounds is { } b ? NumberText.Shortest(b[i]) : "");
                rows.Add(row);
            }
            builder.PushHeading((byte)(level + 1), "Feature records", null, null);
            builder.PushTableFromCells(rows, null, null);
        }
        if (_truncated)
            Warn(builder, "shapefile", $"Listed {_features.Count} of {_records} features; security_limits.max_table_cells reached");
        if (_warning is not null) Warn(builder, "shapefile", _warning);
    }

    public Dictionary<string, object?> Metadata()
    {
        double?[] Range(int low, int high) => [Finite(_bounds[low]), Finite(_bounds[high])];
        return new()
        {
            ["geometry_type"] = _type.Name,
            ["feature_count"] = _records,
            ["null_feature_count"] = _nulls,
            ["point_count"] = _points,
            ["bounds"] = new Dictionary<string, object?>
            {
                ["x"] = Range(0, 2), ["y"] = Range(1, 3), ["z"] = _type.HasZ ? Range(4, 5) : null, ["m"] = HasM ? Range(6, 7) : null,
            },
        };
    }
}
