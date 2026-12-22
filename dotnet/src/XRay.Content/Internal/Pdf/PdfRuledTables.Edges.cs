// The rules of a page as horizontal and vertical edges, and the cells they close.
// Port of the edge and cell half of `structure/spatial_table_detector.rs`
// (`extract_edges` to `attach_spanning_headers`, `build_grid_cells`, `open_outer_column_edges`,
// `run_inset_rules_on_to_crossed_frame`).
//
// Two limits are this port's own. Snapping chains from the previous coordinate, bounded by
// `SnapSpreadTol`, so a rule and the shading drawn against it stay one column boundary; and
// every nested loop spends from a page-wide work budget.
using System;
using System.Collections.Generic;
using System.Linq;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Layout;

namespace XRay.Content.Internal.Pdf;

internal sealed partial class PdfRuledTables
{
    internal const float SnapTol = 3.0f;
    private const float SnapSpreadTol = 2.0f * SnapTol;
    private const float JoinTol = 3.0f;
    private const float MinEdgeLen = 5.0f;
    private const int DottedMinSegments = 3;
    private const float DottedMinSpan = 50.0f;
    private const float DottedCoordSnap = 10.0f;
    private const float LineAxisTol = 2.0f;
    private const float CellRuleSpanTol = 6.0f;
    private const int MaxHeaderCellWideningCandidates = 8;
    private const float MaxUnruledCellXGap = 60.0f;
    private const int MinTextColumnRowBands = 2;
    private const float MinOpenColumnWidth = 20.0f;
    private const int MinColumnRulesForOpenColumns = 2;
    private const float MinTextColumnGap = 10.0f;
    private const int MinStripTextColumns = 3;

    /// <summary>Horizontal: the shared y and the x extent. Vertical: the shared x and the y extent.</summary>
    internal record struct Edge(float Coord, float Start, float End);

    internal readonly record struct GridBox(float X1, float Y1, float X2, float Y2, bool ClosedBox);

    /// <summary>A connected set of cells with its gridlines.</summary>
    private sealed record CellGroup(List<GridBox> Cells, List<float> Xs, List<float> Ys, int Columns);

    private sealed record CellGrid(
        List<GridBox> Cells, List<List<int>> Groups, List<Edge> VEdges, bool CellsAreIntersections);

    private static bool Near(float a, float b) => MathF.Abs(a - b) <= SnapTol;

    private static bool Covers(in Edge edge, float at) => at >= edge.Start - SnapTol && at <= edge.End + SnapTol;

    private static bool Crosses(in Edge h, in Edge v) => Covers(h, v.Coord) && Covers(v, h.Coord);

    // ── Edges ────────────────────────────────────────────────────────────────

    private (List<Edge> H, List<Edge> V) ExtractEdges(List<RuledPath> lines)
    {
        var h = new List<Edge>();
        var v = new List<Edge>();
        var rectangles = new List<RuledPath>();
        foreach (var path in lines)
        {
            var drawn = path.Drawn;
            if (path.IsHorizontal(LineAxisTol)) h.Add(new Edge(drawn.Center.Y, drawn.Left, drawn.Right));
            else if (path.IsVertical(LineAxisTol)) v.Add(new Edge(drawn.Center.X, drawn.Top, drawn.Bottom));
            else if (path.IsRectangle) rectangles.Add(path);
        }

        var ruledH = new List<Edge>(h);
        var ruledV = new List<Edge>(v);
        SnapAndMerge(ruledH);
        SnapAndMerge(ruledV);

        foreach (var path in rectangles)
        {
            var box = path.Bbox;
            if (IsInsetInRuledBand(path, rectangles, ruledH, ruledV)
                || NestedInsideRuledFill(path, rectangles, ruledH, ruledV))
                continue;
            h.Add(new Edge(box.Top, box.Left, box.Right));
            h.Add(new Edge(box.Bottom, box.Left, box.Right));
            v.Add(new Edge(box.Left, box.Top, box.Bottom));
            v.Add(new Edge(box.Right, box.Top, box.Bottom));
        }
        return (h, v);
    }

