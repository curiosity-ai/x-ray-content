using System.Text;
using XRay.Content.Internal.Excel;
using XRay.Content.Internal.Tables;
using static XRay.Content.Internal.Biff.BiffReader;

namespace XRay.Content.Internal.Biff;

/// <summary>
/// Reads what a worksheet substream holds besides cells: the text of shapes, notes, hyperlinks and
/// the words of charts. [MS-XLS] 2.4.
/// </summary>
internal sealed class BiffSheetObjects
{
    private const int CONTINUE = 0x003C;
    private const int NOTE = 0x001C;
    private const int OBJ = 0x005D;
    private const int TXO = 0x01B6;
    private const int HLINK = 0x01B8;
    private const int LABEL = 0x0204;
    private const int NUMBER = 0x0203;
    private const int CHART_SERIES = 0x1003;
    private const int CHART_SERIESTEXT = 0x100D;
    private const int CHART_TEXT = 0x1025;
    private const int CHART_OBJECTLINK = 0x1027;
    private const int CHART_BRAI = 0x1051;
    private const int CHART_SIINDEX = 0x1065;

    private readonly byte[] _wb;
    private readonly BiffFormulaContext _ctx;
    private readonly SheetExtras _extras;

    private readonly List<(int Id, string Text)> _objectText = new();
    private readonly List<(int Row, int Col, int ObjectId, string Author, string? Text)> _notes = new();
    private readonly List<(int Row, int Col, string Url, string? Label)> _links = new();
    private int _objectId = -1;

    private SheetChart? _chart;
    private bool _inSeries;
    private string _text = "";
    private int _cache;

    public BiffSheetObjects(byte[] wb, BiffFormulaContext ctx, SheetExtras extras)
    {
        _wb = wb;
        _ctx = ctx;
        _extras = extras;
    }

    public bool InChart => _chart is not null;

    public void BeginChart()
    {
        _chart = new SheetChart();
        _inSeries = false;
        _text = "";
        _cache = 0;
    }

    public void EndChart()
    {
        if (_chart is not null) _extras.Charts.Add(_chart);
        _chart = null;
    }

    /// <summary>Read one record that is not a cell. Returns where the next record starts.</summary>
    public int Read(int type, int d, int len)
    {
        int end = d + len;
        if (_chart is not null)
        {
            ReadChart(_chart, type, d, end);
            return end;
        }

        switch (type)
        {
            case OBJ:
                // The first sub-record of a BIFF8 object is FtCmo: its type, size, kind and id.
                _objectId = !_ctx.IsPreBiff8 && len >= 8 && U16(_wb, d) == 0x15 ? U16(_wb, d + 6) : -1;
                break;
            case TXO when !_ctx.IsPreBiff8 && len >= 12:
                return ReadObjectText(d, end);
            case NOTE when len >= 6:
                ReadNote(d, end);
                break;
            case HLINK when len >= 32:
                ReadLink(d, end);
                break;
        }
        return end;
    }

    // ── shapes and notes ────────────────────────────────────────────────────────

    /// <summary>TxO: the length is here, the characters in the CONTINUE records that follow.</summary>
    private int ReadObjectText(int d, int end)
    {
        int left = U16(_wb, d + 10);
        var sb = new StringBuilder(left);
        int pos = end;
        while (pos + 4 <= _wb.Length && U16(_wb, pos) == CONTINUE)
        {
            int start = pos + 4;
            int stop = Math.Min(start + U16(_wb, pos + 2), _wb.Length);
            pos = stop;
            // Past the text come the formatting runs, in a CONTINUE of their own.
            if (left <= 0 || start >= stop) continue;
            bool wide = (_wb[start] & 1) != 0;
            for (int p = start + 1; left > 0 && p + (wide ? 1 : 0) < stop; p += wide ? 2 : 1, left--)
                sb.Append(wide ? (char)U16(_wb, p) : (char)_wb[p]);
        }

        string text = Clean(sb.ToString());
        if (text.Length > 0) _objectText.Add((_objectId, text));
        _objectId = -1;
        return pos;
    }

