using XRay.Content.Core;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// How a page's words become candidate regions, which of them may be reconstructed at all, and which drawn rules
/// each one owns. Port of the region half of `pdf/native/table.rs` and of `pdf/rules.rs`.
/// </summary>
internal static partial class PdfTableReconstruct
{
    private const float RowGapSplitHeightFactor = 1.8f;

    /// <summary>Row centres come from boxes rounded to whole points, which can widen a gap by up to a point.</summary>
    private const float RowCenterRoundingSlack = 1.0f;
    private const float ColumnBlockMinCorridorHeights = 2.375f;
    private const ulong ColumnBlockCorridorDominancePercent = 150;
    private const int ColumnBlockMinSemanticWords = 3;
    private const int ColumnBlockMinSynchronousRows = 6;
    private const int ColumnBlockSynchronousRowPercent = 90;
    private const uint RegionXTrackTolerance = 8;

    private const int FragmentRunMinRows = 4;
    private const float FragmentRunMaxPitchHeights = 2.5f;
    private const float FragmentRunDrift = 2.0f;
    private const int FragmentRunMinNumericWords = 3;

    private const uint RuledHeaderMaxGapHeights = 2;
    private const int RuledHeaderMinWords = 2;
    private const int RuledHeaderMinLabelsPerTable = 2;
    private const int MaxRuledHeaderRows = 4;

    private const float RuleTolerance = 3.0f;
    private const float RuleMinLength = 20.0f;
    private const float SegmentedRuleMaxGap = 12.0f;
    private const float SegmentedRuleMinCoverage = 0.9f;
    private const float UnderlineMaxRiseEm = 0.4f;
    private const float UnderlineMaxDropEm = 0.5f;

    private const double RegionRowThresholdRatio = 0.5;
    private const int RegionMinMultiCellRows = 3;
    private const int RegionMinNumericDataRows = 2;
    private const int LeaderPlaceholderMinDots = 3;
    private const int StackedFractionOperatorRows = 2;
    private const int StackedFractionAxisShare = 4;

    private static float RowCenter(in HocrWord word) => word.Top + word.Height / 2.0f;

    // ── Clustering ──────────────────────────────────────────────────────────

    /// <summary>Port of `cluster_words_into_vertical_regions_with_rules`.</summary>
    private static List<List<HocrWord>> ClusterWordsIntoVerticalRegions(List<HocrWord> words, List<HeaderRule> rules)
    {
        var regions = new List<List<HocrWord>>();
        if (words.Count < 4) return regions;

        uint medianHeight = PdfTableCore.MedianWordHeight(words);
        uint rowTolerance = Math.Max(medianHeight / 2, 3u);
        float rowGapSplit = medianHeight * RowGapSplitHeightFactor + RowCenterRoundingSlack;

        var sorted = words.OrderBy(w => RowCenter(w)).ToList();
        var current = new List<HocrWord>();
        float previous = float.NaN;
        for (int start = 0, end; start < sorted.Count; start = end)
        {
            Cancel.Every(start, 0xFFF);
            float center = RowCenter(sorted[start]);
            end = start + 1;
            while (end < sorted.Count && RowCenter(sorted[end]) - center <= rowTolerance) end++;
            if (current.Count > 0 && center - previous > rowGapSplit)
            {
                regions.Add(current);
                current = new List<HocrWord>();
            }
            current.AddRange(sorted.GetRange(start, end - start));
            previous = center;
        }
        regions.Add(current);

        MergeRegularRowFragments(regions, medianHeight, rowTolerance);
        SplitRegionsAtColumnCorridors(regions, medianHeight);
        AttachAlignedNumericHeaders(regions, medianHeight, rowTolerance);
        AttachRuledLabelHeaders(regions, rules, medianHeight, rowTolerance);

        regions.RemoveAll(region => region.Count < 4
            || DistinctCount(region.Select(w => RowCenter(w)), rowTolerance) < 3
            || DistinctCount(region.Select(w => (float)w.Left), RegionXTrackTolerance) < 2);
        return regions;
    }

    /// <summary>How many values stay when each one within the tolerance of the last kept one is dropped.</summary>
    private static int DistinctCount(IEnumerable<float> values, float tolerance)
    {
        int count = 0;
        float last = 0f;
        foreach (float value in values.Order())
        {
            if (count > 0 && value - last <= tolerance) continue;
            count++;
            last = value;
        }
        return count;
    }

