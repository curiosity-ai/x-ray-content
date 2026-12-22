// Words into cells, and cells into rows. Port of the assignment and finishing half of
// `structure/spatial_table_detector.rs` (`assign_spans_to_intersection_grid`,
// `split_rows_by_text_positions_with_indices`, `strip_form_numbering_artifacts`,
// `finalize_intersection_tables`, `extract_cell_text`) with its submodules
// `fill_backgrounds.rs`, `header_bands.rs` and `value_gutters.rs`.
//
// The reference keeps the word indices of every cell beside the rows; here a cell holds its
// words, which is the same list. The words it is fed carry no rotation, so its reading of
// turned cells never applies and is left out.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Layout;
using XRay.Content.Internal.PdfOxide.Text;

namespace XRay.Content.Internal.Pdf;

internal sealed partial class PdfRuledTables
{
    internal const float BandRuleSpanTol = 1.0f;
    private const int MinRowSplitEvidenceColumns = 2;
    private const int MinEvidencedClustersForSplit = 2;

    // ── Fill backgrounds ─────────────────────────────────────────────────────

    private static bool EdgeCovers(List<Edge> edges, float at, float start, float end) =>
        edges.Exists(e => Near(e.Coord, at) && e.Start <= start + SnapTol && e.End >= end - SnapTol);

    /// <summary>
    /// Whether a fill lies inside a wider fill of its colour that drawn rules close on all four
    /// sides: decoration of the cell, not a cell of its own.
    /// </summary>
    private bool NestedInsideRuledFill(RuledPath path, List<RuledPath> rectangles, List<Edge> h, List<Edge> v)
    {
        if (!path.HasFill || path.HasStroke) return false;
        _work.Spend(rectangles.Count);
        foreach (var outer in rectangles)
        {
            var box = outer.Bbox;
            if (!outer.HasFill || outer.HasStroke || !SameColor(outer.Fill, path.Fill) || !box.ContainsRect(path.Bbox)
                || !(box.Left < path.Bbox.Left - SnapTol) || !(box.Right > path.Bbox.Right + SnapTol))
                continue;
            _work.Spend(2L * (h.Count + v.Count));
            if (box.Width > 0f && box.Height > 0f && RuledMath.IsFinite(box)
                && EdgeCovers(h, box.Top, box.Left, box.Right) && EdgeCovers(h, box.Bottom, box.Left, box.Right)
                && EdgeCovers(v, box.Left, box.Top, box.Bottom) && EdgeCovers(v, box.Right, box.Top, box.Bottom))
                return true;
        }
        return false;
    }

    // ── Assignment ───────────────────────────────────────────────────────────

    /// <summary>
    /// The columns of one row band, joined where no rule is drawn between them: a header that
    /// spans several leaf columns is one cell.
    /// </summary>
    private List<(int First, int Last)> BandColumnGroups(
        List<float> xs, float low, float high, int columns, List<Edge> v, bool intersections)
    {
        var groups = new List<(int, int)>();
        int start = 0;
        for (int c = 0; c < columns; c++)
        {
            bool closes = c + 1 == columns || !intersections;
            if (!closes)
            {
                _work.Spend(v.Count);
                float x = xs[c + 1];
                closes = v.Exists(e => Near(e.Coord, x) && e.Start <= low + BandRuleSpanTol && e.End >= high - BandRuleSpanTol);
            }
            if (!closes) continue;
            groups.Add((start, c));
            start = c + 1;
        }
        return groups;
    }

    /// <summary>The interval between gridlines a point falls in, or -1.</summary>
    private static int GridInterval(float point, List<float> bounds)
    {
        int count = bounds.Count - 1;
        if (count < 1 || !float.IsFinite(point)) return -1;
        if (point < bounds[0]) return bounds[0] - point <= SnapTol ? 0 : -1;
        if (point > bounds[count]) return point - bounds[count] <= SnapTol ? count - 1 : -1;
        for (int i = 0; i < count; i++)
            if (point >= bounds[i] && (point < bounds[i + 1] || i + 1 == count)) return i;
        return -1;
    }

