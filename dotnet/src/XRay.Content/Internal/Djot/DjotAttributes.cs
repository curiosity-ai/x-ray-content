namespace XRay.Content.Internal.Djot;

/// <summary>
/// Recognises a Djot attribute block, <c>{.class #id key="value" % comment %}</c>, so that it stays out of the
/// text. Ported from jotdown's `attr.rs`.
/// </summary>
internal static class DjotAttributes
{
    internal static bool IsName(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ':';

    /// <summary>The length of the attribute block at <paramref name="start"/>, or 0 when there is none.</summary>
    internal static int Length(string text, int start, int end)
    {
        int at = start + 1;
        while (at < end)
        {
            char c = text[at];
            if (c == '}') return at + 1 - start;
            if (char.IsWhiteSpace(c)) { at++; continue; }
            if (c == '%')
            {
                do at++; while (at < end && text[at] is not ('%' or '}'));
                if (at < end && text[at] == '%') at++;
                continue;
            }

            if (c is '.' or '#') at++;
            int name = at;
            while (at < end && IsName(text[at])) at++;
            if (at == name || at >= end) return 0;
            if (c is not ('.' or '#'))
            {
                if (text[at] != '=' || ++at >= end) return 0;
                if (text[at] == '"')
                {
                    do at += text[at] == '\\' ? 2 : 1; while (at < end && text[at] != '"');
                    if (++at >= end) return 0;
                }
                else
                {
                    int value = at;
                    while (at < end && IsName(text[at])) at++;
                    if (at == value || at >= end) return 0;
                }
            }
            if (text[at] != '}' && !char.IsWhiteSpace(text[at])) return 0;
        }
        return 0;
    }

    /// <summary>The identifier an attribute block sets.</summary>
    internal static string? Identifier(ReadOnlySpan<char> block)
    {
        bool quoted = false;
        for (int i = 1; i < block.Length; i++)
        {
            if (block[i] == '"') quoted = !quoted;
            if (quoted || block[i] != '#') continue;
            int end = i + 1;
            while (end < block.Length && IsName(block[end])) end++;
            return block[(i + 1)..end].ToString();
        }
        return null;
    }
}
