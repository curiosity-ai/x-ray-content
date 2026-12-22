using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace XRay.Content.Internal.Commonmark;

/// <summary>
/// Port of comrak's <c>format_commonmark</c> (<c>comrak-1.4.0/src/cm.rs</c>) specialised to the options
/// xberg's Markdown renderer writes with (<c>write_options</c> in <c>rendering/markdown.rs</c>): no line
/// wrapping, fenced code, and the table, strikethrough, footnote, underline, subscript, superscript,
/// highlight and alert extensions, with math and description lists off. The branches for the other
/// extensions, and for the nodes <see cref="ComrakBridge"/> never builds, are left out.
/// </summary>
internal sealed class CommonMarkFormatter
{
    private enum Escaping { Literal, Normal, Url, Title }

    private enum LineStart { Block, Continuation }

    /// <summary>A prefix longer than this is not repeated on the lines a hard break starts.</summary>
    private const int LazyPrefixThreshold = 64;

    private const int CodeIndent = 4;

    /// <summary>How many nested delimiter nodes are looked through for the character beside a run.</summary>
    private const int MergedRunDepth = 3;

    private readonly StringBuilder _output = new();
    private readonly StringBuilder _prefix = new();
    private readonly Blanks _blanks;
    private readonly HashSet<MdNode> _linksHoldingLinks;
    private MdNode _node;
    private char _lastWritten = '\0';
    private bool _wrote;
    private int _needCr;
    private bool _beginLine = true;
    private bool _beginContent = true;
    private bool _noLinebreaks;
    private bool _inTightListItem;
    private bool _inTable;
    private bool _lazyContinuations;
    private bool _lazyLine;
    private bool _escapeAfterFootnoteReference;
    private int _strikethroughDepth;
    private bool _afterTildes;
    private bool _afterUnderscores;
    private readonly Stack<bool> _tildesWritten = new();
    private readonly List<char> _emphasisDelims = new();
    private (MdNode Node, char Delim)? _lastEmphasis;
    private MdNode? _encodedEnd;
    private readonly List<int> _olStack = new();

    private CommonMarkFormatter(MdNode root)
    {
        _node = root;
        _blanks = new Blanks(root);
        _linksHoldingLinks = FindLinksHoldingLinks(root);
    }

    public static string Format(MdNode root)
    {
        var f = new CommonMarkFormatter(root);
        f.Run(root);
        return f._output.ToString();
    }

    // ---- low-level write -------------------------------------------------

    private void Write(string s)
    {
        if (s.Length == 0) return;
        _output.Append(s);
        Wrote(s[^1]);
    }

    private void Write(char c)
    {
        _output.Append(c);
        Wrote(c);
    }

    private void Wrote(char last)
    {
        _wrote = true;
        _lastWritten = last;
        if (last != '\n') return;
        _beginLine = true;
        _beginContent = true;
    }

    private void WritePrefix()
    {
        if (_prefix.Length == 0) return;
        _output.Append(_prefix);
        _wrote = true;
        _lastWritten = _prefix[^1];
    }

    private void Output(string s, Escaping escaping)
    {
        _afterTildes &= s.Length == 0;
        _afterUnderscores &= s.Length == 0;
        if (_inTightListItem && _needCr > 1) _needCr = 1;

        int lastCrs = 0;
        for (int k = _output.Length - 1; k >= 0 && lastCrs < 2 && _output[k] == '\n'; k--) lastCrs++;

        while (_needCr > 0)
        {
            if (!_wrote)
            {
                // Nothing to separate from.
            }
            else if (lastCrs > 0)
            {
                lastCrs--;
                if (_needCr > 1) WritePrefix();
            }
            else
            {
                Write('\n');
                if (_needCr > 1) WritePrefix();
            }
            _needCr--;
        }

        for (int i = 0; i < s.Length; i++)
        {
            Cancel.Every(i, 0xFFFF);
            char c = s[i];
            if (escaping == Escaping.Literal && c == '\r' && i + 1 < s.Length && s[i + 1] == '\n') continue;

            if (_beginLine)
            {
                if (_lazyLine) _output.Append(LazyIndent());
                else WritePrefix();
            }
            _lazyLine = false;

            if (c == '|' && _inTable && _node.Type is not (NodeType.Table or NodeType.TableRow or NodeType.TableCell))
            {
                if (escaping == Escaping.Literal)
                {
                    int backslashes = 0;
                    while (backslashes < i && s[i - 1 - backslashes] == '\\') backslashes++;
                    if (backslashes % 2 == 1) Write('\\');
                }
                Write('\\');
            }

            if (escaping == Escaping.Literal)
            {
                if (c is '\n' or '\r')
                {
                    Write('\n');
                    _lazyLine = LazyPrefix;
                }
                else
                {
                    Write(c);
                    _beginLine = false;
                    _beginContent = _beginContent && char.IsAsciiDigit(c);
                }
            }
            else
            {
                Outc(c, escaping, s, i);
                _beginLine = false;
                _beginContent = _beginContent && char.IsAsciiDigit(c);
            }

            _escapeAfterFootnoteReference = false;
        }
    }

