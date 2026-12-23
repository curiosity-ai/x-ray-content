namespace XRay.Content.Internal.Web;

internal enum HtmlTokenKind { End, Text, StartTag, EndTag, Doctype, Markup, RawText, CData }

/// <summary>An attribute: its name in lower case, and where its value stands in the page, references and all.</summary>
internal readonly record struct HtmlAttribute(string Name, int Start, int Length);

/// <summary>
/// Cuts a page into tags and text as the HTML standard's tokenizer does (13.2.5). The content of an element such as
/// <c>style</c> or <c>title</c>, in which tags mean nothing, comes as one <see cref="HtmlTokenKind.RawText"/>.
/// </summary>
internal sealed class HtmlTokens(string html)
{
    private int _at;
    private string? _raw;

    public HtmlTokenKind Kind { get; private set; }
    /// <summary>Where the token starts and ends in the page.</summary>
    public int Start { get; private set; }
    public int End { get; private set; }
    /// <summary>The element of a tag, or the one raw text stands in, in lower case.</summary>
    public string Name { get; private set; } = "";
    public bool SelfClosing { get; private set; }
    /// <summary>The attributes of a start tag, the first of each name.</summary>
    public List<HtmlAttribute> Attributes { get; } = [];

    public ReadOnlySpan<char> Raw => html.AsSpan(Start, End - Start);

    public string Value(HtmlAttribute attribute) => Html.HtmlReferences.Attribute(html.Substring(attribute.Start, attribute.Length));

    public string? Value(string name)
    {
        foreach (var attribute in Attributes)
            if (attribute.Name == name) return Value(attribute);
        return null;
    }

    public bool Read()
    {
        Start = _at;
        if (_raw is { } element)
        {
            _raw = null;
            int close = element == "plaintext" ? html.Length : EndOf(element);
            if (close > _at) return Set(HtmlTokenKind.RawText, close);
        }
        if (_at >= html.Length) return Set(HtmlTokenKind.End, html.Length) && false;
        int open = _at;
        while (true)
        {
            open = html.IndexOf('<', open);
            if (open < 0) return Set(HtmlTokenKind.Text, html.Length);
            char next = open + 1 < html.Length ? html[open + 1] : ' ';
            if (char.IsAsciiLetter(next) || next is '!' or '?' || next == '/' && open + 2 < html.Length) break;
            open++;
        }
        if (open > _at) return Set(HtmlTokenKind.Text, open);
        return html[_at + 1] switch
        {
            '!' => Declaration(),
            '?' => Set(HtmlTokenKind.Markup, After(">", _at + 1)),
            '/' when !char.IsAsciiLetter(html[_at + 2]) => Set(HtmlTokenKind.Markup, After(">", _at + 2)),
            '/' => Tag(_at + 2, HtmlTokenKind.EndTag),
            _ => Tag(_at + 1, HtmlTokenKind.StartTag),
        };
    }

    private bool Set(HtmlTokenKind kind, int end)
    {
        (Kind, End, _at) = (kind, end, end);
        return true;
    }

    private int After(string mark, int from)
    {
        int at = from >= html.Length ? -1 : html.IndexOf(mark, from, StringComparison.Ordinal);
        return at < 0 ? html.Length : at + mark.Length;
    }

    private bool Declaration()
    {
        var rest = html.AsSpan(_at);
        if (rest.StartsWith("<!-->")) return Set(HtmlTokenKind.Markup, _at + 5);
        if (rest.StartsWith("<!--->")) return Set(HtmlTokenKind.Markup, _at + 6);
        if (rest.StartsWith("<!--"))
        {
            // "--!>" ends one too.
            for (int at = _at + 4; ; at++)
            {
                at = html.IndexOf("--", at, StringComparison.Ordinal);
                if (at < 0) return Set(HtmlTokenKind.Markup, html.Length);
                if (html.AsSpan(at + 2).StartsWith(">")) return Set(HtmlTokenKind.Markup, at + 3);
                if (html.AsSpan(at + 2).StartsWith("!>")) return Set(HtmlTokenKind.Markup, at + 4);
            }
        }
        if (rest.StartsWith("<![CDATA[")) return Set(HtmlTokenKind.CData, After("]]>", _at));
        return Set(rest.StartsWith("<!doctype", StringComparison.OrdinalIgnoreCase) ? HtmlTokenKind.Doctype : HtmlTokenKind.Markup, After(">", _at));
    }

    private bool Tag(int at, HtmlTokenKind kind)
    {
        int start = at;
        while (at < html.Length && !IsSpace(html[at]) && html[at] is not ('/' or '>')) at++;
        Name = html[start..at].ToLowerInvariant();
        Attributes.Clear();
        while (true)
        {
            int gap = at;
            while (at < html.Length && (IsSpace(html[at]) || html[at] == '/')) at++;
            SelfClosing = at > gap && html[at - 1] == '/';
            // A tag the page ends in is no tag.
            if (at >= html.Length) return Set(HtmlTokenKind.Markup, html.Length);
            if (html[at] == '>') break;
            int name = at++;
            while (at < html.Length && !IsSpace(html[at]) && html[at] is not ('/' or '>' or '=')) at++;
            string attribute = html[name..at].ToLowerInvariant();
            int after = at;
            while (after < html.Length && IsSpace(html[after])) after++;
            int from = 0, length = 0;
            if (after < html.Length && html[after] == '=')
            {
                at = after + 1;
                while (at < html.Length && IsSpace(html[at])) at++;
                if (at < html.Length && html[at] is '"' or '\'')
                {
                    from = at + 1;
                    int end = html.IndexOf(html[at], from);
                    if (end < 0) return Set(HtmlTokenKind.Markup, html.Length);
                    length = end - from;
                    at = end + 1;
                }
                else
                {
                    from = at;
                    while (at < html.Length && !IsSpace(html[at]) && html[at] != '>') at++;
                    length = at - from;
                }
            }
            if (Attributes.Count < 1000 && !Attributes.Exists(a => a.Name == attribute)) Attributes.Add(new HtmlAttribute(attribute, from, length));
        }
        if (kind == HtmlTokenKind.StartTag
            && Name is "script" or "style" or "title" or "textarea" or "xmp" or "iframe" or "noembed" or "noframes" or "noscript" or "plaintext") _raw = Name;
        return Set(kind, at + 1);
    }

    private int EndOf(string element)
    {
        for (int at = _at; ; at++)
        {
            at = html.IndexOf("</", at, StringComparison.Ordinal);
            if (at < 0) return html.Length;
            var rest = html.AsSpan(at + 2);
            if (rest.StartsWith(element, StringComparison.OrdinalIgnoreCase)
                && (rest.Length == element.Length || IsSpace(rest[element.Length]) || rest[element.Length] is '/' or '>')) return at;
        }
    }

    internal static bool IsSpace(char c) => c is ' ' or '\t' or '\n' or '\f' or '\r';
}
