// Ported from crates/xberg/src/extractors/asciidoc/syntax.rs and the table layout of asciidoc.rs.

using System.Text;
using XRay.Content.Core;

namespace XRay.Content.Extractors;

/// <summary>One cell of a <c>|===</c> table row, with the spans its specifier declares.</summary>
internal sealed class AsciiDocCell
{
    public readonly StringBuilder Text = new();
    public int ColumnSpan = 1, RowSpan = 1, Repeat = 1;
}

/// <summary>Reads table rows and lays their cells out on a grid (<c>split_table_row</c>, <c>lay_out_table_cells</c>).</summary>
internal static class AsciiDocTable
{
    /// <summary>Style letters a cell specifier may end with (<c>a|</c>, <c>h|</c>, <c>2+m|</c>).</summary>
    private const string CellStyles = "adehlmsv";

    /// <summary>
    /// Count declared columns from a <c>cols</c> spec such as <c>"&gt;,&lt;,^"</c>, <c>"3*"</c> or <c>"3"</c>. A
    /// single integer is a column count, and <c>;</c> separates column specs like <c>,</c> does.
    /// </summary>
    public static int CountColumns(string spec)
    {
        spec = spec.Trim();
        if (spec.Length > 0 && spec.All(char.IsAsciiDigit)) return Number(spec, 0);
        long total = 0;
        foreach (string item in spec.Split(',', ';'))
        {
            int star = item.IndexOf('*');
            total += star < 0 ? 1 : Number(item[..star].Trim(), 0);
        }
        return (int)Math.Min(total, int.MaxValue);
    }