    private void Outc(char c, Escaping escaping, string s, int index)
    {
        if (c >= 0x80)
        {
            Write(c);
            return;
        }

        bool followsDigit = _wrote && char.IsAsciiDigit(_lastWritten);
        bool atEnd = index + 1 >= s.Length;
        char next = !atEnd ? s[index + 1] : escaping == Escaping.Normal ? NextInlineFirstChar() : '\0';
        bool beginsEntity = c == '&' && (char.IsAsciiLetter(next) || next == '#');

        bool needsEscaping = escaping switch
        {
            Escaping.Normal => c switch
            {
                '\0' or '\n' or '\r' or '*' or '_' or '[' or ']' or '#' or '<' or '>' or '\\' or '`' or '~' or '!'
                    or '^' or '=' => true,
                '\t' or '\v' or '\f' => _beginLine || _beginContent
                    || (atEnd ? _node.Type != NodeType.Text : s[index + 1] is '\n' or '\r'),
                '&' => char.IsAsciiLetter(next),
                '(' or ':' => _escapeAfterFootnoteReference,
                '-' or '+' => _beginContent && !followsDigit,
                '.' or ')' => _beginContent && followsDigit && (next == '\0' || IsSpace(next)),
                _ => false,
            },
            Escaping.Url => c is '`' or '<' or '>' or ' ' or '\\' or ')' or '(' || char.IsControl(c) || beginsEntity,
            Escaping.Title => c is '`' or '<' or '>' or '"' or '\\' or '\n' or '\r' || beginsEntity,
            _ => false,
        };

        if (!needsEscaping) Write(c);
        else if (beginsEntity && escaping != Escaping.Normal) Write("&amp;");
        else if (c == '\0') Write('\uFFFD');
        else if (escaping == Escaping.Url && (c == ' ' || char.IsControl(c)))
            Write("%" + ((int)c).ToString("X2", CultureInfo.InvariantCulture));
        else if (Ctype.IsPunctChar(c))
        {
            Write('\\');
            Write(c);
        }
        else Write("&#" + ((int)c).ToString(CultureInfo.InvariantCulture) + ";");
    }

    private static bool IsSpace(char c) => c is ' ' or '\t' or '\n' or '\r' or '\v' or '\f';

    private char NextInlineFirstChar() =>
        _blanks.FollowingContent(_node) is { Type: NodeType.Text, Literal.Length: > 0 } next ? next.Literal[0] : '\0';

    private void Cr() => _needCr = Math.Max(_needCr, 1);
    private void Blankline() => _needCr = Math.Max(_needCr, 2);

    private void W(string s) => Output(s, Escaping.Literal);

    /// <summary>An info string or alert title, which holds no raw line break and no live escape.</summary>
    private void WriteTitleInfo(string info)
    {
        if (info.AsSpan().IndexOfAny("\n\r&\\") < 0)
        {
            W(info);
            return;
        }
        var sb = new StringBuilder(info.Length + 16);
        foreach (char c in info)
        {
            switch (c)
            {
                case '\n': sb.Append("&#10;"); break;
                case '\r': sb.Append("&#13;"); break;
                case '&': sb.Append("&amp;"); break;
                case '\\': sb.Append(@"\\"); break;
                default: sb.Append(c); break;
            }
        }
        W(sb.ToString());
    }

    // ---- driver ----------------------------------------------------------

    private void Run(MdNode root)
    {
        var stack = new Stack<(MdNode node, bool post)>();
        stack.Push((root, false));

        int visited = 0;
        while (stack.Count > 0)
        {
            Cancel.Every(visited++, 0x3FF);
            var (node, post) = stack.Pop();
            if (post)
            {
                FormatNode(node, false);
            }
            else if (FormatNode(node, true))
            {
                stack.Push((node, true));
                for (var ch = node.LastChild; ch is not null; ch = ch.Prev) stack.Push((ch, false));
            }
        }

        if (_wrote && _lastWritten != '\n') _output.Append('\n');
    }

    /// <summary>Whether the blocks of <paramref name="node"/> follow each other without a blank line.</summary>
    private static bool TightContainer(MdNode? node)
    {
        while (node is { Type: NodeType.Item or NodeType.TaskItem }) node = node.Parent;
        return node is { Type: NodeType.List, List.Tight: true };
    }

