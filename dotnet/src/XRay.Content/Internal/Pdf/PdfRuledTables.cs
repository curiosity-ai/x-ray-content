// Tables drawn with rules: a page's words and paths to its tables. Port of the routing half of
// `structure/spatial_table_detector.rs` (`detect_intersection_tables`,
// `detect_with_unmodified_paths`) and of the conversion in `crates/xberg/src/pdf/native/table.rs`
// (`convert_extracted_table`) with `native/table/titled_sections.rs`.
//
// The tier that clusters the coordinates of rules which never meet is `PdfSpatialTables.Cluster`.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Layout;
using XRay.Content.Internal.Tables;
using XRay.Content.Types;

namespace XRay.Content.Internal.Pdf;

internal sealed partial class PdfRuledTables
{
    /// <summary>
    /// The filled cells a grid must have to be offered to <see cref="PdfTableContinuation"/>.
    /// One is a stray label; two is a row.
    /// </summary>
    private const int MinContinuationCells = 2;

    private readonly RuledWork _work;
    private readonly List<TableSpan> _spans;
    private readonly List<OxPoint> _textCenters;
    private readonly TableDetectionConfig _config;
    private readonly bool _recover;

    private PdfRuledTables(List<TableSpan> spans, TableDetectionConfig config, RuledWork? work, bool recover)
    {
        _recover = recover;
        _spans = spans;
        _config = config;
        _work = work ?? new RuledWork();
        _textCenters = spans.ConvertAll(s => s.Box.Center);
    }

    /// <summary>
    /// The tables the rules of a page draw, each valid on its own, and the bands too small to be
    /// one that <see cref="RuledGrid.BelowThreshold"/> marks. Empty where the page asks for more
    /// work than <see cref="RuledWork"/> allows. With <paramref name="recover"/> false, a grid that only its paint
    /// makes a table is left as its rules alone read it.
    /// </summary>
    public static List<RuledGrid> Detect(
        List<TableSpan> spans, List<PdfPath> paths, TableDetectionConfig config, RuledWork? work = null, bool recover = true)
    {
        if (spans.Count == 0 || paths.Count == 0) return new List<RuledGrid>();
        try { return new PdfRuledTables(spans, config, work, recover).Run(paths); }
        catch (RuledWorkExceededException) { return new List<RuledGrid>(); }
    }

    private List<RuledGrid> Run(List<PdfPath> paths)
    {
        var lines = paths.ConvertAll(static p => new RuledPath(p));
        if (PdfPaintedCells.Prepare(_spans, lines, _config) is { } painted)
        {
            var read = Read(painted.Paths);
            if (painted.Accepts(read)) return read;
        }
        return Read(lines);
    }

    private List<RuledGrid> Read(List<RuledPath> lines)
    {
        var (h, v) = ExtractEdges(lines);
        var columnRules = new List<Edge>(v);
        var tables = DetectIntersections(lines, h, v);
        // Whether the rules made a grid at all is decided on the real tables; the bands offered
        // to the cross-page join ride along with whichever reading wins.
        var candidates = tables.FindAll(t => t.BelowThreshold && IsValidTable(t));
        var real = tables.FindAll(t => !t.BelowThreshold);
        if (real.TrueForAll(t => t.Rows.Count < 2))
        {
            var clustered = PdfSpatialTables.DetectTablesInClusters(_spans, lines.ConvertAll(static l => l.Source), _config).ConvertAll(t => FromCluster(t, _spans));
            var body = HeaderOnlyBodyBounds(real, columnRules);
            bool Within(RuledGrid t) => t.Bbox is { } box && body is { } b ? box.Y >= b.Low && box.Bottom <= b.High : real.Count == 0;
            if (real.Count == 0 || (clustered.Count > 0 && clustered.TrueForAll(Within))) real = clustered;
        }
        real.RemoveAll(t => !IsValidTable(t));
        real.AddRange(LeftoverRules(lines, real));
        real.AddRange(candidates);
        return real;
    }

