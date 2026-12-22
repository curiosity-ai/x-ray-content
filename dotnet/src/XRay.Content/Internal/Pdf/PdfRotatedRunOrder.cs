using XRay.Content.Core;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// The lines of one turned run in the order they read: top to bottom in the run's own upright frame, side-by-side
/// columns one after the other, a title or a footer that spans them before or after. Table rows read across.
/// Ported from <c>order_block</c> in <c>xberg/src/extractors/pdf/rotation.rs</c>.
/// </summary>
internal sealed class PdfRotatedRunOrder
{
    /// <summary>A span by its extent along the reading direction and its position across it.</summary>
    internal readonly record struct Placed(int Index, double Start, double End, double Cross);

    private const double FallbackBodyHeight = 10.0;
    private const double LineTolerance = 0.5;
    /// <summary>A gap wider than this many body heights can be a gutter.</summary>
    private const double GutterMinHeights = 1.5;
    /// <summary>Table cells sit further apart than they are wide; columns of prose sit closer together than that.</summary>
    private const double GutterMaxBlockFraction = 0.5;
    private const int MaxBandLines = 3;
    private const int MinLinesPerColumn = 2;
    private const int MaxCutDepth = 6;
    /// <summary>Spans and extents one run may have read again while it is cut; the rest reads top to bottom.</summary>
    private const long MaxVisits = 20_000_000;

    private readonly double _body;
    private long _visits = MaxVisits;

    private PdfRotatedRunOrder(double body) => _body = body;

    public static List<List<int>> Order(List<Placed> run, IEnumerable<double> heights)
    {
        var usable = heights.Where(h => double.IsFinite(h) && h > 0).Order().ToList();
        return new PdfRotatedRunOrder(usable.Count == 0 ? FallbackBodyHeight : usable[usable.Count / 2]).Block(run, 0);
    }

    private bool Spend(int visits)
    {
        Cancel.ThrowIfRequested();
        return (_visits -= visits) >= 0;
    }

    private List<List<Placed>> Lines(IEnumerable<Placed> placed)
    {
        var lines = new List<List<Placed>>();
        double anchor = 0;
        foreach (var span in placed.OrderByDescending(p => p.Cross))
        {
            if (lines.Count > 0 && Math.Abs(anchor - span.Cross) <= _body * LineTolerance)
            {
                lines[^1].Add(span);
                continue;
            }
            anchor = span.Cross;
            lines.Add([span]);
        }
        return lines;
    }

    private List<List<int>> Block(List<Placed> placed, int depth)
    {
        var lines = Lines(placed);
        if (depth < MaxCutDepth && lines.Count >= 2 && Spend(placed.Count))
        {
            var sorted = placed.OrderBy(p => p.Start).ToList();
            if (ColumnCut(sorted) is var cut and > 0)
                return [.. Block(sorted[..cut], depth + 1), .. Block(sorted[cut..], depth + 1)];
            if (BandCut(lines) is { } parts)
                return parts.SelectMany(part => Block(part.SelectMany(line => line).ToList(), depth + 1)).ToList();
        }
        return lines.ConvertAll(line => line.ConvertAll(p => p.Index));
    }

    /// <summary>The first span of the right-hand column of <paramref name="placed"/>, sorted by start; 0 without one.</summary>
    private int ColumnCut(List<Placed> placed)
    {
        var blocks = new List<(double Start, double End, int First)>();
        for (int i = 0; i < placed.Count; i++)
        {
            var span = placed[i];
            if (blocks.Count > 0 && span.Start <= blocks[^1].End)
                blocks[^1] = blocks[^1] with { End = Math.Max(blocks[^1].End, span.End) };
            else blocks.Add((span.Start, span.End, i));
        }
        for (int b = 1; b < blocks.Count; b++)
        {
            int cut = blocks[b].First;
            if (!IsGutter((blocks[b - 1].Start, blocks[b - 1].End), (blocks[b].Start, blocks[b].End))) continue;
            if (!Spend(placed.Count)) return 0;
            if (Lines(placed.Take(cut)).Count >= MinLinesPerColumn && Lines(placed.Skip(cut)).Count >= MinLinesPerColumn) return cut;
        }
        return 0;
    }

    /// <summary>The lines split where a band spans the columns above, below, or on both sides of them.</summary>
    private List<List<List<Placed>>>? BandCut(List<List<Placed>> lines)
    {
        int count = lines.Count;
        var extents = new List<(double Start, double End)>();
        int first = 0, last = 0;
        for (int k = count - 1; k >= 1; k--)
        {
            if (!Add(extents, lines[k])) return null;
            if (HasGutter(extents)) first = k;
        }
        if (first > 0) return [lines[..first], lines[first..]];
        extents.Clear();
        for (int k = 1; k < count; k++)
        {
            if (!Add(extents, lines[k - 1])) return null;
            if (HasGutter(extents)) last = k;
        }
        if (last > 0) return [lines[..last], lines[last..]];
        for (int top = 1; top <= MaxBandLines; top++)
        {
            for (int bottom = 1; bottom <= MaxBandLines && top + bottom < count; bottom++)
            {
                extents.Clear();
                for (int k = top; k < count - bottom; k++) if (!Add(extents, lines[k])) return null;
                if (HasGutter(extents)) return [lines[..top], lines[top..(count - bottom)], lines[(count - bottom)..]];
            }
        }
        return null;
    }

    /// <summary>Merges a line's spans into the sorted, disjoint extents; false once the work allowed is spent.</summary>
    private bool Add(List<(double Start, double End)> extents, List<Placed> line)
    {
        foreach (var span in line)
        {
            if (!Spend(extents.Count + 1)) return false;
            int first = 0;
            while (first < extents.Count && extents[first].End < span.Start) first++;
            var (low, high) = (span.Start, span.End);
            int end = first;
            for (; end < extents.Count && extents[end].Start <= span.End; end++)
                (low, high) = (Math.Min(low, extents[end].Start), Math.Max(high, extents[end].End));
            extents.RemoveRange(first, end - first);
            extents.Insert(first, (low, high));
        }
        return true;
    }

    private bool HasGutter(List<(double Start, double End)> extents)
    {
        for (int i = 1; i < extents.Count; i++) if (IsGutter(extents[i - 1], extents[i])) return true;
        return false;
    }

    private bool IsGutter((double Start, double End) left, (double Start, double End) right)
    {
        double gap = right.Start - left.End;
        return gap > _body * GutterMinHeights
            && gap <= Math.Min(left.End - left.Start, right.End - right.Start) * GutterMaxBlockFraction;
    }
}
