using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using XRay.Content.Types;

namespace XRay.Content.Internal.Yaml;

/// <summary>
/// YAML 1.2 reader producing a <see cref="JsonNode"/> tree: block and flow collections, every
/// scalar style with its folding rules, anchors and aliases, tags (read and ignored), directives and
/// streams of several documents. Input that is not YAML raises <see cref="FormatException"/>, which
/// is what lets a caller fall back to reading the file as text.
/// </summary>
/// <remarks>
/// Stands in for the `yaml_serde` crate, deserialized into a JSON value: a mapping key is the text of
/// its scalar, a key that is itself a collection is an error, and an infinite or undefined float is null.
/// </remarks>
internal sealed class YamlParser
{
    /// <summary>Deepest nesting read, as in the reference deserializer.</summary>
    private const int MaxDepth = 128;

    /// <summary>How many nodes aliases may add in all, per node written in the source.</summary>
    private const long AliasExpansion = 100;

    private readonly string _s;
    private readonly Dictionary<string, (JsonNode? Node, long Size)> _anchors = new(StringComparer.Ordinal);
    private int _p;
    private int _lineStart;
    private int _depth;
    private long _nodes;
    private long _aliased;

    private YamlParser(string text) => _s = text;

    /// <summary>Read a stream: the value of its one document, or an array of the values of several.</summary>
    public static JsonNode? Parse(string text)
    {
        var documents = ParseDocuments(text);
        if (documents.Count == 1) return documents[0];
        return new JsonArray(documents.ToArray());
    }

    /// <summary>Read every document of a stream.</summary>
    public static List<JsonNode?> ParseDocuments(string text)
    {
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        if (text.StartsWith('\uFEFF')) text = text[1..];
        return new YamlParser(text).Stream();
    }

    // ── stream ────────────────────────────────────────────────────────────

    private List<JsonNode?> Stream()
    {
        var documents = new List<JsonNode?>();
        while (true)
        {
            Cancel.ThrowIfRequested();
            SkipToContent();
            bool directives = false;
            while (_p < _s.Length && Column == 0 && _s[_p] == '%')
            {
                directives = true;
                SkipLine();
                SkipToContent();
            }
            if (_p >= _s.Length)
            {
                if (directives) throw Error("a directive has no document");
                if (documents.Count == 0) documents.Add(null);
                return documents;
            }
            bool marked = AtMarker("---");
            if (marked) _p += 3;
            else if (directives) throw Error("a directive must be followed by '---'");
            else if (AtMarker("...")) { SkipLine(); continue; }

            _anchors.Clear();
            documents.Add(BlockNode(-1, compact: !marked, sequenceIndent: -1));
            SkipToContent();
            if (_p >= _s.Length) return documents;
            if (AtMarker("...")) { _p += 3; EndOfLine(); continue; }
            if (!AtMarker("---")) throw Error("expected the end of the document");
        }
    }

    // ── block nodes ───────────────────────────────────────────────────────

    /// <summary>
    /// A node indented past <paramref name="indent"/>. <paramref name="compact"/> says a mapping may
    /// start on the line already begun; <paramref name="sequenceIndent"/> is the column where a sequence is accepted although it
    /// is no deeper than its parent.
    /// </summary>
    private JsonNode? BlockNode(int indent, bool compact, int sequenceIndent)
    {
        Enter();
        int line = _lineStart;
        SkipToContent();
        string? anchor = null;
        bool properties = false;
        while (_p < _s.Length && !Outside(indent, sequenceIndent) && (_s[_p] == '&' || _s[_p] == '!'))
        {
            // Properties at the start of a line that go on to a key belong to that key's scalar;
            // with the value ignored but for its anchor, either reading gives the same text.
            char kind = _s[_p++];
            string name = PropertyName();
            if (kind == '&') anchor = name;
            properties = true;
            SkipToContent();
        }

        JsonNode? node;
        long before = _nodes + _aliased;
        if (_p >= _s.Length || Outside(indent, sequenceIndent)) node = null;
        else node = BlockContent(indent, compact || _lineStart != line, properties);
        if (anchor is not null) _anchors[anchor] = (node, _nodes + _aliased - before + 1);
        Leave();
        return node;
    }

