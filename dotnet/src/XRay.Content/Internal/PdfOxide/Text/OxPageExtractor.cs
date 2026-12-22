// Ported from pdf_oxide `document.rs`: `extract_spans_impl` (15460), `load_fonts` (19130),
// `page_cannot_have_text` (9629), `may_contain_text` (9578), `extract_chars_impl` (16508)
// and `extract_page_text_with_options` (15979).
//
// This is the page-level driver above the extractor: it decides whether a page can carry
// text at all, loads its fonts, runs the extractor over the content stream twice — once for
// spans, once for the glyph positions those spans are stamped with — then drops off-page
// spans and applies reading order.
//
// Font loading and the `BT`/`Do` pre-scan live on the extractor itself, ported alongside
// the operator dispatch that also needs them for Form XObjects.
using System;
using System.Collections.Generic;
using XRay.Content.Internal.PdfOxide.Content;
using System.Linq;
using XRay.Content.Internal.Pdf;
using XRay.Content.Internal.PdfOxide.Fonts;
using XRay.Content.Internal.PdfOxide.Layout;
using XRay.Content.Internal.PdfOxide.Structure;

namespace XRay.Content.Internal.PdfOxide.Text;

internal static class OxPageExtractor
{
    /// <summary>
    /// One page seen by both span pipelines: the text path's spans and, separately, the
    /// word path's.
    /// </summary>
    /// <remarks>
    /// Upstream runs two pipelines over the same page and they diverge early. Text and
    /// hierarchy read `extract_spans_with_reading_order`, which drops off-page spans and
    /// sorts. Words read `extract_words` → `pipeline::page_reading_order` → `extract_spans`,
    /// whose `postprocess_spans` also merges drop caps, maps a /Rotate'd page's rotated
    /// content into the displayed frame, and rewrites text (super/subscripts, combining
    /// marks, typographic spaces). Both are served here from one content-stream pass so the
    /// second pipeline costs no extra parse.
    /// </remarks>
    internal sealed class OxPage
    {
        /// <summary>The text and hierarchy path's spans, plus the page dimensions.</summary>
        public OxPageText Text = new();

        /// <summary>The word path's spans, as `page_reading_order` leaves them.</summary>
        public List<OxTextSpan> WordSpans = new();

        /// <summary>
        /// The hierarchy path's spans, as `ReadingOrder::TopToBottom` leaves them.
        /// </summary>
        /// <remarks>
        /// The structure pipeline asks for TopToBottom where the text assembler asks for
        /// ColumnAware, and the two differ by more than the sort. The row-aware comparator
        /// bands near-equal Y values, so spans that tie on (band, x) keep the order they
        /// arrived in, and sorting the column-aware list would hand those ties a different
        /// starting sequence than sorting the raw one. These spans also carry no per-glyph
        /// x-origins, because the stamp that produces them belongs to `postprocess_spans`
        /// and the TopToBottom path never runs it.
        /// </remarks>
        public List<OxTextSpan> HierarchySpans = new();

        /// <summary>Whether every span list has the order of the structure tree, as a tagged right-to-left page does.</summary>
        public bool InTreeOrder;

        /// <summary><see cref="HierarchySpans"/> with raised and lowered text on its own baseline.</summary>
        public List<OxTextSpan> PreservedScriptSpans = new();

        /// <summary>
        /// The page in the order plain text reads it (Rust `structured_path_page_spans`), or null where
        /// <see cref="Text"/> already has it: a right-to-left page with a structure tree.
        /// </summary>
        public List<OxTextSpan>? TextFlow;

        /// <summary>The drawn baselines of the scripts <see cref="Text"/> holds on their base's line.</summary>
        public Dictionary<(float X, float Y, float Size), float> ScriptBaselines = new();
    }

    /// <summary>
    /// One page's spans and glyphs, ordered as `ReadingOrder::ColumnAware` leaves them —
    /// the shape `extract_page_text_with_options` returns.
    /// </summary>
    public static OxPageText ExtractPageText(PdfDocument doc, int pageIndex) =>
        ExtractPage(doc, pageIndex).Text;

