// Ported from crates/xberg/src/extractors/rtf/tables.rs
// State machine for tracking table construction during RTF parsing.

using System.Text;
using XRay.Content.Types;

namespace XRay.Content.Internal.Rtf;

internal sealed class TableState
{
    public List<List<string>> Rows { get; } = new();
    public List<string> CurrentRow { get; } = new();
    public StringBuilder CurrentCell { get; } = new();
    public bool InRow { get; set; }

    /// <summary>Set after `\row`; another `\trowd` may follow for the same table.</summary>
    public bool ExpectingNextRow { get; set; }

    public bool CurrentCellIsEmpty => CurrentCell.Length == 0;
    public bool CurrentCellEndsWith(char c) => CurrentCell.Length > 0 && CurrentCell[^1] == c;

    public void PushCell()
    {
        string cell = CurrentCell.ToString().Trim();
        CurrentRow.Add(cell);
        CurrentCell.Clear();
    }

    public void PushRow()
    {
        if (CurrentCell.Length != 0)
            PushCell();
        InRow = false;
        ExpectingNextRow = true;
        if (CurrentRow.Count > 0)
        {
            Rows.Add(new List<string>(CurrentRow));
            CurrentRow.Clear();
        }
    }

    public void StartRow()
    {
        if (InRow)
            PushRow();
        InRow = true;
        ExpectingNextRow = false;
        CurrentCell.Clear();
        CurrentRow.Clear();
    }

    /// <summary>The finished table, or null when it has no rows.</summary>
    public Table? Finish()
    {
        if (InRow || CurrentCell.Length != 0 || CurrentRow.Count > 0)
            PushRow();

        return Rows.Count == 0 ? null : new Table { Cells = Rows, PageNumber = 1 };
    }
}
