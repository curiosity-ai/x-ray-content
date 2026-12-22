// Ported from xberg `pdf/native/hierarchy/stacked_header_band.rs`, `side_by_side_listings.rs` and
// `side_by_side_bullets.rs`, with the extent helpers of `table_core/overlap.rs`.
using System;
using System.Collections.Generic;
using System.Linq;
using XRay.Content.Core;
using XRay.Content.Internal.PdfOxide.Layout;

namespace XRay.Content.Internal.PdfOxide.Text;

/// <summary>
/// Blocks that a top-to-bottom order reads across although each is read down: the cells of a table header set over
/// several lines, two program listings, and two columns of bulleted items.
/// </summary>
internal static class OxSideBySide
{
    private const float SameRowFraction = 0.2f;
    private const int MaxBandRows = 128;

    /// <summary>Consecutive spans on one baseline, <c>[Start, End)</c>. A blank span belongs to the row before it.</summary>
    private readonly record struct Row(int Start, int End);

    private static List<Row> SequenceRows(List<OxTextSpan> spans)
    {
        var rows = new List<Row>();
        OxTextSpan? anchor = null;
        for (int i = 0; i < spans.Count; i++)
        {
            var span = spans[i];
            bool ink = OxDenseColumns.HasInk(span);
            bool joins = !ink || (anchor is not null && MathF.Abs(span.Bbox.Y - anchor.Bbox.Y)
                <= SameRowFraction * MathF.Min(anchor.Bbox.Height, span.Bbox.Height));
            if (joins && rows.Count > 0)
            {
                rows[^1] = new Row(rows[^1].Start, i + 1);
                continue;
            }
            rows.Add(new Row(i, i + 1));
            anchor = ink ? span : null;
        }
        return rows;
    }

    private static bool IsUpright(OxTextSpan span) =>
        OxPageAssembler.IsUnrotated(span)
        && float.IsFinite(span.Bbox.X) && float.IsFinite(span.Bbox.Y)
        && float.IsFinite(span.Bbox.Width) && float.IsFinite(span.Bbox.Height) && span.Bbox.Height > 0.0f;

    /// <summary>Rewrites <c>[start, start + order.Count)</c> with the spans <paramref name="order"/> names, counted from start.</summary>
    private static void Rearrange(List<OxTextSpan> spans, int start, List<int> order)
    {
        var moved = order.ConvertAll(i => spans[start + i]);
        for (int k = 0; k < moved.Count; k++) spans[start + k] = moved[k];
    }

    private static float Median(List<OxTextSpan> spans, Predicate<OxTextSpan> of)
    {
        var heights = spans.FindAll(of).ConvertAll(s => s.Bbox.Height);
        OxSpanCompare.SortStable(heights, OxSpanCompare.SafeFloatCmp);
        return heights.Count == 0 ? 0.0f : heights[heights.Count / 2];
    }

    // ── A table header set over several lines ───────────────────────────────────

    /// <summary>
    /// Reads each column of a stacked header down before the next: rows less than a line apart whose words stand
    /// beside, not under, each other.
    /// </summary>
    public static void ReadStackedHeaderBands(List<OxTextSpan> spans)
    {
        var rows = SequenceRows(spans);
        for (int first = 0; first < rows.Count;)
        {
            Cancel.Every(first, 0xFF);
            int last = first;
            while (last + 1 < rows.Count && RowsStack(spans, rows[last], rows[last + 1])) last++;
            if (last + 1 - first >= 3) ReorderBand(spans, rows[first].Start, rows[last].End);
            first = last + 1;
        }
    }

