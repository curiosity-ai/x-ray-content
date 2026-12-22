using XRay.Content.Types;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// Titles inside a region: one that heads the whole region is left to the text around it, and several split the
/// region into a table each. Port of `pdf/native/table/leading_titles.rs` and `titled_sections.rs`.
/// </summary>
internal static partial class PdfTableReconstruct
{
    private const int LeadingTitleMaxRows = 3;
    private const int LeadingTitleMinTableRows = 4;
    private const int LeadingTitleHeaderSearchRows = 2;
    private const uint LeadingTitleCentreToleranceHeights = 2;
    private const uint LeadingTitleMinWidthPercent = 50;
    private const uint LeadingTitleMinGapPitchPercent = 125;
    private const uint LeadingTitleMaxWordGapPercent = 75;

    private const int SectionTitleMaxWords = 12;
    private const int SectionTitleMaxRuns = 3;
    private const int SectionHeaderMinRuns = 4;
    private const int SectionHeaderMinLabelPercent = 60;
    private const int SectionHeaderLookaheadRows = 3;
    private const int SectionBodyLookaheadRows = 4;
    private const int SectionMinRows = 3;
    private const int SectionMinColumns = 2;
    private const int SectionMinGridRunsPerBlock = 3;
    private const uint RunGapHeights = 2;

    private readonly record struct RegionSection(List<string> Titles, List<HocrWord> Words, BoundingBox? Bounds);

    // ── A title over the region ─────────────────────────────────────────────

    /// <summary>
    /// The region without up to three centred lines at its top that stand apart from the table under them, or null
    /// when it has none.
    /// </summary>
    private static List<HocrWord>? WithoutLeadingTitles(List<HocrWord> region, float pageHeight, bool ruled)
    {
        if (ruled) return null;
        uint height = MedianRegionWordHeight(region);
        var rows = NumericRows(region, Math.Max(height / 2, 3u));
        if (rows.Count < LeadingTitleMinTableRows + 1) return null;
        uint gapLimit = Math.Max(height * RunGapHeights, 3u);

        int titles = 0;
        while (titles < LeadingTitleMaxRows && titles < rows.Count && IsTitleRow(rows[titles])
            && RowRuns(rows[titles], gapLimit).Count == 1 && HasWordSpacing(rows[titles], height)) titles++;
        while (titles > 0 && titles < rows.Count
            && (LiesWithin(rows[titles - 1], rows[titles]) || SitsOverCells(rows[titles - 1], rows[titles]))) titles--;
        if (titles == 0 || rows.Count - titles < LeadingTitleMinTableRows) return null;

        var table = rows.GetRange(titles, rows.Count - titles);
        if (!table.Take(LeadingTitleHeaderSearchRows).Any(row => RowRuns(row, gapLimit).Count >= 2)
            || !table.Exists(row => row.Count(w => IsNumericWord(w.Text)) >= 2)) return null;

        uint left = table.Min(row => row.Min(w => w.Left)), right = table.Max(row => row.Max(w => w.Right));
        for (int i = 0; i < titles; i++)
        {
            var (start, end) = HorizontalExtent(rows[i]);
            if (AbsDiff((start + end) / 2, (left + right) / 2) > height * LeadingTitleCentreToleranceHeights
                || (end - start) * 100UL < (right - left) * (ulong)LeadingTitleMinWidthPercent) return null;
        }

        static uint Centre(List<HocrWord> row) => (uint)(row.Sum(w => (long)(w.Top + w.Height / 2)) / row.Count);
        var pitches = new List<uint>();
        for (int i = 1; i < table.Count; i++) pitches.Add(SaturatingSub(Centre(table[i]), Centre(table[i - 1])));
        pitches.Sort();
        uint pitch = pitches[pitches.Count / 2];
        if (pitch == 0 || SaturatingSub(Centre(table[0]), Centre(rows[titles - 1])) * 100UL
                < pitch * (ulong)LeadingTitleMinGapPitchPercent) return null;
        if (SplitTitledRegion(region, pageHeight) is not null) return null;

        uint cutoff = rows.Take(titles).Max(row => row.Max(w => w.Top + w.Height / 2));
        return region.FindAll(w => w.Top + w.Height / 2 > cutoff);
    }

    private static bool LiesWithin(List<HocrWord> line, List<HocrWord> other)
    {
        var (start, end) = HorizontalExtent(line);
        var (left, right) = HorizontalExtent(other);
        return start >= left && end <= right;
    }

