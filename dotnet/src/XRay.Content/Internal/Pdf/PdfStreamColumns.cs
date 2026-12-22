using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Layout;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// Keeps the producer's order on a page of three or more prose columns, or of one table set twice side
/// by side, when the geometry proves that the content stream already reads it column by column.
/// Ported from <c>xberg-native-pdf/src/pipeline/reading_order/{stream_columns,repeated_halves}.rs</c>.
/// </summary>
internal static class PdfStreamColumns
{
    private const int MinStreamColumns = 3, MinRunLines = 3;
    private const float MinRunCoverage = 0.7f;
    private const float LineYTolerance = 0.5f;
    private const float MinLineDescent = 0.3f;
    private const float MinVerticalOverlap = 0.5f;
    private const float BodySizeTolerance = 0.2f;
    private const float MinColumnWidthFraction = 0.12f;
    /// <summary>Size ratio below which a run is secondary type, whose stream position says nothing about the columns.</summary>
    private const float SecondaryTypeRatio = 0.9f;
    /// <summary>The run comparisons are quadratic; a page past this is fragments, not columns.</summary>
    private const int MaxStreamRuns = 512;
    private const int MinProseLineWords = 3;
    /// <summary>Prose breaks a line only where the next word does not fit; a text table at every cell end.</summary>
    private const float MaxEarlyBreakFraction = 1f / 3f;
    private const float RightMarginPercentile = 0.8f, WordSpace = 0.25f, MarginSlack = 0.5f;

    private const int MinRepeatedTexts = 6, MinRepeatedTextLetters = 3;
    private const float MinCopyOffsetFraction = 0.25f, MaxCopyOffsetFraction = 0.75f;
    private const int MaxRepeatCandidates = 4096, MaxRepeatsPerText = 64;

    private sealed class Line
    {
        public float Left, Right, Y, Size, FirstWordWidth;
        public int Words;
    }

    private sealed class Run
    {
        public List<int> Lines = [];
        public float Left, Right, Top, Bottom, Size;
        public bool Prose;
    }

    /// <summary>Puts the spans in content-stream order when that order reads the page's columns; returns whether it did.</summary>
    public static bool Order(List<OxTextSpan> spans) => OrderByProseColumns(spans) || OrderByRepeatedHalves(spans);

    private static bool OrderByProseColumns(List<OxTextSpan> spans)
    {
        var candidates = spans.Where(IsFlowSpan).OrderBy(s => s.Sequence).ToList();
        if (candidates.Select(s => s.Sequence).Distinct().Count() < MinStreamColumns * MinRunLines) return false;
        var lines = new List<Line>();
        var lineOf = new List<int>(candidates.Count);
        foreach (var span in candidates)
        {
            float left = span.Bbox.X, right = left + span.Bbox.Width;
            int words = Words(span.Text).Count(w => w.Any(char.IsLetter));
            if (lines.Count > 0 && lines[^1] is var line && SameLine(span, line.Y, line.Size))
            {
                if (left < line.Left) (line.Left, line.FirstWordWidth) = (left, FirstWordWidth(span));
                line.Right = Math.Max(line.Right, right);
                line.Words += words;
            }
            else lines.Add(new Line
            {
                Left = left, Right = right, Y = span.Bbox.Y, Size = TypeSize(span), Words = words,
                FirstWordWidth = FirstWordWidth(span),
            });
            lineOf.Add(lines.Count - 1);
        }
        float body = BodySize(lines);
        var runs = StreamRuns(lines, body);
        if (runs.Count > MaxStreamRuns || !ReadsColumnByColumn(lines, runs, body)) return false;

        var runOfLine = new int[lines.Count];
        for (int r = 0; r < runs.Count; r++)
            foreach (int line in runs[r].Lines) runOfLine[line] = r;
        SortByStream(spans);
        DeferNotes(spans, lineOf.ConvertAll(l => runOfLine[l]), NoteTargets(runs, body));
        ReadLinesLeftToRight(spans, IsFlowSpan);
        return true;
    }

    /// <summary>
    /// For each run in secondary type written ahead of a body-size run that stands above it in the same
    /// column, the last such run, after which it is read; -1 for the others.
    /// </summary>
    private static int[] NoteTargets(List<Run> runs, float body)
    {
        var targets = new int[runs.Count];
        for (int i = 0; i < runs.Count; i++)
        {
            targets[i] = -1;
            var note = runs[i];
            if (note.Size >= SecondaryTypeRatio * body) continue;
            targets[i] = runs.FindLastIndex(run => run.Size >= SecondaryTypeRatio * body
                && run.Size - body <= BodySizeTolerance * body
                && Math.Min(run.Right, note.Right) > Math.Max(run.Left, note.Left) && note.Top <= run.Bottom);
            if (targets[i] <= i) targets[i] = -1;
        }
        return targets;
    }

