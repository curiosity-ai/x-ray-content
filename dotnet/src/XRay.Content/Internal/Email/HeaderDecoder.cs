// Ported from crates/xberg/src/extraction/email.rs — header decoding that `mail_parser`
// performs (RFC 2047 encoded-words, RFC 2231 parameters). Addresses are in AddressHeader.
// Native MIME parser.
using System.Text;

namespace XRay.Content.Internal.Email;

/// <summary>Header-level helpers: RFC 2047 encoded-word decoding and Content-Type parsing.</summary>
internal static class HeaderDecoder
{
    /// <summary>
    /// Decode an RFC 2047 header value (<c>=?charset?B|Q?text?=</c>). Runs of adjacent
    /// encoded-words separated only by whitespace are concatenated with the whitespace
    /// dropped (per RFC 2047 §6.2). Non-encoded text is passed through unchanged. Words of one character set are
    /// decoded together: many mail programs cut a header between the bytes of a character.
    /// </summary>
    internal static string DecodeEncodedWords(string input)
    {
        if (input.IndexOf("=?", StringComparison.Ordinal) < 0)
            return input;

        var sb = new StringBuilder(input.Length);
        int i = 0;
        int n = input.Length;
        bool prevWasEncoded = false;
        var pending = new List<byte>();
        string pendingCharset = "";

        void Flush()
        {
            if (pending.Count > 0) sb.Append(CharsetDecoder.Decode(pendingCharset, pending.ToArray()));
            pending.Clear();
        }

        while (i < n)
        {
            int start = input.IndexOf("=?", i, StringComparison.Ordinal);
            if (start < 0)
            {
                Flush();
                sb.Append(input, i, n - i);
                break;
            }

            // Emit the literal gap before this token.
            string gap = input.Substring(i, start - i);
            bool word = TryDecodeOneWord(input, start, out string charset, out byte[] bytes, out int end);
            if (!word || gap.Trim().Length > 0 || !charset.Equals(pendingCharset, StringComparison.OrdinalIgnoreCase)) Flush();
            if (!(word && prevWasEncoded && gap.Trim().Length == 0))
                sb.Append(gap);

            if (word)
            {
                pendingCharset = charset;
                pending.AddRange(bytes);
                i = end;
                prevWasEncoded = true;
            }
            else
            {
                sb.Append("=?");
                i = start + 2;
                prevWasEncoded = false;
            }
        }

        Flush();
        return sb.ToString();
    }

    private static bool TryDecodeOneWord(string s, int start, out string charset, out byte[] bytes, out int end)
    {
        charset = "";
        bytes = [];
        end = start;
        // Layout: =?charset?enc?text?=
        int p1 = s.IndexOf('?', start + 2);
        if (p1 < 0) return false;
        int p2 = s.IndexOf('?', p1 + 1);
        if (p2 < 0 || p2 != p1 + 2) return false; // encoding is a single char
        int p3 = s.IndexOf("?=", p2 + 1, StringComparison.Ordinal);
        if (p3 < 0) return false;

        charset = s.Substring(start + 2, p1 - (start + 2));
        // RFC 2231 §5 lets a language follow the charset: =?utf-8*en?Q?...?=
        int star = charset.IndexOf('*');
        if (star > 0) charset = charset[..star];
        char enc = char.ToUpperInvariant(s[p1 + 1]);
        string text = s.Substring(p2 + 1, p3 - (p2 + 1));

        if (enc == 'B')
        {
            try { bytes = ContentTransferDecoder.DecodeBase64(text); }
            catch (Exception) when (Cancel.NotCancelling) { return false; }
        }
        else if (enc == 'Q')
        {
            bytes = DecodeQEncoding(text);
        }
        else
        {
            return false;
        }

        end = p3 + 2;
        return true;
    }