    private static bool HasWordSpacing(List<HocrWord> row, uint height)
    {
        var words = row.OrderBy(w => w.Left).ToList();
        for (int i = 1; i < words.Count; i++)
            if (SaturatingSub(words[i].Left, words[i - 1].Right) * 100UL > height * (ulong)LeadingTitleMaxWordGapPercent)
                return false;
        return true;
    }

    /// <summary>Whether every word sits over a cell of its own, as column labels do.</summary>
    private static bool SitsOverCells(List<HocrWord> line, List<HocrWord> below)
    {
        var claimed = new HashSet<int>();
        foreach (var word in line)
        {
            uint centre = (word.Left + word.Right) / 2;
            int cell = below.FindIndex(w => w.Left <= centre && centre <= w.Right);
            if (cell < 0 || !claimed.Add(cell)) return false;
        }
        return line.Count >= 2;
    }

    private static bool IsTitleRow(List<HocrWord> row) =>
        row.Count is >= 2 and <= SectionTitleMaxWords && row.Sum(w => w.Text.Count(char.IsLetter)) >= 3;

    /// <summary>The stretches of a row whose words are at most <paramref name="gapLimit"/> apart.</summary>
    private static List<(uint Start, uint End)> RowRuns(List<HocrWord> row, uint gapLimit)
    {
        var runs = new List<(uint Start, uint End)>();
        foreach (var (start, end) in row.Select(w => (w.Left, w.Right)).Order())
        {
            if (runs.Count > 0 && SaturatingSub(start, runs[^1].End) <= gapLimit)
                runs[^1] = (runs[^1].Start, Math.Max(runs[^1].End, end));
            else runs.Add((start, end));
        }
        return runs;
    }

    // ── Several titled tables ───────────────────────────────────────────────

    /// <summary>
    /// The titled tables a region holds: below each other under a title each, or beside each other under a line with
    /// a title over each. Null when it is one table.
    /// </summary>
    private static List<RegionSection>? SplitTitledRegion(List<HocrWord> region, float pageHeight)
    {
        if (region.Count == 0) return null;
        uint height = MedianRegionWordHeight(region);
        uint gapLimit = Math.Max(height * RunGapHeights, 3u);
        var rows = NumericRows(region, Math.Max(height / 2, 3u));

        var groups = new List<(int Start, int End, List<(uint Start, uint End)> Runs)>();
        for (int i = 0; i < rows.Count; i++)
        {
            if (TitleRuns(rows, i, gapLimit) is not { } runs) continue;
            if (groups.Count > 0 && groups[^1].End == i) groups[^1] = (groups[^1].Start, i + 1, groups[^1].Runs);
            else groups.Add((i, i + 1, runs));
        }
        if (groups.Count >= 2) return StackedSections(rows, groups, pageHeight);
        return groups.Count == 1 && groups[0].Runs.Count >= 2
            ? SideBySideSections(rows, groups[0], gapLimit, pageHeight)
            : null;
    }

    private static List<(uint Start, uint End)>? TitleRuns(List<List<HocrWord>> rows, int index, uint gapLimit)
    {
        if (!IsTitleRow(rows[index])) return null;
        var runs = RowRuns(rows[index], gapLimit);
        if (runs.Count > SectionTitleMaxRuns) return null;
        int header = index + 1, last = Math.Min(rows.Count, index + 1 + SectionHeaderLookaheadRows);
        while (header < last && !IsSectionHeaderRow(rows[header], gapLimit)) header++;
        if (header >= last) return null;
        return rows.Skip(header + 1).Take(SectionBodyLookaheadRows).Any(row => row.Count(w => IsNumericWord(w.Text)) >= 2)
            ? runs : null;
    }

    private static bool IsSectionHeaderRow(List<HocrWord> row, uint gapLimit)
    {
        var runs = RowRuns(row, gapLimit);
        if (runs.Count < SectionHeaderMinRuns) return false;
        var centres = row.Where(w => w.Text.Any(char.IsLetter)).Select(w => w.Left + w.Width / 2).Order().ToList();
        int labelled = runs.Count(run =>
        {
            int at = centres.BinarySearch(run.Start);
            if (at < 0) at = ~at;
            return at < centres.Count && centres[at] < run.End;
        });
        return labelled * 100 >= runs.Count * SectionHeaderMinLabelPercent;
    }

    private static string RowText(IEnumerable<HocrWord> row) => string.Join(' ', row.OrderBy(w => w.Left).Select(w => w.Text));

