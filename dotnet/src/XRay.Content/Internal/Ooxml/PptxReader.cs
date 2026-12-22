using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

using XRay.Content.Core;
using XRay.Content.Types;

namespace XRay.Content.Internal.Ooxml;

/// <summary>Result of reading a PPTX: the assembled markdown/plain content plus metadata.</summary>
public sealed class PptxResult
{
    public string Content = "";
    public int SlideCount;   // actual number of slide parts
    public int ImageCount;   // Σ Image elements
    public int TableCount;   // Σ Table elements
    public uint AppSlideCount;             // docProps/app.xml <Slides>
    public List<string> SlideNames = new(); // app.xml TitlesOfParts
    public Dictionary<string, string> OfficeMetadata = new();

    /// <summary>Each slide's content as parts, so the document is not rebuilt from <see cref="Content"/>.</summary>
    internal List<PptxSlide> Slides = new();
    internal List<ProcessingWarning> Warnings = new();
    internal List<ExtractedUri> Hyperlinks = new();

    /// <summary>The equations of text and list shapes, as LaTeX and whether they are displayed.</summary>
    internal List<(string Latex, bool Display)> Formulas = new();
}

/// <summary>One slide as the document builder reads it. Rust: <c>PptxInternalSlide</c>.</summary>
internal sealed record PptxSlide(uint Number, List<PptxSlidePart> Parts, string Content, string? Notes, string? Section);

/// <summary>
/// A piece of a slide: a table, a picture (<paramref name="ImageTarget"/> set, its description in
/// <paramref name="Text"/>), or text in Markdown shape. Rust: <c>PptxInternalSlideElement</c>.
/// </summary>
internal sealed record PptxSlidePart(string Text, List<List<string>>? Table = null, bool FirstRowIsHeader = false, string? ImageTarget = null);

/// <summary>
/// Pure-managed PPTX reader — ports <c>extraction/pptx</c>. Builds the same markdown-ish
/// (or plain) <c>content</c> string the Rust pipeline feeds into the InternalDocument block
/// parser, plus office metadata.
/// </summary>
public static class PptxReader
{
    public static PptxResult Extract(ReadOnlySpan<byte> content, bool plain, bool injectPlaceholders,
        SecurityLimits? limits = null)
    {
        using var pkg = new OoxmlPackage(content, limits);
        var result = new PptxResult();

        var slidePaths = FindSlidePaths(pkg);
        // Reject a presentation whose slide count exceeds the configured ceiling before any
        // per-slide work (text rendering, chart resolution, image lookup) begins. Unlike PDF, the
        // count needs no fallback parser: the slide paths are already resolved here, so it is exact.
        DocumentLimits.EnforcePageCount(slidePaths.Count, limits);
        result.SlideCount = slidePaths.Count;
        var sections = SectionNames(pkg);

        var main = new ContentBuilder(plain);
        for (int i = 0; i < slidePaths.Count; i++)
        {
            Cancel.ThrowIfRequested();
            uint number = (uint)(i + 1);
            var rels = SlideRelationships.Read(pkg, slidePaths[i]);
            string? notes = ReadNotes(pkg, rels);

            string slideContent = "";
            var parts = new List<PptxSlidePart>();
            if (pkg.ReadXml(slidePaths[i]) is { } xml && ParseSlide(xml) is { } elements)
            {
                ResolveParts(pkg, rels, elements, result.Warnings);
                result.ImageCount += elements.Count(e => e.Kind == SlideKind.Image);
                result.TableCount += elements.Count(e => e.Kind == SlideKind.Table);
                CollectRuns(elements, rels, result);

                var order = ReadingOrder(elements);
                int? title = FindTitle(elements, order);
                slideContent = SlideToMarkdown(elements, order, title, plain, injectPlaceholders);
                parts = SlideParts(elements, order, title, plain, injectPlaceholders);
            }
            else
            {
                result.Warnings.Add(new ProcessingWarning
                {
                    Source = "pptx",
                    Message = $"Could not read slide {number} ('{slidePaths[i]}'); slide content was not extracted",
                });
            }

            main.AddText(slideContent);
            if (notes is not null) main.AddNotes(notes);
            result.Slides.Add(new PptxSlide(number, parts, slideContent, notes, sections.GetValueOrDefault(number)));
        }
        result.Content = main.Build();

        // Metadata
        var core = OfficeMetadata.ExtractCore(pkg);
        var app = OfficeMetadata.ExtractApp(pkg);
        BuildOfficeMetadata(result, core, app, pkg);
        return result;
    }

    // ── slide discovery + ordering ─────────────────────────────────────────────
    private static List<string> FindSlidePaths(OoxmlPackage pkg)
    {
        var paths = new List<string>();
        var rels = pkg.ReadXml("ppt/_rels/presentation.xml.rels");
        if (rels?.Root is not null)
        {
            foreach (var r in rels.Root.Elements().Where(e => e.Name.LocalName == "Relationship"))
            {
                var type = r.Attribute("Type")?.Value ?? "";
                if (!type.Contains("slide") || type.Contains("slideMaster")) continue;
                var target = r.Attribute("Target")?.Value;
                if (target is null) continue;
                if (target.StartsWith('/')) target = target[1..];
                if (!target.StartsWith("ppt/", StringComparison.Ordinal)) target = "ppt/" + target;
                paths.Add(target);
            }
        }
        if (paths.Count == 0)
        {
            foreach (var name in pkg.PartNames)
                if (name.StartsWith("ppt/slides/slide", StringComparison.Ordinal) && name.EndsWith(".xml", StringComparison.Ordinal))
                    paths.Add(name);
        }
        paths.Sort((a, b) => SlideNum(a).CompareTo(SlideNum(b)));
        return paths;
    }

