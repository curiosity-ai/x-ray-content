using System;
using System.Collections.Generic;
using System.Text;

namespace XRay.Content.Internal.PdfOxide.Text;

/// <summary>
/// Rejoins the words a page's line breaks split across a hyphen, in the assembled plain text.
/// </summary>
/// <remarks>
/// Ports <c>crates/xberg/src/pdf/native/text/line_wrap_hyphens.rs :: rejoin_line_wrap_hyphens</c>
/// and the rule it asks, <c>classify_wrap</c> in <c>pdf/structure/pipeline.rs</c>. The evidence for
/// a hyphen the author wrote is the page's own text: the same pair written mid-line elsewhere.
/// </remarks>
internal static class OxLineWrapHyphens
{
    private enum Wrap { NotApplicable, Weld, KeepHyphen }

    private const int MIN_WRAPPED_STEM_LETTERS = 2;
    private const int MIN_WITNESS_WORD_LETTERS = 2;

    private static readonly HashSet<(string, string)> PreservedCompounds = new()
    {
        ("cost", "effective"), ("evidence", "based"), ("high", "level"), ("long", "term"),
        ("low", "level"), ("real", "time"), ("short", "term"), ("state", "of-the-art"),
        ("user", "defined"), ("well", "known"),
    };

    public static string Rejoin(string text)
    {
        if (text.AsSpan().IndexOfAny("-\u2010\u2011\u00AD") < 0) return text;

        HashSet<(string, string)>? witnesses = null;
        var joined = new StringBuilder(text.Length);
        int rest = 0;
        while (rest < text.Length)
        {
            int breakAt = text.IndexOf('\n', rest);
            if (breakAt < 0) break;

            int continuation = breakAt;
            while (continuation < text.Length && text[continuation] is '\n' or '\r' or ' ' or '\t') continuation++;
            int lineEnd = breakAt;
            while (lineEnd > rest && text[lineEnd - 1] is ' ' or '\t' or '\r') lineEnd--;

            var wrap = Wrap.NotApplicable;
            if (lineEnd > rest && IsWrapHyphen(text[lineEnd - 1]))
            {
                witnesses ??= RecordWitnesses(text);
                wrap = Classify(text.AsSpan(rest, lineEnd - rest), text.AsSpan(continuation), witnesses);
            }

            if (wrap == Wrap.NotApplicable)
            {
                joined.Append(text, rest, continuation - rest);
            }
            else
            {
                joined.Append(text, rest, lineEnd - 1 - rest);
                if (wrap == Wrap.KeepHyphen) joined.Append('-');
            }
            rest = continuation;
        }
        return joined.Append(text, rest, text.Length - rest).ToString();
    }

    private static bool IsWordHyphen(char c) => c is '-' or '\u2010' or '\u2011';

    private static bool IsWrapHyphen(char c) => IsWordHyphen(c) || c == '\u00AD';

    private static Wrap Classify(
        ReadOnlySpan<char> left, ReadOnlySpan<char> right, HashSet<(string, string)> witnesses)
    {
        char hyphen = left[^1];
        var stem = left[..^1];
        int wordStart = stem.Length;
        while (wordStart > 0 && !char.IsWhiteSpace(stem[wordStart - 1])) wordStart--;
        var stemWord = stem[wordStart..];
        right = right.TrimStart();
        var rightLetters = LeadingLetters(right);

        // A soft hyphen never belongs to a compound, and a token the hyphen also opens is a
        // dash pair (a form's `-0-`).
        var compound = IsWordHyphen(hyphen) && !(stemWord.Length > 0 && IsWrapHyphen(stemWord[0]))
            ? Wrap.KeepHyphen
            : Wrap.NotApplicable;

        var stemLetters = TrailingLetters(stem);
        if (stemLetters.Length == 0)
        {
            bool numericOrBracketed = stem.Length > 0 && (char.IsAsciiDigit(stem[^1]) || stem[^1] is ')' or ']');
            return numericOrBracketed && StartsLowercaseWord(rightLetters) ? compound : Wrap.NotApplicable;
        }

        char last = stemLetters[^1];
        if (IsCjk(last)) return Wrap.NotApplicable;
        if (IsAllCapsWord(stemLetters) && IsAllCapsWord(rightLetters)) return compound;
        if (!StartsLowercaseWord(rightLetters)) return Wrap.NotApplicable;
        if (stemLetters.Length < MIN_WRAPPED_STEM_LETTERS) return compound;

        int rightEnd = 0;
        while (rightEnd < right.Length && !char.IsWhiteSpace(right[rightEnd])) rightEnd++;
        return !char.IsLower(last) || IsLexicalCompound(stemWord, right[..rightEnd], witnesses)
            ? Wrap.KeepHyphen
            : Wrap.Weld;
    }

