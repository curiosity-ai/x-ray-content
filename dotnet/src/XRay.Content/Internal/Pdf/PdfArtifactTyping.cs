using System;
using System.Collections.Generic;
using System.Linq;
using XRay.Content.Internal.PdfOxide;

namespace XRay.Content.Internal.Pdf;

/// <summary>How a page is shown: its <c>/Rotate</c> and the box of it that is visible.</summary>
internal readonly record struct PdfPageView(int Rotation, float Left, float Bottom, float Right, float Top)
{
    public static PdfPageView Upright(float width, float height) => new(0, 0f, 0f, width, height);

    public static PdfPageView Of(PdfDocument pdf, int pageIndex)
    {
        var box = PdfAnnotations.PageBoxOf(pdf, pageIndex);
        return new PdfPageView(
            PdfOxide.Text.OxCharXOffsets.GetPageRotation(pdf, pageIndex),
            (float)box.X0, (float)box.Y0, (float)box.X1, (float)box.Y1);
    }
}

/// <summary>
/// Decides what a run tagged <c>/Artifact /Pagination</c> without a subtype is, by where it
/// stands. Ports <c>resolve_untyped_pagination</c> and the helpers below it from
/// <c>crates/xberg/src/pdf/native/hierarchy.rs</c>.
/// </summary>
/// <remarks>
/// Producers put that bare tag on running heads and page numbers, and also on body text and whole
/// tables. In the top or bottom tenth of the page it is a running line; anywhere else it is the
/// page's own text and stays. A table that starts or ends in a margin band keeps its lines there.
/// </remarks>
internal static class PdfArtifactTyping
{
    private const int MIN_TABLE_ROW_SPANS = 3;
    private const int MIN_TABLE_ROWS = 3;
    private const float TABLE_ROW_GAP_HEIGHTS = 3.0f;
    private const float TABLE_COLUMN_SLACK_PTS = 1.0f;
    private const float MIN_COLUMN_GUTTER_PTS = 8.0f;
    private const float PROSE_LINE_Y_TOLERANCE_PTS = 4.0f;
    private const float RUNNING_MARGIN_BAND_FRACTION = 0.10f;

    private readonly record struct Extent(float Low, float High)
    {
        public static readonly Extent Empty = new(float.PositiveInfinity, float.NegativeInfinity);
        public Extent Union(Extent other) => new(Math.Min(Low, other.Low), Math.Max(High, other.High));
        public bool IsFinite => float.IsFinite(Low) && float.IsFinite(High);
    }

    /// <summary>A run's columns and rows as displayed, the higher row being nearer the display's top.</summary>
    private readonly record struct Cell(int Index, Extent Cols, Extent Rows)
    {
        public bool IsFinite => Cols.IsFinite && Rows.IsFinite;
    }

    private sealed class TableExtent
    {
        public Extent Cols, Rows, GrownRows;

        public bool Reaches(Extent cols, Extent rows, float slack)
        {
            float reach = (rows.High - rows.Low) * TABLE_ROW_GAP_HEIGHTS;
            bool Within(Extent e) => rows.Low <= e.High + reach && rows.High >= e.Low - reach;
            bool insideColumns = cols.Low >= Cols.Low - slack && cols.High <= Cols.High + slack;
            bool acrossTable = cols.Low <= Cols.Low + slack && cols.High >= Cols.High - slack;
            bool centred = Math.Abs(cols.Low + cols.High - (Cols.Low + Cols.High)) / 2f <= slack;
            return insideColumns && (Within(Rows) || ((acrossTable || centred) && Within(GrownRows)));
        }
    }

    public static void ResolveUntypedPagination(List<OxTextSpan> spans, PdfPageView view)
    {
        if (!spans.Exists(s => s.ArtifactType == OxArtifactType.UntypedPagination)) return;

        int rotation = ((view.Rotation % 360) + 360) % 360;
        var (frameTop, frameBottom) = rotation switch
        {
            90 => (-view.Left, -view.Right),
            180 => (-view.Bottom, -view.Top),
            270 => (view.Right, view.Left),
            _ => (view.Top, view.Bottom),
        };
        float height = frameTop - frameBottom;
        if (!(float.IsFinite(height) && height > 0f)) return;
        float topEdge = frameTop - height * RUNNING_MARGIN_BAND_FRACTION;
        float bottomEdge = frameBottom + height * RUNNING_MARGIN_BAND_FRACTION;

        var cells = new Cell[spans.Count];
        for (int i = 0; i < cells.Length; i++) cells[i] = DisplayCell(i, spans[i], rotation);
        var printed = cells.Where(c => spans[c.Index].Text.AsSpan().Trim().Length > 0).ToList();

        var tables = TableExtents(printed);
        float slack = Math.Max(TABLE_COLUMN_SLACK_PTS, MedianHeight(printed));
        var pending = new List<Cell>();
        var taggedBody = new List<Cell>();
        foreach (var cell in cells)
        {
            var span = spans[cell.Index];
            if (span.ArtifactType != OxArtifactType.UntypedPagination || !cell.Rows.IsFinite) continue;
            if (cell.Rows.Low >= topEdge || cell.Rows.High <= bottomEdge)
            {
                span.ArtifactType = OxArtifactType.Pagination;
                pending.Add(cell);
            }
            else
            {
                span.ArtifactType = null;
                if (span.Text.AsSpan().Trim().Length > 0 && cell.IsFinite) taggedBody.Add(cell);
            }
        }
        GrowOverTaggedHeaderRows(tables, taggedBody, slack);
        ReleaseTableLines(spans, pending, tables, slack);
    }