    private static uint SlideNum(string path)
    {
        var file = path.Contains('/') ? path[(path.LastIndexOf('/') + 1)..] : path;
        if (!file.StartsWith("slide", StringComparison.Ordinal)) return uint.MaxValue;
        var mid = file["slide".Length..];
        if (mid.EndsWith(".xml", StringComparison.Ordinal)) mid = mid[..^4];
        return uint.TryParse(mid, out var n) ? n : uint.MaxValue;
    }

    // ── slide parsing ──────────────────────────────────────────────────────────
    /// <summary>The slide's shapes, or <c>null</c> when the part has no shape tree.</summary>
    private static List<SlideElement>? ParseSlide(XDocument doc)
    {
        var cSld = doc.Root?.Descendants().FirstOrDefault(e => e.Name.LocalName == "cSld");
        var spTree = cSld?.Elements().FirstOrDefault(e => e.Name.LocalName == "spTree");
        if (spTree is null) return null;
        var elements = new List<SlideElement>();
        foreach (var child in spTree.Elements())
        {
            Cancel.ThrowIfRequested();
            ParseGroup(child, elements);
        }
        return elements;
    }

    private static void ParseGroup(XElement node, List<SlideElement> elements)
    {
        SlideElement? parsed = null;
        switch (node.Name.LocalName)
        {
            // Newer shapes come with a substitute for older readers: read one of the two.
            case "AlternateContent":
                int before = elements.Count;
                foreach (var c in node.Elements().FirstOrDefault(e => e.Name.LocalName == "Choice")?.Elements() ?? [])
                    ParseGroup(c, elements);
                if (elements.Count == before)
                    foreach (var c in node.Elements().FirstOrDefault(e => e.Name.LocalName == "Fallback")?.Elements() ?? [])
                        ParseGroup(c, elements);
                return;
            case "grpSp":
                foreach (var c in node.Elements()) ParseGroup(c, elements);
                return;
            case "sp" or "cxnSp": parsed = ParseSp(node); break;
            case "graphicFrame": parsed = ParseGraphicFrame(node); break;
            case "pic": parsed = ParsePic(node); break;
        }
        if (parsed is null) return;
        parsed.Pos = ExtractPosition(node);
        elements.Add(parsed);
    }

    private static bool IsTitlePlaceholder(XElement sp)
    {
        var nvSpPr = sp.Elements().FirstOrDefault(e => e.Name.LocalName.StartsWith("nv", StringComparison.Ordinal));
        var nvPr = nvSpPr?.Elements().FirstOrDefault(e => e.Name.LocalName == "nvPr");
        var ph = nvPr?.Elements().FirstOrDefault(e => e.Name.LocalName == "ph");
        var type = ph?.Attribute("type")?.Value;
        return type is "title" or "ctrTitle";
    }

    private static SlideElement? ParseSp(XElement sp)
    {
        var txBody = sp.Elements().FirstOrDefault(e => e.Name.LocalName == "txBody");
        if (txBody is null) return null;
        bool isTitle = IsTitlePlaceholder(sp);
        bool isList = !isTitle && txBody.Descendants().Any(n =>
            n.Name.LocalName == "pPr" &&
            (n.Attribute("lvl") is not null ||
             n.Elements().Any(c => c.Name.LocalName is "buAutoNum" or "buChar")));

        if (isList)
        {
            var el = new SlideElement { Kind = SlideKind.List };
            foreach (var p in txBody.Elements().Where(e => e.Name.LocalName == "p"))
            {
                var (level, ordered, hasBullet) = ParseListProperties(p);
                el.Items.Add(new ListItem { Level = level, IsOrdered = ordered, HasBullet = hasBullet, Runs = ParseParagraph(p, true) });
            }
            return el;
        }
        else
        {
            var el = new SlideElement { Kind = SlideKind.Text, IsTitle = isTitle };
            foreach (var p in txBody.Elements().Where(e => e.Name.LocalName == "p"))
                el.Runs.AddRange(ParseParagraph(p, true));
            return el;
        }
    }

    /// <summary>
    /// Maximum PowerPoint list nesting level (<c>&lt;a:pPr lvl="…"&gt;</c>) honoured for
    /// indentation.
    /// </summary>
    /// <remarks>
    /// PowerPoint's own list UI caps nesting at 9 levels (<c>lvl</c> 0-8), mirroring the
    /// <c>w:ilvl</c> ceiling DOCX enforces for the same reason. <c>lvl</c> is document-controlled
    /// text parsed with no upper bound: without this clamp a crafted <c>lvl="4294967294"</c> turns
    /// the per-level two-space indent loop into ~4.29 billion appends — several GB of string
    /// growth — instead of a bounded few.
    /// </remarks>
    private const uint MaxListNestingLevel = 8;

