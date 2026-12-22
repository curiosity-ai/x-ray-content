// Ported from Rust `crates/xberg/src/extractors/dxf.rs` and `dxf/binary.rs`.

using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using XRay.Content.Core;
using XRay.Content.Types;
using static XRay.Content.Internal.Geo.SummaryText;

namespace XRay.Content.Extractors;

/// <summary>
/// AutoCAD DXF, ASCII and binary: the text a drawing carries (TEXT, MTEXT, ATTRIB, ATTDEF and a dimension's override), its
/// layers, entity-type counts, block references and a few header variables. Geometry is left out, and a block reference is
/// counted, not expanded.
/// </summary>
public sealed class DxfExtractor : IExtractor
{
    private const string Source = "dxf", OtherTypes = "(other)";
    private const int MaxEntities = 5_000_000, MaxListed = 1000, MaxTextBytes = 1024, MaxRawTextBytes = 65_536, MaxNameBytes = 256;
    private const int MaxLayers = 10_000, MaxEntityTypes = 1000, MaxBlockNames = 10_000;

    public IEnumerable<string> SupportedMimeTypes => [Mime.DxfMimeType];

    public int Priority => 60;

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        long limit = (config.SecurityLimits ?? new SecurityLimits()).MaxContentSize;
        if (content.Length > limit)
            throw new InvalidDataException($"DXF file is {content.Length} bytes, above the {limit} byte content limit");
        if (!MimeSniffers.IsDxf(content)) throw new InvalidDataException("Not a DXF file: expected a `0` / `SECTION` start");

