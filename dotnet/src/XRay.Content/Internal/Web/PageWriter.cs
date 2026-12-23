using System.Text;
using System.Text.RegularExpressions;
using XRay.Content.Core;
using XRay.Content.Internal.Html;

namespace XRay.Content.Internal.Web;

/// <summary>
/// Writes a page of an archive as one document that fetches nothing and runs nothing. The page is not edited: it is taken
/// apart into tags and text and written anew, so what a browser sees is what was looked at here. A policy
/// (<c>Content-Security-Policy</c>) in its head forbids the same things again.
/// </summary>
internal sealed partial class PageWriter(WebArchive archive, long room, Action<string> warn)
{
    /// <summary>Frames in frames.</summary>
    private const int MaxFrameDepth = 8, MaxImportDepth = 16, MaxFrames = 10_000;

    private const string Head =
        "<meta charset=\"utf-8\"><meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; img-src data:; "
        + "style-src 'unsafe-inline'; font-src data:; form-action 'none'; base-uri 'none'\">"
        + "<meta http-equiv=\"x-dns-prefetch-control\" content=\"off\"><meta name=\"referrer\" content=\"no-referrer\">";

    /// <summary>Dropped with the tag alone; what is between the tags of one stays.</summary>
    private static readonly HashSet<string> Dropped = new(StringComparer.Ordinal)
    {
        "script", "noscript", "base", "link", "meta", "object", "embed", "applet", "param", "source", "track", "bgsound", "portal", "fencedframe",
        "noembed", "noframes", "template", "animate", "set", "animatemotion", "animatetransform", "handler", "listener",
    };

    /// <summary>Attributes that fetch, send or run something, and have no use left. Those that start with <c>on</c> go as well.</summary>
    private static readonly HashSet<string> DroppedAttributes = new(StringComparer.Ordinal)
    {
        "srcset", "imagesrcset", "ping", "attributionsrc", "action", "formaction", "integrity", "nonce", "crossorigin", "srcdoc", "manifest",
        "codebase", "classid", "archive", "data", "profile", "longdesc", "cite", "lowsrc", "dynsrc", "target", "rel", "referrerpolicy",
        "http-equiv", "code", "object", "is", "autofocus", "autoplay", "download", "xml:base", "fetchpriority", "itemtype", "itemid",
    };

    /// <summary>Attributes that are words for people or for style sheets, whatever they look like.</summary>
    private static bool IsWords(string name) =>
        name is "title" or "alt" or "value" or "placeholder" or "label" or "content" or "summary" or "class" or "id" or "name" or "xmlns"
        || name.StartsWith("data-", StringComparison.Ordinal) || name.StartsWith("aria-", StringComparison.Ordinal) || name.StartsWith("xmlns:", StringComparison.Ordinal);

    private readonly Dictionary<WebPart, string?> _sheets = [];
    private readonly HashSet<WebPart> _framesOpen = [];
    private int _imports, _frames;
    /// <summary>Set by the first frame that did not fit: one after another would each be written for nothing.</summary>
    private bool _full;

    public string Write(WebPart page) => Write(page, room, 0);

