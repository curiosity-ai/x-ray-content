using System.Text;
using XRay.Content.Core;

namespace XRay.Content.Internal.Djot;

/// <summary>
/// A Djot parser producing the flat event stream of the Rust <c>jotdown</c> crate (0.10), which
/// <c>crates/xberg/src/extractors/djot_format/</c> reads. This class finds the blocks (jotdown's `block.rs`);
/// <see cref="DjotInline"/> reads the markup inside them. Attributes are recognised and dropped, except an
/// identifier in front of a heading, which references to the heading use.
/// </summary>
internal sealed class DjotParser
{
    /// <summary>How deep blocks nest before the rest of a branch reads as one paragraph.</summary>
    private const int MaxDepth = 64;

    private enum BlockKind { Blank, Paragraph, Heading, ThematicBreak, Attributes, Code, Div, Definition, Footnote, Quote, Item, Table }

    /// <summary>Marker is the bullet or the numbering ('1', 'a', 'A', 'i', 'I'); Style is '.', ')' or '('.</summary>
    private readonly record struct ItemType(char Marker, char Style = '\0', long Number = 0)
    {
        internal bool IsOrdered => Style != '\0';
        internal bool IsDescription => Marker == ':';
    }

    private record struct Block(BlockKind Kind, int Start, int End, int Indent = 0, int Length = 0, string Spec = "", ItemType Item = default)
    {
        internal int LineCount = 1;
        internal bool Closed, LastBlank, Caption;
        internal int NestedFence;
        internal char NestedFenceChar;
    }

    private readonly string _source;
    private readonly List<DjotEvent> _events = [];
    private readonly Dictionary<string, string> _links = new(StringComparer.Ordinal);
    private readonly HashSet<string> _headingIds = new(StringComparer.Ordinal);
    private string? _pendingId;

    private DjotParser(string source) => _source = source;

    public static List<DjotEvent> Parse(string input)
    {
        var parser = new DjotParser(input.Replace("\r\n", "\n"));
        var lines = new List<Range>();
        for (int at = 0; at < parser._source.Length;)
        {
            Cancel.Every(lines.Count, 0xFFF);
            int newline = parser._source.IndexOf('\n', at);
            int end = newline < 0 ? parser._source.Length : newline + 1;
            lines.Add(at..end);
            at = end;
        }
        parser.ParseBlocks(lines.ToArray(), 0);
        return parser.ReadInlines();
    }

    /// <summary>References may come before what they name, so markup is read once every block is known.</summary>
    private List<DjotEvent> ReadInlines()
    {
        var output = new List<DjotEvent>(_events.Count);
        int i = 0;
        foreach (var e in _events)
        {
            Cancel.Every(i++, 0xFF);
            if (e.Kind == DjotEventKind.Inline) DjotInline.Read(e.Text, output, _links);
            else output.Add(e);
        }
        return output;
    }

    private void Add(DjotEventKind kind, string text = "", byte level = 0, bool flag = false) =>
        _events.Add(new DjotEvent(kind, text, level, flag));

    private static bool IsSpace(char c) => c is ' ' or '\t' or '\n' or '\r' or '\f';

    private Range Trim(Range line, bool start = true, bool end = true)
    {
        int from = line.Start.Value, to = line.End.Value;
        if (start) while (from < to && IsSpace(_source[from])) from++;
        if (end) while (to > from && IsSpace(_source[to - 1])) to--;
        return from..to;
    }

    private static bool IsEmpty(Range line) => line.Start.Value >= line.End.Value;

    // ── Blocks ───────────────────────────────────────────────────────────────

    private void ParseBlocks(Span<Range> lines, int depth)
    {
        if (depth > MaxDepth)
        {
            var text = new StringBuilder();
            foreach (var line in lines) text.Append(_source.AsSpan(line));
            Add(DjotEventKind.StartParagraph);
            Add(DjotEventKind.Str, text.ToString());
            Add(DjotEventKind.EndParagraph);
            return;
        }

        ItemType? list = null;
        while (lines.Length > 0)
        {
            Cancel.ThrowIfRequested();
            var block = Measure(lines);
            var own = lines[..block.LineCount];
            lines = lines[block.LineCount..];

            // The blank lines of a list are inside its items, so anything but an item that continues it ends it.
            if (list is { } open && (block.Kind != BlockKind.Item || !Continues(open, block.Item)))
            {
                EndList(open);
                list = null;
            }
            else if (list is not null) list = block.Item;
            if (block.Kind == BlockKind.Item && list is null)
            {
                list = block.Item;
                if (!block.Item.IsDescription) Add(DjotEventKind.StartList, flag: block.Item.IsOrdered);
            }
            Emit(block, own, depth);
            if (block.Kind != BlockKind.Attributes) _pendingId = null;
        }
        if (list is { } last) EndList(last);
    }

