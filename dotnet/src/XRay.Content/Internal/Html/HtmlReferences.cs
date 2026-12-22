using System.Collections.Frozen;
using System.Text;

namespace XRay.Content.Internal.Html;

/// <summary>
/// Character references as the HTML standard reads them (html-to-markdown-rs <c>text.rs::decode_character_reference</c>):
/// a number needs no semicolon and a Windows-1252 one names the character it was meant as, the old Latin-1 names need
/// no semicolon either, and in an attribute such a name followed by a letter, a digit or <c>=</c> is text
/// (<c>?a=1&amp;copy=2</c>).
/// </summary>
internal static class HtmlReferences
{
    private static readonly FrozenSet<string> WithoutSemicolon = (
        "AElig AMP Aacute Acirc Agrave Aring Atilde Auml COPY Ccedil ETH Eacute Ecirc Egrave Euml GT Iacute Icirc Igrave "
        + "Iuml LT Ntilde Oacute Ocirc Ograve Oslash Otilde Ouml QUOT REG THORN Uacute Ucirc Ugrave Uuml Yacute aacute "
        + "acirc acute aelig agrave amp aring atilde auml brvbar ccedil cedil cent copy curren deg divide eacute ecirc "
        + "egrave eth euml frac12 frac14 frac34 gt iacute icirc iexcl igrave iquest iuml laquo lt macr micro middot nbsp "
        + "not ntilde oacute ocirc ograve ordf ordm oslash otilde ouml para plusmn pound quot raquo reg sect shy sup1 sup2 "
        + "sup3 szlig thorn times uacute ucirc ugrave uml uuml yacute yen yuml").Split(' ').ToFrozenSet(StringComparer.Ordinal);

    internal static string Text(string text) => Decode(text, false);

    internal static string Attribute(string value) => Decode(value, true);

    private static string Decode(string text, bool attribute)
    {
        int amp = text.IndexOf('&');
        if (amp < 0) return text;
        var sb = new StringBuilder(text.Length);
        int copied = 0;
        while (amp >= 0)
        {
            int from = amp + 1;
            if (Read(text, amp, attribute, out string? value) is int end and > 0)
            {
                sb.Append(text, copied, amp - copied).Append(value);
                copied = from = end;
            }
            amp = text.IndexOf('&', from);
        }
        return copied == 0 ? text : sb.Append(text, copied, text.Length - copied).ToString();
    }

    /// <summary>Where the reference at <paramref name="amp"/> ends; 0 when there is none.</summary>
    private static int Read(string text, int amp, bool attribute, out string? value)
    {
        value = null;
        int start = amp + 1, end = start;
        if (start < text.Length && text[start] == '#') return ReadNumber(text, start + 1, out value);

        while (end < text.Length && char.IsAsciiLetterOrDigit(text[end])) end++;
        if (end == start) return 0;
        if (end < text.Length && text[end] == ';' && end - start <= HtmlEntityTable.MaxNameLength
            && HtmlEntityTable.Named.TryGetValue(text[start..end], out value)) return end + 1;

        for (int length = Math.Min(end - start, 6); length >= 2; length--)
        {
            string name = text.Substring(start, length);
            if (!WithoutSemicolon.Contains(name) || !HtmlEntityTable.Named.TryGetValue(name, out value)) continue;
            int next = start + length;
            return attribute && next < text.Length && (text[next] == '=' || char.IsAsciiLetterOrDigit(text[next])) ? 0 : next;
        }
        return 0;
    }

    private static int ReadNumber(string text, int at, out string? value)
    {
        value = null;
        bool hex = at < text.Length && text[at] is 'x' or 'X';
        if (hex) at++;
        int start = at;
        long number = 0;
        for (; at < text.Length && (hex ? char.IsAsciiHexDigit(text[at]) : char.IsAsciiDigit(text[at])); at++)
            number = Math.Min(number * (hex ? 16 : 10) + System.Convert.ToInt32(text[at].ToString(), 16), 0x110000);
        if (at == start) return 0;
        if (at < text.Length && text[at] == ';') at++;

        int code = (int)number;
        if (code is 0 or > 0x10FFFF or >= 0xD800 and <= 0xDFFF) code = 0xFFFD;
        else code = HtmlWalker.ReplaceNumericReference(code);
        if (code < 0x20 && code is not ('\t' or '\n' or '\f' or '\r')) return 0;
        value = char.ConvertFromUtf32(code);
        return at;
    }
}
