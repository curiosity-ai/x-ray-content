using System.Buffers.Binary;
using System.Text;
using XRay.Content.Core;
using XRay.Content.Extractors;
using XRay.Content.Internal.Cfb;

namespace XRay.Content.Internal.Ppt;

/// <summary>One slide of a legacy deck, in presentation order.</summary>
internal sealed class PptSlide
{
    /// <summary>1-based position in the presentation.</summary>
    public uint Number;

    /// <summary>The text of the slide's title placeholder, or null when the file marks none.</summary>
    public string? Title;

    /// <summary>The slide's other texts, one per shape, in drawing order.</summary>
    public List<string> Texts = new();

    /// <summary>Its tables, whose cells are not in <see cref="Texts"/>.</summary>
    public List<List<List<string>>> Tables = new();

    /// <summary>The text of the slide's speaker notes page.</summary>
    public string? Notes;
}

/// <summary>What of a <c>PowerPoint Document</c> stream is current, for a reader of its other objects.</summary>
internal sealed class PptLive
{
    /// <summary>Slide number by the offset of its container.</summary>
    public Dictionary<int, uint> NumberByOffset { get; } = new();

    /// <summary>Stream offset of each persistent object, from the newest save that wrote it.</summary>
    public Dictionary<uint, uint> Offsets { get; init; } = new();

    /// <summary>The bounds of the current document container's content.</summary>
    public (int Start, int End) Document { get; init; }
}

/// <summary>
/// Reads the slides of a PowerPoint 97-2003 presentation from its "PowerPoint Document" stream, as [MS-PPT]
/// lays them out.
/// </summary>
/// <remarks>
/// <para>
/// The stream is append-only across saves: every edit writes new copies of what changed and leaves the old ones
/// behind. What is current is stated by a chain that starts in the "Current User" stream: the newest
/// <c>UserEditAtom</c>, the persist directories it links back through, and the live <c>DocumentContainer</c>. Its
/// <c>SlideListWithText</c> names the slides in presentation order, which also is what tells a slide from a title
/// master (both are <c>SlideContainer</c> records) and from a deleted slide.
/// </para>
/// <para>
/// A placeholder's text (title, body) is held in that list rather than in the slide's drawing. The placeholder's
/// shape names it with an <c>OutlineTextRefAtom</c>, an index into the text blocks that follow the slide's
/// <c>SlidePersistAtom</c>. Text boxes and other shapes hold their own text.
/// </para>
/// <para>
/// Goes further than upstream's <c>extraction/ppt/mod.rs</c>, which matches the two copies of a text by comparing
/// lines: see "Deliberate deviations from upstream" in <c>dotnet/TODO.md</c>.
/// </para>
/// </remarks>
internal sealed class PptReader
{
    private const int RtDocument = 0x03E8;
    public const int RtSlide = 0x03EE;
    private const int RtNotes = 0x03F0;
    private const int RtNotesAtom = 0x03F1;
    private const int RtSlidePersistAtom = 0x03F3;
    private const int RtMainMaster = 0x03F8;
    private const int RtDrawing = 0x040C;
    private const int RtPlaceholderAtom = 0x0BC3;
    private const int RtOutlineTextRefAtom = 0x0F9E;
    private const int RtTextHeaderAtom = 0x0F9F;
    private const int RtTextCharsAtom = 0x0FA0;
    private const int RtTextBytesAtom = 0x0FA8;
    private const int RtHandout = 0x0FC9;
    private const int RtSlideListWithText = 0x0FF0;
    private const int RtUserEditAtom = 0x0FF5;
    private const int RtPersistDirectoryAtom = 0x1772;
    private const int RtArtDrawing = 0xF002;
    private const int RtArtGroup = 0xF003;
    private const int RtArtShape = 0xF004;
    private const int RtArtShapeRecord = 0xF00A;
    private const int RtArtChildAnchor = 0xF00F;
    private const int RtArtProperties = 0xF00B;
    private const int RtArtClientTextbox = 0xF00D;
    private const int RtArtClientData = 0xF011;