    private void EndList(ItemType list)
    {
        if (!list.IsDescription) Add(DjotEventKind.EndList, flag: list.IsOrdered);
    }

    /// <summary>
    /// Whether an item goes on with the list. A letter that is also a roman digit is read as roman unless its
    /// neighbour makes it the next letter.
    /// </summary>
    private static bool Continues(ItemType previous, ItemType next)
    {
        if (previous.Style != next.Style) return false;
        if (previous.Marker == next.Marker) return true;
        if (!previous.IsOrdered) return false;
        return AsLetter(previous) is { } before && before.Marker == next.Marker && before.Number + 1 == next.Number
            || AsLetter(next) is { } after && previous.Marker == after.Marker && previous.Number + 1 == after.Number;
    }

    private static ItemType? AsLetter(ItemType item)
    {
        if (item.Marker is not ('i' or 'I')) return null;
        int letter = item.Number switch { 1 => 'i', 5 => 'v', 10 => 'x', 50 => 'l', 100 => 'c', 500 => 'd', 1000 => 'm', _ => 0 };
        return letter == 0 ? null : new ItemType(item.Marker == 'i' ? 'a' : 'A', item.Style, letter - 'a' + 1);
    }

    private void Emit(Block block, Span<Range> lines, int depth)
    {
        int contentStart = block.End;
        switch (block.Kind)
        {
            case BlockKind.Paragraph:
                Leaf(DjotEventKind.StartParagraph, DjotEventKind.EndParagraph, lines);
                break;

            case BlockKind.Attributes:
                _pendingId = DjotAttributes.Identifier(_source.AsSpan(lines[0])) ?? _pendingId;
                break;

            case BlockKind.Heading:
            {
                lines[0] = contentStart..lines[0].End;
                foreach (ref var line in lines[1..])
                {
                    var rest = Trim(line, end: false);
                    int from = rest.Start.Value, hash = from;
                    while (hash < rest.End.Value && _source[hash] == '#') hash++;
                    if (hash > from || !IsEmpty(rest)) line = hash < rest.End.Value && IsSpace(_source[hash]) ? Trim(hash..rest.End.Value, end: false) : rest;
                }
                string text = Leaf(DjotEventKind.StartHeading, DjotEventKind.EndHeading, lines, (byte)Math.Min(block.Length, 255));
                RegisterHeading(text);
                break;
            }

            case BlockKind.Code:
            {
                var text = new StringBuilder();
                foreach (var line in lines[1..(block.Closed ? ^1 : ^0)]) text.Append(_source.AsSpan(Outdent(line, block.Indent)));
                bool raw = block.Spec.StartsWith('=');
                Add(raw ? DjotEventKind.StartRawBlock : DjotEventKind.StartCodeBlock, raw ? block.Spec[1..] : block.Spec);
                if (text.Length > 0) Add(DjotEventKind.Str, text.ToString());
                Add(raw ? DjotEventKind.EndRawBlock : DjotEventKind.EndCodeBlock);
                break;
            }

            case BlockKind.Div:
            {
                var inner = lines[1..(block.Closed ? ^1 : ^0)];
                foreach (ref var line in inner) line = Outdent(line, block.Indent);
                Add(DjotEventKind.StartDiv, block.Spec);
                ParseBlocks(inner, depth + 1);
                Add(DjotEventKind.EndDiv, block.Spec);
                break;
            }

            case BlockKind.Definition:
            {
                lines[0] = contentStart..lines[0].End;
                var url = new StringBuilder();
                foreach (var line in lines) url.Append(_source.AsSpan(Trim(line)));
                _links[block.Spec] = url.ToString();
                break;
            }

            case BlockKind.Footnote:
                Indented(lines, contentStart);
                Add(DjotEventKind.StartFootnote, block.Spec);
                ParseBlocks(lines, depth + 1);
                Add(DjotEventKind.EndFootnote, block.Spec);
                break;

            case BlockKind.Quote:
                foreach (ref var line in lines)
                {
                    var trimmed = Trim(line, end: false);
                    int at = trimmed.Start.Value;
                    if (at < trimmed.End.Value && _source[at] == '>' && (at + 1 == trimmed.End.Value || IsSpace(_source[at + 1])))
                        line = (at + 1 < trimmed.End.Value && _source[at + 1] != '\n' ? at + 2 : at + 1)..line.End;
                }
                Add(DjotEventKind.StartBlockquote);
                ParseBlocks(lines, depth + 1);
                Add(DjotEventKind.EndBlockquote);
                break;

            case BlockKind.Item:
                Indented(lines, contentStart);
                if (!block.Item.IsDescription)
                {
                    Add(DjotEventKind.StartListItem);
                    ParseBlocks(lines, depth + 1);
                    Add(DjotEventKind.EndListItem);
                    break;
                }
                // The first paragraph is the term, what follows describes it.
                if (Measure(lines) is { Kind: BlockKind.Paragraph } term)
                {
                    Leaf(DjotEventKind.StartTerm, DjotEventKind.EndTerm, lines[..term.LineCount]);
                    lines = lines[term.LineCount..];
                }
                Add(DjotEventKind.StartDetails);
                ParseBlocks(lines, depth + 1);
                Add(DjotEventKind.EndDetails);
                break;

            case BlockKind.Table:
                ParseTable(lines);
                break;
        }
    }