    private static (uint Left, uint Right) HorizontalExtent(List<HocrWord> region)
    {
        uint left = uint.MaxValue, right = 0;
        foreach (var word in region)
        {
            left = Math.Min(left, word.Left);
            right = Math.Max(right, word.Right);
        }
        return (left, right);
    }

    /// <summary>The centre and extent of a region that is one row with at least three numbers.</summary>
    private static (float Center, uint Left, uint Right)? NumericFragmentRow(List<HocrWord> region, float rowTolerance)
    {
        float low = float.PositiveInfinity, high = float.NegativeInfinity;
        foreach (var word in region)
        {
            low = Math.Min(low, RowCenter(word));
            high = Math.Max(high, RowCenter(word));
        }
        if (region.Count == 0 || high - low > rowTolerance
            || region.Count(w => IsNumericWord(w.Text)) < FragmentRunMinNumericWords) return null;
        var (left, right) = HorizontalExtent(region);
        return ((low + high) / 2.0f, left, right);
    }

    /// <summary>
    /// Joins the rows of a generously spaced numeric table, which the gap test splits into one region each: four or
    /// more in a run, evenly pitched and with the same edges.
    /// </summary>
    private static void MergeRegularRowFragments(List<List<HocrWord>> regions, uint medianHeight, uint rowTolerance)
    {
        float maxPitch = medianHeight * FragmentRunMaxPitchHeights;
        var rows = regions.ConvertAll(region => NumericFragmentRow(region, rowTolerance));
        var merged = new List<List<HocrWord>>(regions.Count);
        for (int start = 0; start < rows.Count;)
        {
            int end = start + 1;
            if (rows[start] is { } first)
            {
                float previous = first.Center, pitch = float.NaN;
                while (end < rows.Count && rows[end] is { } row)
                {
                    float gap = row.Center - previous;
                    if (float.IsNaN(pitch)) pitch = gap;
                    if (gap > maxPitch || Math.Abs(gap - pitch) > FragmentRunDrift
                        || AbsDiff(row.Left, first.Left) > RegionXTrackTolerance
                        || AbsDiff(row.Right, first.Right) > RegionXTrackTolerance) break;
                    previous = row.Center;
                    end++;
                }
            }
            if (end - start >= FragmentRunMinRows)
            {
                merged.Add(regions.GetRange(start, end - start).SelectMany(region => region).ToList());
                start = end;
            }
            else merged.Add(regions[start++]);
        }
        regions.Clear();
        regions.AddRange(merged);
    }

    private static void SplitRegionsAtColumnCorridors(List<List<HocrWord>> regions, uint medianHeight)
    {
        int index = 0, splits = 0;
        while (index < regions.Count && splits < MaxRegionsPerPage)
        {
            if (SplitRegionAtColumnCorridor(regions[index], medianHeight) is not { } sides) { index++; continue; }
            splits++;
            regions[index] = sides.Left;
            regions.Insert(index + 1, sides.Right);
        }
    }

    /// <summary>
    /// Cuts a region in two at its one dominant vertical corridor when both sides are label-and-value blocks whose
    /// rows do not keep step: two tables beside each other.
    /// </summary>
    private static (List<HocrWord> Left, List<HocrWord> Right)? SplitRegionAtColumnCorridor(
        List<HocrWord> region, uint medianHeight)
    {
        if (region.Count < 2 * SideBySideMinWordsPerSide) return null;
        var intervals = SideBySideMergedHorizontalIntervals(region);
        uint widest = 0, runnerUp = 0, seam = 0;
        for (int i = 1; i < intervals.Count; i++)
        {
            uint width = SaturatingSub(intervals[i].Start, intervals[i - 1].End);
            if (width > widest) (runnerUp, widest, seam) = (widest, width, intervals[i - 1].End + width / 2);
            else runnerUp = Math.Max(runnerUp, width);
        }
        if (widest == 0 || widest < (uint)MathF.Ceiling(medianHeight * ColumnBlockMinCorridorHeights)) return null;
        if (widest * 100UL < runnerUp * ColumnBlockCorridorDominancePercent) return null;
        if (SideBySidePartitionAtSeam(region, seam) is not { } sides) return null;

        static bool IsLabelValueBlock(List<HocrWord> side) =>
            side.Count >= SideBySideMinWordsPerSide
            && DistinctCount(side.Select(w => (float)w.Left), RegionXTrackTolerance) >= 2
            && side.Count(w => SideTableIsDescriptorCell(w.Text)) >= ColumnBlockMinSemanticWords
            && side.Count(w => IsNumericWord(w.Text)) >= ColumnBlockMinSemanticWords;
        if (!IsLabelValueBlock(sides.Left) || !IsLabelValueBlock(sides.Right)) return null;

        var rows = NumericRows(region, Math.Max(medianHeight / 2, 3u));
        int synchronous = rows.Count(row => row.Exists(w => w.Right <= seam) && row.Exists(w => w.Left >= seam));
        bool inStep = rows.Count >= ColumnBlockMinSynchronousRows
            && synchronous * 100 >= rows.Count * ColumnBlockSynchronousRowPercent;
        return inStep ? null : sides;
    }