    private bool Outside(int indent, int sequenceIndent)
    {
        if (Column <= indent) return !(Column == sequenceIndent && AtIndicator('-'));
        return Column == 0 && (AtMarker("---") || AtMarker("..."));
    }

    private JsonNode? BlockContent(int indent, bool mayBeMapping, bool properties)
    {
        _nodes++;
        char c = _s[_p];
        int column = Column, line = _lineStart;
        if (AtIndicator('-'))
        {
            if (!mayBeMapping) throw Error("a sequence is not allowed here");
            return Sequence(column);
        }
        if (AtIndicator('?'))
        {
            if (!mayBeMapping) throw Error("a mapping is not allowed here");
            return Mapping(column, null);
        }
        if (c is '|' or '>') return JsonValue.Create(BlockScalar(indent));

        JsonNode? value;
        string? key = null;
        bool plain = false;
        switch (c)
        {
            case '[': case '{': value = Flow(indent); break;
            case '"': case '\'': key = Quoted(); value = JsonValue.Create(key); break;
            case '*': value = Alias(out key); break;
            default:
                key = Plain(indent, flow: false);
                value = null;
                plain = true;
                break;
        }

        int end = _p;
        SkipBlanks();
        if (AtIndicator(':'))
        {
            if (!mayBeMapping || _lineStart != line)
                throw Error("a mapping value is not allowed here");
            if (key is null) throw Error("a mapping key must be a scalar");
            return Mapping(column, key);
        }
        if (_p < _s.Length && _s[_p] != '\n' && !(_s[_p] == '#' && _p > end))
            throw Error("unexpected text after a value");
        return plain ? Scalar(key!) : value;
    }

    private JsonArray Sequence(int column)
    {
        var items = new JsonArray();
        while (true)
        {
            Cancel.Every(items.Count, 0x3FF);
            _p++;
            items.Add(BlockNode(column, compact: true, sequenceIndent: -1));
            SkipToContent();
            if (_p >= _s.Length || Column < column || Column == 0 && (AtMarker("---") || AtMarker("..."))) return items;
            if (Column > column) throw Error("bad indentation of a sequence item");
            if (!AtIndicator('-')) return items;
        }
    }

    /// <summary>A block mapping whose keys start at <paramref name="column"/>. <paramref name="key"/> is
    /// the first key when it has been read already, with the position on its colon.</summary>
    private JsonObject Mapping(int column, string? key)
    {
        var map = new JsonObject();
        int count = 0;
        while (true)
        {
            Cancel.Every(count++, 0x3FF);
            if (key is null)
            {
                if (AtIndicator('?'))
                {
                    _p++;
                    key = KeyText(BlockNode(column, compact: true, sequenceIndent: column));
                    SkipToContent();
                    if (_p >= _s.Length || Column != column || !AtIndicator(':')) { map[key] = null; key = null; goto next; }
                }
                else key = Key(column);
            }
            _p++;
            map[key] = BlockNode(column, compact: false, sequenceIndent: column);
            key = null;
        next:
            SkipToContent();
            if (_p >= _s.Length || Column < column || Column == 0 && (AtMarker("---") || AtMarker("..."))) return map;
            if (Column > column) throw Error("bad indentation of a mapping entry");
        }
    }

    /// <summary>The simple key that starts here, leaving the position on its colon.</summary>
    private string Key(int column)
    {
        while (_s[_p] is '&' or '!')
        {
            bool isAnchor = _s[_p++] == '&';
            string name = PropertyName();
            SkipBlanks();
            if (isAnchor && _p < _s.Length) _anchors[name] = (JsonValue.Create(name), 1);
            if (_p >= _s.Length) throw Error("expected a mapping key");
        }
        int line = _lineStart;
        string? key;
        switch (_s[_p])
        {
            case '"': case '\'': key = Quoted(); break;
            case '*': Alias(out key); break;
            case '[': case '{': throw Error("a mapping key must be a scalar");
            default: key = AtIndicator(':') ? "" : Plain(column, flow: false); break;
        }
        SkipBlanks();
        if (key is null || _lineStart != line || !AtIndicator(':')) throw Error("could not find the ':' of a mapping entry");
        return key;
    }