    /// <summary>A number at least <paramref name="least"/>; 1 when it is not one or is out of range.</summary>
    private static int Number(string digits, int least) =>
        int.TryParse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int n)
            ? Math.Max(n, least) : 1;

    /// <summary>
    /// Parse a cell specifier such as <c>2+</c>, <c>.3+</c>, <c>2.2+^.&gt;h</c>, <c>3*</c> or <c>a</c>: an optional
    /// span or duplication factor, an optional alignment, an optional style letter.
    /// </summary>
    private static (int Columns, int Rows, int Repeat)? ParseSpec(string spec)
    {
        if (spec.Length == 0) return null;
        int columns = 1, rows = 1, repeat = 1;
        int op = spec.AsSpan().IndexOfAny('+', '*');
        if (op >= 0)
        {
            string factor = spec[..op];
            int dot = factor.IndexOf('.');
            string first = dot < 0 ? factor : factor[..dot], second = dot < 0 ? "" : factor[(dot + 1)..];
            if (first.Length + second.Length == 0 || !first.All(char.IsAsciiDigit) || !second.All(char.IsAsciiDigit)) return null;
            if (spec[op] == '+') (columns, rows) = (Number(first, 1), Number(second, 1));
            else repeat = Number(first, 1);
            spec = spec[(op + 1)..];
        }
        int aligned = spec.AsSpan().IndexOfAnyExcept("<^>.");
        string align = aligned < 0 ? spec : spec[..aligned], style = aligned < 0 ? "" : spec[aligned..];
        if (align.Length > 0)
        {
            int dot = align.IndexOf('.');
            string horizontal = dot < 0 ? align : align[..dot], vertical = dot < 0 ? "" : align[(dot + 1)..];
            if (align == "." || horizontal.Length > 1 || vertical.Length > 1 || vertical == ".") return null;
        }
        if (style.Length > 1 || (style.Length == 1 && !CellStyles.Contains(style[0]))) return null;
        return (columns, rows, repeat);
    }

    /// <summary>
    /// Whether a line opens a cell: its first <c>|</c> comes first or right after a cell specifier. Any other line
    /// continues the cell above.
    /// </summary>
    public static bool StartsRow(string line)
    {
        int bar = line.IndexOf('|');
        if (bar < 0) return false;
        string head = line[..bar].TrimStart();
        return head.Length == 0 || ParseSpec(head) is not null;
    }

    /// <summary>
    /// Split a <c>|a |b |c</c> row into cells. A specifier sits right before the <c>|</c> that opens its cell, so in
    /// <c>|A 2+|B</c> it belongs to <c>B</c>. <c>\|</c> is a literal bar.
    /// </summary>
    public static List<AsciiDocCell> SplitRow(string line)
    {
        var fragments = new List<string>();
        var current = new StringBuilder();
        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] == '\\' && i + 1 < line.Length && line[i + 1] == '|') { current.Append('|'); i++; }
            else if (line[i] == '|') { fragments.Add(current.ToString()); current.Clear(); }
            else current.Append(line[i]);
        }
        fragments.Add(current.ToString());

        var cells = new List<AsciiDocCell>();
        var spec = ParseSpec(fragments[0].TrimStart());
        for (int i = 1; i < fragments.Count; i++)
        {
            string text = fragments[i];
            (int, int, int)? next = null;
            int split = i < fragments.Count - 1 ? text.LastIndexOfAny([' ', '\t']) : -1;
            if (split >= 0 && ParseSpec(text[(split + 1)..]) is { } parsed)
            {
                next = parsed;
                text = text[..split];
            }
            var (columns, rows, repeat) = spec ?? (1, 1, 1);
            var cell = new AsciiDocCell { ColumnSpan = columns, RowSpan = rows, Repeat = repeat };
            cell.Text.Append(text.Trim());
            cells.Add(cell);
            spec = next;
        }
        return cells;
    }

    /// <summary>
    /// The width of the first row, by the same budget rule as the layout, so a span that is refused there counts as
    /// one column here too.
    /// </summary>
    public static (int Width, bool Dropped) FirstRowWidth(IEnumerable<AsciiDocCell> row, long available)
    {
        long width = 0;
        bool dropped = false;
        foreach (var cell in row)
        {
            for (int copy = 0; copy < cell.Repeat; copy++)
            {
                if (copy > 0 && available-- <= 0) { available = 0; dropped = true; break; }
                long extra = (long)cell.ColumnSpan * cell.RowSpan - 1;
                if (extra > available) { dropped = true; width++; }
                else { available -= extra; width += cell.ColumnSpan; }
            }
        }
        return ((int)Math.Min(width, int.MaxValue), dropped);
    }

    /// <summary>
    /// Lay the cells out row by row on a grid <paramref name="columns"/> wide. A cell that spans columns or rows
    /// takes its first position and leaves the others empty, a duplicated one fills that many positions. Positions
    /// beyond the source cells are charged to <paramref name="budget"/>; once it is used up, spans and copies are
    /// laid out as single cells and <c>Dropped</c> says so.
    /// </summary>
    public static (List<List<string>> Grid, bool Dropped) LayOut(List<AsciiDocCell> cells, int columns, SecurityBudget budget)
    {
        var grid = new List<List<string>>();
        var row = new List<string>();
        // Per column, how many more rows a span from above still covers.
        var covered = new List<int>();
        bool dropped = false;

        bool FillCovered()
        {
            if (row.Count >= columns || row.Count >= covered.Count || covered[row.Count] == 0) return false;
            covered[row.Count]--;
            row.Add("");
            return true;
        }

        foreach (var cell in cells)
        {
            string text = cell.Text.ToString();
            for (int copy = 0; copy < cell.Repeat; copy++)
            {
                Cancel.Every(copy, 0x3FF);
                if (copy > 0)
                {
                    if (!Charge(budget, 1)) { dropped = true; break; }
                    if (!budget.TryFit(text, out text)) break;
                }
                while (row.Count >= columns || FillCovered())
                {
                    if (row.Count < columns) continue;
                    grid.Add(row);
                    row = new List<string>();
                }

                int start = row.Count, wide = Math.Min(cell.ColumnSpan, columns - start), tall = cell.RowSpan;
                if ((long)cell.ColumnSpan * tall - 1 > budget.RemainingTableCells) (wide, tall, dropped) = (1, 1, true);
                else Charge(budget, (long)wide * tall - 1);
                row.Add(text);
                for (int i = 1; i < wide; i++) row.Add("");
                if (tall == 1) continue;
                while (covered.Count < start + wide) covered.Add(0);
                for (int i = start; i < start + wide; i++) covered[i] = Math.Max(covered[i], tall - 1);
            }
        }
        if (row.Count > 0)
        {
            while (FillCovered()) { }
            grid.Add(row);
        }
        // Row spans reaching past the last row add no positions, so their charge is given back.
        budget.ReleaseTableCells(covered.Sum(rows => (long)rows));
        return (grid, dropped);
    }

    /// <summary>Charge cells unless they exceed the limit, in which case nothing is charged.</summary>
    public static bool Charge(SecurityBudget budget, long count)
    {
        if (count > budget.RemainingTableCells) return false;
        budget.AddCells(count);
        return true;
    }
}

/// <summary>
/// Finds the inline macros of one text: cross references and passthroughs. Every search that can fail remembers
/// where it looked, so a text of unfinished macros is still read in one pass.
/// </summary>
internal sealed class AsciiDocMacros(string text)
{
    private readonly int _lastBracket = text.LastIndexOf(']');
    private readonly int _lastReference = text.LastIndexOf(">>", StringComparison.Ordinal);
    private readonly int _lastPlus = text.LastIndexOf("+++", StringComparison.Ordinal);
    private int _stop = -1, _targetEnd = -1;
    private int[]? _closing;

