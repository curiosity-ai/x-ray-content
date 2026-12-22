using XRay.Content.Core;
using XRay.Content.Types;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// Narrow lists of a short label and a value, which the general shape tests are too strict for, and several of them
/// beside each other. Port of `pdf/native/table/definition_grid.rs`.
/// </summary>
internal static partial class PdfTableReconstruct
{
    private const int DefinitionMaxColumns = 3;
    private const int DefinitionMinDataRows = 3;
    private const int DefinitionMinGroupRows = DefinitionMinDataRows + 1;
    private const int DefinitionMinCompleteRowPercent = 60;
    private const int DefinitionMinValueRowPercent = 60;
    private const int DefinitionMinAlignedRowPercent = 70;
    private const uint DefinitionTrackTolerance = 12;
    private const int DefinitionMaxLabelWords = 4;
    private const int DefinitionMaxLabelChars = 40;
    private const int DefinitionMaxValueChars = 20;
    private const int DefinitionMaxSymbolValueChars = 3;
    private const int DefinitionMaxNumericLabelChars = 4;
    private const int DefinitionMinColumnNameChars = 3;
    private const int DefinitionMaxRegionTracks = 24;
    private const int DefinitionMaxGroupTracks = 5;
    private const int DefinitionMaxStitchGapRows = 3;
    private const double DefinitionStitchTrackTolerance = 4.0;

    private readonly record struct DefinitionTrack(uint Left, uint Right, int Words)
    {
        internal uint Center => Left + (Right - Left) / 2;
    }

    /// <summary>Two or three columns of short labels whose last one always holds a single value.</summary>
    internal static bool HasDefinitionShape(List<List<string>> grid)
    {
        if (grid.Count < DefinitionMinGroupRows) return false;
        int width = grid[0].Count;
        if (width is < 2 or > DefinitionMaxColumns) return false;
        int start = IsDefinitionHeader(grid[0]) ? 1 : 0, dataRows = grid.Count - start;
        if (dataRows < DefinitionMinDataRows) return false;

        int complete = 0, values = 0;
        for (int r = start; r < grid.Count; r++)
        {
            var row = grid[r];
            if (row.Count != width) return false;
            string value = row[^1].Trim();
            if (value.Length == 0 || !IsDefinitionValue(value)) return false;
            if (PdfTableCore.IsCellValueText(value)) values++;
            if (row.TrueForAll(Filled)) complete++;
            for (int c = 0; c < width - 1; c++) if (Filled(row[c]) && !IsShortLabel(row[c])) return false;
        }
        if (width == DefinitionMaxColumns && values * 100 < dataRows * DefinitionMinValueRowPercent) return false;
        return complete >= 2 && complete * 100 >= dataRows * DefinitionMinCompleteRowPercent;
    }

    private static bool IsDefinitionHeader(List<string> row)
    {
        if (row.Count == 0 || row.Exists(cell => Filled(cell) && !IsShortLabel(cell))) return false;
        return Filled(row[0]) ? NamesAColumn(row[0]) : row.Skip(1).Any(NamesAColumn);
    }

    private static bool NamesAColumn(string text) =>
        CharCount(text.Trim()) >= DefinitionMinColumnNameChars && text.Any(char.IsLetter);

    private static bool IsShortLabel(string text)
    {
        string label = text.Trim();
        int chars = CharCount(label);
        return chars is > 0 and <= DefinitionMaxLabelChars && SplitWhitespace(label).Count() <= DefinitionMaxLabelWords
            && (chars <= DefinitionMaxNumericLabelChars || label.Any(char.IsLetter));
    }

    private static bool IsDefinitionValue(string value)
    {
        int chars = CharCount(value);
        return chars <= DefinitionMaxValueChars && !value.Any(char.IsWhiteSpace)
            && (PdfTableCore.IsCellValueText(value) || value.Any(char.IsLetter)
                || chars <= DefinitionMaxSymbolValueChars && !value.Any(char.IsLetterOrDigit));
    }

