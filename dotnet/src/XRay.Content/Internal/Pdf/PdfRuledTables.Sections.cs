// Joining the pieces a drawn table falls into, and parting the tables one frame holds. Port of
// `merge_vertically_adjacent_tables` to `table_has_ruled_outline` in
// `structure/spatial_table_detector.rs`, and of its table admission rules.
//
// A piece's rows run down the page while merging walks up it, so a merged table keeps the cuts
// between its pieces (`_cuts`) and its rows are put in order once it is known to stay whole.
using System;
using System.Collections.Generic;
using System.Linq;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Layout;

namespace XRay.Content.Internal.Pdf;

internal sealed partial class PdfRuledTables
{
    private const float SectionDividerWidthRatio = 0.80f;
    private const float AdjacentTableMergeGap = 20.0f;
    private const int MergeColumnDifference = 2;
    private const float SeamConnectorJoinTol = 0.1f;

    /// <summary>A table being merged, with the row counts at which its pieces meet.</summary>
    private sealed class Stacked
    {
        public required RuledGrid Table;
        /// <summary>The cuts between pieces that stack as one drawn grid; null once one does not.</summary>
        public List<int>? Cuts;
        public readonly List<int> Fragments = new();
        /// <summary>Whether the table is one of several that repeat the same header down the page.</summary>
        public bool Restarts;
    }

    // ── Merging ──────────────────────────────────────────────────────────────

    private List<Stacked> MergeVerticallyAdjacent(List<RuledGrid> tables, List<Edge> h, List<Edge> v)
    {
        if (tables.Count < 2) return tables.ConvertAll(t => new Stacked { Table = t });
        var ordered = new List<RuledGrid>(tables);
        OxSpanCompare.SortStable(ordered, (a, b) => OxSpanCompare.SafeFloatCmp(
            a.Bbox?.Y ?? float.NegativeInfinity, b.Bbox?.Y ?? float.NegativeInfinity));

        var merged = new List<Stacked>();
        int chain = -1;
        foreach (var table in ordered)
        {
            bool restart = false, join = false;
            if (merged.Count > 0 && Math.Abs(merged[^1].Table.ColCount - table.ColCount) <= MergeColumnDifference
                && merged[^1].Table.Bbox is { } lower && table.Bbox is { } upper
                && !(MathF.Min(MathF.Abs(upper.Top - lower.Bottom), MathF.Abs(lower.Top - upper.Bottom)) > AdjacentTableMergeGap))
            {
                restart = AreSeparateGrids(merged[^1].Table, table, h, v);
                join = !restart;
            }
            if (restart) { if (chain < 0) chain = merged.Count - 1; }
            else if (!join && chain >= 0) { FinishRestartChain(merged, chain); chain = -1; }

            if (join) JoinOnto(merged[^1], table, h, v);
            else merged.Add(new Stacked { Table = table, Cuts = HasRuledOutline(table, h, v) ? new List<int>() : null });
        }
        if (chain >= 0) FinishRestartChain(merged, chain);
        return merged;
    }

    private void JoinOnto(Stacked below, RuledGrid table, List<Edge> h, List<Edge> v)
    {
        var prev = below.Table;
        if (below.Cuts is { } cuts)
        {
            if (StacksAsOneGrid(prev, table) && HasRuledOutline(table, h, v)) cuts.Add(prev.Rows.Count);
            else below.Cuts = null;
        }
        below.Fragments.Add(prev.Rows.Count);
        int columns = Math.Max(prev.ColCount, table.ColCount);
        PadRows(prev, columns);
        PadRows(table, columns);
        if (prev.ColCount != table.ColCount || !SameBoundaries(prev, table)) prev.ColumnBoundaries = null;
        prev.Rows.AddRange(table.Rows);
        prev.ColCount = columns;
        if (prev.Bbox is { } a && table.Bbox is { } b) prev.Bbox = a.Union(b);
        prev.HasHeader |= table.HasHeader;
    }

    private static bool SameBoundaries(RuledGrid a, RuledGrid b) =>
        a.ColumnBoundaries is { } x && b.ColumnBoundaries is { } y && x.Length == y.Length
        && x.Zip(y).All(p => Math.Abs(p.First - p.Second) <= SnapTol);

