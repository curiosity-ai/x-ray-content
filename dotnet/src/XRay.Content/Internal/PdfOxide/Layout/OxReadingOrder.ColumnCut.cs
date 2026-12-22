// Ported from xberg-native-pdf `pipeline/reading_order/xycut.rs`: the vertical cut (`find_column_cut`) with the rows it
// reads before the columns (`header_band_spans`, `leading_crossing_row_spans`, `column_seam_pieces`) and the layouts it
// refuses to cut (`cuts_hanging_label_strip`, `cuts_label_value_rows`, `cuts_numeric_table_rows`), plus
// `split_column_set_tail` with `layout/column_tail.rs`, `merged_title_over_columns` and `peel_full_width_line_bands`.
using System;
using System.Collections.Generic;
using System.Linq;

namespace XRay.Content.Internal.PdfOxide.Layout;

internal static partial class OxReadingOrder
{
    private const float FullWidthLineFraction = 0.90f;
    private const int MinPeeledFullWidthLines = 2;
    private const float LabelRunMaxEm = 8.0f;
    private const int MinLabelValueRows = 3;
    private const int MinMarginBodyLines = 2;
    private const float MinStraddlingInkPt = 60.0f;
    private const float ColumnRowMinInkFraction = 0.3f;
    private const int MinColumnRows = 3;
    private const float ColumnExtentRatio = 0.5f;
    private const float MarkMaxInkEm = 2.0f;
    private const float RowOverlapFraction = 0.5f;
    private const float MultiColumnLineMinFill = 0.6f;
    private const float ColumnSeamMinGapEm = 0.8f;
    private const float MergedLinesMinHeightEm = 1.8f;

    // A valley this share of the region is a sparse page, not a gutter with something in it.
    private const float SparseValleyRegionShare = 0.35f;

    private sealed record ColumnCut(
        List<int> Header, bool HeaderInRows, bool HeaderIsLeadingRow, List<int> Left, List<int> Right);

    private sealed class LineRow
    {
        public readonly List<int> Lines = new();
        public float Top, Bottom;
    }

    /// <summary>Lines whose vertical extents overlap by half are one row; rows come top first.</summary>
    private static List<LineRow> RowsTopDown(IReadOnlyList<OxTextSpan> all, List<List<int>> lines)
    {
        var extents = new (float Top, float Bottom)[lines.Count];
        for (int l = 0; l < lines.Count; l++)
        {
            float top = float.MinValue, bottom = float.MaxValue;
            foreach (int i in lines[l])
            {
                top = MathF.Max(top, all[i].Bbox.Y + MathF.Abs(all[i].Bbox.Height));
                bottom = MathF.Min(bottom, all[i].Bbox.Y);
            }
            extents[l] = (top, bottom);
        }
        var order = Enumerable.Range(0, lines.Count).ToList();
        OxSpanCompare.SortStable(order, (a, b) => OxSpanCompare.SafeFloatCmp(extents[b].Top, extents[a].Top));
        var rows = new List<LineRow>();
        foreach (int l in order)
        {
            var (top, bottom) = extents[l];
            if (rows.Count > 0)
            {
                var row = rows[^1];
                float overlap = MathF.Min(row.Top, top) - MathF.Max(row.Bottom, bottom);
                if (overlap >= RowOverlapFraction * MathF.Min(row.Top - row.Bottom, top - bottom))
                {
                    row.Lines.Add(l);
                    continue;
                }
            }
            var opened = new LineRow { Top = top, Bottom = bottom };
            opened.Lines.Add(l);
            rows.Add(opened);
        }
        return rows;
    }

    /// <summary>How many points of a line's ink lie on each side of the cut.</summary>
    private static (float Left, float Right) LineInk(IReadOnlyList<OxTextSpan> all, IEnumerable<int> line, float splitX)
    {
        float left = 0.0f, right = 0.0f;
        foreach (int i in line)
        {
            var b = all[i].Bbox;
            left += MathF.Max(MathF.Min(b.Right, splitX) - b.Left, 0.0f);
            right += MathF.Max(b.Right - MathF.Max(b.Left, splitX), 0.0f);
        }
        return (left, right);
    }

    private static float LeftOf(IReadOnlyList<OxTextSpan> all, IEnumerable<int> line)
    {
        float left = float.MaxValue;
        foreach (int i in line) left = MathF.Min(left, all[i].Bbox.Left);
        return left;
    }

    private static float FontOf(IReadOnlyList<OxTextSpan> all, IEnumerable<int> line)
    {
        float font = 0.0f;
        foreach (int i in line) font = MathF.Max(font, all[i].FontSize);
        return font;
    }

