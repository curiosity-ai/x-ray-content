// Ported from xberg `crates/xberg/src/pdf/native/text/margin_notes.rs`.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using XRay.Content.Core;
using XRay.Content.Internal.PdfOxide.Layout;

namespace XRay.Content.Internal.PdfOxide.Text;

/// <summary>
/// Notes printed in the margin beside the body, in smaller type, end up between the body's lines
/// once a page is read by height. Each block of them is moved in front of the paragraph it
/// stands beside.
/// </summary>
internal sealed class OxMarginNotes
{
    private const float MinBodyLineWidthFraction = 0.25f;
    private const float MaxNoteFontSizeFraction = 0.95f;
    private const float MaxNoteLineGapFraction = 0.5f;
    private const float MaxParagraphStepPitches = 1.25f;
    private const float FontSizeResolutionPts = 0.1f;
    private const float MinTabStopGapEm = 1.0f;
    private const float MaxNoteBlockWidthFraction = 0.5f;
    private const int MinNoteBlockLines = 2;
    private const int MinPitchSteps = 3;
    private const float MaxNoteGutterEm = 4.0f;
    private const float MinSameLineOverlapFraction = 0.5f;
    private const float MaxContinuedLineIndentEm = 0.5f;
    private const float MaxContinuedLineOutdentEm = 3.0f;
    private const float MaxLineEndShortfallFraction = 0.2f;

    private readonly List<OxTextSpan> _spans;
    private readonly bool[] _isBody;
    private readonly bool[] _isNote;
    private readonly float _bodyLeft, _bodyRight;
    private readonly float _maxStep, _maxGutter;

    private OxMarginNotes(List<OxTextSpan> spans, bool[] isBody, bool[] isNote, (float Left, float Right) body, float pitch, float bodySize)
    {
        _spans = spans;
        _isBody = isBody;
        _isNote = isNote;
        (_bodyLeft, _bodyRight) = body;
        _maxStep = pitch * MaxParagraphStepPitches;
        _maxGutter = bodySize * MaxNoteGutterEm;
    }

    /// <summary>The reading order with every margin note block moved to its paragraph.</summary>
    public static List<int> Gather(List<OxTextSpan> spans, float pageWidth, List<int> order)
    {
        if (BodyFontSize(spans) is not { } bodySize) return order;
        var topToBottom = OxDenseColumns.SortedTopToBottom(spans);
        var lines = OxDenseColumns.GroupIntoLines(spans, topToBottom);
        var bodyLines = lines
            .Select(line => line.Where(index => OxDenseColumns.HasInk(spans[index]) && SizeKey(spans[index].FontSize) == SizeKey(bodySize)).ToList())
            .Where(line => Width(Extent(spans, line)) >= pageWidth * MinBodyLineWidthFraction)
            .ToList();
        if (bodyLines.Count == 0 || BodyLinePitch(spans, bodyLines, pageWidth) is not { } pitch) return order;

        var body = Extent(spans, bodyLines.SelectMany(line => line));
        var isBody = new bool[spans.Count];
        foreach (int index in bodyLines.SelectMany(line => line)) isBody[index] = true;
        var isNote = spans.Select(span => OxDenseColumns.HasInk(span) && OxPageAssembler.IsHorizontalLtr(span)
            && float.IsFinite(span.FontSize) && span.FontSize > 0.0f && span.FontSize <= bodySize * MaxNoteFontSizeFraction
            && (span.Bbox.Right < body.Left || span.Bbox.Left > body.Right)).ToArray();
        if (!isNote.Contains(true)) return order;

        var page = new OxMarginNotes(spans, isBody, isNote, body, pitch, bodySize);
        foreach (var (block, sideIsLeft) in page.MarginBlocks(topToBottom))
            order = page.MoveBeforeItsParagraph(block, sideIsLeft, order);
        return order;
    }

    // ── What the body is ────────────────────────────────────────────────────────

    /// <summary>The size most of the page's characters are set in.</summary>
    private static float? BodyFontSize(List<OxTextSpan> spans)
    {
        var sizes = new Dictionary<long, (float Size, int Chars, int Order)>();
        foreach (var span in spans)
        {
            if (!float.IsFinite(span.FontSize) || span.FontSize <= 0.0f || !OxDenseColumns.HasInk(span)) continue;
            int chars = 0;
            foreach (var rune in span.Text.EnumerateRunes())
                if (!Rune.IsWhiteSpace(rune)) chars++;
            long key = SizeKey(span.FontSize);
            sizes[key] = sizes.TryGetValue(key, out var seen)
                ? seen with { Chars = seen.Chars + chars }
                : (span.FontSize, chars, sizes.Count);
        }
        if (sizes.Count == 0) return null;
        return sizes.Values.OrderByDescending(size => size.Chars).ThenByDescending(size => size.Order).First().Size;
    }