    /// <summary>
    /// A fill painted inside a wider fill of its own colour, in a band the drawn rules already
    /// close, is the cell's background and not a boundary.
    /// </summary>
    private bool IsInsetInRuledBand(
        RuledPath path, List<RuledPath> rectangles, List<Edge> ruledH, List<Edge> ruledV)
    {
        if (!path.HasFill || path.HasStroke) return false;
        float l = path.Bbox.Left, r = path.Bbox.Right, t = path.Bbox.Top, b = path.Bbox.Bottom;
        _work.Spend(rectangles.Count);
        bool inset = rectangles.Exists(outer => outer.HasFill && !outer.HasStroke
            && SameColor(outer.Fill, path.Fill)
            && outer.Bbox.Left < l - SnapTol && outer.Bbox.Right > r + SnapTol
            && Near(outer.Bbox.Top, t) && Near(outer.Bbox.Bottom, b));
        if (!inset) return false;

        bool Reaches(in Edge rule) => rule.Start <= l + SnapTol && rule.End >= r - SnapTol;
        foreach (var top in ruledH)
        {
            if (!Near(top.Coord, t) || !Reaches(top)) continue;
            foreach (var bottom in ruledH)
            {
                if (!Near(bottom.Coord, b) || !Reaches(bottom)) continue;
                _work.Spend(ruledV.Count);
                bool left = false, right = false;
                foreach (var side in ruledV)
                {
                    if (side.Start > t + SnapTol || side.End < b - SnapTol) continue;
                    left |= side.Coord <= l + SnapTol && side.Coord >= MathF.Max(top.Start, bottom.Start) - SnapTol;
                    right |= side.Coord >= r - SnapTol && side.Coord <= MathF.Min(top.End, bottom.End) + SnapTol;
                }
                if (left && right) return true;
            }
        }
        return false;
    }

    internal static bool SameColor(OxColor? a, OxColor? b) =>
        a is { } x ? b is { } y && x.R == y.R && x.G == y.G && x.B == y.B : b is null;

    private static void SnapAndMerge(List<Edge> edges)
    {
        SnapEdges(edges);
        JoinCollinearEdges(edges);
        ReconstituteDottedLines(edges);
    }

    /// <summary>Snaps each coordinate onto the first of its group.</summary>
    /// <remarks>
    /// A group extends while each coordinate is within <see cref="SnapTol"/> of the one before
    /// it and stops at <see cref="SnapSpreadTol"/> overall. The reference measures from the
    /// group's first coordinate alone, which splits a cluster that straddles the tolerance and
    /// leaves a phantom column where a rule and its shading fall either side of it.
    /// </remarks>
    private static void SnapEdges(List<Edge> edges)
    {
        OxSpanCompare.SortStable(edges, (a, b) => OxSpanCompare.SafeFloatCmp(a.Coord, b.Coord));
        for (int i = 0; i < edges.Count;)
        {
            float first = edges[i].Coord, previous = first;
            int j = i + 1;
            for (; j < edges.Count; j++)
            {
                float coord = edges[j].Coord;
                if (!(coord - previous <= SnapTol) || !(coord - first <= SnapSpreadTol)) break;
                previous = coord;
                edges[j] = edges[j] with { Coord = first };
            }
            i = j;
        }
    }

    private static void JoinCollinearEdges(List<Edge> edges)
    {
        OxSpanCompare.SortStable(edges, (a, b) =>
        {
            int c = OxSpanCompare.SafeFloatCmp(a.Coord, b.Coord);
            return c != 0 ? c : OxSpanCompare.SafeFloatCmp(a.Start, b.Start);
        });
        var merged = new List<Edge>(edges.Count);
        foreach (var edge in edges)
        {
            if (merged.Count > 0 && Near(merged[^1].Coord, edge.Coord) && edge.Start <= merged[^1].End + JoinTol)
                merged[^1] = merged[^1] with { End = MathF.Max(merged[^1].End, edge.End) };
            else merged.Add(edge);
        }
        edges.Clear();
        edges.AddRange(merged);
    }

