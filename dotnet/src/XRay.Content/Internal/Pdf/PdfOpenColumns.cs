// Port of `restore_open_year_columns` (`xberg/src/pdf/native/table.rs`) and `native/table/open_columns.rs`.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using XRay.Content.Internal.PdfOxide;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// The columns of a ruled table that no rule closes, so that the detector ends the table before them: the labels and the
/// last year around three ruled years, and up to four value columns to the right of a table.
/// </summary>
/// <remarks>
/// The reference works on the page's runs and cuts the last year out of a run that crosses the last rule. The words here
/// are cut already, so that step has no counterpart.
/// </remarks>
internal static class PdfOpenColumns
{
    private const float LineTolerance = 0.5f;
    private const int MaxColumns = 4;
    private const int MinValueRows = 3;
    private const int MinFullRowPercent = 80;
    private const float RuleTolerance = 2.0f;

    /// <summary>Adds the open columns of a table, or leaves it as it is.</summary>
    public static void Restore(RuledGrid table, List<TableSpan> words, List<PdfPath> paths)
    {
        if (table.BelowThreshold || table.Bbox is null || table.Rows.Count == 0 || table.ColCount == 0) return;
        RestoreYears(table, words, paths);
        RestoreTrailing(table, words, paths);
    }

    // ── Years ────────────────────────────────────────────────────────────────

    /// <summary>Puts the labels before, and `CY 2026` after, a table whose columns are `CY 2023` to `CY 2025`.</summary>
    internal static void RestoreYears(RuledGrid table, List<TableSpan> words, List<PdfPath> paths)
    {
        if (table.Rows.Count < 3 || table.Rows[0].Cells is not [var first, var second, var third]
            || Year(first) is not { } year || Year(second) != year + 1 || Year(third) != year + 2
            || first.Bbox is not { } left || third.Bbox is not { } right || table.Bbox is not { } bounds)
            return;
        float innerRight = right.Right, outerRight = innerRight + right.Width;
        if (HeaderLeftEdge(paths, left, innerRight) is not { } outerLeft) return;

        var columns = new List<(RuledCell Label, RuledCell Value)>(table.Rows.Count);
        foreach (var row in table.Rows)
        {
            if (YearRow(row, words, outerLeft, left.X, innerRight, outerRight) is not { } cells) return;
            columns.Add(cells);
        }
        if (Year(columns[0].Value) != year + 3) return;

        for (int i = 0; i < columns.Count; i++)
        {
            table.Rows[i].Cells.Insert(0, columns[i].Label);
            table.Rows[i].Cells.Add(columns[i].Value);
        }
        table.ColCount += 2;
        table.Bbox = new OxRect(outerLeft, bounds.Y, outerRight - outerLeft, bounds.Height);
        if (table.ColumnBoundaries is { } edges) table.ColumnBoundaries = [outerLeft, .. edges, outerRight];
    }

    private static int? Year(RuledCell cell)
    {
        string text = PdfRuledTables.TextInReadingOrder(cell);
        return text.StartsWith("CY ", StringComparison.Ordinal)
            && ushort.TryParse(text.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out ushort year) ? year : null;
    }

    /// <summary>Where the two rules around the header start, if there is one of each and they are of one length.</summary>
    private static float? HeaderLeftEdge(List<PdfPath> paths, OxRect header, float innerRight)
    {
        OxRect? RuleAt(float y)
        {
            OxRect? found = null;
            foreach (var path in paths)
            {
                if (!path.Stroked) continue;
                var rule = new RuledPath(path);
                if (!rule.IsHorizontal(LineTolerance) || !(MathF.Abs(rule.Drawn.Center.Y - y) <= LineTolerance)
                    || !(rule.Drawn.X < header.X) || !(rule.Drawn.Right > innerRight))
                    continue;
                if (found is not null) return null;
                found = rule.Drawn;
            }
            return found;
        }
        return RuleAt(header.Y) is { } bottom && RuleAt(header.Y + header.Height) is { } top
            && MathF.Abs(bottom.X - top.X) <= LineTolerance && MathF.Abs(bottom.Right - top.Right) <= LineTolerance ? top.X : null;
    }