    private static bool RowsStack(List<OxTextSpan> spans, Row upperRow, Row lowerRow)
    {
        var upper = spans.GetRange(upperRow.Start, upperRow.End - upperRow.Start).FindAll(OxDenseColumns.HasInk);
        var lower = spans.GetRange(lowerRow.Start, lowerRow.End - lowerRow.Start).FindAll(OxDenseColumns.HasInk);
        if (upper.Count < 2 || lower.Count < 2) return false;
        float shortest = float.PositiveInfinity, tallest = 0.0f;
        foreach (var span in upper.Concat(lower))
        {
            if (!IsUpright(span)) return false;
            shortest = MathF.Min(shortest, span.Bbox.Height);
            tallest = MathF.Max(tallest, span.Bbox.Height);
        }
        if (tallest > 1.2f * shortest) return false;
        float step = upper[0].Bbox.Y - lower[0].Bbox.Y;
        if (!(step > 0.0f && step < shortest)) return false;

        // One sweep over both rows by left edge: an extent overlaps one of the other row when it starts before the
        // furthest right edge that row has reached.
        var extents = upper.ConvertAll(s => (s.Bbox.X, Right: s.Bbox.X + s.Bbox.Width, Upper: true));
        extents.AddRange(lower.ConvertAll(s => (s.Bbox.X, Right: s.Bbox.X + s.Bbox.Width, Upper: false)));
        OxSpanCompare.SortStable(extents, (a, b) => OxSpanCompare.SafeFloatCmp(a.X, b.X));
        float upperEdge = float.NegativeInfinity, lowerEdge = float.NegativeInfinity;
        foreach (var (left, right, isUpper) in extents)
        {
            if (left < (isUpper ? lowerEdge : upperEdge)) return false;
            if (isUpper) upperEdge = MathF.Max(upperEdge, right);
            else lowerEdge = MathF.Max(lowerEdge, right);
        }
        return upper.Min(s => s.Bbox.X) < lowerEdge && lower.Min(s => s.Bbox.X) < upperEdge;
    }

    private static void ReorderBand(List<OxTextSpan> spans, int start, int end)
    {
        var band = spans.GetRange(start, end - start);
        var extents = band.ConvertAll(s =>
            (Left: s.Bbox.X, Right: s.Bbox.X + (OxDenseColumns.HasInk(s) ? MathF.Max(s.Bbox.Width, 0.0f) : 0.0f)));

        // Runs that touch are one word and stay together.
        for (int wordStart = 0, i = 1; i <= band.Count; i++)
        {
            if (i < band.Count)
            {
                float height = MathF.Min(band[i - 1].Bbox.Height, band[i].Bbox.Height);
                if (OxDenseColumns.HasInk(band[i - 1]) && OxDenseColumns.HasInk(band[i])
                    && MathF.Abs(band[i - 1].Bbox.Y - band[i].Bbox.Y) <= SameRowFraction * height
                    && MathF.Abs(extents[i].Left - extents[i - 1].Right) <= 0.15f * height)
                    continue;
            }
            float left = float.PositiveInfinity, right = float.NegativeInfinity;
            for (int k = wordStart; k < i; k++)
            {
                left = MathF.Min(left, extents[k].Left);
                right = MathF.Max(right, extents[k].Right);
            }
            for (int k = wordStart; k < i; k++) extents[k] = (left, right);
            wordStart = i;
        }

        var byLeft = Enumerable.Range(0, band.Count).ToList();
        OxSpanCompare.SortStable(byLeft, (a, b) => OxSpanCompare.SafeFloatCmp(extents[a].Left, extents[b].Left));
        var columns = new List<List<int>>();
        float edge = float.NegativeInfinity;
        foreach (int i in byLeft)
        {
            if (columns.Count > 0 && extents[i].Left < edge) edge = MathF.Max(edge, extents[i].Right);
            else
            {
                columns.Add(new List<int>());
                edge = extents[i].Right;
            }
            columns[^1].Add(i);
        }
        if (columns.Count(column => StacksTwoRows(band, column)) < 2) return;
        foreach (var column in columns)
            OxSpanCompare.SortStable(column, (a, b) =>
            {
                int byY = OxSpanCompare.SafeFloatCmp(band[b].Bbox.Y, band[a].Bbox.Y);
                return byY != 0 ? byY : OxSpanCompare.SafeFloatCmp(band[a].Bbox.X, band[b].Bbox.X);
            });
        Rearrange(spans, start, columns.SelectMany(column => column).ToList());
    }