    private bool FormatNode(MdNode node, bool entering)
    {
        _node = node;
        if ((entering && node.IsBlock && node.Prev is not null) || (!entering && node.Type == NodeType.List))
            _inTightListItem = TightContainer(node.Parent);

        if (node.IsEmphasisDelimiter && !IsStarred(node) && (_blanks.WritesNothing(node) || EdgesStrikethrough(node)))
            return true;

        switch (node.Type)
        {
            case NodeType.BlockQuote: FormatBlockQuote(entering); break;
            case NodeType.List: FormatList(node, entering); break;
            case NodeType.Item: FormatItem(node, entering); break;
            case NodeType.Heading: FormatHeading(node.Heading, entering); break;
            case NodeType.CodeBlock: FormatCodeBlock(node, node.CodeBlock, entering); break;
            case NodeType.ThematicBreak: FormatThematicBreak(node, entering); break;
            case NodeType.Paragraph:
                ContinueLazily(entering);
                if (!entering) Blankline();
                break;
            case NodeType.Text: if (entering) FormatText(node, node.Literal); break;
            case NodeType.LineBreak: if (entering) FormatLineBreak(node); break;
            case NodeType.SoftBreak: if (entering) FormatSoftBreak(node); break;
            case NodeType.Code: if (entering) FormatCode(node, node.Code.Literal); break;
            case NodeType.Raw when node.IsLiteralUnderscore:
                // A span, or the passes over the written text would drop the backslash again.
                if (entering) W(LiteralSpan.Mark("\\_"));
                break;
            case NodeType.Raw:
            case NodeType.HtmlInline: if (entering) W(node.Literal); break;
            case NodeType.HtmlBlock:
                if (entering)
                {
                    if (!(_beginContent && node.Literal.StartsWith('<'))) Blankline();
                    W(node.Literal);
                    Blankline();
                }
                break;
            case NodeType.Strong: FormatEmphasis(node, entering, strong: true); break;
            case NodeType.Emph: FormatEmphasis(node, entering, strong: false); break;
            case NodeType.TaskItem: FormatTaskItem(node, entering); break;
            case NodeType.Strikethrough: FormatStrikethrough(entering); break;
            case NodeType.Highlight: WriteFlanked("==", '=', entering); break;
            case NodeType.Underline: WriteFlanked("__", '_', entering); _afterUnderscores = true; break;
            case NodeType.Subscript: WriteTildes("~", entering); break;
            case NodeType.Superscript: W("^"); break;
            case NodeType.Link: return FormatLink(node, node.Link, entering);
            case NodeType.Image:
                if (entering) W("![");
                else WriteLinkEnd(node.Link);
                break;
            case NodeType.Table: FormatTable(node, entering); break;
            case NodeType.TableRow: FormatTableRow(node, entering); break;
            case NodeType.TableCell: FormatTableCell(node, entering); break;
            case NodeType.FootnoteDefinition: FormatFootnoteDefinition(node.FootnoteDefinition.Name, entering); break;
            case NodeType.FootnoteReference: if (entering) FormatFootnoteReference(node.FootnoteReference.Name); break;
            case NodeType.Math: if (entering) FormatMath(node.Math); break;
            case NodeType.Alert: FormatAlert(node.Alert, entering); break;
        }
        return true;
    }

    // ---- blocks ----------------------------------------------------------

    private void FormatBlockQuote(bool entering)
    {
        if (entering)
        {
            W("> ");
            _beginContent = true;
            _prefix.Append("> ");
        }
        else
        {
            _prefix.Length -= 2;
            Blankline();
        }
    }

    private void FormatList(MdNode node, bool entering)
    {
        bool ordered = node.List.ListType == ListType.Ordered;
        if (entering)
        {
            if (ordered) _olStack.Add(node.List.Start);
            return;
        }

        if (ordered && _olStack.Count > 0) _olStack.RemoveAt(_olStack.Count - 1);
        if (_blanks.NextBlock(node) is { Type: NodeType.CodeBlock or NodeType.List })
        {
            Cr();
            W("<!-- end list -->");
        }
        Blankline();
    }

    private void FormatItem(MdNode node, bool entering)
    {
        var parentList = node.Parent!.List;
        bool bullet = parentList.ListType == ListType.Bullet;

        string marker = "- ";
        if (!bullet)
        {
            int number;
            if (_olStack.Count > 0)
            {
                number = _olStack[^1];
                if (entering) _olStack[^1] = number + 1;
                else number--;
            }
            else
            {
                number = node.Type == NodeType.Item ? node.List.Start : parentList.Start;
            }
            marker = number.ToString(CultureInfo.InvariantCulture) + (parentList.Delimiter == ListDelimType.Paren ? ") " : ". ");
        }

        if (entering)
        {
            W(marker);
            _beginContent = true;
            _prefix.Append(' ', marker.Length);
        }
        else
        {
            _prefix.Length = Math.Max(0, _prefix.Length - marker.Length);
            if (!parentList.Tight && node.Next is not null) Blankline();
            else Cr();
        }
    }

    private void FormatTaskItem(MdNode node, bool entering)
    {
        if (node.Parent is { Type: NodeType.List }) FormatItem(node, entering);
        if (entering) W("[" + (node.TaskSymbol ?? ' ') + "] ");
    }

    private void FormatHeading(NodeHeading nh, bool entering)
    {
        ContinueLazily(false);
        if (entering)
        {
            W(new string('#', nh.Level) + " ");
            _noLinebreaks = true;
            _beginContent = true;
        }
        else
        {
            _noLinebreaks = false;
            Blankline();
        }
    }

    private void FormatCodeBlock(MdNode node, NodeCodeBlock ncb, bool entering)
    {
        if (!entering) return;

        bool followsMarker = node.Prev is null && node.Parent is { Type: NodeType.Item or NodeType.TaskItem };
        if (!followsMarker) Blankline();

        char fence = ncb.Info.Contains('`') ? '~' : '`';
        string ticks = new(fence, Math.Max(3, LongestRun(ncb.Literal, fence) + 1));
        W(ticks);
        if (ncb.Info.StartsWith(fence)) W(" ");
        if (ncb.Info.Length > 0) WriteTitleInfo(ncb.Info);
        Cr();
        W(ncb.Literal);
        Cr();
        W(ticks);
        Blankline();
    }

    private void FormatThematicBreak(MdNode node, bool entering)
    {
        if (!entering) return;
        bool opensItem = _beginContent && node.Parent is { Type: NodeType.Item };
        bool underlines = opensItem || (_inTightListItem && _blanks.PreviousBlock(node) is not null);
        if (!opensItem) Blankline();
        W(underlines ? "_____" : "-----");
        Blankline();
    }

