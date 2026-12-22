// Ported from crates/xberg/src/extractors/rtf/parser/{text_extract,control_word,group_close}.rs
// The text of the document: paragraphs, tables, pictures, links, notes, text boxes and comments.

using System.Text;
using XRay.Content.Core;
using XRay.Content.Types;

namespace XRay.Content.Internal.Rtf;

/// <summary>
/// Reads the body of a document into one text, whose paragraphs are separated by a blank line and whose table rows
/// are placeholders, and what stands beside it.
/// </summary>
/// <remarks>
/// Where upstream loses text, this pass keeps it: a quotation mark or dash written as a control word goes into the
/// table cell, note or text box it stands in; a field instruction or a bookmark's name inside a note is not part of
/// the note; hidden and deleted text is left out of notes too.
/// </remarks>
internal sealed class RtfTextPass
{
    private const string TableRow = "[TABLE_ROW]";

    /// <summary>The buffered text of a note, text box or comment, and the depth of the group that holds it.</summary>
    private sealed class Capture(int depth, List<string>? target)
    {
        public readonly StringBuilder Text = new();
        public readonly int Depth = depth;

        /// <summary>Where the text goes; null for a footnote, which is paired with its reference.</summary>
        public readonly List<string>? Target = target;

        /// <summary>The depth of a group inside whose text is no part of this one, or 0.</summary>
        public int SkipDepth;
    }

    private enum PictureWrapper : byte { None, Primary, Fallback }

    /// <summary>
    /// Word writes a picture twice: in <c>\shppict</c>, and in <c>\nonshppict</c> for readers that do not know the
    /// first. The second is suppressed when the first right before it had a picture.
    /// </summary>
    private readonly record struct PictureGroup(bool Suppress, PictureWrapper Wrapper, int ImageStart);

    private readonly RtfScope _scope;
    private readonly RtfTextResult _output = new();
    private readonly RtfFormattingTracker _format = new();
    private readonly Utf8Buf _text = new();
    private TableState? _table;

    private byte _headingLevel;
    private byte? _listLevel;
    private ushort? _listId;
    private bool _ordered;
    private bool _paragraphHasText;

    private readonly StringBuilder _listText = new();
    private int _listTextDepth;

    private readonly StringBuilder _instruction = new();
    private int _instructionDepth;
    private int _resultDepth;
    private int _resultStart;
    private string? _url;

    private readonly Stack<Capture> _captures = new();
    private readonly List<string> _textBoxes = new();
    private readonly List<string> _comments = new();
    private int? _commentId;
    private int? _noteMarker;
    private int _furnitureDepth;

    private readonly Stack<PictureGroup> _pictureGroups = new();
    private PictureGroup _pictures;
    private (int Depth, bool HasImage)? _primary;

    private RtfTextPass(string content) => _scope = new RtfScope(content);

    public static RtfTextResult Read(string content)
    {
        var pass = new RtfTextPass(content);
        pass.Parse(new CharCursor(content));
        pass.Finish(content);
        return pass._output;
    }

    private bool Suppressed => _scope.Skipping || _scope.Hidden || _scope.Deleted;

    private void Parse(CharCursor chars)
    {
        int c;
        for (int tick = 0; (c = chars.Next()) >= 0; tick++)
        {
            Cancel.Every(tick, 0xFFF);
            switch (c)
            {
                case '{': OpenGroup(); break;
                case '}': CloseGroup(); break;
                case '\\': ReadEscape(chars); break;
                case '\n' or '\r': break;
                case ' ' or '\t': PushSpace(); break;
                default: PushText(char.ConvertFromUtf32(c)); break;
            }
        }
    }

    // ── Groups ────────────────────────────────────────────────────────────────

    private void OpenGroup()
    {
        _scope.Open();
        _format.Push();
        _pictureGroups.Push(_pictures);
        _pictures = new PictureGroup(_pictures.Suppress, PictureWrapper.None, 0);
    }

