using System.Text;
using XRay.Content.Rendering;
using XRay.Content.Types;

namespace XRay.Content.Core;

internal static partial class LaidOutPages
{
    /// <summary>Makes the document its pages see: every element on one page, those that cross a page in pieces.</summary>
    private sealed class Cutter
    {
        private readonly InternalDocument _doc;
        private readonly InternalDocument _view;
        private readonly List<Unit> _units;
        private readonly List<Word> _words;
        private readonly int[] _pageOfWord;
        private readonly List<Word> _pageWords;
        private readonly List<int> _wordPages;

        /// <summary>The first word of each unit, and one past the last.</summary>
        private readonly int[] _firstWord;

        /// <summary>The page each unit starts on, from 1.</summary>
        private readonly uint[] _starts;

        /// <summary>The page of what was written last.</summary>
        private uint _current = 1;

        public Cutter(InternalDocument doc, List<Unit> units, List<Word> words, int[] pageOfWord, List<Word> pageWords, List<int> wordPages)
        {
            (_doc, _units, _words, _pageOfWord, _pageWords, _wordPages) = (doc, units, words, pageOfWord, pageWords, wordPages);
            _view = new InternalDocument(doc.SourceFormat) { MimeType = doc.MimeType, Metadata = doc.Metadata, PageCount = doc.PageCount };
            _view.Tables.AddRange(doc.Tables);
            _view.Images.AddRange(doc.Images);

            _firstWord = new int[units.Count + 1];
            for (int u = 0, w = 0; u <= units.Count; u++)
            {
                while (w < words.Count && words[w].Unit < u) w++;
                _firstWord[u] = w;
            }
            _starts = StartPages();
        }

        public InternalDocument Run()
        {
            var pagesOfNote = new Dictionary<string, uint>(StringComparer.Ordinal);
            var definitions = new List<InternalElement>();
            var last = new List<InternalElement>();
            int unit = 0;

            for (int i = 0; i < _doc.Elements.Count; i++)
            {
                Cancel.Every(i, 0xFF);
                var elem = _doc.Elements[i];
                if (IsPlaced(elem))
                {
                    int end = unit;
                    while (end < _units.Count && _units[end].Element == i) end++;
                    bool isTable = _units[unit].Row >= 0;
                    last = isTable ? CutTable(elem, TableOf(_doc, elem)!, unit, end) : CutText(elem, unit);
                    unit = end;
                    elem.Page = last[0].Page;
                    _current = last[^1].Page!.Value;
                    if (isTable) TableOf(_doc, elem)!.PageNumber = elem.Page!.Value;
                    if (elem.Kind.Tag == ElementKindTag.Image && elem.Kind.ImageIndex < _doc.Images.Count)
                        _doc.Images[(int)elem.Kind.ImageIndex].PageNumber = elem.Page;
                    _view.Elements.AddRange(last);
                    continue;
                }
                if (elem.Kind.Tag is ElementKindTag.FootnoteDefinition or ElementKindTag.CommentDefinition)
                {
                    definitions.Add(elem);
                    continue;
                }
                if (elem.Layer != ContentLayer.Body) continue;
                if (!elem.Kind.IsContainerStart && !elem.Kind.IsContainerEnd)
                {
                    elem.Page = CitingPage(elem, last) ?? _current;
                    if (elem.Anchor is { } anchor) pagesOfNote.TryAdd(anchor, elem.Page.Value);
                }
                _view.Elements.Add(elem);
            }

            // A note goes with the sentence that cites it, also an endnote: a page then holds all it refers to.
            foreach (var definition in definitions)
            {
                definition.Page = definition.Anchor is { } anchor && pagesOfNote.TryGetValue(anchor, out uint page) ? page : _current;
                _view.Elements.Add(definition);
            }
            return _view;
        }

