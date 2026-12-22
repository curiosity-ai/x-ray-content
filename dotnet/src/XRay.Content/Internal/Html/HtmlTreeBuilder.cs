using System.Text;

namespace XRay.Content.Internal.Html;

/// <summary>
/// Builds the element tree of a page from its tags the way a browser does (HTML standard, 13.2.6 "Tree
/// construction"): end tags a page leaves out are implied, an end tag closes nothing outside its cell or table,
/// formatting that overlaps a block is split, and content written straight into a table goes before it.
/// </summary>
/// <remarks>
/// Upstream parses a page with a plain tree of tags and again through html5ever once it finds a tag that does not
/// nest (<c>converter/main/parse.rs</c>); for a page without such a tag the two trees are the same, so one builder
/// serves both. Departures from the standard, each of which keeps text a reader would miss: rows and cells with no
/// table around them stay elements, a self-closing tag holds nothing, and no <c>html</c>, <c>head</c>, <c>body</c>
/// or <c>tbody</c> is made up.
/// </remarks>
internal sealed class HtmlTreeBuilder
{
    /// <summary>How many open formatting elements are carried into the next block, and how many copies of them a page may need.</summary>
    private const int MaxFormatting = 32, MaxCopies = 100_000;

    private readonly HNode _root = new() { Tag = "#root" };
    private readonly List<HNode> _open = [];
    private readonly List<HNode?> _formatting = []; // null is a marker: a cell's formatting does not leave it
    private readonly List<HNode> _anchorCopies = [];
    private HNode? _head, _body, _form;
    private bool _bodyStarted, _quirks = true;
    private int _copies;

    public HtmlTreeBuilder() => _open.Add(_root);

    public HNode Root => _root;

    /// <summary>Whether nesting reached the limit, so that elements stand beside each other instead.</summary>
    public bool Flattened { get; private set; }

    /// <summary>Whether a tag did not nest, so that the tree differs from the one the tags spell.</summary>
    public bool Repaired { get; private set; }

    private HNode Current => _open[^1];

    public void Comment() => Current.HeldComment = true;

    // ── sets of the standard ─────────────────────────────────────────────────
    private static readonly HashSet<string> Special = new(StringComparer.Ordinal)
    {
        "#root", "address", "applet", "area", "article", "aside", "base", "basefont", "bgsound", "blockquote", "body", "br", "button",
        "caption", "center", "col", "colgroup", "dd", "details", "dir", "div", "dl", "dt", "embed", "fieldset", "figcaption", "figure",
        "footer", "form", "frame", "frameset", "h1", "h2", "h3", "h4", "h5", "h6", "head", "header", "hgroup", "hr", "html", "iframe",
        "img", "input", "li", "link", "listing", "main", "marquee", "menu", "meta", "nav", "noembed", "noframes", "noscript", "object",
        "ol", "p", "param", "plaintext", "pre", "script", "search", "section", "select", "source", "style", "summary", "table", "tbody",
        "td", "template", "textarea", "tfoot", "th", "thead", "title", "tr", "track", "ul", "wbr", "xmp",
    };

    private static readonly HashSet<string> Formatting = new(StringComparer.Ordinal)
    {
        "a", "b", "big", "code", "em", "font", "i", "nobr", "s", "small", "strike", "strong", "tt", "u",
    };

    private static readonly HashSet<string> ClosesParagraph = new(StringComparer.Ordinal)
    {
        "address", "article", "aside", "blockquote", "center", "details", "dialog", "dir", "div", "dl", "fieldset", "figcaption",
        "figure", "footer", "form", "h1", "h2", "h3", "h4", "h5", "h6", "header", "hgroup", "hr", "li", "dd", "dt", "listing", "main",
        "menu", "nav", "ol", "p", "pre", "search", "section", "summary", "ul",
    };

    private static readonly HashSet<string> HeadContent = new(StringComparer.Ordinal)
    {
        "base", "basefont", "bgsound", "link", "meta", "noframes", "noscript", "script", "style", "template", "title",
    };

