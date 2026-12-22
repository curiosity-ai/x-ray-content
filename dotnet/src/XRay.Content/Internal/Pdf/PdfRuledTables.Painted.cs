// Grids certified by what is painted. Port of
// `structure/spatial_table_detector/{painted_double_rule_grid,source_spanned_rows}.rs` and of the
// wide-table retry in `document/tables/source_ownership.rs`.
using System;
using System.Collections.Generic;
using XRay.Content.Internal.PdfOxide;

namespace XRay.Content.Internal.Pdf;

internal sealed partial class PdfRuledTables
{
    // ── Painted columns over a double rule ───────────────────────────────────

    private const int MaxDoubleRulePaths = 512;
    private const int MaxDoubleRuleTracks = 32;
    private const int MaxDoubleRuleWords = 4096;
    private const int WideGridColumns = 8;
    private const float RuleThicknessLimit = 2.0f;

    /// <summary>
    /// The table of a painted grid whose empty gutter tracks made it look too sparse to be one: the gutters go, and
    /// the cells take their painted bounds. It has to end in the double rule of a total, and every word on it has to
    /// lie in its cell or run over into an empty gutter.
    /// </summary>
    private RuledGrid? RecoverDoubleRuleGrid(CellGroup group, List<RuledPath> lines)
    {
        var (cells, xs, ys, tracks) = group;
        int rowCount = ys.Count - 1;
        if (rowCount < 2 || tracks is < WideGridColumns or > MaxDoubleRuleTracks || rowCount > MaxDoubleRulePaths / tracks
            || cells.Count != tracks * rowCount || _spans.Count > MaxDoubleRuleWords || lines.Count > MaxDoubleRulePaths)
            return null;
        _work.Spend((long)lines.Count * (cells.Count + lines.Count));
        if (SourceBands(lines, xs, ys) is not { } bands) return null;

        var rows = AssignSpans(group, new List<Edge>(), intersections: false);
        if (!OwnsWords(rows, xs, bands)) return null;
        for (int r = 0; r < rowCount; r++)
        {
            float low = bands[rowCount - 1 - r], high = bands[rowCount - r];
            for (int c = 0; c < tracks; c++)
            {
                var box = new OxRect(xs[c], low, xs[c + 1] - xs[c], high - low);
                foreach (var span in rows[r].Cells[c].Spans) box = box.Union(span.Box);
                rows[r].Cells[c].Bbox = box;
            }
        }
        for (int c = tracks - 1; c >= 0; c--)
        {
            int occupied = 0;
            foreach (var row in rows) if (row.Cells[c].Spans.Count > 0) occupied++;
            if (occupied == 0) foreach (var row in rows) row.Cells.RemoveAt(c);
            else if (occupied != rowCount) return null;
        }
        int columns = rows[0].Cells.Count;
        if (columns < Math.Max(_config.MinTableColumns, 3) || columns >= WideGridColumns || columns > _config.MaxTableColumns)
            return null;

        var held = rows.ConvertAll(row => row.Cells.ConvertAll(cell => cell.Spans));
        var tables = FinalizeTables(rows, new CellGroup(cells, xs, ys, columns), null);
        if (tables.Count != 1) return null;
        var table = tables[0];
        if (table.BelowThreshold || table.Rows.Count != rowCount || !IsPlainGrid(table) || table.Bbox is not { } bounds)
            return null;
        for (int r = 0; r < rowCount; r++)
        {
            var row = table.Rows[r].Cells;
            if (row.Count != columns) return null;
            for (int c = 0; c < columns; c++)
            {
                if (row[c].Bbox is not { } box || !bounds.ContainsRect(box) || row[c].Spans.Count != held[r][c].Count) return null;
                if (c > 0 && row[c - 1].Bbox!.Value.Right > box.Left) return null;
                for (int i = 0; i < row[c].Spans.Count; i++)
                    if (!ReferenceEquals(row[c].Spans[i], held[r][c][i]) || !box.ContainsRect(row[c].Spans[i].Box)) return null;
                if (!PdfPaintedCells.ShowsItsWords(row[c])) return null;
            }
        }
        table.ColumnBoundaries = null;
        return table;
    }