        /// <summary>
        /// The page each unit starts on. One with no word on any page (a picture, an empty row) takes the page of what
        /// follows it: a figure too tall for the rest of a page moves to the next one together with its caption.
        /// </summary>
        private uint[] StartPages()
        {
            var starts = new uint[_units.Count];
            uint next = 0;
            for (int u = _units.Count - 1; u >= 0; u--)
            {
                for (int w = _firstWord[u]; w < _firstWord[u + 1]; w++)
                    if (_pageOfWord[w] >= 0) { next = (uint)_pageOfWord[w] + 1; break; }
                starts[u] = next;
            }
            uint previous = 1;
            for (int u = 0; u < starts.Length; u++)
                previous = starts[u] = Math.Max(previous, starts[u]);
            return starts;
        }

        // ── text ───────────────────────────────────────────────────────────────

        private List<InternalElement> CutText(InternalElement elem, int unit)
        {
            uint page = Math.Max(_current, _starts[unit]);
            var pieces = new List<InternalElement>();
            // A heading, a formula or a picture is one thing to a reader, wherever its lines fell.
            if (elem.Kind.Tag is ElementKindTag.Paragraph or ElementKindTag.ListItem or ElementKindTag.Code or ElementKindTag.RawBlock
                or ElementKindTag.DefinitionDescription)
            {
                var words = Enumerable.Range(_firstWord[unit], _firstWord[unit + 1] - _firstWord[unit])
                    .Select(w => (_words[w].Start, Page: (uint)(_pageOfWord[w] + 1)));
                foreach (var (from, to, at) in Parts(elem.Text, words, page))
                    pieces.Add(Piece(elem, from, to, at, first: pieces.Count == 0));
                if (pieces.Count > 1) return pieces;
                pieces.Clear();
            }
            var whole = Copy(elem);
            whole.Page = page;
            pieces.Add(whole);
            return pieces;
        }

        /// <summary>A text in the parts its pages hold, given where its words start and the page of each (0 when not known).</summary>
        private static List<(int From, int To, uint Page)> Parts(string text, IEnumerable<(int Start, uint Page)> words, uint page)
        {
            var parts = new List<(int, int, uint)>();
            int from = 0;
            foreach (var (start, at) in words)
            {
                if (at <= page) continue;
                int cut = start;
                // What stands before the word without a blank, a quote or a list number, belongs to it.
                while (cut > from && !char.IsWhiteSpace(text[cut - 1]) && !char.IsLetterOrDigit(text[cut - 1])) cut--;
                cut = BeforeLink(text, from, cut);
                if (cut > from) parts.Add((from, cut, page));
                (from, page) = (cut, at);
            }
            parts.Add((from, text.Length, page));
            return parts;
        }

        /// <summary>The start of the Markdown link that <paramref name="cut"/> is inside of, for the text of a cell.</summary>
        private static int BeforeLink(string text, int from, int cut)
        {
            int open = text.LastIndexOf('[', Math.Max(cut - 1, 0), Math.Max(cut - from, 0));
            if (open < 0) return cut;
            int middle = text.IndexOf("](", open, StringComparison.Ordinal);
            if (middle < 0 || text.AsSpan(open, middle - open).Contains('\n')) return cut;
            int close = text.IndexOf(')', middle);
            return close >= cut ? open : cut;
        }

        /// <summary>Part of an element's text. What follows the first part of a list item is a paragraph, not another item.</summary>
        private static InternalElement Piece(InternalElement elem, int from, int to, uint page, bool first)
        {
            while (to > from && char.IsWhiteSpace(elem.Text[to - 1])) to--;
            var piece = Copy(elem);
            piece.Text = elem.Text[from..to];
            piece.Page = page;
            var (fromByte, toByte) = Bytes(elem.Text, from, to);
            piece.Annotations = elem.Annotations.Select(a => Within(a, fromByte, toByte)).OfType<TextAnnotation>().ToList();
            // The whole element's plain text; the renderers derive the piece's own.
            piece.Attributes?.Remove(InternalElement.PlainTextAttribute);
            if (first) return piece;
            if (elem.Kind.Tag == ElementKindTag.ListItem) piece.Kind = ElementKind.Paragraph;
            piece.Anchor = null;
            if (elem.Kind.Tag is not (ElementKindTag.Code or ElementKindTag.RawBlock)) piece.Attributes = null;
            return piece;
        }