    /// <summary>Both span pipelines for one page, from a single content-stream pass.</summary>
    public static OxPage ExtractPage(PdfDocument doc, int pageIndex)
    {
        Cancel.ThrowIfRequested();
        var page = pageIndex >= 0 && pageIndex < doc.PageCount ? doc.Pages[pageIndex] : null;
        var (llx, lly, urx, ury) = doc.GetPageMediaBox(pageIndex);
        var result = new OxPage { Text = new OxPageText { PageWidth = (float)(urx - llx), PageHeight = (float)(ury - lly) } };
        if (page is null) return result;

        // Both passes ask for the painted regions, and only a page with white text reads them.
        List<OxRect>? regions = null;
        bool regionsRead = false;
        Func<List<OxRect>?>? painted = doc.KeepWhiteText ? null : () =>
        {
            if (!regionsRead) regions = ReadPaintedRegions(doc, pageIndex, page);
            regionsRead = true;
            return regions;
        };

        var (spans, mcWins, placedPdfKeep, preserved) = ExtractSpans(doc, pageIndex, page, painted, result.ScriptBaselines);
        doc.NativeText[pageIndex] = TextCoverage(spans, (float)llx, (float)lly, (float)urx, (float)ury);
        if (spans.Count == 0) return result;
        doc.MappingCounts[pageIndex] = PdfPageFacts.MappingCounts(spans);

        var chars = ExtractChars(doc, pageIndex, page, painted, placedPdfKeep);

        // The word path works from its own copies: `postprocess_spans` rewrites text and
        // geometry in place, and the text path must not see either.
        var wordSpans = new List<OxTextSpan>(spans.Count);
        foreach (var s in spans) wordSpans.Add(s.Clone());
        wordSpans = OxSpanPostprocess.Run(doc, pageIndex, wordSpans, chars);
        result.WordSpans = OxPageOrder.PageReadingOrder(
            wordSpans,
            OxCharXOffsets.GetPageRotation(doc, pageIndex),
            ((float)llx, (float)lly, (float)urx, (float)ury),
            OxStructureOrder.McidOrderForPage(doc, pageIndex));

        // The hierarchy path takes its copies BEFORE the stamp below. `stamp_char_x_offsets`
        // lives inside `postprocess_spans`, which the `ReadingOrder::TopToBottom` path never
        // runs, so upstream's hierarchy spans carry no per-glyph origins at all and the
        // inline-script rejoin measures character positions from the advance widths instead.
        var hierarchySpans = new List<OxTextSpan>(spans.Count);
        foreach (var s in spans) hierarchySpans.Add(s.Clone());
        OxPageBounds.DropOutside(doc, pageIndex, hierarchySpans);
        OxPageBounds.DropBaselinesOutside(doc, pageIndex, hierarchySpans);
        OxSpanCompare.SortSpansByVisualRows(hierarchySpans);
        OxActualText.ApplyToSpans(doc, pageIndex, hierarchySpans, mcWins);
        result.HierarchySpans = hierarchySpans;

        OxPageBounds.DropOutside(doc, pageIndex, preserved);
        OxPageBounds.DropBaselinesOutside(doc, pageIndex, preserved);
        OxActualText.ApplyToSpans(doc, pageIndex, preserved, mcWins);
        result.PreservedScriptSpans = preserved;

        // Stamp the char extractor's own per-glyph x-origins onto the finished spans, so
        // everything that decomposes a span through `to_chars` sees spec-aligned positions
        // rather than a prefix-sum of nominal widths. Runs last, on the post-processed
        // spans, so the alignment sees the same text the consumers do.
        OxCharXOffsets.Stamp(doc, pageIndex, spans, chars);

        OxPageBounds.DropOutside(doc, pageIndex, spans);
        OxPageBounds.DropBaselinesOutside(doc, pageIndex, spans);
        result.Text.Spans = OxReadingOrder.OrderSpansColumnAware(spans);
        OxKeyValueRows.Reorder(result.Text.Spans);

        // Struct-tree-scope /ActualText (§14.9.4) is applied last, on the ordered list, the
        // way `extract_spans_filtered_with_reading_order` closes. The word path does not get
        // it: `postprocess_spans` never calls the applier.
        OxActualText.ApplyToSpans(doc, pageIndex, result.Text.Spans, mcWins);

        // A tagged right-to-left page is read in the order its structure tree gives
        // (Rust `prefer_tagged_rtl_structure_order`).
        var mcidOrder = result.Text.Spans.Exists(s => OxWordExtraction.LooksRtl(s.Text))
            ? OxStructureOrder.McidOrderForPage(doc, pageIndex)
            : null;
        if (mcidOrder is { Count: > 0 })
        {
            List<OxTextSpan> InTreeOrder(List<OxTextSpan> page) => OxPageOrder.PageReadingOrder(
                page, OxCharXOffsets.GetPageRotation(doc, pageIndex),
                ((float)llx, (float)lly, (float)urx, (float)ury), mcidOrder);
            result.Text.Spans = InTreeOrder(result.Text.Spans);
            result.HierarchySpans = InTreeOrder(hierarchySpans);
            result.PreservedScriptSpans = InTreeOrder(preserved);
            OxRtlOrder.KeepWordBoundaries(result.HierarchySpans);
            OxRtlOrder.KeepWordBoundaries(result.PreservedScriptSpans);
            result.InTreeOrder = true;
        }
        else
        {
            result.TextFlow = new List<OxTextSpan>(hierarchySpans);
            OxTextFlowOrder.Order(result.TextFlow, result.Text.PageWidth, result.Text.PageHeight);
        }

        // `PageText.chars` is left empty: the per-glyph list is consumed by the stamp above
        // and nothing downstream asks for it whole.
        return result;
    }

