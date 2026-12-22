namespace XRay.Content.Internal.Pdf;

/// <summary>
/// A full page of two-column text: finds the gutter from the lines that agree on one, cuts the page
/// into bands at the lines that cross it, and reads each band left column first.
/// Ported from <c>reorder_dense_two_column_page</c> and the functions it calls
/// (<c>xberg/src/pdf/native/text.rs</c>; the lines and the column tail from
/// <c>xberg-native-pdf/src/layout/column_tail.rs</c>). Upstream's recovery of a split on sheared text
/// is not ported: this port's spans do not carry the shear.
/// </summary>
internal static partial class PdfColumnReorder
{
    private const double MinContentWidthPts = 200.0;
    private const double MinGutterFraction = 0.02;
    private const double MinGutterPts = 10.0;
    private const double MaxGutterFraction = 0.25;
    private const int MinSpansPerSide = 6;
    /// <summary>Independent lines that must agree on a gutter before it is trusted.</summary>
    private const int MinSplitLines = MinSpansPerSide;
    private const double MaxLabelWidthFraction = 0.06;
    private const double AlignTolerancePts = 1.0;
    private const int MaxSnapPasses = 4;
    /// <summary>A column ends at the gutter; a run this wide belongs to none.</summary>
    private const double FurnitureFraction = 0.55;
    private const double MaxRedirectFraction = 0.25;
    private const int MaxGutterCrossingLines = 1;
    private const double MaxOutOfBandDisagreement = 0.08;
    private const double MaxRowPairing = 0.5;
    private const double MinPanelValueFraction = 0.8;
    private const double MaxPanelLabelFraction = 0.2;
    private const int MinPanelSplitColumns = 4;
    private const int MinColumnsPerPanel = 2;
    private const double MinGridAlignment = 0.4;
    private const int MinGridRowGaps = 4;
    private const int MinGridColumns = 2;
    private const int MinTableRowGaps = 2;
    private const int MinAlignedNarrowLines = 3;
    private const double MinNarrowColumnFraction = 0.35;
    private const double StoryBreakEm = 4.0;
    private const double StoryEdgeEm = 2.0;
    private const int MinNumericRowsAtSplit = 3;
    private const double MaxLabelCellEm = 8.0;
    private const double LineYTolerancePts = 0.5;
    private const double ColumnTailExtraStepEm = 0.25;
    /// <summary>The XY cut splits a corridor this wide by itself (<c>DEFAULT_MIN_VALLEY_WIDTH</c>).</summary>
    private const double XyCutMinValleyPts = 15.0;

    /// <summary>One visual line: span indices in left-to-right order.</summary>
    private sealed class SpanLine : List<int> { }

    private static double MinGutter(double pageWidth) => Math.Max(pageWidth * MinGutterFraction, MinGutterPts);

    private static bool HasInk(TextSpan span) => !string.IsNullOrWhiteSpace(span.Text);

    public static bool ReorderDenseTwoColumnPage(List<TextSpan> spans, double pageWidth)
    {
        if (spans.Count < 2) return false;
        double contentLeft = spans.Min(s => s.X), contentRight = spans.Max(s => s.X + s.Width);
        if (!(contentRight - contentLeft >= MinContentWidthPts)) return false;

        var lines = GroupIntoLines(spans, Enumerable.Range(0, spans.Count).ToList());
        if (DetectSplitX(spans, lines, pageWidth) is not { } detected) return false;
        double splitX = SnapLeftOfHangingLabels(spans, lines, pageWidth, detected);
        splitX = RedirectOutOfContent(spans, lines, pageWidth, splitX);
        if (SeparatesNumericCells(spans, lines, splitX)) return false;
        if (EmitBandOrder(spans, BuildBands(spans, lines, splitX), splitX) is not { } order) return false;

        var reordered = order.ConvertAll(i => spans[i]);
        for (int i = 0; i < spans.Count; i++) spans[i] = reordered[i];
        return true;
    }

    // ── lines ───────────────────────────────────────────────────────────────────

    /// <summary>
    /// The spans' visual lines, top to bottom. A line is anchored on its topmost span, so drift
    /// across many spans never chains two lines together.
    /// </summary>
    private static List<SpanLine> GroupIntoLines(List<TextSpan> spans, List<int> indices)
    {
        var order = indices.OrderByDescending(i => spans[i].Y).ThenBy(i => spans[i].X).ToList();
        var lines = new List<SpanLine>();
        double anchor = double.NaN;
        foreach (int index in order)
        {
            double y = spans[index].Y;
            if (lines.Count == 0 || Math.Abs(anchor - y) > LineYTolerancePts)
            {
                anchor = y;
                lines.Add(new SpanLine());
            }
            lines[^1].Add(index);
        }
        foreach (var line in lines)
        {
            var sorted = line.OrderBy(i => spans[i].X).ToList();
            line.Clear();
            line.AddRange(sorted);
        }
        return lines;
    }

