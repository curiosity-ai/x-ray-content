// Tables whose cells are painted rather than ruled. Port of
// `structure/spatial_table_detector/filled_cells.rs` and `filled_cells/record_bands.rs`.
//
// The paths here carry no optional-content layer and no matrix of their own (a layer that is off is
// not collected, and coordinates are already in page space), so the reference's checks on those two
// have nothing to test.
using System;
using System.Collections.Generic;
using XRay.Content.Internal.PdfOxide;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// A complete tiling of the words by filled cells of contrasting rows, and the paths that make it up without the
/// fills painted behind the text inside a cell, which would otherwise be read as cells of their own.
/// </summary>
internal sealed class PdfPaintedCells
{
    private const int MaxPaths = 1024;
    private const int MaxWords = 4096;
    private const int MaxWork = 131072;
    private const float SnapTol = PdfRuledTables.SnapTol;

    /// <summary>The paths left once the paint behind the text is taken away.</summary>
    public readonly List<RuledPath> Paths;
    private readonly List<TableSpan>[] _words;
    private readonly int _columns;
    private readonly List<RuledPath> _cells;
    private readonly float _tolerance;

    private PdfPaintedCells(List<RuledPath> paths, List<TableSpan>[] words, int columns, List<RuledPath> cells, float tolerance)
    {
        Paths = paths;
        _words = words;
        _columns = columns;
        _cells = cells;
        _tolerance = tolerance;
    }

    /// <summary>What the checks of one page may still cost.</summary>
    private sealed class Budget
    {
        private int _left = MaxWork;
        public bool Spend(int units = 1) => (_left -= units) >= 0;
    }

    /// <summary>
    /// The page's painted cells, or null where any path is something other than a plain fill, the fills do not tile
    /// the region, a word belongs to no single cell, or nothing is painted inside a cell.
    /// </summary>
    public static PdfPaintedCells? Prepare(List<TableSpan> spans, List<RuledPath> paths, TableDetectionConfig config)
    {
        if (paths.Count < config.MinTableCells || paths.Count > MaxPaths || spans.Count > MaxWords) return null;
        if (!AllPlainFills(paths)) return null;
        var budget = new Budget();
        if (MaximalCells(paths, budget) is not { } cells || cells.Count == paths.Count) return null;
        int columns = TiledRows(cells, config, budget);
        if (columns == 0) return null;
        float tolerance = MathF.Min((float)config.RowTolerance, SnapTol);
        if (OwnedWords(spans, cells, tolerance, budget) is not { } words) return null;
        for (int start = 0; start < words.Length; start += columns)
        {
            int filled = 0;
            for (int c = 0; c < columns; c++) if (words[start + c].Count > 0) filled++;
            if (filled < 2) return null;
        }
        return RemoveNested(paths, cells, words, tolerance, budget) is { } kept
            ? new PdfPaintedCells(kept, words, columns, cells, tolerance)
            : null;
    }

    /// <summary>Whether the tables read from <see cref="Paths"/> are this tiling, cell for cell and word for word.</summary>
    public bool Accepts(List<RuledGrid> tables)
    {
        if (tables.Count != 1) return false;
        var table = tables[0];
        if (table.BelowThreshold || table.ColCount != _columns || table.Rows.Count != _words.Length / _columns) return false;
        for (int r = 0; r < table.Rows.Count; r++)
        {
            var cells = table.Rows[r].Cells;
            if (cells.Count != _columns) return false;
            for (int c = 0; c < _columns; c++)
                if (!SameCell(cells[c], _words[r * _columns + c])) return false;
        }
        return PdfRuledTables.IsRealGrid(table) && !PdfRuledTables.LooksLikeProse(table);
    }

    /// <summary>
    /// For each cell of an accepted table, row by row, the box of its one word where that word stands up to the row
    /// tolerance out of the top of its painted cell; null where no cell has such a word.
    /// </summary>
    public OxRect?[]? Overhangs(RuledGrid table)
    {
        OxRect?[]? result = null;
        int i = 0;
        foreach (var row in table.Rows)
        {
            foreach (var cell in row.Cells)
            {
                if (_words[i].Count == 1 && Overhang(cell, _cells[i].Bbox, _words[i][0], _tolerance) is { } box)
                    (result ??= new OxRect?[_words.Length])[i] = box;
                i++;
            }
        }
        return result;
    }

