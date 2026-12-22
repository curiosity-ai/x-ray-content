using System.Text;
using XRay.Content.Internal.MathMarkup;
using XRay.Content.Types;

namespace XRay.Content.Internal.Ooxml;

/// <summary>
/// The text of a paragraph's runs, plain and as Markdown. Ports <c>Paragraph::join_runs</c> and
/// <c>Paragraph::write_runs</c> (<c>extraction/docx/parser.rs</c>).
/// </summary>
internal static class DocxRuns
{
    /// <summary>The run's text without its <c>[^n]</c> note literals, whose references are elements of
    /// their own.</summary>
    public static string TextWithoutNoteMarkers(DocxRun run)
    {
        if (run.NoteMarkers is not { Count: > 0 } markers) return run.Text;
        var kept = new StringBuilder(run.Text.Length);
        int from = 0;
        foreach (var (start, end) in markers)
        {
            kept.Append(run.Text, from, start - from);
            from = end;
        }
        return kept.Append(run.Text, from, run.Text.Length - from).ToString();
    }

    public static string ToText(List<DocxRun> runs, bool delimitMath = false, bool withNoteMarkers = true)
    {
        var sb = new StringBuilder();
        string? previousMath = null;
        foreach (var run in runs)
        {
            string piece = run.MathLatex ?? (withNoteMarkers ? run.Text : TextWithoutNoteMarkers(run));
            if (piece.Length == 0) continue;
            if (previousMath is not null && MathSymbols.NeedsSpaceAfterLatex(previousMath, piece)) sb.Append(' ');
            string delimiter = run.MathLatex is null || !delimitMath ? "" : run.MathDisplay ? "$$" : "$";
            sb.Append(delimiter).Append(piece).Append(delimiter);
            previousMath = run.MathLatex;
        }
        return sb.ToString();
    }

    public static bool HasText(List<DocxRun> runs) =>
        runs.Any(run => !string.IsNullOrWhiteSpace(run.MathLatex ?? run.Text));

    /// <summary>
    /// The runs as inline Markdown: emphasis, links and equations as markup. Script, underline and
    /// strikethrough, which Markdown writes as tags the renderer would escape, are annotations.
    /// </summary>
    public static (string Text, List<TextAnnotation> Annotations) ToMarkdown(List<DocxRun> runs, bool withNoteMarkers = true)
    {
        var sb = new MarkdownText();
        for (int i = 0; i < runs.Count;)
        {
            var first = runs[i];
            if (first.MathLatex is { } latex)
            {
                if (latex.Length > 0)
                {
                    string delimiter = first.MathDisplay ? "$$" : "$";
                    sb.Annotated(delimiter + latex + delimiter, AnnotationKind.Math(first.MathDisplay));
                }
                i++;
                continue;
            }

            int end = i + 1;
            while (end < runs.Count && runs[end].MathLatex is null && runs[end].Bold == first.Bold
                   && runs[end].Italic == first.Italic && runs[end].HyperlinkUrl == first.HyperlinkUrl) end++;

            string emphasis = (first.Bold ? "**" : "") + (first.Italic ? "*" : "");
            var group = runs.GetRange(i, end - i)
                .Select(run => (Run: run, Text: withNoteMarkers ? run.Text : TextWithoutNoteMarkers(run)))
                .Where(part => part.Text.Length > 0).ToList();
            i = end;
            if (group.Count == 0) continue;

            if (first.HyperlinkUrl is not null) sb.Append("[");
            sb.Append(emphasis);
            foreach (var (run, text) in group)
            {
                uint start = sb.Length;
                sb.Append(text);
                if (run.Subscript) sb.Annotate(start, AnnotationKind.Tag.Subscript);
                if (run.Superscript) sb.Annotate(start, AnnotationKind.Tag.Superscript);
                if (run.Underline) sb.Annotate(start, AnnotationKind.Tag.Underline);
                if (run.Strike) sb.Annotate(start, AnnotationKind.Tag.Strikethrough);
            }
            sb.Append(emphasis);
            if (first.HyperlinkUrl is { } url) sb.Append("](" + url + ")");
        }
        return (sb.ToString(), sb.Annotations);
    }