    private void ContinueLazily(bool lazily)
    {
        _lazyContinuations = lazily;
        _lazyLine = false;
    }

    private bool LazyPrefix => _lazyContinuations && _prefix.Length > LazyPrefixThreshold;

    private string LazyIndent()
    {
        int outer = 0;
        while (outer < LazyPrefixThreshold && outer < _prefix.Length && _prefix[outer] == ' ') outer++;
        return outer + CodeIndent > LazyPrefixThreshold ? "" : new string(' ', outer + CodeIndent);
    }

    private void FormatTable(MdNode node, bool entering)
    {
        _inTable = entering;
        _noLinebreaks = entering;
        if (!(entering && _beginContent && node.Parent is { Type: NodeType.Item })) Blankline();
    }

    private void FormatTableRow(MdNode node, bool entering)
    {
        if (!entering) return;
        bool followsMarker = _beginContent && node.Prev is null && node.Parent?.Parent is { Type: NodeType.Item };
        if (!followsMarker) Cr();
        W("|");
    }

    private void FormatTableCell(MdNode node, bool entering)
    {
        if (entering)
        {
            W(" ");
            return;
        }

        W(" |");
        if (!node.Parent!.TableRowHeader || node.Next is not null) return;

        Cr();
        W("|");
        foreach (var alignment in node.Parent.Parent!.Table.Alignments)
        {
            W(alignment switch
            {
                TableAlignment.Left => " :-- |",
                TableAlignment.Center => " :-: |",
                TableAlignment.Right => " --: |",
                _ => " --- |",
            });
        }
        Cr();
    }

    private void FormatFootnoteDefinition(string name, bool entering)
    {
        if (FootnoteLabel(name) is not { } label) return;
        if (entering)
        {
            W("[^" + label + "]:\n");
            _prefix.Append("    ");
        }
        else
        {
            _prefix.Length -= 4;
        }
    }

    private void FormatFootnoteReference(string name)
    {
        if (FootnoteLabel(name) is { } label)
        {
            W("[^" + label + "]");
            _escapeAfterFootnoteReference = true;
        }
        else
        {
            Output("[^" + name + "]", Escaping.Normal);
        }
    }