    internal static OxRect? Overhang(RuledCell cell, OxRect paint, TableSpan word, float tolerance)
    {
        var box = word.Box;
        return cell.Rowspan == 1 && cell.Colspan == 1 && SameText(cell.Text, word.Text)
            && cell.Bbox is { } held && SameBounds(held, paint)
            && paint.Left <= box.Left && box.Right <= paint.Right
            && paint.Top < box.Top && box.Top < paint.Bottom
            && box.Bottom > paint.Bottom && box.Bottom - paint.Bottom <= tolerance
            && OwnsWord(paint, box, tolerance)
            ? box : null;
    }

    /// <summary>Equal but for the space a word of ours carries in front of it.</summary>
    private static bool SameText(string cell, string word) => cell.AsSpan().Trim().SequenceEqual(word.AsSpan().Trim());

    private static bool SameCell(RuledCell cell, List<TableSpan> words)
    {
        if (cell.Spans.Count != words.Count) return false;
        for (int i = 0; i < words.Count; i++) if (!ReferenceEquals(cell.Spans[i], words[i])) return false;
        return ShowsItsWords(cell);
    }

    /// <summary>Whether a cell's text is the text of its words, white space aside.</summary>
    internal static bool ShowsItsWords(RuledCell cell)
    {
        int at = 0;
        string text = cell.Text;
        foreach (var span in cell.Spans)
        {
            foreach (char c in span.Text)
            {
                if (char.IsWhiteSpace(c)) continue;
                while (at < text.Length && char.IsWhiteSpace(text[at])) at++;
                if (at >= text.Length || text[at++] != c) return false;
            }
        }
        while (at < text.Length && char.IsWhiteSpace(text[at])) at++;
        return at == text.Length;
    }

    // ── Geometry ─────────────────────────────────────────────────────────────

    /// <summary>Rust's <c>f32::EPSILON</c>.</summary>
    private const float Epsilon = 1.1920929e-7f;

    private static bool Same(float a, float b) =>
        MathF.Abs(a - b) <= Epsilon * MathF.Max(MathF.Max(MathF.Abs(a), MathF.Abs(b)), 1f) * 2f;

    private static bool IsProper(in OxRect r) => r.Left < r.Right && r.Top < r.Bottom && RuledMath.IsFinite(r);

    private static bool Contains(in OxRect outer, in OxRect inner) =>
        (outer.Left <= inner.Left || Same(outer.Left, inner.Left))
        && (outer.Right >= inner.Right || Same(outer.Right, inner.Right))
        && (outer.Top <= inner.Top || Same(outer.Top, inner.Top))
        && (outer.Bottom >= inner.Bottom || Same(outer.Bottom, inner.Bottom));

    private static bool SameBounds(in OxRect a, in OxRect b) =>
        Same(a.Left, b.Left) && Same(a.Right, b.Right) && Same(a.Top, b.Top) && Same(a.Bottom, b.Bottom);

    internal static bool SameFill(RuledPath a, RuledPath b) =>
        a.Fill is { } x && b.Fill is { } y && x.R == y.R && x.G == y.G && x.B == y.B;

    private static bool AllPlainFills(List<RuledPath> paths)
    {
        foreach (var path in paths) if (!IsPlainFill(path)) return false;
        return true;
    }

    /// <summary>One `re` filled in one colour, with no outline.</summary>
    internal static bool IsPlainFill(RuledPath path)
    {
        var source = path.Source;
        if (source.Operations.Count != 1 || source.Operations[0].Kind != PathOpKind.Rectangle
            || source.Stroked || !IsProper(path.Bbox) || path.Fill is not { } fill || !path.HasFill)
            return false;
        var op = source.Operations[0];
        var drawn = new PathRect(op.X1, op.Y1, op.X2, op.Y2);
        return SameBounds(path.Bbox, new OxRect((float)drawn.X, (float)drawn.Y, (float)drawn.Width, (float)drawn.Height))
            && fill.R is >= 0f and <= 1f && fill.G is >= 0f and <= 1f && fill.B is >= 0f and <= 1f;
    }