    private static bool HasInk(List<TextSpan> spans, SpanLine line) => line.Exists(i => HasInk(spans[i]));

    private static bool HasWidthFurniture(List<TextSpan> spans, SpanLine line, double width) =>
        line.Exists(i => spans[i].Width >= width);

    /// <summary>The gaps between a line's inked runs that are at least <paramref name="minGutter"/> wide.</summary>
    private static List<(double Left, double Right)> InkGaps(List<TextSpan> spans, SpanLine line, double minGutter)
    {
        var gaps = new List<(double, double)>();
        double running = double.NaN;
        foreach (int index in line)
        {
            if (!HasInk(spans[index])) continue;
            if (spans[index].Left - running >= minGutter) gaps.Add((running, spans[index].Left));
            running = double.IsNaN(running) ? spans[index].Right : Math.Max(running, spans[index].Right);
        }
        return gaps;
    }

    private static bool IsGridRow(List<TextSpan> spans, SpanLine line, double minGutter) =>
        InkGaps(spans, line, minGutter).Count >= MinGridRowGaps;

    private static bool HasInternalGapAt(List<TextSpan> spans, SpanLine line, double minGutter, double x)
    {
        var gaps = InkGaps(spans, line, minGutter);
        return gaps.Count >= MinTableRowGaps && gaps.Exists(g => x >= g.Left && x <= g.Right);
    }

    private static bool Crosses(List<TextSpan> spans, SpanLine line, double x) =>
        line.Exists(i => HasInk(spans[i]) && spans[i].Left < x && spans[i].Right > x);

    private static (double Left, double Right)? WidestGap(List<TextSpan> spans, SpanLine line)
    {
        (double Left, double Right)? widest = null;
        double running = spans[line[0]].Right;
        foreach (int index in line.Skip(1))
        {
            double left = spans[index].Left;
            if (widest is not { } w || left - running > w.Right - w.Left) widest = (running, left);
            running = Math.Max(running, spans[index].Right);
        }
        return widest;
    }

    // ── the gutter ──────────────────────────────────────────────────────────────

    /// <summary>
    /// The median of the gutters the lines vote for. A row of a grid does not vote, nor does a line
    /// whose gap lies between two of the grid's columns, so a table does not move the split.
    /// </summary>
    private static double? DetectSplitX(List<TextSpan> spans, List<SpanLine> lines, double pageWidth)
    {
        double minGutter = MinGutter(pageWidth), maxGutter = pageWidth * MaxGutterFraction;
        double furniture = pageWidth * FurnitureFraction;
        var voting = lines.FindAll(l => !HasWidthFurniture(spans, l, furniture) && HasInk(spans, l));
        var gridRows = voting.FindAll(l => IsGridRow(spans, l, minGutter));
        var columns = StrongColumnEdges(spans, gridRows);
        bool IsCellGap(SpanLine line, double x) => columns.Count >= MinGridColumns
            && x > columns[0] && x < columns[^1] && FollowsGrid(spans, line, columns);

        var votes = new List<double>();
        var narrow = new List<(double Left, double Right)>();
        foreach (var line in voting)
        {
            if (IsGridRow(spans, line, minGutter) || WidestGap(spans, line) is not { } gap) continue;
            double width = gap.Right - gap.Left, middle = (gap.Left + gap.Right) / 2.0;
            if (!(width > 0) || IsCellGap(line, middle)) continue;
            if (width >= minGutter && width <= maxGutter) votes.Add(middle);
            // Justified columns can leave less than the least gutter; there the lines must agree on
            // both of its edges.
            else if (width >= MinGutterPts && width < minGutter
                     && gap.Left - spans[line[0]].Left >= pageWidth * MinNarrowColumnFraction) narrow.Add(gap);
        }
        votes.AddRange(AlignedNarrowVotes(narrow));
        if (votes.Count < MinSplitLines) return SoleWhitespaceGutter(spans, lines, pageWidth);

        votes.Sort();
        int mid = votes.Count / 2;
        double median = votes.Count % 2 == 0 ? (votes[mid - 1] + votes[mid]) / 2.0 : votes[mid];
        double reach = pageWidth * MaxRedirectFraction;
        return votes.Count(v => Math.Abs(v - median) <= reach) < MinSplitLines
            ? SoleWhitespaceGutter(spans, lines, pageWidth)
            : median;
    }