    private void ReadNote(int d, int end)
    {
        int row = U16(_wb, d), col = U16(_wb, d + 2);
        if (!_ctx.IsPreBiff8)
        {
            _notes.Add((row, col, U16(_wb, d + 6), Clean(ReadXlString(_wb, d + 8)), null));
            return;
        }

        // Before BIFF8 the text is in the record itself, continued by records whose row is 0xFFFF.
        string text = _ctx.LongString(_wb, d + 4, end);
        if (row == 0xFFFF && _notes.Count > 0)
        {
            var last = _notes[^1];
            // The count of the first record covers all of them; each holds what fits.
            _notes[^1] = last with { Text = last.Text + text };
        }
        else _notes.Add((row, col, -1, "", text));
    }

    private static string Clean(string text) =>
        text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\0", "").Trim();

    // ── links ───────────────────────────────────────────────────────────────────

    private static readonly byte[] UrlMoniker =
        new Guid("79EAC9E0-BAF9-11CE-8C82-00AA004BA90B").ToByteArray();
    private static readonly byte[] FileMoniker =
        new Guid("00000303-0000-0000-C000-000000000046").ToByteArray();

    /// <summary>HLink: a cell range, then a Hyperlink Object [MS-OSHARED 2.3.7.1].</summary>
    private void ReadLink(int d, int end)
    {
        int row = U16(_wb, d), col = U16(_wb, d + 4);
        int p = d + 8 + 16 + 4;
        uint flags = U32(_wb, p);
        p += 4;

        string? display = null;
        string address = "", location = "";
        if ((flags & 0x10) != 0 && !TryCountedString(ref p, end, out display)) return;
        if ((flags & 0x80) != 0 && !TryCountedString(ref p, end, out _)) return;
        if ((flags & 0x1) != 0)
        {
            if ((flags & 0x100) != 0)
            {
                if (!TryCountedString(ref p, end, out var saved)) return;
                address = saved!;
            }
            else if (!TryMoniker(ref p, end, out address)) return;
        }
        if ((flags & 0x8) != 0 && TryCountedString(ref p, end, out var place)) location = place!;

        string url = location.Length == 0 ? address : $"{address}#{location}";
        if (url.Length > 0) _links.Add((row, col, url, display));
    }

    private bool TryMoniker(ref int p, int end, out string address)
    {
        address = "";
        if (p + 16 > end) return false;
        var id = _wb.AsSpan(p, 16);
        if (id.SequenceEqual(UrlMoniker))
        {
            uint size = U32(_wb, p + 16);
            p += 20;
            if (size > end - p) return false;
            address = NullTerminated(_wb.AsSpan(p, (int)size));
            p += (int)size;
            return true;
        }
        if (!id.SequenceEqual(FileMoniker)) return false;

        int up = U16(_wb, p + 16);
        uint narrow = U32(_wb, p + 18);
        p += 22;
        if (narrow > end - p) return false;
        string path = Encoding.GetEncoding(1252).GetString(_wb, p, (int)narrow).TrimEnd('\0');
        p += (int)narrow + 24;
        if (p + 4 > end) return false;
        uint wide = U32(_wb, p);
        p += 4;
        if (wide > end - p) return false;
        if (wide > 6)
        {
            uint bytes = Math.Min(U32(_wb, p), wide - 6);
            path = Encoding.Unicode.GetString(_wb, p + 6, (int)bytes & ~1);
        }
        p += (int)wide;
        address = string.Concat(Enumerable.Repeat("../", Math.Min(up, 32))) + path.Replace('\\', '/');
        return true;
    }

    /// <summary>HyperlinkString: a 32-bit character count that includes the terminator, then UTF-16.</summary>
    private bool TryCountedString(ref int p, int end, out string? text)
    {
        text = null;
        if (p + 4 > end) return false;
        uint count = U32(_wb, p);
        p += 4;
        if (count > (end - p) / 2) return false;
        text = NullTerminated(_wb.AsSpan(p, (int)count * 2));
        p += (int)count * 2;
        return true;
    }

    private static string NullTerminated(ReadOnlySpan<byte> utf16)
    {
        string text = Encoding.Unicode.GetString(utf16[..(utf16.Length & ~1)]);
        int nul = text.IndexOf('\0');
        return nul < 0 ? text : text[..nul];
    }

    private static readonly byte[] HyperlinkFunction = { 0x67, 0x01 };