    private static void DeferNotes(List<OxTextSpan> spans, List<int> runOf, int[] targets)
    {
        if (Array.TrueForAll(targets, t => t < 0)) return;
        var flow = Enumerable.Range(0, spans.Count).Where(i => IsFlowSpan(spans[i])).ToList();
        var lastOfRun = new int[targets.Length];
        for (int c = 0; c < flow.Count; c++) lastOfRun[runOf[c]] = flow[c];
        var deferred = new Dictionary<int, List<int>>();
        var moved = new bool[spans.Count];
        for (int c = 0; c < flow.Count; c++)
        {
            int target = targets[runOf[c]];
            if (target < 0) continue;
            if (!deferred.TryGetValue(lastOfRun[target], out var list)) deferred[lastOfRun[target]] = list = [];
            list.Add(flow[c]);
            moved[flow[c]] = true;
        }
        var ordered = new List<OxTextSpan>(spans.Count);
        for (int i = 0; i < spans.Count; i++)
        {
            if (moved[i]) continue;
            ordered.Add(spans[i]);
            if (deferred.TryGetValue(i, out var list)) ordered.AddRange(list.Select(d => spans[d]));
        }
        spans.Clear();
        spans.AddRange(ordered);
    }

    private static float TypeSize(OxTextSpan span) =>
        float.IsFinite(span.FontSize) && span.FontSize > 0f ? span.FontSize : span.Bbox.Height;

    private static bool IsFlowSpan(OxTextSpan span) => span.ArtifactType is null && IsFlowGeometry(span);

    private static bool IsFlowGeometry(OxTextSpan span) =>
        span.RotationDegrees == 0f && !string.IsNullOrWhiteSpace(span.Text)
        && float.IsFinite(span.Bbox.X) && float.IsFinite(span.Bbox.Y)
        && float.IsFinite(span.Bbox.Width) && span.Bbox.Width > 0f
        && float.IsFinite(span.Bbox.Height) && span.Bbox.Height > 0f
        && float.IsFinite(TypeSize(span)) && TypeSize(span) > 0f;

    private static bool SameLine(OxTextSpan span, float y, float size) =>
        Math.Abs(span.Bbox.Y - y) <= LineYTolerance * Math.Min(TypeSize(span), size);

    private static string[] Words(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private static float FirstWordWidth(OxTextSpan span)
    {
        string text = span.Text.Trim();
        int end = 0;
        while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
        return span.Bbox.Width * end / Math.Max(text.Length, 1);
    }

    /// <summary>The share of a run's line breaks after which the next line's first word would still have fit.</summary>
    private static float EarlyBreakFraction(List<Line> lines, List<int> group)
    {
        var ends = group.Select(i => lines[i].Right).Order().ToList();
        float margin = ends[(int)((ends.Count - 1) * RightMarginPercentile)];
        int early = 0;
        for (int i = 1; i < group.Count; i++)
        {
            var (line, next) = (lines[group[i - 1]], lines[group[i]]);
            if (line.Right + WordSpace * line.Size + next.FirstWordWidth < margin - MarginSlack * line.Size) early++;
        }
        return early / (float)Math.Max(group.Count - 1, 1);
    }

    /// <summary>
    /// Groups consecutive lines into runs, each line below the one before and overlapping it. A line a
    /// column's width further left opens a run, and so does a change between body type and note type.
    /// </summary>
    private static List<Run> StreamRuns(List<Line> lines, float body)
    {
        float maxLeftJump = MinColumnWidthFraction * (lines.Max(l => l.Right) - lines.Min(l => l.Left));
        bool IsNote(float size) => size < (1f - BodySizeTolerance) * body;
        bool IsBody(float size) => Math.Abs(size - body) <= BodySizeTolerance * body;
        var groups = new List<List<int>>();
        int notes = 0;
        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (groups.Count > 0)
            {
                var group = groups[^1];
                var previous = lines[group[^1]];
                if (line.Y < previous.Y - MinLineDescent * line.Size
                    && Math.Min(line.Right, previous.Right) > Math.Max(line.Left, previous.Left)
                    && !(line.Left < previous.Left - maxLeftJump)
                    && !(IsBody(line.Size) && notes > group.Count / 2)
                    && !(IsNote(line.Size) && notes * 2 < group.Count))
                {
                    group.Add(i);
                    if (IsNote(line.Size)) notes++;
                    continue;
                }
            }
            groups.Add([i]);
            notes = IsNote(line.Size) ? 1 : 0;
        }
        return groups.ConvertAll(group =>
        {
            float Median(Func<Line, float> value) => group.Select(i => value(lines[i])).Order().ElementAt(group.Count / 2);
            var (first, last) = (lines[group[0]], lines[group[^1]]);
            return new Run
            {
                Lines = group, Left = Median(l => l.Left), Right = Median(l => l.Right), Size = Median(l => l.Size),
                Top = first.Y + first.Size, Bottom = last.Y,
                Prose = group.Count(i => lines[i].Words >= MinProseLineWords) * 2 >= group.Count
                    && EarlyBreakFraction(lines, group) <= MaxEarlyBreakFraction,
            };
        });
    }

