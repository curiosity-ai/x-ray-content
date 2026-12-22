// Ported from xberg `crates/xberg/src/pdf/native/text.rs`
// (`reorder_dense_two_column_page` and its helpers) and
// `xberg-native-pdf/src/layout/column_tail.rs`.
//
// A dense two-column body (a full page of prose, not the guarded four-span sentence of the
// sparse repair) is never split by the ColumnAware XY-Cut on some documents, so the span-level
// assembler falls through to full-page-width Y order — welding left- and right-column lines at
// the same height into one element, mid-sentence. No downstream pass can repair that: the
// interleaving is baked into the element text by then.
//
// Not ported: `recover_split_crossed_by_many_lines`, which acts only on a page with a sheared
// span, and this port does not mark spans as sheared.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using XRay.Content.Core;
using XRay.Content.Internal.PdfOxide.Layout;

namespace XRay.Content.Internal.PdfOxide.Text;

internal static class OxDenseColumns
{
    private const float MinContentWidthPts = 200.0f;
    // 2%, not 3%. On A4 (595pt) with columns at x=37.6 and x=306.6, symmetric margins put
    // the left column's right edge at 288.4, so the real gutter is ~18.2pt — against a 3%
    // threshold of 17.85pt that is a 0.35pt margin. 2% gives 11.9pt, still far above the
    // intra-line word spacing (~3-5pt at a 10pt font) this must not mistake for a gutter.
    private const float MinGutterFraction = 0.02f;
    private const float MinGutterPts = 10.0f;
    /// <summary>A wider gap is a margin or a table's, not the space between two columns.</summary>
    private const float MaxGutterFraction = 0.25f;
    private const int MinSpansPerSide = 6;
    private const float MaxSnapSpanFraction = 0.06f;
    private const float SnapXTolerancePts = 1.0f;
    private const int MaxSnapPasses = 4;
    // A full-width furniture span (running header/footer, full-width title) spans nearly the
    // whole printable width regardless of the columns beneath it, whereas a genuine column is
    // bounded by the page margins AND the gutter and can never reach much past ~45% of the
    // page width. 0.55 sits well clear of both.
    private const float FurnitureFraction = 0.55f;
    private const float NoWidthFurniture = float.PositiveInfinity;
    // A single line with a coincidentally wide internal gap (heavy justification, a dotted
    // table-of-contents leader) must not be read as a real gutter on a single-column page.
    private const int MinSplitLines = MinSpansPerSide;
    private const float MaxRedirectDistanceFraction = 0.25f;
    private const int MaxGutterCrossingLines = 1;
    private const float RecoveryStartStepPts = 2.0f;
    private const int MaxRecoveryStarts = 4096;
    private const float MaxOutOfBandDisagreementFraction = 0.08f;
    private const float MaxCrossGutterRowPairingFraction = 0.5f;
    private const float MinPanelValueNumericFraction = 0.8f;
    private const float MaxPanelLabelNumericFraction = 0.2f;
    private const int MinPanelSplitColumns = 4;
    private const int MinColumnsPerPanel = 2;
    private const float MinGridRowAlignmentFraction = 0.4f;
    private const int MinGridRowGapCount = 4;
    private const int MinGridColumnsForCellGapVotes = 2;
    private const int MinTableRowInternalGapCount = 2;
    private const int MinAlignedNarrowGutterLines = 3;
    private const float MinNarrowGutterColumnFraction = 0.35f;
    /// <summary>XYCutStrategy::DEFAULT_MIN_VALLEY_WIDTH: a wider gutter the XY-cut saw and declined.</summary>
    private const float XyCutMinValleyWidth = 15.0f;
    private const float StoryBreakMinStepEm = 4.0f;
    private const float StoryEdgeEm = 2.0f;
    private const int MinNumericTableRowsAtSplit = 3;
    private const float MaxTableLabelCellEm = 8.0f;
    private const float ColumnSetTailExtraStepEm = 0.25f;
    /// <summary>Two spans on one visual line differ in y only by sub-point noise.</summary>
    internal const float LineYTolerancePts = 0.5f;

    /// <summary>
    /// The port's own bound: the corridor searches compare every span edge with every line, so
    /// a page of more spans than any two-column body has keeps the order it came in.
    /// </summary>
    private const int MaxSpans = 8000;

    // ── Lines (column_tail.rs) ──────────────────────────────────────────────────

    /// <summary>Every span index top-to-bottom, then left-to-right.</summary>
    internal static List<int> SortedTopToBottom(List<OxTextSpan> spans)
    {
        var order = Enumerable.Range(0, spans.Count).ToList();
        SortTopToBottom(spans, order);
        return order;
    }

    private static void SortTopToBottom(List<OxTextSpan> spans, List<int> order) =>
        OxSpanCompare.SortStable(order, (a, b) =>
        {
            int cmp = OxSpanCompare.SafeFloatCmp(spans[b].Bbox.Y, spans[a].Bbox.Y);
            return cmp != 0 ? cmp : OxSpanCompare.SafeFloatCmp(spans[a].Bbox.X, spans[b].Bbox.X);
        });

    /// <summary>
    /// Bucket a top-to-bottom-sorted order into visual lines, each left to right. A line is
    /// anchored on its topmost span, so gradual y-drift can never chain unrelated lines.
    /// </summary>
    internal static List<List<int>> GroupIntoLines(
        List<OxTextSpan> spans, IEnumerable<int> order, float yTolerance = LineYTolerancePts)
    {
        var lines = new List<List<int>>();
        float anchorY = float.NaN;
        foreach (int index in order)
        {
            float y = spans[index].Bbox.Y;
            if (lines.Count == 0 || MathF.Abs(anchorY - y) > yTolerance)
            {
                anchorY = y;
                lines.Add(new List<int>());
            }
            lines[^1].Add(index);
        }
        foreach (var line in lines)
            OxSpanCompare.SortStable(line, (a, b) => OxSpanCompare.SafeFloatCmp(spans[a].Bbox.X, spans[b].Bbox.X));
        return lines;
    }