    private static bool IsScopeEnd(string tag) => tag is "#root" or "html" or "applet" or "caption" or "table" or "td" or "th"
        or "marquee" or "object" or "template" or "svg" or "math";

    private static bool IsHeading(string? tag) => tag is ['h', >= '1' and <= '6'];

    private static bool IsTablePart(string? tag) => tag is "caption" or "col" or "colgroup" or "tbody" or "td" or "tfoot" or "th" or "thead" or "tr";

    private static bool HoldsOnlyRows(string? tag) => tag is "table" or "tbody" or "thead" or "tfoot" or "tr";

    // ── tokens ───────────────────────────────────────────────────────────────
    /// <summary>A document type; without one, or with an old one, a table may stand in a paragraph.</summary>
    public void Doctype(string declaration)
    {
        string text = declaration.ToLowerInvariant();
        bool system = text.Contains("http://", StringComparison.Ordinal);
        _quirks = !text.AsSpan("<!doctype".Length).TrimStart().StartsWith("html")
            || text.Contains("//dtd html 3", StringComparison.Ordinal) || text.Contains("//dtd html 2", StringComparison.Ordinal)
            || text.Contains("//dtd html 4.0 transitional", StringComparison.Ordinal) || text.Contains("//dtd html 4.0 frameset", StringComparison.Ordinal)
            || text.Contains("//ietf//", StringComparison.Ordinal) || text.Contains("//netscape", StringComparison.Ordinal)
            || !system && (text.Contains("//dtd html 4.01 transitional", StringComparison.Ordinal) || text.Contains("//dtd html 4.01 frameset", StringComparison.Ordinal));
    }

    public void Text(string text)
    {
        if (InForeign()) { Append(Current, new HNode { Text = text }); return; }
        bool blank = text.AsSpan().Trim(" \t\n\f\r").Length == 0;
        if (!blank && !_bodyStarted && Current.Tag is ("#root" or "html" or "head")) StartBody();
        if (HoldsOnlyRows(Current.Tag))
        {
            if (blank) { Append(Current, new HNode { Text = text }); return; }
            Repaired = true;
            ReopenFormatting();
            InsertBeforeTable(new HNode { Text = text });
            return;
        }
        if (_bodyStarted) ReopenFormatting();
        Append(Current, new HNode { Text = text });
    }

