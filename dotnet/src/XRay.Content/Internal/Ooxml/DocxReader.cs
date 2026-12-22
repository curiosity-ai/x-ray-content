using System.Text;
using System.Xml.Linq;

namespace XRay.Content.Internal.Ooxml;

// ── DOCX model ───────────────────────────────────────────────────────────────

public sealed class DocxRun
{
    public string Text = "";
    public bool Bold, Italic, Underline, Strike, Subscript, Superscript;
    public uint? FontSize;
    public string? FontColor;
    public bool Highlight;
    public string? HyperlinkUrl;
    public string? MathLatex;
    public bool MathDisplay;

    /// <summary>Where <see cref="Text"/> holds a <c>[^n]</c> note literal.</summary>
    internal List<(int Start, int End)>? NoteMarkers;
}

public sealed class DocxParagraph
{
    public List<DocxRun> Runs = new();
    public string? StyleId;
    public long? NumId;
    public long? NumLevel;

    /// <summary>The label Word paints before a numbered paragraph (<c>3.1</c>, <c>(b)</c>).</summary>
    internal string? ListLabel;

    /// <summary>Names of the bookmarks that start in this paragraph.</summary>
    internal List<string>? Bookmarks;

    /// <summary>Whether the paragraph belongs to a table of contents.</summary>
    internal bool InTableOfContents;

    /// <summary>Run ranges covered by one <c>w:hyperlink</c> of several runs.</summary>
    internal List<(int Start, int End)>? LinkRanges;

    internal List<DocxNoteRef>? NoteRefs;
}

/// <summary>A note reference in the body, by the id of the note it names.</summary>
internal readonly record struct DocxNoteRef(string Id, bool IsEndnote)
{
    /// <summary>Word numbers footnotes and endnotes independently, so the key carries the kind.</summary>
    public string Key => (IsEndnote ? "en" : "fn") + Id;
}

public sealed class DocxCell
{
    public List<DocxParagraph> Paragraphs = new();
    public uint GridSpan = 1;
    public bool VMergeContinue;
    internal bool VMergeRestart;

    /// <summary>Stands for grid columns the row skips; holds nothing and is never part of a span.</summary>
    internal bool IsGridPadding;
}

public sealed class DocxRow
{
    public List<DocxCell> Cells = new();
    public bool IsHeader;
}

public sealed class DocxTable
{
    public List<DocxRow> Rows = new();
    public string? Caption;
    internal List<DocxNoteRef>? NoteRefs;
}

public sealed class DocxDrawing
{
    public string? ImageRid;
    public string? Description;

    /// <summary>
    /// Visible text of a <c>w:txbxContent</c> subtree reached through this drawing — the
    /// DrawingML <c>wps:txbx</c> path or the VML <c>v:textbox</c> path. Paragraphs are joined
    /// with newlines and surfaced as a single paragraph, so a text box never contributes
    /// headings or list structure of its own.
    /// </summary>
    public string? TextBoxContent => TextBoxes.Count == 0 ? null : string.Join("\n", TextBoxes);

    /// <summary>The same, box by box: a group holds many, and each is a text of its own. The text of a chart
    /// or a SmartArt diagram is one too.</summary>
    internal List<string> TextBoxes = new();

    /// <summary>Whether <see cref="Description"/> is the author's text rather than the shape's name.</summary>
    internal bool HasDescription;

    internal bool IsInline;

    /// <summary>Drawn size in EMU, when the drawing states one.</summary>
    internal (long Cx, long Cy)? Extent;

    /// <summary>Offset of an anchored drawing in EMU.</summary>
    internal (long X, long Y)? Offset;
}

public enum DocElementKind { Paragraph, Table, Drawing, PageBreak }

public sealed class DocElement
{
    public DocElementKind Kind;
    public DocxParagraph? Paragraph;
    public DocxTable? Table;
    public DocxDrawing? Drawing;
}

public sealed class DocxNote
{
    public string Id = "";
    public List<DocxParagraph> Paragraphs = new();
}

/// <summary>One header or footer part a section uses.</summary>
internal sealed class DocxHeaderFooter
{
    public string RelationshipId = "";
    public List<DocxParagraph> Paragraphs = new();
    public List<DocxTable> Tables = new();
}