    private static float TypeSizeOf(List<OxTextSpan> spans, List<int> line)
    {
        float largest = 0.0f;
        foreach (int index in line)
        {
            var span = spans[index];
            float size = float.IsFinite(span.FontSize) && span.FontSize > 0.0f ? span.FontSize : span.Bbox.Height;
            if (float.IsFinite(size)) largest = MathF.Max(largest, size);
        }
        return largest;
    }

    /// <summary>A line reduced to which side of the gutter it has ink on.</summary>
    private readonly record struct ColumnLine(float Y, float Size, bool LeftInk, bool RightInk);

    private static ColumnLine? ColumnLineOf(List<OxTextSpan> spans, List<int> line, float splitX)
    {
        bool left = false, right = false;
        foreach (int index in line)
        {
            if (!HasInk(spans[index])) continue;
            if (spans[index].Bbox.X < splitX) left = true;
            else right = true;
        }
        return left || right ? new ColumnLine(spans[line[0]].Bbox.Y, TypeSizeOf(spans, line), left, right) : null;
    }

    /// <summary>
    /// Whether a line on one side only, further below its column than any step inside that
    /// column, closes the pair rather than continuing it: a footnote or folio under two columns.
    /// </summary>
    private static bool ClosesColumnSet(List<ColumnLine> above, ColumnLine tail)
    {
        if (tail.LeftInk == tail.RightInk) return false;
        bool left = tail.LeftInk;
        if (above.Any(line => !(line.Y > tail.Y))) return false;

        float? otherTop = null;
        foreach (var line in above)
            if (left ? line.RightInk : line.LeftInk) otherTop = otherTop is { } top ? MathF.Max(top, line.Y) : line.Y;
        if (otherTop is not { } limit) return false;

        var column = above.Where(line => (left ? line.LeftInk : line.RightInk) && line.Y <= limit + line.Size).ToList();
        if (column.Count < 2) return false;

        float largestStep = float.NegativeInfinity;
        for (int i = 1; i < column.Count; i++) largestStep = MathF.Max(largestStep, column[i - 1].Y - column[i].Y);
        float step = column[^1].Y - tail.Y;
        return tail.Size > 0.0f && float.IsFinite(step) && step > largestStep + ColumnSetTailExtraStepEm * tail.Size;
    }

    // ── Gaps in one line ────────────────────────────────────────────────────────

    internal static bool HasInk(OxTextSpan span) => !string.IsNullOrWhiteSpace(span.Text);

    private static bool HasWidthFurniture(List<OxTextSpan> spans, List<int> line, float furnitureWidth)
    {
        foreach (int index in line)
            if (spans[index].Bbox.Width >= furnitureWidth) return true;
        return false;
    }

    /// <summary>
    /// The gaps of at least <paramref name="minGutter"/> between a line's inked spans. Lines
    /// are sorted by x already; tracking the rightmost edge so far keeps a span nested inside
    /// an earlier one from starting a gap.
    /// </summary>
    private static IEnumerable<(float Left, float Right)> InkGaps(List<OxTextSpan> spans, List<int> line, float minGutter)
    {
        bool any = false;
        float runningRight = 0.0f;
        foreach (int index in line)
        {
            var span = spans[index];
            if (!HasInk(span)) continue;
            if (any && span.Bbox.Left - runningRight >= minGutter) yield return (runningRight, span.Bbox.Left);
            runningRight = any ? MathF.Max(runningRight, span.Bbox.Right) : span.Bbox.Right;
            any = true;
        }
    }

    /// <summary>The widest gap of the line, or null when it is not a gutter's width.</summary>
    private static (float Left, float Right)? WidestGap(List<OxTextSpan> spans, List<int> line)
    {
        (float Left, float Right)? widest = null;
        float runningRight = spans[line[0]].Bbox.Right;
        for (int i = 1; i < line.Count; i++)
        {
            var bbox = spans[line[i]].Bbox;
            if (widest is not { } best || bbox.Left - runningRight > best.Right - best.Left)
                widest = (runningRight, bbox.Left);
            runningRight = MathF.Max(runningRight, bbox.Right);
        }
        return widest;
    }

    private static bool HasGridRowGaps(List<OxTextSpan> spans, List<int> line, float minGutter) =>
        InkGaps(spans, line, minGutter).Take(MinGridRowGapCount).Count() == MinGridRowGapCount;

    /// <summary>Whether the line is a table row with one of its several gaps at <paramref name="x"/>.</summary>
    private static bool HasInternalGapAt(List<OxTextSpan> spans, List<int> line, float minGutter, float x)
    {
        int count = 0;
        bool inGap = false;
        foreach (var (left, right) in InkGaps(spans, line, minGutter))
        {
            count++;
            inGap |= x >= left && x <= right;
        }
        return count >= MinTableRowInternalGapCount && inGap;
    }

    private static bool Crosses(List<OxTextSpan> spans, List<int> line, float x)
    {
        foreach (int index in line)
        {
            var span = spans[index];
            if (span.Bbox.Left < x && span.Bbox.Right > x && HasInk(span)) return true;
        }
        return false;
    }

    private static List<List<int>> BodyLines(List<OxTextSpan> spans, List<List<int>> lines, float furnitureWidth) =>
        lines.Where(line => !HasWidthFurniture(spans, line, furnitureWidth)).ToList();

    private static int LinesCrossing(List<OxTextSpan> spans, List<List<int>> bodyLines, float x)
    {
        Cancel.ThrowIfRequested();
        int count = 0;
        foreach (var line in bodyLines)
            if (Crosses(spans, line, x)) count++;
        return count;
    }

    // ── Where the gutter is ─────────────────────────────────────────────────────

    /// <summary>
    /// A justified pair of columns can leave less than the usual gutter; it counts when several
    /// lines leave the same narrow gap far enough from the margin.
    /// </summary>
    private static (float Left, float Right)? NarrowJustifiedGutter(
        List<OxTextSpan> spans, List<int> line, float minGutter, float pageWidth)
    {
        if (WidestGap(spans, line) is not { } gap) return null;
        float width = gap.Right - gap.Left;
        return width >= MinGutterPts && width < minGutter
            && gap.Left - spans[line[0]].Bbox.Left >= pageWidth * MinNarrowGutterColumnFraction ? gap : null;
    }

