using System.Globalization;
using System.Text;
using XRay.Content.Core;
using XRay.Content.Internal.Excel;
using XRay.Content.Types;

namespace XRay.Content.Internal.Tables;

/// <summary>
/// What is left of <see cref="SecurityLimits.MaxTableCells"/> while a document is read, and the
/// account of what had to be left out once it is gone.
/// </summary>
/// <remarks>
/// <para>
/// This limit truncates rather than refuses: a workbook one row past it is still a
/// workbook its reader wants, so extraction keeps the cells in reading order up to the limit, stops
/// there, and says so in a <see cref="ProcessingWarning"/>. Upstream arrived at the same rule
/// (<c>extraction/excel/table_budget.rs</c>) at row granularity; here the last row may be partial.
/// </para>
/// <para>
/// <strong>Only a cell that holds something counts.</strong> A sheet whose data is A1 and XFD1048576
/// declares seventeen billion cells and has two. The blanks still cost memory once a grid is laid
/// out, so they are bounded separately: a grid may have <see cref="SlotsPerCell"/> slots for each
/// cell it holds, plus a share of a document-wide pool as large as the limit. A grid that asks for
/// more loses its wholly blank rows and columns first, which loses no content, and only then its
/// last rows.
/// </para>
/// </remarks>
internal sealed class CellAllowance
{
    /// <summary>Grid positions, blank ones included, that each filled cell pays for.</summary>
    private const long SlotsPerCell = 4;

    /// <summary>Names listed in one warning before the rest are only counted.</summary>
    private const int MaxNamed = 20;

    private readonly long _limit;
    private long _taken;
    private long _spareSlots;
    private readonly List<string> _cut = new();
    private readonly List<string> _leftOut = new();
    private readonly List<string> _compacted = new();
    private readonly List<string> _tooSparse = new();

    public CellAllowance(long limit)
    {
        _limit = Math.Max(0, limit);
        // Leaves headroom for the sums below when the caller asked for no limit at all.
        _spareSlots = Math.Min(_limit, long.MaxValue / 4);
    }

    /// <summary>Filled cells kept so far.</summary>
    public long Taken => _taken;

    /// <summary>Whether a cell had to be refused. Everything after it is left out as well.</summary>
    public bool Exhausted { get; private set; }

    /// <summary>Filled cells there is still room for.</summary>
    public long Remaining => _limit - _taken;

    /// <summary>Claim room for one filled cell; false once the limit is reached.</summary>
    public bool TryTake()
    {
        if (_taken >= _limit)
        {
            Exhausted = true;
            return false;
        }
        _taken++;
        return true;
    }

    /// <summary>Record that <paramref name="what"/> was read only in part.</summary>
    public void NoteCut(string what) => _cut.Add(what);

    /// <summary>Record that <paramref name="what"/> holds cells and none of them were read.</summary>
    public void NoteLeftOut(string what) => _leftOut.Add(what);

    /// <summary>
    /// Charge a table that is already laid out, trimming it to what is left. Returns the table to
    /// use, which is <paramref name="rows"/> itself when nothing had to go.
    /// </summary>
    /// <param name="rows">The table, one list per row. Not modified.</param>
    /// <param name="what">How a warning names the table.</param>
    public List<List<string>> Fit(List<List<string>> rows, string what)
    {
        int width = 0;
        long filled = 0;
        int cutRow = -1, cutCol = 0;
        for (int r = 0; r < rows.Count && cutRow < 0; r++)
        {
            Cancel.Every(r, 0xFF);
            var row = rows[r];
            for (int c = 0; c < row.Count; c++)
            {
                if (row[c].Length == 0) continue;
                if (!TryTake()) { cutRow = r; cutCol = c; break; }
                filled++;
            }
            width = Math.Max(width, row.Count);
        }

        if (cutRow >= 0)
        {
            if (filled == 0)
            {
                NoteLeftOut(what);
                return new List<List<string>>();
            }
            var kept = rows.GetRange(0, cutRow);
            if (cutCol > 0 && rows[cutRow].Take(cutCol).Any(c => c.Length > 0))
                kept.Add(rows[cutRow].GetRange(0, cutCol));
            NoteCut($"{what} (after {Count(kept.Count, "row")})");
            rows = kept;
        }

        if (ClaimSlots(rows.Count, width, filled)) return rows;

        var cells = new List<PlacedCell>();
        for (int r = 0; r < rows.Count; r++)
            for (int c = 0; c < rows[r].Count; c++)
                if (rows[r][c].Length > 0) cells.Add(new PlacedCell(r, c, rows[r][c]));
        return LayOutCompact(cells, what);
    }

