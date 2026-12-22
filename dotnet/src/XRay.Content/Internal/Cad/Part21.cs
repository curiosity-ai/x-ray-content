using System.Globalization;
using System.Text;
using XRay.Content.Core;

namespace XRay.Content.Internal.Cad;

internal enum StepKind { End, Unknown, Keyword, Reference, Number, Text, Enum, Null, List, Open, Close, Comma, Semicolon, Equals }

/// <summary>
/// A token or a parameter value. <see cref="Text"/> is a keyword, string, number or enumeration name; a typed value has
/// both a keyword and <see cref="Items"/>.
/// </summary>
internal readonly record struct StepValue(StepKind Kind, string Text = "", ulong Id = 0, List<StepValue>? Items = null);

/// <summary>
/// The records of an ISO 10303-21 exchange file, one at a time. Ported from the lexer and parser of Rust
/// `extractors/ifc.rs`. Lists nest and a record holds values up to fixed limits, and a long string is cut.
/// </summary>
internal ref struct Part21Reader(ReadOnlySpan<byte> data)
{
    public const int MaxStringBytes = 4096;
    private const int MaxNesting = 32, MaxValues = 100_000, MaxKeywordBytes = 256, MaxNumberBytes = 64;

    private readonly ReadOnlySpan<byte> _data = data.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? data[3..] : data;
    private int _at, _tokens, _values;
    private StepValue? _peeked;

    /// <summary>Strings longer than <see cref="MaxStringBytes"/>.</summary>
    public int CutStrings { get; private set; }

    public StepValue Next()
    {
        if (_peeked is not { } token) return Read();
        _peeked = null;
        return token;
    }

    public StepKind Peek() => (_peeked ??= Read()).Kind;

    /// <summary>Reads through the next <c>;</c>. False at the end of the input.</summary>
    public bool SkipStatement()
    {
        while (true)
        {
            var kind = Next().Kind;
            if (kind == StepKind.Semicolon) return true;
            if (kind == StepKind.End) return false;
        }
    }

    /// <summary>The parameters <c>(…);</c> after a keyword, or null when they are malformed.</summary>
    public List<StepValue>? Parameters()
    {
        _values = MaxValues;
        if (Peek() != StepKind.Open) return null;
        Next();
        if (ReadList(0) is not { } values || Peek() != StepKind.Semicolon) return null;
        Next();
        return values;
    }

    private List<StepValue>? ReadList(int depth)
    {
        var values = new List<StepValue>();
        while (true)
        {
            switch (Peek())
            {
                case StepKind.Close: Next(); return values;
                case StepKind.Comma: Next(); break;
                default:
                    if (ReadValue(depth) is not { } value) return null;
                    values.Add(value);
                    break;
            }
        }
    }

    private StepValue? ReadValue(int depth)
    {
        // The end of a statement is left for the caller, who looks for it after a failure.
        if (_values-- <= 0 || Peek() is StepKind.Semicolon or StepKind.End) return null;
        var token = Next();
        switch (token.Kind)
        {
            case StepKind.Text or StepKind.Reference or StepKind.Number or StepKind.Enum or StepKind.Null: return token;
            case StepKind.Keyword:
                if (Peek() != StepKind.Open) return null;
                Next();
                break;
            case StepKind.Open: break;
            default: return null;
        }
        return depth < MaxNesting && ReadList(depth + 1) is { } items ? new StepValue(StepKind.List, token.Text, 0, items) : null;
    }

    // ── tokens ────────────────────────────────────────────────────────────

    private void SkipBlanks()
    {
        while (true)
        {
            var rest = _data[_at..];
            int text = rest.IndexOfAnyExcept(" \t\r\n\f"u8);
            _at = text < 0 ? _data.Length : _at + text;
            if (text < 0 || !_data[_at..].StartsWith("/*"u8)) return;
            int end = _data[(_at + 2)..].IndexOf("*/"u8);
            _at = end < 0 ? _data.Length : _at + end + 4;
        }
    }

    private string TakeWhile(int keep, Func<byte, bool> accept)
    {
        int start = _at;
        while (_at < _data.Length && accept(_data[_at])) _at++;
        return Encoding.ASCII.GetString(_data[start..Math.Min(_at, start + keep)]);
    }

    private StepValue Read()
    {
        Cancel.Every(_tokens++, 0xFFFF);
        SkipBlanks();
        if (_at >= _data.Length) return new(StepKind.End);
        byte b = _data[_at];
        if (char.IsAsciiDigit((char)b) || b is (byte)'+' or (byte)'-')
            return new(StepKind.Number, TakeWhile(MaxNumberBytes, c => char.IsAsciiDigit((char)c) || c is (byte)'+' or (byte)'-' or (byte)'.' or (byte)'e' or (byte)'E'));
        if (char.IsAsciiLetter((char)b) || b is (byte)'_' or (byte)'!')
        {
            _at++;
            string name = (char)b + TakeWhile(MaxKeywordBytes, c => char.IsAsciiLetterOrDigit((char)c) || c is (byte)'_' or (byte)'-');
            return new(StepKind.Keyword, name.ToUpperInvariant());
        }
        _at++;
        switch ((char)b)
        {
            case '(': return new(StepKind.Open);
            case ')': return new(StepKind.Close);
            case ',': return new(StepKind.Comma);
            case ';': return new(StepKind.Semicolon);
            case '=': return new(StepKind.Equals);
            case '$' or '*': return new(StepKind.Null);
            case '\'': return new(StepKind.Text, ReadString());
            case '#':
                return ulong.TryParse(TakeWhile(MaxNumberBytes, c => char.IsAsciiDigit((char)c)), NumberStyles.None, CultureInfo.InvariantCulture, out ulong id)
                    ? new(StepKind.Reference, "", id)
                    : new(StepKind.Unknown);
            case '.':
                string value = TakeWhile(MaxKeywordBytes, c => char.IsAsciiLetterOrDigit((char)c) || c == (byte)'_');
                if (_at >= _data.Length || _data[_at] != '.') return new(StepKind.Unknown);
                _at++;
                return new(StepKind.Enum, value);
            default: return new(StepKind.Unknown);
        }
    }

    /// <summary>A string after its opening quote; two quotes stand for one.</summary>
    private string ReadString()
    {
        var kept = new List<byte>();
        bool cut = false;
        while (_at < _data.Length)
        {
            var rest = _data[_at..];
            int quote = rest.IndexOf((byte)'\'');
            var run = quote < 0 ? rest : rest[..quote];
            _at += quote < 0 ? rest.Length : quote + 1;
            bool doubled = quote >= 0 && _at < _data.Length && _data[_at] == '\'';
            if (doubled)
            {
                _at++;
                run = rest[..(quote + 1)];
            }
            int room = MaxStringBytes - kept.Count;
            cut |= run.Length > room;
            kept.AddRange(run[..Math.Min(run.Length, room)]);
            if (!doubled) break;
        }
        if (cut) CutStrings++;
        return DecodeEscapes(Encoding.UTF8.GetString(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(kept)));
    }

    /// <summary>
    /// The escapes <c>\\</c>, <c>\X\HH</c> and <c>\S\c</c> (ISO 8859-1), <c>\X2\…\X0\</c> (UTF-16) and <c>\X4\…\X0\</c>
    /// (UTF-32). A code page selector, <c>\PA\</c>, is dropped.
    /// </summary>
    internal static string DecodeEscapes(string text)
    {
        if (!text.Contains('\\')) return text;
        var output = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length;)
        {
            if (text[i] != '\\') { output.Append(text[i++]); continue; }
            var rest = text.AsSpan(i + 1);
            if (rest.StartsWith("\\")) { output.Append('\\'); i += 2; }
            else if (rest.StartsWith("X2\\") || rest.StartsWith("X4\\"))
            {
                int width = rest[1] == '2' ? 4 : 8, start = i + 4, end = text.IndexOf('\\', start);
                if (end < 0) end = text.Length;
                for (int at = start; at + width <= end; at += width)
                {
                    bool valid = uint.TryParse(text.AsSpan(at, width), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint code);
                    if (width == 4) { if (valid) output.Append((char)code); }
                    else output.Append(valid && Rune.IsValid(code) ? new Rune(code).ToString() : "\uFFFD");
                }
                bool closed = end < text.Length && text.AsSpan(end + 1).StartsWith("X0");
                i = Math.Min(text.Length, closed ? end + 4 : end + 1);
            }
            else if (rest.StartsWith("X\\"))
            {
                if (rest.Length >= 4 && byte.TryParse(rest.Slice(2, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out byte code))
                    output.Append((char)code);
                i += 5;
            }
            else if (rest.StartsWith("S\\"))
            {
                if (rest.Length > 2) output.Append((char)((byte)rest[2] | 0x80));
                i += 4;
            }
            else if (rest.Length >= 3 && rest[0] == 'P' && rest[2] == '\\') i += 4;
            else { output.Append('\\'); i++; }
        }
        return ReplaceLoneSurrogates(output.ToString());
    }

    private static string ReplaceLoneSurrogates(string text)
    {
        if (!text.AsSpan().ContainsAnyInRange('\uD800', '\uDFFF')) return text;
        var output = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes()) output.Append(rune.ToString());
        return output.ToString();
    }
}