    private static (uint Level, bool Ordered, bool HasBullet) ParseListProperties(XElement p)
    {
        uint level = 1; bool ordered = false, hasBullet = false;
        var pPr = p.Elements().FirstOrDefault(e => e.Name.LocalName == "pPr");
        if (pPr is not null)
        {
            var lvl = pPr.Attribute("lvl")?.Value;
            if (lvl is not null) level = Math.Min(uint.TryParse(lvl, out var v) ? v : 0, MaxListNestingLevel) + 1;
            ordered = pPr.Elements().Any(e => e.Name.LocalName == "buAutoNum");
            bool buNone = pPr.Elements().Any(e => e.Name.LocalName == "buNone");
            hasBullet = !buNone && (ordered
                || pPr.Elements().Any(e => e.Name.LocalName == "buChar")
                || pPr.Attribute("lvl") is not null);
        }
        return (level, ordered, hasBullet);
    }

    private const string TableNamespace = "http://schemas.openxmlformats.org/drawingml/2006/table";
    private const string ChartNamespace = "http://schemas.openxmlformats.org/drawingml/2006/chart";
    private const string DiagramNamespace = "http://schemas.openxmlformats.org/drawingml/2006/diagram";
    private const string DrawingMlNamespace = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private const string PresentationMlNamespace = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private const string MathNamespace = "http://schemas.openxmlformats.org/officeDocument/2006/math";
    private const string RelationshipsNamespace = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    private static SlideElement? ParseGraphicFrame(XElement node)
    {
        // A graphic frame's payload is identified by its graphicData uri. A table is inline;
        // a chart or a SmartArt diagram is only a relationship id pointing at another part.
        var graphicData = node.Descendants().FirstOrDefault(n => n.Name.LocalName == "graphicData");
        string uri = graphicData?.Attribute("uri")?.Value ?? "";

        if (uri == ChartNamespace)
        {
            string? relId = graphicData!.Elements()
                .FirstOrDefault(n => n.Name.LocalName == "chart" && n.Name.NamespaceName == ChartNamespace)
                ?.Attribute(XName.Get("id", RelationshipsNamespace))?.Value;
            return relId is null ? null : new SlideElement { Kind = SlideKind.Chart, RelId = relId };
        }

        if (uri == DiagramNamespace)
        {
            string? relId = graphicData!.Elements()
                .FirstOrDefault(n => n.Name.LocalName == "relIds" && n.Name.NamespaceName == DiagramNamespace)
                ?.Attribute(XName.Get("dm", RelationshipsNamespace))?.Value;
            return relId is null ? null : new SlideElement { Kind = SlideKind.SmartArt, RelId = relId };
        }

        var gd = uri == TableNamespace ? graphicData : null;
        var tbl = gd?.Elements().FirstOrDefault(n => n.Name.LocalName == "tbl");
        if (tbl is null) return null;

        string? firstRow = tbl.Elements().FirstOrDefault(e => e.Name.LocalName == "tblPr")?.Attribute("firstRow")?.Value;
        var el = new SlideElement { Kind = SlideKind.Table, FirstRowIsHeader = firstRow is "1" or "true" };
        foreach (var tr in tbl.Elements().Where(e => e.Name.LocalName == "tr"))
        {
            var row = new List<List<Run>>();
            foreach (var tc in tr.Elements().Where(e => e.Name.LocalName == "tc"))
            {
                var runs = new List<Run>();
                var body = tc.Elements().FirstOrDefault(e => e.Name.LocalName == "txBody");
                if (body is not null)
                    foreach (var p in body.Elements().Where(e => e.Name.LocalName == "p"))
                    {
                        var paragraph = ParseParagraph(p, false);
                        // A cell renders on one line, so its paragraphs are separated by a space.
                        if (runs.Count > 0 && paragraph.Count > 0) runs.Add(new Run { Text = " " });
                        runs.AddRange(paragraph);
                    }
                row.Add(runs);
            }
            el.TableRows.Add(row);
        }
        return el;
    }

    private static SlideElement? ParsePic(XElement pic)
    {
        var blip = pic.Descendants().FirstOrDefault(n => n.Name.LocalName == "blip");
        if (blip is null) return null;
        var embed = blip.Attributes().FirstOrDefault(a => a.Name.LocalName == "embed")?.Value;
        if (embed is null) return null;
        var cNvPr = pic.Descendants().FirstOrDefault(n => n.Name.LocalName == "cNvPr");
        var descr = cNvPr?.Attribute("descr")?.Value;
        if (string.IsNullOrEmpty(descr)) descr = null;
        return new SlideElement { Kind = SlideKind.Image, ImageId = embed, Description = descr };
    }

    /// <summary>
    /// A paragraph's runs (`extraction/pptx/parser.rs::parse_paragraph`).
    /// </summary>
    /// <remarks>
    /// Besides `a:r`, two siblings carry text: `a:br`, an explicit in-paragraph line break, and
    /// `a:fld`, a field (a slide number or date) whose rendered value PowerPoint caches in a
    /// nested `a:t`, so it reads exactly like a run. An equation is OMML written straight into the
    /// paragraph, inside `a14:m`, or in the preferred half of an `mc:AlternateContent`.
    /// </remarks>
    private static List<Run> ParseParagraph(XElement p, bool addNewLine)
    {
        var runs = new List<Run>();
        foreach (var child in p.Elements())
        {
            switch (child.Name.LocalName)
            {
                case "r" or "fld": runs.Add(ParseRun(child)); break;
                case "br": runs.Add(LineBreakRun()); break;
                case "AlternateContent": runs.AddRange(ParseAlternateRuns(child)); break;
                case "oMathPara" or "oMath" or "m":
                    if (MathRun(child) is { } math) runs.Add(math);
                    break;
            }
        }
        if (addNewLine && runs.Count > 0)
        {
            if (runs[^1].Latex is null) runs[^1].Text += "\n";
            else runs.Add(LineBreakRun());
        }
        return runs;
    }