    private static (RuledCell Label, RuledCell Value)? YearRow(
        RuledRow row, List<TableSpan> words, float outerLeft, float innerLeft, float innerRight, float outerRight)
    {
        if (row.Cells is not [var first, var second, var third] || row.Cells.Exists(static c => c.Rowspan != 1 || c.Colspan != 1)
            || first.Bbox is not { } band || first.Spans.Count == 0)
            return null;
        float baseline = first.Spans[0].Box.Y;
        bool OnLine(TableSpan word) => MathF.Abs(word.Box.Y - baseline) <= LineTolerance;
        if (second.Spans.Count == 0 || !OnLine(second.Spans[0]) || third.Spans.Count == 0 || !OnLine(third.Spans[0])) return null;

        var values = Between(words, OnLine, innerRight, outerRight);
        if (values.Count == 0) return null;
        // One number, which may have its currency sign apart.
        if (!row.IsHeader && (values.Count > 2 || !PdfTableReconstruct.IsNumericWord(string.Concat(values.Select(static v => v.Text.Trim())))
            || (values.Count == 2 && values[0].Text.Trim() is not ("¥" or "$"))))
            return null;
        RuledCell Cell(List<TableSpan> members, string separator, float left, float right) =>
            new(string.Join(separator, members.Select(static m => m.Text.Trim())), row.IsHeader)
            {
                Spans = members, Bbox = new OxRect(left, band.Y, right - left, band.Height),
            };
        if (!row.IsHeader && values.Count == 2) values = [Joined(values[0], values[1])];
        return (Cell(Between(words, OnLine, outerLeft, innerLeft), " ", outerLeft, innerLeft), Cell(values, " ", innerRight, outerRight));
    }

    private static List<TableSpan> Between(List<TableSpan> words, Func<TableSpan, bool> onLine, float left, float right)
    {
        var found = words.FindAll(w => w.Box.X >= left && w.Box.Right <= right && onLine(w) && !string.IsNullOrWhiteSpace(w.Text));
        found.Sort(static (a, b) => a.Bbox.X.CompareTo(b.Bbox.X));
        return found;
    }

    private static TableSpan Joined(TableSpan sign, TableSpan number) => new()
    {
        Text = sign.Text.Trim() + number.Text.Trim(), FontSize = sign.FontSize, IsBold = sign.IsBold, Font = sign.Font, IsMarked = sign.IsMarked,
        Bbox = new PathRect(sign.Bbox.X, sign.Bbox.Y, number.Bbox.Right - sign.Bbox.X, sign.Bbox.Height),
    };

    // ── Values to the right ──────────────────────────────────────────────────

    /// <summary>
    /// Adds the value columns to the right of a table that stand in its rows. Every word up to the last of them must land in
    /// a row and a column: the table's new bounds take their text from the page.
    /// </summary>
    internal static void RestoreTrailing(RuledGrid table, List<TableSpan> words, List<PdfPath> paths)
    {
        var bounds = table.Bbox!.Value;
        var candidates = words.FindAll(w => w.Box is var box && box.X >= bounds.Right
            && box.Center.Y >= bounds.Y && box.Center.Y <= bounds.Y + bounds.Height && !string.IsNullOrWhiteSpace(w.Text));
        var tracks = ValueTracks(candidates);
        if (tracks.Count is 0 or > MaxColumns) return;

        float width = bounds.Width / table.ColCount, end = bounds.Right;
        foreach (var (left, right) in tracks)
        {
            if (left - end > width) return;
            end = right;
        }
        if (candidates.Exists(w => w.Box.X > end || w.Box.Right < tracks[0].Left - width)) return;
        float outer = candidates.Aggregate(end, static (right, w) => MathF.Max(right, w.Box.Right));
        if (HasVerticalRule(paths, bounds, outer)) return;

        var bands = table.Rows.ConvertAll(Band);
        var cells = table.Rows.ConvertAll(_ => tracks.ConvertAll(static _ => new List<TableSpan>()));
        foreach (var word in candidates)
        {
            int row = RowFor(bands, word);
            if (row < 0) return;
            cells[row][Nearest(tracks, word.Box.Center.X)].Add(word);
        }
        if (!FillRows(cells, tracks.Count)) return;

        for (int i = 0; i < cells.Count; i++)
            for (int k = 0; k < tracks.Count; k++)
            {
                var members = cells[i][k];
                members.Sort(static (a, b) => b.Bbox.Y.CompareTo(a.Bbox.Y) is var y and not 0 ? y : a.Bbox.X.CompareTo(b.Bbox.X));
                table.Rows[i].Cells.Add(new RuledCell(string.Join(' ', members.Select(static m => m.Text.Trim())), table.Rows[i].IsHeader)
                {
                    Spans = members,
                    Bbox = bands[i] is { } band
                        ? new OxRect(tracks[k].Left, band.Bottom, tracks[k].Right - tracks[k].Left, band.Top - band.Bottom) : null,
                });
            }
        table.ColCount += tracks.Count;
        table.Bbox = new OxRect(bounds.X, bounds.Y, outer - bounds.X, bounds.Height);
        if (table.ColumnBoundaries is { } edges) table.ColumnBoundaries = [.. edges, .. tracks.Select(static t => (double)t.Right)];
    }