    /// <summary>Adds an element; answers it when it was added.</summary>
    public HNode? StartTag(string tag, string attributes, bool empty)
    {
        if (InForeign() && !LeavesForeign(tag, attributes)) return Insert(tag, attributes, empty);
        switch (tag)
        {
            case "html":
                if (_open.Count > 1 || _root.Children.Any(child => child.Tag == "html")) return null;
                return Insert(tag, attributes, false);
            case "head":
                if (_head is not null || _bodyStarted) { Repaired = true; return null; }
                return _head = Insert(tag, attributes, false);
            case "body":
                if (_body is not null || _bodyStarted)
                {
                    // Something in the head opened the body early. Its own tag holds nothing then, but still names the language.
                    if (_body is null) Append(_root.Children.Find(child => child.Tag == "html") ?? _root, _body = new HNode { Tag = tag, AttrString = attributes });
                    return null;
                }
                CloseHead();
                _bodyStarted = true;
                return _body = Insert(tag, attributes, false);
            case "frameset" or "frame":
                break;
        }

        if (!_bodyStarted)
        {
            if (HeadContent.Contains(tag))
            {
                if (_head is null || _open.Contains(_head)) return Insert(tag, attributes, empty);
                // After the head's end tag, what belongs in a head still goes there.
                var late = new HNode { Tag = tag, AttrString = attributes };
                Append(_head, late);
                if (!empty) Push(late);
                return late;
            }
            if (Within("noscript") || Within("template")) return Insert(tag, attributes, empty);
            StartBody();
        }

        if (IsTablePart(tag) && TableAround(out int table)) return StartTablePart(tag, attributes, empty, table);
        if (IsTablePart(tag))
        {
            // Rows with no table: a new cell or row still ends the one before it.
            int before = LastOpen(open => open.Tag == tag || tag is "td" or "th" && open.Tag is "td" or "th" || tag == "tr" && open.Tag is "td" or "th", "table");
            if (before > 0) { PopTo(before); ClearToMarker(); }
            var part = Insert(tag, attributes, empty);
            if (tag is "td" or "th" && !empty) _formatting.Add(null);
            return part;
        }

        bool beforeTable = HoldsOnlyRows(Current.Tag);
        if (beforeTable)
        {
            if (tag is "script" or "style" or "template" || tag == "input" && attributes.Contains("hidden", StringComparison.OrdinalIgnoreCase)) return Insert(tag, attributes, empty);
            Repaired = true;
            if (tag == "table")
            {
                PopTo(LastOpen(open => open.Tag == "table", "#root"));
                beforeTable = HoldsOnlyRows(Current.Tag);
            }
            else if (tag == "form")
            {
                if (_form is null) { _form = Insert(tag, attributes, false); _open.RemoveAt(_open.Count - 1); }
                return _form;
            }
        }

        if (LastOpen(open => open.Tag == "select", "table") is > 0 and var select)
        {
            if (tag == "option") { if (Current.Tag == "option") Pop(); return Insert(tag, attributes, empty); }
            if (tag == "optgroup")
            {
                if (Current.Tag == "option") Pop();
                if (Current.Tag == "optgroup") Pop();
                return Insert(tag, attributes, empty);
            }
            if (tag is "select" or "input" or "textarea" or "button" or "table") { Repaired = true; PopTo(select); if (tag == "select") return null; }
            else if (tag != "hr") return null; // a list shows the words of its options, not their markup
        }

        if (ClosesParagraph.Contains(tag) || tag == "table" && !_quirks) CloseParagraph(tag);
        switch (tag)
        {
            case "li":
                CloseItem(open => open == "li");
                break;
            case "dd" or "dt":
                CloseItem(open => open is "dd" or "dt");
                break;
            case "form":
                if (_form is not null) { Repaired = true; return null; }
                return _form = Insert(tag, attributes, empty, beforeTable);
            case "button":
                if (InScope("button", false)) { Repaired = true; PopTo(LastOpen(open => open.Tag == "button", null)); }
                break;
            case "option" or "optgroup":
                if (Current.Tag == "option") Pop();
                break;
            case "rb" or "rtc" or "rt" or "rp":
                if (InScope("ruby", false)) CloseImplied(tag is "rt" or "rp" ? "rtc" : null);
                break;
            case "a":
                for (int i = _formatting.Count - 1; i >= 0 && _formatting[i] is { } link; i--)
                    if (link.Tag == "a")
                    {
                        Repaired = true;
                        CloseFormatting("a");
                        _formatting.Remove(link);
                        _open.Remove(link);
                        break;
                    }
                break;
            case "nobr":
                if (InScope("nobr", false)) { Repaired = true; CloseFormatting("nobr"); }
                break;
        }
        if (IsHeading(tag) && IsHeading(Current.Tag)) { Repaired = true; Pop(); }

        // A block does not reopen the formatting around it; the words in it do.
        if (!ClosesParagraph.Contains(tag) && tag is not ("table" or "source" or "track" or "param" or "noscript") && !HeadContent.Contains(tag)) ReopenFormatting();
        beforeTable = HoldsOnlyRows(Current.Tag);
        var node = Insert(tag, attributes, empty, beforeTable);
        if (empty) return node;
        if (Formatting.Contains(tag)) AddFormatting(node);
        else if (tag is "applet" or "marquee" or "object") _formatting.Add(null);
        return node;
    }