    private static bool VoteIsAGridCellGap(List<OxTextSpan> spans, List<int> line, List<float> columns, float midpoint) =>
        columns.Count >= MinGridColumnsForCellGapVotes
        && midpoint > columns[0] && midpoint < columns[^1]
        && RowFollowsColumnGrid(spans, line, columns);

    /// <summary>
    /// The gutter's x from independent per-line evidence. Because the check is per line, a
    /// furniture line elsewhere on the page can never corrupt another line's evidence; rows of a
    /// table are left out, whose cell gaps would otherwise vote.
    /// </summary>
    private static float? DetectSplitX(List<OxTextSpan> spans, List<List<int>> lines, float pageWidth)
    {
        float minGutter = MinGutter(pageWidth);
        float maxGutter = pageWidth * MaxGutterFraction;

        var gridRows = new List<List<int>>();
        var voters = new List<List<int>>();
        foreach (var line in BodyLines(spans, lines, pageWidth * FurnitureFraction))
        {
            if (!line.Exists(index => HasInk(spans[index]))) continue;
            (HasGridRowGaps(spans, line, minGutter) ? gridRows : voters).Add(line);
        }
        var gridColumns = StrongColumnEdges(spans, gridRows);

        var midpoints = new List<float>();
        var narrow = new List<(float Left, float Right)>();
        foreach (var line in voters)
        {
            if (WidestGap(spans, line) is { } gap && gap.Right > gap.Left
                && gap.Right - gap.Left >= minGutter && gap.Right - gap.Left <= maxGutter
                && !VoteIsAGridCellGap(spans, line, gridColumns, (gap.Left + gap.Right) / 2.0f))
                midpoints.Add((gap.Left + gap.Right) / 2.0f);

            if (NarrowJustifiedGutter(spans, line, minGutter, pageWidth) is { } small
                && !VoteIsAGridCellGap(spans, line, gridColumns, (small.Left + small.Right) / 2.0f))
                narrow.Add(small);
        }
        foreach (var gap in narrow)
        {
            int aligned = narrow.Count(other => MathF.Abs(gap.Left - other.Left) <= SnapXTolerancePts
                && MathF.Abs(gap.Right - other.Right) <= SnapXTolerancePts);
            if (aligned >= MinAlignedNarrowGutterLines) midpoints.Add((gap.Left + gap.Right) / 2.0f);
        }
        if (midpoints.Count < MinSplitLines) return SoleWhitespaceGutter(spans, lines, pageWidth);

        OxSpanCompare.SortStable(midpoints, OxSpanCompare.SafeFloatCmp);
        int mid = midpoints.Count / 2;
        float median = midpoints.Count % 2 == 0 ? (midpoints[mid - 1] + midpoints[mid]) / 2.0f : midpoints[mid];
        float reach = pageWidth * MaxRedirectDistanceFraction;
        return midpoints.Count(vote => MathF.Abs(vote - median) <= reach) < MinSplitLines
            ? SoleWhitespaceGutter(spans, lines, pageWidth)
            : median;
    }

    private static float MinGutter(float pageWidth) => MathF.Max(pageWidth * MinGutterFraction, MinGutterPts);

    /// <summary>
    /// Columns whose lines are not level with each other leave no per-line gap at all; one
    /// empty corridor between two column-shaped regions then stands for the gutter.
    /// </summary>
    private static float? SoleWhitespaceGutter(List<OxTextSpan> spans, List<List<int>> lines, float pageWidth)
    {
        float minGutter = MinGutter(pageWidth), maxGutter = pageWidth * MaxGutterFraction;
        float maxLabelWidth = pageWidth * MaxSnapSpanFraction;

        List<(float Left, float Right)> Qualifying(List<List<int>> among, float furnitureWidth) =>
            WhitespaceCorridors(spans, BodyLines(spans, among, furnitureWidth), minGutter)
                .Where(corridor => corridor.Right - corridor.Left <= maxGutter
                    && BothSidesFillColumnRows(spans, among, (corridor.Left + corridor.Right) / 2.0f)
                    && !IsHangingLabelIndent(spans, among, maxLabelWidth, corridor)
                    && BothSidesAreColumns(spans, among, (corridor.Left + corridor.Right) / 2.0f))
                .ToList();
        List<(float Left, float Right)> CorridorsOf(List<List<int>> among)
        {
            var corridors = Qualifying(among, NoWidthFurniture);
            return corridors.Count > 0 ? corridors : Qualifying(among, pageWidth * FurnitureFraction);
        }

        var whole = CorridorsOf(lines);
        if (whole.Count == 1)
            return whole[0].Right - whole[0].Left < XyCutMinValleyWidth ? (whole[0].Left + whole[0].Right) / 2.0f : null;
        if (whole.Count > 1) return null;

        // Something above the columns may cross them: ask the lower half alone.
        var lower = CorridorsOf(lines.GetRange(lines.Count / 2, lines.Count - lines.Count / 2));
        return lower.Count == 1 ? (lower[0].Left + lower[0].Right) / 2.0f : null;
    }

    /// <summary>
    /// A numbered list's labels can straddle the split. Many labels starting at one x mean the
    /// column starts there.
    /// </summary>
    private static float SnapLeftOfHangingLabels(
        List<OxTextSpan> spans, List<List<int>> lines, float pageWidth, float splitX)
    {
        float maxSnapWidth = pageWidth * MaxSnapSpanFraction, minGutter = MinGutter(pageWidth);
        for (int pass = 0; pass < MaxSnapPasses; pass++)
        {
            var leftEdges = new List<float>();
            foreach (var line in lines)
            {
                if (HasGridRowGaps(spans, line, minGutter)) continue;
                float least = float.PositiveInfinity;
                foreach (int index in line)
                {
                    var bbox = spans[index].Bbox;
                    if (bbox.Width > 0.0f && bbox.Width <= maxSnapWidth && bbox.Left < splitX && bbox.Right > splitX)
                        least = MathF.Min(least, bbox.Left);
                }
                if (float.IsFinite(least)) leftEdges.Add(least);
            }
            if (FirstAlignedEdge(leftEdges) is not { } edge) break;
            splitX = edge;
        }
        return splitX;
    }

