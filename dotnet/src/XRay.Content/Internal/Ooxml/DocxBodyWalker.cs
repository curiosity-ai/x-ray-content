using System.Text;
using System.Xml.Linq;
using XRay.Content.Core;
using XRay.Content.Types;

namespace XRay.Content.Internal.Ooxml;

/// <summary>What the header and footer rules and the page-break estimate need of a <c>w:sectPr</c>.</summary>
internal sealed class DocxSection
{
    /// <summary>Slot 0 first page, 1 default, 2 even pages.</summary>
    public readonly List<(int Slot, string Id)> HeaderRefs = new();
    public readonly List<(int Slot, string Id)> FooterRefs = new();
    public bool TitlePage;
    public long? TextHeightTwips;

    /// <summary>The element index the section ends at, once known.</summary>
    public int? End;
}

/// <summary>
/// Walks the content of a WordprocessingML part in document order. Ports <c>parse_body_elements</c>
/// (<c>extraction/docx/parser.rs</c>).
/// </summary>
/// <remarks>
/// The walk visits every element wherever it sits, as upstream's event loop does. Runs are wrapped by
/// many containers (<c>w:ins</c>, <c>w:moveTo</c>, <c>w:smartTag</c>, <c>w:sdt</c>, <c>w:fldSimple</c>,
/// <c>w:customXml</c>), at block level and inline, and what they wrap is document text. Only the
/// containers whose content does not show are named: <c>w:moveFrom</c>, a placeholder's
/// <c>w:sdtContent</c>, the alternative of a drawing already read. It follows parent and sibling links
/// rather than recursing, so nesting costs no stack.
/// </remarks>
internal sealed class DocxBodyWalker
{
    private static readonly HashSet<string> ValidHighlights = new()
    {
        "yellow", "green", "cyan", "magenta", "blue", "red", "darkBlue", "darkCyan", "darkGreen",
        "darkMagenta", "darkRed", "darkYellow", "darkGray", "lightGray", "black", "none",
    };

    /// <summary>Largest <c>w:gridSpan</c>, <c>w:gridBefore</c> or <c>w:gridAfter</c> honoured (upstream's
    /// <c>MAX_CELL_GRID_SPAN</c>); Word itself stops at 63 columns.</summary>
    private const uint MaxGridSpan = 1024;

    /// <summary>The bookmark Word writes for "go back to the last edit".</summary>
    private const string GoBackBookmark = "_GoBack";

    public List<DocElement> Elements = new();
    public readonly List<DocxDrawing> Drawings = new();
    public readonly List<DocxParagraph> Paragraphs = new();
    public readonly List<DocxTable> Tables = new();
    public readonly List<DocxSection> Sections = new();
    public readonly List<string> CommentRefs = new();
    public readonly Dictionary<string, int> NoteNumbers = new(StringComparer.Ordinal);

    private readonly HashSet<string> _notesInDeletedCells = new(StringComparer.Ordinal);
    private readonly HashSet<string> _commentsInDeletedCells = new(StringComparer.Ordinal);

    private readonly Dictionary<string, string> _rels;
    private readonly SecurityBudget _budget;
    private readonly List<ProcessingWarning> _warnings;
    private readonly bool _trackLinks;
    private readonly DocxParts? _parts;

    private readonly Stack<TableState> _tables = new();
    private DocxParagraph? _bodyParagraph;
    private DocxRun? _run;
    private readonly StringBuilder _runText = new();

    // Fields: everything between a `begin` and its `separate` is instruction, not text.
    private bool _inFieldInstruction;
    private readonly StringBuilder _instruction = new();
    private readonly Stack<string?> _savedUrls = new();
    private string? _url;
    private int _linkDepth;
    private (DocxParagraph Paragraph, int Start, string Url)? _link;

    // Tables of contents: a content control with the gallery name, or a TOC field.
    private readonly Stack<bool> _tocSimpleFields = new();
    private int _fieldDepth;
    private int? _tocFieldDepth;
    private int _openTocs;

    // Content that is in the file and does not show: a move's origin, a placeholder prompt, a deleted cell.
    private int _dropped;
    private readonly Stack<(bool Placeholder, bool Toc)> _controls = new();
    private readonly HashSet<XElement> _hiddenContents = new();

    private bool _textSinceBreak = true;
    private int _pendingParagraphBreaks, _pendingTableBreaks;
    private (int Depth, int Row, int Cell)? _lastTableBreak;

    private DocxSection? _pendingSection;
    private bool _paragraphMarkDeleted, _ambiguousSections;

    private sealed class TableState
    {
        public readonly DocxTable Table = new();
        public DocxRow? Row;
        public DocxCell? Cell;
        public DocxParagraph? Paragraph;
        public int RowOrdinal, CellOrdinal;
        public uint GridAfter;
        public bool RowDeleted, CellDeleted;
        public bool TextSinceBreakBeforeRow, TextSinceBreakBeforeCell;
        public int DeletedCells, LiveCells;
        public readonly List<DocxRow> RowsWithDeletedCells = new();

