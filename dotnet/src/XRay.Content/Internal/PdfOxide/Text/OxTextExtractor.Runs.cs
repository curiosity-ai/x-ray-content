// Runs drawn at an angle, and what the fold of a line has to know about the ink around it, from xberg-native-pdf 2.0.0
// extractors/text/{turned_runs.rs, span_merging.rs}.
using System;
using System.Collections.Generic;
using System.Text;
using XRay.Content.Internal.PdfOxide.Layout;

namespace XRay.Content.Internal.PdfOxide.Text;

internal sealed partial class OxTextExtractor
{
    /// <summary>Two baselines closer than this are one line.</summary>
    private const float SameLineTolerancePt = 1.0f;
    /// <summary>How far, in ems, a piece may start from the pen the piece before it left.</summary>
    private const float PenToleranceEm = 0.01f;
    /// <summary>How far across a run other text still stands in its lines.</summary>
    private const float InsideLineEm = 1.5f;
    private const float SameTurnDegrees = 1.0f;
    /// <summary>Comparisons of runs with the text around them on one page; past it the runs stay in pieces.</summary>
    private const long MaxRunComparisons = 20_000_000;

    private readonly record struct RunAnchor(float X, float Y, float RotationDegrees, float Along)
    {
        internal static RunAnchor Of(OxTextSpan span, float along) => new(span.Bbox.X, span.Bbox.Y, span.RotationDegrees, along);

        /// <summary>How far the next span starts along and across this one's baseline.</summary>
        internal (float Along, float Across) OffsetTo(OxTextSpan next)
        {
            (float sin, float cos) = MathF.SinCos(RotationDegrees * (MathF.PI / 180.0f));
            float dx = next.Bbox.X - X, dy = next.Bbox.Y - Y;
            return (dx * cos + dy * sin, dy * cos - dx * sin);
        }
    }

    /// <summary>
    /// Chains of spans drawn pen to pen of which at least one is turned: the words of a rotated axis label, a stamp, or
    /// a curved title set glyph by glyph. The line fold compares upright boxes and leaves them in pieces.
    /// </summary>
    private static List<List<OxTextSpan>> TurnedRuns(List<OxTextSpan> spans)
    {
        var runs = new List<List<OxTextSpan>>();
        if (!spans.Exists(span => span.RotationDegrees != 0.0f)) return runs;

        var order = new List<OxTextSpan>(spans);
        OxSpanCompare.SortStable(order, (a, b) => a.Sequence.CompareTo(b.Sequence));
        var chain = new List<OxTextSpan>();
        foreach (OxTextSpan span in order)
        {
            if (chain.Count > 0 && !FollowsPen(chain[^1], span)) CloseChain();
            chain.Add(span);
        }
        CloseChain();
        if (runs.Count == 0) return runs;

        var inRun = new HashSet<OxTextSpan>(ReferenceEqualityComparer.Instance);
        foreach (List<OxTextSpan> run in runs) inRun.UnionWith(run);
        List<OxTextSpan> loose = spans.FindAll(span => !inRun.Contains(span) && span.Wmode == 0 && !string.IsNullOrWhiteSpace(span.Text));
        long comparisons = 0;
        foreach (List<OxTextSpan> run in runs) comparisons += (long)run.Count * loose.Count;
        if (comparisons > MaxRunComparisons)
        {
            runs.Clear();
            return runs;
        }
        runs.RemoveAll(run => loose.Exists(other => BreaksRun(run, other)));
        return runs;

        void CloseChain()
        {
            int first = chain.FindIndex(span => !string.IsNullOrWhiteSpace(span.Text));
            int last = chain.FindLastIndex(span => !string.IsNullOrWhiteSpace(span.Text));
            if (last > first)
            {
                List<OxTextSpan> run = chain.GetRange(first, last - first + 1);
                if (run.Exists(span => span.RotationDegrees != 0.0f)) runs.Add(run);
            }
            chain.Clear();
        }
    }

    private static bool FollowsPen(OxTextSpan previous, OxTextSpan next)
    {
        if (previous.Wmode != 0 || next.Wmode != 0) return false;
        (float along, float across) = RunAnchor.Of(previous, 0.0f).OffsetTo(next);
        return MathF.Abs(across) < SameLineTolerancePt
            && (next.ContinuesPen || MathF.Abs(along - previous.Bbox.Width) <= PenToleranceEm * next.FontSize);
    }

