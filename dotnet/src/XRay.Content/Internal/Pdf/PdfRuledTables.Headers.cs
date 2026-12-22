// Header rows a drawn table declares by how it is painted. Port of
// `structure/spatial_table_detector/source_headers.rs` and `source_headers/single_title.rs`.
//
// One rule of the reference is not here: a leaf band of decimals centred over right-aligned
// decimals (`centered_decimal_leaf_band`), which needs the x of each character of a word.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Layout;

namespace XRay.Content.Internal.Pdf;

internal sealed partial class PdfRuledTables
{
    private const float MinShadedCellAreaRatio = 0.9f;
    private const float HeaderRuleTol = 1.0f;
    private const float MaxHeaderRuleChannel = 0.9f;
    private const float RuleGapTol = 0.1f;
    private const int MaxHeaderPaths = 128;
    private const int MaxVisibleFragments = 512;
    /// <summary>How far a word's box may stand above its cell: the font's ascent, not its ink.</summary>
    private const float MaxUpperOverhang = 0.5f;

    private readonly record struct RuleStyle(OxColor? Color, float Width);

    // ── Paint ────────────────────────────────────────────────────────────────

    private static bool IsUnit(float channel) => channel is >= 0f and <= 1f;

    private static bool IsShading(RuledPath path) => path.IsRectangle && path.HasFill && path.Fill is { } c
        && IsUnit(c.R) && IsUnit(c.G) && IsUnit(c.B) && (c.R < 1f || c.G < 1f || c.B < 1f);

    private static List<OxRect> ShadingRectangles(IEnumerable<RuledPath> paths) =>
        paths.Where(IsShading).Select(p => p.Drawn).ToList();

    private static bool Shades(OxRect fill, OxRect cell) =>
        fill.Intersection(cell) is { } shared && shared.Area >= cell.Area * MinShadedCellAreaRatio;

    private bool IsShaded(RuledCell cell, List<OxRect> shading)
    {
        _work.Spend(shading.Count);
        return cell.Bbox is { } box && float.IsFinite(box.Area) && box.Area > 0f && shading.Exists(f => Shades(f, box));
    }

    private static bool SameRule(float a, float b) => MathF.Abs(a - b) <= HeaderRuleTol;

    private static bool IsDark(OxColor? color) => color is { } c
        && c.R is >= 0f and <= MaxHeaderRuleChannel && c.G is >= 0f and <= MaxHeaderRuleChannel && c.B is >= 0f and <= MaxHeaderRuleChannel;

    private static bool DarkFill(RuledPath path) => path.HasFill && IsDark(path.Fill);
    private static bool DarkSolidStroke(RuledPath path) =>
        path.HasStroke && !path.Source.Dashed && path.StrokeWidth >= 0f && IsDark(path.Stroke);
    private static bool FillOnlyBar(RuledPath path) => path.IsRectangle && !path.HasStroke && path.HasFill;
    private static bool IsRuleBar(RuledPath path) => FillOnlyBar(path) && MathF.Abs(path.Bbox.Height) <= 2.0f * HeaderRuleTol;
    private static bool OnRuleAxis(RuledPath path, float y) =>
        (path.IsHorizontal(HeaderRuleTol) || IsRuleBar(path)) && SameRule(path.Bbox.Center.Y, y);

    private static bool NearHeader(RuledPath path, OxRect box) =>
        path.Drawn.Right >= box.Left - HeaderRuleTol && path.Drawn.Left <= box.Right + HeaderRuleTol
        && path.Drawn.Bottom >= box.Top - HeaderRuleTol && path.Drawn.Top <= box.Bottom + HeaderRuleTol;