    public void EndTag(string tag)
    {
        if (InForeign())
        {
            for (int i = _open.Count - 1; i >= 1; i--)
            {
                bool own = _open[i].Tag == tag;
                if (own) { PopTo(i); return; }
                if (_open[i].Tag is "svg" or "math") break;
            }
        }
        switch (tag)
        {
            case "html" or "body":
                return;
            case "head":
                CloseHead();
                return;
            case "table" or "tbody" or "thead" or "tfoot" or "tr" or "td" or "th" or "caption" or "colgroup":
            {
                int at = LastOpen(open => open.Tag == tag, tag == "table" ? "template" : "table");
                if (at <= 0) { Repaired = true; return; }
                for (int i = at + 1; i < _open.Count; i++)
                    if (_open[i].Tag is "td" or "th" or "caption") ClearToMarker();
                PopTo(at);
                if (tag is "td" or "th" or "caption") ClearToMarker();
                return;
            }
            case "p":
                if (!InScope("p", true))
                {
                    Repaired = true;
                    if (_bodyStarted && !HoldsOnlyRows(Current.Tag)) Append(Current, new HNode { Tag = "p" });
                    return;
                }
                CloseParagraph(null);
                return;
            case "li":
            {
                int at = LastOpen(open => open.Tag == "li" || open.Tag is "ul" or "ol", null);
                if (at <= 0 || _open[at].Tag != "li") { Repaired = true; return; }
                PopTo(at);
                return;
            }
            case "br":
                Repaired = true;
                StartTag("br", "", true);
                return;
            case "form":
            {
                var form = _form;
                _form = null;
                int at = form is null ? -1 : _open.LastIndexOf(form);
                if (at <= 0) return;
                CloseImplied(null);
                if (Current == form) Pop();
                else { Repaired = true; _open.RemoveAt(_open.LastIndexOf(form!)); }
                return;
            }
        }
        if (IsHeading(tag))
        {
            int at = LastOpen(open => IsHeading(open.Tag), null);
            if (at <= 0) { Repaired = true; return; }
            Repaired |= _open[at].Tag != tag;
            PopTo(at);
            return;
        }
        if (Formatting.Contains(tag)) { CloseFormatting(tag); return; }
        if (ClosesParagraph.Contains(tag) || tag is "button" or "applet" or "marquee" or "object")
        {
            int at = LastOpen(open => open.Tag == tag, null);
            if (at <= 0) { Repaired = true; return; }
            CloseImplied(null);
            Repaired |= Current.Tag != tag;
            PopTo(at);
            if (tag is "applet" or "marquee" or "object") ClearToMarker();
            return;
        }
        for (int i = _open.Count - 1; i >= 1; i--)
        {
            if (_open[i].Tag == tag) { Repaired |= i < _open.Count - 1; PopTo(i); return; }
            if (Special.Contains(_open[i].Tag!)) break;
        }
        Repaired = true;
    }

    /// <summary>Ends the page.</summary>
    public HNode Finish()
    {
        // A link split over blocks is one link: the copies that hold nothing are left out (`collapse_split_anchors`).
        foreach (var copy in _anchorCopies)
            if (copy.Parent is { } parent && !HoldsContent(copy)) Remove(parent, copy);
        for (int i = 1; i < _open.Count; i++) Repaired |= _open[i].Tag is not ("html" or "body" or "li") && _open[i].Children.Count > 0;
        return _root;
    }

    // ── the head ─────────────────────────────────────────────────────────────
    private void CloseHead()
    {
        int at = _head is null ? -1 : _open.IndexOf(_head);
        if (at > 0) PopTo(at);
    }

    private void StartBody()
    {
        CloseHead();
        _bodyStarted = true;
    }

    // ── tables ───────────────────────────────────────────────────────────────
    private bool TableAround(out int table)
    {
        table = LastOpen(open => open.Tag == "table", "template");
        return table > 0;
    }

    private HNode? StartTablePart(string tag, string attributes, bool empty, int table)
    {
        // A part of the table ends the cell or caption it is written in, and the rows and groups it cannot stand in.
        int keep = table;
        for (int i = table + 1; i < _open.Count; i++)
        {
            string open = _open[i].Tag!;
            bool stays = tag switch
            {
                "td" or "th" => open is "tr" or "tbody" or "thead" or "tfoot",
                "tr" => open is "tbody" or "thead" or "tfoot",
                "col" => open is "colgroup",
                _ => false,
            };
            if (!stays) break;
            keep = i;
        }
        for (int i = keep + 1; i < _open.Count; i++)
        {
            string open = _open[i].Tag!;
            if (open is "td" or "th" or "caption") ClearToMarker();
            else Repaired |= !IsTablePart(open) && open is not ("p" or "li" or "dd" or "dt" or "option");
        }
        PopTo(keep + 1);
        if (tag is "td" or "th" && Current.Tag != "tr") Insert("tr", "", false);
        var node = Insert(tag, attributes, empty || tag == "col");
        if (tag is "td" or "th" or "caption" && !empty) _formatting.Add(null);
        return node;
    }