    private static List<Run> ParseAlternateRuns(XElement node)
    {
        if (node.Elements().FirstOrDefault(e => e.Name.LocalName == "Choice") is { } choice)
        {
            if (MathRun(choice) is { } math) return [math];
            var runs = RunsBelow(choice);
            if (runs.Count > 0) return runs;
        }
        return node.Elements().FirstOrDefault(e => e.Name.LocalName == "Fallback") is { } fallback ? RunsBelow(fallback) : [];
    }

    private static List<Run> RunsBelow(XElement container)
    {
        var runs = new List<Run>();
        foreach (var e in container.Descendants().Where(e => e.Name.NamespaceName == DrawingMlNamespace))
        {
            if (e.Name.LocalName is "r" or "fld") runs.Add(ParseRun(e));
            else if (e.Name.LocalName == "br") runs.Add(LineBreakRun());
        }
        return runs;
    }

    /// <summary>The first equation in or under <paramref name="container"/>. Rust: <c>omml_node_to_run</c>.</summary>
    private static Run? MathRun(XElement container)
    {
        XElement? Find(string name) => container.DescendantsAndSelf()
            .FirstOrDefault(e => e.Name.LocalName == name && e.Name.NamespaceName == MathNamespace);

        var display = Find("oMathPara");
        var formula = display ?? Find("oMath");
        if (formula is null) return null;
        string latex = display is null ? OmmlMath.ConvertOMath(formula) : OmmlMath.ConvertOMathPara(formula);
        return latex.Length == 0 ? null : new Run { Latex = latex, Display = display is not null };
    }

    private static Run LineBreakRun() => new() { Text = "\n" };

    private static Run ParseRun(XElement r)
    {
        var run = new Run();
        var rPr = r.Elements().FirstOrDefault(e => e.Name.LocalName == "rPr");
        if (rPr is not null)
        {
            var b = rPr.Attribute("b")?.Value;
            if (b is not null) run.Bold = b == "1" || b.Equals("true", StringComparison.OrdinalIgnoreCase);
            var it = rPr.Attribute("i")?.Value;
            if (it is not null) run.Italic = it == "1" || it.Equals("true", StringComparison.OrdinalIgnoreCase);
            var u = rPr.Attribute("u")?.Value;
            if (u is not null) run.Underline = u != "none";
            var strike = rPr.Attribute("strike")?.Value;
            if (strike is not null) run.Strike = strike is "sngStrike" or "dblStrike";
            run.LinkId = rPr.Elements().FirstOrDefault(e => e.Name.LocalName == "hlinkClick")
                ?.Attribute(XName.Get("id", RelationshipsNamespace))?.Value;
        }
        var t = r.Elements().FirstOrDefault(e => e.Name.LocalName == "t");
        if (t is not null) run.Text += t.Value;
        return run;
    }

    /// <summary>
    /// The shape's offset and extent. A shape or picture carries them as <c>a:xfrm</c> in its
    /// properties; a graphic frame (a table, chart or diagram) as its own <c>p:xfrm</c>.
    /// </summary>
    private static Position ExtractPosition(XElement node)
    {
        var xfrm = node.Descendants().FirstOrDefault(n =>
            n.Name.LocalName == "xfrm" && n.Name.NamespaceName is (DrawingMlNamespace or PresentationMlNamespace));
        if (xfrm is null) return default;
        var off = xfrm.Elements()
            .FirstOrDefault(n => n.Name.LocalName == "off" && n.Name.NamespaceName == DrawingMlNamespace);
        if (off is null) return default;
        if (!long.TryParse(off.Attribute("x")?.Value, out var x)) return default;
        if (!long.TryParse(off.Attribute("y")?.Value, out var y)) return default;
        long cx = 0, cy = 0;
        var ext = xfrm.Elements()
            .FirstOrDefault(n => n.Name.LocalName == "ext" && n.Name.NamespaceName == DrawingMlNamespace);
        if (ext is not null)
        {
            long.TryParse(ext.Attribute("cx")?.Value, out cx);
            long.TryParse(ext.Attribute("cy")?.Value, out cy);
        }
        return new Position { X = x, Y = y, Cx = cx, Cy = cy };
    }

    // ── slide → content ────────────────────────────────────────────────────────
    /// <summary>
    /// Reading order: rows top to bottom, and left to right within a row. Shapes form a row when they
    /// sit side by side, so a box a little higher than its left-hand neighbour does not jump ahead of
    /// it. The sorts are stable: document order separates shapes that report no position.
    /// Rust: <c>reading_order</c>.
    /// </summary>
    private static List<int> ReadingOrder(List<SlideElement> elements)
    {
        var ordered = new List<int>(elements.Count);
        var row = new List<int>();
        Position anchor = default;

        void FlushRow()
        {
            ordered.AddRange(row.OrderBy(i => elements[i].Pos.X).ThenBy(i => elements[i].Pos.Y));
            row.Clear();
        }

        foreach (int index in Enumerable.Range(0, elements.Count).OrderBy(i => elements[i].Pos.Y).ThenBy(i => elements[i].Pos.X))
        {
            var position = elements[index].Pos;
            if (row.Count > 0 && !ShareRow(anchor, position)) FlushRow();
            if (row.Count == 0) anchor = position;
            row.Add(index);
        }
        FlushRow();
        return ordered;
    }