    /// <summary>
    /// The styles of the rules visible along a line, once what was painted over them is taken
    /// away; null where they do not reach from one side to the other.
    /// </summary>
    private List<RuleStyle>? VisibleRuleStyles(List<RuledPath> paths, float left, float right, float y, bool bars)
    {
        _work.Spend(paths.Count);
        var visible = new List<(float Low, float High, RuleStyle Style)>();
        foreach (var path in paths)
        {
            float low = path.Drawn.Left, high = path.Drawn.Right;
            bool onAxis = OnRuleAxis(path, y), stroked = onAxis && path.HasStroke, filled = onAxis && bars && FillOnlyBar(path);
            var style = new RuleStyle(path.HasStroke ? path.Stroke : null, path.StrokeWidth);
            if (stroked && DarkSolidStroke(path)) visible.Add((low, high, style));
            else if (filled && DarkFill(path)) visible.Add((path.Bbox.Left, path.Bbox.Right, style));
            else if (stroked || filled || (path.HasFill && path.IsRectangle
                && path.Bbox.Top <= y - HeaderRuleTol / 2f && path.Bbox.Bottom >= y + HeaderRuleTol / 2f))
            {
                if (bars && path.IsVertical(HeaderRuleTol) && FillOnlyBar(path) && DarkFill(path)) continue;
                _work.Spend(visible.Count);
                var uncovered = new List<(float, float, RuleStyle)>(visible.Count);
                foreach (var (start, end, kept) in visible)
                {
                    if (start < MathF.Min(end, low)) uncovered.Add((start, MathF.Min(end, low), kept));
                    if (MathF.Max(start, high) < end) uncovered.Add((MathF.Max(start, high), end, kept));
                }
                visible = uncovered;
            }
        }
        OxSpanCompare.SortStable(visible, (a, b) => a.Low.CompareTo(b.Low));
        var styles = new List<RuleStyle>();
        float? covered = null;
        foreach (var (low, high, style) in visible)
        {
            if (low > (covered is { } reached ? reached + RuleGapTol : left + HeaderRuleTol)) return null;
            if (!styles.Contains(style)) styles.Add(style);
            covered = MathF.Max(covered ?? left, high);
            if (covered >= right - HeaderRuleTol) return styles;
        }
        return null;
    }

    private bool VisibleRule(List<RuledPath> paths, float left, float right, float y) =>
        VisibleRuleStyles(paths, left, right, y, false) is not null;

    private bool BandRule(List<RuledPath> paths, float left, float right, float y) =>
        VisibleRuleStyles(paths, left, right, y, true) is not null;

    private bool BandRules(List<RuledPath> paths, OxRect band) =>
        BandRule(paths, band.Left, band.Right, band.Top) && BandRule(paths, band.Left, band.Right, band.Bottom);

    private bool HasVisibleShading(RuledCell cell, List<RuledPath> paths)
    {
        if (cell.Bbox is not { } box || !float.IsFinite(box.Area) || !(box.Area > 0f)) return false;
        float required = box.Area * MinShadedCellAreaRatio;
        for (int i = 0; i < paths.Count; i++)
        {
            if (!IsShading(paths[i]) || paths[i].Drawn.Intersection(box) is not { } shaded || !(shaded.Area >= required)) continue;
            if (StaysVisible(shaded, paths, i, required, _work)) return true;
        }
        return false;
    }

    /// <summary>Whether enough of a shaded area is left once the paths painted after it are taken away.</summary>
    private static bool StaysVisible(OxRect shaded, List<RuledPath> paths, int index, float required, RuledWork work)
    {
        var visible = new List<OxRect> { shaded };
        for (int i = index + 1; i < paths.Count; i++)
        {
            if (paths[i].HasFill && SameColor(paths[i].Fill, paths[index].Fill)) continue;
            work.Spend(visible.Count);
            var cover = paths[i].Drawn;
            var left = new List<OxRect>();
            foreach (var r in visible)
            {
                if (r.Intersection(cover) is not { } o || !(o.Area > 0f)) { left.Add(r); continue; }
                Span<OxRect> strips =
                [
                    new(r.X, r.Y, r.Width, o.Top - r.Top), new(r.X, o.Bottom, r.Width, r.Bottom - o.Bottom),
                    new(r.X, o.Y, o.Left - r.Left, o.Height), new(o.Right, o.Y, r.Right - o.Right, o.Height),
                ];
                foreach (var strip in strips) if (strip.Area > 0f) left.Add(strip);
            }
            visible = left;
            if (visible.Count > MaxVisibleFragments || visible.Sum(r => r.Area) < required) return false;
        }
        return true;
    }

    // ── A leading header set apart by paint ──────────────────────────────────