        private static (uint From, uint To) Bytes(string text, int from, int to)
        {
            uint start = (uint)Encoding.UTF8.GetByteCount(text.AsSpan(0, from));
            return (start, start + (uint)Encoding.UTF8.GetByteCount(text.AsSpan(from, to - from)));
        }

        private static TextAnnotation? Within(TextAnnotation a, uint from, uint to) => a.Start >= to || a.End <= from ? null : new()
        {
            Start = Math.Max(a.Start, from) - from, End = Math.Min(a.End, to) - from, Kind = a.Kind,
        };

        // ── tables ─────────────────────────────────────────────────────────────

        /// <summary>A row on one page: the part of each cell that is there.</summary>
        private readonly record struct RowPart(int Row, uint Page, (int From, int To)[] Cells);

        /// <summary>
        /// The rows of a table on each page, a row that crosses one cut in its cells. The header row is written on every
        /// page, as Word repeats it.
        /// </summary>
        private List<InternalElement> CutTable(InternalElement elem, Table table, int unit, int end)
        {
            var parts = new List<RowPart>();
            uint page = Math.Max(_current, _starts[unit]);
            for (int u = unit; u < end; u++)
            {
                Cancel.ThrowIfRequested();
                page = Math.Max(page, _starts[u]);
                uint until = Math.Max(page, u + 1 < _starts.Length ? _starts[u + 1] : _doc.PageCount);
                parts.AddRange(CutRow(table, u - unit, page, until));
                page = parts[^1].Page;
            }

            // A page of nothing but the header is where the table was announced, not where it is.
            if (table.HasHeader && parts.Count > 1 && parts[1].Row == 1 && parts[1].Page > parts[0].Page)
                parts[0] = parts[0] with { Page = parts[1].Page };

            var pieces = new List<InternalElement>();
            foreach (var onPage in parts.GroupBy(p => p.Page).OrderBy(g => g.Key))
            {
                var piece = Copy(elem);
                piece.Page = onPage.Key;
                var rows = onPage.ToList();
                if (rows.Count < parts.Count)
                {
                    if (table.HasHeader && rows[0].Row > 0) rows.Insert(0, Whole(table, 0, onPage.Key));
                    piece.Kind = ElementKind.Table(_view.PushTable(Rows(table, rows, onPage.Key)));
                    if (PlainRows(elem, table, rows) is { } plain) piece.SetAttribute(InternalElement.PlainTextAttribute, plain);
                    else piece.Attributes?.Remove(InternalElement.PlainTextAttribute);
                }
                pieces.Add(piece);
            }
            return pieces;
        }

        private static RowPart Whole(Table table, int row, uint page) =>
            new(row, page, table.Cells[row].Select(cell => (0, cell.Length)).ToArray());

        /// <summary>
        /// One row between the page it starts on and the page the next one does. Its cells run side by side, so each is
        /// looked for on those pages by itself: the body's one order has all of a cell before the next.
        /// </summary>
        private List<RowPart> CutRow(Table table, int row, uint page, uint until)
        {
            var cells = table.Cells[row];
            if (until == page) return [Whole(table, row, page)];

            int from = _wordPages.BinarySearch((int)page - 1);
            while (from > 0 && _wordPages[from - 1] == page - 1) from--;
            if (from < 0) from = ~from;
            int to = _wordPages.BinarySearch((int)until);
            while (to > 0 && _wordPages[to - 1] >= until) to--;
            if (to < 0) to = ~to;

            var byPage = new SortedDictionary<uint, (int From, int To)[]>();
            for (int c = 0; c < cells.Count; c++)
            {
                var words = new List<Word>();
                AddWords(cells[c], 0, words);
                int[] match = Align(words, _pageWords, from, to);
                var pages = match.Select(m => m < 0 ? -1 : _wordPages[m]).ToArray();
                DropStrayMatches(words, match, pages);

                uint start = (uint)(pages.FirstOrDefault(p => p >= 0, (int)page - 1) + 1);
                foreach (var (partFrom, partTo, at) in Parts(cells[c], words.Select((w, i) => (w.Start, (uint)(pages[i] + 1))), start))
                {
                    if (!byPage.TryGetValue(at, out var parts)) byPage[at] = parts = new (int, int)[cells.Count];
                    parts[c] = (partFrom, partTo);
                }
            }

            // A page that would hold no more than an empty cell of the row does not hold the row.
            var result = byPage.Where(p => p.Value.Any(cell => cell.To > cell.From)).Select(p => new RowPart(row, p.Key, p.Value)).ToList();
            return result.Count > 0 ? result : [Whole(table, row, page)];
        }

