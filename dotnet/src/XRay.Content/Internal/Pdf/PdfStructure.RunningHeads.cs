using System.Text;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// Running heads and feet: lines at the top or bottom of the page that repeat through a document.
/// Ported from <c>xberg/src/pdf/structure/pipeline.rs</c> (<c>PageBandFrame</c>,
/// <c>classify_running_margin_regions</c>) and <c>classify.rs</c>
/// (<c>mark_cross_page_repeating_text</c>, <c>mark_cross_page_repeating_short_text</c>).
/// </summary>
public static partial class PdfStructure
{
    private const float RUNNING_MARGIN_BAND_FRACTION = 0.10f;
    private const int RUNNING_MARGIN_MIN_PAGES = 3;
    private const int RUNNING_MARGIN_BODY_CHARS = 80;
    private const int RUNNING_MARGIN_MAX_WORDS = 20;
    private const int MIN_MASKED_MARGIN_KEY_LETTERS = 8;
    private const string PAGE_COUNTER_MASK = "page#of#";

    /// <summary>The visible top and bottom of a page; its bands are a tenth of it each.</summary>
    internal readonly record struct PageBandFrame(float Top, float Bottom)
    {
        public float TopBandEdge => Top - (Top - Bottom) * RUNNING_MARGIN_BAND_FRACTION;
        public float BottomBandEdge => Bottom + (Top - Bottom) * RUNNING_MARGIN_BAND_FRACTION;
    }

    private static bool ReadsVertically(PdfParagraph para)
    {
        bool any = false;
        foreach (var line in para.Lines)
            foreach (var segment in line.Segments)
            {
                if (string.IsNullOrWhiteSpace(segment.Text)) continue;
                any = true;
                if (!PdfArxivStamp.ReadsUpOrDown(segment.RotationDegrees)) return false;
            }
        return any;
    }

    /// <summary>True in the top band, false in the bottom one, null between them.</summary>
    private static bool? RunningMarginBand(PdfParagraph paragraph, PageBandFrame frame)
    {
        if (FiniteParagraphBbox(paragraph) is not { } box) return null;
        return box.B >= frame.TopBandEdge ? true : box.T <= frame.BottomBandEdge ? false : null;
    }

    private static (string Text, bool Header)? RunningMarginKey(PdfParagraph paragraph, PageBandFrame frame)
    {
        if ((paragraph.HeadingLevel is not null && !IsLetterlessSectionLabel(ParagraphTextRaw(paragraph).Trim()))
            || paragraph.IsListItem || paragraph.IsFormula || paragraph.IsCodeBlock
            || paragraph.Lines.Count != 1 || ReadsVertically(paragraph)
            || paragraph.WordCount > RUNNING_MARGIN_MAX_WORDS
            || RunningMarginBand(paragraph, frame) is not { } header)
            return null;
        string text = ParagraphTextCollapsed(paragraph);
        return text.Length == 0 ? null : (MaskDigits(text, out _), header);
    }

    private static string MaskDigits(string text, out int others)
    {
        var key = new StringBuilder(text.Length);
        others = 0;
        bool inDigits = false;
        foreach (char c in text)
        {
            if (char.IsAsciiDigit(c))
            {
                if (!inDigits) key.Append('#');
                inDigits = true;
                continue;
            }
            inDigits = false;
            others++;
            key.Append(c);
        }
        return key.ToString();
    }