        /// <summary>The text of boxes anchored in the paragraph being read.</summary>
        public readonly List<DocxParagraph> Boxes = new();

        /// <summary>Whether the limit of cells was reached in this table: nothing more is added to it.</summary>
        public bool Cut;

        public bool InDeletedContent => RowDeleted || CellDeleted;
    }

    public DocxBodyWalker(
        Dictionary<string, string> rels, SecurityBudget budget, List<ProcessingWarning> warnings, bool trackLinks,
        DocxParts? parts = null)
    {
        _rels = rels;
        _budget = budget;
        _warnings = warnings;
        _trackLinks = trackLinks;
        _parts = parts;
        _spareSlots = Math.Min(Math.Max(0, budget.Limits.MaxTableCells), long.MaxValue / SlotsPerCell) * SlotsPerCell;
    }

    public bool IsDeletedNote(DocxNoteRef note) =>
        _notesInDeletedCells.Contains(note.Key) && !NoteNumbers.ContainsKey(note.Key);

    public bool IsDeletedComment(string id) => _commentsInDeletedCells.Contains(id) && !CommentRefs.Contains(id);

    public void Walk(XElement root)
    {
        XElement parent = root;
        XNode? node = root.FirstNode;
        while (true)
        {
            while (node is null)
            {
                if (parent == root)
                {
                    if (_savedUrls.Count > 0 || _inFieldInstruction)
                        DocxReader.Warn(_warnings, "A field was never closed; the text after its start may be incomplete");
                    return;
                }
                End(parent);
                _budget.Leave();
                node = parent.NextNode;
                parent = parent.Parent!;
            }

            // Out of steps or text: leave what is open in good order, so that what was read stands.
            if (!_budget.Continue())
            {
                node = null;
                continue;
            }
            if (node is XElement element)
            {
                _budget.Enter();
                if (Start(element))
                {
                    parent = element;
                    node = element.FirstNode;
                    continue;
                }
                _budget.Leave();
            }
            node = node.NextNode;
        }
    }

    private DocxParagraph? CurrentParagraph => _tables.TryPeek(out var table) ? table.Paragraph : _bodyParagraph;

    private bool InDeletedContent => _tables.Any(table => table.InDeletedContent);

    /// <summary>Open an element. Returns whether to walk its content (and call <see cref="End"/> after it).</summary>
    private bool Start(XElement e)
    {
        switch (e.Name.LocalName)
        {
            case "p":
                _link = null;
                _paragraphMarkDeleted = false;
                var paragraph = new DocxParagraph { InTableOfContents = _openTocs > 0 };
                if (_tables.TryPeek(out var enclosing)) enclosing.Paragraph = paragraph;
                else _bodyParagraph = paragraph;
                return true;
            case "pPr": ReadParagraphProperties(e); return false;

            case "r":
                _run = new DocxRun { HyperlinkUrl = _url };
                _runText.Clear();
                return true;
            case "rPr":
                if (_run is not null) ReadRunProperties(e, _run);
                return false;
            case "t":
                if (!_inFieldInstruction && _run is not null) AppendText(e.Value);
                return false;
            case "instrText":
                if (_inFieldInstruction)
                {
                    _link = null;
                    _instruction.Append(_budget.Fit(e.Value));
                }
                return false;
            case "delText": return false;
            case "tab" or "ptab": AppendGlyph("\t"); return false;
            case "noBreakHyphen": AppendGlyph("\u2011"); return false;
            case "sym": AppendGlyph(ReadSymbol(e)); return false;
            case "br" or "cr":
                if (e.Name.LocalName == "br" && DocxReader.Attr(e, "type") == "page")
                {
                    if (InDeletedContent) return false;
                    RecordPageBreak(isHint: false);
                    _textSinceBreak = false;
                }
                else if (_run is not null) _runText.Append('\n');
                return false;
            case "lastRenderedPageBreak":
                // Word writes this hint at the start of the first run of a page it laid out, also right
                // after an authored break that already recorded the same transition, so it counts only
                // when content was read since the last break.
                if (_textSinceBreak && !InDeletedContent)
                {
                    RecordPageBreak(isHint: true);
                    _textSinceBreak = false;
                }
                return false;

            case "footnoteReference": NoteReference(e, isEndnote: false); return false;
            case "endnoteReference": NoteReference(e, isEndnote: true); return false;
            case "commentReference": CommentReference(e); return false;
            case "bookmarkStart":
                if (DocxReader.Attr(e, "name") is { Length: > 0 } name && name != GoBackBookmark && CurrentParagraph is { } target)
                    (target.Bookmarks ??= new()).Add(name);
                return false;

            case "moveFrom": _dropped++; return true;
            case "sdt": _controls.Push(ReadControl(e)); if (_controls.Peek().Toc) OpenToc(); return true;
            case "sdtPr" or "sdtEndPr": return false;
            case "sdtContent":
                if (_controls.TryPeek(out var control) && control.Placeholder)
                {
                    _dropped++;
                    _hiddenContents.Add(e);
                }
                return true;
            case "fldChar": _link = null; FieldCharacter(DocxReader.Attr(e, "fldCharType")); return false;
            case "fldSimple":
            {
                _link = null;
                string instruction = DocxReader.Attr(e, "instr") ?? "";
                _savedUrls.Push(_url);
                _url = HyperlinkFieldUrl(instruction) ?? _url;
                _tocSimpleFields.Push(IsTocField(instruction));
                if (_tocSimpleFields.Peek()) OpenToc();
                return true;
            }
            case "hyperlink": OpenHyperlink(e); return true;

            case "drawing": AddDrawing(ParseDrawing(e)); return false;
            case "pict" or "object": AddVmlTextBox(e); return false;
            // The same shape again, for a reader that cannot draw the choice before it.
            case "Fallback": return e.Parent!.Elements().First().Name.LocalName != "Choice";

            case "oMathPara": AddMath(OmmlMath.ConvertOMathPara(e), display: true); return false;
            case "oMath": AddMath(OmmlMath.ConvertOMath(e), display: false); return false;

            case "tbl": _link = null; _tables.Push(new TableState()); return true;
            case "tblPr":
                if (_tables.TryPeek(out var described))
                    described.Table.Caption = DocxReader.Val(Child(e, "tblCaption"));
                return false;
            case "tr": StartRow(); return true;
            case "trPr": ReadRowProperties(e); return false;
            case "tc": _link = null; StartCell(); return true;
            case "tcPr": ReadCellProperties(e); return false;
            case "sectPr": AddSection(e); return false;

            // Property lists: nothing in them is text, and a change record repeats properties that no
            // longer apply.
            case "tblGrid" or "tblPrEx" or "pPrChange" or "rPrChange" or "trPrChange" or "tcPrChange": return false;
            default: return true;
        }
    }

