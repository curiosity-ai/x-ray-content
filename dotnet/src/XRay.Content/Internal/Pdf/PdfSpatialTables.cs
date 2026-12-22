// Ruling-line table detection: the tier upstream reaches through pdf_oxide's
// `structure::spatial_table_detector`, which xberg drives twice per page — once
// strict (`extract_tables_native`) and once relaxed (`extract_tables_bordered`).
// This is its entry point: the words, the strokes worth reading as rules, and the filter on what
// `PdfRuledTables` makes of them.
//
// The text-strategy tiers are not part of this file: the port already reaches
// borderless grids through `PdfLayoutTables` (the geometric fallback), and the
// reference outputs are generated with the layout detector off.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Layout;
using XRay.Content.Types;

namespace XRay.Content.Internal.Pdf;

/// <summary>Knobs shared by the strict (native) and relaxed (bordered) passes.</summary>
internal sealed class TableDetectionConfig
{
    public double ColumnTolerance;
    public double RowTolerance;
    public int MinTableCells;
    public int MinTableColumns;
    public int MaxTableColumns;

    /// <summary>pdf_oxide `TableDetectionConfig::strict()`, as `extract_tables_native` uses it.</summary>
    public static TableDetectionConfig Strict() => new()
    {
        ColumnTolerance = 2.0,
        RowTolerance = 1.0,
        MinTableCells = 6,
        MinTableColumns = 3,
        MaxTableColumns = 12,
    };

    /// <summary>The relaxed Lines-strategy pass `extract_tables_bordered` runs.</summary>
    public static TableDetectionConfig Bordered() => new()
    {
        ColumnTolerance = 3.0,
        RowTolerance = 2.0,
        MinTableCells = 4,
        MinTableColumns = 2,
        MaxTableColumns = 15,
    };
}

/// <summary>One word-sized piece of page text, as the detector sees it.</summary>
internal sealed class TableSpan
{
    public string Text = "";
    public PathRect Bbox;
    public double FontSize;
    public bool IsBold;
    public string Font = "";
    /// <summary>Whether the page marks the word's content for its structure tree.</summary>
    public bool IsMarked;
    /// <summary>Where the point of a decimal number starts, for a level word that has exactly one.</summary>
    public float? PointX;
    public OxRect Box => new((float)Bbox.X, (float)Bbox.Y, (float)Bbox.Width, (float)Bbox.Height);
    public double CenterX => Bbox.CenterX;
    public double CenterY => Bbox.CenterY;
}

internal sealed class GridCell
{
    public string Text = "";
    public List<int> SpanIndices = new();
    public int Colspan = 1;
    public int Rowspan = 1;
    public PathRect? Bbox;
    public bool IsHeader;
}

internal sealed class GridRow
{
    public bool IsHeader;
    public List<GridCell> Cells = new();
    public GridRow(bool isHeader) { IsHeader = isHeader; }
    public GridRow Clone() => new(IsHeader)
    {
        Cells = Cells.Select(c => new GridCell
        {
            Text = c.Text, SpanIndices = new List<int>(c.SpanIndices), Bbox = c.Bbox, IsHeader = c.IsHeader,
        }).ToList(),
    };
}

/// <summary>
/// A table the ruling-line tier read, with the grid geometry it was read from.
/// </summary>
/// <param name="Table">The table as the pipeline emits it.</param>
/// <param name="ColumnBoundaries">
/// The x of every gridline bounding its columns, or null where the tier inferred the columns
/// rather than reading them off the page.
/// </param>
/// <param name="IsContinuationCandidate">
/// Whether the band was too small to stand on its own and is offered only as the continuation
/// of a table on a neighbouring page.
/// </param>
/// <param name="LeavesPageOpen">
/// Whether nothing but the paint shows the page's only ruled table, so that the page still goes to the tier that
/// reads tables without rules, for what lies clear of this one (`RuledTableExtraction::recovered_only`).
/// </param>
internal readonly record struct RuledTable(
    Table Table, double[]? ColumnBoundaries, bool IsContinuationCandidate, bool LeavesPageOpen = false);

internal sealed class GridTable
{
    public List<GridRow> Rows = new();
    public bool HasHeader;
    public int ColCount;
    public PathRect? Bbox;
}

internal static partial class PdfSpatialTables
{
    private const double MinEdgeLen = 5.0;
    private const double LineAxisTol = 2.0;