        private static Table Rows(Table table, List<RowPart> rows, uint page)
        {
            var result = new Table
            {
                Cells = rows.Select(r => table.Cells[r.Row].Select((cell, c) => cell[r.Cells[c].From..r.Cells[c].To].TrimEnd()).ToList()).ToList(),
                PageNumber = page,
                Columns = table.Columns,
                TableId = table.TableId,
                HasHeader = table.HasHeader,
            };
            for (int i = 0; i < rows.Count; i++)
            {
                var part = rows[i];
                foreach (var a in table.CellAnnotations ?? [])
                {
                    if (a.Row != part.Row || a.Col >= part.Cells.Length) continue;
                    var (from, to) = Bytes(table.Cells[part.Row][(int)a.Col], part.Cells[a.Col].From, part.Cells[a.Col].To);
                    if (Within(a.Annotation, from, to) is { } within)
                        (result.CellAnnotations ??= new()).Add(new TableCellAnnotation { Row = (uint)i, Col = a.Col, Annotation = within });
                }
                foreach (var style in table.CellStyles ?? [])
                    if (style.Row == part.Row)
                        (result.CellStyles ??= new()).Add(new TableCellStyle { Row = (uint)i, Col = style.Col, HeadingLevel = style.HeadingLevel });
            }
            return result;
        }

        /// <summary>The lines the element's own plain text has for these rows, or null when it has none or a row is cut.</summary>
        private static string? PlainRows(InternalElement elem, Table table, List<RowPart> rows)
        {
            if (elem.Attributes?.GetValueOrDefault(InternalElement.PlainTextAttribute) is not { } plain) return null;
            string[] lines = plain.TrimEnd('\n').Split('\n');
            if (lines.Length != table.Cells.Count) return null;
            foreach (var row in rows)
                for (int c = 0; c < row.Cells.Length; c++)
                    if (row.Cells[c] != (0, table.Cells[row.Row][c].Length)) return null;
            return string.Join('\n', rows.Select(r => lines[r.Row])) + "\n";
        }

        // ── notes ──────────────────────────────────────────────────────────────

        /// <summary>The page of the piece whose text holds the marker of this reference, for text that was cut.</summary>
        private uint? CitingPage(InternalElement reference, List<InternalElement> pieces)
        {
            if (pieces.Count < 2 || reference.Anchor is not { } anchor) return null;
            foreach (var piece in pieces)
                if (piece.Kind.Tag == ElementKindTag.Table
                    ? _view.Tables[(int)piece.Kind.TableIndex].Cells.Any(row => row.Any(Cites))
                    : Cites(piece.Text))
                    return piece.Page;
            return null;

            bool Cites(string text) => text.Contains($"[^{anchor}]", StringComparison.Ordinal)
                || text.Contains($"[^{reference.Text}]", StringComparison.Ordinal);
        }

        private static InternalElement Copy(InternalElement elem) => new()
        {
            Id = elem.Id,
            Kind = elem.Kind,
            Text = elem.Text,
            Depth = elem.Depth,
            Page = elem.Page,
            Bbox = elem.Bbox,
            Layer = elem.Layer,
            Annotations = elem.Annotations,
            Attributes = elem.Attributes is null ? null : new Dictionary<string, string>(elem.Attributes, StringComparer.Ordinal),
            Anchor = elem.Anchor,
            OcrGeometry = elem.OcrGeometry,
            OcrConfidence = elem.OcrConfidence,
            OcrRotation = elem.OcrRotation,
        };
    }
}
