using System.Text;
using XRay.Content.Core;
using XRay.Content.Internal.Cfb;

namespace XRay.Content.Internal.Hwp;

/// <summary>One record of an HWP stream: its tag, how deep it is nested, and where its data is.</summary>
internal readonly record struct HwpRecord(int Tag, int Level, int Start, int Length)
{
    private const int TagBegin = 0x010;
    public const int BinData = TagBegin + 2;
    public const int CharShapeInfo = TagBegin + 30;
    public const int ParaHeader = TagBegin + 50;
    public const int ParaText = TagBegin + 51;
    public const int ListHeader = TagBegin + 56;
    public const int Table = TagBegin + 61;
    public const int ParaShape = TagBegin + 66;
    public const int CharShape = TagBegin + 67;
    public const int EqEdit = TagBegin + 72;

    /// <summary>The records of a stream, up to the first that does not fit; <paramref name="unread"/> is
    /// how many bytes follow the last whole one.</summary>
    public static List<HwpRecord> ReadAll(byte[] data, out int unread)
    {
        var records = new List<HwpRecord>();
        int pos = 0;
        while (data.Length - pos >= 4)
        {
            Cancel.Every(records.Count, 0xFFF);
            uint header = OleUtil.U32(data, pos);
            int start = pos + 4;
            uint size = header >> 20;
            if (size == 0xFFF)
            {
                if (data.Length - start < 4) break;
                size = OleUtil.U32(data, start);
                start += 4;
            }
            if (size > data.Length - start) break;
            records.Add(new((int)(header & 0x3FF), (int)((header >> 10) & 0x3FF), start, (int)size));
            pos = start + (int)size;
        }
        // Fewer than four bytes are padding, not a record that was cut.
        unread = data.Length - pos >= 4 ? data.Length - pos : 0;
        return records;
    }
}

/// <summary>A paragraph of an HWP section.</summary>
internal sealed class HwpParagraph
{
    public string Text = "";
    public byte OutlineLevel;
    public readonly List<(uint Position, int Shape)> CharShapes = new();
    /// <summary>The LaTeX of its equations, in order; placed in the text when the paragraph ends.</summary>
    public readonly List<string> Equations = new();
}

/// <summary>What an HWP section holds, in reading order: a paragraph, or the cells of a table.</summary>
internal readonly record struct HwpBlock(HwpParagraph? Paragraph, List<List<string>>? Table);

/// <summary>
/// The empty positions a document's tables may be laid out with. A few bytes can declare a wide table, so a
/// limit for each table alone does not bound a document that holds many.
/// </summary>
internal sealed class TablePadding
{
    private long _left = 1_000_000;

    public bool TryTake(long positions)
    {
        if (positions > _left) return false;
        _left -= Math.Max(positions, 0);
        return true;
    }
}

/// <summary>
/// Reads the records of one inflated <c>BodyText/SectionN</c> stream. Ports <c>parse_body_text</c> and the
/// table and equation parts of <c>extraction/hwp/parser.rs</c>.
/// </summary>
internal sealed class HwpBody
{
    private const int MaxTableDimension = 1_000;
    /// <summary>The cells of one top-level table and of every table nested in it.</summary>
    private const int MaxTableCells = 100_000;
    private const int MaxNestedTables = 8;

    /// <summary>Stands for an equation control in the text until its record, which follows, is read.</summary>
    private const char EquationSlot = '\uE000';

    private readonly byte[] _data;
    private readonly List<HwpRecord> _records;
    private readonly string _stream;
    private readonly List<string> _warnings;
    private readonly TablePadding _padding;
    private readonly List<HwpBlock> _blocks = new();

    private HwpBody(byte[] data, string stream, List<string> warnings, TablePadding padding)
    {
        _padding = padding;
        _data = data;
        _stream = stream;
        _warnings = warnings;
        _records = HwpRecord.ReadAll(data, out int unread);
        if (unread > 0)
            warnings.Add($"HWP body-text parsing in '{stream}' stopped after {_records.Count} record(s); "
                + $"{unread} remaining byte(s) were not parsed and their content is missing");
    }

    public static List<HwpBlock> Read(byte[] data, string stream, List<string> warnings, TablePadding padding)
    {
        var body = new HwpBody(data, stream, warnings, padding);
        body.ReadBlocks();
        return body._blocks;
    }