    /// <summary>Line/rect path count above which a page is a drawing, not a ruled table.</summary>
    private const int MaxTableEdges = 1500;

    /// <summary>
    /// Fraction of a horizontal stroke that must run over glyphs before it is read as text
    /// decoration rather than a ruling.
    /// </summary>
    private const double DecorationMinTextCoverage = 0.5;

    /// <summary>
    /// How far inside a word's own box a stroke must sit to be crossing it. A ruling line sits
    /// on the row boundary, which is the very edge of the adjacent words' boxes (measured on
    /// tracked-changes documents: the descender edge, 0.96 and up); a strikethrough sits near
    /// the middle (0.25 - 0.35). The band between those two is wide, so the margin is chosen
    /// well clear of both ends rather than tuned to either.
    /// </summary>
    private const double DecorationBandMargin = 0.15;

    /// <summary>Gap, in em, under which two pieces of one run are one word.</summary>
    private const float WordFuseEm = 1.0f;

    /// <summary>Height of one bucket of the word index the decoration filter probes.</summary>
    private const double DecorationBucketHeight = 8.0;

    /// <summary>
    /// The words <c>extract_words</c> produces from a page's spans, in the shape the
    /// detector consumes. The clustering, the whitespace split and the adjacency merge all
    /// live in <see cref="OxWordExtraction"/>; this only re-shapes the result.
    /// </summary>
    /// <remarks>
    /// The spans reaching here are the word path's own — postprocessed and ordered by
    /// <see cref="XRay.Content.Internal.PdfOxide.Layout.OxPageOrder.PageReadingOrder"/> — so the
    /// page /Rotate mapping and the rotated reading frame have already been applied to their
    /// geometry. This is not the plain-text path's span list.
    /// </remarks>
    public static List<TableSpan> WordsFromOxSpans(IReadOnlyList<OxTextSpan> spans)
    {
        // Pieces of one word that only a wide kern set apart are one word again; a jump to another column is many ems
        // wide, and a step back is another line (`extract_table_word_spans`).
        var fused = new List<OxWord>();
        foreach (var w in OxWordExtraction.ExtractWords(spans))
        {
            // The space of the source goes with the word: on a tight or tiny face the gap alone does not show it.
            if (w.SpaceBefore) w.Text = " " + w.Text;
            if (fused.Count > 0 && w.ContinuesPrevious && fused[^1] is var prev
                && MathF.Abs(w.Bbox.X - (prev.Bbox.X + prev.Bbox.Width))
                    < MathF.Max(MathF.Max(prev.AvgFontSize, w.AvgFontSize), 1.0f) * WordFuseEm)
                prev.Absorb(w);
            else
                fused.Add(w);
        }

        var words = new List<TableSpan>();
        foreach (var w in fused)
        {
            words.Add(new TableSpan
            {
                Text = w.Text,
                Bbox = new PathRect(w.Bbox.X, w.Bbox.Y, w.Bbox.Width, w.Bbox.Height),
                FontSize = w.AvgFontSize,
                IsBold = w.IsBold,
                Font = w.DominantFont,
                IsMarked = w.Mcid is not null,
                PointX = w.PointX is { } x && w.RotationDegrees == 0f && x >= w.Bbox.Left && x <= w.Bbox.Right
                    && w.Text.IndexOf('.') == w.Text.LastIndexOf('.') ? x : null,
            });
        }
        return words;
    }

