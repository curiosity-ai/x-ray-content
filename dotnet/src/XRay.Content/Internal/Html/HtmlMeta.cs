using System.Text;
using System.Text.Json.Serialization;
using XRay.Content.Core;
using XRay.Content.Types;

namespace XRay.Content.Internal.Html;

/// <summary>
/// What a page says about itself: its head, its language, and the headings, links, images and JSON-LD the
/// conversion met. Port of html-to-markdown-rs <c>metadata/</c>; the collector runs inside the walk that writes
/// the document, so what is dropped there is not recorded here.
/// </summary>
public static class HtmlMeta
{
    public static HtmlMetadata Extract(string html)
    {
        HtmlToMarkdown.ConvertWithStructure(html, out var structure);
        return structure.Metadata;
    }

    /// <summary>Records what the walk writes.</summary>
    internal sealed class Collector
    {
        private readonly HtmlMetadata _metadata = new();
        private readonly List<HeadingText> _headings = [];

        private sealed class HeadingText
        {
            public readonly StringBuilder Text = new();
            public bool AfterBreak;
        }

        /// <summary>Reads the head entries, the language and the direction of a parsed page, and the JSON-LD of its source.</summary>
        public void AddDocument(HNode root, SortedDictionary<string, string> head, string html)
        {
            ApplyHeadMetadata(_metadata, head);
            var pending = new Stack<HNode>([root]);
            while (pending.TryPop(out var node))
            {
                if (node.Tag is "html" or "head" or "body")
                {
                    _metadata.Language ??= node.Attr("lang");
                    if (node.Attr("dir") is { } direction) _metadata.TextDirection ??= ParseTextDirection(direction);
                }
                if (node.Tag is "#root" or "html")
                    for (int i = node.Children.Count - 1; i >= 0; i--) pending.Push(node.Children[i]);
            }
            AddStructuredData(_metadata, html);
        }

        /// <summary>A heading's text is what it says, without markup (<c>heading_metadata.rs</c>).</summary>
        public void BeginHeading() => _headings.Add(new HeadingText());

        public void EndHeading(HNode node, int level, bool written)
        {
            var heading = _headings[^1];
            _headings.RemoveAt(_headings.Count - 1);
            if (!written) return;
            int depth = 0;
            for (var at = node.Parent; at is not null; at = at.Parent)
                if (at.Tag is not (null or "#root")) depth++;
            _metadata.Headers.Add(new Header
            {
                Level = level, Text = HtmlToMarkdown.NormalizeHeadingText(heading.Text.ToString().Trim()), Id = node.Attr("id"), Depth = depth,
            });
        }

        public void AppendText(string text, bool code)
        {
            foreach (var heading in _headings)
            {
                string part = heading.AfterBreak && !code ? text.TrimStart(' ', '\t', '\n', '\r') : text;
                heading.Text.Append(part);
                if (part.Length > 0) heading.AfterBreak = false;
            }
        }

        public void AppendBreak(bool code)
        {
            foreach (var heading in _headings)
            {
                if (code || heading.Text.Length == 0 || heading.Text[^1] is not (' ' or '\t')) heading.Text.Append(' ');
                heading.AfterBreak = !code;
            }
        }

        public void AddLink(HNode node, string href, string label, string? title)
        {
            var attributes = ParseAttrs(node.AttrString, "href", node.CanonicalAttrs, out var rel);
            _metadata.Links.Add(new Link { Href = href, Text = ScriptMarks.Drop(label).Replace("  \n", "\\\n"), Title = title, LinkType = ClassifyLink(href), Rel = rel, Attributes = attributes });
        }

        public void AddImage(HNode node, string src, string alt, string? title)
        {
            if (src.Length == 0) return;
            _metadata.Images.Add(new Img
            {
                Src = src,
                Alt = alt.Length > 0 ? alt : null,
                Title = title,
                Dimensions = uint.TryParse(node.Attr("width"), out uint width) && uint.TryParse(node.Attr("height"), out uint height)
                    ? new Size(width, height)
                    : null,
                ImageType = ClassifyImage(src),
                Attributes = ParseAttrs(node.AttrString, "src", node.CanonicalAttrs, out _),
            });
        }

        public HtmlMetadata Metadata => _metadata;
    }

    /// <summary>The JSON-LD blocks of a page, whose scripts are removed before it is parsed.</summary>
    private static void AddStructuredData(HtmlMetadata metadata, string html)
    {
        for (int at = 0; (at = html.IndexOf('<', at)) >= 0;)
        {
            Cancel.ThrowIfRequested();
            if (string.CompareOrdinal(html, at, "<!--", 0, 4) == 0) { at = HtmlWalker.CommentEnd(html, at); continue; }
            int end = html.IndexOf('>', at);
            if (end < 0) return;
            bool script = string.Compare(html, at, "<script", 0, 7, StringComparison.OrdinalIgnoreCase) == 0;
            string attrs = script ? html[Math.Min(at + 7, end)..end] : "";
            at = end + 1;
            if (!script) continue;
            var (close, after) = FindRawTextEnd(html, at, "script");
            string json = (close < 0 ? html[at..] : html[at..close]).Trim();
            at = after;
            if (json.Length > 0 && HtmlWalker.ExtractAttr(attrs, "type")?.Contains("ld+json", StringComparison.OrdinalIgnoreCase) == true)
                metadata.StructuredData.Add(new StructuredDatum { RawJson = json, SchemaType = ExtractSchemaType(json) });
        }
    }