    private static IEnumerable<double> AlignedNarrowVotes(List<(double Left, double Right)> gaps)
    {
        gaps.Sort();
        int from = 0;
        for (int i = 0; i < gaps.Count; i++)
        {
            Cancel.Every(i, 0xFF);
            while (gaps[i].Left - gaps[from].Left > AlignTolerancePts) from++;
            int aligned = 0;
            for (int j = from; j < gaps.Count && gaps[j].Left - gaps[i].Left <= AlignTolerancePts
                               && aligned < MinAlignedNarrowLines; j++)
                if (Math.Abs(gaps[j].Right - gaps[i].Right) <= AlignTolerancePts) aligned++;
            if (aligned >= MinAlignedNarrowLines) yield return (gaps[i].Left + gaps[i].Right) / 2.0;
        }
    }

    /// <summary>
    /// A page with too few voting lines still has a gutter when one corridor alone is empty from top
    /// to bottom and both sides of it are columns; failing that, when its lower half has one.
    /// </summary>
    private static double? SoleWhitespaceGutter(List<TextSpan> spans, List<SpanLine> lines, double pageWidth)
    {
        double minGutter = MinGutter(pageWidth), maxGutter = pageWidth * MaxGutterFraction;
        double labelWidth = pageWidth * MaxLabelWidthFraction;
        List<(double Left, double Right)> Qualifying(List<SpanLine> within, double furniture) =>
            Corridors(spans, within, furniture, minGutter, 0).FindAll(c =>
            {
                double middle = (c.Left + c.Right) / 2.0;
                return c.Right - c.Left <= maxGutter
                    && BothSidesFillRows(spans, within, double.PositiveInfinity, middle)
                    && !IsHangingLabelIndent(spans, within, labelWidth, c)
                    && BothSidesAreColumns(spans, within, double.PositiveInfinity, middle);
            });
        List<(double Left, double Right)> Of(List<SpanLine> within) =>
            Qualifying(within, double.PositiveInfinity) is { Count: > 0 } all
                ? all : Qualifying(within, pageWidth * FurnitureFraction);

        var corridors = Of(lines);
        if (corridors.Count == 1)
        {
            var (left, right) = corridors[0];
            return right - left < XyCutMinValleyPts ? (left + right) / 2.0 : null;
        }
        if (corridors.Count > 0) return null;
        var lower = Of(lines.GetRange(lines.Count / 2, lines.Count - lines.Count / 2));
        return lower.Count == 1 ? (lower[0].Left + lower[0].Right) / 2.0 : null;
    }

    /// <summary>A list's markers hang left of the right column's text; the split belongs left of them.</summary>
    private static double SnapLeftOfHangingLabels(
        List<TextSpan> spans, List<SpanLine> lines, double pageWidth, double splitX)
    {
        double maxWidth = pageWidth * MaxLabelWidthFraction, minGutter = MinGutter(pageWidth);
        var candidates = lines.FindAll(l => !IsGridRow(spans, l, minGutter));
        for (int pass = 0; pass < MaxSnapPasses; pass++)
        {
            var edges = new List<double>();
            foreach (var line in candidates)
            {
                int label = line.FindIndex(i => spans[i].Width > 0 && spans[i].Width <= maxWidth
                    && spans[i].Left < splitX && spans[i].Right > splitX);
                if (label >= 0) edges.Add(spans[line[label]].Left);
            }
            if (FirstAligned(edges) is not { } left) break;
            splitX = left;
        }
        return splitX;
    }

    private static double? FirstAligned(List<double> edges)
    {
        edges.Sort();
        for (int i = 0; i + MinSplitLines <= edges.Count; i++)
            if (edges[i + MinSplitLines - 1] - edges[i] <= AlignTolerancePts) return edges[i];
        return null;
    }