    /// <summary><c>recInstance</c> of the <c>SlideListWithText</c> that lists the slides.</summary>
    private const int SlideList = 0;

    /// <summary><c>recInstance</c> of the <c>SlideListWithText</c> that lists the notes pages.</summary>
    private const int NotesList = 2;

    private const uint TextTypeTitle = 0;
    private const uint TextTypeOther = 4;
    private const uint TextTypeCenterTitle = 6;

    /// <summary><c>NotesAtom.slideIdRef</c> of a notes master.</summary>
    private const uint NotesMasterSlideId = 0x80000000;

    /// <summary><c>CurrentUserAtom.headerToken</c> of an encrypted presentation.</summary>
    private const uint EncryptedHeaderToken = 0xF3D1C4DF;

    /// <summary>Saves followed back through <c>offsetLastEdit</c>.</summary>
    private const int MaxUserEdits = 4096;

    /// <summary>Nesting of group shapes followed inside a drawing.</summary>
    private const int MaxDepth = 64;

    /// <summary>Cells of a table drawn as shapes; a larger one is read as the shapes it is.</summary>
    private const int MaxTableCells = 10_000;

    private const string TruncatedWarning =
        "Record stream ended with a truncated record; the remaining presentation content was not extracted";

    private readonly byte[] _data;
    private readonly List<string> _warnings = new();
    private PptLive? _live;
    private int _records;

    private PptReader(byte[] data) => _data = data;

    /// <summary>Read the slides; problems that cost some of the text are added to <paramref name="warnings"/>.</summary>
    /// <param name="live">What is current, or null when the file does not say and the stream was read in its own order.</param>
    public static List<PptSlide> Read(byte[] document, byte[]? currentUser, out PptLive? live, out List<string> warnings)
    {
        var reader = new PptReader(document);
        var slides = reader.ReadSlides(currentUser ?? Array.Empty<byte>());
        warnings = reader._warnings;
        live = reader._live;
        return slides;
    }

    // ── records ────────────────────────────────────────────────────────────────

    /// <summary>A record header and the bounds of its content, already clamped to what holds it.</summary>
    private readonly record struct Record(int Offset, int Instance, int Type, int Start, int End, bool Truncated)
    {
        public int Length => End - Start;
    }

    private uint U32(int offset) =>
        offset >= 0 && offset <= _data.Length - 4 ? BinaryPrimitives.ReadUInt32LittleEndian(_data.AsSpan(offset)) : 0;

    /// <summary>The record at <paramref name="offset"/>, or null when no header fits before <paramref name="limit"/>.</summary>
    private Record? RecordAt(long offset, int limit)
    {
        if (offset < 0 || offset > limit - 8) return null;
        int at = (int)offset;
        int start = at + 8;
        uint length = U32(at + 4);
        bool truncated = length > (uint)(limit - start);
        int verInstance = OleUtil.U16(_data, at);
        return new Record(at, verInstance >> 4, OleUtil.U16(_data, at + 2), start,
            truncated ? limit : start + (int)length, truncated);
    }

    /// <summary>
    /// The records between two offsets. One that claims to reach past the end is cut there and is the last:
    /// what follows it cannot be told apart. Nothing outside the range is affected, so a damaged container
    /// costs its own content only.
    /// </summary>
    private IEnumerable<Record> Children(int start, int end)
    {
        int at = start;
        while (RecordAt(at, end) is { } record)
        {
            Cancel.Every(_records++, 0xFF);
            if (record.Truncated) Warn(TruncatedWarning);
            yield return record;
            at = record.End;
        }
    }

    private void Warn(string message)
    {
        if (!_warnings.Contains(message)) _warnings.Add(message);
    }

    // ── presentation structure ─────────────────────────────────────────────────

    /// <summary>One text of a slide, typed by its <c>TextHeaderAtom</c>.</summary>
    private readonly record struct TextBlock(uint Type, string Text)
    {
        public bool IsTitle => Type is TextTypeTitle or TextTypeCenterTitle;
    }

