// Ported from xberg `pdf/native/hierarchy.rs` (`reorder_text_flow_reading_order` and what it calls) and
// `pdf/native/hierarchy/repeated_header_columns.rs`.
using System;
using System.Collections.Generic;
using System.Linq;
using XRay.Content.Core;
using XRay.Content.Internal.Pdf;
using XRay.Content.Internal.PdfOxide.Layout;

namespace XRay.Content.Internal.PdfOxide.Text;

/// <summary>
/// The reading order plain text and the structured output share: rows top to bottom, so a ruled table reads row by row,
/// and columns only where the page shows two sides of prose, two pages on one sheet, or an order the content stream
/// proves.
/// </summary>
internal static class OxTextFlowOrder
{
    private const float ColumnBridgeFraction = 0.6f;
    private const float MinColumnGutter = 8.0f;
    private const int MinColumnSideSpans = 2;
    private const float MinTwoColumnContentWidth = 144.0f;
    private const int MinProseLinesPerSide = 4;
    private const float ProseLineYTolerance = 4.0f;
    private const float MinTwoUpCorridor = 72.0f;
    private const float InlineSymbolTolerance = 0.5f;

    /// <summary>Reorders row-ordered <paramref name="spans"/> in place.</summary>
    public static void Order(List<OxTextSpan> spans, float pageWidth, float pageHeight)
    {
        OrderSheet(spans, pageWidth, pageHeight, readRepeatedHeaders: true);
        KeepInlineSymbolsInTheirSentence(spans);
        OxKeyValueRows.Reorder(spans);
    }

    /// <summary>
    /// The order of the structured output (`reorder_page_reading_order`): the same without the halves under one
    /// repeated header, which its tables are read from.
    /// </summary>
    public static void OrderForStructure(List<OxTextSpan> spans, float pageWidth, float pageHeight) =>
        OrderSheet(spans, pageWidth, pageHeight, readRepeatedHeaders: false);

    private static void OrderSheet(List<OxTextSpan> spans, float pageWidth, float pageHeight, bool readRepeatedHeaders)
    {
        float? twoUp = TwoUpGutter(spans, pageWidth, pageHeight);
        if (twoUp is { } gutter)
        {
            var (left, right) = Split(spans, s => s.Bbox.X + s.Bbox.Width * 0.5f < gutter);
            OrderSinglePage(left, gutter, pageHeight);
            OrderSinglePage(right, pageWidth - gutter, pageHeight);
            Replace(spans, left, right);
        }
        else if (!readRepeatedHeaders || !ReadRepeatedHeaderHalves(spans)) OrderSinglePage(spans, pageWidth, pageHeight);
        OxSideBySide.ReadStackedHeaderBands(spans);
    }

    private static (List<OxTextSpan> Matching, List<OxTextSpan> Others) Split(List<OxTextSpan> spans, Predicate<OxTextSpan> match) =>
        (spans.FindAll(match), spans.FindAll(s => !match(s)));

    private static void Replace(List<OxTextSpan> spans, params List<OxTextSpan>[] parts)
    {
        spans.Clear();
        foreach (var part in parts) spans.AddRange(part);
    }

    private static void OrderSinglePage(List<OxTextSpan> spans, float pageWidth, float pageHeight)
    {
        if (PdfStreamColumns.Order(spans)) return;
        var marginRuns = TakeRotatedMarginRuns(spans);
        bool sparse = OxPageAssembler.ReorderSparseTwoColumnPage(spans, pageWidth);
        bool columns = OxPageAssembler.ReorderDenseTwoColumnPage(spans, pageWidth);
        if (!columns && IsColumnAware(spans, pageWidth, pageHeight))
        {
            Replace(spans, OxReadingOrder.OrderSpansColumnAware(spans.ToList()));
            columns = true;
        }
        if (!columns && !sparse) OxSideBySide.ReadListings(spans);
        OxSideBySide.ReadBulletColumns(spans);
        spans.AddRange(marginRuns);
    }

    // ── Geometry ────────────────────────────────────────────────────────────────

