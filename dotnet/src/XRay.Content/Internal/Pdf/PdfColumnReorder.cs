namespace XRay.Content.Internal.Pdf;

/// <summary>
/// Two-column page repair, applied to merged spans after the XY-cut ordering and before text
/// assembly — the same position Rust's <c>pdf/oxide/text.rs :: extract_page_text_column_aware</c>
/// applies it.
/// <para>
/// A dense two-column body is not always split by the XY-cut itself, and the assembler then
/// falls through to full-page-width Y order, welding left- and right-column lines at the same
/// height into one interleaved element mid-sentence. No downstream pass can repair that: the
/// interleaving is already baked into the element text (Rust GH#1397).
/// </para>
/// </summary>
internal static partial class PdfColumnReorder
{
    // ── sparse (Rust GH#1345): the guarded four-span, two-column sentence ────────────
    private const double MinSparseGutterFraction = 0.05;
    private const double MinSparseGutterPts = 15.0;
    private const double MinSparseContentWidthPts = 144.0;
    private const int MinSparseWords = 2;
    private const int MinSparseWordsPerSide = 6;
    private const int MinSparseAlphaChars = 8;
    private const double MinSparseAlphaRatio = 0.55;
    private const double MinSparseVerticalOverlap = 0.5;

    /// <summary>The XY-cut does not split regions with fewer spans than this, which is why the
    /// sparse case needs its own guarded path.</summary>
    private const int XyCutMinSpansForSplit = 5;

    /// <summary>
    /// Apply both repairs in Rust's order. Returns <c>true</c> when either reordered
    /// <paramref name="spans"/> in place.
    /// </summary>
    public static bool Apply(List<TextSpan> spans, double pageWidth)
    {
        if (pageWidth <= 0 || spans.Count < 2) return false;
        bool sparse = ReorderSparseTwoColumnPage(spans, pageWidth);
        bool dense = ReorderDenseTwoColumnPage(spans, pageWidth);
        return sparse || dense;
    }

    // ── sparse ──────────────────────────────────────────────────────────────────────

    public static bool ReorderSparseTwoColumnPage(List<TextSpan> spans, double pageWidth)
    {
        double? splitX = SparseColumnSplit(spans, pageWidth);
        if (splitX is not { } split) return false;

        var reordered = spans
            .Select((s, i) => (s, i))
            .OrderBy(t => t.s.X >= split ? 1 : 0)
            .ThenByDescending(t => t.s.Y)
            .ThenBy(t => t.s.X)
            .Select(t => t.s)
            .ToList();
        for (int i = 0; i < spans.Count; i++) spans[i] = reordered[i];
        return true;
    }

    private static bool IsSparseColumnProse(TextSpan s)
    {
        int alpha = s.Text.Count(char.IsLetter);
        int nonWs = s.Text.Count(c => !char.IsWhiteSpace(c));
        int words = s.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        bool geometryIsValid = double.IsFinite(s.X) && double.IsFinite(s.Y)
            && double.IsFinite(s.Width) && double.IsFinite(s.Height) && s.Width > 0;

        return geometryIsValid
            && !s.IsMonospace
            && !PdfPageText.HasRtlOrBidiContent(s.Text)
            && !s.Text.Contains(':')
            && words >= MinSparseWords
            && alpha >= MinSparseAlphaChars
            && (double)alpha / Math.Max(nonWs, 1) >= MinSparseAlphaRatio;
    }

    private static bool SparseColumnsOverlap(List<TextSpan> left, List<TextSpan> right)
    {
        (double low, double high) Extent(List<TextSpan> side) =>
            (side.Min(s => s.Y), side.Max(s => s.Y));

        var (leftLow, leftHigh) = Extent(left);
        var (rightLow, rightHigh) = Extent(right);
        double overlap = Math.Max(Math.Min(leftHigh, rightHigh) - Math.Max(leftLow, rightLow), 0.0);
        double shorter = Math.Min(leftHigh - leftLow, rightHigh - rightLow);
        return shorter > 0.0 && overlap / shorter >= MinSparseVerticalOverlap;
    }

    /// <summary>One sentence running across both columns: the first left span opens with a
    /// capital, the three continuations open lowercase, and exactly one span — the last on the
    /// right — carries the terminal punctuation.</summary>
    private static bool SparseColumnsContinueOneSentence(List<TextSpan> left, List<TextSpan> right)
    {
        var leftByY = left.OrderByDescending(s => s.Y).ToList();
        var rightByY = right.OrderByDescending(s => s.Y).ToList();

        static char? FirstLetter(TextSpan s)
        {
            foreach (char c in s.Text) if (char.IsLetter(c)) return c;
            return null;
        }
        static bool StartsLower(TextSpan s) => FirstLetter(s) is { } c && char.IsLower(c);
        static bool StartsUpper(TextSpan s) => FirstLetter(s) is { } c && char.IsUpper(c);
        static bool HasTerminal(TextSpan s)
        {
            string t = s.Text.TrimEnd();
            return t.EndsWith('.') || t.EndsWith('!') || t.EndsWith('?');
        }

        var continuations = new[] { leftByY[1], rightByY[0], rightByY[1] };
        var all = leftByY.Concat(rightByY);

        return StartsUpper(leftByY[0])
            && continuations.All(StartsLower)
            && all.Count(HasTerminal) == 1
            && HasTerminal(rightByY[1]);
    }

    private static bool IsSparseColumnSplit(List<TextSpan> spans, double splitX, double minGutter)
    {
        var left = spans.Where(s => s.X < splitX).ToList();
        var right = spans.Where(s => s.X >= splitX).ToList();
        if (left.Count != 2 || right.Count != 2) return false;

        static int WordCount(List<TextSpan> side) =>
            side.Sum(s => s.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length);
        if (WordCount(left) < MinSparseWordsPerSide || WordCount(right) < MinSparseWordsPerSide) return false;

        double leftRight = left.Max(s => s.X + s.Width);
        return splitX - leftRight >= minGutter
            && SparseColumnsOverlap(left, right)
            && SparseColumnsContinueOneSentence(left, right);
    }

    private static double? SparseColumnSplit(List<TextSpan> spans, double pageWidth)
    {
        bool hasSparseProseShape = spans.Count == XyCutMinSpansForSplit - 1 && spans.All(IsSparseColumnProse);
        if (!hasSparseProseShape) return null;

        double contentLeft = spans.Min(s => s.X);
        double contentRight = spans.Max(s => s.X + s.Width);
        if (contentRight - contentLeft < MinSparseContentWidthPts) return null;

        double minGutter = Math.Max(pageWidth * MinSparseGutterFraction, MinSparseGutterPts);
        var starts = spans.Select(s => s.X).Distinct().OrderBy(x => x).ToList();
        foreach (double splitX in starts)
            if (IsSparseColumnSplit(spans, splitX, minGutter)) return splitX;
        return null;
    }
}
