using System.Buffers.Binary;
using System.Runtime.InteropServices;
using XRay.Content.Core;
using XRay.Content.Internal.Cfb;
using XRay.Content.Types;

namespace XRay.Content.Internal.Doc;

/// <summary>One Word paragraph: its text, and what the document says it is.</summary>
internal sealed class DocParagraph
{
    public required string Content { get; init; }

    /// <summary>Superscripts and subscripts.</summary>
    public required List<TextAnnotation> Annotations { get; init; }

    /// <summary>The automatic list this paragraph belongs to, if any.</summary>
    public DocListMembership? List { get; init; }

    /// <summary>The heading level the paragraph's own style declares, if any.</summary>
    public byte? HeadingLevel { get; init; }

    public DocTableMark? Table { get; init; }
}

/// <summary>Where a table paragraph is: Word ends the last paragraph of a cell with a cell mark, and a row with
/// a paragraph that holds only a mark. One that is neither is one of several in its cell.</summary>
internal readonly record struct DocTableMark(bool CellEnd, bool RowEnd, byte Depth);

internal enum DocStoryKind { Header, Footer, HeaderFooter, Footnote, Endnote, Comment, TextBox }

/// <summary>One header, footer, note, comment, or the text of the text boxes, by its non-empty lines.</summary>
internal sealed record DocSubdocument(DocStoryKind Kind, List<(string Text, List<TextAnnotation> Annotations)> Lines);

/// <summary>A picture in the body.</summary>
/// <param name="Paragraph">Index of its paragraph, or of the next one when <paramref name="Standalone"/>.</param>
/// <param name="Offset">Where it is in the paragraph's text.</param>
/// <param name="Standalone">Its paragraph has no text.</param>
internal sealed record DocPicture(int Paragraph, int Offset, bool Standalone, ExtractedImage Image);

internal sealed class DocContent
{
    /// <summary>The whole text of a document whose paragraphs could not be told apart.</summary>
    public string? PlainText { get; init; }

    public List<DocParagraph> Paragraphs { get; init; } = new();
    public List<DocSubdocument> Subdocuments { get; init; } = new();
    public List<DocPicture> Pictures { get; init; } = new();
}

/// <summary>
/// Reads the text of a Word 97-2003 document through its piece table. Ports
/// <c>extraction/doc/piece_table.rs</c> and the paragraph walk of <c>extraction/doc/mod.rs</c>.
/// </summary>
internal sealed class DocReader
{
    // Indices into the FIB's FibRgLw97 and FibRgFcLcb97 arrays ([MS-DOC] 2.5.4, 2.5.5).
    private const int TextLength = 3, FootnoteLength = 4, HeaderLength = 5, CommentLength = 7, EndnoteLength = 8,
        TextBoxLength = 9, HeaderTextBoxLength = 10;
    private const int PieceTable = 33, FootnoteTexts = 3, CommentTexts = 5, HeaderTexts = 11, EndnoteTexts = 47;

    private const char ParagraphMark = '\r', CellMark = '\x07', InlinePicture = '\x01', FloatingPicture = '\x08';

    /// <summary>
    /// One of the texts a document lays out one after the other in the same character positions: its body,
    /// then its footnotes, headers, comments, endnotes, text boxes and header text boxes.
    /// </summary>
    private sealed class Story(long start, long length)
    {
        public readonly long Start = start, Length = length;
        public long End => Start + Length;
        public readonly List<char> Text = new();

        /// <summary>Stream offset one past each character, which paragraph and character properties are keyed on.</summary>
        public readonly List<uint> Ends = new();

        /// <summary>Position of each character in the document. A deleted character leaves a gap.</summary>
        public readonly List<uint> Positions = new();
        public readonly List<DocScript> Scripts = new();
    }

    private readonly byte[] _word, _table;
    private readonly int _pairs;
    private readonly SecurityBudget _budget;
    private readonly List<string> _warnings;
    private readonly DocPapx.ListTables _lists;
    private readonly DocCharacters _characters;
    private readonly DocPictures? _pictures;
    private readonly SecurityBudget _pictureBudget;

