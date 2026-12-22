// Ported from xberg-native-pdf `pipeline/reading_order/xycut.rs` (`group_lines`, `script_fills_gap`,
// `source_stepped_prose_lines`) and `pipeline/reading_order/xycut_legend.rs`.
using System;
using System.Collections.Generic;
using System.Linq;

namespace XRay.Content.Internal.PdfOxide.Layout;

internal static partial class OxReadingOrder
{
    private const float LineYTolerancePt = 1.0f;
    private const float MaxIntraLineGapEm = 1.0f;
    private const float ScriptFontRatio = 0.8f;
    private const float ScriptGapSlackPt = 1.0f;
    private const float ScriptVerticalToleranceEm = 1.0f;
    private const float ScriptGapRemainderEm = 0.75f;
    private const int MaxScriptsPerGap = 512;

    /// <summary>
    /// The region's lines, top to bottom and left to right: spans on one baseline with no gap wider than an em. With
    /// <paramref name="bridgeScripts"/> a gap that a subscript or superscript fills does not end the line.
    /// </summary>
    private static List<List<int>> GroupLines(IReadOnlyList<OxTextSpan> all, List<int> indices, bool bridgeScripts)
    {
        if (SourceSteppedProseLines(all, indices) is { } stepped) return stepped;
        var placed = new List<(float Y, float Left, int Index)>(indices.Count);
        foreach (int i in indices)
        {
            var box = all[i].Bbox;
            placed.Add((box.Y, box.Left, i));
        }
        OxSpanCompare.SortStable(placed, static (a, b) =>
        {
            int y = OxSpanCompare.SafeFloatCmp(b.Y, a.Y);
            return y != 0 ? y : OxSpanCompare.SafeFloatCmp(a.Left, b.Left);
        });
        var order = placed.ConvertAll(static p => p.Index);

        var lines = new List<List<int>>();
        List<int>? scripts = null;
        for (int from = 0; from < order.Count;)
        {
            float anchor = all[order[from]].Bbox.Y;
            int to = from + 1;
            while (to < order.Count && !(MathF.Abs(anchor - all[order[to]].Bbox.Y) > LineYTolerancePt)) to++;
            var bucket = order.GetRange(from, to - from);
            SortByLeft(all, bucket);
            from = to;

            var run = new List<int>();
            float runRight = float.MinValue;
            foreach (int i in bucket)
            {
                var s = all[i];
                if (run.Count > 0)
                {
                    var last = all[run[^1]];
                    float font = MathF.Max(last.FontSize, s.FontSize);
                    if (s.Bbox.Left - runRight > font * MaxIntraLineGapEm
                        && !(bridgeScripts && ScriptFillsGap(all, scripts ??= ScriptSizedSpans(all, order),
                            runRight, s.Bbox.Left, last.Bbox.Y, font)))
                    {
                        lines.Add(run);
                        run = new List<int>();
                        runRight = float.MinValue;
                    }
                }
                runRight = MathF.Max(runRight, s.Bbox.Right);
                run.Add(i);
            }
            if (run.Count > 0) lines.Add(run);
        }
        return lines;
    }

    /// <summary>Whether a span of the region is small enough beside its largest to be a script.</summary>
    private static bool HasScriptSizedSpans(IReadOnlyList<OxTextSpan> all, List<int> indices)
    {
        float largest = float.NegativeInfinity, smallest = float.PositiveInfinity;
        foreach (int i in indices)
        {
            float size = all[i].FontSize;
            largest = MathF.Max(largest, size);
            if (size > 0.0f) smallest = MathF.Min(smallest, size);
        }
        return !(smallest > largest * ScriptFontRatio);
    }

    // Keeps the order it is given, top to bottom, so a line's scripts are found by their height.
    private static List<int> ScriptSizedSpans(IReadOnlyList<OxTextSpan> all, List<int> topDown)
    {
        float largest = float.NegativeInfinity;
        foreach (int i in topDown) largest = MathF.Max(largest, all[i].FontSize);
        return topDown.Where(i => all[i].FontSize > 0.0f && all[i].FontSize <= largest * ScriptFontRatio).ToList();
    }

