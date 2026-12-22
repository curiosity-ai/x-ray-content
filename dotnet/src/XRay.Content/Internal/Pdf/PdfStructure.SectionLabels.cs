namespace XRay.Content.Internal.Pdf;

/// <summary>
/// Headings judged by the paragraph beside them: a change log with its version numbers
/// (<c>xberg/src/pdf/structure/classify.rs</c>, <c>split_combined_changelog_version_headings</c>,
/// <c>promote_changelog_version_headings</c>), and a section label that is a table cell
/// (<c>pipeline.rs</c>, <c>demote_section_label_cells</c>). Upstream's
/// <c>classify_isolated_folio_header</c> runs only on a page the layout models measured, which this
/// structure pass never sees.
/// </summary>
public static partial class PdfStructure
{
    // ── change logs ─────────────────────────────────────────────────────────────

    private const string CHANGELOG_TITLE = "Recent Change Log";
    private const float CHANGELOG_VERSION_MAX_LEFT_OFFSET_RATIO = 0.75f;
    private const float CHANGELOG_VERSION_MAX_VERTICAL_GAP_RATIO = 2.0f;
    private const float CHANGELOG_VERSION_MAX_VERTICAL_OVERLAP_RATIO = 0.25f;
    private const float CHANGELOG_COMBINED_MIN_HEIGHT_RATIO = 1.5f;
    private const float CHANGELOG_COMBINED_MIN_BASELINE_GAP_RATIO = 0.5f;

    /// <summary>
    /// Where the change log title stands on a page, alone or run together with its version; empty on
    /// nearly every document, which then skips the rules below.
    /// </summary>
    private static bool HasChangelogTitle(List<List<PdfParagraph>> allPages)
    {
        foreach (var page in allPages)
            foreach (var paragraph in page)
                if (paragraph.WordCount <= 4 && ParagraphTextRaw(paragraph).AsSpan().TrimStart().StartsWith(CHANGELOG_TITLE, StringComparison.Ordinal))
                    return true;
        return false;
    }

    /// <summary>Cuts a bold <c>Recent Change Log v0.9.1</c> set on two lines into a heading and its version.</summary>
    internal static void SplitCombinedChangelogHeadings(List<PdfParagraph> page)
    {
        for (int i = 0; i < page.Count; i++)
        {
            var title = page[i];
            if (!title.IsBold || title.IsListItem || title.IsCodeBlock || title.IsFormula || title.IsPageFurniture
                || CombinedChangelogVersion(title) is not { } version
                || (title.BlockBbox ?? SegmentBounds(title)) is not { } box) continue;
            float middle = box.B + (box.T - box.B) / 2f;
            page.Insert(++i, new PdfParagraph
            {
                Text = version, DominantFontSize = title.DominantFontSize, HeadingLevel = 3, IsBold = true,
                IsFootnote = title.IsFootnote, BlockBbox = (box.L, box.B, box.R, middle), WordCount = 1,
            });
            title.Text = CHANGELOG_TITLE;
            title.Lines = new List<PdfLine>();
            title.HeadingLevel = 2;
            title.BlockBbox = (box.L, middle, box.R, box.T);
            title.WordCount = 3;
        }
    }

    private static string? CombinedChangelogVersion(PdfParagraph paragraph)
    {
        string text = ParagraphTextRaw(paragraph).Trim();
        if (text.Length <= CHANGELOG_TITLE.Length || !text.StartsWith(CHANGELOG_TITLE, StringComparison.Ordinal)) return null;
        char separator = text[CHANGELOG_TITLE.Length];
        if (separator != '\n' && (separator != ' ' || !StandsOnTwoLines(paragraph))) return null;
        string version = text[(CHANGELOG_TITLE.Length + 1)..].Trim();
        return IsSemanticVersion(version) ? version : null;
    }

    private static bool StandsOnTwoLines(PdfParagraph paragraph)
    {
        float size = paragraph.DominantFontSize, low = float.MaxValue, high = float.MinValue;
        foreach (var line in paragraph.Lines) (low, high) = (Math.Min(low, line.BaselineY), Math.Max(high, line.BaselineY));
        return high - low >= size * CHANGELOG_COMBINED_MIN_BASELINE_GAP_RATIO
            || (paragraph.BlockBbox is { } box && box.T - box.B >= size * CHANGELOG_COMBINED_MIN_HEIGHT_RATIO);
    }

