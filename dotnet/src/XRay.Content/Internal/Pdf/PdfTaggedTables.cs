// Ported from xberg-native-pdf `structure/table_extractor.rs`, `document/tables.rs`
// (`extract_tagged_tables`, `is_tagged_data_table`, `contains_nested_table`, `cell_span_bounds`) and
// xberg `pdf/native/table.rs` (`append_tagged_tables`, `cell_text_in_reading_order`).
using System.Text;
using XRay.Content.Core;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Layout;
using XRay.Content.Internal.PdfOxide.Structure;
using XRay.Content.Types;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// The tables a tagged PDF declares in its structure tree (ISO 32000-1 14.8.4.3.4): rows and cells come from the
/// tags, so a table without rules or clear columns is still read as the producer built it.
/// </summary>
internal static class PdfTaggedTables
{
    /// <summary>A declared row with content on the page, and whether it stands in a <c>THead</c>.</summary>
    internal readonly record struct Row(OxStructElem Element, bool IsHeader);

    /// <summary>The rows of every declared table, one list per table, by the zero-based page that shows them.</summary>
    internal static Dictionary<int, List<List<Row>>> RowsByPage(OxStructTreeRoot tree)
    {
        var result = new Dictionary<int, List<List<Row>>>();
        foreach (var root in tree.RootElements) Collect(root, result);
        return result;
    }

    private static void Collect(OxStructElem element, Dictionary<int, List<List<Row>>> result)
    {
        Cancel.ThrowIfRequested();
        if (element.Role != "Table")
        {
            foreach (var child in Elements(element)) Collect(child, result);
            return;
        }
        // The outer cells would read the inner table's text as their own.
        if (Elements(element).Any(ContainsTable)) return;

        var byPage = new Dictionary<int, List<Row>>();
        foreach (var child in Elements(element))
        {
            if (child.Role == "TR") Add(child, false);
            else if (child.Role is "THead" or "TBody" or "TFoot")
                foreach (var row in Elements(child))
                    if (row.Role == "TR") Add(row, child.Role == "THead");
        }
        foreach (var (page, rows) in byPage)
        {
            if (!result.TryGetValue(page, out var tables)) result[page] = tables = new();
            tables.Add(rows);
        }

        void Add(OxStructElem row, bool isHeader)
        {
            var pages = new SortedSet<int>();
            CollectPages(row, pages);
            foreach (int page in pages)
            {
                if (!byPage.TryGetValue(page, out var rows)) byPage[page] = rows = new();
                rows.Add(new Row(row, isHeader));
            }
        }
    }

    private static IEnumerable<OxStructElem> Elements(OxStructElem element)
    {
        foreach (var child in element.Children)
            if (child is OxStructChild.Elem e) yield return e.Value;
    }

    private static bool ContainsTable(OxStructElem element) =>
        element.Role == "Table" || Elements(element).Any(ContainsTable);

    private static void CollectPages(OxStructElem element, SortedSet<int> pages)
    {
        if (element.Page is { } own) pages.Add(own);
        foreach (var child in element.Children)
        {
            if (child is OxStructChild.Mcr mcr) pages.Add(mcr.Page);
            else if (child is OxStructChild.Elem e) CollectPages(e.Value, pages);
        }
    }

    /// <summary>The declared data tables of a page, their cells filled from the page's text.</summary>
    public static List<Table> Extract(PdfDocument pdf, int pageIndex, List<OxTextSpan> spans)
    {
        var result = new List<Table>();
        if (OxStructureOrder.TaggedTableRows(pdf, pageIndex) is not { Count: > 0 } declared) return result;
        if (PdfDecimalRoles.Of(declared, pageIndex, spans) is { } roles) pdf.DecimalRoles[pageIndex] = roles;

        var byMcid = new Dictionary<int, List<OxTextSpan>>();
        foreach (var span in spans)
        {
            if (span.Mcid is not { } mcid) continue;
            if (!byMcid.TryGetValue(mcid, out var list)) byMcid[mcid] = list = new();
            list.Add(span);
        }

        foreach (var rows in declared)
        {
            Cancel.ThrowIfRequested();
            if (Build(rows, pageIndex, byMcid) is { } table) result.Add(table);
        }
        return result;
    }

