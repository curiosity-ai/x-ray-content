// Ported from xberg-native-pdf `pipeline/reading_order/stream_columns.rs` and `repeated_halves.rs`.
using System;
using System.Collections.Generic;
using System.Linq;
using XRay.Content.Internal.PdfOxide.Layout;

namespace XRay.Content.Internal.PdfOxide.Text;

/// <summary>
/// Keeps the order the content stream wrote where that order proves itself: three or more prose columns written one
/// after the other, or two copies of one form or table standing side by side.
/// </summary>
internal static class OxStreamColumns
{
    private const int MinStreamColumns = 3;
    private const int MinRunLines = 3;
    private const float LineYTolerance = 0.5f;
    private const float BodySizeTolerance = 0.2f;
    private const float MinColumnWidthFraction = 0.12f;
    private const float SecondaryTypeRatio = 0.9f;

    private sealed class Line
    {
        public float Left, Right, Y, Size, FirstWordWidth;
        public int Words;
    }

    private sealed record Run(List<int> Lines, float Left, float Right, float Top, float Bottom, float Size, bool Prose);

    /// <summary>Whether <paramref name="spans"/> were put in stream order.</summary>
    public static bool Order(List<OxTextSpan> spans) => OrderByProseColumns(spans) || OrderByRepeatedHalves(spans);

    private static float TypeSize(OxTextSpan s) => float.IsFinite(s.FontSize) && s.FontSize > 0.0f ? s.FontSize : s.Bbox.Height;

    private static bool IsFlow(OxTextSpan s) =>
        s.ArtifactType is null && s.RotationDegrees == 0.0f && OxDenseColumns.HasInk(s)
        && float.IsFinite(s.Bbox.X) && float.IsFinite(s.Bbox.Y)
        && float.IsFinite(s.Bbox.Width) && s.Bbox.Width > 0.0f
        && float.IsFinite(s.Bbox.Height) && s.Bbox.Height > 0.0f && float.IsFinite(TypeSize(s));

    private static bool SameLine(OxTextSpan s, float y, float size) =>
        MathF.Abs(s.Bbox.Y - y) <= LineYTolerance * MathF.Min(TypeSize(s), size);

    private static List<OxTextSpan>? FlowInStreamOrder(List<OxTextSpan> spans)
    {
        var flow = spans.FindAll(IsFlow);
        OxSpanCompare.SortStable(flow, (a, b) => a.Sequence.CompareTo(b.Sequence));
        int distinct = 0;
        for (int i = 0; i < flow.Count; i++) if (i == 0 || flow[i].Sequence != flow[i - 1].Sequence) distinct++;
        return distinct < MinStreamColumns * MinRunLines ? null : flow;
    }

    // ── Prose columns ───────────────────────────────────────────────────────────

    private static bool OrderByProseColumns(List<OxTextSpan> spans)
    {
        if (FlowInStreamOrder(spans) is not { } flow) return false;
        var (lines, lineOf) = StreamLines(flow);
        float body = BodySize(lines);
        var runs = StreamRuns(lines, body);
        if (runs.Count > 512 || !ReadsColumnByColumn(lines, runs, body)) return false;

        var runOfLine = new int[lines.Count];
        for (int r = 0; r < runs.Count; r++) foreach (int line in runs[r].Lines) runOfLine[line] = r;
        OxSpanCompare.SortStable(spans, (a, b) => a.Sequence.CompareTo(b.Sequence));
        DeferNotes(spans, lineOf.ConvertAll(line => runOfLine[line]), NoteTargets(runs, body));
        ReadLinesLeftToRight(spans);
        return true;
    }

    private static (List<Line> Lines, List<int> LineOf) StreamLines(List<OxTextSpan> flow)
    {
        var lines = new List<Line>();
        var lineOf = new List<int>(flow.Count);
        foreach (var span in flow)
        {
            float left = span.Bbox.X, right = left + span.Bbox.Width;
            var words = span.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            int alphabetic = words.Count(w => w.Any(char.IsLetter));
            float firstWord = span.Bbox.Width * words[0].Length / Math.Max(span.Text.AsSpan().Trim().Length, 1);
            if (lines.Count > 0 && SameLine(span, lines[^1].Y, lines[^1].Size))
            {
                var line = lines[^1];
                if (left < line.Left) (line.Left, line.FirstWordWidth) = (left, firstWord);
                line.Right = MathF.Max(line.Right, right);
                line.Words += alphabetic;
            }
            else
                lines.Add(new Line
                {
                    Left = left, Right = right, Y = span.Bbox.Y, Size = TypeSize(span), Words = alphabetic,
                    FirstWordWidth = firstWord,
                });
            lineOf.Add(lines.Count - 1);
        }
        return (lines, lineOf);
    }