    /// <summary>
    /// Cuts the list off after <see cref="MaxRegionsPerPage"/> bands from the top. Regions beside each other are one
    /// band, so a split does not use up two.
    /// </summary>
    private static void TruncateRegionsToBands(List<List<HocrWord>> regions, int cap)
    {
        int bands = 0;
        float bandBottom = 0f;
        (uint Left, uint Right) band = default;
        for (int i = 0; i < regions.Count; i++)
        {
            float top = regions[i].Min(w => RowCenter(w)), bottom = regions[i].Max(w => RowCenter(w));
            var extent = HorizontalExtent(regions[i]);
            if (bands > 0 && (top <= bandBottom || band.Right < extent.Left || extent.Right < band.Left))
            {
                bandBottom = Math.Max(bandBottom, bottom);
                band = (Math.Min(band.Left, extent.Left), Math.Max(band.Right, extent.Right));
                continue;
            }
            if (bands == cap)
            {
                regions.RemoveRange(i, regions.Count - i);
                return;
            }
            bands++;
            (bandBottom, band) = (bottom, extent);
        }
    }

    // ── Headers above a rule ────────────────────────────────────────────────

    /// <summary>A horizontal rule in image coordinates (y grows downwards).</summary>
    private readonly record struct HeaderRule(float Y, float Left, float Right);

    private static List<HeaderRule> HeaderRules(List<PdfPath> paths, float pageHeight)
    {
        var rules = new List<HeaderRule>();
        foreach (var path in paths)
            if (HorizontalRule(path) is { } rule) rules.Add(new HeaderRule(pageHeight - rule.Y, rule.X0, rule.X1));
        return rules;
    }

    /// <summary>
    /// Gives a line of column labels to the table below it, across a wide gap, when a rule separates the two. The
    /// labels may head several tables beside each other; each word goes to the one under it.
    /// </summary>
    private static void AttachRuledLabelHeaders(
        List<List<HocrWord>> regions, List<HeaderRule> rules, uint medianHeight, uint rowTolerance)
    {
        if (rules.Count == 0) return;
        for (int index = 0; index < regions.Count;)
        {
            Cancel.Every(index, 0xFF);
            if (RuledLabelHeaderTargets(regions, index, rules, medianHeight, rowTolerance) is not { } targets)
            {
                index++;
                continue;
            }
            var header = regions[index];
            for (int i = 0; i < header.Count; i++) regions[targets[i]].Add(header[i]);
            regions.RemoveAt(index);
        }
    }