    private static long SizeKey(float fontSize) =>
        float.IsFinite(fontSize) ? (long)MathF.Round(fontSize / FontSizeResolutionPts, MidpointRounding.AwayFromZero) : 0;

    /// <summary>The usual distance between the body's lines, or null when too few show it.</summary>
    private static float? BodyLinePitch(List<OxTextSpan> spans, List<List<int>> bodyLines, float pageWidth)
    {
        var running = bodyLines.SelectMany(line => SplitAtTabStops(spans, line))
            .Select(run => (Extent: Extent(spans, run), Lower: Lower(spans, run)))
            .Where(run => Width(run.Extent) >= pageWidth * MinBodyLineWidthFraction)
            .ToList();
        var steps = new List<float>();
        for (int at = 0; at < running.Count; at++)
        {
            Cancel.Every(at, 0xFF);
            var (left, right) = running[at].Extent;
            int below = running.FindIndex(at + 1, run => run.Extent.Left < right && run.Extent.Right > left);
            if (below < 0) continue;
            float step = running[at].Lower - running[below].Lower;
            if (float.IsFinite(step) && step > 0.0f) steps.Add(step);
        }
        if (steps.Count < MinPitchSteps) return null;
        steps.Sort();
        return steps[steps.Count / 2];
    }

    // ── What the notes are ──────────────────────────────────────────────────────

    /// <summary>The blocks of notes in either margin, topmost first.</summary>
    private List<(List<int> Block, bool SideIsLeft)> MarginBlocks(List<int> topToBottom)
    {
        var blocks = new List<(List<int> Block, bool SideIsLeft)>();
        foreach (bool sideIsLeft in new[] { true, false })
        {
            var notes = topToBottom.Where(index => _isNote[index] && (_spans[index].Bbox.Right < _bodyLeft) == sideIsLeft).ToList();
            foreach (var column in NoteColumns(notes))
                foreach (var block in NoteBlocks(column))
                    if (IsMarginColumn(block)) blocks.Add((block, sideIsLeft));
        }
        return blocks.OrderByDescending(block => Upper(_spans, block.Block)).ToList();
    }

    private List<List<int>> NoteColumns(List<int> notes)
    {
        var rank = new Dictionary<int, int>();
        foreach (int index in notes) rank[index] = rank.Count;

        var columns = new List<List<int>>();
        float columnRight = float.NegativeInfinity;
        foreach (int index in notes.OrderBy(index => _spans[index].Bbox.Left))
        {
            var span = _spans[index];
            if (columns.Count == 0 || span.Bbox.Left - columnRight >= MinTabStopGapEm * span.FontSize)
            {
                columns.Add(new List<int>());
                columnRight = span.Bbox.Right;
            }
            else
            {
                columnRight = MathF.Max(columnRight, span.Bbox.Right);
            }
            columns[^1].Add(index);
        }
        foreach (var column in columns) column.Sort((a, b) => rank[a].CompareTo(rank[b]));

        // A column of labels belongs to the column of text it numbers.
        for (int at = 1; at < columns.Count;)
        {
            Cancel.ThrowIfRequested();
            if (!Joins(columns[at - 1], columns[at]) && !Joins(columns[at], columns[at - 1])) { at++; continue; }
            columns[at - 1].AddRange(columns[at]);
            columns[at - 1].Sort((a, b) => rank[a].CompareTo(rank[b]));
            columns.RemoveAt(at);
            at = Math.Max(at - 1, 1);
        }
        return columns;
    }

    private bool Joins(List<int> column, List<int> other)
    {
        if (!HasLetter(other) || !AllOnLines(column, other.Select(index => _spans[index].Bbox.Y))) return false;
        if (HasLetter(column) || LineCount(column) <= 1) return true;
        return AllOnLines(column, NoteBlocks(other).Select(block => _spans[block[0]].Bbox.Y));
    }

    private bool AllOnLines(List<int> column, IEnumerable<float> lowerEdges)
    {
        var sorted = lowerEdges.Order().ToList();
        return column.TrueForAll(index =>
        {
            float y = _spans[index].Bbox.Y;
            int at = sorted.BinarySearch(y);
            if (at >= 0) return true;
            at = ~at;
            return (at < sorted.Count && MathF.Abs(sorted[at] - y) <= OxDenseColumns.LineYTolerancePts)
                || (at > 0 && MathF.Abs(sorted[at - 1] - y) <= OxDenseColumns.LineYTolerancePts);
        });
    }