    /// <summary>One <c>SlidePersistAtom</c> and the text blocks that follow it.</summary>
    private sealed class ListEntry
    {
        public uint PersistId;
        public uint SlideId;
        public List<TextBlock> Outline = new();
    }

    private List<PptSlide> ReadSlides(byte[] currentUser)
    {
        if (currentUser.Length >= 16
            && BinaryPrimitives.ReadUInt32LittleEndian(currentUser.AsSpan(12)) == EncryptedHeaderToken)
        {
            Warn("The presentation is encrypted; its text was not extracted");
            return new List<PptSlide>();
        }

        var topLevel = Children(0, _data.Length).ToList();

        long newestEdit = currentUser.Length >= 20
            ? BinaryPrimitives.ReadUInt32LittleEndian(currentUser.AsSpan(16))
            : topLevel.FindLast(r => r.Type == RtUserEditAtom) is { Type: RtUserEditAtom } last ? last.Offset : -1;

        return ReadLiveSlides(newestEdit, topLevel) ?? ReadSlidesInStreamOrder(topLevel);
    }

    /// <summary>The slides the newest save names, or null when the file does not say which those are.</summary>
    private List<PptSlide>? ReadLiveSlides(long newestEdit, List<Record> topLevel)
    {
        var persist = new Dictionary<uint, uint>();
        var directories = new HashSet<uint>();
        uint documentId = 0;
        long edit = newestEdit;
        for (int hop = 0; hop < MaxUserEdits; hop++)
        {
            Cancel.ThrowIfRequested();
            if (RecordAt(edit, _data.Length) is not { Type: RtUserEditAtom, Length: >= 20 } atom) break;
            if (hop == 0) documentId = U32(atom.Start + 16);
            if (directories.Add(U32(atom.Start + 12))) ReadPersistDirectory(U32(atom.Start + 12), persist);

            // Zero at the first save. An offset that does not go back is damage, and following it might never end.
            long previous = U32(atom.Start + 8);
            if (previous == 0 || previous >= edit) break;
            edit = previous;
            if (hop == MaxUserEdits - 1)
                LimitWarnings.Note("max_user_edits", "ppt",
                    $"Only the last {LimitWarnings.Number(MaxUserEdits)} saves of the file were read; what was last changed before them may be missing.");
        }

        if (LiveRecord(persist, documentId, RtDocument) is not { } document) return null;
        var entries = ReadList(document, SlideList);
        if (entries.Count == 0) return null;

        var slides = new List<PptSlide>(entries.Count);
        var live = new PptLive { Offsets = persist, Document = (document.Start, document.End) };
        var read = new HashSet<int>(); // each container is one slide's, so a list cannot repeat the work
        foreach (var entry in entries)
        {
            var container = LiveRecord(persist, entry.PersistId, RtSlide);
            if (container is { } found && !read.Add(found.Offset)) container = null;
            slides.Add(BuildSlide((uint)slides.Count + 1, container, entry.Outline));
            if (container is { } own) live.NumberByOffset[own.Offset] = slides[^1].Number;
        }
        if (read.Count == 0) return null;
        _live = live;

        var notesPages = ReadList(document, NotesList)
            .Select(entry => LiveRecord(persist, entry.PersistId, RtNotes))
            .OfType<Record>()
            .Distinct()
            .ToList();
        // Without a list, a page still names its slide.
        AttachNotes(slides, entries, notesPages.Count > 0 ? notesPages : topLevel.Where(r => r.Type == RtNotes));
        return slides;
    }

