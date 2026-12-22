// The structure pipeline's own span producer: a port of
//   crates/xberg/src/pdf/oxide/hierarchy.rs :: extract_segments_from_page_inner
// together with the reading-order selection and inline-script rejoining it calls.
//
// This is deliberately NOT the plain-text path. Upstream runs two different span
// pipelines over the same page: `extract_page_text_column_aware` asks pdf_oxide for
// `ReadingOrder::ColumnAware` spans and assembles them into lines of text, while the
// structure pipeline asks for `ReadingOrder::TopToBottom`, repairs the order itself, and
// keeps every span whole. The difference matters because a `SegmentData` is one span, not
// one assembled line: that is what lets a heading, a bold lead-in and the prose after it
// live in the same paragraph and still come out as separate styled runs.
using System;
using System.Collections.Generic;
using System.Linq;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Layout;

namespace XRay.Content.Internal.Pdf;

internal static class PdfOxideSegments
{
    // select_reading_order gates (hierarchy.rs).
    private const float COLUMN_BRIDGE_FRACTION = 0.6f;
    private const float MIN_COLUMN_GUTTER_PTS = 8.0f;
    private const int MIN_COLUMN_SIDE_SPANS = 2;
    private const float MIN_TWO_COLUMN_CONTENT_WIDTH_PTS = 144.0f;
    private const int MIN_PROSE_LINES_PER_SIDE = 4;
    private const int MIN_PROSE_LINE_ALPHA_CHARS = 8;
    private const int MIN_PROSE_LINE_WORDS = 3;
    private const float MIN_PROSE_ALPHA_RATIO = 0.55f;
    private const float MIN_SIDE_BALANCE_RATIO = 0.15f;
    private const float MIN_VERTICAL_OVERLAP_RATIO = 0.35f;
    private const float PROSE_LINE_Y_TOLERANCE_PTS = 4.0f;

    // rejoin_inline_scripts gates (hierarchy.rs).
    private const int INLINE_SCRIPT_LOOKBACK = 8;
    private const float INLINE_SCRIPT_MIN_FONT_RATIO = 0.5f;
    private const float INLINE_SCRIPT_MAX_FONT_RATIO = 0.8f;
    private const float INLINE_SCRIPT_MIN_BASELINE_SHIFT_EM = 0.08f;
    private const float INLINE_SCRIPT_MAX_BASELINE_SHIFT_EM = 0.35f;
    private const float INLINE_SCRIPT_MAX_SUFFIX_GAP_EM = 0.12f;
    private const float INLINE_SCRIPT_MIN_SUFFIX_OVERLAP_EM = 0.001f;
    private const float INLINE_SCRIPT_MAX_SUFFIX_OVERLAP_EM = 0.1f;
    private const float INLINE_SCRIPT_SAME_BASELINE_TOLERANCE_EM = 0.02f;
    private const int INLINE_SCRIPT_MAX_CHARS = 4;
    private const float INLINE_SCRIPT_MIN_WIDTH_COVERAGE = 0.7f;
    private const float INLINE_SCRIPT_MAX_WIDTH_COVERAGE = 1.3f;

    /// <summary>
    /// One page's spans as the structure pipeline's segments.
    /// </summary>
    /// <param name="spans">The page's spans as the extractor produced them.</param>
    /// <param name="pageWidth">MediaBox width, used only by the two-column tests.</param>
    /// <param name="pageHeight">MediaBox height, likewise.</param>
    /// <param name="view">The page's visible box and rotation.</param>
    /// <param name="preserveScripts">
    /// Keep a raised or lowered run on its own baseline, as a segment of its own, so that the
    /// structure pipeline can mark it (<c>ScriptGeometry::Preserve</c>). Tables read their words
    /// with scripts folded into the base line.
    /// </param>
    /// <param name="headingRoles">The heading levels the page's marked content declares (<see cref="PdfTaggedHeadings"/>).</param>
    public static List<SegmentData> FromPage(
        IReadOnlyList<OxTextSpan> spans, float pageWidth, float pageHeight, PdfPageView? view = null,
        bool preserveScripts = false, Dictionary<int, byte>? headingRoles = null)
    {
        if (spans.Count == 0) return new List<SegmentData>();

        var work = new List<OxTextSpan>(spans.Count);
        foreach (var s in spans) work.Add(s.Clone());
        void Order(List<OxTextSpan> list) => ReorderPageReadingOrder(list, pageWidth, pageHeight);
        SortByVisualRows(work);
        if (preserveScripts) PdfScriptOrder.OrderOnBaseLines(work, Order);
        else Order(work);
        PdfArtifactTyping.ResolveUntypedPagination(work, view ?? PdfPageView.Upright(pageWidth, pageHeight));
        // Formulas are rebuilt before scripts are folded, while each run still has its own baseline.
        if (preserveScripts) work = PdfMathLatex.Rewrite(work);
        work = RejoinInlineScripts(work, preserveScripts);

        var segments = new List<SegmentData>(work.Count);
        foreach (var span in work)
        {
            if (span.ArtifactType is not null) continue;
            if (span.Text.Trim().Length == 0) continue;
            // Text set with a rise is drawn above its box's own baseline.
            float baseline = preserveScripts ? span.Bbox.Y + span.TextRise * span.FontSize : span.Bbox.Y;
            segments.Add(new SegmentData
            {
                Text = span.Text,
                X = span.Bbox.X,
                Y = baseline,
                Width = span.Bbox.Width,
                Height = span.Bbox.Height,
                FontSize = span.FontSize,
                // The producer only ever grades a run Bold or Normal, which is the exact test
                // upstream makes here (`span.font_weight == FontWeight::Bold`).
                IsBold = span.FontWeight == OxFontWeight.Bold,
                IsItalic = span.IsItalic,
                IsMonospace = span.IsMonospace,
                BaselineY = baseline,
                RotationDegrees = span.RotationDegrees,
                AssignedRole = span.Mcid is { } mcid && headingRoles is not null
                    && headingRoles.TryGetValue(mcid, out byte level) ? level : null,
            });
        }
        return PdfStructure.DedupeRedrawnSegments(WithoutObliqueWatermarks(segments));
    }