    private static bool IsPlainGrid(RuledGrid table) => IsValidTable(table) && IsRealGrid(table) && !LooksLikeProse(table);

    /// <summary>
    /// The edges of the painted rows from the lowest up, where each row is one fill for each track, touches the next
    /// and differs from it in colour, and the lowest stands on a double rule: a detached lower bar can win the
    /// snapping over the one that touches the paint, so the paint has to establish every seam itself.
    /// </summary>
    private static List<float>? SourceBands(List<RuledPath> lines, List<float> xs, List<float> ys)
    {
        var fills = lines.FindAll(PdfPaintedCells.IsPlainFill);
        if (CellBand(fills, xs, ys[0], ys[1]) is not { } low) return null;
        if (low.Bbox.Top - ys[0] <= BandRuleSpanTol || MathF.Abs(low.Bbox.Bottom - ys[1]) > BandRuleSpanTol
            || !HasJoinedDoubleRule(fills, xs, ys[0], low.Bbox.Top))
            return null;
        var bands = new List<float>(ys.Count) { low.Bbox.Top, low.Bbox.Bottom };
        var previous = low;
        for (int r = 1; r + 1 < ys.Count; r++)
        {
            if (CellBand(fills, xs, ys[r], ys[r + 1]) is not { } band || PdfPaintedCells.SameFill(band, previous)
                || bands[^1] != band.Bbox.Top || MathF.Abs(band.Bbox.Bottom - ys[r + 1]) > BandRuleSpanTol)
                return null;
            previous = band;
            bands.Add(band.Bbox.Bottom);
        }
        return bands;
    }

    /// <summary>The first cell of a row painted as one fill to a track, all alike.</summary>
    private static RuledPath? CellBand(List<RuledPath> fills, List<float> xs, float low, float high)
    {
        RuledPath? first = null;
        for (int c = 0; c + 1 < xs.Count; c++)
        {
            RuledPath? cell = null;
            foreach (var fill in fills)
            {
                if (fill.Bbox.Left != xs[c] || fill.Bbox.Right != xs[c + 1]
                    || !Near(fill.Bbox.Top, low) || !Near(fill.Bbox.Bottom, high))
                    continue;
                if (cell is not null) return null;
                cell = fill;
            }
            if (cell is null) return null;
            first ??= cell;
            if (cell.Bbox.Top != first.Bbox.Top || cell.Bbox.Bottom != first.Bbox.Bottom || !PdfPaintedCells.SameFill(cell, first))
                return null;
        }
        return first;
    }

    private static bool HasJoinedDoubleRule(List<RuledPath> fills, List<float> xs, float snapped, float source)
    {
        foreach (var outer in fills)
        {
            var box = outer.Bbox;
            if (box.Height >= RuleThicknessLimit || box.Width <= box.Height || box.Left < xs[0] || box.Right > xs[^1]
                || box.Center.Y != snapped || box.Bottom >= source)
                continue;
            foreach (var inner in fills)
                if (inner.Bbox.Top == source && inner.Bbox.Left == box.Left && inner.Bbox.Right == box.Right
                    && inner.Bbox.Height == box.Height && PdfPaintedCells.SameFill(inner, outer))
                    return true;
        }
        return false;
    }

    private bool OwnsWords(List<RuledRow> rows, List<float> xs, List<float> bands)
    {
        int owned = 0;
        for (int r = 0; r < rows.Count; r++)
        {
            float low = bands[rows.Count - 1 - r], high = bands[rows.Count - r];
            var cells = rows[r].Cells;
            for (int c = 0; c < cells.Count; c++)
            {
                float left = c > 0 && cells[c - 1].Spans.Count == 0 ? xs[c - 1] : xs[c];
                float right = c + 1 < cells.Count && cells[c + 1].Spans.Count == 0 ? xs[c + 2] : xs[c + 1];
                foreach (var span in cells[c].Spans)
                {
                    var box = span.Box;
                    if (!(box.Left >= left && box.Right <= right && box.Top >= low && box.Bottom <= high
                          && box.Width > 0f && box.Height > 0f) || string.IsNullOrWhiteSpace(span.Text))
                        return false;
                    owned++;
                }
            }
        }
        foreach (var span in _spans)
        {
            var box = span.Box;
            if (box.Right > xs[0] && box.Left < xs[^1] && box.Bottom > bands[0] && box.Top < bands[^1]
                && !string.IsNullOrWhiteSpace(span.Text))
                owned--;
        }
        return owned == 0;
    }