    /// <summary>
    /// Split Tj-run spans into word-sized ones. The fallback for the pages the ported
    /// extractor did not run on, which have no per-glyph geometry to cluster: widths are
    /// apportioned by UTF-8 byte offset instead.
    /// </summary>
    public static List<TableSpan> SpansToWords(List<TextSpan> spans)
    {
        var words = new List<TableSpan>();
        foreach (var span in spans)
        {
            string text = span.Text;
            if (text.Trim().Length == 0) continue;

            bool hasInteriorWhitespace = false;
            string trimmed = text.Trim();
            foreach (char c in trimmed) if (char.IsWhiteSpace(c)) { hasInteriorWhitespace = true; break; }
            if (!hasInteriorWhitespace)
            {
                words.Add(new TableSpan
                {
                    Text = trimmed,
                    Bbox = new PathRect(span.X, span.Y, span.Width, span.Height),
                    FontSize = span.FontSize,
                });
                continue;
            }

            byte[] full = Encoding.UTF8.GetBytes(text);
            double totalBytes = full.Length;
            if (totalBytes <= 0) continue;
            int searchStart = 0;
            foreach (string word in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                byte[] wb = Encoding.UTF8.GetBytes(word);
                int offset = IndexOfBytes(full, wb, searchStart);
                if (offset < 0) continue;
                searchStart = offset + wb.Length;
                words.Add(new TableSpan
                {
                    Text = word,
                    Bbox = new PathRect(
                        span.X + span.Width * (offset / totalBytes),
                        span.Y,
                        span.Width * (wb.Length / totalBytes),
                        span.Height),
                    FontSize = span.FontSize,
                });
            }
        }
        return MergeAdjacentWordPieces(words);
    }

    /// <summary>
    /// Glue word pieces that only exist because the producer emitted them as separate
    /// text-showing operators. pdf_oxide's `extract_words` builds words from glyphs, so
    /// `1,011` reaches the detector whole; our spans arrive already cut at every Tj, and
    /// the cell writer joins spans with a space.
    /// </summary>
    private static List<TableSpan> MergeAdjacentWordPieces(List<TableSpan> words)
    {
        if (words.Count < 2) return words;
        var merged = new List<TableSpan>(words.Count) { words[0] };
        for (int i = 1; i < words.Count; i++)
        {
            var prev = merged[^1];
            var cur = words[i];
            double gap = cur.Bbox.X - (prev.Bbox.X + prev.Bbox.Width);
            double fontSize = Math.Max(Math.Max(prev.FontSize, cur.FontSize), 1.0);
            bool sameLine = Math.Abs(prev.Bbox.Y - cur.Bbox.Y) <= 2.0;
            if (sameLine && gap <= fontSize * 0.15 && gap > -fontSize)
            {
                double left = Math.Min(prev.Bbox.X, cur.Bbox.X);
                double right = Math.Max(prev.Bbox.X + prev.Bbox.Width, cur.Bbox.X + cur.Bbox.Width);
                merged[^1] = new TableSpan
                {
                    Text = prev.Text + cur.Text,
                    Bbox = new PathRect(left, Math.Min(prev.Bbox.Y, cur.Bbox.Y), right - left,
                        Math.Max(prev.Bbox.Height, cur.Bbox.Height)),
                    FontSize = fontSize,
                };
                continue;
            }
            merged.Add(cur);
        }
        return merged;
    }