    /// <summary>Take the marker off the first line, and up to as much indentation off the others.</summary>
    private void Indented(Span<Range> lines, int contentStart)
    {
        int width = contentStart - lines[0].Start.Value;
        lines[0] = contentStart..lines[0].End;
        foreach (ref var line in lines[1..]) line = Outdent(line, width);
    }

    private Range Outdent(Range line, int width)
    {
        int from = line.Start.Value;
        while (width-- > 0 && from < line.End.Value && _source[from] != '\n' && IsSpace(_source[from])) from++;
        return from..line.End;
    }

    private string Leaf(DjotEventKind start, DjotEventKind end, ReadOnlySpan<Range> lines, byte level = 0)
    {
        var text = new StringBuilder();
        for (int i = 0; i < lines.Length; i++) text.Append(_source.AsSpan(Trim(lines[i], end: i == lines.Length - 1)));
        string content = text.ToString();
        Add(start, level: level);
        if (content.Length > 0) Add(DjotEventKind.Inline, content);
        Add(end, level: level);
        return content;
    }

    /// <summary>A heading is what a reference with its text points at, unless a definition says otherwise.</summary>
    private void RegisterHeading(string source)
    {
        var events = new List<DjotEvent>();
        DjotInline.Read(source, events, _links);
        var text = new StringBuilder();
        foreach (var e in events) text.Append(e.Kind switch { DjotEventKind.Str => e.Text, DjotEventKind.Softbreak => " ", _ => "" });

        var id = new StringBuilder();
        bool space = true;
        foreach (char c in text.ToString())
        {
            if (IsSpace(c))
            {
                if (!space) id.Append('-');
                space = true;
            }
            else if (!char.IsAscii(c) || !char.IsPunctuation(c) && !char.IsSymbol(c) || c is '-' or '_')
            {
                id.Append(c);
                space = false;
            }
        }
        string unique = _pendingId ?? id.ToString().TrimEnd('-');
        if (_pendingId is null && (unique.Length == 0 || !_headingIds.Add(unique)))
        {
            string stem = unique.Length == 0 ? "s" : unique;
            for (int n = _headingCounts.GetValueOrDefault(stem) + 1; ; n++)
            {
                unique = $"{stem}-{n}";
                if (!_headingIds.Add(unique)) continue;
                _headingCounts[stem] = n;
                break;
            }
        }
        _links.TryAdd(text.ToString(), "#" + unique);
    }

    private readonly Dictionary<string, int> _headingCounts = new(StringComparer.Ordinal);

    private void ParseTable(ReadOnlySpan<Range> lines)
    {
        Add(DjotEventKind.StartTable);
        int caption = lines.Length;
        for (int i = 0; i < lines.Length; i++)
        {
            var line = Trim(lines[i], end: false);
            if (IsEmpty(line) || _source[line.Start.Value] != '^') continue;
            caption = i;
            var text = lines[i..].ToArray();
            text[0] = Math.Min(line.Start.Value + 2, line.End.Value)..line.End;
            Leaf(DjotEventKind.StartCaption, DjotEventKind.EndCaption, text);
            break;
        }

        foreach (var line in lines[..caption])
        {
            Cancel.ThrowIfRequested();
            var row = Trim(line);
            if (IsEmpty(row)) break;
            var cells = SplitRow(_source[(row.Start.Value + 1)..row.End.Value]);
            if (cells.Count > 0 && cells.TrueForAll(IsSeparator)) continue;
            Add(DjotEventKind.StartTableRow);
            foreach (string cell in cells)
            {
                Add(DjotEventKind.StartTableCell);
                if (cell.Length > 0) Add(DjotEventKind.Inline, cell);
                Add(DjotEventKind.EndTableCell);
            }
            Add(DjotEventKind.EndTableRow);
        }
        Add(DjotEventKind.EndTable);
    }