    private static void SortByLeft(IReadOnlyList<OxTextSpan> all, List<int> spans) =>
        OxSpanCompare.SortStable(spans, (a, b) => OxSpanCompare.SafeFloatCmp(all[a].Bbox.Left, all[b].Bbox.Left));

    private static List<float> SortedLineLefts(IReadOnlyList<OxTextSpan> all, List<List<int>> lines)
    {
        var lefts = lines.Select(line => LeftOf(all, line)).ToList();
        OxSpanCompare.SortStable(lefts, OxSpanCompare.SafeFloatCmp);
        return lefts;
    }

    private static bool EdgeRecurs(List<float> lefts, float left, float font) =>
        PartitionPointLessOrEqual(lefts, left + font) - PartitionPointLess(lefts, left - font) >= MinColumnRows;

    /// <summary>
    /// The two halves of a line that is one line of each column joined, cut at a gap where other lines start too.
    /// </summary>
    private static (List<int> Left, List<int> Right)? ColumnSeamPieces(
        IReadOnlyList<OxTextSpan> all, List<int> line, float splitX, List<float> lefts)
    {
        var order = new List<int>(line);
        SortByLeft(all, order);
        float font = FontOf(all, line);
        var (leftInk, rightInk) = LineInk(all, order, splitX);
        float runRight = float.MinValue, leftBefore = 0.0f, rightBefore = 0.0f;
        for (int at = 1; at < order.Count; at++)
        {
            var before = all[order[at - 1]].Bbox;
            runRight = MathF.Max(runRight, before.Right);
            leftBefore += MathF.Max(MathF.Min(before.Right, splitX) - before.Left, 0.0f);
            rightBefore += MathF.Max(before.Right - MathF.Max(before.Left, splitX), 0.0f);
            float start = all[order[at]].Bbox.Left;
            if (start - runRight < ColumnSeamMinGapEm * font || !EdgeRecurs(lefts, start, font)) continue;
            if (leftBefore >= MathF.Max(rightBefore, MinStraddlingInkPt)
                && rightInk - rightBefore > MathF.Max(leftInk - leftBefore, MinStraddlingInkPt))
                return (order.GetRange(0, at), order.GetRange(at, order.Count - at));
        }
        return null;
    }

    private static int StraddlingLineCount(IReadOnlyList<OxTextSpan> all, List<List<int>> lines, float splitX)
    {
        int count = 0;
        foreach (var line in lines)
        {
            var (left, right) = LineInk(all, line, splitX);
            if (left >= MinStraddlingInkPt && right >= MinStraddlingInkPt) count++;
        }
        return count;
    }

    private static List<(List<int> Left, List<int> Right)> TopRowColumnSeams(
        IReadOnlyList<OxTextSpan> all, List<List<int>> lines, float splitX)
    {
        var seams = new List<(List<int>, List<int>)>();
        var rows = RowsTopDown(all, lines);
        if (rows.Count == 0) return seams;
        var lefts = SortedLineLefts(all, lines);
        foreach (int l in rows[0].Lines)
            if (ColumnSeamPieces(all, lines[l], splitX, lefts) is { } pieces) seams.Add(pieces);
        return seams;
    }

