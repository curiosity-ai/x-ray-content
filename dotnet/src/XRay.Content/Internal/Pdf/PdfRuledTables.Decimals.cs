// Version numbers as column labels. Port of the decimal roles of `structure/spatial_table_detector.rs`
// (`continues_decimal_records`, `centered_decimal_pair`, `group_covers_decimal_leaves`) and of
// `source_headers.rs` (`centered_decimal_leaf_band`, `has_painted_header_background`).
using System;
using System.Collections.Generic;
using System.Linq;
using XRay.Content.Internal.PdfOxide;

namespace XRay.Content.Internal.Pdf;

internal sealed partial class PdfRuledTables
{
    /// <summary>How much heavier the rule under a header is than the one under the first record.</summary>
    private const float HeaderRuleContrast = 0.5f;

    private static bool IsDecimal(string text) => text.Contains('.') && IsDataValue(text);

    private static string RecordToken(RuledCell cell) =>
        cell.Spans.Count == 1 && cell.Spans[0].Text.Trim() is var word && IsDataValue(word) ? word : cell.Text.Trim();

    /// <summary>
    /// Whether two rows are records of one kind: mostly decimals, with a value under each value and a word under
    /// each word, all in one plain style but for a bold label at the start of a group.
    /// </summary>
    internal static bool ContinuesDecimalRecords(RuledRow row, RuledRow next)
    {
        if (row.Cells.Count != next.Cells.Count
            || row.Cells.Count(static c => IsDecimal(RecordToken(c))) <= row.Cells.Count / 2)
            return false;
        for (int i = 0; i < row.Cells.Count; i++)
        {
            RuledCell cell = row.Cells[i], under = next.Cells[i];
            string text = RecordToken(cell), below = RecordToken(under);
            if (text.Length == 0 || below.Length == 0 || IsDataValue(text) != IsDataValue(below) || IsDecimal(text) != IsDecimal(below)
                || cell.Colspan != 1 || cell.Rowspan != 1 || under.Colspan != 1 || under.Rowspan != 1
                || under.Spans.Count == 0 || cell.Spans.Count == 0)
                return false;
            var style = cell.Spans[0];
            bool Plain(TableSpan s) => !s.IsBold && s.Font == style.Font && s.FontSize == style.FontSize;
            bool boldLabel = !IsDataValue(text) && cell.Spans.TrueForAll(static s => s.IsBold) && under.Spans.TrueForAll(static s => !s.IsBold);
            if (!boldLabel && !(cell.Spans.TrueForAll(Plain) && under.Spans.TrueForAll(Plain))) return false;
        }
        return true;
    }

    /// <summary>A heading with a word in it over two or more columns whose labels are all decimals.</summary>
    private static bool CoversDecimalLeaves(RuledRow groups, RuledRow leaves, Func<RuledCell, List<RuledCell>, bool> owns)
    {
        int start = 0;
        foreach (var group in groups.Cells)
        {
            int span = group.Colspan;
            if (span > 1 && group.Rowspan == 1 && HasLetter(group.Text) && start + span <= leaves.Cells.Count
                && leaves.Cells.GetRange(start, span) is var covered
                && covered.TrueForAll(static c => IsDecimal(RecordToken(c))) && owns(group, covered))
                return true;
            start += span;
        }
        return false;
    }

    /// <summary>A decimal set in the middle of its column, over one set against the right edge with its point elsewhere.</summary>
    private static bool IsCenteredOver(RuledCell label, RuledCell value, float left, float right)
    {
        if (!IsDecimal(RecordToken(label))) return true;
        if (!IsDataValue(label.Text.Trim()) || !IsDataValue(value.Text.Trim())
            || label.Spans is not [{ PointX: { } labelPoint } above] || value.Spans is not [{ PointX: { } valuePoint } below])
            return false;
        OxRect a = above.Box, b = below.Box;
        float margin = (right - left) * 0.12f, center = (left + right) / 2f;
        return MathF.Abs(a.Center.X - center) <= margin && a.Left - left > margin && right - a.Right > margin
            && MathF.Abs(b.Right - right) <= margin && b.Center.X > center + margin
            && b.Left - a.Left > margin && b.Right - a.Right > margin && MathF.Abs(labelPoint - valuePoint) > margin;
    }