    /// <summary>
    /// The fills no other fill holds, from the top of the page down and then from the left. Null where two fills of
    /// different colours have the same box.
    /// </summary>
    private static List<RuledPath>? MaximalCells(List<RuledPath> paths, Budget budget)
    {
        var cells = new List<RuledPath>();
        for (int i = 0; i < paths.Count; i++)
        {
            if (!budget.Spend(paths.Count + 1)) return null;
            bool nested = false;
            for (int j = 0; j < paths.Count; j++)
            {
                if (i == j || !Contains(paths[j].Bbox, paths[i].Bbox)) continue;
                if (!SameBounds(paths[j].Bbox, paths[i].Bbox)) nested = true;
                else if (!SameFill(paths[i], paths[j])) return null;
                else nested |= j < i;
            }
            if (!nested) cells.Add(paths[i]);
        }
        PdfOxide.Layout.OxSpanCompare.SortStable(cells, static (a, b) =>
        {
            int row = b.Bbox.Top.CompareTo(a.Bbox.Top);
            return row != 0 ? row : a.Bbox.Left.CompareTo(b.Bbox.Left);
        });
        return cells;
    }

    /// <summary>The columns of cells that fill whole rows, each row one colour and touching the next; 0 if they do not.</summary>
    private static int TiledRows(List<RuledPath> cells, TableDetectionConfig config, Budget budget)
    {
        if (cells.Count == 0) return 0;
        var first = cells[0];
        int columns = 1;
        while (columns < cells.Count && Same(cells[columns].Bbox.Top, first.Bbox.Top)) columns++;
        if (columns < Math.Max(config.MinTableColumns, 2) || columns > config.MaxTableColumns
            || cells.Count < config.MinTableCells || cells.Count % columns != 0 || cells.Count / columns < 2
            || !budget.Spend(cells.Count))
            return 0;

        float previousTop = first.Bbox.Bottom;
        bool contrasting = false;
        for (int start = 0; start < cells.Count; start += columns)
        {
            var lead = cells[start];
            if (!Same(lead.Bbox.Bottom, previousTop)) return 0;
            for (int c = 0; c < columns; c++)
            {
                var cell = cells[start + c];
                if (!Same(cell.Bbox.Top, lead.Bbox.Top) || !Same(cell.Bbox.Bottom, lead.Bbox.Bottom)
                    || !Same(cell.Bbox.Left, cells[c].Bbox.Left) || !Same(cell.Bbox.Right, cells[c].Bbox.Right)
                    || !SameFill(cell, lead) || (c > 0 && !Same(cells[start + c - 1].Bbox.Right, cell.Bbox.Left)))
                    return 0;
            }
            contrasting |= !SameFill(lead, first);
            previousTop = lead.Bbox.Top;
        }
        return contrasting ? columns : 0;
    }

    private static bool OwnsWord(in OxRect cell, in OxRect word, float tolerance)
    {
        float anchor = word.Center.Y;
        return cell.Top < anchor && anchor < cell.Bottom
            && Contains(new OxRect(cell.X, cell.Y - tolerance, cell.Width, cell.Height + 2f * tolerance), word);
    }

    /// <summary>The words of each cell; null where a word on the tiling is not in exactly one of its cells.</summary>
    private static List<TableSpan>[]? OwnedWords(List<TableSpan> spans, List<RuledPath> cells, float tolerance, Budget budget)
    {
        var region = cells[0].Bbox.Union(cells[^1].Bbox);
        var owned = new List<TableSpan>[cells.Count];
        for (int i = 0; i < owned.Length; i++) owned[i] = new List<TableSpan>();
        foreach (var span in spans)
        {
            if (!budget.Spend(1 + span.Text.Length)) return null;
            if (string.IsNullOrWhiteSpace(span.Text)) continue;
            var box = span.Box;
            if (!IsProper(box)) return null;
            if (!box.Intersects(region)) continue;
            if (!budget.Spend(cells.Count)) return null;
            int owner = -1;
            for (int i = 0; i < cells.Count; i++)
            {
                if (!OwnsWord(cells[i].Bbox, box, tolerance)) continue;
                if (owner >= 0) return null;
                owner = i;
            }
            if (owner < 0) return null;
            owned[owner].Add(span);
        }
        return owned;
    }

