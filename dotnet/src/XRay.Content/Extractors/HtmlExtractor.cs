using System.Text;
using System.Text.RegularExpressions;
using XRay.Content.Core;
using XRay.Content.Internal.Html;
using XRay.Content.Internal.Markup;
using XRay.Content.Internal.MathMarkup;
using XRay.Content.Types;

namespace XRay.Content.Extractors;

/// <summary>
/// HTML document extractor. Ported from Rust `extractors/html.rs` + `extraction/html/`.
/// The Rust path uses the `html-to-markdown-rs` crate; this port reimplements the byte-level
/// walker (<see cref="HtmlWalker"/>) that produces the equivalent InternalDocument (headings
/// wrapped in section Groups, paragraphs, lists, tables, code, blockquotes, images) plus a
/// metadata scan (<see cref="HtmlMeta"/>). Markdown/HTML/Djot rendering is left to the renderers.
/// </summary>
public sealed class HtmlExtractor : IExtractor
{
    public IEnumerable<string> SupportedMimeTypes => new[]
    {
        "text/html",
        "application/xhtml+xml",
    };

    public int Priority => 50;

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        var decoded = SourceText.DecodeHtml(content);
        string html = decoded.Text;

        // The document is built from the structure the markdown converter reports, not from a
        // second walk: upstream's HTML extractor maps the converter's own document structure, and
        // that is why a `<br>` reaches the output as a markdown hard break and a table cell
        // carries its rendered markdown. The structure walker is kept for email and epub, which
        // are the paths upstream uses it for.
        // `extraction/html/converter.rs::map_output_format` sends Plain to the conversion
        // library's own plain-text mode and everything else to Markdown; the structure the
        // walk collects is the same either way, so only the fallback text changes.
        new HtmlElementCap(config.SecurityLimits).Charge(html);

        // Markdown keeps its equations where they stand; the other formats get them as elements below.
        string converted = html;
        var math = config.OutputFormat.Which == OutputFormat.Kind.Markdown ? HtmlMath.Mask(ref converted) : null;

        bool plainText = config.OutputFormat.Which == OutputFormat.Kind.Plain;
        string contentText = HtmlToMarkdown.ConvertWithStructure(html, plainText, out var structure, config.Html, config.ContentFilter);
        var doc = MapStructure(structure, ScriptMarks.Drop(contentText), config.SecurityLimits);
        if (structure.DepthLimitReached)
            doc.ProcessingWarnings.Add(new ProcessingWarning
            {
                Source = "html",
                Message = $"HTML conversion: DOM traversal reached the effective depth limit of {HtmlToMarkdown.MaxDepth} elements, {HtmlToMarkdown.MaxContainers} lists or {HtmlToMarkdown.MaxContainers / 5} tables; "
                    + "the structure below it was flattened.",
            });

        // Upstream normalizes the input once, before anything reads it, so the metadata collector
        // — which runs inside its conversion — never sees a carriage return. This port collects
        // metadata in a separate pass, so it has to do the same normalization here or a title
        // spanning two source lines keeps its CRLF where the golden has a bare newline.
        var htmlMeta = HtmlMeta.Extract(HtmlToMarkdown.NormalizeInput(html));
        var metadata = new Metadata();
        if (!IsEmpty(htmlMeta))
        {
            metadata.Title = htmlMeta.Title;
            metadata.Authors = htmlMeta.Author is null ? null : new List<string> { htmlMeta.Author };
            metadata.Language = htmlMeta.Language;
            metadata.Subject = htmlMeta.Description;
            metadata.Keywords = htmlMeta.Keywords.Count > 0 ? new List<string>(htmlMeta.Keywords) : null;
            metadata.Format = FormatMetadata.Html(htmlMeta);
        }