    /// <summary>
    /// Replaces a run of short collinear segments with the long edge they trace, and drops the
    /// short segments that trace none.
    /// </summary>
    private static void ReconstituteDottedLines(List<Edge> edges)
    {
        var dotted = new SortedDictionary<int, List<Edge>>();
        var kept = new List<Edge>(edges.Count);
        foreach (var edge in edges)
        {
            if (edge.End - edge.Start >= MinEdgeLen) { kept.Add(edge); continue; }
            int key = OxSpanCompare.SaturatingI32(MathF.Round(edge.Coord * DottedCoordSnap, MidpointRounding.AwayFromZero));
            if (!dotted.TryGetValue(key, out var segments)) dotted[key] = segments = new List<Edge>();
            segments.Add(edge);
        }
        foreach (var segments in dotted.Values)
        {
            if (segments.Count < DottedMinSegments) continue;
            float start = segments.Min(e => e.Start), end = segments.Max(e => e.End);
            if (end - start >= DottedMinSpan) kept.Add(new Edge(segments[0].Coord, start, end));
        }
        edges.Clear();
        edges.AddRange(kept);
    }

    private void FilterEdgesByCoverage(List<Edge> h, List<Edge> v)
    {
        float low = float.PositiveInfinity, high = float.NegativeInfinity;
        foreach (var e in h) { low = MathF.Min(low, e.Start); high = MathF.Max(high, e.End); }
        foreach (var e in v) { low = MathF.Min(low, e.Coord); high = MathF.Max(high, e.Coord); }
        float tolerance = MathF.Max(high - low, 1.0f) * 0.5f;
        bool Spans(in Edge rule, in Edge side) =>
            side.Coord >= rule.Start - tolerance && side.Coord <= rule.End + tolerance;
        _work.Spend(2L * h.Count * v.Count);
        h.RemoveAll(rule => !v.Exists(side => Spans(rule, side)));
        v.RemoveAll(side => !h.Exists(rule => Spans(rule, side)));
    }

    // ── Cells ────────────────────────────────────────────────────────────────

    private List<OxPoint> FindIntersections(List<Edge> h, List<Edge> v)
    {
        _work.Spend((long)h.Count * v.Count);
        var points = new List<OxPoint>();
        foreach (var rule in h)
            foreach (var side in v)
                if (Crosses(rule, side)) points.Add(new OxPoint(side.Coord, rule.Coord));
        OxSpanCompare.SortStable(points, (a, b) =>
        {
            int c = OxSpanCompare.SafeFloatCmp(a.X, b.X);
            return c != 0 ? c : OxSpanCompare.SafeFloatCmp(a.Y, b.Y);
        });
        var kept = new List<OxPoint>(points.Count);
        foreach (var p in points)
            if (kept.Count == 0 || !Near(p.X, kept[^1].X) || !Near(p.Y, kept[^1].Y)) kept.Add(p);
        return kept;
    }

    /// <summary>Whether text is centred between two gridlines in at least two of the row bands.</summary>
    private bool StripHoldsTextColumn(float x1, float x2, List<float> ys)
    {
        _work.Spend(_textCenters.Count);
        int first = -1;
        foreach (var center in _textCenters)
        {
            if (center.X <= x1 || center.X >= x2) continue;
            int band = -1;
            for (int i = 0; i + 1 < ys.Count && band < 0; i++)
                if (center.Y >= ys[i] && center.Y < ys[i + 1]) band = i;
            for (int i = 0; i + 1 < ys.Count && band < 0; i++)
                if (center.Y >= ys[i] - SnapTol && center.Y <= ys[i + 1] + SnapTol) band = i;
            if (band < 0) continue;
            if (first < 0) first = band;
            else if (first != band) return true;
        }
        return false;
    }