    private static List<RegionSection>? StackedSections(
        List<List<HocrWord>> rows, List<(int Start, int End, List<(uint Start, uint End)> Runs)> groups, float pageHeight)
    {
        if (groups[0].Start != 0) return null;
        var sections = new List<RegionSection>(groups.Count);
        for (int i = 0; i < groups.Count; i++)
        {
            int start = groups[i].End, end = i + 1 < groups.Count ? groups[i + 1].Start : rows.Count;
            var body = rows.GetRange(start, end - start);
            var words = body.SelectMany(row => row).ToList();
            if (body.Count < SectionMinRows || words.Count < SectionMinRows * SectionMinColumns
                || !body.Exists(row => row.Count(w => IsNumericWord(w.Text)) >= 2)) return null;
            var titles = rows.GetRange(groups[i].Start, start - groups[i].Start);
            sections.Add(new RegionSection(titles.ConvertAll(row => RowText(row)), words,
                RegionBoundingBox(titles.SelectMany(row => row).Concat(words).ToList(), pageHeight)));
        }
        return sections;
    }

    private static List<RegionSection>? SideBySideSections(
        List<List<HocrWord>> rows, (int Start, int End, List<(uint Start, uint End)> Runs) group, uint gapLimit, float pageHeight)
    {
        var runs = group.Runs;
        int lastGrid = rows.FindLastIndex(row => RowRuns(row, gapLimit).Count >= SectionMinGridRunsPerBlock * runs.Count);
        if (lastGrid < 0) return null;
        var others = new List<HocrWord>();
        for (int i = 0; i <= lastGrid; i++) if (i < group.Start || i >= group.End) others.AddRange(rows[i]);
        if (others.Count == 0) return null;

        var boundaries = new List<uint> { 0 };
        for (int i = 1; i < runs.Count; i++)
        {
            if (BlockBoundary(others, runs[i - 1].End, runs[i].Start) is not { } boundary) return null;
            boundaries.Add(boundary);
        }
        boundaries.Add(others.Max(w => w.Right));

        static List<HocrWord> Within(IEnumerable<HocrWord> words, uint left, uint right) =>
            words.Where(w => w.Left + w.Width / 2 >= left && w.Left + w.Width / 2 < right).ToList();
        var sections = new List<RegionSection>(runs.Count);
        for (int i = 0; i < runs.Count; i++)
        {
            var words = Within(others, boundaries[i], boundaries[i + 1]);
            var title = Within(rows.GetRange(group.Start, group.End - group.Start).SelectMany(row => row), runs[i].Start, runs[i].End);
            if (words.Count < SectionMinRows * SectionMinColumns || title.Count == 0
                || !words.Exists(w => IsNumericWord(w.Text))) return null;
            sections.Add(new RegionSection(
                new List<string> { RowText(title) }, words, RegionBoundingBox(words.Concat(title).ToList(), pageHeight)));
        }
        return sections;
    }

    /// <summary>The middle of the blank stretch between two titles that lies nearest to halfway.</summary>
    private static uint? BlockBoundary(List<HocrWord> words, uint left, uint right)
    {
        if (right <= left) return null;
        uint cursor = left, midpoint = left + (right - left) / 2;
        uint? nearest = null;
        foreach (var (start, end) in words.Where(w => w.Right > left && w.Left < right).Select(w => (w.Left, w.Right)).Order()
                     .Append((right, right)))
        {
            if (start > cursor)
            {
                uint middle = cursor + (start - cursor) / 2;
                if (midpoint >= cursor && midpoint <= start) return middle;
                if (nearest is not { } other || AbsDiff(middle, midpoint) < AbsDiff(other, midpoint)) nearest = middle;
            }
            cursor = Math.Max(cursor, Math.Min(end, right));
        }
        return nearest;
    }

    /// <summary>The section's table with its titles as rows on top.</summary>
    private static void AddSectionTitles(Table table, RegionSection section)
    {
        int width = table.Cells.Max(row => row.Count);
        for (int i = section.Titles.Count - 1; i >= 0; i--)
        {
            var row = Enumerable.Repeat("", width).ToList();
            row[0] = section.Titles[i];
            table.Cells.Insert(0, row);
        }
        table.Markdown = XRay.Content.Rendering.RenderCommon.RenderTableMarkdown(table.Cells, table.HasHeader);
        if (section.Bounds is not { } bounds) return;
        table.BoundingBox = table.BoundingBox is not { } box ? bounds : new BoundingBox
        {
            X0 = Math.Min(box.X0, bounds.X0), Y0 = Math.Min(box.Y0, bounds.Y0),
            X1 = Math.Max(box.X1, bounds.X1), Y1 = Math.Max(box.Y1, bounds.Y1),
        };
    }
}