    /// <summary>Several paragraphs as one text, their annotations moved along.</summary>
    public static (string Text, List<TextAnnotation> Annotations) JoinMarkdown(
        IEnumerable<DocxParagraph> paragraphs, string separator, bool withNoteMarkers = true)
    {
        var sb = new MarkdownText();
        bool first = true;
        foreach (var paragraph in paragraphs)
        {
            if (!first) sb.Append(separator);
            first = false;
            var (text, annotations) = ToMarkdown(paragraph.Runs, withNoteMarkers);
            sb.AppendAnnotated(text, annotations);
        }
        return (sb.ToString(), sb.Annotations);
    }

    /// <summary>Text with annotations, whose offsets count UTF-8 bytes.</summary>
    private sealed class MarkdownText
    {
        private readonly StringBuilder _text = new();
        public readonly List<TextAnnotation> Annotations = new();
        public uint Length { get; private set; }

        public void Append(string text)
        {
            _text.Append(text);
            Length += (uint)Encoding.UTF8.GetByteCount(text);
        }

        /// <summary>Annotate from <paramref name="start"/> to the end, extending the same kind right before it.</summary>
        public void Annotate(uint start, AnnotationKind.Tag tag)
        {
            var last = Annotations.FindLast(a => a.Kind.Which == tag);
            if (last?.End == start) last.End = Length;
            else Annotations.Add(new TextAnnotation { Start = start, End = Length, Kind = new AnnotationKind { Which = tag } });
        }

        public void Annotated(string text, AnnotationKind kind)
        {
            uint start = Length;
            Append(text);
            Annotations.Add(new TextAnnotation { Start = start, End = Length, Kind = kind });
        }

        public void AppendAnnotated(string text, List<TextAnnotation> annotations)
        {
            uint offset = Length;
            Append(text);
            foreach (var a in annotations)
                Annotations.Add(new TextAnnotation { Start = a.Start + offset, End = a.End + offset, Kind = a.Kind });
        }

        public override string ToString() => _text.ToString();
    }
}

/// <summary>Turns a parsed table into a <see cref="Table"/>.</summary>
internal static class DocxTables
{
    /// <summary>
    /// Lay a table out as a grid, writing a cell that spans several grid columns (<c>w:gridSpan</c>) or
    /// rows (<c>w:vMerge</c>) once, at its origin, and leaving what it covers blank. A cell's
    /// paragraphs are lines of it. Ports <c>Table::to_cell_grid</c>.
    /// </summary>
    public static List<List<string>> Grid(DocxTable table, Func<DocxParagraph, string> render) =>
        Lay(table, "", cell => string.Join("\n", TextParagraphs(cell).Select(render)).Trim());

    private static IEnumerable<DocxParagraph> TextParagraphs(DocxCell cell) =>
        cell.Paragraphs.Where(paragraph => DocxRuns.HasText(paragraph.Runs));

    private static List<List<T>> Lay<T>(DocxTable table, T blank, Func<DocxCell, T> value)
    {
        var grid = new List<List<T>>();
        foreach (var row in table.Rows)
        {
            var values = new List<T>();
            foreach (var cell in row.Cells)
            {
                values.Add(cell.VMergeContinue ? blank : value(cell));
                for (uint covered = 1; covered < cell.GridSpan; covered++) values.Add(blank);
            }
            grid.Add(values);
        }
        return grid;
    }

    /// <summary>
    /// The table with Markdown cells, their annotations and styles, the header row it declares
    /// (<c>w:tblHeader</c>) and its merged cells. <c>null</c> for a table without rows. Ports
    /// <c>push_docx_table</c> (<c>extractors/docx.rs</c>).
    /// </summary>
    public static Table? Convert(DocxTable table)
    {
        if (table.Rows.Count == 0) return null;

        var annotated = Lay(table, ("", new List<TextAnnotation>()), CellMarkdown);
        var result = new Table { Cells = annotated.Select(row => row.Select(cell => cell.Item1).ToList()).ToList() };
        for (int r = 0; r < annotated.Count; r++)
            for (int c = 0; c < annotated[r].Count; c++)
                foreach (var annotation in annotated[r][c].Item2)
                    (result.CellAnnotations ??= new()).Add(new TableCellAnnotation { Row = (uint)r, Col = (uint)c, Annotation = annotation });

        var styles = Lay(table, null, cell => cell.Paragraphs.Select(p => p.StyleId).FirstOrDefault(id => id is not null));
        for (int r = 0; r < styles.Count; r++)
        {
            for (int c = 0; c < styles[r].Count; c++)
            {
                if (styles[r][c] is not { } style) continue;
                var level = DocxReader.ResolveHeadingLevel(style);
                var name = DocxReader.ResolveStyleName(style);
                if (level is null && name is null) continue;
                (result.CellStyles ??= new()).Add(new TableCellStyle { Row = (uint)r, Col = (uint)c, HeadingLevel = level, StyleName = name });
            }
        }

        var spans = MergedSpans(table);
        if (spans is not null)
        {
            // A retained grid describes the table only when every row has its width.
            int width = result.Cells.Max(row => row.Count);
            foreach (var row in result.Cells)
                while (row.Count < width) row.Add("");
        }
        if (table.Rows[0].IsHeader) result.Columns = new List<string>(result.Cells[0]);
        if (spans is not null) result.RetainedGrid = RetainedGrid(spans, result);
        result.HardLineBreaks = result.Cells.Any(row => row.Any(cell => cell.Contains('\n')));
        result.Markdown = Rendering.RenderCommon.TableToMarkdown(result);
        return result;
    }