    private string Write(WebPart page, long space, int depth)
    {
        if (!page.IsHtml)
            return Limited("<!DOCTYPE html><html><head>" + Head + "</head><body><pre>" + Escape(page.Text()) + "</pre></body></html>", space);

        var html = page.Html();
        var tokens = new HtmlTokens(html);
        var links = new PageLinks(archive, page, html);
        var output = new StringBuilder();
        bool headed = false, cut = false;
        int foreign = 0, skipped = 0;
        var templates = new Stack<bool>();

        void NeedHead()
        {
            if (headed) return;
            headed = true;
            output.Append(Head);
        }

        for (int i = 0; tokens.Read(); i++)
        {
            Cancel.Every(i, 0xFF);
            // Room is left for closing the page.
            if (output.Length + (long)tokens.Raw.Length > space - 512)
            {
                cut = true;
                break;
            }
            string name = tokens.Name;
            switch (tokens.Kind)
            {
                case HtmlTokenKind.Doctype:
                    // It decides how the page is laid out, and names a file no browser fetches.
                    if (output.Length == 0) output.Append(PlainDoctype().IsMatch(tokens.Raw) ? tokens.Raw : "<!DOCTYPE html>");
                    break;
                case HtmlTokenKind.Text or HtmlTokenKind.CData when skipped > 0:
                    break;
                case HtmlTokenKind.Text:
                    if (!tokens.Raw.IsWhiteSpace()) NeedHead();
                    Text(output, tokens.Raw);
                    break;
                case HtmlTokenKind.CData when foreign > 0:
                    output.Append(Escape(tokens.Raw["<![CDATA[".Length..].ToString().Replace("]]>", "", StringComparison.Ordinal)));
                    break;
                case HtmlTokenKind.RawText when skipped == 0:
                    if (name == "style") Style(output, tokens.Raw.ToString(), page, foreign > 0, space);
                    // References mean something in these two, so they stay; a tag does not, and is made to mean nothing.
                    else if (name is "title" or "textarea") Text(output, tokens.Raw);
                    else if (name is "xmp" or "plaintext") output.Append(Escape(tokens.Raw.ToString()));
                    break;
                case HtmlTokenKind.StartTag when name == "template":
                    NeedHead();
                    // Chrome writes the insides of a component this way; any other template shows nothing.
                    bool shadow = skipped == 0 && (tokens.Value("shadowrootmode") ?? tokens.Value("shadowmode")) is "open" or "closed";
                    templates.Push(shadow);
                    if (shadow) output.Append("<template shadowrootmode=\"open\">");
                    else skipped++;
                    break;
                case HtmlTokenKind.EndTag when name == "template":
                    if (!templates.TryPop(out bool written)) break;
                    if (written) output.Append("</template>");
                    else skipped--;
                    break;
                case HtmlTokenKind.StartTag when skipped == 0:
                    if (name == "html") { Tag(output, tokens, links, foreign, space); break; }
                    if (name == "head")
                    {
                        output.Append("<head>");
                        NeedHead();
                        break;
                    }
                    NeedHead();
                    if (name is "svg" or "math" && !tokens.SelfClosing) foreign++;
                    if (name == "link") Link(output, tokens, page, space);
                    else if (name == "meta") Viewport(output, tokens);
                    else if (name is "iframe" or "frame") Frame(output, tokens, links, space, depth);
                    else if (!Dropped.Contains(name)) Tag(output, tokens, links, foreign, space);
                    break;
                case HtmlTokenKind.EndTag when skipped == 0:
                    if (name is "svg" or "math" && foreign > 0) foreign--;
                    if (!Dropped.Contains(name) && name is not ("iframe" or "frame") && TagName().IsMatch(name)) output.Append("</").Append(Renamed(name)).Append('>');
                    break;
            }
        }
        if (cut) warn("The page is longer than the limit, so its end is missing.");
        NeedHead();
        return output.ToString();
    }

    private string Limited(string text, long space)
    {
        if (text.Length <= space) return text;
        warn("The page is longer than the limit, so its end is missing.");
        return text[..(int)space];
    }

    /// <summary>Old pages of frames have no body; a browser drops all else in one, so they are written as an ordinary page.</summary>
    private static string Renamed(string name) => name switch { "frameset" => "div", "plaintext" or "xmp" => "pre", _ => name };

    private static void Text(StringBuilder output, ReadOnlySpan<char> text)
    {
        int open;
        while ((open = text.IndexOf('<')) >= 0)
        {
            output.Append(text[..open]).Append("&lt;");
            text = text[(open + 1)..];
        }
        output.Append(text);
    }

    private static string Escape(string text) =>
        text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace("\"", "&quot;", StringComparison.Ordinal);

    private static void Attribute(StringBuilder output, string name, string value) =>
        output.Append(' ').Append(name).Append("=\"").Append(Escape(value)).Append('"');