    private bool HasLetter(List<int> column) => column.Exists(index => HasLetter(_spans[index]));

    private static bool HasLetter(OxTextSpan span)
    {
        foreach (var rune in span.Text.EnumerateRunes())
            if (Rune.IsLetter(rune)) return true;
        return false;
    }

    private int LineCount(List<int> column)
    {
        var lower = column.Select(index => _spans[index].Bbox.Y).Order().ToList();
        int lines = lower.Count > 0 ? 1 : 0;
        for (int i = 1; i < lower.Count; i++)
            if (lower[i] - lower[i - 1] > OxDenseColumns.LineYTolerancePts) lines++;
        return lines;
    }

    /// <summary>Consecutive lines set close together; a single line is not a block.</summary>
    private List<List<int>> NoteBlocks(List<int> notes)
    {
        var blocks = new List<List<List<int>>>();
        foreach (var line in OxDenseColumns.GroupIntoLines(_spans, notes))
        {
            if (blocks.Count > 0 && FollowsInOneBlock(Lower(_spans, blocks[^1][^1]), Upper(_spans, line), Height(line)))
                blocks[^1].Add(line);
            else
                blocks.Add(new List<List<int>> { line });
        }
        return blocks.Where(block => block.Count >= MinNoteBlockLines).Select(block => block.SelectMany(line => line).ToList()).ToList();
    }

    private static bool FollowsInOneBlock(float aboveLower, float belowUpper, float belowHeight) =>
        aboveLower - belowUpper <= belowHeight * MaxNoteLineGapFraction;

    /// <summary>Whether a block is a note rather than a table's column or a line run out of the body.</summary>
    private bool IsMarginColumn(List<int> block)
    {
        Cancel.ThrowIfRequested();
        var extent = Extent(_spans, block);
        bool sideIsLeft = extent.Right < _bodyLeft;
        if (Width(extent) > (_bodyRight - _bodyLeft) * MaxNoteBlockWidthFraction || !HasLetter(block)) return false;

        var inBlock = new HashSet<int>(block);
        var lines = OxDenseColumns.GroupIntoLines(_spans, block);
        foreach (int index in block)
            if (RunsIntoMeasure(_spans[index], sideIsLeft)) return false;
        if (HasRunOnLine(block, inBlock, lines, sideIsLeft, extent)) return false;

        int level = 0;
        foreach (var line in lines)
        {
            float lower = Lower(_spans, line);
            for (int index = 0; index < _spans.Count; index++)
            {
                var other = _spans[index];
                if (MathF.Abs(other.Bbox.Y - lower) > OxDenseColumns.LineYTolerancePts || inBlock.Contains(index)) continue;
                if (!(sideIsLeft ? other.Bbox.Right < _bodyLeft : other.Bbox.Left > _bodyRight) || !HasLetter(other)) continue;
                level++;
                break;
            }
        }
        return level * 2 <= lines.Count;
    }

    private bool RunsIntoMeasure(OxTextSpan note, bool sideIsLeft) => _spans.Exists(other =>
        MathF.Abs(other.Bbox.Y - note.Bbox.Y) <= OxDenseColumns.LineYTolerancePts
        && other.Bbox.Right >= _bodyLeft && other.Bbox.Left <= _bodyRight
        && SizeKey(other.FontSize) == SizeKey(note.FontSize)
        && !(sideIsLeft ? IsTabStop(note, other) : IsTabStop(other, note))
        && OxDenseColumns.HasInk(other));

    private bool HasRunOnLine(
        List<int> block, HashSet<int> inBlock, List<List<int>> lines, bool sideIsLeft, (float Left, float Right) extent)
    {
        if (lines.Count == 0) return false;
        float topLower = Lower(_spans, lines[0]), topHeight = Height(lines[0]);
        float blockLower = Lower(_spans, lines[^1]), blockUpper = Upper(_spans, block);
        var sizes = block.Select(index => SizeKey(_spans[index].FontSize)).ToHashSet();
        for (int index = 0; index < _spans.Count; index++)
        {
            var other = _spans[index];
            var bbox = other.Bbox;
            bool reaches = sideIsLeft
                ? MathF.Abs(bbox.Left - extent.Left) < MinTabStopGapEm * other.FontSize && bbox.Right >= _bodyLeft && bbox.Right < _bodyRight
                : MathF.Abs(bbox.Right - extent.Right) < MinTabStopGapEm * other.FontSize && bbox.Left <= _bodyRight && bbox.Left > _bodyLeft;
            if (!reaches || inBlock.Contains(index) || !sizes.Contains(SizeKey(other.FontSize)) || !OxDenseColumns.HasInk(other)) continue;
            if ((bbox.Y < blockLower - OxDenseColumns.LineYTolerancePts && FollowsInOneBlock(blockLower, UpperOf(other), bbox.Height))
                || (bbox.Y > topLower + OxDenseColumns.LineYTolerancePts && FollowsInOneBlock(bbox.Y, blockUpper, topHeight)))
                return true;
        }
        return false;
    }

