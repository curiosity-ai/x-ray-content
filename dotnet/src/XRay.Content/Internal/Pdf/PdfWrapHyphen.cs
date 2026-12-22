using System;
using System.Collections.Generic;

namespace XRay.Content.Internal.Pdf;

/// <summary>What a hyphen at the end of a visual line is.</summary>
internal enum WrapHyphen
{
    /// <summary>Not a hyphen that joins the two lines.</summary>
    NotApplicable,

    /// <summary>A discretionary hyphen: the halves are one word and the hyphen goes.</summary>
    Weld,

    /// <summary>A hyphen the author wrote: the halves join and the hyphen stays.</summary>
    KeepHyphen,
}

/// <summary>
/// The one rule that decides what a hyphen at a line break is. Ports <c>classify_wrap</c> and
/// its helpers from <c>crates/xberg/src/pdf/structure/pipeline.rs</c>, shared there by the
/// paragraph repair and the assembly joins.
/// </summary>
internal static class PdfWrapHyphen
{
    private const int MIN_WRAPPED_STEM_LETTERS = 2;

    /// <summary>
    /// Compounds whose hyphen is lexical and must survive a line break. Matching whole pairs is
    /// deliberately narrower than any prefix or suffix rule, so <c>soft-</c> + <c>ware</c> is
    /// still rejoined.
    /// </summary>
    private static readonly (string Left, string Right)[] PRESERVED_LEXICAL_COMPOUNDS =
    {
        ("cost", "effective"), ("evidence", "based"), ("high", "level"), ("long", "term"),
        ("low", "level"), ("real", "time"), ("short", "term"), ("state", "of-the-art"),
        ("user", "defined"), ("well", "known"),
    };

    /// <summary>A hyphen that can sit inside a word (<c>is_word_hyphen</c>).</summary>
    public static bool IsWordHyphen(char c) => c is '-' or '\u2010' or '\u2011';

    /// <summary>A hyphen that can end a wrapped line (<c>is_wrap_hyphen</c>).</summary>
    public static bool IsWrapHyphen(char c) => IsWordHyphen(c) || c == '\u00AD';

    public static WrapHyphen Classify(string left, string right, PdfTextRepairWitnesses witnesses)
    {
        if (left.Length == 0 || !IsWrapHyphen(left[^1])) return WrapHyphen.NotApplicable;
        char hyphen = left[^1];
        string stem = left[..^1];
        int wordStart = stem.Length;
        while (wordStart > 0 && !char.IsWhiteSpace(stem[wordStart - 1])) wordStart--;
        string stemWord = stem[wordStart..];
        right = right.TrimStart();
        string rightLetters = LeadingLetters(right);

        // A word hyphen joining a compound keeps its hyphen; a soft hyphen never does, and a
        // token the hyphen also opens (a form's `-0-`) is a dash pair, not a compound.
        var compound = IsWordHyphen(hyphen) && !(stemWord.Length > 0 && IsWrapHyphen(stemWord[0]))
            ? WrapHyphen.KeepHyphen
            : WrapHyphen.NotApplicable;

        string stemLetters = TrailingLetters(stem);
        if (stemLetters.Length == 0)
        {
            bool numericOrBracketed = stem.Length > 0 && (char.IsAsciiDigit(stem[^1]) || stem[^1] is ')' or ']');
            return numericOrBracketed && StartsLowercaseWord(rightLetters) ? compound : WrapHyphen.NotApplicable;
        }

        if (PdfSegmentSpacing.EndsWithCjk(stemLetters)) return WrapHyphen.NotApplicable;
        if (IsAllCapsWord(stemLetters) && IsAllCapsWord(rightLetters)) return compound;
        if (!StartsLowercaseWord(rightLetters)) return WrapHyphen.NotApplicable;
        if (stemLetters.Length < MIN_WRAPPED_STEM_LETTERS) return compound;

        return !char.IsLower(stemLetters[^1])
            || ShouldPreserveLexicalHyphen(stemWord, FirstWord(right), witnesses)
            ? WrapHyphen.KeepHyphen
            : WrapHyphen.Weld;
    }