    /// <summary>
    /// The split, moved into a corridor of its own when it runs through text or through a gap inside
    /// a table's rows.
    /// </summary>
    private static double RedirectOutOfContent(
        List<TextSpan> spans, List<SpanLine> lines, double pageWidth, double splitX)
    {
        double furniture = pageWidth * FurnitureFraction, minGutter = MinGutter(pageWidth);
        splitX = SlideAlongGutter(spans, lines, furniture, minGutter, splitX);
        double split = splitX;
        var body = lines.FindAll(l => !HasWidthFurniture(spans, l, furniture));
        bool insideTableGap = body.Count(l => HasInternalGapAt(spans, l, minGutter, split)) >= MinSplitLines;
        if (!insideTableGap && !spans.Exists(s => s.Left < split && s.Right > split)) return split;

        var band = BandAroundTableGap(spans, lines, furniture, minGutter, split);
        if (band is not null)
        {
            var inBand = new HashSet<SpanLine>(band, ReferenceEqualityComparer.Instance);
            int outside = 0, disagreeing = 0;
            foreach (var line in body)
            {
                if (inBand.Contains(line)) continue;
                outside++;
                if (Crosses(spans, line, split) || HasInternalGapAt(spans, line, minGutter, split)) disagreeing++;
            }
            if (outside >= MinSplitLines && disagreeing < MinSplitLines
                && disagreeing <= outside * MaxOutOfBandDisagreement) return split;
        }

        var search = band ?? lines;
        double labelWidth = pageWidth * MaxLabelWidthFraction;
        double? WidestWithinReach(int crossings, bool fillsRows)
        {
            (double Left, double Right)? widest = null;
            foreach (var c in Corridors(spans, search, furniture, minGutter, crossings))
            {
                double middle = (c.Left + c.Right) / 2.0;
                if (widest is { } w && c.Right - c.Left < w.Right - w.Left) continue;
                if ((!fillsRows || BothSidesFillRows(spans, search, furniture, middle))
                    && !IsHangingLabelIndent(spans, search, labelWidth, c)
                    && BothSidesAreColumns(spans, search, furniture, middle)) widest = c;
            }
            return widest is { } found && Math.Abs((found.Left + found.Right) / 2.0 - split) <= pageWidth * MaxRedirectFraction
                ? (found.Left + found.Right) / 2.0
                : null;
        }

        if (WidestWithinReach(0, fillsRows: true) is { } empty) return empty;
        int crossing = search.Count(l => !HasWidthFurniture(spans, l, furniture) && Crosses(spans, l, split));
        if (crossing < MinSplitLines && !insideTableGap) return split;
        return WidestWithinReach(MaxGutterCrossingLines, fillsRows: false) ?? split;
    }

    /// <summary>
    /// Moves the split to where the fewest lines cross it, within the gap that every line with a gap
    /// there shares.
    /// </summary>
    private static double SlideAlongGutter(
        List<TextSpan> spans, List<SpanLine> lines, double furniture, double minGutter, double splitX)
    {
        var body = lines.FindAll(l => !HasWidthFurniture(spans, l, furniture));
        int now = body.Count(l => Crosses(spans, l, splitX));
        if (now == 0) return splitX;
        double low = double.NegativeInfinity, high = double.PositiveInfinity;
        int holding = 0;
        foreach (var line in body)
            foreach (var gap in InkGaps(spans, line, minGutter))
                if (splitX >= gap.Left && splitX <= gap.Right)
                {
                    holding++;
                    low = Math.Max(low, gap.Left);
                    high = Math.Min(high, gap.Right);
                    break;
                }
        if (holding < MinSplitLines || !(high > low)) return splitX;

        var (edges, crossings) = Occupancy(spans, body, low, high);
        (int Count, double Width, double Middle)? best = null;
        for (int i = 0; i + 1 < edges.Count; i++)
        {
            double width = edges[i + 1] - edges[i];
            if (best is not { } b || crossings[i] < b.Count || (crossings[i] == b.Count && width > b.Width))
                best = (crossings[i], width, (edges[i] + edges[i + 1]) / 2.0);
        }
        return best is { } found && found.Count < now ? found.Middle : splitX;
    }