    private void ReadBlocks()
    {
        HwpParagraph? current = null;
        var tables = new List<List<List<string>>>();
        int i = 0;
        while (i < _records.Count)
        {
            Cancel.Every(i, 0xFFF);
            var record = _records[i];
            switch (record.Tag)
            {
                case HwpRecord.ParaHeader:
                    Close();
                    current = new HwpParagraph();
                    break;
                case HwpRecord.ParaText when current is not null:
                    current.Text = Text(record);
                    break;
                case HwpRecord.ParaShape when current is not null && record.Length > 18:
                    current.OutlineLevel = _data[record.Start + 18];
                    break;
                case HwpRecord.CharShape when current is not null:
                    for (int p = record.Start; p + 6 <= record.Start + record.Length; p += 6)
                        current.CharShapes.Add((OleUtil.U32(_data, p), OleUtil.U16(_data, p + 4)));
                    break;
                case HwpRecord.EqEdit:
                    current ??= new HwpParagraph();
                    AddEquation(record, current);
                    break;
                case HwpRecord.Table:
                    int end = BlockEnd(i, _records.Count, record.Level);
                    int budget = MaxTableCells;
                    // The table follows the paragraph that anchors it, and tables nested in it follow it.
                    var nested = new List<List<List<string>>>();
                    if (ReadTable(i, end, 0, nested, ref budget, complete: false) is { } table) tables.Add(table);
                    tables.AddRange(nested);
                    i = end;
                    continue;
            }
            i++;
        }
        Close();

        void Close()
        {
            if (current is not null) _blocks.Add(new(Finished(current), null));
            foreach (var table in tables) _blocks.Add(new(null, table));
            tables.Clear();
            current = null;
        }
    }

    /// <summary>The paragraph with its equations put where their controls sit in the text.</summary>
    private HwpParagraph Finished(HwpParagraph paragraph)
    {
        if (paragraph.Equations.Count == 0 && !paragraph.Text.Contains(EquationSlot)) return paragraph;

        var sb = new StringBuilder();
        int next = 0;
        foreach (char c in paragraph.Text)
        {
            if (c != EquationSlot) sb.Append(c);
            else if (next < paragraph.Equations.Count) sb.Append('$').Append(paragraph.Equations[next++]).Append('$');
        }
        if (next < paragraph.Equations.Count && sb.Length > 0)
            _warnings.Add($"HWP equation in '{_stream}' had no place in the text of its paragraph and was appended to it");
        for (; next < paragraph.Equations.Count; next++) sb.Append('$').Append(paragraph.Equations[next]).Append('$');
        paragraph.Text = sb.ToString();
        return paragraph;
    }

    /// <summary>The first record after <paramref name="start"/> that is less deep than <paramref name="level"/>.</summary>
    private int BlockEnd(int start, int end, int level)
    {
        for (int i = start + 1; i < end; i++)
            if (_records[i].Level < level) return i;
        return end;
    }

    /// <summary>
    /// The cells of the table whose record is at <paramref name="start"/>, or null when it is not one this
    /// reads. With <paramref name="complete"/>, a nested table, it is refused unless every cell and all of its
    /// text finds a place, so that the caller can keep the text in the cell that holds it.
    /// </summary>
    private List<List<string>>? ReadTable(
        int start, int end, int depth, List<List<List<string>>> nested, ref int budget, bool complete)
    {
        var record = _records[start];
        if (record.Length < 8) return null;
        int rows = OleUtil.U16(_data, record.Start + 4), columns = OleUtil.U16(_data, record.Start + 6);
        if (rows is 0 or > MaxTableDimension || columns is 0 or > MaxTableDimension || rows * columns > budget
            || !_padding.TryTake(rows * columns - CountCells(start, end, rows * columns)))
        {
            if (!complete && rows > 0 && columns > 0)
                _warnings.Add($"HWP table in '{_stream}' of {rows} rows and {columns} columns exceeds the size limit and was skipped");
            return null;
        }
        budget -= rows * columns;

        var grid = new List<List<string>>(rows);
        for (int r = 0; r < rows; r++) grid.Add(Enumerable.Repeat("", columns).ToList());
        var placed = complete ? new bool[rows * columns] : null;
        var found = new List<List<List<string>>>();

        for (int i = start + 1; i < end;)
        {
            Cancel.Every(i, 0xFFF);
            if (_records[i].Tag != HwpRecord.ListHeader)
            {
                if (complete && _records[i].Tag == HwpRecord.ParaText) return null;
                i++;
                continue;
            }

            int cellEnd = CellEnd(i, end);
            var header = _records[i];
            bool addressed = header.Length >= 16;
            int column = addressed ? OleUtil.U16(_data, header.Start + 8) : columns;
            int row = addressed ? OleUtil.U16(_data, header.Start + 10) : rows;
            bool inside = row < rows && column < columns;
            if (complete && !inside) return null;
            if (addressed)
            {
                string text = ReadCell(i, cellEnd, depth, found, ref budget, out bool unplaced);
                if (complete && (unplaced || placed![row * columns + column])) return null;
                if (complete) placed![row * columns + column] = true;
                if (inside) grid[row][column] = text;
            }
            i = cellEnd;
        }
        nested.AddRange(found);
        return grid;
    }

