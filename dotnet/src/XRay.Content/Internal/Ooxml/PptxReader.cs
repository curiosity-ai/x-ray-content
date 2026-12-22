using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

using XRay.Content.Core;
using XRay.Content.Types;

namespace XRay.Content.Internal.Ooxml;

/// <summary>Result of reading a PPTX: the slides in presentation order plus metadata.</summary>
public sealed class PptxResult
{
    internal List<PptxSlide> Slides = new();
    public int SlideCount;   // slides of the presentation
    public int ImageCount;   // Σ Image elements
    public int TableCount;   // Σ Table elements
    public uint AppSlideCount;             // docProps/app.xml <Slides>
    public List<string> SlideNames = new(); // app.xml TitlesOfParts
    public Dictionary<string, string> OfficeMetadata = new();

    internal List<ProcessingWarning> Warnings = new();
    internal List<ExtractedUri> Hyperlinks = new();
}

/// <summary>One slide: its title, its other content in reading order, and its speaker notes.</summary>
internal sealed class PptxSlide
{
    public PptxText? Title;
    public List<PptxBlock> Blocks = new();
    public List<PptxText> Notes = new();

    /// <summary>The section of the presentation the slide is in.</summary>
    public string? Section;
}

internal enum PptxBlockKind { Text, ListItem, Table, Image }

/// <summary>One line, list item, table or picture of a slide.</summary>
internal sealed class PptxBlock
{
    public PptxBlockKind Kind;
    public PptxText Text = new();

    /// <summary>1-based nesting level of a list item, at most 9.</summary>
    public uint Level;
    public bool Ordered;
    public List<List<PptxText>> Rows = new();
    public bool FirstRowIsHeader;
    public string? ImageDescription;
    public string ImageTarget = "";
}

/// <summary>Formatted text, as runs.</summary>
internal sealed class PptxText
{
    public List<PptxRun> Runs = new();

    public string Plain => string.Concat(Runs.Select(r => r.Text));
    public bool IsBlank => Runs.All(r => string.IsNullOrWhiteSpace(r.Text));
}

internal sealed class PptxRun
{
    public string Text = "";
    public bool Bold, Italic, Underline, Strike;

    /// <summary>An equation, whose text is LaTeX.</summary>
    public bool IsMath;
    public bool IsDisplayMath;
    public string? LinkId;

    /// <summary>A run formatted like this one.</summary>
    public PptxRun With(string text)
    {
        var copy = (PptxRun)MemberwiseClone();
        copy.Text = text;
        return copy;
    }
}

/// <summary>
/// Pure-managed PPTX reader — ports <c>extraction/pptx</c>: the slides of the presentation with their
/// titles, text, lists, tables, chart and SmartArt text and speaker notes, plus office metadata.
/// </summary>
public static class PptxReader
{
    public static PptxResult Read(ReadOnlySpan<byte> content, SecurityLimits? limits = null)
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

        foreach (var path in slidePaths)
        {
            Cancel.ThrowIfRequested();
            uint number = (uint)result.Slides.Count + 1;
            var elements = pkg.ReadXml(path) is { } xml ? ParseSlide(xml) : null;
            if (elements is null)
            {
                Warn(result, $"Could not read slide {number} ('{path}'); slide content was not extracted");
                elements = new List<SlideElement>();
            }
            var relationships = OoxmlParts.RelationshipsOf(pkg, path);
            ResolveTargets(pkg, relationships, elements, result);
            result.ImageCount += elements.Count(e => e.Kind == SlideKind.Image);
            result.TableCount += elements.Count(e => e.Kind == SlideKind.Table);

            var slide = LayOut(elements);
            slide.Notes = ReadNotes(pkg, relationships);
            slide.Section = sections.GetValueOrDefault(number);
            result.Slides.Add(slide);
        }