    private static bool StacksTwoRows(List<OxTextSpan> band, List<int> column)
    {
        var ink = column.ConvertAll(i => band[i]).FindAll(OxDenseColumns.HasInk);
        return ink.Exists(s => MathF.Abs(s.Bbox.Y - ink[0].Bbox.Y)
            > SameRowFraction * MathF.Min(ink[0].Bbox.Height, s.Bbox.Height));
    }

    // ── Two listings side by side ───────────────────────────────────────────────

    private const int MinListingRows = 3;

    /// <summary>
    /// Reads two program listings set side by side one after the other. Each side has to open and close a block and be
    /// code in at least half of its lines.
    /// </summary>
    public static void ReadListings(List<OxTextSpan> spans)
    {
        if (spans.Count(s => IsStatement(s.Text.AsSpan().Trim())) < 2 * MinListingRows) return;
        var rows = SequenceRows(spans);
        float minCorridor = Median(spans, OxDenseColumns.HasInk) * 2.0f;
        var evidence = CodeEvidence(spans, rows);
        var extents = new RowExtents(spans, rows, 0.0f, touching: true, wholeRows: true);
        for (int first = 0; first < rows.Count;)
        {
            Cancel.Every(first, 0xF);
            if (!MayHoldListings(evidence, first) || ListingBand(spans, rows, extents, first, minCorridor) is not var (start, end, corridor))
            {
                first++;
                continue;
            }
            ReadListingBand(spans, rows[start].Start, rows[end].End, corridor);
            first = end + 1;
        }
    }

    /// <summary>For each row the runs before it that end as a statement, end in <c>{</c> and start with <c>}</c>.</summary>
    private static (int Statements, int Opens, int Closes)[] CodeEvidence(List<OxTextSpan> spans, List<Row> rows)
    {
        var before = new (int Statements, int Opens, int Closes)[rows.Count + 1];
        for (int r = 0; r < rows.Count; r++)
        {
            var (statements, opens, closes) = before[r];
            for (int i = rows[r].Start; i < rows[r].End; i++)
            {
                var text = spans[i].Text.AsSpan().Trim();
                if (text.IsEmpty) continue;
                if (IsStatement(text)) statements++;
                if (text[^1] == '{') opens++;
                if (text[0] == '}') closes++;
            }
            before[r + 1] = (statements, opens, closes);
        }
        return before;
    }

    /// <summary>Whether the rows a band from <paramref name="first"/> can reach hold what two listings need.</summary>
    private static bool MayHoldListings((int Statements, int Opens, int Closes)[] before, int first)
    {
        var from = before[first];
        var to = before[Math.Min(before.Length - 1, first + MaxBandRows)];
        return to.Statements - from.Statements >= 2 * MinListingRows
            && to.Opens - from.Opens >= 2 && to.Closes - from.Closes >= 2;
    }

    private static bool IsStatement(ReadOnlySpan<char> line) => !line.IsEmpty && line[^1] is '{' or '}' or ';';

    private static bool IsComment(string line) => line.StartsWith("//", StringComparison.Ordinal);

    private static bool IsLabel(string line) =>
        line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length <= 3 && !IsStatement(line) && !IsComment(line);

    private static bool IsLeftOf(OxTextSpan span, (float Left, float Right) corridor) =>
        span.Bbox.X + span.Bbox.Width * 0.5f < (corridor.Left + corridor.Right) * 0.5f;