    private List<RuledRow> AssignSpans(CellGroup group, List<Edge> v, bool intersections)
    {
        var (cells, xs, ys, columns) = group;
        int rows = ys.Count - 1;
        _work.Spend((long)rows * columns + _spans.Count + cells.Count);

        var hasCell = new bool[rows, columns];
        foreach (var cell in cells)
        {
            int left = xs.FindIndex(x => Near(x, cell.X1)), right = xs.FindIndex(x => Near(x, cell.X2));
            int bottom = ys.FindIndex(y => Near(y, cell.Y1)), top = ys.FindIndex(y => Near(y, cell.Y2));
            if (left < 0 || bottom < 0) continue;
            _work.Spend((long)Math.Max(top - bottom, 0) * Math.Max(right - left, 0));
            for (int r = bottom; r < top; r++)
                for (int c = left; c < right; c++) hasCell[r, c] = true;
        }

        var words = new List<TableSpan>?[rows, columns];
        foreach (var span in _spans)
        {
            var center = span.Box.Center;
            int c = GridInterval(center.X, xs), r = GridInterval(center.Y, ys);
            if (c >= 0 && r >= 0 && hasCell[r, c]) (words[r, c] ??= new List<TableSpan>()).Add(span);
        }

        var result = new List<RuledRow>(rows);
        for (int r = rows - 1; r >= 0; r--)
        {
            var row = new RuledRow(false);
            foreach (var (first, last) in BandColumnGroups(xs, ys[r], ys[r + 1], columns, v, intersections))
            {
                var spans = new List<TableSpan>();
                for (int c = first; c <= last; c++) if (words[r, c] is { } held) spans.AddRange(held);
                row.Cells.Add(new RuledCell(ExtractCellText(spans), false)
                {
                    Spans = spans,
                    Colspan = last - first + 1,
                    Bbox = new OxRect(xs[first], ys[r], xs[last + 1] - xs[first], ys[r + 1] - ys[r]),
                });
            }
            result.Add(row);
        }
        return result;
    }

    // ── Closed boxes ─────────────────────────────────────────────────────────

    private static OxRect GroupBox(List<GridBox> cells) => OxRect.FromPoints(
        cells.Min(c => c.X1), cells.Min(c => c.Y1), cells.Max(c => c.X2), cells.Max(c => c.Y2));

    /// <summary>The band inside a box that closes a table over its leaf columns labels them.</summary>
    private static void MarkClosedBoxLabelRows(List<RuledRow> rows, List<GridBox> cells)
    {
        foreach (var boxed in cells)
        {
            if (!boxed.ClosedBox) continue;
            bool IsBand(RuledRow row) => row.Cells.Exists(c => c.Bbox is { } b
                && Near(b.X, boxed.X1) && Near(b.X + b.Width, boxed.X2)
                && b.Y >= boxed.Y1 - SnapTol && b.Y + b.Height <= boxed.Y2 + SnapTol);
            bool AboveBox(RuledRow row) => row.Cells.Exists(c => c.Bbox is not null)
                && row.Cells.TrueForAll(c => c.Bbox is not { } b || b.Y >= boxed.Y2 - SnapTol);
            int band = rows.FindIndex(IsBand);
            if (band < 0) continue;
            int titles = rows.GetRange(0, band).TrueForAll(AboveBox) ? band : 0;
            for (int i = 0; i < rows.Count; i++) if (i < titles || IsBand(rows[i])) rows[i].MarkHeader();
        }
    }

    private static void MarkClosedBoxTables(List<RuledGrid> tables, List<OxRect> boxes)
    {
        foreach (var table in tables)
        {
            if (table.Bbox is not { } bbox) continue;
            table.ClosedBox = boxes.Exists(box =>
                bbox.Intersection(box) is { } shared && shared.Width > 0f && shared.Height > 0f
                && shared.Area >= 0.5f * MathF.Min(bbox.Area, box.Area));
        }
    }

    // ── Rows by text position ────────────────────────────────────────────────

    /// <summary>
    /// Splits a band that holds several lines of records with no rule between them. A line is a
    /// record where it fills two columns or more; one that only continues the line above it
    /// folds into that line; and lines that never share a column are one row, wrapped.
    /// </summary>
    private List<RuledRow> SplitRowsByTextPositions(List<RuledRow> rows)
    {
        var result = new List<RuledRow>(rows.Count);
        foreach (var row in rows)
        {
            if (row.IsHeader || SplitRow(row) is not { } split) result.Add(row);
            else result.AddRange(split);
        }
        return result;
    }