    private static (int Glyphs, float AreaRatio) TextCoverage(
        List<OxTextSpan> spans, float llx, float lly, float urx, float ury)
    {
        float left = MathF.Min(llx, urx), right = MathF.Max(llx, urx), bottom = MathF.Min(lly, ury), top = MathF.Max(lly, ury);
        int glyphs = 0;
        float area = 0.0f;
        foreach (var span in spans)
        {
            if (span.ArtifactType is not null || span.Text.Length == 0) continue;
            glyphs += span.Text.EnumerateRunes().Count();
            float width = MathF.Min(span.Bbox.X + span.Bbox.Width, right) - MathF.Max(span.Bbox.X, left);
            float height = MathF.Min(span.Bbox.Y + span.Bbox.Height, top) - MathF.Max(span.Bbox.Y, bottom);
            if (width > 0.0f && height > 0.0f) area += width * height;
        }
        return (glyphs, Math.Clamp(area / MathF.Max((right - left) * (top - bottom), 1.0f), 0.0f, 1.0f));
    }

    /// <summary>
    /// One page's glyphs, in the order `extract_chars_impl` (document.rs:16508) leaves them:
    /// top-to-bottom, then left-to-right.
    /// </summary>
    private static List<OxTextChar> ExtractChars(
        PdfDocument doc, int pageIndex, PdfDict page, Func<List<OxRect>?>? painted, bool placedPdfKeep)
    {
        var prepared = NewPageExtractor(doc, pageIndex, page, painted);
        if (prepared is null) return new List<OxTextChar>();
        prepared.Value.Extractor.PlacedPdfKeep = placedPdfKeep;

        List<OxTextChar> chars;
        try { chars = prepared.Value.Extractor.ExtractOwned(prepared.Value.Content); }
        catch (Exception) when (Cancel.NotCancelling) { return new List<OxTextChar>(); }

        OxSpanCompare.SortStable(chars, (a, b) =>
        {
            int yCmp = OxSpanCompare.SafeFloatCmp(b.Bbox.Y, a.Bbox.Y);
            return yCmp != 0 ? yCmp : OxSpanCompare.SafeFloatCmp(a.Bbox.X, b.Bbox.X);
        });
        return chars;
    }