    /// <summary>The first whitespace or <c>[</c> at or after <paramref name="pos"/>: where a macro's target ends.</summary>
    public int TargetEnd(int pos)
    {
        if (_targetEnd < pos)
        {
            _targetEnd = pos;
            while (_targetEnd < text.Length && text[_targetEnd] != '[' && !char.IsWhiteSpace(text[_targetEnd])) _targetEnd++;
        }
        return _targetEnd;
    }

    /// <summary>The first <c>]</c> after <paramref name="pos"/>, or -1.</summary>
    public int Bracket(int pos) => _lastBracket < pos ? -1 : text.IndexOf(']', pos);

    /// <summary>The bracket that closes the one before <paramref name="pos"/>, nested ones skipped, or -1.</summary>
    public int MatchingBracket(int pos)
    {
        if (_closing is null)
        {
            _closing = new int[text.Length];
            var open = new Stack<int>();
            for (int i = 0; i < text.Length; i++)
            {
                _closing[i] = -1;
                if (text[i] == '[') open.Push(i);
                else if (text[i] == ']' && open.Count > 0) _closing[open.Pop()] = i;
            }
        }
        return _closing[pos - 1];
    }

    private bool At(int pos, string prefix) => string.CompareOrdinal(text, pos, prefix, 0, prefix.Length) == 0;

    /// <summary>
    /// A cross reference or passthrough at <paramref name="pos"/>, and the text it shows. <c>pass:</c> and
    /// <c>xref:</c> open a word, so <c>bypass:[x]</c> stays literal.
    /// </summary>
    public (int Consumed, string Text)? Parse(int pos, bool atBoundary) => text[pos] switch
    {
        '+' or 'p' => Passthrough(pos, atBoundary) is { } passthrough ? (passthrough.Consumed, passthrough.Text) : null,
        '<' => Reference(pos),
        'x' when atBoundary => Xref(pos),
        _ => null,
    };

    /// <summary>
    /// <c>pass:[text]</c> or <c>+++text+++</c>, whose text is kept as written. Only substitution names such as
    /// <c>q,a</c> may sit between <c>pass:</c> and <c>[</c>; <c>a</c> asks for attributes to be replaced.
    /// </summary>
    public (int Consumed, string Text, bool Attributes)? Passthrough(int pos, bool atBoundary)
    {
        if (At(pos, "+++"))
        {
            int end = _lastPlus < pos + 3 ? -1 : text.IndexOf("+++", pos + 3, StringComparison.Ordinal);
            return end < 0 ? null : (end + 3 - pos, text[(pos + 3)..end], false);
        }
        if (!atBoundary || !At(pos, "pass:")) return null;
        int start = pos + 5, open = start;
        while (open < text.Length && (char.IsAsciiLetter(text[open]) || text[open] == ',')) open++;
        if (open >= text.Length || text[open] != '[' || Bracket(open + 1) is not (>= 0 and var close)) return null;
        bool attributes = text[start..open].Split(',').Any(name => name is "a" or "attributes");
        return (close + 1 - pos, text[(open + 1)..close], attributes);
    }

    /// <summary><c>&lt;&lt;id&gt;&gt;</c> or <c>&lt;&lt;id,text&gt;&gt;</c>.</summary>
    private (int, string)? Reference(int pos)
    {
        int start = pos + 2;
        if (!At(pos, "<<") || _lastReference < start) return null;
        if (_stop < start)
        {
            _stop = start;
            while (_stop < text.Length && text[_stop] != ',' && !char.IsWhiteSpace(text[_stop]) && !At(_stop, ">>")) _stop++;
        }
        if (_stop == start || _stop == text.Length || char.IsWhiteSpace(text[_stop])) return null;
        int close = text.IndexOf(">>", _stop, StringComparison.Ordinal);
        if (close < 0) return null;
        string shown = text[_stop] == ',' ? text[(_stop + 1)..close].Trim() : "";
        return (close + 2 - pos, shown.Length > 0 ? shown : text[start.._stop]);
    }

    /// <summary><c>xref:id[text]</c>.</summary>
    private (int, string)? Xref(int pos)
    {
        int start = pos + 5;
        if (!At(pos, "xref:")) return null;
        int open = TargetEnd(start);
        if (open == start || open == text.Length || text[open] != '[' || Bracket(open + 1) is not (>= 0 and var close)) return null;
        string shown = text[(open + 1)..close].Trim();
        return (close + 1 - pos, shown.Length > 0 ? shown : text[start..open]);
    }
}