    /// <summary>
    /// Locate the end of a raw-text element's body: the offset where <c>&lt;/name</c> starts, and
    /// the offset just past the tag's <c>&gt;</c>.
    /// </summary>
    /// <remarks>
    /// The close tag is not always spelled <c>&lt;/style&gt;</c> — whitespace is allowed before
    /// the bracket, and pages in the corpus write <c>&lt;/style\n&gt;</c>. Matching the literal
    /// swallowed the rest of the document, taking every heading and link after it with it.
    /// </remarks>
    private static (int Start, int After) FindRawTextEnd(string html, int from, string name)
    {
        string needle = "</" + name;
        int search = from;
        while (true)
        {
            int close = html.IndexOf(needle, search, StringComparison.OrdinalIgnoreCase);
            if (close < 0) return (-1, html.Length);
            int k = close + needle.Length;
            while (k < html.Length && char.IsWhiteSpace(html[k])) k++;
            if (k < html.Length && html[k] == '>') return (close, k + 1);
            search = close + 1;
        }
    }

    /// <summary>The `dir` attribute's value, or null when it is not one the spec defines.</summary>
    private static TextDirection? ParseTextDirection(string value) => value.Trim().ToLowerInvariant() switch
    {
        "ltr" => TextDirection.LeftToRight,
        "rtl" => TextDirection.RightToLeft,
        "auto" => TextDirection.Auto,
        _ => null,
    };

    /// <summary>
    /// Interpret the collected head entries. Ports <c>extract_document_metadata</c>: a key is
    /// stripped of its <c>meta-</c> prefix, has any colon rewritten to a hyphen, and is matched
    /// case-insensitively; anything unrecognised is kept as a meta tag under the key as spelled.
    /// </summary>
    private static void ApplyHeadMetadata(HtmlMetadata m, SortedDictionary<string, string> head)
    {
        foreach (var (rawKey, value) in head)
        {
            string key = rawKey.StartsWith("meta-", StringComparison.Ordinal) ? rawKey[5..] : rawKey;
            string? replacedKey = key.Contains(':', StringComparison.Ordinal) ? key.Replace(':', '-') : null;
            if (replacedKey is not null) key = replacedKey;
            string lower = key.ToLowerInvariant();

            switch (rawKey)
            {
                case "title": m.Title = value; continue;
                case "canonical": m.CanonicalUrl = value; continue;
                case "base": m.BaseHref = value; continue;
            }
            switch (lower)
            {
                case "title" when !head.ContainsKey("title"): m.Title = value; continue;
                case "description": m.Description = value; continue;
                case "author" or "creator" or "publisher": m.Author ??= value; continue;
                case "keywords" or "news_keywords" or "citation_keywords" or "subject" or "topic"
                    or "category" or "classification":
                    if (m.Keywords.Count == 0) m.Keywords.AddRange(SplitKeywords(value));
                    continue;
            }

            if (lower.StartsWith("og-", StringComparison.Ordinal))
            {
                m.OpenGraph[lower[3..].Replace('-', '_')] = value;
                continue;
            }
            if (lower.StartsWith("twitter-", StringComparison.Ordinal))
            {
                m.TwitterCard[lower["twitter-".Length..].Replace('-', '_')] = value;
                continue;
            }
            if (DublinCorePrefix(lower) is { } dc)
            {
                string field = lower[dc.Length..];
                switch (field)
                {
                    case "title" or "alternative": m.Title ??= value; continue;
                    case "description" or "abstract": m.Description ??= value; continue;
                    case "creator" or "contributor" or "publisher": m.Author ??= value; continue;
                    case "subject" or "keywords":
                        if (m.Keywords.Count == 0) m.Keywords.AddRange(SplitKeywords(value));
                        continue;
                    default:
                        m.MetaTags[dc.TrimEnd('.', '-').Replace('.', '_') + "_" + field.Replace('-', '_')] = value;
                        continue;
                }
            }

            m.MetaTags[replacedKey ?? key] = value;
        }
    }

    /// <summary>The Dublin Core prefix a key carries, including its separator, or null.</summary>
    private static string? DublinCorePrefix(string lower)
    {
        foreach (string prefix in (ReadOnlySpan<string>)["dcterms.", "dcterms-", "dc.", "dc-"])
            if (lower.StartsWith(prefix, StringComparison.Ordinal)) return prefix;
        return null;
    }

    private static IEnumerable<string> SplitKeywords(string value) =>
        value.Split(',').Select(k => k.Trim()).Where(k => k.Length > 0);