    private List<RuledRow>? SplitRow(RuledRow row)
    {
        var ys = row.Cells.SelectMany(c => c.Spans).Select(s => s.Box.Center.Y).ToList();
        if (ys.Count <= 1) return null;
        ys.Sort(OxSpanCompare.SafeFloatCmp);
        var clusters = new List<float>();
        foreach (float y in ys)
        {
            if (clusters.Count > 0 && MathF.Abs(y - clusters[^1]) < (float)_config.RowTolerance)
                clusters[^1] = (clusters[^1] + y) / 2.0f;
            else clusters.Add(y);
        }
        int count = clusters.Count, columns = row.Cells.Count;
        if (count <= 1) return null;
        _work.Spend((long)ys.Count * count + (long)count * columns);

        int Nearest(TableSpan span)
        {
            float y = span.Box.Center.Y;
            int best = 0, bestKey = int.MaxValue;
            for (int i = 0; i < count; i++)
            {
                int key = OxSpanCompare.SaturatingI32(MathF.Abs(y - clusters[i]) * 1000.0f);
                if (key < bestKey) { best = i; bestKey = key; }
            }
            return best;
        }
        var cluster = row.Cells.ConvertAll(c => c.Spans.ConvertAll(Nearest));
        var present = new bool[count, columns];
        for (int c = 0; c < columns; c++) foreach (int k in cluster[c]) present[k, c] = true;

        int required = Math.Min(MinRowSplitEvidenceColumns, Math.Max(columns, 1));
        var evidenced = new bool[count];
        for (int k = 0; k < count; k++)
        {
            int filled = 0;
            for (int c = 0; c < columns; c++) if (present[k, c]) filled++;
            evidenced[k] = filled >= required;
        }
        if (evidenced.Count(e => e) < MinEvidencedClustersForSplit) return null;

        bool staggered = true;
        int previous = -1;
        for (int k = 0; k < count && staggered; k++)
        {
            if (!evidenced[k]) continue;
            for (int c = 0; previous >= 0 && c < columns; c++)
                if (present[previous, c] && present[k, c]) { staggered = false; break; }
            previous = k;
        }
        if (staggered) return null;

        // The clusters ascend the page, so a wrapped line's own line is the next one up.
        var owner = new int[count];
        for (int k = count - 1; k >= 0; k--)
        {
            owner[k] = k;
            if (evidenced[k] || k + 1 == count) continue;
            bool continues = true;
            for (int c = 0; c < columns; c++) continues &= !present[k, c] || present[k + 1, c];
            if (continues) owner[k] = owner[k + 1];
        }

        var result = new List<RuledRow>();
        for (int k = count - 1; k >= 0; k--)
        {
            if (owner[k] != k) continue;
            _work.Spend(ys.Count);
            var line = new RuledRow(row.IsHeader);
            for (int c = 0; c < columns; c++)
            {
                var source = row.Cells[c];
                var spans = new List<TableSpan>();
                for (int i = 0; i < source.Spans.Count; i++)
                    if (owner[cluster[c][i]] == k) spans.Add(source.Spans[i]);
                line.Cells.Add(new RuledCell(ExtractCellText(spans), row.IsHeader)
                {
                    Spans = spans,
                    Colspan = source.Colspan,
                    Bbox = RuledMath.Union(spans.Select(s => s.Box)) ?? source.Bbox,
                });
            }
            result.Add(line);
        }
        return result;
    }

    // ── Form numbering ───────────────────────────────────────────────────────

    private static bool IsLoneDigit(string text) => text.Trim() is [>= '1' and <= '9'];

    /// <summary>A band of nothing but the single digits a form numbers its columns with.</summary>
    private static bool IsFormNumberingBand(RuledRow row) =>
        row.Cells.TrueForAll(c => c.IsBlank || IsLoneDigit(c.Text)) && row.Cells.Exists(c => IsLoneDigit(c.Text));

    private static void StripFormNumbering(List<RuledRow> rows)
    {
        rows.RemoveAll(IsFormNumberingBand);
        foreach (var row in rows)
        {
            bool stripped = false;
            foreach (var cell in row.Cells)
            {
                string text = cell.Text.Trim();
                if (text.Length < 3 || text[0] is < '1' or > '9' || text[1] != ' ') continue;
                string rest = text[2..].TrimStart();
                if (rest.Length == 0) continue;
                bool data = rest[0] == '$' || char.IsAsciiDigit(rest[0])
                    || (char.IsAsciiLetter(rest[0]) && rest.AsSpan().IndexOfAny('-', '/', ',') >= 0);
                if (!data) continue;
                cell.Text = rest;
                stripped = true;
            }
            foreach (var cell in row.Cells)
            {
                string text = cell.Text.Trim();
                if (stripped && text.Length == 1 && char.IsAsciiDigit(text[0])) cell.Text = "";
                else if (text.Length > 0 && text.All(c => c is '-' or '_')) cell.Text = "";
            }
        }
    }

