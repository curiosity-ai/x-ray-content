using System.Globalization;
using System.Text;
using XRay.Content.Core;

namespace XRay.Content.Internal.Web;

/// <summary>
/// Copies a style sheet with every address in it replaced by what it stands for, so that nothing is left to fetch:
/// <c>url()</c> and the strings of <c>image-set()</c> by the bytes, <c>@import</c> by the sheet itself. The result can stand
/// in a <c>style</c> element: no <c>&lt;</c> in it opens anything.
/// </summary>
/// <param name="picture">The address of a file as a <c>data:</c> URI, or null when the archive does not hold it.</param>
/// <param name="sheet">The cleaned sheet at an address, or null.</param>
/// <param name="room">How long the result may be; the sheet ends where it is reached.</param>
internal sealed class CssCleaner(Func<string, string?> picture, Func<string, string?> sheet, int room)
{
    /// <summary>An address that is one, and brings nothing.</summary>
    private const string Nothing = "data:,";

    private readonly StringBuilder _out = new();
    private readonly Stack<string> _functions = new();
    private string _css = "";
    private int _at;

    /// <summary>Whether the sheet was cut.</summary>
    public bool Cut { get; private set; }

    public string Clean(string css)
    {
        _css = css;
        while (_at < css.Length)
        {
            Cancel.Every(_at, 0x3FF);
            if (_out.Length > room) { Cut = true; return ""; }
            Next();
        }
        if (_out.Length > room) { Cut = true; return ""; }
        return _out.ToString();
    }

    private char Peek(int ahead) => _at + ahead < _css.Length ? _css[_at + ahead] : '\0';

    private void Next()
    {
        char c = _css[_at];
        if (c == '/' && Peek(1) == '*') { SkipComment(); return; }
        if (c is '"' or '\'')
        {
            string value = String();
            // Only these take an address as a plain string.
            if (_functions.TryPeek(out var function) && function is "image-set" or "-webkit-image-set" or "image" or "src") Address(value);
            else Quote(value);
            return;
        }
        if (c == '@' && IsName(Peek(1)))
        {
            _at++;
            string name = Name(out string raw);
            if (name == "import") Import();
            else if (name == "charset") Prelude();
            else _out.Append('@').Append(raw);
            return;
        }
        if (IsName(c))
        {
            string name = Name(out string raw);
            if (_at < _css.Length && _css[_at] == '(')
            {
                _at++;
                if (name == "url") { Address(UrlContent()); return; }
                _functions.Push(name);
                _out.Append(raw).Append('(');
                return;
            }
            _out.Append(raw);
            return;
        }
        if (c == '(') _functions.Push("");
        else if (c == ')') _functions.TryPop(out _);
        else if (c == '<' && string.CompareOrdinal(_css, _at, "<!--", 0, 4) == 0) { _at += 4; return; }
        else if (c == '-' && string.CompareOrdinal(_css, _at, "-->", 0, 3) == 0) { _at += 3; return; }
        _at++;
        // A comparison in a media query is the one use of it that means something.
        if (c == '<' && !HtmlTokens.IsSpace(Peek(0)) && !char.IsAsciiDigit(Peek(0)) && Peek(0) != '=') _out.Append("\\3C ");
        else _out.Append(c);
    }

    /// <summary>
    /// A string or an address, written anew: what a browser reads is then what was read here, wherever the sheet broke off.
    /// </summary>
    private void Quote(string text)
    {
        _out.Append('"');
        foreach (char c in text)
        {
            if (c is '"' or '\\' or '<' || c < ' ') _out.Append('\\').Append(((int)c).ToString("X", CultureInfo.InvariantCulture)).Append(' ');
            else _out.Append(c);
        }
        _out.Append('"');
    }

    private void Address(string address)
    {
        address = address.Trim();
        string? found = address.StartsWith('#') || address.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? address : picture(address);
        found ??= Nothing;
        if (_out.Length + (long)found.Length > room) { Cut = true; found = Nothing; }
        _out.Append("url(");
        Quote(found);
        _out.Append(')');
    }

