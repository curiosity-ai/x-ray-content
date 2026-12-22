using XRay.Content.Types;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// Two tables beside each other whose descriptions wrap over several lines, which together were turned down as one
/// grid. Port of `reconstruct_rejected_side_by_side` and `collapse_wrapped_financial_records` (`pdf/native/table.rs`).
/// </summary>
internal static partial class PdfTableReconstruct
{
    private const int WrappedRecordMinCollapsed = 3;
    private const uint WrappedHeadingMinPitchPercent = 150;

    private static List<Table> ReconstructRejectedSideBySide(
        List<HocrWord> region, float pageHeight, uint pageNumber, bool allowSingleColumn, int horizontalRules)
    {
        if (SplitSideBySideRegion(region) is not { } split || Child(split.Left) is not { } left
            || Child(split.Right) is not { } right
            || !(left.Collapsed || right.Collapsed)
            || !SideTablesHaveIndependentShape(left.Table, right.Table)) return new List<Table>();
        var (normalizedLeft, normalizedRight) = NormalizeSideBySideFinancialTables(left.Table, right.Table);
        return new List<Table> { normalizedLeft, normalizedRight };

        (Table Table, bool Collapsed)? Child(List<HocrWord> side)
        {
            if (side.Count == 0) return null;
            uint medianHeight = PdfTableCore.MedianWordHeight(side);
            var (grid, columns) = ReconstructRegionGrid(side, medianHeight * SideBySideChildGapHeightMultiplier);
            if (Admit(grid.ConvertAll(row => new List<string>(row)), new List<uint>(columns)) is { } table)
                return (table, false);
            if (GridRowGeometry(side, grid.Count) is not { } geometry
                || CollapseWrappedFinancialRecords(grid, geometry, medianHeight / 2) is not { } collapsed) return null;
            return Admit(collapsed, columns) is { } wrapped ? (wrapped, true) : null;

            Table? Admit(List<List<string>> cells, List<uint> positions) => AdmitRegionGrid(
                side, cells, positions, pageHeight, pageNumber, allowSingleColumn, horizontalRules, out _);
        }
    }

    /// <summary>Where each row of the grid starts and lies, or null when the rows cannot be matched to the grid.</summary>
    private static List<(uint Left, uint Center)>? GridRowGeometry(List<HocrWord> region, int gridRows)
    {
        var positions = PdfTableCore.TableRowPositions(region, RegionRowThresholdRatio, PdfTableCore.MedianWordHeight(region));
        var lefts = new uint?[positions.Count];
        foreach (var word in region)
        {
            int row = PdfTableCore.FindRowIndex(positions, word);
            if (row >= 0) lefts[row] = Math.Min(lefts[row] ?? uint.MaxValue, word.Left);
        }
        var geometry = new List<(uint, uint)>();
        for (int i = 0; i < lefts.Length; i++) if (lefts[i] is { } left) geometry.Add((left, positions[i]));
        return geometry.Count == gridRows ? geometry : null;
    }

    /// <summary>
    /// Joins the lines of each description onto the row that carries its figures. A line at the outer edge starts a
    /// new record; one set apart from the row above it, with the next line no deeper, is a heading and stays alone.
    /// </summary>
    internal static List<List<string>>? CollapseWrappedFinancialRecords(
        List<List<string>> grid, List<(uint Left, uint Center)> geometry, uint indentTolerance)
    {
        if (grid.Count == 0 || grid.Count != geometry.Count) return null;
        int width = grid[0].Count;
        if (width < WrappedFinancialColumns - 1 || grid.Exists(row => row.Count != width)) return null;

        uint outdent = geometry.Min(row => row.Left);
        var pitches = new List<uint>();
        for (int i = 1; i < geometry.Count; i++) pitches.Add(SaturatingSub(geometry[i].Center, geometry[i - 1].Center));
        pitches.Sort();
        uint pitch = pitches.Count > 0 ? pitches[pitches.Count / 2] : 0;

        var rows = new List<List<string>>(grid.Count);
        var pending = new List<string>();
        uint? headingLeft = null;
        int collapsed = 0;
        for (int index = 0; index < grid.Count; index++)
        {
            var row = grid[index];
            string descriptor = row[0].Trim();
            bool outdented = geometry[index].Left <= outdent + indentTolerance;
            bool endsHeading = headingLeft is { } left && geometry[index].Left <= left + indentTolerance;
            if (row.Skip(1).Any(value => IsNumericWord(value.Trim())))
            {
                if (endsHeading || descriptor.Length > 0 && outdented) Flush();
                if (pending.Count > 0) collapsed++;
                if (descriptor.Length > 0) pending.Add(descriptor);
                var record = new List<string>(row) { [0] = string.Join(' ', pending) };
                pending.Clear();
                rows.Add(record);
                headingLeft = null;
            }
            else if (descriptor.Length > 0 && !row.Skip(1).Any(Filled))
            {
                if (endsHeading || outdented) Flush();
                bool startsEntry = pending.Count == 0;
                pending.Add(descriptor);
                if (pending.Count > WrappedFinancialMaxContinuationRows) return null;
                bool setApart = index > 0 && pitch > 0
                    && SaturatingSub(geometry[index].Center, geometry[index - 1].Center) * 100UL
                        > pitch * (ulong)WrappedHeadingMinPitchPercent;
                headingLeft = startsEntry && setApart ? geometry[index].Left : null;
            }
            else
            {
                Flush();
                rows.Add(new List<string>(row));
                headingLeft = null;
            }
        }
        Flush();
        if (collapsed < WrappedRecordMinCollapsed) return null;
        if (width == WrappedFinancialColumns - 1) PreserveRepeatedIssuerRows(rows);
        return rows;

        void Flush()
        {
            if (pending.Count == 0) return;
            var row = Enumerable.Repeat("", width).ToList();
            row[0] = string.Join(' ', pending);
            pending.Clear();
            rows.Add(row);
        }
    }
}
