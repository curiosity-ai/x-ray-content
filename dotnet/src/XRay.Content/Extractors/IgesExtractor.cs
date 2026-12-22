// Ported from Rust `crates/xberg/src/extractors/iges.rs` and `iges/names.rs`.

using System.Globalization;
using System.Text;
using XRay.Content.Core;
using XRay.Content.Types;
using static XRay.Content.Internal.Geo.SummaryText;

namespace XRay.Content.Extractors;

/// <summary>
/// IGES, a CAD exchange format of 80-column records whose 73rd column names their section: the description, the header, how
/// many entities of each type there are, and the strings of General Note and Name entities. Geometry is left out.
/// </summary>
public sealed class IgesExtractor : IExtractor
{
    private const string Source = "iges", NoteName = "General Note";
    private const int Payload = 72, FieldLength = 8, ParameterLength = 64;
    private const uint Note = 212, Property = 406, NameForm = 15;
    private const int MaxEntities = 5_000_000, MaxEntityTypes = 1000, MaxSectionBytes = 65_536, MaxParameterRecords = 1_000_000;
    private const int MaxCandidates = 10_000, MaxListed = 1000, MaxLinesPerEntity = 64, MaxStringsPerNote = 64, MaxFieldBytes = 256;
    private const int GlobalFields = 26, NoteFieldsBeforeText = 11;

    public IEnumerable<string> SupportedMimeTypes => [Mime.IgesMimeType];

    public int Priority => 60;

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        long limit = (config.SecurityLimits ?? new SecurityLimits()).MaxContentSize;
        if (content.Length > limit)
            throw new InvalidDataException($"IGES file is {content.Length} bytes, above the {limit} byte content limit");
        if (!MimeSniffers.HasIgesStart(content))
            throw new InvalidDataException("Not an IGES file: expected an `S` start record with the section letter in column 73");