    private List<RuledGrid> DetectIntersections(List<RuledPath> lines, List<Edge> h, List<Edge> v)
    {
        List<Edge> dividersH = new(h), dividersV = new(v);
        var grid = BuildGridCells(h, v);
        var tables = new List<RuledGrid>();
        var closedBoxes = new List<OxRect>();
        var groups = TableGroups(grid);
        foreach (var group in groups)
        {
            var rows = AssignSpans(group, grid.VEdges, grid.CellsAreIntersections);
            if (grid.CellsAreIntersections) RetainDrawnHeaderBands(rows, group.Cells, lines);
            if (group.Cells.Exists(c => c.ClosedBox))
            {
                closedBoxes.Add(GroupBox(group.Cells));
                MarkClosedBoxLabelRows(rows, group.Cells);
            }
            if (_recover && grid.CellsAreIntersections && groups.Count == 1
                && PdfPaintedCells.PreserveRecordBands(rows, _spans, lines, _config) is { } records)
            {
                records.IsRecovered = true;
                return new List<RuledGrid> { records };
            }
            var found = FinalizeTables(rows, group, grid.CellsAreIntersections ? lines : null);
            if (_recover && grid.CellsAreIntersections && !found.Exists(static t => !t.BelowThreshold && IsRealGrid(t))
                && RecoverDoubleRuleGrid(group, lines) is { } recovered)
            {
                recovered.FromDoubleRule = recovered.IsRecovered = groups.Count == 1;
                found = new List<RuledGrid> { recovered };
            }
            tables.AddRange(found);
        }
        var candidates = tables.FindAll(t => t.BelowThreshold);
        tables.RemoveAll(t => t.BelowThreshold);
        if (tables.Count > 0)
        {
            SnapAndMerge(dividersH);
            SnapEdges(dividersV);
            var stacked = MergeVerticallyAdjacent(tables, dividersH, dividersV);
            foreach (var table in stacked) InferCompleteLeadingHeader(table.Table, lines);
            tables = SplitAtSectionDividers(stacked, dividersH, dividersV);
            if (closedBoxes.Count > 0) MarkClosedBoxTables(tables, closedBoxes);
        }
        tables.AddRange(candidates);
        return tables;
    }

    /// <summary>
    /// How far down the page the column rules of a table read as one row alone run: a table the
    /// clusters find inside that is the body of the same table.
    /// </summary>
    private (float Low, float High)? HeaderOnlyBodyBounds(List<RuledGrid> tables, List<Edge> v)
    {
        (float Low, float High)? all = null;
        foreach (var table in tables)
        {
            if (table.Bbox is not { } box) continue;
            var columns = v.FindAll(e => e.Coord >= box.Left - SnapTol && e.Coord <= box.Right + SnapTol);
            (float Low, float High)? span = null;
            foreach (var e in columns)
                if (e.Start < box.Bottom && e.End > box.Y)
                    span = span is { } s ? (MathF.Min(s.Low, e.Start), MathF.Max(s.High, e.End)) : (e.Start, e.End);
            while (span is { } now)
            {
                _work.Spend(columns.Count + 1);
                var grown = now;
                foreach (var e in columns)
                    if (e.Start <= now.High + SnapTol && e.End >= now.Low - SnapTol)
                        grown = (MathF.Min(grown.Low, e.Start), MathF.Max(grown.High, e.End));
                if (grown == now) break;
                span = grown;
            }
            if (span is { } found)
                all = all is { } a ? (MathF.Min(a.Low, found.Low), MathF.Max(a.High, found.High)) : found;
        }
        return all is { } b ? (b.Low - MinOpenColumnWidth, b.High + MinOpenColumnWidth) : null;
    }

    internal static RuledGrid FromCluster(GridTable table, List<TableSpan> spans)
    {
        static OxRect? Box(PathRect? b) => b is { } r ? new OxRect((float)r.X, (float)r.Y, (float)r.Width, (float)r.Height) : null;
        return new RuledGrid
        {
            ColCount = table.ColCount, HasHeader = table.HasHeader, Bbox = Box(table.Bbox),
            Rows = table.Rows.ConvertAll(row => new RuledRow(row.IsHeader)
            {
                Cells = row.Cells.ConvertAll(cell => new RuledCell(cell.Text, cell.IsHeader)
                {
                    Spans = cell.SpanIndices.ConvertAll(i => spans[i]), Bbox = Box(cell.Bbox),
                    Colspan = cell.Colspan, Rowspan = cell.Rowspan,
                }),
            }),
        };
    }