    private static bool IsSeparator(string cell)
    {
        var dashes = cell.AsSpan();
        if (dashes.StartsWith(":")) dashes = dashes[1..];
        if (dashes.EndsWith(":")) dashes = dashes[..^1];
        return dashes.Length > 0 && dashes.IndexOfAnyExcept('-') < 0;
    }

    /// <summary>The cells of a row: a pipe that is escaped or inside code does not end one.</summary>
    private static List<string> SplitRow(string row)
    {
        var cells = new List<string>();
        int start = 0, fence = 0;
        for (int i = 0; i < row.Length; i++)
        {
            char c = row[i];
            if (c == '`')
            {
                int run = DjotInline.RunLength(row, i);
                fence = fence == 0 ? run : fence == run ? 0 : fence;
                i += run - 1;
            }
            else if (fence > 0) continue;
            else if (c == '\\') i++;
            else if (c == '|')
            {
                cells.Add(row[start..i].Trim());
                start = i + 1;
            }
        }
        return cells;
    }

    // ── Which block a line starts, and how far it goes ───────────────────────

    private Block Measure(ReadOnlySpan<Range> lines)
    {
        var block = Identify(lines[0]);
        int next = 1;
        while (next < lines.Length && GoesOn(ref block, lines[next]))
        {
            Cancel.Every(next, 0xFFF);
            next++;
        }
        // Blank lines are looked past for the caption of a table; without one they are not part of it.
        if (block is { Kind: BlockKind.Table, Caption: false })
            while (next > 1 && IsEmpty(Trim(lines[next - 1]))) next--;
        block.LineCount = next;
        return block;
    }

    private Block Identify(Range line)
    {
        var trimmed = Trim(line);
        int at = trimmed.Start.Value, end = trimmed.End.Value;
        if (at >= end) return new Block(BlockKind.Blank, at, at);
        int indent = at - line.Start.Value;
        char c = _source[at];
        bool SpaceAt(int i) => i >= end || IsSpace(_source[i]);

        switch (c)
        {
            case '#':
            {
                int hash = at;
                while (hash < end && _source[hash] == '#') hash++;
                if (SpaceAt(hash)) return new Block(BlockKind.Heading, at, hash, indent, hash - at);
                break;
            }
            case '>' when SpaceAt(at + 1):
                return new Block(BlockKind.Quote, at, at + 1, indent);
            case '{' when DjotAttributes.Length(_source, at, end) == end - at:
                return new Block(BlockKind.Attributes, at, end, indent);
            case '|' when end - at >= 2 && _source[end - 1] == '|' && _source[end - 2] != '\\':
                return new Block(BlockKind.Table, at, at, indent);
            case '[':
            {
                int close = _source.IndexOf(']', at, end - at);
                if (close < 0 || close + 1 >= end || _source[close + 1] != ':') break;
                bool footnote = _source[at + 1] == '^';
                return new Block(footnote ? BlockKind.Footnote : BlockKind.Definition, at, close + 2, indent,
                    Spec: _source[(at + (footnote ? 2 : 1))..close]);
            }
            case '-' or '*' when IsThematicBreak(at, end):
                return new Block(BlockKind.ThematicBreak, at, end, indent);
            case '-' or '*' or '+' when at + 1 >= end || _source[at + 1] == ' ':
            {
                bool task = at + 4 < end && _source[at + 2] == '[' && _source[at + 3] is 'x' or 'X' or ' ' && _source[at + 4] == ']' && SpaceAt(at + 5);
                return new Block(BlockKind.Item, at, at + (task ? 5 : 1), indent, Item: new ItemType(task ? c switch { '-' => 'd', '*' => 's', _ => 'p' } : c));
            }
            case ':' when SpaceAt(at + 1):
                return new Block(BlockKind.Item, at, at + 1, indent, Item: new ItemType(':'));
            case '`' or '~' or ':':
            {
                int fence = at;
                while (fence < end && _source[fence] == c) fence++;
                string spec = _source[fence..end].Trim();
                bool valid = c == ':' ? spec.All(DjotAttributes.IsName) : !spec.Any(ch => IsSpace(ch) || ch == '`');
                if (!valid || fence - at < 3) break;
                return new Block(c == ':' ? BlockKind.Div : BlockKind.Code, at, line.End.Value, indent, fence - at, spec, new ItemType(c));
            }
            default:
                if (OrderedMarker(at, end) is ({ } item, var length)) return new Block(BlockKind.Item, at, at + length, indent, Item: item);
                break;
        }
        return new Block(BlockKind.Paragraph, at, at, indent);
    }