    private int CountCells(int start, int end, int most)
    {
        int cells = 0;
        for (int i = start + 1; i < end && cells < most; i++)
            if (_records[i].Tag == HwpRecord.ListHeader) cells++;
        return cells;
    }

    /// <summary>A cell ends at the next list header of its level, or where the records get less deep.</summary>
    private int CellEnd(int start, int end)
    {
        int level = _records[start].Level;
        for (int i = start + 1; i < end; i++)
            if (_records[i].Level < level || (_records[i].Level == level && _records[i].Tag == HwpRecord.ListHeader)) return i;
        return end;
    }

    private string ReadCell(int start, int end, int depth, List<List<List<string>>> nested, ref int budget, out bool unplaced)
    {
        var lines = new List<string>();
        HwpParagraph? current = null;
        bool hasText = false;
        unplaced = false;
        // Records before this belong to a table that stays text, and are walked once.
        int textUntil = 0;
        for (int i = start + 1; i < end; i++)
        {
            Cancel.Every(i, 0xFFF);
            var record = _records[i];
            switch (record.Tag)
            {
                case HwpRecord.Table when depth < MaxNestedTables && i >= textUntil:
                    int tableEnd = BlockEnd(i, end, record.Level);
                    var deeper = new List<List<List<string>>>();
                    if (ReadTable(i, tableEnd, depth + 1, deeper, ref budget, complete: true) is { } table)
                    {
                        nested.Add(table);
                        nested.AddRange(deeper);
                        i = tableEnd - 1;
                        continue;
                    }
                    textUntil = tableEnd;
                    break;
                case HwpRecord.ParaHeader:
                    Close();
                    current = new HwpParagraph();
                    break;
                case HwpRecord.ParaText when current is null:
                    unplaced = true;
                    break;
                case HwpRecord.ParaText:
                    current.Text = Text(record);
                    hasText = true;
                    break;
                case HwpRecord.EqEdit when current is not null:
                    AddEquation(record, current);
                    hasText = true;
                    break;
            }
        }
        Close();
        return string.Join("\n", lines);

        void Close()
        {
            if (current is not null && hasText) lines.Add(Finished(current).Text);
            hasText = false;
        }
    }

    /// <summary>An equation record: properties, a count, and that many UTF-16 units of script.</summary>
    private void AddEquation(HwpRecord record, HwpParagraph paragraph)
    {
        if (record.Length < 6) return;
        int count = OleUtil.U16(_data, record.Start + 4);
        if (6 + count * 2 > record.Length) return;
        paragraph.Equations.Add(HwpEquation.ToLatex(Encoding.Unicode.GetString(_data, record.Start + 6, count * 2).Trim('\0', ' ')));
    }

    /// <summary>
    /// The text of a paragraph. Characters below 0x20 are controls: most take eight units, the code, six of
    /// data and the code again. Ports <c>ParaText::from_record</c>.
    /// </summary>
    private string Text(HwpRecord record)
    {
        int count = record.Length / 2;
        var sb = new StringBuilder(count);
        for (int i = 0; i < count; i++)
        {
            char c = (char)OleUtil.U16(_data, record.Start + i * 2);
            switch (c)
            {
                case '\t': sb.Append('\t'); i += 7; break;
                case '\n': sb.Append('\n'); break;
                case '\0' or '\r': break;
                case '\x0B':
                    // "eqed", the control id of an equation, as it is stored.
                    if (i + 2 < count && Unit(i + 1) == 0x6564 && Unit(i + 2) == 0x6571) sb.Append(EquationSlot);
                    i += 7;
                    break;
                case < '\x18': i += 7; break;
                case '\x18': sb.Append('-'); break;
                case '\x1E' or '\x1F': sb.Append(' '); break;
                case < ' ': break;
                // The private-use range of the editor's own drawing characters, and the slot used here.
                case >= '\uF020' and <= '\uF07F' or EquationSlot: break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();

        int Unit(int at) => OleUtil.U16(_data, record.Start + at * 2);
    }
}