    private string KeyText(JsonNode? node) => node switch
    {
        null => "null",
        JsonValue v when v.TryGetValue(out string? text) => text,
        JsonValue v => v.ToJsonString(),
        _ => throw Error("a mapping key must be a scalar"),
    };

    // ── flow collections ──────────────────────────────────────────────────

    private JsonNode Flow(int indent)
    {
        Enter();
        bool map = _s[_p++] == '{';
        char close = map ? '}' : ']';
        JsonNode result = map ? new JsonObject() : new JsonArray();
        int count = 0;
        while (true)
        {
            Cancel.Every(count++, 0x3FF);
            _nodes++;
            SkipFlowSpace(indent);
            if (_s[_p] == close) { _p++; break; }
            if (_s[_p] == ',') throw Error("unexpected ','");
            bool explicitKey = AtFlowIndicator('?');
            if (explicitKey) { _p++; SkipFlowSpace(indent); }

            JsonNode? node = _s[_p] == ':' && AtFlowIndicator(':') ? null : FlowNode(indent);
            SkipFlowSpace(indent);
            bool colon = _s[_p] == ':' && (AtFlowIndicator(':') || _s[_p - 1] is '"' or '\'' or ']' or '}');
            JsonNode? value = null;
            if (colon)
            {
                _p++;
                SkipFlowSpace(indent);
                if (_s[_p] != ',' && _s[_p] != close) value = FlowNode(indent);
                SkipFlowSpace(indent);
            }
            if (result is JsonObject obj) obj[KeyText(node)] = value;
            else if (colon || explicitKey) ((JsonArray)result).Add(new JsonObject { [KeyText(node)] = value });
            else ((JsonArray)result).Add(node);

            if (_s[_p] == ',') { _p++; continue; }
            if (_s[_p] != close) throw Error($"expected ',' or '{close}'");
        }
        Leave();
        return result;
    }

    private JsonNode? FlowNode(int indent)
    {
        string? anchor = null;
        while (_s[_p] is '&' or '!')
        {
            bool isAnchor = _s[_p++] == '&';
            string name = PropertyName();
            if (isAnchor) anchor = name;
            SkipFlowSpace(indent);
        }
        long before = _nodes + _aliased;
        JsonNode? node;
        switch (_s[_p])
        {
            case '[': case '{': node = Flow(indent); break;
            case '"': case '\'': node = JsonValue.Create(Quoted()); break;
            case '*': node = Alias(out _); break;
            case ',': case ']': case '}': node = null; break;
            default: node = Scalar(Plain(indent, flow: true)); break;
        }
        if (anchor is not null) _anchors[anchor] = (node, _nodes + _aliased - before + 1);
        return node;
    }

    /// <summary>Skip blanks, line breaks and comments inside a flow collection, which must go on.</summary>
    private void SkipFlowSpace(int indent)
    {
        while (_p < _s.Length)
        {
            char c = _s[_p];
            if (c is ' ' or '\t') _p++;
            else if (c == '\n') NextLine();
            else if (c == '#' && (_p == 0 || _s[_p - 1] is ' ' or '\t' or '\n')) SkipComment();
            else if (Column == 0 && (AtMarker("---") || AtMarker("..."))) throw Error("a flow collection is not closed");
            else return;
        }
        throw Error("a flow collection is not closed");
    }

    private bool AtFlowIndicator(char c) =>
        _s[_p] == c && (_p + 1 >= _s.Length || _s[_p + 1] is ' ' or '\t' or '\n' or ',' or '[' or ']' or '{' or '}');

