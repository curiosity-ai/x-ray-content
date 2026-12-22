using System;
using System.Text;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// Whether two neighbouring runs want a space between them. Ports
/// <c>crates/xberg/src/pdf/structure/lines.rs</c>.
/// </summary>
internal static class PdfSegmentSpacing
{
    public const float SEGMENT_GAP_SPACE_RATIO = 0.15f;
    private const float TOUCHING_SPAN_GAP_EM_RATIO = 0.025f;
    private const float TOUCHING_PUNCTUATION_OVERLAP_EM_RATIO = 0.1f;
    private const float TOUCHING_SPAN_BASELINE_TOLERANCE = 0.05f;
    private const float TOUCHING_SPAN_FONT_SIZE_TOLERANCE_RATIO = 0.01f;
    private const float LINE_BREAK_BASELINE_TOLERANCE = 0.5f;
    private const float TRAILING_MARKER_MAX_RAISE_EM_RATIO = 0.5f;

    /// <summary>
    /// Whether a real line break separates the two runs. A paragraph's lines are not all visual
    /// ones: a style or font change can end one mid-line.
    /// </summary>
    public static bool CrossesVisualLineBreak(SegmentData trailing, SegmentData leading)
    {
        if (!trailing.HasSameRotation(leading)) return false;
        float trailingBaseline = trailing.UprightBaseline();
        float leadingBaseline = leading.UprightBaseline();
        return float.IsFinite(trailingBaseline) && float.IsFinite(leadingBaseline)
            && Math.Abs(trailingBaseline - leadingBaseline) > LINE_BREAK_BASELINE_TOLERANCE;
    }

    /// <summary>Two pieces of one word: letters or digits on both sides and no gap between.</summary>
    public static bool SegmentsAreTouching(SegmentData prev, string prevWord, SegmentData next, string nextWord)
    {
        if (prevWord.Length == 0 || nextWord.Length == 0) return false;
        if (!char.IsLetterOrDigit(prevWord[^1]) || !char.IsLetterOrDigit(nextWord[0])) return false;
        return SameLineGapInEm(prev, next) is { } gap && Math.Abs(gap) < TOUCHING_SPAN_GAP_EM_RATIO;
    }

    /// <summary>Punctuation drawn against its word in another run (<c>punctuation_boundary_touches</c>).</summary>
    private static bool PunctuationBoundaryTouches(SegmentData prev, string prevWord, SegmentData next, string nextWord)
    {
        if (prevWord.Length == 0 || nextWord.Length == 0) return false;
        char last = prevWord[^1], first = nextWord[0];
        static bool IsPunctuation(char c) => !char.IsLetterOrDigit(c) && !char.IsWhiteSpace(c) && !char.IsSurrogate(c);

        // An emphasis delimiter between punctuation and a letter is not flanking under CommonMark
        // (`x*(a)*`, `**Note.**Text`) and prints as literal asterisks, so a style change keeps its
        // space in exactly those shapes.
        bool closesAfterPrev = (prev.IsBold && !next.IsBold) || (prev.IsItalic && !next.IsItalic);
        bool opensBeforeNext = (next.IsBold && !prev.IsBold) || (next.IsItalic && !prev.IsItalic);
        if ((closesAfterPrev && IsPunctuation(last) && char.IsLetterOrDigit(first))
            || (opensBeforeNext && char.IsLetterOrDigit(last) && IsPunctuation(first)))
            return false;

        return (IsPunctuation(last) || IsPunctuation(first)) && TouchesWithinOverlap(SameLineGapInEm(prev, next));
    }

    private static bool TouchesWithinOverlap(float? gap) =>
        gap is { } value && value > -TOUCHING_PUNCTUATION_OVERLAP_EM_RATIO && value < TOUCHING_SPAN_GAP_EM_RATIO;

