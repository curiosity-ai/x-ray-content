using XRay.Content.Core;
using XRay.Content.Internal.Tables;

namespace XRay.Content.Internal.Excel;

/// <summary>
/// What a sheet does not show, and the removal of it from the sheet's cells. Port of the visibility
/// hints in <c>extraction/excel/final_view.rs</c>.
/// </summary>
internal sealed class SheetVisibility
{
    public HashSet<int> HiddenRows { get; } = new();
    public List<(int First, int Last)> HiddenColumns { get; } = new();

    /// <summary>Merged ranges, of which only the first cell shows.</summary>
    public List<(int FirstRow, int FirstCol, int LastRow, int LastCol)> Merged { get; } = new();

    /// <summary>Whether the row or the column of a cell is hidden.</summary>
    public bool Hides(int row, int col) => HiddenRows.Contains(row) || HiddenColumns.Any(c => col >= c.First && col <= c.Last);

    /// <summary>
    /// Take the hidden cells out of <paramref name="cells"/>, which are ordered by row and column, and
    /// close the gaps their rows and columns leave. Null when nothing of the used range shows.
    /// </summary>
    public GridBox? RemoveHidden(List<PlacedCell> cells, GridBox box, SecurityBudget budget)
    {
        BlankMerged(cells, budget);

        var rows = HiddenRows.Where(r => r >= box.FirstRow && r <= box.LastRow).ToArray();
        Array.Sort(rows);
        var columnSet = new SortedSet<int>();
        foreach (var (first, last) in HiddenColumns)
            for (int col = Math.Max(first, box.FirstCol); col <= Math.Min(last, box.LastCol); col++)
            {
                if (!budget.Continue()) break;
                columnSet.Add(col);
            }
        var columns = columnSet.ToArray();

        int kept = 0;
        for (int i = 0; i < cells.Count; i++)
        {
            Cancel.Every(i, 0xFFF);
            var cell = cells[i];
            int row = Array.BinarySearch(rows, cell.Row), col = Array.BinarySearch(columns, cell.Col);
            if (row >= 0 || col >= 0) continue;
            // The complement is how many hidden ones come before.
            cells[kept++] = cell with { Row = cell.Row - ~row, Col = cell.Col - ~col };
        }
        cells.RemoveRange(kept, cells.Count - kept);

        box = box with { LastRow = box.LastRow - rows.Length, LastCol = box.LastCol - columns.Length };
        return box.LastRow < box.FirstRow || box.LastCol < box.FirstCol ? null : box;
    }

    private void BlankMerged(List<PlacedCell> cells, SecurityBudget budget)
    {
        bool any = false;
        foreach (var range in Merged)
        {
            int row = range.FirstRow;
            while (row <= range.LastRow)
            {
                if (!budget.Continue()) return;
                int at = LowerBound(cells, row, range.FirstCol);
                if (at == cells.Count) break;
                if (cells[at].Row > row)
                {
                    row = cells[at].Row;
                    continue;
                }
                for (; at < cells.Count && cells[at].Row == row && cells[at].Col <= range.LastCol; at++)
                {
                    if (!budget.Continue()) return;
                    if (row == range.FirstRow && cells[at].Col == range.FirstCol) continue;
                    cells[at] = cells[at] with { Text = "" };
                    any = true;
                }
                if (row == int.MaxValue) break;
                row++;
            }
        }
        if (any) cells.RemoveAll(c => c.Text.Length == 0);
    }

    private static int LowerBound(List<PlacedCell> cells, int row, int col)
    {
        int low = 0, high = cells.Count;
        while (low < high)
        {
            int mid = (low + high) >> 1;
            if (cells[mid].Row < row || (cells[mid].Row == row && cells[mid].Col < col)) low = mid + 1;
            else high = mid;
        }
        return low;
    }
}