    /// <summary>
    /// The deck as the stream holds it, for a file whose persist chain cannot be followed. The nth outline entry
    /// belongs to the nth slide.
    /// </summary>
    private List<PptSlide> ReadSlidesInStreamOrder(List<Record> topLevel)
    {
        var entries = new List<ListEntry>();
        foreach (var document in topLevel.Where(r => r.Type == RtDocument))
            if (ReadList(document, SlideList) is { Count: > 0 } found) entries = found;

        var containers = topLevel.Where(r => r.Type == RtSlide).ToList();
        var slides = new List<PptSlide>();
        for (int i = 0; i < Math.Max(entries.Count, containers.Count); i++)
            slides.Add(BuildSlide((uint)i + 1,
                i < containers.Count ? containers[i] : null,
                i < entries.Count ? entries[i].Outline : new List<TextBlock>()));
        AttachNotes(slides, entries, topLevel.Where(r => r.Type == RtNotes));

        if (slides.Count == 0)
        {
            // No slide at all, but there may be text: one slide holds it rather than losing it.
            var loose = new List<string>();
            CollectLooseText(topLevel, loose, 0);
            if (loose.Count > 0) slides.Add(new PptSlide { Number = 1, Texts = loose });
        }
        return slides;
    }

    private void CollectLooseText(IEnumerable<Record> records, List<string> texts, int depth)
    {
        foreach (var record in records)
        {
            if (record.Type is RtMainMaster or RtHandout or RtNotes) continue;
            if (record.Type is RtTextCharsAtom or RtTextBytesAtom)
            {
                string text = ReadText(record);
                if (text.Length > 0) texts.Add(text);
            }
            else if ((_data[record.Offset] & 0x0F) == 0x0F)
            {
                if (depth >= MaxDepth)
                {
                    LimitWarnings.Note("max_record_depth", "ppt", $"Records nested more than {MaxDepth} levels deep were not read.");
                    continue;
                }
                CollectLooseText(Children(record.Start, record.End), texts, depth + 1);
            }
        }
    }

    private void ReadPersistDirectory(uint offset, Dictionary<uint, uint> persist)
    {
        if (RecordAt(offset, _data.Length) is not { Type: RtPersistDirectoryAtom } directory) return;
        int at = directory.Start;
        while (at <= directory.End - 4)
        {
            // The low 20 bits are the first id, the high 12 how many consecutive ids follow.
            uint packed = U32(at);
            uint firstId = packed & 0xFFFFF;
            uint count = packed >> 20;
            at += 4;
            for (uint i = 0; i < count && at <= directory.End - 4; i++, at += 4)
                persist.TryAdd(firstId + i, U32(at)); // the newest save is read first and wins
        }
    }

    private Record? LiveRecord(Dictionary<uint, uint> persist, uint id, int type) =>
        persist.TryGetValue(id, out uint offset) && RecordAt(offset, _data.Length) is { } record && record.Type == type
            ? record
            : null;

    private List<ListEntry> ReadList(Record document, int instance)
    {
        var entries = new List<ListEntry>();
        foreach (var list in Children(document.Start, document.End))
        {
            if (list.Type != RtSlideListWithText || list.Instance != instance) continue;
            uint? textType = null;
            foreach (var record in Children(list.Start, list.End))
            {
                if (record is { Type: RtSlidePersistAtom, Length: >= 16 })
                {
                    entries.Add(new ListEntry { PersistId = U32(record.Start), SlideId = U32(record.Start + 12) });
                    textType = null;
                }
                else if (entries.Count > 0)
                {
                    AddTextRecord(record, entries[^1].Outline, ref textType);
                }
            }
        }
        return entries;
    }

    /// <summary>
    /// Add what one record contributes to a run of text blocks. Every <c>TextHeaderAtom</c> opens a block, also
    /// one that is left empty: the blocks are addressed by their index.
    /// </summary>
    private void AddTextRecord(Record record, List<TextBlock> blocks, ref uint? textType)
    {
        switch (record.Type)
        {
            case RtTextHeaderAtom:
                textType = U32(record.Start);
                blocks.Add(new TextBlock(textType.Value, ""));
                break;
            case RtTextCharsAtom:
            case RtTextBytesAtom:
                string text = ReadText(record);
                if (textType is { } type) blocks[^1] = new TextBlock(type, text);
                else blocks.Add(new TextBlock(TextTypeOther, text));
                textType = null;
                break;
        }
    }

    // ── slides ─────────────────────────────────────────────────────────────────