    private static void PadRows(RuledGrid table, int columns)
    {
        for (int missing = columns - table.ColCount; missing > 0; missing--)
            foreach (var row in table.Rows) row.Cells.Add(new RuledCell("", row.IsHeader));
    }

    private static void FinishRestartChain(List<Stacked> tables, int start)
    {
        for (int i = start; i < tables.Count; i++)
        {
            if (tables[i].Cuts is null && tables[i].Fragments.Count > 0) tables[i].Cuts = new List<int>(tables[i].Fragments);
            tables[i].Restarts = true;
        }
        tables.Reverse(start, tables.Count - start);
    }

    /// <summary>
    /// Whether two grids one above the other are two tables: each is outlined on its own, or the
    /// upper one's header starts over in the lower.
    /// </summary>
    private bool AreSeparateGrids(RuledGrid lower, RuledGrid upper, List<Edge> h, List<Edge> v)
    {
        OxRect low = lower.Bbox!.Value, high = upper.Bbox!.Value;
        if (!HasOpenSeam(low, high, v)) return false;
        _work.Spend(4L * (h.Count + v.Count));
        const float tol = BandRuleSpanTol;
        bool Closed(float y, OxRect box) => h.Exists(e => MathF.Abs(e.Coord - y) <= tol
            && e.Start <= box.Left + tol && e.End >= box.Right - tol);
        if (MathF.Abs(low.Left - high.Left) <= tol && MathF.Abs(low.Right - high.Right) <= tol
            && Closed(low.Bottom, low) && Closed(high.Top, high) && HeaderStartsOver(lower, upper))
            return true;
        return !StacksAsOneGrid(lower, upper) && HasRuledOutline(lower, h, v) && HasRuledOutline(upper, h, v);
    }

    /// <summary>A gap between two grids that no vertical rule bridges.</summary>
    private bool HasOpenSeam(OxRect lower, OxRect upper, List<Edge> v)
    {
        const float tol = BandRuleSpanTol;
        if (!(upper.Top - lower.Bottom > 2.0f * tol)) return false;
        float left = MathF.Min(lower.Left, upper.Left) - tol, right = MathF.Max(lower.Right, upper.Right) + tol;
        float bottom = lower.Bottom + tol, top = upper.Top - tol;
        _work.Spend(v.Count);
        var segments = v.FindAll(e => e.Coord >= left && e.Coord <= right && e.End >= bottom && e.Start <= top);
        segments.Sort((a, b) => a.Coord != b.Coord ? a.Coord.CompareTo(b.Coord) : a.Start.CompareTo(b.Start));
        Edge? run = null;
        foreach (var edge in segments)
        {
            run = run is { } r && r.Coord == edge.Coord && edge.Start <= r.End + SeamConnectorJoinTol
                ? r with { End = MathF.Max(r.End, edge.End) }
                : edge;
            if (run.Value.Start <= bottom && run.Value.End >= top) return false;
        }
        return true;
    }

    private static bool HeaderStartsOver(RuledGrid lower, RuledGrid upper)
    {
        if (lower.ColCount != upper.ColCount || lower.Rows.Count < 4 || upper.Rows.Count < 4) return false;
        static bool Record(RuledRow row) => row.Cells.Count > 0 && HasLetter(row.Cells[0].Text)
            && row.Cells.Skip(1).Count(c => IsNumericCell(c.Text.Trim().Replace(",", "").Replace("$", ""))) >= 3;
        for (int r = 0; r < 2; r++)
        {
            var (a, b) = (lower.Rows[r].Cells, upper.Rows[r].Cells);
            if (a.Count != b.Count || a.Count(c => HasLetter(c.Text)) < 3) return false;
            for (int c = 0; c < a.Count; c++) if (a[c].Text.Trim() != b[c].Text.Trim()) return false;
        }
        return Record(lower.Rows[2]) && Record(upper.Rows[2]) && Record(upper.Rows[^1]);
    }

    private static bool StacksAsOneGrid(RuledGrid lower, RuledGrid upper) =>
        lower.ColCount == upper.ColCount && lower.Bbox is { } a && upper.Bbox is { } b && a.Bottom < b.Top
        && MathF.Abs(a.Left - b.Left) <= BandRuleSpanTol && MathF.Abs(a.Right - b.Right) <= BandRuleSpanTol;

