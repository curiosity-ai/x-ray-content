namespace XRay.Content.Internal.Pdf;

/// <summary>
/// Paragraph gaps: which steps between two lines of a page end a paragraph.
/// Ported from <c>xberg/src/pdf/structure/pipeline.rs</c>
/// (<c>compute_paragraph_gap_ys</c>), <c>pipeline/loose_entries.rs</c> and
/// <c>pipeline/column_edge.rs</c>.
/// </summary>
public static partial class PdfStructure
{
    /// <summary>Spacing above the page's leading that still counts as paragraph spacing when it
    /// recurs, as a share of the taller line (Rust <c>PARAGRAPH_SPACING_HEIGHT_FACTOR</c>).</summary>
    private const float PARAGRAPH_SPACING_HEIGHT_FACTOR = 0.5f;
    private const float PARAGRAPH_SPACING_RECURRENCE_HEIGHT_FACTOR = 0.1f;
    private const int LOOSE_BLOCK_MIN_PITCH_ADVANCES = 3;
    private const int COLUMN_EDGE_MIN_WRAPPED_LINES = 2;
    private const float COLUMN_LEFT_EDGE_TOLERANCE_HEIGHT_FACTOR = 2.0f;
    private const float COLUMN_OVERSHOOT_WIDTH_FRACTION = 0.15f;
    private const float COLUMN_EDGE_MAX_END_RUN_WIDTH_FACTOR = 2.0f;
    private const float COLUMN_EDGE_MAX_DISTANCE_HEIGHT_FACTOR = 6.0f;

    private const float LOOSE_ENTRY_MIN_ADVANCE_FONT_FACTOR = 2.0f;
    private const float LOOSE_ENTRY_MAX_WIDTH_FONT_FACTOR = 12.0f;
    private const float LOOSE_ENTRY_HEADING_MIN_SIZE_FACTOR = 1.2f;
    private const int LOOSE_ENTRY_MIN_STACK_ADVANCES = 3;
    private const float LOOSE_ENTRY_LEFT_EDGE_FONT_FACTOR = 0.5f;
    private const float LOOSE_ENTRY_SAME_SIZE_TOLERANCE_PT = 0.5f;

    /// <summary>Lines above which a page's loose blocks are not looked for: the test reads the
    /// column around every run of equal steps, and no printed page has this many lines.</summary>
    private const int MAX_LINES_FOR_BLOCK_PITCH = 4000;

    private static readonly string[] TRAILING_ABBREVIATIONS =
        { "ave", "blvd", "co", "corp", "dr", "etc", "inc", "jr", "ltd", "rd", "sr", "st" };

    /// <summary>One visual line of a page: its extents and the segments it is made of.</summary>
    private sealed class LineBand
    {
        public float Top, Bottom, Height, Anchor;
        public bool Monospace;
        public SegmentData First = null!, Last = null!;
        public List<SegmentData> Members = new();

        public float Left => First.UprightAdvanceExtent().Start;
        public float Right => Last.UprightAdvanceExtent().End;
    }

    /// <summary>
    /// The coordinate paragraph gaps are measured along. An unrotated segment uses its glyph
    /// bottom, which is what the page reports; a rotated one has no bottom in that sense and
    /// uses the baseline in its own upright frame.
    /// </summary>
    private static float ParagraphGapAxis(SegmentData segment) =>
        segment.IsUnrotated ? segment.Y : segment.UprightBaseline();

    /// <summary>
    /// Gap detection is a comparison of baselines, so it only means anything between segments
    /// drawn in the same frame. A page that mixes orientations is measured one run of
    /// like-rotated segments at a time.
    /// </summary>
    private static List<float> ComputeParagraphGapYs(List<SegmentData> segments)
    {
        if (segments.Count < 2) return new();
        if (segments.TrueForAll(s => s.IsUnrotated))
            return ComputeParagraphGapYsInSharedFrame(segments, 0, segments.Count);

        var gaps = new List<float>();
        int groupStart = 0;
        for (int index = 1; index <= segments.Count; index++)
        {
            bool endsGroup = index == segments.Count || !segments[index - 1].HasSameRotation(segments[index]);
            if (!endsGroup) continue;
            gaps.AddRange(ComputeParagraphGapYsInSharedFrame(segments, groupStart, index));
            groupStart = index;
        }
        return gaps;
    }