    // ── Finishing ────────────────────────────────────────────────────────────

    private List<RuledGrid> FinalizeTables(List<RuledRow> rows, CellGroup group, List<RuledPath>? headerPaths)
    {
        int columns = group.Columns;
        if (headerPaths is not null) RetainWrappedLeadingHeader(rows, headerPaths);
        rows = SplitRowsByTextPositions(rows);
        int split = SplitValueGutters(rows, columns);
        StripFormNumbering(rows);

        var tables = new List<RuledGrid>();
        for (int start = 0; start < rows.Count;)
        {
            if (rows[start].IsEmpty) { start++; continue; }
            int end = start + 1;
            while (end < rows.Count && !rows[end].IsEmpty) end++;
            var band = rows.GetRange(start, end - start);
            start = end;
            if (headerPaths is not null) RetainGroupedLeafHeader(band, headerPaths, split);

            int filled = band.Sum(r => r.Cells.Count(c => c.Text.Length > 0));
            // A header row alone at the foot of a page is below the floor for a table but may
            // be the start of one: kept as a candidate for the cross-page join, and dropped
            // unless a table on the neighbouring page claims it.
            if (filled < _config.MinTableCells && filled < MinContinuationCells) continue;
            tables.Add(new RuledGrid
            {
                Rows = band,
                HasHeader = band.Exists(r => r.IsHeader),
                ColCount = split,
                Bbox = RuledMath.Union(band.SelectMany(r => r.Cells)),
                ColumnBoundaries = split == columns ? group.Xs.Select(x => (double)x).ToArray() : null,
                BelowThreshold = filled < _config.MinTableCells,
            });
        }
        return tables;
    }

    // ── Drawn header bands (header_bands.rs) ─────────────────────────────────

    /// <summary>
    /// Two bold, shaded, fully drawn bands over a plain body, whose first column is one tall
    /// box: the box is a cell of two rows and both bands are the header.
    /// </summary>
    private void RetainDrawnHeaderBands(List<RuledRow> rows, List<GridBox> cells, List<RuledPath> paths)
    {
        if (rows.Count < 4) return;
        int columns = rows[0].Cells.Count;
        if (columns < 2 || rows.Exists(r => r.IsHeader || r.Cells.Count != columns
                || r.Cells.Exists(c => c.IsHeader || c.Rowspan != 1 || c.Colspan != 1)))
            return;
        if (rows[0].Cells[0].Bbox is not { } upper || rows[1].Cells[0].Bbox is not { } lower) return;
        if (!Near(upper.Top, lower.Bottom) || !Near(upper.Left, lower.Left) || !Near(upper.Right, lower.Right)) return;

        var spans = rows[0].Cells[0].Spans.Concat(rows[1].Cells[0].Spans).ToList();
        if (spans.Count == 0 || spans.Exists(s => !float.IsFinite(s.Box.Center.Y))) return;
        if (spans.Max(s => s.Box.Center.Y) - spans.Min(s => s.Box.Center.Y) > (float)_config.RowTolerance) return;

        var shading = ShadingRectangles(paths);
        if (shading.Count == 0) return;
        for (int r = 2; r < rows.Count; r++)
            if (rows[r].Cells.Count(c => !c.IsBlank) < 2
                || rows[r].Cells.Exists(c => c.Spans.Exists(s => s.IsBold) || IsShaded(c, shading)))
                return;

        var label = new RuledCell(ExtractCellText(spans), true)
        {
            Spans = spans, Rowspan = 2, Bbox = upper.Union(lower),
        };
        if (!IsProvenHeaderCell(label, cells, paths, shading)) return;
        for (int r = 0; r < 2; r++)
            for (int c = 1; c < columns; c++)
                if (!IsProvenHeaderCell(rows[r].Cells[c], cells, paths, shading)) return;

        rows[0].Cells[0] = label;
        rows[1].Cells.RemoveAt(0);
        rows[0].MarkHeader();
        rows[1].MarkHeader();
    }