    /// <summary>The first x at which enough of the edges line up, or null.</summary>
    private static float? FirstAlignedEdge(List<float> edges)
    {
        OxSpanCompare.SortStable(edges, OxSpanCompare.SafeFloatCmp);
        for (int start = 0; start + MinSplitLines <= edges.Count; start++)
            if (edges[start + MinSplitLines - 1] - edges[start] <= SnapXTolerancePts) return edges[start];
        return null;
    }

    /// <summary>Move the split inside the gaps that already hold it to where fewest lines cross it.</summary>
    private static float SlideAlongItsGutter(
        List<OxTextSpan> spans, List<List<int>> bodyLines, CrossingCounts crossings, float minGutter, float splitX)
    {
        int crossingNow = crossings.At(splitX);
        if (crossingNow == 0) return splitX;

        float low = float.NegativeInfinity, high = float.PositiveInfinity;
        int holding = 0;
        Cancel.ThrowIfRequested();
        foreach (var line in bodyLines)
        {
            foreach (var (left, right) in InkGaps(spans, line, minGutter))
            {
                if (splitX < left || splitX > right) continue;
                holding++;
                low = MathF.Max(low, left);
                high = MathF.Min(high, right);
                break;
            }
        }
        if (holding < MinSplitLines || high <= low) return splitX;

        var edges = new List<float> { low, high };
        foreach (var line in bodyLines)
            foreach (int index in line)
            {
                if (!HasInk(spans[index])) continue;
                var bbox = spans[index].Bbox;
                if (bbox.Left > low && bbox.Left < high) edges.Add(bbox.Left);
                if (bbox.Right > low && bbox.Right < high) edges.Add(bbox.Right);
            }
        edges = edges.Distinct().Order().ToList();

        (int Count, float Width, float Mid)? best = null;
        for (int i = 1; i < edges.Count; i++)
        {
            float mid = (edges[i - 1] + edges[i]) / 2.0f, width = edges[i] - edges[i - 1];
            int count = crossings.At(mid);
            if (best is not { } b || count < b.Count || (count == b.Count && width > b.Width)) best = (count, width, mid);
        }
        return best is { } found && found.Count < crossingNow ? found.Mid : splitX;
    }

    /// <summary>How many lines have ink across a given x, answered without walking the lines again.</summary>
    private sealed class CrossingCounts
    {
        private readonly List<float> _starts = new(), _ends = new();

        public CrossingCounts(List<OxTextSpan> spans, List<List<int>> bodyLines)
        {
            foreach (var line in bodyLines)
            {
                float start = 0f, end = float.NegativeInfinity;
                foreach (int index in line.OrderBy(index => spans[index].Bbox.Left))
                {
                    var span = spans[index];
                    if (!HasInk(span) || !(span.Bbox.Right > span.Bbox.Left)) continue;
                    // Two boxes that only touch leave a point no ink crosses.
                    if (span.Bbox.Left < end) end = MathF.Max(end, span.Bbox.Right);
                    else
                    {
                        Close();
                        (start, end) = (span.Bbox.Left, span.Bbox.Right);
                    }
                }
                Close();

                void Close()
                {
                    if (float.IsNegativeInfinity(end)) return;
                    _starts.Add(start);
                    _ends.Add(end);
                }
            }
            _starts.Sort();
            _ends.Sort();
        }

        public int At(float x) => Count(_starts, x, false) - Count(_ends, x, true);

        private static int Count(List<float> sorted, float x, bool inclusive)
        {
            int low = 0, high = sorted.Count;
            while (low < high)
            {
                int mid = (low + high) / 2;
                if (sorted[mid] < x || (inclusive && sorted[mid] == x)) low = mid + 1; else high = mid;
            }
            return low;
        }
    }

    /// <summary>
    /// On a page that holds slanted text, whose measured width can shift the votes for the split, a split that many
    /// lines cross sits inside a column. Try the slide from every point within reach and take the stretch the fewest
    /// lines cross, nearest first, when both its sides read as columns
    /// (<c>recover_split_crossed_by_many_lines</c>).
    /// </summary>
    internal static float RecoverSplitInsideAColumn(
        List<OxTextSpan> spans, List<List<int>> lines, float pageWidth, float splitX)
    {
        if (!spans.Exists(span => span.Sheared)) return splitX;
        float minGutter = MinGutter(pageWidth);
        var bodyLines = BodyLines(spans, lines, pageWidth * FurnitureFraction);
        var crossings = new CrossingCounts(spans, bodyLines);
        if (crossings.At(splitX) < MinSplitLines) return splitX;
        float reach = pageWidth * MaxRedirectDistanceFraction, first = splitX - reach;
        float steps = MathF.Floor((splitX + reach - first) / RecoveryStartStepPts);
        if (!(steps < MaxRecoveryStarts)) return splitX;

        (int Count, float Distance, float X)? best = null;
        var notColumns = new HashSet<float>();
        float previous = float.NegativeInfinity;
        for (int i = 0; i <= (int)steps; i++)
        {
            float start = first + i * RecoveryStartStepPts;
            // Coordinates too large for the step to move the start.
            if (start <= previous) return splitX;
            previous = start;

            float slid = SlideAlongItsGutter(spans, bodyLines, crossings, minGutter, start);
            float distance = MathF.Abs(slid - splitX);
            if (slid == start || !(distance <= reach) || notColumns.Contains(slid)) continue;
            int count = crossings.At(slid);
            if (count > MaxGutterCrossingLines) continue;
            if (best is { } b && (count > b.Count || (count == b.Count && distance >= b.Distance))) continue;
            if (BothSidesAreColumns(spans, bodyLines, slid)) best = (count, distance, slid);
            else notColumns.Add(slid);
        }
        return best?.X ?? splitX;
    }

