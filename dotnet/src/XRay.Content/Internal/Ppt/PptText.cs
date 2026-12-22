using System.Text;
using XRay.Content.Core;
using XRay.Content.Internal.Cfb;

namespace XRay.Content.Internal.Ppt;

/// <summary>One slide of a <c>.ppt</c>.</summary>
/// <param name="Number">Its 1-based position in the deck.</param>
internal sealed class PptSlide(uint number)
{
    public uint Number { get; } = number;
    public string Text { get; set; } = "";

    /// <summary>The title the outline states; null for a title only drawn on the slide.</summary>
    public string? Title { get; set; }
    public string? Notes { get; set; }

    /// <summary>Tables, whose cells are not in <see cref="Text"/>.</summary>
    public List<List<List<string>>> Tables { get; } = new();
}

/// <summary>
/// Reads slides, their outline titles, tables and speaker notes from a <c>PowerPoint Document</c> stream.
/// Ports <c>extract_texts_from_records</c> and <c>read_table</c> of <c>extraction/ppt/mod.rs</c>.
/// </summary>
internal sealed class PptText
{
    private const int TextChars = 0x0FA0, TextBytes = 0x0FA8, TextHeader = 0x0F9F, MainMaster = 0x03F8,
        NotesPage = 0x03F0, NotesAtom = 0x03F1, ChildAnchor = 0xF00F;
    private const int TableProperties = 0x039F, LineShape = 20;
    private const uint NotesMaster = 0x8000_0000;

    /// <summary>Text types of a title and of a title slide's centred title.</summary>
    private const uint Title = 0, CenterTitle = 6;

    private const int MaxTableCells = 10_000;

    private readonly byte[] _stream;
    private readonly PptPersist? _live;
    private readonly SecurityBudget _budget;
    private readonly List<PptSlide> _slides = new();
    private readonly List<string> _loose = new(), _slideTexts = new(), _notesTexts = new();
    private readonly List<(List<string> Texts, string? Title)> _outlines = new();
    private readonly SortedDictionary<uint, string> _notes = new();
    private PptSlide? _slide;
    private uint? _notesSlide;
    private uint _nextNotes = 1;

    /// <summary>Speaker notes of all slides, in slide order.</summary>
    public List<string> Notes { get; private set; } = new();

    /// <summary>The stream ended inside a record.</summary>
    public bool Truncated { get; private set; }

    private PptText(byte[] stream, PptPersist? live, SecurityBudget budget) => (_stream, _live, _budget) = (stream, live, budget);

    public static (List<PptSlide> Slides, PptText Reader) Read(byte[] stream, PptPersist? live, SecurityBudget budget)
    {
        var reader = new PptText(stream, live, budget);
        reader.Walk();
        // Text outside any slide of a stream without slides is one slide.
        if (reader._slides.Count == 0 && reader._loose.Count > 0)
            reader._slides.Add(new PptSlide(1) { Text = string.Join("\n", reader._loose) });
        return (reader._slides, reader);
    }