    private bool HasRuledOutline(RuledGrid table, List<Edge> h, List<Edge> v)
    {
        if (table.Bbox is not { } box) return false;
        _work.Spend(2L * (h.Count + v.Count));
        static bool Drawn(List<Edge> edges, float at, float start, float end) =>
            edges.Exists(e => MathF.Abs(e.Coord - at) <= BandRuleSpanTol
                && e.Start <= start + BandRuleSpanTol && e.End >= end - BandRuleSpanTol);
        return Drawn(h, box.Top, box.Left, box.Right) && Drawn(h, box.Bottom, box.Left, box.Right)
            && Drawn(v, box.Left, box.Top, box.Bottom) && Drawn(v, box.Right, box.Top, box.Bottom);
    }

    // ── Section dividers ─────────────────────────────────────────────────────

    private List<RuledGrid> SplitAtSectionDividers(List<Stacked> tables, List<Edge> h, List<Edge> v)
    {
        var result = new List<RuledGrid>();
        foreach (var stacked in tables)
        {
            if (stacked is { Restarts: true, Cuts: { } own }) OrderFragments(stacked.Table.Rows, own);
            var parts = SplitTable(stacked.Table, h, v, stacked.Restarts);
            if (!stacked.Restarts && stacked.Cuts is { } cuts && parts.Count == 1) OrderFragments(parts[0].Rows, cuts);
            result.AddRange(parts);
        }
        return result;
    }

    /// <summary>Puts pieces joined from the bottom of the page up into reading order.</summary>
    private static void OrderFragments(List<RuledRow> rows, List<int> cuts)
    {
        if (cuts.Count == 0 || cuts[^1] >= rows.Count) return;
        int start = 0;
        foreach (int end in cuts.Append(rows.Count))
        {
            rows.Reverse(start, end - start);
            start = end;
        }
        rows.Reverse();
    }

    private List<RuledGrid> SplitTable(RuledGrid table, List<Edge> h, List<Edge> v, bool descending)
    {
        var whole = new List<RuledGrid> { table };
        if (table.Bbox is not { } box || table.Rows.Count < 2 || !(box.Width > 0f)) return whole;

        const float margin = 2.0f, crossMargin = SnapTol + 1.0f;
        var sides = v.FindAll(e => e.Coord >= box.Left - SnapTol && e.Coord <= box.Right + SnapTol);
        var dividers = new List<float>();
        var rules = new List<float>();
        _work.Spend(h.Count + (long)v.Count);
        foreach (var edge in h)
        {
            float y = edge.Coord;
            if (MathF.Min(edge.End, box.Right) - MathF.Max(edge.Start, box.Left) < box.Width * SectionDividerWidthRatio) continue;
            if (y <= box.Top + margin || y >= box.Bottom - margin) continue;
            rules.Add(y);
            _work.Spend(sides.Count);
            if (sides.Count(e => e.Start < y - crossMargin && e.End > y + crossMargin) <= 1) dividers.Add(y);
        }
        if (dividers.Count == 0) return whole;
        dividers = RuledMath.Distinct(dividers, SnapTol);
        rules = RuledMath.Distinct(rules, SnapTol);
        // Every rule of the table dividing it means the rules part its rows, not its sections.
        if (rules.Count >= 2 && dividers.Count == rules.Count) return whole;

        var bounds = table.Rows.ConvertAll(row => RuledMath.Union(row.Cells) is { } b ? (Low: b.Top, High: b.Bottom) : ((float Low, float High)?)null);
        _work.Spend((long)dividers.Count * bounds.Count * 2);
        var cuts = new SortedSet<int>();
        foreach (float y in dividers)
        {
            int cut = descending ? NearestDescendingCut(bounds, y) : NearestCut(bounds, y);
            if (cut >= 0) cuts.Add(cut);
        }
        if (cuts.Count == 0) return whole;

        var nearest = cuts.ToList();
        var exact = ExactCuts(bounds, dividers, nearest);
        if (BuildSections(table, nearest) is not { } sections)
            return SplitAroundUndersized(table, exact ?? nearest) ?? whole;
        if (exact is null || !HasCompleteRows(table) || !IsAdmissibleSection(table)
            || !sections.TrueForAll(IsAdmissibleSection))
            return sections;
        return BuildSections(table, exact) is { } better && better.TrueForAll(IsAdmissibleSection) ? better : sections;
    }