    private void CloseGroup()
    {
        _scope.Close();
        _format.Pop(_text.Len);
        int depth = _scope.Depth;

        if (_pictures.Wrapper == PictureWrapper.Primary) _primary = (depth, _output.Images.Count > _pictures.ImageStart);
        else if (_pictures.Wrapper == PictureWrapper.Fallback || _primary?.Depth >= depth) _primary = null;
        if (_pictureGroups.Count > 0) _pictures = _pictureGroups.Pop();

        if (depth < _furnitureDepth) _furnitureDepth = 0;
        if (depth < _listTextDepth)
        {
            _listTextDepth = 0;
            _ordered |= IsOrdinal(_listText.ToString().AsSpan().Trim());
        }
        if (depth < _instructionDepth)
        {
            _instructionDepth = 0;
            _url = RtfParser.HyperlinkUrl(_instruction.ToString()) ?? _url;
        }
        if (depth < _resultDepth)
        {
            _resultDepth = 0;
            if (_url is not null) _output.Formatting.Hyperlinks.Add((_resultStart, _text.Len, _url));
            _url = null;
        }
        if (_captures.Count > 0)
        {
            if (depth < _captures.Peek().SkipDepth) _captures.Peek().SkipDepth = 0;
            if (depth < _captures.Peek().Depth) EndCapture(_captures.Pop());
        }
    }

    /// <summary>The marker of a numbered or lettered item, such as <c>1.</c> or <c>a)</c>.</summary>
    private static bool IsOrdinal(ReadOnlySpan<char> marker)
    {
        if (marker.Length < 2 || marker[^1] is not ('.' or ')')) return false;
        marker = marker[..^1].Trim();
        return marker.Length > 0
            && (!marker.ContainsAnyExceptInRange('0', '9') || !marker.ContainsAnyExcept("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ"));
    }

    private void EndCapture(Capture capture)
    {
        string text = capture.Text.ToString().Trim();
        if (capture.Target is null)
        {
            // A note anchored by a literal character instead of \chftn has no marker; its body stays a definition
            // that no reference points at.
            if (text.Length > 0) _output.Formatting.Footnotes.Add((_noteMarker, text));
            _noteMarker = null;
        }
        else if (capture.Target == _comments)
        {
            if (text.Length > 0) _comments.Add($"[Comment {_commentId ?? _comments.Count + 1}]: {text}");
            _commentId = null;
        }
        else if (text.Length > 0) capture.Target.Add(text);
    }

    // ── Escapes ───────────────────────────────────────────────────────────────

    private void ReadEscape(CharCursor chars)
    {
        int next = chars.Peek();
        switch (next)
        {
            case < 0:
                return;
            case '*':
                chars.Next();
                _scope.IgnorablePending = true;
                return;
            case '\n' or '\r':
                chars.Next();
                if (next == '\r' && chars.Peek() == '\n') chars.Next();
                _scope.ExpectDestination = false;
                if (!_scope.Skipping && !_scope.Deleted) BreakLine();
                return;
            case '\'':
                chars.Next();
                PushText(_scope.ReadHexEscapes(chars) ?? "");
                return;
            case '-': // An optional hyphen only marks where a word may break.
                chars.Next();
                _scope.ExpectDestination = false;
                return;
            case '\\' or '{' or '}' or '~' or '_':
                chars.Next();
                PushText(next switch { '~' => "\u00A0", '_' => "\u2011", _ => ((char)next).ToString() });
                return;
        }

        var (word, parameter) = RtfEncoding.ParseRtfControlWord(chars);
        if (_scope.ExpectDestination || _scope.IgnorablePending)
        {
            bool ignorable = _scope.IgnorablePending;
            _scope.ExpectDestination = _scope.IgnorablePending = false;
            if (OpenDestination(word, parameter, ignorable)) return;
        }
        if (_scope.Apply(word, parameter)) return;
        ApplyControlWord(word, parameter, chars);
    }