    private static List<LineBand> LineBands(List<SegmentData> segments, int from, int to)
    {
        // OrderBy is stable, as the Rust sort is: runs on one baseline keep their page order.
        var lines = new List<LineBand>();
        foreach (var seg in segments.GetRange(from, to - from).OrderByDescending(ParagraphGapAxis))
        {
            var (bottom, top) = seg.IsUnrotated ? (seg.Y, seg.Y + seg.Height) : seg.UprightCrossExtent();
            float baseline = ParagraphGapAxis(seg);
            float tolerance = Math.Max(seg.Height * 0.5f, 1.0f);
            if (lines.Count > 0 && Math.Abs(baseline - lines[^1].Anchor) <= tolerance)
            {
                var line = lines[^1];
                line.Top = Math.Max(line.Top, top);
                line.Bottom = Math.Min(line.Bottom, bottom);
                line.Height = Math.Max(line.Height, seg.Height);
                line.Monospace &= seg.IsMonospace;
                line.Members.Add(seg);
                if (seg.UprightAdvanceExtent().Start < line.Left) line.First = seg;
                if (seg.UprightAdvanceExtent().End > line.Right) line.Last = seg;
                continue;
            }
            lines.Add(new LineBand
            {
                Top = top, Bottom = bottom, Height = seg.Height, Monospace = seg.IsMonospace,
                Anchor = baseline, First = seg, Last = seg, Members = { seg },
            });
        }
        return lines;
    }

    /// <summary>
    /// The heights at which a paragraph ends (Rust
    /// <c>compute_paragraph_gap_ys_in_shared_frame</c>). A step between two lines ends one when
    /// the white space or the baseline step is well past the page's leading, when it is a
    /// smaller step past the leading that recurs on the page (the space a style sets after each
    /// paragraph), or when both lines are entries of a stack of short lines under a heading.
    /// Inside a block that is itself set at a looser pitch the recurring step is that block's
    /// leading, not space after a paragraph.
    /// </summary>
    private static List<float> ComputeParagraphGapYsInSharedFrame(List<SegmentData> segments, int from, int to)
    {
        if (to - from < 2) return new();
        var lines = LineBands(segments, from, to);
        if (lines.Count < 2) return new();

        var heights = lines.Select(l => l.Height).OrderBy(h => h).ToList();
        float medianHeight = heights[heights.Count / 2];
        float gapThreshold = medianHeight * PARAGRAPH_GAP_HEIGHT_FACTOR;
        float leading = BodyLeading(lines, medianHeight);
        float advanceThreshold = leading * PARAGRAPH_BREAK_LEADING_MULTIPLE;

        var advances = new float[lines.Count - 1];
        for (int i = 0; i < advances.Length; i++) advances[i] = lines[i].Anchor - lines[i + 1].Anchor;
        var sortedAdvances = (float[])advances.Clone();
        Array.Sort(sortedAdvances);

        float PairHeight(int index) =>
            Math.Max(Math.Max(lines[index].Height, lines[index + 1].Height), medianHeight);

        var atBlockPitch = lines.Count > MAX_LINES_FOR_BLOCK_PITCH
            ? new bool[advances.Length]
            : AdvancesAtTheirBlockPitch(advances, medianHeight * PARAGRAPH_SPACING_RECURRENCE_HEIGHT_FACTOR,
                (start, stop) => RunIsBlock(lines, advances, start, stop, leading, medianHeight, PairHeight));
        var shortEntries = ShortEntryAdvances(lines, advances, atBlockPitch);

        var gapYs = new List<float>();
        for (int i = 0; i < advances.Length; i++)
        {
            float gap = lines[i].Bottom - lines[i + 1].Top;
            float advance = advances[i];
            float pairHeight = PairHeight(i);
            bool spaceAfter = !atBlockPitch[i]
                && advance > leading + pairHeight * PARAGRAPH_SPACING_HEIGHT_FACTOR
                && Recurs(sortedAdvances, advance, pairHeight * PARAGRAPH_SPACING_RECURRENCE_HEIGHT_FACTOR);
            if ((gap > gapThreshold || advance > advanceThreshold || spaceAfter || shortEntries[i])
                && !(lines[i].Monospace && lines[i + 1].Monospace))
                gapYs.Add((lines[i].Bottom + lines[i + 1].Top) / 2.0f);
        }
        return gapYs;
    }