    // ── Titled sections (native/table/titled_sections.rs) ────────────────────

    private const int TitleMinWidthPercent = 90;
    private const int TitleMaxChars = 64;
    private const int TitleMaxWords = 12;

    /// <summary>
    /// Parts the tables whose rules line up so well that they were read as one: each starts with
    /// its title across the table and a row of labels under it.
    /// </summary>
    internal static List<RuledGrid> SplitTitledSections(RuledGrid table)
    {
        var starts = new List<int> { 0 };
        for (int i = 1; i < table.Rows.Count; i++)
        {
            if (!SpansTable(table.Rows[i], table.ColCount) || !IsTitle(table.Rows[i].Cells[0].Text)) continue;
            int end = i;
            while (end + 1 < table.Rows.Count && SpansTable(table.Rows[end + 1], table.ColCount)) end++;
            if (end + 1 >= table.Rows.Count || !IsLabelBand(table.Rows[end + 1], table.ColCount)) continue;
            starts.Add(i);
            i = end;
        }
        if (starts.Count == 1) return new List<RuledGrid> { table };

        var sections = new List<RuledGrid>(starts.Count);
        for (int s = 0; s < starts.Count; s++)
        {
            int end = s + 1 < starts.Count ? starts[s + 1] : table.Rows.Count;
            var rows = table.Rows.GetRange(starts[s], end - starts[s]);
            sections.Add(new RuledGrid
            {
                Rows = rows, ColCount = table.ColCount, ClosedBox = table.ClosedBox, ColumnBoundaries = table.ColumnBoundaries,
                HasHeader = rows[0].Cells.Count == 1 && rows[0].Cells[0].Colspan > 1,
                Bbox = RuledMath.Union(rows.SelectMany(r => r.Cells)),
            });
        }
        return sections;
    }

    private static bool Covers(int span, int columns) => columns > 0 && span * 100L >= columns * (long)TitleMinWidthPercent;

    private static bool SpansTable(RuledRow row, int columns) => row.Cells.Count == 1 && Covers(row.Cells[0].Colspan, columns);

    private static bool IsTitle(string text)
    {
        text = text.Trim();
        if (text.Length == 0 || text.Length > TitleMaxChars) return false;
        int words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        int letters = text.Count(char.IsLetter);
        return words is >= 2 and <= TitleMaxWords && letters > 0 && letters * 2 >= text.Count(c => !char.IsWhiteSpace(c));
    }

    private static bool IsLabelBand(RuledRow row, int columns)
    {
        if (row.Cells.Count < 2 || !Covers(row.Cells.Sum(c => c.Colspan), columns)) return false;
        var filled = row.Cells.FindAll(c => !c.IsBlank);
        return filled.Count >= 2 && filled.Count(c => HasLetter(c.Text)) * 100 >= filled.Count * 60;
    }

    // ── Conversion ───────────────────────────────────────────────────────────