    /// <summary>
    /// A split that cuts through words, or that sits in the cell gap of a table, is not the
    /// gutter. Look for the widest corridor within reach that separates two columns.
    /// </summary>
    private static float RedirectOutOfContent(
        List<OxTextSpan> spans, List<List<int>> lines, float pageWidth, float splitX)
    {
        float furnitureWidth = pageWidth * FurnitureFraction, minGutter = MinGutter(pageWidth);
        var bodyLines = BodyLines(spans, lines, furnitureWidth);
        splitX = SlideAlongItsGutter(spans, bodyLines, new CrossingCounts(spans, bodyLines), minGutter, splitX);
        splitX = RecoverSplitInsideAColumn(spans, lines, pageWidth, splitX);

        bool cutsASpan = spans.Exists(span => span.Bbox.Left < splitX && span.Bbox.Right > splitX);
        bool insideATableGap = bodyLines.Count(line => HasInternalGapAt(spans, line, minGutter, splitX)) >= MinSplitLines;
        if (!cutsASpan && !insideATableGap) return splitX;

        var band = BandAroundTableGap(spans, lines, furnitureWidth, minGutter, splitX);
        if (band is not null)
        {
            // A split only the table disputes stands for the rest of the page.
            var inBand = new HashSet<List<int>>(band, ReferenceEqualityComparer.Instance);
            int outside = 0, disagreeing = 0;
            foreach (var line in bodyLines)
            {
                if (inBand.Contains(line)) continue;
                outside++;
                if (Crosses(spans, line, splitX) || HasInternalGapAt(spans, line, minGutter, splitX)) disagreeing++;
            }
            if (outside >= MinSplitLines && disagreeing < MinSplitLines
                && disagreeing <= outside * MaxOutOfBandDisagreementFraction)
                return splitX;
        }

        var search = band ?? lines;
        var searchBody = BodyLines(spans, search, furnitureWidth);
        float maxDistance = pageWidth * MaxRedirectDistanceFraction, maxLabelWidth = pageWidth * MaxSnapSpanFraction;
        bool Qualifies((float Left, float Right) corridor) =>
            !IsHangingLabelIndent(spans, search, maxLabelWidth, corridor)
            && BothSidesAreColumns(spans, searchBody, (corridor.Left + corridor.Right) / 2.0f);
        float? WidestWithinReach(IEnumerable<(float Left, float Right)> corridors)
        {
            (float Left, float Right)? widest = null;
            foreach (var corridor in corridors)
                if (widest is not { } w || corridor.Right - corridor.Left >= w.Right - w.Left) widest = corridor;
            return widest is { } found && MathF.Abs((found.Left + found.Right) / 2.0f - splitX) <= maxDistance
                ? (found.Left + found.Right) / 2.0f : null;
        }

        var empty = WhitespaceCorridors(spans, searchBody, minGutter)
            .Where(corridor => BothSidesFillColumnRows(spans, searchBody, (corridor.Left + corridor.Right) / 2.0f)
                && Qualifies(corridor));
        if (WidestWithinReach(empty) is { } candidate) return candidate;
        if (!insideATableGap && LinesCrossing(spans, searchBody, splitX) < MinSplitLines) return splitX;

        return WidestWithinReach(LowOccupancyCorridors(spans, searchBody, minGutter).Where(Qualifies)) ?? splitX;
    }

    /// <summary>The part of the page between two boundary lines with the most table rows at the split.</summary>
    private static List<List<int>>? BandAroundTableGap(
        List<OxTextSpan> spans, List<List<int>> lines, float furnitureWidth, float minGutter, float splitX)
    {
        List<List<int>>? best = null;
        int bestPopulation = 0;
        var band = new List<List<int>>();
        int population = 0;
        void Close()
        {
            if (best is null || population >= bestPopulation) (best, bestPopulation) = (band, population);
        }
        foreach (var line in lines)
        {
            band.Add(line);
            if (LineIsBoundary(spans, line, furnitureWidth, splitX))
            {
                Close();
                band = new List<List<int>> { line };
                population = 0;
            }
            else if (HasInternalGapAt(spans, line, minGutter, splitX))
            {
                population++;
            }
        }
        Close();
        return bestPopulation >= MinSplitLines ? best : null;
    }

    private static bool BothSidesAreColumns(List<OxTextSpan> spans, List<List<int>> bodyLines, float x)
    {
        Cancel.ThrowIfRequested();
        var indices = bodyLines.SelectMany(line => line).Where(index => HasInk(spans[index])).ToList();
        bool left = IsColumn(spans, indices.Where(index => spans[index].Bbox.X < x).ToList());
        bool right = IsColumn(spans, indices.Where(index => !(spans[index].Bbox.X < x)).ToList());
        if (left && right) return true;
        return (left || right) && CrossGutterRowPairing(spans, indices, x) <= MaxCrossGutterRowPairingFraction;
    }

    private static bool IsColumn(List<OxTextSpan> spans, List<int> indices) =>
        OxPageAssembler.RegionClassifier.IsReorderableColumn(OxPageAssembler.RegionClassifier.Classify(spans, indices));

    private static bool BothSidesFillColumnRows(List<OxTextSpan> spans, List<List<int>> bodyLines, float x)
    {
        int left = 0, right = 0;
        foreach (var line in bodyLines)
        {
            if (line.Exists(index => spans[index].Bbox.X < x && HasInk(spans[index]))) left++;
            if (line.Exists(index => !(spans[index].Bbox.X < x) && HasInk(spans[index]))) right++;
        }
        return left >= MinSpansPerSide && right >= MinSpansPerSide;
    }