    /// <summary>
    /// A short line in the margin of every page that carries body text, and of at least half the
    /// pages with any, is a running head or foot — on the first page as well, whatever number it
    /// carries.
    /// </summary>
    private static void ClassifyRunningMarginRegions(List<List<PdfParagraph>> pages, PageBandFrame[] frames)
    {
        if (pages.Count < RUNNING_MARGIN_MIN_PAGES) return;
        var occurrences = new Dictionary<(string, bool), int>();
        var textPageOccurrences = new Dictionary<(string, bool), int>();
        int bodyPages = 0, textPages = 0;
        var labelPages = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < pages.Count; i++)
        {
            Cancel.ThrowIfRequested();
            var frame = frames[i];
            var keys = new HashSet<(string, bool)>();
            var carriers = new HashSet<(string, bool)>();
            var labels = new HashSet<string>(StringComparer.Ordinal);
            int bodyChars = 0;
            bool hasText = false;
            foreach (var paragraph in pages[i])
            {
                int characters = ParagraphAlphanumLen(paragraph);
                hasText |= characters > 0;
                var band = RunningMarginBand(paragraph, frame);
                if (band is null && FiniteParagraphBbox(paragraph) is not null) bodyChars += characters;
                if (RunningMarginKey(paragraph, frame) is { } key) { keys.Add(key); carriers.Add(key); }
                if (IsHeadSectionLabel(paragraph, band)) labels.Add(ParagraphTextCollapsed(paragraph));
                if (paragraph.Lines.Count > 1 && ReachesMarginBand(paragraph, frame))
                    foreach (var line in new[] { paragraph.Lines[0], paragraph.Lines[^1] })
                        if (RunningMarginKey(EdgeLineParagraph(paragraph, line), frame) is { } carried)
                            carriers.Add(carried);
            }
            foreach (string label in labels) labelPages[label] = labelPages.GetValueOrDefault(label) + 1;
            if (hasText)
            {
                textPages++;
                foreach (var key in carriers) textPageOccurrences[key] = textPageOccurrences.GetValueOrDefault(key) + 1;
            }
            if (bodyChars >= RUNNING_MARGIN_BODY_CHARS)
            {
                bodyPages++;
                foreach (var key in keys) occurrences[key] = occurrences.GetValueOrDefault(key) + 1;
            }
        }
        if (bodyPages < RUNNING_MARGIN_MIN_PAGES) return;