    private static int IndexOfBytes(byte[] haystack, byte[] needle, int start)
    {
        if (needle.Length == 0) return -1;
        for (int i = start; i + needle.Length <= haystack.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < needle.Length; j++)
                if (haystack[i + j] != needle[j]) { match = false; break; }
            if (match) return i;
        }
        return -1;
    }

    /// <summary>
    /// One page's ruled tables, in the shape xberg's `Table` type wants.
    /// Mirrors `extract_tables_native` / `extract_tables_bordered` after their
    /// shared `detect_tables_with_lines` + `convert_extracted_table` steps.
    /// </summary>
    public static List<Table> DetectPageTables(
        List<TableSpan> spans, List<PdfPath> paths, uint pageNumber, TableDetectionConfig config)
    {
        var result = new List<Table>();
        foreach (var ruled in DetectPageRuledTables(spans, paths, pageNumber, config))
            if (!ruled.IsContinuationCandidate) result.Add(ruled.Table);
        return result;
    }

    /// <summary>
    /// One page's ruled tables with the grid geometry behind them, plus the well-formed bands
    /// that fell below the size floor. The geometry is what lets
    /// <see cref="PdfTableContinuation"/> tell a table's continuation on the next page from an
    /// unrelated table that merely starts there; the small bands are what a page break leaves
    /// of a table whose rows are all on the other side of it.
    /// </summary>
    public static List<RuledTable> DetectPageRuledTables(
        List<TableSpan> spans, List<PdfPath> paths, uint pageNumber, TableDetectionConfig config,
        List<PdfDecimalRoles.Witness>? decimalRoles = null, Func<RuledGrid, RuledGrid?>? readBodyPaint = null,
        Func<List<OxTextChar>>? glyphs = null)
    {
        var result = new List<RuledTable>();
        if (CannotBoundACell(paths, config)) return result;
        var lines = RulingPaths(spans, paths);
        if (lines.Count == 0) return result;

        List<RuledPath>? rulings = null;
        var tables = PdfRuledTables.Detect(spans, lines, config);
        ReplaceCollapsed(tables, lines, readBodyPaint, ref rulings);
        foreach (var found in tables)
        {
            // document.rs applies the same prose-rejection filter this public API gets. The
            // size-shaped half of it (two rows, two filled cells to a row) is what a
            // continuation candidate is exempt from, since being too small is what makes it
            // one; the prose rejection still applies to both.
            if (!IsPublic(found, lines, ref rulings)) continue;
            if (decimalRoles is not null) PdfDecimalRoles.Retain(found, decimalRoles);
            bool open = found.FromDoubleRule && !ReadsWithoutPaint(spans, lines, ref rulings);
            foreach (var t in PdfRuledTables.SplitTitledSections(found))
            {
                if (glyphs is not null) PdfRuledDecimalRows.Restore(t, glyphs, paths);
                PdfOpenColumns.Restore(t, spans, paths);
                if (PdfRuledTables.ToTable(t, pageNumber) is not { } table) continue;
                if (!t.BelowThreshold && table.Cells.Count < 2) continue;
                if (table.SourceReread is { } reread) reread.IsNewRoute = open;
                result.Add(new RuledTable(table, t.ColumnBoundaries, t.BelowThreshold, open));
            }
        }
        return result;
    }

    /// <summary>`replace_collapsed_grids`: the page's one table, where its body was read as one row, as its paint shows it.</summary>
    private static void ReplaceCollapsed(
        List<RuledGrid> tables, List<PdfPath> lines, Func<RuledGrid, RuledGrid?>? read, ref List<RuledPath>? rulings)
    {
        if (read is null || !tables.Exists(PdfBodyPaint.MayBeCollapsed)) return;
        int only = -1;
        for (int i = 0; i < tables.Count; i++)
        {
            if (tables[i].BelowThreshold || !IsPublic(tables[i], lines, ref rulings)) continue;
            if (only >= 0) return;
            only = i;
        }
        if (only < 0 || tables[only].IsRecovered || !PdfBodyPaint.MayBeCollapsed(tables[only])
            || tables[only].AllCells.Any(static c => c.OverhangsPaint))
            return;
        if (read(tables[only]) is { } table && IsPublic(table, lines, ref rulings)) tables[only] = table;
    }

    /// <summary>
    /// Whether a page has a few horizontal rules at most, as under a running head and over a foot: no column can be
    /// drawn with them, whatever the words are (`rulings_cannot_bound_a_cell`).
    /// </summary>
    internal static bool CannotBoundACell(List<PdfPath> paths, TableDetectionConfig config)
    {
        int rules = 0;
        foreach (var path in paths)
        {
            if (!path.IsTablePrimitive()) continue;
            if (++rules >= config.MinTableCells) return false;
            var rule = new RuledPath(path);
            if (!rule.IsHorizontal((float)LineAxisTol) || rule.IsVertical((float)LineAxisTol)) return false;
        }
        return true;
    }

    /// <summary>The paths of a page that may be the rules of a table; none where the page is a drawing.</summary>
    private static List<PdfPath> RulingPaths(List<TableSpan> spans, List<PdfPath> paths)
    {
        var lines = new List<PdfPath>();
        if (spans.Count == 0) return lines;

        // A page carrying thousands of line/rect paths is a drawing or a chart, not a ruled
        // table; the collinear-join and intersection sweeps that follow are O(E²), and no real
        // ruled table has more than a few hundred edges.
        int edgeCount = 0;
        foreach (var p in paths)
            if (IsHorizontalLine(p, LineAxisTol) || IsVerticalLine(p, LineAxisTol) || IsRectangle(p))
                edgeCount++;
        if (edgeCount > MaxTableEdges) return lines;

        foreach (var p in paths) if (p.IsTablePrimitive()) lines.Add(p);
        return WithoutTextDecoration(lines, spans);
    }

    /// <summary>
    /// `is_public_ruled_table`: a real grid that does not read as prose. A grid whose every cell is drawn closed is
    /// let off the lower-case starts, whose premise is a column inferred in the middle of a clause.
    /// </summary>
    private static bool IsPublic(RuledGrid table, List<PdfPath> lines, ref List<RuledPath>? rulings) =>
        (table.BelowThreshold || PdfRuledTables.IsRealGrid(table))
        && (!PdfRuledTables.LooksLikeProse(table)
            || (!PdfRuledTables.LooksLikeProse(table, closedGrid: true)
                && PdfRuledTables.EveryCellClosed(table, rulings ??= lines.ConvertAll(static l => new RuledPath(l)))));

    /// <summary>Whether either pass finds a table on the page without what its paint adds (`certify_empty_legacy_routes`).</summary>
    private static bool ReadsWithoutPaint(List<TableSpan> spans, List<PdfPath> lines, ref List<RuledPath>? rulings)
    {
        foreach (var config in new[] { TableDetectionConfig.Strict(), TableDetectionConfig.Bordered() })
            foreach (var table in PdfRuledTables.Detect(spans, lines, config, recover: false))
                if (!table.BelowThreshold && IsPublic(table, lines, ref rulings)) return true;
        return false;
    }

    /// <summary>
    /// The wide table of a page neither pass found one on; see <see cref="PdfRuledTables.RecoverWideTable"/>.
    /// </summary>
    public static RuledTable? DetectWideTable(
        List<TableSpan> spans, List<PdfPath> paths, uint pageNumber, Func<OxRect?> page)
    {
        if (!PdfRuledTables.MayHoldWideTable(spans, paths)
            || PdfRuledTables.RecoverWideTable(spans, RulingPaths(spans, paths), TableDetectionConfig.Bordered(), page) is not { } found
            || PdfRuledTables.ToTable(found, pageNumber) is not { } table)
            return null;
        if (table.SourceReread is { } reread) reread.IsNewRoute = true;
        return new RuledTable(table, found.ColumnBoundaries, false, LeavesPageOpen: true);
    }

    /// <summary>
    /// Drop the horizontal strokes that are text decoration rather than ruling: a
    /// strikethrough is a thin line like any other, and one per struck-out cell is enough to
    /// shred a grid.
    /// </summary>
    /// <remarks>
    /// A tracked-changes document draws a strikethrough over every deleted cell, and those
    /// strokes reach the same edge list as the table's rules. They cross a column rule often
    /// enough to raise an intersection, so the grid gains a row boundary at every struck-out
    /// line; the rows that boundary invents are mostly empty, and the emptiness filters then
    /// discard the table itself. The discriminator is geometric and needs no heuristic about
    /// what a table looks like: <em>a ruling line does not pass through glyphs</em>. A stroke
    /// most of whose length runs over words, at a height inside those words' own boxes rather
    /// than at their edge, is decoration.
    /// <para>
    /// An underline is deliberately left alone: it sits where a rule sits — on the text's
    /// bottom edge — so the same test cannot separate the two, and dropping a real rule costs
    /// more than keeping a stray underline.
    /// </para>
    /// </remarks>
    private static List<PdfPath> WithoutTextDecoration(List<PdfPath> lines, List<TableSpan> spans)
    {
        if (spans.Count == 0) return lines;

        // Words bucketed by height, so each stroke only measures itself against the words it
        // could possibly cross rather than against the whole page.
        var buckets = new Dictionary<int, List<int>>();
        for (int i = 0; i < spans.Count; i++)
        {
            var b = spans[i].Bbox;
            if (b.Bottom <= b.Top) continue;
            int lo = (int)Math.Floor(b.Top / DecorationBucketHeight);
            int hi = (int)Math.Floor(b.Bottom / DecorationBucketHeight);
            for (int k = lo; k <= hi; k++)
            {
                if (!buckets.TryGetValue(k, out var list)) buckets[k] = list = new List<int>();
                list.Add(i);
            }
        }

        var kept = new List<PdfPath>(lines.Count);
        foreach (var path in lines)
        {
            if (IsHorizontalLine(path, LineAxisTol) && IsTextDecoration(path, spans, buckets)) continue;
            kept.Add(path);
        }
        return kept;
    }

    private static bool IsTextDecoration(
        PdfPath path, List<TableSpan> spans, Dictionary<int, List<int>> buckets)
    {
        var r = path.RenderedBbox();
        double left = r.Left, right = r.Right, y = r.CenterY;
        double length = right - left;
        if (length < MinEdgeLen) return false;
        if (!buckets.TryGetValue((int)Math.Floor(y / DecorationBucketHeight), out var candidates)) return false;

        // The x-intervals over which the stroke runs across a word at a height inside that
        // word's box, merged so overlapping words are not counted twice.
        var covered = new List<(double Start, double End)>();
        foreach (int i in candidates)
        {
            var b = spans[i].Bbox;
            double height = b.Bottom - b.Top;
            if (height <= 0) continue;
            double inset = height * DecorationBandMargin;
            if (y <= b.Top + inset || y >= b.Bottom - inset) continue;
            double start = Math.Max(left, b.Left), end = Math.Min(right, b.Right);
            if (end > start) covered.Add((start, end));
        }
        if (covered.Count == 0) return false;

        covered.Sort((a, b) => a.Start.CompareTo(b.Start));
        double total = 0.0, runStart = covered[0].Start, runEnd = covered[0].End;
        for (int i = 1; i < covered.Count; i++)
        {
            if (covered[i].Start <= runEnd) runEnd = Math.Max(runEnd, covered[i].End);
            else { total += runEnd - runStart; runStart = covered[i].Start; runEnd = covered[i].End; }
        }
        total += runEnd - runStart;
        return total / length >= DecorationMinTextCoverage;
    }

    private static bool IsHorizontalLine(PdfPath p, double tolerance)
    {
        if (!p.IsStraightLine && !IsRectangle(p)) return false;
        var r = p.RenderedBbox();
        return Math.Abs(p.Bbox.Height) < tolerance && Math.Abs(r.Width) >= Math.Abs(r.Height);
    }

    private static bool IsVerticalLine(PdfPath p, double tolerance)
    {
        if (!p.IsStraightLine && !IsRectangle(p)) return false;
        var r = p.RenderedBbox();
        return Math.Abs(p.Bbox.Width) < tolerance && Math.Abs(r.Height) >= Math.Abs(r.Width);
    }

    private static bool IsRectangle(PdfPath p)
    {
        var ops = p.Operations;
        if (ops.Count == 1 && ops[0].Kind == PathOpKind.Rectangle) return true;
        if ((ops.Count == 5 && ops[4].Kind == PathOpKind.ClosePath) || ops.Count == 4)
        {
            if (ops[0].Kind != PathOpKind.MoveTo || ops[1].Kind != PathOpKind.LineTo
                || ops[2].Kind != PathOpKind.LineTo || ops[3].Kind != PathOpKind.LineTo)
                return false;
            const double tol = 0.1;
            bool s1 = Math.Abs(ops[0].X1 - ops[1].X1) < tol || Math.Abs(ops[0].Y1 - ops[1].Y1) < tol;
            bool s2 = Math.Abs(ops[1].X1 - ops[2].X1) < tol || Math.Abs(ops[1].Y1 - ops[2].Y1) < tol;
            bool s3 = Math.Abs(ops[2].X1 - ops[3].X1) < tol || Math.Abs(ops[2].Y1 - ops[3].Y1) < tol;
            return s1 && s2 && s3;
        }
        return false;
    }

    internal static bool IsRealGrid(GridTable table)
    {
        if (table.ColCount < 2 || table.Rows.Count < 2) return false;
        int rowsWithTwo = table.Rows.Count(r => r.Cells.Count(c => c.Text.Trim().Length > 0) >= 2);
        double ratio = (double)rowsWithTwo / table.Rows.Count;

        // Wide tables are high-risk false positives: prose split by decorative rules
        // yields highly variable row fill counts, where real wide data tables are dense.
        if (table.ColCount >= 8)
        {
            int minDense = Math.Max((int)(table.ColCount * 0.6), 2);
            int denseRows = table.Rows.Count(r => r.Cells.Count(c => c.Text.Trim().Length > 0) >= minDense);
            double denseRatio = (double)denseRows / table.Rows.Count;
            if (table.Rows.Count >= 3 && ratio >= 0.7 && denseRatio >= 0.70) return true;
            // A consolidated table mixes dense data rows with sparse header/label rows.
            int minAbsoluteDense = Math.Max(table.ColCount / 2, 3);
            return denseRows >= minAbsoluteDense && denseRatio >= 0.40;
        }
        return ratio >= 0.5;
    }
}
