using XRay.Content.Core;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Layout;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// Passes over a page's ordered spans that read a band of rows by its columns: two code listings side
/// by side, side-by-side bullet lists, and a table header whose cells stack a different number of lines.
/// Ported from <c>xberg/src/pdf/native/hierarchy/{side_by_side_listings,side_by_side_bullets,stacked_header_band}.rs</c>
/// and <c>table_core/overlap.rs</c>.
/// </summary>
internal static class PdfSpanBands
{
    private const float SameRowFraction = 0.2f;
    private const int MaxBandRows = 128;
    private const float MinListingCorridor = 2f, MinBulletCorridor = 1f;
    private const int MinListingRows = 3, MaxLabelWords = 3;
    private const int MinColumnLines = 3, MinBulletLines = 3;
    private const float ColumnTolerance = 4f;
    private const float MaxBandHeightRatio = 1.2f, TouchingRunGap = 0.15f, StackedRowStep = 1f;
    private const int StackedRows = 3, StackedRowWords = 2, StackedColumns = 2;

    private readonly record struct Row(int Start, int End);

    private static bool HasInk(OxTextSpan span) => !string.IsNullOrWhiteSpace(span.Text);

    private static bool IsUpright(OxTextSpan span) =>
        span.RotationDegrees == 0f && float.IsFinite(span.Bbox.X) && float.IsFinite(span.Bbox.Y)
        && float.IsFinite(span.Bbox.Width) && float.IsFinite(span.Bbox.Height) && span.Bbox.Height > 0f;

    /// <summary>Runs of consecutive spans on one baseline; a whitespace span joins the row it follows.</summary>
    private static List<Row> Rows(List<OxTextSpan> spans)
    {
        var rows = new List<Row>();
        OxTextSpan? anchor = null;
        for (int i = 0; i < spans.Count; i++)
        {
            var span = spans[i];
            bool ink = HasInk(span);
            if (rows.Count > 0 && (!ink || anchor is not null && Math.Abs(span.Bbox.Y - anchor.Bbox.Y)
                    <= SameRowFraction * Math.Min(anchor.Bbox.Height, span.Bbox.Height)))
            {
                rows[^1] = rows[^1] with { End = i + 1 };
                continue;
            }
            rows.Add(new Row(i, i + 1));
            anchor = ink ? span : null;
        }
        return rows;
    }

    private static float? MedianHeight(IEnumerable<OxTextSpan> spans)
    {
        var heights = spans.Select(s => s.Bbox.Height).Order().ToList();
        return heights.Count == 0 ? null : heights[heights.Count / 2];
    }

    private static void SortBand(List<OxTextSpan> spans, int start, int end, IReadOnlyList<int> keys)
    {
        var ordered = Enumerable.Range(0, end - start).OrderBy(i => keys[i]).Select(i => spans[start + i]).ToList();
        for (int i = 0; i < ordered.Count; i++) spans[start + i] = ordered[i];
    }

    /// <summary>Merges extents whose gap is below <paramref name="corridor"/> into columns.</summary>
    private static List<(float Left, float Right)> SplitColumns(List<(float Left, float Right)> extents, float corridor)
    {
        extents.Sort((a, b) => a.Left.CompareTo(b.Left));
        var columns = new List<(float Left, float Right)>();
        foreach (var (left, right) in extents)
        {
            if (columns.Count > 0 && (left <= columns[^1].Right || left - columns[^1].Right < corridor))
                columns[^1] = (columns[^1].Left, Math.Max(columns[^1].Right, right));
            else columns.Add((left, right));
        }
        return columns;
    }

    // ── code listings ───────────────────────────────────────────────────────────────

    /// <summary>Reads every band that sets two code listings side by side one listing after the other.</summary>
    public static void ReadSideBySideListings(List<OxTextSpan> spans)
    {
        if (spans.Count(s => IsStatement(s.Text.Trim())) < 2 * MinListingRows) return;
        var rows = Rows(spans);
        float corridor = (MedianHeight(spans.Where(HasInk)) ?? 0f) * MinListingCorridor;
        for (int first = 0; first < rows.Count;)
        {
            Cancel.ThrowIfRequested();
            if (ListingBand(spans, rows, first, corridor) is not var (start, end, split)) { first++; continue; }
            var (from, to) = (rows[start].Start, rows[end].End);
            var keys = new int[to - from];
            float middle = (split.Left + split.Right) * 0.5f;
            int inkSide = 0;
            for (int i = from; i < to; i++)
            {
                var box = spans[i].Bbox;
                int side = box.X + box.Width * 0.5f < middle ? 0 : 1;
                if (HasInk(spans[i])) inkSide = side;
                else if (box.X < split.Right && box.X + box.Width > split.Left) side = inkSide;
                keys[i - from] = side;
            }
            SortBand(spans, from, to, keys);
            first = end + 1;
        }
    }