    /// <summary>Whether two shapes overlap vertically by at least half of the taller one, so a full-slide
    /// background or a tall sidebar does not pull every shape into its row.</summary>
    private static bool ShareRow(Position a, Position b)
    {
        if (a.Cy <= 0 || b.Cy <= 0) return false;
        // Int128: the coordinates are whatever the file says.
        Int128 bottom = Int128.Min((Int128)a.Y + a.Cy, (Int128)b.Y + b.Cy);
        return (bottom - Math.Max(a.Y, b.Y)) * 2 >= Math.Max(a.Cy, b.Cy);
    }

    /// <summary>The slide's title: its first title placeholder with text, else its first short text.</summary>
    private static int? FindTitle(List<SlideElement> elements, List<int> order)
    {
        foreach (int index in order)
            if (elements[index] is { Kind: SlideKind.Text, IsTitle: true } e && !string.IsNullOrWhiteSpace(JoinRuns(e.Runs, false)))
                return index;
        foreach (int index in order)
            if (elements[index] is { Kind: SlideKind.Text } e
                && JoinRuns(e.Runs, false) is var text && !string.IsNullOrWhiteSpace(text) && Encoding.UTF8.GetByteCount(text) < 100)
                return index;
        return null;
    }

    private static string TitleText(SlideElement title, bool plain) => JoinRuns(title.Runs, !plain).Replace("\n", " ").Trim();

    private static string SlideToMarkdown(List<SlideElement> elements, List<int> order, int? title, bool plain, bool injectPlaceholders)
    {
        var builder = new ContentBuilder(plain);
        if (title is { } index) builder.AddTitle(TitleText(elements[index], plain));
        foreach (int i in order)
            if (i != title) AddElement(builder, elements[i], plain, injectPlaceholders);
        return builder.Build();
    }

    /// <summary>The slide in pieces. A title keeps its marker in plain output too, and a table its cells:
    /// only the renderer decides how they are written. Rust: <c>to_internal_elements</c>.</summary>
    private static List<PptxSlidePart> SlideParts(List<SlideElement> elements, List<int> order, int? title, bool plain, bool injectPlaceholders)
    {
        var parts = new List<PptxSlidePart>();
        if (title is { } index)
        {
            var heading = new ContentBuilder(false);
            heading.AddTitle(TitleText(elements[index], plain));
            parts.Add(new PptxSlidePart(heading.Build()));
        }

        foreach (int i in order)
        {
            if (i == title) continue;
            var e = elements[i];
            switch (e.Kind)
            {
                case SlideKind.Table:
                    parts.Add(new PptxSlidePart("", TableCells(e, plain), e.FirstRowIsHeader));
                    break;
                case SlideKind.Image:
                    if (!plain && injectPlaceholders)
                        parts.Add(new PptxSlidePart((e.Description ?? "").Replace('\n', ' ').Replace("\r", "").Trim(), ImageTarget: e.Target ?? ""));
                    break;
                default:
                    var builder = new ContentBuilder(plain);
                    AddElement(builder, e, plain, injectPlaceholders);
                    if (builder.Build() is { Length: > 0 } text) parts.Add(new PptxSlidePart(text));
                    break;
            }
        }
        return parts;
    }

    private static List<List<string>> TableCells(SlideElement table, bool plain) =>
        table.TableRows.Select(row => row.Select(cell => JoinRuns(cell, !plain)).ToList()).ToList();

    private static void AddElement(ContentBuilder builder, SlideElement e, bool plain, bool injectPlaceholders)
    {
        switch (e.Kind)
        {
            case SlideKind.Text:
                builder.AddText(JoinRuns(e.Runs, !plain));
                break;
            case SlideKind.Table:
                builder.AddTable(TableCells(e, plain));
                break;
            case SlideKind.List:
                foreach (var item in e.Items)
                {
                    var itemText = JoinRuns(item.Runs, !plain);
                    if (item.HasBullet) builder.AddListItem(item.Level, item.IsOrdered, itemText);
                    else builder.AddText(itemText);
                }
                break;
            case SlideKind.Image:
                if (injectPlaceholders) builder.AddImageWithDesc(e.Description, e.Target ?? "");
                break;
            case SlideKind.Chart or SlideKind.SmartArt:
                if (e.ResolvedText is not null) builder.AddText(e.ResolvedText);
                break;
        }
    }

    /// <summary>
    /// A paragraph's runs as one string. Text runs are contiguous, so "Sum" and "mary" read "Summary";
    /// an equation carries no source whitespace and gets a space on each side that has none. Runs that
    /// render alike are joined first, so a bold word split across runs has one pair of markers.
    /// Rust: <c>join_runs_with_spacing</c>.
    /// </summary>
    private static string JoinRuns(List<Run> runs, bool asMarkdown)
    {
        var sb = new StringBuilder();
        bool previousIsMath = false;
        for (int start = 0, end; start < runs.Count; start = end)
        {
            var run = runs[start];
            for (end = start + 1; end < runs.Count && RendersAlike(run, runs[end]); end++) { }
            string source = end - start == 1 ? run.Text : string.Concat(runs.GetRange(start, end - start).Select(r => r.Text));
            string text = run.Latex is { } latex
                ? asMarkdown ? run.Display ? $"$${latex}$$" : $"${latex}$" : latex
                : asMarkdown ? run.RenderAsMd(source) : source;
            if (text.Length == 0) continue;

            bool isMath = run.Latex is not null;
            if ((isMath || previousIsMath) && sb.Length > 0 && !char.IsWhiteSpace(sb[^1]) && !char.IsWhiteSpace(text[0])) sb.Append(' ');
            sb.Append(text);
            previousIsMath = isMath;
        }
        return sb.ToString();
    }