    /// <summary>Text standing inside the run's lines at another angle, or below one, belongs to the same block: leave it whole.</summary>
    private static bool BreaksRun(List<OxTextSpan> run, OxTextSpan other)
    {
        foreach (OxTextSpan piece in run)
        {
            (float along, float across) = RunAnchor.Of(piece, 0.0f).OffsetTo(other);
            bool inside = along >= -PenToleranceEm * piece.FontSize
                && along < piece.Bbox.Width
                && MathF.Abs(across) < InsideLineEm * piece.FontSize;
            if (!inside) continue;

            float turn = (piece.RotationDegrees - other.RotationDegrees) % 360.0f;
            if (turn < 0.0f) turn += 360.0f;
            return MathF.Min(turn, 360.0f - turn) > SameTurnDegrees || across < -PenToleranceEm * piece.FontSize;
        }
        return false;
    }

    /// <summary>Lay a turned run out on a level line, fold it there and put the result back at its angle.</summary>
    private List<OxTextSpan> FoldTurnedRun(List<OxTextSpan> run)
    {
        var anchors = new List<RunAnchor>(run.Count);
        float along = 0.0f;
        for (int i = 0; i < run.Count; i++)
        {
            OxTextSpan span = run[i];
            if (i > 0)
            {
                float pen = anchors[^1].Along + run[i - 1].Bbox.Width;
                along = anchors[^1].Along + anchors[^1].OffsetTo(span).Along;
                if (MathF.Abs(along - pen) <= PenToleranceEm * span.FontSize)
                {
                    along = pen;
                    span.ContinuesPen = true;
                }
            }
            anchors.Add(RunAnchor.Of(span, along));
        }
        for (int i = 0; i < run.Count; i++)
        {
            MoveSpanOrigin(run[i], anchors[i].Along, 0.0f);
            run[i].RotationDegrees = 0.0f;
        }

        List<OxTextSpan> folded = FoldLineSpans(run);
        int at = 0;
        foreach (OxTextSpan span in folded)
        {
            // Both lists run along the line, so the nearest anchor only moves forward.
            while (at + 1 < anchors.Count
                && MathF.Abs(anchors[at + 1].Along - span.Bbox.X) <= MathF.Abs(anchors[at].Along - span.Bbox.X)) at++;
            RunAnchor anchor = anchors[at];
            MoveSpanOrigin(span, anchor.X, anchor.Y);
            span.RotationDegrees = anchor.RotationDegrees;
        }
        return folded;
    }

    private static void MoveSpanOrigin(OxTextSpan span, float x, float y)
    {
        float shift = x - span.Bbox.X;
        (float Start, float End)? ink = span.InkXRange;
        span.Bbox = new OxRect(x, y, span.Bbox.Width, span.Bbox.Height);
        for (int i = 0; i < span.CharXOffsets.Count; i++) span.CharXOffsets[i] += shift;
        span.InkXRange = ink is { } range ? (range.Start + shift, range.End + shift) : null;
    }

    private static void AppendSpanText(OxTextSpan target, OxTextSpan suffix)
    {
        foreach (int inferred in suffix.InferredSpaceOffsets) target.InferredSpaceOffsets.Add(target.Text.Length + inferred);
        target.Text += suffix.Text;
    }

    private static (float, float)? MergedInkXRange(OxTextSpan current, OxTextSpan span, int currentChars)
    {
        if (current.InkXRange is { } a && span.InkXRange is { } b) return (MathF.Min(a.Start, b.Start), MathF.Max(a.End, b.End));
        if (current.InkXRange is { } only && string.IsNullOrWhiteSpace(span.Text)) return only;
        if (span.InkXRange is { } later)
        {
            int left = currentChars;
            foreach (Rune r in current.Text.EnumerateRunes())
            {
                if (left-- == 0) break;
                if (!Rune.IsWhiteSpace(r)) return null;
            }
            return later;
        }
        return null;
    }