    private static (int Start, int End, (float Left, float Right) Corridor)? ListingBand(
        List<OxTextSpan> spans, List<Row> rows, RowExtents extents, int first, float minCorridor)
    {
        var occupied = extents.Restart();
        (int Last, (float Left, float Right) Corridor)? band = null;
        int limit = Math.Min(rows.Count, first + MaxBandRows);
        for (int r = first; r < limit; r++)
        {
            if (extents.IsTurned(r) || extents.Covers(occupied)) break;
            extents.AddRow(occupied, r);
            (float Left, float Right)? widest = null;
            for (int k = 1; k < occupied.Count; k++)
            {
                float width = occupied[k].Left - occupied[k - 1].Right;
                if (width >= minCorridor && (widest is not { } w || width >= w.Right - w.Left))
                    widest = (occupied[k - 1].Right, occupied[k].Left);
            }
            if (widest is { } corridor) band = (r, corridor);
            else if (band is not null) break;
        }
        if (band is not { } found) return null;

        var lines = new List<string[]>();
        for (int r = first; r <= found.Last; r++)
        {
            var row = spans.GetRange(rows[r].Start, rows[r].End - rows[r].Start).FindAll(OxDenseColumns.HasInk);
            string Side(bool left) => string.Join(" ",
                row.Where(s => IsLeftOf(s, found.Corridor) == left).Select(s => s.Text.Trim()));
            lines.Add(new[] { Side(true), Side(false) });
        }
        static bool TwoSided(string[] line) => line[0].Length > 0 && line[1].Length > 0;
        static bool HoldsCode(string[] line) => Array.Exists(line, side => IsStatement(side) || IsComment(side));
        int start = lines.FindIndex(TwoSided), end = lines.FindLastIndex(line => TwoSided(line) && HoldsCode(line));
        if (start < 0 || end < start) return null;
        while (end + 1 < lines.Count && HoldsCode(lines[end + 1])) end++;
        if (end + 1 < lines.Count && TwoSided(lines[end + 1]) && Array.TrueForAll(lines[end + 1], IsLabel)) end++;

        bool ReadsAsCode(int side)
        {
            var own = lines.GetRange(start, end + 1 - start).ConvertAll(line => line[side]).FindAll(line => line.Length > 0);
            int statements = own.Count(line => IsStatement(line)), comments = own.Count(IsComment);
            return statements >= MinListingRows && (statements + comments) * 2 >= own.Count
                && own.Exists(line => line[^1] == '{') && own.Exists(line => line[0] == '}');
        }
        return ReadsAsCode(0) && ReadsAsCode(1) ? (first + start, first + end, found.Corridor) : null;
    }

    private static void ReadListingBand(List<OxTextSpan> spans, int start, int end, (float Left, float Right) corridor)
    {
        bool inkRight = false;
        var sides = new[] { new List<int>(), new List<int>() };
        for (int i = start; i < end; i++)
        {
            var span = spans[i];
            bool right = !IsLeftOf(span, corridor);
            if (OxDenseColumns.HasInk(span)) inkRight = right;
            // A blank in the corridor goes with the ink before it.
            else if (span.Bbox.X < corridor.Right && span.Bbox.X + span.Bbox.Width > corridor.Left) right = inkRight;
            sides[right ? 1 : 0].Add(i - start);
        }
        sides[0].AddRange(sides[1]);
        Rearrange(spans, start, sides[0]);
    }

    /// <summary>The extents joined where less than <paramref name="gap"/> lies between them.</summary>
    private static List<(float Left, float Right)> Merge(List<(float Left, float Right)> extents, float gap, bool touching = false)
    {
        OxSpanCompare.SortStable(extents, (a, b) => OxSpanCompare.SafeFloatCmp(a.Left, b.Left));
        var merged = new List<(float Left, float Right)>();
        foreach (var (left, right) in extents)
        {
            if (merged.Count > 0 && (left - merged[^1].Right < gap || (touching && left <= merged[^1].Right)))
                merged[^1] = (merged[^1].Left, MathF.Max(merged[^1].Right, right));
            else merged.Add((left, right));
        }
        return merged;
    }

    /// <summary>
    /// The joined extents of each row, computed once, so that a walk that starts at every row in turn adds a row by
    /// inserting its few extents instead of joining all of them again.
    /// </summary>
    private sealed class RowExtents
    {
        private readonly List<(float Left, float Right)>?[] rows;
        private readonly List<(float Left, float Right)> joined = new();
        private readonly float gap;
        private readonly bool touching;
        private readonly float left = float.PositiveInfinity, right = float.NegativeInfinity;

