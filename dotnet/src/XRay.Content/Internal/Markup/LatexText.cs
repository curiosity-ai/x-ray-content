using System.Text;
using XRay.Content.Core;
using XRay.Content.Types;

namespace XRay.Content.Internal.Markup;

/// <summary>
/// The text of LaTeX source: accents and letter commands, comments, and inline commands read to plain text
/// with annotations. Ported from Rust <c>extractors/latex/utilities.rs</c> and the inline half of
/// <c>extractors/latex/mod.rs</c>.
/// </summary>
internal static class LatexText
{
    /// <summary>How deep commands nest inside one another; what is deeper stays as written.</summary>
    private const int MaxDepth = 64;

    private const char NoBreakSpace = '\u00a0';

    private static bool IsAsciiLetter(char c) => char.IsAsciiLetter(c);

    private static bool StartsWith(string text, int at, string value) =>
        string.CompareOrdinal(text, at, value, 0, value.Length) == 0;

    private static int SkipBlanks(string text, int at)
    {
        while (at < text.Length && text[at] is ' ' or '\t') at++;
        return at;
    }

    private static int SkipSpace(string text, int at)
    {
        while (at < text.Length && char.IsWhiteSpace(text[at])) at++;
        return at;
    }

    private static int CommandEnd(string text, int at)
    {
        while (at < text.Length && IsAsciiLetter(text[at])) at++;
        return at;
    }

    /// <summary>The index of the brace that closes the one before <paramref name="start"/>, or -1. An escaped
    /// brace does not count.</summary>
    internal static int ClosingBrace(string text, int start)
    {
        int depth = 1;
        for (int i = start; i < text.Length; i++)
        {
            Cancel.Every(i, 0xFFFF);
            switch (text[i])
            {
                case '\\': i++; break;
                case '{': depth++; break;
                case '}' when --depth == 0: return i;
            }
        }
        return -1;
    }

    /// <summary>The argument of the first <c>\command{…}</c> in the text, as written.</summary>
    internal static string? Argument(string text, string command)
    {
        string pattern = "\\" + command + "{";
        int start = text.IndexOf(pattern, StringComparison.Ordinal);
        if (start < 0) return null;
        start += pattern.Length;
        int end = ClosingBrace(text, start);
        return end < 0 ? null : text[start..end];
    }

    // ── symbols ─────────────────────────────────────────────────────────────

    /// <summary>The combining mark an accent command puts on its letter.</summary>
    private static char AccentMark(ReadOnlySpan<char> command) => command switch
    {
        "`" => '\u0300', "'" => '\u0301', "^" => '\u0302', "~" => '\u0303', "=" => '\u0304',
        "u" => '\u0306', "." => '\u0307', "\"" => '\u0308', "r" => '\u030A', "H" => '\u030B',
        "v" => '\u030C', "d" => '\u0323', "c" => '\u0327', "k" => '\u0328', "b" => '\u0331',
        _ => '\0',
    };

    private static char LetterCommand(ReadOnlySpan<char> command) => command switch
    {
        "ss" => 'ß', "o" => 'ø', "O" => 'Ø', "ae" => 'æ', "AE" => 'Æ', "oe" => 'œ', "OE" => 'Œ',
        "aa" => 'å', "AA" => 'Å', "l" => 'ł', "L" => 'Ł', "i" => 'ı', "j" => 'ȷ',
        _ => '\0',
    };

    /// <summary>The letter an accent applies to: a letter, or <c>\i</c> or <c>\j</c>, bare or alone in braces.</summary>
    private static bool AccentArgument(string text, int at, out string letter, out int end)
    {
        letter = "";
        end = at;
        bool braced = at < text.Length && text[at] == '{';
        if (braced) at++;
        bool dotless = at + 1 < text.Length && text[at] == '\\' && text[at + 1] is 'i' or 'j'
            && !(at + 2 < text.Length && IsAsciiLetter(text[at + 2]));
        if (dotless)
        {
            letter = text[at + 1].ToString();
            at += 2;
        }
        else
        {
            if (at >= text.Length || !Rune.TryGetRuneAt(text, at, out var rune) || !Rune.IsLetter(rune)) return false;
            letter = rune.ToString();
            at += rune.Utf16SequenceLength;
        }
        if (braced)
        {
            if (at >= text.Length || text[at] != '}') return false;
            at++;
        }
        else if (dotless) at = SkipBlanks(text, at);
        end = at;
        return true;
    }

