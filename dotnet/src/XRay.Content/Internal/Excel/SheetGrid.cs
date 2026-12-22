using System.Text;
using XRay.Content.Core;
using XRay.Content.Types;

namespace XRay.Content.Internal.Excel;

/// <summary>What the sheets of one workbook share while they are read: its limits and its warnings.</summary>
internal sealed class WorkbookBudget
{
    private readonly long _maxFormulaText;
    private long _formulaText;

    public WorkbookBudget(SecurityLimits? limits)
    {
        Limits = limits ?? new SecurityLimits();
        Security = new SecurityBudget(Limits);
        _maxFormulaText = Limits.MaxContentSize;
    }

    public SecurityLimits Limits { get; }
    public SecurityBudget Security { get; }
    public List<ProcessingWarning> Warnings { get; } = new();

    public void Warn(string message) => Warnings.Add(new ProcessingWarning { Source = "excel", Message = message });

    public bool TryAddFormulaText(int length)
    {
        if (_formulaText + length > _maxFormulaText) return false;
        _formulaText += length;
        return true;
    }
}

/// <summary>
/// What a sheet does not show. Port of the visibility hints in <c>extraction/excel/final_view.rs</c>.
/// </summary>
internal sealed class SheetVisibility
{
    public HashSet<int> HiddenRows { get; } = new();
    public List<(int First, int Last)> HiddenColumns { get; } = new();

    /// <summary>Merged ranges, of which only the first cell shows.</summary>
    public List<(int FirstRow, int FirstCol, int LastRow, int LastCol)> Merged { get; } = new();
}

/// <summary>
/// Collects a sheet's cells and turns them into the dense grid between its first and last used cell.
/// The grid is charged to the table-cell budget as it grows, before any of it is built: two cells at
/// opposite corners declare billions. Port of the preflight in <c>extraction/excel/table_budget.rs</c>
/// and of <c>unavailable_formulas.rs</c>.
/// </summary>
/// <param name="budget">The workbook's budget.</param>
/// <param name="name">The sheet's name, for warnings.</param>
/// <param name="keepLeadingRows">Over the budget, keep the rows that fit; otherwise the sheet is left out.</param>
internal sealed class SheetGrid(WorkbookBudget budget, string name, bool keepLeadingRows = false)
{
    /// <summary>The most cells a grid may span, whatever limit is configured.</summary>
    private const long MaxGridCells = 100_000_000;

    /// <summary>When set, <see cref="Build"/> leaves out what the sheet hides.</summary>
    public SheetVisibility? Visibility { get; init; }

    private readonly record struct State(
        int Cells, long Rows, int RowMin, int RowMax, int ColMin, int ColMax, long Charged, SecurityBudget.Charges Charges);

    private readonly List<(int Row, int Col, string Value)> _cells = new();
    private readonly State _start = new(0, 0, int.MaxValue, -1, int.MaxValue, -1, 0, budget.Security.CurrentCharges);
    private int _rowMin = int.MaxValue, _rowMax = -1, _colMin = int.MaxValue, _colMax = -1;
    private long _charged, _rows;
    private int _row = -1;
    private State _beforeRow;
    private int _missingFormulas, _emptyFormulas;

    /// <summary>Whether the budget is used up, so that nothing more of the sheet is taken.</summary>
    public bool IsFull { get; private set; }

    /// <summary>The first cell of the grid.</summary>
    public (int Row, int Col) Origin => (_rowMin, _colMin);

    /// <summary>Take a cell. An empty value takes its place in the grid too.</summary>
    public void Add(int row, int col, string value)
    {
        if (IsFull || row < 0 || col < 0) return;
        budget.Security.Step();
        if (row != _row)
        {
            _row = row;
            _beforeRow = new State(_cells.Count, _rows++, _rowMin, _rowMax, _colMin, _colMax, _charged, budget.Security.CurrentCharges);
        }

        _rowMin = Math.Min(_rowMin, row);
        _rowMax = Math.Max(_rowMax, row);
        _colMin = Math.Min(_colMin, col);
        _colMax = Math.Max(_colMax, col);
        long size = (_rowMax - (long)_rowMin + 1) * (_colMax - (long)_colMin + 1);
        if (size > _charged && (size > MaxGridCells || !budget.Security.TryAddCells(size - _charged)))
        {
            Stop();
            return;
        }
        _charged = Math.Max(_charged, size);
        budget.Security.AccountText(Encoding.UTF8.GetByteCount(value));
        _cells.Add((row, col, value));
    }