    private static bool RendersAlike(Run a, Run b) =>
        a.Latex is null && b.Latex is null && a.LinkId == b.LinkId
        && (a.Bold, a.Italic, a.Underline, a.Strike) == (b.Bold, b.Italic, b.Underline, b.Strike);

    /// <summary>Collect the links of every run, and the equations outside table cells, where an equation
    /// is part of its cell.</summary>
    private static void CollectRuns(List<SlideElement> elements, SlideRelationships? rels, PptxResult result)
    {
        foreach (var e in elements)
        {
            var text = e.Runs.Concat(e.Items.SelectMany(item => item.Runs)).ToList();
            foreach (var run in text)
                if (run.Latex is { } latex) result.Formulas.Add((latex, run.Display));
            foreach (var run in text.Concat(e.TableRows.SelectMany(row => row).SelectMany(cell => cell)))
            {
                if (run.LinkId is null || rels is null || !rels.Hyperlinks.TryGetValue(run.LinkId, out var url)) continue;
                string label = run.Text.Trim();
                result.Hyperlinks.Add(new ExtractedUri { Url = url, Label = label.Length == 0 ? null : label, Kind = UriKind.Hyperlink });
            }
        }
    }

    /// <summary>What a slide points at. Rust: <c>parse_slide_rels</c>.</summary>
    private sealed class SlideRelationships
    {
        private readonly string _folder;

        /// <summary>Every target by id, whatever its type: a diagram frame points at <c>diagramData</c>.</summary>
        public readonly Dictionary<string, string> Targets = new(StringComparer.Ordinal);
        public readonly Dictionary<string, string> Images = new(StringComparer.Ordinal);
        public readonly Dictionary<string, string> Hyperlinks = new(StringComparer.Ordinal);
        public string? NotesTarget;

        private SlideRelationships(string folder) => _folder = folder;

        public static SlideRelationships? Read(OoxmlPackage pkg, string slidePath)
        {
            int slash = slidePath.LastIndexOf('/');
            string folder = slash >= 0 ? slidePath[..slash] : "";
            if (pkg.ReadXml($"{folder}/_rels/{slidePath[(slash + 1)..]}.rels")?.Root is not { } root) return null;

            var rels = new SlideRelationships(folder);
            foreach (var r in root.Descendants().Where(e => e.Name.LocalName == "Relationship"))
            {
                if (r.Attribute("Type")?.Value is not { } type || r.Attribute("Id")?.Value is not { } id
                    || r.Attribute("Target")?.Value is not { } target) continue;
                rels.Targets[id] = target;
                if (type.EndsWith("/relationships/notesSlide", StringComparison.Ordinal)
                    && r.Attribute("TargetMode")?.Value is null or "Internal")
                    rels.NotesTarget = target;
                if (type.Contains("image")) rels.Images[id] = target;
                else if (type.Contains("hyperlink")) rels.Hyperlinks[id] = target;
            }
            return rels;
        }

        public string? Resolve(string target) => PathSafety.ResolveContainerEntry(_folder, target);
    }

    private static void ResolveParts(OoxmlPackage pkg, SlideRelationships? rels, List<SlideElement> elements, List<ProcessingWarning> warnings)
    {
        if (rels is null) return;
        foreach (var e in elements)
        {
            if (e.Kind == SlideKind.Image && e.ImageId is not null) e.Target = rels.Images.GetValueOrDefault(e.ImageId);
            if (e.RelId is null || !rels.Targets.TryGetValue(e.RelId, out var target)) continue;

            bool isChart = e.Kind == SlideKind.Chart;
            if (rels.Resolve(target) is { } path && pkg.ReadXml(path) is { } part)
                e.ResolvedText = isChart ? ParseChartText(part) : ParseDiagramText(part);
            else
                warnings.Add(new ProcessingWarning
                {
                    Source = "pptx",
                    Message = $"Could not read {(isChart ? "chart" : "SmartArt data")} part '{target}'; its text was not extracted",
                });
        }
    }

    /// <summary>
    /// A chart part's title followed by every cached value, which together are the only text a
    /// chart carries — the plotted geometry itself is not text.
    /// </summary>
    private static string? ParseChartText(XDocument chart)
    {
        var parts = new List<string>();

        var titleNode = chart.Descendants().FirstOrDefault(n => n.Name.LocalName == "title" && n.Name.NamespaceName == ChartNamespace);
        if (titleNode is not null)
        {
            string title = string.Concat(titleNode.Descendants()
                .Where(n => n.Name.LocalName == "t" && n.Name.NamespaceName == DrawingMlNamespace)
                .Select(n => n.Value));
            if (title.Trim().Length != 0) parts.Add(title);
        }

        var values = chart.Descendants()
            .Where(n => n.Name.LocalName == "v" && n.Name.NamespaceName == ChartNamespace)
            .Select(ChartValue)
            .Where(v => v.Length != 0)
            .ToList();
        if (values.Count != 0) parts.Add(string.Join(", ", values));

        return parts.Count == 0 ? null : string.Join("\n", parts);
    }