    /// <summary>The import itself is dropped; the sheet stands in its place, in a block of its own for the media it is for.</summary>
    private void Import()
    {
        SkipBlank();
        string? address = null;
        if (_at < _css.Length && _css[_at] is '"' or '\'') address = String();
        else if (_at < _css.Length && IsName(_css[_at]) && Name(out _) == "url" && _at < _css.Length && _css[_at] == '(')
        {
            _at++;
            address = UrlContent();
        }
        string media = Prelude().Trim();
        if (address is null || sheet(address.Trim()) is not { Length: > 0 } text) return;
        if (_out.Length + (long)text.Length > room) { Cut = true; return; }
        // A layer or a condition is not a list of media, and neither is a prelude with anything unusual in it.
        bool plain = media.Length > 0 && media.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or ',' or '(' or ')' or ':' or '-' or '.')
            && !media.StartsWith("layer", StringComparison.OrdinalIgnoreCase) && !media.StartsWith("supports", StringComparison.OrdinalIgnoreCase);
        if (plain) _out.Append("@media ").Append(media).Append('{').Append(text).Append('}');
        else _out.Append(text).Append('\n');
    }

    /// <summary>Everything to the end of a statement, taken off.</summary>
    private string Prelude()
    {
        int start = _at;
        while (_at < _css.Length && _css[_at] is not (';' or '{' or '}'))
        {
            if (_css[_at] is '"' or '\'') String();
            else if (_css[_at] == '\\') _at = Math.Min(_css.Length, _at + 2);
            else _at++;
        }
        string prelude = _css[start.._at];
        if (_at < _css.Length && _css[_at] == ';') _at++;
        return prelude;
    }

    private void SkipComment()
    {
        int end = _css.IndexOf("*/", _at + 2, StringComparison.Ordinal);
        _at = end < 0 ? _css.Length : end + 2;
        _out.Append(' ');
    }

    private void SkipBlank()
    {
        while (_at < _css.Length)
        {
            if (HtmlTokens.IsSpace(_css[_at])) _at++;
            else if (_css[_at] == '/' && Peek(1) == '*') SkipComment();
            else return;
        }
    }

    private static bool IsName(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '\\' || c >= '\u0080';

    /// <summary>A name in lower case with its escapes read, since <c>u\72l(</c> is <c>url(</c> to a browser.</summary>
    private string Name(out string raw)
    {
        int start = _at;
        var name = new StringBuilder();
        bool dangling = false;
        while (_at < _css.Length && IsName(_css[_at]))
        {
            if (_css[_at] == '-' && string.CompareOrdinal(_css, _at, "-->", 0, 3) == 0 && _at > start) break;
            if (_css[_at] == '\\') dangling = !Escape(name);
            else name.Append(_css[_at++]);
        }
        // A sheet can end in a lone backslash, which would escape whatever is written after it.
        raw = dangling ? _css[start..(_at - 1)] : _css[start.._at];
        return name.ToString().ToLowerInvariant();
    }

    private bool Escape(StringBuilder into)
    {
        _at++;
        int value = 0, digits = 0;
        while (digits < 6 && _at < _css.Length && char.IsAsciiHexDigit(_css[_at]))
        {
            value = value * 16 + Convert.ToInt32(_css[_at++].ToString(), 16);
            digits++;
        }
        if (digits > 0)
        {
            if (_at < _css.Length && HtmlTokens.IsSpace(_css[_at])) _at++;
            into.Append(Rune.IsValid(value) && value != 0 ? new Rune(value).ToString() : "\uFFFD");
        }
        else if (_at < _css.Length) into.Append(_css[_at++]);
        else return false;
        return true;
    }

    /// <summary>What a string says. The end of the line ends one that is not closed.</summary>
    private string String()
    {
        char quote = _css[_at++];
        var text = new StringBuilder();
        while (_at < _css.Length && _css[_at] != quote && _css[_at] is not ('\n' or '\r' or '\f'))
        {
            if (_css[_at] != '\\') text.Append(_css[_at++]);
            else if (Peek(1) is '\n' or '\r' or '\f') _at += 2; // an escaped end of line is nothing
            else Escape(text);
        }
        if (_at < _css.Length && _css[_at] == quote) _at++;
        return text.ToString();
    }

    private string UrlContent()
    {
        while (_at < _css.Length && HtmlTokens.IsSpace(_css[_at])) _at++;
        string value;
        if (_at < _css.Length && _css[_at] is '"' or '\'')
        {
            value = String();
            while (_at < _css.Length && _css[_at] != ')') _at++;
        }
        else
        {
            var text = new StringBuilder();
            while (_at < _css.Length && _css[_at] != ')')
            {
                if (_css[_at] == '\\') Escape(text);
                else text.Append(_css[_at++]);
            }
            value = text.ToString();
        }
        if (_at < _css.Length) _at++;
        return value;
    }
}