    private static (float L, float B, float R, float T)? SegmentBounds(PdfParagraph paragraph)
    {
        (float L, float B, float R, float T)? bounds = null;
        foreach (var line in paragraph.Lines)
            foreach (var s in line.Segments)
                bounds = bounds is not { } b
                    ? (s.X, s.Y, s.X + s.Width, s.Y + s.Height)
                    : (Math.Min(b.L, s.X), Math.Min(b.B, s.Y), Math.Max(b.R, s.X + s.Width), Math.Max(b.T, s.Y + s.Height));
        return bounds;
    }

    private static void PromoteChangelogVersionHeadings(List<PdfParagraph> page)
    {
        for (int i = 0; i + 1 < page.Count; i++)
            if (IsChangelogVersionPair(page[i], page[i + 1])) (page[i].HeadingLevel, page[i + 1].HeadingLevel) = (2, 3);
    }

    internal static bool IsChangelogVersionPair(PdfParagraph title, PdfParagraph version)
    {
        if (title.HeadingLevel is null || !version.IsBold
            || version.IsListItem || version.IsCodeBlock || version.IsFormula || version.IsPageFurniture
            || title.BlockBbox is not { } above || version.BlockBbox is not { } below) return false;
        float size = Math.Max(title.DominantFontSize, version.DominantFontSize), gap = above.B - below.T;
        return Math.Abs(above.L - below.L) <= size * CHANGELOG_VERSION_MAX_LEFT_OFFSET_RATIO
            && gap >= -size * CHANGELOG_VERSION_MAX_VERTICAL_OVERLAP_RATIO
            && gap <= size * CHANGELOG_VERSION_MAX_VERTICAL_GAP_RATIO
            && ParagraphTextRaw(title).Trim() == CHANGELOG_TITLE
            && IsSemanticVersion(ParagraphTextRaw(version).Trim());
    }

    private static bool IsChangelogHierarchyMember(List<PdfParagraph> page, int index) =>
        (index + 1 < page.Count && IsChangelogVersionPair(page[index], page[index + 1]))
        || (index > 0 && IsChangelogVersionPair(page[index - 1], page[index]));

    /// <summary><c>1.2</c>, <c>v1.2.3</c>: two or three numbers.</summary>
    private static bool IsSemanticVersion(string text)
    {
        int numbers = 0;
        for (int at = text.StartsWith('v') ? 1 : 0; ; at++)
        {
            int start = at;
            while (at < text.Length && char.IsAsciiDigit(text[at])) at++;
            if (at == start || ++numbers > 3) return false;
            if (at == text.Length) return numbers >= 2;
            if (text[at] != '.') return false;
        }
    }

    // ── section labels in a table without rules ─────────────────────────────────

    private const int SECTION_LABEL_CELL_NEIGHBOURS = 2;
    private const float SECTION_LABEL_COLUMN_TOLERANCE = 1.0f;
    /// <summary>How often the lines of a page may be read for its labels, on average, before the rest keep their level.</summary>
    private const int SECTION_LABEL_MAX_READS = 64;

    private readonly record struct CellRuleLine(float Baseline, float Left, int Paragraph, bool IsRow, bool Opens);

    /// <summary>
    /// Takes the heading level back from a section label (<c>§ 12</c> between <c>A</c> and <c>Filed</c>)
    /// that is one cell of a row: two other paragraphs have a line on its baseline, one of these stands
    /// as a row and not in a column of text, and the next row above or below in the label's column has a
    /// line that starts where one of theirs does.
    /// </summary>
    internal static void DemoteSectionLabelCells(List<PdfParagraph> paragraphs)
    {
        List<int>? labels = null;
        for (int i = 0; i < paragraphs.Count; i++)
            if (paragraphs[i] is { HeadingLevel: not null, Lines.Count: > 0 } heading
                && float.IsFinite(heading.Lines[0].BaselineY) && float.IsFinite(LineSpan(heading.Lines[0]).Start)
                && IsLetterlessSectionLabel(ParagraphTextRaw(heading).Trim()))
                (labels ??= new List<int>()).Add(i);
        if (labels is null) return;

        var sorted = new List<CellRuleLine>();
        for (int p = 0; p < paragraphs.Count; p++)
        {
            var own = paragraphs[p].Lines;
            for (int l = 0; l < own.Count; l++)
                if (float.IsFinite(own[l].BaselineY) && LineSpan(own[l]).Start is var left && float.IsFinite(left))
                    sorted.Add(new CellRuleLine(own[l].BaselineY, left, p, IsRowLine(own, l), l == 0));
        }
        sorted.Sort((a, b) => a.Baseline.CompareTo(b.Baseline));
        var lines = sorted.ToArray();

        long reads = (long)lines.Length * SECTION_LABEL_MAX_READS;
        foreach (int label in labels)
        {
            if (reads <= 0) return;
            Cancel.ThrowIfRequested();
            if (IsCellOfARow(lines, label, paragraphs[label].Lines[0], ref reads)) paragraphs[label].HeadingLevel = null;
        }
    }

