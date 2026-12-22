using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Layout;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// Reading order of a page whose raised marks keep their own baseline: a mark is ordered on the
/// line it annotates, and gets its baseline back afterwards. Without this the row and column
/// passes cut it out of its sentence.
/// Ported from <c>order_on_script_base_lines</c> (<c>xberg-native-pdf/src/document/extract_api.rs</c>),
/// <c>ordering_snap.rs</c> and <c>snapped_script_bases</c>
/// (<c>xberg-native-pdf/src/extractors/text/</c>).
/// </summary>
internal static class PdfScriptOrder
{
    private readonly record struct Reach(float MaxShiftEm, float MinBaseSizeFactor, float MaxGapEm);

    private static readonly Reach Single = new(0.35f, 1.25f, 0.25f);
    private static readonly Reach Phrase = new(0.35f, 1.15f, 0.4f);
    private static readonly Reach Run = new(0.5f, 1.25f, 0.25f);
    private static readonly Reach Raised = new(0.35f, 1.15f, 1.0f);
    private const float PhraseMaxRiseEm = 0.25f;
    private const float RunMinWidthEm = 0.6f;

    public static void OrderOnBaseLines(List<OxTextSpan> spans, Action<List<OxTextSpan>> order)
    {
        var bases = Bases(spans);
        var raw = new Dictionary<OxTextSpan, float>(ReferenceEqualityComparer.Instance);
        var marksOf = new Dictionary<int, List<int>>();
        for (int i = 0; i < bases.Length; i++)
        {
            if (bases[i] is not { } b) continue;
            raw[spans[i]] = spans[i].Bbox.Y;
            if (!marksOf.TryGetValue(b.Index, out var marks)) marksOf[b.Index] = marks = new();
            marks.Add(i);
        }
        for (int i = 0; i < bases.Length; i++)
            if (bases[i] is { } b) spans[i].Bbox = AtY(spans[i], b.Y);

        PutMarksBehindTheirBase(spans, marksOf);
        order(spans);
        foreach (var (mark, y) in raw) mark.Bbox = AtY(mark, y);
    }

    private static OxRect AtY(OxTextSpan span, float y) =>
        new(span.Bbox.X, y, span.Bbox.Width, span.Bbox.Height);

    /// <summary>
    /// A sort on raw baselines puts a raised mark ahead of its base, and a page of one column is
    /// not sorted again. A cluster with such a mark is rebuilt whole, left to right.
    /// </summary>
    private static void PutMarksBehindTheirBase(List<OxTextSpan> spans, Dictionary<int, List<int>> marksOf)
    {
        var moved = new HashSet<int>();
        var rebuilt = new Dictionary<int, List<int>>();
        foreach (var (own, marks) in marksOf)
        {
            if (marks.TrueForAll(mark => mark > own)) continue;
            var members = new List<int>();
            var visited = new HashSet<int>();
            var open = new Stack<int>(marks);
            while (open.TryPop(out int mark))
            {
                if (!visited.Add(mark)) continue;
                members.Add(mark);
                if (marksOf.TryGetValue(mark, out var nested)) foreach (int n in nested) open.Push(n);
            }
            members.Sort((l, r) => spans[l].Bbox.X.CompareTo(spans[r].Bbox.X) is var c and not 0 ? c : l.CompareTo(r));
            moved.UnionWith(members);
            rebuilt[own] = members;
        }
        if (moved.Count == 0) return;
        var ordered = new List<OxTextSpan>(spans.Count);
        for (int i = 0; i < spans.Count; i++)
        {
            if (moved.Contains(i)) continue;
            ordered.Add(spans[i]);
            // A base inside another cluster is already among that cluster's members.
            if (rebuilt.TryGetValue(i, out var members)) foreach (int member in members) ordered.Add(spans[member]);
        }
        // Marks whose bases form a cycle have no root; they keep their place at the end.
        if (ordered.Count != spans.Count)
        {
            var kept = new HashSet<OxTextSpan>(ordered, ReferenceEqualityComparer.Instance);
            foreach (var span in spans) if (kept.Add(span)) ordered.Add(span);
        }
        if (ordered.Count != spans.Count) return;
        spans.Clear();
        spans.AddRange(ordered);
    }