    /// <summary>
    /// The paths that are cells or the thin borders of cells. Null where nothing is taken away, or where something
    /// inside a cell is neither the paint behind one line of its text nor an underline of it.
    /// </summary>
    private static List<RuledPath>? RemoveNested(
        List<RuledPath> paths, List<RuledPath> cells, List<TableSpan>[] words, float tolerance, Budget budget)
    {
        var kept = new List<RuledPath>(paths.Count);
        foreach (var path in paths)
        {
            if (!budget.Spend(cells.Count + 1)) return null;
            int owner = -1;
            for (int i = 0; i < cells.Count; i++)
            {
                if (!Contains(cells[i].Bbox, path.Bbox)) continue;
                if (owner >= 0) return null;
                owner = i;
            }
            if (owner < 0) return null;
            var cell = cells[owner];
            var box = path.Bbox;
            bool thin = path.IsHorizontal(SnapTol);
            bool boundary = thin && Same(box.Left, cell.Bbox.Left) && Same(box.Right, cell.Bbox.Right)
                && (Same(box.Top, cell.Bbox.Top) || Same(box.Bottom, cell.Bbox.Bottom));
            if (boundary || SameBounds(box, cell.Bbox)) { kept.Add(path); continue; }
            if (!budget.Spend(2 * words[owner].Count)) return null;
            bool inset = SameFill(path, cell) && Same(box.Left, cell.Bbox.Left) && HoldsOneLine(box, words[owner], tolerance);
            if (!inset && !(thin && Underlines(box, words[owner], tolerance))) return null;
        }
        return kept.Count < paths.Count ? kept : null;
    }

    private static bool HoldsOneLine(in OxRect box, List<TableSpan> words, float tolerance)
    {
        float? line = null;
        foreach (var word in words)
        {
            var at = word.Box.Center;
            if (at.Y <= box.Top || at.Y >= box.Bottom) continue;
            line ??= at.Y;
            if (at.X <= box.Left || at.X >= box.Right || MathF.Abs(line.Value - at.Y) > tolerance) return false;
        }
        return line is not null;
    }

    private static bool Underlines(in OxRect box, List<TableSpan> words, float tolerance)
    {
        OxRect? line = null;
        foreach (var word in words)
        {
            float gap = word.Box.Top - box.Bottom;
            if (gap >= 0f && gap <= tolerance) line = line is { } l ? l.Union(word.Box) : word.Box;
        }
        return line is { } all && Same(all.Left, box.Left) && MathF.Abs(all.Right - box.Right) <= box.Height;
    }

    // ── Record bands (record_bands.rs) ───────────────────────────────────────

    /// <summary>
    /// The records of a grid whose painted rows are, in turn, a record and a lower empty spacer in another colour.
    /// Null where the rows are anything else. <paramref name="rows"/> are the rows as the words were assigned.
    /// </summary>
    public static RuledGrid? PreserveRecordBands(
        List<RuledRow> rows, List<TableSpan> spans, List<RuledPath> paths, TableDetectionConfig config)
    {
        if (rows.Count < 5 || paths.Count > MaxPaths || spans.Count > MaxWords) return null;
        for (int r = 0; r < 5; r++)
            if (rows[r].Cells.Exists(static c => c.Spans.Count > 0) != (r % 2 == 0)) return null;
        if (!AllPlainFills(paths)) return null;

        var budget = new Budget();
        if (MaximalCells(paths, budget) is not { } cells) return null;
        int columns = TiledRows(cells, config, budget);
        if (columns == 0 || cells.Count != (long)rows.Count * columns || !OnlyTopBorderInsets(paths, cells, columns, budget)
            || OwnedWords(spans, cells, (float)config.RowTolerance, budget) is not { } words)
            return null;
        for (int r = 0; r < rows.Count; r++)
        {
            if (rows[r].Cells.Count != columns) return null;
            for (int c = 0; c < columns; c++)
            {
                var held = rows[r].Cells[c].Spans.FindAll(static s => !string.IsNullOrWhiteSpace(s.Text));
                var own = words[r * columns + c];
                if (held.Count != own.Count) return null;
                for (int i = 0; i < own.Count; i++) if (!ReferenceEquals(held[i], own[i])) return null;
            }
        }
        int records = RecordRows(cells, columns, words);
        if (records == 0 || BuildRecords(rows, cells, columns, records, config) is not { } table) return null;

        var owned = new HashSet<TableSpan>(ReferenceEqualityComparer.Instance);
        foreach (var cell in words) foreach (var word in cell) owned.Add(word);
        var bounds = table.Bbox!.Value;
        foreach (var span in spans)
            if (!string.IsNullOrWhiteSpace(span.Text) && span.Box.Intersects(bounds) && !owned.Contains(span)) return null;
        return table;
    }