    private static int NearestCut(List<(float Low, float High)?> bounds, float y)
    {
        int best = -1;
        float distance = float.PositiveInfinity;
        for (int i = 0; i + 1 < bounds.Count; i++)
        {
            if (bounds[i] is not { } row) continue;
            float toHigh = MathF.Abs(y - row.High), toLow = MathF.Abs(y - row.Low), near = MathF.Min(toHigh, toLow);
            if (near > SnapTol + 2.0f || near >= distance) continue;
            if (toHigh <= toLow) best = i;
            else if (i > 0) best = i - 1;
            distance = near;
        }
        return best;
    }

    private static int NearestDescendingCut(List<(float Low, float High)?> bounds, float y)
    {
        int best = -1;
        float distance = float.PositiveInfinity;
        for (int i = 0; i + 1 < bounds.Count; i++)
        {
            float near = MathF.Min(
                bounds[i] is { } a ? MathF.Abs(y - a.Low) : float.PositiveInfinity,
                bounds[i + 1] is { } b ? MathF.Abs(y - b.High) : float.PositiveInfinity);
            if (near > SnapTol + 2.0f || !(near < distance)) continue;
            best = i;
            distance = near;
        }
        return best;
    }

    /// <summary>
    /// The cuts where each divider is exactly the shared side of two rows with every other row
    /// on its own side of it, when they differ from the nearest ones.
    /// </summary>
    private static List<int>? ExactCuts(List<(float Low, float High)?> bounds, List<float> dividers, List<int> nearest)
    {
        static bool Real((float Low, float High)? row) =>
            row is { } r && float.IsFinite(r.Low) && float.IsFinite(r.High) && r.Low < r.High;
        var exact = new SortedSet<int>();
        foreach (float y in dividers)
        {
            int found = -1;
            bool upperFirst = false;
            for (int i = 0; i + 1 < bounds.Count; i++)
            {
                if (bounds[i] is not { } row || bounds[i + 1] is not { } next) continue;
                bool down = row.Low == y && next.High == y, up = row.High == y && next.Low == y;
                if (!(row.Low < row.High) || !(next.Low < next.High) || (!down && !up)) continue;
                if (found >= 0) return null;
                (found, upperFirst) = (i, down);
            }
            if (found < 0) return null;
            for (int i = 0; i < bounds.Count; i++)
            {
                bool above = (i <= found) == upperFirst;
                if (!Real(bounds[i]) || (above ? bounds[i]!.Value.Low < y : bounds[i]!.Value.High > y)) return null;
            }
            exact.Add(found);
        }
        return exact.Count == nearest.Count && !exact.SequenceEqual(nearest) ? exact.ToList() : null;
    }

    private static bool HasCompleteRows(RuledGrid table) => table.Rows.TrueForAll(row =>
        row.Cells.Count == table.ColCount && row.Cells.TrueForAll(c => !c.IsBlank && c.Rowspan == 1 && c.Colspan == 1
            && c.Bbox is { } b && float.IsFinite(b.Top) && float.IsFinite(b.Bottom)));

    private static bool IsAdmissibleSection(RuledGrid table) =>
        IsValidTable(table) && IsRealGrid(table) && !LooksLikeProse(table);

    /// <summary>Joins each section below the size floor to the one after it, and splits there.</summary>
    private List<RuledGrid>? SplitAroundUndersized(RuledGrid table, List<int> cuts)
    {
        if (!HasCompleteRows(table) || !IsAdmissibleSection(table)) return null;
        var kept = new List<int>();
        int start = 0, filled = 0;
        foreach (int end in cuts.Select(c => c + 1).Append(table.Rows.Count))
        {
            for (; start < end; start++) filled += table.Rows[start].Cells.Count(c => c.Text.Length > 0);
            if (filled < _config.MinTableCells) continue;
            kept.Add(end - 1);
            filled = 0;
        }
        if (kept.Count > 0) kept.RemoveAt(kept.Count - 1);
        if (kept.Count == 0) return null;
        return BuildSections(table, kept) is { } sections && sections.TrueForAll(IsAdmissibleSection) ? sections : null;
    }