    /// <summary>Whether most rows below the first have a word in every column.</summary>
    private static bool TracksAlignAcrossRows(List<HocrWord> region, List<uint> columns)
    {
        int width = columns.Count;
        if (width is < 2 or > DefinitionMaxColumns || region.Count < width * DefinitionMinDataRows) return false;
        var rows = PdfTableCore.DetectRows(region, RegionRowThresholdRatio);
        if (rows.Count < DefinitionMinGroupRows) return false;

        var filled = new bool[rows.Count, width];
        foreach (var word in region)
        {
            uint y = word.Top + word.Height / 2, x = word.Left + word.Width / 2;
            int column = 0;
            while (column + 1 < width && x >= columns[column] + SaturatingSub(columns[column + 1], columns[column]) / 2) column++;
            filled[NearestRow(rows, y), column] = true;
        }
        int aligned = 0;
        for (int r = 1; r < rows.Count; r++)
        {
            int c = 0;
            while (c < width && filled[r, c]) c++;
            if (c == width) aligned++;
        }
        return aligned * 100 >= (rows.Count - 1) * DefinitionMinAlignedRowPercent;
    }

    /// <summary>The index of the row centre nearest to a height; the centres are sorted, and the first wins a tie.</summary>
    private static int NearestRow(List<uint> rows, uint y)
    {
        int at = rows.BinarySearch(y);
        if (at >= 0) return at;
        at = ~at;
        if (at == 0) return 0;
        return at == rows.Count || AbsDiff(rows[at - 1], y) <= AbsDiff(rows[at], y) ? at - 1 : at;
    }

    /// <summary>
    /// Reads a region no other rule took as one or more definition grids beside each other, choosing the grouping of
    /// its columns that keeps the most rows. Null when some part of it does not read as one.
    /// </summary>
    private static List<Table>? SegmentDefinitionRegion(
        List<HocrWord> region, float pageHeight, uint pageNumber, bool allowSingleColumn, List<PdfPath> paths)
    {
        if (IsStackedFractionRegion(region, PdfTableCore.MultiCellTokenRows(region, RegionRowThresholdRatio))) return null;
        var tracks = DefinitionTracks(region);
        if (tracks.Count is < 2 or > DefinitionMaxRegionTracks) return null;

        // best[i] is the best grouping of the tracks from i on; a track may stay out between two others.
        var best = new DefinitionGrouping?[tracks.Count + 1];
        best[tracks.Count] = new DefinitionGrouping(0, 0, 0, null, null);
        for (int start = tracks.Count - 1; start >= 0; start--)
        {
            Cancel.ThrowIfRequested();
            var chosen = start > 0 && start + 1 < tracks.Count ? best[start + 1] : null;
            if (start == 0 || !CutCrossesWord(region, CutBetween(tracks, start)))
                for (int end = start + 2; end <= Math.Min(tracks.Count, start + DefinitionMaxGroupTracks); end++)
                {
                    if (best[end] is not { } rest) continue;
                    if (end < tracks.Count && CutCrossesWord(region, CutBetween(tracks, end))) continue;
                    if (ReconstructDefinitionGroup(region, tracks, start, end, pageHeight, pageNumber, allowSingleColumn, paths)
                        is not { } table) continue;
                    var candidate = new DefinitionGrouping(
                        table.Cells.Count + rest.Rows, end - start + rest.Tracks, 1 + rest.Groups, table, rest);
                    if (chosen is null || candidate.BetterThan(chosen)) chosen = candidate;
                }
            best[start] = chosen;
        }

        var tables = new List<Table>();
        for (var group = best[0]; group?.Table is { } table; group = group.Rest) tables.Add(table);
        return tables.Count > 0 ? tables : null;
    }

    private sealed record DefinitionGrouping(int Rows, int Tracks, int Groups, Table? Table, DefinitionGrouping? Rest)
    {
        internal bool BetterThan(DefinitionGrouping other) =>
            Rows != other.Rows ? Rows > other.Rows
            : Tracks != other.Tracks ? Tracks > other.Tracks
            : Groups < other.Groups;
    }