    /// <summary>The empty vertical strips no inked span enters.</summary>
    private static List<(float Left, float Right)> WhitespaceCorridors(
        List<OxTextSpan> spans, List<List<int>> bodyLines, float minGutter)
    {
        var extents = bodyLines.SelectMany(line => line)
            .Where(index => HasInk(spans[index]) && float.IsFinite(spans[index].Bbox.Left) && float.IsFinite(spans[index].Bbox.Right))
            .Select(index => (spans[index].Bbox.Left, spans[index].Bbox.Right))
            .OrderBy(extent => extent.Left)
            .ToList();
        var corridors = new List<(float, float)>();
        if (extents.Count == 0) return corridors;

        float runningRight = extents[0].Right;
        foreach (var (left, right) in extents)
        {
            if (left - runningRight >= minGutter) corridors.Add((runningRight, left));
            runningRight = MathF.Max(runningRight, right);
        }
        return corridors;
    }

    /// <summary>The vertical strips at most <see cref="MaxGutterCrossingLines"/> lines enter.</summary>
    private static List<(float Left, float Right)> LowOccupancyCorridors(
        List<OxTextSpan> spans, List<List<int>> bodyLines, float minGutter)
    {
        var extents = new List<(float Left, float Right, int Line)>();
        for (int at = 0; at < bodyLines.Count; at++)
            foreach (int index in bodyLines[at])
            {
                var bbox = spans[index].Bbox;
                if (HasInk(spans[index]) && float.IsFinite(bbox.Left) && float.IsFinite(bbox.Right) && bbox.Right > bbox.Left)
                    extents.Add((bbox.Left, bbox.Right, at));
            }
        var corridors = new List<(float, float)>();
        if (extents.Count == 0) return corridors;

        var edges = extents.SelectMany(extent => new[] { extent.Left, extent.Right }).Distinct().Order().ToList();
        // One sweep over the edges: a run enters at its left edge and leaves at its right one.
        extents.Sort((a, b) => a.Left.CompareTo(b.Left));
        var leaving = extents.ConvertAll(extent => (extent.Right, extent.Line));
        leaving.Sort((a, b) => a.Right.CompareTo(b.Right));
        var runsOfLine = new int[bodyLines.Count];
        int entered = 0, left = 0, crossing = 0;
        float? open = null;
        for (int i = 1; i < edges.Count; i++)
        {
            Cancel.Every(i, 0xFF);
            float lo = edges[i - 1], hi = edges[i];
            for (; entered < extents.Count && extents[entered].Left < hi; entered++)
                if (runsOfLine[extents[entered].Line]++ == 0) crossing++;
            for (; left < leaving.Count && leaving[left].Right <= lo; left++)
                if (--runsOfLine[leaving[left].Line] == 0) crossing--;

            if (crossing <= MaxGutterCrossingLines)
            {
                open ??= lo;
            }
            else if (open is { } start)
            {
                open = null;
                if (lo - start >= minGutter) corridors.Add((start, lo));
            }
        }
        if (open is { } last && edges[^1] - last >= minGutter) corridors.Add((last, edges[^1]));
        return corridors;
    }

    /// <summary>Whether the corridor is only the indent between list labels and their text.</summary>
    private static bool IsHangingLabelIndent(
        List<OxTextSpan> spans, List<List<int>> lines, float maxLabelWidth, (float Left, float Right) corridor)
    {
        var leftEdges = new List<float>();
        foreach (var line in lines)
        {
            if (!line.Exists(index => HasInk(spans[index]) && spans[index].Bbox.Left >= corridor.Right)) continue;
            float least = float.PositiveInfinity;
            foreach (int index in line)
            {
                var bbox = spans[index].Bbox;
                if (bbox.Width > 0.0f && bbox.Width <= maxLabelWidth
                    && bbox.Right <= corridor.Left + SnapXTolerancePts && bbox.Right >= corridor.Left - maxLabelWidth)
                    least = MathF.Min(least, bbox.Left);
            }
            if (float.IsFinite(least)) leftEdges.Add(least);
        }
        return FirstAlignedEdge(leftEdges) is not null;
    }

    // ── Bands ───────────────────────────────────────────────────────────────────

    /// <summary>A page region in document order; a boundary is a single line emitted where it sits.</summary>
    private readonly record struct Band(List<int> Indices, bool IsBoundary);

    /// <summary>Whether the line separates two bands: full-width, or straddling the gutter.</summary>
    private static bool LineIsBoundary(List<OxTextSpan> spans, List<int> line, float furnitureWidth, float splitX)
    {
        foreach (int index in line)
        {
            var bbox = spans[index].Bbox;
            if (bbox.Width >= furnitureWidth || (bbox.Left < splitX && bbox.Right > splitX)) return true;
        }
        return false;
    }

    private static List<Band> BuildBands(List<OxTextSpan> spans, List<List<int>> lines, float splitX)
    {
        var bands = new List<Band>();
        var current = new List<int>();
        int? lastInked = null;
        int bandStart = 0;
        for (int at = 0; at < lines.Count; at++)
        {
            Cancel.Every(at, 0xFF);
            var line = lines[at];
            bool inked = line.Exists(index => HasInk(spans[index]));
            bool boundary = LineIsBoundary(spans, line, NoWidthFurniture, splitX)
                || (inked && ClosesBand(spans, lines, bandStart, at, splitX));
            if (!boundary)
            {
                if (inked && lastInked is { } above && OpensStory(spans, lines, above, at, splitX)
                    && CanReorderAlone(spans, current, splitX))
                {
                    bands.Add(new Band(current, IsBoundary: false));
                    current = new List<int>();
                    bandStart = at;
                }
                current.AddRange(line);
            }
            else
            {
                if (current.Count > 0) bands.Add(new Band(current, IsBoundary: false));
                current = new List<int>();
                bandStart = at + 1;
                bands.Add(new Band(new List<int>(line), IsBoundary: true));
            }
            if (inked) lastInked = at;
        }
        if (current.Count > 0) bands.Add(new Band(current, IsBoundary: false));
        return MergeStarvedStories(spans, bands, splitX);
    }