    private static bool IsUsable(OxTextSpan s) =>
        s.ArtifactType is null && OxDenseColumns.HasInk(s)
        && float.IsFinite(s.Bbox.X) && float.IsFinite(s.Bbox.Y)
        && float.IsFinite(s.Bbox.Width) && float.IsFinite(s.Bbox.Height)
        && s.Bbox.Width > 0.0f && s.Bbox.Height > 0.0f;

    private static (float Min, float Max)? ContentBounds(List<OxTextSpan> spans)
    {
        float min = float.PositiveInfinity, max = float.NegativeInfinity;
        foreach (var s in spans)
        {
            min = MathF.Min(min, s.Bbox.X);
            max = MathF.Max(max, s.Bbox.X + s.Bbox.Width);
        }
        return float.IsFinite(min) && float.IsFinite(max) && max > min ? (min, max) : null;
    }

    private static List<List<OxTextSpan>> Lines(List<OxTextSpan> spans) =>
        OxDenseColumns.GroupIntoLines(spans, OxDenseColumns.SortedTopToBottom(spans), ProseLineYTolerance)
            .ConvertAll(line => line.ConvertAll(i => spans[i]));

    /// <summary>The widest empty band near the middle with spans on both sides.</summary>
    private static float? GutterX(List<OxTextSpan> spans)
    {
        if (ContentBounds(spans) is not var (min, max) || max - min < MinTwoColumnContentWidth) return null;
        var extents = spans.FindAll(s => s.Bbox.Width <= (max - min) * ColumnBridgeFraction)
            .ConvertAll(s => (Left: s.Bbox.X, Right: s.Bbox.X + s.Bbox.Width));
        if (extents.Count < MinColumnSideSpans * 2) return null;
        OxSpanCompare.SortStable(extents, (a, b) => OxSpanCompare.SafeFloatCmp(a.Left, b.Left));
        float cover = extents[0].Right, bestGap = 0.0f, bestMiddle = 0.0f;
        int leftCount = 0;
        for (int i = 1; i < extents.Count; i++)
        {
            float gap = extents[i].Left - cover;
            if (gap > bestGap) (bestGap, bestMiddle, leftCount) = (gap, (cover + extents[i].Left) * 0.5f, i);
            cover = MathF.Max(cover, extents[i].Right);
        }
        float relative = (bestMiddle - min) / (max - min);
        return bestGap >= MinColumnGutter && relative is >= 0.3f and <= 0.7f
            && leftCount >= MinColumnSideSpans && extents.Count - leftCount >= MinColumnSideSpans
            ? bestMiddle
            : null;
    }

    private static bool ProseLike(List<OxTextSpan> spans)
    {
        if (spans.Count(s => s.IsMonospace) * 2 >= Math.Max(spans.Count, 1)) return false;
        string text = string.Join(" ", spans.Select(s => s.Text));
        int letters = text.Count(char.IsLetter), letterOrDigits = text.Count(c => char.IsLetter(c) || char.IsNumber(c));
        return letters >= 8
            && text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Count(w => w.Any(char.IsLetter)) >= 3
            && (float)letters / Math.Max(letterOrDigits, 1) >= 0.55f;
    }

    /// <summary>The baselines of the lines whose text up to the first gap (or whole, without one) is prose.</summary>
    private static List<float> ProseBaselines(List<OxTextSpan> spans, bool labelsOnly)
    {
        var baselines = new List<float>();
        foreach (var line in Lines(spans))
        {
            int gap = 1;
            while (gap < line.Count
                && !(line[gap].Bbox.X - (line[gap - 1].Bbox.X + line[gap - 1].Bbox.Width) >= MinColumnGutter)) gap++;
            if (gap < line.Count && !labelsOnly) continue;
            if (ProseLike(line.GetRange(0, gap))) baselines.Add(line[0].Bbox.Y);
        }
        OxSpanCompare.SortStable(baselines, OxSpanCompare.SafeFloatCmp);
        var distinct = new List<float>(baselines.Count);
        foreach (float y in baselines)
            if (distinct.Count == 0 || MathF.Abs(y - distinct[^1]) > ProseLineYTolerance) distinct.Add(y);
        return distinct;
    }

    private static bool StandSideBySide(List<float> left, List<float> right)
    {
        if (left.Count < MinProseLinesPerSide || right.Count < MinProseLinesPerSide) return false;
        float overlap = MathF.Min(left[^1], right[^1]) - MathF.Max(left[0], right[0]);
        float shorter = MathF.Min(left[^1] - left[0], right[^1] - right[0]);
        return shorter > 0.0f && overlap / shorter >= 0.35f;
    }

