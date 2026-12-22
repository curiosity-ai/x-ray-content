using System.Text;
using System.Text.RegularExpressions;
using XRay.Content.Types;

using XRay.Content.Core;

namespace XRay.Content.Internal.Html;

/// <summary>
/// Port of the `html-to-markdown-rs` crate's Tier-2 markdown conversion pipeline
/// (converter/main.rs + block/inline handlers), restricted to xberg's default options:
/// ATX headings, `*` emphasis, bullets "-*+", 2-space list indent, no escaping,
/// backtick code fences, inline links, Angle url style, padded tables,
/// extract_metadata=true (YAML frontmatter), Standard preprocessing preset.
/// The output is stored as `InternalDocument.PreRenderedContent` (after the xberg-side
/// `normalize_html_markdown` pass) so the pipeline returns it verbatim for markdown output.
/// </summary>
internal static class HtmlToMarkdown
{
    /// <summary>A line break in a paragraph, written so that trimming keeps it (<c>NewlineStyle::Backslash</c>).</summary>
    internal const string HardBreak = "\\\n";

    // ── public entry ─────────────────────────────────────────────────────────
    public static string Convert(string html, HtmlConversionOptions? options = null, ContentFilterConfig? filter = null)
    {
        var math = HtmlMath.Mask(ref html);
        string markdown = ScriptMarks.ToTags(Convert(html, null, false, options, filter));
        return math?.Write(markdown) ?? markdown;
    }

    /// <summary>
    /// Convert to markdown, and report the document structure the conversion saw.
    /// </summary>
    /// <remarks>
    /// The structure is collected during the same walk rather than derived from a second one, so
    /// each node carries the markdown its block rendered to.
    /// </remarks>
    public static string ConvertWithStructure(string html, out HtmlStructureCollector structure)
        => ConvertWithStructure(html, plainText: false, out structure);

    /// <summary>
    /// Convert and report the structure, optionally returning plain text instead of markdown.
    /// </summary>
    /// <remarks>
    /// `converter/main.rs` runs the markdown walk either way — that walk is what fills the
    /// structure collector — and only swaps the returned string for
    /// <see cref="HtmlPlainText"/>'s when the caller asked for plain output.
    /// </remarks>
    public static string ConvertWithStructure(string html, bool plainText, out HtmlStructureCollector structure,
        HtmlConversionOptions? options = null, ContentFilterConfig? filter = null)
    {
        structure = new HtmlStructureCollector();
        return Convert(html, structure, plainText, options, filter);
    }