        // Mirror Rust extractors/html.rs: when Markdown output is requested, run the
        // html-to-markdown conversion port and store it as pre-rendered content so the
        // pipeline returns it verbatim (after GFM normalization).
        if (config.OutputFormat.Which == OutputFormat.Kind.Markdown)
        {
            metadata.OutputFormat = "markdown";
            string markdown = math is null ? contentText : HtmlToMarkdown.ConvertWithStructure(converted, false, out _, config.Html, config.ContentFilter);
            markdown = MathmlCommentRe.Replace(ScriptMarks.ToTags(markdown), "");
            doc.PreRenderedContent = HtmlToMarkdown.NormalizeHtmlMarkdown(math?.Write(markdown) ?? markdown);
        }

        doc.Metadata = metadata;
        doc.MimeType = mimeType;
        RecoverMathmlFormulas(html, doc);
        RecoverTableCaptions(html, doc);
        SourceText.WarnIfLossy(doc.ProcessingWarnings, decoded, "html", "HTML source");
        return doc;
    }

    /// <summary>
    /// The type of a script MathJax v2 pages use to carry the LaTeX source. <c>math/tex; mode=display</c>
    /// marks display math.
    /// </summary>
    private static readonly Regex MathScriptTypeRe = new(
        @"\btype\s*=\s*[""']?math/tex", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>An image whose class marks it as a rendered equation, the shape legacy MathJax
    /// and MediaWiki pages use.</summary>
    private static readonly Regex TexImgRe = new(
        @"<img\b[^>]*\bclass\s*=\s*[""'][^""']*\b(?:tex|mwe-math-fallback-image-\w+|latex)\b[^""']*[""'][^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline);

    /// <summary>An <c>alt</c> attribute's value.</summary>
    private static readonly Regex AltAttrRe = new(
        @"\balt\s*=\s*[""']([^""']*)[""']", RegexOptions.IgnoreCase | RegexOptions.Singleline);

    /// <summary>
    /// The <c>&lt;!-- MathML: ... --&gt;</c> comment the markdown conversion emits inline for
    /// every <c>&lt;math&gt;</c> element it converts. It serializes the raw MathML XML and leaks
    /// straight into the pre-rendered content; it carries no value once the equation has been
    /// recovered as LaTeX below, so it is stripped.
    /// </summary>
    private static readonly Regex MathmlCommentRe = new(
        @"<!--\s*MathML:.*?-->\s*", RegexOptions.IgnoreCase | RegexOptions.Singleline);

    /// <summary>
    /// Recover MathML equations as LaTeX <c>Formula</c> elements
    /// (`extractors/html.rs::recover_mathml_formulas`).
    /// </summary>
    /// <remarks>
    /// The markdown conversion has no node kind for <c>&lt;math&gt;</c> content: a <c>math</c>
    /// outside a paragraph is dropped by the structure walk, one nested inside a paragraph is
    /// flattened into concatenated token text, and the rendered output additionally carries the
    /// raw serialization comment. None of that can be repaired from the mapped structure — the
    /// information is gone by then — so the original HTML is re-scanned here and one Formula
    /// element appended per recovered equation.
    /// </remarks>
    private static void RecoverMathmlFormulas(string html, InternalDocument doc)
    {
        void PushFormula(string latex)
        {
            string trimmed = latex.Trim();
            if (Rendering.TexText.JoinLines(trimmed).Length == 0) return;
            doc.Elements.Add(InternalElement.TextElement(ElementKind.Formula, trimmed, 0));
        }

        // A `math/tex` script and a `mwe-math-fallback-image` are what a page carries *instead of*
        // MathML: MediaWiki emits the image beside the `math` element it falls back from, and
        // MathJax v2 emits the script for pages that ship no MathML at all. Reading them on a page
        // that already has MathML would report every equation twice. A page repeats a short
        // formula legitimately, so the test is which carriers the page uses, not whether two
        // formulas share their text.
        bool hasMathml = false;
        foreach (var (start, _, end) in HtmlMath.Elements(html, "math"))
        {
            hasMathml = true;
            PushFormula(HtmlMath.Latex(html[start..end]));
        }

        if (hasMathml) return;

        // A `math/tex` script holds the LaTeX source itself, so it needs no conversion; only its
        // delimiters and entities come off.
        foreach (var (start, body, end) in HtmlMath.Elements(html, "script"))
        {
            if (!MathScriptTypeRe.IsMatch(html[start..body])) continue;
            string raw = HtmlWalker.DecodeEntitiesFull(html[body..html.LastIndexOf('<', end - 1)]);
            PushFormula(MathMl.StripStyleWrapper(MathMl.StripMathDelimiters(raw.Trim())));
        }

        // A rendered-equation image carries its source in `alt`, which is the only copy of the
        // math on pages that ship no MathML.
        foreach (Match m in TexImgRe.Matches(html))
        {
            var alt = AltAttrRe.Match(m.Value);
            if (!alt.Success) continue;
            string raw = HtmlWalker.DecodeEntitiesFull(alt.Groups[1].Value);
            PushFormula(MathMl.StripStyleWrapper(MathMl.StripMathDelimiters(raw.Trim())));
        }
    }

    /// <summary>Any tag, used to strip inline markup out of a captured caption body.</summary>
    private static readonly Regex AnyTagRe = new(
        @"<[^>]+>", RegexOptions.IgnoreCase | RegexOptions.Singleline);

    /// <summary>
    /// Recover a <c>&lt;table&gt;&lt;caption&gt;</c> as a paragraph immediately before its table
    /// (`extractors/html.rs::recover_table_captions`).
    /// </summary>
    /// <remarks>
    /// The converter's table grid carries only cells, so the caption is lost by the time the
    /// structure reaches us. Upstream re-scans the raw HTML and pairs the nth caption with the
    /// nth table element in document order, which is right for the common case of at most one
    /// caption per table.
    /// </remarks>
    private static void RecoverTableCaptions(string html, InternalDocument doc)
    {
        var captions = new List<string>();
        foreach (var (_, body, end) in HtmlMath.Elements(html, "caption"))
        {
            string inner = AnyTagRe.Replace(html[body..html.LastIndexOf('<', end - 1)], "").Trim();
            if (inner.Length > 0) captions.Add(inner);
        }
        if (captions.Count == 0) return;

        var tablePositions = new List<int>();
        for (int i = 0; i < doc.Elements.Count; i++)
            if (doc.Elements[i].Kind.Tag == ElementKindTag.Table) tablePositions.Add(i);

        // Inserted back-to-front so an earlier insertion does not shift a later position.
        for (int i = Math.Min(tablePositions.Count, captions.Count) - 1; i >= 0; i--)
            if (!HasAdjacentText(doc.Elements, tablePositions[i], captions[i]))
                doc.Elements.Insert(tablePositions[i], InternalElement.TextElement(ElementKind.Paragraph, captions[i], 0));
    }

    /// <summary>Whether the element before or after the table already holds the caption's text.</summary>
    private static bool HasAdjacentText(List<InternalElement> elements, int table, string caption) =>
        (table > 0 && elements[table - 1].Text.Trim() == caption)
        || (table + 1 < elements.Count && elements[table + 1].Text.Trim() == caption);

    /// <summary>
    /// Build the document from the converter's structure, falling back to the whole markdown as
    /// one paragraph when the structure came back empty — which is what upstream does for a page
    /// with content but no recognised blocks.
    /// </summary>
    private static InternalDocument MapStructure(
        HtmlStructureCollector structure, string content, SecurityLimits? limits)
    {
        var budget = new SecurityBudget(limits ?? new SecurityLimits());
        var builder = new InternalDocumentBuilder("html");
        var roots = new List<int>();
        for (int i = 0; i < structure.Nodes.Count; i++)
            if (structure.Nodes[i].Parent < 0) roots.Add(i);
        WalkStructure(structure, roots, builder, budget);
        var doc = builder.Build();

        // Upstream pushes the conversion text verbatim, trailing newline and all — the html and
        // json renderers show it, so trimming here loses a byte the golden has.
        if (doc.Elements.Count == 0 && content.Length > 0)
        {
            var fallback = new InternalDocumentBuilder("html");
            fallback.PushParagraph(content, new(), null, null);
            return fallback.Build();
        }
        return doc;
    }

    private static void WalkStructure(
        HtmlStructureCollector s, List<int> indices, InternalDocumentBuilder b, SecurityBudget budget)
    {
        foreach (int idx in indices)
        {
            budget.Step();
            var node = s.Nodes[idx];
            switch (node.Kind)
            {
                case StructureKind.Group:
                    budget.Enter();
                    b.PushGroupStart(node.Label, null);
                    WalkStructure(s, node.Children, b, budget);
                    b.PushGroupEnd();
                    budget.Leave();
                    break;
                case StructureKind.Heading:
                    budget.AccountText(Encoding.UTF8.GetByteCount(node.Text));
                    uint heading = b.PushHeading(node.Level, node.Text, null, null);
                    PushLinks(node, b);
                    if (node.Annotations.Count > 0) b.SetAnnotations(heading, node.Annotations);
                    break;
                case StructureKind.Paragraph:
                    budget.AccountText(Encoding.UTF8.GetByteCount(node.Text));
                    PushLinks(node, b);
                    b.PushParagraph(node.Text, node.Annotations, null, null);
                    break;
                case StructureKind.List:
                    budget.Enter();
                    b.PushList(node.Ordered);
                    WalkStructure(s, node.Children, b, budget);
                    b.EndList();
                    budget.Leave();
                    break;
                case StructureKind.ListItem:
                {
                    bool ordered = node.Parent >= 0
                        && s.Nodes[node.Parent] is { Kind: StructureKind.List, Ordered: true };
                    budget.AccountText(Encoding.UTF8.GetByteCount(node.Text));
                    PushLinks(node, b);
                    b.PushListItem(node.Text, ordered, node.Annotations, null, null);
                    WalkStructure(s, node.Children, b, budget);
                    break;
                }
                case StructureKind.Table:
                    if (node.Table is { Cells.Count: > 0 } table)
                    {
                        long cellCount = 0;
                        foreach (var row in table.Cells) cellCount += row.Count;
                        budget.AddCells(cellCount);
                        table.Push(b);
                    }
                    break;
                case StructureKind.Image:
                {
                    string text = node.Description ?? "";
                    if (text.Length > 0 || node.Src is not null)
                    {
                        string display = node.Src is { } src
                            ? (text.Length == 0 ? $"![]({src})" : $"![{text}]({src})")
                            : text;
                        budget.AccountText(Encoding.UTF8.GetByteCount(display));
                        b.PushParagraph(display, new(), null, null);
                    }
                    if (node.Src is { Length: > 0 } imageSrc)
                        b.PushUri(new ExtractedUri { Url = imageSrc, Label = node.Description, Kind = UriKind.Image });
                    break;
                }
                case StructureKind.Code:
                    b.PushCode(node.Text, node.Language, null, null);
                    break;
            }
        }
    }

    /// <summary>Reports the targets of a node's links (<c>push_link_uris_from_annotations</c>).</summary>
    private static void PushLinks(StructureNode node, InternalDocumentBuilder b)
    {
        byte[]? bytes = null;
        foreach (var annotation in node.Annotations)
        {
            if (annotation.Kind is not { Which: AnnotationKind.Tag.Link, Url: { Length: > 0 } url }) continue;
            bytes ??= Encoding.UTF8.GetBytes(node.Text);
            string label = Encoding.UTF8.GetString(bytes, (int)annotation.Start, (int)(annotation.End - annotation.Start));
            b.PushUri(MarkupHelpers.Hyperlink(url, label.Length == 0 ? null : label));
        }
    }

    private static bool IsEmpty(HtmlMetadata m) =>
        m.Title is null && m.Description is null && m.Keywords.Count == 0 && m.Author is null &&
        m.CanonicalUrl is null && m.BaseHref is null && m.Language is null && m.TextDirection is null &&
        m.OpenGraph.Count == 0 && m.TwitterCard.Count == 0 && m.MetaTags.Count == 0 &&
        m.Headers.Count == 0 && m.Links.Count == 0 && m.Images.Count == 0 && m.StructuredData.Count == 0;
}