    private static Table? Build(List<Row> rows, int pageIndex, Dictionary<int, List<OxTextSpan>> byMcid)
    {
        var grid = new GridTable();
        float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
        foreach (var (element, inHead) in rows)
        {
            Cancel.ThrowIfRequested();
            var row = new GridRow(inHead);
            foreach (var child in Elements(element))
            {
                if (child.Role is not ("TH" or "TD")) continue;
                var members = CellSpans(child, pageIndex, byMcid);
                row.Cells.Add(new GridCell { Text = CellText(members), IsHeader = child.Role == "TH" });
                foreach (var span in members)
                {
                    // A turned span's box is measured along its own advance, not on the page.
                    var b = span.Bbox;
                    if (span.RotationDegrees != 0f || !(b.Width > 0f && b.Height > 0f)
                        || !float.IsFinite(b.X + b.Width) || !float.IsFinite(b.Y + b.Height)) continue;
                    x0 = Math.Min(x0, b.X);
                    y0 = Math.Min(y0, b.Y);
                    x1 = Math.Max(x1, b.X + b.Width);
                    y1 = Math.Max(y1, b.Y + b.Height);
                }
            }
            if (grid.ColCount == 0) grid.ColCount = row.Cells.Count;
            grid.Rows.Add(row);
        }

        // Without a box the table cannot claim its cells' text from the page's prose.
        if (!(x0 < x1 && y0 < y1)) return null;
        if (grid.Rows.Any(r => r.Cells.Count != grid.ColCount) || !PdfSpatialTables.IsRealGrid(grid)) return null;
        if (LooksLikeProse(grid) || HoldsParagraphs(grid)) return null;

        var cells = grid.Rows.Select(r => r.Cells.Select(c => c.Text).ToList()).ToList();
        var markdown = new StringBuilder();
        for (int i = 0; i < cells.Count; i++)
        {
            markdown.Append('|');
            foreach (string cell in cells[i]) markdown.Append(' ').Append(cell).Append(" |");
            markdown.Append('\n');
            if (i != 0) continue;
            markdown.Append('|');
            for (int c = 0; c < grid.ColCount; c++) markdown.Append(" --- |");
            markdown.Append('\n');
        }

        return new Table
        {
            Cells = cells,
            Markdown = markdown.ToString(),
            PageNumber = (uint)pageIndex + 1,
            BoundingBox = new BoundingBox { X0 = x0, Y0 = y0, X1 = x1, Y1 = y1 },
            Columns = HasCompleteLeadingHeader(grid) ? cells[0].ToList() : null,
            IsComplete = true,
        };
    }

    /// <summary>Whether the first row, and no other, is declared as headers with a label in every column.</summary>
    private static bool HasCompleteLeadingHeader(GridTable grid) =>
        grid.Rows[0].Cells.All(c => (grid.Rows[0].IsHeader || c.IsHeader) && c.Text.Length > 0)
        && grid.Rows.Skip(1).All(r => !r.IsHeader && r.Cells.All(c => !c.IsHeader));

    private static List<OxTextSpan> CellSpans(
        OxStructElem cell, int pageIndex, Dictionary<int, List<OxTextSpan>> byMcid)
    {
        var members = new List<OxTextSpan>();
        var taken = new HashSet<(OxMcidScope, int)>();
        var seen = new HashSet<OxTextSpan>(ReferenceEqualityComparer.Instance);
        Walk(cell);
        return members;

        void Walk(OxStructElem element)
        {
            foreach (var child in element.Children)
            {
                if (child is OxStructChild.Elem e) Walk(e.Value);
                if (child is not OxStructChild.Mcr mcr || mcr.Page != pageIndex || !taken.Add((mcr.Scope, mcr.Mcid))) continue;
                if (!byMcid.TryGetValue(mcr.Mcid, out var spans)) continue;
                foreach (var span in spans)
                    if ((span.McidScope is not { } scope || scope.Equals(mcr.Scope)) && seen.Add(span)) members.Add(span);
            }
        }
    }

    private const int ScriptBaseLookback = 4;