    /// <summary>
    /// Whether an expression could hold a HYPERLINK call with its address written out, without
    /// decoding it: such an address is a string token with a scheme or a path in it.
    /// </summary>
    public bool MayBeHyperlink(byte[] wb, int start, int end) =>
        // PtgStr opens the expression, and PtgFuncVar 0x0167 (HYPERLINK) is in it.
        start + 3 < end && wb[start + 2] == 0x17
        && wb.AsSpan(start, end - start).IndexOf(HyperlinkFunction) >= 0;

    /// <summary>Record the address a HYPERLINK formula opens.</summary>
    public void FormulaLink(int row, int col, string formula)
    {
        if (SheetLinks.FromFormula(formula) is { } url) _links.Add((row, col, url, null));
    }

    // ── charts ──────────────────────────────────────────────────────────────────

    private void ReadChart(SheetChart chart, int type, int d, int end)
    {
        switch (type)
        {
            case CHART_SERIES:
                _inSeries = true;
                chart.Series.Add(new ChartSeries());
                break;
            case CHART_TEXT:
                _inSeries = false;
                _text = "";
                break;
            case CHART_SERIESTEXT when end - d > 2:
            {
                string text = Clean(_ctx.ShortString(_wb, d + 2, end));
                if (!_inSeries) _text = text;
                else if (chart.Series[^1].Name.Length == 0) chart.Series[^1].Name = text;
                break;
            }
            case CHART_OBJECTLINK:
                switch (U16(_wb, d))
                {
                    case 1: chart.Title = _text; break;
                    case 2 or 3 or 7: chart.AxisTitles.Add(_text); break;
                    case 4 when _text.Length > 0: chart.Labels.Add(_text); break;
                }
                _text = "";
                break;
            case CHART_BRAI:
                // id 1 is the series' values; rt 1 says they are literals, not a cell reference.
                if (_inSeries && end - d >= 2 && _wb[d] == 1 && _wb[d + 1] == 1) chart.Series[^1].OnlyInChart = true;
                break;
            case CHART_SIINDEX:
                _cache = U16(_wb, d);
                break;
            case NUMBER when end - d >= 14 && _cache is 1 or 2:
                CachePoint(chart, d, ExcelNumberFormat.General(
                    BitConverter.Int64BitsToDouble((long)U64(_wb, d + 6))));
                break;
            case LABEL when end - d >= 8 && _cache is 1 or 2:
                CachePoint(chart, d, _ctx.LongString(_wb, d + 6, end));
                break;
        }
    }

    /// <summary>One cached value: the row is the point, the column the series.</summary>
    private void CachePoint(SheetChart chart, int d, string text)
    {
        int series = U16(_wb, d + 2);
        if (series >= chart.Series.Count) return;
        (_cache == 1 ? chart.Series[series].Values : chart.Series[series].Categories)[U16(_wb, d)] = text;
    }

    // ── assembly ────────────────────────────────────────────────────────────────

    /// <summary>Match notes to their text and links to their cells, once the sheet is read.</summary>
    public void Finish(SheetCells cells)
    {
        // A substream cut off inside its chart still named what it named.
        EndChart();
        if (cells.LeftOut)
        {
            _extras.Charts.Clear();
            return;
        }

        var noteTexts = new Dictionary<int, string>();
        var noteIds = _notes.Select(n => n.ObjectId).Where(id => id >= 0).ToHashSet();
        foreach (var (id, text) in _objectText)
        {
            if (noteIds.Contains(id)) noteTexts.TryAdd(id, text);
            else _extras.Shapes.Add(text);
        }
        foreach (var note in _notes)
        {
            string text = note.Text is { } own ? Clean(own) : noteTexts.GetValueOrDefault(note.ObjectId, "");
            if (text.Length > 0)
                _extras.Comments.Add(SheetComment.Note(CellReference.Format(note.Row, note.Col), note.Author, text));
        }

        if (_links.Count == 0) return;
        var wanted = _links.Select(l => (l.Row, l.Col)).ToHashSet();
        var labels = new Dictionary<(int, int), string>();
        foreach (var cell in cells.Cells)
            if (wanted.Contains((cell.Row, cell.Col))) labels[(cell.Row, cell.Col)] = cell.Text;
        foreach (var (row, col, url, display) in _links)
        {
            string? label = labels.GetValueOrDefault((row, col)) ?? display;
            _extras.Links.Add(SheetLinks.Create(url, label, CellReference.Format(row, col)));
        }
    }
}
