using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using XRay.Content.Core;
using XRay.Content.Internal.Toml;
using XRay.Content.Internal.Yaml;
using XRay.Content.Types;

namespace XRay.Content.Extractors;

/// <summary>
/// Structured data extractor (JSON, JSONL/NDJSON, YAML, TOML).
/// Ported from Rust `extractors/structured.rs` + `extraction/structured.rs`.
/// </summary>
public sealed class StructuredExtractor : IExtractor
{
    public IEnumerable<string> SupportedMimeTypes => new[]
    {
        "application/json",
        "text/json",
        "application/csl+json",
        Mime.GeoJsonMimeType,
        "application/vnd.geo+json",
        "application/x-ndjson",
        "application/jsonl",
        "application/x-jsonlines",
        "application/yaml",
        "application/x-yaml",
        "text/yaml",
        "text/x-yaml",
        "application/toml",
        "text/toml",
    };

    public int Priority => 50;

    // Field-name keywords (exact match, case-insensitive) that mark a text-bearing field.
    private static readonly HashSet<string> TextFieldKeywords = new(StringComparer.Ordinal)
    {
        "title", "name", "subject", "description", "content", "body", "text", "message",
        "payload", "data", "properties", "metadata", "value", "result", "summary", "label",
        "comment", "note", "info", "spec", "status", "kind", "type", "key", "id", "url",
        "path", "author", "email", "address", "version", "tag", "category", "caption",
        "heading", "abstract", "readme", "changelog", "license",
    };

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        long maxContent = (config.SecurityLimits ?? new SecurityLimits()).MaxContentSize;
        if (content.Length > maxContent) throw SecurityException.ContentTooLarge(content.Length, maxContent);
        // A UTF-8 byte order mark is not part of the data, and the parsers reject it.
        byte[] bytes = (content.StartsWith("\uFEFF"u8) ? content[3..] : content).ToArray();

        StructuredResult result;
        try { result = Parse(bytes, mimeType); }
        catch (InvalidOperationException e)
        {
            // An escaped lone surrogate, which is reported only when the string is read.
            throw new FormatException(e.Message, e);
        }
        string sourceFormat = mimeType switch
        {
            "application/json" or "text/json" or "application/csl+json" or Mime.GeoJsonMimeType or "application/vnd.geo+json"
                => "json",
            "application/x-ndjson" or "application/jsonl" or "application/x-jsonlines" => "jsonl",
            "application/yaml" or "application/x-yaml" or "text/yaml" or "text/x-yaml" => "yaml",
            "application/toml" or "text/toml" => "toml",
            _ => "structured",
        };

        string? language = sourceFormat switch
        {
            "json" or "jsonl" => "json",
            "yaml" => "yaml",
            "toml" => "toml",
            _ => null,
        };

        var doc = BuildInternalDocument(result, sourceFormat, language, config.SecurityLimits);
        doc.MimeType = mimeType;