    /// <summary>A complete table whose first row alone is bold on a visible shade, over a plain body.</summary>
    private void InferCompleteLeadingHeader(RuledGrid table, List<RuledPath> paths)
    {
        if (table.HasHeader || table.ColCount < 2 || table.Rows.Count < 3 || table.Bbox is not { } bounds) return;
        if (table.Rows.Exists(r => r.IsHeader || r.Cells.Count != table.ColCount || r.Cells.Exists(c =>
                c.IsHeader || c.Rowspan != 1 || c.Colspan != 1 || c.IsBlank || c.Spans.Count == 0)))
            return;
        if (!table.Rows[0].Cells.TrueForAll(c => HasLetter(c.Text) && c.Spans.TrueForAll(s => s.IsBold))) return;
        if (table.Rows.Skip(1).SelectMany(r => r.Cells).Any(c => c.Spans.Exists(s => s.IsBold))) return;

        _work.Spend(paths.Count);
        var nearby = paths.Where(p => p.HasFill && p.IsRectangle && NearHeader(p, bounds)).Take(MaxHeaderPaths + 1).ToList();
        if (nearby.Count > MaxHeaderPaths || !table.Rows[0].Cells.TrueForAll(c => HasVisibleShading(c, nearby))) return;
        var shading = ShadingRectangles(nearby);
        if (table.Rows.Skip(1).SelectMany(r => r.Cells).Any(c => IsShaded(c, shading))) return;
        table.HasHeader = true;
        table.Rows[0].MarkHeader();
    }