    private static List<DefinitionTrack> DefinitionTracks(List<HocrWord> region)
    {
        var tracks = new List<DefinitionTrack>();
        foreach (var word in region.OrderBy(w => w.Left))
        {
            if (tracks.Count > 0 && word.Left - tracks[^1].Left <= DefinitionTrackTolerance)
                tracks[^1] = new DefinitionTrack(tracks[^1].Left, Math.Max(tracks[^1].Right, word.Right), tracks[^1].Words + 1);
            else tracks.Add(new DefinitionTrack(word.Left, word.Right, 1));
        }
        tracks.RemoveAll(track => track.Words < 2);
        return tracks;
    }

    /// <summary>The line that parts the tracks before <paramref name="index"/> from those after it.</summary>
    private static uint CutBetween(List<DefinitionTrack> tracks, int index)
    {
        uint left = tracks[index - 1].Center, right = tracks[index].Center;
        return left + SaturatingSub(right, left) / 2;
    }

    private static bool CutCrossesWord(List<HocrWord> region, uint cut) =>
        region.Exists(w => w.Left < cut && w.Left + w.Width / 2 >= cut);

    private static Table? ReconstructDefinitionGroup(
        List<HocrWord> region, List<DefinitionTrack> tracks, int start, int end,
        float pageHeight, uint pageNumber, bool allowSingleColumn, List<PdfPath> paths)
    {
        uint low = start == 0 ? 0 : CutBetween(tracks, start), high = end >= tracks.Count ? uint.MaxValue : CutBetween(tracks, end);
        var words = region.FindAll(w => w.Left + w.Width / 2 >= low && w.Left + w.Width / 2 < high);
        if (words.Count == 0) return null;
        int rules = HorizontalRulesForRegions(paths, new List<List<HocrWord>> { words }, pageHeight)[0];
        uint spacing = uint.MaxValue;
        for (int i = start + 1; i < end; i++) spacing = Math.Min(spacing, tracks[i].Left - tracks[i - 1].Left);

        foreach (uint threshold in new[] { Math.Max(spacing / 2, 1), Math.Max(spacing, 1) }.Distinct())
        {
            if (ReconstructDefinitionGrid(words, pageHeight, pageNumber, allowSingleColumn, rules, threshold)
                is not { } result) continue;
            if (HasDefinitionShape(result.Table.Cells)
                && (result.WrappedHeader || TracksAlignAcrossRows(words, result.Columns))) return result.Table;
        }
        return null;
    }

    private static (Table Table, List<uint> Columns, bool WrappedHeader)? ReconstructDefinitionGrid(
        List<HocrWord> region, float pageHeight, uint pageNumber, bool allowSingleColumn, int horizontalRules, uint columnGap)
    {
        var (grid, columns) = PdfTableCore.Reconstruct(region, columnGap, RegionRowThresholdRatio);
        RepairSplitNumericTrack(grid, region, columns);
        if (grid.Count == 0 || grid[0].Count == 0) return null;
        if (PostProcessTable(grid, layoutGuided: true, allowSingleColumn, columns, definitionGrid: true)
            is not { } processed) return null;
        var cells = processed.Cells;
        bool wrappedHeader = CollapseWrappedDefinitionHeader(ref cells);
        RepairHeuristicHeaderDelimiters(cells);
        if (cells.Count <= 1 || LooksLikeCodeListing(cells) || IsAxisTickGrid(cells)
            || !IsWellFormedDefinitionGrid(cells, region, columns, horizontalRules)) return null;
        string markdown = TableToMarkdown(cells);
        if (markdown.Trim().Length == 0) return null;
        var table = new Table
        {
            Cells = cells, Markdown = markdown, PageNumber = pageNumber, BoundingBox = RegionBoundingBox(region, pageHeight),
        };
        return (table, columns, wrappedHeader);
    }