public sealed class DocxDocument
{
    public List<DocElement> Elements = new();
    public List<DocxDrawing> Drawings = new(); // all drawings in document order (index = image_index)
    public List<List<DocxParagraph>> Headers = new();
    public List<List<DocxParagraph>> Footers = new();
    public List<DocxNote> Footnotes = new();
    public List<DocxNote> Endnotes = new();
    /// <summary>Reviewer comments from <c>word/comments.xml</c>, keyed by their own id.</summary>
    public List<DocxNote> Comments = new();
    public Dictionary<(long NumId, long Level), bool> NumberingOrdered = new(); // true = numbered
    public Dictionary<string, string> ImageRelationships = new(); // rId -> target (word/-relative)

    /// <summary>The header parts that show, first / default / even per section, each once.</summary>
    internal List<DocxHeaderFooter> ActiveHeaders = new();
    internal List<DocxHeaderFooter> ActiveFooters = new();

    /// <summary>Note numbers by key, one sequence over footnotes and endnotes in reading order.</summary>
    internal Dictionary<string, int> NoteNumbers = new(StringComparer.Ordinal);

    internal List<Types.ProcessingWarning> Warnings = new();
}

/// <summary>What the body refers to in other parts: charts and SmartArt, and which note entries are no notes.</summary>
internal sealed class DocxParts
{
    private readonly OoxmlPackage _pkg;
    private Dictionary<string, OoxmlRelationship>? _targets;

    public readonly HashSet<string> Separators = new(StringComparer.Ordinal);

    public DocxParts(OoxmlPackage pkg, XElement? footnotes, XElement? endnotes)
    {
        _pkg = pkg;
        foreach (var root in new[] { footnotes, endnotes })
            foreach (var note in root?.Elements().Where(DocxReader.IsSeparator) ?? [])
                Separators.Add(new DocxNoteRef(DocxReader.Attr(note, "id") ?? "", root == endnotes).Key);
    }

    /// <summary>The text of the chart or SmartArt diagram a drawing shows, which is a part of its own.</summary>
    public string? DrawnText(XElement drawing)
    {
        if (OoxmlParts.DrawnPart(drawing) is not { } drawn) return null;
        _targets ??= _pkg.Relationships("word/document.xml");
        if (!_targets.TryGetValue(drawn.RelId, out var target) || target.External) return null;
        if (_pkg.ReadXml(target.Target) is not { } xml) return null;
        return drawn.IsChart ? OoxmlParts.ChartText(xml) : OoxmlParts.DiagramText(xml);
    }
}

/// <summary>
/// Pure-managed DOCX (WordprocessingML) parser. Ports <c>extraction/docx/parser.rs</c>,
/// <c>styles/mod.rs</c>, <c>section.rs</c> and <c>table/mod.rs</c> for the pieces that drive content,
/// table and heading output. The body walk itself is <see cref="DocxBodyWalker"/>, list numbering
/// <see cref="DocxNumbering"/>.
/// </summary>
public static class DocxReader
{
    public static DocxDocument Parse(OoxmlPackage pkg) => Parse(pkg, Core.SecurityBudget.Default());

    internal static DocxDocument Parse(OoxmlPackage pkg, Core.SecurityBudget budget)
    {
        var doc = new DocxDocument();
        var relsXml = pkg.ReadXml("word/_rels/document.xml.rels");
        var rels = ReadRelationships(relsXml);
        _styles = ReadStyles(pkg); // used by ResolveHeadingLevel
        doc.ImageRelationships = rels;

        var footnotes = pkg.ReadXml("word/footnotes.xml")?.Root;
        var endnotes = pkg.ReadXml("word/endnotes.xml")?.Root;
        var parts = new DocxParts(pkg, footnotes, endnotes);
        var body = new DocxBodyWalker(rels, budget, doc.Warnings, trackLinks: true, parts);
        if (pkg.ReadMainXml("word/document.xml")?.Root is { } root) body.Walk(root);
        body.InsertInlineDrawingPageBreaks();
        doc.Elements = body.Elements;
        doc.Drawings = body.Drawings;
        doc.NoteNumbers = body.NoteNumbers;

        ReadHeadersAndFooters(pkg, relsXml, rels, body.Sections, doc, budget);

        // A note or comment referenced only from a deleted table row or cell went with it.
        doc.Footnotes = ReadNotes(footnotes, "footnote", rels, doc.Warnings, budget);
        doc.Footnotes.RemoveAll(note => body.IsDeletedNote(new DocxNoteRef(note.Id, false)));
        doc.Endnotes = ReadNotes(endnotes, "endnote", rels, doc.Warnings, budget);
        doc.Endnotes.RemoveAll(note => body.IsDeletedNote(new DocxNoteRef(note.Id, true)));
        // A comment has the same shape as a note (an id and a body) but lives in its own part and is
        // somebody's remark about the document rather than part of it.
        doc.Comments = ReadNotes(pkg.ReadXml("word/comments.xml")?.Root, "comment", rels, doc.Warnings, budget);
        doc.Comments.RemoveAll(comment => body.IsDeletedComment(comment.Id));
        foreach (var id in body.CommentRefs.Except(doc.Comments.Select(comment => comment.Id)))
            Warn(doc.Warnings, $"Comment reference id {id} has no matching entry in comments.xml; the comment text was dropped");

        ApplyStyleNumbering(AllParagraphs(doc));
        // The labels are of what was kept, also when a limit ended the reading.
        if (budget.Stopped) budget = new Core.SecurityBudget(budget.Limits);
        var numbering = DocxNumbering.Read(pkg.ReadXml("word/numbering.xml")?.Root, budget);
        doc.NumberingOrdered = numbering.OrderedLevels();
        numbering.AssignLabels(doc, budget);
        return doc;
    }