    private bool IsThematicBreak(int at, int end)
    {
        int marks = 0;
        for (; at < end; at++)
        {
            if (_source[at] is '-' or '*') marks++;
            else if (!IsSpace(_source[at])) return false;
        }
        return marks >= 3;
    }

    private (ItemType? Item, int Length) OrderedMarker(int start, int end)
    {
        int at = start;
        bool paren = _source[at] == '(';
        if (paren && ++at >= end) return default;
        const string roman = "ivxlcdm";
        char first = _source[at];
        char numbering = char.IsAsciiDigit(first) ? '1' : roman.Contains(first) ? 'i' : roman.Contains((char)(first | 0x20)) && char.IsAsciiLetterUpper(first) ? 'I'
            : char.IsAsciiLetterLower(first) ? 'a' : char.IsAsciiLetterUpper(first) ? 'A' : '\0';
        if (numbering == '\0') return default;
        int number = at, most = numbering switch { '1' => 18, 'i' or 'I' => 13, _ => 1 };
        while (at < end && at - number < most && numbering switch
        {
            '1' => char.IsAsciiDigit(_source[at]),
            'i' => roman.Contains(_source[at]),
            'I' => char.IsAsciiLetterUpper(_source[at]) && roman.Contains((char)(_source[at] | 0x20)),
            _ => true,
        }) at++;
        if (at >= end || !(paren ? _source[at] == ')' : _source[at] is ')' or '.')) return default;
        if (at + 1 < end && !IsSpace(_source[at + 1])) return default;

        long value = 0;
        if (numbering == '1') value = long.Parse(_source.AsSpan(number, at - number), System.Globalization.CultureInfo.InvariantCulture);
        else if (numbering is 'a' or 'A') value = (first | 0x20) - 'a' + 1;
        else
        {
            int previous = 0;
            for (int i = at - 1; i >= number; i--)
            {
                int digit = (char)(_source[i] | 0x20) switch { 'i' => 1, 'v' => 5, 'x' => 10, 'l' => 50, 'c' => 100, 'd' => 500, _ => 1000 };
                value += digit < previous ? -digit : digit;
                previous = digit;
            }
        }
        return (new ItemType(numbering, paren ? '(' : _source[at], value), at + 1 - start);
    }

    private bool GoesOn(ref Block block, Range line)
    {
        var trimmed = Trim(line);
        bool blank = IsEmpty(trimmed);
        switch (block.Kind)
        {
            case BlockKind.Paragraph:
                return !blank;
            case BlockKind.Quote:
                return Identify(line).Kind is BlockKind.Quote or BlockKind.Paragraph;
            case BlockKind.Heading:
                return Identify(line) is var next && (next.Kind == BlockKind.Paragraph || next.Kind == BlockKind.Heading && next.Length == block.Length);
            case BlockKind.Definition:
                return !blank && _source[line.Start.Value] == ' ';
            case BlockKind.Item or BlockKind.Footnote:
            {
                bool lazy = !blank && !block.LastBlank && Identify(line).Kind == BlockKind.Paragraph;
                block.LastBlank = blank;
                return blank || trimmed.Start.Value - line.Start.Value > block.Indent || lazy;
            }
            case BlockKind.Table:
                if (block.Caption) return !blank;
                if (blank) return block.LastBlank = true;
                if (_source[trimmed.Start.Value] == '^' && trimmed.End.Value - trimmed.Start.Value > 1 && _source[trimmed.Start.Value + 1] == ' ')
                    return block.Caption = true;
                return !block.LastBlank && Identify(line).Kind == BlockKind.Table;
            case BlockKind.Code or BlockKind.Div:
            {
                if (block.Closed) return false;
                var other = Identify(line);
                if (other.Kind is not (BlockKind.Code or BlockKind.Div)) return true;
                char fence = other.Item.Marker;
                if (block.NestedFence > 0)
                {
                    if (fence == block.NestedFenceChar && other.Length >= block.NestedFence && other.Spec.Length == 0) block.NestedFence = 0;
                }
                else if (fence == block.Item.Marker) block.Closed = other.Length >= block.Length && other.Spec.Length == 0;
                else if (block.Kind == BlockKind.Div) (block.NestedFence, block.NestedFenceChar) = (other.Length, fence);
                return true;
            }
            default:
                return false;
        }
    }
}