    private static bool OnlyTopBorderInsets(List<RuledPath> paths, List<RuledPath> cells, int columns, Budget budget)
    {
        foreach (var path in paths)
        {
            if (!budget.Spend(cells.Count)) return false;
            bool valid = false;
            for (int i = 0; i < cells.Count && !valid; i++)
            {
                var cell = cells[i];
                if (!Same(path.Bbox.Left, cell.Bbox.Left) || !Same(path.Bbox.Right, cell.Bbox.Right)
                    || !Same(path.Bbox.Bottom, cell.Bbox.Bottom))
                    continue;
                valid = (Same(path.Bbox.Top, cell.Bbox.Top) && SameFill(path, cell))
                    || (i < columns && path.Bbox.Top > cell.Bbox.Top && path.IsHorizontal(PdfRuledTables.BandRuleSpanTol));
            }
            if (!valid) return false;
        }
        return true;
    }

    /// <summary>The rows up to the last record, or 0 where records and spacers do not alternate.</summary>
    private static int RecordRows(List<RuledPath> cells, int columns, List<TableSpan>[] words)
    {
        int rows = words.Length / columns, last = -1, active = 0;
        for (int i = words.Length - 1; i >= 0; i--) if (words[i].Count > 0) { last = i / columns; break; }
        for (int c = 0; c < columns; c++) if (words[c].Count > 0) active++;
        int visible = last + 1;
        if (active < 3 || visible < 5 || last % 2 != 0 || rows - visible > 2 || SameFill(cells[0], cells[columns])) return 0;

        for (int r = 0; r < rows; r++)
        {
            bool record = r % 2 == 0;
            if (!SameFill(cells[r * columns], record ? cells[0] : cells[columns])) return 0;
            int filled = 0;
            bool whole = true, within = true;
            for (int c = 0; c < columns; c++)
            {
                bool has = words[r * columns + c].Count > 0, track = words[c].Count > 0;
                if (has) filled++;
                whole &= has == track;
                within &= !has || track;
            }
            if (!(r == last ? filled >= 2 && within : r < last && record ? whole : filled == 0)) return 0;
            if (record) continue;
            float height = cells[r * columns].Bbox.Height;
            if (r + 1 >= rows || height >= cells[(r - 1) * columns].Bbox.Height || height >= cells[(r + 1) * columns].Bbox.Height)
                return 0;
        }
        return visible;
    }

    private static RuledGrid? BuildRecords(
        List<RuledRow> original, List<RuledPath> paint, int columns, int records, TableDetectionConfig config)
    {
        var table = new RuledGrid { ColCount = columns };
        float previous = float.PositiveInfinity;
        int filled = 0;
        for (int r = 0; r < records; r += 2)
        {
            var row = original[r].Clone();
            if (original[r].IsHeader) return null;
            float foot = float.PositiveInfinity;
            foreach (var cell in row.Cells) foreach (var span in cell.Spans) foot = MathF.Min(foot, span.Box.Top);
            if (float.IsInfinity(foot)) return null;
            OxRect? region = null;
            for (int c = 0; c < columns; c++)
            {
                var cell = row.Cells[c];
                if (cell.Colspan != 1 || cell.Rowspan != 1 || cell.IsHeader || original[r].Cells[c].IsHeader) return null;
                var box = paint[r * columns + c].Bbox;
                // The last record's paint may run on under it; the record ends where its text does.
                if (r + 1 == records) box = new OxRect(box.X, foot, box.Width, box.Bottom - foot);
                foreach (var span in cell.Spans) box = box.Union(span.Box);
                cell.Bbox = box;
                region = region is { } known ? known.Union(box) : box;
                if (cell.Text.Length > 0) filled++;
            }
            if (region!.Value.Bottom > previous) return null;
            previous = region.Value.Top;
            table.Bbox = table.Bbox is { } all ? all.Union(region.Value) : region;
            table.Rows.Add(row);
        }
        return filled >= config.MinTableCells && PdfRuledTables.IsRealGrid(table) && PdfRuledTables.IsValidTable(table)
            && !PdfRuledTables.LooksLikeProse(table) ? table : null;
    }
}