    /// <summary>
    /// The rows above the two columns: everything over the first row that is one line of a column on either side, when
    /// the two columns below are three rows deep and comparable in height and at least one row above crosses the cut.
    /// The flag says the band is read row by row, as a letterhead with fields on both sides is.
    /// </summary>
    private static (List<int> Spans, bool InRows) HeaderBandSpans(
        IReadOnlyList<OxTextSpan> all, List<int> indices, List<List<int>> lines, float splitX)
    {
        var none = (new List<int>(), false);
        var rows = RowsTopDown(all, lines);
        var lefts = SortedLineLefts(all, lines);

        float leftEdge = LeftOf(all, indices), rightEdge = float.MinValue;
        foreach (int i in indices) rightEdge = MathF.Max(rightEdge, all[i].Bbox.Right);
        float[] sideWidth = { splitX - leftEdge, rightEdge - splitX };

        var inks = new (bool Crosses, List<(float Left, float Ink, float Font)>[] Sides)[rows.Count];
        for (int r = 0; r < rows.Count; r++)
        {
            bool crosses = false;
            var sides = new[] { new List<(float, float, float)>(), new List<(float, float, float)>() };
            void Add(List<int> piece)
            {
                var (left, right) = LineInk(all, piece, splitX);
                float font = FontOf(all, piece), ink = MathF.Max(left, right);
                if (ink >= font * MarkMaxInkEm) sides[right > left ? 1 : 0].Add((LeftOf(all, piece), ink, font));
            }
            foreach (int l in rows[r].Lines)
            {
                var (left, right) = LineInk(all, lines[l], splitX);
                if (ColumnSeamPieces(all, lines[l], splitX, lefts) is { } pieces)
                {
                    Add(pieces.Left);
                    Add(pieces.Right);
                }
                else if (left >= MinStraddlingInkPt && right >= MinStraddlingInkPt) crosses = true;
                else Add(lines[l]);
            }
            inks[r] = (crosses, sides);
        }

        int tailStart = Array.FindLastIndex(inks, ink => ink.Crosses) + 1;
        var tailLefts = new List<float>();
        for (int r = tailStart; r < inks.Length; r++)
            foreach (var side in inks[r].Sides)
                foreach (var (left, _, _) in side) tailLefts.Add(left);
        OxSpanCompare.SortStable(tailLefts, OxSpanCompare.SafeFloatCmp);

        var paired = new bool[rows.Count];
        var column = new bool[rows.Count, 2];
        for (int r = 0; r < rows.Count; r++)
        {
            var sides = inks[r].Sides;
            var body = new bool[2];
            for (int side = 0; side < 2; side++)
            {
                int count = sides[side].Count;
                body[side] = count switch
                {
                    0 => false,
                    1 => sides[side][0].Ink >= ColumnRowMinInkFraction * sideWidth[side],
                    _ => r >= tailStart && sides[side].TrueForAll(line =>
                        line.Ink * count >= MultiColumnLineMinFill * sideWidth[side]
                        && EdgeRecurs(tailLefts, line.Left, line.Font)),
                };
            }
            if (inks[r].Crosses) continue;
            paired[r] = sides[0].Count == 1 && sides[1].Count == 1;
            for (int side = 0; side < 2; side++)
                column[r, side] = body[side] && (sides[1 - side].Count <= 1 || body[1 - side]);
        }

        int bodyStart = 0;
        while (bodyStart < rows.Count
               && !((column[bodyStart, 0] || column[bodyStart, 1])
                    && !(bodyStart + 1 < rows.Count && inks[bodyStart + 1].Crosses)))
            bodyStart++;
        if (bodyStart == rows.Count) return none;

        var extent = new float[2];
        for (int side = 0; side < 2; side++)
        {
            int count = 0;
            float top = float.MinValue, bottom = float.MaxValue;
            for (int r = bodyStart; r < rows.Count; r++)
            {
                if (!column[r, side]) continue;
                count++;
                top = MathF.Max(top, rows[r].Top);
                bottom = MathF.Min(bottom, rows[r].Bottom);
            }
            if (count < MinColumnRows) return none;
            extent[side] = top - bottom;
        }
        if (MathF.Min(extent[0], extent[1]) < ColumnExtentRatio * MathF.Max(extent[0], extent[1])) return none;

        int headerEnd = bodyStart;
        while (headerEnd > 0 && paired[headerEnd - 1]) headerEnd--;
        int crossing = 0, crossingAfterFirst = 0;
        bool pairedTwice = false;
        for (int r = 0; r < headerEnd; r++)
        {
            if (inks[r].Crosses) { crossing++; if (r > 0) crossingAfterFirst++; }
            if (r > 0 && paired[r] && paired[r - 1]) pairedTwice = true;
        }
        if (crossing == 0) return none;
        bool inRows = paired[0] && crossingAfterFirst * 2 > headerEnd - 1 && !pairedTwice;

        var spans = new List<int>();
        for (int r = 0; r < headerEnd; r++)
        {
            var rowSpans = rows[r].Lines.SelectMany(l => lines[l]).ToList();
            if (inRows) SortByLeft(all, rowSpans);
            spans.AddRange(rowSpans);
        }
        return (spans, inRows);
    }

    /// <summary>The top row when a line of it runs across the cut: a title over both columns.</summary>
    private static List<int> LeadingCrossingRowSpans(
        IReadOnlyList<OxTextSpan> all, List<List<int>> lines, float splitX, bool mergedOnly)
    {
        var rows = RowsTopDown(all, lines);
        if (rows.Count < 2) return new List<int>();
        bool crosses = rows[0].Lines.Exists(l =>
        {
            var (left, right) = LineInk(all, lines[l], splitX);
            return left >= MinStraddlingInkPt && right >= FontOf(all, lines[l])
                && (!mergedOnly || lines[l].Exists(i => IsMergedLines(all[i])));
        });
        if (!crosses) return new List<int>();
        var spans = rows[0].Lines.SelectMany(l => lines[l]).ToList();
        SortByLeft(all, spans);
        return spans;
    }