    /// <summary>
    /// Whether the document or the short static list says the two halves are a compound. A hyphen
    /// the document itself writes mid-run elsewhere is its own evidence that this one is authored.
    /// </summary>
    private static bool ShouldPreserveLexicalHyphen(string trailing, string leading, PdfTextRepairWitnesses witnesses)
    {
        static string Trim(string s)
        {
            int start = 0, end = s.Length;
            while (start < end && !char.IsLetterOrDigit(s[start]) && s[start] != '-') start++;
            while (end > start && !char.IsLetterOrDigit(s[end - 1]) && s[end - 1] != '-') end--;
            return s[start..end];
        }

        string left = Trim(trailing), right = Trim(leading);
        foreach (var (expectedLeft, expectedRight) in PRESERVED_LEXICAL_COMPOUNDS)
            if (string.Equals(left, expectedLeft, StringComparison.OrdinalIgnoreCase)
                && string.Equals(right, expectedRight, StringComparison.OrdinalIgnoreCase))
                return true;

        return witnesses.Hyphens.Contains((left.ToLowerInvariant(), right.ToLowerInvariant()));
    }

    /// <summary>
    /// Move the second half of a word split across a line break onto the first half
    /// (<c>dehyphenate_paragraphs</c>, <c>dehyphenate_line_breaks</c>).
    /// </summary>
    /// <remarks>
    /// The assembly layer applies the same rule when it joins two lines' text, but too late for
    /// anything that reads the segments: the continuation and list tests and every classifier.
    /// </remarks>
    public static void Dehyphenate(List<PdfParagraph> paragraphs, PdfTextRepairWitnesses witnesses, float fullLineFraction)
    {
        foreach (var para in paragraphs)
        {
            if (para.IsCodeBlock || para.Lines.Count < 2) continue;

            float maxRightEdge = 0f;
            foreach (var line in para.Lines)
                foreach (var s in line.Segments)
                    maxRightEdge = Math.Max(maxRightEdge, s.X + s.Width);
            // Without usable geometry every boundary is a candidate, gated on the hyphen alone.
            float threshold = maxRightEdge > 0f ? maxRightEdge * fullLineFraction : float.NegativeInfinity;

            for (int i = 0; i + 1 < para.Lines.Count; i++)
                JoinLines(para.Lines[i].Segments, para.Lines[i + 1].Segments, threshold, witnesses);
        }
    }

    private static void JoinLines(
        List<SegmentData> trailingSegments,
        List<SegmentData> leadingSegments,
        float threshold,
        PdfTextRepairWitnesses witnesses)
    {
        if (trailingSegments.Count == 0 || leadingSegments.Count == 0) return;
        var trailing = trailingSegments[^1];
        var leading = leadingSegments[0];
        if (trailing.X + trailing.Width < threshold) return;
        // A paragraph line boundary is not always a visual one: style and font-resource splitting
        // introduce them mid-line, where a suspended hyphen joins nothing.
        if (!PdfSegmentSpacing.CrossesVisualLineBreak(trailing, leading)) return;

        // A hyphen drawn as its own run leaves the word stem in the segment before it.
        bool hyphenRun = trailing.Text.Length == 1 && trailingSegments.Count >= 2;
        var stem = hyphenRun ? trailingSegments[^2] : trailing;
        string left = hyphenRun ? stem.Text + trailing.Text : trailing.Text;

        var kind = Classify(left, leading.Text, witnesses);
        if (kind == WrapHyphen.NotApplicable) return;

        string continuation = leading.Text.TrimStart();
        string leadingWord = FirstWord(continuation);
        if (hyphenRun) trailingSegments.RemoveAt(trailingSegments.Count - 1);
        stem.Text = left[..^1] + (kind == WrapHyphen.KeepHyphen ? "-" : "") + leadingWord;
        leading.Text = continuation[leadingWord.Length..].TrimStart();
    }

    private static bool StartsLowercaseWord(string letters) =>
        letters.Length > 0 && char.IsLower(letters[0]) && !CompletesSuspendedHyphen(letters);

    private static bool IsAllCapsWord(string letters)
    {
        if (letters.Length < MIN_WRAPPED_STEM_LETTERS || CompletesSuspendedHyphen(letters)) return false;
        foreach (char c in letters) if (!char.IsUpper(c)) return false;
        return true;
    }

    /// <summary>`pre- and post-war`: the hyphen is suspended, the next word is not its other half.</summary>
    private static bool CompletesSuspendedHyphen(string letters) =>
        letters.Equals("and", StringComparison.OrdinalIgnoreCase)
        || letters.Equals("or", StringComparison.OrdinalIgnoreCase)
        || letters.Equals("nor", StringComparison.OrdinalIgnoreCase);

    public static string TrailingLetters(string text)
    {
        int start = text.Length;
        while (start > 0 && char.IsLetter(text[start - 1])) start--;
        return text[start..];
    }

    public static string LeadingLetters(string text)
    {
        int end = 0;
        while (end < text.Length && char.IsLetter(text[end])) end++;
        return text[..end];
    }

    private static string FirstWord(string text)
    {
        int end = 0;
        while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
        return text[..end];
    }
}
