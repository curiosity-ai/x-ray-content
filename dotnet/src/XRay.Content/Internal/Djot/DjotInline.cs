using System.Text;
using XRay.Content.Core;

namespace XRay.Content.Internal.Djot;

/// <summary>
/// Reads the inline markup of one block. Ported from jotdown's `inline.rs` and `lex.rs`: a delimiter is text until
/// its closing one is found, and closing one turns whatever was opened inside it back into text. One pass, with a
/// stack instead of recursion.
/// </summary>
internal sealed class DjotInline
{
    private const int KindCount = 128;

    private readonly string _text;
    private readonly List<DjotEvent> _events;
    private readonly Dictionary<string, string> _links;
    private readonly StringBuilder _pending = new();
    private readonly List<(int Kind, int Event)> _open = [];

    /// <summary>For each kind of delimiter, where its open ones are in <see cref="_open"/>.</summary>
    private readonly Stack<int>?[] _openByKind = new Stack<int>?[KindCount * 2];
    private bool _noClosingParenthesis, _noClosingBracket, _noAttributes;

    private DjotInline(string text, List<DjotEvent> events, Dictionary<string, string> links) =>
        (_text, _events, _links) = (text, events, links);

    internal static void Read(string text, List<DjotEvent> events, Dictionary<string, string> links) =>
        new DjotInline(text, events, links).Run();

    internal static int RunLength(string text, int at)
    {
        int end = at + 1;
        while (end < text.Length && text[end] == text[at]) end++;
        return end - at;
    }

    private void Flush()
    {
        if (_pending.Length == 0) return;
        _events.Add(new DjotEvent(DjotEventKind.Str, _pending.ToString()));
        _pending.Clear();
    }

    private static bool IsSpace(char c) => c is ' ' or '\t' or '\n' or '\r' or '\f';
    private static bool IsPunctuation(char c) => c is > ' ' and < '\x7f' && !char.IsAsciiLetterOrDigit(c);

    private void Run()
    {
        int at = 0, steps = 0;
        while (at < _text.Length)
        {
            Cancel.Every(steps++, 0xFFF);
            char c = _text[at];
            char next = at + 1 < _text.Length ? _text[at + 1] : '\0';
            switch (c)
            {
                case '\n':
                    Flush();
                    _events.Add(new DjotEvent(DjotEventKind.Softbreak));
                    at++;
                    break;

                case '\\' when next != '\0' && (IsSpace(next) || IsPunctuation(next)):
                    at = Escape(at + 1);
                    break;

                case '`':
                    at = Verbatim(at);
                    break;

                case '.':
                {
                    int run = RunLength(_text, at);
                    _pending.Append('…', run / 3).Append('.', run % 3);
                    at += run;
                    break;
                }

                case '-' when next == '}':
                    at = Close('-', at, 2, forced: true);
                    break;

                case '-':
                {
                    int run = RunLength(_text, at);
                    if (at + run < _text.Length && _text[at + run] == '}') run--;
                    at += run;
                    if (run == 1) { _pending.Append('-'); break; }
                    int en = run % 3 == 0 ? 0 : run % 2 == 0 ? run / 2 : run % 3 == 2 ? 1 : 2;
                    _pending.Append('—', (run - 2 * en) / 3).Append('–', en);
                    break;
                }

                case '<' when Autolink(at) is > 0 and var end:
                    at = end;
                    break;

                case '[' when next == '^' && FootnoteLabel(at + 2) is >= 0 and var end:
                    Flush();
                    _events.Add(new DjotEvent(DjotEventKind.FootnoteReference, _text[(at + 2)..end]));
                    at = end + 1;
                    break;

                case '!' when next == '[':
                    Open('!', "![");
                    at += 2;
                    break;

                case '[':
                    Open('[', "[");
                    at++;
                    break;

                case ']':
                    at = CloseBracket(at);
                    break;

                case '{' when next is '*' or '_' or '^' or '~' or '=' or '-' or '+' or '\'' or '"':
                    if (next is '\'' or '"') Quote(next, at, 2, forcedOpen: true);
                    else if (at + 2 < _text.Length) Open(Forced(next), _text.Substring(at, 2));
                    else _pending.Append(_text, at, 2);
                    at += 2;
                    break;

                case '{' when AttributesAt(at) is > 0 and var length:
                    at += length;
                    break;

                case '*' or '_' or '^' or '~' or '=' or '+' when next == '}':
                    at = Close(c, at, 2, forced: true);
                    break;

                case '*' or '_' or '^' or '~':
                    at = Close(c, at, 1, forced: false);
                    break;

                case '\'' or '"':
                {
                    int width = next == '}' ? 2 : 1;
                    Quote(c, at, width, forcedOpen: false);
                    at = AfterAttributes(at + width);
                    break;
                }

                default:
                    _pending.Append(c);
                    at++;
                    break;
            }
        }
        Flush();
    }