    /// <summary>
    /// A cell's text, line by line from the top, in the frame its text is turned to. A raised or lowered mark
    /// reads on the line of the text it is attached to.
    /// </summary>
    private static string CellText(List<OxTextSpan> spans)
    {
        var placed = new List<(OxTextSpan Span, float Advance, float Cross, float Row)>(spans.Count);
        foreach (var span in spans)
        {
            var (sin, cos) = MathF.SinCos(-span.RotationDegrees * (MathF.PI / 180f));
            float advance = span.RotationDegrees == 0f ? span.Bbox.X : span.Bbox.X * cos - span.Bbox.Y * sin;
            float cross = span.RotationDegrees == 0f ? span.Bbox.Y : span.Bbox.X * sin + span.Bbox.Y * cos;
            placed.Add((span, advance, cross, cross));
        }
        OxSpanCompare.SortStable(placed, static (a, b) => a.Advance.CompareTo(b.Advance));
        for (int i = 1; i < placed.Count; i++)
        {
            var next = placed[i];
            for (int j = i - 1; j >= Math.Max(0, i - ScriptBaseLookback); j--)
            {
                var previous = placed[j];
                if (previous.Span.IsMonospace || next.Span.IsMonospace
                    || previous.Span.RotationDegrees != next.Span.RotationDegrees) continue;
                float size = Math.Max(previous.Span.FontSize, next.Span.FontSize);
                float smaller = Math.Min(previous.Span.FontSize, next.Span.FontSize);
                float offset = Math.Abs(next.Cross - previous.Cross);
                if (!(smaller > 0f && offset > 0f && offset <= size * 0.5f && smaller <= size * 0.85f)) continue;
                if (next.Advance - (previous.Advance + previous.Span.Bbox.Width) > size * 0.25f) continue;
                placed[i] = next with { Row = previous.Row };
                break;
            }
        }
        OxSpanCompare.SortStable(placed, static (a, b) =>
        {
            int row = b.Row.CompareTo(a.Row);
            return row != 0 ? row : a.Advance.CompareTo(b.Advance);
        });

        var text = new StringBuilder();
        foreach (var (span, _, _, _) in placed)
            foreach (string word in SpanText(span).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                if (text.Length > 0) text.Append(' ');
                text.Append(word);
            }
        return text.ToString();
    }

    /// <summary>
    /// The span's text, with a decimal point that stands for a column gap between two integers written as a space:
    /// the glyph widths do not account for the width the span covers.
    /// </summary>
    private static string SpanText(OxTextSpan span)
    {
        string text = span.Text;
        int dot = text.IndexOf('.');
        if (dot <= 0 || dot == text.Length - 1) return text;
        for (int i = 0; i < text.Length; i++)
            if (i != dot && !char.IsAsciiDigit(text[i])) return text;

        string split = string.Concat(text.AsSpan(0, dot), " ", text.AsSpan(dot + 1));
        if (span.CharWidths.Count > 0 && span.CharWidths.Count < text.Length) return split;
        if (span.FontSize <= 0f) return text;
        float expected = span.CharWidths.Count > 0
            ? span.CharWidths.Sum() * (text.Length / (float)span.CharWidths.Count)
            : span.FontSize * 0.5f * text.Length;
        return span.Bbox.Width - expected > span.FontSize ? split : text;
    }

    /// <summary>
    /// Cells that break off in a comma, or hold only leader dots. A cell that starts in lower case says nothing here:
    /// the producer set the cell boundaries.
    /// </summary>
    private static bool LooksLikeProse(GridTable grid)
    {
        int total = 0, tails = 0, leaders = 0;
        foreach (var cell in grid.Rows.SelectMany(r => r.Cells))
        {
            if (cell.Text.Length == 0) continue;
            total++;
            if (cell.Text[^1] is ',' or ';') tails++;
            if (cell.Text.All(c => c is '.' or ' ')) leaders++;
        }
        return total >= 10 && (tails > total * 0.12 || leaders > total * 0.10);
    }

    /// <summary>Whether most filled cells hold more than one sentence: a layout table, not a data grid.</summary>
    private static bool HoldsParagraphs(GridTable grid)
    {
        int filled = 0, paragraphs = 0;
        foreach (var cell in grid.Rows.SelectMany(r => r.Cells))
        {
            string text = cell.Text;
            if (text.Length == 0) continue;
            filled++;
            for (int i = 3; i < text.Length; i++)
                if (char.IsLower(text[i - 3]) && (text[i - 2] is '.' or '!' or '?')
                    && char.IsWhiteSpace(text[i - 1]) && char.IsUpper(text[i]))
                {
                    paragraphs++;
                    break;
                }
        }
        return paragraphs * 2 > filled;
    }
}