    private void Walk()
    {
        int position = 0, slideEnd = -1, notesEnd = -1, outlineEnd = -1, outline = -1;
        uint? textType = null;
        while (position + 8 <= _stream.Length)
        {
            Cancel.ThrowIfRequested();
            if (_slide is not null && position >= slideEnd) CloseSlide();
            if (outlineEnd >= 0 && position >= outlineEnd) (outlineEnd, outline) = (-1, -1);
            if (notesEnd >= 0 && position >= notesEnd)
            {
                CloseNotes();
                notesEnd = -1;
            }

            if (OfficeArt.RecordAt(_stream, position, _stream.Length) is not { } record)
            {
                Truncated = true;
                break;
            }
            position = record.IsContainer ? record.Start : record.End;
            switch (record.Type)
            {
                case PptPersist.Slide:
                    // A slide that is not in the slide list was deleted, or a later save replaced it.
                    uint number = 0;
                    if (_live is not null && !_live.NumberByOffset.TryGetValue(record.HeaderStart, out number))
                    {
                        position = record.End;
                        break;
                    }
                    CloseSlide();
                    _slide = new PptSlide(_live is null ? (uint)_slides.Count + 1 : number);
                    (position, slideEnd) = (record.Start, record.End);
                    break;
                case NotesPage:
                    if (notesEnd >= 0) CloseNotes();
                    (position, notesEnd) = (record.Start, record.End);
                    break;
                case NotesAtom:
                    if (notesEnd >= 0 && record.End - record.Start >= 4) _notesSlide = OfficeArt.U32(_stream, record.Start);
                    position = record.End;
                    break;
                case MainMaster:
                    position = record.End;
                    break;
                case PptPersist.SlideList:
                    if (_live is null || _live.OutlineOffset == record.HeaderStart) (outlineEnd, outline) = (record.End, -1);
                    position = record.Start;
                    break;
                case PptPersist.SlidePersistAtom when outlineEnd >= 0:
                    // The nth entry is the nth slide's.
                    if (++outline == _outlines.Count) _outlines.Add((new(), null));
                    textType = null;
                    position = record.End;
                    break;
                case TextHeader:
                    if (outline >= 0 && record.End - record.Start >= 4) textType = OfficeArt.U32(_stream, record.Start);
                    position = record.End;
                    break;
                case TextChars or TextBytes:
                    if (AtomText(record) is { Length: > 0 } text) AddText(text, notesEnd >= 0, outline, textType);
                    textType = null;
                    position = record.End;
                    break;
                case OfficeArt.GroupContainer when record.IsContainer && _slide is not null && notesEnd < 0:
                    if (ReadTable(record) is not { } table) break;
                    if (table.Count > 0) _slide.Tables.Add(table);
                    position = record.End;
                    break;
            }
        }
        CloseSlide();
        CloseNotes();

        if (_live is not null) _slides.Sort((a, b) => a.Number.CompareTo(b.Number));
        for (int i = 0; i < Math.Min(_slides.Count, _outlines.Count); i++) AddOutline(_slides[i], _outlines[i]);
        Notes = _notes.Values.ToList();
        foreach (var slide in _slides) slide.Notes = _notes.GetValueOrDefault(slide.Number);
    }

    /// <summary>End the open slide. One without text still counts, or every later slide would move up.</summary>
    private void CloseSlide()
    {
        if (_slide is null) return;
        _slide.Text = string.Join("\n", _slideTexts);
        _slides.Add(_slide);
        _slideTexts.Clear();
        _slide = null;
    }

    /// <summary>End the open notes page and give its text to the slide it names. The master's text is layout, and
    /// notes of a slide that is not live are stale. Without a persist chain, pages count in stream order.</summary>
    private void CloseNotes()
    {
        string text = string.Join("\n", _notesTexts).Trim();
        _notesTexts.Clear();
        uint? id = _notesSlide;
        _notesSlide = null;
        if (text.Length == 0 || id == NotesMaster) return;
        if (_live is null) _notes[_nextNotes++] = text;
        else if (id is { } slide && _live.NumberById.TryGetValue(slide, out uint number)) _notes[number] = text;
    }

    private void AddText(string text, bool inNotes, int outline, uint? type)
    {
        if (outline >= 0)
        {
            var (texts, title) = _outlines[outline];
            texts.Add(text);
            if (title is null && type is Title or CenterTitle) _outlines[outline] = (texts, text);
            return;
        }
        if (inNotes) _notesTexts.Add(text);
        if (_slide is not null) _slideTexts.Add(text);
        else if (!inNotes) _loose.Add(text);
    }