        var drawing = new Drawing();
        if (content.StartsWith(MimeSniffers.BinaryDxfSentinel)) ReadBinary(content, drawing);
        else ReadAscii(content, drawing);
        return drawing.Build(mimeType);
    }

    // ── group pairs ───────────────────────────────────────────────────────

    private static void ReadAscii(ReadOnlySpan<byte> rest, Drawing drawing)
    {
        if (rest.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) rest = rest[3..];
        rest = rest.TrimStart(" \t\r\n\f"u8);
        for (int pair = 0; NextLine(ref rest, out var codeLine); pair++)
        {
            Cancel.Every(pair, 0xFFFF);
            codeLine = codeLine.Trim(" \t\r\n\f\v"u8);
            if (!NextLine(ref rest, out var value))
            {
                if (!codeLine.IsEmpty) drawing.StopAt("DXF data ends with a group code that has no value");
                break;
            }
            if (!int.TryParse(codeLine, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int code))
            {
                drawing.StopAt("DXF data holds a group code that is not a number; reading stopped there");
                break;
            }
            if (drawing.Group(code, value)) break;
        }
        drawing.Finish();
    }

    /// <summary>A line up to LF, CRLF or a CR alone, the three endings DXF writers use.</summary>
    private static bool NextLine(ref ReadOnlySpan<byte> rest, out ReadOnlySpan<byte> line)
    {
        line = default;
        if (rest.IsEmpty) return false;
        int end = rest.IndexOfAny((byte)'\n', (byte)'\r');
        line = end < 0 ? rest : rest[..end];
        rest = end < 0 ? default : rest[(end + (rest[end..].StartsWith("\r\n"u8) ? 2 : 1))..];
        return true;
    }

    private enum ValueKind { Unknown, Text, Int16, Int32, Int64, Double, Bool, Chunk }

    private static ValueKind KindOf(int code) => code switch
    {
        >= 0 and <= 9 or >= 100 and <= 102 or 105 or >= 300 and <= 309 or >= 320 and <= 369 or >= 390 and <= 399
            or >= 410 and <= 419 or >= 430 and <= 439 or >= 470 and <= 481 or 999 or >= 1000 and <= 1003
            or >= 1005 and <= 1009 => ValueKind.Text,
        >= 10 and <= 59 or >= 110 and <= 149 or >= 210 and <= 239 or >= 460 and <= 469 or >= 1010 and <= 1059 => ValueKind.Double,
        >= 60 and <= 79 or >= 170 and <= 179 or >= 270 and <= 289 or >= 370 and <= 389 or >= 400 and <= 409
            or >= 1060 and <= 1070 => ValueKind.Int16,
        >= 90 and <= 99 or >= 420 and <= 459 or 1071 => ValueKind.Int32,
        >= 160 and <= 169 => ValueKind.Int64,
        >= 290 and <= 299 => ValueKind.Bool,
        >= 310 and <= 319 or 1004 => ValueKind.Chunk,
        _ => ValueKind.Unknown,
    };

    /// <summary>
    /// R13 and later write each group code as 16 bits; R12 writes one byte, or <c>0xFF</c> and 16 bits for 255 and above.
    /// The values are handed on as the text an ASCII file would hold.
    /// </summary>
    private static void ReadBinary(ReadOnlySpan<byte> content, Drawing drawing)
    {
        var rest = content[MimeSniffers.BinaryDxfSentinel.Length..];
        // The first code is 0, or the 999 of a comment.
        bool wide = rest.StartsWith("\0\0"u8) || rest.StartsWith((ReadOnlySpan<byte>)[0xE7, 0x03]);
        Span<byte> number = stackalloc byte[32];
        const string cut = "Binary DXF data ends inside a group code or its value";
        for (int pair = 0; !rest.IsEmpty; pair++)
        {
            Cancel.Every(pair, 0xFFFF);
            int code;
            if (!wide && rest[0] != 0xFF) { code = rest[0]; rest = rest[1..]; }
            else
            {
                int at = wide ? 0 : 1;
                if (rest.Length < at + 2) { drawing.Warnings.Add(cut); break; }
                code = BinaryPrimitives.ReadInt16LittleEndian(rest[at..]);
                rest = rest[(at + 2)..];
            }
            var kind = KindOf(code);
            if (kind == ValueKind.Unknown)
            {
                // The record before the unknown code is complete, unlike one cut inside a value.
                drawing.EndRecord();
                drawing.Warnings.Add($"Binary DXF holds group code {code}, whose value size is unknown; reading stopped there");
                break;
            }
            int size = kind switch
            {
                ValueKind.Text => rest.IndexOf((byte)0),
                ValueKind.Int16 => 2,
                ValueKind.Int32 => 4,
                ValueKind.Int64 or ValueKind.Double => 8,
                ValueKind.Bool => 1,
                _ => rest.IsEmpty ? -1 : 1 + rest[0],
            };
            if (size < 0 || size > rest.Length) { drawing.Warnings.Add(cut); break; }
            ReadOnlySpan<byte> value = rest[..size];
            rest = rest[(kind == ValueKind.Text ? size + 1 : size)..];
            int written = 0;
            switch (kind)
            {
                case ValueKind.Int16: BinaryPrimitives.ReadInt16LittleEndian(value).TryFormat(number, out written, default, CultureInfo.InvariantCulture); break;
                case ValueKind.Int32: BinaryPrimitives.ReadInt32LittleEndian(value).TryFormat(number, out written, default, CultureInfo.InvariantCulture); break;
                case ValueKind.Int64: BinaryPrimitives.ReadInt64LittleEndian(value).TryFormat(number, out written, default, CultureInfo.InvariantCulture); break;
                case ValueKind.Double: BinaryPrimitives.ReadDoubleLittleEndian(value).TryFormat(number, out written, default, CultureInfo.InvariantCulture); break;
                case ValueKind.Bool: value[0].TryFormat(number, out written, default, CultureInfo.InvariantCulture); break;
            }
            if (drawing.Group(code, kind == ValueKind.Text ? value : number[..written])) break;
        }
        drawing.Finish();
    }

    // ── text ──────────────────────────────────────────────────────────────

    /// <summary>Drops the inline formatting of an <c>MTEXT</c> and resolves the <c>%%</c> and <c>\U+</c> escapes.</summary>
    internal static string CleanText(string raw)
    {
        var output = new StringBuilder(raw.Length);
        int i = 0;
        while (i < raw.Length)
        {
            char current = raw[i];
            if (current is '{' or '}') { i++; continue; }
            if (current == '%' && i + 1 < raw.Length && raw[i + 1] == '%')
            {
                string? sign = i + 2 >= raw.Length ? null : char.ToLowerInvariant(raw[i + 2]) switch
                {
                    'd' => "\u00B0",
                    'p' => "\u00B1",
                    'c' => "\u2300",
                    'u' or 'o' or 'k' => "",
                    _ => null,
                };
                output.Append(sign ?? "%");
                i += sign is null ? 1 : 3;
                continue;
            }
            if (current != '\\') { output.Append(current); i++; continue; }
            if (i + 1 >= raw.Length) break;
            char code = raw[i + 1];
            i += 2;
            switch (code)
            {
                case 'P' or 'X': output.Append('\n'); break;
                case '~': output.Append(' '); break;
                case 'U' when i < raw.Length && raw[i] == '+':
                    if (i + 5 <= raw.Length && raw.AsSpan(i + 1, 4).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0
                        && ushort.Parse(raw.AsSpan(i + 1, 4), NumberStyles.AllowHexSpecifier) is var unit && !char.IsSurrogate((char)unit))
                    {
                        output.Append((char)unit);
                        i += 5;
                    }
                    else output.Append('U');
                    break;
                case 'S':
                    // A stacked fraction.
                    int stop = EndOfCode(raw, i);
                    foreach (char part in raw.AsSpan(i, stop - i)) output.Append(part is '^' or '#' ? '/' : part);
                    i = stop + 1;
                    break;
                case 'f' or 'F' or 'H' or 'C' or 'c' or 'T' or 'Q' or 'W' or 'A' or 'p': i = EndOfCode(raw, i) + 1; break;
                case 'L' or 'l' or 'O' or 'o' or 'K' or 'k' or 'N': break;
                default: output.Append(code); break;
            }
        }
        return output.ToString();
    }

    private static int EndOfCode(string raw, int from) =>
        from < raw.Length && raw.IndexOf(';', from) is >= 0 and var end ? end : Math.Max(from, raw.Length);

    private static readonly Encoding DefaultCodePage = SourceText.EncodingForLabel("windows-1252")!;

    private static Encoding CodePage(string name) => name.Trim().ToUpperInvariant() switch
    {
        "ANSI_932" => "shift_jis",
        "ANSI_936" => "gbk",
        "ANSI_949" => "euc-kr",
        "ANSI_950" => "big5",
        "ANSI_874" => "windows-874",
        "DOS866" => "ibm866",
        "UTF-8" or "UTF8" => "utf-8",
        var ansi when ansi.StartsWith("ANSI_125", StringComparison.Ordinal) && ansi.Length == 9 => "windows-" + ansi[5..],
        _ => null,
    } is { } label ? SourceText.EncodingForLabel(label) ?? DefaultCodePage : DefaultCodePage;

    // ── the drawing ───────────────────────────────────────────────────────

    private enum Section { None, Unnamed, Header, Tables, Blocks, Entities, Other }

    private sealed class Record(string kind)
    {
        public readonly string Kind = kind;
        public string? Layer, Tag, Name;
        public readonly StringBuilder Text = new();
        public int TextBytes;
        public bool Cut;

        public bool HasText => Kind is "TEXT" or "MTEXT" or "ATTRIB" or "ATTDEF" or "DIMENSION";
    }

    private sealed class Drawing
    {
        public readonly List<string> Warnings = [];
        private readonly SortedDictionary<string, int> _types = new(StringComparer.Ordinal), _layers = new(StringComparer.Ordinal),
            _inserts = new(StringComparer.Ordinal);
        private readonly List<List<string>> _texts = [];
        private readonly double?[] _low = new double?[2], _high = new double?[2];
        private string? _version, _codePage, _variable, _block, _insert;
        private Encoding? _encoding;
        private int? _units;
        private Section _section;
        private Record? _record;
        private bool _ended;
        private int _entities, _textTotal, _seen, _lostLayers, _lostTypes, _lostBlocks, _cutTexts;

        /// <summary>Drawings of R2007 and later are UTF-8; earlier ones use the code page they name.</summary>
        private string Decode(ReadOnlySpan<byte> bytes)
        {
            if (!bytes.ContainsAnyExceptInRange((byte)0, (byte)0x7F) && _encoding is null) return Encoding.ASCII.GetString(bytes);
            if (_version is not null && string.CompareOrdinal(_version, "AC1021") >= 0) return Encoding.UTF8.GetString(bytes);
            if (_codePage is not null) return (_encoding ??= CodePage(_codePage)).GetString(bytes);
            return System.Text.Unicode.Utf8.IsValid(bytes) ? Encoding.UTF8.GetString(bytes) : DefaultCodePage.GetString(bytes);
        }

        private string DecodeWord(ReadOnlySpan<byte> bytes) => Clip(Decode(bytes), MaxNameBytes);

        /// <summary>Takes one pair; true at the end of the drawing.</summary>
        public bool Group(int code, ReadOnlySpan<byte> value)
        {
            if (code == 0)
            {
                EndRecord();
                string word = DecodeWord(value);
                switch (word)
                {
                    case "SECTION": _section = Section.Unnamed; break;
                    case "ENDSEC": _section = Section.None; _variable = null; break;
                    case "EOF": _ended = true; return true;
                    default: Start(word); break;
                }
            }
            else if (_section == Section.Unnamed)
            {
                if (code == 2)
                    _section = DecodeWord(value).ToUpperInvariant() switch
                    {
                        "HEADER" => Section.Header,
                        "TABLES" => Section.Tables,
                        "BLOCKS" => Section.Blocks,
                        "ENTITIES" => Section.Entities,
                        _ => Section.Other,
                    };
            }
            else if (_section == Section.Header) HeaderPair(code, value);
            else if (_record is not null) EntityPair(_record, code, value);
            return false;
        }

        private void HeaderPair(int code, ReadOnlySpan<byte> value)
        {
            if (code == 9) { _variable = DecodeWord(value); return; }
            switch (_variable, code)
            {
                case ("$ACADVER", 1): _version = DecodeWord(value); break;
                case ("$DWGCODEPAGE", 3): _codePage = DecodeWord(value); _encoding = null; break;
                case ("$INSUNITS", 70):
                    _units = int.TryParse(DecodeWord(value), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int units) ? units : null;
                    break;
                case ("$EXTMIN", 10 or 20): _low[code == 20 ? 1 : 0] = Number(DecodeWord(value)); break;
                case ("$EXTMAX", 10 or 20): _high[code == 20 ? 1 : 0] = Number(DecodeWord(value)); break;
            }
        }

        private void EntityPair(Record record, int code, ReadOnlySpan<byte> value)
        {
            bool multiline = record.Kind == "MTEXT";
            if (code == 8) record.Layer = DecodeWord(value);
            else if (code == 2)
            {
                if (record.Kind is "ATTRIB" or "ATTDEF") record.Tag = DecodeWord(value);
                else record.Name = DecodeWord(value);
            }
            else if (record.HasText && (code == 1 || code == 3 && multiline))
            {
                if (!multiline) { record.Text.Clear(); record.TextBytes = 0; }
                string text = Decode(value), kept = Cut(text, MaxRawTextBytes - record.TextBytes);
                record.Cut |= kept.Length < text.Length;
                record.Text.Append(kept);
                record.TextBytes += Encoding.UTF8.GetByteCount(kept);
            }
        }

        private void Start(string kind)
        {
            if (_section is Section.Blocks or Section.Entities) { if (++_seen > MaxEntities) return; }
            else if (_section != Section.Tables) return;
            _record = new Record(kind);
        }

        public void EndRecord()
        {
            if (_record is not { } record) return;
            _record = null;
            if (_section is Section.Blocks or Section.Entities) EndEntity(record);
            else if (_section == Section.Tables && record is { Kind: "LAYER", Name: { } layer }) AddLayer(layer, 0);
        }

        private void AddLayer(string name, int count)
        {
            if (!Count(_layers, name, count, MaxLayers)) _lostLayers++;
        }

        private static bool Count(SortedDictionary<string, int> counts, string key, int by, int cap)
        {
            if (counts.TryGetValue(key, out int count)) counts[key] = count + by;
            else if (counts.Count < cap) counts[key] = by;
            else return false;
            return true;
        }

        private void EndEntity(Record record)
        {
            switch (record.Kind)
            {
                case "BLOCK": (_block, _insert) = (record.Name, null); return;
                case "ENDBLK": (_block, _insert) = (null, null); return;
                case "SEQEND": _insert = null; return;
            }
            _entities++;
            if (!Count(_types, record.Kind, 1, MaxEntityTypes))
            {
                _lostTypes++;
                Count(_types, OtherTypes, 1, int.MaxValue);
            }
            string layer = record.Layer ?? "0";
            AddLayer(layer, 1);

            // An attribute belongs to the block reference before it.
            string? block = record.Kind == "ATTRIB" ? _insert : _block;
            if (record.Kind == "INSERT")
            {
                if (record.Name is { } name && !Count(_inserts, name, 1, MaxBlockNames)) _lostBlocks++;
                _insert = record.Name;
            }
            else if (record.Kind != "ATTRIB") _insert = null;

            if (!record.HasText) return;
            if (record.Cut) _cutTexts++;
            string text = CleanText(record.Text.ToString()).Trim();
            if (text.Length == 0 || record.Kind == "DIMENSION" && text == "<>") return;
            string kept = Cut(text, MaxTextBytes);
            if (kept.Length < text.Length) _cutTexts++;
            if (++_textTotal <= MaxListed)
                _texts.Add([record.Kind, layer, record.Tag ?? "", block ?? "", kept.Replace('\n', ' ').Replace('\r', ' ')]);
        }

        /// <summary>Malformed data: the record it is in is dropped.</summary>
        public void StopAt(string warning)
        {
            _record = null;
            Warnings.Add(warning);
        }

        public void Finish()
        {
            if (!_ended && Warnings.Count == 0)
            {
                EndRecord();
                Warnings.Add("DXF data ends without an EOF marker");
            }
            if (_seen > MaxEntities) Warnings.Add($"DXF holds {_seen} entity records; only the first {MaxEntities} were read");
            if (_lostLayers > 0) Warnings.Add($"{_lostLayers} layer names were not tracked after the limit of {MaxLayers}");
            if (_lostTypes > 0)
                Warnings.Add($"{_lostTypes} entities of further types are counted as {OtherTypes} after {MaxEntityTypes} types");
            if (_lostBlocks > 0) Warnings.Add($"{_lostBlocks} block references were not tracked after {MaxBlockNames} block names");
            if (_textTotal > _texts.Count) Warnings.Add($"DXF holds {_textTotal} text entities; only the first {_texts.Count} are listed");
            if (_cutTexts > 0) Warnings.Add($"{_cutTexts} text entities were cut at the text size limit");
        }

        /// <summary>The extents, unless they are the huge values an empty drawing holds.</summary>
        private double[]? Bounds() =>
            _low is [{ } x1, { } y1] && _high is [{ } x2, { } y2] && new[] { x1, y1, x2, y2 } is var bounds
                && bounds.All(v => Math.Abs(v) < 1e19) ? bounds : null;

        public InternalDocument Build(string mimeType)
        {
            var builder = new InternalDocumentBuilder("dxf");
            builder.SetMimeType(mimeType);
            builder.PushTitle("DXF drawing", null, null);
            var bounds = Bounds();
            var entries = new List<(string, string)>();
            if (_version is not null) entries.Add(("Version", VersionName(_version) is { } name ? $"{_version} ({name})" : _version));
            if (_units is { } units) entries.Add(("Units", UnitName(units) ?? units.ToString(CultureInfo.InvariantCulture)));
            if (bounds is not null)
            {
                string[] b = bounds.Select(Internal.NumberText.Shortest).ToArray();
                entries.Add(("Extents", $"X {b[0]} to {b[2]}, Y {b[1]} to {b[3]}"));
            }
            entries.Add(("Layers", _layers.Count.ToString(CultureInfo.InvariantCulture)));
            entries.Add(("Entities", _entities.ToString(CultureInfo.InvariantCulture)));
            entries.Add(("Text entities", _textTotal.ToString(CultureInfo.InvariantCulture)));
            builder.PushMetadataBlock(entries, null);

            PushCounts(builder, "Layers", "Layer", "Entities", _layers);
            PushCounts(builder, "Entity types", "Type", "Count", _types);
            PushCounts(builder, "Block references", "Block", "Inserts", _inserts);
            if (_texts.Count > 0)
            {
                builder.PushHeading(2, $"Text ({_texts.Count} of {_textTotal})", null, null);
                builder.PushTableFromCells([["Type", "Layer", "Tag", "Block", "Text"], .. _texts], null, null);
            }

            var metadata = new Metadata();
            metadata.Additional["dxf_summary"] = Json(new Dictionary<string, object?>
            {
                ["version"] = _version,
                ["code_page"] = _codePage,
                ["units"] = _units,
                ["bounds"] = bounds,
                ["entity_count"] = _entities,
                ["entity_types"] = _types,
                ["layers"] = _layers,
                ["block_references"] = _inserts,
                ["text_entity_count"] = _textTotal,
            });
            builder.SetMetadata(metadata);
            foreach (string warning in Warnings) Warn(builder, Source, warning);
            return builder.Build();
        }
    }

    private static string? VersionName(string version) => version switch
    {
        "AC1006" => "R10",
        "AC1009" => "R11/R12",
        "AC1012" => "R13",
        "AC1014" => "R14",
        "AC1015" => "AutoCAD 2000",
        "AC1018" => "AutoCAD 2004",
        "AC1021" => "AutoCAD 2007",
        "AC1024" => "AutoCAD 2010",
        "AC1027" => "AutoCAD 2013",
        "AC1032" => "AutoCAD 2018",
        _ => null,
    };

    private static string? UnitName(int units) => units switch
    {
        0 => "unitless",
        1 => "inches",
        2 => "feet",
        3 => "miles",
        4 => "millimeters",
        5 => "centimeters",
        6 => "meters",
        7 => "kilometers",
        _ => null,
    };
}
