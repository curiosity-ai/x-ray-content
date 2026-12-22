// Ported from xberg-native-pdf `document/columns.rs` (`detect_column_gutter` and the four detectors it asks:
// `prose_two_column_gutter`, `density_central_gutter`, `classifier_column_gutter`, `line_corridor_gutter`) and
// `layout/region_classifier.rs`.
using System;
using System.Collections.Generic;
using System.Linq;

namespace XRay.Content.Internal.PdfOxide.Layout;

/// <summary>What the lines of a candidate column look like (`RegionClass`).</summary>
internal enum OxRegionClass { Prose, Reference, Table, Form, Mixed }

/// <summary>
/// The x of the page's one column gutter. The reading-order pass uses it to tell a heading that opens the other
/// column from a second piece of the same heading line.
/// </summary>
internal static class OxColumnGutter
{
    // A page whose content is wider than this comes from a degenerate transform.
    private const float MaxContentExtent = 100_000.0f;

    public static float? Detect(IReadOnlyList<OxTextSpan> spans) =>
        Prose(spans) ?? DensityCentral(spans) ?? Classified(spans) ?? LineCorridor(spans);

    private static bool Inked(OxTextSpan s) =>
        s.Bbox.Width > 0.0f && float.IsFinite(s.Bbox.X) && float.IsFinite(s.Bbox.Width) && !string.IsNullOrWhiteSpace(s.Text);

    private static float Centre(OxTextSpan s) => s.Bbox.X + s.Bbox.Width * 0.5f;

    private static bool IsTableOrForm(OxRegionClass c) => c is OxRegionClass.Table or OxRegionClass.Form;

    private static bool IsReorderable(OxRegionClass c) => c is OxRegionClass.Prose or OxRegionClass.Reference;

    private static List<int> InkedIndices(IReadOnlyList<OxTextSpan> spans, out float min, out float max)
    {
        var body = new List<int>(spans.Count);
        min = float.PositiveInfinity;
        max = float.NegativeInfinity;
        for (int i = 0; i < spans.Count; i++)
        {
            if (!Inked(spans[i])) continue;
            body.Add(i);
            min = MathF.Min(min, spans[i].Bbox.Left);
            max = MathF.Max(max, spans[i].Bbox.Right);
        }
        return body;
    }

    /// <summary>One empty corridor near the middle, two groups of line starts, and prose or balanced rows beside it.</summary>
    private static float? Prose(IReadOnlyList<OxTextSpan> spans)
    {
        var body = InkedIndices(spans, out float min, out float max);
        if (body.Count < 8) return null;
        float width = max - min;
        if (!(width >= 100.0f)) return null;

        var boxes = new List<(float Left, float Right)>();
        foreach (int i in body)
            if (spans[i].Bbox.Width <= 0.6f * width) boxes.Add((spans[i].Bbox.Left, spans[i].Bbox.Right));
        if (boxes.Count < 8) return null;
        boxes.Sort((a, b) => OxSpanCompare.SafeFloatCmp(a.Left, b.Left));

        float cover = boxes[0].Right, gutter = 0.0f;
        int corridors = 0;
        for (int i = 1; i < boxes.Count; i++)
        {
            if (boxes[i].Left - cover >= 12.0f) { corridors++; gutter = (cover + boxes[i].Left) * 0.5f; }
            cover = MathF.Max(cover, boxes[i].Right);
        }
        if (corridors != 1 || (gutter - min) / width is not (>= 0.30f and <= 0.70f)) return null;

        int least = (int)MathF.Ceiling(0.15f * boxes.Count);
        int run = 1, starts = 0;
        for (int i = 1; i < boxes.Count; i++)
        {
            if (boxes[i].Left - boxes[i - 1].Left > 0.08f * width) { if (run >= least) starts++; run = 0; }
            run++;
        }
        if (run >= least) starts++;
        if (starts != 2) return null;

        var left = body.Where(i => Centre(spans[i]) < gutter).ToList();
        var right = body.Where(i => !(Centre(spans[i]) < gutter)).ToList();
        if (IsReorderable(Classify(spans, left)) && IsReorderable(Classify(spans, right))) return gutter;
        return RowsAreBalanced(spans, body, gutter) ? gutter : null;
    }