        for (int i = 0; i < pages.Count; i++)
        {
            var frame = frames[i];
            var running = new List<PdfParagraph>();
            foreach (var paragraph in pages[i])
                if (RunningMarginKey(paragraph, frame) is { } key
                    && occurrences.GetValueOrDefault(key) == bodyPages
                    && textPageOccurrences.GetValueOrDefault(key) * 2 >= textPages
                    && !IsSectionTitleOfPage(paragraph, pages[i], frame, labelPages))
                    running.Add(paragraph);
            foreach (var paragraph in running)
            {
                paragraph.HeadingLevel = null;
                paragraph.IsPageFurniture = true;
            }
        }
    }

    private static bool ReachesMarginBand(PdfParagraph paragraph, PageBandFrame frame) =>
        FiniteParagraphBbox(paragraph) is { } box
        && (box.T >= frame.TopBandEdge || box.B <= frame.BottomBandEdge);

    private static PdfParagraph EdgeLineParagraph(PdfParagraph paragraph, PdfLine line)
    {
        var lines = new List<PdfLine> { line };
        return new PdfParagraph
        {
            Text = "",
            Lines = lines,
            DominantFontSize = paragraph.DominantFontSize,
            HeadingLevel = paragraph.HeadingLevel,
            IsBold = paragraph.IsBold,
            IsListItem = paragraph.IsListItem,
            IsCodeBlock = paragraph.IsCodeBlock,
            IsFormula = paragraph.IsFormula,
            IsPageFurniture = paragraph.IsPageFurniture,
            WordCount = ComputeWordCount("", lines),
        };
    }

    private static bool IsHeadSectionLabel(PdfParagraph paragraph, bool? band) =>
        band == true && paragraph.HeadingLevel is not null
        && IsLetterlessSectionLabel(ParagraphTextRaw(paragraph).Trim());

    /// <summary>`§ 12.3` at the head of one page only, and nowhere in its body, titles the page.</summary>
    private static bool IsSectionTitleOfPage(
        PdfParagraph paragraph, List<PdfParagraph> page, PageBandFrame frame, Dictionary<string, int> labelPages)
    {
        if (!IsHeadSectionLabel(paragraph, RunningMarginBand(paragraph, frame))) return false;
        string label = ParagraphTextCollapsed(paragraph);
        return labelPages.GetValueOrDefault(label) <= 1
            && !page.Exists(p => FiniteParagraphBbox(p) is not null && RunningMarginBand(p, frame) is null
                && ParagraphTextCollapsed(p) == label);
    }

    // ── the same words on most pages ────────────────────────────────────────────

    /// <summary>
    /// The forms under which a margin line counts as the same line on another page: its letters
    /// and digits, its words in any order (a head that swaps sides on even pages), and, when it
    /// has enough letters, with its numbers masked.
    /// </summary>
    private static List<string> MarginTextKeys(string normalized)
    {
        string alphanumeric = string.Concat(normalized.Where(char.IsLetterOrDigit));
        if (alphanumeric.Length == 0) return new();
        var words = Words(normalized).Select(w => string.Concat(w.Where(char.IsLetterOrDigit)))
            .Where(w => w.Length > 0).ToArray();
        Array.Sort(words, StringComparer.Ordinal);
        var keys = new List<string> { alphanumeric, "words|" + string.Join(" ", words) };
        string masked = MaskDigits(alphanumeric, out int letters);
        if (letters >= MIN_MASKED_MARGIN_KEY_LETTERS)
        {
            masked = "masked|" + masked.Trim('#');
            string withoutCounter = masked.Replace(PAGE_COUNTER_MASK, "", StringComparison.Ordinal);
            if (withoutCounter != masked) keys.Add(withoutCounter);
            keys.Add(masked);
        }
        return keys;
    }

    private static bool IsMarginCandidate(PdfParagraph para, PageBandFrame frame) =>
        !para.IsPageFurniture && para.BlockBbox is { } box
        && (box.T > frame.TopBandEdge || box.B < frame.BottomBandEdge)
        && !ReadsVertically(para);

    private static string NormalizedText(PdfParagraph para) => ParagraphPlainText(para).Trim().ToLowerInvariant();

    private static void MarkCrossPageRepeatingText(List<List<PdfParagraph>> allPages, PageBandFrame[] frames)
    {
        if (allPages.Count < 4) return;
        MarkRepeating(allPages, count => count > allPages.Count / 2,
            (para, page) => IsMarginCandidate(para, frames[page]) ? MarginTextKeys(NormalizedText(para)) : new());
    }

    /// <summary>
    /// Short text on most pages that has no position on the page. Positioned text is the margin
    /// test's; repeated form fields in the body of a page are content.
    /// </summary>
    private static void MarkCrossPageRepeatingShortText(List<List<PdfParagraph>> allPages)
    {
        const int MaxWords = 20;
        if (allPages.Count < 5) return;
        int threshold = (int)Math.Ceiling(allPages.Count * 0.7);
        MarkRepeating(allPages, count => count >= threshold, (para, _) =>
        {
            if (para.IsPageFurniture || para.BlockBbox is not null) return new();
            string text = NormalizedText(para);
            if (WordCount(text) > MaxWords) return new();
            string key = string.Concat(text.Where(char.IsLetterOrDigit));
            return key.Length == 0 ? new() : new List<string> { key };
        });
    }

    /// <summary>Marks every paragraph with a key on enough pages, except on the page the key was
    /// first seen on.</summary>
    private static void MarkRepeating(
        List<List<PdfParagraph>> allPages, Func<int, bool> repeats, Func<PdfParagraph, int, List<string>> keysOf)
    {
        var pageCount = new Dictionary<string, (int Pages, int First, int Last)>(StringComparer.Ordinal);
        var keyed = new List<(PdfParagraph Para, int Page, List<string> Keys)>();
        for (int page = 0; page < allPages.Count; page++)
        {
            Cancel.ThrowIfRequested();
            foreach (var para in allPages[page])
            {
                var keys = keysOf(para, page);
                if (keys.Count == 0) continue;
                keyed.Add((para, page, keys));
                foreach (string key in keys)
                    if (!pageCount.TryGetValue(key, out var seen)) pageCount[key] = (1, page, page);
                    else if (seen.Last != page) pageCount[key] = (seen.Pages + 1, seen.First, page);
            }
        }
        foreach (var (para, page, keys) in keyed)
        {
            int earliest = int.MaxValue;
            foreach (string key in keys)
                if (pageCount[key] is var seen && repeats(seen.Pages)) earliest = Math.Min(earliest, seen.First);
            if (earliest == int.MaxValue || earliest == page) continue;
            para.IsPageFurniture = true;
            para.HeadingLevel = null;
        }
    }
}