    private static (int Start, int End, (float Left, float Right) Split)? ListingBand(
        List<OxTextSpan> spans, List<Row> rows, int first, float corridor)
    {
        var occupied = new List<(float, float)>();
        (int Count, (float Left, float Right) Split)? band = null;
        for (int r = first; r < Math.Min(rows.Count, first + MaxBandRows); r++)
        {
            bool upright = true;
            for (int i = rows[r].Start; i < rows[r].End && upright; i++)
            {
                if (!HasInk(spans[i])) continue;
                upright = IsUpright(spans[i]);
                occupied.Add((spans[i].Bbox.X, spans[i].Bbox.X + spans[i].Bbox.Width));
            }
            if (!upright) break;
            occupied = SplitColumns(occupied, 0f);
            (float Left, float Right)? widest = null;
            for (int c = 1; c < occupied.Count; c++)
            {
                var gap = (Left: occupied[c - 1].Item2, Right: occupied[c].Item1);
                if (gap.Right - gap.Left >= corridor && (widest is not { } w || gap.Right - gap.Left >= w.Right - w.Left)) widest = gap;
            }
            if (widest is { } split) band = (r - first + 1, split);
            else if (band is not null) break;
        }
        if (band is not { } found) return null;

        float middle = (found.Split.Left + found.Split.Right) * 0.5f;
        var lines = new List<string[]>();
        for (int r = first; r < first + found.Count; r++)
        {
            var sides = new[] { new List<string>(), new List<string>() };
            for (int i = rows[r].Start; i < rows[r].End; i++)
                if (HasInk(spans[i]))
                    sides[spans[i].Bbox.X + spans[i].Bbox.Width * 0.5f < middle ? 0 : 1].Add(spans[i].Text.Trim());
            lines.Add([string.Join(' ', sides[0]), string.Join(' ', sides[1])]);
        }
        static bool TwoSided(string[] line) => line[0].Length > 0 && line[1].Length > 0;
        static bool HoldsCode(string[] line) => Array.Exists(line, s => IsStatement(s) || IsComment(s));
        int start = lines.FindIndex(TwoSided), end = lines.FindLastIndex(l => TwoSided(l) && HoldsCode(l));
        if (start < 0 || end < start) return null;
        while (end + 1 < lines.Count && HoldsCode(lines[end + 1])) end++;
        if (end + 1 < lines.Count && TwoSided(lines[end + 1]) && Array.TrueForAll(lines[end + 1], IsLabel)) end++;
        for (int side = 0; side < 2; side++)
        {
            var text = lines.GetRange(start, end - start + 1).Select(l => l[side]).Where(l => l.Length > 0).ToList();
            int statements = text.Count(IsStatement);
            if (statements < MinListingRows || (statements + text.Count(IsComment)) * 2 < text.Count
                || !text.Exists(l => l.EndsWith('{')) || !text.Exists(l => l.StartsWith('}'))) return null;
        }
        return (first + start, first + end, found.Split);
    }

    private static bool IsStatement(string line) => line.Length > 0 && line[^1] is '{' or '}' or ';';
    private static bool IsComment(string line) => line.StartsWith("//", StringComparison.Ordinal);
    private static bool IsLabel(string line) =>
        line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length <= MaxLabelWords
        && !IsStatement(line) && !IsComment(line);

    // ── bullet lists ────────────────────────────────────────────────────────────────

    /// <summary>Reads every band of side-by-side bullet lists column by column.</summary>
    public static void ReadSideBySideBulletColumns(List<OxTextSpan> spans)
    {
        var rows = Rows(spans);
        var bulletRows = rows.ConvertAll(row =>
        {
            for (int i = row.Start; i < row.End; i++)
                if (HasInk(spans[i]) && IsUpright(spans[i]) && spans[i].Text.Trim() is var text
                    && (text.Length == 1 && IsMarker(text[0]) || OpensBulletedItem(text))) return true;
            return false;
        });
        if (bulletRows.Count(b => b) < MinBulletLines
            || MedianHeight(spans.Where(s => HasInk(s) && IsUpright(s))) is not { } height) return;
        for (int first = 0; first < rows.Count;)
        {
            Cancel.ThrowIfRequested();
            if (BulletBand(spans, rows, bulletRows, first, height * MinBulletCorridor) is not var (start, end, columns))
            {
                first++;
                continue;
            }
            var (from, to) = (rows[start].Start, rows[end].End);
            var keys = new int[to - from];
            for (int i = from; i < to; i++)
                keys[i - from] = IsUpright(spans[i]) ? ColumnIndex(columns, Centre(spans[i])) + 1 : 0;
            SortBand(spans, from, to, keys);
            first = end + 1;
        }
    }

