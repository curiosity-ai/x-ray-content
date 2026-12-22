using System.Text;
using System.Text.Json;
using XRay.Content.Core;
using XRay.Content.Internal.Markup;
using XRay.Content.Types;

namespace XRay.Content.Extractors;

/// <summary>
/// FictionBook (FB2) extractor. Ported from Rust `extractors/fictionbook.rs`. Uses a small
/// quick_xml-style pull reader (raw text + separate general-entity refs) to preserve the exact
/// whitespace/entity handling of the Rust extractor. Embedded images and links are not extracted
/// (they do not affect plain/json/metadata/tables parity).
/// </summary>
public sealed class FictionBookExtractor : IExtractor
{
    public IEnumerable<string> SupportedMimeTypes => new[]
    {
        "application/x-fictionbook+xml", "text/x-fictionbook", "application/x-fictionbook",
    };
    public int Priority => 50;

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        var decoded = SourceText.DecodeXml(content);
        string xml = decoded.Text;

        var metadata = ExtractMetadata(xml, SecurityBudget.FromConfig(config));
        // Tables are parsed in place during the body walk. A separate pass raw-pushing them
        // recorded the data without a matching Table element, so no renderer emitted them and
        // every table's text was missing from the extracted document.
        var doc = BuildInternalDocument(xml, SecurityBudget.FromConfig(config));
        doc.MimeType = mimeType;
        doc.Metadata = metadata;
        SourceText.WarnIfLossy(doc.ProcessingWarnings, decoded, "fictionbook", "FictionBook source");
        return doc;
    }

    // ── metadata ──────────────────────────────────────────────────────────

    private static Metadata ExtractMetadata(string xml, SecurityBudget budget)
    {
        var reader = new Reader(xml, budget);
        var meta = new Metadata();
        var authorDetails = new List<Dictionary<string, string>>();
        bool inTitleInfo = false, inDescription = false, inAuthor = false, inAnnotation = false;
        var genres = new List<string>();
        var sequences = new List<string>();
        var authors = new List<string>();
        var annotationText = new StringBuilder();
        string firstName = "", middleName = "", lastName = "", nickname = "";

        while (true)
        {
            var ev = reader.Read();
            if (ev.Kind == EvKind.Eof) break;
            if (ev.Kind == EvKind.Start)
            {
                string tag = ev.Name;
                switch (tag)
                {
                    case "description": inDescription = true; break;
                    case "title-info" when inDescription: inTitleInfo = true; break;
                    case "author" when inTitleInfo:
                        inAuthor = true; firstName = ""; middleName = ""; lastName = ""; nickname = ""; break;
                    case "first-name" when inAuthor: firstName = ReadTextTrimmed(reader); break;
                    case "middle-name" when inAuthor: middleName = ReadTextTrimmed(reader); break;
                    case "last-name" when inAuthor: lastName = ReadTextTrimmed(reader); break;
                    case "nickname" when inAuthor: nickname = ReadTextTrimmed(reader); break;
                    case "annotation" when inTitleInfo: inAnnotation = true; annotationText.Clear(); break;
                    case "genre" when inTitleInfo:
                    {
                        string g = ReadTextTrimmed(reader);
                        if (g.Length != 0 && g != "unrecognised") genres.Add(g);
                        break;
                    }
                    case "sequence" when inTitleInfo:
                        AddSequence(ev.Attributes, sequences); break;
                    case "date" when inTitleInfo:
                    {
                        string d = ReadTextTrimmed(reader);
                        if (d.Length != 0) meta.CreatedAt = d;
                        break;
                    }
                    case "lang" when inTitleInfo:
                    {
                        string l = ReadTextTrimmed(reader);
                        if (l.Length != 0) meta.Language = l;
                        break;
                    }
                    case "book-title" when inTitleInfo:
                    {
                        string t = ReadTextTrimmed(reader);
                        if (t.Length != 0) meta.Title = t;
                        break;
                    }
                }
            }
            else if (ev.Kind == EvKind.Empty)
            {
                if (ev.Name == "sequence" && inTitleInfo) AddSequence(ev.Attributes, sequences);
            }
            else if (ev.Kind == EvKind.End)
            {
                switch (ev.Name)
                {
                    case "title-info": inTitleInfo = false; break;
                    case "description": inDescription = false; break;
                    case "author" when inAuthor:
                    {
                        inAuthor = false;
                        var parts = new List<string>();
                        if (firstName.Length != 0) parts.Add(firstName);
                        if (middleName.Length != 0) parts.Add(middleName);
                        if (lastName.Length != 0) parts.Add(lastName);
                        string fullName = string.Join(" ", parts);
                        if (fullName.Length != 0)
                        {
                            var detail = new Dictionary<string, string>();
                            if (firstName.Length != 0) detail["first_name"] = firstName;
                            if (middleName.Length != 0) detail["middle_name"] = middleName;
                            if (lastName.Length != 0) detail["last_name"] = lastName;
                            if (nickname.Length != 0) detail["nickname"] = nickname;
                            authors.Add(fullName);
                            authorDetails.Add(detail);
                        }
                        else if (nickname.Length != 0)
                        {
                            authors.Add(nickname);
                            authorDetails.Add(new Dictionary<string, string> { ["nickname"] = nickname });
                        }
                        break;
                    }
                    case "annotation" when inAnnotation: inAnnotation = false; break;
                }
            }
            else if (ev.Kind == EvKind.Text && inAnnotation)
            {
                string trimmed = ev.Text.Trim();
                if (trimmed.Length != 0)
                {
                    if (annotationText.Length != 0) annotationText.Append(' ');
                    annotationText.Append(trimmed);
                }
            }
        }

        if (genres.Count != 0) meta.Subject = string.Join(", ", genres);
        if (authors.Count != 0) meta.Authors = authors;

        meta.Format = new FormatMetadata
        {
            FormatType = "fiction_book",
            Payload = new FictionBookMetadata
            {
                Genres = genres,
                Sequences = sequences,
                Annotation = annotationText.Length != 0 ? annotationText.ToString() : null,
            },
        };

        if (authorDetails.Count != 0)
            meta.Additional["author_details"] = JsonSerializer.SerializeToElement(authorDetails, Json.Options);

        return meta;
    }

    private static void AddSequence(List<(string, string)> attrs, List<string> sequences)
    {
        string seqName = "", seqNumber = "";
        foreach (var (k, v) in attrs)
        {
            if (k == "name") seqName = v;
            else if (k == "number") seqNumber = v;
        }
        if (seqName.Length != 0)
            sequences.Add(seqNumber.Length == 0 ? seqName : $"{seqName} #{seqNumber}");
    }

    private static string ReadTextTrimmed(Reader reader)
    {
        var ev = reader.Read();
        return ev.Kind == EvKind.Text ? ev.Text.Trim() : "";
    }

    // ── tables ──────────────────────────────────────────────────────────────

    private static List<List<string>> ExtractTable(Reader reader)
    {
        var table = new List<List<string>>();
        var currentRow = new List<string>();
        bool inRow = false;
        int tableDepth = 1;
        while (true)
        {
            var ev = reader.Read();
            if (ev.Kind == EvKind.Eof) break;
            if (ev.Kind == EvKind.Start)
            {
                switch (ev.Name)
                {
                    case "table": tableDepth++; break;
                    case "tr": inRow = true; currentRow = new List<string>(); break;
                    case "td" or "th" when inRow:
                        currentRow.Add(ExtractTextContent(reader));
                        break;
                }
            }
            else if (ev.Kind == EvKind.End)
            {
                if (ev.Name == "table") { tableDepth--; if (tableDepth == 0) break; }
                else if (ev.Name == "tr" && inRow)
                {
                    if (currentRow.Count > 0) { table.Add(currentRow); currentRow = new List<string>(); }
                    inRow = false;
                }
            }
        }
        return table;
    }

    // ── text extraction ──────────────────────────────────────────────────────

    private static string ExtractTextContent(Reader reader)
    {
        var text = new StringBuilder();
        int depth = 0;
        while (true)
        {
            var ev = reader.Read();
            if (ev.Kind == EvKind.Start)
            {
                if (ev.Name == "empty-line") text.Append('\n');
                depth++;
            }
            else if (ev.Kind == EvKind.End)
            {
                if (depth == 0) break;
                depth--;
                if ((ev.Name == "p" || ev.Name == "cite" || ev.Name == "section")
                    && text.Length != 0 && text[^1] != '\n') text.Append('\n');
            }
            else if (ev.Kind == EvKind.Text)
            {
                string normalized = NormalizeWhitespace(ev.Text);
                bool hadTrailing = ev.Text.Length > 0 && char.IsWhiteSpace(ev.Text[^1]);
                if (normalized.Length != 0)
                {
                    bool startsPunct = normalized[0] is '.' or ',' or ';' or ':' or '!' or '?' or ')' or ']' or '[';
                    if (text.Length != 0 && text[^1] != ' ' && text[^1] != '\n' && !startsPunct) text.Append(' ');
                    text.Append(normalized);
                    if (hadTrailing) text.Append(' ');
                }
            }
            else if (ev.Kind == EvKind.CData)
            {
                if (ev.Text.Trim().Length != 0)
                {
                    if (text.Length != 0 && text[^1] != '\n') text.Append('\n');
                    text.Append(ev.Text);
                    text.Append('\n');
                }
            }
            else if (ev.Kind == EvKind.GeneralRef)
            {
                string resolved = ResolveGeneralRef(ev.Name);
                if (resolved.Length != 0) text.Append(resolved);
            }
            else if (ev.Kind == EvKind.Eof) break;
        }
        var lines = MarkupHelpers.Lines(text.ToString()).Select(l => l.Trim()).Where(l => l.Length != 0);
        return string.Join("\n", lines);
    }

    /// <summary>
    /// Read one paragraph, pushing it — and any footnote reference inside it — onto the builder.
    /// </summary>
    /// <remarks>
    /// The references follow the paragraph: pushing the text before each one as a paragraph of its own would split the
    /// sentence around it. <paramref name="noteMarkers"/> learns what each note's reference shows.
    /// </remarks>
    private static void ExtractParagraphWithAnnotations(Reader reader, InternalDocumentBuilder builder, Dictionary<string, string> noteMarkers)
    {
        var text = new Utf8Buf();
        var anns = new List<TextAnnotation>();
        int depth = 0;
        bool endsWithSpace = false;
        // A list rather than a Stack: the joining space inserted below has to bump the
        // recorded start of every entry that begins exactly there, which means writing
        // through entries a Stack only lets us peek at.
        var formatStack = new List<(string Tag, uint Start)>();

        var references = new List<(string Marker, string Key)>();

        while (true)
        {
            var ev = reader.Read();
            if (ev.Kind == EvKind.Start)
            {
                // `<a l:href="#id">` inside a paragraph is a footnote reference; the id is the
                // note it points at and the element's text is the marker the reader sees.
                if (ev.Name == "a")
                {
                    string href = ev.Attributes
                        .Where(a => a.Item1 is "l:href" or "xlink:href" or "href")
                        .Select(a => a.Item2).FirstOrDefault() ?? "";
                    if (href.StartsWith('#') && href.Length > 1)
                    {
                        references.Add((ExtractInlineLabel(reader), href[1..]));
                        continue;
                    }
                }

                depth++;
                if (ev.Name is "emphasis" or "strong" or "strikethrough" or "code")
                    formatStack.Add((ev.Name, text.Len));
            }
            else if (ev.Kind == EvKind.End)
            {
                if ((ev.Name == "p" || ev.Name == "v") && depth <= 1) break;
                if (ev.Name is "emphasis" or "strong" or "strikethrough" or "code" && formatStack.Count > 0)
                {
                    var (fmtTag, start) = formatStack[^1];
                    formatStack.RemoveAt(formatStack.Count - 1);
                    uint end = text.Len;
                    if (end > start)
                    {
                        AnnotationKind? kind = fmtTag switch
                        {
                            "emphasis" => MarkupHelpers.Italic,
                            "strong" => MarkupHelpers.Bold,
                            "strikethrough" => MarkupHelpers.Strikethrough,
                            "code" => MarkupHelpers.Code,
                            _ => null,
                        };
                        if (kind is not null) anns.Add(MarkupHelpers.Annotation(start, end, kind));
                    }
                }
                if (depth > 0) depth--;
            }
            else if (ev.Kind == EvKind.Text)
            {
                string normalized = NormalizeWhitespace(ev.Text);
                if (normalized.Length != 0)
                {
                    if (text.Len != 0 && !endsWithSpace)
                    {
                        // NormalizeWhitespace trims trailing whitespace off the preceding text
                        // run, so the joining space inserted here lands exactly at the byte offset
                        // any still-open formatStack entry recorded as its annotation start. Left
                        // unbumped, that entry's span swallows this space -- e.g. <code> right
                        // after "Some " records start=4 for "Some", then this append moves the
                        // real "code" text to byte 5, so the emitted Code annotation covers
                        // " code" instead of "code" (upstream #859).
                        uint joinPos = text.Len;
                        text.Append(" ");
                        for (int i = 0; i < formatStack.Count; i++)
                        {
                            if (formatStack[i].Start == joinPos)
                                formatStack[i] = (formatStack[i].Tag, formatStack[i].Start + 1);
                        }
                    }
                    text.Append(normalized);
                    endsWithSpace = normalized[^1] == ' ';
                }
            }
            else if (ev.Kind == EvKind.GeneralRef)
            {
                string resolved = ResolveGeneralRef(ev.Name);
                if (resolved.Length != 0) text.Append(resolved);
            }
            else if (ev.Kind == EvKind.Eof) break;
        }
        string paragraph = text.ToString().Trim();
        if (paragraph.Length != 0) builder.PushParagraph(paragraph, anns, null, null);
        foreach (var (marker, key) in references)
        {
            builder.PushFootnoteRef(marker, key, null);
            noteMarkers.TryAdd(key, marker);
        }
    }

    /// <summary>The visible text of an inline element, read to its closing tag.</summary>
    private static string ExtractInlineLabel(Reader reader)
    {
        var label = new StringBuilder();
        int depth = 1;
        while (true)
        {
            var ev = reader.Read();
            if (ev.Kind == EvKind.Start) depth++;
            else if (ev.Kind == EvKind.End) { depth--; if (depth == 0) break; }
            else if (ev.Kind == EvKind.Text)
            {
                string trimmed = ev.Text.Trim();
                if (trimmed.Length == 0) continue;
                if (label.Length != 0) label.Append(' ');
                label.Append(trimmed);
            }
            else if (ev.Kind == EvKind.Eof) break;
        }
        return label.ToString();
    }

    /// <summary>The note's own title, usually its number, and the rest of its text.</summary>
    private static (string Title, string Body) ExtractFootnoteText(Reader reader)
    {
        StringBuilder title = new(), body = new();
        int sectionDepth = 1, depth = 0, titleDepth = -1;
        while (true)
        {
            var ev = reader.Read();
            if (ev.Kind == EvKind.Start)
            {
                if (ev.Name == "section") sectionDepth++;
                else if (ev.Name == "title" && depth == 0 && title.Length == 0) titleDepth = depth;
                depth++;
            }
            else if (ev.Kind == EvKind.End)
            {
                depth = Math.Max(depth - 1, 0);
                if (ev.Name == "section")
                {
                    if (--sectionDepth == 0) break;
                }
                else if (titleDepth == depth) titleDepth = -1;
            }
            else if (ev.Kind == EvKind.Text)
            {
                string trimmed = ev.Text.Trim();
                if (trimmed.Length == 0) continue;
                var target = titleDepth >= 0 ? title : body;
                if (target.Length != 0) target.Append(' ');
                target.Append(trimmed);
            }
            else if (ev.Kind == EvKind.Eof) break;
        }
        return (title.ToString().Trim(), body.ToString().Trim());
    }

    // ── build ────────────────────────────────────────────────────────────────

    private static InternalDocument BuildInternalDocument(string xml, SecurityBudget budget)
    {
        var reader = new Reader(xml, budget);
        var builder = new InternalDocumentBuilder("fictionbook");
        bool inBody = false, isNotesBody = false;
        int sectionDepth = 0;
        int footnoteCounter = 0;
        var noteMarkers = new Dictionary<string, string>(StringComparer.Ordinal);

        while (true)
        {
            var ev = reader.Read();
            if (ev.Kind == EvKind.Eof) break;
            if (ev.Kind == EvKind.Start)
            {
                string tag = ev.Name;
                if (tag == "table")
                {
                    // A table is nested directly inside the body, so parsing it here keeps it
                    // where the document put it.
                    var cells = ExtractTable(reader);
                    cells = budget.Cells.Fit(cells, $"table {builder.TableCount + 1}");
                    if (cells.Count > 0) builder.PushTableFromCells(cells, null, null);
                }
                else if (tag == "body")
                {
                    bool isNotes = ev.Attributes.Any(a => a.Item1 == "name" && a.Item2 == "notes");
                    if (isNotes) isNotesBody = true; else inBody = true;
                }
                else if (tag == "section" && inBody) sectionDepth = Math.Min(sectionDepth + 1, 255);
                else if (tag == "title" && inBody)
                {
                    string text = ExtractTextContent(reader);
                    if (text.Length != 0)
                    {
                        int level = sectionDepth == 0 ? 1 : Math.Min(sectionDepth + 1, 6);
                        builder.PushHeading((byte)level, text, null, null);
                    }
                }
                else if (tag is "p" or "v" && inBody && !isNotesBody)
                {
                    ExtractParagraphWithAnnotations(reader, builder, noteMarkers);
                }
                else if (tag == "subtitle" && inBody && !isNotesBody)
                {
                    string text = ExtractTextContent(reader);
                    if (text.Length != 0)
                    {
                        int level = Math.Min(sectionDepth + 2, 6);
                        builder.PushHeading((byte)level, text, null, null);
                    }
                }
                else if ((tag == "text-author" || tag == "date") && inBody && !isNotesBody)
                {
                    string text = ExtractTextContent(reader);
                    if (text.Length != 0) builder.PushParagraph(text, new(), null, null);
                }
                else if (tag == "cite" && inBody)
                {
                    string text = ExtractTextContent(reader);
                    if (text.Length != 0)
                    {
                        builder.PushQuoteStart();
                        builder.PushParagraph(text, new(), null, null);
                        builder.PushQuoteEnd();
                    }
                }
                else if ((tag == "programlisting" || tag == "code") && inBody)
                {
                    string text = ExtractTextContent(reader);
                    if (text.Length != 0) builder.PushCode(text, null, null, null);
                }
                else if (tag == "section" && isNotesBody)
                {
                    // The note's own id is what its `<a href="#id">` reference in the body names,
                    // so it is the key that pairs the two. A synthetic one is used only where the
                    // document omits the id, rather than dropping unreferenceable content.
                    string noteId = ev.Attributes.Where(a => a.Item1 == "id").Select(a => a.Item2).FirstOrDefault() ?? "";
                    var (title, body) = ExtractFootnoteText(reader);
                    if (title.Length != 0 || body.Length != 0)
                    {
                        // A title that repeats the marker its reference shows is left out; any other is content.
                        bool repeats = title.Length != 0 && noteMarkers.GetValueOrDefault(noteId) == title;
                        string text = repeats || title.Length == 0 ? body : body.Length == 0 ? title : $"{title} {body}";
                        string key = noteId;
                        if (key.Length == 0)
                        {
                            footnoteCounter++;
                            key = $"fn-{footnoteCounter}";
                        }
                        builder.PushFootnoteDefinition(text, key, null);
                    }
                }
            }
            else if (ev.Kind == EvKind.End)
            {
                string tag = ev.Name;
                if (tag == "body") { if (isNotesBody) isNotesBody = false; else inBody = false; }
                else if (tag == "section" && inBody) sectionDepth = Math.Max(sectionDepth - 1, 0);
            }
        }
        budget.Cells.Report(builder.Warnings, "fictionbook");
        return builder.Build();
    }

    // ── entity resolution / whitespace ─────────────────────────────────────

    private static string? ResolveEntity(string name) => name switch
    {
        "amp" => "&", "lt" => "<", "gt" => ">", "quot" => "\"", "apos" => "'", "nbsp" => "\u00A0", _ => null,
    };

    private static string ResolveGeneralRef(string name)
    {
        var e = ResolveEntity(name);
        if (e is not null) return e;
        if (name.StartsWith('#'))
        {
            string num = name.Substring(1);
            int? code = num.StartsWith('x') || num.StartsWith('X')
                ? (int.TryParse(num.Substring(1), System.Globalization.NumberStyles.HexNumber, null, out var h) ? h : null)
                : (int.TryParse(num, out var d) ? d : null);
            if (code is int c && c >= 0 && c <= 0x10FFFF && !(c >= 0xD800 && c <= 0xDFFF))
                return char.ConvertFromUtf32(c);
        }
        return "";
    }

    /// <summary>Single spaces between words and none around them; text that already is that way is kept.</summary>
    private static string NormalizeWhitespace(string s)
    {
        bool space = true, normal = true;
        foreach (char c in s)
        {
            bool isSpace = c is ' ' or '\t' or '\n' or '\r' or '\f';
            if (isSpace && (space || c != ' ')) normal = false;
            space = isSpace;
        }
        if (s.Length == 0 || normal && !space) return s;
        return string.Join(" ", s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    // ── minimal quick_xml-style pull reader ─────────────────────────────────

    private enum EvKind { Start, End, Empty, Text, CData, GeneralRef, Eof }

    private readonly record struct Ev(EvKind Kind, string Name, string Text, List<(string, string)> Attributes);

    private sealed class Reader
    {
        private readonly string _s;
        private int _i;
        private readonly Queue<Ev> _pending = new();
        private static readonly List<(string, string)> Empty = new();

        private bool _inBinary;
        internal SecurityBudget Budget { get; }

        public Reader(string s, SecurityBudget budget) => (_s, Budget) = (s, budget);

        /// <summary>The next event, charged against the document's limits.</summary>
        public Ev Read()
        {
            // Past a limit the document ends here, as if the file stopped at this point.
            if (!Budget.Continue()) return new Ev(EvKind.Eof, "", "", Empty);
            var ev = Next();
            switch (ev.Kind)
            {
                case EvKind.Start:
                    Budget.Enter();
                    _inBinary = ev.Name == "binary";
                    break;
                case EvKind.End:
                    Budget.Leave();
                    _inBinary = false;
                    break;
                // The Base64 of an embedded picture is one long run that is not read.
                case EvKind.Text or EvKind.CData when !_inBinary:
                    Budget.CheckEntity(ev.Text);
                    ev = ev with { Text = Budget.Fit(ev.Text) };
                    break;
            }
            foreach (var (name, value) in ev.Attributes) Budget.CheckAttr(name, value);
            return ev;
        }

        private Ev Next()
        {
            if (_pending.Count > 0) return _pending.Dequeue();
            while (true)
            {
                if (_i >= _s.Length) return new Ev(EvKind.Eof, "", "", Empty);
                if (_s[_i] == '<')
                {
                    if (Match("<!--")) { int e = _s.IndexOf("-->", _i + 4, StringComparison.Ordinal); _i = e < 0 ? _s.Length : e + 3; continue; }
                    if (Match("<![CDATA["))
                    {
                        int e = _s.IndexOf("]]>", _i + 9, StringComparison.Ordinal);
                        string body = e < 0 ? _s.Substring(_i + 9) : _s.Substring(_i + 9, e - (_i + 9));
                        _i = e < 0 ? _s.Length : e + 3;
                        return new Ev(EvKind.CData, "", body, Empty);
                    }
                    if (_i + 1 < _s.Length && _s[_i + 1] == '!') { _i = SkipDeclaration(); continue; }
                    if (_i + 1 < _s.Length && _s[_i + 1] == '?') { int e = _s.IndexOf("?>", _i + 2, StringComparison.Ordinal); _i = e < 0 ? _s.Length : e + 2; continue; }
                    if (_i + 1 < _s.Length && _s[_i + 1] == '/')
                    {
                        int gt = _s.IndexOf('>', _i + 2);
                        if (gt < 0) { _i = _s.Length; return new Ev(EvKind.Eof, "", "", Empty); }
                        string name = ParseName(_s.Substring(_i + 2, gt - (_i + 2)).Trim());
                        _i = gt + 1;
                        return new Ev(EvKind.End, name, "", Empty);
                    }
                    int tagEnd = FindTagEnd(_i);
                    if (tagEnd < 0) { _i = _s.Length; return new Ev(EvKind.Eof, "", "", Empty); }
                    string inner = _s.Substring(_i + 1, tagEnd - (_i + 1));
                    bool empty = inner.EndsWith("/", StringComparison.Ordinal);
                    if (empty) inner = inner.Substring(0, inner.Length - 1);
                    var (tname, attrs) = ParseTag(inner);
                    _i = tagEnd + 1;
                    return new Ev(empty ? EvKind.Empty : EvKind.Start, tname, "", attrs);
                }
                else
                {
                    int lt = _s.IndexOf('<', _i);
                    if (lt < 0) lt = _s.Length;
                    TokenizeText(_i, lt);
                    _i = lt;
                    if (_pending.Count > 0) return _pending.Dequeue();
                    // no events produced (empty run) — loop
                }
            }
        }

        /// <summary>
        /// Emit one text run for a stretch of character data, resolving entity references into
        /// it.
        /// </summary>
        /// <remarks>
        /// A reference is a spelling of a character, not a boundary in the text: splitting at
        /// one turns "2 &amp;gt; 1" into three runs, and the whitespace rules that join runs then
        /// see edges that were never there.
        /// </remarks>
        private void TokenizeText(int from, int to)
        {
            var run = new StringBuilder(to - from);
            int j = from;
            while (j < to)
            {
                if (_s[j] == '&')
                {
                    int semi = FindEntityEnd(j, to);
                    if (semi > 0)
                    {
                        run.Append(ResolveGeneralRef(_s.Substring(j + 1, semi - (j + 1))));
                        j = semi + 1;
                        continue;
                    }
                }
                run.Append(_s[j]);
                j++;
            }
            if (run.Length > 0) _pending.Enqueue(new Ev(EvKind.Text, "", run.ToString(), Empty));
        }

        private int FindEntityEnd(int a, int limit)
        {
            int j = a + 1;
            if (j < limit && _s[j] == '#') j++;
            int nameStart = j;
            while (j < limit && _s[j] != ';' && j - a <= 32)
            {
                char c = _s[j];
                if (!char.IsLetterOrDigit(c)) return -1;
                j++;
            }
            if (j < limit && _s[j] == ';' && j > nameStart) return j;
            return -1;
        }

        private int SkipDeclaration()
        {
            int i = _i + 2;
            int bracket = 0;
            while (i < _s.Length)
            {
                char c = _s[i];
                if (c == '[') bracket++;
                else if (c == ']') bracket--;
                else if (c == '>' && bracket <= 0) return i + 1;
                i++;
            }
            return _s.Length;
        }

        private int FindTagEnd(int i)
        {
            bool inS = false, inD = false;
            for (int j = i + 1; j < _s.Length; j++)
            {
                char c = _s[j];
                if (c == '\'' && !inD) inS = !inS;
                else if (c == '"' && !inS) inD = !inD;
                else if (c == '>' && !inS && !inD) return j;
            }
            return -1;
        }

        private static (string, List<(string, string)>) ParseTag(string inner)
        {
            int i = 0, n = inner.Length;
            while (i < n && !char.IsWhiteSpace(inner[i])) i++;
            string name = inner.Substring(0, i);
            List<(string, string)>? attrs = null;
            while (i < n)
            {
                while (i < n && char.IsWhiteSpace(inner[i])) i++;
                if (i >= n) break;
                int keyStart = i;
                while (i < n && inner[i] != '=' && !char.IsWhiteSpace(inner[i])) i++;
                string key = inner.Substring(keyStart, i - keyStart);
                if (key.Length == 0) { i++; continue; }
                while (i < n && char.IsWhiteSpace(inner[i])) i++;
                string value = "";
                if (i < n && inner[i] == '=')
                {
                    i++;
                    while (i < n && char.IsWhiteSpace(inner[i])) i++;
                    if (i < n && (inner[i] == '"' || inner[i] == '\''))
                    {
                        char q = inner[i++];
                        int vs = i;
                        while (i < n && inner[i] != q) i++;
                        value = inner.Substring(vs, i - vs);
                        if (i < n) i++;
                    }
                    else { int vs = i; while (i < n && !char.IsWhiteSpace(inner[i])) i++; value = inner.Substring(vs, i - vs); }
                }
                attrs ??= new List<(string, string)>();
                attrs.Add((key, value));
            }
            return (name, attrs ?? Empty);
        }

        private static string ParseName(string s)
        {
            int i = 0;
            while (i < s.Length && !char.IsWhiteSpace(s[i])) i++;
            return s.Substring(0, i);
        }

        private bool Match(string token) => _i + token.Length <= _s.Length && string.CompareOrdinal(_s, _i, token, 0, token.Length) == 0;
    }
}