    private bool IsProvenHeaderCell(RuledCell cell, List<GridBox> cells, List<RuledPath> paths, List<OxRect> shading)
    {
        if (cell.Bbox is not { } box || cell.Spans.Count == 0 || !HasLetter(cell.Text)) return false;
        if (cell.Spans.Exists(s => !s.IsBold || !box.ContainsPoint(s.Box.Center)) || !IsShaded(cell, shading)) return false;
        _work.Spend(cells.Count + 4L * paths.Count);
        int same = cells.Count(c => Near(c.X1, box.Left) && Near(c.X2, box.Right) && Near(c.Y1, box.Top) && Near(c.Y2, box.Bottom));
        return same == 1 && box.Width > 0f && box.Height > 0f && RuledMath.IsFinite(box)
            && DrawnAlong(paths, false, box.Top, box.Left, box.Right)
            && DrawnAlong(paths, false, box.Bottom, box.Left, box.Right)
            && DrawnAlong(paths, true, box.Left, box.Top, box.Bottom)
            && DrawnAlong(paths, true, box.Right, box.Top, box.Bottom);
    }

    /// <summary>Whether strokes, laid end to end, draw the whole of one side of a box.</summary>
    private static bool DrawnAlong(List<RuledPath> paths, bool vertical, float at, float start, float end)
    {
        var intervals = new List<(float Low, float High)>();
        foreach (var path in paths)
        {
            if (!path.HasStroke && !path.HasFill) continue;
            var d = path.Drawn;
            var (near, far, low, high) = vertical ? (d.Left, d.Right, d.Top, d.Bottom) : (d.Top, d.Bottom, d.Left, d.Right);
            bool thin = vertical ? path.IsVertical(LineAxisTol) : path.IsHorizontal(LineAxisTol);
            bool aligned = thin
                ? Near((near + far) / 2f, at)
                : path.HasStroke && path.IsRectangle && (Near(near, at) || Near(far, at));
            if (aligned && float.IsFinite(low) && float.IsFinite(high)) intervals.Add((low, high));
        }
        intervals.Sort((a, b) => a.Low.CompareTo(b.Low));
        float covered = start;
        foreach (var (low, high) in intervals)
        {
            if (high < covered - SnapTol) continue;
            if (low > covered + SnapTol) return false;
            covered = MathF.Max(covered, high);
            if (covered >= end - SnapTol) return true;
        }
        return false;
    }

    // ── Value gutters (value_gutters.rs) ─────────────────────────────────────

    private const int MinGutterLines = 5;
    private const int MinGutterLineSharePercent = 60;
    private const int MinGuttersPerColumn = 2;
    private const int MaxValueColumns = 6;

    private readonly record struct ValueRun(float Left, float Right, string Text);

    /// <summary>
    /// Splits a ruled column that is itself set in columns of values, where the same gaps run
    /// down its lines and every piece between them reads as a value. Returns the column count.
    /// </summary>
    private int SplitValueGutters(List<RuledRow> rows, int columns)
    {
        var plans = Enumerable.Range(0, columns).Select(c => ColumnGutters(rows, c)).ToList();
        if (plans.TrueForAll(p => p.Count == 0)) return columns;
        int total = plans.Sum(p => p.Count + 1);
        if (total > _config.MaxTableColumns) return columns;

        foreach (var row in rows)
        {
            var cells = new List<RuledCell>();
            for (int c = 0; c < row.Cells.Count; c++)
            {
                var cell = row.Cells[c];
                if (c >= plans.Count || plans[c].Count == 0) { cells.Add(cell); continue; }
                var pieces = Enumerable.Range(0, plans[c].Count + 1).Select(_ => new List<TableSpan>()).ToList();
                foreach (var span in cell.Spans) pieces[plans[c].Count(g => g <= span.Box.Center.X)].Add(span);
                var filled = pieces.FindAll(p => p.Count > 0);
                if (filled.Count <= 1 || filled.Exists(p => !ReadsAsValue(ExtractCellText(p))))
                {
                    cell.Colspan = pieces.Count;
                    cells.Add(cell);
                    continue;
                }
                foreach (var piece in pieces)
                    cells.Add(new RuledCell(ExtractCellText(piece), cell.IsHeader)
                    {
                        Spans = piece, Bbox = RuledMath.Union(piece.Select(s => s.Box)) ?? cell.Bbox,
                    });
            }
            row.Cells = cells;
        }
        return total;
    }