    /// <summary>A box much taller than its type size holds several lines: a multi-line heading joined into one block.</summary>
    private static bool IsMergedLines(OxTextSpan s) => MathF.Abs(s.Bbox.Height) >= MergedLinesMinHeightEm * s.FontSize;

    private static (List<int> Left, List<int> Right) SplitBy(List<int> indices, Func<int, bool> isLeft)
    {
        var left = new List<int>(indices.Count);
        var right = new List<int>();
        foreach (int i in indices) (isLeft(i) ? left : right).Add(i);
        return (left, right);
    }

    /// <summary>Sends each line whole to the side that holds more of its ink.</summary>
    private static (List<int> Left, List<int> Right) PartitionLinesAt(
        IReadOnlyList<OxTextSpan> all, List<int> indices, List<List<int>> lines, float splitX)
    {
        var goesRight = new HashSet<int>();
        foreach (var line in lines)
        {
            var (left, right) = LineInk(all, line, splitX);
            if (right > left) goesRight.UnionWith(line);
        }
        return SplitBy(indices, i => !goesRight.Contains(i));
    }

    /// <summary>The vertical cut line that separates two columns, and what is read before them.</summary>
    private static ColumnCut? FindColumnCut(
        IReadOnlyList<OxTextSpan> all, List<int> indices, List<List<int>>? grouped, bool inHeader)
    {
        if (HorizontalProjectionIndexed(all, indices) is not { } p) return null;

        float splitX;
        if (FindValley(p) is { } v)
        {
            if (v.Width < MinValleyWidth) return null;
            splitX = p.XMin + DeepestValleyPoint(p.Density, v.Start, v.End, offset =>
            {
                float x = p.XMin + offset;
                return !indices.Exists(i => all[i].Bbox.Left < x && x < all[i].Bbox.Right);
            });
        }
        else
        {
            if (FindSplitBetweenPeaks(p) is not { } between) return null;
            splitX = between;
        }

        // Without a floor on the resulting column width the recursion sub-splits one
        // body column into slivers at internal whitespace valleys (paragraph
        // indentation, justified trailing gaps, isolated short words), turning a clean
        // column-major emit into a band-chunked stream. A real body column holds at
        // least ~6 characters at 10pt.
        const float minResultWidthPt = 60.0f;
        float leftXMin = float.MaxValue, leftXMax = float.MinValue;
        float rightXMin = float.MaxValue, rightXMax = float.MinValue;
        foreach (int i in indices)
        {
            float l = all[i].Bbox.Left, r = all[i].Bbox.Right;
            if (l < splitX) { leftXMin = MathF.Min(leftXMin, l); leftXMax = MathF.Max(leftXMax, r); }
            else { rightXMin = MathF.Min(rightXMin, l); rightXMax = MathF.Max(rightXMax, r); }
        }
        if (leftXMax - leftXMin < minResultWidthPt || rightXMax - rightXMin < minResultWidthPt) return null;

        var lines = grouped ?? GroupLines(all, indices, bridgeScripts: false);
        var header = new List<int>();
        bool headerInRows = false, headerIsLeadingRow = false;
        var seams = new List<(List<int> Left, List<int> Right)>();
        // Every test below reads the same lines, grouped with the gaps that scripts fill closed.
        var bridged = HasScriptSizedSpans(all, indices) ? GroupLines(all, indices, bridgeScripts: true) : lines;
        if (StraddlingLineCount(all, bridged, splitX) >= MinPeeledFullWidthLines)
        {
            (header, headerInRows) = HeaderBandSpans(all, indices, bridged, splitX);
            var above = new HashSet<int>(header);
            var body = indices.Where(i => !above.Contains(i)).ToList();
            if (header.Count > 0) seams = TopRowColumnSeams(all, GroupLines(all, body, bridgeScripts: true), splitX);
            var seamed = new HashSet<int>(seams.SelectMany(s => s.Left.Concat(s.Right)));
            var unseamed = header.Count == 0 && seamed.Count == 0
                ? bridged
                : GroupLines(all, body.FindAll(i => !seamed.Contains(i)), bridgeScripts: true);
            if (StraddlingLineCount(all, unseamed, splitX) > 0) return null;
        }
        else
        {
            var leading = LeadingCrossingRowSpans(all, bridged, splitX, mergedOnly: !inHeader);
            if (leading.Count > 0)
            {
                var onRight = new HashSet<int>(PartitionLinesAt(all, indices, lines, splitX).Right);
                if (leading.Exists(onRight.Contains))
                {
                    header = leading;
                    headerIsLeadingRow = true;
                }
            }
        }

        var (left, right) = PartitionLinesAt(all, indices, lines, splitX);
        if (seams.Count > 0)
        {
            var onLeft = new HashSet<int>(left);
            foreach (var (leftPiece, rightPiece) in seams)
            {
                onLeft.UnionWith(leftPiece);
                onLeft.ExceptWith(rightPiece);
            }
            (left, right) = SplitBy(indices, onLeft.Contains);
        }
        var peeled = new HashSet<int>(header);
        left.RemoveAll(peeled.Contains);
        right.RemoveAll(peeled.Contains);
        if (left.Count == 0 || right.Count == 0) return null;

        // A 95/5 split is edge dips or stray content, not a column.
        int minSide = Math.Max((left.Count + right.Count) / 10, 2);
        if (left.Count < minSide || right.Count < minSide) return null;

        if (RightSideSitsAboveLeftSide(all, left, right)) return null;
        if (CutsHangingLabelStrip(all, lines, left, right, splitX)) return null;

        // Table-row guard. A genuine gutter is a corridor: the left column's glyphs end
        // before it and the right column's begin after it, so the sides are X-disjoint.
        // A data table's rows start at the left margin but run the full width, so
        // whole rows land in `left` while their right-hand cells land in `right`, and
        // taking the cut shreds the table. Requiring three such rows isolates a real
        // table from a single wide mis-split line, and makes the guard purely
        // subtractive: it only ever rejects a cut, after which the recursion falls back
        // to a row split and reads the table row-major.
        float rightEdgeMax = float.MinValue, maxFont = 0.0f;
        foreach (int i in right)
        {
            rightEdgeMax = MathF.Max(rightEdgeMax, all[i].Bbox.Right);
            maxFont = MathF.Max(maxFont, MathF.Abs(all[i].Bbox.Height));
        }
        // One body em of slack lets a single straddling glyph pass.
        float overlapTol = MathF.Max(maxFont, 10.0f);
        int fullWidthLeftRows = left.Count(i =>
        {
            var s = all[i];
            // core width, not bbox.right, so a real left column's last word is not
            // mistaken for a glyph crossing the gutter.
            float nonWs = Math.Max(1, NonWhitespaceCount(s.Text));
            float approxCharWidth = MathF.Max(s.FontSize * 0.45f, 2.5f);
            return s.Bbox.Left + nonWs * approxCharWidth >= rightEdgeMax - overlapTol;
        });
        if (fullWidthLeftRows >= 3) return null;

        if (CutsLabelValueRows(all, lines, splitX) || CutsNumericTableRows(all, lines, splitX)) return null;

        if (!headerInRows) header = indices.Where(peeled.Contains).ToList();
        return new ColumnCut(header, headerInRows, headerIsLeadingRow, left, right);
    }