    internal static void Warn(List<Types.ProcessingWarning> warnings, string message) =>
        warnings.Add(new Types.ProcessingWarning { Source = "docx", Message = message });

    [ThreadStatic] private static Dictionary<string, StyleDef>? _styles;

    private static IEnumerable<DocxParagraph> AllParagraphs(DocxDocument doc)
    {
        static IEnumerable<DocxParagraph> InTable(DocxTable table) =>
            table.Rows.SelectMany(row => row.Cells).SelectMany(cell => cell.Paragraphs);

        foreach (var element in doc.Elements)
        {
            if (element.Paragraph is { } paragraph) yield return paragraph;
            if (element.Table is { } table)
                foreach (var p in InTable(table)) yield return p;
        }
        foreach (var part in doc.ActiveHeaders.Concat(doc.ActiveFooters))
            foreach (var p in part.Paragraphs.Concat(part.Tables.SelectMany(InTable))) yield return p;
        foreach (var note in doc.Footnotes.Concat(doc.Endnotes).Concat(doc.Comments))
            foreach (var p in note.Paragraphs) yield return p;
    }

    // ── headers / footers / notes ──────────────────────────────────────────────
    /// <summary>
    /// Read the header and footer parts the sections use, in the order their relationships are
    /// declared, and list the ones that show (<c>parse_headers_footers</c>,
    /// <c>active_reference_ids</c>): a first-page part needs <c>w:titlePg</c>, an even-page part
    /// <c>w:evenAndOddHeaders</c>, and a section without a reference of its own inherits the previous
    /// section's.
    /// </summary>
    private static void ReadHeadersAndFooters(
        OoxmlPackage pkg, XDocument? relsXml, Dictionary<string, string> rels,
        List<DocxSection> sections, DocxDocument doc, Core.SecurityBudget budget)
    {
        var relationships = relsXml?.Root?.Elements().Where(e => e.Name.LocalName == "Relationship").ToList() ?? new();
        static bool HasType(XElement rel, string suffix) =>
            rel.Attribute("Type")?.Value.EndsWith(suffix, StringComparison.Ordinal) == true;

        string settingsPart = relationships.Where(rel => HasType(rel, "/settings"))
            .Select(rel => Core.PathSafety.ResolveContainerEntry("word", rel.Attribute("Target")?.Value ?? ""))
            .FirstOrDefault(part => part is not null) ?? "word/settings.xml";
        bool evenAndOdd = ToggleOn(pkg.ReadXml(settingsPart)?.Root?.Elements()
            .FirstOrDefault(e => e.Name.LocalName == "evenAndOddHeaders"));

        foreach (bool isHeader in new[] { true, false })
        {
            var active = ActiveReferences(sections, isHeader, evenAndOdd);
            var parts = new Dictionary<string, DocxHeaderFooter>(StringComparer.Ordinal);
            var byContent = new Dictionary<string, DocxHeaderFooter>(StringComparer.Ordinal);
            foreach (var rel in relationships.Where(rel => HasType(rel, isHeader ? "/header" : "/footer")))
            {
                if (rel.Attribute("Id")?.Value is not { } id || rel.Attribute("Target")?.Value is not { } target) continue;
                if (!active.Contains(id) || parts.ContainsKey(id)) continue;
                if (Core.PathSafety.ResolveContainerEntry("word", target) is not { } partName) continue;

                if (pkg.ReadString(partName) is not { } text)
                {
                    string kind = isHeader ? "header" : "footer";
                    Warn(doc.Warnings, $"{(isHeader ? "Header" : "Footer")} relationship target '{partName}' "
                                       + $"could not be read; that {kind} was dropped");
                    continue;
                }

                if (!byContent.TryGetValue(text, out var part))
                {
                    part = new DocxHeaderFooter { RelationshipId = id };
                    if (pkg.ReadXml(partName)?.Root is { } root)
                    {
                        var walker = new DocxBodyWalker(rels, budget, doc.Warnings, trackLinks: false);
                        walker.Walk(root);
                        part.Paragraphs = walker.Paragraphs;
                        part.Tables = walker.Tables;
                    }
                    byContent[text] = part;
                }
                parts[id] = part;
                (isHeader ? doc.Headers : doc.Footers).Add(part.Paragraphs);
            }
            (isHeader ? doc.ActiveHeaders : doc.ActiveFooters)
                .AddRange(active.Where(parts.ContainsKey).Select(id => parts[id]).Distinct());
        }
    }