        // The document's values live in the content and are not repeated here (`build_additional_metadata`).
        var additional = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["field_count"] = JsonSerializer.SerializeToElement(result.TextFieldCount),
            ["data_format"] = JsonSerializer.SerializeToElement(result.Format),
        };
        doc.Metadata = new Metadata { Additional = additional };
        return doc;
    }

    private static StructuredResult Parse(byte[] bytes, string mimeType) => mimeType switch
    {
        "application/json" or "text/json" or "application/csl+json" or Mime.GeoJsonMimeType or "application/vnd.geo+json"
            => ParseJson(bytes),
        "application/x-ndjson" or "application/jsonl" or "application/x-jsonlines" => ParseJsonl(bytes),
        "application/yaml" or "application/x-yaml" or "text/yaml" or "text/x-yaml" => ParseYaml(bytes),
        "application/toml" or "text/toml" => ParseToml(bytes),
        _ => throw new NotSupportedException($"Unsupported MIME type: {mimeType}"),
    };

    // ── document building ───────────────────────────────────────────────────

    private static InternalDocument BuildInternalDocument(
        StructuredResult result, string sourceFormat, string? language, SecurityLimits? limits)
    {
        // Structured input is where nesting is cheapest to write and most expensive to walk:
        // a few kilobytes of `[[[[...]]]]` is a recursion the depth counter is here to stop.
        var budget = new SecurityBudget(limits ?? new SecurityLimits());
        // Render document structure (headings, sub-headings, lists) from the parsed value for
        // every structured format, not just JSON objects: YAML, TOML and JSONL parse into the
        // same shape, and a top-level array (JSONL's natural shape, and valid JSON on its own)
        // gets per-item structure instead of an opaque code block.
        if (sourceFormat is "json" or "jsonl" or "yaml" or "toml" && result.JsonRoot is { } root)
        {
            if (root.ValueKind == JsonValueKind.Object)
            {
                var builder = new InternalDocumentBuilder(sourceFormat);
                BuildJsonInternalStructure(root, builder, 1, budget);
                return builder.Build();
            }
            if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
            {
                var builder = new InternalDocumentBuilder(sourceFormat);
                BuildJsonArray(root, builder, 1, budget);
                return builder.Build();
            }
        }

        // Fallback: a single code block with the raw content.
        var fallback = new InternalDocumentBuilder(sourceFormat);
        budget.AccountText(Encoding.UTF8.GetByteCount(result.Content));
        fallback.PushCode(result.Content, language, null, null);
        return fallback.Build();
    }

    private static void BuildJsonInternalStructure(
        JsonElement value, InternalDocumentBuilder builder, int depth, SecurityBudget budget)
    {
        byte level = (byte)Math.Min(depth, 6);
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                budget.Enter();
                foreach (var prop in value.EnumerateObject())
                {
                    budget.Step();
                    budget.CheckEntity(prop.Name);
                    var val = prop.Value;
                    switch (val.ValueKind)
                    {
                        case JsonValueKind.Object:
                            builder.PushHeading(level, prop.Name, null, null);
                            BuildJsonInternalStructure(val, builder, depth + 1, budget);
                            break;
                        case JsonValueKind.Array:
                            builder.PushHeading(level, prop.Name, null, null);
                            BuildJsonArray(val, builder, depth + 1, budget);
                            break;
                        case JsonValueKind.String:
                        {
                            string str = val.GetString()!;
                            budget.CheckEntity(str);
                            string rendered = $"{prop.Name}: {str}";
                            budget.AccountText(Encoding.UTF8.GetByteCount(rendered));
                            builder.PushParagraph(rendered, new(), null, null);
                            break;
                        }
                        default:
                        {
                            string rendered = $"{prop.Name}: {SerdeJson.Compact(val)}";
                            budget.AccountText(Encoding.UTF8.GetByteCount(rendered));
                            builder.PushParagraph(rendered, new(), null, null);
                            break;
                        }
                    }
                }
                budget.Leave();
                break;
            case JsonValueKind.Array:
                BuildJsonArray(value, builder, depth, budget);
                break;
            case JsonValueKind.String:
                budget.CheckEntity(value.GetString()!);
                budget.AccountText(Encoding.UTF8.GetByteCount(value.GetString()!));
                builder.PushParagraph(value.GetString()!, new(), null, null);
                break;
            default:
                builder.PushParagraph(SerdeJson.Compact(value), new(), null, null);
                break;
        }
    }

    /// <summary>
    /// Render array scalars as list items and recursively expand structured items.
    /// Lists are closed before an object or nested array is rendered so headings and
    /// paragraphs do not become implicit children of the preceding list item. Each structured
    /// item is a record group, so Markdown sets consecutive items apart with a thematic break
    /// instead of a heading the source never contained.
    /// </summary>
    private static void BuildJsonArray(
        JsonElement values, InternalDocumentBuilder builder, int depth, SecurityBudget budget)
    {
        budget.Enter();
        bool listIsOpen = false;
        foreach (var value in values.EnumerateArray())
        {
            budget.Step();
            if (value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            {
                if (listIsOpen) { builder.EndList(); listIsOpen = false; }
                builder.PushRecordStart();
                BuildJsonInternalStructure(value, builder, depth, budget);
                builder.PushGroupEnd();
            }
            else
            {
                string text = value.ValueKind == JsonValueKind.String
                    ? value.GetString()!
                    : SerdeJson.Compact(value);
                budget.CheckEntity(text);
                budget.AccountText(Encoding.UTF8.GetByteCount(text));
                if (!listIsOpen) { builder.PushList(false); listIsOpen = true; }
                builder.PushListItem(text, false, new(), null, null);
            }
        }
        if (listIsOpen) builder.EndList();
        budget.Leave();
    }

    // ── format parsers (`extraction/structured.rs`) ─────────────────────────

    /// <summary>Nesting a JSON text may have, as in serde_json.</summary>
    private static readonly JsonDocumentOptions JsonOptions = new() { MaxDepth = 128 };

    private static StructuredResult ParseJson(byte[] data)
    {
        using var doc = JsonDocument.Parse(data, JsonOptions);
        var root = doc.RootElement.Clone();
        return new StructuredResult(IsWalked(root) ? "" : SerdeJson.Pretty(root), "json", CountTextFields(root), root);
    }

    private static StructuredResult ParseJsonl(byte[] data)
    {
        // One array of the lines, so each record is an item of it.
        using var joined = new MemoryStream(data.Length + 2);
        joined.WriteByte((byte)'[');
        int number = 0;
        for (int start = 0; start < data.Length;)
        {
            Cancel.Every(number, 0x3FF);
            number++;
            int length = data.AsSpan(start).IndexOf((byte)'\n');
            if (length < 0) length = data.Length - start;
            var line = data.AsMemory(start, length).Trim(" \t\r\n"u8);
            start += length + 1;
            if (line.Length == 0) continue;
            try { using var record = JsonDocument.Parse(line, JsonOptions); }
            catch (JsonException e) { throw new JsonException($"Failed to parse JSONL line {number}: {e.Message}", e); }
            if (joined.Length > 1) joined.WriteByte((byte)',');
            joined.Write(line.Span);
        }
        joined.WriteByte((byte)']');
        using var doc = JsonDocument.Parse(joined.GetBuffer().AsMemory(0, (int)joined.Length), new JsonDocumentOptions { MaxDepth = 129 });
        var root = doc.RootElement.Clone();
        return new StructuredResult("[]", "jsonl", CountTextFields(root), root);
    }

    private static StructuredResult ParseYaml(byte[] data)
    {
        string text = StrictUtf8(data, "YAML");
        var root = ToElement(YamlParser.Parse(text));
        return new StructuredResult(text, "yaml", CountTextFields(root), root);
    }

    private static StructuredResult ParseToml(byte[] data)
    {
        string text = StrictUtf8(data, "TOML");
        var root = ToElement(TomlParser.Parse(text));
        return new StructuredResult(text, "toml", CountTextFields(root), root);
    }

    private static string StrictUtf8(byte[] data, string format)
    {
        try { return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(data); }
        catch (DecoderFallbackException e) { throw new FormatException($"Invalid UTF-8 in {format}: {e.Message}", e); }
    }

    /// <summary>A parsed YAML or TOML value in the shape the structure builder walks.</summary>
    private static JsonElement ToElement(JsonNode? node) =>
        JsonSerializer.SerializeToElement(node, new JsonSerializerOptions { MaxDepth = 256 });

    /// <summary>Whether the builder writes the value from its parts, so its text is not needed.</summary>
    private static bool IsWalked(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object || root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0;

    /// <summary>How many non-blank strings stand under a key that names text.</summary>
    private static int CountTextFields(JsonElement value) => CountTextFields(value, "");

    private static int CountTextFields(JsonElement value, string key)
    {
        Cancel.ThrowIfRequested();
        int count = 0;
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in value.EnumerateObject()) count += CountTextFields(property.Value, property.Name);
                return count;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray()) count += CountTextFields(item, key);
                return count;
            case JsonValueKind.String:
                // Read whether or not it counts: this is where a string that is not Unicode is noticed.
                return !string.IsNullOrWhiteSpace(value.GetString()) && IsTextField(key) ? 1 : 0;
            default:
                return 0;
        }
    }

    private static bool IsTextField(string key)
    {
        string leaf = key[(key.LastIndexOf('.') + 1)..];
        int bracket = leaf.IndexOf('[');
        if (bracket >= 0) leaf = leaf[..bracket];
        return TextFieldKeywords.Contains(leaf.ToLowerInvariant());
    }

    private readonly record struct StructuredResult(string Content, string Format, int TextFieldCount, JsonElement? JsonRoot);
}