    private static List<int>? RuledLabelHeaderTargets(
        List<List<HocrWord>> regions, int index, List<HeaderRule> rules, uint medianHeight, uint rowTolerance)
    {
        var header = regions[index];
        if (header.Count < RuledHeaderMinWords) return null;
        if (header.Count(w => w.Text.Any(char.IsLetter)) * 3 < header.Count * 2) return null;
        var headerRows = NumericRows(header, rowTolerance);
        if (headerRows.Count > MaxRuledHeaderRows) return null;
        if (headerRows.Count > 1 && !headerRows.TrueForAll(row =>
                RowReadsAsLabel(row) && LabelCount(row, Math.Max(medianHeight * 2, 1u)) >= 2)) return null;

        uint headerBottom = header.Max(w => w.Bottom), topmostCenter = header.Min(w => w.Top + w.Height / 2);
        // Regions run from the top of the page to its foot, and one split at a corridor adds a neighbour that starts
        // near its twin, so nothing further than a band's worth of regions away can be within reach.
        var candidates = new List<(int Index, uint Top)>();
        for (int i = Math.Max(0, index - MaxRegionsPerPage); i < Math.Min(regions.Count, index + 2 * MaxRegionsPerPage); i++)
        {
            if (i == index) continue;
            uint top = regions[i].Min(w => w.Top);
            if (top >= headerBottom && top - headerBottom <= medianHeight * RuledHeaderMaxGapHeights)
                candidates.Add((i, top));
        }
        if (headerRows.Count > 1) candidates.RemoveAll(c => !HeadsRecordTable(regions[c.Index], medianHeight));
        if (candidates.Count == 0) return null;

        var targets = new List<int>(header.Count);
        foreach (var word in header)
        {
            int target = -1;
            uint best = uint.MaxValue;
            foreach (var (candidate, top) in candidates)
                if (top < best && regions[candidate].Exists(w => w.Left < word.Right && word.Left < w.Right))
                    (target, best) = (candidate, top);
            if (target < 0)
            {
                foreach (var (candidate, _) in candidates)
                {
                    var (left, right) = HorizontalExtent(regions[candidate]);
                    uint centre = word.Left + word.Width / 2;
                    uint distance = SaturatingSub(left, centre) + SaturatingSub(centre, right);
                    if (distance < best) (target, best) = (candidate, distance);
                }
                if (target < 0 || best > Math.Max(medianHeight * 3, 1u)) return null;
            }
            targets.Add(target);
        }

        foreach (int target in targets.Distinct())
        {
            float top = regions[target].Min(w => w.Top);
            var words = header.Where((_, i) => targets[i] == target).ToList();
            if (LabelCount(words, medianHeight * 2) < RuledHeaderMinLabelsPerTable) return null;
            if (!rules.Exists(rule => rule.Y > topmostCenter && rule.Y <= top
                    && words.Exists(w => w.Left < rule.Right && rule.Left < w.Right))) return null;
        }
        return targets;
    }

    /// <summary>A table whose records each open with an identifier at the left margin and wrap over rows.</summary>
    private static bool HeadsRecordTable(List<HocrWord> region, uint medianHeight)
    {
        uint margin = region.Min(w => w.Left) + medianHeight * 2;
        var centres = region.Select(w => w.Top + w.Height / 2).Order().ToList();
        int rows = 1;
        for (int i = 1; i < centres.Count; i++) if (centres[i] - centres[i - 1] > medianHeight) rows++;
        int identifiers = region.Count(w =>
            w.Left <= margin && w.Text.TrimStart().TakeWhile(char.IsAsciiDigit).Count() >= 3);
        return identifiers > 0 && rows >= 8 && identifiers * 4 <= rows;
    }

    private static bool RowReadsAsLabel(List<HocrWord> row)
    {
        int alphabetic = row.Count(w => w.Text.Any(char.IsLetter));
        return alphabetic > 0 && (alphabetic * 3 >= row.Count * 2 || row.Count <= 2);
    }

    /// <summary>The labels in a row: words further apart than <paramref name="gap"/> are separate ones.</summary>
    private static int LabelCount(List<HocrWord> row, uint gap)
    {
        var spans = row.Select(w => (w.Left, w.Right)).Order().ToList();
        int labels = 1;
        for (int i = 1; i < spans.Count; i++) if (SaturatingSub(spans[i].Left, spans[i - 1].Right) > gap) labels++;
        return labels;
    }

    // ── Rules ───────────────────────────────────────────────────────────────

    /// <summary>A straight line, or a bar painted as a filled shape (`rule_orientation`).</summary>
    private static bool IsRuleShape(PdfPath path)
    {
        if (path.IsStraightLine) return true;
        if (!path.Filled || path.HasStroke) return false;
        var ops = path.Operations;
        if (ops.Count == 1) return ops[0].Kind == PathOpKind.Rectangle;
        return ops.Count is 4 or 5 && ops[0].Kind == PathOpKind.MoveTo
            && ops[1].Kind == PathOpKind.LineTo && ops[2].Kind == PathOpKind.LineTo && ops[3].Kind == PathOpKind.LineTo
            && (ops.Count == 4 || ops[4].Kind == PathOpKind.ClosePath);
    }