    /// <summary>Whether two sides of the page each carry lines of prose at the same heights.</summary>
    private static bool IsColumnAware(List<OxTextSpan> spans, float pageWidth, float pageHeight)
    {
        if (!(pageWidth > 0.0f && float.IsFinite(pageWidth) && pageHeight > 0.0f && float.IsFinite(pageHeight))) return false;
        var usable = spans.FindAll(IsUsable);
        if (ContentBounds(usable) is not var (min, max) || max - min < MinTwoColumnContentWidth) return false;
        var body = usable.FindAll(s => s.Bbox.Width <= (max - min) * ColumnBridgeFraction);
        float gutter = GutterX(body) ?? (min + max) * 0.5f;
        return StandSideBySide(
            ProseBaselines(body.FindAll(s => s.Bbox.X + s.Bbox.Width <= gutter), labelsOnly: false),
            ProseBaselines(body.FindAll(s => s.Bbox.X >= gutter), labelsOnly: false));
    }

    // ── Two pages on one sheet ──────────────────────────────────────────────────

    /// <summary>
    /// Where a sheet wider than high divides into two pages: a corridor of an inch near the middle that nothing crosses,
    /// between sides whose lines are not set on one grid.
    /// </summary>
    internal static float? TwoUpGutter(List<OxTextSpan> spans, float pageWidth, float pageHeight)
    {
        if (!float.IsFinite(pageWidth) || !float.IsFinite(pageHeight) || pageWidth <= pageHeight) return null;
        var usable = spans.FindAll(IsUsable);
        if (GutterX(usable) is not { } gutter || MathF.Abs(gutter - pageWidth * 0.5f) > pageWidth * 0.1f) return null;
        float leftEdge = float.NegativeInfinity, rightEdge = float.PositiveInfinity;
        foreach (var s in usable)
        {
            if (s.Bbox.X + s.Bbox.Width <= gutter) leftEdge = MathF.Max(leftEdge, s.Bbox.X + s.Bbox.Width);
            else if (s.Bbox.X >= gutter) rightEdge = MathF.Min(rightEdge, s.Bbox.X);
            else return null;
        }
        if (rightEdge - leftEdge < MinTwoUpCorridor) return null;
        if (OxDenseColumns.CrossGutterRowPairing(usable, Enumerable.Range(0, usable.Count).ToList(), gutter) > 0.25f) return null;
        var left = Lines(usable.FindAll(s => s.Bbox.X < gutter)).ConvertAll(line => line[0].Bbox.Y);
        var right = Lines(usable.FindAll(s => s.Bbox.X >= gutter)).ConvertAll(line => line[0].Bbox.Y);
        return SharesRowGrid(left, right) || SharesRowGrid(right, left) ? null : gutter;
    }

    private static bool SharesRowGrid(List<float> grid, List<float> other)
    {
        if (grid.Count < 3 || other.Count == 0) return true;
        var leadings = new List<float>();
        for (int i = 1; i < grid.Count; i++) leadings.Add(MathF.Abs(grid[i - 1] - grid[i]));
        OxSpanCompare.SortStable(leadings, OxSpanCompare.SafeFloatCmp);
        float leading = leadings[leadings.Count / 2];
        int onGrid = other.Count(y =>
        {
            float offset = (grid[0] - y) % leading;
            if (offset < 0.0f) offset += leading;
            return offset <= 0.5f || leading - offset <= 0.5f;
        });
        return onGrid * 2 > other.Count;
    }

    // ── Halves under one repeated header ────────────────────────────────────────

    /// <summary>
    /// A table set in two halves, its header written twice on one line, is read half by half. A page that has none is
    /// left as it is.
    /// </summary>
    internal static bool ReadRepeatedHeaderHalves(List<OxTextSpan> spans)
    {
        if (RepeatedHeader(spans) is not var (top, gutter)) return false;
        var (above, below) = Split(spans, s => s.Bbox.Y > top + ProseLineYTolerance);
        var (left, right) = Split(below, s => s.Bbox.X + s.Bbox.Width * 0.5f < gutter);
        Replace(spans, above, left, right);
        return true;
    }