    private void Tag(StringBuilder output, HtmlTokens tokens, PageLinks links, int foreign, long space)
    {
        string name = tokens.Name;
        if (!TagName().IsMatch(name)) return;
        output.Append('<').Append(Renamed(name));
        bool linked = false;
        foreach (var attribute in tokens.Attributes)
        {
            string key = attribute.Name;
            if (key.StartsWith("on", StringComparison.Ordinal) || DroppedAttributes.Contains(key) || !AttributeName().IsMatch(key)) continue;
            string value = tokens.Value(attribute);
            switch (key)
            {
                case "href" or "xlink:href" when name is "a" or "area":
                    if (links.Link(value) is not { } target) break;
                    linked |= !target.StartsWith('#');
                    Attribute(output, key, target);
                    break;
                case "src" when name is "img" or "input":
                case "href" or "xlink:href" when name is "image" or "feimage":
                case "poster" or "background":
                    if (Picture(links.Find(value), value, space - output.Length) is { } picture) Attribute(output, key, picture);
                    break;
                case "src":
                    break;
                case "href" or "xlink:href":
                    if (value.StartsWith('#')) Attribute(output, key, value);
                    break;
                case "style":
                    if (Css(value, links, space - output.Length, 0) is { Length: > 0 } style) Attribute(output, key, style);
                    break;
                default:
                    if (!IsWords(key))
                    {
                        if (Scheme().IsMatch(value)) break;
                        // Drawings say in attributes what a sheet would: fill="url(…)".
                        if (value.Contains('(') || value.Contains('\\')) value = Css(value, links, space - output.Length, 0);
                    }
                    Attribute(output, key, value);
                    break;
            }
        }
        if (name == "img" && tokens.Value("src") is null && FromSet(tokens.Value("srcset"), links, space - output.Length) is { } chosen) Attribute(output, "src", chosen);
        // A frame that lets a link open does it in a window of its own, so the page stays.
        if (linked) output.Append(" target=\"_blank\" rel=\"noopener noreferrer\"");
        output.Append(tokens.SelfClosing && foreign > 0 ? "/>" : ">");
    }

    private string? FromSet(string? set, PageLinks links, long space)
    {
        foreach (string candidate in set?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [])
        {
            string address = candidate.Split(' ')[0];
            if (Picture(links.Find(address), address, space) is { } picture) return picture;
        }
        return null;
    }