    /// <summary>The extent and centre line of a horizontal rule, in page coordinates.</summary>
    private static (float X0, float X1, float Y)? HorizontalRule(PdfPath path)
    {
        var box = path.Bbox;
        if (!(box.Width >= RuleMinLength && box.Height <= RuleTolerance) || !IsRuleShape(path)) return null;
        float x0 = (float)box.X, x1 = (float)box.Right, y = (float)box.CenterY;
        return float.IsFinite(x0) && float.IsFinite(x1) && float.IsFinite(y) ? (x0, x1, y) : null;
    }

    /// <summary>The vertical rules of the page in image coordinates: whole paths, and the upright strokes of a thin
    /// stroked path such as a drawn frame.</summary>
    private static List<(float X, float Top, float Bottom)> ColumnRulings(List<PdfPath> paths, float pageHeight)
    {
        var rulings = new List<(float, float, float)>();
        foreach (var path in paths)
        {
            var box = path.Bbox;
            bool vertical = box.Height >= RuleMinLength && box.Width <= RuleTolerance && IsRuleShape(path);
            if (vertical)
            {
                rulings.Add(((float)box.CenterX, pageHeight - (float)box.Bottom, pageHeight - (float)box.Y));
                continue;
            }
            if (!path.HasStroke || path.StrokeWidth > RuleTolerance) continue;
            (double X, double Y)? from = null;
            foreach (var op in path.Operations)
            {
                if (op.Kind == PathOpKind.LineTo && from is { } start
                    && Math.Abs(start.X - op.X1) <= RuleTolerance && Math.Abs(start.Y - op.Y1) >= RuleMinLength)
                    rulings.Add(((float)((start.X + op.X1) / 2), pageHeight - (float)Math.Max(start.Y, op.Y1),
                        pageHeight - (float)Math.Min(start.Y, op.Y1)));
                from = op.Kind switch
                {
                    PathOpKind.MoveTo or PathOpKind.LineTo => (op.X1, op.Y1),
                    PathOpKind.CurveTo => (op.X3, op.Y3),
                    _ => null,
                };
            }
        }
        return rulings;
    }

    /// <summary>
    /// The ground a region covers, and how far outside it a rule may lie and still frame it: one row, which is where
    /// the rule above a header or under a last row is drawn.
    /// </summary>
    private readonly record struct RuleBand(float X0, float X1, float Top, float Bottom, float Reach)
    {
        internal static RuleBand Of(List<HocrWord> region)
        {
            var (left, right) = HorizontalExtent(region);
            var rows = PdfTableCore.DetectRows(region, RegionRowThresholdRatio);
            var gaps = rows.Zip(rows.Skip(1), (a, b) => SaturatingSub(b, a)).Where(gap => gap > 0).Order().ToList();
            float pitch = gaps.Count > 0 ? gaps[gaps.Count / 2] : PdfTableCore.MedianWordHeight(region);
            return new RuleBand(left, right, region.Min(w => w.Top), region.Max(w => w.Bottom), Math.Max(pitch, 1f));
        }

        /// <summary>How far outside the band a height lies, or NaN when out of reach.</summary>
        internal float Distance(float imageY)
        {
            float distance = imageY < Top ? Top - imageY : imageY > Bottom ? imageY - Bottom : 0f;
            return distance <= Reach ? distance : float.NaN;
        }

        internal bool IsSpannedBy(float x0, float x1) => x0 <= X0 + RuleTolerance && x1 >= X1 - RuleTolerance;
    }