        /// <param name="wholeRows">Whether a turned run takes its whole row out; without it only the run is left out.</param>
        public RowExtents(List<OxTextSpan> spans, List<Row> source, float gap, bool touching, bool wholeRows)
        {
            (this.gap, this.touching) = (gap, touching);
            rows = new List<(float Left, float Right)>?[source.Count];
            for (int r = 0; r < rows.Length; r++)
            {
                List<(float Left, float Right)>? own = new();
                for (int i = source[r].Start; i < source[r].End && own is not null; i++)
                {
                    if (!OxDenseColumns.HasInk(spans[i])) continue;
                    var box = spans[i].Bbox;
                    if (IsUpright(spans[i])) own.Add((box.X, box.X + MathF.Max(box.Width, 0.0f)));
                    else if (wholeRows) own = null;
                }
                if (own is null) continue;
                rows[r] = own = Merge(own, gap, touching);
                if (own.Count == 0) continue;
                left = MathF.Min(left, own[0].Left);
                right = MathF.Max(right, own[^1].Right);
            }
        }

        public bool IsTurned(int row) => rows[row] is null;

        /// <summary>The one list of joined extents, emptied.</summary>
        public List<(float Left, float Right)> Restart()
        {
            joined.Clear();
            return joined;
        }

        /// <summary>Whether no row can open a gap in <paramref name="extents"/> any more.</summary>
        public bool Covers(List<(float Left, float Right)> extents) =>
            extents.Count == 1 && extents[0].Left <= left && extents[0].Right >= right;

        public void AddRow(List<(float Left, float Right)> extents, int row)
        {
            foreach (var (from, to) in rows[row]!)
            {
                int at = extents.Count;
                while (at > 0 && extents[at - 1].Left > from) at--;
                int first = at, end = at;
                if (first > 0 && Joins(extents[first - 1].Right, from)) first--;
                float reached = to;
                if (first < at) reached = MathF.Max(reached, extents[first].Right);
                while (end < extents.Count && Joins(reached, extents[end].Left))
                    reached = MathF.Max(reached, extents[end++].Right);
                if (first == end)
                {
                    extents.Insert(at, (from, to));
                    continue;
                }
                extents[first] = (first < at ? extents[first].Left : from, reached);
                if (end - first > 1) extents.RemoveRange(first + 1, end - first - 1);
            }
        }

        private bool Joins(float reached, float next) => next - reached < gap || (touching && next <= reached);
    }

    // ── Columns of bulleted items ───────────────────────────────────────────────

    private const int MinColumnLines = 3;

    internal static bool IsMarker(char c) =>
        c is '\u2022' or '\u00B7' or '\u25E6' or '\u25AA' or '\u2023' or '\u27A2' or '\u27A4' or '\u25BA' or '\u25B6'
            or '\u25CB' or '\u25CF' or '-' or '\u2013' or '\u2014';

    /// <summary>A bullet or dash, or several, and then a word (table_reconstruct.rs <c>opens_bulleted_item</c>).</summary>
    internal static bool OpensBulletedItem(string line)
    {
        var rest = line.AsSpan().TrimStart();
        while (rest.Length > 1 && IsMarker(rest[0]))
        {
            rest = rest[1..];
            if (char.IsWhiteSpace(rest[0]))
            {
                rest = rest.TrimStart();
                if (!rest.IsEmpty && char.IsLetter(rest[0])) return true;
            }
            else if (!IsMarker(rest[0])) return false;
        }
        return false;
    }

    /// <summary>Reads columns of bulleted items standing side by side one after the other.</summary>
    public static void ReadBulletColumns(List<OxTextSpan> spans)
    {
        var rows = SequenceRows(spans);
        var marked = rows.ConvertAll(row => RowHasMarker(spans, row));
        if (marked.Count(m => m) < MinColumnLines) return;
        float minCorridor = Median(spans, s => OxDenseColumns.HasInk(s) && IsUpright(s));
        var extents = new RowExtents(spans, rows, minCorridor, touching: false, wholeRows: false);
        int nextMarked = -1;
        // What a band holds follows from its marker and its last row, so one that was turned down is not read again.
        (int Marker, int Last) refused = (-1, -1);
        for (int first = 0; first < rows.Count;)
        {
            Cancel.Every(first, 0xF);
            // A band starts at a marker, so the rows before one are not worth a look.
            if (nextMarked < first && (nextMarked = marked.IndexOf(true, first)) < 0) return;
            if (nextMarked - first >= MaxBandRows)
            {
                first = nextMarked - MaxBandRows + 1;
                continue;
            }
            if (BulletBand(spans, rows, marked, extents, first, nextMarked, ref refused) is not var (start, end, columns))
            {
                first++;
                continue;
            }
            var upright = columns.ConvertAll(_ => new List<int>());
            var order = new List<int>();
            for (int i = rows[start].Start; i < rows[end].End; i++)
                (IsUpright(spans[i]) ? upright[ColumnOf(columns, spans[i])] : order).Add(i - rows[start].Start);
            foreach (var column in upright) order.AddRange(column);
            Rearrange(spans, rows[start].Start, order);
            first = end + 1;
        }
    }