    internal static bool IsListMarker(string text) => text.Trim() is
        "\u2022" or "\u25A0" or "\u25AA" or "\u25CF" or "\u25E6" or "\u00B7" or "\u2013" or "\u2014" or "-";

    internal static bool IsPhrase(string text)
    {
        string trimmed = text.Trim();
        return trimmed.EnumerateRunes().Count() > 3 || trimmed.Any(char.IsWhiteSpace);
    }

    /// <summary>For each span the baseline and index of the span it is raised over, or null.</summary>
    internal static (float Y, int Index)?[] Bases(List<OxTextSpan> spans)
    {
        int n = spans.Count;
        var result = new (float Y, int Index)?[n];
        if (n < 2) return result;
        int[] byY = Enumerable.Range(0, n).OrderBy(i => spans[i].Bbox.Y).ToArray();
        float[] ys = Array.ConvertAll(byY, i => spans[i].Bbox.Y);
        float largest = 0f;
        foreach (var span in spans) largest = Math.Max(largest, span.FontSize);

        var raised = new bool[n];
        var own = new (float Y, int Index)?[n];
        for (int i = 0; i < n; i++)
        {
            Cancel.Every(i, 0xFF);
            var span = spans[i];
            if (!(span.FontSize > 0f)) continue;
            raised[i] = BaseFor(i, Raised) is not null;
            if (IsListMarker(span.Text)) continue;
            if (IsPhrase(span.Text))
            {
                if (BaseFor(i, Phrase) is { } phrase && span.Bbox.Y - phrase.Y <= span.FontSize * PhraseMaxRiseEm)
                    own[i] = phrase;
                continue;
            }
            own[i] = BaseFor(i, Single);
            if (own[i] is null && span.Bbox.Width > span.FontSize * RunMinWidthEm
                && span.Text.Count(c => !char.IsWhiteSpace(c)) > 1)
                own[i] = BaseFor(i, Run);
        }

        // Touching raised glyphs are one mark, which goes where its first glyph goes.
        int[] members = Enumerable.Range(0, n).Where(i => raised[i] || own[i] is not null)
            .OrderBy(i => spans[i].Bbox.Y).ThenBy(i => spans[i].Bbox.X).ToArray();
        for (int start = 0; start < members.Length;)
        {
            int end = start + 1;
            while (end < members.Length && Touches(spans[members[end - 1]], spans[members[end]])) end++;
            var cluster = members.AsSpan(start, end - start);
            if (own[cluster[0]] is { } target)
            {
                bool marker = false;
                foreach (int i in cluster) marker |= IsListMarker(spans[i].Text);
                // A span is never its own base, which a cluster holding the base would make it.
                if (!marker) foreach (int i in cluster) if (i != target.Index) result[i] = target;
            }
            start = end;
        }
        return result;

        static bool Touches(OxTextSpan previous, OxTextSpan next)
        {
            float em = previous.FontSize * 0.1f;
            return Math.Abs(next.Bbox.Y - previous.Bbox.Y) <= em && Math.Abs(next.FontSize - previous.FontSize) <= em
                && next.Bbox.X - (previous.Bbox.X + previous.Bbox.Width) <= em;
        }

        (float Y, int Index)? BaseFor(int i, Reach reach)
        {
            var mark = spans[i];
            float y = mark.Bbox.Y, bestOffset = float.MaxValue;
            (float Y, int Index)? best = null;
            for (int k = LowerBound(ys, y - largest * reach.MaxShiftEm); k < n && ys[k] <= y; k++)
            {
                int j = byY[k];
                var candidate = spans[j];
                float size = candidate.FontSize, offset = y - ys[k];
                if (i == j || size < mark.FontSize * reach.MinBaseSizeFactor || offset > size * reach.MaxShiftEm
                    || offset >= bestOffset) continue;
                float gap = mark.Bbox.X - (candidate.Bbox.X + candidate.Bbox.Width);
                if (gap < -size * 0.25f || gap > size * reach.MaxGapEm) continue;
                (best, bestOffset) = ((ys[k], j), offset);
            }
            return best;
        }
    }

    private static int LowerBound(float[] sorted, float value)
    {
        int lo = 0, hi = sorted.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (sorted[mid] < value) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }
}