    /// <summary>
    /// The rectangles whose corners are crossings and whose sides are drawn. A header cell may
    /// widen past a column rule that starts below it, and a cell may run on past a row rule
    /// that stops at its side.
    /// </summary>
    private List<GridBox> BuildCells(List<OxPoint> points, List<Edge> h, List<Edge> v)
    {
        var xs = RuledMath.Distinct(points.ConvertAll(p => p.X), SnapTol);
        var ys = RuledMath.Distinct(points.ConvertAll(p => p.Y), SnapTol);
        int nx = xs.Count, ny = ys.Count;
        var cells = new List<GridBox>();
        _work.Spend((long)nx * ny + (long)points.Count * (nx + ny));
        var present = new bool[nx * ny];
        foreach (var p in points)
        {
            int xi = xs.FindIndex(c => Near(c, p.X)), yi = ys.FindIndex(c => Near(c, p.Y));
            if (xi >= 0 && yi >= 0) present[yi * nx + xi] = true;
        }
        bool Has(int xi, int yi) => present[yi * nx + xi];

        static bool SpansBand(in Edge e, float low, float high) =>
            e.Start <= low + CellRuleSpanTol && e.End >= high - CellRuleSpanTol;
        bool SideSpans(float x, float low, float high)
        {
            _work.Spend(v.Count);
            foreach (var e in v) if (Near(e.Coord, x) && SpansBand(e, low, high)) return true;
            return false;
        }
        Edge? RuleAcross(float y, float x1, float x2)
        {
            _work.Spend(h.Count);
            foreach (var e in h)
                if (Near(e.Coord, y) && e.Start <= x1 + SnapTol && e.End >= x2 - SnapTol) return e;
            return null;
        }
        bool AnyRuleSpans(float x1, float x2, float low, float high)
        {
            _work.Spend(h.Count);
            foreach (var e in h)
                if (e.Coord >= low - SnapTol && e.Coord <= high + SnapTol
                    && e.Start <= x1 + SnapTol && e.End >= x2 - SnapTol) return true;
            return false;
        }
        bool BandIsRuled(float x1, float x2, float low, float high)
        {
            if (RuleAcross(low, x1, x2) is not { } a || RuleAcross(high, x1, x2) is not { } b) return false;
            float from = MathF.Max(a.Start, b.Start), to = MathF.Min(a.End, b.End);
            if (SideSpans(from, low, high) && SideSpans(to, low, high)) return true;
            _work.Spend(v.Count);
            foreach (var e in v)
                if (e.Coord > from + SnapTol && e.Coord < to - SnapTol && SpansBand(e, low, high)) return true;
            return false;
        }
        bool FullyDrawn(int xi, int nxi, int yi, int nyi) =>
            SideSpans(xs[xi], ys[yi], ys[nyi]) && SideSpans(xs[nxi], ys[yi], ys[nyi])
            && RuleAcross(ys[yi], xs[xi], xs[nxi]) is not null
            && RuleAcross(ys[nyi], xs[xi], xs[nxi]) is not null;

        // The row a cell from (xi, yi) to column nxi ends at, or -1.
        int ClosingRow(int xi, int nxi, int yi)
        {
            bool SideCloses(float x, int nyi) =>
                SideSpans(x, ys[yi], ys[nyi]) || BandIsRuled(xs[xi], xs[nxi], ys[yi], ys[nyi]);
            bool nearest = true;
            for (int nyi = yi + 1; nyi < ny; nyi++)
            {
                if (!Has(xi, nyi) || !SideCloses(xs[xi], nyi)) continue;
                if (Has(nxi, nyi) && SideCloses(xs[nxi], nyi) && (nearest || FullyDrawn(xi, nxi, yi, nyi)))
                    return nyi;
                nearest = false;
                _work.Spend(h.Count);
                foreach (var e in h)
                    if (Near(e.Coord, ys[nyi]) && e.End > xs[xi] + SnapTol && e.Start < xs[nxi] - SnapTol) return -1;
            }
            return -1;
        }
        // Whether a wide cell with no rule over it is a column of the table all the same.
        bool HoldsTextColumn(int xi, int nxi, int yi, int nyi)
        {
            var levels = new List<float> { ys[yi], ys[nyi] };
            for (int k = yi - 1; k >= 0; k--)
            {
                if (!Has(xi, k) && !Has(nxi, k)) continue;
                if (!Has(xi, k) || !Has(nxi, k)) break;
                levels.Insert(0, ys[k]);
            }
            for (int k = nyi + 1; k < ny; k++)
            {
                if (!Has(xi, k) && !Has(nxi, k)) continue;
                if (!Has(xi, k) || !Has(nxi, k)) break;
                levels.Add(ys[k]);
            }
            _work.Spend((long)levels.Count * _textCenters.Count);
            return StripHoldsTextColumn(xs[xi], xs[nxi], levels);
        }

        for (int yi = 0; yi < ny; yi++)
        {
            for (int xi = 0; xi < nx; xi++)
            {
                if (!Has(xi, yi)) continue;
                int nearest = xi + 1;
                while (nearest < nx && !Has(nearest, yi)) nearest++;
                _work.Spend(nx + ny + v.Count);
                if (nearest >= nx) continue;

                bool dividerIsBelow = false;
                foreach (var e in v)
                    if (Near(e.Coord, xs[nearest]) && e.Start < ys[yi] - SnapTol
                        && MathF.Abs(e.End - ys[yi]) <= CellRuleSpanTol) { dividerIsBelow = true; break; }
                bool mayWiden = dividerIsBelow;
                if (!mayWiden)
                {
                    mayWiden = true;
                    for (int above = yi + 1; above < ny && mayWiden; above++) mayWiden = !Has(nearest, above);
                }

                int candidate = 0;
                for (int nxi = nearest; nxi < nx; nxi++)
                {
                    if (!Has(nxi, yi)) continue;
                    if (candidate > 0 && (!mayWiden || candidate > MaxHeaderCellWideningCandidates)) break;
                    bool widened = candidate++ > 0;
                    int nyi = ClosingRow(xi, nxi, yi);
                    if (nyi < 0 || (widened && !FullyDrawn(xi, nxi, yi, nyi))) continue;
                    if (h.Count > 0 && xs[nxi] - xs[xi] > MaxUnruledCellXGap
                        && !AnyRuleSpans(xs[xi], xs[nxi], ys[yi], ys[nyi])
                        && !HoldsTextColumn(xi, nxi, yi, nyi))
                        continue;
                    cells.Add(new GridBox(xs[xi], ys[yi], xs[nxi], ys[nyi], widened && !dividerIsBelow));
                    break;
                }
            }
        }
        return cells;
    }