    private static bool IsCellOfARow(CellRuleLine[] lines, int label, PdfLine first, ref long reads)
    {
        float baseline = first.BaselineY, left = LineSpan(first).Start;
        var (start, end) = BaselineWindow(lines, baseline);
        reads -= end - start;
        bool besideRow = false;
        for (int i = start; i < end && !besideRow; i++) besideRow = lines[i].IsRow && lines[i].Paragraph != label;
        if (!besideRow) return false;

        // The nearest rows below and above that a paragraph in the label's column opens.
        int below = start - 1, above = end;
        while (below >= 0 && !OpensInColumn(lines[below])) below--;
        while (above < lines.Length && !OpensInColumn(lines[above])) above++;
        reads -= start - below + above - end;
        var edges = new List<float>();
        if (below >= 0) AddEdges(lines[below].Baseline, ref reads);
        if (above < lines.Length) AddEdges(lines[above].Baseline, ref reads);
        if (edges.Count == 0) return false;
        edges.Sort();

        int one = -1;
        bool two = false, aligned = false;
        for (int i = start; i < end && !(two && aligned); i++)
        {
            int paragraph = lines[i].Paragraph;
            if (paragraph == label) continue;
            if (one < 0) one = paragraph;
            two |= paragraph != one;
            if (aligned) continue;
            int at = edges.BinarySearch(lines[i].Left - SECTION_LABEL_COLUMN_TOLERANCE);
            if (at < 0) at = ~at;
            aligned = at < edges.Count && edges[at] - lines[i].Left <= SECTION_LABEL_COLUMN_TOLERANCE;
        }
        return two && aligned;

        bool OpensInColumn(in CellRuleLine line) => line.Opens && Math.Abs(line.Left - left) <= SECTION_LABEL_COLUMN_TOLERANCE;

        void AddEdges(float row, ref long budget)
        {
            var (from, to) = BaselineWindow(lines, row);
            for (int i = from; i < to; i++) edges.Add(lines[i].Left);
            budget -= to - from;
        }
    }

    /// <summary>The lines within the baseline tolerance of <paramref name="baseline"/>.</summary>
    private static (int Start, int End) BaselineWindow(CellRuleLine[] lines, float baseline)
    {
        int lo = 0, hi = lines.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (lines[mid].Baseline < baseline - INLINE_STYLE_BASELINE_TOLERANCE) lo = mid + 1;
            else hi = mid;
        }
        int end = lo;
        while (end < lines.Length && lines[end].Baseline <= baseline + INLINE_STYLE_BASELINE_TOLERANCE) end++;
        return (lo, end);
    }

    private static (float Start, float End) LineSpan(PdfLine line)
    {
        float start = float.PositiveInfinity, end = float.NegativeInfinity;
        foreach (var segment in line.Segments)
        {
            var (left, right) = segment.UprightAdvanceExtent();
            (start, end) = (Math.Min(start, left), Math.Max(end, right));
        }
        return (start, end);
    }

    /// <summary>
    /// Whether neither line next to this one in its paragraph overlaps it across the page: a line of a
    /// column of text has such a neighbour, the cells of two rows joined in one paragraph do not.
    /// </summary>
    private static bool IsRowLine(List<PdfLine> lines, int index)
    {
        var (start, end) = LineSpan(lines[index]);
        return Clear(index - 1) && Clear(index + 1);

        bool Clear(int other) =>
            other < 0 || other >= lines.Count || LineSpan(lines[other]) is var span && (span.End <= start || end <= span.Start);
    }
}