    // ── aliases and properties ────────────────────────────────────────────

    private JsonNode? Alias(out string? key)
    {
        _p++;
        string name = PropertyName();
        if (!_anchors.TryGetValue(name, out var target)) throw Error($"unknown anchor '{name}'");
        _aliased += target.Size;
        if (_aliased > AliasExpansion * (_nodes + 100)) throw Error("aliases repeat too much of the document");
        key = target.Node is JsonValue or null ? KeyText(target.Node) : null;
        return target.Node?.DeepClone();
    }

    /// <summary>The rest of an anchor, alias or tag.</summary>
    private string PropertyName()
    {
        int start = _p;
        if (_p < _s.Length && _s[_p] == '<')
        {
            while (_p < _s.Length && _s[_p] is not ('>' or '\n')) _p++;
        }
        while (_p < _s.Length && _s[_p] is not (' ' or '\t' or '\n' or ',' or '[' or ']' or '{' or '}')) _p++;
        // `*name:` in key position: the colon that ends the key is not part of the name.
        if (_p > start && _s[_p - 1] == ':' && start > 0 && _s[start - 1] == '*') _p--;
        return _s[start.._p];
    }

    // ── scalars ───────────────────────────────────────────────────────────

    /// <summary>A plain scalar, folded over its continuation lines.</summary>
    private string Plain(int indent, bool flow)
    {
        char first = _s[_p];
        bool indicator = first is '-' or '?' or ':'
            ? _p + 1 >= _s.Length || _s[_p + 1] is ' ' or '\t' or '\n' || flow && _s[_p + 1] is ',' or '[' or ']' or '{' or '}'
            : first is ',' or '[' or ']' or '{' or '}' or '#' or '&' or '*' or '!' or '|' or '>' or '\'' or '"' or '%' or '@' or '`';
        if (indicator) throw Error($"a value cannot start with '{first}'");

        var text = new StringBuilder();
        while (true)
        {
            int start = _p, end = _p;
            while (_p < _s.Length)
            {
                char c = _s[_p];
                if (c == '\n') break;
                if (c == ':' && (_p + 1 >= _s.Length || _s[_p + 1] is ' ' or '\t' or '\n'
                                 || flow && _s[_p + 1] is ',' or '[' or ']' or '{' or '}')) break;
                if (flow && c is ',' or '[' or ']' or '{' or '}') break;
                if (c == '#' && _p > start && _s[_p - 1] is ' ' or '\t') break;
                _p++;
                if (c is not (' ' or '\t')) end = _p;
            }
            text.Append(_s, start, end - start);
            bool stopped = _p < _s.Length && _s[_p] != '\n';
            _p = end;
            if (stopped || _p >= _s.Length && end >= _s.Length) return text.ToString();

            // Look past the break for a continuation line.
            int savedPosition = _p, savedLine = _lineStart, breaks = 0;
            SkipBlanks();
            while (_p < _s.Length && _s[_p] == '\n')
            {
                breaks++;
                NextLine();
                SkipBlanks();
            }
            bool goesOn = _p < _s.Length && breaks > 0 && (flow || Column > indent) && _s[_p] != '#'
                && !(Column == 0 && (AtMarker("---") || AtMarker("...")))
                && !(flow && _s[_p] is ',' or '[' or ']' or '{' or '}')
                && !(_s[_p] == ':' && AtIndicator(':'));
            if (!goesOn)
            {
                _p = savedPosition;
                _lineStart = savedLine;
                return text.ToString();
            }
            if (breaks == 1) text.Append(' ');
            else text.Append('\n', breaks - 1);
        }
    }