    // ── Wide tables with merged cells (source_spanned_rows.rs) ───────────────

    internal const int MaxSourceSpannedColumns = 18;
    private const int MinSourceSpannedColumns = 16;
    private const int MaxSourceSpannedPaths = 128;
    private const int MaxSourceSpannedWords = 1024;
    private const float MaxRuleStrokeWidth = 2.0f;
    private const float RuleTolerance = 1.0f;

    /// <summary>
    /// The one table of sixteen to eighteen columns that a page's rules draw where nothing narrower was found: three
    /// rows, the middle one merging tracks, with every cell closed by dark rules and every word in one cell.
    /// <paramref name="page"/> is asked for the page's bounds only once the rules look like such a table, and
    /// answers null where something on the page could hide a rule.
    /// </summary>
    public static RuledGrid? RecoverWideTable(
        List<TableSpan> spans, List<PdfPath> paths, TableDetectionConfig config, Func<OxRect?> page)
    {
        if (!MayHoldWideTable(spans, paths) || paths.Count > MaxSourceSpannedPaths) return null;
        var lines = paths.ConvertAll(static p => new RuledPath(p));
        int vertical = 0, horizontal = 0;
        foreach (var line in lines)
        {
            if (line.IsVertical(RuleTolerance)) vertical++;
            if (line.IsHorizontal(RuleTolerance)) horizontal++;
        }
        if (vertical <= MinSourceSpannedColumns || horizontal < 4 || page() is not { } bounds) return null;

        var retry = new TableDetectionConfig
        {
            ColumnTolerance = config.ColumnTolerance, RowTolerance = config.RowTolerance,
            MinTableCells = config.MinTableCells, MinTableColumns = config.MinTableColumns,
            MaxTableColumns = MaxSourceSpannedColumns,
        };
        var tables = Detect(spans, paths, retry, recover: false).FindAll(static t => !t.BelowThreshold);
        if (tables.Count != 1) return null;
        var table = tables[0];
        if (table.ColCount <= config.MaxTableColumns || table.Bbox is not { } box || !bounds.ContainsRect(box)
            || LooksLikeProse(table) || !CertifiesSourceSpannedTable(table, spans, lines))
            return null;
        table.IsRecovered = true;
        return table;
    }

    /// <summary>Whether a page has the paths of sixteen columns, and no more words than such a table is read among.</summary>
    internal static bool MayHoldWideTable(List<TableSpan> spans, List<PdfPath> paths) =>
        paths.Count >= MinSourceSpannedColumns + 5 && spans.Count is > 0 and <= MaxSourceSpannedWords;

    internal static bool CertifiesSourceSpannedTable(RuledGrid table, List<TableSpan> spans, List<RuledPath> paths)
    {
        int columns = table.ColCount;
        if (table.Rows.Count != 3 || table.Bbox is not { } bounds
            || columns is < MinSourceSpannedColumns or > MaxSourceSpannedColumns
            || paths.Count is < MinSourceSpannedColumns + 5 or > MaxSourceSpannedPaths || spans.Count > MaxSourceSpannedWords)
            return false;
        RuledRow upper = table.Rows[0], merged = table.Rows[1], lower = table.Rows[2];
        if (upper.Cells.Count != columns || lower.Cells.Count != columns
            || merged.Cells.FindAll(static c => c.Colspan > 1).Count < 2
            || upper.Cells.Exists(static c => c.Bbox is null)
            || RowBounds(upper) is not { } high || RowBounds(merged) is not { } middle || RowBounds(lower) is not { } low)
            return false;
        var tracks = upper.Cells.ConvertAll(static c => c.Bbox!.Value);
        return high.Top == middle.Bottom && middle.Top == low.Bottom && SameBox(high.Union(low), bounds)
            && RowMatchesRules(upper, tracks, high, paths, false)
            && RowMatchesRules(merged, tracks, middle, paths, true)
            && RowMatchesRules(lower, tracks, low, paths, false)
            && HoldsExactly(table, spans, bounds);
    }