        // Metadata
        var core = OfficeMetadata.ExtractCore(pkg);
        var app = OfficeMetadata.ExtractApp(pkg);
        BuildOfficeMetadata(result, core, app, pkg);
        return result;
    }

    private static void Warn(PptxResult result, string message) =>
        result.Warnings.Add(new ProcessingWarning { Source = "pptx", Message = message });

    // ── slide discovery + ordering ─────────────────────────────────────────────

    /// <summary>
    /// The parts of the slides, in the order the presentation shows them.
    /// </summary>
    /// <remarks>
    /// <c>p:sldIdLst</c> states that order; the numbers in the part names are only the order in which the slides
    /// were created, until something renumbers them. Upstream sorts by those numbers, and so does this when the
    /// list cannot be read.
    /// </remarks>
    private static List<string> FindSlidePaths(OoxmlPackage pkg)
    {
        const string presentation = "ppt/presentation.xml";
        var slides = OoxmlParts.RelationshipsOf(pkg, presentation)
            .Where(r => !r.External && r.Type.EndsWith("/slide", StringComparison.Ordinal))
            .ToList();

        var byId = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var slide in slides) byId.TryAdd(slide.Id, slide.Target);
        var listed = pkg.ReadXml(presentation)?.Root?.Elements()
            .FirstOrDefault(e => e.Name.LocalName == "sldIdLst")?.Elements()
            .Select(e => e.Attributes().FirstOrDefault(a => a.Name.LocalName == "id" && a.Name.NamespaceName.Length > 0)?.Value)
            .Where(id => id is not null && byId.ContainsKey(id))
            .Select(id => byId[id!])
            .Distinct() // a slide is shown once; a list that repeats one must not multiply the work
            .ToList();
        if (listed is { Count: > 0 }) return listed;

        var paths = slides.Select(s => s.Target).ToList();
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
        var elements = new List<SlideElement>();
        var cSld = doc.Root?.Descendants().FirstOrDefault(e => e.Name.LocalName == "cSld");
        var spTree = cSld?.Elements().FirstOrDefault(e => e.Name.LocalName == "spTree");
        if (spTree is null) return null;
        foreach (var child in spTree.Elements())
        {
            Cancel.ThrowIfRequested();
            ParseGroup(child, elements, 0);
        }
        return elements;
    }

    /// <summary>Groups inside groups followed on a slide.</summary>
    private const int MaxGroupNesting = 64;

    private static void ParseGroup(XElement node, List<SlideElement> elements, int nesting)
    {
        if (nesting > MaxGroupNesting)
        {
            LimitWarnings.Note("max_shape_depth", "pptx", $"Shapes grouped more than {MaxGroupNesting} levels deep were not read.");
            return;
        }
        var pos = ExtractPosition(node);
        switch (node.Name.LocalName)
        {
            case "sp" or "cxnSp":
                var parsed = ParseSp(node);
                if (parsed is not null) { parsed.Pos = pos; elements.Add(parsed); }
                break;
            case "graphicFrame":
                var tbl = ParseGraphicFrame(node);
                if (tbl is not null) { tbl.Pos = pos; elements.Add(tbl); }
                break;
            case "pic":
                var img = ParsePic(node);
                if (img is not null) { img.Pos = pos; elements.Add(img); }
                break;
            case "grpSp":
                foreach (var c in node.Elements()) ParseGroup(c, elements, nesting + 1);
                break;
            // A shape a newer feature needs, with a stand-in for programs that lack it: a text box with an
            // equation has a picture as its fallback, so the choice is the one that holds the text.
            case "AlternateContent":
            {
                int before = elements.Count;
                foreach (string alternative in new[] { "Choice", "Fallback" })
                {
                    foreach (var c in node.Elements().FirstOrDefault(e => e.Name.LocalName == alternative)?.Elements() ?? [])
                        ParseGroup(c, elements, nesting + 1);
                    if (elements.Count > before) break;
                }
                break;
            }
        }
    }

    private static bool IsTitlePlaceholder(XElement sp) => PlaceholderType(sp) is "title" or "ctrTitle";

    private static string? PlaceholderType(XElement sp)
    {
        var nvSpPr = sp.Elements().FirstOrDefault(e => e.Name.LocalName is "nvSpPr" or "nvCxnSpPr");
        var nvPr = nvSpPr?.Elements().FirstOrDefault(e => e.Name.LocalName == "nvPr");
        var ph = nvPr?.Elements().FirstOrDefault(e => e.Name.LocalName == "ph");
        return ph?.Attribute("type")?.Value;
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
                el.Items.Add(new ListItem { Level = level, IsOrdered = ordered, HasBullet = hasBullet, Text = ParseParagraph(p) });
            }
            return el;
        }
        else
        {
            var el = new SlideElement { Kind = SlideKind.Text, IsTitle = isTitle };
            foreach (var p in txBody.Elements().Where(e => e.Name.LocalName == "p"))
                el.Paragraphs.Add(ParseParagraph(p));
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
    /// text parsed with no upper bound, and what nests lists by it must not be led past what a slide
    /// can show.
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
    private const string DrawingMlNamespace = OoxmlParts.DrawingMlNamespace;
    private const string PresentationMlNamespace = "http://schemas.openxmlformats.org/presentationml/2006/main";

    private static SlideElement? ParseGraphicFrame(XElement node)
    {
        // A graphic frame's payload is identified by its graphicData uri. A table is inline;
        // a chart or a SmartArt diagram is only a relationship id pointing at another part.
        if (OoxmlParts.DrawnPart(node) is { } drawn)
            return new SlideElement { Kind = drawn.IsChart ? SlideKind.Chart : SlideKind.SmartArt, RelId = drawn.RelId };

        var graphicData = node.Descendants().FirstOrDefault(n => n.Name.LocalName == "graphicData");
        string uri = graphicData?.Attribute("uri")?.Value ?? "";
        var gd = uri == TableNamespace ? graphicData : null;
        var tbl = gd?.Elements().FirstOrDefault(n => n.Name.LocalName == "tbl");
        if (tbl is null) return null;

        string? firstRow = tbl.Elements().FirstOrDefault(e => e.Name.LocalName == "tblPr")?.Attribute("firstRow")?.Value;
        var el = new SlideElement { Kind = SlideKind.Table, FirstRowIsHeader = firstRow is "1" or "true" };
        foreach (var tr in tbl.Elements().Where(e => e.Name.LocalName == "tr"))
        {
            var row = new List<PptxText>();
            foreach (var tc in tr.Elements().Where(e => e.Name.LocalName == "tc"))
            {
                var cell = new PptxText();
                var body = tc.Elements().FirstOrDefault(e => e.Name.LocalName == "txBody");
                foreach (var p in body?.Elements().Where(e => e.Name.LocalName == "p") ?? [])
                {
                    var paragraph = ParseParagraph(p);
                    if (paragraph.IsBlank) continue;
                    if (cell.Runs.Count > 0) cell.Runs.Add(new PptxRun { Text = " " });
                    // A cell is one line in every output.
                    cell.Runs.AddRange(paragraph.Runs.Select(r => r.With(r.Text.Replace('\n', ' '))));
                }
                row.Add(cell);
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
    /// `a:fld`, a field — a slide number or date — whose rendered value PowerPoint caches in a
    /// nested `a:t`, so it reads exactly like a run.
    /// </remarks>
    private static PptxText ParseParagraph(XElement p)
    {
        var text = new PptxText();
        AddRuns(p, text, 0);
        SetEquationsApart(text.Runs);
        return text;
    }

    /// <summary>An equation carries no whitespace of its own, so it gets a space on each side that has none.</summary>
    private static void SetEquationsApart(List<PptxRun> runs)
    {
        for (int i = runs.Count - 1; i > 0; i--)
        {
            var (before, after) = (runs[i - 1], runs[i]);
            if (!before.IsMath && !after.IsMath || before.Text.Length == 0 || after.Text.Length == 0) continue;
            if (!char.IsWhiteSpace(before.Text[^1]) && !char.IsWhiteSpace(after.Text[0])) runs.Insert(i, new PptxRun { Text = " " });
        }
    }

    private static void AddRuns(XElement container, PptxText text, int nesting)
    {
        if (nesting > MaxGroupNesting)
        {
            LimitWarnings.Note("max_run_depth", "pptx", $"Text nested more than {MaxGroupNesting} levels deep inside a paragraph was not read.");
            return;
        }
        foreach (var child in container.Elements())
        {
            switch (child.Name.LocalName)
            {
                case "r":
                case "fld": text.Runs.Add(ParseRun(child)); break;
                case "br": text.Runs.Add(new PptxRun { Text = "\n" }); break;
                // An equation, in the Office 2010 wrapper or straight in the paragraph.
                case "m": AddRuns(child, text, nesting + 1); break;
                case "oMath": AddMath(OmmlMath.ConvertOMath(child), display: false); break;
                case "oMathPara": AddMath(OmmlMath.ConvertOMathPara(child), display: true); break;
                case "AlternateContent":
                {
                    int before = text.Runs.Count;
                    foreach (string alternative in new[] { "Choice", "Fallback" })
                    {
                        if (child.Elements().FirstOrDefault(e => e.Name.LocalName == alternative) is { } taken)
                            AddRuns(taken, text, nesting + 1);
                        if (text.Runs.Count > before) break;
                    }
                    break;
                }
            }
        }

        void AddMath(string latex, bool display)
        {
            latex = latex.Replace('\n', ' ').Trim();
            if (latex.Length > 0) text.Runs.Add(new PptxRun { Text = latex, IsMath = true, IsDisplayMath = display });
        }
    }

    private static PptxRun ParseRun(XElement r)
    {
        var run = new PptxRun();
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
                ?.Attribute(XName.Get("id", OoxmlParts.RelationshipsNamespace))?.Value;
        }
        var t = r.Elements().FirstOrDefault(e => e.Name.LocalName == "t");
        if (t is not null) run.Text = t.Value.Replace("\r", "");
        return run;
    }

    /// <summary>
    /// The shape's offset and extent. A shape or picture carries them as <c>a:xfrm</c> in its
    /// properties; a graphic frame (a table, chart or diagram) as its own <c>p:xfrm</c>.
    /// </summary>
    private static Position ExtractPosition(XElement node)
    {
        var xfrm = node.Descendants()
            .FirstOrDefault(n => n.Name.LocalName == "xfrm"
                && n.Name.NamespaceName is (DrawingMlNamespace or PresentationMlNamespace));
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

    // ── slide → blocks ─────────────────────────────────────────────────────────
    /// <summary>
    /// Reading order: rows top to bottom, and left to right within a row. Shapes form a row when they
    /// sit side by side, so a box a little higher than its left-hand neighbour does not jump ahead of
    /// it. The sorts are stable: document order separates shapes that report no position.
    /// Rust: <c>reading_order</c>.
    /// </summary>
    private static List<SlideElement> ReadingOrder(List<SlideElement> elements)
    {
        var ordered = new List<SlideElement>(elements.Count);
        var row = new List<int>();
        Position anchor = default;

        void FlushRow()
        {
            ordered.AddRange(row.OrderBy(i => elements[i].Pos.X).ThenBy(i => elements[i].Pos.Y).Select(i => elements[i]));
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

    private static PptxSlide LayOut(List<SlideElement> elements)
    {
        var slide = new PptxSlide();
        var order = ReadingOrder(elements);

        // With no title placeholder that says anything, a short text stands in for one.
        var title = order.Find(e => e is { Kind: SlideKind.Text, IsTitle: true } && !e.IsBlank)
            ?? order.Find(e => e.Kind == SlideKind.Text && !e.IsBlank
                && Encoding.UTF8.GetByteCount(string.Join(" ", e.Paragraphs.Select(p => p.Plain))) < 100);
        if (title is not null) slide.Title = OneLine(title.Paragraphs);

        foreach (var e in order)
        {
            if (e == title) continue;
            switch (e.Kind)
            {
                case SlideKind.Text:
                    foreach (var p in e.Paragraphs) AddLines(p, slide.Blocks);
                    break;
                case SlideKind.Table:
                    if (e.TableRows.Any(row => row.Count > 0))
                        slide.Blocks.Add(new PptxBlock { Kind = PptxBlockKind.Table, Rows = e.TableRows, FirstRowIsHeader = e.FirstRowIsHeader });
                    break;
                case SlideKind.List:
                    foreach (var item in e.Items)
                    {
                        if (!item.HasBullet) AddLines(item.Text, slide.Blocks);
                        else if (!item.Text.IsBlank)
                            slide.Blocks.Add(new PptxBlock
                            {
                                Kind = PptxBlockKind.ListItem, Text = item.Text, Level = item.Level, Ordered = item.IsOrdered,
                            });
                    }
                    break;
                case SlideKind.Image:
                    slide.Blocks.Add(new PptxBlock
                    {
                        Kind = PptxBlockKind.Image, ImageDescription = e.Description, ImageTarget = e.Target ?? "",
                    });
                    break;
                case SlideKind.Chart:
                case SlideKind.SmartArt:
                    if (e.ResolvedText is not null)
                        AddLines(new PptxText { Runs = { new PptxRun { Text = e.ResolvedText } } }, slide.Blocks);
                    break;
            }
        }
        return slide;
    }

    private static void AddLines(PptxText text, List<PptxBlock> blocks)
    {
        foreach (var line in Lines(text)) blocks.Add(new PptxBlock { Kind = PptxBlockKind.Text, Text = line });
    }

    /// <summary>The lines of a text that say something, cut at its line breaks.</summary>
    internal static IEnumerable<PptxText> Lines(PptxText text)
    {
        var line = new PptxText();
        foreach (var run in text.Runs)
        {
            var pieces = run.Text.Split('\n', '\v');
            for (int i = 0; i < pieces.Length; i++)
            {
                if (i > 0)
                {
                    if (!line.IsBlank) yield return line;
                    line = new PptxText();
                }
                if (pieces[i].Length > 0) line.Runs.Add(run.With(pieces[i]));
            }
        }
        if (!line.IsBlank) yield return line;
    }

    /// <summary>Paragraphs as one line, what breaks them apart as a space.</summary>
    internal static PptxText OneLine(IEnumerable<PptxText> paragraphs)
    {
        var result = new PptxText();
        foreach (var line in paragraphs.SelectMany(Lines))
        {
            // The space continues the formatting before it, so a span may run on over the join.
            if (result.Runs.Count > 0)
                result.Runs.Add(result.Runs[^1] is { IsMath: false } last ? last.With(" ") : new PptxRun { Text = " " });
            result.Runs.AddRange(line.Runs);
        }
        return result;
    }

    // ── parts a slide refers to ────────────────────────────────────────────────
    private static void ResolveTargets(
        OoxmlPackage pkg, List<OoxmlParts.Relationship> relationships, List<SlideElement> elements, PptxResult result)
    {
        // Charts and diagrams are looked up by id alone, without filtering on relationship type:
        // the diagram frame points at `diagramData`, which shares no substring with either name.
        var byId = new Dictionary<string, OoxmlParts.Relationship>(StringComparer.Ordinal);
        foreach (var r in relationships) byId[r.Id] = r;

        foreach (var e in elements)
        {
            foreach (var run in e.Paragraphs.Concat(e.Items.Select(item => item.Text))
                .Concat(e.TableRows.SelectMany(row => row)).SelectMany(text => text.Runs))
            {
                if (run.LinkId is null || !byId.TryGetValue(run.LinkId, out var link) || !link.Type.Contains("hyperlink")) continue;
                string label = run.Text.Trim();
                result.Hyperlinks.Add(new ExtractedUri
                {
                    Url = link.Declared, Label = label.Length == 0 ? null : label, Kind = UriKind.Hyperlink,
                });
            }

            if (e.Kind == SlideKind.Image && e.ImageId is not null
                && byId.TryGetValue(e.ImageId, out var image) && image.Type.Contains("image"))
            {
                e.Target = image.Declared;
            }
            else if (e.Kind is SlideKind.Chart or SlideKind.SmartArt
                && e.RelId is not null && byId.TryGetValue(e.RelId, out var part) && !part.External)
            {
                // A part that will not read or parse costs its text and nothing else; the rest of
                // the slide is unaffected, so there is nothing to abort.
                if (pkg.ReadXml(part.Target) is not { } partXml)
                {
                    Warn(result, $"Could not read {(e.Kind == SlideKind.Chart ? "chart" : "SmartArt data")} part "
                                 + $"'{part.Declared}'; its text was not extracted");
                    continue;
                }
                e.ResolvedText = e.Kind == SlideKind.Chart ? OoxmlParts.ChartText(partXml) : OoxmlParts.DiagramText(partXml);
            }
        }
    }

    // ── notes ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// The lines of a slide's notes page. The slide's own relationship names it: the parts are numbered in the
    /// order they were created, so notes 3 is as a rule not the notes of slide 3.
    /// </summary>
    private static List<PptxText> ReadNotes(OoxmlPackage pkg, List<OoxmlParts.Relationship> relationships)
    {
        var lines = new List<PptxText>();
        string? path = relationships
            .Find(r => !r.External && r.Type.EndsWith("/notesSlide", StringComparison.Ordinal)).Target;
        if (path is null || pkg.ReadXml(path)?.Root is not { } root) return lines;

        foreach (var body in root.Descendants().Where(e => e.Name.LocalName == "txBody"))
        {
            // The page's slide number, date, header and footer are its furniture, not notes.
            if (body.Parent is { } shape && PlaceholderType(shape) is "sldNum" or "dt" or "hdr" or "ftr") continue;
            foreach (var p in body.Elements().Where(e => e.Name.LocalName == "p"))
                lines.AddRange(Lines(ParseParagraph(p)));
        }
        return lines;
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

    private struct Position { public long X, Y, Cx, Cy; }

    private enum SlideKind { Text, Table, Image, List, Chart, SmartArt }

    private sealed class ListItem
    {
        public uint Level;
        public bool IsOrdered, HasBullet;
        public PptxText Text = new();
    }

    private sealed class SlideElement
    {
        public SlideKind Kind;
        public Position Pos;
        public bool IsTitle, FirstRowIsHeader;
        public List<PptxText> Paragraphs = new();
        public List<ListItem> Items = new();
        public List<List<PptxText>> TableRows = new();
        public string? ImageId;
        public string? Target;
        public string? Description;

        /// <summary>Relationship id of a chart or diagram part, which lives in its own ZIP entry.</summary>
        public string? RelId;

        public bool IsBlank => Paragraphs.All(p => p.IsBlank);

        /// <summary>Text recovered from that part once it has been read.</summary>
        public string? ResolvedText;
    }
}