    /// <summary>
    /// Take a formula cell that holds no saved result: it is written as the formula, since nothing here
    /// evaluates one.
    /// </summary>
    public void AddFormulaWithoutResult(int row, int col, string formula)
    {
        if (IsFull || formula.Length == 0) return;
        // ODS writes a formula behind the name of its language: `of:=SUM([.A1])`.
        int assign = formula.IndexOf(":=", StringComparison.Ordinal);
        if (assign > 0 && formula.AsSpan(0, assign).IndexOfAnyExcept(AsciiLettersAndDigits) < 0) formula = formula[(assign + 2)..];
        else if (formula[0] == '=') formula = formula[1..];

        if (!budget.TryAddFormulaText(formula.Length + 1))
        {
            _emptyFormulas++;
            return;
        }
        Add(row, col, "=" + formula);
        if (!IsFull) _missingFormulas++;
    }

    private static readonly System.Buffers.SearchValues<char> AsciiLettersAndDigits =
        System.Buffers.SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789");

    private void Stop()
    {
        IsFull = true;
        var kept = keepLeadingRows ? _beforeRow : _start;
        budget.Security.Restore(kept.Charges);
        _cells.RemoveRange(kept.Cells, _cells.Count - kept.Cells);
        (_rowMin, _rowMax, _colMin, _colMax) = (kept.RowMin, kept.RowMax, kept.ColMin, kept.ColMax);
        budget.Warn(_cells.Count > 0
            ? $"Sheet '{name}' was cut after {kept.Rows} rows: the rest did not fit in the remaining table-cell budget "
              + $"(`security_limits.max_table_cells` is {budget.Limits.MaxTableCells}); raise the limit to extract it all"
            : $"Sheet '{name}' was skipped: its cells did not fit in the remaining table-cell budget "
              + $"(`security_limits.max_table_cells` is {budget.Limits.MaxTableCells}); raise the limit to extract it");
    }

    /// <summary>The grid, or <c>null</c> for a sheet without cells.</summary>
    public List<List<string>>? Build()
    {
        if (_missingFormulas > 0)
            budget.Warn($"Sheet '{name}' has {_missingFormulas} formula {Cells(_missingFormulas)} with no saved result; "
                + "shown as the formula text prefixed with '=' (formulas are not evaluated)");
        if (_emptyFormulas > 0)
            budget.Warn($"Sheet '{name}' has {_emptyFormulas} formula {Cells(_emptyFormulas)} with no saved result that were "
                + "left empty: their formula text would exceed the content size limit (`security_limits.max_content_size`)");
        if (_cells.Count == 0) return null;

        int width = _colMax - _colMin + 1;
        var grid = new List<List<string>>(_rowMax - _rowMin + 1);
        for (int row = _rowMin; row <= _rowMax; row++)
        {
            Cancel.Every(grid.Count, 0xFF);
            var values = new List<string>(width);
            for (int col = 0; col < width; col++) values.Add("");
            grid.Add(values);
        }
        foreach (var (row, col, value) in _cells) grid[row - _rowMin][col - _colMin] = value;
        if (Visibility is { } visibility) RemoveHidden(grid, visibility);
        return grid.Count == 0 || grid[0].Count == 0 ? null : grid;
    }

    private void RemoveHidden(List<List<string>> grid, SheetVisibility visibility)
    {
        foreach (var range in visibility.Merged)
            for (int row = Math.Max(range.FirstRow, _rowMin); row <= Math.Min(range.LastRow, _rowMax); row++)
                for (int col = Math.Max(range.FirstCol, _colMin); col <= Math.Min(range.LastCol, _colMax); col++)
                {
                    budget.Security.Step();
                    if (row != range.FirstRow || col != range.FirstCol) grid[row - _rowMin][col - _colMin] = "";
                }

        var hidden = new bool[grid[0].Count];
        foreach (var (first, last) in visibility.HiddenColumns)
            for (int col = Math.Max(first, _colMin); col <= Math.Min(last, _colMax); col++)
            {
                budget.Security.Step();
                hidden[col - _colMin] = true;
            }

        int index = _rowMin;
        grid.RemoveAll(_ => visibility.HiddenRows.Contains(index++));
        if (!hidden.Contains(true)) return;
        for (int row = 0; row < grid.Count; row++) grid[row] = grid[row].Where((_, col) => !hidden[col]).ToList();
    }

    private static string Cells(int count) => count == 1 ? "cell" : "cells";
}