    private static (string, List<TextAnnotation>) CellMarkdown(DocxCell cell)
    {
        var (text, annotations) = DocxRuns.JoinMarkdown(TextParagraphs(cell), "\n", withNoteMarkers: false);
        string trimmed = text.Trim();
        if (trimmed.Length == text.Length || annotations.Count == 0) return (trimmed, annotations);

        uint start = (uint)Encoding.UTF8.GetByteCount(text.AsSpan(0, text.Length - text.AsSpan().TrimStart().Length));
        uint end = start + (uint)Encoding.UTF8.GetByteCount(trimmed);
        var kept = new List<TextAnnotation>();
        foreach (var a in annotations)
        {
            uint from = Math.Max(a.Start, start), to = Math.Min(a.End, end);
            if (from < to) kept.Add(new TextAnnotation { Start = from - start, End = to - start, Kind = a.Kind });
        }
        return (trimmed, kept);
    }

    /// <summary>
    /// The rectangle each cell covers, or <c>null</c> when nothing is merged. A vertical merge ends at
    /// the first row with no continuation of the same width in its column. Ports <c>merged_cell_spans</c>.
    /// </summary>
    private static List<GridCell>? MergedSpans(DocxTable table)
    {
        var spans = new List<GridCell>();
        var open = new Dictionary<uint, GridCell>();
        for (int r = 0; r < table.Rows.Count; r++)
        {
            var nextOpen = new Dictionary<uint, GridCell>();
            uint col = 0;
            foreach (var cell in table.Rows[r].Cells)
            {
                GridCell Add(uint at, uint width)
                {
                    var span = new GridCell { Row = (uint)r, Col = at, RowSpan = 1, ColSpan = width };
                    spans.Add(span);
                    return span;
                }

                if (cell.VMergeContinue && open.TryGetValue(col, out var above) && above.ColSpan == cell.GridSpan)
                {
                    above.RowSpan++;
                    nextOpen[col] = above;
                }
                else if (cell.IsGridPadding)
                {
                    // Padding stands for separate empty columns, not for one merged cell.
                    for (uint i = 0; i < cell.GridSpan; i++) Add(col + i, 1);
                }
                else
                {
                    var span = Add(col, cell.GridSpan);
                    if (cell.VMergeRestart) nextOpen[col] = span;
                }
                col += cell.GridSpan;
            }
            open = nextOpen;
        }
        return spans.Exists(span => span.RowSpan > 1 || span.ColSpan > 1) ? spans : null;
    }

    private static TableGrid RetainedGrid(List<GridCell> spans, Table table)
    {
        var styles = (table.CellStyles ?? new()).ToDictionary(style => (style.Row, style.Col));
        bool hasHeaderRow = table.HasHeaderRow;
        foreach (var span in spans)
        {
            span.Content = table.Cells[(int)span.Row][(int)span.Col];
            span.IsHeader = span.Row == 0 && hasHeaderRow;
            if (!styles.TryGetValue((span.Row, span.Col), out var style)) continue;
            span.HeadingLevel = style.HeadingLevel;
            span.StyleName = style.StyleName;
        }
        return new TableGrid { Rows = (uint)table.Cells.Count, Cols = (uint)table.Cells[0].Count, Cells = spans };
    }
}