    private static bool SameBox(OxRect a, OxRect b) => a.X == b.X && a.Y == b.Y && a.Width == b.Width && a.Height == b.Height;

    private static OxRect? RowBounds(RuledRow row) =>
        row.Cells.Count > 0 && row.Cells[0].Bbox is { } first && row.Cells[^1].Bbox is { } last ? first.Union(last) : null;

    private static bool RowMatchesRules(RuledRow row, List<OxRect> tracks, OxRect band, List<RuledPath> paths, bool merged)
    {
        int at = 0;
        foreach (var cell in row.Cells)
        {
            int width = cell.Colspan;
            if (width < 1 || at + width > tracks.Count || cell.Rowspan != 1 || (!merged && width != 1)
                || cell.Bbox is not { } box || box.Left != tracks[at].Left || box.Right != tracks[at + width - 1].Right
                || box.Top != band.Top || box.Bottom != band.Bottom || !IsClosedCell(paths, box))
                return false;
            for (int inner = at + 1; inner < at + width; inner++)
                if (HasPaintedRule(paths, true, tracks[inner].Left, band.Top, band.Bottom)) return false;
            at += width;
        }
        return at == tracks.Count;
    }

    /// <summary>Whether painted rules close every cell of a table on all four sides.</summary>
    internal static bool EveryCellClosed(RuledGrid table, List<RuledPath> paths)
    {
        bool any = false;
        foreach (var row in table.Rows)
            foreach (var cell in row.Cells)
            {
                any = true;
                if (cell.Bbox is not { } box || !IsClosedCell(paths, box)) return false;
            }
        return any;
    }

    private static bool IsClosedCell(List<RuledPath> paths, OxRect box) =>
        box.Width > 2f * SnapTol && box.Height > 2f * SnapTol
        && HasPaintedRule(paths, false, box.Top, box.Left, box.Right)
        && HasPaintedRule(paths, false, box.Bottom, box.Left, box.Right)
        && HasPaintedRule(paths, true, box.Left, box.Top, box.Bottom)
        && HasPaintedRule(paths, true, box.Right, box.Top, box.Bottom);

    /// <summary>A thin, dark, undashed stroke at a coordinate, along the whole of an extent.</summary>
    internal static bool HasPaintedRule(List<RuledPath> paths, bool vertical, float coordinate, float start, float end)
    {
        foreach (var path in paths)
        {
            var b = path.Bbox;
            var (minor, center, low, high) = vertical
                ? (b.Width, b.Center.X, b.Top, b.Bottom)
                : (b.Height, b.Center.Y, b.Left, b.Right);
            if (minor <= RuleTolerance && Near(center, coordinate) && low <= start + RuleTolerance && high >= end - RuleTolerance
                && path.Source.IsStraightLine && !path.Source.Dashed && path.StrokeWidth is >= 0f and <= MaxRuleStrokeWidth
                && path.Stroke is { } color && IsDarkOnWhite(color))
                return true;
        }
        return false;
    }

    internal static bool IsDarkOnWhite(OxColor c) =>
        c.R is >= 0f and <= 1f && c.G is >= 0f and <= 1f && c.B is >= 0f and <= 1f
        && 0.2126f * c.R + 0.7152f * c.G + 0.0722f * c.B <= 0.5f;

    private static bool HoldsExactly(RuledGrid table, List<TableSpan> spans, OxRect bounds)
    {
        var claimed = new HashSet<TableSpan>(ReferenceEqualityComparer.Instance);
        foreach (var row in table.Rows)
            foreach (var cell in row.Cells)
            {
                if (cell.IsBlank || cell.Spans.Count == 0) return false;
                foreach (var span in cell.Spans)
                    if (string.IsNullOrWhiteSpace(span.Text) || !cell.Bbox!.Value.ContainsRect(span.Box) || !claimed.Add(span))
                        return false;
            }
        foreach (var span in spans)
            if (!string.IsNullOrWhiteSpace(span.Text) && bounds.Intersects(span.Box) && !claimed.Remove(span)) return false;
        return claimed.Count == 0;
    }
}