    private PptSlide BuildSlide(uint number, Record? container, List<TextBlock> outline)
    {
        Cancel.ThrowIfRequested();
        var blocks = new List<TextBlock>();
        var shown = new bool[outline.Count];
        var result = new PptSlide { Number = number };
        if (container is { } slide) CollectPage(slide, outline, shown, blocks, result.Tables);

        // A block no shape names is text of the slide all the same, unless a shape holds its own copy. It is
        // placeholder text, so it goes where the placeholders do, ahead of the text boxes. A title a shape draws
        // as ordinary text is taken out of it, being the title.
        var unplaced = new List<TextBlock>();
        for (int i = 0; i < outline.Count; i++)
        {
            if (shown[i] || outline[i].Text.Length == 0) continue;
            int at = -1;
            int holder = blocks.FindIndex(block => (at = LinesAt(block.Text, outline[i].Text)) >= 0);
            if (holder >= 0 && !outline[i].IsTitle) continue;
            if (holder >= 0)
                blocks[holder] = blocks[holder] with { Text = blocks[holder].Text.Remove(at, outline[i].Text.Length).Trim('\n') };
            unplaced.Add(outline[i]);
        }
        blocks.InsertRange(0, unplaced);

        int title = blocks.FindIndex(b => b.IsTitle && b.Text.Trim().Length > 0);
        for (int i = 0; i < blocks.Count; i++)
        {
            if (i == title) result.Title = blocks[i].Text;
            else if (blocks[i].Text.Length > 0) result.Texts.Add(blocks[i].Text);
        }
        return result;
    }

    /// <summary>Where a text stands in another as whole lines, or -1.</summary>
    private static int LinesAt(string text, string lines)
    {
        for (int at = 0; (at = text.IndexOf(lines, at, StringComparison.Ordinal)) >= 0; at++)
        {
            int end = at + lines.Length;
            if ((at == 0 || text[at - 1] == '\n') && (end == text.Length || text[end] == '\n')) return at;
        }
        return -1;
    }

    /// <summary>
    /// The texts and tables of a slide, or of a notes page when <paramref name="tables"/> is null: those of its
    /// drawing, and what a writer put straight into the page.
    /// </summary>
    private void CollectPage(
        Record page, List<TextBlock> outline, bool[] shown, List<TextBlock> blocks, List<List<List<string>>>? tables)
    {
        uint? textType = null;
        foreach (var child in Children(page.Start, page.End))
        {
            if (child.Type is RtDrawing or RtArtDrawing) CollectShapes(child, outline, shown, blocks, tables, 0);
            else if (child.Type == RtArtGroup) CollectGroup(child, outline, shown, blocks, tables, 0);
            else if (child.Type == RtArtShape) CollectShapeText(child, outline, shown, blocks, tables is null);
            else AddTextRecord(child, blocks, ref textType);
        }
    }

    private void CollectGroup(
        Record group, List<TextBlock> outline, bool[] shown, List<TextBlock> blocks, List<List<List<string>>>? tables, int depth)
    {
        if (tables is null || ReadTable(group, outline, shown) is not { } table)
            CollectShapes(group, outline, shown, blocks, tables, depth + 1);
        else if (table.Count > 0) tables.Add(table);
    }