    /// <summary>
    /// Where in a valley to cut: its middle, unless something stands there. Then the widest of its emptiest stretches,
    /// nearest the middle, that no span crosses.
    /// </summary>
    internal static float DeepestValleyPoint(float[] density, int start, int end, Func<float, bool> splitIsClear)
    {
        float middle = (start + end) / 2.0f;
        if (start >= end || end > density.Length || end - start <= density.Length * SparseValleyRegionShare) return middle;

        float least = float.PositiveInfinity;
        for (int i = start; i < end; i++) least = MathF.Min(least, density[i]);
        if (density[(int)middle] == least || density[Math.Min((int)MathF.Ceiling(middle), end - 1)] == least) return middle;

        var candidates = new List<(int Length, float Centre)>();
        for (int i = start; i < end;)
        {
            if (density[i] != least) { i++; continue; }
            int from = i;
            while (i < end && density[i] == least) i++;
            candidates.Add((i - from, (from + i) / 2.0f));
        }
        OxSpanCompare.SortStable(candidates, (a, b) => a.Length != b.Length
            ? b.Length.CompareTo(a.Length)
            : OxSpanCompare.SafeFloatCmp(MathF.Abs(a.Centre - middle), MathF.Abs(b.Centre - middle)));
        // Each test reads the whole region, so a valley broken into very many equal stretches keeps its middle.
        foreach (var (_, centre) in candidates.Take(64))
            if (splitIsClear(centre)) return centre;
        return middle;
    }

    /// <summary>The "right column" lies wholly above the left one: two blocks of a page, not two columns.</summary>
    private static bool RightSideSitsAboveLeftSide(IReadOnlyList<OxTextSpan> all, List<int> left, List<int> right) =>
        UnionBboxes(all, right).Top >= UnionBboxes(all, left).Bottom;

    private readonly record struct LineExtent(float Left, float Right, float Y, float Font)
    {
        public bool IsShort => Right - Left < LabelRunMaxEm * Font;
    }