    private List<RuledGrid>? BuildSections(RuledGrid table, List<int> cuts)
    {
        var sections = new List<RuledGrid>();
        int start = 0;
        foreach (int end in cuts.Select(c => c + 1).Append(table.Rows.Count))
        {
            if (end <= start) continue;
            var rows = table.Rows.GetRange(start, end - start);
            start = end;
            if (rows.Sum(r => r.Cells.Count(c => c.Text.Length > 0)) < _config.MinTableCells) return null;
            sections.Add(new RuledGrid
            {
                Rows = rows, ColCount = table.ColCount, Bbox = RuledMath.Union(rows.SelectMany(r => r.Cells)),
                ColumnBoundaries = table.ColumnBoundaries,
            });
        }
        return sections;
    }

    // ── Admission ────────────────────────────────────────────────────────────

    /// <summary>`is_valid_table`: enough of the grid is filled, and it is not label and value lines.</summary>
    internal static bool IsValidTable(RuledGrid table)
    {
        if (table.Rows.Count == 0 || table.ColCount == 0) return false;
        int empty = table.AllCells.Count(c => c.IsBlank);
        if ((float)empty / Math.Max(table.Rows.Count * table.ColCount, 1) > 0.6f) return false;
        return table.ColCount != 2
            || !table.Rows.Exists(r => r.Cells.Count == 2 && r.Cells[0].IsBlank && !r.Cells[1].IsBlank);
    }

    /// <summary>`Table::is_real_grid`: most rows fill two cells, and a wide table is dense.</summary>
    internal static bool IsRealGrid(RuledGrid table)
    {
        if (table.ColCount < 2 || table.Rows.Count < 2) return false;
        var filled = table.Rows.ConvertAll(r => r.Cells.Count(c => !c.IsBlank));
        double rows = table.Rows.Count, ratio = filled.Count(n => n >= 2) / rows;
        if (table.ColCount < 8) return ratio >= 0.5;

        int dense = filled.Count(n => n >= Math.Max((int)(table.ColCount * 0.6), 2));
        if (table.Rows.Count >= 3 && ratio >= 0.7 && dense / rows >= 0.70) return true;
        return dense >= Math.Max(table.ColCount / 2, 3) && dense / rows >= 0.40;
    }

    /// <summary>
    /// `looks_like_prose_table`: many cells end in the middle of a sentence, start in lower case
    /// or hold nothing but leader dots. A grid whose every cell is drawn closed is let off the
    /// lower-case starts (`looks_like_prose_closed_grid`).
    /// </summary>
    internal static bool LooksLikeProse(RuledGrid table, bool closedGrid = false)
    {
        int total = 0, tails = 0, lower = 0, dots = 0;
        foreach (var cell in table.AllCells)
        {
            string text = cell.Text.Trim();
            if (text.Length == 0) continue;
            total++;
            if (text[^1] is ',' or ';') tails++;
            if (char.IsAsciiLetterLower(text[0])) lower++;
            if (text.All(c => c is '.' or ' ')) dots++;
        }
        if (total < 10) return false;
        return (float)tails / total > 0.12f || (!closedGrid && (float)lower / total > 0.25f) || (float)dots / total > 0.10f;
    }

    /// <summary>`is_data_value`: digits with nothing but number punctuation around them.</summary>
    internal static bool IsDataValue(string text) => text.Any(char.IsAsciiDigit)
        && text.All(c => char.IsAsciiDigit(c) || c is '.' or ',' or '%' or '+' or '-' or '\u2212' or '$' or '\u20AC' or '\u00A3');

    /// <summary>`is_numeric_cell`: a short number with an optional sign, one point and a percent.</summary>
    private static bool IsNumericCell(string text)
    {
        if (text.Length is 0 or > 8) return false;
        var rest = text.AsSpan();
        if (rest[^1] == '%') rest = rest[..^1];
        if (rest.Length > 0 && (rest[0] is '+' or '-' or '\u2212')) rest = rest[1..];
        bool point = false, digit = false;
        foreach (char c in rest)
        {
            if (char.IsAsciiDigit(c)) digit = true;
            else if (c == '.' && !point) point = true;
            else return false;
        }
        return digit;
    }
}