    private static int Forced(char delimiter) => delimiter + KindCount;

    private int Escape(int at)
    {
        int end = at;
        while (end < _text.Length && _text[end] is ' ' or '\t') end++;
        if (end < _text.Length && _text[end] == '\n')
        {
            Flush();
            _events.Add(new DjotEvent(DjotEventKind.Hardbreak));
            return end + 1;
        }
        _pending.Append(_text[at] == ' ' ? '\u00A0' : _text[at]);
        return at + 1;
    }

    // ── Delimiters ───────────────────────────────────────────────────────────

    /// <summary>Remember a delimiter that may turn out to open something. It is text until it does.</summary>
    private void Open(int kind, string text)
    {
        Flush();
        (_openByKind[kind] ??= new Stack<int>()).Push(_open.Count);
        _open.Add((kind, _events.Count));
        _events.Add(new DjotEvent(DjotEventKind.Str, text));
    }

    /// <summary>The event of the nearest open delimiter of a kind, or -1.</summary>
    private int Nearest(int kind) => _openByKind[kind] is { Count: > 0 } open ? _open[open.Peek()].Event : -1;

    /// <summary>Close the nearest delimiter of a kind; those opened after it stay text.</summary>
    private void Release(int kind)
    {
        int keep = _openByKind[kind]!.Peek();
        while (_open.Count > keep)
        {
            _openByKind[_open[^1].Kind]!.Pop();
            _open.RemoveAt(_open.Count - 1);
        }
    }

    private bool SpaceBefore(int at) => at > 0 && IsSpace(_text[at - 1]);
    private bool SpaceAfter(int at) => at >= _text.Length || IsSpace(_text[at]);

    private int Close(char delimiter, int at, int width, bool forced)
    {
        Flush();
        int kind = forced ? Forced(delimiter) : delimiter;
        int opener = Nearest(kind);
        if (opener >= 0 && opener < _events.Count - 1 && (forced || !SpaceBefore(at)))
        {
            Release(kind);
            (DjotEventKind Start, DjotEventKind End)? span = delimiter switch
            {
                '*' => (DjotEventKind.StartStrong, DjotEventKind.EndStrong),
                '_' => (DjotEventKind.StartEmphasis, DjotEventKind.EndEmphasis),
                '-' => (DjotEventKind.StartDelete, DjotEventKind.EndDelete),
                _ => null,
            };
            _events[opener] = span is { } s ? new DjotEvent(s.Start) : new DjotEvent(DjotEventKind.Str);
            if (span is { } e) _events.Add(new DjotEvent(e.End));
            return AfterAttributes(at + width);
        }
        if (!forced && !SpaceAfter(at + width)) Open(kind, _text.Substring(at, width));
        else _pending.Append(_text, at, width);
        return at + width;
    }

    private void Quote(char quote, int at, int width, bool forcedOpen)
    {
        bool textBefore = _pending.Length > 0;
        Flush();
        (string left, string right) = quote == '\'' ? ("‘", "’") : ("“", "”");
        int opener = forcedOpen ? -1 : Nearest(quote);
        if (opener >= 0 && opener < _events.Count - 1 && !SpaceBefore(at))
        {
            Release(quote);
            _events[opener] = new DjotEvent(DjotEventKind.Str, left);
            _events.Add(new DjotEvent(DjotEventKind.Str, right));
            return;
        }
        textBefore |= _events.Count > 0 && _events[^1].Kind == DjotEventKind.Str && IsDelimiterText(_events[^1].Text);
        bool closing = !forcedOpen && width == 2;
        if (!closing && !SpaceAfter(at + width) && (quote == '"' || SpaceBefore(at) || at == 0 || !textBefore))
            Open(quote, quote == '\'' ? right : left);
        else _events.Add(new DjotEvent(DjotEventKind.Str, forcedOpen ? left : right));
    }

    private static bool IsDelimiterText(string text) => text is not ("‘" or "’" or "“" or "”" or "");

    // ── Links and spans ──────────────────────────────────────────────────────

    private int CloseBracket(int at)
    {
        int image = Nearest('!'), link = Nearest('[');
        int opener = Math.Max(image, link);
        if (opener < 0)
        {
            _pending.Append(']');
            return at + 1;
        }
        int kind = image > link ? '!' : '[';
        Flush();
        Release(kind);
        char next = at + 1 < _text.Length ? _text[at + 1] : '\0';

        if (next is '(' or '[' && ClosingOf(next, at + 2) is >= 0 and var end)
        {
            string target = _text[(at + 2)..end];
            if (next == '(') target = target.Replace("\n", "");
            else
            {
                target = target.Length == 0 ? LabelText(opener + 1) : target.Replace('\n', ' ');
                if (_links.TryGetValue(target, out var url)) target = url;
            }
            _events[opener] = new DjotEvent(kind == '!' ? DjotEventKind.StartImage : DjotEventKind.StartLink, Url: target);
            _events.Add(new DjotEvent(kind == '!' ? DjotEventKind.EndImage : DjotEventKind.EndLink, Url: target));
            return AfterAttributes(end + 1);
        }

        // `[text]{.class}` is the text; brackets followed by nothing are brackets.
        int length = next == '{' ? AttributesAt(at + 1) : 0;
        if (length == 0) _pending.Append(']');
        else _events[opener] = new DjotEvent(DjotEventKind.Str, kind == '!' ? "!" : "");
        return AfterAttributes(at + 1);
    }