    private static string ClassifyLink(string href)
    {
        if (href.StartsWith('#')) return "anchor";
        if (href.StartsWith("mailto:", StringComparison.Ordinal)) return "email";
        if (href.StartsWith("tel:", StringComparison.Ordinal)) return "phone";
        if (href.StartsWith("http://", StringComparison.Ordinal) ||
            href.StartsWith("https://", StringComparison.Ordinal)) return "external";
        if (href.StartsWith('/') || href.StartsWith("../", StringComparison.Ordinal) ||
            href.StartsWith("./", StringComparison.Ordinal)) return "internal";
        return "other";
    }

    /// <summary>
    /// An image source is external only when it names its own scheme. A protocol-relative
    /// <c>//host/path</c> inherits the page's, which makes it relative.
    /// </summary>
    private static string ClassifyImage(string src)
    {
        if (src.StartsWith("data:", StringComparison.Ordinal)) return "data-uri";
        if (src.StartsWith("http://", StringComparison.Ordinal)
            || src.StartsWith("https://", StringComparison.Ordinal)) return "external";
        if (src.StartsWith('<') && src.Contains("svg", StringComparison.Ordinal)) return "inline-svg";
        return "relative";
    }

    private static string? ExtractSchemaType(string json)
    {
        int idx = json.IndexOf("\"@type\"", StringComparison.Ordinal);
        if (idx < 0) return null;
        int colon = json.IndexOf(':', idx);
        if (colon < 0) return null;
        int q1 = json.IndexOf('"', colon);
        if (q1 < 0) return null;
        int q2 = json.IndexOf('"', q1 + 1);
        if (q2 < 0) return null;
        return json[(q1 + 1)..q2];
    }

    private static List<Attribute> ParseAttrs(string attrs, string exclude, bool canonical, out List<string> rel)
    {
        rel = new List<string>();
        var result = new List<Attribute>();
        int i = 0, n = attrs.Length;
        while (i < n)
        {
            while (i < n && char.IsWhiteSpace(attrs[i])) i++;
            if (i >= n) break;
            int ks = i;
            while (i < n && attrs[i] != '=' && !char.IsWhiteSpace(attrs[i]) && attrs[i] != '>') i++;
            string key = HtmlWalker.TrimAttributeNameStart(attrs[ks..i]);
            if (key.Length == 0) { i++; continue; }
            // Recorded lower-case: the parser upstream collects from stores names folded, so
            // `<IMG ALIGN=…>` records `align`.
            key = key.ToLowerInvariant();
            while (i < n && char.IsWhiteSpace(attrs[i])) i++;
            string value = "";
            if (i < n && attrs[i] == '=')
            {
                i++;
                while (i < n && char.IsWhiteSpace(attrs[i])) i++;
                if (i < n && (attrs[i] == '"' || attrs[i] == '\''))
                {
                    char q = attrs[i++];
                    int vs = i;
                    while (i < n && attrs[i] != q) i++;
                    value = attrs[vs..i];
                    if (i < n) i++;
                }
                else
                {
                    int vs = i;
                    while (i < n && !char.IsWhiteSpace(attrs[i]) && attrs[i] != '>') i++;
                    value = attrs[vs..i];
                }
            }
            // Attribute values are recorded as written. The collector reads the attribute; it
            // does not resolve it, so `alt="\lambda&gt;0"` keeps its reference.
            if (canonical) value = HtmlToMarkdown.CanonicalizeAttrValue(value);
            if (key == "rel")
                rel.AddRange(value.Split(' ', StringSplitOptions.RemoveEmptyEntries));
            if (!key.Equals(exclude, StringComparison.OrdinalIgnoreCase))
                result.Add(new Attribute(key, value));
        }
        // html-to-markdown collects attributes into a BTreeMap → alphabetical by key.
        result.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
        return result;
    }

    // Shapes for HtmlMetadata's List<object> collections. Serialized with the global
    // snake_case policy → level/text/depth/html_offset, link_type, image_type, etc.
    private sealed record Attribute(string Key, string Value);

    private sealed record Size(uint Width, uint Height);

    private sealed class Header
    {
        public int Level { get; set; }
        public string Text { get; set; } = "";

        /// <summary>The heading's `id` attribute, which is what an in-page link targets.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Id { get; set; }

        public int Depth { get; set; }
        public int HtmlOffset { get; set; }
    }

    private sealed class Link
    {
        public string Href { get; set; } = "";
        public string Text { get; set; } = "";
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? Title { get; set; }
        public string LinkType { get; set; } = "other";
        public List<string> Rel { get; set; } = new();
        public List<Attribute> Attributes { get; set; } = new();
    }

    private sealed class Img
    {
        public string Src { get; set; } = "";

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Alt { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Title { get; set; }

        /// <summary>
        /// Always serialised, as null when the element states no size — the collector's own
        /// field carries no skip, so a sizeless image still names the key.
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
        public Size? Dimensions { get; set; }

        public string ImageType { get; set; } = "external";
        public List<Attribute> Attributes { get; set; } = new();
    }

    private sealed class StructuredDatum
    {
        public string DataType { get; set; } = "json-ld";
        public string RawJson { get; set; } = "";
        public string? SchemaType { get; set; }
    }
}