    private static bool IsWellFormedDefinitionGrid(
        List<List<string>> grid, List<HocrWord> region, List<uint> columns, int horizontalRules) =>
        IsWellFormedTable(grid, skipColumnarProseGuard: true, definitionGrid: true)
        && ShortGridHasPositiveTableEvidence(grid)
        && (horizontalRules >= MinHorizontalRulesForAdmission
            || StraddledBoundaryRatio(region, columns) < MaxStraddledBoundaryRatio);

    /// <summary>Joins a header whose value label sits a line above its other labels.</summary>
    private static bool CollapseWrappedDefinitionHeader(ref List<List<string>> grid)
    {
        if (grid.Count < DefinitionMinGroupRows) return false;
        int width = grid[0].Count;
        if (width < 2 || grid[1].Count != width) return false;
        if (grid[0].Take(width - 1).Any(Filled) || !Filled(grid[0][^1])
            || !grid[1].Take(width - 1).Any(Filled) || Filled(grid[1][^1])) return false;
        var collapsed = new List<List<string>> { MergeRowsColumnwise(grid.GetRange(0, 2), width) };
        collapsed.AddRange(grid.GetRange(2, grid.Count - 2));
        if (!HasDefinitionShape(collapsed)) return false;
        grid = collapsed;
        return true;
    }

    /// <summary>Puts definition grids that continue each other down the page back together.</summary>
    private static List<Table> StitchDefinitionTables(List<Table> tables, HashSet<Table> definitions)
    {
        if (definitions.Count < 2) return tables;
        var stacked = new List<Table>();
        foreach (var table in tables.Where(definitions.Contains)
                     .OrderByDescending(t => t.BoundingBox?.Y1 ?? double.NegativeInfinity)
                     .ThenBy(t => t.BoundingBox?.X0 ?? double.PositiveInfinity))
        {
            var previous = stacked.FindLast(candidate => ContinuesDefinitionTable(candidate, table));
            if (previous is null) { stacked.Add(table); continue; }
            bool repeated = IsDefinitionHeader(table.Cells[0]) && table.Cells[0].SequenceEqual(previous.Cells[0]);
            previous.Cells.AddRange(table.Cells.Skip(repeated ? 1 : 0));
            previous.Markdown = XRay.Content.Rendering.RenderCommon.RenderTableMarkdown(previous.Cells, previous.HasHeader);
            BoundingBox a = previous.BoundingBox!, b = table.BoundingBox!;
            previous.BoundingBox = new BoundingBox
            {
                X0 = Math.Min(a.X0, b.X0), Y0 = Math.Min(a.Y0, b.Y0), X1 = Math.Max(a.X1, b.X1), Y1 = Math.Max(a.Y1, b.Y1),
            };
        }
        var result = new List<Table>(tables.Count);
        int next = 0;
        foreach (var table in tables)
        {
            if (!definitions.Contains(table)) result.Add(table);
            else if (next < stacked.Count) result.Add(stacked[next++]);
        }
        return result;
    }

    private static bool ContinuesDefinitionTable(Table previous, Table next)
    {
        if (previous.BoundingBox is not { } a || next.BoundingBox is not { } b) return false;
        if (previous.Cells[0].Count != next.Cells[0].Count
            || !HasDefinitionShape(previous.Cells) || !HasDefinitionShape(next.Cells)) return false;
        if (IsDefinitionHeader(next.Cells[0]) && !next.Cells[0].SequenceEqual(previous.Cells[0])) return false;
        if (Math.Abs(a.X0 - b.X0) > DefinitionStitchTrackTolerance
            || Math.Abs(a.X1 - b.X1) > DefinitionStitchTrackTolerance) return false;
        double gap = a.Y0 - b.Y1;
        double pitch = Math.Max(1.0, Math.Max((a.Y1 - a.Y0) / previous.Cells.Count, (b.Y1 - b.Y0) / next.Cells.Count));
        return gap >= 0 && gap <= pitch * DefinitionMaxStitchGapRows;
    }
}