    private void End(XElement e)
    {
        switch (e.Name.LocalName)
        {
            case "r":
                if (_run is { } run && _dropped == 0)
                {
                    run.Text = _runText.ToString();
                    CurrentParagraph?.Runs.Add(run);
                }
                _run = null;
                break;
            case "p": EndParagraph(); break;
            case "moveFrom": _dropped--; break;
            case "sdt": if (_controls.Pop().Toc) _openTocs--; break;
            case "sdtContent": if (_hiddenContents.Remove(e)) _dropped--; break;
            case "fldSimple":
                if (_tocSimpleFields.Pop()) _openTocs--;
                if (_savedUrls.TryPop(out var saved)) _url = saved;
                break;
            case "hyperlink": CloseHyperlink(); break;
            case "tc": EndCell(); break;
            case "tr": EndRow(); break;
            case "tbl": EndTable(); break;
        }
    }

    private static XElement? Child(XElement e, string localName) =>
        e.Elements().FirstOrDefault(child => child.Name.LocalName == localName);

    // ── runs ───────────────────────────────────────────────────────────────────

    private void AppendText(string text)
    {
        text = _budget.Fit(text);
        _runText.Append(text);
        if (text.Length > 0) _textSinceBreak = true;
    }

    /// <summary>Append a character an empty element stands for. Outside a run it is a definition (a tab stop).</summary>
    private void AppendGlyph(string glyph)
    {
        if (_run is null) return;
        _runText.Append(glyph);
        _textSinceBreak = true;
    }

    private string ReadSymbol(XElement e)
    {
        string text = Symbol(e);
        if (text == SymbolFonts.Unknown && _run is not null)
            DocxReader.Warn(_warnings, $"Could not map w:sym character code '{DocxReader.Attr(e, "char")}' in font "
                                       + $"'{DocxReader.Attr(e, "font")}'; inserted a placeholder");
        return text;
    }

    /// <summary>The character a <c>w:sym</c> shows, which depends on its font.</summary>
    private static string Symbol(XElement e) => SymbolFonts.Decode(DocxReader.Attr(e, "font"), DocxReader.Attr(e, "char"));

    private static void ReadRunProperties(XElement rPr, DocxRun run)
    {
        foreach (var f in rPr.Elements())
        {
            switch (f.Name.LocalName)
            {
                case "b": run.Bold = DocxReader.FormatEnabled(f); break;
                case "i": run.Italic = DocxReader.FormatEnabled(f); break;
                case "u": run.Underline = DocxReader.FormatEnabled(f); break;
                case "strike" or "dstrike": run.Strike = DocxReader.FormatEnabled(f); break;
                case "vertAlign":
                    if (DocxReader.Val(f) is not { } align) break;
                    run.Subscript = align == "subscript";
                    run.Superscript = align == "superscript";
                    break;
                case "sz":
                    if (uint.TryParse(DocxReader.Val(f), out var size)) run.FontSize = size;
                    break;
                case "color":
                    if (DocxReader.Val(f) is { Length: 6 } color && color.All(char.IsAsciiHexDigit)) run.FontColor = color;
                    break;
                case "highlight":
                    if (DocxReader.Val(f) is { } highlight && ValidHighlights.Contains(highlight)) run.Highlight = true;
                    break;
            }
        }
    }