    /// <summary>
    /// Raw spans for one page, before reading order, with the MCIDs whose in-stream
    /// `BDC /ActualText` the extractor already applied — `take_mc_actualtext_mcids`, which
    /// upstream stashes on the document for the struct-tree applier to defer to.
    /// </summary>
    private static (List<OxTextSpan> Spans, HashSet<int> McWins, bool PlacedPdfKeep, List<OxTextSpan> Preserved) ExtractSpans(
        PdfDocument doc, int pageIndex, PdfDict page, Func<List<OxRect>?>? painted,
        Dictionary<(float X, float Y, float Size), float> scriptBaselines)
    {
        var prepared = NewPageExtractor(doc, pageIndex, page, painted);
        if (prepared is null) return (new List<OxTextSpan>(), new HashSet<int>(), false, new List<OxTextSpan>());

        try
        {
            var spans = prepared.Value.Extractor.ExtractTextSpans(prepared.Value.Content);
            if (prepared.Value.Extractor.DroppedWhiteSpans is > 0 and var dropped) doc.DroppedWhiteText[pageIndex] = dropped;
            foreach (var (script, y) in prepared.Value.Extractor.RawScriptBaselines) scriptBaselines[script] = y;
            return (spans, prepared.Value.Extractor.TakeMcActualTextMcids(), prepared.Value.Extractor.PlacedPdfKeep,
                prepared.Value.Extractor.PreservedScriptSpans);
        }
        catch (Exception) when (Cancel.NotCancelling) { return (new List<OxTextSpan>(), new HashSet<int>(), false, new List<OxTextSpan>()); }
    }

    private static List<OxRect>? ReadPaintedRegions(PdfDocument doc, int pageIndex, PdfDict page)
    {
        try { return OxPaintedRegions.Read(doc, doc.GetPageContent(pageIndex), page.Get("Resources")); }
        catch (Exception) when (Cancel.NotCancelling) { return null; }
    }

    /// <summary>
    /// An extractor loaded with the page's fonts, resources and layer exclusions, plus the
    /// page's decoded content stream — everything both extraction passes need before they
    /// diverge. Null when the page cannot carry text at all.
    /// </summary>
    private static (OxTextExtractor Extractor, byte[] Content)? NewPageExtractor(
        PdfDocument doc, int pageIndex, PdfDict page, Func<List<OxRect>?>? painted)
    {
        if (PageCannotHaveText(doc, page)) return null;

        byte[] content;
        try { content = doc.GetPageContent(pageIndex); }
        catch (Exception) when (Cancel.NotCancelling) { return null; }
        if (content.Length == 0 || !OxTextExtractor.MayContainText(content)) return null;

        var extractor = new OxTextExtractor();
        extractor.SetPageIndex(pageIndex);
        extractor.SetExcludedLayers(PdfOptionalContent.DefaultOffOcgs(doc));

        var resources = page.Get("Resources");
        if (resources is not null)
        {
            extractor.SetResources(resources);
            extractor.SetDocument(doc);
            extractor.LoadFontsForResources(extractor, resources);
        }

        extractor.PaintedRegions = painted;

        return (extractor, content);
    }

    /// <summary>One page's glyphs, read again for a table that needs them (`cached_page_chars`).</summary>
    internal static List<OxTextChar> ReadGlyphs(PdfDocument doc, int pageIndex) =>
        ExtractChars(doc, pageIndex, doc.Pages[pageIndex], null, false);

    /// <summary>An extractor of single glyphs with the fonts of a page, to be fed its operators one by one.</summary>
    internal static OxTextExtractor NewGlyphExtractor(PdfDocument doc, int pageIndex, PdfObject resources)
    {
        var extractor = new OxTextExtractor { ExtractSpans = false };
        extractor.SetPageIndex(pageIndex);
        extractor.SetResources(resources);
        extractor.SetDocument(doc);
        extractor.LoadFontsForResources(extractor, resources);
        return extractor;
    }

    /// <summary>
    /// Whether the page definitely cannot produce text, so its content stream need not be
    /// decompressed at all. Conservative: anything unreadable counts as "might have text".
    /// </summary>
    private static bool PageCannotHaveText(PdfDocument doc, PdfDict page)
    {
        if (page.Get("Resources") is not { } resourcesObj) return true;
        var res = Ox.Dict(doc, resourcesObj);
        if (res is null) return false;

        if (Ox.GetDict(doc, res, "Font") is { } fonts && fonts.Map.Count > 0) return false;

        // A Form XObject can carry text of its own, so its presence rules nothing out.
        if (Ox.GetDict(doc, res, "XObject") is { } xobjects)
            foreach (var entry in xobjects.Map.Values)
            {
                var sub = doc.Resolve(entry);
                if (sub is PdfStream st && Ox.GetName(doc, st.Dict, "Subtype") == "Form") return false;
                if (sub.AsDict() is { } d && Ox.GetName(doc, d, "Subtype") == "Form") return false;
            }

        return true;
    }

}