    private string LabelText(int from)
    {
        var label = new StringBuilder();
        for (int i = from; i < _events.Count; i++)
            label.Append(_events[i].Kind switch { DjotEventKind.Str => _events[i].Text, DjotEventKind.Softbreak or DjotEventKind.Hardbreak => " ", _ => "" });
        return label.ToString();
    }

    /// <summary>Where a target ends. Once there is no closing delimiter ahead there is none further on either.</summary>
    private int ClosingOf(char open, int at)
    {
        ref bool none = ref open == '(' ? ref _noClosingParenthesis : ref _noClosingBracket;
        if (none) return -1;
        char close = open == '(' ? ')' : ']';
        for (int i = at; i < _text.Length; i++)
        {
            if (_text[i] == '\\') i++;
            else if (_text[i] == close) return i;
        }
        none = true;
        return -1;
    }

    private int FootnoteLabel(int at)
    {
        int end = _text.AsSpan(at).IndexOfAny('[', ']', '\n');
        return end >= 0 && _text[at + end] == ']' ? at + end : -1;
    }

    private int Autolink(int at)
    {
        int length = _text.AsSpan(at + 1).IndexOfAny("<> \t\r\n\f");
        if (length < 0 || _text[at + 1 + length] != '>') return 0;
        string url = _text.Substring(at + 1, length);
        if (url.AsSpan().IndexOfAny(':', '@') < 0) return 0;
        Flush();
        _events.Add(new DjotEvent(DjotEventKind.StartLink, Url: url));
        _events.Add(new DjotEvent(DjotEventKind.Str, url));
        _events.Add(new DjotEvent(DjotEventKind.EndLink, Url: url));
        return at + length + 2;
    }

    /// <summary>
    /// The length of the attributes at a brace, or 0. A block that runs to the end unclosed is looked for once: the
    /// next brace would run to the end as well.
    /// </summary>
    private int AttributesAt(int at)
    {
        if (_noAttributes) return 0;
        int length = DjotAttributes.Length(_text, at, _text.Length);
        if (length == 0 && _text.IndexOf('}', at) < 0) _noAttributes = true;
        return length;
    }

    private int AfterAttributes(int at)
    {
        while (at < _text.Length && _text[at] == '{' && AttributesAt(at) is > 0 and var length) at += length;
        return at;
    }

    // ── Code and math ────────────────────────────────────────────────────────

    private int Verbatim(int at)
    {
        int fence = RunLength(_text, at), from = at + fence, end = from, after = _text.Length;
        while (end < _text.Length)
        {
            if (_text[end] != '`') { end++; continue; }
            int run = RunLength(_text, end);
            if (run == fence) { after = end + run; break; }
            end += run;
        }

        // `$` before the code makes it an equation, `$$` a displayed one.
        int dollars = 0;
        while (dollars < 2 && at - dollars > 0 && _pending.Length > dollars && _text[at - dollars - 1] == '$'
            && (at - dollars < 2 || _text[at - dollars - 2] != '\\')) dollars++;
        _pending.Length -= dollars;
        Flush();

        // Code that starts or ends with a backtick is set apart from its fence by space, which is not part of it.
        int start = from;
        while (start < end && IsSpace(_text[start])) start++;
        if (start == end || _text[start] != '`') start = from;
        int stop = end;
        while (stop > start && IsSpace(_text[stop - 1])) stop--;
        if (stop == start || _text[stop - 1] != '`') stop = end;
        string code = _text[start..stop];

        bool raw = false;
        if (after + 2 < _text.Length && _text[after] == '{' && _text[after + 1] == '=')
        {
            int length = _text.AsSpan(after + 2).IndexOfAny("{} \t\r\n\f");
            if (length > 0 && _text[after + 2 + length] == '}')
            {
                raw = true;
                after += length + 3;
            }
        }
        (DjotEventKind Start, DjotEventKind End) kind = dollars > 0
            ? (DjotEventKind.StartMath, DjotEventKind.EndMath) : (DjotEventKind.StartVerbatim, DjotEventKind.EndVerbatim);
        if (!raw) _events.Add(new DjotEvent(kind.Start, Flag: dollars == 2));
        if (code.Length > 0) _events.Add(new DjotEvent(DjotEventKind.Str, code));
        if (!raw) _events.Add(new DjotEvent(kind.End, Flag: dollars == 2));
        return raw ? after : AfterAttributes(after);
    }
}