    private void AddMath(string latex, bool display)
    {
        // An equation cut short is no equation.
        if (latex.Length == 0 || _dropped > 0 || _budget.Fit(latex).Length < latex.Length) return;
        CurrentParagraph?.Runs.Add(new DocxRun { MathLatex = latex, MathDisplay = display });
        _textSinceBreak = true;
    }

    private void NoteReference(XElement e, bool isEndnote)
    {
        if (_run is null || DocxReader.Attr(e, "id") is not { } id) return;

        var note = new DocxNoteRef(id, isEndnote);
        if (id == "-1" || _parts?.Separators.Contains(note.Key) == true) return;
        bool recorded = _dropped == 0 && (_tables.Count > 0 || _bodyParagraph is not null);
        if (InDeletedContent) _notesInDeletedCells.Add(note.Key);
        if (!recorded) return;

        // One sequence over footnotes and endnotes, by first reference.
        if (!NoteNumbers.TryGetValue(note.Key, out int number)) NoteNumbers[note.Key] = number = NoteNumbers.Count + 1;
        int start = _runText.Length;
        _runText.Append($"[^{number}]");
        (_run.NoteMarkers ??= new()).Add((start, _runText.Length));
        _textSinceBreak = true;

        if (_tables.TryPeek(out var table)) (table.Table.NoteRefs ??= new()).Add(note);
        else (_bodyParagraph!.NoteRefs ??= new()).Add(note);
    }

    private void CommentReference(XElement e)
    {
        if (DocxReader.Attr(e, "id") is not { } id) return;
        if (InDeletedContent)
        {
            _commentsInDeletedCells.Add(id);
            return;
        }
        CommentRefs.Add(id);
        if (_run is not null) _runText.Append($"[cmt:{id}]");
    }

    // ── paragraphs ─────────────────────────────────────────────────────────────

    private void ReadParagraphProperties(XElement pPr)
    {
        if (CurrentParagraph is { } para)
        {
            para.StyleId = DocxReader.Val(Child(pPr, "pStyle"));
            if (Child(pPr, "numPr") is { } numPr)
            {
                para.NumId = DocxReader.ParseLong(DocxReader.Val(Child(numPr, "numId")));
                if (DocxReader.ParseLong(DocxReader.Val(Child(numPr, "ilvl"))) is { } level)
                    para.NumLevel = Math.Clamp(level, 0, DocxNumbering.Levels - 1);
            }
            if (Child(pPr, "rPr") is { } mark)
                _paragraphMarkDeleted = mark.Elements().Any(e => e.Name.LocalName is "del" or "moveFrom");
        }
        if (Child(pPr, "sectPr") is { } section) AddSection(section);
    }

    private void EndParagraph()
    {
        _paragraphMarkDeleted = false;
        if (CurrentParagraph is { NumId: not (null or 0), NumLevel: null } numbered) numbered.NumLevel = 0;

        if (_tables.TryPeek(out var table))
        {
            if (table.Paragraph is { } inCell) table.Cell?.Paragraphs.Add(inCell);
            table.Paragraph = null;
            table.Cell?.Paragraphs.AddRange(table.Boxes);
            table.Boxes.Clear();
            return;
        }
        if (_bodyParagraph is not { } paragraph) return;

        _bodyParagraph = null;
        Paragraphs.Add(paragraph);
        Elements.Add(new DocElement { Kind = DocElementKind.Paragraph, Paragraph = paragraph });
        AddPageBreaks(ref _pendingParagraphBreaks);
        if (_pendingSection is not null) _pendingSection.End = Elements.Count;
        _pendingSection = null;
    }

    private void AddPageBreaks(ref int count)
    {
        for (; count > 0; count--) Elements.Add(new DocElement { Kind = DocElementKind.PageBreak });
    }

    /// <summary>
    /// Record a page break. A form feed cannot be written into a table or in front of text already read
    /// from the same paragraph, so a break there waits for the element that holds it to be written.
    /// </summary>
    private void RecordPageBreak(bool isHint)
    {
        if (_tables.TryPeek(out var table))
        {
            // A row that crosses a page repeats the hint in each of its cells: one break, not several.
            var position = (_tables.Count, table.RowOrdinal, table.CellOrdinal);
            bool echo = isHint && _lastTableBreak is { } last
                        && last.Depth == position.Count && last.Row == position.RowOrdinal && last.Cell != position.CellOrdinal;
            _lastTableBreak = position;
            if (!echo) _pendingTableBreaks++;
        }
        else if (_runText.Length > 0 && _run is not null || _bodyParagraph is { Runs.Count: > 0 }) _pendingParagraphBreaks++;
        else Elements.Add(new DocElement { Kind = DocElementKind.PageBreak });
    }

    // ── fields, links, content controls ────────────────────────────────────────