    private DocReader(
        CompoundFile file, byte[] word, byte[] table, int pairs, bool readPictures, SecurityLimits limits,
        SecurityBudget budget, List<string> warnings)
    {
        (_word, _table, _pairs, _budget, _warnings) = (word, table, pairs, budget, warnings);
        _lists = DocPapx.ListTables.Build(word, table, pairs);
        // Budgets of their own: formatting or pictures past a limit must not cost the text.
        _characters = DocCharacters.Read(word, table, pairs, _lists.Index, new SecurityBudget(limits), warnings);
        _pictureBudget = new SecurityBudget(limits);
        if (readPictures) _pictures = new DocPictures(file, word, table, pairs, _characters, limits, _pictureBudget, warnings);
    }

    public static DocContent Read(
        CompoundFile file, byte[] word, byte[] table, bool readPictures, SecurityLimits limits, SecurityBudget budget, List<string> warnings)
    {
        const int fibBase = 32;
        int wordsAt = fibBase + 2, longsAt = wordsAt + Word(fibBase, "csw") * 2 + 2;
        int pairs = longsAt + Word(longsAt - 2, "cslw") * 4 + 2;
        if (word.Length < longsAt + TextLength * 4 + 4) throw new InvalidDataException("FIB too short for ccpText");
        if (word.Length < pairs + PieceTable * 8 + 8) throw new InvalidDataException("FIB too short for fcClx/lcbClx");

        int Word(int at, string name) => at + 2 <= word.Length
            ? BinaryPrimitives.ReadUInt16LittleEndian(word.AsSpan(at))
            : throw new InvalidDataException($"FIB too short for {name}");
        long Length(int index) => OleUtil.U32(word, longsAt + index * 4);

        long pieceTable = OleUtil.U32(word, pairs + PieceTable * 8), pieceTableLength = OleUtil.U32(word, pairs + PieceTable * 8 + 4);
        if (pieceTable == 0 || pieceTableLength == 0)
            return Unstructured(DocPlainText.Contiguous(word, Length(TextLength)), "contiguous-text fallback");
        if (pieceTable + pieceTableLength > table.Length) throw new InvalidDataException("CLX extends beyond table stream");

        var groups = new List<DocCharacters.PieceProperties>();
        if (FindPieces(table.AsSpan((int)pieceTable, (int)pieceTableLength), groups) is not { } offset)
            return Unstructured(DocPlainText.Readable(word), "unavailable-piece-table fallback");

        long position = 0;
        Story Next(int index)
        {
            var story = new Story(position, Length(index));
            position = story.End;
            return story;
        }
        // Their order in the FIB is their order in the document ([MS-DOC] 2.4.2).
        var stories = new[]
        {
            Next(TextLength), Next(FootnoteLength), Next(HeaderLength), Next(CommentLength), Next(EndnoteLength),
            Next(TextBoxLength), Next(HeaderTextBoxLength),
        };
        var reader = new DocReader(file, word, table, pairs, readPictures, limits, budget, warnings);
        reader.ReadPieces(table.AsSpan((int)pieceTable + offset, (int)pieceTableLength - offset), groups, stories);
        return reader.Content(stories);

        DocContent Unstructured(string text, string reason)
        {
            if (readPictures) warnings.Add($"Embedded pictures in DOC {reason} are not extracted");
            return new DocContent { PlainText = text };
        }
    }

    /// <summary>Read the property groups before the piece table, and return where the table starts.</summary>
    private static int? FindPieces(ReadOnlySpan<byte> complex, List<DocCharacters.PieceProperties> groups)
    {
        const int maxGroup = 0x3FA2;
        int at = 0;
        while (at < complex.Length)
        {
            Cancel.ThrowIfRequested();
            if (complex[at] == 2)
                return at + 5 <= complex.Length ? at + 5 : throw new InvalidDataException("Pcdt truncated at lcb");
            if (complex[at] != 1) break;
            int length = at + 3 <= complex.Length ? BinaryPrimitives.ReadUInt16LittleEndian(complex[(at + 1)..]) : int.MaxValue;
            if (length > maxGroup || at + 3 + length > complex.Length) throw new InvalidDataException("DOC property group is truncated");
            groups.Add(DocCharacters.ReadPieceGroup(complex.Slice(at + 3, length)));
            at += 3 + length;
        }
        return groups.Count == 0 ? null : throw new InvalidDataException("DOC complex properties have no valid piece table");
    }