    /// <summary>
    /// The product of the row and column coordinates, for rules that never physically cross.
    /// </summary>
    private List<GridBox> BuildExtendedGridCells(List<Edge> h, List<Edge> v)
    {
        var ys = RuledMath.Distinct(h.ConvertAll(e => e.Coord), SnapTol);
        var xs = RuledMath.Distinct(v.ConvertAll(e => e.Coord), SnapTol);
        var cells = new List<GridBox>();
        _work.Spend((long)xs.Count * ys.Count);
        for (int yi = 0; yi + 1 < ys.Count; yi++)
            for (int xi = 0; xi + 1 < xs.Count; xi++)
                cells.Add(new GridBox(xs[xi], ys[yi], xs[xi + 1], ys[yi + 1], false));
        return cells;
    }

    /// <summary>The verticals that run between rules, where any do; otherwise all of them.</summary>
    private List<Edge> ProjectableEdges(List<Edge> h, List<Edge> v)
    {
        _work.Spend((long)h.Count * v.Count);
        var through = v.FindAll(side =>
        {
            float low = float.PositiveInfinity, high = float.NegativeInfinity;
            foreach (var rule in h)
            {
                if (!Covers(rule, side.Coord)) continue;
                low = MathF.Min(low, rule.Coord);
                high = MathF.Max(high, rule.Coord);
            }
            return MathF.Min(side.End, high) - MathF.Max(side.Start, low) > SnapTol;
        });
        return through.Count > 0 ? through : v;
    }

    private List<List<int>> GroupCells(List<GridBox> cells)
    {
        int n = cells.Count;
        var sets = new RuledUnionFind(n);
        var order = Enumerable.Range(0, n).ToList();
        OxSpanCompare.SortStable(order, (a, b) => OxSpanCompare.SafeFloatCmp(cells[a].Y1, cells[b].Y1));
        for (int a = 0; a < n; a++)
        {
            var ci = cells[order[a]];
            int b = a + 1;
            for (; b < n; b++)
            {
                var cj = cells[order[b]];
                if (cj.Y1 > ci.Y2 + SnapTol) break;
                bool beside = (Near(ci.X2, cj.X1) || Near(ci.X1, cj.X2)) && Near(ci.Y1, cj.Y1) && Near(ci.Y2, cj.Y2);
                bool stacked = (Near(ci.Y2, cj.Y1) || Near(ci.Y1, cj.Y2)) && Near(ci.X1, cj.X1) && Near(ci.X2, cj.X2);
                if (beside || stacked) sets.Union(order[a], order[b]);
            }
            _work.Spend(b - a);
        }
        return sets.Groups();
    }