    private static bool ScriptFillsGap(
        IReadOnlyList<OxTextSpan> all, List<int> scripts, float start, float end, float baseline, float font)
    {
        float reach = font * ScriptVerticalToleranceEm;
        int lo = 0, hi = scripts.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (all[scripts[mid]].Bbox.Y > baseline + reach) lo = mid + 1;
            else hi = mid;
        }
        for (int at = lo; at < scripts.Count && at - lo < MaxScriptsPerGap; at++)
        {
            var s = all[scripts[at]];
            if (s.Bbox.Y < baseline - reach) break;
            if (s.FontSize <= font * ScriptFontRatio
                && s.Bbox.Left >= start - ScriptGapSlackPt && s.Bbox.Right <= end + ScriptGapSlackPt
                && end - start - s.Bbox.Width <= font * ScriptGapRemainderEm)
                return true;
        }
        return false;
    }

    // ── Prose whose baselines step within a line ────────────────────────────────

    private const int MinSteppedProseLines = 4;
    private const int MinProseWordsPerLine = 4;
    private const float MaxSteppedProseSlope = 0.05f;
    private const float SourceRowResetEm = 0.5f;

    /// <summary>
    /// The lines of plain prose drawn word by word on slightly rising or falling baselines, as a skewed scan's text
    /// layer has them, taken from the drawing order. Null for anything else.
    /// </summary>
    private static List<List<int>>? SourceSteppedProseLines(IReadOnlyList<OxTextSpan> all, List<int> indices)
    {
        if (indices.Count < MinSteppedProseLines * 2) return null;
        var first = all[indices[0]];
        foreach (int i in indices) if (!IsPlainProseSpan(all[i], first)) return null;

        var order = new List<int>(indices);
        order.Sort((a, b) => all[a].Sequence.CompareTo(all[b].Sequence));
        for (int k = 1; k < order.Count; k++)
            if (all[order[k - 1]].Sequence == all[order[k]].Sequence) return null;

        var lines = new List<List<int>>();
        foreach (int i in order)
        {
            if (lines.Count == 0 || !ProseRunContinues(all[lines[^1][0]], all[lines[^1][^1]], all[i])) lines.Add(new List<int>());
            lines[^1].Add(i);
        }
        return AreSteppedProseLines(all, lines) ? lines : null;
    }

    private static bool IsPlainProseSpan(OxTextSpan s, OxTextSpan first)
    {
        if (s.Text.Length == 0) return false;
        foreach (char c in s.Text) if (!char.IsAsciiLetter(c) && c != ' ') return false;
        return float.IsFinite(s.FontSize) && s.FontSize > 0.0f && s.FontSize == first.FontSize && s.FontName == first.FontName
            && s.FontWeight == OxFontWeight.Normal && !s.IsItalic && !s.IsMonospace && s.Color.Equals(first.Color)
            && s.TextRise == 0.0f && s.CharSpacing == 0.0f && s.WordSpacing == 0.0f && s.HorizontalScaling == 100.0f
            && s.RotationDegrees == 0.0f && s.Wmode == 0 && !s.RtlDrawLogical && !s.Mirrored
            && s.Mcid is null && Equals(s.McidScope, first.McidScope) && !s.OffsetSemantic && !s.SplitBoundaryBefore
            && s.HeadingLevel is null && s.ArtifactType is null
            && float.IsFinite(s.Bbox.X) && float.IsFinite(s.Bbox.Y)
            && float.IsFinite(s.Bbox.Width) && s.Bbox.Width > 0.0f && float.IsFinite(s.Bbox.Height) && s.Bbox.Height > 0.0f;
    }

    private static bool ProseRunContinues(OxTextSpan first, OxTextSpan previous, OxTextSpan current)
    {
        float dx = current.Bbox.X - first.Bbox.X;
        return current.Bbox.X > previous.Bbox.X && dx > 0.0f
            && MathF.Abs(current.Bbox.X - previous.Bbox.Right) <= first.FontSize * MaxIntraLineGapEm
            && MathF.Abs(current.Bbox.Y - first.Bbox.Y) <= MaxSteppedProseSlope * dx;
    }

    private static bool AreSteppedProseLines(IReadOnlyList<OxTextSpan> all, List<List<int>> lines)
    {
        if (lines.Count < MinSteppedProseLines) return false;
        var first = all[lines[0][0]];
        float halfEm = first.FontSize * SourceRowResetEm;
        int stepped = 0, columns = 1;
        for (int l = 0; l < lines.Count; l++)
        {
            var line = lines[l];
            var start = all[line[0]];
            if (line.Count < 2) return false;
            int words = 0;
            foreach (int i in line) words += all[i].Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            if (words < MinProseWordsPerLine) return false;
            if (MathF.Abs(all[line[^1]].Bbox.Y - start.Bbox.Y) > LineYTolerancePt) stepped++;
            if (l == 0) continue;

            // The next line starts below this one, or at the top of the second column.
            var previous = all[lines[l - 1][0]];
            if (MathF.Abs(start.Bbox.X - previous.Bbox.X) < halfEm)
            {
                if (!(previous.Bbox.Y - start.Bbox.Y > halfEm)) return false;
            }
            else if (start.Bbox.X > previous.Bbox.X + first.FontSize && MathF.Abs(start.Bbox.Y - first.Bbox.Y) < halfEm)
                columns++;
            else return false;
        }
        return stepped >= MinSteppedProseLines && columns <= 2;
    }

    // ── Bold runs that are one side of a two-track legend ───────────────────────

    private const int MaxBaselineSpans = 32;
    private const int MaxLegendRows = 16;

    /// <summary>
    /// A stack of short bold entries, each with one matching entry across the gutter on its own row: a legend read row
    /// by row, not a heading wrapped over several lines.
    /// </summary>
    private static bool IsPairedLegendRun(
        IReadOnlyList<OxTextSpan> all, List<int> topDown, List<int> run, float gutter, float bodySizeCeiling)
    {
        if (!float.IsFinite(gutter) || run.Count is < 2 or > MaxLegendRows) return false;
        var first = all[run[0]];
        float? track = null;
        float previousY = float.PositiveInfinity, previousRightY = float.PositiveInfinity;
        foreach (int index in run)
        {
            var left = all[index];
            float y = left.Bbox.Top;
            if (left.Bbox.Right > gutter || MathF.Abs(left.Bbox.Left - first.Bbox.Left) > LineYTolerancePt
                || left.FontName != first.FontName || left.FontSize != first.FontSize
                || previousY - y <= LineYTolerancePt || !IsLegendEntry(left, bodySizeCeiling))
                return false;
            if (ParallelEntry(all, topDown, left, gutter, bodySizeCeiling) is not { } right) return false;
            track ??= right.Bbox.Left;
            if (MathF.Abs(track.Value - right.Bbox.Left) > LineYTolerancePt
                || previousRightY - right.Bbox.Top <= LineYTolerancePt)
                return false;
            previousY = y;
            previousRightY = right.Bbox.Top;
        }
        return true;
    }

    private static OxTextSpan? ParallelEntry(
        IReadOnlyList<OxTextSpan> all, List<int> topDown, OxTextSpan left, float gutter, float bodySizeCeiling)
    {
        float y = left.Bbox.Top;
        int lo = 0, hi = topDown.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (OxSpanCompare.SafeFloatCmp(all[topDown[mid]].Bbox.Top, y + LineYTolerancePt) > 0) lo = mid + 1;
            else hi = mid;
        }
        OxTextSpan? match = null;
        for (int at = lo; at < topDown.Count; at++)
        {
            var right = all[topDown[at]];
            if (!(right.Bbox.Top >= y - LineYTolerancePt)) break;
            if (at - lo >= MaxBaselineSpans) return null;
            if (right.Bbox.Left < gutter || right.FontName != left.FontName || right.FontSize != left.FontSize
                || !Equals(right.McidScope, left.McidScope) || !IsLegendEntry(right, bodySizeCeiling))
                continue;
            if (match is not null) return null;
            match = right;
        }
        return match;
    }

    private static bool IsLegendEntry(OxTextSpan s, float bodySizeCeiling) =>
        s.Mcid is null && s.RotationDegrees == 0.0f && s.Wmode == 0 && !s.Mirrored
        && s.Bbox.Width > 0.0f && s.Bbox.Height > 0.0f && IsBold(s)
        && s.FontSize >= 0.0f && s.FontSize <= bodySizeCeiling
        && float.IsFinite(s.Bbox.X) && float.IsFinite(s.Bbox.Y) && float.IsFinite(s.Bbox.Width) && float.IsFinite(s.Bbox.Height)
        && !string.IsNullOrWhiteSpace(s.Text);
}