    /// <summary>
    /// The table a group of shapes draws, or null when it is none or not all of its text is in a cell. A table's
    /// own shape carries table properties and there is one text shape per cell, in any order, so the grid is
    /// rebuilt from their positions: every left edge starts a column, every top edge a row. Columns and rows
    /// without text go.
    /// </summary>
    private List<List<string>>? ReadTable(Record group, List<TextBlock> outline, bool[] shown)
    {
        const int tableProperties = 0x039F, lineShape = 20;

        if (OfficeArt.RecordAt(_data, group.Start, group.End) is not { Type: RtArtShape } own
            || OfficeArt.ShapeProperty(_data, own, tableProperties) is null)
            return null;

        var cells = new List<(int Left, int Top, string Text)>();
        var shownBefore = (bool[])shown.Clone();
        foreach (var shape in Children(own.End, group.End))
        {
            if (shape.Type != RtArtShape) continue;
            var texts = new List<TextBlock>();
            CollectShapeText(shape, outline, shown, texts, notesPage: false);
            string text = string.Join(' ', texts.SelectMany(block =>
                block.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));

            Record? anchor = null;
            bool isLine = false;
            foreach (var record in Children(shape.Start, shape.End))
            {
                if (record is { Type: RtArtChildAnchor, Length: >= 16 }) anchor ??= record;
                isLine |= record is { Type: RtArtShapeRecord, Instance: lineShape };
            }
            int Edge(int i) => (int)U32(anchor!.Value.Start + 4 * i);
            if (!isLine && anchor is not null && Edge(2) > Edge(0) && Edge(3) > Edge(1) && cells.Count < MaxTableCells)
                cells.Add((Edge(0), Edge(1), text));
            else if (text.Length > 0 && !isLine)
            {
                cells.Clear();
                break;
            }
        }

        var columns = cells.Select(cell => cell.Left).Distinct().Order().ToList();
        var rows = cells.Select(cell => cell.Top).Distinct().Order().ToList();
        if (cells.Count == 0 || (long)columns.Count * rows.Count > MaxTableCells)
        {
            // Its shapes are read as any other's.
            shownBefore.CopyTo(shown, 0);
            return null;
        }
        var grid = rows.Select(_ => columns.Select(_ => "").ToList()).ToList();
        foreach (var (left, top, text) in cells)
        {
            var row = grid[rows.BinarySearch(top)];
            int column = columns.BinarySearch(left);
            row[column] = row[column].Length == 0 ? text : text.Length == 0 ? row[column] : row[column] + " " + text;
        }
        var kept = Enumerable.Range(0, columns.Count).Where(c => grid.Exists(row => row[c].Length > 0)).ToList();
        return grid.Where(row => row.Exists(text => text.Length > 0)).Select(row => kept.Select(c => row[c]).ToList()).ToList();
    }

    /// <summary>
    /// Collect the texts of a drawing's shapes. Only the records that can hold a shape are entered: what else a
    /// slide holds may be flagged as a container without being one.
    /// </summary>
    private void CollectShapes(
        Record container, List<TextBlock> outline, bool[] shown, List<TextBlock> blocks, List<List<List<string>>>? tables, int depth)
    {
        if (depth > MaxDepth)
        {
            LimitWarnings.Note("max_shape_depth", "ppt", $"Shapes grouped more than {MaxDepth} levels deep were not read.");
            return;
        }
        foreach (var child in Children(container.Start, container.End))
        {
            if (child.Type == RtArtDrawing) CollectShapes(child, outline, shown, blocks, tables, depth + 1);
            else if (child.Type == RtArtGroup) CollectGroup(child, outline, shown, blocks, tables, depth);
            else if (child.Type == RtArtShape) CollectShapeText(child, outline, shown, blocks, tables is null);
        }
    }

    private void CollectShapeText(
        Record shape, List<TextBlock> outline, bool[] shown, List<TextBlock> blocks, bool notesPage)
    {
        var own = new List<TextBlock>();
        foreach (var child in Children(shape.Start, shape.End))
        {
            if (child.Type == RtArtClientData && notesPage)
            {
                // The date, page number, footer and header of a notes page are its furniture, not notes.
                foreach (var data in Children(child.Start, child.End))
                    if (data is { Type: RtPlaceholderAtom, Length: >= 5 } && _data[data.Start + 4] is >= 0x07 and <= 0x0A)
                        return;
            }
            if (child.Type == RtArtProperties && WordArtText(child) is { Length: > 0 } wordArt)
                own.Add(new TextBlock(TextTypeOther, wordArt));
            if (child.Type != RtArtClientTextbox) continue;

            uint? textType = null;
            foreach (var record in Children(child.Start, child.End))
            {
                if (record is { Type: RtOutlineTextRefAtom, Length: >= 4 })
                {
                    uint index = U32(record.Start);
                    if (index >= outline.Count || shown[index]) continue;
                    shown[index] = true;
                    own.Add(outline[(int)index]);
                }
                else
                {
                    AddTextRecord(record, own, ref textType);
                }
            }
        }
        blocks.AddRange(own);
    }