    /// <summary>
    /// Lay cells out as the dense grid their bounding box describes, or without its blank rows and
    /// columns when that box is far larger than what it holds.
    /// </summary>
    /// <param name="cells">Filled cells ordered by row and then column, one per position.</param>
    /// <param name="box">The used range, which may reach past the filled cells.</param>
    /// <param name="what">How a warning names the table.</param>
    internal List<List<string>> LayOut(List<PlacedCell> cells, GridBox box, string what)
    {
        long height = (long)box.LastRow - box.FirstRow + 1;
        long width = (long)box.LastCol - box.FirstCol + 1;
        if (!ClaimSlots(height, width, cells.Count)) return LayOutCompact(cells, what);

        var grid = new List<List<string>>((int)height);
        int at = 0;
        for (int r = box.FirstRow; r <= box.LastRow; r++)
        {
            Cancel.Every(r, 0xFF);
            var row = new List<string>((int)width);
            for (int c = box.FirstCol; c <= box.LastCol; c++)
                row.Add(at < cells.Count && cells[at].Row == r && cells[at].Col == c ? cells[at++].Text : "");
            grid.Add(row);
            if (r == int.MaxValue) break;
        }
        return grid;
    }

    private List<List<string>> LayOutCompact(List<PlacedCell> cells, string what)
    {
        if (cells.Count == 0) return new List<List<string>>();

        // Each row costs the width of every column used up to it, so a sheet that is a long
        // diagonal is still quadratic without its blank rows and columns. Stop at the last row
        // whose rectangle fits.
        var columns = new HashSet<int>();
        long rows = 0;
        int end = 0;
        while (end < cells.Count)
        {
            Cancel.ThrowIfRequested();
            int next = end;
            int columnsBefore = columns.Count;
            while (next < cells.Count && cells[next].Row == cells[end].Row) columns.Add(cells[next++].Col);
            if (!SlotsFit(rows + 1, columns.Count, next))
            {
                if (columns.Count != columnsBefore)
                {
                    columns.Clear();
                    for (int i = 0; i < end; i++) columns.Add(cells[i].Col);
                }
                break;
            }
            rows++;
            end = next;
        }
        ClaimSlots(rows, columns.Count, end);

        var order = columns.ToArray();
        Array.Sort(order);
        var position = new Dictionary<int, int>(order.Length);
        for (int i = 0; i < order.Length; i++) position[order[i]] = i;

        var grid = new List<List<string>>((int)rows);
        List<string>? current = null;
        for (int i = 0; i < end; i++)
        {
            Cancel.Every(i, 0xFFF);
            if (i == 0 || cells[i].Row != cells[i - 1].Row)
            {
                current = new List<string>(order.Length);
                for (int c = 0; c < order.Length; c++) current.Add("");
                grid.Add(current);
            }
            current![position[cells[i].Col]] = cells[i].Text;
        }

        if (end < cells.Count) _tooSparse.Add($"{what} (after {Count(grid.Count, "row")})");
        else _compacted.Add(what);
        return grid;
    }

    private bool SlotsFit(long rows, long columns, long filled) =>
        columns == 0 || rows <= (Saturating(filled) + _spareSlots) / columns;

    private bool ClaimSlots(long rows, long columns, long filled)
    {
        if (!SlotsFit(rows, columns, filled)) return false;
        _spareSlots -= Math.Max(0, rows * columns - Saturating(filled));
        return true;
    }

    private static long Saturating(long filled) => filled * SlotsPerCell;