    /// <summary>
    /// `centered_decimal_leaf_band`: regular decimals under a ruled group heading, each centred over a value set
    /// right, are the labels of their columns.
    /// </summary>
    private bool HasCenteredDecimalLeaves(RuledRow groups, RuledRow leaves, RuledRow body, List<RuledPath> paths, int columns)
    {
        if (!IsCompleteBand(leaves, columns, false) || !ContinuesDecimalRecords(leaves, body)
            || !CoversDecimalLeaves(groups, leaves, (group, covered) =>
                group.Bbox is { } box && covered[0].Bbox is { } first && covered[^1].Bbox is { } last
                && !group.IsHeader && IsContainedLabel(group, false, 0f)
                && SameRule(box.Left, first.Left) && SameRule(box.Right, last.Right) && SameRule(box.Y, first.Bottom)
                && VisibleRule(paths, box.Left, box.Right, box.Y)))
            return false;
        for (int i = 0; i < columns; i++)
            if (leaves.Cells[i].Bbox is not { } label || body.Cells[i].Bbox is not { } value || !SameTrack(label, value)
                || !SameRule(label.Y, value.Bottom) || !IsCenteredOver(leaves.Cells[i], body.Cells[i], label.Left, label.Right))
                return false;
        return RuledMath.Union(groups.Cells.Concat(leaves.Cells)) is { } bounds && HasPaintedBackground(bounds, paths, _work);
    }

    /// <summary>One fill painted over exactly these rows, and still seen after what is painted over it.</summary>
    private static bool HasPaintedBackground(OxRect bounds, List<RuledPath> paths, RuledWork work)
    {
        if (!float.IsFinite(bounds.Area) || !(bounds.Area > 0f)) return false;
        work.Spend(paths.Count);
        var nearby = paths.Where(p => NearHeader(p, bounds)).Take(MaxHeaderPaths + 1).ToList();
        if (nearby.Count > MaxHeaderPaths) return false;
        float required = bounds.Area * MinShadedCellAreaRatio;
        for (int i = 0; i < nearby.Count; i++)
        {
            var fill = nearby[i].Drawn;
            if (IsShading(nearby[i]) && SameTrack(fill, bounds) && SameRule(fill.Y, bounds.Y) && SameRule(fill.Bottom, bounds.Bottom)
                && fill.Intersection(bounds) is { } shared && shared.Area >= required && StaysVisible(shared, nearby, i, required, work))
                return true;
        }
        return false;
    }

    // ── Rules that never meet ────────────────────────────────────────────────

    /// <summary>
    /// Whether the second row of a table read from separate rules, which looks like the record below it, is a row of
    /// labels: its decimals are centred, a heavier rule or a group heading sets it apart, and one fill lies under both
    /// header rows.
    /// </summary>
    internal static bool IsDecimalLeafRow(
        List<RuledRow> rows, List<(float Left, float Right)> columns, (float Top, float LeafBottom, float BodyBottom) edges,
        List<PdfPath> clusterRules, float tableWidth, float rowTolerance, Func<List<PdfPath>> allPaths)
    {
        float? Weight(float y)
        {
            float? heaviest = null;
            foreach (var rule in clusterRules)
            {
                var path = new RuledPath(rule);
                if (path.IsHorizontal(LineAxisTol) && path.Drawn.Width > tableWidth * 0.8f
                    && MathF.Abs(path.Drawn.Center.Y - y) < rowTolerance && DarkSolidStroke(path)
                    && float.IsFinite(path.StrokeWidth) && path.StrokeWidth > 0f)
                    heaviest = MathF.Max(heaviest ?? 0f, path.StrokeWidth);
            }
            return heaviest;
        }

        RuledRow leaves = rows[1], body = rows[2];
        if (leaves.Cells.Count != columns.Count || body.Cells.Count != columns.Count) return false;
        for (int i = 0; i < columns.Count; i++)
            if (!IsCenteredOver(leaves.Cells[i], body.Cells[i], columns[i].Left, columns[i].Right)) return false;
        if (Weight(edges.LeafBottom) is not { } header || Weight(edges.BodyBottom) is not { } record) return false;
        if (!(header - record >= HeaderRuleContrast) && !(header == record && CoversDecimalLeaves(rows[0], leaves, static (_, _) => true)))
            return false;
        float left = columns[0].Left;
        return HasPaintedBackground(new OxRect(left, edges.LeafBottom, columns[^1].Right - left, edges.Top - edges.LeafBottom),
            allPaths().ConvertAll(static p => new RuledPath(p)), new RuledWork());
    }
}