    /// <summary>The length to which text moved before a table is joined to the text there, so that many pieces stay cheap.</summary>
    private const int MaxMergedText = 16 * 1024;

    /// <summary>Puts a node before the table it was written in ("foster parenting").</summary>
    private void InsertBeforeTable(HNode node)
    {
        if (!HoldsOnlyRows(Current.Tag)) { Append(Current, node); return; }
        int at = LastOpen(open => open.Tag == "table", null, true);
        if (at <= 0 || _open[at] is not { Parent: { } parent } table) { Append(Current, node); return; }
        // Text moved next to text is one run with it, so the blank line between the two is kept.
        if (node.Tag is null && table.Index > 0 && parent.Children[table.Index - 1] is { Tag: null } before
            && before.Text.Length < MaxMergedText)
        {
            before.Text += node.Text;
            return;
        }
        InsertAt(parent, table.Index, node);
    }

    // ── formatting elements ──────────────────────────────────────────────────
    private void AddFormatting(HNode node)
    {
        int count = 0, same = 0, earliest = -1;
        for (int i = _formatting.Count - 1; i >= 0 && _formatting[i] is { } entry; i--)
        {
            count++;
            earliest = i;
            if (entry.Tag == node.Tag && entry.AttrString == node.AttrString && ++same == 3) { _formatting.RemoveAt(i); earliest = -1; break; }
        }
        if (count >= MaxFormatting && earliest >= 0) _formatting.RemoveAt(earliest);
        _formatting.Add(node);
    }

    private void ClearToMarker()
    {
        while (_formatting.Count > 0)
        {
            bool marker = _formatting[^1] is null;
            _formatting.RemoveAt(_formatting.Count - 1);
            if (marker) return;
        }
    }

    /// <summary>Opens again the formatting that the end of a block cut off.</summary>
    private void ReopenFormatting()
    {
        int from = _formatting.Count;
        while (from > 0 && _formatting[from - 1] is { } entry && !IsOpen(entry)) from--;
        for (int i = from; i < _formatting.Count && _copies < MaxCopies; i++)
        {
            var copy = Copy(_formatting[i]!);
            if (HoldsOnlyRows(Current.Tag)) InsertBeforeTable(copy);
            else Append(Current, copy);
            Push(copy);
            _formatting[i] = copy;
            Repaired = true;
        }
    }

    private bool IsOpen(HNode node)
    {
        for (int i = _open.Count - 1, seen = 0; i >= 1 && seen < HtmlToMarkdown.MaxDepth; i--, seen++)
            if (ReferenceEquals(_open[i], node)) return true;
        return false;
    }

    private HNode Copy(HNode node)
    {
        _copies++;
        var copy = new HNode { Tag = node.Tag, AttrString = node.AttrString };
        if (copy.Tag == "a") { _anchorCopies.Add(copy); _anchorCopies.Add(node); }
        return copy;
    }