    private static Cell DisplayCell(int index, OxTextSpan span, int rotation)
    {
        var (left, bottom, right, top) = PageBox(span);
        var cols = rotation is 90 or 270 ? new Extent(bottom, top) : new Extent(left, right);
        var rows = rotation switch
        {
            90 => new Extent(-right, -left),
            180 => new Extent(-top, -bottom),
            270 => new Extent(left, right),
            _ => new Extent(bottom, top),
        };
        return new Cell(index, cols, rows);
    }

    /// <summary>The run's box on the page; a turned run's own box lies along its baseline.</summary>
    private static (float Left, float Bottom, float Right, float Top) PageBox(OxTextSpan span)
    {
        var b = span.Bbox;
        if (span.RotationDegrees == 0f) return (b.X, b.Y, b.X + b.Width, b.Y + b.Height);
        float radians = span.RotationDegrees * MathF.PI / 180f;
        float ux = MathF.Cos(radians) * b.Width, uy = MathF.Sin(radians) * b.Width;
        float vx = -MathF.Sin(radians) * b.Height, vy = MathF.Cos(radians) * b.Height;
        return (
            b.X + Math.Min(0f, ux) + Math.Min(0f, vx), b.Y + Math.Min(0f, uy) + Math.Min(0f, vy),
            b.X + Math.Max(0f, ux) + Math.Max(0f, vx), b.Y + Math.Max(0f, uy) + Math.Max(0f, vy));
    }

    private static float MedianHeight(List<Cell> cells)
    {
        var heights = cells.Select(c => c.Rows.High - c.Rows.Low).Where(h => float.IsFinite(h) && h > 0f).ToList();
        heights.Sort();
        return heights.Count == 0 ? 0f : heights[heights.Count / 2];
    }

    /// <summary>
    /// The extents that read as a table: three or more lines in a row, each of three or more runs
    /// with gutters between them.
    /// </summary>
    private static List<TableExtent> TableExtents(List<Cell> printed)
    {
        var tables = new List<TableExtent>();
        var run = new List<(Extent Cols, Extent Rows)>();
        void Close()
        {
            if (run.Count >= MIN_TABLE_ROWS)
            {
                var rows = run.Aggregate(Extent.Empty, (e, r) => e.Union(r.Rows));
                tables.Add(new TableExtent
                {
                    Cols = run.Aggregate(Extent.Empty, (e, r) => e.Union(r.Cols)),
                    Rows = rows,
                    GrownRows = rows,
                });
            }
            run.Clear();
        }

        foreach (var line in Lines(printed.Where(c => c.IsFinite)))
        {
            line.Sort((a, b) => a.Cols.Low.CompareTo(b.Cols.Low));
            int gaps = 0;
            for (int i = 1; i < line.Count; i++)
                if (line[i].Cols.Low - line[i - 1].Cols.High >= MIN_COLUMN_GUTTER_PTS) gaps++;
            if (line.Count < MIN_TABLE_ROW_SPANS || gaps < MIN_TABLE_ROW_SPANS - 1) { Close(); continue; }

            var cols = line.Aggregate(Extent.Empty, (e, c) => e.Union(c.Cols));
            var rows = line.Aggregate(Extent.Empty, (e, c) => e.Union(c.Rows));
            if (run.Count > 0)
            {
                var above = run[^1].Rows;
                float lineHeight = Math.Max(rows.High - rows.Low, above.High - above.Low);
                if (!(above.Low - rows.High <= lineHeight * TABLE_ROW_GAP_HEIGHTS)) Close();
            }
            run.Add((cols, rows));
        }
        Close();
        return tables;
    }

    /// <summary>Runs grouped into displayed lines, top line first.</summary>
    private static List<List<Cell>> Lines(IEnumerable<Cell> cells)
    {
        var lines = new List<List<Cell>>();
        float anchor = float.NaN;
        foreach (var cell in cells.OrderByDescending(c => c.Rows.Low))
        {
            if (lines.Count == 0 || Math.Abs(anchor - cell.Rows.Low) > PROSE_LINE_Y_TOLERANCE_PTS)
            {
                anchor = cell.Rows.Low;
                lines.Add(new List<Cell>());
            }
            lines[^1].Add(cell);
        }
        return lines;
    }

    private static void GrowOverTaggedHeaderRows(List<TableExtent> tables, List<Cell> body, float slack)
    {
        body.Sort((a, b) => a.Rows.Low.CompareTo(b.Rows.Low));
        foreach (var table in tables)
            foreach (var cell in body)
            {
                if (cell.Rows.Low < table.Rows.Low) continue;
                float reach = (cell.Rows.High - cell.Rows.Low) * TABLE_ROW_GAP_HEIGHTS;
                if (cell.Cols.Low >= table.Cols.Low - slack && cell.Cols.High <= table.Cols.High + slack
                    && cell.Rows.Low <= table.GrownRows.High + reach)
                    table.GrownRows = table.GrownRows with { High = Math.Max(table.GrownRows.High, cell.Rows.High) };
            }
    }

    /// <summary>A margin-band line a table reaches is a row of it and keeps its text.</summary>
    private static void ReleaseTableLines(List<OxTextSpan> spans, List<Cell> pending, List<TableExtent> tables, float slack)
    {
        if (tables.Count == 0) return;
        var lines = Lines(pending);
        for (int i = lines.Count - 1; i >= 0; i--)
        {
            var cols = lines[i].Aggregate(Extent.Empty, (e, c) => e.Union(c.Cols));
            var rows = lines[i].Aggregate(Extent.Empty, (e, c) => e.Union(c.Rows));
            if (tables.Find(t => t.Reaches(cols, rows, slack)) is not { } table) continue;
            table.GrownRows = table.GrownRows.Union(rows);
            foreach (var cell in lines[i]) spans[cell.Index].ArtifactType = null;
        }
    }
}