    /// <summary>The commonest size, to a tenth of a point; the smaller of two as common.</summary>
    private static float BodySize(List<Line> lines) =>
        lines.GroupBy(line => OxSpanCompare.RoundToI32(line.Size * 10.0f))
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key).First().Key / 10.0f;

    private static float Median(IEnumerable<float> values)
    {
        var sorted = values.ToList();
        OxSpanCompare.SortStable(sorted, OxSpanCompare.SafeFloatCmp);
        return sorted[sorted.Count / 2];
    }

    /// <summary>Lines written one under the other in one column, broken where body text and notes meet.</summary>
    private static List<Run> StreamRuns(List<Line> lines, float body)
    {
        float maxLeftJump = MinColumnWidthFraction * (lines.Max(l => l.Right) - lines.Min(l => l.Left));
        bool IsNote(float size) => size < (1.0f - BodySizeTolerance) * body;
        bool IsBody(float size) => MathF.Abs(size - body) <= BodySizeTolerance * body;

        var groups = new List<List<int>>();
        int notes = 0;
        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            bool note = IsNote(line.Size);
            if (groups.Count > 0)
            {
                var group = groups[^1];
                var previous = lines[group[^1]];
                bool descends = line.Y < previous.Y - 0.3f * line.Size;
                bool overlaps = MathF.Min(line.Right, previous.Right) > MathF.Max(line.Left, previous.Left);
                bool jumpsLeft = line.Left < previous.Left - maxLeftJump;
                bool leavesNotes = IsBody(line.Size) && notes > group.Count / 2;
                bool entersNotes = note && notes * 2 < group.Count;
                if (descends && overlaps && !jumpsLeft && !leavesNotes && !entersNotes)
                {
                    group.Add(i);
                    if (note) notes++;
                    continue;
                }
            }
            groups.Add(new List<int> { i });
            notes = note ? 1 : 0;
        }
        return groups.ConvertAll(group =>
        {
            Line first = lines[group[0]], last = lines[group[^1]];
            bool prose = group.Count(i => lines[i].Words >= 3) * 2 >= group.Count && EarlyBreaks(lines, group) <= 1.0f / 3.0f;
            return new Run(group, Median(group.Select(i => lines[i].Left)), Median(group.Select(i => lines[i].Right)),
                first.Y + first.Size, last.Y, Median(group.Select(i => lines[i].Size)), prose);
        });
    }

    /// <summary>The share of lines that end although the next line's first word would still have fitted.</summary>
    private static float EarlyBreaks(List<Line> lines, List<int> group)
    {
        var ends = group.ConvertAll(i => lines[i].Right);
        OxSpanCompare.SortStable(ends, OxSpanCompare.SafeFloatCmp);
        float margin = ends[(int)((ends.Count - 1) * 0.8f)];
        int early = 0;
        for (int k = 1; k < group.Count; k++)
        {
            Line line = lines[group[k - 1]], next = lines[group[k]];
            if (line.Right + 0.25f * line.Size + next.FirstWordWidth < margin - 0.5f * line.Size) early++;
        }
        return (float)early / Math.Max(group.Count - 1, 1);
    }

    private static bool SideBySide(Run one, Run other)
    {
        float overlap = MathF.Min(one.Top, other.Top) - MathF.Max(one.Bottom, other.Bottom);
        float shorter = MathF.Min(one.Top - one.Bottom, other.Top - other.Bottom);
        return shorter > 0.0f && overlap / shorter >= 0.5f;
    }

    private static bool ReadsColumnByColumn(List<Line> lines, List<Run> runs, float body)
    {
        bool Counts(int line) => lines[line].Size >= SecondaryTypeRatio * body;
        var blocks = runs.FindAll(run => run.Lines.Count >= MinRunLines);
        int covered = blocks.Sum(run => run.Lines.Count(Counts)), counted = Enumerable.Range(0, lines.Count).Count(Counts);
        if (covered < 0.7f * counted) return false;

        float minWidth = MinColumnWidthFraction * (lines.Max(l => l.Right) - lines.Min(l => l.Left));
        var columns = blocks.FindAll(run =>
            run.Prose && MathF.Abs(run.Size - body) <= BodySizeTolerance * body && run.Right - run.Left >= minWidth);
        OxSpanCompare.SortStable(columns, (a, b) => OxSpanCompare.SafeFloatCmp(a.Left, b.Left));
        int most = 0;
        foreach (var anchor in columns)
        {
            int beside = 0;
            float edge = float.NegativeInfinity;
            foreach (var peer in columns)
                if (SideBySide(anchor, peer) && peer.Left >= edge) (edge, beside) = (peer.Right, beside + 1);
            most = Math.Max(most, beside);
        }
        if (most < MinStreamColumns) return false;

        for (int later = 1; later < blocks.Count; later++)
            for (int earlier = 0; earlier < later; earlier++)
            {
                Run a = blocks[earlier], b = blocks[later];
                if (MathF.Min(a.Size, b.Size) < SecondaryTypeRatio * MathF.Max(a.Size, b.Size)) continue;
                bool rightOfLater = a.Left >= b.Right && SideBySide(a, b);
                bool belowLater = MathF.Min(a.Right, b.Right) > MathF.Max(a.Left, b.Left) && a.Top <= b.Bottom;
                if (rightOfLater || belowLater) return false;
            }
        return true;
    }

    /// <summary>For each run of notes written ahead of the column it stands under, the last run of that column.</summary>
    private static List<int?> NoteTargets(List<Run> runs, float body) =>
        Enumerable.Range(0, runs.Count).Select(index =>
        {
            var note = runs[index];
            if (note.Size >= SecondaryTypeRatio * body) return (int?)null;
            for (int target = runs.Count - 1; target > index; target--)
            {
                var run = runs[target];
                if (run.Size >= SecondaryTypeRatio * body && run.Size - body <= BodySizeTolerance * body
                    && MathF.Min(run.Right, note.Right) > MathF.Max(run.Left, note.Left) && note.Top <= run.Bottom)
                    return target;
            }
            return null;
        }).ToList();

    private static void DeferNotes(List<OxTextSpan> spans, List<int> runOfFlow, List<int?> targets)
    {
        if (targets.TrueForAll(t => t is null)) return;
        var positions = Enumerable.Range(0, spans.Count).Where(i => IsFlow(spans[i])).ToList();
        var lastOfRun = new int[targets.Count];
        for (int k = 0; k < positions.Count; k++) lastOfRun[runOfFlow[k]] = positions[k];
        var after = new Dictionary<int, List<int>>();
        var moved = new HashSet<int>();
        for (int k = 0; k < positions.Count; k++)
        {
            if (targets[runOfFlow[k]] is not { } target) continue;
            if (!after.TryGetValue(lastOfRun[target], out var list)) after[lastOfRun[target]] = list = new List<int>();
            list.Add(positions[k]);
            moved.Add(positions[k]);
        }
        var ordered = new List<OxTextSpan>(spans.Count);
        for (int i = 0; i < spans.Count; i++)
        {
            if (moved.Contains(i)) continue;
            ordered.Add(spans[i]);
            if (after.TryGetValue(i, out var list)) foreach (int note in list) ordered.Add(spans[note]);
        }
        spans.Clear();
        spans.AddRange(ordered);
    }

    private static void ReadLinesLeftToRight(List<OxTextSpan> spans)
    {
        for (int start = 0; start < spans.Count;)
        {
            int end = start + 1;
            if (IsFlow(spans[start]))
            {
                float y = spans[start].Bbox.Y, size = TypeSize(spans[start]);
                while (end < spans.Count && IsFlow(spans[end]) && SameLine(spans[end], y, size)) end++;
                if (end - start > 1)
                {
                    var line = spans.GetRange(start, end - start);
                    OxSpanCompare.SortStable(line, (a, b) => OxSpanCompare.SafeFloatCmp(a.Bbox.X, b.Bbox.X));
                    for (int k = 0; k < line.Count; k++) spans[start + k] = line[k];
                }
            }
            start = end;
        }
    }

    // ── Two copies side by side ─────────────────────────────────────────────────

    private static bool OrderByRepeatedHalves(List<OxTextSpan> spans)
    {
        if (FlowInStreamOrder(spans) is not { } flow || !HasRepeatedHalves(flow)) return false;
        OxSpanCompare.SortStable(spans, (a, b) => a.Sequence.CompareTo(b.Sequence));
        ReadLinesLeftToRight(spans);
        return true;
    }

    /// <summary>
    /// Whether six different texts recur on their own lines one offset to the right, all of the left ones written before
    /// any of the right ones.
    /// </summary>
    private static bool HasRepeatedHalves(List<OxTextSpan> flow)
    {
        float width = flow.Max(s => s.Bbox.X + s.Bbox.Width) - flow.Min(s => s.Bbox.X);
        float tolerance = LineYTolerance * Median(flow.Select(TypeSize));
        var byText = new Dictionary<string, List<OxTextSpan>>(StringComparer.Ordinal);
        foreach (var span in flow)
        {
            if (span.Text.Count(char.IsLetter) < 3) continue;
            string text = span.Text.Trim();
            if (!byText.TryGetValue(text, out var list)) byText[text] = list = new List<OxTextSpan>();
            list.Add(span);
        }
        var candidates = new List<(float Offset, OxTextSpan Left, OxTextSpan Right)>();
        foreach (var texts in byText.Values)
        {
            if (texts.Count > 64) continue;
            for (int i = 0; i < texts.Count; i++)
                for (int j = i + 1; j < texts.Count; j++)
                {
                    var (left, right) = texts[i].Bbox.X <= texts[j].Bbox.X ? (texts[i], texts[j]) : (texts[j], texts[i]);
                    if (MathF.Abs(left.Bbox.Y - right.Bbox.Y) <= tolerance)
                        candidates.Add((right.Bbox.X - left.Bbox.X, left, right));
                }
            if (candidates.Count > 4096) return false;
        }
        if (candidates.Count == 0) return false;
        OxSpanCompare.SortStable(candidates, (a, b) => OxSpanCompare.SafeFloatCmp(a.Offset, b.Offset));
        int bestStart = 0, bestEnd = 0;
        for (int start = 0, end = 0; start < candidates.Count; start++)
        {
            while (end < candidates.Count && candidates[end].Offset <= candidates[start].Offset + tolerance) end++;
            if (end - start >= bestEnd - bestStart) (bestStart, bestEnd) = (start, end);
        }
        float offset = candidates[(bestStart + bestEnd) / 2 < candidates.Count ? (bestStart + bestEnd) / 2 : ^1].Offset;
        if (offset < 0.25f * width || offset > 0.75f * width) return false;

        var pairs = candidates.GetRange(bestStart, bestEnd - bestStart);
        if (pairs.Select(p => p.Left.Text.Trim()).Distinct().Count() < 6
            || pairs.Select(p => p.Left).Intersect(pairs.Select(p => p.Right)).Any())
            return false;
        float leftEdge = pairs.Max(p => p.Left.Bbox.X + p.Left.Bbox.Width), rightEdge = pairs.Min(p => p.Right.Bbox.X);
        if (leftEdge > rightEdge || pairs.Max(p => p.Left.Sequence) >= pairs.Min(p => p.Right.Sequence)) return false;

        float gutter = (leftEdge + rightEdge) * 0.5f;
        int from = pairs.Min(p => p.Left.Sequence), to = pairs.Max(p => p.Right.Sequence), changes = 0;
        bool? side = null;
        foreach (var span in flow)
        {
            if (span.Sequence < from || span.Sequence > to) continue;
            bool right = span.Bbox.X >= gutter;
            if (!right && span.Bbox.X + span.Bbox.Width > gutter) continue;
            if (side is { } before && before != right) changes++;
            side = right;
        }
        return changes == 1;
    }
}