    /// <summary>The end tag of a formatting element ("adoption agency algorithm").</summary>
    private void CloseFormatting(string tag)
    {
        if (Current.Tag == tag && !_formatting.Contains(Current)) { Pop(); return; }
        for (int round = 0; round < 8; round++)
        {
            int entry = _formatting.Count - 1;
            while (entry >= 0 && _formatting[entry] is { } candidate && candidate.Tag != tag) entry--;
            if (entry < 0 || _formatting[entry] is not { } element)
            {
                if (round > 0) return;
                for (int i = _open.Count - 1; i >= 1; i--)
                {
                    if (_open[i].Tag == tag) { Repaired |= i < _open.Count - 1; PopTo(i); return; }
                    if (Special.Contains(_open[i].Tag!)) break;
                }
                Repaired = true;
                return;
            }
            int at = _open.LastIndexOf(element);
            if (at < 0) { _formatting.RemoveAt(entry); Repaired = true; return; }
            for (int i = _open.Count - 1; i > at; i--)
                if (IsScopeEnd(_open[i].Tag!)) { Repaired = true; return; }

            int furthest = -1;
            for (int i = at + 1; i < _open.Count; i++)
                if (Special.Contains(_open[i].Tag!)) { furthest = i; break; }
            if (furthest < 0)
            {
                PopTo(at);
                _formatting.RemoveAt(entry);
                return;
            }

            Repaired = true;
            if (_copies >= MaxCopies) { PopTo(at); _formatting.RemoveAt(entry); return; }
            var ancestor = _open[at - 1];
            var block = _open[furthest];
            var last = block;
            int bookmark = entry;
            int position = furthest;
            for (int inner = 1; position - 1 > at; inner++)
            {
                position--;
                var node = _open[position];
                int listed = _formatting.LastIndexOf(node);
                if (inner > 3 && listed >= 0)
                {
                    _formatting.RemoveAt(listed);
                    if (listed < bookmark) bookmark--;
                    listed = -1;
                }
                if (listed < 0) { _open.RemoveAt(position); continue; }
                var copy = Copy(node);
                _formatting[listed] = copy;
                _open[position] = copy;
                if (last == block) bookmark = listed + 1;
                Detach(last);
                Append(copy, last);
                last = copy;
            }
            Detach(last);
            if (HoldsOnlyRows(ancestor.Tag) && LastOpen(open => open.Tag == "table", null, true) is > 0 and var table && _open[table].Parent is { } holder)
                InsertAt(holder, _open[table].Index, last);
            else Append(ancestor, last);

            var outer = Copy(element);
            foreach (var child in block.Children)
            {
                child.Parent = outer;
                outer.Children.Add(child);
            }
            block.Children.Clear();
            Append(block, outer);
            int removed = _formatting.IndexOf(element);
            _formatting.RemoveAt(removed);
            _formatting.Insert(Math.Clamp(removed < bookmark ? bookmark - 1 : bookmark, 0, _formatting.Count), outer);
            _open.Remove(element);
            _open.Insert(_open.LastIndexOf(block) + 1, outer);
        }
    }

    // ── foreign content ──────────────────────────────────────────────────────
    internal bool InForeign()
    {
        if (Current.Tag is "foreignobject" or "desc" or "title" or "mi" or "mo" or "mn" or "ms" or "mtext" or "annotation-xml") return false;
        for (int i = _open.Count - 1; i >= 1; i--)
        {
            if (_open[i].Tag is "svg" or "math") return true;
            if (_open[i].Tag is "foreignobject" or "annotation-xml" || Special.Contains(_open[i].Tag!) && _open[i].Tag != "title") return false;
        }
        return false;
    }

    /// <summary>Whether a tag is one of HTML's, which ends the drawing or formula it is written in.</summary>
    private bool LeavesForeign(string tag, string attributes)
    {
        if (tag is not ("b" or "big" or "blockquote" or "body" or "br" or "center" or "code" or "dd" or "div" or "dl" or "dt" or "em"
                or "embed" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "head" or "hr" or "i" or "img" or "li" or "listing" or "menu"
                or "meta" or "nobr" or "ol" or "p" or "pre" or "ruby" or "s" or "small" or "span" or "strong" or "strike" or "sub" or "sup"
                or "table" or "tt" or "u" or "ul" or "var")
            && !(tag == "font" && (HtmlWalker.ExtractAttr(attributes, "color") ?? HtmlWalker.ExtractAttr(attributes, "face") ?? HtmlWalker.ExtractAttr(attributes, "size")) is not null))
            return false;
        Repaired = true;
        while (_open.Count > 1 && InForeign()) Pop();
        return true;
    }

    // ── the stack of open elements ───────────────────────────────────────────
    /// <summary>The innermost open element that matches and no scope ends before, or -1. <paramref name="stop"/> replaces the usual scope ends.</summary>
    private int LastOpen(Func<HNode, bool> matches, string? stop, bool anywhere = false)
    {
        for (int i = _open.Count - 1; i >= 1; i--)
        {
            if (matches(_open[i])) return i;
            if (anywhere) continue;
            if (stop is null ? IsScopeEnd(_open[i].Tag!) : _open[i].Tag == stop) break;
        }
        return -1;
    }