    private static List<string> ActiveReferences(List<DocxSection> sections, bool headers, bool evenAndOdd)
    {
        var active = new List<string>();
        var inherited = new string?[3];
        foreach (var section in sections)
        {
            foreach (var (slot, id) in headers ? section.HeaderRefs : section.FooterRefs) inherited[slot] = id;
            var wanted = new[] { section.TitlePage, true, evenAndOdd };
            for (int slot = 0; slot < 3; slot++)
                if (wanted[slot] && inherited[slot] is { } id && !active.Contains(id)) active.Add(id);
        }
        return active;
    }

    private static List<DocxNote> ReadNotes(
        XElement? root, string kind, Dictionary<string, string> rels,
        List<Types.ProcessingWarning> warnings, Core.SecurityBudget budget)
    {
        var notes = new List<DocxNote>();
        if (root is null) return notes;
        foreach (var n in root.Elements().Where(e => e.Name.LocalName == kind))
        {
            Cancel.ThrowIfRequested();
            string id = Attr(n, "id") ?? "";
            if (kind != "comment" && IsSeparator(n)) continue;

            var walker = new DocxBodyWalker(rels, budget, warnings, trackLinks: false);
            walker.Walk(n);
            var note = new DocxNote { Id = id, Paragraphs = walker.Paragraphs };
            note.Paragraphs.AddRange(walker.Tables.SelectMany(t => t.Rows).SelectMany(r => r.Cells).SelectMany(c => c.Paragraphs));
            notes.Add(note);
        }
        return notes;
    }

    /// <summary>
    /// Whether an entry of a notes part is one of the rules Word draws above notes. They name themselves by
    /// <c>w:type</c>, or hold the rule itself in a file that omits it. The id says nothing: Word gives them -1
    /// and 0, other programs give 0 and 1 to notes.
    /// </summary>
    internal static bool IsSeparator(XElement note) =>
        Attr(note, "type") is not (null or "normal")
        || note.Descendants().Any(e => e.Name.LocalName is "separator" or "continuationSeparator");

    internal static string? Attr(XElement el, string localName) =>
        el.Attributes().FirstOrDefault(a => a.Name.LocalName == localName)?.Value;

