using System.Text;
using XRay.Content.Types;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// Paragraphs and tables of each page as one document, in reading order.
/// Ported from <c>xberg/src/pdf/structure/assembly.rs</c>: <c>assemble_page_elements_with_tables</c>,
/// <c>continues_list_item</c>, <c>merge_split_line_paragraphs</c>, <c>table_reading_top</c>. The
/// layout regions, captions and images that upstream also places here have no source in this port.
/// </summary>
public static partial class PdfStructure
{
    private static InternalDocument AssembleInternalDocument(
        List<List<PdfParagraph>> pages, List<List<Table>> tablesByPage, PdfTextRepairWitnesses witnesses)
    {
        var builder = new InternalDocumentBuilder("pdf");
        bool hasEmitted = false;
        for (int pageIdx = 0; pageIdx < pages.Count; pageIdx++)
        {
            Cancel.ThrowIfRequested();
            var paragraphs = MergeSplitLineParagraphs(pages[pageIdx], witnesses);
            var pageTables = pageIdx < tablesByPage.Count
                ? tablesByPage[pageIdx].Where(t => t.Markdown.Trim().Length > 0).ToList()
                : new List<Table>();
            bool pageHasContent = paragraphs.Count > 0 || pageTables.Count > 0;
            if (pageHasContent && hasEmitted) builder.PushPageBreak();
            AssemblePage(builder, paragraphs, pageTables, (uint)(pageIdx + 1), witnesses);
            if (pageHasContent) hasEmitted = true;
        }
        return builder.Build();
    }

    /// <summary>
    /// Emit a page's paragraphs with its tables between them, each table at the reading-order
    /// boundary its top edge falls on. A paragraph that repeats a table is left to the table.
    /// </summary>
    private static void AssemblePage(
        InternalDocumentBuilder builder, List<PdfParagraph> paragraphs, List<Table> tables, uint page,
        PdfTextRepairWitnesses witnesses)
    {
        // Turned text is read in its own frame, where the page's y orders nothing: there both the
        // tables and the paragraphs are compared in that frame.
        float? turned = tables.Count > 0 ? MajorityRotation(paragraphs.SelectMany(p => p.Lines).SelectMany(l => l.Segments)) : null;
        if (tables.Count > 0)
        {
            var tokens = tables.Select(t => new PdfTableCoverage.Tokens(t)).ToList();
            paragraphs = paragraphs.FindAll(para =>
            {
                if (para.BlockBbox is null) return true;
                string text = GetText(para, witnesses);
                return !tokens.Any(t => t.CoversAndCarries(
                    para, text, line => JoinLineTextsPlain(new List<PdfLine> { line }, witnesses)));
            });
        }

        var positioned = new List<(float Top, BoundingBox Box, Table Table)>();
        var unpositioned = new List<Table>();
        foreach (var table in tables)
        {
            var box = table.BoundingBox is { } own ? turned is { } degrees ? TurnBox(own, -degrees) : own : null;
            if (box is not null && float.IsFinite((float)box.Y1)) positioned.Add(((float)box.Y1, box, table));
            else unpositioned.Add(table);
        }
        var tablesAtSlot = new List<Table>[paragraphs.Count + 1];
        for (int i = 0; i <= paragraphs.Count; i++) tablesAtSlot[i] = new List<Table>();
        // Tables nested in one table's upper half share its reading top; their own tops order them.
        foreach (var (top, _, table) in positioned
                     .OrderByDescending(t => TableReadingTop(t.Box, t.Top, positioned)).ThenByDescending(t => t.Top))
        {
            int slot = turned is not null
                ? TurnedInsertionSlot(paragraphs, top)
                : TableInsertionSlot(paragraphs, table, top);
            tablesAtSlot[slot].Add(table);
        }

        bool inList = false;
        PdfParagraph? item = null, tail = null;
        uint? openItem = null;
        for (int slot = 0; slot <= paragraphs.Count; slot++)
        {
            foreach (var table in tablesAtSlot[slot])
            {
                if (inList) { builder.EndList(); inList = false; }
                PushTableElement(builder, table, page);
            }
            if (slot == paragraphs.Count) break;

            var para = paragraphs[slot];
            bool continues = inList && item is not null && tail is not null
                && ContinuesListItem(item, tail, para, witnesses);
            // A mark without a word (a rule of dashes) does not end the list it stands in.
            bool wordless = !para.IsCodeBlock && !para.IsFormula && para.HeadingLevel is null
                && !GetText(para, witnesses).Any(char.IsLetterOrDigit);
            if (para.IsListItem && !inList) { builder.PushList(ListItemIsOrdered(para)); inList = true; }
            else if (!para.IsListItem && inList && !continues && !wordless) { builder.EndList(); inList = false; }

            if (para.IsListItem) { item = para; tail = para; }
            else if (inList && continues) tail = para;
            else if (!inList) { item = null; tail = null; openItem = null; }

            if (continues && openItem is { } open && !para.IsFormula && !para.IsBold)
            {
                var runs = new ParagraphRuns(para);
                if (!runs.HasScripts)
                {
                    var (text, annotations) = para.Lines.Count > 0
                        ? ExtractTextAndAnnotations(runs, witnesses)
                        : (GetText(para, witnesses), new List<TextAnnotation>());
                    if (annotations.Count == 0 && !PdfMathSentinels.In(text))
                    {
                        AppendContinuation(builder, open, text, witnesses);
                        continue;
                    }
                }
            }
            uint element = PushParagraphElement(builder, para, page, witnesses);
            if (para.IsListItem) openItem = element;
            // What follows a continuation emitted on its own must follow that element.
            else if (continues) openItem = null;
        }
        if (inList) builder.EndList();

        foreach (var table in unpositioned) PushTableElement(builder, table, page);
    }