    /// <summary>Whether another step of the page is as long as this one.</summary>
    private static bool Recurs(float[] sorted, float advance, float tolerance)
    {
        int lo = 0, hi = sorted.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (sorted[mid] < advance - tolerance) lo = mid + 1; else hi = mid;
        }
        // The step itself is one of the values in reach; a second one is another step.
        return lo + 1 < sorted.Length && sorted[lo + 1] <= advance + tolerance;
    }

    /// <summary>The page's own line pitch: the tightest advance between two of its lines, never
    /// less than the median line height (Rust `body_leading`).</summary>
    private static float BodyLeading(List<LineBand> lines, float medianHeight)
    {
        float tightest = float.PositiveInfinity;
        for (int i = 0; i + 1 < lines.Count; i++)
        {
            float advance = lines[i].Anchor - lines[i + 1].Anchor;
            if (float.IsFinite(advance) && advance > 0f && advance < tightest) tightest = advance;
        }
        return float.IsFinite(tightest) ? Math.Max(tightest, medianHeight) : medianHeight;
    }

    /// <summary>Marks the runs of equal steps that are the leading of one loosely set block
    /// (Rust <c>advances_at_their_block_pitch</c>).</summary>
    private static bool[] AdvancesAtTheirBlockPitch(float[] advances, float tolerance, Func<int, int, bool> runIsBlock)
    {
        var atPitch = new bool[advances.Length];
        int start = 0;
        while (start < advances.Length)
        {
            float pitch = advances[start];
            int end = start + 1;
            while (end < advances.Length && !(Math.Abs(advances[end] - pitch) > tolerance)) end++;
            // A step next to a tighter pitch leads out of that block, so it is not part of this one.
            int inside = start > 0 && advances[start - 1] < pitch ? start + 1 : start;
            int stop = end < advances.Length && advances[end] < pitch ? end - 1 : end;
            if (stop - inside >= LOOSE_BLOCK_MIN_PITCH_ADVANCES && runIsBlock(inside, stop))
                Array.Fill(atPitch, true, inside, stop - inside);
            start = end;
        }
        return atPitch;
    }

    /// <summary>Whether the lines of a run of equal steps fill their column, as wrapped lines of
    /// one block do. The column's right edge comes from wrapped lines near the run, not from the
    /// run itself (Rust <c>run_is_block</c>).</summary>
    private static bool RunIsBlock(
        List<LineBand> lines, float[] advances, int start, int stop, float leading, float medianHeight,
        Func<int, float> pairHeight)
    {
        Cancel.ThrowIfRequested();
        float runLeft = float.PositiveInfinity;
        for (int i = start; i <= stop; i++) runLeft = Math.Min(runLeft, lines[i].Left);
        float columnTolerance = medianHeight * COLUMN_LEFT_EDGE_TOLERANCE_HEIGHT_FACTOR;

        var wrapped = new List<int>();
        for (int i = 0; i < advances.Length; i++)
            if ((i < start || i > stop)
                && Math.Abs(lines[i].Left - runLeft) <= columnTolerance
                && advances[i] <= leading + pairHeight(i) * PARAGRAPH_SPACING_HEIGHT_FACTOR)
                wrapped.Add(i);

        var ends = WrappedLinesInRunColumn(wrapped, start, stop, lines, runLeft, medianHeight)
            .Select(i => (Right: lines[i].Right, Size: lines[i].Last.FontSize))
            .OrderByDescending(e => e.Right).ToList();
        float? columnEdge = null;
        for (int e = 0; e < ends.Count && columnEdge is null; e++)
        {
            var (edge, size) = ends[e];
            float slack = HEADING_WRAP_RIGHT_EDGE_TOLERANCE_FONT_FACTOR * Math.Max(size, 1.0f);
            int confirmed = 0;
            for (int o = e; o < ends.Count && ends[o].Right >= edge - slack; o++)
                if (Math.Abs(ends[o].Size - size) <= HEADING_CONTINUATION_FONT_SIZE_TOLERANCE_PT
                    && ++confirmed >= COLUMN_EDGE_MIN_WRAPPED_LINES)
                {
                    columnEdge = edge;
                    break;
                }
        }
        if (columnEdge is not { } rightEdge) return false;

        float overshoot = (rightEdge - runLeft) * COLUMN_OVERSHOOT_WIDTH_FRACTION;
        int filled = 0;
        for (int i = start; i < stop; i++)
            if (lines[i].Right <= rightEdge + overshoot
                && HeadingLineRanOutOfRoom(lines[i].Last, lines[i + 1].First, rightEdge))
                filled++;
        return filled * 2 > stop - start;
    }

    /// <summary>The wrapped lines of paragraphs close to the run and in its column (Rust
    /// <c>column_edge::wrapped_lines_in_run_column</c>).</summary>
    private static List<int> WrappedLinesInRunColumn(
        List<int> wrapped, int start, int stop, List<LineBand> lines, float runLeft, float medianHeight)
    {
        float runRight = float.NegativeInfinity;
        for (int i = start; i <= stop; i++) runRight = Math.Max(runRight, lines[i].Right);
        float columnEnd = runLeft + (runRight - runLeft) * COLUMN_EDGE_MAX_END_RUN_WIDTH_FACTOR;
        float maxDistance = medianHeight * COLUMN_EDGE_MAX_DISTANCE_HEIGHT_FACTOR;

        var result = new List<int>();
        for (int i = 0; i < wrapped.Count;)
        {
            int j = i + 1;
            while (j < wrapped.Count && wrapped[j] == wrapped[j - 1] + 1) j++;
            float distance = Math.Max(
                lines[wrapped[j - 1] + 1].Anchor - lines[start].Anchor,
                lines[stop].Anchor - lines[wrapped[i]].Anchor);
            if (distance <= maxDistance)
                for (int k = i; k < j; k++)
                {
                    float end = lines[wrapped[k]].Right;
                    if (float.IsFinite(end) && end <= columnEnd) result.Add(wrapped[k]);
                }
            i = j;
        }
        return result;
    }

    /// <summary>
    /// Steps inside a stack of short entries: four or more lines under a larger heading, each a
    /// few words opening with a capital, on one left edge and at least two font sizes apart
    /// (Rust <c>loose_entries::short_entry_advances</c>).
    /// </summary>
    private static bool[] ShortEntryAdvances(List<LineBand> lines, float[] advances, bool[] atBlockPitch)
    {
        bool IsEntry(LineBand line)
        {
            string text = line.First.Text.TrimStart();
            float size = line.Last.FontSize;
            return text.Length > 0 && char.IsUpper(text[0]) && size > 0f && float.IsFinite(line.Left)
                && line.Right - line.Left < size * LOOSE_ENTRY_MAX_WIDTH_FONT_FACTOR;
        }

        var steps = new bool[advances.Length];
        for (int i = 0; i < steps.Length; i++)
        {
            float size = lines[i].Last.FontSize;
            steps[i] = !atBlockPitch[i]
                && advances[i] >= size * LOOSE_ENTRY_MIN_ADVANCE_FONT_FACTOR
                && IsEntry(lines[i]) && IsEntry(lines[i + 1])
                && Math.Abs(size - lines[i + 1].Last.FontSize) < LOOSE_ENTRY_SAME_SIZE_TOLERANCE_PT
                && Math.Abs(lines[i].Left - lines[i + 1].Left) <= size * LOOSE_ENTRY_LEFT_EDGE_FONT_FACTOR;
        }

        var stacked = new bool[steps.Length];
        for (int start = 0; start < steps.Length;)
        {
            if (!steps[start]) { start++; continue; }
            int end = start;
            while (end < steps.Length && steps[end]) end++;
            bool headingAbove = start > 0
                && lines[start - 1].Last.FontSize > lines[start].Last.FontSize * LOOSE_ENTRY_HEADING_MIN_SIZE_FACTOR;
            if (end - start >= LOOSE_ENTRY_MIN_STACK_ADVANCES && headingAbove
                && !ReadsAsASentence(lines, start, end))
                Array.Fill(stacked, true, start, end - start);
            start = end;
        }
        return stacked;
    }

    private static bool ReadsAsASentence(List<LineBand> lines, int first, int last)
    {
        var texts = new List<string>();
        for (int i = first; i <= last; i++) texts.Add(LineText(lines[i]));
        if (!EndsASentence(texts[^1]) || texts.TrueForAll(EndsASentence)) return false;
        return !(ClosingWord(texts[^1]).EndsWith('.') && texts.TrueForAll(ReadsAsEntryName));
    }

    private static bool ReadsAsEntryName(string text)
    {
        foreach (string word in Words(text))
        {
            int letter = 0;
            while (letter < word.Length && !char.IsLetter(word[letter])) letter++;
            if (letter < word.Length && !char.IsUpper(word[letter])) return false;
        }
        return true;
    }

    private static string LineText(LineBand line)
    {
        var text = new System.Text.StringBuilder();
        SegmentData? previous = null;
        foreach (var segment in line.Members.OrderBy(s => s.UprightAdvanceExtent().Start))
        {
            string word = segment.Text.Trim();
            if (word.Length == 0) continue;
            if (previous is not null && NeedsPlainSpace(previous, segment, word)) text.Append(' ');
            text.Append(word);
            previous = segment;
        }
        return text.ToString();
    }

    private static bool NeedsPlainSpace(SegmentData previous, SegmentData next, string word)
    {
        var a = previous.Clone();
        var b = next.Clone();
        a.IsBold = a.IsItalic = b.IsBold = b.IsItalic = false;
        return PdfSegmentSpacing.SegmentsNeedSpace(a, previous.Text.Trim(), b, word);
    }

    private static string ClosingWord(string text) =>
        LastWhitespaceSeparatedWord(text).TrimEnd('"', '\'', ')', '\u201d', '\u2019');

    private static bool EndsASentence(string text)
    {
        string word = ClosingWord(text);
        if (word.EndsWith('!') || word.EndsWith('?')) return true;
        if (!word.EndsWith('.')) return false;
        string stem = word[..^1].TrimStart('"', '\'', '(', '\u201c', '\u2018');
        return !stem.Contains('.')
            && !Array.Exists(TRAILING_ABBREVIATIONS, s => s.Equals(stem, StringComparison.OrdinalIgnoreCase));
    }

    private static string[] Words(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
}