    /// <summary>
    /// The page's vertical edges between two limits, and for each interval between neighbours how
    /// many lines have ink across it.
    /// </summary>
    private static (List<double> Edges, int[] Crossings) Occupancy(
        List<TextSpan> spans, List<SpanLine> lines, double low = double.NegativeInfinity, double high = double.PositiveInfinity)
    {
        var edges = new List<double>();
        foreach (var line in lines)
            foreach (int index in line)
            {
                var span = spans[index];
                if (!HasInk(span) || !double.IsFinite(span.Left) || !double.IsFinite(span.Right)) continue;
                if (span.Left > low && span.Left < high) edges.Add(span.Left);
                if (span.Right > low && span.Right < high) edges.Add(span.Right);
            }
        if (double.IsFinite(low)) edges.Add(low);
        if (double.IsFinite(high)) edges.Add(high);
        edges.Sort();
        int kept = 0;
        for (int i = 0; i < edges.Count; i++) if (i == 0 || edges[i] != edges[kept - 1]) edges[kept++] = edges[i];
        edges.RemoveRange(kept, edges.Count - kept);
        if (edges.Count < 2) return (edges, []);

        int At(double x) => edges.BinarySearch(x) is var at && at < 0 ? ~at : at;
        var change = new int[edges.Count + 1];
        foreach (var line in lines)
        {
            // Overlapping runs of one line count once: a line's runs are in order of their left edge.
            int covered = 0;
            foreach (int index in line)
            {
                var span = spans[index];
                if (!HasInk(span) || !double.IsFinite(span.Left) || !double.IsFinite(span.Right)) continue;
                int from = Math.Max(At(Math.Clamp(span.Left, edges[0], edges[^1])), covered);
                int to = At(Math.Clamp(span.Right, edges[0], edges[^1]));
                if (to <= from) continue;
                change[from]++;
                change[to]--;
                covered = to;
            }
        }
        var crossings = new int[edges.Count - 1];
        for (int i = 0, running = 0; i < crossings.Length; i++) crossings[i] = running += change[i];
        return (edges, crossings);
    }

    /// <summary>Vertical strips at least a gutter wide that no more than <paramref name="maxCrossings"/> lines cross.</summary>
    private static List<(double Left, double Right)> Corridors(
        List<TextSpan> spans, List<SpanLine> lines, double furniture, double minGutter, int maxCrossings)
    {
        var (edges, crossings) = Occupancy(spans, lines.FindAll(l => !HasWidthFurniture(spans, l, furniture)));
        var corridors = new List<(double, double)>();
        int open = -1;
        for (int i = 0; i <= crossings.Length; i++)
        {
            if (i < crossings.Length && crossings[i] <= maxCrossings) { if (open < 0) open = i; continue; }
            if (open >= 0 && edges[i] - edges[open] >= minGutter) corridors.Add((edges[open], edges[i]));
            open = -1;
        }
        return corridors;
    }

    /// <summary>
    /// The lines of the band where the split runs through the most table rows, or null when it runs
    /// through too few of any.
    /// </summary>
    private static List<SpanLine>? BandAroundTableGap(
        List<TextSpan> spans, List<SpanLine> lines, double furniture, double minGutter, double splitX)
    {
        List<SpanLine> best = new(), current = new();
        int bestRows = 0, rows = 0;
        void Close()
        {
            if (rows >= bestRows) (best, bestRows) = (current, rows);
        }
        foreach (var line in lines)
        {
            current.Add(line);
            if (IsBoundary(spans, line, furniture, splitX))
            {
                Close();
                (current, rows) = (new List<SpanLine> { line }, 0);
            }
            else if (HasInternalGapAt(spans, line, minGutter, splitX)) rows++;
        }
        Close();
        return bestRows >= MinSplitLines ? best : null;
    }

    private static bool BothSidesAreColumns(List<TextSpan> spans, List<SpanLine> lines, double furniture, double x)
    {
        var indices = lines.Where(l => !HasWidthFurniture(spans, l, furniture))
            .SelectMany(l => l).Where(i => HasInk(spans[i])).ToList();
        bool left = IsColumn(spans, indices.FindAll(i => spans[i].X < x));
        bool right = IsColumn(spans, indices.FindAll(i => !(spans[i].X < x)));
        return left && right || (left || right) && RowPairing(spans, indices, x) <= MaxRowPairing;
    }

    private static bool IsColumn(List<TextSpan> spans, List<int> region) =>
        PdfRegionClassifier.Classify(spans, region).IsReorderableColumn();

    private static bool BothSidesFillRows(List<TextSpan> spans, List<SpanLine> lines, double furniture, double x)
    {
        int left = 0, right = 0;
        foreach (var line in lines)
        {
            if (HasWidthFurniture(spans, line, furniture)) continue;
            if (line.Exists(i => HasInk(spans[i]) && spans[i].X < x)) left++;
            if (line.Exists(i => HasInk(spans[i]) && !(spans[i].X < x))) right++;
        }
        return left >= MinSpansPerSide && right >= MinSpansPerSide;
    }