    private static void PushTableElement(InternalDocumentBuilder builder, Table table, uint page) =>
        builder.PushTable(table, page, table.BoundingBox);

    private static BoundingBox? Bbox(PdfParagraph p) => p.BlockBbox is { } bb
        ? new BoundingBox { X0 = bb.L, Y0 = bb.B, X1 = bb.R, Y1 = bb.T } : null;

    private static string GetText(PdfParagraph para, PdfTextRepairWitnesses witnesses) =>
        para.Text.Length > 0 ? para.Text : JoinLineTextsPlain(para.Lines, witnesses);

    // ── the rest of a list item ─────────────────────────────────────────────────

    /// <summary>Whether a paragraph is the wrapped rest of the list item above it.</summary>
    private static bool ContinuesListItem(
        PdfParagraph item, PdfParagraph tail, PdfParagraph paragraph, PdfTextRepairWitnesses witnesses)
    {
        if (!item.IsListItem || paragraph.IsListItem || paragraph.IsCodeBlock || paragraph.HeadingLevel is not null
            || !InSameTextColumn(tail, paragraph) || !InSameTextColumn(item, paragraph)) return false;
        bool positioned = tail.BlockBbox is not null && paragraph.BlockBbox is not null;
        bool tight = positioned && TightLineGap(tail, paragraph);
        if (positioned && !tight) return false;
        string text = GetText(paragraph, witnesses), tailText = GetText(tail, witnesses).TrimEnd();
        return StartsAContinuation(text) && (tight || !StartsWithBareInteger(text))
            && WordsWithALetter(tailText) >= 4
            && !(tailText.Length > 0 && tailText[^1] is '.' or '!' or '?' or ':' or ';');
    }