    /// <summary>
    /// The least ratio of an oblique run's size to the page's median upright size for it to read
    /// as a watermark. A diagonal column label is set in the body size.
    /// </summary>
    private const float WATERMARK_MIN_FONT_RATIO = 1.5f;

    /// <summary>
    /// The page's runs without a watermark that carries no <c>/Artifact</c> tag: large diagonal
    /// text over upright text (<c>without_oblique_watermarks</c>). A page whose oblique text
    /// outweighs the rest keeps everything, because there the oblique text is the page.
    /// </summary>
    internal static List<SegmentData> WithoutObliqueWatermarks(List<SegmentData> segments)
    {
        if (!HasObliqueOverlay(segments)) return segments;
        var sizes = segments.Where(s => !s.IsOblique && s.FontSize > 0f).Select(s => s.FontSize).ToList();
        if (sizes.Count == 0) return segments;
        sizes.Sort();
        float bodySize = sizes[sizes.Count / 2];
        return segments.FindAll(s =>
            s.AssignedRole is not null || !s.IsOblique || !(s.FontSize >= bodySize * WATERMARK_MIN_FONT_RATIO));
    }

    /// <summary>Whether diagonal text lies over a page whose other text outweighs it (<c>has_oblique_overlay</c>).</summary>
    internal static bool HasObliqueOverlay(List<SegmentData> segments)
    {
        int oblique = 0, other = 0;
        foreach (var segment in segments)
        {
            int chars = segment.Text.Count(c => !char.IsWhiteSpace(c));
            if (segment.IsOblique) oblique += chars;
            else other += chars;
        }
        return oblique > 0 && oblique < other;
    }

    /// <summary>
    /// Sorts spans into the rows they are printed on, each left to right. A row is measured from its topmost
    /// span, not on a fixed grid, so runs of different sizes stay on one row wherever it lies on the page.
    /// Port of <c>sort_by_visual_rows</c> (<c>xberg-native-pdf/src/lib.rs</c>), the <c>TopToBottom</c> order.
    /// </summary>
    internal static void SortByVisualRows(List<OxTextSpan> spans)
    {
        static float Scale(OxTextSpan span) => Math.Abs(Math.Max(span.FontSize, span.Bbox.Height));
        if (spans.Exists(s => !float.IsFinite(s.Bbox.Y) || !float.IsFinite(s.Bbox.X) || !float.IsFinite(Scale(s))))
        {
            OxSpanCompare.SortSpansRowAware(spans);
            return;
        }
        OxSpanCompare.SortStable(spans, (a, b) =>
            b.Bbox.Y.CompareTo(a.Bbox.Y) is var c and not 0 ? c : a.Bbox.X.CompareTo(b.Bbox.X));
        for (int start = 0; start < spans.Count;)
        {
            float anchor = spans[start].Bbox.Y, scale = Scale(spans[start]);
            int end = start + 1;
            for (; end < spans.Count; end++)
            {
                float candidate = Math.Max(scale, Scale(spans[end]));
                if (anchor - spans[end].Bbox.Y > Math.Min(candidate * 0.25f, OxSpanCompare.RowBandTolerancePt)) break;
                scale = candidate;
            }
            if (end - start > 1)
            {
                var row = spans.GetRange(start, end - start);
                OxSpanCompare.SortStable(row, (a, b) => a.Bbox.X.CompareTo(b.Bbox.X));
                for (int i = 0; i < row.Count; i++) spans[start + i] = row[i];
            }
            start = end;
        }
    }