    private bool InScope(string tag, bool endedByButton)
    {
        for (int i = _open.Count - 1; i >= 1; i--)
        {
            if (_open[i].Tag == tag) return true;
            if (IsScopeEnd(_open[i].Tag!) || endedByButton && _open[i].Tag == "button") return false;
        }
        return false;
    }

    private bool Within(string tag)
    {
        for (int i = _open.Count - 1; i >= 1; i--) if (_open[i].Tag == tag) return true;
        return false;
    }

    private void CloseParagraph(string? before)
    {
        if (!InScope("p", true)) return;
        int at = LastOpen(open => open.Tag == "p", null);
        // A block left open in it is a tag that does not nest; a paragraph that another block ends is how pages are written.
        Repaired |= at < _open.Count - 1 || before is not null;
        PopTo(at);
    }

    private void CloseItem(Func<string, bool> isItem)
    {
        for (int i = _open.Count - 1; i >= 1; i--)
        {
            string open = _open[i].Tag!;
            if (isItem(open)) { PopTo(i); return; }
            if (Special.Contains(open) && open is not ("address" or "div" or "p")) return;
        }
    }

    private void CloseImplied(string? except)
    {
        while (Current.Tag is "dd" or "dt" or "li" or "optgroup" or "option" or "p" or "rb" or "rp" or "rt" or "rtc" && Current.Tag != except)
        {
            Repaired |= Current.Tag is "p";
            Pop();
        }
    }

    private void Pop()
    {
        if (_open.Count > 1) _open.RemoveAt(_open.Count - 1);
    }

    private void PopTo(int index)
    {
        if (index >= 1 && index < _open.Count) _open.RemoveRange(index, _open.Count - index);
    }

    // ── the tree ─────────────────────────────────────────────────────────────
    private HNode Insert(string tag, string attributes, bool empty, bool beforeTable = false)
    {
        var node = new HNode { Tag = tag, AttrString = attributes };
        if (beforeTable) InsertBeforeTable(node);
        else Append(Current, node);
        if (!empty) Push(node);
        return node;
    }

    private void Push(HNode node)
    {
        node.Containers = Current.Containers + node.Tag switch { "table" => 5, "ul" or "ol" => 1, _ => 0 };
        if (_open.Count < HtmlToMarkdown.MaxDepth && node.Containers <= HtmlToMarkdown.MaxContainers) _open.Add(node);
        else Flattened = true;
    }

    private static void Append(HNode parent, HNode child)
    {
        child.Parent = parent;
        child.Index = parent.Children.Count;
        parent.Children.Add(child);
    }

    private static void InsertAt(HNode parent, int index, HNode child)
    {
        child.Parent = parent;
        parent.Children.Insert(index, child);
        for (int i = index; i < parent.Children.Count; i++) parent.Children[i].Index = i;
    }

    private static void Detach(HNode node)
    {
        if (node.Parent is { } parent) Remove(parent, node);
    }

    private static void Remove(HNode parent, HNode child)
    {
        int at = child.Index < parent.Children.Count && ReferenceEquals(parent.Children[child.Index], child) ? child.Index : parent.Children.IndexOf(child);
        if (at < 0) return;
        parent.Children.RemoveAt(at);
        for (int i = at; i < parent.Children.Count; i++) parent.Children[i].Index = i;
        child.Parent = null;
    }

    private static bool HoldsContent(HNode node)
    {
        var pending = new Stack<HNode>(node.Children);
        for (int seen = 0; pending.TryPop(out var next) && seen < 1000; seen++)
        {
            if (next.Tag is null ? next.Text.AsSpan().Trim().Length > 0 : next.Tag is "img" or "svg" or "math" or "video" or "audio" or "iframe" or "object") return true;
            foreach (var child in next.Children) pending.Push(child);
        }
        return pending.Count > 0;
    }
}