    private static List<float> ColumnGutters(List<RuledRow> rows, int column)
    {
        var none = new List<float>();
        var lines = new List<List<ValueRun>>();
        var gaps = new List<(float Left, float Right)>();
        int populated = 0;
        foreach (var row in rows)
        {
            if (column >= row.Cells.Count) continue;
            var words = row.Cells[column].Spans.FindAll(s => !string.IsNullOrWhiteSpace(s.Text));
            if (words.Count > 0) populated++;
            foreach (var runs in LineRuns(words))
            {
                if (runs.Count < 2) continue;
                for (int i = 0; i + 1 < runs.Count; i++)
                    if (runs[i + 1].Left - runs[i].Right >= MinTextColumnGap) gaps.Add((runs[i].Right, runs[i + 1].Left));
                lines.Add(runs);
            }
        }
        if (lines.Count < MinGutterLines || lines.Count * 2 < populated) return none;

        // Gaps that overlap down the lines narrow to the gutter they share.
        OxSpanCompare.SortStable(gaps, (a, b) => OxSpanCompare.SafeFloatCmp(a.Left, b.Left));
        var clusters = new List<(float Low, float High, int Support)>();
        foreach (var gap in gaps)
        {
            if (clusters.Count > 0 && gap.Left < clusters[^1].High)
            {
                var c = clusters[^1];
                clusters[^1] = (MathF.Max(c.Low, gap.Left), MathF.Min(c.High, gap.Right), c.Support + 1);
            }
            else clusters.Add((gap.Left, gap.Right, 1));
        }
        int share = (lines.Count * MinGutterLineSharePercent + 99) / 100;
        var gutters = clusters.Where(c => c.Support >= Math.Max(share, MinGutterLines) && c.High > c.Low)
            .Select(c => (c.Low + c.High) / 2.0f).Take(MaxValueColumns - 1).ToList();
        if (gutters.Count < MinGuttersPerColumn) return none;

        var held = new int[gutters.Count + 1];
        foreach (var run in lines.SelectMany(l => l))
        {
            if (!run.Text.Any(char.IsAsciiDigit) || !ReadsAsValue(run.Text)) return none;
            held[gutters.Count(g => g <= (run.Left + run.Right) / 2.0f)]++;
        }
        return held.All(n => n >= share) ? gutters : none;
    }

    private static IEnumerable<List<ValueRun>> LineRuns(List<TableSpan> words)
    {
        OxSpanCompare.SortStable(words, (a, b) =>
        {
            int c = OxSpanCompare.SafeFloatCmp(b.Box.Center.Y, a.Box.Center.Y);
            return c != 0 ? c : OxSpanCompare.SafeFloatCmp(a.Box.Left, b.Box.Left);
        });
        for (int start = 0; start < words.Count;)
        {
            int end = start + 1;
            while (end < words.Count && Near(words[start].Box.Center.Y, words[end].Box.Center.Y)) end++;
            var line = words.GetRange(start, end - start);
            start = end;
            OxSpanCompare.SortStable(line, (a, b) => OxSpanCompare.SafeFloatCmp(a.Box.Left, b.Box.Left));
            var runs = new List<ValueRun>();
            foreach (var word in line)
            {
                if (runs.Count > 0 && word.Box.Left - runs[^1].Right < MinTextColumnGap)
                    runs[^1] = new ValueRun(runs[^1].Left, MathF.Max(runs[^1].Right, word.Box.Right),
                        runs[^1].Text + " " + word.Text.Trim());
                else runs.Add(new ValueRun(word.Box.Left, word.Box.Right, word.Text.Trim()));
            }
            yield return runs;
        }
    }

    private static bool ReadsAsValue(string text)
    {
        text = text.Trim();
        int words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        return text.Length <= 24 && words <= 3 && (text.Any(char.IsAsciiDigit) || text.Length <= 8);
    }

    // ── Cell text ────────────────────────────────────────────────────────────

    private static bool HasLetter(string text) => text.Any(char.IsLetter);