    // ── reading order ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Repair the page's reading order: the sparse two-column fix always, then the dense
    /// band-split fix, and pdf_oxide's own XY-Cut only if neither applied and the page still
    /// looks like balanced two-column prose.
    /// </summary>
    /// <remarks>
    /// The dense repair short-circuits the XY-Cut deliberately: XY-Cut re-orders the whole
    /// span list from scratch and its valley detector uses a wider minimum gutter than the
    /// dense repair's own per-line detector, so letting it run would silently discard the band
    /// order just applied (Rust <c>reorder_page_reading_order</c>).
    /// </remarks>
    private static void ReorderPageReadingOrder(List<OxTextSpan> spans, float pageWidth, float pageHeight)
    {
        if (TwoUpGutter(spans, pageWidth, pageHeight) is { } gutter)
        {
            // Both halves keep sheet coordinates; the width is only a scale for the column tests.
            var left = spans.FindAll(s => s.Bbox.X + s.Bbox.Width * 0.5f < gutter);
            var right = spans.FindAll(s => !(s.Bbox.X + s.Bbox.Width * 0.5f < gutter));
            ReorderSinglePage(left, gutter, pageHeight);
            ReorderSinglePage(right, pageWidth - gutter, pageHeight);
            spans.Clear();
            spans.AddRange(left);
            spans.AddRange(right);
        }
        else ReorderSinglePage(spans, pageWidth, pageHeight);
        PdfSpanBands.ReadStackedHeaderBands(spans);
    }

    private static void ReorderSinglePage(List<OxTextSpan> spans, float pageWidth, float pageHeight)
    {
        if (PdfStreamColumns.Order(spans)) return;
        var marginRuns = TakeRotatedMarginRuns(spans);
        // The listing pass reads rows in order, which only a page no column pass reordered keeps.
        if (!ReorderUprightColumns(spans, pageWidth, pageHeight)) PdfSpanBands.ReadSideBySideListings(spans);
        PdfSpanBands.ReadSideBySideBulletColumns(spans);
        spans.AddRange(marginRuns);
    }

    private static bool ReorderUprightColumns(List<OxTextSpan> spans, float pageWidth, float pageHeight)
    {
        bool sparse = false, dense = false;
        PermuteBy(spans, proxies => { sparse = PdfColumnReorder.ReorderSparseTwoColumnPage(proxies, pageWidth); return proxies; });
        PermuteBy(spans, proxies => { dense = PdfColumnReorder.ReorderDenseTwoColumnPage(proxies, pageWidth); return proxies; });
        if (dense) return true;
        if (!IsColumnAwarePage(spans, pageWidth, pageHeight)) return sparse;
        PermuteBy(spans, PdfReadingOrder.Order);
        return true;
    }

    /// <summary>
    /// Removes and returns the rotated runs that stand wholly beside the page's upright text, such as an
    /// identifier stamped up the margin: flattened onto its own axis such a run reads as a line that
    /// crosses the gutter (<c>take_rotated_margin_runs</c>).
    /// </summary>
    private static List<OxTextSpan> TakeRotatedMarginRuns(List<OxTextSpan> spans)
    {
        var upright = spans.FindAll(s => s.RotationDegrees == 0f && !string.IsNullOrWhiteSpace(s.Text));
        int rotated = spans.Count(s => s.RotationDegrees != 0f && !string.IsNullOrWhiteSpace(s.Text));
        if (rotated == 0 || upright.Count <= rotated) return [];
        var (left, right) = ContentBounds(upright);
        bool IsMarginRun(OxTextSpan span)
        {
            if (span.RotationDegrees == 0f) return false;
            var (sin, cos) = MathF.SinCos(span.RotationDegrees * MathF.PI / 180f);
            float along = span.Bbox.Width * cos, across = -span.Bbox.Height * sin;
            float x0 = span.Bbox.X + Math.Min(along, 0f) + Math.Min(across, 0f);
            float x1 = span.Bbox.X + Math.Max(along, 0f) + Math.Max(across, 0f);
            return x1 <= left || x0 >= right;
        }
        var margin = spans.FindAll(IsMarginRun);
        if (margin.Count > 0) spans.RemoveAll(IsMarginRun);
        return margin;
    }

    // two_up_gutter gates (hierarchy.rs).
    private const float MIN_TWO_UP_CORRIDOR_PTS = 72.0f;
    private const float MAX_TWO_UP_GUTTER_OFFSET_FRACTION = 0.1f;
    private const float TWO_UP_ROW_GRID_TOLERANCE_PTS = 0.5f;
    private const float MAX_TWO_UP_ROW_PAIRING_FRACTION = 0.25f;