    private static bool IsLexicalCompound(
        ReadOnlySpan<char> left, ReadOnlySpan<char> right, HashSet<(string, string)> witnesses)
    {
        static string Core(ReadOnlySpan<char> word)
        {
            int start = 0, end = word.Length;
            while (start < end && !char.IsLetterOrDigit(word[start]) && word[start] != '-') start++;
            while (end > start && !char.IsLetterOrDigit(word[end - 1]) && word[end - 1] != '-') end--;
            return word[start..end].ToString().ToLowerInvariant();
        }

        var pair = (Core(left), Core(right));
        return PreservedCompounds.Contains(pair) || witnesses.Contains(pair);
    }

    /// <summary>The pairs the text writes as one hyphenated word (<c>record_hyphen_witnesses</c>).</summary>
    private static HashSet<(string, string)> RecordWitnesses(string text)
    {
        var witnesses = new HashSet<(string, string)>();
        for (int i = 1; i + 1 < text.Length; i++)
        {
            if (!IsWordHyphen(text[i]) || !char.IsLetter(text[i - 1]) || !char.IsLetter(text[i + 1])) continue;
            var left = TrailingLetters(text.AsSpan(0, i));
            var right = LeadingLetters(text.AsSpan(i + 1));
            if (left.Length < MIN_WITNESS_WORD_LETTERS || right.Length < MIN_WITNESS_WORD_LETTERS) continue;
            witnesses.Add((left.ToString().ToLowerInvariant(), right.ToString().ToLowerInvariant()));
        }
        return witnesses;
    }

    private static ReadOnlySpan<char> TrailingLetters(ReadOnlySpan<char> text)
    {
        int start = text.Length;
        while (start > 0 && char.IsLetter(text[start - 1])) start--;
        return text[start..];
    }

    private static ReadOnlySpan<char> LeadingLetters(ReadOnlySpan<char> text)
    {
        int end = 0;
        while (end < text.Length && char.IsLetter(text[end])) end++;
        return text[..end];
    }

    private static bool StartsLowercaseWord(ReadOnlySpan<char> letters) =>
        letters.Length > 0 && char.IsLower(letters[0]) && !CompletesSuspendedHyphen(letters);

    private static bool IsAllCapsWord(ReadOnlySpan<char> letters)
    {
        if (letters.Length < MIN_WRAPPED_STEM_LETTERS || CompletesSuspendedHyphen(letters)) return false;
        foreach (char c in letters) if (!char.IsUpper(c)) return false;
        return true;
    }

    /// <summary>"pre- and post-war": the next word is not the hyphen's other half.</summary>
    private static bool CompletesSuspendedHyphen(ReadOnlySpan<char> letters) =>
        letters.Equals("and", StringComparison.OrdinalIgnoreCase)
        || letters.Equals("or", StringComparison.OrdinalIgnoreCase)
        || letters.Equals("nor", StringComparison.OrdinalIgnoreCase);

    /// <summary>Ideographs, kana and Hangul syllables; the scripts outside the BMP are not letters
    /// to <see cref="char.IsLetter(char)"/> and end in the no-letters case.</summary>
    private static bool IsCjk(char c) =>
        c is >= '\u4E00' and <= '\u9FFF' or >= '\u3040' and <= '\u30FF' or >= '\uAC00' and <= '\uD7AF'
          or >= '\u3400' and <= '\u4DBF' or >= '\uF900' and <= '\uFAFF';
}