    /// <summary>What an accent (<c>\"o</c>, <c>\c{c}</c>), a letter command (<c>\ss</c>) or a control space prints.</summary>
    private static bool SymbolCommand(string text, int at, out string printed, out int end)
    {
        printed = "";
        end = at;
        if (at + 1 >= text.Length || text[at] != '\\') return false;
        if (text[at + 1] == ' ') { printed = " "; end = at + 2; return true; }

        int nameEnd = CommandEnd(text, at + 1);
        bool word = nameEnd > at + 1;
        if (!word) nameEnd = at + 2;
        var command = text.AsSpan(at + 1, nameEnd - at - 1);
        if (AccentMark(command) is var mark && mark != '\0')
        {
            if (!AccentArgument(text, word ? SkipBlanks(text, nameEnd) : nameEnd, out string letter, out end)) return false;
            printed = Unicode.Composition.Compose(letter, mark);
            return true;
        }
        if (!word || LetterCommand(command) is not (var symbol and not '\0')) return false;
        printed = symbol.ToString();
        end = StartsWith(text, nameEnd, "{}") ? nameEnd + 2 : SkipBlanks(text, nameEnd);
        return true;
    }

    private static readonly (string Open, string Close)[] MathDelimiters = { ("$$", "$$"), ("$", "$"), ("\\[", "\\]"), ("\\(", "\\)") };

    private static int MathSpanEnd(string text, int at)
    {
        foreach (var (open, close) in MathDelimiters)
        {
            if (!StartsWith(text, at, open)) continue;
            bool escaped = false;
            for (int i = at + open.Length; i < text.Length; i++)
            {
                if (!escaped && StartsWith(text, i, close)) return i + close.Length;
                escaped = text[i] == '\\' && !escaped;
            }
            return text.Length;
        }
        return -1;
    }

    /// <summary>The end of a <c>\verb|…|</c> span, or -1. <paramref name="unclosed"/> keeps the delimiters
    /// already known to have no second one, so that they are looked for once.</summary>
    private static int VerbSpanEnd(string text, int at, HashSet<char> unclosed)
    {
        if (!StartsWith(text, at, "\\verb")) return -1;
        int start = at + 5;
        if (start >= text.Length) return -1;
        char delimiter = text[start];
        if (char.IsLetter(delimiter) || delimiter == '{' || unclosed.Contains(delimiter)) return -1;
        int end = text.IndexOf(delimiter, start + 1);
        if (end < 0) unclosed.Add(delimiter);
        return end < 0 ? -1 : end + 1;
    }

    /// <summary>The end of a link target, which is literal; for <c>\href</c> the opening of its label included.</summary>
    private static int UrlSpanEnd(string text, int at)
    {
        bool href = StartsWith(text, at, "\\href");
        int nameEnd = href ? at + 5 : StartsWith(text, at, "\\url") ? at + 4 : -1;
        if (nameEnd < 0 || (nameEnd < text.Length && IsAsciiLetter(text[nameEnd]))) return -1;
        int argument = ArgumentStart(text, nameEnd);
        if (argument == nameEnd) return -1;
        int depth = 1;
        for (int i = argument; i < text.Length; i++)
        {
            if (text[i] == '{') depth++;
            else if (text[i] == '}' && --depth == 0) return href ? ArgumentStart(text, i + 1) : i + 1;
        }
        return text.Length;
    }

    /// <summary>The position after an opening brace that follows here, or the same position.</summary>
    private static int ArgumentStart(string text, int at)
    {
        int brace = SkipSpace(text, at);
        return brace < text.Length && text[brace] == '{' ? brace + 1 : at;
    }