    /// <summary>
    /// How many horizontal rules belong to each region. A rule belongs to the region it crosses, or else to the one
    /// it lies nearest to; a rule halfway between two frames neither. Port of `horizontal_rules_for_regions`.
    /// </summary>
    private static int[] HorizontalRulesForRegions(List<PdfPath> paths, List<List<HocrWord>> regions, float pageHeight)
    {
        var counts = new int[regions.Count];
        var bands = regions.ConvertAll(RuleBand.Of);
        var rules = new List<(float X0, float X1, float Y)>();
        for (int i = 0; i < paths.Count; i++)
        {
            Cancel.Every(i, 0xFFFF);
            if (HorizontalRule(paths[i]) is { } rule) rules.Add(rule);
        }

        foreach (var (x0, x1, y) in rules) Credit(y, (_, band) => band.IsSpannedBy(x0, x1));
        foreach (var rule in SegmentedRule.Find(rules))
            Credit(rule.Y, (index, band) => rule.Covers(band) && !rule.Underlines(regions[index], pageHeight)
                && !rules.Exists(r => Math.Abs(r.Y - rule.Y) <= RuleTolerance && band.IsSpannedBy(r.X0, r.X1)));
        return counts;

        void Credit(float y, Func<int, RuleBand, bool> spans)
        {
            float best = float.PositiveInfinity;
            var owners = new List<int>();
            for (int i = 0; i < bands.Count; i++)
            {
                float distance = bands[i].Distance(pageHeight - y);
                if (!(distance <= best) || !spans(i, bands[i])) continue;
                if (distance < best) owners.Clear();
                best = distance;
                owners.Add(i);
            }
            if (best == 0f || owners.Count == 1) foreach (int owner in owners) counts[owner]++;
        }
    }

    /// <summary>A rule drawn as a row of short lines, one per column, with small gaps between them.</summary>
    private sealed class SegmentedRule
    {
        private float _x1, _covered;
        private readonly float _x0;
        private readonly List<(float X0, float X1)> _segments = new();

        internal float Y { get; }

        private SegmentedRule((float X0, float X1, float Y) first)
        {
            (_x0, _x1, Y) = first;
            _covered = first.X1 - first.X0;
            _segments.Add((first.X0, first.X1));
        }

        internal static List<SegmentedRule> Find(List<(float X0, float X1, float Y)> segments)
        {
            var rules = new List<SegmentedRule>();
            var sorted = segments.OrderBy(s => s.Y).ThenBy(s => s.X0).ToList();
            for (int start = 0, end; start < sorted.Count; start = end)
            {
                end = start + 1;
                while (end < sorted.Count && sorted[end].Y - sorted[start].Y <= RuleTolerance) end++;
                SegmentedRule? chain = null;
                foreach (var segment in sorted.GetRange(start, end - start).OrderBy(s => s.X0))
                {
                    if (chain is not null && segment.X0 <= chain._x1 + SegmentedRuleMaxGap)
                    {
                        chain._covered += Math.Max(segment.X1 - Math.Max(chain._x1, segment.X0), 0f);
                        chain._x1 = Math.Max(chain._x1, segment.X1);
                        chain._segments.Add((segment.X0, segment.X1));
                        continue;
                    }
                    if (chain?._segments.Count >= 2) rules.Add(chain);
                    chain = new SegmentedRule(segment);
                }
                if (chain?._segments.Count >= 2) rules.Add(chain);
            }
            return rules;
        }

        internal bool Covers(in RuleBand band)
        {
            float width = band.X1 - band.X0;
            return width > 0f && _x0 <= band.X0 + RuleTolerance
                && _x1 >= band.X0 + width * SegmentedRuleMinCoverage && _covered >= width * SegmentedRuleMinCoverage;
        }

        /// <summary>Whether every piece starts and ends with a word right above it, as underlined words do.</summary>
        internal bool Underlines(List<HocrWord> region, float pageHeight)
        {
            float imageY = pageHeight - Y;
            var above = region.FindAll(w =>
                imageY - w.Bottom >= -UnderlineMaxRiseEm * w.Height && imageY - w.Bottom <= UnderlineMaxDropEm * w.Height);
            return above.Count > 0 && _segments.TrueForAll(s =>
                above.Exists(w => Math.Abs(s.X0 - w.Left) <= 0.5f * w.Height)
                && above.Exists(w => Math.Abs(s.X1 - w.Right) <= 0.5f * w.Height));
        }
    }

    // ── Admission ───────────────────────────────────────────────────────────

    /// <summary>
    /// Whether a region shows any evidence of columns at all, before a grid is forced on it: a rule across it, three
    /// rows of several cells, a header over one row, rows of figures, or a vertical rule between two cells. Port of
    /// `admits_generic_reconstruction`.
    /// </summary>
    private static bool AdmitsGenericReconstruction(
        List<HocrWord> region, int horizontalRules, bool allowSingleColumn, List<(float X, float Top, float Bottom)> rulings)
    {
        if (allowSingleColumn || horizontalRules > 0) return true;
        var rows = PdfTableCore.MultiCellTokenRows(region, RegionRowThresholdRatio);
        if (IsStackedFractionRegion(region, rows)) return false;
        return rows.Count >= RegionMinMultiCellRows
            || HasAlignedHeaderRow(region, rows)
            || rows.Count >= RegionMinNumericDataRows && rows.TrueForAll(row =>
                row.Count(cell => IsNumericCellToken(region, cell)) >= DenseNumericMinWordsPerRow)
            || HasRuledColumnGap(region, rows, rulings);
    }