    private void OpenToc()
    {
        _openTocs++;
        if (CurrentParagraph is { } paragraph) paragraph.InTableOfContents = true;
    }

    private static (bool Placeholder, bool Toc) ReadControl(XElement sdt)
    {
        if (Child(sdt, "sdtPr") is not { } properties) return default;
        bool toc = Child(properties, "docPartObj") is { } part
                   && string.Equals(DocxReader.Val(Child(part, "docPartGallery"))?.Trim(), "Table of Contents",
                       StringComparison.OrdinalIgnoreCase);
        return (DocxReader.ToggleOn(Child(properties, "showingPlcHdr")), toc);
    }

    private void FieldCharacter(string? type)
    {
        switch (type)
        {
            case "begin":
                _inFieldInstruction = true;
                _instruction.Clear();
                _fieldDepth++;
                break;
            case "separate":
            {
                _inFieldInstruction = false;
                string instruction = _instruction.ToString();
                if (_tocFieldDepth is null && IsTocField(instruction))
                {
                    _tocFieldDepth = _fieldDepth;
                    OpenToc();
                }
                _savedUrls.Push(_url);
                _url = HyperlinkFieldUrl(instruction) ?? _url;
                break;
            }
            case "end":
                _inFieldInstruction = false;
                if (_tocFieldDepth == _fieldDepth)
                {
                    _tocFieldDepth = null;
                    _openTocs--;
                }
                if (_fieldDepth > 0) _fieldDepth--;
                if (_savedUrls.TryPop(out var saved)) _url = saved;
                break;
        }
    }

    private static bool IsTocField(string instruction)
    {
        var text = instruction.AsSpan().Trim();
        return text.StartsWith("TOC", StringComparison.OrdinalIgnoreCase) && (text.Length == 3 || char.IsWhiteSpace(text[3]));
    }

    /// <summary>The target of a <c>HYPERLINK "url"</c> field instruction.</summary>
    private static string? HyperlinkFieldUrl(string instruction)
    {
        var text = instruction.AsSpan().Trim();
        if (!text.StartsWith("HYPERLINK", StringComparison.OrdinalIgnoreCase)) return null;
        text = text["HYPERLINK".Length..].TrimStart();
        if (text.IsEmpty || text[0] != '"') return null;
        int end = text[1..].IndexOf('"');
        if (end < 0) return null;
        var url = text.Slice(1, end).Trim();
        return url.IsEmpty ? null : url.ToString();
    }

    private void OpenHyperlink(XElement e)
    {
        bool bare = _trackLinks && _tables.Count == 0 && _url is null && _savedUrls.Count == 0 && _dropped == 0;
        string? id = e.Attributes().FirstOrDefault(a => a.Name.LocalName == "id" && a.Name.NamespaceName.Length > 0)?.Value;
        string? target = id is not null && _rels.TryGetValue(id, out var mapped) ? mapped : null;
        string? anchor = DocxReader.Attr(e, "anchor");
        if (string.IsNullOrEmpty(anchor)) anchor = null;

        if (target is not null) _url = anchor is not null && !target.Contains('#') ? target + "#" + anchor : target;
        else if (anchor is not null) _url = "#" + anchor;
        else if (id is not null) _url = null;

        _linkDepth++;
        _link = bare && _linkDepth == 1 && _url is not null && _bodyParagraph is { } paragraph
            ? (paragraph, paragraph.Runs.Count, _url)
            : null;
    }

    private void CloseHyperlink()
    {
        _linkDepth--;
        if (_link is { } link && link.Paragraph == _bodyParagraph)
        {
            var runs = link.Paragraph.Runs;
            int first = -1, withText = 0;
            bool uniform = true;
            for (int i = link.Start; i < runs.Count; i++)
            {
                uniform &= runs[i].MathLatex is null && runs[i].HyperlinkUrl == link.Url;
                if (runs[i].Text.Length == 0) continue;
                if (withText++ == 0) first = i;
            }
            if (uniform && withText > 1) (link.Paragraph.LinkRanges ??= new()).Add((first, runs.Count));
        }
        _link = null;
        _url = null;
    }

    // ── drawings ───────────────────────────────────────────────────────────────

    private void AddDrawing(DocxDrawing drawing)
    {
        if (_dropped > 0) return;
        for (int i = 0; i < drawing.TextBoxes.Count; i++)
        {
            drawing.TextBoxes[i] = _budget.Fit(drawing.TextBoxes[i]);
            // A box drawn over a table is content of the cell it hangs on (a bar of a schedule, a note on a
            // field), and read apart from it says nothing.
            if (_tables.TryPeek(out var table) && table.Cell is not null)
                foreach (string line in drawing.TextBoxes[i].Split('\n'))
                    table.Boxes.Add(new DocxParagraph { Runs = { new DocxRun { Text = line } } });
        }
        drawing.TextBoxes.RemoveAll(text => text.Length == 0 || _tables.TryPeek(out var table) && table.Cell is not null);
        if (drawing is { TextBoxes.Count: 0, ImageRid: null, HasDescription: false }) return;

        Drawings.Add(drawing);
        Elements.Add(new DocElement { Kind = DocElementKind.Drawing, Drawing = drawing });
        _textSinceBreak = true;
    }