    private static LineExtent ExtentOf(IReadOnlyList<OxTextSpan> all, List<int> line)
    {
        float left = float.MaxValue, right = float.MinValue, y = float.MinValue, font = 0.0f;
        foreach (int i in line)
        {
            left = MathF.Min(left, all[i].Bbox.Left);
            right = MathF.Max(right, all[i].Bbox.Right);
            y = MathF.Max(y, all[i].Bbox.Y);
            font = MathF.Max(font, all[i].FontSize);
        }
        return new LineExtent(left, right, y, font);
    }

    /// <summary>The left side is a strip of labels hanging beside the text they belong to.</summary>
    private static bool CutsHangingLabelStrip(
        IReadOnlyList<OxTextSpan> all, List<List<int>> lines, List<int> left, List<int> right, float splitX)
    {
        var onLeft = new HashSet<int>(left);
        var strip = lines.Where(line => line.Count > 0 && line.TrueForAll(onLeft.Contains)).ToList();
        if (strip.Count == 0) return false;
        var stripExtents = strip.ConvertAll(line => ExtentOf(all, line));
        if (!stripExtents.TrueForAll(e => e.IsShort)) return false;

        string TextOf(List<int> line, string between) => string.Join(between, line.Select(i => all[i].Text));
        var onRight = new HashSet<int>(right);
        var body = lines.Where(line => line.Count > 0 && line.TrueForAll(onRight.Contains)).ToList();
        var bodyExtents = body.ConvertAll(line => ExtentOf(all, line));
        var bodyYs = bodyExtents.ConvertAll(e => e.Y);
        var shortYs = bodyExtents.Where(e => e.IsShort).Select(e => e.Y).ToList();
        OxSpanCompare.SortStable(bodyYs, OxSpanCompare.SafeFloatCmp);
        OxSpanCompare.SortStable(shortYs, OxSpanCompare.SafeFloatCmp);
        static bool HasNear(List<float> ys, float y)
        {
            int at = PartitionPointLess(ys, y - LineYTolerancePt);
            return at < ys.Count && ys[at] <= y + LineYTolerancePt;
        }

        int dataValues = strip.Count(line => IsDecimalValue(TextOf(line, " ")));
        int dataRows = body.Count(line => IsDenseNumericLine(TextOf(line, " ")));
        int cellRows = stripExtents.Count(e => HasNear(shortYs, e.Y));
        if (dataValues * 2 >= strip.Count || dataRows * 2 >= body.Count || cellRows * 2 >= strip.Count
            || strip.Exists(line => IsFormulaOperator(TextOf(line, " "))))
            return false;
        if (bodyExtents.Count(e => e.Left < splitX) >= MinMarginBodyLines) return true;

        if (strip.Count < MinLabelValueRows) return false;
        for (int l = 0; l < strip.Count; l++)
            if (!IsLabelMarker(TextOf(strip[l], "")) || !HasNear(bodyYs, stripExtents[l].Y)) return false;
        return true;
    }

    /// <summary>Neighbouring lines on the two sides share a row, a hair apart, and one of them is short: a form.</summary>
    private static bool CutsLabelValueRows(IReadOnlyList<OxTextSpan> all, List<List<int>> lines, float splitX)
    {
        var extents = lines.ConvertAll(line => ExtentOf(all, line));
        int leftLines = extents.Count(e => e.Right <= splitX);
        int rightLines = extents.Count(e => e.Right > splitX && e.Left >= splitX);
        int pairedRows = 0, shortRows = 0;
        for (int l = 1; l < extents.Count; l++)
        {
            var (a, b) = (extents[l - 1], extents[l]);
            float offset = MathF.Abs(a.Y - b.Y);
            if (a.Right > splitX || b.Left < splitX || offset == 0.0f || offset > LineYTolerancePt) continue;
            pairedRows++;
            if (MathF.Min(a.Right - a.Left, b.Right - b.Left) < LabelRunMaxEm * MathF.Max(a.Font, b.Font)) shortRows++;
        }
        return pairedRows >= MinLabelValueRows && shortRows * 5 >= pairedRows * 3
            && pairedRows * 2 >= Math.Min(leftLines, rightLines);
    }