    /// <summary>
    /// Accents, letter commands and control spaces as the characters they print, and a group holding only one of
    /// them without its braces. Math, <c>\verb</c>, link targets and the argument braces of other commands stay as
    /// written, for whoever reads them next.
    /// </summary>
    internal static string ResolveSymbols(string text)
    {
        if (text.AsSpan().IndexOfAny('\\', '{') < 0) return text;
        var output = new StringBuilder(text.Length);
        var unclosed = new HashSet<char>();
        int at = 0;
        while (at < text.Length)
        {
            int next = text.AsSpan(at).IndexOfAny('\\', '$', '{');
            if (next < 0) break;
            output.Append(text, at, next);
            at += next;
            Cancel.ThrowIfRequested();

            int literal = MathSpanEnd(text, at);
            if (literal < 0) literal = VerbSpanEnd(text, at, unclosed);
            if (literal < 0) literal = UrlSpanEnd(text, at);
            if (literal >= 0)
            {
                output.Append(text, at, literal - at);
                at = literal;
            }
            else if (text[at] == '{')
            {
                if (SymbolCommand(text, at + 1, out string printed, out int end) && end < text.Length && text[end] == '}')
                {
                    output.Append(printed);
                    at = end + 1;
                }
                else
                {
                    output.Append('{');
                    at++;
                }
            }
            else if (SymbolCommand(text, at, out string symbol, out int symbolEnd))
            {
                output.Append(symbol);
                at = symbolEnd;
            }
            else
            {
                // The argument's own brace goes with the command, so that a sole accent in it does not take it.
                int nameEnd = CommandEnd(text, at + 1);
                int end2 = nameEnd > at + 1 ? ArgumentStart(text, nameEnd) : System.Math.Min(text.Length, at + 2);
                output.Append(text, at, end2 - at);
                at = end2;
            }
        }
        return output.Append(text, at, text.Length - at).ToString();
    }