    /// <summary>A VML shape contributes only the text of its text box.</summary>
    private void AddVmlTextBox(XElement e)
    {
        var boxes = TextBoxes(e);
        if (boxes.Count > 0) AddDrawing(new DocxDrawing { TextBoxes = boxes });
    }

    private DocxDrawing ParseDrawing(XElement drawing)
    {
        var draw = new DocxDrawing();
        XElement? Find(string name) => drawing.Descendants().FirstOrDefault(e => e.Name.LocalName == name);

        if (Find("blip") is { } blip) draw.ImageRid = DocxReader.Attr(blip, "embed") ?? DocxReader.Attr(blip, "link");
        if (Find("docPr") is { } docPr)
        {
            // Word writes `descr` only when the author fills in the description field, but always
            // writes `name`; without that, an undescribed image reaches the output with no alt text.
            string? description = docPr.Attribute("descr")?.Value;
            draw.HasDescription = !string.IsNullOrEmpty(description);
            if (!draw.HasDescription) description = docPr.Attribute("name")?.Value;
            draw.Description = string.IsNullOrEmpty(description) ? null : description;
        }

        var frame = drawing.Elements().FirstOrDefault(e => e.Name.LocalName is "inline" or "anchor");
        draw.IsInline = frame?.Name.LocalName == "inline";
        if (frame is not null && Child(frame, "extent") is { } extent
            && long.TryParse(extent.Attribute("cx")?.Value, out long cx) && long.TryParse(extent.Attribute("cy")?.Value, out long cy))
            draw.Extent = (cx, cy);
        if (frame is not null && !draw.IsInline)
        {
            long Offset(string axis) =>
                long.TryParse(Child(frame, axis) is { } position ? Child(position, "posOffset")?.Value : null, out long emu) ? emu : 0;
            draw.Offset = (Offset("positionH"), Offset("positionV"));
        }

        draw.TextBoxes = TextBoxes(drawing);
        if (_parts?.DrawnText(drawing) is { } drawn) draw.TextBoxes.Add(drawn);
        return draw;
    }

    /// <summary>
    /// The text of each of a shape's text boxes (a group has many): one line per paragraph, empty ones
    /// left out. Ports <c>collect_txbx_content_text</c> (<c>drawing.rs</c>).
    /// </summary>
    private static List<string> TextBoxes(XElement shape)
    {
        var boxes = new List<string>();
        var lines = new List<string>();
        var line = new StringBuilder();
        foreach (var box in shape.Descendants().Where(e => e.Name.LocalName == "txbxContent"))
        {
            // A nested box is read with the one around it.
            if (box.Ancestors().TakeWhile(a => a != shape).Any(a => a.Name.LocalName == "txbxContent")) continue;
            foreach (var paragraph in box.Descendants().Where(e => e.Name.LocalName == "p"))
            {
                line.Clear();
                foreach (var e in paragraph.Descendants())
                {
                    string? glyph = e.Name.LocalName switch
                    {
                        "t" => e.Value,
                        "tab" when e.Parent!.Name.LocalName != "tabs" => "\t",
                        "ptab" => "\t",
                        "br" or "cr" => "\n",
                        "noBreakHyphen" => "\u2011",
                        "sym" => Symbol(e),
                        "oMath" when OmmlMath.ConvertOMath(e) is { Length: > 0 } latex => "$" + latex + "$",
                        _ => null,
                    };
                    if (glyph is not null && IsVisibleIn(e, paragraph, box)) line.Append(glyph);
                }
                if (line.Length > 0) lines.Add(line.ToString());
            }
            string text = string.Join("\n", lines);
            if (!string.IsNullOrWhiteSpace(text)) boxes.Add(text);
            lines.Clear();
        }
        return boxes;
    }

    /// <summary>Whether a text box's glyph belongs to this paragraph (not one nested in it) and shows.</summary>
    private static bool IsVisibleIn(XElement glyph, XElement paragraph, XElement box)
    {
        bool inside = true;
        foreach (var ancestor in glyph.Ancestors())
        {
            if (ancestor == box) return true;
            if (ancestor == paragraph) inside = false;
            else if (inside && ancestor.Name.LocalName == "p") return false;
            if (ancestor.Name.LocalName is "moveFrom" or "Fallback" or "oMath") return false;
            if (ancestor.Name.LocalName == "sdtContent" && ReadControl(ancestor.Parent!).Placeholder) return false;
        }
        return true;
    }

    // ── tables ─────────────────────────────────────────────────────────────────

    private void StartRow()
    {
        if (!_tables.TryPeek(out var table)) return;
        table.Row = new DocxRow();
        table.RowOrdinal++;
        table.DeletedCells = table.LiveCells = 0;
        table.GridAfter = 0;
    }