    /// <summary>Whether the band's last line belongs under both columns rather than to one.</summary>
    private static bool ClosesBand(List<OxTextSpan> spans, List<List<int>> lines, int bandStart, int index, float splitX)
    {
        for (int at = index + 1; at < lines.Count && !LineIsBoundary(spans, lines[at], NoWidthFurniture, splitX); at++)
            if (lines[at].Exists(span => HasInk(spans[span]))) return false;
        if (ColumnLineOf(spans, lines[index], splitX) is not { } tail) return false;

        var above = new List<ColumnLine>();
        for (int at = bandStart; at < index; at++)
            if (ColumnLineOf(spans, lines[at], splitX) is { } line) above.Add(line);
        return ClosesColumnSet(above, tail);
    }

    /// <summary>
    /// Whether both columns stop at one height and both resume below a gap of several lines: a
    /// second article, to be read after the whole of the first.
    /// </summary>
    private static bool OpensStory(List<OxTextSpan> spans, List<List<int>> lines, int above, int below, float splitX)
    {
        float aboveY = spans[lines[above][0]].Bbox.Y, belowY = spans[lines[below][0]].Bbox.Y;
        float em = MathF.Max(TypeSizeOf(spans, lines[above]), TypeSizeOf(spans, lines[below]));
        float step = aboveY - belowY;
        if (!(em > 0.0f && float.IsFinite(step) && step >= StoryBreakMinStepEm * em)) return false;

        float window = StoryEdgeEm * em;
        bool Fills(int from, int direction, Func<float, bool> near)
        {
            bool left = false, right = false;
            for (int at = from; at >= 0 && at < lines.Count && near(spans[lines[at][0]].Bbox.Y); at += direction)
            {
                foreach (int index in lines[at])
                {
                    if (!HasInk(spans[index])) continue;
                    if (spans[index].Bbox.X < splitX) left = true;
                    else right = true;
                }
                if (left && right) return true;
            }
            return false;
        }
        return Fills(above, -1, y => y - aboveY <= window) && Fills(below, 1, y => belowY - y <= window);
    }

    private static bool CanReorderAlone(List<OxTextSpan> spans, List<int> band, float splitX)
    {
        int left = 0, right = 0;
        foreach (int index in band)
        {
            if (!HasInk(spans[index])) continue;
            if (spans[index].Bbox.X < splitX) left++;
            else right++;
        }
        return left >= MinSpansPerSide && right >= MinSpansPerSide;
    }

    private static List<Band> MergeStarvedStories(List<OxTextSpan> spans, List<Band> bands, float splitX)
    {
        var merged = new List<Band>(bands.Count);
        foreach (var band in bands)
        {
            if (!band.IsBoundary && merged.Count > 0 && !merged[^1].IsBoundary && !CanReorderAlone(spans, band.Indices, splitX))
                merged[^1].Indices.AddRange(band.Indices);
            else
                merged.Add(band);
        }
        return merged;
    }

    /// <summary>
    /// One content band column-major, or null to leave it as it is: too few spans on a side, or
    /// not two columns — a table or form is not corrupted by prose elsewhere on the page.
    /// </summary>
    private static List<int>? ReorderBand(List<OxTextSpan> spans, List<int> band, float splitX)
    {
        if (!CanReorderAlone(spans, band, splitX)) return null;
        var left = band.Where(index => spans[index].Bbox.X < splitX).ToList();
        var right = band.Where(index => !(spans[index].Bbox.X < splitX)).ToList();

        bool leftColumn = IsColumn(spans, left), rightColumn = IsColumn(spans, right);
        if (!leftColumn && !rightColumn) return null;
        if (!(leftColumn && rightColumn) && CrossGutterRowPairing(spans, band, splitX) > MaxCrossGutterRowPairingFraction)
            return null;

        if (!leftColumn) left = OrderByPanels(spans, left);
        if (!rightColumn) right = OrderByPanels(spans, right);
        left.AddRange(right);
        return left;
    }

    private static List<List<int>> RegionRows(List<OxTextSpan> spans, List<int> region)
    {
        var order = new List<int>(region);
        SortTopToBottom(spans, order);
        return GroupIntoLines(spans, order);
    }

    /// <summary>The share of rows with ink on both sides: high for a table, whose rows read across.</summary>
    internal static float CrossGutterRowPairing(List<OxTextSpan> spans, List<int> band, float splitX)
    {
        var rows = RegionRows(spans, band);
        if (rows.Count == 0) return 0.0f;
        int paired = rows.Count(row => row.Exists(index => spans[index].Bbox.X < splitX && HasInk(spans[index]))
            && row.Exists(index => spans[index].Bbox.X >= splitX && HasInk(spans[index])));
        return (float)paired / rows.Count;
    }

    // ── Tables beside the split ─────────────────────────────────────────────────

    private static bool IsNumericCell(string text)
    {
        var trimmed = text.AsSpan().Trim();
        if (trimmed.IsEmpty) return false;
        foreach (char c in trimmed)
            if (!char.IsAsciiDigit(c) && c is not ('.' or ',' or '%')) return false;
        return true;
    }

    private static bool IsTableNumber(string text)
    {
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return false;
        foreach (string word in words)
        {
            string bare = word.Trim('(', ')', '[', ']', '%', '+', '±').Replace(",", "").Replace('\u2212', '-');
            if (!bare.Any(char.IsAsciiDigit)
                || !double.TryParse(bare, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
                    CultureInfo.InvariantCulture, out _))
                return false;
        }
        return true;
    }

    /// <summary>Whether the split stands between a numeric table's cells, row after row.</summary>
    private static bool SeparatesNumericCells(List<OxTextSpan> spans, List<List<int>> lines, float splitX)
    {
        int paired = 0, numeric = 0;
        foreach (var line in lines)
        {
            OxTextSpan? left = null, right = null;
            bool crossed = false;
            foreach (int index in line)
            {
                var span = spans[index];
                if (!HasInk(span)) continue;
                if (span.Bbox.Right <= splitX)
                {
                    if (left is null || span.Bbox.Right > left.Bbox.Right) left = span;
                }
                else if (span.Bbox.Left >= splitX)
                {
                    if (right is null || span.Bbox.Left < right.Bbox.Left) right = span;
                }
                else
                {
                    crossed = true;
                }
            }
            if (crossed || left is null || right is null) continue;
            paired++;
            bool leftIsCell = left.Bbox.Width < MaxTableLabelCellEm * left.FontSize || IsTableNumber(left.Text);
            if (leftIsCell && IsTableNumber(right.Text)) numeric++;
        }
        return numeric >= MinNumericTableRowsAtSplit && numeric * 5 >= paired * 3;
    }

