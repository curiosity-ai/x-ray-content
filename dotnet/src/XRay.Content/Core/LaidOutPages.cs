using System.Text;
using XRay.Content.Rendering;
using XRay.Content.Types;

namespace XRay.Content.Core;

/// <summary>
/// Puts the elements of a document that flows (Word, RTF, OpenDocument text) on the pages a layout engine gave it,
/// from <see cref="ExtractionConfig.PageTexts"/>.
/// </summary>
/// <remarks>
/// <para>
/// Such a file does not say where its pages break: that depends on fonts and line breaking, which this package does
/// not do. The caller's layout engine knows, and the text it put on each page is enough to find the same places in
/// the element stream, because both are the same document in the same order.
/// </para>
/// <para>
/// The two are aligned word by word, on the words that occur once on both sides and then again between those (patience
/// diff), so words only one side has - an equation, a chart's labels, a running head - displace nothing. A paragraph
/// or a table that crosses a page is cut there; the document's own elements stay whole, only the pages see the pieces.
/// </para>
/// </remarks>
internal static partial class LaidOutPages
{
    /// <summary>One word of an element or of one row of a table.</summary>
    private readonly record struct Word(string Text, int Unit, int Start);

    /// <summary>What a page break can fall into or between: an element's text, or a row of its table.</summary>
    private readonly record struct Unit(int Element, int Row);

    /// <summary>Below this share of words found on a page, the pages are of some other text, and the result says so.</summary>
    private const double MinMatched = 0.5;

    internal static void Assign(InternalDocument doc, IReadOnlyList<string> pageTexts)
    {
        if (pageTexts.Count == 0) return;

        var (units, words) = WordsOf(doc);
        var (pageWords, wordPages) = WordsOf(pageTexts);
        int[] match = Align(words, pageWords);

        var pageOfWord = new int[words.Count];
        int matched = 0;
        for (int i = 0; i < match.Length; i++)
        {
            pageOfWord[i] = match[i] < 0 ? -1 : wordPages[match[i]];
            if (match[i] >= 0) matched++;
        }
        DropStrayMatches(words, match, pageOfWord);

        if (words.Count > 0 && matched < words.Count * MinMatched)
        {
            doc.ProcessingWarnings.Add(new ProcessingWarning
            {
                Source = "page_texts",
                Message = $"Only {matched} of {words.Count} words were found in the given page texts, so page numbers may be wrong",
            });
        }

        doc.PageCount = (uint)pageTexts.Count;
        doc.PrebuiltPages = null;
        doc.RenderPrebuiltPages = false;
        doc.PagedView = new Cutter(doc, units, words, pageOfWord, pageWords, wordPages).Run();
        doc.Metadata.Pages = new PageStructure
        {
            TotalCount = (uint)pageTexts.Count,
            UnitType = PageUnitType.Page,
            Pages = Enumerable.Range(1, pageTexts.Count).Select(n => (object)new PageInfoDto((uint)n)).ToList(),
        };
    }

    // ── words ──────────────────────────────────────────────────────────────────

    private static (List<Unit> Units, List<Word> Words) WordsOf(InternalDocument doc)
    {
        var units = new List<Unit>();
        var words = new List<Word>();
        for (int i = 0; i < doc.Elements.Count; i++)
        {
            Cancel.Every(i, 0xFF);
            var elem = doc.Elements[i];
            if (!IsPlaced(elem)) continue;
            if (elem.Kind.Tag == ElementKindTag.Table && TableOf(doc, elem) is { Cells.Count: > 0 } table)
            {
                for (int row = 0; row < table.Cells.Count; row++)
                {
                    units.Add(new Unit(i, row));
                    foreach (string cell in table.Cells[row]) AddWords(cell, units.Count - 1, words);
                }
                continue;
            }
            units.Add(new Unit(i, -1));
            AddWords(elem.Text, units.Count - 1, words);
        }
        return (units, words);
    }