    private void ReadRowProperties(XElement trPr)
    {
        if (!_tables.TryPeek(out var table) || table.Row is not { } row) return;
        row.IsHeader = DocxReader.ToggleOn(Child(trPr, "tblHeader"));

        uint before = GridSpan(Child(trPr, "gridBefore")) ?? 0;
        table.GridAfter = GridSpan(Child(trPr, "gridAfter")) ?? 0;
        if (before > 0) AddPadding(row, before);
        if (Child(trPr, "del") is null || table.RowDeleted) return;

        table.RowDeleted = true;
        table.TextSinceBreakBeforeRow = _textSinceBreak;
        _dropped++;
    }

    private void StartCell()
    {
        if (!_tables.TryPeek(out var table)) return;
        table.Cell = new DocxCell();
        table.CellOrdinal++;
    }

    private void ReadCellProperties(XElement tcPr)
    {
        if (!_tables.TryPeek(out var table) || table.Cell is not { } cell) return;
        cell.GridSpan = GridSpan(Child(tcPr, "gridSpan")) ?? 1;
        if (Child(tcPr, "vMerge") is { } merge)
        {
            cell.VMergeRestart = DocxReader.Val(merge) == "restart";
            cell.VMergeContinue = !cell.VMergeRestart;
        }
        if (Child(tcPr, "cellDel") is null || table.CellDeleted) return;

        table.CellDeleted = true;
        table.TextSinceBreakBeforeCell = _textSinceBreak;
        _dropped++;
    }

    private static uint? GridSpan(XElement? e) =>
        uint.TryParse(DocxReader.Val(e), out var span) && span is >= 1 and <= MaxGridSpan ? span : null;

    private void AddPadding(DocxRow row, uint columns)
    {
        if (_tables.Count > 1 || TakeSlots(columns)) row.Cells.Add(new DocxCell { GridSpan = columns, IsGridPadding = true });
    }

    private void EndCell()
    {
        if (!_tables.TryPeek(out var table) || table.Cell is not { } cell) return;
        table.Cell = null;
        if (table.CellDeleted)
        {
            table.CellDeleted = false;
            _dropped--;
            _textSinceBreak = table.TextSinceBreakBeforeCell;
            table.DeletedCells++;
            return;
        }
        // A nested table is text of the cell around it, not a grid of its own.
        if (_tables.Count == 1)
        {
            table.Cut |= cell.Paragraphs.Exists(paragraph => DocxRuns.HasText(paragraph.Runs)) && !_budget.Cells.TryTake();
            if (table.Cut) return;
            if (!TakeSlots(cell.GridSpan)) cell.GridSpan = 1;
        }
        table.LiveCells++;
        table.Row?.Cells.Add(cell);
    }

    private void EndRow()
    {
        if (!_tables.TryPeek(out var table) || table.Row is not { } row) return;
        table.Row = null;
        if (table.RowDeleted)
        {
            table.RowDeleted = false;
            _dropped--;
            _textSinceBreak = table.TextSinceBreakBeforeRow;
            return;
        }
        if ((table.DeletedCells > 0 || table.Cut) && table.LiveCells == 0) return;

        if (table.GridAfter > 0) AddPadding(row, table.GridAfter);
        if (table.DeletedCells > 0) table.RowsWithDeletedCells.Add(row);
        table.Table.Rows.Add(row);
    }

    /// <summary>Grid positions a document may have for each cell the limit allows it.</summary>
    private const long SlotsPerCell = 4;

    /// <summary>
    /// Grid positions that hold no cell of their own and may still be laid out. A span of a thousand columns costs the
    /// file a few bytes and the grid a thousand strings.
    /// </summary>
    private long _spareSlots;

    private bool TakeSlots(long count)
    {
        if (count <= _spareSlots)
        {
            _spareSlots -= count;
            return true;
        }
        LimitWarnings.Note("max_table_cells", "docx",
            $"Tables span more than {LimitWarnings.Number(_budget.Limits.MaxTableCells)} table cells (max_table_cells); "
            + "blank columns past them were left out.");
        return false;
    }

    /// <summary>
    /// Keep a table's rectangle, its rows times its widest row, within what is left. Only a table with one row far
    /// wider than the others loses anything: the end of that row.
    /// </summary>
    private void FitRectangle(DocxTable table)
    {
        if (table.Rows.Count == 0) return;
        long width = table.Rows.Max(row => row.Cells.Sum(cell => (long)cell.GridSpan));
        long blanks = width * table.Rows.Count - table.Rows.Sum(row => row.Cells.Sum(cell => (long)cell.GridSpan));
        if (blanks <= 0 || TakeSlots(blanks)) return;

        width = Math.Max(1, _spareSlots / table.Rows.Count);
        foreach (var row in table.Rows)
        {
            long taken = 0;
            int kept = 0;
            while (kept < row.Cells.Count && (taken += row.Cells[kept].GridSpan) <= width) kept++;
            if (kept == row.Cells.Count) continue;
            row.Cells.RemoveRange(kept, row.Cells.Count - kept);
            _budget.Cells.NoteCut("a table row far wider than the rest of its table");
        }
        _spareSlots = 0;
    }