    /// <summary>A single- or double-quoted scalar, folded over the lines it spans.</summary>
    private string Quoted()
    {
        char quote = _s[_p++];
        var text = new StringBuilder();
        while (_p < _s.Length)
        {
            char c = _s[_p];
            if (c == quote)
            {
                _p++;
                if (quote == '"' || _p >= _s.Length || _s[_p] != '\'') return text.ToString();
                text.Append('\'');
                _p++;
            }
            else if (c is ' ' or '\t' && BlankRun() is var run && (run >= _s.Length || _s[run] != '\n'))
            {
                text.Append(_s, _p, run - _p);
                _p = run;
            }
            else if (c is '\n' or ' ' or '\t')
            {
                SkipBlanks();
                int breaks = 0;
                while (_p < _s.Length && _s[_p] == '\n')
                {
                    breaks++;
                    NextLine();
                    SkipBlanks();
                }
                CheckContinuation();
                if (breaks == 1) text.Append(' ');
                else text.Append('\n', breaks - 1);
            }
            else if (c == '\\' && quote == '"')
            {
                _p++;
                if (_p < _s.Length && _s[_p] == '\n')
                {
                    NextLine();
                    SkipBlanks();
                    int extra = 0;
                    while (_p < _s.Length && _s[_p] == '\n') { extra++; NextLine(); SkipBlanks(); }
                    CheckContinuation();
                    text.Append('\n', extra);
                }
                else Escape(text);
            }
            else
            {
                text.Append(c);
                _p++;
            }
        }
        throw Error("a quoted scalar is not closed");
    }

    private void CheckContinuation()
    {
        if (_p < _s.Length && Column == 0 && (AtMarker("---") || AtMarker("...")))
            throw Error("a quoted scalar is not closed");
    }

    /// <summary>Where the blanks that start here end.</summary>
    private int BlankRun()
    {
        int i = _p;
        while (i < _s.Length && _s[i] is ' ' or '\t') i++;
        return i;
    }

    private void Escape(StringBuilder text)
    {
        if (_p >= _s.Length) throw Error("a quoted scalar is not closed");
        char n = _s[_p++];
        switch (n)
        {
            case '0': text.Append('\0'); break;
            case 'a': text.Append('\a'); break;
            case 'b': text.Append('\b'); break;
            case 't': case '\t': text.Append('\t'); break;
            case 'n': text.Append('\n'); break;
            case 'v': text.Append('\v'); break;
            case 'f': text.Append('\f'); break;
            case 'r': text.Append('\r'); break;
            case 'e': text.Append('\u001B'); break;
            case ' ': case '"': case '/': case '\\': text.Append(n); break;
            case 'N': text.Append('\u0085'); break;
            case '_': text.Append('\u00A0'); break;
            case 'L': text.Append('\u2028'); break;
            case 'P': text.Append('\u2029'); break;
            case 'x': CodePoint(text, 2); break;
            case 'u': CodePoint(text, 4); break;
            case 'U': CodePoint(text, 8); break;
            default: throw Error($"unknown escape '\\{n}'");
        }
    }

    private void CodePoint(StringBuilder text, int digits)
    {
        if (!Hex(digits, out uint value)) throw Error("bad character escape");
        // A pair of surrogate escapes, which JSON writers produce, is one character.
        if (digits == 4 && value is >= 0xD800 and <= 0xDBFF && _p + 1 < _s.Length && _s[_p] == '\\' && _s[_p + 1] == 'u')
        {
            _p += 2;
            if (!Hex(4, out uint low) || low is < 0xDC00 or > 0xDFFF) throw Error("bad character escape");
            value = 0x10000 + ((value - 0xD800) << 10) + (low - 0xDC00);
        }
        if (value > 0x10FFFF || value is >= 0xD800 and <= 0xDFFF) throw Error("bad character escape");
        text.Append(char.ConvertFromUtf32((int)value));
    }

    private bool Hex(int digits, out uint value)
    {
        value = 0;
        if (_p + digits > _s.Length
            || !uint.TryParse(_s.AsSpan(_p, digits), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value))
            return false;
        _p += digits;
        return true;
    }