    /// <summary>Put the characters of every piece into the stories their positions fall in.</summary>
    private void ReadPieces(ReadOnlySpan<byte> pieces, List<DocCharacters.PieceProperties> groups, Story[] stories)
    {
        if (pieces.Length < 16) throw new InvalidDataException("PlcPcd too small");
        int count = (pieces.Length - 4) / 12;
        // One mark follows the last story.
        long total = stories[^1].End is > 0 and var end ? end + 1 : 0;
        bool rowHasText = false, badProperties = false;
        for (int i = 0; i < count; i++)
        {
            Cancel.ThrowIfRequested();
            long start = BinaryPrimitives.ReadUInt32LittleEndian(pieces[(i * 4)..]);
            long length = Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(pieces[(i * 4 + 4)..]), total) - start;
            if (start >= total) break;
            if (length <= 0) continue;

            var descriptor = pieces.Slice((count + 1) * 4 + i * 8, 8);
            uint location = BinaryPrimitives.ReadUInt32LittleEndian(descriptor[2..]);
            // A compressed piece has one CP1252 byte per character, at half the offset it states.
            bool compressed = (location & 0x4000_0000) != 0;
            long offset = compressed ? (location & 0x3FFF_FFFF) / 2 : location & 0x3FFF_FFFF;
            int width = compressed ? 1 : 2;
            long available = Math.Max(0, _word.Length - offset) / width;
            if (length > available)
            {
                Warn($"Piece {i} in the .doc piece table declares a byte range ending at byte {offset + length * width}, past the end of "
                    + $"the WordDocument stream ({_word.Length} bytes); the piece's text beyond the stream end was dropped");
                length = available;
            }

            var properties = DocCharacters.OfPiece(BinaryPrimitives.ReadUInt16LittleEndian(descriptor[6..]), groups);
            badProperties |= properties.Malformed;
            int story = 0;
            for (long k = 0; k < length; k++)
            {
                if ((k & (TextBlock - 1)) == 0 && !Charge(Math.Min(TextBlock, length - k))) return;
                int at = (int)(offset + k * width);
                char c = compressed ? OleUtil.Cp1252ToChar(_word[at]) : (char)(_word[at] | (_word[at + 1] << 8));
                uint after = (uint)(at + width);
                var (script, deleted) = _characters.At(after);
                if (!Keep(c, after, properties.Deleted ?? deleted, ref rowHasText)) continue;

                long position = start + k;
                while (story < stories.Length && position >= stories[story].End) story++;
                if (story == stories.Length) break;
                var target = stories[story];
                target.Text.Add(c);
                target.Ends.Add(after);
                target.Positions.Add((uint)position);
                target.Scripts.Add(properties.Script ?? script);
            }
        }
        if (badProperties)
            Warn("Missing or malformed DOC piece character properties were ignored; text and CHPX formatting were preserved");
    }

    /// <summary>Characters charged at a time.</summary>
    private const int TextBlock = 4096;

    private bool Charge(long characters)
    {
        Cancel.ThrowIfRequested();
        return _budget.Keep(() => _budget.AccountText(characters));
    }

    /// <summary>
    /// Whether a character stays in the text. A tracked deletion drops it, but not a field marker, and not the
    /// mark that ends a table row with text left in it, which keeps the next row apart.
    /// </summary>
    private bool Keep(char c, uint end, bool deleted, ref bool rowHasText)
    {
        var table = _lists.Index.TableAt(end);
        if (c == CellMark && table is { RowEnd: true })
        {
            bool keep = !deleted || rowHasText;
            rowHasText = false;
            return keep;
        }
        if (!deleted && table is not null) rowHasText = true;
        return !deleted || DocTextRules.IsFieldMarker(c);
    }

    private void Warn(string message) => _warnings.Add(message);

    private DocContent Content(Story[] stories)
    {
        var content = new DocContent();
        var positions = ReadParagraphs(stories[0], content.Paragraphs);
        if (_pictures is not null) _pictureBudget.Keep(() => _pictures.Read(positions, content.Pictures));

        var subdocuments = content.Subdocuments;
        AddStories(stories[1], FootnoteTexts, DocStoryKind.Footnote, "Footnote table (PlcffndTxt)", "footnote text is reported as one footnote");
        AddStories(stories[2], HeaderTexts, DocStoryKind.Header, "Header table (PlcfHdd)", "header and footer text is reported as combined header/footer text");
        AddStories(stories[3], CommentTexts, DocStoryKind.Comment, "Comment table (PlcfandTxt)", "comment text is reported as one comment");
        AddStories(stories[4], EndnoteTexts, DocStoryKind.Endnote, "Endnote table (PlcfendTxt)", "endnote text is reported as one endnote");
        Add(DocStoryKind.TextBox, stories[5], 0, stories[5].Text.Count);
        Add(DocStoryKind.Header, stories[6], 0, stories[6].Text.Count);
        if (_pictures is not null && stories.Skip(1).Any(s => s.Text.Contains(InlinePicture) || s.Text.Contains(FloatingPicture)))
            Warn("Embedded pictures in DOC subdocuments are not extracted");
        return content;

        bool Add(DocStoryKind kind, Story story, int from, int to)
        {
            var lines = Lines(CollectionsMarshal.AsSpan(story.Text)[from..to], CollectionsMarshal.AsSpan(story.Scripts)[from..to]);
            if (lines.Count > 0) subdocuments.Add(new DocSubdocument(kind, lines));
            return lines.Count > 0;
        }

        void AddStories(Story story, int pair, DocStoryKind kind, string table, string merged)
        {
            bool ordered = true;
            for (int i = 1; i < story.Positions.Count && ordered; i++) ordered = story.Positions[i - 1] < story.Positions[i];
            var bounds = StoryBounds(story, pair);
            if (kind == DocStoryKind.Header && bounds is not null && !HasWholeSections(bounds)) bounds = null;
            if (bounds is null || !ordered)
            {
                if (Add(kind == DocStoryKind.Header ? DocStoryKind.HeaderFooter : kind, story, 0, story.Text.Count))
                    Warn(bounds is null
                        ? $"{table} is missing or malformed; all {merged}"
                        : "DOC character positions are malformed; subdocument text is reported as one story");
                return;
            }

            int at = 0;
            for (int i = 0; i + 1 < bounds.Count; i++)
            {
                int from = at;
                while (at < story.Positions.Count && story.Positions[at] < story.Start + bounds[i + 1]) at++;
                if (kind != DocStoryKind.Header) Add(kind, story, from, at);
                else if (i >= SeparatorStories)
                    Add((i - SeparatorStories) % StoriesPerSection is 0 or 1 or 4 ? DocStoryKind.Header : DocStoryKind.Footer, story, from, at);
            }
        }
    }

    /// <summary>Six separators of footnotes and endnotes, then per section the even, odd header, even, odd
    /// footer, first page header and first page footer.</summary>
    private const int SeparatorStories = 6, StoriesPerSection = 6;

    private static bool HasWholeSections(List<uint> bounds)
    {
        int stories = bounds.Count - 1 - SeparatorStories;
        return stories > 0 && stories % StoriesPerSection == 0;
    }

    /// <summary>
    /// Where the notes, comments or headers of a story start, and the last one ends, relative to it. Null when
    /// the table does not cover the story: splitting by it would lose text.
    /// </summary>
    private List<uint>? StoryBounds(Story story, int pair)
    {
        if (DocPapx.Pair(_word, _table, _pairs, pair) is not var (start, length) || length < 12 || length % 4 != 0) return null;
        var bounds = new List<uint>();
        // The last entry is to be ignored.
        for (int at = start; at < start + length - 4; at += 4)
        {
            uint bound = OleUtil.U32(_table, at);
            if (bounds.Count > 0 && bound < bounds[^1]) return null;
            bounds.Add(bound);
        }
        return bounds[0] == 0 && bounds[^1] == story.Length - 1 ? bounds : null;
    }

    private static List<(string, List<TextAnnotation>)> Lines(ReadOnlySpan<char> raw, ReadOnlySpan<DocScript> scripts)
    {
        var lines = new List<(string, List<TextAnnotation>)>();
        bool[] markup = DocTextRules.FieldMarkup(raw);
        var line = new List<char>();
        var lineScripts = new List<DocScript>();
        for (int i = 0; i <= raw.Length; i++)
        {
            Cancel.Every(i, 0xFFFF);
            if (i < raw.Length && (markup[i] || raw[i] is not (ParagraphMark or '\n' or '\x0B' or '\x0C')))
            {
                if (markup[i]) continue;
                line.Add(raw[i]);
                lineScripts.Add(scripts[i]);
                continue;
            }
            if (line.Count == 0) continue;
            var text = DocTextRules.Normalize(CollectionsMarshal.AsSpan(line), CollectionsMarshal.AsSpan(lineScripts));
            if (text.Text.Length > 0) lines.Add(text);
            line.Clear();
            lineScripts.Clear();
        }
        return lines;
    }

    /// <summary>
    /// Split the body into Word's own paragraphs. A cell mark ends one too when it is in a table. Returns the
    /// characters that stand for pictures.
    /// </summary>
    private List<DocPictures.Position> ReadParagraphs(Story body, List<DocParagraph> paragraphs)
    {
        var pictures = new List<DocPictures.Position>();
        var pending = new List<(bool Floating, uint Key)>();
        var marks = new List<int>();
        var raw = new List<char>();
        var scripts = new List<DocScript>();
        bool[] markup = DocTextRules.FieldMarkup(CollectionsMarshal.AsSpan(body.Text));

        for (int i = 0; i < body.Text.Count; i++)
        {
            Cancel.Every(i, 0xFFFF);
            char c = body.Text[i];
            uint end = body.Ends[i];
            if (c is ParagraphMark or CellMark)
            {
                var table = _lists.Index.TableAt(end);
                if (c == ParagraphMark || table is not null)
                {
                    Finish(end, table is not { } t ? null : t.Depth > 1
                        ? new DocTableMark(t.InnerCellEnd && !t.RowEnd, t.RowEnd, t.Depth)
                        : new DocTableMark(c == CellMark && !t.RowEnd, c == CellMark && t.RowEnd, t.Depth));
                    continue;
                }
            }
            if (markup[i]) continue;
            if (_pictures is not null && c is InlinePicture or FloatingPicture)
            {
                pending.Add((c == FloatingPicture, c == FloatingPicture ? body.Positions[i] : end));
                marks.Add(raw.Count);
            }
            raw.Add(c);
            scripts.Add(body.Scripts[i]);
        }
        if (raw.Count > 0) Finish(body.Ends[^1], null);
        return pictures;

        void Finish(uint end, DocTableMark? table)
        {
            // An empty paragraph still counts in its list.
            var list = _lists.CountParagraphEnd(end);
            var (text, annotations) = DocTextRules.Normalize(CollectionsMarshal.AsSpan(raw), CollectionsMarshal.AsSpan(scripts), marks);
            bool kept = text.Length > 0 || table is not null;
            bool supported = table is null && _lists.Index.BindingForParagraphEnd(end) is null;
            for (int i = 0; i < pending.Count; i++)
                pictures.Add(new(pending[i].Floating, pending[i].Key, paragraphs.Count, marks[i], !kept, supported));
            if (kept)
                paragraphs.Add(new DocParagraph
                {
                    Content = text,
                    Annotations = annotations,
                    List = list,
                    HeadingLevel = _lists.HeadingLevelForParagraphEnd(end),
                    Table = table,
                });
            raw.Clear();
            scripts.Clear();
            marks.Clear();
            pending.Clear();
        }
    }
}