    /// <summary>Add the warnings that say what was left out, naming it. Adds none when nothing was.</summary>
    public void Report(List<ProcessingWarning> warnings, string source)
    {
        // So that a document this one is inside of can pass it on.
        if (_cut.Count > 0 || _leftOut.Count > 0 || _tooSparse.Count > 0) LimitWarnings.MarkReached("max_table_cells");
        if (_cut.Count > 0 || _leftOut.Count > 0)
        {
            var sb = new StringBuilder();
            sb.Append("Extraction stopped at the limit of ").Append(Number(_limit))
              .Append(" table cells (max_table_cells); the first ").Append(Number(_taken))
              .Append(" filled cells were kept, in reading order.");
            if (_cut.Count > 0) sb.Append(" Cut short: ").Append(Names(_cut)).Append('.');
            if (_leftOut.Count > 0) sb.Append(" Left out: ").Append(Names(_leftOut)).Append('.');
            sb.Append(" Raise the limit to extract the rest.");
            warnings.Add(new ProcessingWarning { Source = source, Message = sb.ToString() });
        }
        if (_tooSparse.Count > 0)
        {
            warnings.Add(new ProcessingWarning
            {
                Source = source,
                Message = "Cells are too far apart to lay out as a table within the limit of "
                    + $"{Number(_limit)} table cells (max_table_cells); the last rows were left out. "
                    + $"Cut short: {Names(_tooSparse)}.",
            });
        }
        if (_compacted.Count > 0)
        {
            warnings.Add(new ProcessingWarning
            {
                Source = source,
                Message = "The used range is mostly blank, so blank rows and columns were left out; "
                    + $"no content was lost: {Names(_compacted)}.",
            });
        }
    }

    private static string Names(List<string> names) => names.Count <= MaxNamed
        ? string.Join(", ", names)
        : string.Join(", ", names.Take(MaxNamed)) + $" and {Number(names.Count - MaxNamed)} more";

    private static string Count(long n, string noun) => n == 1 ? $"1 {noun}" : $"{Number(n)} {noun}s";

    private static string Number(long n) => n.ToString("N0", CultureInfo.InvariantCulture);
}

/// <summary>One filled cell at its position in the source sheet.</summary>
internal readonly record struct PlacedCell(int Row, int Col, string Text);

/// <summary>An inclusive range of rows and columns.</summary>
internal readonly record struct GridBox(int FirstRow, int LastRow, int FirstCol, int LastCol);

/// <summary>
/// The filled cells of one sheet as its reader finds them, kept sparse until the sheet ends.
/// </summary>
internal sealed class SheetCells
{
    private readonly SecurityBudget _budget;
    private readonly CellAllowance _allowance;
    private readonly string _what;
    private readonly List<PlacedCell> _cells = new();
    private int _firstRow = int.MaxValue, _lastRow = -1, _firstCol = int.MaxValue, _lastCol = -1;
    private bool _ordered = true;
    private int _formulasWithoutResult;

    /// <summary>The text limit stopped the sheet and not the cell limit; it has a warning of its own.</summary>
    private bool _outOfText;

    public SheetCells(SecurityBudget budget, string sheetName)
    {
        _budget = budget;
        _allowance = budget.Cells;
        _what = $"sheet \"{sheetName}\"";
    }

    /// <summary>Whether the limit stopped this sheet before its end.</summary>
    public bool Truncated { get; private set; }

    /// <summary>Whether the sheet holds cells and the limit let none of them in.</summary>
    public bool LeftOut => Truncated && _cells.Count == 0;

    /// <summary>When set, <see cref="ToGrid"/> leaves out what the sheet hides.</summary>
    public SheetVisibility? Visibility { get; init; }

    /// <summary>The first cell of the used range.</summary>
    public (int Row, int Col) Origin => (_firstRow, _firstCol);

    /// <summary>The kept cells, in the order they were read.</summary>
    public IReadOnlyList<PlacedCell> Cells => _cells;

    /// <summary>
    /// Record a cell. An empty value only extends the used range, the way the reference reader
    /// counts it. False means the limit is reached and the reader must stop.
    /// </summary>
    public bool Add(int row, int col, string text)
    {
        if (Truncated) return false;
        if (row < 0 || col < 0) return true;
        if (text.Length > 0)
        {
            if (!_allowance.TryTake())
            {
                Truncated = true;
                return false;
            }
            // Per cell and not per distinct string: one shared string cited by every cell is
            // stored once and written out a million times.
            text = _budget.Fit(text);
            if (_budget.Stopped)
            {
                Truncated = true;
                _outOfText = true;
                if (text.Length == 0) return false;
            }
            if (_cells.Count > 0)
            {
                var last = _cells[^1];
                if (row < last.Row || (row == last.Row && col <= last.Col)) _ordered = false;
            }
            _cells.Add(new PlacedCell(row, col, text));
        }
        _firstRow = Math.Min(_firstRow, row);
        _lastRow = Math.Max(_lastRow, row);
        _firstCol = Math.Min(_firstCol, col);
        _lastCol = Math.Max(_lastCol, col);
        return true;
    }