    /// <summary>
    /// Joins a band of header cells to the grid it stands on: cells that span several of the
    /// grid's columns share no whole side with any of its cells.
    /// </summary>
    private List<List<int>> AttachSpanningHeaders(List<GridBox> cells, List<List<int>> groups, int minCells)
    {
        var sets = new RuledUnionFind(groups.Count);
        for (int bodyIndex = 0; bodyIndex < groups.Count; bodyIndex++)
        {
            var body = groups[bodyIndex];
            if (body.Count < minCells) continue;
            float firstY = cells[body[0]].Y1;
            if (body.TrueForAll(i => Near(cells[i].Y1, firstY))) continue;
            float left = body.Min(i => cells[i].X1), right = body.Max(i => cells[i].X2), top = body.Max(i => cells[i].Y2);
            bool boxed = body.Exists(i => cells[i].ClosedBox);

            for (int headerIndex = 0; headerIndex < groups.Count; headerIndex++)
            {
                if (headerIndex == bodyIndex) continue;
                var header = groups[headerIndex];
                _work.Spend(header.Count * (boxed ? body.Count : 1L));
                bool above = header.TrueForAll(i =>
                {
                    var c = cells[i];
                    float floor = top;
                    if (boxed)
                    {
                        float below = float.NegativeInfinity;
                        foreach (int k in body)
                            if (MathF.Min(c.X2, cells[k].X2) - MathF.Max(c.X1, cells[k].X1) > SnapTol)
                                below = MathF.Max(below, cells[k].Y2);
                        if (float.IsFinite(below)) floor = below;
                    }
                    return c.Y1 >= floor - SnapTol && c.X1 >= left - SnapTol && c.X2 <= right + SnapTol;
                });
                if (!above) continue;
                _work.Spend((long)header.Count * body.Count);
                if (header.Exists(i => body.Exists(k => Near(cells[i].Y1, cells[k].Y2)
                        && MathF.Min(cells[i].X2, cells[k].X2) - MathF.Max(cells[i].X1, cells[k].X1) > SnapTol)))
                    sets.Union(bodyIndex, headerIndex);
            }
        }

        var joined = new List<List<int>>();
        foreach (var members in sets.Groups())
        {
            var all = members.SelectMany(i => groups[i]).ToList();
            all.Sort();
            joined.Add(all);
        }
        joined.Sort((a, b) => a[0].CompareTo(b[0]));
        return joined;
    }

    // ── Open and inset rules ─────────────────────────────────────────────────

    private sealed record OpenRuleEnd(Edge Rule, float End, float Outermost, List<float> Columns);

    /// <summary>
    /// The outer sides of a table whose row rules run on past its last column rule with nothing
    /// drawn to close them: a side is supplied where text stands in the open strip.
    /// </summary>
    private List<Edge> OpenOuterColumnEdges(List<Edge> h, List<Edge> v)
    {
        var edges = new List<Edge>();
        if (_spans.Count == 0) return edges;
        foreach (bool leftSide in new[] { true, false })
        {
            foreach (var group in OpenRuleEnds(h, v, leftSide))
            {
                OxSpanCompare.SortStable(group, (a, b) => OxSpanCompare.SafeFloatCmp(a.Rule.Coord, b.Rule.Coord));
                int start = 0;
                for (int i = 1; i <= group.Count; i++)
                {
                    if (i < group.Count)
                    {
                        Edge lower = group[i - 1].Rule, upper = group[i].Rule;
                        _work.Spend(v.Count);
                        if (v.Exists(side => side.Coord > MathF.Max(lower.Start, upper.Start) + SnapTol
                                && side.Coord < MathF.Min(lower.End, upper.End) - SnapTol
                                && side.Start <= lower.Coord + SnapTol && side.End >= upper.Coord - SnapTol))
                            continue;
                    }
                    var run = group.GetRange(start, i - start);
                    start = i;
                    if (run.Count < 2) continue;
                    float end = run[0].End, bottom = run[0].Rule.Coord, top = run[^1].Rule.Coord;
                    float low = leftSide ? end : run.Max(o => o.Outermost);
                    float high = leftSide ? run.Min(o => o.Outermost) : end;
                    var inside = SpansInStrip(low, high, bottom, top);
                    if (inside.Count == 0) continue;
                    var columns = RuledMath.Distinct(run.SelectMany(o => o.Columns).ToList(), SnapTol);
                    if (columns.Count < MinColumnRulesForOpenColumns && StripHoldsTextColumns(inside)) continue;
                    edges.Add(new Edge(end, bottom, top));
                }
            }
        }
        return edges;
    }