    /// <summary>Whether two pieces of an OCR layer are two words: both hold at least two letters or digits.</summary>
    private static bool BreaksOcrLayerWord(string preceding, string following)
    {
        int tailStart = preceding.Length;
        while (tailStart > 0 && !char.IsWhiteSpace(preceding[tailStart - 1])) tailStart--;
        int headEnd = 0;
        while (headEnd < following.Length && !char.IsWhiteSpace(following[headEnd])) headEnd++;
        ReadOnlySpan<char> tail = preceding.AsSpan(tailStart), head = following.AsSpan(0, headEnd);
        if (tail.IsEmpty || head.IsEmpty) return false;

        static bool SpacedScript(char c) => char.IsAsciiDigit(c) || (char.IsLetter(c) && c < '\u0530');
        static int WordChars(ReadOnlySpan<char> token)
        {
            int count = 0;
            foreach (char c in token) if (char.IsLetterOrDigit(c)) count++;
            return count;
        }
        return (SpacedScript(tail[^1]) || tail[^1] is '.' or ',' or ';' or ':' or ')')
            && (SpacedScript(head[0]) || head[0] == '(')
            && WordChars(tail) >= 2
            && WordChars(head) >= 2
            && tail.IndexOfAny('@', '/') < 0
            && head.IndexOfAny('@', '/') < 0;
    }
}

/// <summary>The drawn boxes of a page by height, to ask whether a sub- or superscript stands in a gap.</summary>
internal sealed class OxInkRows
{
    private const float BucketPt = 4.0f;
    private const float MinScriptGapPt = 0.5f;
    private const float MinScriptGapCoverage = 0.35f;
    private const float MaxScriptHeightRatio = 0.9f;
    private const long MaxBuckets = 64;

    private readonly List<OxRect> _boxes;
    private readonly Dictionary<long, List<OxRect>> _rows = new();
    private readonly List<OxRect> _oversized = new();
    private bool _filled;

    /// <summary>Nothing is sorted into rows before a gap asks: most lines are drawn without one.</summary>
    internal OxInkRows(List<OxRect> boxes) => _boxes = boxes;

    private void Fill()
    {
        _filled = true;
        foreach (OxRect ink in _boxes)
        {
            if (BucketRange(ink.Y, ink.Y + ink.Height) is not { } range) continue;
            if (range.Last - range.First >= MaxBuckets)
            {
                _oversized.Add(ink);
                continue;
            }
            for (long bucket = range.First; bucket <= range.Last; bucket++)
            {
                if (!_rows.TryGetValue(bucket, out List<OxRect>? row)) _rows[bucket] = row = new();
                row.Add(ink);
            }
        }
    }

    private static (long First, long Last)? BucketRange(float bottom, float top)
    {
        if (!float.IsFinite(bottom) || !float.IsFinite(top)) return null;
        return ((long)MathF.Floor(MathF.Min(bottom, top) / BucketPt), (long)MathF.Floor(MathF.Max(bottom, top) / BucketPt));
    }

    /// <summary>
    /// Whether ink lower than the line fills a good part of the gap: the index between a variable and what follows it
    /// may be drawn later, and gluing the neighbours would put it behind both.
    /// </summary>
    internal bool HasScriptInGap(in OxRect left, in OxRect right)
    {
        float gapStart = left.X + left.Width, gapEnd = right.X;
        float gapWidth = gapEnd - gapStart;
        if (!(gapWidth > MinScriptGapPt)) return false;
        if (!_filled) Fill();

        float bandBottom = MathF.Min(left.Y, right.Y);
        float bandTop = MathF.Max(left.Y + left.Height, right.Y + right.Height);
        float maxHeight = MathF.Max(left.Height, right.Height) * MaxScriptHeightRatio;
        if (BucketRange(bandBottom, bandTop) is not { } range) return false;

        bool IsScript(OxRect ink)
        {
            float overlap = MathF.Min(ink.X + ink.Width, gapEnd) - MathF.Max(ink.X, gapStart);
            float centre = ink.Y + ink.Height * 0.5f;
            return overlap > gapWidth * MinScriptGapCoverage && ink.Height < maxHeight && centre > bandBottom && centre < bandTop;
        }

        if (_oversized.Exists(IsScript)) return true;
        if (range.Last - range.First >= MaxBuckets)
        {
            foreach (List<OxRect> row in _rows.Values) if (row.Exists(IsScript)) return true;
            return false;
        }
        for (long bucket = range.First; bucket <= range.Last; bucket++)
        {
            if (_rows.TryGetValue(bucket, out List<OxRect>? row) && row.Exists(IsScript)) return true;
        }
        return false;
    }
}
