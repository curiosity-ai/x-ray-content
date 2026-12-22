using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XRay.Content.Internal.Toml;

/// <summary>
/// TOML 1.0 reader producing a <see cref="JsonNode"/> tree: tables, arrays of tables, dotted keys, inline
/// tables, arrays, every string form, numbers, booleans, and dates and times as their TOML text. Input
/// that is not TOML raises <see cref="FormatException"/>, which is what lets a caller fall back to reading
/// the file as text.
/// </summary>
/// <remarks>Stands in for the `toml` crate and `toml_to_json` (`extraction/structured.rs`): a table is a
/// sorted map there, and a float JSON cannot hold is null.</remarks>
internal sealed class TomlParser
{
    private const int MaxDepth = 80;

    private readonly string _s;
    // Tables a header or a value closed: neither a second header nor a dotted key may reopen them.
    private readonly HashSet<JsonNode> _defined = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<JsonNode> _closed = new(ReferenceEqualityComparer.Instance);
    private int _p;
    private int _depth;

    private TomlParser(string text) => _s = text;

    public static JsonObject Parse(string text)
    {
        text = text.Replace("\r\n", "\n");
        if (text.StartsWith('\uFEFF')) text = text[1..];
        return Sorted(new TomlParser(text).Document());
    }

    private JsonObject Document()
    {
        var root = new JsonObject();
        JsonObject current = root;
        while (true)
        {
            Cancel.ThrowIfRequested();
            SkipLines();
            if (_p >= _s.Length) return root;
            if (_s[_p] == '[')
            {
                _p++;
                bool array = _p < _s.Length && _s[_p] == '[';
                if (array) _p++;
                var path = KeyPath();
                Expect(']');
                if (array) Expect(']');
                current = Open(root, path, array);
            }
            else Pair(current);
            EndOfLine();
        }
    }

    private void Pair(JsonObject table)
    {
        var path = KeyPath();
        Expect('=');
        Blanks();
        var value = Value();
        for (int i = 0; i < path.Count - 1; i++)
        {
            if (!table.TryGetPropertyValue(path[i], out var child))
            {
                child = new JsonObject();
                table[path[i]] = child;
            }
            if (child is not JsonObject next || _closed.Contains(next)) throw Error($"key '{path[i]}' is not a table that can be extended");
            table = next;
        }
        if (table.ContainsKey(path[^1])) throw Error($"duplicate key '{path[^1]}'");
        table[path[^1]] = value;
    }

    /// <summary>The table a header names, created on the way.</summary>
    private JsonObject Open(JsonObject node, List<string> path, bool array)
    {
        for (int i = 0; i < path.Count; i++)
        {
            bool last = i == path.Count - 1;
            node.TryGetPropertyValue(path[i], out var child);
            if (last && array)
            {
                if (child is null) node[path[i]] = child = new JsonArray();
                if (child is not JsonArray tables || _closed.Contains(tables)) throw Error($"'{path[i]}' is not an array of tables");
                var entry = new JsonObject();
                tables.Add(entry);
                return entry;
            }
            if (child is JsonArray list && !last && !_closed.Contains(list) && list.Count > 0) child = list[^1];
            if (child is null) node[path[i]] = child = new JsonObject();
            if (child is not JsonObject table || _closed.Contains(table)) throw Error($"'{path[i]}' is not a table");
            if (last && !_defined.Add(table)) throw Error($"duplicate table '{path[i]}'");
            node = table;
        }
        return node;
    }

    private List<string> KeyPath()
    {
        var path = new List<string>();
        do
        {
            if (path.Count > 0) _p++;
            if (path.Count >= MaxDepth) throw Error("nested too deeply");
            Blanks();
            if (_p >= _s.Length) throw Error("expected a key");
            if (_s[_p] is '"' or '\'')
            {
                if (AtTriple(_s[_p])) throw Error("a key cannot span lines");
                path.Add(Text());
            }
            else
            {
                int start = _p;
                while (_p < _s.Length && (char.IsAsciiLetterOrDigit(_s[_p]) || _s[_p] is '-' or '_')) _p++;
                if (_p == start) throw Error("expected a key");
                path.Add(_s[start.._p]);
            }
            Blanks();
        }
        while (_p < _s.Length && _s[_p] == '.');
        return path;
    }

    private JsonNode? Value()
    {
        if (_p >= _s.Length) throw Error("expected a value");
        switch (_s[_p])
        {
            case '"': case '\'': return JsonValue.Create(Text());
            case '[': return Array();
            case '{': return InlineTable();
        }
        int start = _p;
        while (_p < _s.Length && _s[_p] is not (' ' or '\t' or '\n' or ',' or ']' or '}' or '#')) _p++;
        // A date and its time may be separated by one space.
        if (_p - start == 10 && IsDate(_s.AsSpan(start, 10)) && _p + 2 < _s.Length && _s[_p] == ' '
            && char.IsAsciiDigit(_s[_p + 1]) && char.IsAsciiDigit(_s[_p + 2]))
        {
            _p++;
            while (_p < _s.Length && _s[_p] is not (' ' or '\t' or '\n' or ',' or ']' or '}' or '#')) _p++;
            return Bare(_s.Substring(start, 10) + "T" + _s[(start + 11).._p]);
        }
        return Bare(_s[start.._p]);
    }