    /// <summary>Put the outline text a slide does not draw itself in front of its text.</summary>
    private static void AddOutline(PptSlide slide, (List<string> Texts, string? Title) outline)
    {
        slide.Title = outline.Title;
        var drawn = slide.Text.Split('\n').ToHashSet(StringComparer.Ordinal);
        string missing = string.Join("\n", outline.Texts.Where(text => !drawn.Contains(text)));
        if (missing.Length > 0) slide.Text = slide.Text.Length == 0 ? missing : $"{missing}\n{slide.Text}";
    }

    private string AtomText(ArtRecord record)
    {
        var bytes = _stream.AsSpan(record.Start, record.End - record.Start);
        _budget.AccountText(bytes.Length);
        if (record.Type == TextChars) return Clean(Encoding.Unicode.GetString(bytes[..(bytes.Length & ~1)]));
        var text = new StringBuilder(bytes.Length);
        foreach (byte b in bytes) text.Append(OleUtil.Cp1252ToChar(b));
        return Clean(text.ToString());
    }

    private static string Clean(string raw)
    {
        var text = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if (c is '\r' or '\x0B') text.Append('\n');
            else if (c >= ' ' || c is '\n' or '\t') text.Append(c);
        }
        string clean = string.Join("\n", text.ToString().Split('\n').Select(line => line.TrimEnd()));
        // An asterisk is a placeholder's field: the date, the slide number.
        return clean.All(c => c == '*' || char.IsWhiteSpace(c)) ? "" : clean;
    }

    /// <summary>
    /// The table a group of shapes draws, or null when it is not one. A table's own shape carries table
    /// properties and there is one text shape per cell, in any order, so the grid is rebuilt from their
    /// positions: every left edge starts a column, every top edge a row. Columns and rows without text go.
    /// </summary>
    private List<List<string>>? ReadTable(ArtRecord group)
    {
        if (OfficeArt.RecordAt(_stream, group.Start, group.End) is not { Type: OfficeArt.ShapeContainer } own
            || OfficeArt.ShapeProperty(_stream, own, TableProperties) is null)
            return null;

        var cells = new List<(int Left, int Top, string Text)>();
        foreach (var shape in OfficeArt.Children(_stream, own.End, group.End))
        {
            if (shape.Type != OfficeArt.ShapeContainer) continue;
            var records = new List<ArtRecord>();
            OfficeArt.Collect(_stream, shape.Start, shape.End, records);
            if (records.Exists(r => r is { Type: OfficeArt.ShapeRecord, Instance: LineShape })) continue;
            int anchor = records.FindIndex(r => r.Type == ChildAnchor && r.End - r.Start >= 16);
            if (anchor < 0) continue;
            int Edge(int i) => (int)OfficeArt.U32(_stream, records[anchor].Start + 4 * i)!.Value;
            if (Edge(2) <= Edge(0) || Edge(3) <= Edge(1)) continue;
            if (cells.Count == MaxTableCells) return null;
            cells.Add((Edge(0), Edge(1), CellText(records)));
        }
        if (cells.Count == 0) return null;

        var columns = cells.Select(c => c.Left).Distinct().Order().ToList();
        var rows = cells.Select(c => c.Top).Distinct().Order().ToList();
        if ((long)columns.Count * rows.Count > MaxTableCells) return null;
        _budget.AddCells((long)columns.Count * rows.Count);
        var grid = rows.Select(_ => columns.Select(_ => "").ToList()).ToList();
        foreach (var (left, top, text) in cells)
        {
            var row = grid[rows.BinarySearch(top)];
            int column = columns.BinarySearch(left);
            if (row[column].Length == 0) row[column] = text;
        }
        var kept = Enumerable.Range(0, columns.Count).Where(c => grid.Exists(row => row[c].Length > 0)).ToList();
        return grid.Where(row => row.Exists(text => text.Length > 0)).Select(row => kept.Select(c => row[c]).ToList()).ToList();
    }

    private string CellText(List<ArtRecord> records)
    {
        var texts = records.Where(r => r.Type is TextChars or TextBytes).Select(AtomText);
        return string.Join(" ", string.Join(" ", texts).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }
}