    /// <summary>Rows with a number on the right and a number or a short label on the left: a table.</summary>
    private static bool CutsNumericTableRows(IReadOnlyList<OxTextSpan> all, List<List<int>> lines, float splitX)
    {
        int pairedRows = 0, numericRows = 0;
        var extents = lines.ConvertAll(line => ExtentOf(all, line));
        for (int l = 1; l < extents.Count; l++)
        {
            var (a, b) = (extents[l - 1], extents[l]);
            if (a.Right > splitX || b.Left < splitX || MathF.Abs(a.Y - b.Y) > LineYTolerancePt) continue;
            pairedRows++;
            if (IsNumericCellRun(all, lines[l]) && (a.IsShort || IsNumericCellRun(all, lines[l - 1]))) numericRows++;
        }
        return numericRows >= MinLabelValueRows && numericRows * 5 >= pairedRows * 3;
    }

    private static bool IsNumericCellRun(IReadOnlyList<OxTextSpan> all, List<int> line)
    {
        bool digit = false;
        foreach (int i in line)
            foreach (char c in all[i].Text)
            {
                if (char.IsAsciiDigit(c)) digit = true;
                else if (!char.IsWhiteSpace(c) && c is not ('.' or ',' or '+' or '-' or '\u2212' or '%' or '(' or ')')) return false;
            }
        return digit;
    }

    /// <summary><c>1</c>, <c>12.</c>, <c>(a)</c>, <c>[7]</c>: one character or up to three digits, enclosed or not.</summary>
    internal static bool IsLabelMarker(string value)
    {
        var text = value.AsSpan().Trim();
        if (text.Length > 1 && text[0] is '[' or '(' && text[^1] is ']' or ')') text = text.Length > 1 ? text[1..^1] : text;
        else if (text.Length > 0 && text[^1] is '.' or ')') text = text[..^1];
        if (text.Length == 1 || (text.Length == 2 && char.IsSurrogatePair(text[0], text[1]))) return !char.IsWhiteSpace(text[0]);
        if (text.Length is not (2 or 3)) return false;
        foreach (char c in text) if (!char.IsAsciiDigit(c)) return false;
        return true;
    }