    /// <summary>The x positions at which spans of enough different rows start.</summary>
    private static List<float> StrongColumnEdges(List<OxTextSpan> spans, List<List<int>> rows)
    {
        var edges = new List<(float X, int Row)>();
        for (int row = 0; row < rows.Count; row++)
            foreach (int index in rows[row]) edges.Add((spans[index].Bbox.Left, row));
        edges = edges.OrderBy(edge => edge.X).ToList();

        var columns = new List<float>();
        var support = new HashSet<int>();
        for (int start = 0; start < edges.Count;)
        {
            support.Clear();
            int end = start;
            for (; end < edges.Count && !(edges[end].X - edges[start].X > SnapXTolerancePts); end++) support.Add(edges[end].Row);
            if (support.Count >= MinSplitLines) columns.Add(edges[start].X);
            start = end;
        }
        return columns;
    }

    private static int ColumnIndexFor(List<float> columns, float x) =>
        columns.FindLastIndex(column => x >= column - SnapXTolerancePts);

    private static bool RowFollowsColumnGrid(List<OxTextSpan> spans, List<int> row, List<float> columns)
    {
        if (row.Count == 0) return false;
        int aligned = row.Count(index => columns.Exists(column => MathF.Abs(spans[index].Bbox.Left - column) <= SnapXTolerancePts));
        return (float)aligned / row.Count >= MinGridRowAlignmentFraction;
    }

    /// <summary>
    /// A side that is itself two tables next to each other — label and values, then label and
    /// values again — is read one table after the other.
    /// </summary>
    private static List<int> OrderByPanels(List<OxTextSpan> spans, List<int> region)
    {
        var rows = RegionRows(spans, region);
        var columns = StrongColumnEdges(spans, rows);
        if (columns.Count < MinPanelSplitColumns) return region;

        var boundaries = PanelBoundaries(spans, rows, columns);
        if (boundaries.Count == 0) return region;
        int from = 0;
        foreach (int boundary in boundaries.Append(columns.Count))
        {
            if (boundary - from < MinColumnsPerPanel) return region;
            from = boundary;
        }

        int leading = rows.FindIndex(row => RowFollowsColumnGrid(spans, row, columns));
        if (leading < 0) leading = rows.Count;
        for (int at = leading; at < rows.Count; at++)
            if (!RowFollowsColumnGrid(spans, rows[at], columns)) return region;

        var ordered = rows.Take(leading).SelectMany(row => row).ToList();
        for (int panel = 0; panel <= boundaries.Count; panel++)
            foreach (var row in rows.Skip(leading))
                ordered.AddRange(row.Where(index =>
                {
                    int column = ColumnIndexFor(columns, spans[index].Bbox.Left);
                    return boundaries.Count(boundary => column >= boundary) == panel;
                }));
        return ordered;
    }

    private static List<int> PanelBoundaries(List<OxTextSpan> spans, List<List<int>> rows, List<float> columns)
    {
        var totals = new int[columns.Count];
        var numeric = new int[columns.Count];
        foreach (var row in rows)
            foreach (int index in row)
            {
                int column = ColumnIndexFor(columns, spans[index].Bbox.Left);
                if (column < 0) continue;
                totals[column]++;
                if (IsNumericCell(spans[index].Text)) numeric[column]++;
            }
        var boundaries = new List<int>();
        for (int column = 0; column + 1 < columns.Count; column++)
        {
            if (totals[column] == 0 || totals[column + 1] == 0) continue;
            if ((float)numeric[column] / totals[column] >= MinPanelValueNumericFraction
                && (float)numeric[column + 1] / totals[column + 1] <= MaxPanelLabelNumericFraction)
                boundaries.Add(column + 1);
        }
        return boundaries;
    }

    // ── The repair ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Read a dense two-column page column by column. The page is segmented into bands at the
    /// lines that cross the gutter, and each band is judged on its own, so furniture between
    /// the columns keeps its place. Returns false, leaving the spans alone, when nothing qualifies.
    /// </summary>
    internal static bool Reorder(List<OxTextSpan> spans, float pageWidth)
    {
        if (spans.Count is < 2 or > MaxSpans) return false;
        float contentLeft = float.PositiveInfinity, contentRight = float.NegativeInfinity;
        foreach (var span in spans)
        {
            contentLeft = MathF.Min(contentLeft, span.Bbox.X);
            contentRight = MathF.Max(contentRight, span.Bbox.X + span.Bbox.Width);
        }
        if (contentRight - contentLeft < MinContentWidthPts) return false;

        var lines = GroupIntoLines(spans, SortedTopToBottom(spans));
        if (DetectSplitX(spans, lines, pageWidth) is not { } splitX) return false;
        splitX = SnapLeftOfHangingLabels(spans, lines, pageWidth, splitX);
        splitX = RedirectOutOfContent(spans, lines, pageWidth, splitX);
        if (SeparatesNumericCells(spans, lines, splitX)) return false;

        bool reorderedAny = false;
        var order = new List<int>(spans.Count);
        foreach (var band in BuildBands(spans, lines, splitX))
        {
            var reordered = band.IsBoundary ? null : ReorderBand(spans, band.Indices, splitX);
            reorderedAny |= reordered is not null;
            order.AddRange(reordered ?? band.Indices);
        }
        if (!reorderedAny) return false;

        order = OxMarginNotes.Gather(spans, pageWidth, order);
        var source = new List<OxTextSpan>(spans);
        for (int i = 0; i < spans.Count; i++) spans[i] = source[order[i]];
        return true;
    }
}