    private static string? FootnoteLabel(string name)
    {
        if (name.Length == 0 || name.Contains(']')) return null;
        var sb = new StringBuilder(name.Length);
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (c == '\\' && i + 1 < name.Length && Ctype.IsPunctChar(name[i + 1]))
            {
                sb.Append(c).Append(name[++i]);
                continue;
            }
            if (c == '[' || (c == '\\' && i + 1 == name.Length)) sb.Append('\\');
            sb.Append(c is ' ' or '\t' or '\r' or '\n' ? '\u00A0' : c);
        }
        return sb.ToString();
    }

    private void FormatAlert(NodeAlert alert, bool entering)
    {
        if (entering)
        {
            W("> [!" + alert.AlertType.DefaultTitle().ToUpperInvariant() + "]");
            if (alert.Title is not null)
            {
                W(" ");
                WriteTitleInfo(alert.Title);
            }
            W("\n");
            W("> ");
            _beginContent = true;
            _prefix.Append("> ");
        }
        else
        {
            _prefix.Length -= 2;
            Blankline();
        }
    }

    // ---- inlines ---------------------------------------------------------

    private static readonly Regex TableStart = new(
        @"^\|?[ \t\v\f]*:?-+:?[ \t\v\f]*(?:\|[ \t\v\f]*:?-+:?[ \t\v\f]*)*\|?[ \t\v\f]*$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static bool IsBlankChar(int c) => c is ' ' or '\t' or '\v' or '\f';

    private void FormatText(MdNode node, string literal)
    {
        if (literal.Length == 0)
        {
            Output("", Escaping.Normal);
            return;
        }
        if (literal == "|" && EndsTable(node))
        {
            W(literal);
            return;
        }

        // A space at the edge of an emphasis stops its delimiters from opening or closing, and one at the
        // edge of a line would be stripped, so both are written as character references.
        bool inEmphasis = node.Parent is { IsEmphasisDelimiter: true };
        var previous = _blanks.PreviousContent(node);
        var next = _blanks.FollowingContent(node);
        Rune.DecodeFromUtf16(literal, out var first, out int firstLength);
        Rune.DecodeLastFromUtf16(literal, out var last, out int lastLength);

        bool leading = (inEmphasis && previous is null && Rune.IsWhiteSpace(first))
            || (IsBlankChar(first.Value) && TextLineStart(node) is not null)
            || (IsWordChar(first) && SeenBeside(node, _blanks.PreviousContent) is { } before && NeedsPunctuationAfter(before));
        bool trailing = (inEmphasis && next is null && Rune.IsWhiteSpace(last))
            || (IsBlankChar(last.Value) && _blanks.LineEnd(node))
            || (IsWordChar(last) && SeenBeside(node, _blanks.FollowingContent) is { } after && NeedsPunctuationBefore(after));

        if (trailing || (leading && firstLength == literal.Length)) _encodedEnd = node;

        if (leading)
        {
            W("&#" + first.Value.ToString(CultureInfo.InvariantCulture) + ";");
            if (firstLength == literal.Length) return;
        }

        int start = leading ? firstLength : 0;
        string body = literal[start..(literal.Length - (trailing ? lastLength : 0))];
        bool delimitsTable = !leading && body.Length > 0 && body[0] is '|' or ':' or '-' or ' ' or '\t'
            && (EndsContinuationLine(node) || (body[0] != '|' && FillsHeaderCell(node)))
            && TableStart.IsMatch(literal);
        if (delimitsTable)
        {
            W("\\");
            W(body[..1]);
            body = body[1..];
        }
        if (body.StartsWith('^') && previous is null && node.Parent is { Type: NodeType.Image })
        {
            W("\\^");
            body = body[1..];
        }
        Output(body, Escaping.Normal);

        if (trailing) W("&#" + last.Value.ToString(CultureInfo.InvariantCulture) + ";");
    }

    private bool EndsTable(MdNode node) =>
        node.Parent is { Type: NodeType.Paragraph } block
        && _blanks.PreviousBlock(block) is { Type: NodeType.Table }
        && _blanks.PreviousContent(node) is null
        && _blanks.LineEnd(node);

    private bool EndsContinuationLine(MdNode node) =>
        TextLineStart(node) == LineStart.Continuation && _blanks.LineEnd(node);

    private bool FillsHeaderCell(MdNode node) =>
        node.Parent is { Type: NodeType.TableCell, Parent: { Type: NodeType.TableRow, TableRowHeader: true } }
        && _blanks.PreviousContent(node) is null
        && _blanks.FollowingContent(node) is null;

    private LineStart? TextLineStart(MdNode node)
    {
        var previous = node.Prev;
        for (; previous is not null; previous = previous.Prev)
        {
            if (_blanks.IsEmpty(previous)) continue;
            if (!_blanks.IsLineBreak(previous)) break;
            if (WritesLineEnding(previous)) return LineStart.Continuation;
        }
        return previous is null && node.Parent is { IsBlock: true } ? LineStart.Block : null;
    }

    private bool WritesLineEnding(MdNode lineBreak)
    {
        foreach (var node in lineBreak.Descendants())
        {
            if (node.Type is NodeType.SoftBreak or NodeType.LineBreak && !SkipsSoftBreak(node) && !WritesEntity(node))
                return true;
        }
        return false;
    }

    private bool SkipsSoftBreak(MdNode node) => node.Type == NodeType.SoftBreak && _blanks.LeadsBlock(node);

    private bool WritesEntity(MdNode node) =>
        node.Type == NodeType.LineBreak ? _blanks.EndsEmphasis(node) : _blanks.EdgesEmphasis(node);

    private void FormatLineBreak(MdNode node)
    {
        if (WritesEntity(node))
        {
            W("&#10;");
            return;
        }
        if (node.Next is not { IsBlock: true } && !_blanks.TrailsBlock(node)) W("\\");
        Cr();
        _lazyLine = LazyPrefix;
    }

    private void FormatSoftBreak(MdNode node)
    {
        if (SkipsSoftBreak(node)) return;
        if (WritesEntity(node)) W("&#10;");
        else if (_noLinebreaks) W(" ");
        else
        {
            Cr();
            _lazyLine = LazyPrefix;
        }
    }

    private void FormatCode(MdNode node, string literal)
    {
        if (_blanks.PreviousContent(node) is { Type: NodeType.Code }) W("<!-- end code -->");

        literal = literal.ReplaceLineEndings(" ");
        string ticks = new('`', ShortestUnusedRun(literal, '`'));
        bool allSpace = literal.AsSpan().IndexOfAnyExcept(' ') < 0;
        bool pad = literal.Length == 0 || literal[0] == '`' || literal[^1] == '`'
            || (!allSpace && (literal[0] == ' ' || literal[^1] == ' '));
        W(ticks);
        if (pad) W(" ");
        W(literal);
        if (pad) W(" ");
        W(ticks);
    }

    /// <summary>With the math extensions off a formula is text; the Markdown renderer writes its formulas
    /// as raw text before this writer sees them.</summary>
    private void FormatMath(NodeMath math)
    {
        string fence = math.DisplayMath ? "$$" : "$";
        Output(fence + math.Literal.ReplaceLineEndings(" ") + fence, Escaping.Normal);
    }

    private void FormatEmphasis(MdNode node, bool entering, bool strong)
    {
        bool written = !_blanks.WritesNothing(node);
        char delim;
        if (entering)
        {
            delim = written
                ? EmphasisDelimiter(node, _afterUnderscores && _needCr == 0)
                : _emphasisDelims.Count > 0 ? _emphasisDelims[^1] : '*';
            _emphasisDelims.Add(delim);
        }
        else
        {
            delim = _emphasisDelims[^1];
            _emphasisDelims.RemoveAt(_emphasisDelims.Count - 1);
            if (written) _lastEmphasis = (node, delim);
        }
        if (!written) return;
        W(new string(delim, strong ? 2 : 1));
        _afterUnderscores = delim == '_';
    }

    private char EmphasisDelimiter(MdNode node, bool afterUnderscores)
    {
        if (node.Type == NodeType.Strong || afterUnderscores || UnderscoreJoins(node)) return '*';

        char? adjoining = _blanks.PreviousContent(node) is { } previous && _lastEmphasis is { } last
            && ReferenceEquals(last.Node, previous) ? last.Delim : null;
        char? enclosing = EdgedEmphasis(node) && _emphasisDelims.Count > 0 ? _emphasisDelims[^1] : null;
        bool starred = _blanks.FollowingContent(node) is { } next && WritesStars(next)
            && (next.Type == NodeType.Strong || UnderscoreJoins(next));

        bool Taken(char delim) => adjoining == delim || enclosing == delim || (starred && delim == '*');
        bool starCosts = HoldsStar(node) || PrecedesStar(node);
        bool underscoreCosts = !TakesUnderscore(node);

        if (!Taken('*') && !starCosts) return '*';
        if (!Taken('_') && !underscoreCosts) return '_';
        if (!Taken('*')) return '*';
        return Taken('_') ? '*' : '_';
    }

    private bool UnderscoreJoins(MdNode node)
    {
        if (FirstWritten(node) is { Type: NodeType.Underline } || LastWritten(node) is { Type: NodeType.Underline })
            return true;
        if (_blanks.FollowingContent(node) is { } next) return next.Type == NodeType.Underline;
        return node.Parent is { } parent
            && (parent.Type == NodeType.Underline
                || (IsStarred(parent) && _emphasisDelims.Count > 0 && _emphasisDelims[^1] == '_'));
    }

    private MdNode? FirstWritten(MdNode node)
    {
        var child = node.FirstChild;
        while (child is not null && _blanks.IsEmpty(child)) child = child.Next;
        return child;
    }

    private MdNode? LastWritten(MdNode node)
    {
        var child = node.LastChild;
        while (child is not null && _blanks.IsEmpty(child)) child = child.Prev;
        return child;
    }

    /// <summary>Whether the delimiters of <paramref name="node"/> would run into its parent's.</summary>
    private bool EdgedEmphasis(MdNode node)
    {
        if (node.Parent is not { } parent || !IsStarred(parent)) return false;
        bool strong = node.Type == NodeType.Strong;
        var before = _blanks.PreviousContent(node);
        var after = _blanks.FollowingContent(node);
        if (before is null && after is null) return !strong;
        if (strong != (parent.Type == NodeType.Strong)) return false;
        if (after is null) return true;
        if (before is not null) return !Rune.IsWhiteSpace(FacingChar(before, first: false));

        var outside = _blanks.FollowingContent(parent) is { } next
            ? FacingChar(next, first: true)
            : new Rune(parent.Parent is { IsBlock: true } ? '\n' : '*');
        return CloserOpens(node, FacingChar(after, first: true)) || CloserOpens(parent, outside);
    }

    private bool CloserOpens(MdNode node, Rune next) =>
        !Rune.IsWhiteSpace(next) && (IsWordChar(next) || !IsWordChar(InnerChar(node, first: false)));

    /// <summary>The first or last character <paramref name="node"/> writes, as flanking rules see it.</summary>
    private Rune FacingChar(MdNode node, bool first)
    {
        if (_blanks.IsLineBreak(node)) return new Rune('\n');
        if (!first && ReferenceEquals(_encodedEnd, node)) return new Rune(';');
        if (node.Type is NodeType.Text or NodeType.HtmlInline or NodeType.Raw)
        {
            if (node.Literal.Length == 0) return new Rune('*');
            Rune rune;
            if (first) Rune.DecodeFromUtf16(node.Literal, out rune, out _);
            else Rune.DecodeLastFromUtf16(node.Literal, out rune, out _);
            return rune;
        }
        return SeenThrough(node) ? InnerChar(node, first) : new Rune('*');
    }

    private bool SeenThrough(MdNode node) =>
        node.Type is NodeType.Strikethrough or NodeType.Subscript or NodeType.Highlight && !_blanks.WritesNothing(node);

    private MdNode? SeenBeside(MdNode node, Func<MdNode, MdNode?> beside)
    {
        var inner = node;
        for (int depth = 0; depth < MergedRunDepth; depth++)
        {
            if (beside(inner) is { } seen) return seen;
            if (inner.Parent is not { } parent || !SeenThrough(parent)) return null;
            inner = parent;
        }
        return null;
    }

    private Rune InnerChar(MdNode node, bool first)
    {
        var holder = node;
        for (int depth = 0; depth < MergedRunDepth; depth++)
        {
            var child = first ? FirstWritten(holder) : LastWritten(holder);
            if (child is null) return new Rune('*');
            if ((WritesStars(child) && !EdgedEmphasis(child)) || SeenThrough(child))
            {
                holder = child;
                continue;
            }
            var c = FacingChar(child, first);
            return Rune.IsWhiteSpace(c) ? new Rune('*') : c;
        }
        return new Rune('a');
    }

    private static bool IsStarred(MdNode node) => node.Type is NodeType.Emph or NodeType.Strong;

    private bool WritesStars(MdNode node) => IsStarred(node) && !_blanks.WritesNothing(node);

    private bool TakesUnderscore(MdNode node) =>
        !(SeenBeside(node, _blanks.PreviousContent) is { } before && IsWordChar(FacingChar(before, first: false)))
        && !(SeenBeside(node, _blanks.FollowingContent) is { } after && IsWordChar(FacingChar(after, first: true)));

    private bool NeedsPunctuationBefore(MdNode node)
    {
        if (WritesStars(node) && EmphasisDelimiter(node, false) == '_') return true;
        if (node.Type == NodeType.Underline && !_blanks.WritesNothing(node)) return true;
        return (WritesStars(node) || WritesFlanked(node)) && !IsWordChar(InnerChar(node, first: true));
    }

    private bool WritesFlanked(MdNode node) =>
        node.Type is NodeType.Strikethrough or NodeType.Highlight && !_blanks.WritesNothing(node) && !EdgesStrikethrough(node);

    private bool NeedsPunctuationAfter(MdNode node) =>
        _lastEmphasis is { } last && ReferenceEquals(last.Node, node)
        && (last.Delim == '_' || !IsWordChar(InnerChar(node, first: false)));

    private bool HoldsStar(MdNode node)
    {
        // Only a child with nothing on one side, or beside a non-space, can collide with this node.
        for (var child = node.FirstChild; child is not null; child = child.Next)
            if (WritesStars(child) && EdgedEmphasis(child) && TakesStar(child)) return true;
        return false;
    }

    private bool PrecedesStar(MdNode node) =>
        _blanks.FollowingContent(node) is { } next && WritesStars(next) && TakesStar(next);

    private bool TakesStar(MdNode node) =>
        !TakesUnderscore(node) || node.Type == NodeType.Strong || UnderscoreJoins(node);

    private static bool IsWordChar(Rune c)
    {
        if (Rune.IsWhiteSpace(c)) return false;
        return !Rune.IsPunctuation(c) && !Rune.IsSymbol(c);
    }

    private bool EdgesStrikethrough(MdNode node) =>
        node.Type == NodeType.Strikethrough && node.Parent is { Type: NodeType.Strikethrough }
        && (_blanks.PreviousContent(node) is null || _blanks.FollowingContent(node) is null);

    private void FormatStrikethrough(bool entering)
    {
        if (entering)
        {
            _strikethroughDepth++;
        }
        else
        {
            _strikethroughDepth--;
            _lastEmphasis = (_node, '~');
        }
        WriteTildes("~~", entering);
    }

    private void WriteTildes(string tildes, bool entering)
    {
        bool written;
        if (entering)
        {
            bool endsParent = _node.Parent is { Type: NodeType.Strikethrough or NodeType.Subscript }
                && _blanks.FollowingContent(_node) is null;
            written = !(_afterTildes && _needCr == 0) && !endsParent;
            _tildesWritten.Push(written);
        }
        else
        {
            written = _tildesWritten.Pop();
        }
        if (!written) return;
        W(tildes);
        _afterTildes = true;
    }

    private void WriteFlanked(string delimiters, char delim, bool entering)
    {
        if (!entering) _lastEmphasis = (_node, delim);
        W(delimiters);
    }

    private bool FormatLink(MdNode node, NodeLink nl, bool entering)
    {
        // CommonMark has no link inside a link, so the outer one is written as text.
        if (_linksHoldingLinks.Contains(node))
        {
            if (entering)
            {
                Output("[", Escaping.Normal);
                return true;
            }
            W("\\](");
            Output(nl.Url, Escaping.Normal);
            if (!string.IsNullOrEmpty(nl.Title))
            {
                W(" \"");
                Output(nl.Title, Escaping.Normal);
                W("\"");
            }
            W(")");
            return true;
        }

        if (IsAutolink(node, nl))
        {
            if (!entering) return true;
            W("<" + AutolinkAddress(nl) + ">");
            return false;
        }

        if (entering) W("[");
        else WriteLinkEnd(nl);
        return true;
    }

    private void WriteLinkEnd(NodeLink nl)
    {
        W("](");
        if (string.IsNullOrEmpty(nl.Title))
        {
            Output(nl.Url, Escaping.Url);
        }
        else
        {
            if (nl.Url.Length == 0) W("<>");
            else Output(nl.Url, Escaping.Url);
            W(" \"");
            bool endsInBackslash = nl.Title.EndsWith('\\');
            Output(endsInBackslash ? nl.Title[..^1] : nl.Title, Escaping.Title);
            W(endsInBackslash ? "&#92;\"" : "\"");
        }
        W(")");
    }

    // ---- helpers ---------------------------------------------------------

    private static HashSet<MdNode> FindLinksHoldingLinks(MdNode root)
    {
        var holding = new HashSet<MdNode>();
        foreach (var node in root.Descendants())
        {
            if (node.Type != NodeType.Link) continue;
            bool holds = holding.Contains(node);
            for (var outer = node.Parent; outer is { IsBlock: false }; outer = outer.Parent)
            {
                if (outer.Type != NodeType.Link) continue;
                if (holds || !IsAutolink(node, node.Link)) holding.Add(outer);
                break;
            }
        }
        if (holding.Count == 0) return holding;

        // A link around one that holds a link holds it too.
        foreach (var node in holding.ToArray())
            for (var outer = node.Parent; outer is { IsBlock: false }; outer = outer.Parent)
                if (outer.Type == NodeType.Link && !holding.Add(outer)) break;
        return holding;
    }

    private static string AutolinkAddress(NodeLink nl) =>
        nl.Url.StartsWith("mailto:", StringComparison.Ordinal) ? nl.Url["mailto:".Length..] : nl.Url;

    private static bool IsAutolink(MdNode node, NodeLink nl)
    {
        if (string.IsNullOrEmpty(nl.Url) || Scanners.Scheme(nl.Url) is null || !string.IsNullOrEmpty(nl.Title)) return false;
        if (node.FirstChild is not { Type: NodeType.Text, Next: null } child) return false;

        string candidate = AutolinkAddress(nl);
        if (candidate != child.Literal || WebUtility.HtmlDecode(candidate) != candidate) return false;
        if (Scanners.Scheme(candidate) is int end)
        {
            for (int i = end; i < candidate.Length; i++)
                if (candidate[i] is <= ' ' or '<' or '>') return false;
            return candidate == nl.Url;
        }
        return Scanners.IsAutolinkEmail(candidate) && nl.Url == "mailto:" + candidate;
    }

    private static int LongestRun(string text, char ch)
    {
        int longest = 0, current = 0;
        foreach (char c in text)
        {
            current = c == ch ? current + 1 : 0;
            longest = Math.Max(longest, current);
        }
        return longest;
    }

    private static int ShortestUnusedRun(string text, char ch)
    {
        var used = new HashSet<int>();
        int current = 0;
        foreach (char c in text)
        {
            if (c == ch) current++;
            else
            {
                if (current > 0) used.Add(current);
                current = 0;
            }
        }
        if (current > 0) used.Add(current);
        int unused = 1;
        while (used.Contains(unused)) unused++;
        return unused;
    }

    /// <summary>
    /// Which nodes write nothing, or only line breaks. Port of comrak's <c>Blanks</c>.
    /// </summary>
    private sealed class Blanks
    {
        /// <summary>The paragraphs and delimiter nodes that write nothing but line breaks; true when they
        /// write one.</summary>
        private readonly Dictionary<MdNode, bool> _containers = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<MdNode> _leading = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<MdNode> _trailing = new(ReferenceEqualityComparer.Instance);

        public Blanks(MdNode root)
        {
            bool holdsBreaks = false;
            foreach (var node in root.DescendantsPostOrder())
            {
                holdsBreaks |= node.Type is NodeType.SoftBreak or NodeType.LineBreak;
                if (node.Type != NodeType.Paragraph && !node.IsEmphasisDelimiter) continue;
                bool breaks = false, blank = true;
                for (var child = node.FirstChild; child is not null && blank; child = child.Next)
                {
                    if (Breaks(child) is { } childBreaks) breaks |= childBreaks;
                    else blank = false;
                }
                if (blank) _containers[node] = breaks;
            }
            if (!holdsBreaks) return;

            foreach (var block in root.Descendants())
            {
                if (!block.IsBlock || block.FirstChild is not { IsBlock: false }) continue;
                MarkEdge(block, forward: true, _leading);
                MarkEdge(block, forward: false, _trailing);
            }
        }

        private void MarkEdge(MdNode block, bool forward, HashSet<MdNode> edge)
        {
            for (var child = forward ? block.FirstChild : block.LastChild; child is not null; child = forward ? child.Next : child.Prev)
            {
                if (Breaks(child) is not { } breaks)
                {
                    // The run ends inside this child, whose own leading or trailing breaks still count.
                    if (child.IsEmphasisDelimiter) MarkEdge(child, forward, edge);
                    return;
                }
                if (!breaks) continue;
                foreach (var node in child.Descendants())
                    if (node.Type is NodeType.SoftBreak or NodeType.LineBreak) edge.Add(node);
            }
        }

        private bool? Breaks(MdNode node) => node.Type switch
        {
            NodeType.Text => node.Literal.Length == 0 ? false : null,
            NodeType.SoftBreak or NodeType.LineBreak => true,
            _ => _containers.TryGetValue(node, out bool breaks) ? breaks : null,
        };

        public bool IsEmpty(MdNode node) => Breaks(node) == false;

        public bool IsLineBreak(MdNode node) => Breaks(node) == true;

        public bool WritesNothing(MdNode node)
        {
            if (node.Type == NodeType.Paragraph || node.IsEmphasisDelimiter) return _containers.ContainsKey(node);
            for (var child = node.FirstChild; child is not null; child = child.Next)
                if (Breaks(child) is null) return false;
            return true;
        }

        public MdNode? PreviousContent(MdNode node)
        {
            var previous = node.Prev;
            while (previous is not null && IsEmpty(previous)) previous = previous.Prev;
            return previous;
        }

        public MdNode? FollowingContent(MdNode node)
        {
            var next = node.Next;
            while (next is not null && IsEmpty(next)) next = next.Next;
            return next;
        }

        private bool IsEmptyParagraph(MdNode node) => node.Type == NodeType.Paragraph && _containers.ContainsKey(node);

        public MdNode? PreviousBlock(MdNode node)
        {
            var previous = node.Prev;
            while (previous is not null && IsEmptyParagraph(previous)) previous = previous.Prev;
            return previous;
        }

        public MdNode? NextBlock(MdNode node)
        {
            var next = node.Next;
            while (next is not null && IsEmptyParagraph(next)) next = next.Next;
            return next;
        }

        public bool LeadsBlock(MdNode node) => _leading.Contains(node);

        public bool TrailsBlock(MdNode node) => _trailing.Contains(node);

        public bool EdgesEmphasis(MdNode node) => EdgesEmphasis(node, PreviousContent) || EndsEmphasis(node);

        public bool EndsEmphasis(MdNode node) => EdgesEmphasis(node, FollowingContent);

        private bool EdgesEmphasis(MdNode node, Func<MdNode, MdNode?> neighbour)
        {
            for (var inner = node; neighbour(inner) is null;)
            {
                if (inner.Parent is not { IsEmphasisDelimiter: true } parent) return false;
                if (Breaks(parent) is null) return true;
                inner = parent;
            }
            return false;
        }

        public bool LineEnd(MdNode node) =>
            FollowingContent(node) is { } next ? IsLineBreak(next) : node.Parent is { IsBlock: true };
    }
}