    /// <summary>
    /// The gutter of a landscape sheet that carries two pages side by side, each on its own line grid
    /// (<c>two_up_gutter</c>).
    /// </summary>
    private static float? TwoUpGutter(List<OxTextSpan> spans, float pageWidth, float pageHeight)
    {
        if (!float.IsFinite(pageWidth) || !float.IsFinite(pageHeight) || pageWidth <= pageHeight) return null;
        var usable = spans.FindAll(IsUsableSpan);
        if (DetectGutterX(usable) is not { } gutter
            || Math.Abs(gutter - pageWidth * 0.5f) > pageWidth * MAX_TWO_UP_GUTTER_OFFSET_FRACTION) return null;
        float leftEdge = float.NegativeInfinity, rightEdge = float.PositiveInfinity;
        foreach (var span in usable)
        {
            float left = span.Bbox.X, right = left + span.Bbox.Width;
            if (right <= gutter) leftEdge = Math.Max(leftEdge, right);
            else if (left >= gutter) rightEdge = Math.Min(rightEdge, left);
            else return null;
        }
        if (rightEdge - leftEdge < MIN_TWO_UP_CORRIDOR_PTS) return null;
        var proxies = OxSpanBridge.ToPdfSpans(usable);
        if (PdfColumnReorder.RowPairing(proxies, Enumerable.Range(0, proxies.Count).ToList(), gutter)
            > MAX_TWO_UP_ROW_PAIRING_FRACTION) return null;
        static List<float> LineYs(IEnumerable<OxTextSpan> side)
        {
            var ys = new List<float>();
            foreach (float y in side.Select(s => s.Bbox.Y).OrderDescending())
                if (ys.Count == 0 || Math.Abs(ys[^1] - y) > PROSE_LINE_Y_TOLERANCE_PTS) ys.Add(y);
            return ys;
        }
        var leftYs = LineYs(usable.Where(s => s.Bbox.X < gutter));
        var rightYs = LineYs(usable.Where(s => s.Bbox.X >= gutter));
        return SharesRowGrid(leftYs, rightYs) || SharesRowGrid(rightYs, leftYs) ? null : gutter;
    }

    /// <summary>Whether at least half of <paramref name="other"/>'s lines sit on the row grid of <paramref name="grid"/>.</summary>
    private static bool SharesRowGrid(List<float> grid, List<float> other)
    {
        if (grid.Count < 3 || other.Count == 0) return true;
        float leading = grid.Zip(grid.Skip(1), (a, b) => Math.Abs(a - b)).Order().ElementAt((grid.Count - 1) / 2);
        int onGrid = other.Count(y =>
        {
            float offset = (grid[0] - y) % leading;
            if (offset < 0f) offset += leading;
            return offset <= TWO_UP_ROW_GRID_TOLERANCE_PTS || leading - offset <= TWO_UP_ROW_GRID_TOLERANCE_PTS;
        });
        return onGrid * 2 > other.Count;
    }

    /// <summary>
    /// Run one of the <see cref="TextSpan"/>-shaped reordering passes over a list of extractor
    /// spans, then apply the permutation it produced back to that list.
    /// </summary>
    private static void PermuteBy(List<OxTextSpan> spans, Func<List<TextSpan>, List<TextSpan>> reorder)
    {
        var proxies = OxSpanBridge.ToPdfSpans(spans);
        var origin = new Dictionary<TextSpan, int>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < proxies.Count; i++) origin[proxies[i]] = i;

        var ordered = reorder(proxies);
        if (ordered.Count != spans.Count) return;