    private static IEnumerable<string> TokenWords(List<HocrWord> region, CellToken cell) =>
        cell.Members.SelectMany(member => SplitWhitespace(region[member].Text));

    /// <summary>An exercise sheet: rows that hold only item numbers and arithmetic signs.</summary>
    private static bool IsStackedFractionRegion(List<HocrWord> region, List<List<CellToken>> rows)
    {
        static bool IsOperator(string word) => word is "×" or "÷" or "+" or "−" or "-" or "=";
        static bool IsItemNumber(string word)
        {
            string core = word.Length > 2 && word[0] == '(' && word[^1] == ')' ? word[1..^1]
                : word.Length > 1 && word[^1] == '.' ? word[..^1] : "";
            return core.Length > 0 && core.All(char.IsAsciiDigit);
        }

        int axisRows = rows.Count(row =>
        {
            var words = row.SelectMany(cell => TokenWords(region, cell)).ToList();
            return words.Exists(IsOperator) && words.Exists(IsItemNumber)
                && words.TrueForAll(word => IsOperator(word) || IsItemNumber(word) || word is "." or "," or ";");
        });
        return axisRows >= StackedFractionOperatorRows && axisRows * StackedFractionAxisShare >= rows.Count;
    }

    private static bool HasAlignedHeaderRow(List<HocrWord> region, List<List<CellToken>> rows)
    {
        if (rows.Count != 2 || rows[0].Count != rows[1].Count) return false;
        for (int i = 0; i < rows[0].Count; i++)
        {
            HocrWord above = rows[0][i].Word, below = rows[1][i].Word;
            if (above.Left >= below.Right || below.Left >= above.Right) return false;
            if (IsNumericCellToken(region, rows[0][i])
                || rows[0][i].Members.Exists(m => region[m].Text.Any(PdfStructure.IsMathOperator))) return false;
        }
        return PdfTableCore.TextRowCount(region, RegionRowThresholdRatio) == rows.Count;
    }

    private static bool IsNumericCellToken(List<HocrWord> region, CellToken cell)
    {
        bool any = false;
        foreach (string word in TokenWords(region, cell))
        {
            any = true;
            string digits = word.Trim(',', '.', '(', ')', '$', '%', '*', '-');
            bool number = digits.Length > 0
                && digits.All(c => char.IsAsciiDigit(c) || c is ',' or '.' or '(' or ')' or '$' or '%' or '*' or '-');
            bool leader = word.Length >= LeaderPlaceholderMinDots && word.All(c => c is '.' or '\u2026');
            if (!number && !leader) return false;
        }
        return any;
    }

    private static bool HasRuledColumnGap(
        List<HocrWord> region, List<List<CellToken>> rows, List<(float X, float Top, float Bottom)> rulings)
    {
        if (rows.Count == 0 || rulings.Count == 0) return false;
        float top = region.Min(w => w.Top) + RuleTolerance, bottom = region.Max(w => w.Bottom) - RuleTolerance;
        foreach (float x in rulings.Where(r => r.Top <= top && r.Bottom >= bottom).Select(r => r.X).Distinct())
            foreach (var row in rows)
                for (int i = 1; i < row.Count; i++)
                    if (row[i - 1].Word.Right <= x && x <= row[i].Word.Left) return true;
        return false;
    }

    /// <summary>
    /// The tick labels of a chart, caught as a grid: nothing but numbers and single letters, a row mostly blank, and
    /// a cell holding three evenly stepped numbers.
    /// </summary>
    private static bool IsAxisTickGrid(List<List<string>> rows)
    {
        if (!rows.Exists(row => row.Count(Filled) * 2 < row.Count)) return false;
        bool stepped = false;
        foreach (string cell in rows.SelectMany(row => row))
        {
            var tokens = SplitWhitespace(cell).ToList();
            if (!tokens.TrueForAll(t => IsNumericWord(t) || t.Length == 1 && char.IsLetter(t[0]))) return false;
            stepped |= HasTickRun(tokens);
        }
        return stepped;
    }