    /// <summary>A picture as a <c>data:</c> URI, or null when the archive does not hold it.</summary>
    private string? Picture(WebPart? part, string address, long space)
    {
        if (part is null) return address.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) ? address : null;
        string type = part.Type;
        if (!part.IsImage || !MediaType().IsMatch(type))
        {
            if (PictureType(part.Bytes) is not { } found) return null;
            type = found;
        }
        return Data(part, type, space);
    }

    /// <summary>What a sheet refers to: a picture or a font.</summary>
    private string? SheetFile(WebPart? part, long space)
    {
        if (part is null) return null;
        if (Picture(part, "", space) is { } picture) return picture;
        var bytes = part.Bytes.AsSpan();
        bool font = bytes.StartsWith("wOFF"u8) || bytes.StartsWith("wOF2"u8) || bytes.StartsWith("OTTO"u8) || bytes.StartsWith("ttcf"u8)
            || bytes.StartsWith((ReadOnlySpan<byte>)[0, 1, 0, 0]) || bytes.StartsWith("true"u8);
        return font ? Data(part, "font/" + (bytes[0] == 'w' ? bytes[3] == '2' ? "woff2" : "woff" : bytes[0] == 'O' ? "otf" : "ttf"), space) : null;
    }

    private string? Data(WebPart part, string type, long space)
    {
        long length = part.Bytes.Length / 3L * 4 + type.Length + 32;
        if (length <= space - 512) return $"data:{type};base64,{Convert.ToBase64String(part.Bytes)}";
        warn("The pictures and fonts that did not fit into the limit are missing.");
        return null;
    }

    private static string? PictureType(byte[] bytes)
    {
        try { return "image/" + Imaging.ImageHeader.Read(bytes).Format.ToLowerInvariant(); }
        catch (Exception e) when (Cancel.NotCancelling && e is InvalidDataException or ArgumentException or IndexOutOfRangeException) { return null; }
    }

    // ── sheets ───────────────────────────────────────────────────────────────

    private void Style(StringBuilder output, string css, WebPart page, bool foreign, long space)
    {
        string clean = Css(css, new PageLinks(archive, page, null), space - output.Length, 0);
        // In a drawing the content of a style element is text like any other, with references in it.
        output.Append(foreign ? clean.Replace("&", "\\26 ", StringComparison.Ordinal) : clean);
    }

    private string Css(string css, PageLinks links, long space, int depth)
    {
        int limit = (int)Math.Clamp(space - 512, 0, int.MaxValue - 1024);
        var cleaner = new CssCleaner(
            address => SheetFile(links.Find(address), limit),
            address => depth < MaxImportDepth && _imports++ < 10_000 ? Sheet(links.Find(address), limit, depth + 1) : null, limit);
        string clean = cleaner.Clean(css);
        if (cleaner.Cut) warn("The style sheets that did not fit into the limit are missing.");
        return clean;
    }

    private string? Sheet(WebPart? part, long space, int depth)
    {
        if (part is null || part.IsHtml || part.IsImage) return null;
        // While a sheet is being cleaned it stands here empty, so one that imports itself ends.
        if (_sheets.TryGetValue(part, out string? known)) return known;
        _sheets[part] = null;
        return _sheets[part] = Css(part.Text(), new PageLinks(archive, part, null), space, depth);
    }

    private void Link(StringBuilder output, HtmlTokens tokens, WebPart page, long space)
    {
        string[] kinds = (tokens.Value("rel") ?? "").ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (!kinds.Contains("stylesheet") || kinds.Contains("alternate") || tokens.Value("disabled") is not null || tokens.Value("href") is not { } address) return;
        if (Sheet(new PageLinks(archive, page, null).Find(address), space - output.Length, 0) is not { Length: > 0 } css) return;
        if (output.Length + (long)css.Length > space - 512)
        {
            warn("The style sheets that did not fit into the limit are missing.");
            return;
        }
        output.Append("<style");
        if (tokens.Value("media") is { Length: > 0 } media) Attribute(output, "media", media);
        output.Append('>').Append(css).Append("</style>");
    }

    private static void Viewport(StringBuilder output, HtmlTokens tokens)
    {
        if (!string.Equals(tokens.Value("name"), "viewport", StringComparison.OrdinalIgnoreCase) || tokens.Value("content") is not { } content) return;
        output.Append("<meta name=\"viewport\"");
        Attribute(output, "content", content);
        output.Append('>');
    }

    // ── frames ───────────────────────────────────────────────────────────────

    private void Frame(StringBuilder output, HtmlTokens tokens, PageLinks links, long space, int depth)
    {
        string? inner = null;
        long left = space - output.Length - 1024;
        if (!_full && _frames++ < MaxFrames && depth < MaxFrameDepth && left > 1024 && links.Find(tokens.Value("src")) is { IsHtml: true } part && _framesOpen.Add(part))
        {
            // Each level of frames escapes the one below it again.
            inner = Write(part, left, depth + 1);
            _framesOpen.Remove(part);
            inner = Escape(inner);
            if (inner.Length > left)
            {
                warn("The frames that did not fit into the limit are missing.");
                inner = null;
                _full = true;
            }
        }
        output.Append("<iframe sandbox=\"allow-popups allow-popups-to-escape-sandbox\"");
        if (tokens.Name == "frame") output.Append(" style=\"width:100%;height:90vh;border:0\"");
        foreach (string name in (string[])["id", "class", "width", "height", "title", "frameborder", "scrolling", "align", "marginwidth", "marginheight"])
            if (tokens.Value(name) is { } value) Attribute(output, name, value);
        if (tokens.Name != "frame" && tokens.Value("style") is { } style) Attribute(output, "style", Css(style, links, left, 0));
        if (inner is not null) output.Append(" srcdoc=\"").Append(inner).Append('"');
        output.Append("></iframe>");
    }

    [GeneratedRegex(@"^[a-z][a-z0-9:._-]{0,63}\z")] private static partial Regex TagName();
    [GeneratedRegex(@"^[a-z_@:][a-z0-9:._-]{0,127}\z")] private static partial Regex AttributeName();
    [GeneratedRegex(@"^[a-z0-9.+-]+/[a-z0-9.+-]+\z")] private static partial Regex MediaType();
    [GeneratedRegex(@"^[\s\x00-\x20]*([a-z][a-z0-9+.\t\r\n-]*:|[/\\]{2})", RegexOptions.IgnoreCase)] private static partial Regex Scheme();
    [GeneratedRegex(@"^<!doctype\s+html[\w\s""'/.:+-]*>\z", RegexOptions.IgnoreCase)] private static partial Regex PlainDoctype();
}