    /// <summary>
    /// Record a formula cell that holds no saved result. It is written as the formula, since nothing
    /// here evaluates one. False means the limit is reached, as for <see cref="Add"/>.
    /// </summary>
    public bool AddFormulaWithoutResult(int row, int col, string formula)
    {
        if (formula.Length == 0) return !Truncated;
        // ODS writes a formula behind the name of its language: `of:=SUM([.A1])`.
        int assign = formula.IndexOf(":=", StringComparison.Ordinal);
        if (assign > 0 && formula.AsSpan(0, assign).IndexOfAnyExcept(AsciiLettersAndDigits) < 0) formula = formula[(assign + 2)..];
        else if (formula[0] == '=') formula = formula[1..];
        if (!Add(row, col, "=" + formula)) return false;
        _formulasWithoutResult++;
        return true;
    }

    private static readonly System.Buffers.SearchValues<char> AsciiLettersAndDigits =
        System.Buffers.SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789");

    /// <summary>The sheet's table, or null when it has no cells to show.</summary>
    /// <param name="warnings">Where to say that cells show their formula instead of a result.</param>
    public List<List<string>>? ToGrid(List<ProcessingWarning> warnings)
    {
        if (_formulasWithoutResult > 0)
            warnings.Add(new ProcessingWarning
            {
                Source = "excel",
                Message = $"{char.ToUpperInvariant(_what[0])}{_what[1..]} has {_formulasWithoutResult} formula "
                    + $"{(_formulasWithoutResult == 1 ? "cell" : "cells")} with no saved result; shown as the formula text "
                    + "prefixed with '=' (formulas are not evaluated)",
            });
        if (LeftOut)
        {
            if (!_outOfText) _allowance.NoteLeftOut(_what);
            return null;
        }
        if (_lastRow < 0) return null;

        if (!_ordered) SortAndMerge();
        if (Truncated && !_outOfText)
        {
            var last = _cells[^1];
            _allowance.NoteCut($"{_what} (after cell {CellReference.Format(last.Row, last.Col)})");
        }
        var box = new GridBox(_firstRow, _lastRow, _firstCol, _lastCol);
        if (Visibility is not null)
        {
            if (Visibility.RemoveHidden(_cells, box, _budget) is not { } shown) return null;
            box = shown;
        }
        return _allowance.LayOut(_cells, box, _what);
    }

    /// <summary>Restore reading order; where a position was written twice, the later cell stands.</summary>
    private void SortAndMerge()
    {
        var sorted = _cells.Select((cell, index) => (cell, index)).ToArray();
        Array.Sort(sorted, (a, b) =>
        {
            int c = a.cell.Row.CompareTo(b.cell.Row);
            if (c == 0) c = a.cell.Col.CompareTo(b.cell.Col);
            return c != 0 ? c : a.index.CompareTo(b.index);
        });
        _cells.Clear();
        foreach (var (cell, _) in sorted)
        {
            if (_cells.Count > 0 && _cells[^1].Row == cell.Row && _cells[^1].Col == cell.Col) _cells[^1] = cell;
            else _cells.Add(cell);
        }
        _ordered = true;
    }
}

/// <summary>Spreadsheet cell references, "A1" for row 0 and column 0.</summary>
internal static class CellReference
{
    public static string Format(int row, int col) =>
        ColumnLetters(col) + ((long)row + 1).ToString(CultureInfo.InvariantCulture);

    public static string ColumnLetters(int col)
    {
        Span<char> letters = stackalloc char[8];
        int at = letters.Length;
        long n = col;
        do
        {
            letters[--at] = (char)('A' + n % 26);
            n = n / 26 - 1;
        }
        while (n >= 0 && at > 0);
        return new string(letters[at..]);
    }

    /// <summary>
    /// Read "B12" or the first corner of "B12:C14", ignoring <c>$</c>. False when there is no
    /// column and row to read.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<char> text, out int row, out int col)
    {
        row = col = -1;
        long c = 0, r = 0;
        int i = 0;
        bool letters = false, digits = false;
        for (; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '$') continue;
            if (!char.IsAsciiLetter(ch)) break;
            c = c * 26 + (char.ToUpperInvariant(ch) - 'A' + 1);
            letters = true;
            if (c > int.MaxValue) return false;
        }
        for (; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '$') continue;
            if (!char.IsAsciiDigit(ch)) break;
            r = r * 10 + (ch - '0');
            digits = true;
            if (r > int.MaxValue) return false;
        }
        if (!letters || !digits || r == 0) return false;
        row = (int)(r - 1);
        col = (int)(c - 1);
        return true;
    }
}