        byte[] body = MimeSniffers.TrimIgesTail(content).ToArray();
        var model = new Model(body);
        model.Read();
        return model.Build(mimeType);
    }

    private static uint? ParseNumber(ReadOnlySpan<byte> bytes)
    {
        bytes = bytes.Trim(" \t\r\n\f"u8);
        return uint.TryParse(bytes, NumberStyles.None, CultureInfo.InvariantCulture, out uint value) ? value : null;
    }

    private static uint? DirectoryField(ReadOnlySpan<byte> record, int index) => ParseNumber(record.Slice(index * FieldLength, FieldLength));

    /// <summary>Delimited parameters; a string is written <c>nHtext</c> and may hold the delimiters.</summary>
    private ref struct Parameters(ReadOnlySpan<byte> data, byte delimiter, byte recordEnd)
    {
        private ReadOnlySpan<byte> _rest = data;
        private bool _done;
        public byte RecordEnd = recordEnd;

        public bool Next(out ReadOnlySpan<byte> value)
        {
            value = default;
            if (_done) return false;
            _rest = _rest.TrimStart((byte)' ');
            int digits = _rest.IndexOfAnyExceptInRange((byte)'0', (byte)'9');
            bool text = digits is > 0 and <= 9 && _rest[digits] == 'H';
            if (text)
            {
                int length = int.Parse(_rest[..digits], NumberStyles.None, CultureInfo.InvariantCulture);
                _rest = _rest[(digits + 1)..];
                // A length past the data cannot be honoured; the text then ends with the record.
                if (length > _rest.Length) length = _rest.IndexOf(RecordEnd) is >= 0 and var at ? at : _rest.Length;
                value = _rest[..length];
                _rest = _rest[length..];
            }
            int end = _rest.IndexOfAny(delimiter, RecordEnd);
            if (!text) value = (end < 0 ? _rest : _rest[..end]).Trim(" \t\r\n\f"u8);
            _done = end < 0 || _rest[end] != delimiter;
            _rest = end < 0 ? default : _rest[(end + 1)..];
            return true;
        }
    }

    private readonly record struct Candidate(uint Kind, uint Pointer, uint Lines, string Label);

    private sealed class Model(byte[] body)
    {
        private readonly List<string> _start = [], _warnings = [];
        private readonly MemoryStream _globalBytes = new();
        private readonly SortedDictionary<uint, int> _types = [];
        private readonly List<Candidate> _candidates = [];
        private readonly List<(uint Sequence, int Offset)> _parameters = [];
        private readonly List<List<string>> _texts = [];
        private readonly int[] _counts = new int[4];
        private uint[]? _declared;
        private readonly List<string> _global = [];
        private byte _delimiter = (byte)',', _recordEnd = (byte)';';
        private (int Offset, uint Sequence)? _directory;
        private int _entities, _otherTypes, _candidateTotal, _textTotal, _startBytes, _malformed, _unknown, _oversized, _lostParameters;
        private bool _overflow, _sorted = true, _nonAscii, _fixed;

        public void Read()
        {
            _fixed = body.AsSpan().IndexOfAny((byte)'\n', (byte)'\r') < 0;
            for (int at = 0, record = 0; at < body.Length; record++)
            {
                Cancel.Every(record, 0xFFFF);
                var rest = body.AsSpan(at);
                int length;
                if (_fixed) length = Math.Min(MimeSniffers.IgesRecord, rest.Length);
                else
                {
                    int blank = rest.IndexOfAnyExcept((byte)'\n', (byte)'\r');
                    if (blank < 0) break;
                    at += blank;
                    rest = rest[blank..];
                    length = rest.IndexOfAny((byte)'\n', (byte)'\r') is >= 0 and var end ? end : rest.Length;
                }
                Add(at, length);
                at += length;
            }
            if (_directory is not null) _malformed++;
            ReadGlobal();
            ReadTexts();
            CollectWarnings();
        }

        private void Add(int offset, int length)
        {
            if (length <= Payload) { _malformed++; return; }
            if (length > MimeSniffers.IgesRecord) _oversized++;
            var record = body.AsSpan(offset, length);
            var payload = record[..Payload];
            uint? sequence = ParseNumber(record[(Payload + 1)..]);
            switch ((char)record[Payload])
            {
                case 'S':
                    _counts[0]++;
                    _nonAscii |= !Ascii.IsValid(payload);
                    if (_startBytes >= MaxSectionBytes) { _overflow = true; break; }
                    _startBytes += Payload;
                    _start.Add(Encoding.UTF8.GetString(payload).TrimEnd());
                    break;
                case 'G':
                    _counts[1]++;
                    if (_globalBytes.Length < MaxSectionBytes) _globalBytes.Write(payload);
                    else _overflow = true;
                    break;
                case 'D':
                    _counts[2]++;
                    if (sequence is { } directory) AddDirectory(offset, directory);
                    else _malformed++;
                    break;
                case 'P':
                    _counts[3]++;
                    if (sequence is not { } parameter) { _malformed++; break; }
                    if (_parameters.Count >= MaxParameterRecords) { _lostParameters++; break; }
                    if (_parameters.Count > 0 && parameter <= _parameters[^1].Sequence) _sorted = false;
                    _parameters.Add((parameter, offset));
                    break;
                case 'T':
                    _declared = new uint[4];
                    for (int i = 0; i < Payload; i += FieldLength)
                        if ("SGDP"u8.IndexOf(payload[i]) is >= 0 and var section && ParseNumber(payload.Slice(i + 1, FieldLength - 1)) is { } count)
                            _declared[section] = count;
                    break;
                default: _unknown++; break;
            }
        }

        /// <summary>An entry is two records, an odd sequence number and the even one after it.</summary>
        private void AddDirectory(int offset, uint sequence)
        {
            if (_directory is { } first)
            {
                _directory = null;
                if (sequence != 0 && first.Sequence == sequence - 1)
                {
                    AddEntity(body.AsSpan(first.Offset, Payload), body.AsSpan(offset, Payload));
                    return;
                }
                _malformed++;
            }
            if (sequence % 2 == 1) _directory = (offset, sequence);
            else _malformed++;
        }

        private void AddEntity(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second)
        {
            if (DirectoryField(first, 0) is not { } kind || DirectoryField(second, 0) != kind) { _malformed++; return; }
            if (++_entities > MaxEntities) return;
            if (_types.TryGetValue(kind, out int count) || _types.Count < MaxEntityTypes) _types[kind] = count + 1;
            else _otherTypes++;

            if (kind != Note && !(kind == Property && DirectoryField(second, 4) == NameForm)) return;
            if (++_candidateTotal > MaxCandidates || DirectoryField(first, 1) is not { } pointer) return;
            _candidates.Add(new Candidate(kind, pointer, DirectoryField(second, 3) ?? 1, Field(second.Slice(7 * FieldLength, FieldLength))));
        }

        private static string Field(ReadOnlySpan<byte> bytes) => Clip(Encoding.UTF8.GetString(bytes), MaxFieldBytes);

        /// <summary>The header names its own delimiters in its first two fields.</summary>
        private void ReadGlobal()
        {
            ReadOnlySpan<byte> data = _globalBytes.ToArray();
            if (data.StartsWith("1H"u8) && data.Length > 2) _delimiter = data[2];
            var reader = new Parameters(data, _delimiter, _recordEnd);
            while (_global.Count < GlobalFields && reader.Next(out var value))
            {
                if (_global.Count == 1 && value.Length == 1) reader.RecordEnd = _recordEnd = value[0];
                _global.Add(Field(value));
            }
        }

        private string? Global(int number) => number <= _global.Count && _global[number - 1] is { Length: > 0 } text ? text : null;

        private void ReadTexts()
        {
            if (!_sorted) return;
            var data = new byte[MaxLinesPerEntity * ParameterLength];
            foreach (var entry in _candidates)
            {
                Cancel.ThrowIfRequested();
                int first = _parameters.BinarySearch((entry.Pointer, 0), Comparer<(uint Sequence, int Offset)>.Create((a, b) => a.Sequence.CompareTo(b.Sequence)));
                if (first < 0) continue;
                int lines = 0, wanted = (int)Math.Clamp(entry.Lines, 1, MaxLinesPerEntity);
                for (; lines < wanted && first + lines < _parameters.Count && _parameters[first + lines].Sequence == entry.Pointer + (ulong)lines; lines++)
                    body.AsSpan(_parameters[first + lines].Offset, ParameterLength).CopyTo(data.AsSpan(lines * ParameterLength));
                if (ReadText(entry, new Parameters(data.AsSpan(0, lines * ParameterLength), _delimiter, _recordEnd)) is not { } text) continue;
                text = Clip(text);
                if (text.Length == 0) continue;
                if (++_textTotal <= MaxListed)
                    _texts.Add([entry.Kind == Property ? "Property Name" : NoteName, entry.Label, text.Replace('\n', ' ').Replace('\r', ' ')]);
            }
        }

        private static string? ReadText(Candidate entry, Parameters reader)
        {
            if (!reader.Next(out _) || !reader.Next(out var countField) || ParseNumber(countField) is not { } count) return null;
            if (entry.Kind == Property) return reader.Next(out var name) ? Encoding.UTF8.GetString(name) : null;
            var strings = new List<string>();
            for (int i = 0; i < Math.Min(count, MaxStringsPerNote); i++)
            {
                for (int field = 0; field < NoteFieldsBeforeText; field++)
                    if (!reader.Next(out _)) return string.Join(" ", strings);
                if (!reader.Next(out var text)) break;
                if (Encoding.UTF8.GetString(text).Trim() is { Length: > 0 } line) strings.Add(line);
            }
            return string.Join(" ", strings);
        }

        private void CollectWarnings()
        {
            void When(bool condition, string message) { if (condition) _warnings.Add(message); }
            When(_declared is null, "IGES has no Terminate record; the file may be truncated");
            When(_fixed && body.Length % MimeSniffers.IgesRecord != 0,
                $"IGES data without line endings is not a whole number of {MimeSniffers.IgesRecord}-byte records");
            When(_oversized > 0, $"{_oversized} IGES records are longer than {MimeSniffers.IgesRecord} bytes; the excess was ignored");
            When(_nonAscii, "IGES start section holds non-ASCII bytes; they were decoded lossily");
            if (_declared is { } d && !d.Select(n => (long)n).SequenceEqual(_counts.Select(n => (long)n)))
                _warnings.Add($"IGES Terminate record counts S{d[0]} G{d[1]} D{d[2]} P{d[3]} but the file holds "
                    + $"S{_counts[0]} G{_counts[1]} D{_counts[2]} P{_counts[3]}");
            When(_malformed > 0, $"{_malformed} malformed IGES records were skipped");
            When(_unknown > 0, $"{_unknown} IGES records name an unknown section and were skipped");
            When(_overflow, $"IGES start or global section exceeds {MaxSectionBytes} bytes; the rest was skipped");
            When(_entities > MaxEntities, $"IGES holds {_entities} directory entries; only the first {MaxEntities} were read");
            When(_otherTypes > 0, $"{_otherTypes} entities of further types are not tabulated after {MaxEntityTypes} types");
            When(_lostParameters > 0, $"{_lostParameters} parameter records were not read after the limit of {MaxParameterRecords}");
            When(!_sorted && _candidateTotal > 0, "IGES parameter records are not in sequence order; note text was skipped");
            When(_candidateTotal > _candidates.Count,
                $"IGES holds {_candidateTotal} text entities; only the first {_candidates.Count} were read");
            When(_textTotal > _texts.Count, $"IGES holds {_textTotal} text entities; only the first {_texts.Count} are listed");
        }

        /// <summary>The unit of the flag in field 14, or the name in field 15 when the flag is user-defined or unknown.</summary>
        private string? Units() => (uint.TryParse(Global(14), NumberStyles.None, CultureInfo.InvariantCulture, out uint flag) ? flag : 0) switch
        {
            1 => "inches",
            2 => "millimeters",
            4 => "feet",
            5 => "miles",
            6 => "meters",
            7 => "kilometers",
            8 => "mils",
            9 => "microns",
            10 => "centimeters",
            11 => "microinches",
            _ => Global(15),
        };

        public InternalDocument Build(string mimeType)
        {
            var builder = new InternalDocumentBuilder("iges");
            builder.SetMimeType(mimeType);
            builder.PushTitle("IGES model", null, null);
            var entries = new (string Label, string? Value)[]
            {
                ("Product", Global(3)), ("File name", Global(4)), ("System", Global(5)), ("Preprocessor", Global(6)),
                ("Receiver product", Global(12)), ("Model scale", Global(13)), ("Units", Units()), ("Author", Global(21)),
                ("Organization", Global(22)), ("Specification version", Global(23)), ("Drafting standard", Global(24)),
                ("Created", Global(18)), ("Model date", Global(25)), ("Protocol", Global(26)),
                ("Entities", _entities.ToString(CultureInfo.InvariantCulture)),
                ("Text entities", _textTotal.ToString(CultureInfo.InvariantCulture)),
            };
            builder.PushMetadataBlock(entries.Where(e => e.Value is not null).Select(e => (e.Label, e.Value!)).ToList(), null);

            string description = string.Join("\n", _start).Trim();
            if (description.Length > 0)
            {
                builder.PushHeading(2, "Description", null, null);
                builder.PushParagraph(description, new(), null, null);
            }
            if (_types.Count > 0)
            {
                builder.PushHeading(2, "Entity types", null, null);
                builder.PushTableFromCells(
                    [["Type", "Name", "Count"], .. _types.Select(t => new List<string> { t.Key.ToString(), EntityName(t.Key) ?? $"Entity {t.Key}", t.Value.ToString() })],
                    null, null);
            }
            if (_texts.Count > 0)
            {
                builder.PushHeading(2, $"Text ({_texts.Count} of {_textTotal})", null, null);
                builder.PushTableFromCells([["Type", "Label", "Text"], .. _texts], null, null);
            }

            var metadata = new Metadata
            {
                Title = Global(3),
                Authors = Global(21) is { } author ? [author] : null,
                CreatedAt = Date(Global(25)) ?? Date(Global(18)),
            };
            metadata.Additional["iges_summary"] = Json(new Dictionary<string, object?>
            {
                ["product"] = Global(3),
                ["file_name"] = Global(4),
                ["system"] = Global(5),
                ["units"] = Global(14),
                ["units_name"] = Units(),
                ["author"] = Global(21),
                ["organization"] = Global(22),
                ["entity_count"] = _entities,
                ["entity_types"] = _types.ToDictionary(t => EntityName(t.Key) is { } name ? $"{t.Key} {name}" : t.Key.ToString(), t => t.Value),
                ["text_entity_count"] = _textTotal,
            });
            builder.SetMetadata(metadata);
            foreach (string warning in _warnings) Warn(builder, Source, warning);
            return builder.Build();
        }
    }

    /// <summary>
    /// A date written <c>YYMMDD</c> or <c>YYYYMMDD</c>, with <c>.HHNN</c> or <c>.HHNNSS</c> or without. A two-digit year of
    /// 80 or more is 19xx.
    /// </summary>
    internal static string? Date(string? text)
    {
        if (text is null) return null;
        int dot = text.IndexOf('.');
        string date = dot < 0 ? text : text[..dot], time = dot < 0 ? "" : text[(dot + 1)..];
        if (date.Length == 6) date = (string.CompareOrdinal(date, "80") >= 0 ? "19" : "20") + date;
        if (date.Length != 8 || time.Length is not (0 or 4 or 6)) return null;
        return DateTime.TryParseExact(date + time.PadRight(6, '0'), "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value)
            ? value.ToString(time.Length == 0 ? "yyyy-MM-dd" : "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)
            : null;
    }

    private static string? EntityName(uint kind) => kind switch
    {
        100 => "Circular Arc",
        102 => "Composite Curve",
        104 => "Conic Arc",
        106 => "Copious Data",
        108 => "Plane",
        110 => "Line",
        112 => "Parametric Spline Curve",
        114 => "Parametric Spline Surface",
        116 => "Point",
        118 => "Ruled Surface",
        120 => "Surface of Revolution",
        122 => "Tabulated Cylinder",
        123 => "Direction",
        124 => "Transformation Matrix",
        125 => "Flash",
        126 => "Rational B-Spline Curve",
        128 => "Rational B-Spline Surface",
        130 => "Offset Curve",
        140 => "Offset Surface",
        141 => "Boundary",
        142 => "Curve on a Parametric Surface",
        143 => "Bounded Surface",
        144 => "Trimmed Surface",
        186 => "Manifold Solid B-Rep Object",
        202 => "Angular Dimension",
        206 => "Diameter Dimension",
        208 => "Flag Note",
        210 => "General Label",
        Note => NoteName,
        214 => "Leader (Arrow)",
        216 => "Linear Dimension",
        218 => "Ordinate Dimension",
        220 => "Point Dimension",
        222 => "Radius Dimension",
        228 => "General Symbol",
        230 => "Sectioned Area",
        308 => "Subfigure Definition",
        310 => "Text Font Definition",
        312 => "Text Display Template",
        314 => "Color Definition",
        322 => "Attribute Table Definition",
        402 => "Associativity Instance",
        404 => "Drawing",
        Property => "Property",
        408 => "Singular Subfigure Instance",
        410 => "View",
        412 => "Rectangular Array Subfigure Instance",
        414 => "Circular Array Subfigure Instance",
        416 => "External Reference",
        420 => "Network Subfigure Instance",
        430 => "Solid Instance",
        502 => "Vertex",
        504 => "Edge",
        508 => "Loop",
        510 => "Face",
        514 => "Shell",
        _ => null,
    };
}