    private static bool SideBySide(Run one, Run other)
    {
        float overlap = Math.Min(one.Top, other.Top) - Math.Max(one.Bottom, other.Bottom);
        float shorter = Math.Min(one.Top - one.Bottom, other.Top - other.Bottom);
        return shorter > 0f && overlap / shorter >= MinVerticalOverlap;
    }

    private static bool ReadsColumnByColumn(List<Line> lines, List<Run> runs, float body)
    {
        bool Counts(int line) => lines[line].Size >= SecondaryTypeRatio * body;
        var blocks = runs.FindAll(r => r.Lines.Count >= MinRunLines);
        int covered = blocks.Sum(r => r.Lines.Count(Counts));
        int counted = Enumerable.Range(0, lines.Count).Count(Counts);
        return covered >= MinRunCoverage * counted
            && ColumnCount(lines, blocks, body) >= MinStreamColumns && !WritesABlockOutOfOrder(blocks);
    }

    /// <summary>The type size most stream lines are set in; the smaller one on a tie.</summary>
    private static float BodySize(List<Line> lines) => lines
        .GroupBy(l => (int)MathF.Round(Math.Min(l.Size, 1e6f) * 10f))
        .OrderByDescending(g => g.Count()).ThenBy(g => g.Key).First().Key / 10f;

    /// <summary>The most body-text runs that stand side by side, disjoint left to right.</summary>
    private static int ColumnCount(List<Line> lines, List<Run> blocks, float body)
    {
        float minWidth = MinColumnWidthFraction * (lines.Max(l => l.Right) - lines.Min(l => l.Left));
        var columns = blocks.Where(r => r.Prose && Math.Abs(r.Size - body) <= BodySizeTolerance * body
            && r.Right - r.Left >= minWidth).OrderBy(r => r.Left).ToList();
        int most = 0;
        foreach (var anchor in columns)
        {
            float edge = float.NegativeInfinity;
            int count = 0;
            foreach (var peer in columns)
            {
                if (peer.Left < edge || !SideBySide(anchor, peer)) continue;
                edge = peer.Right;
                count++;
            }
            most = Math.Max(most, count);
        }
        return most;
    }

    /// <summary>Whether a block is written before a same-size block on its left, or before one above it.</summary>
    private static bool WritesABlockOutOfOrder(List<Run> blocks)
    {
        for (int l = 1; l < blocks.Count; l++)
        {
            var later = blocks[l];
            for (int e = 0; e < l; e++)
            {
                var earlier = blocks[e];
                if (Math.Min(earlier.Size, later.Size) < SecondaryTypeRatio * Math.Max(earlier.Size, later.Size)) continue;
                if (earlier.Left >= later.Right && SideBySide(earlier, later)) return true;
                if (Math.Min(earlier.Right, later.Right) > Math.Max(earlier.Left, later.Left)
                    && earlier.Top <= later.Bottom) return true;
            }
        }
        return false;
    }

    private static void SortByStream(List<OxTextSpan> spans)
    {
        var ordered = spans.OrderBy(s => s.Sequence).ToList();
        spans.Clear();
        spans.AddRange(ordered);
    }

    private static void ReadLinesLeftToRight(List<OxTextSpan> spans, Predicate<OxTextSpan> isFlow)
    {
        for (int start = 0, end; start < spans.Count; start = end)
        {
            end = start + 1;
            if (!isFlow(spans[start])) continue;
            float y = spans[start].Bbox.Y, size = TypeSize(spans[start]);
            while (end < spans.Count && isFlow(spans[end]) && SameLine(spans[end], y, size)) end++;
            var line = spans.GetRange(start, end - start).OrderBy(s => s.Bbox.X).ToList();
            for (int i = 0; i < line.Count; i++) spans[start + i] = line[i];
        }
    }