/// <summary>
/// serde_json-faithful JSON serialization (pretty with 2-space indent, and compact),
/// operating on <see cref="JsonElement"/>. Number tokens are emitted verbatim (raw text),
/// strings use serde's escape set, and non-ASCII / <c>/</c> / <c>&lt;</c> are not escaped.
/// </summary>
internal static class SerdeJson
{
    public static string Pretty(JsonElement e)
    {
        var sb = new StringBuilder();
        WriteValue(e, sb, 0);
        return sb.ToString();
    }

    public static string Compact(JsonElement e)
    {
        var sb = new StringBuilder();
        WriteCompact(e, sb);
        return sb.ToString();
    }

    public static void Indent(StringBuilder sb, int level) => sb.Append(' ', 2 * level);

    public static void WriteValue(JsonElement e, StringBuilder sb, int level)
    {
        Cancel.ThrowIfRequested();
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                using (var it = e.EnumerateObject())
                {
                    if (!it.MoveNext()) { sb.Append("{}"); break; }
                    sb.Append('{');
                    bool first = true;
                    do
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        sb.Append('\n');
                        Indent(sb, level + 1);
                        WriteString(it.Current.Name, sb);
                        sb.Append(": ");
                        WriteValue(it.Current.Value, sb, level + 1);
                    } while (it.MoveNext());
                    sb.Append('\n');
                    Indent(sb, level);
                    sb.Append('}');
                }
                break;
            case JsonValueKind.Array:
                using (var it = e.EnumerateArray())
                {
                    if (!it.MoveNext()) { sb.Append("[]"); break; }
                    sb.Append('[');
                    bool first = true;
                    do
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        sb.Append('\n');
                        Indent(sb, level + 1);
                        WriteValue(it.Current, sb, level + 1);
                    } while (it.MoveNext());
                    sb.Append('\n');
                    Indent(sb, level);
                    sb.Append(']');
                }
                break;
            case JsonValueKind.String:
                WriteString(e.GetString()!, sb);
                break;
            case JsonValueKind.Number:
                sb.Append(FormatNumber(e));
                break;
            case JsonValueKind.True:
                sb.Append("true");
                break;
            case JsonValueKind.False:
                sb.Append("false");
                break;
            default:
                sb.Append("null");
                break;
        }
    }

    private static void WriteCompact(JsonElement e, StringBuilder sb)
    {
        Cancel.ThrowIfRequested();
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                sb.Append('{');
                bool firstO = true;
                foreach (var prop in e.EnumerateObject())
                {
                    if (!firstO) sb.Append(',');
                    firstO = false;
                    WriteString(prop.Name, sb);
                    sb.Append(':');
                    WriteCompact(prop.Value, sb);
                }
                sb.Append('}');
                break;
            case JsonValueKind.Array:
                sb.Append('[');
                bool firstA = true;
                foreach (var item in e.EnumerateArray())
                {
                    if (!firstA) sb.Append(',');
                    firstA = false;
                    WriteCompact(item, sb);
                }
                sb.Append(']');
                break;
            case JsonValueKind.String:
                WriteString(e.GetString()!, sb);
                break;
            case JsonValueKind.Number:
                sb.Append(FormatNumber(e));
                break;
            case JsonValueKind.True:
                sb.Append("true");
                break;
            case JsonValueKind.False:
                sb.Append("false");
                break;
            default:
                sb.Append("null");
                break;
        }
    }

    // Exact power-of-ten table (10^0 .. 10^308), each the nearest f64. Mirrors serde_json's
    // `static POW10: [f64; 309]`. Built via correctly-rounded parse of the `1e{n}` literals.
    private static readonly double[] Pow10 = BuildPow10();

    private static double[] BuildPow10()
    {
        var t = new double[309];
        for (int i = 0; i < t.Length; i++)
            t[i] = double.Parse("1e" + i.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        return t;
    }

    // Faithful port of serde_json's default (non-`float_roundtrip`) f64 parser: significand
    // accumulation with u64-overflow handling (parse_long_integer / parse_decimal_overflow),
    // then `f64_from_parts` (significand-as-f64 scaled by an exact power of ten).
    internal static double SerdeParseF64(string raw)
    {
        int i = 0;
        bool positive = true;
        if (i < raw.Length && raw[i] == '-') { positive = false; i++; }
        else if (i < raw.Length && raw[i] == '+') { i++; }

        ulong significand = 0;
        int exponent = 0;
        bool sigFull = false; // significand can no longer accept digits without u64 overflow

        // Integer part.
        while (i < raw.Length && raw[i] >= '0' && raw[i] <= '9')
        {
            uint digit = (uint)(raw[i] - '0');
            if (!sigFull && significand <= (ulong.MaxValue - digit) / 10)
                significand = significand * 10 + digit;
            else { sigFull = true; exponent++; } // parse_long_integer: count skipped int digits
            i++;
        }

        // Fractional part.
        if (i < raw.Length && raw[i] == '.')
        {
            i++;
            while (i < raw.Length && raw[i] >= '0' && raw[i] <= '9')
            {
                uint digit = (uint)(raw[i] - '0');
                if (!sigFull && significand <= (ulong.MaxValue - digit) / 10)
                {
                    significand = significand * 10 + digit;
                    exponent--;
                }
                else sigFull = true; // parse_decimal_overflow: ignore further fractional digits
                i++;
            }
        }

        // Exponent part.
        if (i < raw.Length && (raw[i] == 'e' || raw[i] == 'E'))
        {
            i++;
            bool posExp = true;
            if (i < raw.Length && (raw[i] == '+' || raw[i] == '-')) { posExp = raw[i] == '+'; i++; }
            int exp = 0;
            while (i < raw.Length && raw[i] >= '0' && raw[i] <= '9')
            {
                int digit = raw[i] - '0';
                if (exp <= (int.MaxValue - digit) / 10) exp = exp * 10 + digit;
                i++;
            }
            exponent += posExp ? exp : -exp;
        }

        return F64FromParts(positive, significand, exponent);
    }

    private static double F64FromParts(bool positive, ulong significand, int exponent)
    {
        double f = significand;
        while (true)
        {
            int abs = exponent == int.MinValue ? int.MaxValue : Math.Abs(exponent);
            if (abs < Pow10.Length)
            {
                double pow = Pow10[abs];
                if (exponent >= 0) f *= pow; else f /= pow;
                break;
            }
            if (f == 0.0) break;
            if (exponent >= 0) { f = double.PositiveInfinity; break; }
            f /= 1e308;
            exponent += 308;
        }
        return positive ? f : -f;
    }

    // Reproduce serde_json's number formatting: integers verbatim (itoa); floats via
    // shortest round-trip (ryu) with a mandatory decimal point and lowercase,
    // sign-stripped exponents.
    //
    // Crucially, the *value* is reparsed with serde_json's default (non-`float_roundtrip`)
    // fast-path float parser, which is NOT correctly rounded: it accumulates the significand
    // as a u64 and multiplies/divides by an exact power-of-ten table, double-rounding when the
    // significand exceeds 2^53. This yields values up to 1 ULP away from the correctly-rounded
    // double that `JsonElement.GetDouble()`/`double.Parse` produce, so we must mirror it to
    // match serde's output byte-for-byte (e.g. `498.92708999999996` → `498.92709`).
    private static string FormatNumber(JsonElement e)
    {
        string raw = e.GetRawText();
        if (raw.IndexOfAny(new[] { '.', 'e', 'E' }) < 0) return raw; // integer

        string s = SerdeParseF64(raw).ToString(CultureInfo.InvariantCulture);
        int ei = s.IndexOfAny(new[] { 'e', 'E' });
        if (ei >= 0)
        {
            string mantissa = s.Substring(0, ei);
            string exp = s.Substring(ei + 1);
            bool neg = exp.StartsWith("-", StringComparison.Ordinal);
            exp = exp.TrimStart('+', '-').TrimStart('0');
            if (exp.Length == 0) exp = "0";
            return mantissa + "e" + (neg ? "-" : "") + exp;
        }
        return s.Contains('.') ? s : s + ".0";
    }

    private static void WriteString(string s, StringBuilder sb)
    {
        sb.Append('"');
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                default:
                    if (c < 0x20)
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else
                        sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }
}