    /// <summary>
    /// A first band whose labels wrap over several lines, over rows of one line each: the band
    /// is one header row, not one row per line.
    /// </summary>
    private void RetainWrappedLeadingHeader(List<RuledRow> rows, List<RuledPath> paths)
    {
        int lead = rows.FindIndex(r => !IsFormNumberingBand(r) && r.Cells.Exists(c => !c.IsBlank));
        if (lead < 0 || lead + 1 >= rows.Count) return;
        var header = rows[lead];
        if (header.IsHeader || header.Cells.Exists(c => c.Colspan != 1 || c.Rowspan != 1) || LineCount(header, 2) < 2) return;
        for (int i = lead + 1; i < rows.Count; i++) if (LineCount(rows[i], 2) > 1) return;

        var populated = header.Cells.FindAll(c => !c.IsBlank);
        if (populated.Count < 2
            || populated.Exists(c => !HasLetter(c.Text) || c.Text.Split('\n').Any(l => IsDataValue(l.Trim())))
            || rows[lead + 1].Cells.Count(c => IsDataValue(c.Text.Trim())) < 2)
            return;
        if (RuledMath.Union(populated) is not { } box || !IsOneDrawnBand(box, paths)) return;
        header.MarkHeader();
        foreach (var cell in header.Cells)
            cell.Text = string.Join(' ', cell.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>How many lines a band's words lie on, counted no further than <paramref name="enough"/>.</summary>
    private int LineCount(RuledRow row, int enough)
    {
        var lines = new List<float>();
        foreach (var span in row.Cells.SelectMany(c => c.Spans))
        {
            float y = span.Box.Center.Y;
            if (!float.IsFinite(y) || lines.Exists(l => MathF.Abs(l - y) <= (float)_config.RowTolerance)) continue;
            lines.Add(y);
            if (lines.Count >= enough) break;
        }
        return lines.Count;
    }

    private bool IsOneDrawnBand(OxRect box, List<RuledPath> paths)
    {
        if (!(box.Width > 0f) || !(box.Height > 0f) || !BandRules(paths, box)) return false;
        var seen = new List<float>();
        foreach (var path in paths)
        {
            if (!(path.IsHorizontal(HeaderRuleTol) && path.HasStroke) && !(IsRuleBar(path) && DarkFill(path))) continue;
            float y = path.Bbox.Center.Y;
            if (!(y > box.Top + HeaderRuleTol) || !(y < box.Bottom - HeaderRuleTol)) continue;
            _work.Spend(seen.Count);
            if (seen.Exists(s => SameRule(s, y))) continue;
            seen.Add(y);
            if (BandRule(paths, box.Left, box.Right, y)) return false;
        }
        return true;
    }

    // ── Group titles over leaf labels ────────────────────────────────────────

    private void RetainGroupedLeafHeader(List<RuledRow> rows, List<RuledPath> paths, int columns)
    {
        if (rows.Count < 3) return;
        RuledRow groups = rows[0], leaves = rows[1], body = rows[2];
        if (leaves.IsHeader || body.IsHeader
            || RuledMath.Union(rows.Take(3).SelectMany(r => r.Cells)) is not { } bounds) return;
        _work.Spend(paths.Count);
        var nearby = paths.Where(p => NearHeader(p, bounds)).Take(MaxHeaderPaths + 1).ToList();
        if (nearby.Count > MaxHeaderPaths) return;
        if (!HasStackedLeafHeader(groups, leaves, rows, nearby, columns)
            && !HasSingleTitleHeader(groups, leaves, body, nearby, columns)
            && !HasGroupedHeader(groups, leaves, body, nearby, columns))
            return;
        groups.MarkHeader();
        leaves.MarkHeader();
    }

    private bool HasGroupedHeader(RuledRow groups, RuledRow leaves, RuledRow body, List<RuledPath> paths, int columns)
    {
        if (groups.IsHeader || !IsCompleteBand(body, columns, false)) return false;
        if (leaves.Cells[0].Bbox is not { } first || leaves.Cells[^1].Bbox is not { } last || body.Cells[0].Bbox is not { } value)
            return false;
        // The same rule under every row says nothing about which of them is the header.
        var under = VisibleRuleStyles(paths, first.Left, last.Right, first.Y, false);
        var below = VisibleRuleStyles(paths, first.Left, last.Right, value.Y, false);
        if (under is not null && below is not null && under.Count == below.Count && under.TrueForAll(below.Contains))
            return HasCenteredDecimalLeaves(groups, leaves, body, paths, columns);
        if (!IsCompleteBand(leaves, columns, true)) return false;
        if (GroupedLeaves(groups, leaves) is not { } grouped) return false;
        return under is not null && grouped.TrueForAll(g =>
                g.Group.Bbox is { } box && VisibleRule(paths, box.Left, box.Right, box.Y))
            || HasRepeatedSchema(grouped, groups, leaves, body, paths);
    }

    private static bool IsCompleteBand(RuledRow row, int columns, bool bold) => row.Cells.Count == columns
        && row.Cells.TrueForAll(c => c.Colspan == 1 && !c.IsHeader && IsContainedLabel(c, bold, 0f));

    private static bool IsContainedLabel(RuledCell cell, bool bold, float overhang) =>
        cell.Bbox is { } box && cell.Rowspan == 1 && !cell.IsBlank && cell.Spans.Count > 0
        && cell.Spans.TrueForAll(s => s.IsBold == bold && s.Box.Left >= box.Left && s.Box.Right <= box.Right
            && s.Box.Top >= box.Top && s.Box.Bottom <= box.Bottom + overhang);

    private static List<(RuledCell Group, List<RuledCell> Leaves)>? GroupedLeaves(RuledRow groups, RuledRow leaves)
    {
        var grouped = new List<(RuledCell, List<RuledCell>)>();
        int next = 0;
        for (int i = 0; i < groups.Cells.Count; i++)
        {
            var group = groups.Cells[i];
            if (group.Colspan < 1 || group.Colspan > leaves.Cells.Count - next) return null;
            var owned = leaves.Cells.GetRange(next, group.Colspan);
            next += group.Colspan;
            if (group.Bbox is not { } box || owned[0].Bbox is not { } left || owned[^1].Bbox is not { } right
                || !SameRule(box.Left, left.Left) || !SameRule(box.Right, right.Right) || !SameRule(box.Y, left.Y + left.Height))
                return null;
            if (group.Colspan >= 2 && !group.IsHeader && IsContainedLabel(group, true, 0f)) grouped.Add((group, owned));
            else if (i != 0 || group.Rowspan != 1 || !group.IsBlank || group.Spans.Count > 0) return null;
        }
        return grouped.Count >= 2 && next == leaves.Cells.Count ? grouped : null;
    }

    /// <summary>The same leaf labels under every group, unshaded, over a first record that is shaded.</summary>
    private bool HasRepeatedSchema(
        List<(RuledCell Group, List<RuledCell> Leaves)> grouped, RuledRow groups, RuledRow leaves, RuledRow body, List<RuledPath> paths)
    {
        var schema = grouped[0].Leaves.ConvertAll(c => c.Text.Trim());
        if (!schema.TrueForAll(HasLetter) || schema.TrueForAll(l => l == schema[0])
            || !grouped.TrueForAll(g => g.Leaves.Select(c => c.Text.Trim()).SequenceEqual(schema)))
            return false;
        var shading = ShadingRectangles(paths);
        if (groups.Cells.Concat(leaves.Cells).Any(c => c.Bbox is not { } box
                || shading.Exists(f => f.Intersection(box) is { } o && o.Area != 0f)))
            return false;
        _work.Spend((long)paths.Count * paths.Count);
        var uncovered = ShadingRectangles(paths.Where((p, i) => IsShading(p) && !paths.Skip(i + 1).Any(
            later => later.HasFill && later.IsRectangle && later.Drawn.Intersection(p.Drawn) is { } o && o.Area > 0f)));
        return body.Cells.TrueForAll(c => IsShaded(c, uncovered))
            && body.Cells.Skip(1).All(c => c.Text.Any(char.IsAsciiDigit))
            && leaves.Cells.Zip(body.Cells).All(p => p.First.Bbox is { } leaf && p.Second.Bbox is { } value
                && SameTrack(leaf, value) && SameRule(leaf.Y, value.Y + value.Height));
    }

    // ── One title (single_title.rs) ──────────────────────────────────────────

    private static bool SameTrack(OxRect a, OxRect b) => SameRule(a.Left, b.Left) && SameRule(a.Right, b.Right);

    private static bool IsRealBox(OxRect box) =>
        box.Width > 2f * HeaderRuleTol && box.Height > 2f * HeaderRuleTol && RuledMath.IsFinite(box);

    /// <summary>The boxes of a row whose cells sit side by side in one band, or null.</summary>
    private static List<OxRect>? RowTracks(List<RuledCell> cells)
    {
        var tracks = new List<OxRect>(cells.Count);
        foreach (var cell in cells)
        {
            if (cell.Bbox is not { } box || !IsRealBox(box)) return null;
            if (tracks.Count > 0 && (!SameRule(box.Left, tracks[^1].Right)
                    || !SameRule(box.Top, tracks[0].Top) || !SameRule(box.Bottom, tracks[0].Bottom)))
                return null;
            tracks.Add(box);
        }
        return tracks.Count > 0 ? tracks : null;
    }

    private static bool AlignsUnder(List<RuledCell> leaves, List<RuledCell> body) => leaves.Zip(body).All(p =>
        p.First.Bbox is { } leaf && p.Second.Bbox is { } value && SameTrack(leaf, value));

    /// <summary>A title over the first two leaf columns alone, the others empty above their labels.</summary>
    private bool HasSingleTitleHeader(RuledRow titles, RuledRow leaves, RuledRow body, List<RuledPath> paths, int columns)
    {
        if (titles.Cells.Count == 0) return false;
        var title = titles.Cells[0];
        if (columns < 3 || title.Colspan != 2 || titles.Cells.Count != columns - 1
            || !IsContainedLabel(title, true, MaxUpperOverhang) || !HasLetter(title.Text)
            || leaves.Cells.Count != columns || !leaves.Cells.TrueForAll(c => c.Colspan == 1 && !c.IsHeader
                && IsContainedLabel(c, true, MaxUpperOverhang) && HasLetter(c.Text))
            || body.Cells.Count != columns || !body.Cells.TrueForAll(c => c.Colspan == 1 && !c.IsHeader
                && IsContainedLabel(c, false, MaxUpperOverhang))
            || body.Cells.Count(c => double.TryParse(c.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v)
                && double.IsFinite(v)) < 2)
            return false;
        if (title.Bbox is not { } upper || !IsRealBox(upper) || RowTracks(leaves.Cells) is not { } tracks
            || RowTracks(body.Cells) is not { } values)
            return false;
        OxRect band = RuledMath.Union(tracks)!.Value, bodyBand = RuledMath.Union(values)!.Value;
        if (!SameRule(upper.Top, band.Bottom) || !SameTrack(upper, tracks[0].Union(tracks[1]))) return false;
        for (int i = 1; i < titles.Cells.Count; i++)
        {
            var peer = titles.Cells[i];
            if (peer.Bbox is not { } box || !IsRealBox(box) || peer.Colspan != 1 || peer.Rowspan != 1 || !peer.IsBlank
                || peer.Spans.Count > 0 || !SameTrack(box, tracks[i + 1])
                || !SameRule(box.Top, upper.Top) || !SameRule(box.Bottom, upper.Bottom))
                return false;
        }
        if (!SameRule(bodyBand.Bottom, band.Top) || !AlignsUnder(leaves.Cells, body.Cells)) return false;

        float divider = tracks[0].Right;
        var ink = RuledMath.Union(title.Spans.Select(s => s.Box))!.Value;
        return ink.Left < divider - HeaderRuleTol && ink.Right > divider + HeaderRuleTol
            && BandRules(paths, band) && DividerStartsAtLeaf(paths, divider, upper, band);
    }

    private static bool DividerStartsAtLeaf(List<RuledPath> paths, float x, OxRect title, OxRect leaves)
    {
        bool found = false;
        foreach (var path in paths)
        {
            var box = path.Drawn;
            bool aligned = path.IsVertical(HeaderRuleTol) && SameRule(path.Bbox.Center.X, x);
            if (aligned)
            {
                if (box.Bottom > title.Top + HeaderRuleTol && box.Top < title.Bottom - HeaderRuleTol) return false;
                OxRect? rule = DarkSolidStroke(path) ? box : FillOnlyBar(path) && DarkFill(path) ? path.Bbox : null;
                if (rule is { } r && SameRule(r.Bottom, leaves.Bottom) && r.Top <= leaves.Top + HeaderRuleTol)
                {
                    found = true;
                    continue;
                }
            }
            bool covers = (aligned && path.HasStroke) || (path.HasFill && path.IsRectangle && box.Left <= x && box.Right >= x);
            if (covers && box.Top < leaves.Bottom - HeaderRuleTol && box.Bottom > leaves.Top + HeaderRuleTol) found = false;
        }
        return found;
    }

    /// <summary>An empty corner and one title over every other column.</summary>
    private bool HasStackedLeafHeader(RuledRow groups, RuledRow leaves, List<RuledRow> rows, List<RuledPath> paths, int columns)
    {
        if (columns < 3 || groups.IsHeader || groups.Cells.Count != 2) return false;
        RuledCell corner = groups.Cells[0], title = groups.Cells[1];
        if (corner.Bbox is not { } cornerBox || !IsRealBox(cornerBox) || title.Bbox is not { } titleBox
            || corner.Colspan != 1 || corner.Rowspan != 1 || !corner.IsBlank || corner.Spans.Count > 0
            || title.Colspan + 1 != columns || !IsContainedLabel(title, true, MaxUpperOverhang) || !HasLetter(title.Text))
            return false;
        if (leaves.Cells.Count != columns || !HasLetter(leaves.Cells[0].Text)
            || !leaves.Cells.TrueForAll(c => c.Colspan == 1 && !c.IsHeader && IsContainedLabel(c, true, MaxUpperOverhang))
            || RowTracks(leaves.Cells) is not { } tracks)
            return false;
        var band = RuledMath.Union(tracks)!.Value;
        if (!SameRule(titleBox.Left, tracks[1].Left) || !SameRule(titleBox.Right, tracks[^1].Right)
            || !SameTrack(cornerBox, tracks[0]) || !SameRule(cornerBox.Top, titleBox.Top)
            || !SameRule(cornerBox.Bottom, titleBox.Bottom) || !SameRule(titleBox.Top, band.Bottom))
            return false;

        var body = rows.GetRange(2, rows.Count - 2);
        if (!body.TrueForAll(r => r.Cells.Count == columns && !r.IsHeader && r.Cells.TrueForAll(c =>
                c.Colspan == 1 && c.Rowspan == 1 && !c.IsHeader && (c.IsBlank
                    || IsContainedLabel(c, true, MaxUpperOverhang) || IsContainedLabel(c, false, MaxUpperOverhang)))))
            return false;
        if (!body.Take(2).Any(r => r.Cells.Count(c => IsDataValue(c.Text.Trim())) >= 2
                && r.Cells.Exists(c => !c.IsBlank && c.Spans.TrueForAll(s => !s.IsBold))))
            return false;
        return RuledMath.Union(body[0].Cells) is { } bodyBand && SameRule(bodyBand.Bottom, band.Top)
            && AlignsUnder(leaves.Cells, body[0].Cells) && BandRules(paths, band);
    }
}