    /// <summary>A text with its symbols and escapes read, and no other command touched (<c>clean_text</c>).</summary>
    internal static string Clean(string text)
    {
        text = ResolveSymbols(text);
        var output = new StringBuilder(text.Length);
        var unclosed = new HashSet<char>();
        bool escaped = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\\' && !escaped && VerbSpanEnd(text, i, unclosed) is var end and >= 0)
            {
                output.Append(text, i, end - i);
                i = end - 1;
                continue;
            }
            output.Append(c == '~' && !escaped ? NoBreakSpace : c);
            escaped = c == '\\' && !escaped;
        }
        return output.Replace("\\\\", "\n").Replace("\\&", "&").Replace("\\#", "#").Replace("\\_", "_")
            .Replace("\\{", "{").Replace("\\}", "}").Replace("\\%", "%").ToString().Trim();
    }

    // ── comments ────────────────────────────────────────────────────────────

    /// <summary>Takes comments off a paragraph that grows line by line, reading each line once.</summary>
    internal struct Comments
    {
        private bool _escaped;
        private int _urlDepth;

        /// <summary>Appends a line up to its comment; whether it had one, which also eats the line break.</summary>
        public bool Append(StringBuilder output, string line)
        {
            var unclosed = new HashSet<char>();
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (c == '\\' && !_escaped && VerbSpanEnd(line, i, unclosed) is var end and >= 0)
                {
                    i = end - 1;
                    continue;
                }
                if (_urlDepth > 0)
                {
                    if (c == '{') _urlDepth++;
                    else if (c == '}') _urlDepth--;
                    continue;
                }
                if (c == '{' && (line.AsSpan(0, i).EndsWith("\\url") || line.AsSpan(0, i).EndsWith("\\href")))
                {
                    _urlDepth = 1;
                    continue;
                }
                if (c == '%' && !_escaped)
                {
                    output.Append(line, 0, i);
                    return true;
                }
                _escaped = c == '\\' && !_escaped;
            }
            output.Append(line);
            return false;
        }
    }

    // ── inline commands ─────────────────────────────────────────────────────

    private static readonly (string Prefix, AnnotationKind Kind)[] Styles =
    {
        ("\\textbf{", MarkupHelpers.Bold), ("\\emph{", MarkupHelpers.Italic), ("\\textit{", MarkupHelpers.Italic),
        ("\\underline{", MarkupHelpers.Underline), ("\\texttt{", MarkupHelpers.Code),
    };

    private static readonly (string Command, string Text)[] Specials =
    {
        ("\\textgreater{}", ">"), ("\\textless{}", "<"), ("\\textbackslash{}", "\\"), ("\\ldots{}", "\u2026"),
        ("\\textendash{}", "\u2013"), ("\\textemdash{}", "\u2014"), ("\\textasciitilde{}", "~"),
        ("\\textasciicircum{}", "^"), ("\\textbar{}", "|"),
        ("\\ldots", "\u2026"), ("\\dots", "\u2026"), ("\\&", "&"), ("\\#", "#"), ("\\_", "_"), ("\\{", "{"),
        ("\\}", "}"), ("\\%", "%"), ("\\$", "$"), ("\\\\", "\n"), ("\\,", "\u2009"), ("\\;", " "), ("\\!", ""),
        ("\\~", "~"), ("\\^{}", "^"),
    };

    /// <summary>Text being written, with the UTF-8 offsets annotations are given in.</summary>
    private sealed class Output
    {
        public readonly StringBuilder Text = new();
        public readonly List<TextAnnotation> Annotations = new();
        public uint Length;

        public void Append(string text)
        {
            Text.Append(text);
            Length += (uint)Encoding.UTF8.GetByteCount(text);
        }

        public void Append(char ascii)
        {
            Text.Append(ascii);
            Length++;
        }
    }

    /// <summary>Reads inline commands to plain text; annotations carry UTF-8 offsets (<c>strip_inline_commands</c>).</summary>
    internal static (string Text, List<TextAnnotation> Annotations) Strip(string text)
    {
        var output = new Output();
        Strip(text, true, output, 0);
        return (output.Text.ToString(), output.Annotations);
    }

    /// <summary>For every opening brace the index of the one that closes it, or -1, found in one pass.</summary>
    private static int[] MatchBraces(string text)
    {
        var closing = new int[text.Length];
        Array.Fill(closing, -1);
        var open = new Stack<int>();
        for (int i = 0; i < text.Length; i++)
            switch (text[i])
            {
                case '\\': i++; break;
                case '{': open.Push(i); break;
                case '}' when open.TryPop(out int start): closing[start] = i; break;
            }
        return closing;
    }

    private static void Strip(string text, bool decode, Output output, int depth)
    {
        if (depth > MaxDepth) { output.Append(text); return; }
        if (decode) text = ResolveSymbols(text);
        int[] closing = text.Contains('{') ? MatchBraces(text) : Array.Empty<int>();
        var unclosed = new HashSet<char>();
        bool brackets = true;

        // The brace at this index as an argument: where it ends, or -1.
        int Close(int brace) => brace < text.Length && text[brace] == '{' ? closing[brace] : -1;

        void Annotated(string inner, bool decodeInner, bool literal, AnnotationKind kind)
        {
            uint start = output.Length;
            if (literal) output.Append(inner);
            else Strip(inner, decodeInner, output, depth + 1);
            if (start < output.Length) output.Annotations.Add(MarkupHelpers.Annotation(start, output.Length, kind));
        }

        int pos = 0;
        while (pos < text.Length)
        {
            Cancel.Every(pos, 0xFFF);
            char c = text[pos];
            if (c == '\\')
            {
                if (Command()) continue;
                output.Append('\\');
                pos++;
            }
            else if (c == '$')
            {
                int end = text.IndexOf('$', pos + 1);
                end = end < 0 ? text.Length : end + 1;
                output.Append(text[pos..end]);
                pos = end;
            }
            else if (StartsWith(text, pos, "---")) { output.Append("\u2014"); pos += 3; }
            else if (StartsWith(text, pos, "--")) { output.Append("\u2013"); pos += 2; }
            else if (StartsWith(text, pos, "``")) { output.Append("\u201C"); pos += 2; }
            else if (StartsWith(text, pos, "''")) { output.Append("\u201D"); pos += 2; }
            else if (c == '~') { output.Append("\u00a0"); pos++; }
            else if (c == '`') { output.Append("\u2018"); pos++; }
            else if (c == '\'') { output.Append("\u2019"); pos++; }
            else
            {
                int end = text.AsSpan(pos + 1).IndexOfAny("\\$-`'~");
                end = end < 0 ? text.Length : pos + 1 + end;
                output.Append(text[pos..end]);
                pos = end;
            }
        }

        bool Command()
        {
            foreach (var (prefix, kind) in Styles)
                if (StartsWith(text, pos, prefix) && Close(pos + prefix.Length - 1) is var end and >= 0)
                {
                    Annotated(text[(pos + prefix.Length)..end], decode, false, kind);
                    pos = end + 1;
                    return true;
                }
            if (StartsWith(text, pos, "\\href{") && Close(pos + 5) is var target and >= 0 && Close(target + 1) is var label and >= 0)
            {
                Annotated(text[(target + 2)..label], decode, false, MarkupHelpers.Link(text[(pos + 6)..target], null));
                pos = label + 1;
                return true;
            }
            if (StartsWith(text, pos, "\\url{") && Close(pos + 4) is var address and >= 0)
            {
                // A link target has no typography: only its escapes are read.
                string url = text[(pos + 5)..address].Replace("\\_", "_").Replace("\\%", "%").Replace("\\#", "#")
                    .Replace("\\&", "&").Replace("\\~", "~");
                Annotated(url, false, true, MarkupHelpers.Link(url, null));
                pos = address + 1;
                return true;
            }
            if (VerbSpanEnd(text, pos, unclosed) is var verb and >= 0)
            {
                Annotated(text[(pos + 6)..(verb - 1)], false, true, MarkupHelpers.Code);
                pos = verb;
                return true;
            }

            foreach (var (command, replacement) in Specials)
                if (StartsWith(text, pos, command))
                {
                    output.Append(replacement);
                    pos += command.Length;
                    return true;
                }
            if (StartsWith(text, pos, "\\ensuremath{") && Close(pos + 11) is var math and >= 0)
            {
                output.Append(text[(pos + 12)..math]);
                pos = math + 1;
                return true;
            }

            // Any other command gives its argument's text, or nothing.
            int at = pos + 1;
            while (at < text.Length && char.IsLetter(text[at])) at++;
            if (at == pos + 1) return false;
            if (brackets && at < text.Length && text[at] == '[')
            {
                int bracket = text.IndexOf(']', at);
                if (bracket < 0) brackets = false;
                else at = bracket + 1;
            }
            if (Close(at) is var close and >= 0)
            {
                if (close > at + 1) Strip(text[(at + 1)..close], decode, output, depth + 1);
                at = close + 1;
            }
            pos = at;
            return true;
        }
    }

    // ── metadata ────────────────────────────────────────────────────────────

    /// <summary>
    /// The text of a <c>\title</c>, <c>\author</c> or <c>\date</c> argument (<c>metadata_text</c>): notes are
    /// dropped, <c>\texorpdfstring</c> gives its plain-text argument, <c>\and</c> separates authors and a line
    /// break is a space.
    /// </summary>
    internal static string Metadata(string raw)
    {
        const char separator = '\u0001';
        var source = new StringBuilder(raw.Length);
        int at = 0;
        while (raw.IndexOf('\\', at) is var pos and >= 0)
        {
            source.Append(raw, at, pos - at);
            int nameEnd = CommandEnd(raw, pos + 1);
            switch (raw[(pos + 1)..nameEnd])
            {
                case "and" or "And" or "AND":
                    source.Append(separator);
                    at = SkipSpace(raw, nameEnd);
                    break;
                case "thanks" or "footnote":
                    at = SkipSpace(raw, nameEnd);
                    if (at < raw.Length && raw[at] == '{' && ClosingBrace(raw, at + 1) is var note and >= 0) at = note + 1;
                    break;
                case "texorpdfstring" when ArgumentStart(raw, nameEnd) is var typeset && typeset > nameEnd
                    && ClosingBrace(raw, typeset) is var typesetEnd and >= 0
                    && ArgumentStart(raw, typesetEnd + 1) is var plain && plain > typesetEnd + 1
                    && ClosingBrace(raw, plain) is var plainEnd and >= 0:
                    source.Append(raw, plain, plainEnd - plain);
                    at = plainEnd + 1;
                    break;
                default:
                    at = System.Math.Min(raw.Length, pos + 2);
                    source.Append(raw, pos, at - pos);
                    if (raw.AsSpan(pos, at - pos) is "\\\\")
                    {
                        if (at < raw.Length && raw[at] == '*') at++;
                        if (at < raw.Length && raw[at] == '[' && raw.IndexOf(']', at) is var length and >= 0) at = length + 1;
                    }
                    break;
            }
        }
        source.Append(raw, at, raw.Length - at);

        var joined = new StringBuilder();
        foreach (string part in Strip(source.ToString()).Text.Split(separator))
        {
            string entry = string.Join(' ', part.Split((char[])[' ', '\t', '\n', '\r', '\f'], StringSplitOptions.RemoveEmptyEntries));
            if (entry.Length == 0) continue;
            if (joined.Length > 0) joined.Append(joined[^1] == ',' ? " " : ", ");
            joined.Append(entry);
        }
        return joined.ToString();
    }
}