    // RFC 2047 "Q" encoding: like quoted-printable but '_' means space.
    private static byte[] DecodeQEncoding(string text)
    {
        var outBytes = new List<byte>(text.Length);
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '_')
            {
                outBytes.Add((byte)' ');
                i++;
            }
            else if (c == '=' && i + 2 < text.Length && TryHex(text[i + 1], out int hi) && TryHex(text[i + 2], out int lo))
            {
                outBytes.Add((byte)((hi << 4) | lo));
                i += 3;
            }
            else
            {
                outBytes.Add((byte)(c & 0xFF));
                i++;
            }
        }
        return outBytes.ToArray();
    }

    private static bool TryHex(char c, out int value)
    {
        if (c >= '0' && c <= '9') { value = c - '0'; return true; }
        if (c >= 'A' && c <= 'F') { value = c - 'A' + 10; return true; }
        if (c >= 'a' && c <= 'f') { value = c - 'a' + 10; return true; }
        value = 0;
        return false;
    }

    /// <summary>Strip a single pair of surrounding angle brackets (Message-ID normalization).</summary>
    internal static string StripAngleBrackets(string value)
    {
        string v = value.Trim();
        if (v.StartsWith('<') && v.EndsWith('>') && v.Length >= 2)
            return v.Substring(1, v.Length - 2).Trim();
        return v;
    }

    /// <summary>
    /// Parse a Content-Type / Content-Disposition value into a lower-cased primary token
    /// and a case-insensitive parameter map. Parameter values may be quoted, and may use the
    /// RFC 2231 forms: <c>name*=charset'language'percent-encoded</c>, and <c>name*0</c>,
    /// <c>name*1*</c> and so on for a value cut into sections. Either wins over a plain
    /// parameter of the same name, which is there for readers that know neither.
    /// </summary>
    internal static (string Value, Dictionary<string, string> Params) ParseParameterized(string raw)
    {
        var parts = SplitSemicolons(raw);
        string value = parts.Count > 0 ? parts[0].Trim().ToLowerInvariant() : "";
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, SortedDictionary<int, (string Text, bool Encoded)>>? extended = null;
        for (int i = 1; i < parts.Count; i++)
        {
            string p = parts[i].Trim();
            int eq = p.IndexOf('=');
            if (eq < 0) continue;
            string key = p.Substring(0, eq).Trim().ToLowerInvariant();
            string val = UnquoteParameter(p.Substring(eq + 1).Trim());

            int star = key.IndexOf('*');
            if (star <= 0)
            {
                if (key.Length > 0) dict[key] = val;
                continue;
            }

            // name*   name*0   name*0*
            string section = key[(star + 1)..];
            bool encoded = section.Length == 0 || section.EndsWith('*');
            section = section.TrimEnd('*');
            int number = 0;
            if (section.Length > 0 && (!int.TryParse(section, out number) || number < 0)) continue;
            extended ??= new(StringComparer.OrdinalIgnoreCase);
            if (!extended.TryGetValue(key[..star], out var sections)) extended[key[..star]] = sections = new();
            sections.TryAdd(number, (val, encoded));
        }

        if (extended is not null)
            foreach (var (key, sections) in extended)
                dict[key] = JoinSections(sections.Values);
        return (value, dict);
    }

    private static string JoinSections(IEnumerable<(string Text, bool Encoded)> sections)
    {
        var bytes = new List<byte>();
        string? charset = null;
        bool first = true;
        foreach (var (section, encoded) in sections)
        {
            string text = section;
            if (first && encoded)
            {
                int q1 = text.IndexOf('\'');
                int q2 = q1 < 0 ? -1 : text.IndexOf('\'', q1 + 1);
                if (q2 >= 0)
                {
                    charset = text[..q1];
                    text = text[(q2 + 1)..];
                }
            }
            first = false;

            for (int i = 0; i < text.Length; i++)
            {
                if (encoded && text[i] == '%' && i + 2 < text.Length
                    && TryHex(text[i + 1], out int hi) && TryHex(text[i + 2], out int lo))
                {
                    bytes.Add((byte)((hi << 4) | lo));
                    i += 2;
                }
                else if (text[i] <= '\u007F') bytes.Add((byte)text[i]);
                else
                {
                    // A raw character of a header that was read in the message's charset already.
                    int length = char.IsHighSurrogate(text[i]) && i + 1 < text.Length ? 2 : 1;
                    bytes.AddRange(CharsetDecoder.ResolveEncoding(charset).GetBytes(text.Substring(i, length)));
                    i += length - 1;
                }
            }
        }
        return CharsetDecoder.Decode(charset, bytes.ToArray());
    }

    private static string UnquoteParameter(string val)
    {
        if (val.Length < 2 || val[0] != '"' || val[^1] != '"') return val;
        val = val.Substring(1, val.Length - 2);
        // Only the two characters that need it are unescaped: Windows mailers write a path as it is.
        return val.Contains('\\') ? val.Replace("\\\"", "\"").Replace("\\\\", "\\") : val;
    }

    private static List<string> SplitSemicolons(string s)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        bool inQuotes = false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '\\' && inQuotes && i + 1 < s.Length && s[i + 1] == '"' && s.IndexOf('"', i + 2) >= 0)
            {
                current.Append(c).Append(s[++i]);
                continue;
            }
            if (c == '"') { inQuotes = !inQuotes; current.Append(c); }
            else if (c == ';' && !inQuotes) { result.Add(current.ToString()); current.Clear(); }
            else current.Append(c);
        }
        if (current.Length > 0) result.Add(current.ToString());
        return result;
    }
}