    private static float Centre(OxTextSpan span) => span.Bbox.X + span.Bbox.Width * 0.5f;

    private static int ColumnIndex(List<(float Left, float Right)> columns, float x)
    {
        int best = 0;
        float distance = float.PositiveInfinity;
        for (int c = 0; c < columns.Count; c++)
        {
            float away = x < columns[c].Left ? columns[c].Left - x : Math.Max(x - columns[c].Right, 0f);
            if (away < distance) (best, distance) = (c, away);
        }
        return best;
    }

    private static (int Start, int End, List<(float Left, float Right)> Columns)? BulletBand(
        List<OxTextSpan> spans, List<Row> rows, List<bool> bulletRows, int start, float corridor)
    {
        List<OxTextSpan> Upright(int r) =>
            spans.GetRange(rows[r].Start, rows[r].End - rows[r].Start).FindAll(s => HasInk(s) && IsUpright(s));
        static (float, float) Extent(OxTextSpan s) => (s.Bbox.X, s.Bbox.X + Math.Max(s.Bbox.Width, 0f));

        // Two columns stay apart only while each merged extent does, so the merged ones stand for the rows read.
        var columns = new List<(float Left, float Right)>();
        int rawEnd = -1;
        for (int r = start; r < Math.Min(rows.Count, start + MaxBandRows); r++)
        {
            columns.AddRange(Upright(r).Select(Extent));
            columns = SplitColumns(columns, corridor);
            if (columns.Count >= 2) rawEnd = r;
            else if (rawEnd >= 0) break;
        }
        if (rawEnd < 0) return null;
        int first = bulletRows.FindIndex(start, rawEnd - start + 1, b => b);
        if (first < 0) return null;
        columns = [];
        int end = first;
        for (int r = first; r <= rawEnd; r++)
        {
            var upright = Upright(r);
            if (!bulletRows[r])
            {
                if (upright.Count == 0) continue;
                if (columns.Count > 0 && !upright.TrueForAll(s => columns.Exists(c =>
                        Centre(s) >= c.Left - ColumnTolerance && Centre(s) <= c.Right + ColumnTolerance))) break;
            }
            columns.AddRange(upright.Select(Extent));
            columns = SplitColumns(columns, corridor);
            end = r;
        }
        if (columns.Count < 2) return null;
        var lines = columns.ConvertAll(_ => new List<string>());
        for (int r = first; r <= end; r++)
            foreach (var cell in Upright(r).GroupBy(s => ColumnIndex(columns, Centre(s))))
                lines[cell.Key].Add(string.Join(' ', cell.Select(s => s.Text.Trim())));
        return lines.Count(ReadsAsBulletColumn) >= 2
            && lines.TrueForAll(l => l.Count < MinColumnLines || ReadsAsBulletColumn(l))
            ? (first, end, columns)
            : null;
    }

    private static bool ReadsAsBulletColumn(List<string> lines)
    {
        int bullets = lines.Count(OpensBulletedItem);
        return lines.Count >= MinColumnLines && bullets >= MinBulletLines && bullets * 2 >= lines.Count;
    }

    internal static bool IsMarker(char c) => PdfListMarker.IsBulletGlyph(c) || c is '-' or '\u2013' or '\u2014';

    /// <summary>
    /// Whether a line opens with a bullet or dash marker followed by a word. Repeated markers are one
    /// nested item; a marker touching a word is punctuation (<c>opens_bulleted_item</c>).
    /// </summary>
    internal static bool OpensBulletedItem(string line)
    {
        int at = 0;
        while (at < line.Length && char.IsWhiteSpace(line[at])) at++;
        while (at < line.Length && IsMarker(line[at]))
        {
            int after = at + 1;
            at = after;
            while (at < line.Length && char.IsWhiteSpace(line[at])) at++;
            if (at > after && at < line.Length && char.IsLetter(line[at])) return true;
        }
        return false;
    }

    // ── stacked header bands ────────────────────────────────────────────────────────