    private bool OpenDestination(string word, int? parameter, bool ignorable)
    {
        switch (word)
        {
            case "shppict":
                _primary = null;
                _pictures = new PictureGroup(false, PictureWrapper.Primary, _output.Images.Count);
                return true;
            case "nonshppict":
                _pictures = new PictureGroup(
                    _primary is { HasImage: true } primary && primary.Depth == _scope.Depth - 1, PictureWrapper.Fallback, 0);
                _primary = null;
                return true;
        }

        _primary = null;
        switch (word)
        {
            case "listtext" or "pntext":
                _listTextDepth = _scope.Depth;
                _listText.Clear();
                _scope.StartSkip();
                return true;
            case "fldinst":
                _instructionDepth = _scope.Depth;
                _instruction.Clear();
                _scope.StartSkip();
                return true;
            case "atnid":
                _commentId = parameter ?? _commentId;
                break;
            case "fldrslt" when !ignorable:
                _resultDepth = _scope.Depth;
                _resultStart = _text.Len;
                return true;
            case "footnote" or "shptxt" or "annotation" when !ignorable:
                // Nothing inside a header or footer reaches the body.
                if (_furnitureDepth == 0)
                    _captures.Push(new Capture(_scope.Depth, word switch { "shptxt" => _textBoxes, "annotation" => _comments, _ => null }));
                _scope.StartSkip();
                return true;
            default:
                if (!ignorable && (RtfScope.IsHeader(word) || RtfScope.IsFooter(word)))
                {
                    if (_furnitureDepth == 0) _furnitureDepth = _scope.Depth;
                }
                else if (!ignorable && !RtfScope.IsSkippedDestination(word)) return false;
                break;
        }

        _scope.StartSkip();
        if (_captures.TryPeek(out var capture) && capture.SkipDepth == 0) capture.SkipDepth = _scope.Depth;
        return true;
    }

    private void ApplyControlWord(string word, int? parameter, CharCursor chars)
    {
        switch (word)
        {
            case "u":
                PushText(_scope.ReadUnicode(parameter, chars) ?? "");
                return;
            case "pict":
                bool kept = !_pictures.Suppress && !_scope.Hidden && !_scope.Deleted && (!_scope.Skipping || Capturing is not null);
                if (RtfImages.ReadPicture(chars) is { } image && kept) _output.Images.Add(image);
                return;
        }
        if (RtfScope.Literal(word) is { } literal)
        {
            if (literal == "\t" && Capturing is { } capture) capture.Text.Append(' ');
            else PushText(literal);
            return;
        }
        if (word == "plain") _scope.Show();
        if (_scope.Skipping)
        {
            if (word is "par" or "line") Capturing?.Text.Append(' ');
            return;
        }

        _primary = null;
        var format = _format.Format;
        bool on = parameter != 0;
        switch (word)
        {
            case "pard":
                if (_table is not { InRow: true }) EndParagraph();
                _headingLevel = 0;
                _listLevel = null;
                _listId = null;
                _ordered = false;
                break;
            case "outlinelevel": _headingLevel = (byte)(parameter is >= 0 and < 9 ? parameter.Value + 1 : 0); break;
            case "ilvl": _listLevel = (byte)Math.Clamp(parameter ?? 0, 0, 8); break;
            case "ls": _listId = (ushort)(parameter ?? 0); break;
            case "chftn" when !Suppressed: _noteMarker = _text.Len; break;
            case "par" or "line" when !_scope.Deleted: BreakLine(); break;

            case "trowd": (_table ??= new TableState()).StartRow(); break;
            case "intbl": if (!(_table ??= new TableState()).InRow) _table.StartRow(); break;
            case "cell": if (_table is { InRow: true }) _table.PushCell(); break;
            case "row": EndRow(); break;

            case "b": _format.Set(_text.Len, format with { Bold = on }); break;
            case "i": _format.Set(_text.Len, format with { Italic = on }); break;
            case "ul": _format.Set(_text.Len, format with { Underline = on }); break;
            case "ulnone": _format.Set(_text.Len, format with { Underline = false }); break;
            case "strike": _format.Set(_text.Len, format with { Strikethrough = on }); break;
            case "cf": _format.Set(_text.Len, format with { ColorIndex = (ushort)(parameter ?? 0) }); break;
            case "plain": _format.Set(_text.Len, default); break;
        }
    }

    // ── Text ──────────────────────────────────────────────────────────────────

    /// <summary>The note, text box or comment that text at this point belongs to.</summary>
    private Capture? Capturing =>
        _captures.TryPeek(out var capture) && capture.SkipDepth == 0 && !_scope.Hidden && !_scope.Deleted ? capture : null;