    /// <summary>A literal (<c>|</c>) or folded (<c>&gt;</c>) block scalar.</summary>
    private string BlockScalar(int parentIndent)
    {
        bool folded = _s[_p++] == '>';
        char chomp = ' ';
        int given = 0;
        for (; _p < _s.Length; _p++)
        {
            char c = _s[_p];
            if (c is '+' or '-' && chomp == ' ') chomp = c;
            else if (c is >= '1' and <= '9' && given == 0) given = c - '0';
            else break;
        }
        EndOfLine();
        int indent = given > 0 ? Math.Max(parentIndent, 0) + given : -1;
        var lines = new List<string>();
        while (_p < _s.Length)
        {
            Cancel.Every(lines.Count, 0x3FF);
            int start = _p;
            int stop = _s.IndexOf('\n', start);
            if (stop < 0) stop = _s.Length;
            int spaces = 0;
            while (start + spaces < stop && _s[start + spaces] == ' ' && (indent < 0 || spaces < indent)) spaces++;
            bool blank = start + spaces == stop;
            if (!blank)
            {
                if (indent < 0)
                {
                    if (spaces <= parentIndent) break;
                    indent = spaces;
                }
                if (spaces < indent) break;
                if (indent == 0 && (AtMarker("---") || AtMarker("..."))) break;
            }
            lines.Add(blank ? "" : _s[(start + indent)..stop]);
            _p = stop;
            if (_p >= _s.Length) break;
            NextLine();
        }

        int last = lines.Count;
        while (last > 0 && lines[last - 1].Length == 0) last--;
        var text = new StringBuilder();
        for (int i = 0; i < last; i++)
        {
            if (i > 0)
            {
                bool spaced = lines[i].Length > 0 && lines[i][0] is ' ' or '\t'
                    || lines[i - 1].Length > 0 && lines[i - 1][0] is ' ' or '\t';
                if (!folded || spaced) text.Append('\n');
                else if (lines[i].Length == 0) text.Append('\n');
                else if (lines[i - 1].Length > 0) text.Append(' ');
                else if (i >= 2 && PreviousTextIsIndented(lines, i)) text.Append('\n');
            }
            text.Append(lines[i]);
        }
        if (chomp != '-' && last > 0) text.Append('\n');
        if (chomp == '+') text.Append('\n', lines.Count - last);
        return text.ToString();
    }

    private static bool PreviousTextIsIndented(List<string> lines, int i)
    {
        int j = i - 1;
        while (j >= 0 && lines[j].Length == 0) j--;
        return j < 0 || lines[j][0] is ' ' or '\t';
    }