    /// <summary>The space between a list's markers and its text is no gutter.</summary>
    private static bool IsHangingLabelIndent(
        List<TextSpan> spans, List<SpanLine> lines, double maxLabelWidth, (double Left, double Right) corridor)
    {
        var edges = new List<double>();
        foreach (var line in lines)
        {
            if (!line.Exists(i => HasInk(spans[i]) && spans[i].Left >= corridor.Right)) continue;
            int label = line.FindIndex(i => spans[i].Width > 0 && spans[i].Width <= maxLabelWidth
                && spans[i].Right <= corridor.Left + AlignTolerancePts && spans[i].Right >= corridor.Left - maxLabelWidth);
            if (label >= 0) edges.Add(spans[line[label]].Left);
        }
        return FirstAligned(edges) is not null;
    }

    /// <summary>The share of the visual rows that have ink on both sides of <paramref name="splitX"/>.</summary>
    internal static double RowPairing(List<TextSpan> spans, List<int> band, double splitX)
    {
        var rows = GroupIntoLines(spans, band);
        if (rows.Count == 0) return 0.0;
        int paired = rows.Count(row => row.Exists(i => HasInk(spans[i]) && spans[i].X < splitX)
            && row.Exists(i => HasInk(spans[i]) && !(spans[i].X < splitX)));
        return (double)paired / rows.Count;
    }

    // ── tables ──────────────────────────────────────────────────────────────────

    private static bool IsTableNumber(string text)
    {
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return words.Length > 0 && words.All(word =>
        {
            string bare = word.Trim('(', ')', '[', ']', '%', '+', '\u00B1').Replace(",", "").Replace('\u2212', '-');
            return bare.Any(char.IsAsciiDigit)
                && double.TryParse(bare, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out _);
        });
    }

    /// <summary>Whether the split lies between a numeric table's value cells.</summary>
    private static bool SeparatesNumericCells(List<TextSpan> spans, List<SpanLine> lines, double splitX)
    {
        int paired = 0, numeric = 0;
        foreach (var line in lines)
        {
            TextSpan? left = null, right = null;
            bool crossed = false;
            foreach (int index in line)
            {
                var span = spans[index];
                if (!HasInk(span)) continue;
                if (span.Right <= splitX) left = left is null || span.Right > left.Right ? span : left;
                else if (span.Left >= splitX) right = right is null || span.Left < right.Left ? span : right;
                else crossed = true;
            }
            if (crossed || left is null || right is null) continue;
            paired++;
            if ((IsTableNumber(left.Text) || left.Width < MaxLabelCellEm * left.FontSize) && IsTableNumber(right.Text))
                numeric++;
        }
        return numeric >= MinNumericRowsAtSplit && numeric * 5 >= paired * 3;
    }

    /// <summary>Left edges that enough rows share.</summary>
    private static List<double> StrongColumnEdges(List<TextSpan> spans, List<SpanLine> rows)
    {
        var edges = new List<(double Left, int Row)>();
        for (int row = 0; row < rows.Count; row++)
            foreach (int index in rows[row]) edges.Add((spans[index].Left, row));
        edges.Sort();
        var columns = new List<double>();
        for (int start = 0; start < edges.Count;)
        {
            int end = start;
            var supporting = new HashSet<int>();
            while (end < edges.Count && !(edges[end].Left - edges[start].Left > AlignTolerancePts))
                supporting.Add(edges[end++].Row);
            if (supporting.Count >= MinSplitLines) columns.Add(edges[start].Left);
            start = end;
        }
        return columns;
    }

    private static int ColumnIndex(List<double> columns, double x) =>
        columns.FindLastIndex(column => x >= column - AlignTolerancePts);

    private static bool FollowsGrid(List<TextSpan> spans, SpanLine row, List<double> columns) =>
        row.Count > 0 && row.Count(i => columns.Exists(c => Math.Abs(spans[i].Left - c) <= AlignTolerancePts))
            >= MinGridAlignment * row.Count;