    private void PushText(string text)
    {
        _scope.ExpectDestination = false;
        _primary = null;
        if (text.Length == 0) return;
        // A line break only ends a paragraph as a control word.
        if (text.AsSpan().ContainsAny('\n', '\r')) text = text.Replace('\n', ' ').Replace('\r', ' ');
        if (_instructionDepth > 0)
        {
            _instruction.Append(text);
            return;
        }
        if (_listTextDepth > 0) _listText.Append(text);
        Capturing?.Text.Append(text);
        if (Suppressed) return;

        if (_table is { InRow: true })
        {
            _table.CurrentCell.Append(text);
            return;
        }
        if (_table is { Rows.Count: > 0 }) FinishTable();
        _paragraphHasText |= !string.IsNullOrWhiteSpace(text);
        _text.PushStr(text);
    }

    private void PushSpace()
    {
        if (_instructionDepth > 0) _instruction.Append(' ');
        else Capturing?.Text.Append(' ');
        if (Suppressed) return;

        if (_table is { InRow: true })
        {
            if (!_table.CurrentCellEndsWith(' ')) _table.CurrentCell.Append(' ');
        }
        else if (!_text.IsEmpty && !_text.EndsWith(' ') && !_text.EndsWith('\n')) _text.PushChar(' ');
    }

    /// <summary><c>\par</c> and <c>\line</c>: a space in a table cell, else the end of the paragraph.</summary>
    private void BreakLine()
    {
        if (_table is { InRow: true })
        {
            if (!_table.CurrentCellIsEmpty && !_table.CurrentCellEndsWith(' ')) _table.CurrentCell.Append(' ');
            return;
        }
        if (_table is { ExpectingNextRow: false }) FinishTable();
        EndParagraph();
    }

    /// <summary>
    /// Separate what follows, and record the properties of the paragraph if it has text: one without does not
    /// survive the normalization of the text, and its entry would shift those of the paragraphs after it.
    /// </summary>
    private void EndParagraph()
    {
        if (_text.IsEmpty || _text.EndsWith('\n')) return;
        AddParagraphMeta();
        _text.PushStr("\n\n");
    }

    private void AddParagraphMeta()
    {
        if (_paragraphHasText)
            _output.ParaMetas.Add(new ParagraphMeta { HeadingLevel = _headingLevel, ListLevel = _listLevel, ListId = _listId, Ordered = _ordered });
        _paragraphHasText = false;
    }

    private void EndRow()
    {
        _table ??= new TableState();
        if (_table.InRow || !_table.CurrentCellIsEmpty) _table.PushRow();
        EndParagraph();
        _text.PushStr(TableRow + "\n\n");
        _output.ParaMetas.Add(new ParagraphMeta { IsTable = true });
    }

    private void FinishTable()
    {
        if (_table?.Finish() is { } table) _output.Tables.Add(table);
        _table = null;
    }

    private void Finish(string content)
    {
        FinishTable();
        AddParagraphMeta();
        while (_captures.Count > 0) EndCapture(_captures.Pop());

        var (normalized, mapping) = RtfFormatting.NormalizeWhitespaceWithMapping(_text.ToString());
        var text = new StringBuilder(normalized);
        foreach (string item in _textBoxes.Concat(_comments))
        {
            if (text.Length > 0) text.Append("\n\n");
            text.Append(item);
        }
        _output.Text = text.ToString();

        var formatting = _output.Formatting;
        int Mapped(int offset) => RtfFormatting.MapOffset(mapping, offset);
        formatting.Spans = _format.Finish(_text.Len, mapping);
        formatting.ColorTable = RtfParser.ParseColorTable(content);
        formatting.Hyperlinks = formatting.Hyperlinks.Select(l => (Mapped(l.Start), Mapped(l.End), l.Url)).Where(l => l.Item1 < l.Item2).ToList();
        formatting.Footnotes = formatting.Footnotes.Select(n => (n.Offset is { } offset ? Mapped(offset) : (int?)null, n.Text)).ToList();
    }
}