    /// <summary>
    /// Closing punctuation after a word that is drawn smaller or a little raised, as in the comma
    /// between two reference marks (<c>trailing_marker_touches</c>).
    /// </summary>
    public static bool TrailingMarkerTouches(SegmentData prev, string prevWord, SegmentData next, string nextWord)
    {
        if (prevWord.Length == 0 || nextWord.Length == 0) return false;
        if (!char.IsLetterOrDigit(prevWord[^1]) || nextWord[0] is not (',' or ';' or ':' or ')' or ']' or '(')) return false;
        foreach (char c in nextWord) if (char.IsAsciiDigit(c)) return false;
        if (HasBoundarySpace(prev, next) || !prev.HasSameRotation(next)) return false;

        float fontSize = Math.Max(prev.FontSize, 1.0f);
        if (next.FontSize > fontSize * (1.0f + TOUCHING_SPAN_FONT_SIZE_TOLERANCE_RATIO)) return false;
        float raise = next.UprightBaseline() - prev.UprightBaseline();
        if (!(raise >= -TOUCHING_SPAN_BASELINE_TOLERANCE && raise <= fontSize * TRAILING_MARKER_MAX_RAISE_EM_RATIO))
            return false;

        return TouchesWithinOverlap((next.UprightAdvanceExtent().Start - prev.UprightAdvanceExtent().End) / fontSize);
    }

    /// <summary>An opening bracket drawn as its own run against the word it opens (<c>leading_opener_touches</c>).</summary>
    public static bool LeadingOpenerTouches(SegmentData prev, string prevWord, SegmentData next, string nextWord)
    {
        if (prevWord.Length == 0 || nextWord.Length == 0 || !char.IsLetterOrDigit(nextWord[0])) return false;
        foreach (char c in prevWord) if (c is not ('(' or '[')) return false;
        return TouchesWithinOverlap(SameLineGapInEm(prev, next));
    }

    /// <summary>
    /// The gap between two runs of one line and one size, in ems; <c>null</c> when they are not
    /// that, or when either draws a space at the boundary. A drawn space's advance is already
    /// inside the run, so the measured gap collapses to about zero and would read as touching.
    /// </summary>
    private static float? SameLineGapInEm(SegmentData prev, SegmentData next)
    {
        if (HasBoundarySpace(prev, next) || !prev.HasSameRotation(next)) return null;
        if (Math.Abs(prev.UprightBaseline() - next.UprightBaseline()) > TOUCHING_SPAN_BASELINE_TOLERANCE) return null;
        float maxFontSize = Math.Max(Math.Max(prev.FontSize, next.FontSize), 1.0f);
        if (Math.Abs(prev.FontSize - next.FontSize) > maxFontSize * TOUCHING_SPAN_FONT_SIZE_TOLERANCE_RATIO) return null;
        return (next.UprightAdvanceExtent().Start - prev.UprightAdvanceExtent().End) / maxFontSize;
    }

    public static bool SameLineSegmentsAreAdjacent(SegmentData prev, SegmentData next) =>
        SameLineGapInEm(prev, next) is { } gap && Math.Abs(gap) <= SEGMENT_GAP_SPACE_RATIO;

    public static bool HasBoundarySpace(SegmentData prev, SegmentData next) =>
        (prev.Text.Length > 0 && char.IsWhiteSpace(prev.Text[^1]))
        || (next.Text.Length > 0 && char.IsWhiteSpace(next.Text[0]));

    public static bool IsCjk(Rune rune) => rune.Value is
        (>= 0x4E00 and <= 0x9FFF) or (>= 0x3040 and <= 0x309F) or (>= 0x30A0 and <= 0x30FF)
        or (>= 0xAC00 and <= 0xD7AF) or (>= 0x3400 and <= 0x4DBF) or (>= 0xF900 and <= 0xFAFF)
        or (>= 0x20000 and <= 0x2A6DF) or (>= 0x2A700 and <= 0x2B73F) or (>= 0x2B740 and <= 0x2B81F)
        or (>= 0x2B820 and <= 0x2CEAF) or (>= 0x2CEB0 and <= 0x2EBEF) or (>= 0x30000 and <= 0x3134F)
        or (>= 0x31350 and <= 0x323AF) or (>= 0x2F800 and <= 0x2FA1F);

    public static bool EndsWithCjk(string text) =>
        Rune.DecodeLastFromUtf16(text, out var rune, out _) == System.Buffers.OperationStatus.Done && IsCjk(rune);