    /// <summary>Most rows reach both sides with comparable amounts of text (`two_column_rows_balanced`).</summary>
    private static bool RowsAreBalanced(IReadOnlyList<OxTextSpan> spans, List<int> body, float gutter)
    {
        var ordered = new List<int>(body);
        OxSpanCompare.SortStable(ordered, (a, b) => OxSpanCompare.SafeFloatCmp(spans[b].Bbox.Y, spans[a].Bbox.Y));
        int total = 0, shortRight = 0;
        var lefts = new List<int>();
        var rights = new List<int>();
        for (int i = 0; i < ordered.Count;)
        {
            float y = spans[ordered[i]].Bbox.Y;
            int left = 0, right = 0, start = i;
            while (i < ordered.Count && (i == start || MathF.Abs(spans[ordered[i]].Bbox.Y - y) <= 3.0f))
            {
                var s = spans[ordered[i++]];
                int n = s.Text.AsSpan().Trim().Length;
                if (Centre(s) < gutter) left += n;
                else right += n;
            }
            total++;
            if (left == 0 || right == 0) continue;
            lefts.Add(left);
            rights.Add(right);
            if (right < 15) shortRight++;
        }
        int both = lefts.Count;
        if (total < 6 || both == 0 || both < 0.60f * total || shortRight > 0.30f * both) return false;
        lefts.Sort();
        rights.Sort();
        float medianLeft = lefts[both / 2], medianRight = rights[both / 2];
        return medianRight >= 25.0f && medianRight / MathF.Max(medianLeft, 1.0f) is >= 0.45f and <= 2.2f;
    }

    /// <summary>How many of the spans an x cuts, 2 pt inside their edges (`straddle_counter`).</summary>
    private static Func<float, int> Straddling(IReadOnlyList<OxTextSpan> spans, List<int> indices)
    {
        var opens = new List<float>();
        var closes = new List<float>();
        foreach (int i in indices)
        {
            float open = spans[i].Bbox.Left + 2.0f, close = spans[i].Bbox.Right - 2.0f;
            if (open < close) { opens.Add(open); closes.Add(close); }
        }
        opens.Sort();
        closes.Sort();
        return x => Math.Max(0, CountBelow(opens, x, orEqual: false) - CountBelow(closes, x, orEqual: true));
    }