    private static bool RowHasMarker(List<OxTextSpan> spans, Row row)
    {
        for (int i = row.Start; i < row.End; i++)
        {
            if (!IsUpright(spans[i])) continue;
            var text = spans[i].Text.AsSpan().Trim();
            if ((text.Length == 1 && IsMarker(text[0])) || OpensBulletedItem(spans[i].Text)) return true;
        }
        return false;
    }

    private static int ColumnOf(List<(float Left, float Right)> columns, OxTextSpan span)
    {
        float x = span.Bbox.X + span.Bbox.Width * 0.5f, nearest = float.PositiveInfinity;
        int best = 0;
        for (int k = 0; k < columns.Count; k++)
        {
            if (x >= columns[k].Left && x <= columns[k].Right) return k;
            float distance = x < columns[k].Left ? columns[k].Left - x : x - columns[k].Right;
            if (distance < nearest) (nearest, best) = (distance, k);
        }
        return best;
    }

    private static (int Start, int End, List<(float Left, float Right)> Columns)? BulletBand(
        List<OxTextSpan> spans, List<Row> rows, List<bool> marked, RowExtents extents, int first, int marker,
        ref (int Marker, int Last) refused)
    {
        List<OxTextSpan> InkOf(int r) =>
            spans.GetRange(rows[r].Start, rows[r].End - rows[r].Start).FindAll(s => OxDenseColumns.HasInk(s) && IsUpright(s));

        // Extents already joined stay joined, so the columns carry over from row to row.
        int last = -1;
        var columns = extents.Restart();
        int limit = Math.Min(rows.Count, first + MaxBandRows);
        for (int r = first; r < limit && !extents.Covers(columns); r++)
        {
            extents.AddRow(columns, r);
            if (columns.Count >= 2) last = r;
            else if (last >= 0) break;
        }
        if (last < marker || refused == (marker, last)) return null;
        refused = (marker, last);

        int end = marker;
        columns = extents.Restart();
        for (int r = marker; r <= last; r++)
        {
            var ink = InkOf(r);
            if (!marked[r] && ink.Count > 0 && columns.Count > 0
                && !ink.TrueForAll(s => columns.Exists(c =>
                    s.Bbox.X + s.Bbox.Width * 0.5f >= c.Left - 4.0f && s.Bbox.X + s.Bbox.Width * 0.5f <= c.Right + 4.0f)))
                break;
            if (ink.Count == 0 && !marked[r]) continue;
            extents.AddRow(columns, r);
            end = r;
        }
        if (columns.Count < 2) return null;

        var lines = columns.ConvertAll(_ => (All: 0, Bulleted: 0));
        for (int r = marker; r <= end; r++)
            foreach (var cell in InkOf(r).GroupBy(s => ColumnOf(columns, s)))
            {
                bool bulleted = OpensBulletedItem(string.Join(" ", cell.Select(s => s.Text.Trim())));
                lines[cell.Key] = (lines[cell.Key].All + 1, lines[cell.Key].Bulleted + (bulleted ? 1 : 0));
            }
        int lists = lines.Count(c => c.All >= MinColumnLines && c.Bulleted >= 3 && c.Bulleted * 2 >= c.All);
        int longColumns = lines.Count(c => c.All >= MinColumnLines);
        return lists >= 2 && lists == longColumns ? (marker, end, columns.ToList()) : null;
    }
}