    private void EndTable()
    {
        var state = _tables.Pop();
        var table = state.Table;

        // A row that lost a cell keeps the table's width, or its later cells would read under the
        // wrong columns.
        static uint Width(DocxRow row) => (uint)Math.Min(uint.MaxValue, row.Cells.Sum(cell => (long)cell.GridSpan));
        if (state.RowsWithDeletedCells.Count > 0)
        {
            uint width = table.Rows.Max(Width);
            foreach (var row in state.RowsWithDeletedCells)
                if (Width(row) is var own && own < width) AddPadding(row, width - own);
        }

        if (_tables.TryPeek(out var parent))
        {
            if (table.NoteRefs is not null) (parent.Table.NoteRefs ??= new()).AddRange(table.NoteRefs);
            parent.Cell?.Paragraphs.AddRange(table.Rows.SelectMany(row => row.Cells).SelectMany(cell => cell.Paragraphs));
            return;
        }

        if (state.Cut)
        {
            string name = $"table {Tables.Count + 1}";
            if (table.Rows.Count == 0) _budget.Cells.NoteLeftOut(name);
            else _budget.Cells.NoteCut($"{name} (after {table.Rows.Count} rows)");
        }
        FitRectangle(table);
        Tables.Add(table);
        Elements.Add(new DocElement { Kind = DocElementKind.Table, Table = table });
        _textSinceBreak = _pendingTableBreaks == 0;
        AddPageBreaks(ref _pendingTableBreaks);
        _lastTableBreak = null;
    }

    // ── sections ───────────────────────────────────────────────────────────────

    private void AddSection(XElement sectPr)
    {
        var section = new DocxSection { TitlePage = DocxReader.ToggleOn(Child(sectPr, "titlePg")) };
        foreach (var e in sectPr.Elements())
        {
            bool isHeader = e.Name.LocalName == "headerReference";
            if (!isHeader && e.Name.LocalName != "footerReference") continue;
            if (DocxReader.Attr(e, "id") is not { } id) continue;
            int slot = DocxReader.Attr(e, "type") switch { null or "default" => 1, "first" => 0, "even" => 2, _ => -1 };
            if (slot >= 0) (isHeader ? section.HeaderRefs : section.FooterRefs).Add((slot, id));
        }
        // The section break itself was deleted, so the section takes its headers from the next one.
        if (_paragraphMarkDeleted && _bodyParagraph is not null)
        {
            section.HeaderRefs.Clear();
            section.FooterRefs.Clear();
            section.TitlePage = false;
        }

        static long? Twips(XElement? e, string name) => e is null ? null : DocxReader.ParseLong(DocxReader.Attr(e, name));
        var margins = Child(sectPr, "pgMar");
        if (Twips(Child(sectPr, "pgSz"), "h") is { } height && Twips(margins, "top") is { } top && Twips(margins, "bottom") is { } bottom
            && height is >= 0 and <= int.MaxValue && Math.Abs((decimal)top) <= int.MaxValue && Math.Abs((decimal)bottom) <= int.MaxValue
            && height - top - bottom > 0)
            section.TextHeightTwips = height - top - bottom;

        Sections.Add(section);
        if (_tables.Count > 0) _ambiguousSections = true;
        else if (_bodyParagraph is not null)
        {
            _ambiguousSections |= _pendingSection is not null;
            _pendingSection = section;
        }
        else section.End = Elements.Count;
    }

    /// <summary>
    /// Add the page breaks a run of inline drawings implies: once their heights exceed the section's
    /// text column, the next one starts a page. Ports <c>insert_missing_inline_drawing_page_breaks</c>.
    /// </summary>
    public void InsertInlineDrawingPageBreaks()
    {
        const long EmuPerTwip = 914_400 / 1440;
        if (_ambiguousSections || Sections.Count == 0 || Sections.Any(section => section.End is null)) return;
        for (int i = 1; i < Sections.Count; i++)
            if (Sections[i].End < Sections[i - 1].End) return;

        var rebuilt = new List<DocElement>(Elements.Count);
        int start = 0;
        foreach (var section in Sections)
        {
            long used = 0;
            for (; start < section.End; start++)
            {
                var element = Elements[start];
                if (element.Kind == DocElementKind.PageBreak) used = 0;
                else if (section.TextHeightTwips * EmuPerTwip is { } capacity
                         && element.Drawing is { IsInline: true, Extent: { Cy: > 0 } extent })
                {
                    bool breaks = used > 0 && extent.Cy > capacity - used;
                    if (breaks) rebuilt.Add(new DocElement { Kind = DocElementKind.PageBreak });
                    used = breaks || extent.Cy > capacity ? extent.Cy : used + extent.Cy;
                }
                rebuilt.Add(element);
            }
        }
        rebuilt.AddRange(Elements.Skip(start));
        Elements = rebuilt;
    }
}