    /// <summary>
    /// The normalization upstream applies to the input before any of it is read
    /// (`convert_api.rs::normalize_input`): NULs dropped and every line ending reduced to a bare
    /// newline.
    /// </summary>
    internal static string NormalizeInput(string html) =>
        ScriptMarks.Drop(html.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\0", ""));

    /// <summary>The depth past which the elements of a page nest no further (<c>MAX_CONFIGURABLE_DEPTH</c>).</summary>
    internal const int MaxDepth = 1024;

    /// <summary>How deep lists nest, a table counting as five of them. Every level writes what is inside it once
    /// more, so the cost grows with the depth; no page reads as a list this deep.</summary>
    internal const int MaxContainers = 100;

    private const int DeepTree = 100, DeepTreeStack = 16 * 1024 * 1024;

    /// <summary>
    /// Runs the walk of a deeply nested page on a thread with room for it, as
    /// <c>extraction/html/stack_management.rs</c> does: the depth a page may have must not depend on the
    /// stack of whoever called.
    /// </summary>
    internal static T WithRoomFor<T>(HNode root, Func<T> walk)
    {
        if (HtmlDom.Depth(root) <= DeepTree) return walk();
        T result = default!;
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { result = walk(); }
            catch (Exception e) { failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e); }
        }, DeepTreeStack) { IsBackground = true };
        thread.Start();
        thread.Join();
        failure?.Throw();
        return result;
    }

    private static string Convert(string html, HtmlStructureCollector? structure, bool plainText = false, HtmlConversionOptions? options = null,
        ContentFilterConfig? filter = null)
    {
        html = NormalizeInput(html);
        Cancel.ThrowIfRequested();
        string prepared = StripHiddenElements(StripBogusComments(StripScriptAndStyleTags(html)));
        Cancel.ThrowIfRequested();
        var root = HtmlDom.Parse(prepared, out bool flattened, out bool repaired);
        if (structure is not null) structure.DepthLimitReached = flattened;
        if (filter is not null) DropFurniture(root, filter);
        KeepPageForm(root);
        return WithRoomFor(root, () => Convert(html, repaired || HasCustomElementTags(prepared), root, structure, plainText, options));
    }

    /// <summary>
    /// A form is left out as interface, but a page may be written inside one from end to end (every ASP.NET Web Forms
    /// page is). Upstream returns such a page empty; here a form is a block of the page when no text stands outside one.
    /// </summary>
    private static void KeepPageForm(HNode root)
    {
        var forms = new List<HNode>();
        var pending = new Stack<HNode>([root]);
        while (pending.TryPop(out var node))
        {
            if (node.Tag == "form") { forms.Add(node); continue; }
            if (node.Tag is null && !node.IsComment && !string.IsNullOrWhiteSpace(node.Text)) return;
            if (node.Tag is "head" or "title" or "nav" or "script" or "style" or "template" or "noscript") continue;
            foreach (var child in node.Children) pending.Push(child);
        }
        foreach (var form in forms) form.Tag = "div";
    }

    /// <summary>Empties the <c>header</c> and <c>footer</c> elements the filter excludes (<c>apply_content_filter_to_html_options</c>).</summary>
    private static void DropFurniture(HNode root, ContentFilterConfig filter)
    {
        var pending = new Stack<HNode>([root]);
        while (pending.TryPop(out var node))
        {
            if (node.Tag == "header" && !filter.IncludeHeaders || node.Tag == "footer" && !filter.IncludeFooters)
            {
                node.Tag = null;
                node.IsComment = true;
                node.Children.Clear();
            }
            foreach (var child in node.Children) pending.Push(child);
        }
    }

    private static string Convert(string source, bool repaired, HNode root, HtmlStructureCollector? structure, bool plainText,
        HtmlConversionOptions? options)
    {
        if (repaired || HasInlineBlockMisnest(root))
        {
            MarkCanonicalAttributes(root);
            DropLeadingDocumentWhitespace(root);
        }

        var sb = new StringBuilder();
        var head = HeadMetadata(root);
        structure?.Meta.AddDocument(root, head, source);
        string front = Frontmatter(head);
        sb.Append(front);
        if (front.Length > 0) sb.Append('\n');

        var ctx = new Ctx
        {
            Structure = structure, Meta = structure?.Meta, Options = options ?? new HtmlConversionOptions(), PlainText = plainText, BlockOutput = sb,
        };
        int top = sb.Length;
        foreach (var child in root.Children)
            WalkNode(child, sb, ctx);
        StripBreaks(sb, top);
        structure?.EndLooseParagraph();

        if (plainText) return HtmlPlainText.Extract(root);

        string outp = sb.ToString();
        outp = TrimLineEndWhitespace(outp);
        outp = CollapseExcessBlankLines(outp);
        return outp;
    }

    // ── html5ever repair (converter/main.rs) ────────────────────────────────
    /// <summary>
    /// Whether the source holds a custom element — a tag name with a hyphen in it. Upstream
    /// re-parses such a document with html5ever (`has_custom_element_tags`), because its own
    /// parser cannot place unknown elements.
    /// </summary>
    internal static bool HasCustomElementTags(string html)
    {
        for (int i = 0; i < html.Length; i++)
        {
            if (html[i] != '<') continue;
            int j = i + 1;
            if (j < html.Length && html[j] == '/') j++;
            while (j < html.Length && char.IsWhiteSpace(html[j])) j++;
            int start = j;
            while (j < html.Length)
            {
                char c = html[j];
                if (c is '>' or '/' || char.IsWhiteSpace(c))
                {
                    if (html.AsSpan(start, j - start).IndexOf('-') >= 0) return true;
                    break;
                }
                j++;
            }
            i = j - 1;
        }
        return false;
    }

    /// <summary>
    /// Whether a block-level element sits under an inline ancestor, or a table cell under a
    /// paragraph (`has_inline_block_misnest`). Either shape means the lenient parse disagrees
    /// with the HTML5 tree, and upstream re-parses the document with html5ever.
    /// </summary>
    internal static bool HasInlineBlockMisnest(HNode root)
    {
        foreach (var node in Descendants(root))
        {
            if (node.Tag is null) continue;
            if (node.Tag is "td" or "tr" or "th" && HasParagraphAncestor(node)) return true;
            if (!IsBlockLevelName(node.Tag)) continue;

            bool preformatted = false;
            for (HNode? n = node; n is not null; n = n.Parent)
                if (n.Tag is "pre" or "code") { preformatted = true; break; }
            if (preformatted) continue;

            for (HNode? parent = node.Parent; parent is not null; parent = parent.Parent)
                if (parent.Tag is not null && IsInlineElement(parent.Tag)
                    && parent.Tag is not ("a" or "ins" or "del")) return true;
        }
        return false;
    }

    /// <summary>
    /// Whether a <c>&lt;p&gt;</c> encloses the node with no table boundary in between — the
    /// shape an unclosed <c>&lt;p&gt;</c> inside a cell leaves behind.
    /// </summary>
    private static bool HasParagraphAncestor(HNode node)
    {
        for (HNode? parent = node.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent.Tag == "p") return true;
            if (parent.Tag is "table" or "body" or "html") return false;
        }
        return false;
    }

    /// <summary>Every node under this one. Iterative: a page can nest deeply enough to matter.</summary>
    private static IEnumerable<HNode> Descendants(HNode node)
    {
        var stack = new Stack<HNode>();
        for (int i = node.Children.Count - 1; i >= 0; i--) stack.Push(node.Children[i]);
        int visited = 0;
        while (stack.Count > 0)
        {
            Cancel.Every(visited++, 0x3FF);
            var current = stack.Pop();
            yield return current;
            for (int i = current.Children.Count - 1; i >= 0; i--) stack.Push(current.Children[i]);
        }
    }

    /// <summary>Whether this document reaches the walk through the html5ever repair.</summary>
    internal static bool NeedsCanonicalAttributes(string preparedHtml)
        => HasCustomElementTags(preparedHtml) || HasInlineBlockMisnest(HtmlDom.Parse(preparedHtml));

    /// <summary>
    /// The repair re-parses the document and writes it back out through html5ever's serializer,
    /// which resolves every character reference in an attribute and re-escapes the special ones.
    /// That spelling is what the second parse — and so every handler — sees.
    /// </summary>
    private static void MarkCanonicalAttributes(HNode root)
    {
        foreach (var node in Descendants(root)) node.CanonicalAttrs = true;
    }

    /// <summary>The characters the HTML5 tokenizer counts as whitespace.</summary>
    private static readonly char[] Html5Whitespace = { ' ', '\t', '\n', '\f', '\r' };

    /// <summary>
    /// Drop the whitespace that opens the document. The HTML5 tree builder ignores whitespace
    /// character tokens in its initial, before-html and before-head insertion modes, so a
    /// document whose first content follows a comment or a leading blank line reaches the walk
    /// starting at its first non-whitespace character. A repaired document is re-parsed from
    /// that tree, so the walk never sees the whitespace that came first.
    /// </summary>
    private static void DropLeadingDocumentWhitespace(HNode root)
    {
        while (root.Children.Count > 0)
        {
            var first = root.Children[0];
            if (first.Tag is not null) return;

            string trimmed = first.Text.TrimStart(Html5Whitespace);
            if (trimmed.Length > 0)
            {
                first.Text = trimmed;
                return;
            }

            root.Children.RemoveAt(0);
            for (int i = 0; i < root.Children.Count; i++) root.Children[i].Index = i;
        }
    }

    /// <summary>
    /// An attribute value as html5ever's serializer writes it: every character reference
    /// resolved, then <c>&amp;</c>, <c>&lt;</c>, <c>&gt;</c>, <c>"</c> and a no-break space
    /// written back as named entities.
    /// </summary>
    /// <summary>
    /// The spelling text reaches the walk with on the html5ever repair path: references
    /// resolved by the parse, then the ones its serializer writes back put back. A `"` is not
    /// among them in text — only in an attribute value — so this is not
    /// <see cref="CanonicalizeAttrValue"/>.
    /// </summary>
    internal static string CanonicalizeText(string value)
    {
        string decoded = HtmlReferences.Text(value);
        int i = decoded.AsSpan().IndexOfAny("&<>\u00a0");
        if (i < 0) return decoded;
        var sb = new StringBuilder(decoded.Length + 8);
        sb.Append(decoded, 0, i);
        for (; i < decoded.Length; i++)
        {
            switch (decoded[i])
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '\u00a0': sb.Append("&nbsp;"); break;
                default: sb.Append(decoded[i]); break;
            }
        }
        return sb.ToString();
    }

    internal static string CanonicalizeAttrValue(string value)
    {
        string decoded = HtmlReferences.Attribute(value);
        int i = decoded.AsSpan().IndexOfAny("&<>\"\u00a0");
        if (i < 0) return decoded;
        var sb = new StringBuilder(decoded.Length + 8);
        sb.Append(decoded, 0, i);
        for (; i < decoded.Length; i++)
        {
            switch (decoded[i])
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '"': sb.Append("&quot;"); break;
                case '\u00a0': sb.Append("&nbsp;"); break;
                default: sb.Append(decoded[i]); break;
            }
        }
        return sb.ToString();
    }

    /// <summary>`is_block_level_name` (utility/content.rs).</summary>
    internal static bool IsBlockLevelName(string tag) => tag switch
    {
        "address" or "article" or "aside" or "blockquote" or "canvas" or "dd" or "div" or "dl"
        or "dt" or "fieldset" or "figcaption" or "figure" or "footer" or "form" or "h1" or "h2"
        or "h3" or "h4" or "h5" or "h6" or "header" or "hr" or "li" or "main" or "nav" or "ol"
        or "p" or "pre" or "section" or "table" or "tfoot" or "ul" => !IsInlineElement(tag),
        _ => false,
    };

    // ── pre-parse stripping (utility/preprocessing.rs) ──────────────────────
    /// <summary>
    /// Removes <c>&lt;script&gt;</c> and <c>&lt;style&gt;</c> elements from the source text
    /// (`strip_script_and_style_tags`). A removed block leaves a space behind when it stood
    /// between two non-space characters, which is what keeps the words around it apart:
    /// `&lt;span&gt;&lt;style&gt;…&lt;/style&gt;&lt;cite&gt;` renders with that space. JSON-LD
    /// scripts are kept, since their payload is document metadata, and nothing inside an
    /// <c>&lt;svg&gt;</c> is touched — there a style element is part of the drawing.
    /// </summary>
    internal static string StripScriptAndStyleTags(string html)
    {
        if (html.IndexOf('<') < 0) return html;

        StringBuilder? output = null;
        int last = 0, idx = 0, n = html.Length, svgDepth = 0;
        string? unclosed = null;
        while (idx < n)
        {
            Cancel.Every(idx, 0xFFFF);
            if (html[idx] != '<' || idx + 1 >= n) { idx++; continue; }

            if (MatchesTagStart(html, idx + 1, "svg"))
            {
                int openEnd = FindTagEndQuoted(html, idx + 1 + 3);
                if (openEnd > 0) { svgDepth++; idx = openEnd; continue; }
            }
            else if (html[idx + 1] == '/' && MatchesTagStart(html, idx + 2, "svg"))
            {
                int closeEnd = FindTagEndQuoted(html, idx + 2 + 3);
                if (closeEnd > 0)
                {
                    if (svgDepth > 0) svgDepth--;
                    idx = closeEnd;
                    continue;
                }
            }

            if (svgDepth > 0) { idx++; continue; }

            if (html[idx + 1] == '/' && idx + 2 < n)
            {
                if (idx + 9 <= n && string.Compare(html, idx, "</script>", 0, 9, StringComparison.OrdinalIgnoreCase) == 0)
                { idx += 9; continue; }
                if (idx + 8 <= n && string.Compare(html, idx, "</style>", 0, 8, StringComparison.OrdinalIgnoreCase) == 0)
                { idx += 8; continue; }
            }

            string? name = null;
            if (idx + 7 < n && string.Compare(html, idx, "<script", 0, 7, StringComparison.OrdinalIgnoreCase) == 0
                && html[idx + 7] is '>' or ' ' or '\t' or '\n' or '\r') name = "script";
            else if (idx + 6 < n && string.Compare(html, idx, "<style", 0, 6, StringComparison.OrdinalIgnoreCase) == 0
                && html[idx + 6] is '>' or ' ' or '\t' or '\n' or '\r') name = "style";
            if (name is null) { idx++; continue; }

            int tagEnd = html.IndexOf('>', idx + name.Length + 1);
            if (tagEnd < 0) { idx++; continue; }
            tagEnd++;

            if (name == "script" && IsJsonLdScriptOpenTag(html[idx..tagEnd])) { idx++; continue; }

            // Once one is not closed, no later one is either.
            if (name == unclosed) { idx++; continue; }
            int closeIdx = FindCloseTag(html, tagEnd, name);
            if (closeIdx < 0) { unclosed = name; idx++; continue; }

            output ??= new StringBuilder(html.Length);
            output.Append(html, last, idx - last);
            // A style sheet stood between two words; a script may have written the rest of one.
            if (name == "style" && idx > 0 && closeIdx < n && !char.IsWhiteSpace(html[idx - 1]) && !char.IsWhiteSpace(html[closeIdx]))
                output.Append(' ');
            last = closeIdx;
            idx = closeIdx;
        }

        if (output is null) return html;
        if (last < n) output.Append(html, last, n - last);
        return output.ToString();
    }

    /// <summary>Whether the named tag starts at <paramref name="start"/> and its name ends there.</summary>
    private static bool MatchesTagStart(string html, int start, string tag)
    {
        if (start + tag.Length >= html.Length) return false;
        if (string.Compare(html, start, tag, 0, tag.Length, StringComparison.OrdinalIgnoreCase) != 0) return false;
        char after = html[start + tag.Length];
        return char.IsWhiteSpace(after) || after is '>' or '/';
    }

    /// <summary>
    /// Whether a <c>&lt;script&gt;</c> open tag declares the JSON-LD media type, which is
    /// structured metadata rather than code and so survives the strip.
    /// </summary>
    private static bool IsJsonLdScriptOpenTag(string tag)
    {
        for (int idx = 0; idx + 4 <= tag.Length; idx++)
        {
            if (string.Compare(tag, idx, "type", 0, 4, StringComparison.OrdinalIgnoreCase) != 0) continue;
            bool beforeOk = idx == 0 || char.IsWhiteSpace(tag[idx - 1]) || tag[idx - 1] is '<' or '/';
            if (!beforeOk || idx + 4 >= tag.Length) continue;
            char afterCh = tag[idx + 4];
            if (!char.IsWhiteSpace(afterCh) && afterCh != '=') continue;

            int i = idx + 4;
            while (i < tag.Length && char.IsWhiteSpace(tag[i])) i++;
            if (i >= tag.Length || tag[i] != '=') continue;
            i++;
            while (i < tag.Length && char.IsWhiteSpace(tag[i])) i++;
            if (i >= tag.Length) return false;

            int valueStart, valueEnd;
            if (tag[i] is '"' or '\'')
            {
                char quote = tag[i];
                valueStart = i + 1;
                valueEnd = valueStart;
                while (valueEnd < tag.Length && tag[valueEnd] != quote) valueEnd++;
            }
            else
            {
                valueStart = i;
                valueEnd = i;
                while (valueEnd < tag.Length && !char.IsWhiteSpace(tag[valueEnd]) && tag[valueEnd] != '>') valueEnd++;
            }

            string value = tag[valueStart..valueEnd];
            int semi = value.IndexOf(';');
            string mediaType = (semi < 0 ? value : value[..semi]).Trim();
            return mediaType.Equals("application/ld+json", StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    /// <summary>
    /// Removes every element carrying a <c>hidden</c> attribute along with everything up to its
    /// first matching close tag (`strip_hidden_elements`). This runs over the source text before
    /// anything is parsed, and the attribute is looked for by scanning the whole open tag — so a
    /// quoted value that happens to contain the word (a category link titled "…with hidden
    /// wikidata") takes its element with it.
    /// </summary>
    /// <summary>
    /// Takes out what HTML reads as a comment though it is not written as one: an XML declaration or another
    /// <c>&lt;?…&gt;</c>, a <c>&lt;!…&gt;</c> that is no doctype, and an end tag without a name (<c>strip_bogus_comments</c>).
    /// </summary>
    internal static string StripBogusComments(string html)
    {
        StringBuilder? output = null;
        int last = 0, idx = 0, n = html.Length;
        while (idx < n && (idx = html.IndexOf('<', idx)) >= 0 && idx + 1 < n)
        {
            Cancel.ThrowIfRequested();
            char next = html[idx + 1];
            var rest = html.AsSpan(idx + 2);
            if (next == '!' && rest.StartsWith("--"))
            {
                idx = HtmlWalker.CommentEnd(html, idx);
            }
            else if (next == '!' && rest.StartsWith("[CDATA["))
            {
                int end = html.IndexOf("]]>", idx + 9, StringComparison.Ordinal);
                idx = end < 0 ? n : end + 3;
            }
            else if (next == '?' || next == '!' && !rest.StartsWith("DOCTYPE", StringComparison.OrdinalIgnoreCase)
                || next == '/' && (rest.Length == 0 || !char.IsAsciiLetter(rest[0])))
            {
                int end = html.IndexOf('>', idx + 1);
                (output ??= new StringBuilder(n)).Append(html, last, idx - last);
                last = idx = end < 0 ? n : end + 1;
            }
            else if (char.IsAsciiLetter(next))
            {
                int end = FindTagEndQuoted(html, idx + 1);
                if (end < 0) break;
                idx = end;
            }
            else idx++;
        }
        return output is null ? html : output.Append(html, last, n - last).ToString();
    }

    /// <summary>
    /// Takes out what a page hides with the <c>hidden</c> attribute or its own style (<c>visibility.rs::strip_hidden_elements</c>).
    /// </summary>
    internal static string StripHiddenElements(string html)
    {
        if (html.IndexOf('<') < 0) return html;

        StringBuilder? output = null;
        TagPairs? pairs = null;
        int last = 0, idx = 0, n = html.Length;
        while (idx < n)
        {
            Cancel.Every(idx, 0xFFFF);
            if (html[idx] != '<' || idx + 1 >= n || !char.IsAsciiLetter(html[idx + 1])) { idx++; continue; }
            int tagEnd = FindTagEndQuoted(html, idx + 1);
            if (tagEnd < 0) break;

            bool hidden = TagHasHiddenAttribute(html, idx, tagEnd), noSize = false;
            if (!hidden) (hidden, noSize) = HiddenStyle(html, idx, tagEnd);
            if (!hidden && !noSize) { idx = tagEnd; continue; }

            string name = TagNameAt(html, idx + 1);
            bool alone = html[tagEnd - 2] == '/' || name.ToLowerInvariant() is "br" or "hr" or "img" or "input";
            int removeEnd = tagEnd;
            if (!alone) removeEnd = (pairs ??= new TagPairs(html)).EndOf(idx) ?? tagEnd;
            // Text of no size is hidden, unless something in it has a size again.
            if (!hidden && (name.Equals("img", StringComparison.OrdinalIgnoreCase) || !alone && pairs!.SizeSetBetween(tagEnd, removeEnd)))
            {
                idx = tagEnd;
                continue;
            }

            output ??= new StringBuilder(html.Length);
            output.Append(html, last, idx - last);
            last = idx = removeEnd;
        }

        if (output is null) return html;
        if (last < n) output.Append(html, last, n - last);
        return output.ToString();
    }

    private static string TagNameAt(string html, int start)
    {
        int end = start;
        while (end < html.Length && !char.IsWhiteSpace(html[end]) && html[end] != '>' && html[end] != '/') end++;
        return html[start..end];
    }

    /// <summary>Where the element of each start tag ends, elements of one name nesting in each other, read in one pass.</summary>
    private sealed class TagPairs
    {
        private readonly Dictionary<int, int> _ends = [];
        private readonly List<int> _sizes = [];

        public TagPairs(string html)
        {
            var open = new Dictionary<string, Stack<int>>(StringComparer.OrdinalIgnoreCase);
            for (int at = html.IndexOf('<'); at >= 0 && at + 1 < html.Length; at = html.IndexOf('<', at))
            {
                Cancel.ThrowIfRequested();
                if (html.AsSpan(at).StartsWith("<!--")) { at = System.Math.Max(at + 1, HtmlWalker.CommentEnd(html, at)); if (at >= html.Length) break; continue; }
                bool closes = html[at + 1] == '/';
                int name = closes ? at + 2 : at + 1;
                if (name >= html.Length || !char.IsAsciiLetter(html[name])) { at++; continue; }
                int end = closes ? html.IndexOf('>', name) + 1 : FindTagEndQuoted(html, name);
                if (end <= 0) break;
                string tag = TagNameAt(html, name);
                if (closes)
                {
                    if (open.TryGetValue(tag, out var starts) && starts.TryPop(out int start)) _ends[start] = end;
                }
                else
                {
                    if (html[end - 2] != '/')
                    {
                        if (!open.TryGetValue(tag, out var starts)) open[tag] = starts = new Stack<int>();
                        starts.Push(at);
                    }
                    if (StyleOf(html, at, end) is { } style && Hides(style).NoSize == false) _sizes.Add(at);
                }
                at = end;
                if (at >= html.Length) break;
            }
        }

        public int? EndOf(int start) => _ends.TryGetValue(start, out int end) ? end : null;

        public bool SizeSetBetween(int start, int end)
        {
            int at = _sizes.BinarySearch(start);
            if (at < 0) at = ~at;
            return at < _sizes.Count && _sizes[at] < end;
        }
    }

    /// <summary>The index just past the <c>&gt;</c> that ends a tag, ignoring quoted values.</summary>
    private static int FindTagEndQuoted(string html, int idx)
    {
        char quote = '\0';
        for (; idx < html.Length; idx++)
        {
            char c = html[idx];
            if (c is '"' or '\'')
            {
                if (quote == c) quote = '\0';
                else if (quote == '\0') quote = c;
            }
            else if (c == '>' && quote == '\0') return idx + 1;
        }
        return -1;
    }

    /// <summary>The index just past the first <c>&lt;/name&gt;</c> at or after <paramref name="start"/>.</summary>
    private static int FindCloseTag(string html, int start, string name)
    {
        for (int i = start; i < html.Length; i++)
        {
            i = html.IndexOf('<', i);
            if (i < 0) return -1;
            if (i + 2 + name.Length >= html.Length || html[i + 1] != '/') continue;
            if (string.Compare(html, i + 2, name, 0, name.Length, StringComparison.OrdinalIgnoreCase) != 0) continue;
            char after = html[i + 2 + name.Length];
            if (after != '>' && !char.IsWhiteSpace(after)) continue;
            int close = html.IndexOf('>', i + 2 + name.Length);
            return close < 0 ? -1 : close + 1;
        }
        return -1;
    }

    /// <summary>
    /// Whether an opening tag carries the <c>hidden</c> attribute.
    /// </summary>
    /// <remarks>
    /// Walks name=value pairs rather than scanning the tag's raw text for the word: a plain
    /// substring scan also matches inside a quoted <em>value</em>, so
    /// <c>&lt;div title="… hidden from search engines"&gt;</c> read as hidden and took the whole
    /// visible element with it. <c>data-hidden</c> and <c>aria-hidden</c> are different names and
    /// do not match.
    /// </remarks>
    private static bool TagHasHiddenAttribute(string html, int start, int end)
    {
        foreach (var (name, _) in TagAttributes(html, start, end))
            if (name.Equals("hidden", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>Walk an opening tag's name=value pairs, skipping the element name.</summary>
    private static IEnumerable<(string Name, string? Value)> TagAttributes(string html, int start, int end)
    {
        int i = start;
        while (i < end && !char.IsWhiteSpace(html[i]) && html[i] != '>') i++;
        while (i < end)
        {
            while (i < end && (char.IsWhiteSpace(html[i]) || html[i] == '/')) i++;
            if (i >= end || html[i] == '>') yield break;

            int nameStart = i;
            while (i < end && !char.IsWhiteSpace(html[i]) && html[i] != '=' && html[i] != '>' && html[i] != '/') i++;
            string name = html[nameStart..i];

            while (i < end && char.IsWhiteSpace(html[i])) i++;
            string? value = null;
            if (i < end && html[i] == '=')
            {
                i++;
                while (i < end && char.IsWhiteSpace(html[i])) i++;
                if (i < end && (html[i] == '"' || html[i] == '\''))
                {
                    char quote = html[i++];
                    int vs = i;
                    while (i < end && html[i] != quote) i++;
                    value = html[vs..i];
                    if (i < end) i++;
                }
                else
                {
                    int vs = i;
                    while (i < end && !char.IsWhiteSpace(html[i]) && html[i] != '>') i++;
                    value = html[vs..i];
                }
            }
            yield return (name, value);
        }
    }

    /// <summary>
    /// Whether an opening tag's inline <c>style</c> hides the element with
    /// <c>display: none</c> or <c>visibility: hidden</c>, or gives its text no size.
    /// </summary>
    /// <remarks>
    /// A targeted declaration scan, not a CSS parser. Within one declaration block the
    /// <em>last</em> declaration for a property wins, so <c>display:none; display:block</c> is
    /// visible; <c>!important</c> is a priority flag rather than part of the value; and a
    /// <c>/* … */</c> comment before the property name would otherwise shift the first
    /// <c>:</c> and silently defeat the whole check.
    /// </remarks>
    private static (bool Hidden, bool NoSize) HiddenStyle(string html, int start, int end)
    {
        if (StyleOf(html, start, end) is not { } style) return (false, false);
        var (hidden, noSize) = Hides(style);
        return (hidden, noSize == true);
    }

    private static string? StyleOf(string html, int start, int end)
    {
        if (html.IndexOf("style", start, end - start, StringComparison.OrdinalIgnoreCase) < 0) return null;
        foreach (var (name, value) in TagAttributes(html, start, end))
            if (name.Equals("style", StringComparison.OrdinalIgnoreCase)) return value;
        return null;
    }

    private static (bool Hidden, bool? NoSize) Hides(string style)
    {
        bool displayHides = false, visibilityHides = false;
        bool? noSize = null;
        foreach (var raw in style.Split(';'))
        {
            string cleaned = StripCssComments(raw);
            int colon = cleaned.IndexOf(':');
            if (colon < 0) continue;
            string property = cleaned[..colon].Trim();
            string value = cleaned[(colon + 1)..].Split('!')[0].Trim();
            if (property.Equals("display", StringComparison.OrdinalIgnoreCase))
                displayHides = value.Equals("none", StringComparison.OrdinalIgnoreCase);
            else if (property.Equals("visibility", StringComparison.OrdinalIgnoreCase))
                visibilityHides = value.Equals("hidden", StringComparison.OrdinalIgnoreCase);
            else if (property.Equals("font-size", StringComparison.OrdinalIgnoreCase))
                noSize = IsZeroLength(value);
        }
        return (displayHides || visibilityHides, noSize);
    }

    /// <summary>Whether a CSS length is nought in any unit (<c>css_length_is_zero</c>).</summary>
    private static bool IsZeroLength(string value)
    {
        int digits = 0, dots = 0;
        while (digits < value.Length && (char.IsAsciiDigit(value[digits]) || value[digits] == '.'))
        {
            if (value[digits] == '.') dots++;
            else if (value[digits] != '0') return false;
            digits++;
        }
        return digits > dots && dots <= 1 && value[digits..].Trim().ToLowerInvariant() is
            "" or "px" or "pt" or "pc" or "em" or "rem" or "ex" or "ch" or "vw" or "vh" or "vmin" or "vmax" or "cm" or "mm" or "in" or "q" or "%";
    }

    /// <summary>Remove <c>/* … */</c> comments from one CSS declaration.</summary>
    private static string StripCssComments(string declaration)
    {
        if (!declaration.Contains("/*", StringComparison.Ordinal)) return declaration;
        var sb = new StringBuilder(declaration.Length);
        string rest = declaration;
        while (true)
        {
            int start = rest.IndexOf("/*", StringComparison.Ordinal);
            if (start < 0) break;
            sb.Append(rest, 0, start);
            int end = rest.IndexOf("*/", start + 2, StringComparison.Ordinal);
            if (end < 0) { rest = ""; break; }
            rest = rest[(end + 2)..];
        }
        sb.Append(rest);
        return sb.ToString();
    }

    // ── context (mirrors converter::Context) ────────────────────────────────
    internal sealed record Ctx
    {
        public HtmlConversionOptions Options { get; init; } = new();
        public bool ConvertAsInline { get; init; }
        public bool InTableCell { get; init; }
        public bool InListItem { get; init; }
        public bool InList { get; init; }
        public bool InOrderedList { get; init; }
        public int ListCounter { get; init; }
        public int ListDepth { get; init; }
        /// <summary>
        /// Cumulative width of every ancestor <c>&lt;li&gt;</c>'s own marker — the column at
        /// which this item's content starts. An ordered marker is wider than a bullet
        /// (<c>"10. "</c> is 4 columns), and a nested list has to be indented to its parent
        /// marker's actual content column or CommonMark reads it as a sibling rather than
        /// nested content.
        /// </summary>
        public int ListIndentColumns { get; init; }
        public int UlDepth { get; init; }
        public bool LooseList { get; init; }
        public bool PrevItemHadBlocks { get; init; }
        public bool InHeading { get; init; }
        public bool InCode { get; init; }
        public bool InParagraph { get; init; }
        public int BlockContentStart { get; init; }
        /// <summary>Where the text of an item, term or description starts: a break there breaks nothing.</summary>
        public (StringBuilder Output, int Start)? BreakOwner { get; init; }
        public int BlockquoteDepth { get; init; }
        public int InlineDepth { get; init; }
        public bool InStrong { get; init; }
        public bool InLink { get; init; }
        /// <summary>Inside a <c>select</c> or <c>datalist</c>, whose options are the words of one line.</summary>
        public bool InOptionList { get; init; }
        /// <summary>Inside <c>&lt;pre&gt;</c>, where line breaks are text.</summary>
        public bool InCodeBlock { get; init; }
        /// <summary>The buffer of the code span being read, and the links in it by their place there.</summary>
        public StringBuilder? CodeOutput { get; init; }
        public List<(int Start, int End, string Markdown)>? CodeLinks { get; init; }
        /// <summary>Inside a cell of a table written as a list of its rows.</summary>
        public bool InLayoutCell { get; init; }
        /// <summary>A table directly in this cell is written as a table, because it is moved out of the cell.</summary>
        public bool AllowNestedTable { get; init; }
        /// <summary>The cell is read for the document structure rather than for the output.</summary>
        public bool CaptureCellText { get; init; }
        /// <summary>The caller asked for plain text, so a cell's text carries no markup.</summary>
        public bool PlainText { get; init; }
        /// <summary>The buffer the enclosing block writes to; inline elements write to one of their own.</summary>
        public StringBuilder? BlockOutput { get; init; }
        /// <summary>Whether the document has written any text yet: white space before the first is nothing.</summary>
        public TextState State { get; init; } = new();
        public bool MeasureWidthOnly { get; init; }
        /// <summary>Records the headings, links and images written; absent in a pass that reads a cell again.</summary>
        public HtmlMeta.Collector? Meta { get; init; }
        // When set, every <table> handled contributes a 2D cell grid to this sink (mirrors the
        // crate's structure collector `push_table_data`): nested tables are emitted before their
        // parent, in the order the two cell-walks (render + collect) encounter them.
        public Action<HtmlTable>? TableEmit { get; init; }
        // When set, every <img> handled reports its (alt, src) to this sink (mirrors the crate's
        // structure collector `push_image`), so images inside table cells become image nodes.
        public Action<string?, string>? ImageEmit { get; init; }
        // When set, the block handlers report what they emit to this collector as they emit it,
        // which is how a node's text comes to be the markdown that block produced.
        public HtmlStructureCollector? Structure { get; init; }
    }

    internal sealed class TextState
    {
        public bool Written;
        public MediaEdge Media;
    }

    /// <summary>What the last nodes written began and ended with, where one of them is the text of a picture (<c>MediaBoundaryState</c>).</summary>
    internal record struct MediaEdge(bool Pending, char First, char Last, bool FirstIsMedia);

    // ── table grid emission (structure collector) ────────────────────────────
    /// <summary>
    /// Walk a parsed &lt;table&gt; node and emit a 2D cell grid for it and every nested table,
    /// mirroring the html-to-markdown crate's document-structure collector. Each grid is passed
    /// to <paramref name="emit"/>; nested tables are emitted before their enclosing table.
    /// </summary>
    public static void EmitTableTree(HNode table, Action<HtmlTable> emit,
        Action<string?, string>? imageEmit = null)
    {
        var ctx = new Ctx { TableEmit = emit, ImageEmit = imageEmit };
        var dummy = new StringBuilder();
        HandleTableWithContext(table, dummy, ctx);
    }

    /// <summary>
    /// collect_table_grid: the table's cells on a 2D grid, each rendered under an in-cell context.
    /// <para>
    /// Column positions are resolved by <see cref="Tables.GridFlatten"/> rather than by advancing
    /// through each row independently. Advancing per row ignores the columns a rowspan started
    /// earlier still covers, which slides every cell beneath one leftwards and out from under its
    /// header.
    /// </para>
    /// </summary>
    private static HtmlTable CollectGrid(HNode table, Ctx ctx)
    {
        var rows = new List<IReadOnlyList<GridCellSpan>>();
        foreach (var row in TableRows(table))
        {
            var cells = new List<GridCellSpan>();
            foreach (var cell in CollectTableCells(row))
            {
                var (colspan, rowspan) = GetColspanRowspan(cell);
                string content = ctx.PlainText ? CaptureText(cell, ctx) : RenderCellForGrid(cell, ctx);
                cells.Add(new GridCellSpan(content, colspan, rowspan, cell.Tag == "th"));
            }
            rows.Add(cells);
        }

        var (marked, _) = Tables.GridFlatten.FlattenWithRoles(
            rows, c => c.ColSpan, c => c.RowSpan, c => c.Content, c => c.IsHeader);
        var (flat, grid) = Tables.GridFlatten.FlattenWithRoles(
            rows, c => c.ColSpan, c => c.RowSpan, c => ScriptMarks.Drop(c.Content), c => c.IsHeader);
        var scripts = new List<TableCellAnnotation>();
        for (int row = 0; row < marked.Count; row++)
            for (int col = 0; col < marked[row].Count; col++)
            {
                ScriptMarks.ToAnnotations(marked[row][col], out var annotations);
                foreach (var annotation in annotations)
                    scripts.Add(new TableCellAnnotation { Row = (uint)row, Col = (uint)col, Annotation = annotation });
            }
        return new HtmlTable(flat, grid, scripts);
    }

    private readonly record struct GridCellSpan(string Content, int ColSpan, int RowSpan, bool IsHeader);

    /// <summary>What a cell or a caption says, without markup (<c>collect_grid_cell</c>).</summary>
    private static string CaptureText(HNode cell, Ctx ctx)
    {
        var scratch = new HtmlStructureCollector();
        var capture = scratch.BeginCapture(HtmlStructureCollector.CaptureKind.Paragraph);
        var buf = new StringBuilder();
        var cctx = ctx with { InTableCell = true, CaptureCellText = true, Structure = scratch, Meta = null, ImageEmit = null, TableEmit = null };
        foreach (var c in cell.Children) WalkNode(c, buf, cctx);
        return scratch.EndCapture(capture).Text;
    }

    // Cell content for the grid: walk children under in-cell context, normalize (keep newlines),
    // trim. Mirrors collect_grid_row's `normalize_whitespace(walk_node(children)).trim()`.
    private static string RenderCellForGrid(HNode cell, Ctx ctx)
    {
        var buf = new StringBuilder();
        // The collectors are detached for this walk. It runs after the table has already been
        // rendered — and recorded — and exists only to fill the grid returned from the text it
        // builds; leaving them attached records every link, image and nested table in a cell a
        // second time, into the very structure this walk is building.
        var cctx = ctx with { InTableCell = true, Structure = null, Meta = null, ImageEmit = null, TableEmit = null };
        foreach (var c in cell.Children) WalkNode(c, buf, cctx);
        return PlainStructureText(NormalizeWhitespaceKeepNewlines(WithoutMathmlComments(buf.ToString())).Trim());
    }

    /// <summary>
    /// Drops the comment <see cref="HandleMath"/> writes before an equation's text (<c>MATHML_COMMENT_RE</c>). The same
    /// words typed on a page are text: their <c>&lt;</c> is escaped.
    /// </summary>
    internal static string WithoutMathmlComments(string text)
    {
        const string Open = "<!-- MathML:";
        int at = text.IndexOf(Open, StringComparison.Ordinal);
        if (at < 0) return text;
        var sb = new StringBuilder(text.Length);
        int copied = 0;
        while (at >= 0)
        {
            int next = at + Open.Length;
            if (at == 0 || text[at - 1] != '\\')
            {
                int end = text.IndexOf("-->", next, StringComparison.Ordinal);
                if (end < 0) break;
                for (end += 3; end < text.Length && char.IsWhiteSpace(text[end]);) end++;
                sb.Append(text, copied, at - copied);
                copied = next = end;
            }
            at = text.IndexOf(Open, next, StringComparison.Ordinal);
        }
        return sb.Append(text, copied, text.Length - copied).ToString();
    }

    /// <summary>
    /// A cell's text without the backslash that keeps <c>&lt;b</c> from opening a tag in Markdown: the structure holds
    /// text, and each writer escapes it again (<c>extractors/html.rs::plain_structure_text</c>).
    /// </summary>
    private static string PlainStructureText(string text)
    {
        if (!text.Contains("\\<", StringComparison.Ordinal)) return text;
        var sb = new StringBuilder(text.Length);
        int backslashes = 0;
        for (int i = 0; i < text.Length; i++)
        {
            bool escapes = text[i] == '\\' && backslashes % 2 == 0;
            backslashes = text[i] == '\\' ? backslashes + 1 : 0;
            if (escapes && i + 2 < text.Length && text[i + 1] == '<' && (char.IsAsciiLetter(text[i + 2]) || text[i + 2] is '/' or '!' or '?')) continue;
            sb.Append(text[i]);
        }
        return sb.ToString();
    }

    // ── frontmatter (head_metadata.rs + main_helpers::extract_head_metadata) ─
    private static SortedDictionary<string, string> HeadMetadata(HNode root)
    {
        // The first tag of a key wins, comparing names of any letter case, as in a browser. A `meta` or canonical
        // `link` counts wherever it stands before the body's first content.
        var metadata = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Record(string key, string value)
        {
            if (seen.Add(key)) metadata[key] = value;
        }

        void RecordTitle(HNode node)
        {
            var title = new StringBuilder();
            foreach (var text in node.Children)
                if (text.Tag is null && !text.IsComment) title.Append(text.Text);
            Record("title", HtmlReferences.Text(title.ToString().Trim()));
        }

        bool seenHead = false;
        var pending = new Stack<(HNode Node, bool InHead)>();
        for (int i = root.Children.Count - 1; i >= 0; i--) pending.Push((root.Children[i], false));
        while (pending.TryPop(out var next))
        {
            var (node, inHead) = next;
            if (node.IsComment) continue;
            if (node.Tag is not { } tag)
            {
                if (string.IsNullOrWhiteSpace(HtmlReferences.Text(node.Text)) || pending.TryPeek(out var after) && after.Node.Tag == "html") continue;
                break;
            }
            if (tag == "head" && seenHead || seenHead && tag.Contains(':')) continue;
            if (tag is "html" or "head")
            {
                seenHead |= tag == "head";
                for (int i = node.Children.Count - 1; i >= 0; i--) pending.Push((node.Children[i], inHead || tag == "head"));
                continue;
            }
            if (tag is not ("base" or "basefont" or "bgsound" or "link" or "meta" or "noframes" or "noscript" or "script" or "style" or "template" or "title")) break;
            switch (tag)
            {
                case "meta" when DecodedAttr(node, "content") is { } content:
                    if (node.Attr("name") is { } name) Record($"meta-{name}", content);
                    if (node.Attr("property") is { } property) Record($"meta-{property}", content);
                    break;
                case "title" when inHead:
                    RecordTitle(node);
                    break;
                case "link" when node.Attr("rel")?.Contains("canonical", StringComparison.Ordinal) == true && DecodedAttr(node, "href") is { } canonical:
                    Record("canonical", canonical);
                    break;
                case "base" when DecodedAttr(node, "href") is { } address:
                    Record("base", address);
                    break;
            }
        }
        if (!seen.Contains("title") && FirstTitle(root, FindHead(root)) is { } first) RecordTitle(first);
        if (metadata.TryGetValue("title", out string? empty) && empty.Length == 0) metadata.Remove("title");
        return metadata;
    }

    /// <summary>The first title outside the head that is not a drawing's or of content nobody sees (<c>first_document_title</c>).</summary>
    private static HNode? FirstTitle(HNode root, HNode? head)
    {
        var pending = new Stack<HNode>([root]);
        while (pending.TryPop(out var node))
        {
            if (node.Tag == "title") return node;
            if (node == head || node.Tag is "svg" or "math" or "template" or "noscript" or "noembed" or "noframes") continue;
            for (int i = node.Children.Count - 1; i >= 0; i--) pending.Push(node.Children[i]);
        }
        return null;
    }

    private static string Frontmatter(SortedDictionary<string, string> metadata)
    {
        if (metadata.Count == 0) return "";

        var sb = new StringBuilder("---\n");
        foreach (var (key, value) in metadata)
        {
            AppendYamlScalar(sb, key);
            sb.Append(": ");
            AppendYamlScalar(sb, value);
            sb.Append('\n');
        }
        return sb.Append("---\n").ToString();
    }

    /// <summary>
    /// A string as one YAML scalar (<c>push_yaml_scalar</c>): plain when it reads back unchanged, else
    /// quoted. Names and values come from the page, and a line break or a <c>: </c> in one would otherwise
    /// change what the block says.
    /// </summary>
    private static void AppendYamlScalar(StringBuilder output, string value)
    {
        if (IsPlainYamlScalar(value)) { output.Append(value); return; }
        output.Append('"');
        foreach (var rune in value.EnumerateRunes())
            switch (rune.Value)
            {
                case '"': output.Append("\\\""); break;
                case '\\': output.Append(@"\\"); break;
                case '\n': output.Append(@"\n"); break;
                case '\r': output.Append(@"\r"); break;
                case '\t': output.Append(@"\t"); break;
                default:
                    if (IsYamlPrintable(rune)) output.Append(rune.ToString());
                    else output.Append(@"\u").Append(rune.Value.ToString("X4"));
                    break;
            }
        output.Append('"');
    }

    private static bool IsPlainYamlScalar(string value) =>
        value.Length > 0
        && !" -?:,[]{}#&*!|>'\"%@`".Contains(value[0])
        && value[^1] is not (' ' or ':')
        && !value.Contains(": ", StringComparison.Ordinal)
        && !value.Contains(" #", StringComparison.Ordinal)
        && value.EnumerateRunes().All(rune => rune.Value != '\t' && IsYamlPrintable(rune))
        && !YamlNonStringRe.IsMatch(value);

    private static bool IsYamlPrintable(Rune rune) =>
        rune.Value is '\t' or (>= ' ' and <= '~') or (>= 0xA0 and <= 0xD7FF) or (>= 0xE000 and <= 0xFFFD) or >= 0x10000
        && rune.Value is not (0x2028 or 0x2029 or 0xFEFF);

    /// <summary>What a YAML reader takes for null, a boolean, a number or a date (<c>yaml_non_string_scalar</c>).</summary>
    private static readonly Regex YamlNonStringRe = new(
        @"^(?:~|null|Null|NULL|true|True|TRUE|false|False|FALSE|yes|Yes|YES|no|No|NO|on|On|ON|off|Off|OFF|y|Y|n|N"
        + @"|[-+]?(?:0b[01_]+|0o[0-7]+|0x[0-9a-fA-F_]+|[0-9][0-9_]*(?::[0-5]?[0-9])*(?:\.[0-9_]*)?(?:[eE][-+]?[0-9]+)?"
        + @"|\.[0-9][0-9_]*(?:[eE][-+]?[0-9]+)?|\.(?:inf|Inf|INF))|\.(?:nan|NaN|NAN)"
        + @"|[0-9]{4}-[0-9]{1,2}-[0-9]{1,2}(?:(?:[Tt]|[ \t]+)[0-9]{1,2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]*)?"
        + @"(?:[ \t]*(?:Z|[-+][0-9]{1,2}(?::[0-9]{2})?))?)?|=|<<)\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static HNode? FindHead(HNode node)
    {
        if (node.Tag == "head") return node;
        foreach (var c in node.Children)
        {
            if (c.Tag is null) continue;
            var r = FindHead(c);
            if (r is not null) return r;
        }
        return null;
    }

    // ── main walker (converter/main.rs walk_node) ────────────────────────────
    internal static void WalkNode(HNode node, StringBuilder output, Ctx ctx)
    {
        if (node.IsComment) return;
        var state = ctx.State;
        var before = state.Media;
        state.Media = default;
        int start = output.Length;
        WriteNode(node, output, ctx);

        // The words of a picture stand apart from the words beside it (`finish_media_boundary`).
        if (output.Length <= start) { state.Media = before; return; }
        var now = state.Media;
        char first = output[start];
        char edge = char.IsWhiteSpace(first) || now.First == 0 ? first : now.First;
        if (now.Last == 0) now.Last = output[^1];
        if ((before.Pending || now.FirstIsMedia) && start > 0 && !char.IsWhiteSpace(output[start - 1])
            && before.Last is not ('(' or '[' or '{') && !char.IsWhiteSpace(edge) && !".,;:!?)]}".Contains(edge))
            output.Insert(start, ' ');
        if (before.First != 0) now.FirstIsMedia = before.FirstIsMedia;
        now.First = before.First != 0 ? before.First : edge;
        state.Media = now;
    }

    private static void MarkPictureText(string text, Ctx ctx)
    {
        foreach (char c in text)
            if (char.IsLetterOrDigit(c)) { ctx.State.Media = new MediaEdge(true, text[0], text[^1], true); return; }
    }

    private static void WriteNode(HNode node, StringBuilder output, Ctx ctx)
    {
        if (node.Tag is null)
        {
            SeparateFromBlock(node, output, ctx);
            ProcessTextNode(node, output, ctx);
            return;
        }

        string tag = node.Tag;

        // should_drop_for_preprocessing (Standard preset, remove_navigation + remove_forms)
        if (ShouldDrop(tag, node))
        {
            TrimTrailingWhitespace(output);
            return;
        }

        // hidden attribute stripping (strip_hidden_elements runs pre-parse in Rust)
        if (node.Attr("hidden") is not null) return;

        SeparateFromBlock(node, output, ctx);
        if (ctx.Structure is not { } structure) { DispatchTracked(tag, node, output, ctx); return; }

        // structure_capture.rs::begin_element / finish_element
        bool endsLoose = !ctx.ConvertAsInline && IsBlockElement(tag);
        if (endsLoose) structure.EndLooseParagraph();
        else BeginLooseParagraph(ctx);
        var suspended = tag is "ul" or "ol" ? structure.SuspendListItems() : null;
        HtmlStructureCollector.Capture? block = tag switch
        {
            "p" when !ctx.InTableCell && !ctx.InListItem && !ctx.ConvertAsInline => structure.BeginCapture(HtmlStructureCollector.CaptureKind.Paragraph),
            "h1" or "h2" or "h3" or "h4" or "h5" or "h6" when !ctx.InTableCell => structure.BeginCapture(HtmlStructureCollector.CaptureKind.Heading),
            "li" when !ctx.InTableCell => structure.BeginCapture(HtmlStructureCollector.CaptureKind.ListItem),
            _ => null,
        };
        int? annotation = AnnotationOf(node) is { } kind ? structure.BeginElement(kind) : null;

        DispatchTracked(tag, node, output, ctx);

        if (annotation is { } token) structure.EndElement(token);
        if (suspended is not null) foreach (var capture in suspended) capture.Suspended = false;
        if (block is not null)
        {
            var (text, annotations) = structure.EndCapture(block);
            switch (block.Kind)
            {
                case HtmlStructureCollector.CaptureKind.Heading:
                    if (text.Length > 0) structure.PushHeading((byte)(tag[1] - '0'), text, annotations);
                    break;
                case HtmlStructureCollector.CaptureKind.ListItem: structure.PushListItem(text, annotations); break;
                default: structure.PushParagraph(text, annotations); break;
            }
        }
        if (endsLoose) structure.EndLooseParagraph();
    }

    private static void BeginLooseParagraph(Ctx ctx)
    {
        if (!ctx.InTableCell && !ctx.InCodeBlock && !ctx.ConvertAsInline) ctx.Structure?.BeginLooseParagraph();
    }

    /// <summary>The inline markup an element stands for (<c>structure_text.rs::annotation_kind_for_tag</c>).</summary>
    private static AnnotationKind? AnnotationOf(HNode node) => node.Tag switch
    {
        "strong" or "b" => new() { Which = AnnotationKind.Tag.Bold },
        "em" or "i" => new() { Which = AnnotationKind.Tag.Italic },
        "u" or "ins" => new() { Which = AnnotationKind.Tag.Underline },
        "s" or "del" or "strike" => new() { Which = AnnotationKind.Tag.Strikethrough },
        "code" or "kbd" or "samp" => new() { Which = AnnotationKind.Tag.Code },
        "sub" => new() { Which = AnnotationKind.Tag.Subscript },
        "sup" => new() { Which = AnnotationKind.Tag.Superscript },
        "mark" => new() { Which = AnnotationKind.Tag.Highlight },
        "a" => new()
        {
            Which = AnnotationKind.Tag.Link,
            Url = DecodedAttr(node, "href") ?? "",
            Title = DecodedAttr(node, "title"),
        },
        _ => null,
    };

    /// <summary>Elements that start a block (<c>utility/escaping/block.rs::is_block_level_name</c>).</summary>
    private static bool IsBlockElement(string? tag) => tag is
        "address" or "article" or "aside" or "blockquote" or "canvas" or "center" or "dd" or "details" or "dialog"
        or "div" or "dl" or "dt" or "fieldset" or "figcaption" or "figure" or "footer" or "form"
        or "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "header" or "hgroup" or "hr" or "legend" or "li" or "main"
        or "menu" or "nav" or "ol" or "p" or "pre" or "search" or "section" or "summary" or "table" or "tfoot" or "ul";

    // ── text beside blocks (converter/main/block_boundary.rs) ────────────────
    /// <summary>Keeps the words of a block apart from what stands beside it where no line break does.</summary>
    private static void SeparateFromBlock(HNode node, StringBuilder output, Ctx ctx)
    {
        if (output.Length == 0 || ctx.InCode) return;
        if (IsBlockElement(node.Tag)) StripBreaks(output, Math.Min(ctx.BlockContentStart, output.Length));
        if (ctx.ConvertAsInline && !ctx.InTableCell)
        {
            if (char.IsWhiteSpace(output[^1])) return;
            if (!StartsWithBlock(node, ctx.InLink) && !(IsInlineContent(node) && PreviousContentBlock(node, ctx.InLink) is not null)) return;
            output.Append(' ');
            AppendSemantic(" ", ctx);
            return;
        }
        if (ctx.InTableCell)
        {
            if (node.Tag == "br" || !IsInlineContent(node)) return;
            if (node.Tag is null && node.Text.Length > 0 && char.IsWhiteSpace(node.Text[0])) return;
            if (PreviousContentBlock(node, false) is not { } block || block == "table") return;
            SeparateBlockInCell(output, ctx);
            return;
        }
        if (ctx.InListItem)
        {
            if (node.Tag is "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "blockquote") { StartLineInItem(output, ctx); return; }
            // Text after a block of an item (`separate_in_list_item`): still the item's, so in its column.
            if (node.Parent?.Tag is "ul" or "ol" || output.Length < 2 || output[^1] != '\n' || !IsInlineContent(node)) return;
            if (PreviousContentBlock(node, false) is not { } before) return;
            if (before is not ("h1" or "h2" or "h3" or "h4" or "h5" or "h6") && output[^2] != '\n') output.Append('\n');
            output.Append(' ', ctx.ListIndentColumns);
            return;
        }
        if (!ctx.InList && output.Length >= 2 && output[^1] == '\n' && output[^2] != '\n'
            && IsInlineContent(node) && PreviousContentBlock(node, false) is not null)
            output.Append('\n');
    }

    /// <summary>A block of an item after its first content: a line of its own, in the item's column.</summary>
    private static void StartLineInItem(StringBuilder output, Ctx ctx)
    {
        if (EndsWithBareMarker(output) || output[^1] != '\n' && LastLineIsBlank(output)) return;
        TrimTrailingWhitespace(output);
        if (output[^1] != '\n') output.Append('\n');
        output.Append(' ', ctx.ListIndentColumns);
    }

    private static bool IsInlineContent(HNode node) =>
        !node.IsComment && (node.Tag is null ? !string.IsNullOrWhiteSpace(node.Text) : IsInlineElement(node.Tag));

    /// <summary>Whether the first content of a node, inside the inline elements around it, is a block.</summary>
    private static bool StartsWithBlock(HNode node, bool intoCode)
    {
        for (var at = node; at is not null; at = at.Children.Find(c => !c.IsComment && (c.Tag is not null || !string.IsNullOrWhiteSpace(c.Text))))
        {
            if (IsBlockElement(at.Tag)) return true;
            if (at.Tag is "code" or "kbd" or "samp" or "tt" && !intoCode) return false;
        }
        return false;
    }

    /// <summary>The block that directly precedes a node's content, looking into inline elements; null after text.</summary>
    private static string? PreviousContentBlock(HNode node, bool intoCode)
    {
        if (node.Parent is not { } parent) return null;
        var siblings = parent.Children;
        int i = node.Index - 1;
        while (i >= 0)
        {
            var s = siblings[i--];
            if (s.IsComment || s.Tag is null && string.IsNullOrWhiteSpace(s.Text)) continue;
            if (IsBlockElement(s.Tag)) return s.Tag;
            if (s.Tag is null || !IsInlineElement(s.Tag) || s.Children.Count == 0) return null;
            if (s.Tag is "code" or "kbd" or "samp" or "tt" && !intoCode) return null;
            siblings = s.Children;
            i = siblings.Count - 1;
        }
        return null;
    }

    private static void AppendSemantic(string text, Ctx ctx)
    {
        ctx.Meta?.AppendText(text, ctx.InCode);
        if (ctx.Structure is not { } structure) return;
        if (ctx.InHeading && !ctx.InCode) structure.AppendHeadingText(text);
        else structure.AppendText(text);
    }

    /// <summary>Whatever an element writes, a picture too, ends the white space before the document's first content (<c>end_fresh_block_start</c>).</summary>
    private static void DispatchTracked(string tag, HNode node, StringBuilder output, Ctx ctx)
    {
        int start = output.Length;
        Dispatch(tag, node, output, ctx);
        if (ctx.MeasureWidthOnly) return;
        for (int i = start; !ctx.State.Written && i < output.Length; i++) ctx.State.Written = !char.IsWhiteSpace(output[i]);
    }

    private static void Dispatch(string tag, HNode node, StringBuilder output, Ctx ctx)
    {
        if (ctx.InHeading && tag is "p" or "section" or "article" or "nav" or "aside" or "header" or "footer" or "main" or "form")
        {
            HandleDiv(node, output, ctx);
            return;
        }
        switch (tag)
        {
            case "h1": case "h2": case "h3": case "h4": case "h5": case "h6":
                HandleHeading(tag, node, output, ctx);
                break;
            case "p":
                HandleParagraph(node, output, ctx);
                break;
            case "strong": case "b":
                HandleStrong(node, output, ctx);
                break;
            case "em": case "i":
                HandleEmphasis(node, output, ctx);
                break;
            case "code":
                HandleInlineCode(node, output, ctx);
                break;
            case "kbd": case "samp": case "tt":
                HandleKbdSamp(node, output, ctx);
                break;
            case "del": case "s": case "strike":
                HandleStrikethrough(node, output, ctx);
                break;
            case "mark":     // HighlightStyle::DoubleEqual (default) → ==…==
                HandleHighlight(node, output, ctx);
                break;
            case "u" or "ins" when ctx.Options.UnderlineSymbol.Length > 0 && !ctx.InCode:
                HandleUnderline(node, output, ctx);
                break;
            case "u": case "ins": case "small": case "bdi": case "bdo":
            case "rb": case "rtc":
                WalkChildren(node, output, ctx);
                break;
            case "abbr":
                HandleAbbr(node, output, ctx);
                break;
            case "sub": case "sup":
                HandleSubSup(node, output, ctx);
                break;
            // `<cite>` has a handler in `semantic/attributes.rs` that italicizes it, but
            // `converter/main.rs` never dispatches to it — the tag falls through to the unknown
            // handler, so a citation keeps its own inline markup and gains none.
            case "var": case "dfn":
                HandleEmphasis(node, output, ctx);
                break;
            case "q":
                HandleQ(node, output, ctx);
                break;
            case "span":
                HandleSpan(node, output, ctx);
                break;
            case "a":
                HandleLink(node, output, ctx);
                break;
            case "img":
                HandleImg(node, output, ctx);
                break;
            case "br":
                HandleBr(output, ctx);
                break;
            case "hr":
                HandleHr(node, output, ctx);
                break;
            case "div": case "address": case "search": case "hgroup": case "center": case "menu":
                HandleDiv(node, output, ctx);
                break;
            case "pre":
                HandlePre(node, output, ctx);
                break;
            case "blockquote":
                HandleBlockquote(node, output, ctx);
                break;
            case "table":
                // During an outer table's width-measurement pre-pass, don't recurse into the
                // nested table handler (which would emit its grid and launch its own pre-pass);
                // fall back to descendant text content, matching the crate (issue #406).
                if (ctx.MeasureWidthOnly) { output.Append(TextContent(node)); break; }
                HandleTableWithContext(node, output, ctx);
                break;
            case "caption":
                break; // handled inside table
            case "ul":
                HandleList(node, output, ctx, ordered: false);
                break;
            case "ol":
                HandleList(node, output, ctx, ordered: true);
                break;
            case "li":
                HandleLi(node, output, ctx);
                break;
            case "dl":
                HandleDl(node, output, ctx);
                break;
            case "dt":
                HandleDt(node, output, ctx);
                break;
            case "dd":
                HandleDd(node, output, ctx);
                break;
            case "article": case "section": case "aside": case "header":
            case "footer": case "main": case "nav":
                HandleSectioning(node, output, ctx);
                break;
            case "figure":
                HandleFigure(node, output, ctx);
                break;
            case "figcaption":
                HandleFigcaption(node, output, ctx);
                break;
            case "details": case "dialog":
                HandleDiv(node, output, ctx);
                break;
            case "summary":
                HandleSummary(node, output, ctx);
                break;
            // A table walks its own rows and cells, so a part met here is stray: its tag is ignored, its text kept.
            case "time": case "data":
            case "thead": case "tbody": case "tfoot": case "tr": case "th": case "td":
                WalkChildren(node, output, ctx);
                break;
            case "wbr": case "source": case "track": case "param": case "col": case "colgroup":
                break; // no-op outside table context
            case "head": case "script": case "style":
                break; // metadata / non-content
            // `<template>` is an inert, unrendered document fragment per the HTML spec, and
            // `<noscript>` content only renders with scripting disabled — never true for a
            // Markdown conversion, which mirrors a scripting-enabled browser. Neither may reach
            // the output, even though a no-JS fallback `<img>` is sometimes the page's only copy
            // of that image. A `title` names the document wherever it stands.
            case "template": case "noscript": case "title":
                break; // inert / scripting-disabled-only content
            case "meta": case "link": case "base":
                break; // void metadata elements: no children to render
            case "html": case "body":
                WalkChildren(node, output, ctx);
                break;
            case "math":
                HandleMath(node, output, ctx);
                break;
            case "svg":
                HandleSvg(node, output, ctx);
                break;
            case "audio": case "video": case "picture": case "iframe":
                HandleMedia(tag, node, output, ctx);
                break;
            case "object": case "embed": case "canvas": case "map": case "area":
                HandleUnknown(node, output, ctx);  // no arm upstream either — the unknown handler
                break;
            case "form": case "fieldset": case "legend": case "label": case "input":
            case "textarea": case "select": case "option": case "optgroup": case "button":
            case "progress": case "meter": case "output": case "datalist":
                HandleFormElement(tag, node, output, ctx);
                break;
            default:
                HandleUnknown(node, output, ctx);
                break;
        }
    }

    private static void WalkChildren(HNode node, StringBuilder output, Ctx ctx)
    {
        foreach (var c in node.Children) WalkNode(c, output, ctx);
    }

    // ── preprocessing drop (preprocessing_helpers::should_drop_for_preprocessing) ─
    private static bool ShouldDrop(string tag, HNode node) => tag == "header" && IsPageHeader(node) || ShouldDropForPreprocessing(
        tag, node.Attr("role"), node.Attr("aria-label"), node.Attr("class"), node.Attr("id"));

    /// <summary>A <c>header</c> of the body is the page's; one of an article, a section or the main content is content (<c>is_page_header</c>).</summary>
    internal static bool IsPageHeader(HNode header)
    {
        bool inBody = false;
        for (var at = header.Parent; at is not null; at = at.Parent)
        {
            if (at.Tag is "article" or "section" or "main") return false;
            inBody |= at.Tag == "body";
        }
        return inBody;
    }

    private static readonly string[] NavKeywords =
    {
        "nav", "navigation", "navbar", "breadcrumbs", "breadcrumb", "toc", "sidebar",
        "sidenav", "menu", "menubar", "mainmenu", "subnav", "tabs", "tablist", "toolbar",
        "pager", "pagination", "skipnav", "skip-link", "skiplinks", "site-nav", "site-menu",
        "site-header", "site-footer", "topbar", "bottombar", "masthead", "vector-nav",
        "vector-header", "vector-footer",
    };

    private static bool HasNavigationHint(HNode node) =>
        HasNavigationHint(node.Attr("role"), node.Attr("aria-label"), node.Attr("class"), node.Attr("id"));

    /// <summary>
    /// Whether an element's attributes mark it as navigation chrome. Shared with the metadata
    /// scanner, which sees attribute strings rather than nodes but has to drop exactly what
    /// preprocessing drops — otherwise a sidebar's heading is collected as a document heading.
    /// </summary>
    internal static bool HasNavigationHint(string? role, string? ariaLabel, string? cls, string? id)
    {
        if (role is not null && role is "navigation" or "menubar" or "tablist" or "toolbar") return true;
        if (ariaLabel is not null)
        {
            string lower = ariaLabel.ToLowerInvariant();
            foreach (var kw in new[] { "navigation", "menu", "contents", "table of contents", "toc" })
                if (lower.Contains(kw, StringComparison.Ordinal)) return true;
        }
        return AttrTokenMatches(cls) || AttrTokenMatches(id);
    }

    /// <summary>
    /// Whether preprocessing removes this element outright: every form and every nav, and a
    /// header, footer or aside that carries a navigation hint.
    /// </summary>
    internal static bool ShouldDropForPreprocessing(string tag, string? role, string? ariaLabel, string? cls, string? id)
    {
        if (tag is "form" or "nav") return true;
        if (tag is "header" or "footer" or "aside") return HasNavigationHint(role, ariaLabel, cls, id);
        return false;
    }

    private static bool AttrTokenMatches(string? value)
    {
        if (value is null) return false;
        foreach (var token in value.Split(new[] { ' ', '\t', '\n', '\r', '\f' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var sb = new StringBuilder(token.Length);
            foreach (char c in token) sb.Append(c is '_' or ':' or '.' or '/' ? '-' : char.ToLowerInvariant(c));
            if (Array.IndexOf(NavKeywords, sb.ToString()) >= 0) return true;
        }
        return false;
    }

    // ── text node (converter/text_node.rs, Normalized whitespace mode, no escaping) ─
    private static bool IsCollapsible(char c) => c is ' ' or '\t' or '\n' or '\r';

    private static bool SpaceIsOwed(StringBuilder output) => output.Length == 0 || output[^1] is not (' ' or '\n');

    /// <summary>Only white space, a form feed apart, which is a character of the text.</summary>
    private static bool IsBlankText(string text)
    {
        foreach (char c in text) if (!char.IsWhiteSpace(c) || c == '\f') return false;
        return true;
    }

    private static void ProcessTextNode(HNode node, StringBuilder output, Ctx ctx)
    {
        string text = HtmlReferences.Text(node.Text);
        if (text.Length == 0) return;
        if (!ctx.InCode && text.Contains('\r')) text = text.Replace("\r\n", "\n").Replace('\r', '\n');

        bool fresh = !ctx.State.Written && !ctx.ConvertAsInline && !ctx.InTableCell && !ctx.InListItem;
        if (IsBlankText(text))
        {
            int start = output.Length;
            EmitWhitespace(node, text, output, ctx, fresh);
            if (output.Length > start) AppendSemantic(output.ToString(start, output.Length - start), ctx);
            return;
        }

        BeginLooseParagraph(ctx);
        string semantic, written;
        if (ctx.InCode)
        {
            semantic = written = ctx.InCodeBlock ? text : text.Replace('\n', ' ').Replace('\r', ' ');
        }
        else if (ctx.InTableCell)
        {
            semantic = NormalizeCellWhitespace(text);
            if (semantic.StartsWith(' ') && !SpaceIsOwed(output)) semantic = semantic[1..];
            written = MarkdownEscapes.Text(semantic, asterisks: ctx.InStrong).Replace("|", "\\|");
        }
        else
        {
            semantic = ProcessNormalized(node, text, output, ctx, fresh);
            written = MarkdownEscapes.Text(semantic);
        }

        if (!ctx.MeasureWidthOnly) ctx.State.Written = true;
        EmitRunningText(node, written, output, ctx);
        AppendSemantic(semantic, ctx);
    }

    /// <summary>The indentation of a source line is not text (<c>text.rs::normalize_block_whitespace</c>).</summary>
    private static string DropLineIndents(string text) => text.Replace("\n ", "\n");

    /// <summary>Writes text and keeps its first line from opening a block (<c>text_node.rs::push_running_text</c>).</summary>
    private static void EmitRunningText(HNode node, string text, StringBuilder output, Ctx ctx)
    {
        if (ctx.InCode) { output.Append(text); return; }
        if (ctx.InListItem && !ctx.InTableCell) IndentListLine(output, ctx);
        int start = output.Length;
        AppendRunningText(text, output, ctx);
        if (!ctx.ConvertAsInline && !ctx.InHeading && !ctx.InTableCell && ReferenceEquals(output, ctx.BlockOutput))
            MarkdownEscapes.BlockStart(output, start, ctx.InListItem, NextSiblingIsInlineTag(node));
        MarkdownEscapes.ContinuationLineStart(output, start);
    }

    private static void AppendRunningText(string text, StringBuilder output, Ctx ctx)
    {
        if (!ctx.InListItem || ctx.InTableCell) { output.Append(text); return; }
        if (!text.Contains('\n')) { output.Append(text); return; }
        if (!text.Contains("\n\n"))
        {
            for (int at = 0; at < text.Length;)
            {
                int end = text.IndexOf('\n', at);
                end = end < 0 ? text.Length : end + 1;
                output.Append(text, at, end - at);
                at = end;
                if (at < text.Length) IndentListLine(output, ctx);
            }
            return;
        }
        var parts = text.Split("\n\n");
        for (int i = 0; i < parts.Length; i++)
        {
            if (i > 0) output.Append("\n\n").Append(' ', 4 * ctx.ListDepth);
            string part = parts[i];
            if (i > 0) part = part.TrimStart();
            if (i < parts.Length - 1) part = part.TrimEnd();
            output.Append(part);
        }
    }

    /// <summary>A line of a list item starts at the column of the item's content (<c>indent_list_item_line_start</c>).</summary>
    private static void IndentListLine(StringBuilder output, Ctx ctx)
    {
        if (!ctx.ConvertAsInline && EndsWith(output, "\n") && !EndsWith(output, "\n\n")) output.Append(' ', ctx.ListIndentColumns);
    }

    private static void EmitWhitespace(HNode node, string text, StringBuilder output, Ctx ctx, bool fresh)
    {
        if (ctx.InCode) { output.Append(text); return; }
        bool own = ReferenceEquals(output, ctx.BlockOutput);
        if (ctx.InParagraph && own && output.Length == ctx.BlockContentStart) return;

        bool newline = text.Contains('\n');
        string? next = NextSiblingTag(node);
        if (next == "img" && PrevSiblingTag(node) == "img") { output.Append(newline ? '\n' : ' '); return; }
        if (fresh) return;

        if (newline)
        {
            if (output.Length == 0)
            {
                if (ctx.State.Written && ctx.InlineDepth > 0) output.Append(' ');
                return;
            }
            if (EndsWith(output, "\n\n") || next is not null && !IsInlineElement(next)) return;
            string keptSpace = text.Trim(' ', '\t', '\n', '\r');
            if (keptSpace.Length == 1) output.Append(keptSpace);
            else if ((next is not null || keptSpace.Length > 1 || SpaceFollowsEnclosing(node)) && SpaceIsOwed(output)) output.Append(' ');
        }
        else if (text.AsSpan().ContainsAnyExcept(" \t\r"))
            output.Append(SpaceIsOwed(output) ? text : text.TrimStart(' ', '\t', '\r'));
        else if (!(own && (output.Length == 0 || output[^1] == '\n')) && !EndsWith(output, " ") && !EndsWith(output, HardBreak))
            output.Append(' ');
    }

    /// <summary>Whether inline content follows the inline elements a node ends (<c>newline_span_needs_separating_space</c>).</summary>
    private static bool SpaceFollowsEnclosing(HNode node)
    {
        for (var at = node.Parent; at is { Tag: { } tag, Parent: { } parent } && IsInlineElement(tag); at = parent)
            for (int i = at.Index + 1; i < parent.Children.Count; i++)
            {
                var s = parent.Children[i];
                if (s.IsComment || s.Tag is null && string.IsNullOrWhiteSpace(s.Text)) continue;
                return s.Tag is null || IsInlineElement(s.Tag);
            }
        return false;
    }

    /// <summary>Whether a <c>br</c> comes next once the elements a node ends are closed.</summary>
    private static bool BreakFollowsEnclosing(HNode node)
    {
        for (var at = node.Parent; at is { Parent: { } parent }; at = parent)
            for (int i = at.Index + 1; i < parent.Children.Count; i++)
            {
                var s = parent.Children[i];
                if (s.IsComment || s.Tag is null && string.IsNullOrWhiteSpace(s.Text)) continue;
                return s.Tag == "br";
            }
        return false;
    }

    private static string ProcessNormalized(HNode node, string text, StringBuilder output, Ctx ctx, bool fresh)
    {
        bool blankLine = text.EndsWith("\n\n", StringComparison.Ordinal);
        var final = new StringBuilder(text.Length + 2);
        if (EndsWith(output, HardBreak) && UnicodeIndent(text) is { Length: > 0 } indent) final.Append(indent);
        else if (char.IsWhiteSpace(text[0]) && text[0] != '\f' && !fresh && (SpaceIsOwed(output) || KeepsUnicodeSpace(node, text, output)))
            final.Append(' ');
        final.Append(DropLineIndents(NormalizeWhitespaceKeepNewlines(text.Trim())));

        if (blankLine) final.Append("\n\n");
        else if (text[^1] is ' ' or '\t' || IsUnicodeSpace(text[^1])) final.Append(' ');
        else if (text[^1] == '\n')
        {
            if (output.Length - Math.Min(ctx.BlockContentStart, output.Length) >= 2 && EndsWith(output, "\n\n")) { }
            else if (text.Contains("\n\n", StringComparison.Ordinal)) final.Append('\n');
            else
            {
                bool running = ctx.InlineDepth > 0 || ctx.ConvertAsInline || ctx.InParagraph;
                string? next = NextSiblingTag(node);
                if (next == "br") { }
                else if (running || next is not null && IsInlineElement(next)) final.Append(' ');
                else if (next is not null || !BreakFollowsEnclosing(node)) final.Append('\n');
            }
        }
        return final.ToString();
    }

    /// <summary>The white space a line starts with, when some of it does not collapse (<c>unicode_line_indent</c>).</summary>
    private static string UnicodeIndent(string text)
    {
        int end = 0;
        bool kept = false;
        while (end < text.Length && char.IsWhiteSpace(text[end]) && text[end] != '\f') kept |= IsUnicodeSpace(text[end++]);
        if (!kept) return "";
        var indent = new StringBuilder(end);
        foreach (char c in text.AsSpan(0, end))
        {
            if (!IsCollapsible(c)) indent.Append(c);
            else if (indent.Length > 0 && indent[^1] != ' ') indent.Append(' ');
        }
        return indent.ToString();
    }

    /// <summary>Whether a no-break space after an empty element, or a span that ends in a space, stays beside the space written.</summary>
    private static bool KeepsUnicodeSpace(HNode node, string text, StringBuilder output)
    {
        if (output.Length == 0 || output[^1] != ' ' || UnicodeIndent(text).Length == 0 || node.Parent is not { } parent) return false;
        int i = node.Index - 1;
        while (i >= 0 && parent.Children[i].IsComment) i--;
        if (i < 0 || parent.Children[i] is not { Tag: { } tag } before || tag == "br") return false;
        HNode? last = null;
        foreach (var at in Descendants(before))
            if (at.Tag is null && !at.IsComment && at.Text.AsSpan().Trim().Length > 0) last = at;
        if (last is null) return tag is "span" or "option" or "optgroup";
        return tag == "span" && char.IsWhiteSpace(HtmlReferences.Text(last.Text)[^1]);
    }

    // ── heading (block/heading.rs) ────────────────────────────────────────────
    private static void HandleHeading(string tag, HNode node, StringBuilder output, Ctx ctx)
    {
        int level = tag[^1] - '0';
        if (level is < 1 or > 6) level = 1;

        bool needsLeadingSep = !ctx.InTableCell && !ctx.InListItem && !ctx.ConvertAsInline
            && ctx.BlockquoteDepth == 0 && output.Length > 0 && !EndsWith(output, "\n\n");
        if (needsLeadingSep)
        {
            TrimTrailingWhitespace(output);
            output.Append("\n\n");
        }

        if (ctx.InTableCell) SeparateBlockInCell(output, ctx);

        var text = new StringBuilder();
        var hctx = ctx with { InHeading = true, ConvertAsInline = true };
        ctx.Meta?.BeginHeading();
        foreach (var c in node.Children) WalkNode(c, text, hctx);

        string trimmed = text.ToString().Trim();
        ctx.Meta?.EndHeading(node, level, trimmed.Length > 0);
        if (trimmed.Length == 0) return;
        string normalized = NormalizeHeadingText(trimmed);
        PushHeading(output, ctx, level, normalized);
    }

    internal static string NormalizeHeadingText(string text)
    {
        if (!text.Contains('\n') && !text.Contains('\r')) return text;
        var sb = new StringBuilder(text.Length);
        bool pendingSpace = false;
        foreach (char ch in text)
        {
            if (ch is '\n' or '\r') { if (sb.Length > 0) pendingSpace = true; }
            else if ((ch == ' ' || ch == '\t') && pendingSpace) { }
            else
            {
                if (pendingSpace)
                {
                    if (sb.Length == 0 || sb[^1] != ' ') sb.Append(' ');
                    pendingSpace = false;
                }
                sb.Append(ch);
            }
        }
        return sb.ToString();
    }

    internal static void PushHeading(StringBuilder output, Ctx ctx, int level, string text)
    {
        if (text.Length == 0) return;
        if (ctx.ConvertAsInline) { output.Append(text); return; }
        if (ctx.InTableCell)
        {
            SeparateBlockInCell(output, ctx);
            output.Append(text);
            return;
        }
        if (ctx.InListItem)
        {
            if (EndsWith(output, "\n"))
            {
                output.Append(' ', ctx.ListDepth);
            }
            else if (!EndsWith(output, " ") && output.Length > 0) output.Append(' ');
        }
        else if (output.Length > 0 && !EndsWith(output, "\n\n"))
        {
            if (EndsWith(output, "\n")) output.Append('\n');
            else { TrimTrailingWhitespace(output); output.Append("\n\n"); }
        }

        string suffix = ctx.InListItem || ctx.BlockquoteDepth > 0 ? "\n" : "\n\n";
        output.Append('#', level).Append(' ').Append(MarkdownEscapes.Heading(text)).Append(suffix);
    }

    // ── paragraph (block/paragraph.rs) ────────────────────────────────────────
    private static void HandleParagraph(HNode node, StringBuilder output, Ctx ctx)
    {
        int contentStart = output.Length;

        bool isTableContinuation = ctx.InTableCell && output.Length > 0 && !EndsWith(output, "|") && !EndsWith(output, "\n");
        bool isListContinuation = ctx.InListItem && output.Length > 0 && !EndsWithBareMarker(output);
        bool afterCodeBlock = EndsWith(output, "```\n");
        // Inside a blockquote, sibling blocks (heading, list, table, pre) manage their own
        // trailing spacing and self-terminate without a blank line. The case that still needs
        // a separator is a paragraph straight after bare inline text, which leaves no trailing
        // newline at all — without one the "> " prefixing pass merges the two into a single
        // line. Requiring *no* trailing newline (rather than no blank line) keeps the compact
        // heading-then-paragraph style intact.
        bool needsLeadingSep = !ctx.InTableCell && !ctx.InListItem && !ctx.ConvertAsInline
            && output.Length > 0 && !afterCodeBlock
            && (ctx.BlockquoteDepth > 0 ? !EndsWith(output, "\n") : !EndsWith(output, "\n\n"));

        if (isTableContinuation)
        {
            EmitTableCellBreak(output, ctx);
        }
        else if (isListContinuation)
        {
            StartBlockInListItem(output, ctx);
        }
        else if (needsLeadingSep)
        {
            TrimTrailingWhitespace(output);
            output.Append("\n\n");
        }

        var pctx = ctx with { InParagraph = true, BlockContentStart = output.Length, BlockOutput = output, BreakOwner = null };

        var children = node.Children;
        for (int i = 0; i < children.Count; i++)
        {
            var child = children[i];
            if (child.Tag is null && !child.IsComment && child.Text.Trim().Length == 0
                && i > 0 && i < children.Count - 1
                && IsEmptyInlineElement(children[i - 1]) && IsEmptyInlineElement(children[i + 1])
                && !(children[i - 1].Tag == "img" && children[i + 1].Tag == "img"))
                continue;
            WalkNode(child, output, pctx);
        }

        StripBreaks(output, pctx.BlockContentStart);
        bool hasContent = output.Length > contentStart;
        if (hasContent && !ctx.ConvertAsInline && !ctx.InTableCell)
            output.Append("\n\n");
    }

    private static bool IsEmptyInlineElement(HNode n) =>
        n.Tag is "br" or "hr" or "img" or "input" or "meta" or "link";

    // ── div (block/div.rs) ───────────────────────────────────────────────────
    private static void HandleDiv(HNode node, StringBuilder output, Ctx ctx)
    {
        if (ctx.ConvertAsInline)
        {
            // The blocks of a heading are its words (`div.rs::open_inline`).
            int from = output.Length;
            bool apart = ctx.InHeading && from > 0 && !char.IsWhiteSpace(output[^1]);
            WalkChildren(node, output, ctx);
            if (apart && from < output.Length && !char.IsWhiteSpace(output[from])) output.Insert(from, ' ');
            if (ctx.InHeading && output.Length > 0 && !char.IsWhiteSpace(output[^1])) output.Append(' ');
            return;
        }

        int contentStart = output.Length;
        int keptLength = contentStart;
        while (ctx.InListItem && keptLength > 0 && output[keptLength - 1] is ' ' or '\t') keptLength--;
        string kept = output.ToString(keptLength, contentStart - keptLength);

        bool isTableContinuation = ctx.InTableCell && output.Length > 0 && !EndsWith(output, "|") && !EndsWith(output, "\n");
        bool isListContinuation = ctx.InListItem && output.Length > 0 && !EndsWithBareMarker(output);
        bool needsLeadingSep = !ctx.InTableCell && !ctx.InListItem && !ctx.ConvertAsInline
            && output.Length > 0 && !EndsWith(output, "\n\n");

        if (isTableContinuation)
        {
            EmitTableCellBreak(output, ctx);
        }
        else if (isListContinuation)
        {
            StartBlockInListItem(output, ctx);
        }
        else if (needsLeadingSep)
        {
            TrimTrailingWhitespace(output);
            output.Append("\n\n");
        }

        int childrenStart = output.Length;
        WalkChildren(node, output, ctx with { BlockContentStart = output.Length, BlockOutput = output, BreakOwner = null });
        StripBreaks(output, Math.Min(contentStart, output.Length));
        // An empty block of an item leaves the item as it was.
        if (ctx.InListItem && output.Length == childrenStart && output.Length >= keptLength)
        {
            output.Length = keptLength;
            output.Append(kept);
        }

        bool hasContent = output.Length > contentStart;
        if (!hasContent) return;

        if (contentStart == 0 && StartsWith(output, "\n") && !StartsWith(output, "\n\n"))
            output.Remove(0, 1);
        TrimTrailingWhitespace(output);

        if (ctx.InTableCell) { }
        else if (ctx.InListItem)
        {
            if (isListContinuation)
            {
                if (!EndsWith(output, "\n")) output.Append('\n');
            }
            else if (!EndsWith(output, "\n\n"))
            {
                if (EndsWith(output, "\n")) output.Append('\n');
                else output.Append("\n\n");
            }
        }
        else if (!ctx.ConvertAsInline)
        {
            if (EndsWith(output, "\n\n")) { }
            else if (EndsWith(output, "\n")) output.Append('\n');
            else output.Append("\n\n");
        }
    }

    // ── inline: strong / em (inline/emphasis.rs) ─────────────────────────────
    private static void HandleStrong(HNode node, StringBuilder output, Ctx ctx) =>
        HandleWrapped(node, output, ctx, ctx.InStrong ? "" : "**", ctx.InStrong ? "" : "**",
            ctx with { InlineDepth = ctx.InlineDepth + 1, InStrong = true });

    private static void HandleEmphasis(HNode node, StringBuilder output, Ctx ctx)
    {
        if (HandleWrapped(node, output, ctx, "*", "*", ctx with { InlineDepth = ctx.InlineDepth + 1 }) || ctx.InCode) return;
        bool caret = (node.Attr("class") ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Contains("caret");
        if (caret && !EndsWith(output, " ")) output.Append(" > ");
    }

    private static void HandleStrikethrough(HNode node, StringBuilder output, Ctx ctx) =>
        HandleWrapped(node, output, ctx, "~~", "~~");

    // ins / mark → ==content== (marks.rs handle_inserted / handle_mark, DoubleEqual default)
    private static void HandleHighlight(HNode node, StringBuilder output, Ctx ctx) =>
        HandleWrapped(node, output, ctx, "==", "==");

    /// <summary>
    /// A start tag as the symbol (<c>&lt;u&gt;</c>, <c>&lt;span class="underline"&gt;</c>) closes with the end tag
    /// of its element, any other symbol with itself (<c>marks.rs::resolve_underline_delimiters</c>).
    /// </summary>
    private static void HandleUnderline(HNode node, StringBuilder output, Ctx ctx)
    {
        string open = ctx.Options.UnderlineSymbol, close = open;
        if (open.StartsWith('<') && !open.StartsWith("</", StringComparison.Ordinal))
        {
            int end = open.AsSpan(1).IndexOfAny(" \t\n\r>/");
            string name = end < 0 ? open[1..] : open.Substring(1, end);
            if (name.Length > 0) close = $"</{name}>";
        }
        HandleWrapped(node, output, ctx, open, close);
    }

    /// <summary>Reads the children into a buffer and writes them between two marks; false when there was nothing in them.</summary>
    private static bool HandleWrapped(HNode node, StringBuilder output, Ctx ctx, string open, string close, Ctx? inner = null)
    {
        if (ctx.InCode) { WalkChildren(node, output, ctx); return true; }
        var content = new StringBuilder();
        foreach (var c in node.Children) WalkNode(c, content, inner ?? ctx);
        WriteWrapped(node, output, ctx, content.ToString(), open, close);
        return content.Length > 0;
    }

    /// <summary>
    /// Text between two marks (<c>inline/wrapped.rs::emit_wrapped_inline</c>): the white space at its ends and the
    /// line breaks it starts with stand outside them, and each block of it gets marks of its own.
    /// </summary>
    private static void WriteWrapped(HNode node, StringBuilder output, Ctx ctx, string content, string open, string close)
    {
        if (open.Length > 0 && NeedsBlockWrapping(content)) { WrapBlocks(output, content, open, close); return; }
        content = MoveLeadingBreaks(output, content, ctx);
        if (content.Length == 0) return;
        if (content == "\n")
        {
            if (!StartsInlineText(output, ctx)) output.Append(HardBreak);
            return;
        }
        var (prefix, suffix, trimmed) = ChompInline(content);
        if (trimmed.Length == 0)
        {
            string blank = suffix.Length > 1 ? suffix : prefix + suffix;
            if (blank.Length > 0 && (blank[0] != ' ' || SpaceIsOwed(output))) output.Append(blank);
            return;
        }
        if (IsUnicodeSpace(content[0])) prefix = " ";
        if (IsUnicodeSpace(content[^1])) suffix = " ";
        if (prefix != " " || SpaceIsOwed(output)) output.Append(prefix);
        if (prefix.Length > 0 || !JoinsMark(output, open, node)) output.Append(open);
        output.Append(trimmed).Append(close);
        AppendInlineSuffix(output, suffix, true, node);
    }

    /// <summary>
    /// Takes the mark that closed the element before this one of the same kind off, so that <c>&lt;b&gt;a&lt;/b&gt;&lt;b&gt;b&lt;/b&gt;</c>
    /// is one bold run: <c>**a****b**</c> is not Markdown (<c>content.rs::merge_adjacent_emphasis</c>).
    /// </summary>
    private static bool JoinsMark(StringBuilder output, string mark, HNode node)
    {
        if (mark.Length == 0 || output.Length <= mark.Length || !EndsWith(output, mark)) return false;
        char symbol = mark[0];
        if (mark.AsSpan().ContainsAnyExcept(symbol) || output[^(mark.Length + 1)] is var before && (before == symbol || before == '\\')) return false;
        if (MarkFamily(PrevSiblingTag(node)) is not { } family || family != MarkFamily(node.Tag)) return false;
        output.Length -= mark.Length;
        return true;
    }

    private static string? MarkFamily(string? tag) => tag switch
    {
        "strong" or "b" => "strong",
        "em" or "i" or "cite" or "dfn" or "var" => "em",
        "del" or "s" or "strike" => "del",
        "ins" or "mark" or "u" => tag,
        "code" or "kbd" or "samp" => "code",
        _ => null,
    };

    private static bool StartsInlineText(StringBuilder output, Ctx ctx) => ctx.BreakOwner is { } owner
        ? ReferenceEquals(owner.Output, output) && owner.Start == output.Length
        : ReferenceEquals(ctx.BlockOutput, output) && ctx.BlockContentStart == output.Length;

    /// <summary>Writes the breaks a run of marked text starts with before its mark (<c>move_leading_hard_breaks</c>).</summary>
    private static string MoveLeadingBreaks(StringBuilder output, string content, Ctx ctx)
    {
        if (ctx.InTableCell) return content;
        int at = 0, breaks = 0;
        while (true)
        {
            int next = at;
            while (next < content.Length && content[next] is ' ' or '\t') next++;
            if (string.CompareOrdinal(content, next, HardBreak, 0, HardBreak.Length) == 0) next += HardBreak.Length;
            else if (next < content.Length && content[next] == '\n') next++;
            else break;
            at = next;
            breaks++;
        }
        if (breaks == 0) return content;
        bool drop = StartsInlineText(output, ctx);
        if (content.AsSpan(at).IsWhiteSpace()) return drop ? content[at..] : content;
        for (; breaks > 0 && !drop; breaks--)
        {
            IndentItemLine(output, ctx);
            output.Append(HardBreak);
            if (breaks == 1) IndentItemLine(output, ctx);
        }
        return content[at..].TrimStart(' ', '\t');
    }

    /// <summary>Whether marks around the whole of a text would stand around several blocks (<c>needs_block_wrapping</c>).</summary>
    private static bool NeedsBlockWrapping(string content)
    {
        string trimmed = content.Trim();
        if (IsHeading(trimmed) && !trimmed.Contains('\n')) return true;
        if (!content.Contains("\n\n", StringComparison.Ordinal)) return false;
        foreach (string block in content.Split("\n\n"))
        {
            if (block.Contains('\n')) return false;
            int indent = block.Length - block.AsSpan().TrimStart(" \t").Length;
            if (!IsHeading(block) && BlockPrefixLength(block) != indent) return false;
        }
        return true;

        static bool IsHeading(string block) => block.AsSpan().TrimStart(" \t") is ['#', ..] && BlockPrefixLength(block) > block.Length - block.AsSpan().TrimStart(" \t").Length;
    }

    private static void WrapBlocks(StringBuilder output, string content, string open, string close)
    {
        var (prefix, suffix, trimmed) = ChompInline(content);
        output.Append(prefix);
        bool first = true;
        foreach (string block in trimmed.Split("\n\n"))
        {
            if (!first) output.Append("\n\n");
            first = false;
            int start = BlockPrefixLength(block), end = block.AsSpan().TrimEnd(" \t").Length;
            if (end <= start) { output.Append(block); continue; }
            output.Append(block, 0, start).Append(open).Append(block, start, end - start).Append(close).Append(block, end, block.Length - end);
        }
        output.Append(suffix);
    }

    /// <summary>How long the quote, item or heading marker a block starts with is (<c>markdown_block_prefix_len</c>).</summary>
    private static int BlockPrefixLength(string block)
    {
        int at = 0;
        while (at < block.Length && block[at] is ' ' or '\t') at++;
        while (string.CompareOrdinal(block, at, "> ", 0, 2) == 0) at += 2;
        bool SpaceAt(int i) => i < block.Length && block[i] is ' ' or '\t';
        if (at < block.Length && block[at] is '-' or '+' or '*' && SpaceAt(at + 1)) return at + 2;
        int digits = at;
        while (digits < block.Length && char.IsAsciiDigit(block[digits])) digits++;
        if (digits > at && digits < block.Length && block[digits] is '.' or ')' && SpaceAt(digits + 1)) return digits + 2;
        int hashes = at;
        while (hashes < block.Length && block[hashes] == '#' && hashes - at < 6) hashes++;
        return hashes > at && hashes < block.Length && block[hashes] == ' ' ? hashes + 1 : at;
    }

    // sub/sup between marks the callers resolve (typography.rs; see ScriptMarks)
    private static void HandleSubSup(HNode node, StringBuilder output, Ctx ctx) =>
        HandleWrapped(node, output, ctx, ScriptMarks.Open(node.Tag == "sup").ToString(), ScriptMarks.Close(node.Tag == "sup").ToString());

    private static void HandleQ(HNode node, StringBuilder output, Ctx ctx)
    {
        var content = new StringBuilder();
        foreach (var c in node.Children) WalkNode(c, content, ctx);
        string trimmed = content.ToString().Trim();
        if (trimmed.Length > 0) output.Append('"').Append(trimmed).Append('"');
    }

    private static void HandleSpan(HNode node, StringBuilder output, Ctx ctx)
    {
        // An hOCR word carries no whitespace of its own, so one is put back between words.
        if ((node.Attr("class") ?? "").Contains("ocrx_word", StringComparison.Ordinal)
            && output.Length > 0 && !EndsWith(output, " ") && !EndsWith(output, "\t") && !EndsWith(output, "\n"))
            output.Append(' ');

        WalkChildren(node, output, ctx);
    }

    // ── inline code (inline/code.rs) ─────────────────────────────────────────
    private static void HandleInlineCode(HNode node, StringBuilder output, Ctx ctx)
    {
        if (ctx.InCode) { WalkChildren(node, output, ctx); return; }
        var content = new StringBuilder();
        var links = Descendants(node).Any(n => n.Tag == "a" && n.Attr("href") is not null) ? new List<(int Start, int End, string Markdown)>() : null;
        var cctx = ctx with { InCode = true, CodeOutput = content, CodeLinks = links };
        foreach (var c in node.Children) WalkNode(c, content, cctx);
        string s = content.ToString();
        if (s.Trim().Length == 0) return;

        // A link cannot stand inside a code span, so the code is cut around it (`code_block.rs::emit_inline_code_with_links`).
        bool written = false;
        int at = 0;
        foreach (var (start, end, markdown) in links ?? [])
        {
            Write(s[at..start]);
            output.Append(markdown);
            written = true;
            at = end;
        }
        Write(s[at..]);

        void Write(string code)
        {
            foreach (string line in code.Split('\n'))
            {
                if (line.Length == 0) continue;
                if (written && !ReferenceEquals(code, line)) output.Append(ctx.InTableCell || ctx.InHeading ? " " : HardBreak);
                if (!written && !line.Contains('`') && line.Trim(' ').Length > 0 && JoinsMark(output, "`", node)) output.Append(line).Append('`');
                else RenderCodeWithEscaping(line, output);
                written = true;
            }
        }
    }

    private static void HandleKbdSamp(HNode node, StringBuilder output, Ctx ctx)
    {
        var content = new StringBuilder();
        var cctx = ctx.InCode ? ctx : ctx with { InCode = true };
        foreach (var c in node.Children) WalkNode(c, content, cctx);
        string normalized = NormalizeWhitespaceKeepNewlines(content.ToString());
        var (prefix, suffix, trimmed) = ChompInline(normalized);
        if (normalized.Trim().Length > 0)
        {
            output.Append(prefix);
            if (prefix.Length > 0 || !JoinsMark(output, "`", node)) output.Append('`');
            output.Append(trimmed).Append('`');
            AppendInlineSuffix(output, suffix, trimmed.Length > 0, node);
        }
        else if (normalized.Length > 0)
        {
            output.Append(prefix);
            AppendInlineSuffix(output, suffix, false, node);
        }
    }

    /// <summary>Length of the longest consecutive run of <paramref name="marker"/>.</summary>
    private static int LongestConsecutiveRun(string content, char marker)
    {
        int max = 0, cur = 0;
        foreach (char c in content)
        {
            if (c == marker) { cur++; if (cur > max) max = cur; }
            else cur = 0;
        }
        return max;
    }

    /// <summary>Minimum length of a Markdown code fence per CommonMark.</summary>
    private const int MinFenceLength = 3;

    /// <summary>
    /// The smallest backtick-run length, from 1 up, that does not occur as a run inside
    /// <paramref name="content"/>.
    /// </summary>
    /// <remarks>
    /// CommonMark closes an inline code span at the next backtick string of the <em>same</em>
    /// length as the opening delimiter (6.1) — a longer or shorter run never matches — so the
    /// delimiter only has to avoid a run length that actually appears. Taking the longest run
    /// plus one over-escapes: content holding one length-2 run and no length-1 run is fine with
    /// a single backtick. A fenced block is the other rule, and needs the longest run plus one,
    /// because its close matches on <em>any</em> run at least as long as the fence.
    /// </remarks>
    private static int MinSafeCodeSpanDelimiterLength(string content)
    {
        var runLengths = new HashSet<int>();
        int cur = 0;
        foreach (char c in content)
        {
            if (c == '`') cur++;
            else { if (cur > 0) runLengths.Add(cur); cur = 0; }
        }
        if (cur > 0) runLengths.Add(cur);

        int candidate = 1;
        while (runLengths.Contains(candidate)) candidate++;
        return candidate;
    }

    private static void RenderCodeWithEscaping(string trimmed, StringBuilder output)
    {
        bool containsBacktick = trimmed.Contains('`');
        char? first = trimmed.Length > 0 ? trimmed[0] : null;
        char? last = trimmed.Length > 0 ? trimmed[^1] : null;
        bool allSpaces = trimmed.Length > 0 && trimmed.All(c => c == ' ');
        bool needsDelimiterSpaces = allSpaces
            || first == '`' || last == '`'
            || (first == ' ' && last == ' ' && containsBacktick);

        int numBackticks = containsBacktick ? MinSafeCodeSpanDelimiterLength(trimmed) : 1;

        output.Append('`', numBackticks);
        if (needsDelimiterSpaces) output.Append(' ');
        output.Append(trimmed);
        if (needsDelimiterSpaces) output.Append(' ');
        output.Append('`', numBackticks);
    }

    // ── link (handlers/link.rs) ──────────────────────────────────────────────
    /// <summary>An attribute's value with its character references resolved (<c>utility/attributes.rs::decoded_attribute</c>).</summary>
    private static string? DecodedAttr(HNode node, string name) => node.Attr(name) is { } value ? HtmlReferences.Attribute(value) : null;

    private static string? TitleOf(HNode node) => DecodedAttr(node, "title") is { Length: > 0 } title ? title : null;

    private static void HandleLink(HNode node, StringBuilder output, Ctx ctx)
    {
        string? hrefRaw = node.Attr("href");
        string? title = TitleOf(node);

        if (hrefRaw is null)
        {
            WalkChildren(node, output, ctx);
            return;
        }

        string href = SanitizeMarkdownUrl(HtmlReferences.Attribute(hrefRaw));

        if (ctx.InLink) { WalkChildren(node, output, ctx); return; }
        if (ctx.InCode)
        {
            var code = new StringBuilder();
            WalkChildren(node, code, ctx);
            string raw = code.ToString();
            if (ctx.CodeLinks is { } links && ReferenceEquals(output, ctx.CodeOutput) && href.Length > 0 && raw.Length > 0)
            {
                var span = new StringBuilder();
                RenderCodeWithEscaping(raw.Replace('\n', ' '), span);
                var link = new StringBuilder();
                AppendMarkdownLink(link, EscapeLinkLabel(span.ToString()), href, title);
                links.Add((output.Length, output.Length + raw.Length, link.ToString()));
            }
            ctx.Meta?.AddLink(node, href, raw.Trim(), title);
            output.Append(raw);
            return;
        }

        var (inlineLabel, sawBlock) = CollectLinkLabelText(node);
        // Without block descendants that sweep visited exactly the nodes the whole-subtree text
        // would, and decoded them the same way, so its text is reused rather than walking the
        // `<a>` a second time.
        string rawText = NormalizeWhitespaceKeepNewlines(sawBlock ? ReadableText(node) : inlineLabel).Trim();

        bool isAutolink = href.Length > 0 && HasUriScheme(href)
            && (rawText == href || (href.StartsWith("mailto:", StringComparison.Ordinal) && rawText == href[7..]));
        if (isAutolink)
        {
            output.Append('<');
            output.Append(href.StartsWith("mailto:", StringComparison.Ordinal) && rawText == href[7..] ? rawText : href);
            output.Append('>');
            return;
        }

        // single heading child → heading wrapping the link
        var single = FindSingleHeadingChild(node);
        if (single is not null)
        {
            var (level, heading) = single.Value;
            var htext = new StringBuilder();
            var hctx = ctx with { InHeading = true, ConvertAsInline = true };
            WalkNode(heading, htext, hctx);
            string trimmedHeading = htext.ToString().Trim();
            if (trimmedHeading.Length > 0)
            {
                var linkBuf = new StringBuilder();
                AppendMarkdownLink(linkBuf, EscapeLinkLabel(trimmedHeading), href, title);
                PushHeading(output, ctx, level, linkBuf.ToString());
                return;
            }
        }

        string label;
        string edges = "";
        if (sawBlock)
        {
            var content = new StringBuilder();
            var lctx = ctx with { InlineDepth = ctx.InlineDepth + 1, ConvertAsInline = true, InLink = true };
            bool afterImage = false;
            foreach (var child in node.Children)
            {
                int at = content.Length;
                WalkNode(child, content, lctx);
                if (content.Length == at) continue;
                bool isImage = child.Tag is "img" or "picture" or "svg";
                if ((isImage || afterImage) && WordsTouchAt(content, at)) content.Insert(at, ' ');
                afterImage = isImage;
            }
            edges = content.ToString();
            if (edges.AsSpan().Trim().Length == 0) edges = inlineLabel;
        }
        else
        {
            var content = new StringBuilder();
            var lctx = ctx with { InlineDepth = ctx.InlineDepth + 1, InLink = true };
            foreach (var child in node.Children) WalkNode(child, content, lctx);
            edges = content.ToString();
        }
        label = NormalizeLinkLabel(edges);

        // `rawText` is already the whole-subtree text when `sawBlock`, so this one fallback
        // covers both the block and the inline case.
        if (label.Length == 0 && rawText.Length > 0)
            label = NormalizeLinkLabel(rawText);
        if (label.Length == 0 && !LeadsNowhereElse(node, href) && AccessibleName(node, title) is { } name)
            label = NormalizeLinkLabel(MarkdownEscapes.Text(name));
        // An address that is itself an inline data: URL goes the way of the image it could be.
        bool dropAddress = InlineDataTreatment(ctx, href) != InlineDataMedia.Keep;
        // A link that holds only empty text wrappers has no words to give, and its address is none of the page's.
        bool emptyWrappers = node.Children.Exists(child => child.Tag is not null || !child.IsComment && child.Text.Length > 0) && node.Children.All(child => IsEmptyTextWrapper(child, 0));
        if (label.Length == 0 && href.Length > 0 && (node.Children.Count > 0 || node.HeldComment) && !emptyWrappers && !dropAddress)
            label = LeadsNowhereElse(node, href) ? "" : MarkdownEscapes.Text(href);

        if (label == "^" && href.StartsWith('#')) label = "↑";
        if (ctx.InListItem && ctx.ListIndentColumns > 0 && label.Contains('\n'))
            label = string.Join("\n" + new string(' ', ctx.ListIndentColumns), label.Split('\n').Select((line, at) => at == 0 ? line : line.TrimStart(' ', '\t')));
        ctx.Meta?.AddLink(node, href, label, title);
        if (label.Length == 0 && LeadsNowhereElse(node, href)) return;
        if (sawBlock && output.Length > 0 && !char.IsWhiteSpace(output[^1]) && PrevSiblingTag(node) == "a") output.Append(' ');

        // White space at the ends of a label separates the words around the link, also when the label is nothing
        // else (`link_label_edges`, `write_link_with_edges`).
        string outer = label.Length == 0 && emptyWrappers ? inlineLabel : edges;
        var (before, after) = LabelEdges(outer);
        if (before && output.Length > 0 && SpaceIsOwed(output)) output.Append(' ');
        if (href.Length == 0 || dropAddress) output.Append(label);
        else AppendMarkdownLink(output, EscapeLinkLabel(label), href, title);
        if (after && label.Length > 0)
            AppendInlineSuffix(output, " ", true, node);
    }

    /// <summary>Whether the words before and after a place run into each other there (<c>words_touch_at</c>).</summary>
    private static bool WordsTouchAt(StringBuilder text, int at) => at > 0 && at < text.Length
        && !char.IsWhiteSpace(text[at - 1]) && !char.IsWhiteSpace(text[at])
        && text[at - 1] is not ('(' or '[' or '{') && text[at] is not ('.' or ',' or ';' or ':' or '!' or '?' or ')' or ']' or '}');

    /// <summary>Whether white space, not a line break, stands at the ends of a label (<c>utility/content.rs::link_label_edges</c>).</summary>
    private static (bool Before, bool After) LabelEdges(string label)
    {
        int start = 0, end = label.Length;
        while (start < end && label[start] != '\n' && char.IsWhiteSpace(label[start])) start++;
        bool before = start > 0;
        if (string.CompareOrdinal(label, start, "\n", 0, 1) == 0 && start < end || string.CompareOrdinal(label, start, HardBreak, 0, HardBreak.Length) == 0) before = false;
        while (end > start && label[end - 1] != '\n' && char.IsWhiteSpace(label[end - 1])) end--;
        return (before, end < label.Length && end > start && label[end - 1] != '\n');
    }

    /// <summary>What a link without words says of itself: its <c>aria-label</c>, else its <c>title</c> (<c>link_accessible_name</c>).</summary>
    private static string? AccessibleName(HNode node, string? title)
    {
        string? label = DecodedAttr(node, "aria-label")?.Trim();
        if (string.IsNullOrEmpty(label)) label = title?.Trim();
        return string.IsNullOrEmpty(label) ? null : label;
    }

    /// <summary>Whether a link goes to a place on its own page (<c>leads_nowhere_else</c>).</summary>
    private static bool LeadsNowhereElse(HNode node, string href) =>
        href.StartsWith('#') && (href.Length > 1 || node.Children.Any(child => !IsEmptyTextWrapper(child, 0)));

    /// <summary>
    /// Whether a link's child is white space or a wrapper around nothing else (<c>empty_text_wrapper_child</c>). An
    /// <c>i</c> or a <c>div</c> with a class is an icon a style sheet draws, so it is not empty.
    /// </summary>
    private static bool IsEmptyTextWrapper(HNode node, int depth)
    {
        if (node.IsComment) return true;
        if (node.Tag is null) return HtmlReferences.Text(node.Text).Trim().Length == 0;
        return depth < 32
            && (node.Tag is "span" or "b" or "strong" or "em" or "mark" or "del" or "s" or "strike" or "ins" or "u" or "small"
                    or "sub" or "sup" or "code" or "kbd" or "samp"
                || node.Tag is "i" or "div" && node.Attr("class") is null)
            && node.Children.All(child => IsEmptyTextWrapper(child, depth + 1));
    }

    private static InlineDataMedia InlineDataTreatment(Ctx ctx, string address) =>
        address.AsSpan().TrimStart().StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            ? ctx.Options.InlineDataMedia
            : InlineDataMedia.Keep;

    private static void AppendMarkdownLink(StringBuilder output, string label, string href, string? title)
    {
        output.Append('[').Append(label).Append("](");
        AppendUrlDestination(output, href, title is not null);
        if (title is not null)
        {
            output.Append(" \"");
            AppendEscapedMarkdownTitle(output, title);
            output.Append('"');
        }
        output.Append(')');
    }

    /// <summary>
    /// Whether every <c>)</c> in a destination is matched by a preceding <c>(</c>, and every
    /// <c>(</c> is closed. A raw Markdown destination may hold parentheses only as a properly
    /// nested balanced pair (CommonMark 6.3) — counting the two separately calls <c>")("</c>
    /// balanced, which it is not.
    /// </summary>
    private static bool ParensAreBalanced(string href)
    {
        int depth = 0;
        foreach (char c in href)
        {
            if (c == '(') depth++;
            else if (c == ')' && --depth < 0) return false;
        }
        return depth == 0;
    }

    /// <summary>
    /// Append a Markdown destination — the <c>(...)</c> body, without the parens themselves.
    /// Shared by the link and image handlers so a destination is treated the same whichever
    /// element produced it.
    /// </summary>
    private static void AppendUrlDestination(StringBuilder output, string dest, bool titleFollows)
    {
        if (dest.Length == 0) { output.Append("<>"); return; }
        if (dest[0] != '#') dest = PercentEncodeNonAscii(dest);
        dest = EscapeEntityAmpersands(dest);
        // An address is one line: a line break in the source would end the destination.
        dest = dest.Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ');
        if (dest.Contains(' '))
        {
            // An angle-bracket destination may hold raw parentheses, but a raw `<`, `>` or an
            // unescaped `\` — which would otherwise merge with the next escaped character and
            // un-escape it — closes the wrap early, so all three are escaped inside it.
            output.Append('<');
            foreach (char c in dest)
            {
                if (c == '\\') output.Append("\\\\");
                else if (c == '<') output.Append("\\<");
                else if (c == '>') output.Append("\\>");
                else output.Append(c);
            }
            output.Append('>');
            return;
        }
        if (!ParensAreBalanced(dest))
        {
            output.Append(dest.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)"));
            return;
        }
        for (int i = 0; i < dest.Length; i++)
        {
            // A backslash before punctuation reads as an escape of it.
            if (dest[i] == '\\' && (i == dest.Length - 1 ? !titleFollows : char.IsAscii(dest[i + 1]) && (char.IsPunctuation(dest[i + 1]) || char.IsSymbol(dest[i + 1]))))
                output.Append('\\');
            output.Append(dest[i]);
        }
    }

    private static string PercentEncodeNonAscii(string url)
    {
        if (Ascii.IsValid(url)) return url;
        var encoded = new StringBuilder(url.Length + 16);
        foreach (byte b in Encoding.UTF8.GetBytes(url))
            if (b < 0x80) encoded.Append((char)b);
            else encoded.Append('%').Append(b.ToString("X2"));
        return encoded.ToString();
    }

    /// <summary>Keeps an ampersand that would start a character reference in Markdown (<c>link_url.rs::escape_entity_ampersands</c>).</summary>
    private static string EscapeEntityAmpersands(string text)
    {
        if (!text.Contains('&')) return text;
        var escaped = new StringBuilder(text.Length + 8);
        for (int i = 0; i < text.Length; i++)
        {
            escaped.Append(text[i]);
            if (text[i] != '&') continue;
            int name = i + 1 < text.Length && text[i + 1] == '#' ? i + 2 : i + 1, end = name;
            while (end < text.Length && char.IsAsciiLetterOrDigit(text[end]) && end - name < 32) end++;
            if (end == name || end >= text.Length || text[end] != ';') continue;
            string reference = text[i..(end + 1)];
            if (HtmlReferences.Text(reference) != reference) escaped.Append("amp;");
        }
        return escaped.ToString();
    }

    /// <summary>
    /// Escape a title for interpolation into a double-quoted <c>"..."</c>. Backslashes go first:
    /// a title ending in a literal <c>\</c> would otherwise make the closing <c>"</c> read as an
    /// escaped quote, letting the title — and the destination after it — run into the rest of
    /// the document.
    /// </summary>
    private static void AppendEscapedMarkdownTitle(StringBuilder output, string text)
    {
        text = EscapeEntityAmpersands(text);
        if (!text.Contains('\\') && !text.Contains('"')) { output.Append(text); return; }
        output.Append(text.Replace("\\", "\\\\").Replace("\"", "\\\""));
    }

    private static (int level, HNode node)? FindSingleHeadingChild(HNode node)
    {
        (int, HNode)? found = null;
        foreach (var child in node.Children)
        {
            if (child.IsComment) return null;
            if (child.Tag is null)
            {
                if (child.Text.Trim().Length > 0) return null;
                continue;
            }
            int level = child.Tag switch
            {
                "h1" => 1, "h2" => 2, "h3" => 3, "h4" => 4, "h5" => 5, "h6" => 6, _ => 0,
            };
            if (level == 0) return null;
            if (found is not null) return null;
            found = (level, child);
        }
        return found;
    }

    // collect_link_label_text: inline text of children skipping block descendants
    private static readonly HashSet<string> BlockLevelForLabel = new(StringComparer.Ordinal)
    {
        "p", "div", "blockquote", "pre", "table", "ul", "ol", "li", "dl", "dt", "dd",
        "h1", "h2", "h3", "h4", "h5", "h6", "section", "article", "aside", "header",
        "footer", "main", "nav", "figure", "figcaption", "hr",
    };

    private static (string text, bool sawBlock) CollectLinkLabelText(HNode node)
    {
        var text = new StringBuilder();
        bool sawBlock = false;
        var stack = new Stack<HNode>();
        for (int i = node.Children.Count - 1; i >= 0; i--) stack.Push(node.Children[i]);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            if (n.IsComment) continue;
            if (n.Tag is null) { text.Append(HtmlReferences.Text(n.Text)); continue; }
            if (n.Tag is "script" or "style" or "template" or "noscript") continue;
            if (BlockLevelForLabel.Contains(n.Tag)) { sawBlock = true; continue; }
            for (int i = n.Children.Count - 1; i >= 0; i--) stack.Push(n.Children[i]);
        }
        return (text.ToString(), sawBlock);
    }

    internal static string NormalizeLinkLabel(string label)
    {
        if (label.AsSpan().Trim().Length == 0) return "";
        // Hard breaks stay; every other white space run is one space (`normalize_link_label`).
        const string Break = HardBreak;
        string[] lines = label.Split(Break);
        for (int i = 0; i < lines.Length; i++)
            lines[i] = NormalizeWhitespaceKeepNewlines(lines[i].Replace('\n', ' ').Replace('\r', ' '));
        lines[0] = lines[0].TrimStart();
        lines[^1] = lines[^1].TrimEnd();
        int first = 0, last = lines.Length - 1;
        while (first < last && lines[first].Length == 0) first++;
        while (first < last && lines[last].Length == 0) last--;
        string text = string.Join(Break, lines, first, last - first + 1);
        // Two breaks in a row would read as a blank line, which ends the paragraph and the link with it.
        return (first > 0 ? Break : "") + text.Replace(Break + Break, Break + "\\\n") + (last < lines.Length - 1 ? Break : "");
    }

    private static string EscapeLinkLabel(string text) => MarkdownEscapes.LinkLabel(text);

    internal static bool HasUriScheme(string href)
    {
        if (href.Length == 0 || !char.IsAsciiLetter(href[0])) return false;
        for (int i = 1; i < href.Length; i++)
        {
            char c = href[i];
            if (c == ':') return true;
            if (!(char.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '.')) return false;
        }
        return false;
    }

    private static string SanitizeMarkdownUrl(string url)
    {
        int mid = url.IndexOf("](", StringComparison.Ordinal);
        if (mid < 0) return url;
        if (!url[..mid].Contains('[')) return url;
        int parenStart = mid + 2;
        int relEnd = url.IndexOf(')', parenStart);
        if (relEnd < 0 || parenStart >= relEnd) return url;
        return url[parenStart..relEnd];
    }

    // ── MathML (media/svg.rs) ────────────────────────────────────────────────
    /// <summary>
    /// Emit a `&lt;math&gt;` element as its serialized source in an HTML comment followed by its
    /// text content, which is what the extractor reads the equations back out of.
    /// </summary>
    private static void HandleMath(HNode node, StringBuilder output, Ctx ctx)
    {
        string textContent = MathText(node);
        if (textContent.Length == 0) return;

        // Inside a text, the formula's characters stay in it; one that stands alone is recovered from the source.
        if (ctx.Structure is { } structure && (ctx.InParagraph || ctx.InHeading || ctx.InListItem || ctx.InTableCell || structure.HasActiveCaptureWithContent))
            AppendSemantic(textContent, ctx);

        bool isDisplayBlock = node.Attr("display") == "block";
        bool separated = isDisplayBlock && !ctx.InParagraph && !ctx.ConvertAsInline;

        if (separated) output.Append("\n\n");
        output.Append("<!-- MathML: ").Append(SerializeElement(node)).Append(" --> ").Append(textContent);
        if (separated) output.Append("\n\n");
    }

    /// <summary>
    /// What a formula says on one line (<c>utility/math.rs::text_content</c>): the source's line breaks separate
    /// nothing, a fraction is <c>a/b</c>, a power <c>x^2</c>, with brackets around an operand of several parts, and
    /// <c>semantics</c> gives its presentation, not its annotations.
    /// </summary>
    private static string MathText(HNode math)
    {
        var sb = new StringBuilder();
        var steps = new Stack<(HNode? Node, string Mark, bool InMath)>();
        steps.Push((math, "", true));
        while (steps.TryPop(out var step))
        {
            if (step.Node is not { } node) { sb.Append(step.Mark); continue; }
            if (node.IsComment) continue;
            if (node.Tag is not { } tag) { AppendWords(sb, HtmlReferences.Text(node.Text)); continue; }

            bool inMath = step.InMath || tag == "math";
            if (inMath && IsMathToken(tag)) { AppendWords(sb, TextContent(node)); continue; }
            var elements = node.Children.FindAll(c => c.Tag is not null);
            if (inMath && tag is "mfrac" or "msup" && elements.Count == 2
                && !node.Children.Exists(c => !c.IsComment && c.Tag is null && HtmlReferences.Text(c.Text).AsSpan().Trim().Length > 0))
            {
                Operand(elements[1]);
                steps.Push((null, tag == "mfrac" ? "/" : "^", true));
                Operand(elements[0]);
                continue;
            }
            if (inMath && tag == "semantics")
            {
                if (elements.Count > 0) steps.Push((elements[0], "", inMath));
                continue;
            }
            bool html = tag == "annotation-xml" && node.Attr("encoding")?.ToLowerInvariant() is "text/html" or "application/xhtml+xml";
            for (int i = node.Children.Count - 1; i >= 0; i--) steps.Push((node.Children[i], "", inMath && !html));
        }
        return sb.ToString().Trim();

        void Operand(HNode node)
        {
            bool atomic = node.Tag is { } tag && IsMathToken(tag) && IsAtomic(TextContent(node).Trim());
            if (!atomic) steps.Push((null, ")", true));
            steps.Push((node, "", true));
            if (!atomic) steps.Push((null, "(", true));
        }
    }

    private static bool IsMathToken(string tag) => tag is "mi" or "mo" or "mn" or "mtext" or "ms";

    /// <summary>One letter or digit, or a number.</summary>
    private static bool IsAtomic(string token)
    {
        if (token.Length == 0) return false;
        if (new System.Globalization.StringInfo(token).LengthInTextElements == 1 && token.EnumerateRunes().All(Rune.IsLetterOrDigit)) return true;
        return token.Any(char.IsAsciiDigit) && token.All(c => char.IsAsciiDigit(c) || c == '.') && token.Count(c => c == '.') <= 1;
    }

    private static void AppendWords(StringBuilder sb, string text)
    {
        bool first = true;
        foreach (string word in text.Split((char[])[' ', '\t', '\n', '\r', '\f'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!first) sb.Append(' ');
            sb.Append(word);
            first = false;
        }
    }

    /// <summary>
    /// An abbreviation spells itself out: its text, then its <c>title</c> in parentheses
    /// (`inline/semantic/typography.rs::handle_abbreviation`).
    /// </summary>
    private static void HandleAbbr(HNode node, StringBuilder output, Ctx ctx)
    {
        var content = new StringBuilder();
        foreach (var c in node.Children) WalkNode(c, content, ctx);
        string trimmed = content.ToString().Trim();
        if (trimmed.Length == 0) return;
        output.Append(trimmed);
        string title = (DecodedAttr(node, "title") ?? "").Trim();
        if (title.Length > 0) output.Append(" (").Append(title).Append(')');
    }

    // ── embedded media (media/embedded.rs) ───────────────────────────────────
    /// <summary>
    /// A media element markdown cannot embed becomes a link to its source, plus whatever
    /// fallback content it wrapped; a <c>&lt;picture&gt;</c> reduces to the first
    /// <c>&lt;img&gt;</c> it holds (`converter/media/embedded.rs`).
    /// </summary>
    private static void HandleMedia(string tag, HNode node, StringBuilder output, Ctx ctx)
    {
        if (tag == "picture")
        {
            foreach (var child in node.Children)
            {
                if (child.Tag != "img") continue;
                WalkNode(child, output, ctx);
                return;
            }
            return;
        }

        string rawSrc = node.Attr("src") ?? "";
        if (tag != "iframe" && rawSrc.Length == 0)
        {
            foreach (var child in node.Children)
            {
                if (child.Tag != "source") continue;
                rawSrc = child.Attr("src") ?? "";
                break;
            }
        }
        string src = SanitizeMarkdownUrl(rawSrc);

        if (src.Length > 0)
        {
            // The element's title names it, else its tag does (`embedded.rs::append_media_src_link`).
            AppendMarkdownLink(output, EscapeLinkLabel(TitleOf(node) is { } title && title.AsSpan().Trim().Length > 0 ? title : tag), src, null);
            if (!ctx.InParagraph && !ctx.ConvertAsInline) output.Append("\n\n");
        }

        if (tag == "iframe") return;

        // Everything that is not a `<source>` is the element's no-support fallback.
        var fallback = new StringBuilder();
        foreach (var child in node.Children)
        {
            if (child.Tag == "source") continue;
            WalkNode(child, fallback, ctx);
        }
        if (fallback.Length > 0)
        {
            output.Append(fallback.ToString().Trim());
            if (!ctx.InParagraph && !ctx.ConvertAsInline) output.Append("\n\n");
        }
    }

    // ── form elements (form/elements.rs) ─────────────────────────────────────
    /// <summary>
    /// A form control has no markdown of its own, but the text and images inside it do, so each
    /// handler renders its children and differs only in the spacing it adds
    /// (`converter/form/elements.rs::handle`). `&lt;form&gt;` itself never reaches here —
    /// preprocessing drops it — but the rest are ordinary page furniture.
    /// </summary>
    private static void HandleFormElement(string tag, HNode node, StringBuilder output, Ctx ctx)
    {
        switch (tag)
        {
            case "form":
            case "fieldset":
                HandleDiv(node, output, ctx);
                return;

            // A fieldset's caption reads as bold text.
            case "legend":
            {
                string trimmed = Rendered(ctx.ConvertAsInline ? ctx : ctx with { InStrong = true }).Trim();
                if (trimmed.Length == 0) return;
                if (ctx.ConvertAsInline) output.Append(trimmed);
                else PushBlock(output, ctx, $"**{trimmed}**");
                return;
            }

            case "label":
            {
                if (ctx.InCodeBlock) { WalkChildren(node, output, ctx); return; }
                string rendered = Rendered(ctx);
                string trimmed = rendered.Trim();
                if (trimmed.Length == 0) return;
                output.Append(trimmed);
                if (rendered[^1] is ' ' or '\t') output.Append(' ');
                return;
            }

            // An <input> carries no text content, so it contributes nothing.
            case "input":
                return;

            // Options are the words of one line (`form/option.rs::write_option`).
            case "option" when ctx.InOptionList:
            {
                string word = Rendered(ctx).Trim();
                if (word.Length == 0) return;
                if (output.Length > 0 && !char.IsWhiteSpace(output[^1])) output.Append(' ');
                output.Append(word);
                return;
            }

            case "option": case "select": case "datalist":
            {
                string list = Rendered(ctx with { InOptionList = true });
                string words = ctx.InCode ? list : list.Trim();
                if (words.Length > 0) WriteControl(words);
                return;
            }

            case "optgroup":
                WalkChildren(node, output, ctx);
                return;

            // The rest render in place, a space from the words beside them.
            default:
            {
                int start = output.Length;
                bool separate = NeedsSpaceBefore(output);
                WalkChildren(node, output, ctx);
                if (ctx.InCode || output.Length == start) return;
                if (separate && !char.IsWhiteSpace(output[start])) output.Insert(start, ' ');
                if (tag == "button" || ctx.ConvertAsInline || !IsBlockElement(node.Parent?.Tag)) SeparateFromNextWord();
                else output.Append("\n\n");
                return;
            }
        }

        string Rendered(Ctx inner)
        {
            var content = new StringBuilder();
            foreach (var c in node.Children) WalkNode(c, content, inner);
            return content.ToString();
        }

        void WriteControl(string words)
        {
            if (NeedsSpaceBefore(output) && !char.IsWhiteSpace(words[0])) output.Append(' ');
            output.Append(words);
            SeparateFromNextWord();
        }

        void SeparateFromNextWord()
        {
            if (NeedsSpaceBefore(output) && WordFollows(node)) output.Append(' ');
        }

        static bool NeedsSpaceBefore(StringBuilder text) => text.Length > 0 && !char.IsWhiteSpace(text[^1]) && text[^1] is not ('(' or '[' or '{');
    }

    /// <summary>Whether a word comes next on the line, looking at a few nodes (<c>form/spacing.rs::word_follows</c>).</summary>
    private static bool WordFollows(HNode node)
    {
        int budget = 64;
        for (var at = node; at.Parent is { } parent; at = parent)
        {
            for (int i = at.Index + 1; i < parent.Children.Count; i++)
                if (Leading(parent.Children[i]) is { } word) return word;
            if (IsBlockElement(parent.Tag) || parent.Tag is "body" or "html") return false;
        }
        return false;

        bool? Leading(HNode next)
        {
            if (budget-- <= 0) return false;
            if (next.IsComment) return null;
            switch (next.Tag)
            {
                case null:
                    return next.Text.Length == 0 ? null
                        : !char.IsWhiteSpace(next.Text[0]) && next.Text[0] is not ('.' or ',' or ';' or ':' or '!' or '?' or ')' or ']' or '}');
                case "input" or "script" or "style" or "template" or "noscript": return null;
                case "br": return false;
                case "img": return true;
            }
            foreach (var child in next.Children)
                if (Leading(child) is { } word) return word;
            return null;
        }
    }

    // ── svg (media/svg.rs) ───────────────────────────────────────────────────
    /// <summary>
    /// An inline <c>&lt;svg&gt;</c> becomes an image whose source is the serialized subtree as a
    /// base64 data URI (`media/svg.rs::handle_svg`); in inline context only its title is kept.
    /// </summary>
    /// <summary>
    /// The image markdown one <c>&lt;svg&gt;</c> element's markup converts to, for the metadata
    /// scanner, which sees source text rather than a tree.
    /// </summary>
    internal static string RenderSvgImage(string svgMarkup)
    {
        var root = HtmlDom.Parse(svgMarkup);
        foreach (var child in root.Children)
        {
            if (child.Tag != "svg") continue;
            var sb = new StringBuilder();
            HandleSvg(child, sb, new Ctx());
            return sb.ToString();
        }
        return "";
    }

    private static void HandleSvg(HNode node, StringBuilder output, Ctx ctx)
    {
        if (ctx.Options.InlineDataMedia == InlineDataMedia.DropElement) return;
        string text = GraphicText(node);
        ctx.Meta?.AppendText(text, ctx.InCode);
        if (ctx.InCode || ctx.ConvertAsInline || ctx.Options.InlineDataMedia == InlineDataMedia.AltTextOnly) MarkPictureText(text, ctx);
        if (ctx.InCode) { output.Append(text); return; }
        if (ctx.ConvertAsInline || ctx.Options.InlineDataMedia == InlineDataMedia.AltTextOnly) { output.Append(MarkdownEscapes.Text(text)); return; }

        string base64 = System.Convert.ToBase64String(Encoding.UTF8.GetBytes(SerializeElement(node)));
        output.Append("![").Append(EscapeLinkLabel(text)).Append("](data:image/svg+xml;base64,").Append(base64).Append(')');
    }

    /// <summary>What a drawing says: its label, its titles and descriptions, and the text drawn in it (<c>svg.rs::graphic_text</c>).</summary>
    private static string GraphicText(HNode svg)
    {
        var parts = new List<string>();
        bool named = !IsAriaHidden(svg);
        string? label = named && DecodedAttr(svg, "aria-label") is { } name ? Words(name) : null;
        if (label is { Length: > 0 }) parts.Add(label);
        Walk(svg, true, named);
        return string.Join(' ', parts);

        void Walk(HNode parent, bool ofSvg, bool isNamed)
        {
            foreach (var child in parent.Children)
            {
                if (child.Tag is null) continue;
                switch (child.Tag)
                {
                    case "title" or "desc":
                        if (ofSvg && isNamed) Add(child);
                        break;
                    case "text": case "foreignobject":
                        Add(child);
                        break;
                    case "svg":
                        Walk(child, true, isNamed && !IsAriaHidden(child));
                        break;
                    case "g": case "a": case "switch":
                        Walk(child, false, isNamed);
                        break;
                }
            }
        }

        void Add(HNode node)
        {
            string part = Words(HtmlReferences.Text(RawText(node)));
            if (part.Length > 0 && part != label) parts.Add(part);
        }

        static bool IsAriaHidden(HNode node) => string.Equals(node.Attr("aria-hidden")?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
        static string Words(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        static string RawText(HNode node)
        {
            var text = new StringBuilder();
            foreach (var at in Descendants(node))
                if (at.Tag is null && !at.IsComment) text.Append(at.Text);
            return text.ToString();
        }
    }

    /// <summary>The concatenated text of a node's descendants, entity references resolved.</summary>
    /// <summary>
    /// Re-escape a serialized text node: `&amp;`, a no-break space, `&lt;` and `&gt;` are written
    /// back as references, everything else verbatim. Quotes are left alone.
    /// </summary>
    private static string EscapeSerializedText(string text)
    {
        int first = -1;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '&' || c == '<' || c == '>' || c == '\u00A0') { first = i; break; }
        }
        if (first < 0) return text;

        var sb = new StringBuilder(text.Length + 8);
        sb.Append(text, 0, first);
        for (int i = first; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '&': sb.Append("&amp;"); break;
                case '\u00A0': sb.Append("&nbsp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                default: sb.Append(text[i]); break;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Re-serialize an element and its subtree. A childless element closes itself with
    /// <c>&lt;tag /&gt;</c>, matching the crate's serializer.
    /// </summary>
    private static string SerializeElement(HNode node)
    {
        // Text is serialized with its character references already resolved, which is how the
        // MathML in the comment comes out reading `⁡` rather than `&ApplyFunction;`, and then
        // re-escaped: the four characters that would otherwise change the markup's shape go
        // back out as references, so `&#x3E;` and a literal `>` both serialize as `&gt;`.
        if (node.Tag is null)
            return node.IsComment ? "" : EscapeSerializedText(HtmlReferences.Text(node.Text));

        var sb = new StringBuilder(256);
        sb.Append('<').Append(node.Tag);
        // Attributes come out sorted by name: the parser upstream serializes from keeps them in
        // a sorted map, so `stretchy="false" scriptlevel="+1"` is written the other way round.
        foreach (var (key, value) in HtmlWalker.EnumerateAttributes(node.AttrString)
                     .OrderBy(a => a.Key, StringComparer.Ordinal))
        {
            sb.Append(' ').Append(SvgAttrs.Canonical(key) ?? key);
            // A bare attribute and `attr=""` are HTML5-equivalent; upstream writes both bare.
            // A `"` in the value is the one character re-escaped on the way out: written raw it
            // would close the attribute early.
            if (!string.IsNullOrEmpty(value))
                sb.Append("=\"").Append(value!.Contains('"') ? value.Replace("\"", "&quot;") : value).Append('"');
        }

        if (node.Children.Count == 0) { sb.Append(" />"); return sb.ToString(); }

        sb.Append('>');
        foreach (var child in node.Children) sb.Append(SerializeElement(child));
        sb.Append("</").Append(node.Tag).Append('>');
        return sb.ToString();
    }

    // ── image (handlers/image.rs) ────────────────────────────────────────────
    private static readonly string[] LazySources = ["data-src", "data-lazy-src", "data-original"];

    /// <summary>
    /// The address of a picture: its <c>src</c>, or, when that is missing or a placeholder, one of the attributes a
    /// script loads it from (<c>handlers/image.rs::resolve_effective_src</c>).
    /// </summary>
    private static string ImageSource(HNode node, Ctx ctx)
    {
        string src = DecodedAttr(node, "src") ?? "";
        bool skipInline = ctx.Options.InlineDataMedia != InlineDataMedia.Keep;
        if (src.AsSpan().Trim().Length > 0 && !IsInlineData(src)) return src;
        return (skipInline ? FallbackSource(node, true) : null) ?? (FallbackSource(node, false) ?? src);
    }

    private static string? FallbackSource(HNode node, bool skipInline)
    {
        foreach (string name in LazySources)
            if (DecodedAttr(node, name) is { } value && Usable(value.Trim())) return value.Trim();
        foreach (string name in (string[])["data-srcset", "srcset"])
            if (DecodedAttr(node, name)?.Trim() is { Length: > 0 } set)
            {
                int end = 0;
                while (end < set.Length && !char.IsWhiteSpace(set[end])) end++;
                string first = set[..end].TrimEnd(',');
                if (Usable(first)) return first;
            }
        return null;

        bool Usable(string value) => value.Length > 0 && !(skipInline && IsInlineData(value));
    }

    private static bool IsInlineData(string address) => address.AsSpan().TrimStart().StartsWith("data:", StringComparison.OrdinalIgnoreCase);

    private static void HandleImg(HNode node, StringBuilder output, Ctx ctx)
    {
        string source = ImageSource(node, ctx);
        string src = source.AsSpan().Trim().Length == 0 ? "" : SanitizeMarkdownUrl(source);
        string alt = DecodedAttr(node, "alt") ?? "";
        string? title = TitleOf(node);

        var inlineData = InlineDataTreatment(ctx, source);
        ctx.Meta?.AddImage(node, src, alt, title);
        if (inlineData != InlineDataMedia.DropElement) ctx.Meta?.AppendText(alt, ctx.InCode);
        if (inlineData != InlineDataMedia.Keep)
        {
            if (inlineData == InlineDataMedia.AltTextOnly) { MarkPictureText(alt, ctx); output.Append(alt); }
            return;
        }

        // Structure-collector side effect: report every <img> so cell images become nodes
        // (the crate's push_image runs unconditionally, once per handler invocation).
        ctx.ImageEmit?.Invoke(alt.Length == 0 ? null : alt, src);
        ctx.Structure?.PushImage(src, alt);

        // A picture in the cell of a table laid out as a list, or in a link there, is part of the page.
        bool altOnly = src.Length == 0 && alt.Length == 0 || (ctx.ConvertAsInline || ctx.InHeading) && !ctx.InLayoutCell;
        if (ctx.InCode || altOnly) { MarkPictureText(alt, ctx); output.Append(alt); return; }

        // The alt text is escaped like a link label: an inert `alt` holding `]` and `(` would
        // otherwise close the image early and open a second, attacker-controlled link.
        output.Append("![").Append(MarkdownEscapes.ImageAlt(alt)).Append("](");
        AppendUrlDestination(output, src, title is not null);
        if (title is not null)
        {
            output.Append(" \"");
            AppendEscapedMarkdownTitle(output, title);
            output.Append('"');
        }
        output.Append(')');
    }

    /// <summary>
    /// Emit a line break for a <c>&lt;br&gt;</c>, <c>&lt;div&gt;</c> or <c>&lt;p&gt;</c>
    /// continuation inside a table cell. A cell cannot contain a hard line break — neither
    /// newline style is valid there, and a raw newline splits the row's pipe syntax across
    /// physical lines — so the newline style is never consulted: source whitespace before the
    /// break is trimmed and the continuation collapses to a single space (this port's options
    /// leave <c>br_in_tables</c> off). The emptiness guard suppresses a leading space when the
    /// continuation is the cell's first content.
    /// </summary>
    private static void EmitTableCellBreak(StringBuilder output, Ctx ctx)
    {
        ctx.Structure?.SeparateWords();
        TrimTrailingWhitespace(output);
        if (output.Length > 0) output.Append(' ');
    }

    /// <summary>A block in a cell begins on the line of what stands before it (<c>separate_block_in_cell</c>).</summary>
    private static void SeparateBlockInCell(StringBuilder output, Ctx ctx)
    {
        while (output.Length > 0 && output[^1] is ' ' or '\t' or '\n') output.Length--;
        EmitTableCellBreak(output, ctx);
    }

    // ── br / hr ──────────────────────────────────────────────────────────────
    private static void HandleBr(StringBuilder output, Ctx ctx)
    {
        RecordBreak(ctx);
        if (ctx.InHeading)
        {
            TrimTrailingWhitespace(output);
            output.Append(' ');
        }
        else if (ctx.InLink && !ctx.InTableCell && !ctx.InLayoutCell && !ctx.InCode) output.Append(HardBreak);
        else if (ctx.InTableCell && ctx.InCode && !ctx.InCodeBlock)
        {
            TrimTrailingWhitespace(output);
            output.Append(' ');
        }
        else if (ctx.InCode) output.Append('\n');
        else if (ctx.InTableCell || ctx.InLayoutCell)
        {
            TrimTrailingWhitespace(output);
            output.Append(' ');
        }
        else if (output.Length == 0 && !ctx.InParagraph
            || ReferenceEquals(output, ctx.BlockOutput) && output.Length == ctx.BlockContentStart)
        {
            if (!ctx.InParagraph) output.Append('\n');
        }
        else
        {
            IndentItemLine(output, ctx);
            output.Append(HardBreak);
        }
    }

    /// <summary>A line that goes on in a list item stands at the column of its text (<c>indent_list_item_line_start</c>).</summary>
    private static void IndentItemLine(StringBuilder output, Ctx ctx)
    {
        if (ctx.InListItem && !ctx.InCode && !ctx.InTableCell && !ctx.ConvertAsInline && EndsWith(output, "\n") && !EndsWith(output, "\n\n"))
            output.Append(' ', ctx.ListIndentColumns);
    }

    /// <summary>A break at the end of a block breaks nothing (<c>strip_trailing_backslash_breaks</c>).</summary>
    private static void StripBreaks(StringBuilder output, int blockStart)
    {
        int stripped = 0;
        while (output.Length - HardBreak.Length >= blockStart && EndsWith(output, HardBreak))
        {
            output.Length -= HardBreak.Length;
            int text = output.Length;
            while (text > blockStart && output[text - 1] is ' ' or '\t') text--;
            if (text > 0 && output[text - 1] == '\n') output.Length = text;
            stripped++;
        }
        output.Append('\n', stripped);
    }

    /// <summary>The break in the text of the enclosing block (<c>line_break.rs::record_structure_break</c>).</summary>
    private static void RecordBreak(Ctx ctx)
    {
        ctx.Meta?.AppendBreak(ctx.InCode);
        if (ctx.Structure is not { } structure || ctx.InCodeBlock || ctx.InLayoutCell || ctx.InTableCell && !ctx.CaptureCellText) return;
        if (ctx.InHeading && !ctx.InCode) structure.AppendHeadingBreak();
        else structure.AppendText(ctx.InHeading ? " " : "\n");
    }

    private static void HandleHr(HNode node, StringBuilder output, Ctx ctx)
    {
        if (ctx.InHeading || ctx.InlineDepth > 0)
        {
            while (output.Length > 0 && char.IsWhiteSpace(output[^1])) output.Length--;
            output.Append(output.Length > 0 ? " --- " : "--- ");
            return;
        }
        if (ctx.InListItem && !ctx.InTableCell && EndsWithBareMarker(output)) { output.Append("___\n"); return; }
        bool indented = ctx.InListItem && !ctx.InTableCell && output.Length > 0;
        if (output.Length > 0)
        {
            string? prevTag = PrevSiblingTag(node);
            string lastLine = LastNonEmptyLine(output);
            bool lastLineIsBlockquote = lastLine.TrimStart().StartsWith('>');
            bool needsBlankLine = prevTag != "blockquote" && !lastLineIsBlockquote;

            if (prevTag == "blockquote" && EndsWith(output, "\n\n"))
                output.Remove(output.Length - 1, 1);
            else if (!needsBlankLine)
            {
                if (!EndsWith(output, "\n")) output.Append('\n');
            }
            else
            {
                TrimTrailingWhitespace(output);
                if (EndsWith(output, "\n"))
                {
                    if (!EndsWith(output, "\n\n")) output.Append('\n');
                }
                else output.Append("\n\n");
            }
        }
        if (indented) output.Append(' ', ctx.ListIndentColumns);
        output.Append("---\n");
    }

    private static string LastNonEmptyLine(StringBuilder sb)
    {
        int end = sb.Length;
        while (end > 0 && char.IsWhiteSpace(sb[end - 1])) end--;
        int start = end;
        while (start > 0 && sb[start - 1] != '\n') start--;
        return sb.ToString(start, end - start);
    }

    // ── pre (handlers/code_block.rs) ─────────────────────────────────────────
    // `block/preformatted.rs` carries a second, subtly different copy of this handler, but
    // nothing dispatches to it — `converter/main.rs` routes `<pre>` to `handlers::handle_pre`.
    private static void HandlePre(HNode node, StringBuilder output, Ctx ctx)
    {
        var cctx = ctx with { InCode = true, InCodeBlock = true };
        string? language = ExtractLanguageFromPre(node);

        var content = new StringBuilder();
        foreach (var c in node.Children) WalkNode(c, content, cctx);
        string s = content.ToString();
        if (s.Length == 0) return;

        // The line break after the tag belongs to the markup (`handlers/code_block.rs::process_pre_content`).
        string processed = s[0] == '\n' ? s[1..] : s;
        if (ctx.InTableCell)
        {
            // A cell is one line, so its code is one code span (`format_preformatted_cell_content`).
            string line = DedentCodeBlock(s.Trim('\n')).Replace('\n', ' ').Replace('\r', ' ');
            SeparateBlockInCell(output, ctx);
            if (line.Length > 0) RenderCodeWithEscaping(line, output);
            ctx.Structure?.PushCode(processed, language);
            return;
        }
        if (ctx.InListItem && !ctx.InTableCell && !ctx.ConvertAsInline && output.Length > 0)
        {
            bool atMarker = EndsWithBareMarker(output);
            if (!atMarker)
            {
                TrimTrailingWhitespace(output);
                if (!EndsWith(output, "\n\n")) output.Append(EndsWith(output, "\n") ? "\n" : "\n\n");
            }
            var block = new StringBuilder();
            WriteFence(block, processed, language);
            string[] lines = block.ToString().Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if (lines[i].Length > 0 && (i > 0 || !atMarker)) output.Append(' ', ctx.ListIndentColumns);
                output.Append(lines[i]);
                if (i < lines.Length - 1) output.Append('\n');
            }
            ctx.Structure?.PushCode(processed, language);
            return;
        }

        // Backticks style
        if (!ctx.ConvertAsInline && output.Length > 0 && !EndsWith(output, "\n\n"))
        {
            if (EndsWith(output, "\n")) output.Append('\n');
            else output.Append("\n\n");
        }
        WriteFence(output, processed, language);
        ctx.Structure?.PushCode(processed, language);
    }

    private static void WriteFence(StringBuilder output, string code, string? language)
    {
        // The fence has to be longer than any run of backticks in the code (CommonMark 4.5).
        int fenceLength = Math.Max(LongestConsecutiveRun(code, '`') + 1, MinFenceLength);
        output.Append('`', fenceLength).Append(language).Append('\n');
        output.Append(code.TrimEnd('\n')).Append('\n').Append('`', fenceLength).Append("\n\n");
    }

    private static string? ExtractLanguageFromPre(HNode node)
    {
        string? FromClass(string? cls)
        {
            if (cls is null) return null;
            foreach (var c in cls.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (c.StartsWith("language-", StringComparison.Ordinal)) return c["language-".Length..];
                if (c.StartsWith("lang-", StringComparison.Ordinal)) return c["lang-".Length..];
            }
            return null;
        }
        var fromPre = FromClass(node.Attr("class"));
        if (fromPre is not null) return fromPre;
        foreach (var child in node.Children)
        {
            if (child.Tag == "code")
                return FromClass(child.Attr("class"));
        }
        return null;
    }

    /// <summary>
    /// Strip the common leading whitespace from every line of a code block
    /// (`converter/text/processing.rs::dedent_code_block`). A whitespace-only line is kept
    /// verbatim rather than blanked: the markdown output has its line ends trimmed globally
    /// afterwards, but the structure collector's Code node keeps those spaces.
    /// </summary>
    private static string DedentCodeBlock(string content)
    {
        var lines = content.Split('\n');
        int minIndent = int.MaxValue;
        foreach (var line in lines)
        {
            if (line.Trim().Length == 0) continue;
            int ind = 0;
            while (ind < line.Length && char.IsWhiteSpace(line[ind])) ind++;
            if (ind < minIndent) minIndent = ind;
        }
        if (minIndent == int.MaxValue) minIndent = 0;
        var sb = new StringBuilder(content.Length);
        for (int i = 0; i < lines.Length; i++)
        {
            if (i > 0) sb.Append('\n');
            var line = lines[i];
            if (line.Trim().Length == 0) { sb.Append(line); continue; }
            int cut = 0, remaining = minIndent;
            while (remaining > 0 && cut < line.Length && char.IsWhiteSpace(line[cut])) { cut++; remaining--; }
            sb.Append(line[cut..]);
        }
        return sb.ToString();
    }

    // ── blockquote (handlers/blockquote.rs) ──────────────────────────────────
    private static void HandleBlockquote(HNode node, StringBuilder output, Ctx ctx)
    {
        if (ctx.InHeading && !ctx.InTableCell)
        {
            var words = new StringBuilder();
            foreach (var c in node.Children) WalkNode(c, words, ctx);
            string quoted = words.ToString().Trim();
            if (quoted.Length == 0) return;
            if (output.Length > 0 && !char.IsWhiteSpace(output[^1])) output.Append(' ');
            output.Append(quoted).Append(' ');
            return;
        }
        if (ctx.ConvertAsInline) { WalkChildren(node, output, ctx); return; }

        var bctx = ctx with
        {
            BlockquoteDepth = ctx.BlockquoteDepth + 1, InListItem = false, InList = false, ListIndentColumns = 0, InlineDepth = 0,
        };
        var content = new StringBuilder();
        foreach (var c in node.Children) WalkNode(c, content, bctx);

        StripBreaks(content, 0);
        string trimmedContent = content.ToString().Trim();
        if (trimmedContent.Length == 0) return;
        if (ctx.InTableCell)
        {
            SeparateBlockInCell(output, ctx);
            output.Append(trimmedContent);
            return;
        }

        if (ctx.BlockquoteDepth > 0)
        {
            if (output.Length > 0)
            {
                while (output.Length > 0 && output[^1] == '\n') output.Length--;
                output.Append("\n\n");
            }
        }
        else if (output.Length > 0 && !ctx.InListItem)
        {
            if (EndsWith(output, "\n\n")) output.Remove(output.Length - 1, 1);
            else if (!EndsWith(output, "\n")) output.Append("\n\n");
        }

        // Blank out whitespace-only lines, but keep the leading whitespace on a real content
        // line — code-block indentation and nested list markers are what makes a quoted block
        // child still read as that block.
        bool first = true;
        foreach (var line in trimmedContent.Split('\n'))
        {
            if (!first && ctx.InListItem) output.Append(' ', ctx.ListIndentColumns);
            first = false;
            output.Append('>');
            if (line.AsSpan().Trim().Length > 0) output.Append(' ').Append(line);
            output.Append('\n');
        }
        output.Append('\n');
    }

    // ── lists (list/*.rs) ────────────────────────────────────────────────────
    private static void HandleList(HNode node, StringBuilder output, Ctx ctx, bool ordered)
    {
        // Without an item it is a block of its content (`list.rs::render_itemless_list_as_div`).
        if (!node.Children.Exists(child => child.Tag == "li")) { HandleDiv(node, output, ctx); return; }
        AddListLeadingSeparator(output, ctx);

        int nestedDepth = ctx.InList && !ctx.InListItem ? ctx.ListDepth + 1 : ctx.ListDepth;
        bool isLoose = IsLooseList(node);

        int start = 1;
        if (ordered && int.TryParse(node.Attr("start"), out var s)) start = s;

        // process_list_children
        int counter = start;
        var listCtx = ctx with
        {
            InOrderedList = ordered,
            ListCounter = ordered ? counter : 0,
            InList = true,
            ListDepth = nestedDepth,
            UlDepth = ordered ? ctx.UlDepth : ctx.UlDepth + 1,
            LooseList = isLoose,
            PrevItemHadBlocks = false,
        };

        if (!ctx.InTableCell) ctx.Structure?.PushListStart(ordered);

        foreach (var child in node.Children)
        {
            if (child.Tag is null && !child.IsComment && child.Text.Trim().Length == 0) continue;
            if (ordered) listCtx = listCtx with { ListCounter = counter };
            WalkNode(child, output, listCtx);
            if (ordered && child.Tag == "li") counter++;
        }

        if (!ctx.InTableCell) ctx.Structure?.PushListEnd();

        AddNestedListTrailingSeparator(output, ctx);
    }

    private static void AddListLeadingSeparator(StringBuilder output, Ctx ctx)
    {
        if (ctx.InTableCell)
        {
            if (output.Length > 0 && !EndsWith(output, "|") && !EndsWith(output, " ")) EmitTableCellBreak(output, ctx);
            return;
        }
        if (output.Length > 0 && !ctx.InList)
        {
            if (!EndsWith(output, "\n\n") && !EndsWithBareMarker(output)) output.Append("\n\n");
            return;
        }
        if (ctx.InListItem && output.Length > 0)
        {
            if (EndsWithBareMarker(output)) return;
            if (ctx.LooseList)
            {
                TrimTrailingWhitespace(output);
                if (!EndsWith(output, "\n\n")) output.Append(EndsWith(output, "\n") ? "\n" : "\n\n");
            }
            else if (!EndsWith(output, "\n"))
            {
                TrimTrailingWhitespace(output);
                output.Append('\n');
            }
        }
    }

    private static void AddNestedListTrailingSeparator(StringBuilder output, Ctx ctx)
    {
        if (!ctx.InListItem) return;
        if (ctx.LooseList)
        {
            if (!EndsWith(output, "\n\n"))
            {
                if (!EndsWith(output, "\n")) output.Append('\n');
                output.Append('\n');
            }
        }
        else if (!EndsWith(output, "\n")) output.Append('\n');
    }

    /// <summary>Whether an item holds a paragraph, or one before the last holds another block (<c>is_loose_list</c>).</summary>
    private static bool IsLooseList(HNode node)
    {
        int last = node.Children.FindLastIndex(child => child.Tag == "li");
        for (int i = 0; i <= last; i++)
        {
            var item = node.Children[i];
            if (item.Tag != "li") continue;
            foreach (var child in item.Children)
            {
                if (child.Tag == "p") return true;
                if (i == last) continue;
                if (child.Tag is "div" or "blockquote" or "pre" or "table" or "hr" or "dl") return true;
                if (child.Tag is "ul" or "ol" && IsLooseList(child)) return true;
            }
        }
        return false;
    }

    /// <summary>Whether the last line holds list markers and nothing else.</summary>
    private static bool EndsWithBareMarker(StringBuilder output)
    {
        if (output.Length == 0 || output[^1] != ' ') return false;
        int start = output.Length;
        while (start > 0 && output[start - 1] != '\n')
            if (output.Length - --start > 256) return false;
        string line = output.ToString(start, output.Length - start).TrimStart(' ', '\t');
        int at = 0;
        while (at < line.Length)
        {
            int marker = 1;
            if (line[at] is not ('-' or '*' or '+'))
            {
                int digits = at;
                while (digits < line.Length && char.IsAsciiDigit(line[digits])) digits++;
                if (digits == at || digits >= line.Length || line[digits] is not ('.' or ')')) return false;
                marker = digits + 1 - at;
            }
            at += marker;
            if (at >= line.Length || line[at++] != ' ') return false;
        }
        return at > 0;
    }

    /// <summary>Starts a block in a list item at the column of the item's content (<c>start_block_in_list_item</c>).</summary>
    private static void StartBlockInListItem(StringBuilder output, Ctx ctx)
    {
        if (EndsWithBareMarker(output)) return;
        TrimTrailingWhitespace(output);
        if (output.Length > 0 && !EndsWith(output, "\n\n")) output.Append(EndsWith(output, "\n") ? "\n" : "\n\n");
        output.Append(' ', ctx.ListIndentColumns);
    }

    private static bool LastLineIsBlank(StringBuilder output)
    {
        int at = output.Length - 1;
        while (at >= 0 && output[at] is ' ' or '\t') at--;
        return at < 0 || output[at] == '\n';
    }

    private static void HandleLi(HNode node, StringBuilder output, Ctx ctx)
    {
        if (!ctx.InTableCell && output.Length > 0 && output[^1] != '\n' && !EndsWithBareMarker(output) && !LastLineIsBlank(output))
        {
            TrimTrailingWhitespace(output);
            output.Append("\n");
        }
        if (ctx.ListDepth > 0 && !ctx.InTableCell && (output.Length == 0 || output[^1] == '\n'))
            output.Append(' ', ctx.ListIndentColumns);

        bool hasBlockChildren = false;
        foreach (var child in node.Children)
        {
            if (child.Tag is "p" or "div" or "blockquote" or "pre" or "table" or "hr" or "dl")
            {
                hasBlockChildren = true;
                break;
            }
        }

        // task lists: find checkbox
        var checkbox = FindCheckbox(node);

        // This item's own marker width, which is what descendants — nested lists and
        // continuation content — indent by. A bullet or task marker is always 2 columns
        // ("- "); an ordered marker's width follows its counter's digit count ("1. " is 3,
        // "10. " is 4). The configured indent width is a floor, not the literal width.
        int ownMarkerWidth = checkbox is not null || !ctx.InOrderedList
            ? 2
            : Math.Max(2, $"{ctx.ListCounter}. ".Length);

        var liCtx = ctx with
        {
            InListItem = true,
            ListDepth = ctx.ListDepth + 1,
            ListIndentColumns = ctx.ListIndentColumns + ownMarkerWidth,
        };
        if (checkbox is not null)
        {
            output.Append("- ").Append(checkbox.Value.check ? "[x]" : "[ ]");
            var taskText = new StringBuilder();
            RenderLiContentSkippingCheckbox(node, taskText, liCtx with { BreakOwner = (taskText, 0) }, checkbox.Value.node);
            StripBreaks(taskText, 0);
            output.Append(' ');
            string trimmedTask = taskText.ToString().Trim();
            if (trimmedTask.Length > 0) output.Append(trimmedTask);
        }
        else
        {
            if (ctx.InTableCell)
            {
                // A GFM pipe cell cannot hold block content, so sibling `<li>`s inside one lose
                // their marker (below) and would otherwise run together with no separator at
                // all. The same leading-separator helper that runs before the enclosing
                // `<ul>`/`<ol>` gives each item the same boundary
                // as `<p>`/`<div>` siblings in a cell: a space.
                AddListLeadingSeparator(output, ctx);
            }
            else if (ctx.InOrderedList) output.Append(ctx.ListCounter).Append(". ");
            else
            {
                const string bullets = "-*+";
                int idx = ctx.UlDepth > 0 ? (ctx.UlDepth - 1) % bullets.Length : 0;
                output.Append(bullets[idx]).Append(' ');
            }

            int start = output.Length;
            foreach (var child in node.Children)
                WalkNode(child, output, liCtx with { BreakOwner = (output, start) });

            TrimTrailingWhitespace(output);
            StripBreaks(output, start);
        }

        if (!ctx.InTableCell)
        {
            if (hasBlockChildren || ctx.LooseList || ctx.PrevItemHadBlocks)
            {
                if (!EndsWith(output, "\n\n"))
                {
                    if (EndsWith(output, "\n")) output.Append('\n');
                    else output.Append("\n\n");
                }
            }
            else if (!EndsWith(output, "\n")) output.Append('\n');
        }
    }

    /// <summary>The checkbox an item starts with (<c>list/item.rs::find_checkbox</c>).</summary>
    private static (bool check, HNode node)? FindCheckbox(HNode item)
    {
        var pending = new Stack<HNode>();
        pending.Push(item);
        while (pending.TryPop(out var node))
        {
            if (node.IsComment) continue;
            if (node.Tag is null)
            {
                if (node.Text.AsSpan().Trim().Length > 0) return null;
                continue;
            }
            if (node.Tag == "input")
            {
                if (string.Equals(node.Attr("type"), "checkbox", StringComparison.OrdinalIgnoreCase)) return (node.Attr("checked") is not null, node);
                continue;
            }
            if (node.Tag is "ul" or "ol" or "img" or "hr") return null;
            if (node.Tag is "script" or "style" or "template" or "noscript") continue;
            for (int i = node.Children.Count - 1; i >= 0; i--) pending.Push(node.Children[i]);
        }
        return null;
    }

    private static void RenderLiContentSkippingCheckbox(HNode node, StringBuilder output, Ctx ctx, HNode checkbox)
    {
        foreach (var child in node.Children)
        {
            if (ReferenceEquals(child, checkbox)) continue;
            if (ContainsNode(child, checkbox))
                RenderLiContentSkippingCheckbox(child, output, ctx, checkbox);
            else WalkNode(child, output, ctx);
        }
    }

    private static bool ContainsNode(HNode node, HNode target)
    {
        if (ReferenceEquals(node, target)) return true;
        foreach (var c in node.Children)
            if (ContainsNode(c, target)) return true;
        return false;
    }

    // ── definition lists (semantic/definition_list.rs) ───────────────────────
    private static void HandleDl(HNode node, StringBuilder output, Ctx ctx)
    {
        if (ctx.ConvertAsInline) { WalkChildren(node, output, ctx); return; }
        var content = new StringBuilder();
        foreach (var c in node.Children) WalkNode(c, content, ctx);
        string trimmed = content.ToString().Trim();
        if (trimmed.Length == 0) return;
        if (ctx.InListItem && !ctx.InTableCell && output.Length > 0) StartBlockInListItem(output, ctx);
        else if (output.Length > 0 && !EndsWith(output, "\n\n")) output.Append("\n\n");
        output.Append(trimmed).Append("\n\n");
    }

    private static void HandleDt(HNode node, StringBuilder output, Ctx ctx)
    {
        var content = new StringBuilder();
        foreach (var c in node.Children) WalkNode(c, content, ctx with { BreakOwner = (content, 0) });
        StripBreaks(content, 0);
        string trimmed = content.ToString().Trim();
        if (trimmed.Length == 0) return;
        if (!ctx.ConvertAsInline && !ctx.InListItem && !ctx.InTableCell && output.Length > 0 && !EndsWith(output, "\n\n"))
        {
            TrimTrailingWhitespace(output);
            output.Append(EndsWith(output, "\n") ? "\n" : "\n\n");
        }
        output.Append(trimmed);
        if (!ctx.ConvertAsInline) output.Append("\n\n");
    }

    private static void HandleDd(HNode node, StringBuilder output, Ctx ctx)
    {
        var content = new StringBuilder();
        foreach (var c in node.Children) WalkNode(c, content, ctx with { BreakOwner = (content, 0) });
        StripBreaks(content, 0);
        string trimmed = content.ToString().Trim();
        if (trimmed.Length == 0) return;
        if (!ctx.ConvertAsInline && !ctx.InListItem && !ctx.InTableCell && output.Length > 0 && !EndsWith(output, "\n\n"))
        {
            TrimTrailingWhitespace(output);
            output.Append(EndsWith(output, "\n") ? "\n" : "\n\n");
        }
        output.Append(trimmed);
        if (!ctx.ConvertAsInline) output.Append("\n\n");
    }

    // ── sectioning / figure / details (semantic/*.rs) ────────────────────────
    private static void HandleSectioning(HNode node, StringBuilder output, Ctx ctx)
    {
        if (ctx.ConvertAsInline) { WalkChildren(node, output, ctx); return; }
        var content = new StringBuilder();
        foreach (var c in node.Children) WalkNode(c, content, ctx);
        string s = content.ToString();
        if (s.Trim().Length == 0) return;
        if (s[0] == ' ' && !s.StartsWith("  ", StringComparison.Ordinal)) s = s[1..];
        if (ctx.InListItem && !ctx.InTableCell && output.Length > 0) StartBlockInListItem(output, ctx);
        else if (output.Length > 0 && !EndsWith(output, "\n\n")) output.Append(EndsWith(output, "\n") ? "\n" : "\n\n");
        output.Append(s);
        if (s.EndsWith('\n') && !s.EndsWith("\n\n")) output.Append('\n');
        else if (!s.EndsWith('\n')) output.Append("\n\n");
    }

    private static void HandleFigure(HNode node, StringBuilder output, Ctx ctx)
    {
        if (ctx.ConvertAsInline) { WalkChildren(node, output, ctx); return; }
        var content = new StringBuilder();
        foreach (var c in node.Children) WalkNode(c, content, ctx);
        string s = content.ToString().Replace("\n![", "![").Replace(" ![", "![");
        string trimmed = s.Trim(' ', '\t', '\n');
        if (trimmed.Length > 0) PushBlock(output, ctx, trimmed);
    }

    private static void HandleFigcaption(HNode node, StringBuilder output, Ctx ctx)
    {
        var text = new StringBuilder();
        foreach (var c in node.Children) WalkNode(c, text, ctx);
        string trimmed = text.ToString().Trim();
        if (trimmed.Length == 0) return;
        if (output.Length > 0)
        {
            if (EndsWith(output, "```\n")) output.Append('\n');
            else
            {
                TrimTrailingWhitespace(output);
                if (EndsWith(output, "\n") && !EndsWith(output, "\n\n")) output.Append('\n');
                else if (!EndsWith(output, "\n")) output.Append("\n\n");
            }
        }
        output.Append('*').Append(trimmed).Append("*\n\n");
    }

    private static void HandleSummary(HNode node, StringBuilder output, Ctx ctx)
    {
        var content = new StringBuilder();
        var sctx = ctx with { InStrong = true };
        foreach (var c in node.Children) WalkNode(c, content, sctx);
        string trimmed = content.ToString().Trim();
        if (trimmed.Length == 0) return;
        if (ctx.ConvertAsInline) output.Append(trimmed);
        else PushBlock(output, ctx, ctx.InStrong ? trimmed : $"**{trimmed}**");
    }

    /// <summary>Writes a finished block where it stands (<c>div.rs::push_block</c>).</summary>
    private static void PushBlock(StringBuilder output, Ctx ctx, string text)
    {
        if (ctx.InTableCell)
        {
            if (output.Length > 0 && !EndsWith(output, "|") && !EndsWith(output, "\n")) EmitTableCellBreak(output, ctx);
            output.Append(text);
            return;
        }
        if (ctx.InListItem && output.Length > 0) StartBlockInListItem(output, ctx);
        else if (output.Length > 0 && !EndsWith(output, "\n\n"))
        {
            TrimTrailingWhitespace(output);
            output.Append("\n\n");
        }
        output.Append(text);
        TrimTrailingWhitespace(output);
        if (!EndsWith(output, "\n\n")) output.Append(EndsWith(output, "\n") ? "\n" : "\n\n");
    }

    // ── unknown elements (block/unknown.rs) ──────────────────────────────────
    private static void HandleUnknown(HNode node, StringBuilder output, Ctx ctx)
    {
        int lenBefore = output.Length;
        bool hadTrailingSpace = EndsWith(output, " ");
        WalkChildren(node, output, ctx);
        int lenAfter = output.Length;
        if (lenAfter > lenBefore)
        {
            string added = output.ToString(lenBefore, lenAfter - lenBefore);
            bool isCodeBlock = added.StartsWith("    ", StringComparison.Ordinal)
                || added.StartsWith("```", StringComparison.Ordinal)
                || added.StartsWith("~~~", StringComparison.Ordinal);
            if (added.Trim().Length == 0 && !isCodeBlock)
            {
                output.Length = lenBefore;
                if (!hadTrailingSpace && added.Contains(' ')) output.Append(' ');
            }
        }
    }

    // ── tables (block/table/*.rs) ────────────────────────────────────────────
    internal sealed class TableScan
    {
        public readonly List<int> RowCounts = new();
        public bool HasSpan, HasHeader, HasCaption, HasText;
        public int NestedTableCount, LinkCount;
    }

    /// <summary>
    /// Scan a table for the signals the layout-table heuristic reads.
    /// </summary>
    /// <remarks>
    /// The two groups come from different subtrees. <c>HasText</c>, <c>LinkCount</c>,
    /// <c>HasHeader</c> and <c>HasCaption</c> answer "is there any semantic content here at
    /// all", so they are gathered from the whole subtree, nested tables included.
    /// <c>RowCounts</c>, <c>NestedTableCount</c> and <c>HasSpan</c> feed the layout decision
    /// and describe only <em>this</em> table's own structure — a straight chain of
    /// one-nested-table-per-cell tables is not a layout table, and counting the inner
    /// tables' rows as if they were this one's is what used to make it look like one.
    /// </remarks>
    private static TableScan ScanTable(HNode node)
    {
        var scan = new TableScan();
        ScanOwnStructure(node, scan);
        AccumulateContent(node, scan);
        return scan;
    }

    /// <summary>
    /// Collect the table's own direct row/cell structure: per-row cell counts, whether any
    /// cell spans, and how many <c>&lt;table&gt;</c> elements are nested directly inside it.
    /// A nested table's own subtree is never walked — none of these fields count content past
    /// that boundary anyway.
    /// </summary>
    private static void ScanOwnStructure(HNode root, TableScan scan)
    {
        var work = new Stack<HNode>();
        for (int i = root.Children.Count - 1; i >= 0; i--) work.Push(root.Children[i]);
        while (work.Count > 0)
        {
            var n = work.Pop();
            if (n.IsComment || n.Tag is null) continue;
            if (n.Tag == "table") { scan.NestedTableCount++; continue; }
            if (n.Tag == "tr")
            {
                int cellCount = 0;
                foreach (var child in n.Children)
                {
                    if (child.Tag is "td" or "th")
                    {
                        cellCount += GetColspan(child);
                        if (child.Attr("colspan") is not null || child.Attr("rowspan") is not null)
                            scan.HasSpan = true;
                    }
                }
                scan.RowCounts.Add(cellCount);
                // Still descend into the row's cells — not their counts, already taken above —
                // so a `<table>` inside a `<td>` is found and counted. Only a nested `<table>`
                // tag itself stops this walk.
            }
            for (int i = n.Children.Count - 1; i >= 0; i--) work.Push(n.Children[i]);
        }
    }

    /// <summary>Fold the whole subtree's semantic content — text, links, headers, caption —
    /// into the scan, crossing nested-table boundaries.</summary>
    private static void AccumulateContent(HNode node, TableScan scan)
    {
        if (node.IsComment) return;
        if (node.Tag is null)
        {
            if (!scan.HasText && HtmlReferences.Text(node.Text).Trim().Length > 0)
                scan.HasText = true;
            return;
        }
        switch (node.Tag)
        {
            case "a": scan.LinkCount++; break;
            case "caption": scan.HasCaption = true; break;
            case "th": scan.HasHeader = true; break;
            case "img" or "graphic" when node.Attr("src") is not null || node.Attr("alt") is not null:
            case "svg" or "hr":
            case "iframe" or "audio" or "video" when node.Attr("src") is { Length: > 0 }:
            case "input" when node.Attr("type")?.ToLowerInvariant() == "checkbox":
                scan.HasText = true;
                break;
        }
        foreach (var c in node.Children) AccumulateContent(c, scan);
    }

    private static int GetColspan(HNode cell)
    {
        if (int.TryParse(cell.Attr("colspan"), out var v) && v >= 0)
            return v == 0 ? 1 : Math.Min(v, 1000);
        return 1;
    }

    private static (int colspan, int rowspan) GetColspanRowspan(HNode cell)
    {
        int cs = 1, rs = 1;
        if (int.TryParse(cell.Attr("colspan"), out var c) && c >= 0) cs = c == 0 ? 1 : Math.Min(c, 1000);
        if (int.TryParse(cell.Attr("rowspan"), out var r) && r >= 0) rs = r == 0 ? 1 : Math.Min(r, 1000);
        return (cs, rs);
    }

    private static List<HNode> CollectTableCells(HNode row)
    {
        var cells = new List<HNode>();
        foreach (var c in row.Children)
            if (c.Tag is "td" or "th") cells.Add(c);
        return cells;
    }

    private static IEnumerable<HNode> TableRows(HNode table)
    {
        foreach (var child in table.Children)
        {
            if (child.Tag is "thead" or "tbody" or "tfoot")
            {
                foreach (var row in child.Children)
                    if (row.Tag == "tr") yield return row;
            }
            else if (child.Tag == "tr") yield return child;
        }
    }

    private static void HandleTableWithContext(HNode node, StringBuilder output, Ctx ctx)
    {
        var tableOutput = new StringBuilder();
        // The text of a table inside a cell is the cell's. Upstream leaves it out of plain text, and nothing else
        // reports it there, so a page laid out with nested tables loses most of what it says.
        if (ctx.CaptureCellText) ctx.Structure!.SeparateWords();
        else ctx.Structure?.BeginTable(TableRows(node).Any() || node.Children.Exists(c => c.Tag == "caption"));
        var suspended = ctx.CaptureCellText ? null : ctx.Structure?.SuspendAll();
        HandleTable(node, tableOutput, ctx);
        if (suspended is not null) foreach (var capture in suspended) capture.Suspended = false;

        // The e-mail and e-book walker gets a nested table before the table around it; the document structure
        // has the outer one first.
        if (ctx.TableEmit is not null)
        {
            var grid = CollectGrid(node, ctx);
            ctx.TableEmit(grid);
        }
        if (ctx.CaptureCellText) ctx.Structure!.SeparateWords();
        else ctx.Structure?.EndTable(CollectGrid(node, ctx));

        if (tableOutput.Length == 0) return;
        if (ctx.InListItem)
        {
            bool hasCaption = StartsWith(tableOutput, "*");
            if (!hasCaption)
            {
                TrimTrailingWhitespace(output);
                if (output.Length > 0 && !EndsWith(output, "\n")) output.Append('\n');
            }
            output.Append(IndentTableForList(tableOutput.ToString(), ctx.ListIndentColumns));
        }
        else
        {
            if (output.Length > 0 && !EndsWith(output, "\n\n"))
            {
                if (EndsWith(output, "\n")) output.Append('\n');
                else output.Append("\n\n");
            }
            output.Append(tableOutput);
        }

        if (!EndsWith(output, "\n")) output.Append('\n');
    }

    private static string IndentTableForList(string table, int columns) =>
        string.Join('\n', table.Split('\n').Select(line => line.StartsWith('|') ? new string(' ', Math.Max(columns, 4)) + line : line));

    /// <summary>
    /// Whether the handler renders this table as a list of its rows rather than as a Markdown
    /// table. A layout table's cells are walked inline, which is what makes an image inside one
    /// degrade to its alt text — so the metadata collector has to reach the same verdict.
    /// </summary>
    internal static bool RendersAsLayoutList(HNode node, TableScan scan)
    {
        bool hasBorderZero = node.Attr("border") == "0";
        bool looksLikeLayout = scan.NestedTableCount > 1 || (scan.HasSpan && hasBorderZero);
        bool isBlankTable = !scan.HasText;
        int rowCount = scan.RowCounts.Count;
        return !scan.HasHeader && !scan.HasCaption && WrapperCell(node, scan) is null
            && (looksLikeLayout || isBlankTable || (rowCount <= 2 && scan.LinkCount >= 3));
    }

    /// <summary>Whether the `&lt;table&gt;` this markup opens renders as a layout list.</summary>
    internal static bool TableMarkupRendersAsLayoutList(string tableHtml)
    {
        var root = HtmlDom.Parse(tableHtml);
        var table = FindFirstTable(root);
        return table is not null && RendersAsLayoutList(table, ScanTable(table));
    }

    private static HNode? FindFirstTable(HNode node)
    {
        foreach (var child in Descendants(node))
            if (child.Tag == "table") return child;
        return null;
    }

    /// <summary>
    /// The one cell of a table that is only a frame around other tables: its content is written as if the table were
    /// not there (<c>builder.rs::nested_table_wrapper_cell</c>).
    /// </summary>
    private static HNode? WrapperCell(HNode table, TableScan scan)
    {
        if (scan.RowCounts is not [1] || scan.NestedTableCount == 0 || scan.HasSpan || !scan.HasText) return null;
        HNode? cell = null;
        var pending = new Stack<HNode>(table.Children);
        while (pending.TryPop(out var node))
        {
            if (node.IsComment || node.Tag is null) continue;
            if (node.Tag == "td" && cell is null) cell = node;
            else if (node.Tag is "thead" or "tbody" or "tfoot" or "tr") foreach (var child in node.Children) pending.Push(child);
            else return null;
        }
        return cell;
    }

    private static void HandleTable(HNode node, StringBuilder output, Ctx ctx)
    {
        if (ctx.InTableCell && !ctx.InLayoutCell && !ctx.AllowNestedTable) { WriteFlatTable(node, output, ctx); return; }
        ctx = ctx with { AllowNestedTable = false };

        var scan = ScanTable(node);
        if (RendersAsLayoutList(node, scan))
        {
            if (!scan.HasText && scan.LinkCount == 0) return;
            foreach (var child in node.Children)
            {
                if (child.Tag is "thead" or "tbody" or "tfoot")
                {
                    foreach (var row in child.Children)
                        if (row.Tag == "tr") AppendLayoutRow(row, output, ctx);
                }
                else if (child.Tag == "tr") AppendLayoutRow(child, output, ctx);
                else if (child.Tag is not (null or "colgroup" or "col")) WalkNode(child, output, ctx);
            }
            if (output.Length > 0 && !EndsWith(output, "\n")) output.Append('\n');
            return;
        }
        if (WrapperCell(node, scan) is { } wrapper)
        {
            foreach (var child in wrapper.Children) WalkNode(child, output, ctx);
            return;
        }

        int totalCols = TableTotalColumns(node);

        // width pre-pass
        var colWidths = new List<int>();
        var prepassRowspan = new int?[totalCols];
        // Measuring a column shows in none of the collected results.
        var prepassCtx = ctx with
        {
            MeasureWidthOnly = true,
            Meta = null,
            Structure = null,
            ImageEmit = null,
            TableEmit = null,
        };
        foreach (var row in TableRows(node))
            CollectRowCellWidths(row, prepassCtx, colWidths, prepassRowspan);

        var state = new TableState(totalCols, scan.HasSpan, colWidths, new int?[totalCols]);
        int start = output.Length;
        foreach (var child in node.Children)
        {
            switch (child.Tag)
            {
                case null or "colgroup" or "col": break;
                case "caption":
                {
                    var text = new StringBuilder();
                    foreach (var gc in child.Children) WalkNode(gc, text, ctx with { Structure = null });
                    string trimmedCap = text.ToString().Trim();
                    if (trimmedCap.Length > 0) output.Append('*').Append(trimmedCap.Replace("-", "\\-")).Append("*\n\n");
                    break;
                }
                case "thead" or "tbody" or "tfoot":
                    foreach (var row in child.Children)
                        if (row.Tag == "tr") ConvertTableRow(row, output, ctx, state);
                    break;
                case "tr": ConvertTableRow(child, output, ctx, state); break;
                default: WalkNode(child, output, ctx); break;
            }
        }
        if (!state.HasContent && !scan.HasHeader && !scan.HasCaption && scan.NestedTableCount == 0)
        {
            output.Length = start;
            return;
        }
        // The tables of a row that is one cell wide come after the table instead of inside a cell.
        foreach (string nested in state.Deferred)
        {
            if (!EndsWith(output, "\n")) output.Append('\n');
            if (!EndsWith(output, "\n\n")) output.Append('\n');
            output.Append(nested).Append('\n');
        }
    }

    private sealed record TableState(int TotalCols, bool HasSpan, List<int> ColWidths, int?[] Rowspan)
    {
        public int RowIndex;
        public bool HasContent;
        public List<string> Deferred { get; } = [];
    }

    /// <summary>A table inside a cell, as text: its rows and their cells one after the other (<c>table/flatten.rs</c>).</summary>
    private static void WriteFlatTable(HNode table, StringBuilder output, Ctx ctx)
    {
        foreach (var child in table.Children)
        {
            if (child.Tag == "tr") Row(child);
            else if (child.Tag is "thead" or "tbody" or "tfoot") foreach (var row in child.Children) { if (row.Tag == "tr") Row(row); }
            else if (child.Tag == "caption") Append(() => output.Append(CellTextContent(child, ctx)));
        }

        void Row(HNode row)
        {
            var cells = CollectTableCells(row);
            Append(() =>
            {
                int start = output.Length;
                foreach (var cell in cells)
                {
                    string text = CellTextContent(cell, ctx);
                    if (text.Length > 0) output.Append(output.Length > start ? " " : "").Append(text);
                    ctx.Structure?.SeparateWords();
                }
            });
        }

        void Append(Action write)
        {
            ctx.Structure?.SeparateWords();
            int before = output.Length;
            if (before > 0) EmitTableCellBreak(output, ctx);
            int start = output.Length;
            write();
            if (output.Length == start) output.Length = Math.Min(before, output.Length);
        }
    }

    private static bool HoldsTable(HNode node) => node.Tag == "table" || Descendants(node).Any(n => n.Tag == "table");

    private static int TableTotalColumns(HNode table)
    {
        int maxCols = 0;
        foreach (var row in TableRows(table))
        {
            int colCount = CollectTableCells(row).Sum(GetColspan);
            if (colCount > maxCols) maxCols = colCount;
        }
        return Math.Clamp(maxCols, 1, 1000);
    }

    private static void AppendLayoutRow(HNode row, StringBuilder output, Ctx ctx)
    {
        var rowText = new StringBuilder();
        var cellText = new StringBuilder();
        var cellCtx = ctx with { ConvertAsInline = true, InLayoutCell = true };
        foreach (var cell in row.Children)
        {
            if (cell.Tag is not ("td" or "th")) continue;
            foreach (var c in cell.Children)
            {
                if (!IsDataTable(c)) { WalkNode(c, cellText, cellCtx); continue; }

                // A real table stands by itself between the lines of the list.
                var nested = new StringBuilder();
                WalkNode(c, nested, cellCtx);
                string table = nested.ToString().Trim();
                if (table.Length == 0) continue;
                EndCell();
                EndRow();
                if (output.Length > 0 && !EndsWith(output, "\n\n")) output.Append('\n');
                output.Append(table).Append('\n');
            }
            EndCell();
        }
        EndRow();

        void EndCell()
        {
            string content = NormalizeWhitespaceKeepNewlines(cellText.ToString()).Trim();
            cellText.Clear();
            if (content.Length > 0) rowText.Append(rowText.Length > 0 ? " " : "").Append(content);
        }

        void EndRow()
        {
            string trimmed = rowText.ToString().Trim();
            rowText.Clear();
            if (trimmed.Length == 0) return;
            if (output.Length > 0 && !EndsWith(output, "\n")) output.Append('\n');
            if (trimmed is ['-' or '*' or '+', ' ', ..]) trimmed = trimmed[2..].TrimStart();
            output.Append(Bullets[ctx.UlDepth % Bullets.Length]).Append(' ');

            // The lines of a fenced block stay inside the item.
            bool fenced = false, first = true;
            foreach (string line in trimmed.Split('\n'))
            {
                if (!first)
                {
                    output.Append('\n');
                    fenced |= line.AsSpan().TrimStart(" \t").StartsWith("```") || line.AsSpan().TrimStart(" \t").StartsWith("~~~");
                    if (fenced && line.Length > 0) output.Append("  ");
                }
                output.Append(line);
                first = false;
            }
            output.Append('\n');
        }
    }

    private const string Bullets = "-*+";

    private static bool IsDataTable(HNode node)
    {
        if (node.Tag != "table") return false;
        var scan = ScanTable(node);
        return WrapperCell(node, scan) is null && !RendersAsLayoutList(node, scan);
    }

    private static void CollectRowCellWidths(HNode row, Ctx ctx, List<int> colWidths, int?[] rowspanTracker)
    {
        var cells = CollectTableCells(row);
        int col = 0;
        int cellIdx = 0;
        while (true)
        {
            while (col < rowspanTracker.Length && rowspanTracker[col] is int remaining && remaining > 0)
            {
                rowspanTracker[col] = remaining - 1 == 0 ? null : remaining - 1;
                col++;
            }
            if (cellIdx >= cells.Count) break;
            var cell = cells[cellIdx++];
            string text = CellTextContent(cell, ctx);
            int width = Math.Min(CharCount(text), 200);
            while (colWidths.Count <= col) colWidths.Add(0);
            if (width > colWidths[col]) colWidths[col] = width;
            var (colspan, rowspan) = GetColspanRowspan(cell);
            if (rowspan > 1 && col < rowspanTracker.Length)
                rowspanTracker[col] = rowspan - 1;
            col += colspan;
        }
    }

    private static int CharCount(string text)
    {
        int count = text.Length;
        foreach (char c in text)
            if (char.IsLowSurrogate(c)) count--;
            else if (ScriptMarks.TagLength(c) is > 0 and var length) count += length - 1;
        return count;
    }

    private static string CellTextContent(HNode cell, Ctx ctx) => FinishCellText(RenderCellContent(cell, ctx, null));

    /// <summary>A cell is one line, and no <c>|</c> in it ends the column (<c>finalize_cell_text</c>).</summary>
    private static string FinishCellText(string text)
    {
        text = text.Trim().Replace('\n', ' ');
        if (!text.Contains('|')) return text;
        var sb = new StringBuilder(text.Length + 4);
        int backslashes = 0;
        foreach (char c in text)
        {
            if (c == '|' && backslashes % 2 == 0) sb.Append('\\');
            backslashes = c == '\\' ? backslashes + 1 : 0;
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static string RenderCellContent(HNode cell, Ctx ctx, List<string>? deferred)
    {
        var buf = new StringBuilder();
        var cctx = ctx with { InTableCell = true };
        foreach (var c in cell.Children)
        {
            if (!HoldsTable(c)) { WalkNode(c, buf, cctx); continue; }

            var nested = new StringBuilder();
            WalkNode(c, nested, cctx with { AllowNestedTable = deferred is not null });
            if (deferred is not null)
            {
                string table = nested.ToString().Trim();
                if (table.Length > 0) deferred.Add(table);
                continue;
            }
            string text = string.Join(' ', nested.ToString().Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
            if (text.Length == 0) continue;
            if (buf.ToString().AsSpan().Trim().Length > 0) EmitTableCellBreak(buf, cctx);
            buf.Append(text);
            ctx.Structure?.SeparateWords();
            if (NextSiblingHasContent(c)) buf.Append(' ');
        }
        return buf.ToString();
    }

    private static bool NextSiblingHasContent(HNode node)
    {
        if (node.Parent is not { } parent || node.Index + 1 >= parent.Children.Count) return false;
        var next = parent.Children[node.Index + 1];
        return next.Tag is not null || next.Text.Length > 0 && !char.IsWhiteSpace(next.Text[0]);
    }

    internal static string EscapeCellText(string text)
    {
        // Always escape * and _ inside table cells; also escape | (escape_misc=false path).
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (c is '*' or '_' or '|') sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static void ConvertTableRow(HNode row, StringBuilder output, Ctx ctx, TableState state)
    {
        var cells = CollectTableCells(row);
        if (cells.Count == 0) return;
        var rowText = new StringBuilder();
        var cellCtx = ctx with { InTableCell = true };
        var deferred = cells.Count == 1 ? state.Deferred : null;

        int column = 0;
        if (!state.HasSpan)
        {
            foreach (var cell in cells) ConvertTableCell(cell, rowText, cellCtx, Width(column++), deferred);
        }
        else
        {
            for (int next = 0; ;)
            {
                if (column < state.TotalCols && state.Rowspan[column] is > 0 and int remaining)
                {
                    Empty(column);
                    state.Rowspan[column] = remaining == 1 ? null : remaining - 1;
                    column++;
                    continue;
                }
                if (next >= cells.Count) break;
                var cell = cells[next++];
                ConvertTableCell(cell, rowText, cellCtx, Width(column), deferred);
                var (colspan, rowspan) = GetColspanRowspan(cell);
                if (rowspan > 1 && column < state.TotalCols) state.Rowspan[column] = rowspan - 1;
                column += colspan;
            }
        }
        if (!state.HasContent)
            foreach (var chunk in rowText.GetChunks())
                state.HasContent |= chunk.Span.ContainsAnyExcept('|', ' ');
        for (; column < state.TotalCols; column++) Empty(column);

        output.Append('|').Append(rowText).Append('\n');
        if (state.RowIndex++ > 0) return;

        output.Append("| ");
        for (int i = 0; i < state.TotalCols; i++)
            output.Append(i > 0 ? " | " : "").Append('-', Math.Max(Width(i) ?? 0, 3));
        output.Append(" |\n");

        int? Width(int at) => at < state.ColWidths.Count ? state.ColWidths[at] : null;
        void Empty(int at) => rowText.Append(' ').Append(' ', Width(at) ?? 0).Append(" |");
    }

    private static void ConvertTableCell(HNode cell, StringBuilder output, Ctx cellCtx, int? colWidth, List<string>? deferred)
    {
        string text = FinishCellText(RenderCellContent(cell, cellCtx, deferred));
        output.Append(' ').Append(text).Append(' ', Math.Max(0, (colWidth ?? 0) - CharCount(text)));
        for (int i = GetColspan(cell); i > 0; i--) output.Append(" |");
    }

    // ── sibling helpers ──────────────────────────────────────────────────────
    private static string? NextSiblingTag(HNode node)
    {
        var parent = node.Parent;
        if (parent is null) return null;
        var siblings = parent.Children;
        for (int i = node.Index + 1; i < siblings.Count; i++)
        {
            var s = siblings[i];
            if (s.IsComment) continue;
            if (s.Tag is not null) return s.Tag;
            if (s.Text.Trim().Length > 0) return null;
        }
        return null;
    }

    private static string? PrevSiblingTag(HNode node)
    {
        var parent = node.Parent;
        if (parent is null) return null;
        var siblings = parent.Children;
        for (int i = node.Index - 1; i >= 0; i--)
        {
            var s = siblings[i];
            if (s.IsComment) continue;
            if (s.Tag is not null) return s.Tag;
            if (s.Text.Trim().Length > 0) return null;
        }
        return null;
    }

    private static bool PrevSiblingIsInlineTag(HNode node)
    {
        var parent = node.Parent;
        if (parent is null) return false;
        var siblings = parent.Children;
        for (int i = node.Index - 1; i >= 0; i--)
        {
            var s = siblings[i];
            if (s.IsComment) continue;
            if (s.Tag is not null) return IsInlineElement(s.Tag);
            if (s.Text.Trim().Length > 0) return false;
        }
        return false;
    }

    private static bool NextSiblingIsInlineTag(HNode node)
    {
        var parent = node.Parent;
        if (parent is null) return false;
        var siblings = parent.Children;
        for (int i = node.Index + 1; i < siblings.Count; i++)
        {
            var s = siblings[i];
            if (s.IsComment) continue;
            if (s.Tag is not null) return IsInlineElement(s.Tag);
            if (s.Text.Trim().Length > 0) return false;
        }
        return false;
    }

    private static bool WhitespaceFollows(HNode node)
    {
        var parent = node.Parent;
        if (parent is null) return false;
        var siblings = parent.Children;
        for (int i = node.Index + 1; i < siblings.Count; i++)
        {
            var s = siblings[i];
            if (s.IsComment) continue;
            if (s.Tag is not null) return false;
            if (s.Text.Length > 0) return string.IsNullOrWhiteSpace(s.Text);
        }
        return false;
    }

    private static void AppendInlineSuffix(StringBuilder output, string suffix, bool hasCoreContent, HNode node)
    {
        if (suffix.Length == 0) return;
        if (suffix == " " && hasCoreContent && WhitespaceFollows(node)) return;
        output.Append(suffix);
    }

    internal static bool IsInlineElement(string tag) => tag switch
    {
        "a" or "abbr" or "b" or "bdi" or "bdo" or "br" or "cite" or "code" or "data" or "dfn"
        or "em" or "font" or "i" or "kbd" or "mark" or "q" or "rp" or "rt" or "ruby" or "s" or "samp" or "strike" or "tt"
        or "small" or "span" or "strong" or "sub" or "sup" or "time" or "u" or "var" or "wbr"
        or "del" or "ins" or "img" or "map" or "area" or "audio" or "video" or "picture"
        or "source" or "track" or "embed" or "object" or "param" or "input" or "label"
        or "button" or "select" or "textarea" or "output" or "progress" or "meter" => true,
        _ => false,
    };

    /// <summary>The text of an element a reader sees (<c>link_text_content</c>).</summary>
    private static string ReadableText(HNode node)
    {
        var text = new StringBuilder();
        var pending = new Stack<HNode>();
        pending.Push(node);
        while (pending.TryPop(out var n))
        {
            if (n.IsComment || n.Tag is "script" or "style" or "template" or "noscript") continue;
            if (n.Tag is null) { text.Append(HtmlReferences.Text(n.Text)); continue; }
            for (int i = n.Children.Count - 1; i >= 0; i--) pending.Push(n.Children[i]);
        }
        return text.ToString();
    }

    // ── text helpers ─────────────────────────────────────────────────────────
    private static string TextContent(HNode node)
    {
        var sb = new StringBuilder();
        AppendTextContent(node, sb);
        return HtmlReferences.Text(sb.ToString());
    }

    private static void AppendTextContent(HNode node, StringBuilder sb)
    {
        foreach (var c in node.Children)
        {
            if (c.IsComment) continue;
            if (c.Tag is null) sb.Append(c.Text);
            else AppendTextContent(c, sb);
        }
    }

    private static bool HasMoreThanOneChar(string s) => s.Length > 1;

    // normalize_whitespace: collapse spaces/tabs/unicode spaces, preserve newlines
    internal static string NormalizeWhitespaceKeepNewlines(string text)
    {
        var sb = new StringBuilder(text.Length);
        bool prevWasSpace = false;
        foreach (char ch in text)
        {
            bool isSpace = ch == ' ' || ch == '\t' || IsUnicodeSpace(ch);
            if (isSpace)
            {
                if (!prevWasSpace) { sb.Append(' '); prevWasSpace = true; }
            }
            else { sb.Append(ch); prevWasSpace = false; }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Normalize whitespace inside a Markdown table cell. A cell cannot contain a hard line
    /// break, so unlike <see cref="NormalizeWhitespaceKeepNewlines"/> — which keeps <c>\n</c>
    /// for block-level rendering — this folds <c>\n</c> and <c>\r</c> into the run before
    /// collapsing consecutive whitespace to one ASCII space.
    /// </summary>
    internal static string NormalizeCellWhitespace(string text)
    {
        if (!text.Contains('\n') && !text.Contains('\r')) return NormalizeWhitespaceKeepNewlines(text);
        return NormalizeWhitespaceKeepNewlines(text.Replace('\n', ' ').Replace('\r', ' '));
    }

    private static bool IsUnicodeSpace(char ch) => ch is '\u00A0' or '\u1680'
        or (>= '\u2000' and <= '\u200A') or '\u202F' or '\u205F' or '\u3000';

    // text::chomp
    private static (string prefix, string suffix, string core) Chomp(string text)
    {
        if (text.Length == 0) return ("", "", "");
        string prefix = char.IsWhiteSpace(text[0]) ? " " : "";
        string suffix;
        string core;
        if (text.EndsWith("\n\n", StringComparison.Ordinal))
        {
            suffix = "\n\n";
            core = text.TrimEnd('\n').Trim();
            // Rust trims "\n\n" suffix then trims — same effect
        }
        else if (text.EndsWith(' ') || text.EndsWith('\t'))
        {
            suffix = " ";
            core = text.Trim();
        }
        else
        {
            suffix = "";
            core = text.Trim();
        }
        return (prefix, suffix, core);
    }

    // utility::content::chomp_inline
    private static (string prefix, string suffix, string core) ChompInline(string text)
    {
        if (text.Length == 0) return ("", "", "");
        string prefix = text[0] is ' ' or '\t' ? " " : "";
        bool broken = text.EndsWith(HardBreak, StringComparison.Ordinal);
        string suffix = broken ? HardBreak : text[^1] is ' ' or '\t' ? " " : "";
        string trimmed = (broken ? text[..^HardBreak.Length] : text).Trim();
        return (prefix, suffix, trimmed);
    }

    internal static void TrimTrailingWhitespace(StringBuilder sb)
    {
        while (sb.Length > 0 && (sb[^1] == ' ' || sb[^1] == '\t')) sb.Length--;
    }

    private static bool EndsWith(StringBuilder sb, string s)
    {
        if (sb.Length < s.Length) return false;
        for (int i = 0; i < s.Length; i++)
            if (sb[sb.Length - s.Length + i] != s[i]) return false;
        return true;
    }

    private static bool StartsWith(StringBuilder sb, string s)
    {
        if (sb.Length < s.Length) return false;
        for (int i = 0; i < s.Length; i++)
            if (sb[i] != s[i]) return false;
        return true;
    }

    // main_helpers::trim_line_end_whitespace — preserve exactly-two-space hard breaks
    internal static string TrimLineEndWhitespace(string output)
    {
        if (output.Length == 0) return output;
        var cleaned = new StringBuilder(output.Length);
        var lines = output.Split('\n');
        foreach (var lineRaw in lines)
        {
            string line = lineRaw;
            string suffixNl = "\n";
            if (line.EndsWith("  ", StringComparison.Ordinal))
            {
                line = line[..^2];
                suffixNl = "  \n";
                // One space of the text itself may stand before the two that break the line.
                if (line.Length > 1 && line[^1] == ' ' && line[^2] is not (' ' or '\t')) suffixNl = "   \n";
            }
            cleaned.Append(line.TrimEnd(' ', '\t')).Append(suffixNl);
        }
        string result = cleaned.ToString();
        string trimmed = result.TrimEnd('\n');
        if (trimmed.Length == 0) return "";
        return trimmed + "\n";
    }

    // main_helpers::collapse_excess_blank_lines
    internal static string CollapseExcessBlankLines(string output)
    {
        if (!output.Contains("\n\n\n")) return output;
        var cleaned = new StringBuilder(output.Length);
        int consecutive = 0;
        foreach (char ch in output)
        {
            if (ch == '\n')
            {
                consecutive++;
                if (consecutive <= 2) cleaned.Append(ch);
            }
            else { consecutive = 0; cleaned.Append(ch); }
        }
        return cleaned.ToString();
    }

    /// <summary>A fence line's character, run length and the text after the run; null when it is not one.</summary>
    private static (char Char, int Run, string Info)? FenceMarker(string line)
    {
        int at = 0;
        while (at < line.Length && line[at] == ' ') at++;
        if (at > 3 || at >= line.Length || line[at] is not ('`' or '~')) return null;
        int end = at;
        while (end < line.Length && line[end] == line[at]) end++;
        return end - at < 3 ? null : (line[at], end - at, line[end..]);
    }

    /// <summary>
    /// Advances the fenced-code state over a line; true for an opening fence, fenced content and a closing
    /// fence (<c>extractors/html.rs::advance_fence</c>).
    /// </summary>
    internal static bool AdvanceFence(ref (char Char, int Run)? state, string line)
    {
        var marker = FenceMarker(line);
        if (state is { } open)
        {
            if (marker is { } m && m.Char == open.Char && m.Run >= open.Run && m.Info.AsSpan().IsWhiteSpace()) state = null;
            return true;
        }
        // A backtick fence's info string holds no backtick; one that does is inline code.
        if (marker is not { } opens || (opens.Char == '`' && opens.Info.Contains('`'))) return false;
        state = (opens.Char, opens.Run);
        return true;
    }

    private static int FrontMatterEnd(string raw)
    {
        int lineEnd = raw.IndexOf('\n');
        if (lineEnd < 0 || raw.AsSpan(0, lineEnd).TrimEnd('\r') is not "---") return 0;
        for (int at = lineEnd + 1; at < raw.Length;)
        {
            int end = raw.IndexOf('\n', at);
            if (end < 0) end = raw.Length;
            if (raw.AsSpan(at, end - at).TrimEnd('\r') is "---") return System.Math.Min(end + 1, raw.Length);
            at = end + 1;
        }
        return 0;
    }

    /// <summary>
    /// Port of xberg's `normalize_html_markdown` (extractors/html.rs): setext → ATX, strip trailing
    /// whitespace, blank line before ATX headings, single trailing newline. A YAML block at the top and
    /// fenced code are left alone. A hard break is written as a backslash, the one form that leaves no
    /// trailing whitespace, and only between two lines of a paragraph.
    /// </summary>
    public static string NormalizeHtmlMarkdown(string raw)
    {
        int front = FrontMatterEnd(raw);
        return raw[..front] + NormalizeBody(raw[front..]);
    }

    private static string NormalizeBody(string raw)
    {
        var lines = SplitLines(raw);
        var kept = new List<(string Text, bool Break, bool Code, int Spaces)>(lines.Count);
        (char, int)? fence = null;
        for (int i = 0; i < lines.Count; i++)
        {
            string line = lines[i];
            if (AdvanceFence(ref fence, line)) { kept.Add((line, false, true, 0)); continue; }

            string text = line.TrimEnd();
            if (i + 1 < lines.Count)
            {
                var next = lines[i + 1].AsSpan().Trim();
                bool h1 = !next.IsEmpty && next.IndexOfAnyExcept('=') < 0;
                bool h2 = !next.IsEmpty && next.IndexOfAnyExcept('-') < 0
                    && text.Length > 0 && !text.TrimStart().StartsWith('|');
                if (h1 || h2)
                {
                    kept.Add(((h1 ? "# " : "## ") + text.Trim(), false, false, 0));
                    i++;
                    continue;
                }
            }
            string content = line.TrimEnd(' ');
            kept.Add((text, content.Length > 0 && line.Length - content.Length >= 2, false, System.Math.Max(0, line.Length - content.Length - 2)));
        }

        var result = new StringBuilder(raw.Length);
        for (int i = 0; i < kept.Count; i++)
        {
            var (text, hardBreak, code, _) = kept[i];
            if (!code && text.StartsWith('#') && i > 0 && kept[i - 1].Text.Length > 0) result.Append('\n');
            result.Append(text);
            if (hardBreak && i + 1 < kept.Count && kept[i + 1].Text is { Length: > 0 } next && !next.StartsWith('#'))
                result.Append(' ', kept[i].Spaces).Append('\\');
            result.Append('\n');
        }
        while (result.Length > 0 && char.IsWhiteSpace(result[^1])) result.Length--;
        return result.Length == 0 ? "" : result.Append('\n').ToString();
    }

    // Rust `str::lines()`: split on \n, dropping a trailing empty segment; \r\n handled too.
    private static List<string> SplitLines(string s)
    {
        var list = new List<string>();
        int start = 0;
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '\n')
            {
                int end = i > start && s[i - 1] == '\r' ? i - 1 : i;
                list.Add(s[start..end]);
                start = i + 1;
            }
        }
        if (start < s.Length) list.Add(s[start..]);
        return list;
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// Minimal lenient HTML DOM (mirrors the `tl` parser semantics used by the crate:
// no HTML5 tree corrections, unclosed tags nest until parent close, li/dt/dd
// implied-close normalization applied as in `normalize_unclosed_list_items`).
// ─────────────────────────────────────────────────────────────────────────────

internal sealed class HNode
{
    public string? Tag;                   // null → text node
    public string Text = "";              // raw (entities NOT decoded)
    public string AttrString = "";
    public bool IsComment;
    public bool HeldComment;              // a comment stood in it; comments are not in the tree
    public readonly List<HNode> Children = new();
    public HNode? Parent;
    public int Index;

    /// <summary>The levels of lists, and of tables at five each, down to this element.</summary>
    public int Containers;

    private Dictionary<string, string?>? _attrCache;

    /// <summary>
    /// Set on documents the html5ever repair re-serializes, whose attribute values reach the
    /// converter in canonical form.
    /// </summary>
    public bool CanonicalAttrs;

    /// <summary>An attribute's value, whatever the letter case its name was written in; the first of a name counts.</summary>
    public string? Attr(string name)
    {
        if (Tag is null) return null;
        _attrCache ??= new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (_attrCache.TryGetValue(name, out var cached)) return cached;
        // Attribute values are otherwise left as written: the lenient parser hands the handlers
        // the source bytes, and the markdown writer escapes what it emits.
        string? v = HtmlWalker.ExtractAttr(AttrString, name);
        if (v is not null && CanonicalAttrs) v = HtmlToMarkdown.CanonicalizeAttrValue(v);
        _attrCache[name] = v;
        return v;
    }
}

internal static class HtmlDom
{
    private static readonly HashSet<string> VoidTags = new(StringComparer.Ordinal)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input",
        "link", "meta", "param", "source", "track", "wbr",
    };

    private static readonly HashSet<string> RawTextTags = new(StringComparer.Ordinal)
    {
        "script", "style", "textarea",
    };

    public static HNode Parse(string src) => Parse(src, out _, out _);

    /// <summary>How deep the elements nest, without recursion.</summary>
    public static int Depth(HNode root)
    {
        int deepest = 0;
        var pending = new Stack<(HNode Node, int Depth)>();
        pending.Push((root, 0));
        while (pending.TryPop(out var item))
        {
            deepest = System.Math.Max(deepest, item.Depth);
            foreach (var child in item.Node.Children)
                if (child.Children.Count > 0) pending.Push((child, item.Depth + 1));
        }
        return deepest;
    }

    /// <summary>Parses a page (<see cref="HtmlTreeBuilder"/>). An element at <see cref="HtmlToMarkdown.MaxDepth"/> takes no
    /// children: what follows becomes its siblings, so the text is kept and only the nesting is lost.</summary>
    public static HNode Parse(string src, out bool flattened, out bool repaired)
    {
        var tree = new HtmlTreeBuilder();
        int pos = 0;
        int n = src.Length;

        while (pos < n)
        {
            Cancel.ThrowIfRequested();
            // A `<` only opens markup when a letter, `/`, `!` or `?` follows it (the HTML
            // tag-open state); otherwise it is character data — `a <- filter(x, y > 0)` is R
            // source, not a tag that swallows everything up to the next `>`.
            if (src[pos] != '<' || !HtmlWalker.OpensTag(src, pos))
            {
                int lt = pos;
                if (src[lt] == '<') lt++;
                while (lt < n && !(src[lt] == '<' && HtmlWalker.OpensTag(src, lt))) lt++;
                tree.Text(src[pos..lt]);
                pos = lt;
                continue;
            }

            // comment
            if (pos + 3 < n && src[pos + 1] == '!' && src[pos + 2] == '-' && src[pos + 3] == '-')
            {
                pos = HtmlWalker.CommentEnd(src, pos);
                tree.Comment();
                continue;
            }
            // A processing instruction is not markup to the reference parser. `parse_tag`
            // (astral-tl `parser/base.rs`) steps over the `<`, finds no identifier after it and
            // gives up, leaving the stream just past the `<` — so `?xml version="1.0"?>` comes
            // back out as character data rather than being swallowed to the next `>`.
            if (pos + 1 < n && src[pos + 1] == '?')
            {
                pos++;
                continue;
            }
            // doctype
            if (pos + 1 < n && src[pos + 1] == '!')
            {
                int gtd = src.IndexOf('>', pos);
                if (gtd > pos && src.AsSpan(pos).StartsWith("<!doctype", StringComparison.OrdinalIgnoreCase)) tree.Doctype(src[pos..gtd]);
                pos = gtd < 0 ? n : gtd + 1;
                continue;
            }

            int gt = FindTagEnd(src, pos, out int stop);
            if (gt < 0)
            {
                // `parse_tag` bailed without finding the tag's `>`. astral-tl's `parse_single`
                // ignores that failure and loops from wherever the stream stopped, so the
                // malformed tag is dropped and everything after it is still parsed. Treating the
                // remainder as one text node instead costs the whole document: on
                // office/regression/000_000061.html an unclosed `<input … value="" </span>` was
                // hiding every heading and paragraph that followed it.
                if (stop > pos && stop < n) { pos = stop; continue; }
                tree.Text(src[pos..]);
                break;
            }
            string tagContent = src[(pos + 1)..gt];
            pos = gt + 1;

            bool isClosing = tagContent.StartsWith('/');
            string content = isClosing ? tagContent[1..] : tagContent;
            bool selfClosing = content.TrimEnd().EndsWith('/');
            content = content.TrimEnd('/').Trim();
            // An END tag is `read_end` in astral-tl: the whole slice up to `>` is the name.
            // A START tag is `read_ident`, which stops at the first non-identifier byte.
            var (name, attrs) = isClosing
                ? HtmlWalker.SplitTagName(content)
                : SplitIdentTagName(content);
            string tag = name.ToLowerInvariant();
            if (tag.Length == 0) continue;

            if (isClosing)
            {
                tree.EndTag(tag);
                continue;
            }

            bool inDrawing = tag is "image" or "style" && tree.InForeign();
            if (tag == "image" && !inDrawing) tag = "img";
            var node = tree.StartTag(tag, attrs, VoidTags.Contains(tag) || selfClosing || RawTextTags.Contains(tag));
            if (selfClosing) continue;

            if (RawTextTags.Contains(tag))
            {
                // consume raw text until matching close tag
                string closeStart = "</" + tag;
                int searchFrom = pos;
                int close;
                while (true)
                {
                    close = src.IndexOf(closeStart, searchFrom, StringComparison.OrdinalIgnoreCase);
                    if (close < 0) { close = n; break; }
                    int k = close + closeStart.Length;
                    while (k < n && char.IsWhiteSpace(src[k])) k++;
                    if (k < n && src[k] == '>') break;
                    searchFrom = close + 1;
                }
                if ((tag == "textarea" || inDrawing) && close > pos && node is not null)
                {
                    // The style of a drawing goes out with it.
                    string raw = src[pos..close];
                    if (inDrawing) raw = raw.Replace("<![CDATA[", "").Replace("]]>", "");
                    var text = new HNode { Tag = null, Text = raw };
                    text.Parent = node;
                    text.Index = 0;
                    node.Children.Add(text);
                }
                if (close >= n) { pos = n; }
                else
                {
                    int gtc = src.IndexOf('>', close);
                    pos = gtc < 0 ? n : gtc + 1;
                }
                continue;
            }

        }

        var root = tree.Finish();
        (flattened, repaired) = (tree.Flattened, tree.Repaired);
        return root;
    }

    /// <summary>
    /// Find the <c>&gt;</c> terminating the tag that opens at <paramref name="lt"/>, or -1.
    /// </summary>
    /// <remarks>
    /// Ported from astral-tl's <c>parse_tag</c> / <c>parse_attributes</c> / <c>read_end</c>
    /// (<c>src/parser/base.rs</c>), the tokenizer the reference converter parses with. The rule
    /// that matters here is positional: a quote opens an attribute VALUE only where a value may
    /// start — immediately after an attribute name's <c>=</c>, past any spaces or newlines.
    /// A <c>"</c> anywhere else is an ordinary character. Treating every quote as a delimiter
    /// instead lets one stray quote in an attribute NAME — <c>&lt;KSHIM NAME="a" B}"&gt;</c> in a
    /// PDF's XML listing — hide the tag's own <c>&gt;</c> and swallow the document up to the next
    /// quote, which is text loss rather than a mis-parse.
    /// </remarks>
    private static int FindTagEnd(string src, int lt) => FindTagEnd(src, lt, out _);

    /// <param name="stop">
    /// Where the scan gave up when it found no <c>&gt;</c>. `parse_single` ignores `parse_tag`'s
    /// failure and carries on from the stream position it left behind, so a malformed tag costs
    /// the tag and not the rest of the document.
    /// </param>
    private static int FindTagEnd(string src, int lt, out int stop)
    {
        int n = src.Length;
        stop = -1;

        // `read_end`: an end tag runs to the next `>`; it parses no attributes and honours no
        // quotes.
        if (lt + 1 < n && src[lt + 1] == '/') return src.IndexOf('>', lt + 1);

        int i = SkipTagSpace(src, lt + 1);
        i = SkipIdent(src, i);                    // `read_ident`: the tag name

        // `parse_attributes`
        while (i < n)
        {
            i = SkipTagSpace(src, i);
            if (i >= n) { stop = i; return -1; }
            if (src[i] is '/' or '>') break;      // `is_closing`

            int nameEnd = SkipIdent(src, i);
            if (nameEnd == i) { i++; continue; }  // no identifier here — skip the character

            i = SkipTagSpace(src, nameEnd);
            if (i >= n || src[i] != '=') continue;   // a valueless attribute
            i = SkipTagSpace(src, i + 1);
            if (i >= n) { stop = i; return -1; }

            char quote = src[i];
            if (quote is '"' or '\'')
            {
                int close = src.IndexOf(quote, i + 1);
                i = close < 0 ? n : close;        // `read_to` stops ON the closing quote
            }
            else
            {
                // `read_to3([b' ', b'\n', b'>'])`: an unquoted value ends at a space, a
                // newline or the tag's own `>`.
                while (i < n && src[i] is not (' ' or '\n' or '>')) i++;
            }

            // "Only advance past the delimiter if we read a value."
            if (i < n && src[i] is not ('/' or '>')) i++;
        }

        if (i < n && src[i] == '/') i++;          // `is_self_closing`
        if (i < n && src[i] == '>') return i;
        stop = i;
        return -1;
    }

    /// <summary>
    /// Split a start tag's source into its element name and the rest, following astral-tl's
    /// <c>read_ident</c>: the name is the leading run of identifier bytes, not everything up to
    /// the first space. A PDF hex dump whose ASCII column renders as <c>&lt;p..."</c> is a
    /// <c>p</c> element carrying junk attributes to the reference parser; splitting on whitespace
    /// instead names the element <c>p..."</c>, which matches nothing and drops the block break
    /// the paragraph carries.
    /// </summary>
    private static (string Name, string Attrs) SplitIdentTagName(string content)
    {
        int end = SkipIdent(content, 0);
        return (content[..end], content[end..]);
    }

    /// <summary>astral-tl's <c>skip_whitespaces</c>: spaces and newlines only.</summary>
    private static int SkipTagSpace(string src, int i)
    {
        while (i < src.Length && src[i] is ' ' or '\n') i++;
        return i;
    }

    /// <summary>
    /// astral-tl's <c>read_ident</c> run (<c>util::is_ident</c>): ASCII alphanumerics plus
    /// <c>- _ : + /</c>.
    /// </summary>
    private static int SkipIdent(string src, int i)
    {
        while (i < src.Length && IsIdent(src[i])) i++;
        return i;
    }

    private static bool IsIdent(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ':' or '+' or '/';
}
