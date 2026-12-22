// Ported from xberg-native-pdf `document/key_value_rows.rs` (`reorder_ltr_key_value_rows`).
using System;
using System.Collections.Generic;
using System.Linq;

namespace XRay.Content.Internal.PdfOxide.Layout;

/// <summary>
/// Puts each <c>Label:</c> of a left-to-right form before its own value when the value's lines are centred on the label,
/// some above its baseline and some below, which a top-to-bottom order reads as value, label, value.
/// </summary>
internal static class OxKeyValueRows
{
    private const float TrackTolerance = 8.0f;
    private const int MinLabels = 4;

    private sealed record Block(List<int> Labels, List<List<int>> Values);

    public static void Reorder(List<OxTextSpan> spans)
    {
        foreach (var block in Find(spans))
        {
            var order = new List<int>();
            for (int row = 0; row < block.Labels.Count; row++)
            {
                order.Add(block.Labels[row]);
                order.AddRange(block.Values[row]);
            }
            var ordered = order.ConvertAll(i => spans[i]);
            order.Sort();
            for (int k = 0; k < order.Count; k++) spans[order[k]] = ordered[k];
        }
    }

    private static bool IsHorizontalLtr(OxTextSpan s) =>
        s.RotationDegrees == 0.0f && s.Wmode == 0 && !s.Mirrored && !OxWordExtraction.LooksRtl(s.Text);

    private static bool IsLabel(OxTextSpan s) => s.Text.AsSpan().TrimEnd().EndsWith(":");

    private static List<List<int>> ClusterByX(List<OxTextSpan> spans, List<int> indices)
    {
        OxSpanCompare.SortStable(indices, (a, b) => OxSpanCompare.SafeFloatCmp(spans[a].Bbox.X, spans[b].Bbox.X));
        var clusters = new List<List<int>>();
        foreach (int i in indices)
        {
            if (clusters.Count == 0 || !(MathF.Abs(spans[i].Bbox.X - spans[clusters[^1][0]].Bbox.X) <= TrackTolerance))
                clusters.Add(new List<int>());
            clusters[^1].Add(i);
        }
        return clusters;
    }

    private static List<Block> Find(List<OxTextSpan> spans)
    {
        var blocks = new List<Block>();
        var labelled = Enumerable.Range(0, spans.Count).Where(i => IsLabel(spans[i]) && IsHorizontalLtr(spans[i])).ToList();
        if (labelled.Count < MinLabels) return blocks;

        var used = new HashSet<int>();
        // A page has a handful of label columns; every one reads the whole page.
        foreach (var labels in ClusterByX(spans, labelled).Where(c => c.Count >= MinLabels).OrderByDescending(c => c.Count).Take(64))
        {
            OxSpanCompare.SortStable(labels, (a, b) => OxSpanCompare.SafeFloatCmp(spans[b].Bbox.Y, spans[a].Bbox.Y));
            foreach (var values in ValueTracks(spans, labels))
            {
                bool accepted = false;
                foreach (var block in Blocks(spans, labels, values))
                {
                    var members = block.Labels.Concat(block.Values.SelectMany(row => row)).ToList();
                    if (members.Exists(used.Contains) || LabelColumnHoldsOtherText(spans, block.Labels)) continue;
                    used.UnionWith(members);
                    blocks.Add(block);
                    accepted = true;
                }
                if (accepted) break;
            }
        }
        return blocks;
    }

    private static List<List<int>> ValueTracks(List<OxTextSpan> spans, List<int> labels)
    {
        float labelX = spans[labels[labels.Count / 2]].Bbox.X;
        float font = MathF.Max(spans[labels[0]].FontSize, 1.0f);
        float topGap = spans[labels[0]].Bbox.Y - spans[labels[1]].Bbox.Y;
        float bottomGap = spans[labels[^2]].Bbox.Y - spans[labels[^1]].Bbox.Y;
        float top = spans[labels[0]].Bbox.Y + MathF.Max(topGap / 2.0f, font);
        float bottom = spans[labels[^1]].Bbox.Y - MathF.Max(bottomGap / 2.0f, font);
        var candidates = new List<int>();
        for (int i = 0; i < spans.Count; i++)
        {
            var s = spans[i];
            if (s.Bbox.X >= labelX + font * 4.0f && s.Bbox.X <= labelX + font * 20.0f
                && s.Bbox.Y >= bottom && s.Bbox.Y <= top && !IsLabel(s) && IsHorizontalLtr(s))
                candidates.Add(i);
        }
        var tracks = ClusterByX(spans, candidates);
        tracks.RemoveAll(track => track.Count < MinLabels);
        return tracks;
    }

    private static List<Block> Blocks(List<OxTextSpan> spans, List<int> labels, List<int> values)
    {
        float Y(int row) => spans[labels[row]].Bbox.Y;
        var rows = labels.ConvertAll(_ => new List<int>());
        foreach (int value in values)
        {
            float y = spans[value].Bbox.Y;
            // The labels run top to bottom, so the nearest is one of the two around the value.
            int lo = 0, hi = labels.Count;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (Y(mid) > y) lo = mid + 1;
                else hi = mid;
            }
            int row = lo == labels.Count || (lo > 0 && MathF.Abs(y - Y(lo - 1)) <= MathF.Abs(y - Y(lo))) ? lo - 1 : lo;
            float gap = MathF.Max(row > 0 ? Y(row - 1) - Y(row) : float.NegativeInfinity,
                row + 1 < labels.Count ? Y(row) - Y(row + 1) : float.NegativeInfinity);
            if (MathF.Abs(y - Y(row)) <= MathF.Max(gap / 2.0f, spans[labels[row]].FontSize)) rows[row].Add(value);
        }

        var blocks = new List<Block>();
        for (int row = 0; row < rows.Count; row++)
        {
            int start = row;
            while (row < rows.Count && rows[row].Count > 0) row++;
            if (row - start < MinLabels) continue;
            bool centred = false;
            for (int r = start; r < row; r++)
            {
                OxSpanCompare.SortStable(rows[r], (a, b) => OxSpanCompare.SafeFloatCmp(spans[b].Bbox.Y, spans[a].Bbox.Y));
                float slack = spans[labels[r]].FontSize * 0.25f;
                centred |= spans[rows[r][0]].Bbox.Y > Y(r) + slack && spans[rows[r][^1]].Bbox.Y < Y(r) - slack;
            }
            if (centred) blocks.Add(new Block(labels.GetRange(start, row - start), rows.GetRange(start, row - start)));
        }
        return blocks;
    }

    private static bool LabelColumnHoldsOtherText(List<OxTextSpan> spans, List<int> labels)
    {
        float labelX = spans[labels[labels.Count / 2]].Bbox.X;
        float top = spans[labels[0]].Bbox.Y, bottom = spans[labels[^1]].Bbox.Y;
        var own = new HashSet<int>(labels);
        int others = 0;
        for (int i = 0; i < spans.Count; i++)
        {
            var s = spans[i];
            if (s.Bbox.Y < top && s.Bbox.Y > bottom && MathF.Abs(s.Bbox.X - labelX) <= TrackTolerance
                && !own.Contains(i) && !string.IsNullOrWhiteSpace(s.Text) && IsHorizontalLtr(s))
                others++;
        }
        return others > labels.Count;
    }
}