    /// <summary>
    /// The two halves of a grid set side by side (label and value columns, twice) one after the
    /// other, each row by row.
    /// </summary>
    private static List<int> OrderByPanels(List<TextSpan> spans, List<int> region)
    {
        var rows = GroupIntoLines(spans, region);
        var columns = StrongColumnEdges(spans, rows);
        if (columns.Count < MinPanelSplitColumns) return region;

        var totals = new int[columns.Count];
        var numeric = new int[columns.Count];
        foreach (int index in rows.SelectMany(r => r))
        {
            int column = ColumnIndex(columns, spans[index].Left);
            if (column < 0) continue;
            totals[column]++;
            string text = spans[index].Text.Trim();
            if (text.Length > 0 && text.All(c => char.IsAsciiDigit(c) || c is '.' or ',' or '%')) numeric[column]++;
        }
        var boundaries = new List<int>();
        for (int column = 0; column + 1 < columns.Count; column++)
            if (totals[column] > 0 && totals[column + 1] > 0
                && numeric[column] >= MinPanelValueFraction * totals[column]
                && numeric[column + 1] <= MaxPanelLabelFraction * totals[column + 1]) boundaries.Add(column + 1);
        if (boundaries.Count == 0) return region;
        int panelStart = 0;
        foreach (int boundary in boundaries.Append(columns.Count))
        {
            if (boundary - panelStart < MinColumnsPerPanel) return region;
            panelStart = boundary;
        }

        int leading = rows.FindIndex(row => FollowsGrid(spans, row, columns));
        if (leading < 0) leading = rows.Count;
        if (rows.FindIndex(leading, row => !FollowsGrid(spans, row, columns)) >= 0) return region;
        var ordered = rows.Take(leading).SelectMany(r => r).ToList();
        ordered.AddRange(rows.Skip(leading).SelectMany(r => r)
            .OrderBy(i => ColumnIndex(columns, spans[i].Left) is var column && column < 0
                ? 0 : boundaries.Count(b => column >= b)));
        return ordered;
    }

    // ── bands ───────────────────────────────────────────────────────────────────

    private readonly record struct Band(List<int> Indices, bool IsBoundary);

    /// <summary>A line that belongs to neither column: too wide for one, or crossing the gutter.</summary>
    private static bool IsBoundary(List<TextSpan> spans, SpanLine line, double furniture, double splitX) =>
        line.Exists(i => spans[i].Width >= furniture || (spans[i].Left < splitX && spans[i].Right > splitX));

    /// <summary>
    /// The page's bands: columns between the lines that cross the gutter, and one below the other
    /// where both columns stop and start again further down (two stories on one page).
    /// </summary>
    private static List<Band> BuildBands(List<TextSpan> spans, List<SpanLine> lines, double splitX)
    {
        // Whether another inked line follows before the next line that crosses the gutter.
        var followed = new bool[lines.Count];
        bool ink = false;
        for (int i = lines.Count - 1; i >= 0; i--)
        {
            followed[i] = ink;
            ink = !IsBoundary(spans, lines[i], double.PositiveInfinity, splitX) && (ink || HasInk(spans, lines[i]));
        }

        var bands = new List<Band>();
        var current = new List<int>();
        int lastInked = -1, bandStart = 0;
        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            bool inked = HasInk(spans, line);
            if (IsBoundary(spans, line, double.PositiveInfinity, splitX)
                || (inked && !followed[i] && ClosesColumnSet(spans, lines.GetRange(bandStart, i - bandStart), line, splitX)))
            {
                if (current.Count > 0) bands.Add(new Band(current, false));
                current = new List<int>();
                bandStart = i + 1;
                bands.Add(new Band(line, true));
            }
            else
            {
                if (inked && lastInked >= 0 && OpensStory(spans, lines, lastInked, i, splitX)
                    && CanReorderAlone(spans, current, splitX))
                {
                    bands.Add(new Band(current, false));
                    current = new List<int>();
                    bandStart = i;
                }
                current.AddRange(line);
            }
            if (inked) lastInked = i;
        }
        if (current.Count > 0) bands.Add(new Band(current, false));