    /// <summary>Digits with single <c>.</c> or <c>,</c> between them, ending in a digit.</summary>
    internal static bool IsDecimalValue(string text)
    {
        bool separated = false;
        char previous = '\0';
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c)) continue;
            if (c is '.' or ',')
            {
                if (previous is '.' or ',') return false;
                separated = true;
            }
            else if (!char.IsAsciiDigit(c)) return false;
            previous = c;
        }
        return separated && char.IsAsciiDigit(previous);
    }

    private static bool IsDenseNumericLine(string text)
    {
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return words.Length >= 2 && words.Count(word => word.Any(char.IsAsciiDigit)) * 2 > words.Length;
    }

    private static bool IsFormulaOperator(string text) =>
        text.AsSpan().IndexOfAny("∑∏∫∮") >= 0
        || (text.Contains("lim", StringComparison.Ordinal)
            && text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Any(word => word.StartsWith("lim", StringComparison.Ordinal) && (word.Length == 3 || !char.IsLetter(word[3]))));

    /// <summary>
    /// The region cut into bands where two or more lines in a row run its full width: those lines are read where they
    /// stand and only what lies between them may be split into columns.
    /// </summary>
    private static List<List<int>>? PeelFullWidthLineBands(
        IReadOnlyList<OxTextSpan> all, List<int> indices, List<List<int>> lines)
    {
        if (lines.Count < MinPeeledFullWidthLines) return null;
        var region = ExtentOf(all, indices);
        float width = region.Right - region.Left;
        if (!(float.IsFinite(width) && width > 0.0f)) return null;

        var full = lines.ConvertAll(line =>
        {
            var e = ExtentOf(all, line);
            return (e.Right - e.Left) / width >= FullWidthLineFraction;
        });
        var bands = new List<List<int>>();
        var normal = new List<int>();
        bool peeled = false;
        for (int l = 0; l < lines.Count;)
        {
            int start = l;
            while (l < lines.Count && full[l]) l++;
            if (l - start >= MinPeeledFullWidthLines)
            {
                if (normal.Count > 0) { bands.Add(normal); normal = new List<int>(); }
                bands.Add(lines.GetRange(start, l - start).SelectMany(line => line).ToList());
                peeled = true;
                continue;
            }
            if (l == start) l++;
            for (int k = start; k < l; k++) normal.AddRange(lines[k]);
        }
        if (normal.Count > 0) bands.Add(normal);
        return peeled && bands.Count >= 2 ? bands : null;
    }

    /// <summary>
    /// A multi-line title that the cut put on the right although it reaches over both columns. It is read first.
    /// </summary>
    private static List<int> MergedTitleOverColumns(
        IReadOnlyList<OxTextSpan> all, List<int> indices, List<int> left, List<int> right)
    {
        var none = new List<int>();
        // Only a box holding several lines can be one, and most regions have none.
        if (!right.Exists(i => IsMergedLines(all[i]))) return none;
        var lines = GroupLines(all, indices, bridgeScripts: true);
        var rows = RowsTopDown(all, lines);
        if (rows.Count < 2) return none;
        var row = rows[0].Lines.SelectMany(l => lines[l]).ToList();
        var onRight = new HashSet<int>(right);
        if (!row.TrueForAll(onRight.Contains)) return none;

        var inRow = new HashSet<int>(row);
        float rightStart = float.MaxValue;
        foreach (var line in lines)
        {
            var order = new List<int>(line);
            SortByLeft(all, order);
            float runRight = float.MinValue;
            foreach (int i in order)
            {
                var s = all[i];
                bool starts = s.Bbox.Left - runRight >= ColumnSeamMinGapEm * s.FontSize;
                if (starts && onRight.Contains(i) && !inRow.Contains(i)) rightStart = MathF.Min(rightStart, s.Bbox.Left);
                runRight = MathF.Max(runRight, s.Bbox.Right);
            }
        }
        float leftEnd = float.MinValue;
        foreach (int i in left)
            if (all[i].Bbox.Right <= rightStart) leftEnd = MathF.Max(leftEnd, all[i].Bbox.Right);
        if (leftEnd == float.MinValue || rightStart == float.MaxValue) return none;
        if (!row.Exists(i => IsMergedLines(all[i]) && all[i].Bbox.Left < rightStart && all[i].Bbox.Right > leftEnd)) return none;
        SortByLeft(all, row);
        return row;
    }

    // ── layout/column_tail.rs ───────────────────────────────────────────────────

    // How far past the column's largest line step, in ems of the last line, the step down to it must be.
    private const float ColumnSetTailExtraStepEm = 0.25f;

    private readonly record struct ColumnLine(float Y, float Size, bool LeftInk, bool RightInk);

    private static ColumnLine? ColumnLineOf(IReadOnlyList<OxTextSpan> all, List<int> line, float splitX)
    {
        bool leftInk = false, rightInk = false;
        float size = 0.0f;
        foreach (int i in line)
        {
            var s = all[i];
            float own = float.IsFinite(s.FontSize) && s.FontSize > 0.0f ? s.FontSize : s.Bbox.Height;
            if (float.IsFinite(own)) size = MathF.Max(size, own);
            if (string.IsNullOrWhiteSpace(s.Text)) continue;
            if (s.Bbox.Left < splitX) leftInk = true;
            else rightInk = true;
        }
        return leftInk || rightInk ? new ColumnLine(all[line[0]].Bbox.Y, size, leftInk, rightInk) : null;
    }

    /// <summary>The lowest line when it is set apart below both columns: a note, read after them.</summary>
    private static (List<int> Above, List<int> Tail)? SplitColumnSetTail(
        IReadOnlyList<OxTextSpan> all, List<int> indices, float gutterX)
    {
        var lines = GroupLines(all, indices, bridgeScripts: false);
        if (lines.Count == 0 || ColumnLineOf(all, lines[^1], gutterX) is not { } tail) return null;
        var above = new List<ColumnLine>(lines.Count);
        for (int l = 0; l + 1 < lines.Count; l++)
            if (ColumnLineOf(all, lines[l], gutterX) is { } line) above.Add(line);
        return ClosesColumnSet(above, tail)
            ? (lines.GetRange(0, lines.Count - 1).SelectMany(line => line).ToList(), lines[^1])
            : null;
    }

    private static bool ClosesColumnSet(List<ColumnLine> above, ColumnLine tail)
    {
        if (tail.LeftInk == tail.RightInk) return false;
        bool left = tail.LeftInk;
        float otherTop = float.NegativeInfinity;
        foreach (var line in above)
        {
            // A line that is not above the tail, or cannot be ordered, is no evidence that the columns ended.
            if (!(line.Y > tail.Y)) return false;
            if (left ? line.RightInk : line.LeftInk) otherTop = MathF.Max(otherTop, line.Y);
        }
        if (float.IsNegativeInfinity(otherTop)) return false;

        int count = 0;
        float previous = 0.0f, largest = float.NegativeInfinity;
        foreach (var line in above)
        {
            // A title over both columns is not one of the column's steps.
            if (!(left ? line.LeftInk : line.RightInk) || !(line.Y <= otherTop + line.Size)) continue;
            if (count++ > 0) largest = MathF.Max(largest, previous - line.Y);
            previous = line.Y;
        }
        float step = previous - tail.Y;
        return count >= 2 && tail.Size > 0.0f && float.IsFinite(step) && step > largest + ColumnSetTailExtraStepEm * tail.Size;
    }
}