    private static bool IsValue(TableSpan word) => PdfTableReconstruct.IsNumericWord(word.Text);

    /// <summary>The columns the values form: those that overlap from left to right share one.</summary>
    private static List<(float Left, float Right)> ValueTracks(List<TableSpan> candidates)
    {
        var tracks = new List<(float Left, float Right)>();
        foreach (var box in candidates.Where(IsValue).Select(static w => w.Box).OrderBy(static b => b.X))
        {
            if (tracks.Count > 0 && box.X < tracks[^1].Right) tracks[^1] = (tracks[^1].Left, MathF.Max(tracks[^1].Right, box.Right));
            else tracks.Add((box.X, box.Right));
        }
        return tracks;
    }

    /// <summary>
    /// The height of a row: that of its filled cells, else of their words, else of any cell. A cell over several rows does
    /// not show it, and neither does an empty one, which may keep the bounds of a cell cut into rows by its text.
    /// </summary>
    private static (float Bottom, float Top)? Band(RuledRow row)
    {
        static (float, float)? Union(IEnumerable<OxRect> boxes)
        {
            (float Bottom, float Top)? all = null;
            foreach (var b in boxes)
                all = all is { } a ? (MathF.Min(a.Bottom, b.Y), MathF.Max(a.Top, b.Y + b.Height)) : (b.Y, b.Y + b.Height);
            return all;
        }
        static IEnumerable<OxRect> Boxes(IEnumerable<RuledCell> cells) => cells.Where(static c => c.Bbox is not null).Select(static c => c.Bbox!.Value);
        var single = row.Cells.FindAll(static c => c.Rowspan <= 1);
        var filled = single.FindAll(static c => c.Spans.Count > 0 || !c.IsBlank);
        return Union(Boxes(filled)) ?? Union(filled.SelectMany(static c => c.Spans).Select(static s => s.Box)) ?? Union(Boxes(single));
    }

    /// <summary>The row whose band holds the word's centre. A label outside all of them, as over the first, goes to the nearest.</summary>
    private static int RowFor(List<(float Bottom, float Top)?> bands, TableSpan word)
    {
        float y = word.Box.Center.Y;
        int inside = -1, nearest = -1;
        float insideDistance = 0f, nearestDistance = 0f;
        for (int i = 0; i < bands.Count; i++)
        {
            if (bands[i] is not { } band) continue;
            float centre = MathF.Abs((band.Bottom + band.Top) / 2f - y), gap = MathF.Max(band.Bottom - y, y - band.Top);
            if (y >= band.Bottom && y <= band.Top && (inside < 0 || centre < insideDistance)) (inside, insideDistance) = (i, centre);
            if (nearest < 0 || gap < nearestDistance) (nearest, nearestDistance) = (i, gap);
        }
        return inside >= 0 || IsValue(word) ? inside : nearest;
    }

    private static int Nearest(List<(float Left, float Right)> tracks, float centre)
    {
        int best = 0;
        for (int i = 1; i < tracks.Count; i++)
            if (MathF.Abs((tracks[i].Left + tracks[i].Right) / 2f - centre) < MathF.Abs((tracks[best].Left + tracks[best].Right) / 2f - centre))
                best = i;
        return best;
    }

    /// <summary>Whether no cell holds two values, half the rows hold one, and most of those fill every column.</summary>
    private static bool FillRows(List<List<List<TableSpan>>> rows, int columns)
    {
        int filled = 0, full = 0;
        foreach (var row in rows)
        {
            if (row.Exists(static cell => cell.Count(IsValue) > 1)) return false;
            int values = row.Count(static cell => cell.Exists(IsValue));
            if (values == 0) continue;
            filled++;
            if (values == columns) full++;
        }
        return filled >= MinValueRows && filled * 2 >= rows.Count && full * 100 >= filled * MinFullRowPercent;
    }

    private static bool HasVerticalRule(List<PdfPath> paths, OxRect bounds, float right) => paths.Exists(path =>
    {
        var box = path.RenderedBbox();
        return box.X > bounds.Right + RuleTolerance && box.X <= right && box.Y < bounds.Y + bounds.Height && box.Y + box.Height > bounds.Y
            && new RuledPath(path).IsVertical(RuleTolerance);
    });
}