        var permuted = new List<OxTextSpan>(spans.Count);
        foreach (var proxy in ordered)
        {
            if (!origin.TryGetValue(proxy, out int index)) return;
            permuted.Add(spans[index]);
        }
        spans.Clear();
        spans.AddRange(permuted);
    }

    /// <summary>
    /// Whether the page carries conservative geometric evidence of two prose columns, which is
    /// the only condition under which the structure path asks for column-aware ordering at all
    /// (Rust <c>select_reading_order</c>).
    /// </summary>
    private static bool IsColumnAwarePage(List<OxTextSpan> spans, float pageWidth, float pageHeight)
    {
        if (!float.IsFinite(pageWidth) || pageWidth <= 0f || !float.IsFinite(pageHeight) || pageHeight <= 0f)
            return false;

        var usable = spans.Where(IsUsableSpan).ToList();
        var (contentMin, contentMax) = ContentBounds(usable);
        if (!(contentMax > contentMin)) return false;
        float contentWidth = contentMax - contentMin;
        if (contentWidth < MIN_TWO_COLUMN_CONTENT_WIDTH_PTS) return false;

        var body = usable.Where(s => s.Bbox.Width <= contentWidth * COLUMN_BRIDGE_FRACTION).ToList();
        float gutterX = DetectGutterX(body) ?? (contentMin + contentMax) * 0.5f;

        var left = SideSupport(body.Where(s => s.Bbox.X + s.Bbox.Width <= gutterX));
        var right = SideSupport(body.Where(s => s.Bbox.X >= gutterX));
        return HasBalancedVerticalSupport(left, right);
    }

    private static bool IsUsableSpan(OxTextSpan span) =>
        span.ArtifactType is null
        && span.Text.Trim().Length != 0
        && float.IsFinite(span.Bbox.X) && float.IsFinite(span.Bbox.Y)
        && float.IsFinite(span.Bbox.Width) && float.IsFinite(span.Bbox.Height)
        && span.Bbox.Width > 0f && span.Bbox.Height > 0f;

    private static (float Min, float Max) ContentBounds(List<OxTextSpan> spans)
    {
        float min = float.PositiveInfinity, max = float.NegativeInfinity;
        foreach (var s in spans)
        {
            min = Math.Min(min, s.Bbox.X);
            max = Math.Max(max, s.Bbox.X + s.Bbox.Width);
        }
        return float.IsFinite(min) && float.IsFinite(max) ? (min, max) : (0f, 0f);
    }

    /// <summary>The widest uncovered vertical band between the column-width spans, when it sits
    /// near the middle of the content and has enough spans either side of it.</summary>
    private static float? DetectGutterX(List<OxTextSpan> spans)
    {
        if (spans.Count < MIN_COLUMN_SIDE_SPANS * 2) return null;
        var (contentMin, contentMax) = ContentBounds(spans);
        if (!(contentMax > contentMin)) return null;
        float contentWidth = contentMax - contentMin;
        if (contentWidth < MIN_TWO_COLUMN_CONTENT_WIDTH_PTS) return null;

        float bridgeWidth = contentWidth * COLUMN_BRIDGE_FRACTION;
        var extents = spans
            .Where(s => s.Bbox.Width <= bridgeWidth)
            .Select(s => (Left: s.Bbox.X, Right: s.Bbox.X + s.Bbox.Width))
            .ToList();
        if (extents.Count < MIN_COLUMN_SIDE_SPANS * 2) return null;
        extents.Sort((a, b) => a.Left.CompareTo(b.Left));

        float coverRight = extents[0].Right;
        float bestGap = 0f, bestMid = 0f;
        int leftCount = 0;
        for (int index = 1; index < extents.Count; index++)
        {
            float gap = extents[index].Left - coverRight;
            if (gap > bestGap)
            {
                bestGap = gap;
                bestMid = (coverRight + extents[index].Left) * 0.5f;
                leftCount = index;
            }
            coverRight = Math.Max(coverRight, extents[index].Right);
        }

        int rightCount = extents.Count - leftCount;
        float relativeMid = (bestMid - contentMin) / contentWidth;
        return bestGap >= MIN_COLUMN_GUTTER_PTS
            && relativeMid >= 0.3f && relativeMid <= 0.7f
            && leftCount >= MIN_COLUMN_SIDE_SPANS
            && rightCount >= MIN_COLUMN_SIDE_SPANS
            ? bestMid : null;
    }

    /// <summary>Whether a run reads as running prose rather than a label, a number or code.</summary>
    private static bool ProseLike(string text, int monospaceSpans, int spanCount)
    {
        if (monospaceSpans * 2 >= Math.Max(spanCount, 1)) return false;
        int alpha = 0, alnum = 0;
        foreach (char c in text)
        {
            if (char.IsLetter(c)) alpha++;
            if (char.IsLetterOrDigit(c)) alnum++;
        }
        int words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Count(w => w.Any(char.IsLetter));
        return alpha >= MIN_PROSE_LINE_ALPHA_CHARS
            && words >= MIN_PROSE_LINE_WORDS
            && (float)alpha / Math.Max(alnum, 1) >= MIN_PROSE_ALPHA_RATIO;
    }

    /// <summary>The distinct baselines on one side of the gutter that carry prose.</summary>
    private static List<float> SideSupport(IEnumerable<OxTextSpan> spans)
    {
        var ys = spans
            .Where(s => ProseLike(s.Text, s.IsMonospace ? 1 : 0, 1))
            .Select(s => s.Bbox.Y)
            .ToList();
        ys.Sort();
        var deduped = new List<float>(ys.Count);
        foreach (float y in ys)
            if (deduped.Count == 0 || Math.Abs(y - deduped[^1]) > PROSE_LINE_Y_TOLERANCE_PTS) deduped.Add(y);
        return deduped;
    }

    private static bool HasBalancedVerticalSupport(List<float> left, List<float> right)
    {
        if (left.Count < MIN_PROSE_LINES_PER_SIDE || right.Count < MIN_PROSE_LINES_PER_SIDE) return false;
        float balance = (float)Math.Min(left.Count, right.Count) / Math.Max(left.Count, right.Count);
        float leftLow = left.Min(), leftHigh = left.Max();
        float rightLow = right.Min(), rightHigh = right.Max();
        float overlap = Math.Max(Math.Min(leftHigh, rightHigh) - Math.Max(leftLow, rightLow), 0f);
        float shorterExtent = Math.Min(leftHigh - leftLow, rightHigh - rightLow);
        return balance >= MIN_SIDE_BALANCE_RATIO && shorterExtent > 0f
            && overlap / shorterExtent >= MIN_VERTICAL_OVERLAP_RATIO;
    }

    // ── inline scripts ──────────────────────────────────────────────────────────────

    private readonly record struct ScriptAttachment(int ScriptIndex, int InsertionIndex, bool SeparateNote);

    /// <summary>
    /// Fold a super- or subscript run back into the word it belongs to.
    /// </summary>
    /// <remarks>
    /// A footnote marker or a chemical subscript arrives as its own span at a smaller size and
    /// a shifted baseline. Left alone it becomes its own segment, which splits the word around
    /// it into three and defeats every downstream test that reads whole words. Ports Rust
    /// <c>rejoin_inline_scripts</c>.
    /// </remarks>
    private static List<OxTextSpan> RejoinInlineScripts(List<OxTextSpan> spans, bool preserveScripts)
    {
        var notes = PdfNumericNotes.Collect(spans);
        var byBase = new Dictionary<int, List<ScriptAttachment>>();
        var attached = new bool[spans.Count];
        for (int scriptIndex = 0; scriptIndex < spans.Count; scriptIndex++)
        {
            if (byBase.ContainsKey(scriptIndex)) continue;
            if (FindInlineScriptBase(spans, attached, scriptIndex, preserveScripts) is not var (baseIndex, insertionIndex)) continue;
            attached[scriptIndex] = true;
            if (!byBase.TryGetValue(baseIndex, out var list)) byBase[baseIndex] = list = new List<ScriptAttachment>();
            list.Add(new ScriptAttachment(scriptIndex, insertionIndex, notes.NeedsBoundary(
                spans[baseIndex], spans[scriptIndex], scriptIndex + 1 < spans.Count ? spans[scriptIndex + 1] : null)));
        }

        if (byBase.Count == 0) return spans;

        var repaired = new List<OxTextSpan>(spans.Count);
        for (int index = 0; index < spans.Count; index++)
        {
            if (attached[index]) continue;
            if (byBase.TryGetValue(index, out var scripts))
            {
                byBase.Remove(index);
                EmitBaseWithScripts(spans[index], scripts, spans, repaired, preserveScripts);
            }
            else repaired.Add(spans[index]);
        }
        return repaired;
    }

    private static (int BaseIndex, int InsertionIndex)? FindInlineScriptBase(
        List<OxTextSpan> spans, bool[] attached, int scriptIndex, bool preserveScripts)
    {
        if (scriptIndex < 0 || scriptIndex >= spans.Count) return null;
        var script = spans[scriptIndex];
        if (!IsCompactHorizontalAsciiSpan(script)) return null;

        int start = Math.Max(0, scriptIndex - INLINE_SCRIPT_LOOKBACK);
        (int baseIndex, int insertion, float shift, float distance, int lag)? best = null;
        int end = preserveScripts ? Math.Min(spans.Count, scriptIndex + INLINE_SCRIPT_LOOKBACK + 1) : scriptIndex;
        for (int baseIndex = start; baseIndex < end; baseIndex++)
        {
            if (attached[baseIndex] || baseIndex == scriptIndex) continue;
            var baseSpan = spans[baseIndex];
            if (baseIndex > scriptIndex && !IsDisplacedScript(baseSpan, script)) continue;
            if (InlineScriptInsertion(baseSpan, script, baseIndex + 1 == scriptIndex, preserveScripts) is not int insertion)
                continue;
            var candidate = (baseIndex, insertion,
                Math.Abs(script.Bbox.Y - baseSpan.Bbox.Y),
                HorizontalAttachmentDistance(baseSpan, script),
                Math.Abs(scriptIndex - baseIndex));
            if (best is not { } b
                || candidate.Item3 < b.shift
                || (candidate.Item3 == b.shift && candidate.Item4 < b.distance)
                || (candidate.Item3 == b.shift && candidate.Item4 == b.distance && candidate.Item5 < b.lag))
                best = candidate;
        }
        return best is { } chosen ? (chosen.baseIndex, chosen.insertion) : null;
    }

    private static int? InlineScriptInsertion(
        OxTextSpan baseSpan, OxTextSpan script, bool immediatelyFollows, bool preserveScripts)
    {
        if (baseSpan.ArtifactType is not null || script.ArtifactType is not null
            || !IsHorizontalLtr(baseSpan)
            || !IsAscii(baseSpan.Text)
            || (!baseSpan.Text.Any(char.IsAsciiLetter) && !(preserveScripts && IsDisplacedScript(baseSpan, script)))
            || !HasValidSpanGeometry(baseSpan)
            || !HasValidSpanGeometry(script))
            return null;

        float fontRatio = script.FontSize / baseSpan.FontSize;
        if (fontRatio < INLINE_SCRIPT_MIN_FONT_RATIO || fontRatio > INLINE_SCRIPT_MAX_FONT_RATIO) return null;

        float baseRight = baseSpan.Bbox.X + baseSpan.Bbox.Width;
        float gap = script.Bbox.X - baseRight;
        float baselineShift = Math.Abs(script.Bbox.Y - baseSpan.Bbox.Y);
        if (baselineShift > baseSpan.FontSize * INLINE_SCRIPT_MAX_BASELINE_SHIFT_EM) return null;

        bool sameBaselineSuffix = immediatelyFollows
            && gap >= -baseSpan.FontSize * INLINE_SCRIPT_MAX_SUFFIX_OVERLAP_EM
            && (gap >= 0f || -gap >= baseSpan.FontSize * INLINE_SCRIPT_MIN_SUFFIX_OVERLAP_EM)
            && gap <= baseSpan.FontSize * INLINE_SCRIPT_MAX_SUFFIX_GAP_EM
            && baselineShift <= baseSpan.FontSize * INLINE_SCRIPT_SAME_BASELINE_TOLERANCE_EM;
        bool shiftedScript = baselineShift >= baseSpan.FontSize * INLINE_SCRIPT_MIN_BASELINE_SHIFT_EM
            && baselineShift <= baseSpan.FontSize * INLINE_SCRIPT_MAX_BASELINE_SHIFT_EM;
        float normalizedRise = Math.Abs(script.TextRise) * script.FontSize / baseSpan.FontSize;
        bool explicitRise = float.IsFinite(normalizedRise)
            && normalizedRise >= INLINE_SCRIPT_MIN_BASELINE_SHIFT_EM
            && normalizedRise <= INLINE_SCRIPT_MAX_BASELINE_SHIFT_EM;
        if (!sameBaselineSuffix && !shiftedScript && !explicitRise) return null;
        if (script.Bbox.X < baseSpan.Bbox.X || gap > baseSpan.FontSize * INLINE_SCRIPT_MAX_SUFFIX_GAP_EM) return null;

        int charCount = baseSpan.Text.Length;
        if (script.Bbox.X >= baseRight || baseRight - script.Bbox.X <= baseSpan.FontSize * 0.05f) return charCount;
        var origins = CharacterOrigins(baseSpan);
        if (origins is null) return null;
        int partition = 0;
        while (partition < origins.Count && origins[partition] < script.Bbox.X) partition++;
        return partition;
    }

    /// <summary>Raised or lowered against its base (<c>has_displaced_script_geometry</c>).</summary>
    private static bool IsDisplacedScript(OxTextSpan baseSpan, OxTextSpan script)
    {
        if (baseSpan.IsMonospace || script.IsMonospace || baseSpan.FontSize <= 0f) return false;
        float shift = Math.Abs(script.Bbox.Y + script.TextRise * script.FontSize
            - (baseSpan.Bbox.Y + baseSpan.TextRise * baseSpan.FontSize)) / baseSpan.FontSize;
        return shift is >= INLINE_SCRIPT_MIN_BASELINE_SHIFT_EM and <= INLINE_SCRIPT_MAX_BASELINE_SHIFT_EM;
    }

    private static bool IsCompactHorizontalAsciiSpan(OxTextSpan span)
    {
        int charCount = span.Text.Length;
        if (charCount == 0 || charCount > INLINE_SCRIPT_MAX_CHARS) return false;
        if (span.ArtifactType is not null || !IsAscii(span.Text)) return false;
        foreach (char c in span.Text)
        {
            if (char.IsWhiteSpace(c)) return false;
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('+' or '-' or '=' or '(' or ')' or ',' or '.')) return false;
        }
        return IsHorizontalLtr(span);
    }

    private static bool IsAscii(string text)
    {
        foreach (char c in text) if (c > 0x7F) return false;
        return true;
    }

    /// <summary>Horizontal left-to-right text painted on the page axis (Rust
    /// <c>is_horizontal_ltr</c>): the inline-script arithmetic is in raw page coordinates.</summary>
    private static bool IsHorizontalLtr(OxTextSpan span) =>
        span.Wmode == 0 && !span.RtlDrawLogical && Math.Abs(span.RotationDegrees) <= float.Epsilon;

    private static bool HasValidSpanGeometry(OxTextSpan span) =>
        float.IsFinite(span.Bbox.X) && float.IsFinite(span.Bbox.Y)
        && float.IsFinite(span.Bbox.Width) && float.IsFinite(span.Bbox.Height)
        && float.IsFinite(span.FontSize)
        && span.Bbox.Width > 0f && span.Bbox.Height > 0f && span.FontSize > 0f;

    /// <summary>Per-character left edges, from the producer's own offsets where they are
    /// trustworthy and from the advance widths, rescaled onto the bbox, where they are not.</summary>
    private static List<float>? CharacterOrigins(OxTextSpan span)
    {
        int charCount = span.Text.Length;
        float bboxRight = span.Bbox.X + span.Bbox.Width;
        if (span.CharXOffsets.Count == charCount
            && span.CharXOffsets.All(float.IsFinite)
            && StrictlyIncreasing(span.CharXOffsets)
            && span.CharXOffsets.Count > 0
            && span.CharXOffsets[0] >= span.Bbox.X
            && span.CharXOffsets[^1] <= bboxRight)
            return new List<float>(span.CharXOffsets);

        float widthSum = 0f;
        foreach (float w in span.CharWidths) widthSum += w;
        float coverage = widthSum / span.Bbox.Width;
        if (span.CharWidths.Count != charCount
            || !span.CharWidths.All(w => float.IsFinite(w) && w > 0f)
            || !float.IsFinite(widthSum) || widthSum <= 0f
            || coverage < INLINE_SCRIPT_MIN_WIDTH_COVERAGE || coverage > INLINE_SCRIPT_MAX_WIDTH_COVERAGE)
            return null;

        float scale = span.Bbox.Width / widthSum;
        float x = span.Bbox.X;
        var origins = new List<float>(charCount);
        foreach (float w in span.CharWidths)
        {
            origins.Add(x);
            x += w * scale;
        }
        return origins;
    }

    private static bool StrictlyIncreasing(List<float> values)
    {
        for (int i = 0; i + 1 < values.Count; i++) if (!(values[i] < values[i + 1])) return false;
        return true;
    }

    private static float HorizontalAttachmentDistance(OxTextSpan baseSpan, OxTextSpan script)
    {
        float baseRight = baseSpan.Bbox.X + baseSpan.Bbox.Width;
        return script.Bbox.X <= baseRight ? 0f : script.Bbox.X - baseRight;
    }

    private static void EmitBaseWithScripts(
        OxTextSpan baseSpan, List<ScriptAttachment> scripts, List<OxTextSpan> spans, List<OxTextSpan> output,
        bool preserveScripts)
    {
        scripts.Sort((left, right) =>
        {
            int byIndex = left.InsertionIndex.CompareTo(right.InsertionIndex);
            return byIndex != 0 ? byIndex : spans[left.ScriptIndex].Bbox.X.CompareTo(spans[right.ScriptIndex].Bbox.X);
        });

        int rangeStart = 0;
        int charCount = baseSpan.Text.Length;
        foreach (var script in scripts)
        {
            var fragment = script.InsertionIndex > rangeStart
                ? SplitSpan(baseSpan, rangeStart, script.InsertionIndex) : null;
            var original = spans[script.ScriptIndex];
            if (preserveScripts && !script.SeparateNote && IsDisplacedScript(baseSpan, original))
            {
                if (fragment is not null) output.Add(fragment);
                output.Add(original);
                rangeStart = script.InsertionIndex;
                continue;
            }
            var normalized = NormalizeScriptSpan(original, baseSpan);
            // The join loses the size and rise that tell a note's number from the digits before it.
            if (script.SeparateNote) normalized.Text = " " + normalized.Text;
            if (script.InsertionIndex == charCount)
            {
                if (fragment is not null)
                {
                    AppendSpanText(fragment, normalized);
                    output.Add(fragment);
                }
                else if (output.Count > 0) AppendSpanText(output[^1], normalized);
            }
            else
            {
                if (fragment is not null) output.Add(fragment);
                output.Add(normalized);
            }
            rangeStart = script.InsertionIndex;
        }
        if (SplitSpan(baseSpan, rangeStart, charCount) is { } tail) output.Add(tail);
    }

    private static void AppendSpanText(OxTextSpan target, OxTextSpan suffix)
    {
        target.Text += suffix.Text;
        float targetRight = target.Bbox.X + target.Bbox.Width;
        float suffixRight = suffix.Bbox.X + suffix.Bbox.Width;
        target.Bbox = new OxRect(target.Bbox.X, target.Bbox.Y,
            Math.Max(targetRight, suffixRight) - target.Bbox.X, target.Bbox.Height);
        target.CharXOffsets.Clear();
        target.CharWidths.Clear();
    }

    private static OxTextSpan? SplitSpan(OxTextSpan span, int start, int end)
    {
        if (start >= end) return null;
        int charCount = span.Text.Length;
        if (start == 0 && end == charCount) return span.Clone();
        var origins = CharacterOrigins(span);
        if (origins is null) return null;

        var fragment = span.Clone();
        fragment.Text = span.Text.Substring(start, end - start);
        float x = origins[start];
        float endX = end < origins.Count ? origins[end] : span.Bbox.X + span.Bbox.Width;
        fragment.Bbox = new OxRect(x, span.Bbox.Y, Math.Max(endX - x, 0f), span.Bbox.Height);
        fragment.CharXOffsets = origins.GetRange(start, end - start);
        fragment.CharWidths = span.CharWidths.Count == charCount
            ? span.CharWidths.GetRange(start, end - start)
            : new List<float>();
        return fragment;
    }

    /// <summary>The script run wearing its base's typography, so the two read as one word.</summary>
    private static OxTextSpan NormalizeScriptSpan(OxTextSpan script, OxTextSpan baseSpan)
    {
        var normalized = script.Clone();
        normalized.Bbox = new OxRect(script.Bbox.X, baseSpan.Bbox.Y, script.Bbox.Width, baseSpan.Bbox.Height);
        normalized.FontName = baseSpan.FontName;
        normalized.FontSize = baseSpan.FontSize;
        normalized.FontWeight = baseSpan.FontWeight;
        normalized.IsItalic = baseSpan.IsItalic;
        normalized.IsMonospace = baseSpan.IsMonospace;
        normalized.Mcid = baseSpan.Mcid;
        normalized.McidScope = baseSpan.McidScope;
        normalized.HeadingLevel = baseSpan.HeadingLevel;
        normalized.TextRise = 0f;
        return normalized;
    }
}