    private List<List<OpenRuleEnd>> OpenRuleEnds(List<Edge> h, List<Edge> v, bool leftSide)
    {
        var groups = new List<List<OpenRuleEnd>>();
        foreach (var rule in h)
        {
            _work.Spend(v.Count + groups.Count);
            var crossing = v.FindAll(side => side.Coord > rule.Start + SnapTol && side.Coord < rule.End - SnapTol
                && Covers(side, rule.Coord));
            if (crossing.Count == 0) continue;
            var columns = RuledMath.Distinct(crossing.ConvertAll(side => side.Coord), SnapTol);
            float outermost = leftSide ? columns[0] : columns[^1];
            float end = leftSide ? rule.Start : rule.End;
            if (!float.IsFinite(outermost) || MathF.Abs(outermost - end) < MinOpenColumnWidth) continue;
            bool drawn = v.Exists(side =>
            {
                if (!Covers(side, rule.Coord)) return false;
                float beyond = leftSide ? end - side.Coord : side.Coord - end;
                return MathF.Abs(beyond) <= SnapTol
                    || (beyond >= 0f && beyond < MinOpenColumnWidth && FrameIsCrossedByTable(side, h, crossing));
            });
            if (drawn) continue;
            var open = new OpenRuleEnd(rule, end, outermost, columns);
            var group = groups.Find(g => Near(g[0].End, end));
            if (group is null) groups.Add(new List<OpenRuleEnd> { open });
            else group.Add(open);
        }
        return groups;
    }

    private List<TableSpan> SpansInStrip(float low, float high, float bottom, float top)
    {
        _work.Spend(_spans.Count);
        return _spans.FindAll(span => !string.IsNullOrWhiteSpace(span.Text)
            && span.Box.Left >= low - SnapTol && span.Box.Right <= high + SnapTol
            && span.Box.Center.Y > bottom && span.Box.Center.Y < top);
    }

    /// <summary>Whether one line of the strip is itself set in three or more columns.</summary>
    private static bool StripHoldsTextColumns(List<TableSpan> inside)
    {
        OxSpanCompare.SortStable(inside, (a, b) =>
        {
            int c = OxSpanCompare.SafeFloatCmp(b.Box.Center.Y, a.Box.Center.Y);
            return c != 0 ? c : OxSpanCompare.SafeFloatCmp(a.Box.Left, b.Box.Left);
        });
        for (int start = 0; start < inside.Count;)
        {
            float y = inside[start].Box.Center.Y;
            int runs = 1, i = start + 1;
            for (; i < inside.Count && MathF.Abs(inside[i].Box.Center.Y - y) <= SnapTol; i++)
                if (inside[i].Box.Left - inside[i - 1].Box.Right >= MinTextColumnGap) runs++;
            if (runs >= MinStripTextColumns) return true;
            start = i;
        }
        return false;
    }

    private bool FrameIsCrossedByTable(Edge frame, List<Edge> h, List<Edge> columns)
    {
        foreach (var rule in h)
        {
            _work.Spend(1);
            if (!Crosses(rule, frame)) continue;
            _work.Spend(columns.Count);
            foreach (var column in columns) if (Crosses(rule, column)) return true;
        }
        return false;
    }

    /// <summary>The frame side nearest one end of a rule, within reach of it.</summary>
    private (int Index, float Inset)? FrameNearRuleEnd(Edge rule, List<Edge> v, bool leftSide)
    {
        _work.Spend(v.Count);
        (int, float)? best = null;
        for (int i = 0; i < v.Count; i++)
        {
            if (!Covers(v[i], rule.Coord)) continue;
            float inset = leftSide ? rule.Start - v[i].Coord : v[i].Coord - rule.End;
            if (!(inset >= -MinOpenColumnWidth && inset < MinOpenColumnWidth)) continue;
            if (best is null || MathF.Abs(inset) < MathF.Abs(best.Value.Item2)) best = (i, inset);
        }
        return best;
    }