    private static (float Top, float Gutter)? RepeatedHeader(List<OxTextSpan> spans)
    {
        var usable = spans.FindAll(IsUsable);
        if (ContentBounds(usable) is not var (min, max) || max - min < MinTwoColumnContentWidth) return null;
        int tried = 0;
        foreach (var line in Lines(usable))
        {
            Cancel.ThrowIfRequested();
            if (HeaderCorridor(line) is not var (from, to)) continue;
            // Each candidate reads the page below it, and a page has one such header.
            if (++tried > 64) return null;
            float top = line.Max(s => s.Bbox.Y);
            var body = usable.FindAll(s => s.Bbox.Y <= top + ProseLineYTolerance);
            if (WidestEmptyMiddle(body, from, to) is not { } gutter) continue;
            if (MathF.Abs(gutter - (min + max) * 0.5f) > (max - min) * 0.1f) continue;
            var (left, right) = Split(body, s => s.Bbox.X + s.Bbox.Width <= gutter);
            if (StandSideBySide(ProseBaselines(left, labelsOnly: true), ProseBaselines(right, labelsOnly: true)))
                return (top, gutter);
        }
        return null;
    }

    /// <summary>The gap between the two halves of a line that says the same words twice.</summary>
    private static (float From, float To)? HeaderCorridor(List<OxTextSpan> line)
    {
        var words = line.SelectMany(s => s.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToList();
        int half = words.Count / 2;
        if (words.Count % 2 != 0) return null;
        for (int i = 0; i < half; i++) if (words[i] != words[half + i]) return null;
        if (words.Take(half).Count(w => w.Any(char.IsLetter)) < 2) return null;

        int before = 0, split = -1;
        for (int i = 0; i < line.Count && split < 0; i++)
        {
            if (before == half) split = i;
            before += line[i].Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        }
        if (split <= 0) return null;
        float from = line.Take(split).Max(s => s.Bbox.X + s.Bbox.Width), to = line[split].Bbox.X;
        return to > from ? (from, to) : null;
    }

    private static float? WidestEmptyMiddle(List<OxTextSpan> spans, float start, float end)
    {
        var extents = spans.ConvertAll(s => (Left: s.Bbox.X, Right: s.Bbox.X + s.Bbox.Width))
            .FindAll(e => e.Right > start && e.Left < end);
        OxSpanCompare.SortStable(extents, (a, b) => OxSpanCompare.SafeFloatCmp(a.Left, b.Left));
        extents.Add((end, end));
        float reached = start, bestGap = 0.0f, middle = 0.0f;
        foreach (var (left, right) in extents)
        {
            if (left - reached > bestGap) (bestGap, middle) = (left - reached, (reached + left) / 2.0f);
            reached = MathF.Max(reached, right);
        }
        return bestGap >= MinColumnGutter ? middle : null;
    }

    // ── Stamps in the margin ────────────────────────────────────────────────────

    /// <summary>Takes the turned runs that stand wholly beside the upright text, to be read after it.</summary>
    private static List<OxTextSpan> TakeRotatedMarginRuns(List<OxTextSpan> spans)
    {
        var none = new List<OxTextSpan>();
        var ink = spans.FindAll(OxDenseColumns.HasInk);
        var upright = ink.FindAll(OxPageAssembler.IsUnrotated);
        int rotated = ink.Count - upright.Count;
        if (rotated == 0 || upright.Count <= rotated || ContentBounds(upright) is not var (left, right)) return none;
        var (runs, rest) = Split(spans, s =>
        {
            if (OxPageAssembler.IsUnrotated(s)) return false;
            var (from, to) = PageExtentX(s);
            return to <= left || from >= right;
        });
        if (runs.Count > 0) Replace(spans, rest);
        return runs;
    }

    /// <summary>A turned run's extent on the page's x axis: its box is laid out along its own baseline.</summary>
    private static (float From, float To) PageExtentX(OxTextSpan s)
    {
        var (sin, cos) = MathF.SinCos(s.RotationDegrees * MathF.PI / 180.0f);
        float along = cos * s.Bbox.Width, across = (s.Mirrored ? sin : -sin) * s.Bbox.Height;
        return (s.Bbox.X + MathF.Min(along, 0.0f) + MathF.Min(across, 0.0f),
            s.Bbox.X + MathF.Max(along, 0.0f) + MathF.Max(across, 0.0f));
    }

    // ── A dot between two words ─────────────────────────────────────────────────

    /// <summary>
    /// Puts a <c>•</c> or <c>·</c> set in another font between two runs of one sentence back between them: its box is
    /// centred on the line although its baseline is not the line's.
    /// </summary>
    private static void KeepInlineSymbolsInTheirSentence(List<OxTextSpan> spans)
    {
        if (!spans.Exists(s => s.Text is "•" or "·")) return;
        var centres = new List<(int Index, float Centre)>();
        for (int i = 0; i < spans.Count; i++)
        {
            var s = spans[i];
            if (!IsUsable(s) || !OxPageAssembler.IsHorizontalLtr(s) || !(s.FontSize > 0.0f && float.IsFinite(s.FontSize))) continue;
            float centre = Baseline(s) + s.Bbox.Height * 0.5f;
            if (float.IsFinite(centre)) centres.Add((i, centre));
        }
        OxSpanCompare.SortStable(centres, (a, b) => OxSpanCompare.SafeFloatCmp(b.Centre, a.Centre));

        var symbolAfter = new Dictionary<int, int>();
        for (int start = 0; start < centres.Count;)
        {
            int end = start + 1;
            while (end < centres.Count && MathF.Abs(centres[start].Centre - centres[end].Centre) <= InlineSymbolTolerance) end++;
            var row = centres.GetRange(start, end - start).ConvertAll(c => c.Index);
            OxSpanCompare.SortStable(row, (a, b) => OxSpanCompare.SafeFloatCmp(spans[a].Bbox.X, spans[b].Bbox.X));
            for (int k = 0; k + 2 < row.Count; k++)
            {
                OxTextSpan left = spans[row[k]], symbol = spans[row[k + 1]], right = spans[row[k + 2]];
                if (row[k] < row[k + 2]
                    && (k == 0 || spans[row[k - 1]].Bbox.X + spans[row[k - 1]].Bbox.Width <= left.Bbox.X)
                    && (k + 3 >= row.Count || spans[row[k + 3]].Bbox.X >= right.Bbox.X + right.Bbox.Width)
                    && IsInlineSymbol(left, symbol, right))
                    symbolAfter[row[k]] = row[k + 1];
            }
            start = end;
        }
        if (symbolAfter.All(pair => pair.Key + 1 == pair.Value)) return;

        var symbols = symbolAfter.Values.ToHashSet();
        var ordered = new List<OxTextSpan>(spans.Count);
        for (int i = 0; i < spans.Count; i++)
        {
            if (symbols.Contains(i)) continue;
            ordered.Add(spans[i]);
            if (symbolAfter.TryGetValue(i, out int symbol)) ordered.Add(spans[symbol]);
        }
        Replace(spans, ordered);
    }

    private static float Baseline(OxTextSpan s) => s.Bbox.Y + s.TextRise * s.FontSize;

    private static bool IsInlineSymbol(OxTextSpan left, OxTextSpan symbol, OxTextSpan right)
    {
        static bool SameLook(OxTextSpan a, OxTextSpan b) =>
            a.FontWeight == b.FontWeight && a.IsItalic == b.IsItalic && a.Color.Equals(b.Color) && Equals(a.McidScope, b.McidScope);
        if (symbol.Text is not ("•" or "·") || !SameLook(left, symbol) || !SameLook(left, right)
            || left.FontName != right.FontName || left.FontSize != right.FontSize || left.IsMonospace || right.IsMonospace
            || MathF.Abs(Baseline(left) - Baseline(right)) > InlineSymbolTolerance
            || !char.IsWhiteSpace(left.Text[^1]) || !char.IsLetter(right.Text[0]))
            return false;
        float before = symbol.Bbox.X - (left.Bbox.X + left.Bbox.Width);
        float after = right.Bbox.X - (symbol.Bbox.X + symbol.Bbox.Width);
        return before >= 0.0f && before <= symbol.Bbox.Width && after >= 0.0f && after <= symbol.Bbox.Width
            && ProseLike(new List<OxTextSpan> { left, right });
    }
}