    /// <summary>
    /// Two digit runs either side of a point, set far wider than their characters account for,
    /// are the values of two columns drawn as one string.
    /// </summary>
    internal static string SpanTextForCell(TableSpan span)
    {
        string text = span.Text;
        int dot = text.IndexOf('.');
        if (dot <= 0 || dot >= text.Length - 1) return text;
        for (int i = 0; i < text.Length; i++) if (i != dot && !char.IsAsciiDigit(text[i])) return text;
        float size = (float)span.FontSize;
        return size > 0f && span.Box.Width - size * 0.50f * text.Length > size
            ? string.Concat(text.AsSpan(0, dot), " ", text.AsSpan(dot + 1))
            : text;
    }

    /// <summary>The words of a cell, line by line from the top and along each line by position.</summary>
    internal static string ExtractCellText(List<TableSpan> spans)
    {
        if (spans.Count == 0) return "";
        if (spans.Count == 1) return SpanTextForCell(spans[0]).Trim();
        var sorted = new List<TableSpan>(spans);
        OxSpanCompare.SortStable(sorted, (a, b) => OxSpanCompare.SafeFloatCmp(b.Box.Center.Y, a.Box.Center.Y));

        var text = new StringBuilder();
        for (int start = 0; start < sorted.Count;)
        {
            float y = sorted[start].Box.Center.Y;
            int end = start + 1;
            while (end < sorted.Count && MathF.Abs(y - sorted[end].Box.Center.Y) <= 2.0f) end++;
            var line = sorted.GetRange(start, end - start);
            // Right-to-left words arrive in reading order already.
            if (!IsRtlDominant(line)) OxSpanCompare.SortStable(line, (a, b) => OxSpanCompare.SafeFloatCmp(a.Box.X, b.Box.X));
            var piece = new StringBuilder();
            for (int i = 0; i < line.Count; i++)
            {
                if (i > 0) piece.Append(CellSpanSeparator(line[i - 1], line[i]));
                piece.Append(SpanTextForCell(line[i]));
            }
            if (start > 0) text.Append('\n');
            text.Append(piece.ToString().Trim());
            start = end;
        }
        return text.ToString();
    }

    private static bool IsRtlDominant(List<TableSpan> line)
    {
        int rtl = 0, ltr = 0;
        foreach (var span in line)
            foreach (var rune in span.Text.EnumerateRunes())
                if (Rune.IsLetter(rune)) { if (ScriptSignals.IsRtlText(rune.Value)) rtl++; else ltr++; }
        return rtl > ltr;
    }

    /// <summary>
    /// A space where there is a real gap, but not between a number and the group that follows it
    /// and not between ideographs.
    /// </summary>
    private static string CellSpanSeparator(TableSpan prev, TableSpan next)
    {
        if (prev.Text.EndsWith(' ') || next.Text.StartsWith(' ')) return "";
        string left = prev.Text.TrimEnd(), right = next.Text.TrimStart();
        if (left.Length > 0 && char.IsNumber(left[^1]) && right.Length > 1
            && (right[0] is '.' or ',' or '\u066B' or '\u066C') && right.Skip(1).All(char.IsNumber))
            return "";
        float size = MathF.Max(MathF.Max((float)prev.FontSize, (float)next.FontSize), 1.0f);
        if (next.Box.X - (prev.Box.X + prev.Box.Width) <= size * 0.15f) return "";
        if (prev.Text.Length > 0 && next.Text.Length > 0)
        {
            char p = prev.Text[^1], c = next.Text[0];
            bool pCjk = IsCjk(p), cCjk = IsCjk(c);
            if ((pCjk || IsSpacingOperator(p)) && (cCjk || IsSpacingOperator(c)) && (pCjk || cCjk)) return "";
        }
        return " ";
    }

    // text/cjk_ranges.rs
    private static bool IsCjk(char c) =>
        c is >= '\u3040' and <= '\u30FF' or >= '\u3400' and <= '\u4DBF' or >= '\u4E00' and <= '\u9FFF' or >= '\uAC00' and <= '\uD7AF';

    private static bool IsProseCjk(char c) => IsCjk(c) || c is >= '\uF900' and <= '\uFAFF' or >= '\uFF66' and <= '\uFF9F';

    private static bool IsSpacingOperator(char c) =>
        c is '\uFF0B' or '\uFF0D' or '\uFF1A' or '\uFF1B' or >= '\uFF1C' and <= '\uFF1E' or '\u2260' or '\u2248'
            or '\u2264' or '\u2265' or '\u00B5' or '\u03BC' or '\u00B1' or '\u00D7' or '\u00F7';
}