    // ── relationships / styles / numbering ─────────────────────────────────────
    private static Dictionary<string, string> ReadRelationships(XDocument? xml)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (xml?.Root is null) return map;
        foreach (var r in xml.Root.Elements().Where(e => e.Name.LocalName == "Relationship"))
        {
            var type = r.Attribute("Type")?.Value ?? "";
            var id = r.Attribute("Id")?.Value;
            var target = r.Attribute("Target")?.Value;
            if (id is null || target is null) continue;
            if (type.Contains("hyperlink") || type.Contains("image")) map[id] = target;
        }
        return map;
    }

    internal sealed class StyleDef
    {
        public string? Name, BasedOn;
        public int? OutlineLvl;
        public long? NumId, NumLevel;
    }

    private static Dictionary<string, StyleDef> ReadStyles(OoxmlPackage pkg)
    {
        var map = new Dictionary<string, StyleDef>(StringComparer.Ordinal);
        var xml = pkg.ReadXml("word/styles.xml");
        if (xml?.Root is null) return map;
        foreach (var s in xml.Root.Elements().Where(e => e.Name.LocalName == "style"))
        {
            var id = s.Attributes().FirstOrDefault(a => a.Name.LocalName == "styleId")?.Value;
            if (id is null) continue;
            var def = new StyleDef
            {
                Name = Val(s.Elements().FirstOrDefault(e => e.Name.LocalName == "name")),
                BasedOn = Val(s.Elements().FirstOrDefault(e => e.Name.LocalName == "basedOn")),
            };
            var pPr = s.Elements().FirstOrDefault(e => e.Name.LocalName == "pPr");
            var ol = Val(pPr?.Elements().FirstOrDefault(e => e.Name.LocalName == "outlineLvl"));
            if (ol is not null && int.TryParse(ol, out var olv)) def.OutlineLvl = olv;
            var numPr = pPr?.Elements().FirstOrDefault(e => e.Name.LocalName == "numPr");
            def.NumId = ParseLong(Val(numPr?.Elements().FirstOrDefault(e => e.Name.LocalName == "numId")));
            def.NumLevel = ParseLong(Val(numPr?.Elements().FirstOrDefault(e => e.Name.LocalName == "ilvl")));
            map[id] = def;
        }
        return map;
    }

    public static byte? ResolveHeadingLevel(string? styleId)
    {
        if (styleId is null) return null;
        foreach (var style in StyleChain(styleId))
        {
            // Level 9 is the body-text level (ISO 29500 17.3.1.20), and it ends the search.
            if (style.OutlineLvl is { } outline) return outline is >= 0 and < 9 ? (byte)Math.Min(outline + 1, 6) : null;
            if (style.Name is "Title" or "title") return 1;
        }
        return HeadingLevelFromStyleName(styleId);
    }

    /// <summary>The outline level a style states or inherits, zero-based.</summary>
    internal static int? ResolveOutlineLevel(string? styleId) =>
        styleId is null ? null : StyleChain(styleId).Select(style => style.OutlineLvl).FirstOrDefault(level => level is not null);

    /// <summary>The readable name of a style, or of the nearest style it is based on that has one.</summary>
    internal static string? ResolveStyleName(string? styleId) =>
        styleId is null ? null : StyleChain(styleId).Select(style => style.Name).FirstOrDefault(name => name is not null);

    /// <summary>A style and the styles it is based on, at most 21 of them.</summary>
    private static IEnumerable<StyleDef> StyleChain(string styleId)
    {
        string? id = styleId;
        for (int visited = 0; visited <= 20 && id is not null && _styles is { } styles; visited++)
        {
            if (!styles.TryGetValue(id, out var style)) yield break;
            yield return style;
            id = style.BasedOn;
        }
    }

    /// <summary>
    /// Put paragraphs whose style names a list into that list (<c>apply_style_numbering</c>). A
    /// paragraph's own <c>w:numId</c>, 0 included, wins over its style's.
    /// </summary>
    private static void ApplyStyleNumbering(IEnumerable<DocxParagraph> paragraphs)
    {
        foreach (var para in paragraphs)
        {
            if (para.NumId is not null || para.StyleId is null) continue;
            var style = StyleChain(para.StyleId).FirstOrDefault(s => s.NumId is not null);
            if (style is null) continue;
            para.NumId = style.NumId;
            para.NumLevel ??= Math.Clamp(style.NumLevel ?? 0, 0, 8);
        }
    }

    /// <summary>
    /// Heading level from a style id, for a document that ships no <c>styles.xml</c> or whose style
    /// omits <c>w:outlineLvl</c>.
    /// </summary>
    /// <remarks>
    /// The trailing digit of a style id like <c>Heading1</c> is already the level the author meant,
    /// so it is returned as-is. The style-catalog path reads <c>w:outlineLvl</c>, which ISO 29500
    /// defines as zero-based, so the <c>+ 1</c> there is correct and stays — this fallback used to
    /// add one as well, making every heading in such a document a level too deep. There is no
    /// reserved level for the title: ODT reads <c>text:outline-level</c> straight through with no
    /// offset, so the extractors do not share one.
    /// </remarks>
    private static byte? HeadingLevelFromStyleName(string id)
    {
        if (id == "Title") return 1;
        if (id.StartsWith("Heading", StringComparison.Ordinal) || id.StartsWith("heading", StringComparison.Ordinal))
        {
            var suffix = id["Heading".Length..];
            if (int.TryParse(suffix, out var n) && n >= 1 && n <= 6) return (byte)n;
            return null;
        }
        return null;
    }

    // ── helpers ──────────────────────────────────────────────────────────────
    internal static string? Val(XElement? el) =>
        el?.Attributes().FirstOrDefault(a => a.Name.LocalName == "val")?.Value;

    internal static bool FormatEnabled(XElement el)
    {
        var v = Val(el);
        if (v is null) return true;
        return v is not ("false" or "0" or "off" or "none");
    }

    internal static bool ToggleOn(XElement? el)
    {
        if (el is null) return false;
        var v = Val(el);
        if (v is null) return true;
        return v is not ("0" or "false" or "off");
    }

    internal static long? ParseLong(string? s) => long.TryParse(s, out var v) ? v : null;

}