    private static (List<Word> Words, List<int> Pages) WordsOf(IReadOnlyList<string> pageTexts)
    {
        var words = new List<Word>();
        var pages = new List<int>();
        for (int page = 0; page < pageTexts.Count; page++)
        {
            Cancel.ThrowIfRequested();
            AddWords(pageTexts[page] ?? "", page, words);
            while (pages.Count < words.Count) pages.Add(page);
        }
        return (words, pages);
    }

    /// <summary>
    /// Whether an element is part of the flow the pages cut. A running head is on every page and a note is at the foot
    /// of the page that cites it, so neither is in the order of the body.
    /// </summary>
    private static bool IsPlaced(InternalElement elem) =>
        elem.Layer == ContentLayer.Body && !elem.Kind.IsContainerStart && !elem.Kind.IsContainerEnd
        && elem.Kind.Tag is not (ElementKindTag.FootnoteDefinition or ElementKindTag.CommentDefinition
            or ElementKindTag.FootnoteRef or ElementKindTag.CommentRef or ElementKindTag.PageBreak);

    private static Table? TableOf(InternalDocument doc, InternalElement elem) =>
        elem.Kind.TableIndex < doc.Tables.Count ? doc.Tables[(int)elem.Kind.TableIndex] : null;

    /// <summary>Runs of letters and digits; an ideograph is a word of its own, as nothing separates it from the next.</summary>
    private static void AddWords(string text, int unit, List<Word> words)
    {
        int start = -1;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            bool ideograph = c is >= '\u3040' and <= '\u30FF' or >= '\u3400' and <= '\u9FFF' or >= '\uF900' and <= '\uFAFF';
            if (!ideograph && (char.IsLetterOrDigit(c) || char.IsSurrogate(c)))
            {
                if (start < 0) start = i;
                continue;
            }
            if (start >= 0) words.Add(new Word(text[start..i], unit, start));
            start = -1;
            if (ideograph) words.Add(new Word(text.Substring(i, 1), unit, i));
        }
        if (start >= 0) words.Add(new Word(text[start..], unit, start));
    }

    // ── alignment ──────────────────────────────────────────────────────────────

    /// <summary>For each word of <paramref name="a"/> the index of the same word in <paramref name="b"/>, or -1. Both rise together.</summary>
    private static int[] Align(List<Word> a, List<Word> b, int from = 0, int to = int.MaxValue)
    {
        var match = new int[a.Count];
        Array.Fill(match, -1);
        var pending = new Stack<(int ALo, int AHi, int BLo, int BHi)>();
        pending.Push((0, a.Count, from, Math.Min(to, b.Count)));
        while (pending.TryPop(out var range))
        {
            Cancel.ThrowIfRequested();
            var (aLo, aHi, bLo, bHi) = range;
            while (aLo < aHi && bLo < bHi && a[aLo].Text == b[bLo].Text) match[aLo++] = bLo++;
            while (aLo < aHi && bLo < bHi && a[aHi - 1].Text == b[bHi - 1].Text) match[--aHi] = --bHi;
            if (aLo == aHi || bLo == bHi) continue;

            // A text of few words, a price list or a form, has none that occurs once: three in a row may, and a short
            // stretch is compared in full.
            var anchors = Anchors(a, aLo, aHi, b, bLo, bHi, 1);
            if (anchors.Count == 0) anchors = Anchors(a, aLo, aHi, b, bLo, bHi, 3);
            if (anchors.Count == 0)
            {
                if ((long)(aHi - aLo) * (bHi - bLo) <= MaxCompared) Compare(a, aLo, aHi, b, bLo, bHi, match);
                continue;
            }
            foreach (var (i, j) in anchors)
            {
                match[i] = j;
                pending.Push((aLo, i, bLo, j));
                (aLo, bLo) = (i + 1, j + 1);
            }
            pending.Push((aLo, aHi, bLo, bHi));
        }
        return match;
    }

    /// <summary>The most pairs of words that are compared one by one, a byte each.</summary>
    private const long MaxCompared = 4_000_000;

    /// <summary>
    /// Where a run of <paramref name="length"/> words occurs once in both ranges, less those out of order (the longest
    /// rising run is kept).
    /// </summary>
    private static List<(int A, int B)> Anchors(List<Word> a, int aLo, int aHi, List<Word> b, int bLo, int bHi, int length)
    {
        static string At(List<Word> words, int i, int length) =>
            length == 1 ? words[i].Text : string.Join(' ', Enumerable.Range(i, length).Select(k => words[k].Text));

        var once = new Dictionary<string, (int A, int B)>(StringComparer.Ordinal);
        for (int i = aLo; i <= aHi - length; i++)
        {
            Cancel.Every(i, 0xFFFF);
            string key = At(a, i, length);
            once[key] = once.ContainsKey(key) ? (-1, -1) : (i, -1);
        }
        for (int j = bLo; j <= bHi - length; j++)
        {
            Cancel.Every(j, 0xFFFF);
            string key = At(b, j, length);
            if (once.TryGetValue(key, out var seen) && seen.A >= 0) once[key] = seen.B < 0 ? (seen.A, j) : (-1, -1);
        }

        var pairs = once.Values.Where(p => p.A >= 0 && p.B >= 0).OrderBy(p => p.A).ToList();
        var tails = new List<int>();
        var previous = new int[pairs.Count];
        for (int i = 0; i < pairs.Count; i++)
        {
            int lo = 0, hi = tails.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (pairs[tails[mid]].B < pairs[i].B) lo = mid + 1; else hi = mid;
            }
            previous[i] = lo > 0 ? tails[lo - 1] : -1;
            if (lo == tails.Count) tails.Add(i); else tails[lo] = i;
        }
        var run = new List<(int, int)>(tails.Count);
        for (int i = tails.Count > 0 ? tails[^1] : -1; i >= 0; i = previous[i]) run.Add(pairs[i]);
        run.Reverse();
        return run;
    }

    /// <summary>The longest common subsequence of two short ranges.</summary>
    private static void Compare(List<Word> a, int aLo, int aHi, List<Word> b, int bLo, int bHi, int[] match)
    {
        int n = aHi - aLo, m = bHi - bLo;
        var row = new int[m + 1];
        var step = new byte[n * m];
        for (int i = n - 1; i >= 0; i--)
        {
            int diagonal = 0;
            for (int j = m - 1; j >= 0; j--)
            {
                int below = row[j];
                if (a[aLo + i].Text == b[bLo + j].Text) { row[j] = diagonal + 1; step[i * m + j] = 2; }
                else if (row[j + 1] > below) { row[j] = row[j + 1]; step[i * m + j] = 1; }
                diagonal = below;
            }
        }
        for (int i = 0, j = 0; i < n && j < m;)
        {
            switch (step[i * m + j])
            {
                case 2: match[aLo + i++] = bLo + j++; break;
                case 1: j++; break;
                default: i++; break;
            }
        }
    }

    /// <summary>
    /// A word matched alone, with the words around it matched elsewhere or not at all, is more often a coincidence than
    /// a place. It must not start a page inside a unit that has better evidence.
    /// </summary>
    private static void DropStrayMatches(List<Word> words, int[] match, int[] pageOfWord)
    {
        for (int lo = 0, hi; lo < words.Count; lo = hi)
        {
            hi = lo + 1;
            while (hi < words.Count && words[hi].Unit == words[lo].Unit) hi++;

            bool Joined(int i, int k) => k >= lo && k < hi && match[k] >= 0 && match[k] - match[i] == k - i;
            bool supported = false;
            for (int i = lo; i < hi && !supported; i++) supported = match[i] >= 0 && (Joined(i, i - 1) || Joined(i, i + 1));
            if (!supported) continue;
            for (int i = lo; i < hi; i++)
                if (match[i] >= 0 && !Joined(i, i - 1) && !Joined(i, i + 1)) pageOfWord[i] = -1;
        }
    }
}