    /// <summary>A cached value without the digits binary storage adds to a number. Categories and series
    /// names stay as written. Rust: <c>chart_numbers::value_text</c>.</summary>
    private static string ChartValue(XElement value)
    {
        string text = value.Value.Trim();
        bool numeric = false;
        foreach (var ancestor in value.Ancestors().Where(a => a.Name.NamespaceName == ChartNamespace))
        {
            if (ancestor.Name.LocalName is "cat" or "tx") return text;
            numeric |= ancestor.Name.LocalName is "numCache" or "numLit";
        }
        return numeric && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double number)
            && double.IsFinite(number) && NumberText.RoundTo15Digits(number) is var rounded && double.IsFinite(rounded)
            ? NumberText.Shortest(rounded)
            : text;
    }

    /// <summary>Every diagram node's text; each lives in a normal DrawingML run body.</summary>
    private static string? ParseDiagramText(XDocument diagram)
    {
        var texts = diagram.Descendants()
            .Where(n => n.Name.LocalName == "t" && n.Name.NamespaceName == DrawingMlNamespace)
            .Select(n => n.Value.Trim())
            .Where(t => t.Length != 0)
            .ToList();
        return texts.Count == 0 ? null : string.Join("\n", texts);
    }

    // ── notes ──────────────────────────────────────────────────────────────────
    /// <summary>The speaker notes the slide's own relationship names: notes parts are numbered
    /// independently of slides. Rust: <c>extract_all_notes</c>.</summary>
    private static string? ReadNotes(OoxmlPackage pkg, SlideRelationships? rels)
    {
        if (rels?.NotesTarget is not { } target || rels.Resolve(target) is not { } path) return null;
        if (pkg.ReadXml(path)?.Root is not { } root) return null;
        return string.Join(" ", root.Descendants()
            .Where(e => e.Name.LocalName == "t" && e.Name.NamespaceName == DrawingMlNamespace)
            .Select(e => e.Value));
    }

    /// <summary>The section each slide belongs to, by slide number. Rust: <c>extract_section_names</c>.</summary>
    private static Dictionary<uint, string> SectionNames(OoxmlPackage pkg)
    {
        var names = new Dictionary<uint, string>();
        if (pkg.ReadXml("ppt/presentation.xml")?.Root is not { } root) return names;

        var positions = new Dictionary<string, uint>(StringComparer.Ordinal);
        uint position = 0;
        foreach (var slide in root.Elements().Where(e => e.Name.LocalName == "sldIdLst").Elements().Where(e => e.Name.LocalName == "sldId"))
        {
            position++;
            if (slide.Attribute("id")?.Value is { } id) positions[id] = position;
        }
        if (positions.Count == 0) return names;

        foreach (var section in root.Descendants().Where(e => e.Name.LocalName == "section"))
        {
            if (section.Attribute("name")?.Value is not { Length: > 0 } name) continue;
            foreach (var slide in section.Elements().Where(e => e.Name.LocalName == "sectionSldIdLst").Elements())
                if (slide.Attribute("id")?.Value is { } id && positions.TryGetValue(id, out uint number)) names[number] = name;
        }
        return names;
    }

    // ── metadata ───────────────────────────────────────────────────────────────
    private static void BuildOfficeMetadata(PptxResult result, CoreProperties core, AppProperties app, OoxmlPackage pkg)
    {
        var m = result.OfficeMetadata;
        if (core.Title is not null) m["title"] = core.Title;
        if (core.Creator is not null) { m["author"] = core.Creator; m["created_by"] = core.Creator; }
        if (core.Subject is not null) { m["subject"] = core.Subject; m["summary"] = core.Subject; }
        if (core.Keywords is not null) m["keywords"] = core.Keywords;
        if (core.Description is not null) m["description"] = core.Description;
        if (core.LastModifiedBy is not null) m["modified_by"] = core.LastModifiedBy;
        if (core.Created is not null) m["created_at"] = core.Created;
        if (core.Modified is not null) m["modified_at"] = core.Modified;
        if (core.Revision is not null) m["revision"] = core.Revision;
        if (core.Category is not null) m["category"] = core.Category;

        if (app.Slides is not null) { m["slide_count"] = app.Slides.Value.ToString(CultureInfo.InvariantCulture); result.AppSlideCount = (uint)Math.Max(0, app.Slides.Value); }
        if (app.Notes is not null) m["notes_count"] = app.Notes.Value.ToString(CultureInfo.InvariantCulture);
        if (app.HiddenSlides is not null) m["hidden_slides"] = app.HiddenSlides.Value.ToString(CultureInfo.InvariantCulture);
        var slideTitles = app.TitlesForHeading("slide");
        if (slideTitles.Count > 0) { result.SlideNames = slideTitles; m["slide_titles"] = string.Join(", ", slideTitles); }
        if (app.PresentationFormat is not null) m["presentation_format"] = app.PresentationFormat;
        if (app.Company is not null) m["organization"] = app.Company;
        if (app.Application is not null) m["application"] = app.Application;
        if (app.AppVersion is not null) m["application_version"] = app.AppVersion;
        // #230: surface the raw DocSecurity integer plus its decoded ECMA-376 flags —
        // PptxAppProperties never reaches the format metadata, so without this the
        // presentation's protection state is discarded entirely.
        if (app.DocSecurity is { } docSecurity)
        {
            m[OfficeMetadata.DocSecurityKey] = docSecurity.ToString(CultureInfo.InvariantCulture);
            foreach (var (key, value) in OfficeMetadata.DecodeDocSecurityFlags(docSecurity))
                m[key] = value ? "true" : "false";
        }

        foreach (var (k, v) in OfficeMetadata.ExtractCustom(pkg))
            m["custom_" + k] = v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.GetRawText();
    }

    // ── content builder (ports pptx ContentBuilder) ─────────────────────────────
    private sealed class ContentBuilder
    {
        private readonly bool _plain;
        private readonly StringBuilder _c = new();
        public ContentBuilder(bool plain) => _plain = plain;

        private bool EndsWith(string s)
        {
            if (_c.Length < s.Length) return false;
            for (int i = 0; i < s.Length; i++)
                if (_c[_c.Length - s.Length + i] != s[i]) return false;
            return true;
        }

        public void AddText(string text)
        {
            if (text.Trim().Length == 0) return;
            if (_c.Length > 0 && !EndsWith("\n\n"))
            {
                if (!EndsWith("\n")) _c.Append('\n');
                _c.Append('\n');
            }
            _c.Append(text);
            if (!EndsWith("\n")) _c.Append('\n');
        }

        public void AddTitle(string title)
        {
            if (title.Trim().Length == 0) return;
            if (!_plain) _c.Append("# ");
            _c.Append(title.Trim());
            _c.Append("\n\n");
        }

        public void AddTable(List<List<string>> rows)
        {
            if (rows.Count == 0) return;
            int numCols = rows.Max(r => r.Count);
            if (numCols == 0) return;
            _c.Append('\n');
            if (_plain)
            {
                foreach (var row in rows)
                {
                    for (int i = 0; i < row.Count; i++)
                    {
                        if (i > 0) _c.Append('\t');
                        _c.Append(row[i]);
                    }
                    _c.Append('\n');
                }
            }
            else
            {
                var widths = new int[numCols];
                for (int i = 0; i < numCols; i++) widths[i] = 3;
                foreach (var row in rows)
                    for (int i = 0; i < row.Count; i++)
                        widths[i] = Math.Max(widths[i], Encoding.UTF8.GetByteCount(row[i]));
                for (int r = 0; r < rows.Count; r++)
                {
                    var row = rows[r];
                    _c.Append('|');
                    for (int i = 0; i < row.Count; i++)
                        _c.Append(' ').Append(row[i].PadRight(widths[i])).Append(" |");
                    for (int i = row.Count; i < numCols; i++)
                        _c.Append(' ').Append("".PadRight(widths[i])).Append(" |");
                    _c.Append('\n');
                    if (r == 0)
                    {
                        _c.Append('|');
                        for (int i = 0; i < numCols; i++)
                            _c.Append(' ').Append(new string('-', widths[i])).Append(" |");
                        _c.Append('\n');
                    }
                }
            }
        }

        public void AddListItem(uint level, bool ordered, string text)
        {
            if (!_plain)
            {
                for (int k = 0; k < (int)Math.Max(0, (long)level - 1); k++) _c.Append("  ");
                _c.Append(ordered ? "1." : "-");
                _c.Append(' ');
            }
            _c.Append(text.Trim());
            _c.Append('\n');
        }

        public void AddImageWithDesc(string? description, string target)
        {
            if (_plain) return;
            var alt = (description ?? "").Replace("\n", " ").Replace("\r", "");
            if (_c.Length > 0 && !EndsWith("\n")) _c.Append('\n');
            _c.Append($"![{alt.Trim()}]({target})\n");
        }

        public void AddNotes(string notes)
        {
            if (notes.Trim().Length == 0) return;
            _c.Append(_plain ? "\n\nNotes:\n" : "\n\n### Notes:\n");
            _c.Append(notes);
            _c.Append('\n');
        }

        public string Build() => _c.ToString().Trim();
    }

    private struct Position { public long X, Y, Cx, Cy; }

    private enum SlideKind { Text, Table, Image, List, Chart, SmartArt }

    private sealed class Run
    {
        public string Text = "";
        public bool Bold, Italic, Underline, Strike;
        public string? LinkId;

        /// <summary>An equation, which has no <see cref="Text"/>.</summary>
        public string? Latex;
        public bool Display;

        /// <summary><paramref name="text"/> in this run's markers, which wrap what is between its outer
        /// whitespace: a closing marker after a space or line break would show literally.</summary>
        public string RenderAsMd(string text)
        {
            string core = text.Trim();
            if (core.Length == 0) return text;
            int leading = text.Length - text.AsSpan().TrimStart().Length;
            var result = core;
            if (Bold) result = $"**{result}**";
            if (Italic) result = $"*{result}*";
            if (Underline) result = $"<u>{result}</u>";
            if (Strike) result = $"~~{result}~~";
            return text[..leading] + result + text[(leading + core.Length)..];
        }
    }

    private sealed class ListItem
    {
        public uint Level;
        public bool IsOrdered, HasBullet;
        public List<Run> Runs = new();
    }

    private sealed class SlideElement
    {
        public SlideKind Kind;
        public Position Pos;
        public bool IsTitle, FirstRowIsHeader;
        public List<Run> Runs = new();
        public List<ListItem> Items = new();
        public List<List<List<Run>>> TableRows = new();
        public string? ImageId;
        public string? Target;
        public string? Description;

        /// <summary>Relationship id of a chart or diagram part, which lives in its own ZIP entry.</summary>
        public string? RelId;

        /// <summary>Text recovered from that part once it has been read.</summary>
        public string? ResolvedText;
    }
}