    /// <summary>
    /// Reads a header band cell by cell where the cells' centred lines interleave into rows closer
    /// together than lines of text.
    /// </summary>
    public static void ReadStackedHeaderBands(List<OxTextSpan> spans)
    {
        var rows = Rows(spans);
        for (int first = 0, last; first < rows.Count; first = last + 1)
        {
            last = first;
            while (last + 1 < rows.Count && RowsStack(spans, rows[last], rows[last + 1])) last++;
            if (last + 1 - first >= StackedRows) ReorderStackedBand(spans, rows[first].Start, rows[last].End);
        }
    }

    private static bool RowsStack(List<OxTextSpan> spans, Row upperRow, Row lowerRow)
    {
        List<OxTextSpan> Ink(Row row) => spans.GetRange(row.Start, row.End - row.Start).FindAll(HasInk);
        if (upperRow.End - upperRow.Start < StackedRowWords || lowerRow.End - lowerRow.Start < StackedRowWords) return false;
        // The step is the cheapest test, and prose fails it.
        var (upper, lower) = (Ink(upperRow), Ink(lowerRow));
        if (upper.Count < StackedRowWords || lower.Count < StackedRowWords) return false;
        var both = upper.Concat(lower).ToList();
        if (!both.TrueForAll(IsUpright)) return false;
        float shortest = both.Min(s => s.Bbox.Height), step = upper[0].Bbox.Y - lower[0].Bbox.Y;
        if (both.Max(s => s.Bbox.Height) > MaxBandHeightRatio * shortest || step <= 0f || step >= StackedRowStep * shortest) return false;
        static float Right(OxTextSpan s) => s.Bbox.X + s.Bbox.Width;
        if (!(upper.Min(s => s.Bbox.X) < lower.Max(Right) && lower.Min(s => s.Bbox.X) < upper.Max(Right))) return false;
        // Both rows sorted by their left edge, an overlap is one of a pair of neighbours.
        both.Sort((a, b) => a.Bbox.X.CompareTo(b.Bbox.X));
        var inUpper = new HashSet<OxTextSpan>(upper, ReferenceEqualityComparer.Instance);
        float upperEnd = float.NegativeInfinity, lowerEnd = float.NegativeInfinity;
        foreach (var span in both)
        {
            bool isUpper = inUpper.Contains(span);
            if (span.Bbox.X < (isUpper ? lowerEnd : upperEnd)) return false;
            if (isUpper) upperEnd = Math.Max(upperEnd, Right(span));
            else lowerEnd = Math.Max(lowerEnd, Right(span));
        }
        return true;
    }

    private static void ReorderStackedBand(List<OxTextSpan> spans, int start, int end)
    {
        var band = spans.GetRange(start, end - start);
        var extents = band.ConvertAll(s => (Left: s.Bbox.X, Right: s.Bbox.X + (HasInk(s) ? Math.Max(s.Bbox.Width, 0f) : 0f)));
        static bool SameRow(OxTextSpan a, OxTextSpan b) =>
            Math.Abs(a.Bbox.Y - b.Bbox.Y) <= SameRowFraction * Math.Min(a.Bbox.Height, b.Bbox.Height);
        // Runs that touch on one row spell one word and share one extent.
        for (int word = 0, i = 1; i <= band.Count; i++)
        {
            if (i < band.Count && HasInk(band[i - 1]) && HasInk(band[i]) && SameRow(band[i - 1], band[i])
                && Math.Abs(band[i].Bbox.X - (band[i - 1].Bbox.X + Math.Max(band[i - 1].Bbox.Width, 0f)))
                    <= TouchingRunGap * Math.Min(band[i - 1].Bbox.Height, band[i].Bbox.Height)) continue;
            var joined = (extents.GetRange(word, i - word).Min(e => e.Left), extents.GetRange(word, i - word).Max(e => e.Right));
            for (int k = word; k < i; k++) extents[k] = joined;
            word = i;
        }
        var columns = new List<(float Right, List<OxTextSpan> Members)>();
        foreach (int i in Enumerable.Range(0, band.Count).OrderBy(i => extents[i].Left))
        {
            if (columns.Count > 0 && extents[i].Left < columns[^1].Right)
            {
                columns[^1].Members.Add(band[i]);
                columns[^1] = (Math.Max(columns[^1].Right, extents[i].Right), columns[^1].Members);
            }
            else columns.Add((extents[i].Right, [band[i]]));
        }
        if (columns.Count(c => c.Members.FindAll(HasInk) is { Count: > 1 } ink && ink.Exists(s => !SameRow(ink[0], s))) < StackedColumns) return;
        int at = start;
        foreach (var column in columns)
            foreach (var span in column.Members.OrderByDescending(s => s.Bbox.Y).ThenBy(s => s.Bbox.X)) spans[at++] = span;
    }
}