    // ── one table set twice ─────────────────────────────────────────────────────────

    /// <summary>
    /// Untyped pagination tags are read as text here: a producer tags some header cells and not others,
    /// and the decision must not depend on which.
    /// </summary>
    private static bool IsInked(OxTextSpan span) =>
        span.ArtifactType is null or OxArtifactType.UntypedPagination && IsFlowGeometry(span);

    private static bool OrderByRepeatedHalves(List<OxTextSpan> spans)
    {
        var inked = spans.FindAll(IsInked);
        if (inked.Select(s => s.Sequence).Distinct().Count() < MinStreamColumns * MinRunLines
            || !HasRepeatedHalves(inked)) return false;
        SortByStream(spans);
        ReadLinesLeftToRight(spans, IsInked);
        return true;
    }

    /// <summary>
    /// Whether header texts recur at one horizontal offset on the same baselines, with every left copy
    /// standing left of, and written before, every right copy.
    /// </summary>
    private static bool HasRepeatedHalves(List<OxTextSpan> inked)
    {
        // Few pages print a text twice, and the rest are settled here.
        var repeated = inked.Where(s => HasLetters(s.Text, MinRepeatedTextLetters))
            .GroupBy(s => s.Text.Trim(), StringComparer.Ordinal).Select(g => g.ToList()).Where(g => g.Count > 1).ToList();
        if (repeated.Count == 0) return false;
        float width = inked.Max(s => s.Bbox.X + s.Bbox.Width) - inked.Min(s => s.Bbox.X);
        float tolerance = LineYTolerance * inked.Select(TypeSize).Order().ElementAt(inked.Count / 2);
        var candidates = new List<(float Offset, OxTextSpan Left, OxTextSpan Right)>();
        foreach (var texts in repeated)
        {
            if (texts.Count > MaxRepeatsPerText) continue;
            for (int i = 0; i < texts.Count; i++)
                for (int j = i + 1; j < texts.Count; j++)
                {
                    var (left, right) = texts[i].Bbox.X <= texts[j].Bbox.X ? (texts[i], texts[j]) : (texts[j], texts[i]);
                    if (Math.Abs(left.Bbox.Y - right.Bbox.Y) <= tolerance)
                        candidates.Add((right.Bbox.X - left.Bbox.X, left, right));
                }
            if (candidates.Count > MaxRepeatCandidates) return false;
        }
        if (candidates.Count == 0) return false;
        candidates.Sort((a, b) => a.Offset.CompareTo(b.Offset));
        int start = 0, end = 0;
        for (int from = 0, to = 0; from < candidates.Count; from++)
        {
            while (to < candidates.Count && candidates[to].Offset <= candidates[from].Offset + tolerance) to++;
            if (to - from >= end - start) (start, end) = (from, to);
        }
        float offset = candidates[Math.Min((start + end) / 2, candidates.Count - 1)].Offset;
        if (offset < MinCopyOffsetFraction * width || offset > MaxCopyOffsetFraction * width) return false;
        var pairs = candidates.GetRange(start, end - start);
        var lefts = new HashSet<OxTextSpan>(pairs.Select(p => p.Left), ReferenceEqualityComparer.Instance);
        if (pairs.Select(p => p.Left.Text.Trim()).Distinct(StringComparer.Ordinal).Count() < MinRepeatedTexts
            || pairs.Exists(p => lefts.Contains(p.Right))) return false;
        float leftEdge = pairs.Max(p => p.Left.Bbox.X + p.Left.Bbox.Width), rightEdge = pairs.Min(p => p.Right.Bbox.X);
        if (leftEdge > rightEdge || pairs.Max(p => p.Left.Sequence) >= pairs.Min(p => p.Right.Sequence)) return false;
        float gutter = (leftEdge + rightEdge) * 0.5f;
        int first = pairs.Min(p => p.Left.Sequence), last = pairs.Max(p => p.Right.Sequence);
        var sides = inked.Where(s => s.Sequence >= first && s.Sequence <= last
                && (s.Bbox.X + s.Bbox.Width <= gutter || s.Bbox.X >= gutter))
            .OrderBy(s => s.Sequence).Select(s => s.Bbox.X >= gutter).ToList();
        int changes = 0;
        for (int i = 1; i < sides.Count; i++) if (sides[i] != sides[i - 1]) changes++;
        return changes == 1;
    }

    private static bool HasLetters(string text, int least)
    {
        foreach (char c in text)
            if (char.IsLetter(c) && --least <= 0) return true;
        return least <= 0;
    }
}