    /// <summary>
    /// A character of a script written without spaces between words. Hangul is CJK and separates
    /// its words with spaces, so it is not one.
    /// </summary>
    private static bool IsUnspacedScript(Rune rune) => IsCjk(rune) && rune.Value is not (>= 0xAC00 and <= 0xD7AF);

    public static bool NeedsSpaceBetween(string prev, string next) =>
        !(Rune.DecodeLastFromUtf16(prev, out var last, out _) == System.Buffers.OperationStatus.Done
            && IsUnspacedScript(last)
            && Rune.DecodeFromUtf16(next, out var first, out _) == System.Buffers.OperationStatus.Done
            && IsUnspacedScript(first));

    /// <summary>
    /// Whether a paragraph's line wraps between the two words with no space there: Thai, Lao, Burmese and Khmer, and
    /// Chinese and Japanese beside their punctuation. Not upstream's, which writes a space at each of these wraps. It holds for a wrap only:
    /// the first four put a space between phrases, and within a line that one is drawn. It is no part of
    /// <see cref="SegmentsNeedSpace"/>, which also decides whether two paragraphs are one.
    /// </summary>
    public static bool WrapsWithoutSpace(SegmentData prevRun, string prev, SegmentData nextRun, string next)
    {
        if (!CrossesVisualLineBreak(prevRun, nextRun) || HasBoundarySpace(prevRun, nextRun)) return false;
        Rune.DecodeLastFromUtf16(prev, out var last, out _);
        Rune.DecodeFromUtf16(next, out var first, out _);
        return (IsSoutheastAsian(last) && IsSoutheastAsian(first))
            || (PdfTableCore.IsUnspacedScriptChar(last) && PdfTableCore.IsUnspacedScriptChar(first));
    }

    /// <summary>Thai, Lao, Burmese or Khmer: written with spaces between phrases and none between words.</summary>
    public static bool IsSoutheastAsian(Rune rune) => rune.Value is (>= 0x0E00 and <= 0x0EFF) or (>= 0x1000 and <= 0x109F)
        or (>= 0x1780 and <= 0x17FF) or (>= 0xA9E0 and <= 0xA9FF) or (>= 0xAA60 and <= 0xAA7F);

    /// <param name="sameLine">Whether the caller already knows the two runs share a line; <c>null</c> measures it.</param>
    public static bool SegmentsNeedSpace(
        SegmentData prev, string prevWord, SegmentData next, string nextWord, bool? sameLine = null)
    {
        if (!NeedsSpaceBetween(prevWord, nextWord)) return false;
        if (SegmentsAreTouching(prev, prevWord, next, nextWord)
            || PunctuationBoundaryTouches(prev, prevWord, next, nextWord))
            return false;
        if (HasBoundarySpace(prev, next)) return true;

        // Runs in different frames are never adjacent glyphs, whatever their page coordinates say.
        if (!prev.HasSameRotation(next)) return true;
        if (prev.IsBold != next.IsBold || prev.IsItalic != next.IsItalic || prev.IsMonospace != next.IsMonospace)
            return true;

        if (sameLine is null)
        {
            float effHeight = Math.Max(Math.Max(next.Height, prev.Height), next.FontSize * 0.5f);
            sameLine = Math.Abs(prev.UprightBaseline() - next.UprightBaseline()) < effHeight * 0.5f;
        }
        if (sameLine == false) return true;

        var (prevStart, prevEnd) = prev.UprightAdvanceExtent();
        float nextStart = next.UprightAdvanceExtent().Start;
        float advanceGap = nextStart - prevEnd;

        // A run that jumps far backwards is a reordered cell, not a kerned continuation: keep a
        // word boundary so two identifiers cannot fuse. Leftward advance is normal in RTL text.
        float fontSize = Math.Max(Math.Max(prev.FontSize, next.FontSize), 1.0f);
        if (nextStart <= prevStart + 0.5f && advanceGap < -fontSize && !HasRtl(prevWord) && !HasRtl(nextWord))
            return true;

        return advanceGap > next.FontSize * SEGMENT_GAP_SPACE_RATIO;
    }

    private static bool HasRtl(string word)
    {
        foreach (char c in word)
            if (PdfOxide.Text.ScriptSignals.IsRtlText(c)) return true;
        return false;
    }
}