    /// <summary>The value of a plain scalar under the core schema.</summary>
    /// <remarks>A number keeps the lexeme it was written with wherever JSON can express it, so an integer
    /// past 64 bits stays exact and "397.0" stays a float.</remarks>
    private static JsonNode? Scalar(string s)
    {
        switch (s)
        {
            case "" or "~" or "null" or "Null" or "NULL": return null;
            case "true" or "True" or "TRUE": return JsonValue.Create(true);
            case "false" or "False" or "FALSE": return JsonValue.Create(false);
        }
        string unsigned = s[0] is '+' or '-' ? s[1..] : s;
        if (unsigned is ".inf" or ".Inf" or ".INF" || s is ".nan" or ".NaN" or ".NAN") return null;
        if (unsigned.Length == 0 || !(char.IsAsciiDigit(unsigned[0]) || unsigned[0] == '.')) return JsonValue.Create(s);

        bool negative = s[0] == '-';
        if (unsigned.Length > 2 && unsigned[0] == '0' && Radix(unsigned) is { } radix)
            return JsonValue.Create(negative ? -radix : radix);
        // "007" is an identifier rather than a number.
        if (unsigned.Length > 1 && unsigned[0] == '0' && unsigned.All(char.IsAsciiDigit)) return JsonValue.Create(s);

        foreach (char c in unsigned)
            if (!(char.IsAsciiDigit(c) || c is '.' or '-' or '+' or 'e' or 'E')) return JsonValue.Create(s);
        string lexeme = s[0] == '+' ? unsigned : s;
        bool isFloat = unsigned.AsSpan().IndexOfAny('.', 'e', 'E') >= 0;
        // A magnitude past the range of a double is kept as the text it was written as.
        if (isFloat && !(double.TryParse(lexeme, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && double.IsFinite(d)))
            return JsonValue.Create(s);
        try { return JsonNode.Parse(lexeme); }
        catch (JsonException)
        {
            // ".5" and "1." are numbers here and not in JSON.
            return isFloat && double.TryParse(lexeme, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
                ? JsonNode.Parse(SerdeFloat.Format(value))
                : JsonValue.Create(s);
        }
    }

    private static long? Radix(string s)
    {
        int radix = s[1] switch { 'x' => 16, 'o' => 8, 'b' => 2, _ => 0 };
        if (radix == 0 || s.Length > 66) return null;
        long value = 0;
        foreach (char c in s.AsSpan(2))
        {
            int digit = char.IsAsciiHexDigit(c) ? Convert.ToInt32(c.ToString(), 16) : 99;
            if (digit >= radix || value > (long.MaxValue - digit) / radix) return null;
            value = value * radix + digit;
        }
        return value;
    }

    // ── positions ─────────────────────────────────────────────────────────

    private int Column => _p - _lineStart;

    private void Enter()
    {
        if (++_depth > MaxDepth) throw Error("nested too deeply");
    }

    private void Leave() => _depth--;

    private void NextLine()
    {
        _p++;
        _lineStart = _p;
    }

    private void SkipBlanks()
    {
        while (_p < _s.Length && _s[_p] is ' ' or '\t') _p++;
    }

    private void SkipComment()
    {
        int end = _s.IndexOf('\n', _p);
        _p = end < 0 ? _s.Length : end;
    }

    private void SkipLine()
    {
        SkipComment();
        if (_p < _s.Length) NextLine();
    }

    /// <summary>The rest of a line that may hold only blanks and a comment.</summary>
    private void EndOfLine()
    {
        int start = _p;
        SkipBlanks();
        if (_p < _s.Length && _s[_p] == '#' && _p > start) SkipComment();
        if (_p >= _s.Length) return;
        if (_s[_p] != '\n') throw Error("unexpected text at the end of a line");
        NextLine();
    }

    /// <summary>Skip to the next token, over blanks, line breaks and comments. A tab may separate
    /// tokens but not indent one.</summary>
    private void SkipToContent()
    {
        int tab = -1;
        bool seen = false;
        while (_p < _s.Length)
        {
            char c = _s[_p];
            if (c == ' ') _p++;
            else if (c == '\t')
            {
                if (!seen && IndentsLine()) tab = _p;
                seen = true;
                _p++;
            }
            else if (c == '\n') { tab = -1; seen = false; NextLine(); }
            else if (c == '#' && (_p == _lineStart || _s[_p - 1] is ' ' or '\t')) SkipComment();
            else break;
        }
        if (tab >= 0 && _p < _s.Length) throw Error("a tab cannot indent");
    }

    private bool IndentsLine()
    {
        for (int i = _lineStart; i < _p; i++)
            if (_s[i] != ' ') return false;
        return true;
    }

    /// <summary>At a block indicator: <paramref name="c"/> followed by a blank or the end of the line.</summary>
    private bool AtIndicator(char c) =>
        _p < _s.Length && _s[_p] == c && (_p + 1 >= _s.Length || _s[_p + 1] is ' ' or '\t' or '\n');

    private bool AtMarker(string marker) =>
        Column == 0 && string.CompareOrdinal(_s, _p, marker, 0, 3) == 0
        && (_p + 3 >= _s.Length || _s[_p + 3] is ' ' or '\t' or '\n');

    private FormatException Error(string message)
    {
        int line = 1;
        for (int i = 0; i < _lineStart && i < _s.Length; i++)
            if (_s[i] == '\n') line++;
        return new FormatException($"{message} at line {line} column {Column + 1}");
    }
}