    /// <summary>
    /// The table as the pipeline emits it, its merged cells and header roles kept as the source
    /// grid. Null where nothing of a table is left.
    /// </summary>
    internal static Table? ToTable(RuledGrid table, uint pageNumber)
    {
        bool roles = table.Rows.Exists(r => r.IsHeader || r.Cells.Exists(c => c.IsHeader));
        bool spans = table.AllCells.Any(c => c.Colspan > 1 || c.Rowspan > 1);
        var rows = new List<List<(RuledCell Cell, string Text, bool Header)>>(table.Rows.Count);
        for (int r = 0; r < table.Rows.Count; r++)
            rows.Add(table.Rows[r].Cells.ConvertAll(c =>
                (c, TextInReadingOrder(c), roles ? table.Rows[r].IsHeader || c.IsHeader : r == 0)));
        var (cells, grid) = GridFlatten.FlattenWithRoles(rows, c => c.Cell.Colspan, c => c.Cell.Rowspan, c => c.Text, c => c.Header);
        if (cells.Count == 0 || cells.TrueForAll(r => r.Count < 2) || cells.TrueForAll(r => r.TrueForAll(string.IsNullOrWhiteSpace)))
            return null;

        return new Table
        {
            Cells = cells,
            Markdown = Markdown(cells),
            PageNumber = pageNumber,
            // Single precision: the reference's far edges are the f32 sums of f32 edges.
            BoundingBox = table.Bbox is { } b ? new BoundingBox { X0 = b.X, Y0 = b.Y, X1 = b.X + b.Width, Y1 = b.Y + b.Height } : null,
            Columns = HasCompleteLeadingHeader(table) ? new List<string>(cells[0]) : null,
            RetainedGrid = roles || spans ? grid : null,
            IsRuled = true,
            SourceRuns = table.IsRecovered ? null : PdfTableSources.Capture(table),
            SourceReread = PdfTableSources.CaptureReread(table),
        };
    }

    private static bool HasCompleteLeadingHeader(RuledGrid table)
    {
        var first = table.Rows[0];
        return first.Cells.Count == table.ColCount
            && first.Cells.TrueForAll(c => (first.IsHeader || c.IsHeader) && c.Rowspan == 1 && c.Colspan == 1 && !c.IsBlank)
            && table.Rows.Skip(1).All(r => !r.IsHeader && r.Cells.TrueForAll(c => !c.IsHeader));
    }

    private static string Markdown(List<List<string>> cells)
    {
        var markdown = new StringBuilder();
        for (int r = 0; r < cells.Count; r++)
        {
            markdown.Append('|');
            foreach (string cell in cells[r]) markdown.Append(' ').Append(cell).Append(" |");
            markdown.Append('\n');
            if (r != 0) continue;
            markdown.Append('|');
            for (int c = 0; c < cells[0].Count; c++) markdown.Append(" --- |");
            markdown.Append('\n');
        }
        return markdown.ToString();
    }

    private const int ScriptBaseLookback = 4;

    /// <summary>
    /// A cell's words by row and then along it, a raised or lowered script taking the row of the
    /// word it belongs to. Port of <c>cell_text_in_reading_order</c>.
    /// </summary>
    internal static string TextInReadingOrder(RuledCell cell)
    {
        if (cell.Spans.Count == 0) return cell.Text.Trim().Replace('\n', ' ');
        if (cell.Spans.Count == 1)
            return string.Join(' ', cell.Spans[0].Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return string.Join(' ', InReadingOrder(cell).SelectMany(s => s.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
    }

    /// <summary>The words of a cell by row and then along it.</summary>
    internal static List<TableSpan> InReadingOrder(RuledCell cell)
    {
        var placed = cell.Spans.ConvertAll(s => (Span: s, Row: s.Box.Y));
        OxSpanCompare.SortStable(placed, static (a, b) => a.Span.Box.X.CompareTo(b.Span.Box.X));
        for (int i = 1; i < placed.Count; i++)
            for (int j = i - 1; j >= Math.Max(0, i - ScriptBaseLookback); j--)
                if (IsScriptOf(placed[j].Span, placed[i].Span)) { placed[i] = (placed[i].Span, placed[j].Row); break; }
        OxSpanCompare.SortStable(placed, static (a, b) =>
        {
            int row = b.Row.CompareTo(a.Row);
            return row != 0 ? row : a.Span.Box.X.CompareTo(b.Span.Box.X);
        });
        return placed.ConvertAll(static p => p.Span);
    }

    private static bool IsScriptOf(TableSpan previous, TableSpan next)
    {
        double size = Math.Max(previous.FontSize, next.FontSize), smaller = Math.Min(previous.FontSize, next.FontSize);
        float offset = MathF.Abs(next.Box.Y - previous.Box.Y);
        return smaller > 0 && offset > 0f && offset <= size * 0.5 && smaller <= size * 0.85
            && next.Box.X - (previous.Box.X + previous.Box.Width) <= size * 0.25;
    }
}
