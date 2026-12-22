using System.Text;
using XRay.Content.Core;
using XRay.Content.Types;

namespace XRay.Content.Internal.Doc;

/// <summary>
/// Collects the consecutive table paragraphs of a <c>.doc</c> into tables. A table inside a cell becomes a
/// table of its own after the outer one, without repeating its text in the cell. Ports
/// <c>extractors/doc/table.rs</c>.
/// </summary>
internal sealed class DocTableBuilder(SecurityBudget budget)
{
    /// <summary>The deepest nesting Word writes.</summary>
    private const int MaxDepth = 15;

    private sealed class Pending(SecurityBudget budget)
    {
        public readonly List<List<string>> Rows = new();
        public readonly List<TableCellAnnotation> Annotations = new();
        private List<string> _row = new();
        private AnnotatedText _cell = new();
        private int _columns;
        private long _reserved;

        /// <summary>A row ended: the paragraphs have the structure of a table.</summary>
        public bool HasRows { get; private set; }

        public void Add(string text, List<TextAnnotation> annotations, bool cellEnd, bool rowEnd)
        {
            if (text.Length > 0)
            {
                if (_cell.Length > 0) _cell.Append("\n");
                _cell.AppendAnnotated(text, annotations);
            }
            if (cellEnd) EndCell();
            if (!rowEnd) return;
            HasRows = true;
            EndRow();
        }

        /// <summary>Put the text of a table that has no rows back into the cell it is in.</summary>
        public void AddFlattened(Pending inner)
        {
            for (int r = 0; r < inner.Rows.Count; r++)
                for (int c = 0; c < inner.Rows[r].Count; c++)
                    Add(inner.Rows[r][c],
                        inner.Annotations.Where(a => a.Row == r && a.Col == c).Select(a => a.Annotation).ToList(), false, false);
        }

        private void EndCell()
        {
            // Markdown pads every row to the widest one, so the whole rectangle counts.
            _columns = Math.Max(_columns, _row.Count + 1);
            long cells = (long)(Rows.Count + 1) * _columns;
            budget.AddCells(cells - _reserved);
            _reserved = cells;
            foreach (var annotation in _cell.Annotations)
                Annotations.Add(new TableCellAnnotation { Row = (uint)Rows.Count, Col = (uint)_row.Count, Annotation = annotation });
            _row.Add(_cell.ToString());
            _cell = new();
        }

        public void EndRow()
        {
            if (_cell.Length > 0) EndCell();
            if (_row.Count == 0) return;
            Rows.Add(_row);
            _row = new();
        }

        public bool IsBlank => Rows.TrueForAll(row => row.TrueForAll(string.IsNullOrWhiteSpace));
    }

    /// <summary>Open tables, the outermost first.</summary>
    private readonly List<Pending> _open = new();

    /// <summary>Tables found inside cells, in the order they opened.</summary>
    private readonly List<Pending> _nested = new();

    public void Add(DocParagraph paragraph, DocTableMark mark)
    {
        int depth = Math.Clamp((int)mark.Depth, 1, MaxDepth);
        while (_open.Count > depth) CloseInnermost();
        if (_open.Count == 0) _open.Add(new Pending(budget));
        if (depth == _open.Count + 1)
        {
            _open.Add(new Pending(budget));
            _nested.Add(_open[^1]);
        }
        // A depth that skips a level has no table of its own; its text goes into the innermost open cell.
        bool own = depth == _open.Count;
        _open[^1].Add(paragraph.Content, paragraph.Annotations, own && mark.CellEnd, own && mark.RowEnd);
    }

    private void CloseInnermost()
    {
        var table = _open[^1];
        table.EndRow();
        _open.RemoveAt(_open.Count - 1);
        if (table.HasRows || _open.Count == 0) return;
        _nested.Remove(table);
        _open[^1].AddFlattened(table);
    }

    /// <summary>Write the tables read so far, except the ones without text.</summary>
    public void Flush(InternalDocument document)
    {
        if (_open.Count == 0) return;
        var outer = _open[0];
        while (_open.Count > 0) CloseInnermost();
        foreach (var table in _nested.Prepend(outer))
        {
            Cancel.ThrowIfRequested();
            if (table.IsBlank) continue;
            uint index = document.PushTable(new Table
            {
                Cells = table.Rows,
                CellAnnotations = table.Annotations.Count > 0 ? table.Annotations : null,
            });
            document.PushElement(InternalElement.TextElement(ElementKind.Table(index), "", 0));
        }
        _nested.Clear();
    }
}