    // ── Moving a block ──────────────────────────────────────────────────────────

    private List<int> MoveBeforeItsParagraph(List<int> block, bool sideIsLeft, List<int> order)
    {
        var inBlock = new HashSet<int>(block);
        int first = order.FindIndex(inBlock.Contains), last = order.FindLastIndex(inBlock.Contains);
        if (first < 0) return order;
        bool readAsOneRun = last - first + 1 == block.Count;

        if (Anchor(block, inBlock, sideIsLeft) is not { } nearest) return order;
        var rest = order.Where(index => !inBlock.Contains(index)).ToList();
        int anchor = rest.IndexOf(nearest);
        if (anchor < 0 || Paragraph(rest, anchor) is not { } range) return order;
        if (readAsOneRun && (first <= range.Start || first >= range.End)) return order;

        var paragraph = rest.GetRange(range.Start, range.End - range.Start).Where(index => !_isNote[index]).ToList();
        if (OxPageAssembler.RegionClassifier.Classify(_spans, paragraph) != OxPageAssembler.RegionClassifier.RegionClass.Prose
            || HasTabStop(paragraph))
            return order;

        rest.InsertRange(range.Start, block);
        return rest;
    }

    /// <summary>The body span beside the block's first line, with nothing printed between them.</summary>
    private int? Anchor(List<int> block, HashSet<int> inBlock, bool sideIsLeft)
    {
        var firstNote = _spans[block[0]];
        var extent = Extent(_spans, block);
        (float Near, float Far) Gap(OxTextSpan span) =>
            sideIsLeft ? (extent.Right, span.Bbox.Left) : (span.Bbox.Right, extent.Left);
        bool Beside(OxTextSpan span) => span.Bbox.Y < UpperOf(firstNote) && UpperOf(span) > firstNote.Bbox.Y;

        int nearest = -1;
        float gutter = float.PositiveInfinity;
        for (int index = 0; index < _spans.Count; index++)
        {
            if (!_isBody[index] || !Beside(_spans[index])) continue;
            var (near, far) = Gap(_spans[index]);
            if (far - near < gutter) (nearest, gutter) = (index, far - near);
        }
        if (nearest < 0 || !float.IsFinite(gutter) || gutter > _maxGutter) return null;

        var gap = Gap(_spans[nearest]);
        for (int index = 0; index < _spans.Count; index++)
        {
            var span = _spans[index];
            if (index != nearest && span.Bbox.Right > gap.Near && span.Bbox.Left < gap.Far && Beside(span)
                && !inBlock.Contains(index) && OxDenseColumns.HasInk(span))
                return null;
        }
        return nearest;
    }

    /// <summary>A run of consecutive slots of the reading order that make up one line.</summary>
    private sealed class OrderLine
    {
        public int Start, End;
        public float Baseline, Em, Left, Right;
        public bool AfterTab;

        public OrderLine(int slot, OxTextSpan span, bool afterTab)
        {
            (Start, End, AfterTab) = (slot, slot + 1, afterTab);
            (Baseline, Em, Left, Right) = (span.Bbox.Y, span.FontSize, span.Bbox.Left, span.Bbox.Right);
        }

        public void Absorb(OrderLine next)
        {
            End = next.End;
            if (next.Em > Em) (Em, Baseline) = (next.Em, next.Baseline);
            Left = MathF.Min(Left, next.Left);
            Right = MathF.Max(Right, next.Right);
        }
    }