    private JsonArray Array()
    {
        if (++_depth > MaxDepth) throw Error("nested too deeply");
        var items = new JsonArray();
        _p++;
        while (true)
        {
            Cancel.Every(items.Count, 0x3FF);
            SkipLines();
            if (_p < _s.Length && _s[_p] == ']') break;
            items.Add(Value());
            SkipLines();
            if (_p < _s.Length && _s[_p] == ',') { _p++; continue; }
            if (_p >= _s.Length || _s[_p] != ']') throw Error("expected ',' or ']'");
            break;
        }
        _p++;
        _depth--;
        _closed.Add(items);
        return items;
    }

    private JsonObject InlineTable()
    {
        if (++_depth > MaxDepth) throw Error("nested too deeply");
        var table = new JsonObject();
        _p++;
        Blanks();
        if (_p < _s.Length && _s[_p] == '}') _p++;
        else
        {
            while (true)
            {
                Cancel.ThrowIfRequested();
                Pair(table);
                Blanks();
                if (_p < _s.Length && _s[_p] == ',') { _p++; continue; }
                Expect('}');
                break;
            }
        }
        _depth--;
        _closed.Add(table);
        return table;
    }

    private JsonNode? Bare(string token)
    {
        switch (token)
        {
            case "true": return JsonValue.Create(true);
            case "false": return JsonValue.Create(false);
            case "inf" or "+inf" or "-inf" or "nan" or "+nan" or "-nan": return null;
        }
        if (IsDate(token) || IsTime(token) || token.Length > 11 && IsDate(token.AsSpan(0, 10)) && token[10] is 'T' or 't' && IsTime(token.AsSpan(11)))
            return JsonValue.Create(token.Replace('t', 'T').Replace('z', 'Z'));

        bool negative = token.StartsWith('-');
        string digits = token.Length > 0 && token[0] is '+' or '-' ? token[1..] : token;
        if (digits.Length == 0 || digits[0] == '_' || digits[^1] == '_' || digits.Contains("__")) throw Error($"'{token}' is not a value");
        string number = digits.Replace("_", "");
        if (number.Length > 2 && number[0] == '0' && number[1] is 'x' or 'o' or 'b')
        {
            if (digits.Length != token.Length) throw Error($"'{token}' is not a value");
            int radix = number[1] switch { 'x' => 16, 'o' => 8, _ => 2 };
            long value = 0;
            foreach (char c in number.AsSpan(2))
            {
                int digit = char.IsAsciiHexDigit(c) ? Convert.ToInt32(c.ToString(), 16) : 99;
                if (digit >= radix || value > (long.MaxValue - digit) / radix) throw Error($"'{token}' is not a value");
                value = value * radix + digit;
            }
            return JsonValue.Create(value);
        }
        string lexeme = negative ? "-" + number : number;
        if (!number.All(c => char.IsAsciiDigit(c) || c is '.' or 'e' or 'E' or '+' or '-')) throw Error($"'{token}' is not a value");
        bool isFloat = number.AsSpan().IndexOfAny('.', 'e', 'E') >= 0;
        if (!isFloat && !long.TryParse(lexeme, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))
            throw Error($"'{token}' is not a value");
        // JSON's grammar for a number is TOML's once the sign and underscores are gone, and keeping the
        // lexeme keeps 80.0 a float.
        try
        {
            if (isFloat && !(double.TryParse(lexeme, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && double.IsFinite(d)))
                return null;
            return JsonNode.Parse(lexeme);
        }
        catch (JsonException) { throw Error($"'{token}' is not a value"); }
    }

    private static bool IsDate(ReadOnlySpan<char> t) =>
        t.Length == 10 && t[4] == '-' && t[7] == '-' && Digits(t[..4]) && Digits(t[5..7]) && Digits(t[8..]);

    private static bool IsTime(ReadOnlySpan<char> t)
    {
        if (t.Length < 8 || t[2] != ':' || t[5] != ':' || !Digits(t[..2]) || !Digits(t[3..5]) || !Digits(t[6..8])) return false;
        int i = 8;
        if (i < t.Length && t[i] == '.')
        {
            int start = ++i;
            while (i < t.Length && char.IsAsciiDigit(t[i])) i++;
            if (i == start) return false;
        }
        var zone = t[i..];
        return zone.Length == 0 || zone is "Z" or "z"
            || zone.Length == 6 && zone[0] is '+' or '-' && zone[3] == ':' && Digits(zone[1..3]) && Digits(zone[4..]);
    }

    private static bool Digits(ReadOnlySpan<char> t)
    {
        foreach (char c in t)
            if (!char.IsAsciiDigit(c)) return false;
        return true;
    }

    // ── strings ───────────────────────────────────────────────────────────

    private bool AtTriple(char quote) => _p + 2 < _s.Length && _s[_p + 1] == quote && _s[_p + 2] == quote;

    private string Text()
    {
        char quote = _s[_p];
        bool multiline = AtTriple(quote);
        _p += multiline ? 3 : 1;
        if (multiline && _p < _s.Length && _s[_p] == '\n') _p++;
        var text = new StringBuilder();
        while (_p < _s.Length)
        {
            char c = _s[_p];
            if (c == quote)
            {
                if (!multiline) { _p++; return text.ToString(); }
                int run = 1;
                while (run < 5 && _p + run < _s.Length && _s[_p + run] == quote) run++;
                _p += run;
                // Up to two quotes may stand right before the closing three.
                if (run >= 3) return text.Append(quote, run - 3).ToString();
                text.Append(quote, run);
            }
            else if (c == '\n' && !multiline) break;
            else if (c == '\\' && quote == '"')
            {
                _p++;
                Escape(text, multiline);
            }
            else if (c < ' ' && c is not ('\t' or '\n')) throw Error("a control character must be escaped");
            else
            {
                text.Append(c);
                _p++;
            }
        }
        throw Error("a string is not closed");
    }

    private void Escape(StringBuilder text, bool multiline)
    {
        if (_p >= _s.Length) throw Error("a string is not closed");
        char c = _s[_p++];
        switch (c)
        {
            case 'b': text.Append('\b'); return;
            case 't': text.Append('\t'); return;
            case 'n': text.Append('\n'); return;
            case 'f': text.Append('\f'); return;
            case 'r': text.Append('\r'); return;
            case 'e': text.Append('\u001B'); return;
            case '"' or '\\': text.Append(c); return;
            case 'x': CodePoint(text, 2); return;
            case 'u': CodePoint(text, 4); return;
            case 'U': CodePoint(text, 8); return;
        }
        // A backslash at the end of a line joins it to the next one with text on it.
        int i = _p - 1;
        while (i < _s.Length && _s[i] is ' ' or '\t') i++;
        if (!multiline || i >= _s.Length || _s[i] != '\n') throw Error($"unknown escape '\\{c}'");
        while (i < _s.Length && _s[i] is ' ' or '\t' or '\n') i++;
        _p = i;
    }

    private void CodePoint(StringBuilder text, int digits)
    {
        if (_p + digits > _s.Length
            || !uint.TryParse(_s.AsSpan(_p, digits), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint value)
            || value > 0x10FFFF || value is >= 0xD800 and <= 0xDFFF)
            throw Error("bad character escape");
        text.Append(char.ConvertFromUtf32((int)value));
        _p += digits;
    }

    // ── positions ─────────────────────────────────────────────────────────

    private void Blanks()
    {
        while (_p < _s.Length && _s[_p] is ' ' or '\t') _p++;
    }

    private void SkipLines()
    {
        while (_p < _s.Length)
        {
            if (_s[_p] is ' ' or '\t' or '\n') _p++;
            else if (_s[_p] == '#') Comment();
            else return;
        }
    }

    private void Comment()
    {
        int end = _s.IndexOf('\n', _p);
        _p = end < 0 ? _s.Length : end;
    }

    private void EndOfLine()
    {
        Blanks();
        if (_p < _s.Length && _s[_p] == '#') Comment();
        if (_p < _s.Length && _s[_p] != '\n') throw Error("expected the end of the line");
    }

    private void Expect(char c)
    {
        Blanks();
        if (_p >= _s.Length || _s[_p] != c) throw Error($"expected '{c}'");
        _p++;
    }

    private FormatException Error(string message)
    {
        int line = 1, start = 0;
        for (int i = 0; i < _p && i < _s.Length; i++)
            if (_s[i] == '\n') { line++; start = i + 1; }
        return new FormatException($"{message} at line {line} column {_p - start + 1}");
    }

    // ── order ─────────────────────────────────────────────────────────────

    /// <summary>Rebuild every table with its keys in sorted order, which is how the reference holds one.</summary>
    private static JsonObject Sorted(JsonObject table)
    {
        var entries = table.ToList();
        table.Clear();
        var sorted = new JsonObject();
        foreach (var (key, value) in entries.OrderBy(e => e.Key, StringComparer.Ordinal))
            sorted[key] = SortedNode(value);
        return sorted;
    }

    private static JsonNode? SortedNode(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject table: return Sorted(table);
            case JsonArray array:
                var items = array.ToList();
                array.Clear();
                foreach (var item in items) array.Add(SortedNode(item));
                return array;
            default: return node;
        }
    }
}