    /// <summary>
    /// Runs row rules that stop short of the table's frame on to it, where every band between
    /// the two sides reaches them and the table's own rules cross them.
    /// </summary>
    private void RunInsetRulesOnToFrame(List<Edge> h, List<Edge> v)
    {
        var frames = new SortedDictionary<(int, int), List<int>>();
        for (int i = 0; i < h.Count; i++)
        {
            if (FrameNearRuleEnd(h[i], v, true) is not { } left) continue;
            if (FrameNearRuleEnd(h[i], v, false) is not { } right) continue;
            if (left.Inset <= SnapTol && right.Inset <= SnapTol) continue;
            var key = (left.Index, right.Index);
            if (!frames.TryGetValue(key, out var rules)) frames[key] = rules = new List<int>();
            rules.Add(i);
        }

        var extensions = new List<(int Rule, float Left, float Right)>();
        foreach (var ((left, right), inset) in frames)
        {
            Edge leftFrame = v[left], rightFrame = v[right];
            _work.Spend((long)v.Count * inset.Count);
            var columns = v.FindAll(side => side.Coord > leftFrame.Coord + SnapTol
                && side.Coord < rightFrame.Coord - SnapTol && inset.Exists(i => Crosses(h[i], side)));
            float bottom = MathF.Max(leftFrame.Start, rightFrame.Start), top = MathF.Min(leftFrame.End, rightFrame.End);
            var members = new List<int>();
            for (int i = 0; i < h.Count; i++)
                if (h[i].Coord >= bottom - SnapTol && h[i].Coord <= top + SnapTol
                    && h[i].End > leftFrame.Coord + SnapTol && h[i].Start < rightFrame.Coord - SnapTol)
                    members.Add(i);
            bool closes = members.TrueForAll(i =>
                (h[i].Start - leftFrame.Coord <= 0f || FrameNearRuleEnd(h[i], v, true)?.Index == left)
                && (rightFrame.Coord - h[i].End <= 0f || FrameNearRuleEnd(h[i], v, false)?.Index == right));
            if (!closes || !FrameIsCrossedByTable(leftFrame, h, columns) || !FrameIsCrossedByTable(rightFrame, h, columns))
                continue;
            foreach (int i in members) extensions.Add((i, leftFrame.Coord, rightFrame.Coord));
        }
        foreach (var (rule, left, right) in extensions)
            h[rule] = h[rule] with { Start = MathF.Min(h[rule].Start, left), End = MathF.Max(h[rule].End, right) };
    }

    // ── Grids ────────────────────────────────────────────────────────────────

    private CellGrid BuildGridCells(List<Edge> h, List<Edge> v)
    {
        CellGrid None(bool intersections) => new(new List<GridBox>(), new List<List<int>>(), v, intersections);
        SnapAndMerge(h);
        SnapAndMerge(v);
        RunInsetRulesOnToFrame(h, v);
        v.AddRange(OpenOuterColumnEdges(h, v));
        if (h.Count < 2 || v.Count < 2) return None(false);

        var crossings = FindIntersections(h, v);
        var cells = new List<GridBox>();
        if (crossings.Count >= 4) cells = BuildCells(crossings, h, v);
        else
        {
            FilterEdgesByCoverage(h, v);
            if (h.Count < 2 || v.Count < 2) return None(false);
        }
        bool intersections = cells.Count > 0;
        if (!intersections) cells = BuildExtendedGridCells(h, ProjectableEdges(h, v));
        if (cells.Count == 0) return None(intersections);
        return new CellGrid(cells, GroupCells(cells), v, intersections);
    }

    private List<CellGroup> TableGroups(CellGrid grid)
    {
        var result = new List<CellGroup>();
        if (grid.Cells.Count == 0) return result;
        foreach (var group in AttachSpanningHeaders(grid.Cells, grid.Groups, _config.MinTableCells))
        {
            var cells = group.ConvertAll(i => grid.Cells[i]);
            var xs = RuledMath.Distinct(cells.SelectMany(c => new[] { c.X1, c.X2 }).ToList(), SnapTol);
            var ys = RuledMath.Distinct(cells.SelectMany(c => new[] { c.Y1, c.Y2 }).ToList(), SnapTol);
            int columns = xs.Count - 1;
            if (columns < 1 || ys.Count < 2) continue;
            if (columns < _config.MinTableColumns || columns > _config.MaxTableColumns) continue;
            result.Add(new CellGroup(cells, xs, ys, columns));
        }
        return result;
    }
}