    private (int Start, int End)? Paragraph(List<int> order, int anchor)
    {
        var lines = new List<OrderLine>();
        OxTextSpan? previous = null;
        for (int slot = 0; slot < order.Count; slot++)
        {
            Cancel.Every(slot, 0x3FF);
            if (_isNote[order[slot]]) continue;
            var span = _spans[order[slot]];
            bool sameLine = previous is not null && SameLine(previous, span);
            var next = new OrderLine(slot, span, afterTab: sameLine);
            if (sameLine && !IsTabStop(previous!, span)) lines[^1].Absorb(next);
            else lines.Add(next);
            previous = span;
        }

        // What follows a tab is the same line unless two columns run side by side there.
        var joined = new List<OrderLine>(lines.Count);
        var keep = lines.Select((line, at) => !line.AfterTab || SplitsColumns(lines, at)).ToList();
        for (int i = 0; i < lines.Count; i++)
        {
            if (!keep[i] && joined.Count > 0) joined[^1].Absorb(lines[i]);
            else joined.Add(lines[i]);
        }

        int found = joined.FindIndex(line => anchor >= line.Start && anchor < line.End);
        if (found < 0) return null;
        int first = found, last = found;
        while (first > 0 && ContinuesParagraph(joined[first - 1], joined[first])) first--;
        while (last + 1 < joined.Count && ContinuesParagraph(joined[last], joined[last + 1])) last++;
        return (joined[first].Start, joined[last].End);
    }

    private bool SplitsColumns(List<OrderLine> lines, int at) =>
        at >= 2 && at + 1 < lines.Count
        && ContinuesParagraph(lines[at - 2], lines[at - 1]) && ContinuesParagraph(lines[at], lines[at + 1])
        && lines[at - 2].Right < lines[at].Left && lines[at - 1].Right < lines[at + 1].Left
        && lines[at - 2].Right - lines[at - 2].Left >= lines[at].Right - lines[at].Left;

    private bool ContinuesParagraph(OrderLine above, OrderLine below)
    {
        float step = above.Baseline - below.Baseline;
        return step > 0.0f && step <= _maxStep
            && below.Left <= above.Left + MaxContinuedLineIndentEm * below.Em
            && below.Left >= above.Left - MaxContinuedLineOutdentEm * below.Em
            && above.Right >= below.Right - MaxLineEndShortfallFraction * (below.Right - below.Left);
    }

    private static bool SameLine(OxTextSpan a, OxTextSpan b)
    {
        float overlap = MathF.Min(UpperOf(a), UpperOf(b)) - MathF.Max(a.Bbox.Y, b.Bbox.Y);
        return MathF.Abs(a.Bbox.Y - b.Bbox.Y) <= OxDenseColumns.LineYTolerancePts
            || overlap >= MinSameLineOverlapFraction * MathF.Min(a.Bbox.Height, b.Bbox.Height);
    }

    // ── Geometry ────────────────────────────────────────────────────────────────

    private bool HasTabStop(List<int> paragraph)
    {
        var order = paragraph.Where(index => OxDenseColumns.HasInk(_spans[index])).OrderByDescending(index => _spans[index].Bbox.Y);
        return OxDenseColumns.GroupIntoLines(_spans, order).Exists(line => SplitAtTabStops(_spans, line).Count > 1);
    }

    private static List<List<int>> SplitAtTabStops(List<OxTextSpan> spans, List<int> line)
    {
        var runs = new List<List<int>>();
        for (int i = 0; i < line.Count; i++)
        {
            if (i == 0 || IsTabStop(spans[line[i - 1]], spans[line[i]])) runs.Add(new List<int>());
            runs[^1].Add(line[i]);
        }
        return runs;
    }

    private static bool IsTabStop(OxTextSpan left, OxTextSpan right) =>
        right.Bbox.Left - left.Bbox.Right >= MinTabStopGapEm * MathF.Max(left.FontSize, right.FontSize);

    private static (float Left, float Right) Extent(List<OxTextSpan> spans, IEnumerable<int> indices)
    {
        float left = float.PositiveInfinity, right = float.NegativeInfinity;
        foreach (int index in indices)
        {
            left = MathF.Min(left, spans[index].Bbox.Left);
            right = MathF.Max(right, spans[index].Bbox.Right);
        }
        return (left, right);
    }

    private static float Width((float Left, float Right) extent) => extent.Right - extent.Left;

    private static float Lower(List<OxTextSpan> spans, List<int> line)
    {
        float lower = float.PositiveInfinity;
        foreach (int index in line) lower = MathF.Min(lower, spans[index].Bbox.Y);
        return lower;
    }

    private static float Upper(List<OxTextSpan> spans, List<int> line)
    {
        float upper = float.NegativeInfinity;
        foreach (int index in line) upper = MathF.Max(upper, UpperOf(spans[index]));
        return upper;
    }

    private float Height(List<int> line)
    {
        float height = 0.0f;
        foreach (int index in line) height = MathF.Max(height, _spans[index].Bbox.Height);
        return height;
    }

    private static float UpperOf(OxTextSpan span) => span.Bbox.Y + span.Bbox.Height;
}