    /// <summary>
    /// The text of a WordArt shape, which is drawn from a property of the shape ([MS-ODRAW] 2.3.22,
    /// <c>gtextUNICODE</c>) and is in no text record.
    /// </summary>
    private string? WordArtText(Record properties)
    {
        const int textProperty = 0x00C0, booleanProperties = 0x00FF;
        const uint isWordArt = 0x40004000; // fUsefGtext and fGtext

        // The fixed-size entries come first, then the data of the ones flagged as having some, in the same order.
        long data = properties.Start + properties.Instance * 6L;
        string? text = null;
        bool shown = false;
        for (int i = 0; i < properties.Instance && properties.Start + i * 6 + 6 <= properties.End; i++)
        {
            int entry = properties.Start + i * 6;
            int id = OleUtil.U16(_data, entry);
            uint value = U32(entry + 2);
            if ((id & 0x3FFF) == booleanProperties) shown = (value & isWordArt) == isWordArt;
            if ((id & 0x8000) == 0) continue;
            if ((id & 0x3FFF) == textProperty && data + value <= properties.End)
                text = CleanText(Encoding.Unicode.GetString(_data, (int)data, (int)value));
            data += value;
        }
        return shown ? text : null;
    }

    // ── notes ──────────────────────────────────────────────────────────────────

    private void AttachNotes(List<PptSlide> slides, List<ListEntry> entries, IEnumerable<Record> notesPages)
    {
        var slideById = new Dictionary<uint, PptSlide>();
        for (int i = 0; i < entries.Count; i++) slideById[entries[i].SlideId] = slides[i];

        int ordinal = 0; // with no list to look the ids up in, the nth page is the nth slide's
        foreach (var page in notesPages)
        {
            Cancel.ThrowIfRequested();
            var blocks = new List<TextBlock>();
            uint slideId = NotesMasterSlideId;
            foreach (var child in Children(page.Start, page.End))
            {
                if (child is { Type: RtNotesAtom, Length: >= 4 }) slideId = U32(child.Start);
            }
            CollectPage(page, new List<TextBlock>(), Array.Empty<bool>(), blocks, tables: null);
            slideById.TryGetValue(slideId, out var slide);
            if (entries.Count == 0 && slideId != NotesMasterSlideId && ordinal < slides.Count) slide = slides[ordinal++];
            if (slide is null) continue;

            // In stream order an older save's page comes first, so the last one is the current one.
            string text = string.Join("\n", blocks.Select(b => b.Text).Where(t => t.Length > 0)).Trim();
            slide.Notes = text.Length > 0 ? text : null;
        }
    }

    // ── text ───────────────────────────────────────────────────────────────────

    private string ReadText(Record record)
    {
        var text = new StringBuilder(record.Length);
        if (record.Type == RtTextCharsAtom)
        {
            for (int i = record.Start; i + 1 < record.End; i += 2) text.Append((char)OleUtil.U16(_data, i));
        }
        else
        {
            for (int i = record.Start; i < record.End; i++) text.Append(OleUtil.Cp1252ToChar(_data[i]));
        }
        return CleanText(text.ToString());
    }

    /// <summary>
    /// A carriage return ends a paragraph and a vertical tab breaks a line. An asterisk alone stands for a slide
    /// number, a date or the like, whose value is not in the text.
    /// </summary>
    private static string CleanText(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (c is '\r' or '\x0B') result.Append('\n');
            else if (c >= '\x20' || c is '\n' or '\t') result.Append(c);
        }
        string cleaned = string.Join("\n", result.ToString().Split('\n').Select(line => line.TrimEnd()));
        return cleaned.All(c => c == '*' || char.IsWhiteSpace(c)) ? "" : cleaned;
    }
}