    private static int WordsWithALetter(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Count(w => w.Any(char.IsLetter));

    private static bool TightLineGap(PdfParagraph previous, PdfParagraph paragraph) =>
        Math.Abs(previous.BlockBbox!.Value.B - paragraph.BlockBbox!.Value.T)
            <= 1.6f * Math.Max(Math.Max(previous.DominantFontSize, paragraph.DominantFontSize), 1f);

    private static string? FirstGlyphToken(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(t => t.Any(c => char.IsLetter(c) || char.IsAsciiDigit(c)));

    private static bool StartsWithBareInteger(string text) =>
        FirstGlyphToken(text) is { } token && token.All(char.IsAsciiDigit);

    private static bool StartsAContinuation(string text)
    {
        // `100 - pressure` and `100.` are numbered rows, not the rest of the sentence above them.
        // A separator between digits is a decimal point or a thousands mark (`4.3`, `1,000`).
        int at = 0;
        while (at < text.Length && !char.IsLetterOrDigit(text[at])) at++;
        int digits = at;
        while (digits < text.Length && char.IsAsciiDigit(text[digits])) digits++;
        if (digits > at)
        {
            int separator = digits;
            while (separator < text.Length && char.IsWhiteSpace(text[separator])) separator++;
            if (separator < text.Length
                && text[separator] is '-' or '\u2013' or '\u2014' or '\u2212' or '.' or ')' or ':'
                && !(text[separator] == '.' && separator + 1 < text.Length && char.IsAsciiDigit(text[separator + 1])))
                return false;
        }

        if (FirstGlyphToken(text) is not { } first) return false;
        // `4.3 × 10` goes on; `27a.` is the label of a form's field.
        if (char.IsAsciiDigit(first[0])) return !first.SkipWhile(char.IsAsciiDigit).Any(char.IsLetter);
        int letters = 0;
        while (letters < first.Length && char.IsLetter(first[letters])) letters++;
        if (letters == 0 || !char.IsLower(first[0])) return false;
        return letters >= 2
            || (letters < first.Length && (char.IsAsciiDigit(first[letters]) || first[letters] is '<' or '$' or '^' or '_'));
    }

    private static float? TextLeft(PdfParagraph paragraph)
    {
        float? left = null;
        foreach (var line in paragraph.Lines)
            foreach (var segment in line.Segments)
                if (segment.Text.Any(char.IsLetterOrDigit)) left = Math.Min(left ?? segment.X, segment.X);
        return left;
    }

    private static bool InSameTextColumn(PdfParagraph previous, PdfParagraph paragraph)
    {
        if (TextLeft(previous) is not { } above || TextLeft(paragraph) is not { } left) return true;
        // An item's marker is left of its text, so its rest may start a little to either side.
        float font = Math.Max(Math.Max(previous.DominantFontSize, paragraph.DominantFontSize), 1f);
        return left >= above - 4f * font && left <= above + 8f * font;
    }

    /// <summary>Rust <c>append_continuation</c> (<c>types/internal_builder.rs</c>).</summary>
    private static void AppendContinuation(
        InternalDocumentBuilder builder, uint index, string text, PdfTextRepairWitnesses witnesses)
    {
        string rest = text.TrimStart();
        if (rest.Length == 0) return;
        string before = builder.ElementText(index);
        switch (PdfWrapHyphen.Classify(before.TrimEnd(), rest, witnesses))
        {
            case WrapHyphen.Weld:
                before = before.TrimEnd()[..^1];
                var annotations = builder.ElementAnnotations(index);
                foreach (var annotation in annotations) annotation.End = Math.Min(annotation.End, (uint)Utf8Len(before));
                annotations.RemoveAll(a => a.Start >= a.End);
                break;
            case WrapHyphen.KeepHyphen:
                break;
            default:
                if (before.Length > 0 && !char.IsWhiteSpace(before[^1])) before += " ";
                break;
        }
        builder.SetText(index, before + rest);
    }

    // ── paragraphs one word runs across ─────────────────────────────────────────

    private static List<PdfParagraph> MergeSplitLineParagraphs(
        List<PdfParagraph> paragraphs, PdfTextRepairWitnesses witnesses)
    {
        var merged = new List<PdfParagraph>(paragraphs.Count);
        foreach (var paragraph in paragraphs)
        {
            if (merged.Count == 0 || !JoinWithoutSpace(merged[^1], paragraph, witnesses))
            {
                merged.Add(paragraph);
                continue;
            }
            var previous = merged[^1];
            previous.Lines.AddRange(paragraph.Lines);
            previous.BlockBbox = previous.BlockBbox is { } a && paragraph.BlockBbox is { } b
                ? (Math.Min(a.L, b.L), Math.Min(a.B, b.B), Math.Max(a.R, b.R), Math.Max(a.T, b.T))
                : null;
            previous.DominantFontSize = Math.Max(previous.DominantFontSize, paragraph.DominantFontSize);
        }
        return merged;
    }

    private static bool JoinWithoutSpace(PdfParagraph previous, PdfParagraph next, PdfTextRepairWitnesses witnesses)
    {
        static bool Plain(PdfParagraph p) => p.Text.Length == 0 && p.HeadingLevel is null && !p.IsListItem
            && !p.IsCodeBlock && !p.IsFormula && !p.IsPageFurniture;
        if (!Plain(previous) || !Plain(next)) return false;
        var last = previous.Lines.SelectMany(l => l.Segments).LastOrDefault(s => s.Text.Trim().Length > 0);
        var first = next.Lines.SelectMany(l => l.Segments).FirstOrDefault(s => s.Text.Trim().Length > 0);
        if (last is null || first is null) return false;
        string lastWord = last.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[^1];
        string firstWord = first.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[0];
        if (ClassifyLineBreakHyphen(lastWord, firstWord, last, first, witnesses) != WrapHyphen.NotApplicable) return true;
        return (!PdfSegmentSpacing.HasBoundarySpace(last, first)
                && (PdfScriptRun.IsScriptRunOf(last, first) || PdfScripts.IsEdgePlaced(last, first)))
            || !PdfSegmentSpacing.SegmentsNeedSpace(last, lastWord, first, firstWord);
    }

    // ── where a table goes ──────────────────────────────────────────────────────

    /// <summary>The rotation more than half of the runs share, or null when they are mostly upright.</summary>
    internal static float? MajorityRotation(IEnumerable<SegmentData> segments)
    {
        int total = 0;
        var turned = new Dictionary<float, int>();
        foreach (var segment in segments)
        {
            total++;
            if (!segment.IsUnrotated)
                turned[segment.RotationDegrees] = turned.GetValueOrDefault(segment.RotationDegrees) + 1;
        }
        foreach (var (degrees, count) in turned) if (count * 2 > total) return degrees;
        return null;
    }

    /// <summary>A box of an upright frame on the page that is turned by <paramref name="degrees"/>.</summary>
    internal static (float L, float B, float R, float T) TurnRect((float L, float B, float R, float T) box, float degrees)
    {
        float radians = degrees * MathF.PI / 180f, sin = MathF.Sin(radians), cos = MathF.Cos(radians);
        float left = float.MaxValue, bottom = float.MaxValue, right = float.MinValue, top = float.MinValue;
        foreach (var (x, y) in new[] { (box.L, box.B), (box.R, box.B), (box.L, box.T), (box.R, box.T) })
        {
            float px = x * cos - y * sin, py = x * sin + y * cos;
            (left, right) = (Math.Min(left, px), Math.Max(right, px));
            (bottom, top) = (Math.Min(bottom, py), Math.Max(top, py));
        }
        return (left, bottom, right, top);
    }

    internal static BoundingBox TurnBox(BoundingBox box, float degrees)
    {
        var turned = TurnRect(((float)box.X0, (float)box.Y0, (float)box.X1, (float)box.Y1), degrees);
        return new BoundingBox { X0 = turned.L, Y0 = turned.B, X1 = turned.R, Y1 = turned.T };
    }

    /// <summary>A table inside the upper half of a larger one is read before it.</summary>
    private static float TableReadingTop(
        BoundingBox inner, float top, List<(float Top, BoundingBox Box, Table Table)> tables)
    {
        static double Area(BoundingBox b) => (b.X1 - b.X0) * (b.Y1 - b.Y0);
        foreach (var (outerTop, outer, _) in tables)
            if (outer.X0 <= inner.X0 && inner.X1 <= outer.X1 && outer.Y0 <= inner.Y0 && inner.Y1 <= outer.Y1
                && Area(inner) < Area(outer) && inner.Y0 + inner.Y1 > outer.Y0 + outer.Y1)
                top = Math.Max(top, MathF.BitIncrement(outerTop));
        return top;
    }

    private static int TurnedInsertionSlot(List<PdfParagraph> paragraphs, float top)
    {
        int slot = paragraphs.FindIndex(p => p.Lines.Count > 0 && p.Lines[0].Segments.Count > 0
            && p.Lines[0].Segments[0].UprightOrigin().Cross < top);
        return slot < 0 ? paragraphs.Count : slot;
    }

    /// <summary>
    /// The reading-order boundary a table belongs at: the first paragraph that starts below it.
    /// When every paragraph has horizontal geometry and the table overlaps only some of them,
    /// those identify the table's column and the others are ignored.
    /// </summary>
    private static int TableInsertionSlot(List<PdfParagraph> paragraphs, Table table, float tableY)
    {
        var box = table.BoundingBox!;
        float left = (float)box.X0, right = (float)box.X1;
        int first = -1, last = -1, firstOfColumn = -1;
        bool measured = true, outside = false;
        for (int slot = 0; slot < paragraphs.Count; slot++)
        {
            bool below = AnchorAgainstTable(paragraphs[slot], tableY, left, right) is { } anchor && anchor < tableY;
            if (below && first < 0) first = slot;
            if (ParagraphHorizontalBounds(paragraphs[slot]) is not { } bounds) { measured = false; continue; }
            if (!HorizontalRangesOverlap(left, right, bounds.Left, bounds.Right)) { outside = true; continue; }
            last = slot;
            if (below && firstOfColumn < 0) firstOfColumn = slot;
        }
        if (!measured || last < 0 || !outside) return first < 0 ? paragraphs.Count : first;
        return firstOfColumn < 0 ? last + 1 : firstOfColumn;
    }

    /// <summary>
    /// The height a paragraph is compared at: its top, or its first line where its box reaches over
    /// the table's top although that line stands well below it (a drop cap or a tall neighbour).
    /// </summary>
    private static float? AnchorAgainstTable(PdfParagraph paragraph, float tableY, float tableLeft, float tableRight)
    {
        const float RowAboveEm = 1.5f;
        if (ParagraphVerticalAnchor(paragraph) is not { } anchor) return null;
        if (paragraph.BlockBbox is not { } box || !(box.B < tableY && box.T >= tableY)
            || paragraph.Lines.Count == 0 || paragraph.Lines[0].Segments.Count == 0) return anchor;
        var line = paragraph.Lines[0];
        float left = line.Segments.Min(s => s.X), right = line.Segments.Max(s => s.X + s.Width);
        float top = line.Segments.Max(s => s.Y + s.Height);
        return float.IsFinite(line.BaselineY) && line.BaselineY < tableY - line.DominantFontSize * RowAboveEm
            && top <= tableY && HorizontalRangesOverlap(left, right, tableLeft, tableRight)
                ? line.BaselineY
                : anchor;
    }

    private static (float Left, float Right)? ParagraphHorizontalBounds(PdfParagraph paragraph)
    {
        if (paragraph.BlockBbox is { } bb && float.IsFinite(bb.L) && float.IsFinite(bb.R) && bb.R > bb.L)
            return (bb.L, bb.R);

        float left = float.PositiveInfinity, right = float.NegativeInfinity;
        foreach (var line in paragraph.Lines)
            foreach (var segment in line.Segments)
            {
                left = Math.Min(left, segment.X);
                right = Math.Max(right, segment.X + segment.Width);
            }
        return float.IsFinite(left) && float.IsFinite(right) && right > left ? (left, right) : null;
    }

    private static float? ParagraphVerticalAnchor(PdfParagraph paragraph)
    {
        float? anchor = paragraph.BlockBbox is { } bb ? bb.T
            : paragraph.Lines.Count > 0 ? paragraph.Lines[0].BaselineY : null;
        return anchor is { } value && float.IsFinite(value) ? value : null;
    }

    private static bool HorizontalRangesOverlap(float firstLeft, float firstRight, float secondLeft, float secondRight) =>
        float.IsFinite(firstLeft) && float.IsFinite(firstRight) && firstRight > firstLeft
        && firstLeft < secondRight && firstRight > secondLeft;
}