    private static int CountBelow(List<float> sorted, float v, bool orEqual)
    {
        int lo = 0, hi = sorted.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (sorted[mid] < v || (orEqual && sorted[mid] == v)) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    /// <summary>The x intervals in the middle of the page that next to no column-width span crosses.</summary>
    private static List<(float Start, float End)> EmptyCorridors(
        IReadOnlyList<OxTextSpan> spans, List<int> columns, float min, float width)
    {
        float lo = min + 0.30f * width, hi = min + 0.70f * width;
        float step = Math.Clamp(width / 400.0f, 0.5f, 3.0f);
        int allowed = (int)MathF.Ceiling(0.01f * columns.Count);
        var straddling = Straddling(spans, columns);
        var corridors = new List<(float, float)>();
        float start = lo;
        bool open = false;
        for (float x = lo; x <= hi; x += step)
        {
            if (x + step == x) break;
            if (straddling(x) <= allowed)
            {
                if (!open) { start = x; open = true; }
            }
            else if (open) { corridors.Add((start, x)); open = false; }
        }
        if (open) corridors.Add((start, hi));
        return corridors;
    }

    private static float? DensityCentral(IReadOnlyList<OxTextSpan> spans)
    {
        var body = InkedIndices(spans, out float min, out float max);
        float width = max - min;
        if (body.Count < 12 || width is not (>= 100.0f and <= MaxContentExtent)) return null;
        var columns = body.Where(i => spans[i].Bbox.Width <= 0.6f * width).ToList();
        if (columns.Count < 12) return null;

        var corridors = EmptyCorridors(spans, columns, min, width).Where(c => c.End - c.Start >= 6.0f).ToList();
        if (corridors.Count != 1) return null;
        float gutter = (corridors[0].Start + corridors[0].End) * 0.5f;

        var left = columns.Where(i => Centre(spans[i]) < gutter).ToList();
        var right = columns.Where(i => !(Centre(spans[i]) < gutter)).ToList();
        if (left.Count * 4 < columns.Count || right.Count * 4 < columns.Count) return null;
        return IsTableOrForm(Classify(spans, left)) || IsTableOrForm(Classify(spans, right)) ? null : gutter;
    }

    private static float? Classified(IReadOnlyList<OxTextSpan> spans)
    {
        var body = InkedIndices(spans, out float min, out float max);
        body.RemoveAll(i => !float.IsFinite(spans[i].Bbox.Y));
        float width = max - min;
        if (body.Count < 16 || width is not (>= 100.0f and <= MaxContentExtent)) return null;
        var columns = body.Where(i => spans[i].Bbox.Width <= 0.6f * width).ToList();
        if (columns.Count < 16) return null;

        (float Start, float End) best = (0.0f, 0.0f);
        foreach (var c in EmptyCorridors(spans, columns, min, width))
            if (c.End - c.Start > best.End - best.Start) best = c;
        if (best.End - best.Start < 6.0f) return null;
        float gutter = (best.Start + best.End) * 0.5f;

        var left = columns.Where(i => Centre(spans[i]) < gutter).ToList();
        var right = columns.Where(i => !(Centre(spans[i]) < gutter)).ToList();
        if (left.Count < 0.30f * columns.Count || right.Count < 0.30f * columns.Count) return null;

        float Extent(List<int> side) => side.Count == 0 ? 0.0f : side.Max(i => spans[i].Bbox.Y) - side.Min(i => spans[i].Bbox.Y);
        float height = MathF.Max(Extent(body), 1.0f), leftExtent = Extent(left), rightExtent = Extent(right);
        if (leftExtent < 0.4f * height || rightExtent < 0.4f * height
            || MathF.Min(leftExtent, rightExtent) < 0.5f * MathF.Max(leftExtent, rightExtent))
            return null;

        var leftClass = Classify(spans, left);
        var rightClass = Classify(spans, right);
        if (IsTableOrForm(leftClass) || IsTableOrForm(rightClass)) return null;
        return IsReorderable(leftClass) || IsReorderable(rightClass) ? gutter : null;
    }

    /// <summary>
    /// The page's only empty x corridor with text on both sides, whatever share of the page each side holds. A page
    /// with two table rows has none, and a corridor wider than a quarter of the content is a form's.
    /// </summary>
    private static float? LineCorridor(IReadOnlyList<OxTextSpan> spans)
    {
        const float minGutter = 12.0f;
        const int minPerSide = 4;

        var order = Enumerable.Range(0, spans.Count).Where(i => !string.IsNullOrWhiteSpace(spans[i].Text)).ToList();
        OxSpanCompare.SortStable(order, (a, b) =>
        {
            int y = OxSpanCompare.SafeFloatCmp(spans[b].Bbox.Y, spans[a].Bbox.Y);
            return y != 0 ? y : OxSpanCompare.SafeFloatCmp(spans[a].Bbox.X, spans[b].Bbox.X);
        });
        int gridRows = 0;
        for (int i = 0; i < order.Count;)
        {
            float anchor = spans[order[i]].Bbox.Y;
            var line = new List<int> { order[i++] };
            while (i < order.Count && MathF.Abs(anchor - spans[order[i]].Bbox.Y) <= 0.5f) line.Add(order[i++]);
            OxSpanCompare.SortStable(line, (a, b) => OxSpanCompare.SafeFloatCmp(spans[a].Bbox.X, spans[b].Bbox.X));
            int gaps = 0;
            float right = float.NegativeInfinity;
            foreach (int index in line)
            {
                if (float.IsFinite(right) && spans[index].Bbox.Left - right >= minGutter) gaps++;
                right = MathF.Max(right, spans[index].Bbox.Right);
            }
            if (gaps >= 4 && ++gridRows >= 2) return null;
        }

        var extents = order.Select(i => (Left: spans[i].Bbox.Left, Right: spans[i].Bbox.Right))
            .Where(e => float.IsFinite(e.Left) && float.IsFinite(e.Right) && e.Right > e.Left).ToList();
        if (extents.Count < minPerSide * 2) return null;
        float width = extents.Max(e => e.Right) - extents.Min(e => e.Left);
        if (!(float.IsFinite(width) && width > 0.0f)) return null;
        extents.RemoveAll(e => !(e.Right - e.Left < width * 0.6f));
        if (extents.Count < minPerSide * 2) return null;

        extents.Sort((a, b) => OxSpanCompare.SafeFloatCmp(a.Left, b.Left));
        (float Left, float Right)? corridor = null;
        float cover = extents[0].Right;
        for (int i = 1; i < extents.Count; i++)
        {
            if (extents[i].Left - cover >= minGutter)
            {
                if (corridor is not null) return null;
                corridor = (cover, extents[i].Left);
            }
            cover = MathF.Max(cover, extents[i].Right);
        }
        if (corridor is not { } gap || gap.Right - gap.Left > width * 0.25f) return null;
        return extents.Count(e => e.Right <= gap.Left) >= minPerSide && extents.Count(e => e.Left >= gap.Right) >= minPerSide
            ? (gap.Left + gap.Right) / 2.0f
            : null;
    }

    // ── layout/region_classifier.rs ─────────────────────────────────────────────

    private sealed class Line
    {
        public float Top, Left, Right;
        public int Chars;
        public string Lead = "";
        public readonly List<(float Left, float Right)> Spans = new();
    }

    /// <summary>Prose, a reference list, a table column, a form or none of them (`classify_region`).</summary>
    internal static OxRegionClass Classify(IReadOnlyList<OxTextSpan> spans, List<int> indices)
    {
        if (indices.Count < 6) return OxRegionClass.Mixed;
        float width = indices.Max(i => spans[i].Bbox.Right) - indices.Min(i => spans[i].Bbox.Left);
        if (!(width > 10.0f)) return OxRegionClass.Mixed;

        var heights = indices.Select(i => MathF.Abs(spans[i].Bbox.Height)).Where(h => h > 0.0f).ToList();
        heights.Sort();
        float height = heights.Count == 0 ? 1.0f : MathF.Max(heights[heights.Count / 2], 1.0f);

        var lines = Lines(spans, indices, height);
        if (lines.Count < 6) return OxRegionClass.Mixed;

        int chars = 0, wide = 0, numbered = 0, form = 0;
        foreach (var line in lines)
        {
            chars += line.Chars;
            if (line.Right - line.Left >= width * 0.6f) wide++;
            if (StartsNumberedEntry(line.Lead)) numbered++;
            for (int i = 1; i < line.Spans.Count; i++)
                if (line.Spans[i].Left - line.Spans[i - 1].Right >= width * 0.25f) { form++; break; }
        }
        float count = lines.Count, meanChars = chars / count;
        if (meanChars < 10.0f) return OxRegionClass.Table;
        if (form / count >= 0.4f) return OxRegionClass.Form;
        if (meanChars > 12.0f && (numbered / count >= 0.3f || HasHangingIndent(lines, height))) return OxRegionClass.Reference;
        return meanChars > 20.0f && wide * 2 > lines.Count ? OxRegionClass.Prose : OxRegionClass.Mixed;
    }

    private static List<Line> Lines(IReadOnlyList<OxTextSpan> spans, List<int> indices, float height)
    {
        var order = new List<int>(indices);
        OxSpanCompare.SortStable(order, (a, b) =>
        {
            int y = OxSpanCompare.SafeFloatCmp(spans[a].Bbox.Top, spans[b].Bbox.Top);
            return y != 0 ? y : OxSpanCompare.SafeFloatCmp(spans[a].Bbox.Left, spans[b].Bbox.Left);
        });
        var lines = new List<Line>();
        foreach (int i in order)
        {
            var s = spans[i];
            if (lines.Count == 0 || !(MathF.Abs(s.Bbox.Top - lines[^1].Top) <= height * 0.6f))
                lines.Add(new Line { Top = s.Bbox.Top, Left = s.Bbox.Left, Right = s.Bbox.Right, Lead = s.Text });
            var line = lines[^1];
            if (line.Spans.Count > 0 && s.Bbox.Left < line.Spans[0].Left) line.Lead = s.Text;
            line.Left = MathF.Min(line.Left, s.Bbox.Left);
            line.Right = MathF.Max(line.Right, s.Bbox.Right);
            foreach (char c in s.Text) if (!char.IsWhiteSpace(c)) line.Chars++;
            line.Spans.Add((s.Bbox.Left, s.Bbox.Right));
        }
        foreach (var line in lines) OxSpanCompare.SortStable(line.Spans, (a, b) => OxSpanCompare.SafeFloatCmp(a.Left, b.Left));
        return lines;
    }

    private static bool StartsNumberedEntry(string text)
    {
        var lead = text.AsSpan().TrimStart();
        if (lead.Length == 0) return false;
        // The bracket alone is enough, as upstream has it: `[` opens a reference label.
        if (lead[0] == '[' || (lead[0] == '(' && lead.Length > 1 && char.IsAsciiDigit(lead[1]))) return true;
        int digits = 0;
        while (digits < Math.Min(lead.Length, 4) && char.IsAsciiDigit(lead[digits])) digits++;
        return digits is >= 1 and <= 3 && digits < lead.Length && (lead[digits] is '.' or ')');
    }

    private static bool HasHangingIndent(List<Line> lines, float height)
    {
        float margin = lines.Min(l => l.Left);
        int at = lines.Count(l => MathF.Abs(l.Left - margin) <= height * 0.5f);
        int indented = lines.Count(l => l.Left - margin >= height * 0.8f && l.Left - margin <= height * 5.0f);
        return at * 4 >= lines.Count && indented * 4 >= lines.Count;
    }
}