        // A story too short to be read by columns on its own goes with the one above it.
        var merged = new List<Band>(bands.Count);
        foreach (var band in bands)
        {
            if (!band.IsBoundary && merged.Count > 0 && !merged[^1].IsBoundary
                && !CanReorderAlone(spans, band.Indices, splitX)) merged[^1].Indices.AddRange(band.Indices);
            else merged.Add(band);
        }
        return merged;
    }

    private static double TypeSize(List<TextSpan> spans, SpanLine line)
    {
        double size = 0;
        foreach (int index in line)
        {
            double own = double.IsFinite(spans[index].FontSize) && spans[index].FontSize > 0
                ? spans[index].FontSize : spans[index].Height;
            if (double.IsFinite(own)) size = Math.Max(size, own);
        }
        return size;
    }

    private static (bool Left, bool Right) InkSides(List<TextSpan> spans, SpanLine line, double splitX) =>
        (line.Exists(i => HasInk(spans[i]) && spans[i].X < splitX),
         line.Exists(i => HasInk(spans[i]) && !(spans[i].X < splitX)));

    /// <summary>
    /// A last line in one column alone that stands further below it than its lines stand apart
    /// (a page's folio or a closing credit) is no line of that column.
    /// </summary>
    private static bool ClosesColumnSet(List<TextSpan> spans, List<SpanLine> above, SpanLine tail, double splitX)
    {
        var (left, right) = InkSides(spans, tail, splitX);
        if (left == right) return false;
        double tailY = spans[tail[0]].Y, otherTop = double.NegativeInfinity;
        var column = new List<(double Y, double Size)>();
        foreach (var line in above)
        {
            var (onLeft, onRight) = InkSides(spans, line, splitX);
            if (!onLeft && !onRight) continue;
            double y = spans[line[0]].Y;
            if (!(y > tailY)) return false;
            if (left ? onRight : onLeft) otherTop = Math.Max(otherTop, y);
            if (left ? onLeft : onRight) column.Add((y, TypeSize(spans, line)));
        }
        if (double.IsNegativeInfinity(otherTop)) return false;
        column.RemoveAll(l => !(l.Y <= otherTop + l.Size));
        if (column.Count < 2) return false;
        double largest = double.NegativeInfinity;
        for (int i = 1; i < column.Count; i++) largest = Math.Max(largest, column[i - 1].Y - column[i].Y);
        double step = column[^1].Y - tailY, size = TypeSize(spans, tail);
        return size > 0 && double.IsFinite(step) && step > largest + ColumnTailExtraStepEm * size;
    }

    /// <summary>Both columns end above a wide empty strip and both go on below it.</summary>
    private static bool OpensStory(List<TextSpan> spans, List<SpanLine> lines, int above, int below, double splitX)
    {
        double aboveY = spans[lines[above][0]].Y, belowY = spans[lines[below][0]].Y;
        double em = Math.Max(TypeSize(spans, lines[above]), TypeSize(spans, lines[below]));
        double step = aboveY - belowY;
        if (!(em > 0 && double.IsFinite(step) && step >= StoryBreakEm * em)) return false;
        double window = StoryEdgeEm * em;
        bool Fills(int from, int direction, Func<double, bool> near)
        {
            bool left = false, right = false;
            for (int i = from; i >= 0 && i < lines.Count && near(spans[lines[i][0]].Y) && !(left && right); i += direction)
            {
                var sides = InkSides(spans, lines[i], splitX);
                left |= sides.Left;
                right |= sides.Right;
            }
            return left && right;
        }
        return Fills(above, -1, y => y - aboveY <= window) && Fills(below, 1, y => belowY - y <= window);
    }

    private static bool CanReorderAlone(List<TextSpan> spans, List<int> band, double splitX)
    {
        int left = 0, right = 0;
        foreach (int index in band)
        {
            if (!HasInk(spans[index])) continue;
            if (spans[index].X < splitX) left++;
            else right++;
        }
        return left >= MinSpansPerSide && right >= MinSpansPerSide;
    }

    /// <summary>
    /// A band left column first, or null when it keeps its order: too little on one side, no side a
    /// column of text, or one side a grid whose rows go on across the gutter.
    /// </summary>
    private static List<int>? ReorderBandColumns(List<TextSpan> spans, List<int> band, double splitX)
    {
        if (!CanReorderAlone(spans, band, splitX)) return null;
        var left = band.FindAll(i => spans[i].X < splitX);
        var right = band.FindAll(i => !(spans[i].X < splitX));
        bool leftColumn = IsColumn(spans, left), rightColumn = IsColumn(spans, right);
        if (!leftColumn && !rightColumn) return null;
        if (leftColumn != rightColumn && RowPairing(spans, band, splitX) > MaxRowPairing) return null;
        var order = leftColumn ? left : OrderByPanels(spans, left);
        return order.Concat(rightColumn ? right : OrderByPanels(spans, right)).ToList();
    }

    /// <summary>The bands' order, or null when none was read by columns.</summary>
    private static List<int>? EmitBandOrder(List<TextSpan> spans, List<Band> bands, double splitX)
    {
        bool any = false;
        var order = new List<int>(spans.Count);
        foreach (var band in bands)
        {
            var reordered = band.IsBoundary ? null : ReorderBandColumns(spans, band.Indices, splitX);
            any |= reordered is not null;
            order.AddRange(reordered ?? band.Indices);
        }
        return any ? order : null;
    }
}