    private static bool HasTickRun(List<string> tokens)
    {
        double first = double.NaN, second = double.NaN;
        foreach (string token in tokens)
        {
            if (!double.TryParse(token.Replace('\u2212', '-'), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double value)) return false;
            double step = second - first, tolerance = Math.Max(1.0, Math.Max(Math.Abs(first), Math.Max(Math.Abs(second), Math.Abs(value)))) * 1e-6;
            if (Math.Abs(step) > tolerance && Math.Abs(value - second - step) <= tolerance) return true;
            (first, second) = (second, value);
        }
        return false;
    }

    // ── Grid ────────────────────────────────────────────────────────────────

    /// <summary>Port of `reconstruct_region_grid_in_frame`.</summary>
    private static (List<List<string>> Grid, List<uint> Columns) ReconstructRegionGrid(List<HocrWord> region, uint columnGap)
    {
        if (FixedWidthFortranColumns(region) is { } fixedColumns)
        {
            var listing = PdfTableCore.ReconstructWithFixedColumns(region, fixedColumns, RegionRowThresholdRatio);
            if (listing.Grid.Count > 0) return listing;
        }

        var (grid, columns) = PdfTableCore.Reconstruct(region, columnGap, RegionRowThresholdRatio, turnedPage: true);
        if (grid.Count >= 2 && ExclusiveValuePairFills(grid[0], grid.GetRange(1, grid.Count - 1), grid[0].Count) > 0)
        {
            var ledger = PdfTableCore.Reconstruct(region, columnGap, RegionRowThresholdRatio, narrativeLedger: true);
            if (ledger.Grid.Count == grid.Count) (grid, columns) = ledger;
        }
        // The repair drops the merged boundary from the positions too, so they keep describing the grid.
        RepairSplitNumericTrack(grid, region, columns);
        return (grid, columns);
    }

    /// <summary>The columns of a dump of fixed-width numbers, whose fields touch: every word on a row is a number and all
    /// have one width.</summary>
    private static List<uint>? FixedWidthFortranColumns(List<HocrWord> region)
    {
        if (!region.Exists(w => LooksLikeFortranNumber(w.Text.Trim()))) return null;
        var rowPositions = PdfTableCore.DetectRows(region, RegionRowThresholdRatio);
        if (rowPositions.Count < 2) return null;
        var rows = new List<HocrWord>[rowPositions.Count];
        foreach (var word in region)
        {
            int row = PdfTableCore.FindRowIndex(rowPositions, word);
            if (row >= 0) (rows[row] ??= new List<HocrWord>()).Add(word);
        }

        var lefts = new List<uint>();
        int fieldRows = 0;
        foreach (var words in rows)
        {
            if (words is null || words.Count < 2 || !words.TrueForAll(w => LooksLikeFortranNumber(w.Text.Trim()))) continue;
            uint narrowest = words.Min(w => w.Width);
            if (narrowest < 10 || words.Max(w => w.Width) - narrowest > 2) continue;
            fieldRows++;
            lefts.AddRange(words.Select(w => w.Left));
        }
        if (fieldRows < 2) return null;

        lefts.Sort();
        var columns = new List<uint>();
        foreach (uint left in lefts)
        {
            if (columns.Count > 0 && AbsDiff(left, columns[^1]) <= 3) columns[^1] = (columns[^1] + left) / 2;
            else columns.Add(left);
        }
        return columns.Count >= 2 ? columns : null;
    }

    /// <summary>A sign, digits and points, and an exponent written with `D` or `E`.</summary>
    internal static bool LooksLikeFortranNumber(string text)
    {
        int index = text.Length > 0 && text[0] is '+' or '-' ? 1 : 0, digits = 0;
        for (; index < text.Length && (char.IsAsciiDigit(text[index]) || text[index] == '.'); index++)
            if (text[index] != '.') digits++;
        if (index < text.Length && text[index] is 'D' or 'd' or 'E' or 'e')
        {
            index++;
            if (index < text.Length && text[index] is '+' or '-') index++;
            int exponent = index;
            while (index < text.Length && char.IsAsciiDigit(text[index])) index++;
            if (index == exponent) return false;
        }
        return digits > 0 && index == text.Length;
    }
}
