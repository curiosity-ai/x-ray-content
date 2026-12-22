namespace XRay.Content.Internal.Pdf;

/// <summary>
/// Joins a raised or lowered run that ended up in another paragraph to the line of the run it is set
/// against, once paragraphs are grouped, and joins the two halves of a row such a run had cut apart.
/// Ported from <c>xberg/src/pdf/structure/pipeline/stray_scripts.rs</c>. The runs of a nested stack
/// (<see cref="PdfScriptStack"/>) stand behind their base already and take no part.
/// </summary>
internal static class PdfStrayScripts
{
    private const float RowFontTolerancePts = 1.5f;
    private const float NearestBaseTieEm = 0.1f;
    private const float ScriptRowSizeRatio = 0.8f;
    private const float DisplacedMinOffsetEm = 0.25f;
    private const float DisplacedMaxOffsetEm = 2.0f;
    private const float BesideGlyphGapEm = 1.0f;
    private const float RowBaselineTolerance = 0.5f;
    private const float RowMaxOverlapEm = 0.15f;

    /// <summary>
    /// Moves the scripts. Returns the pairs of paragraphs (by identity) that a now empty paragraph
    /// stood between; they do not continue each other.
    /// </summary>
    public static HashSet<(PdfParagraph, PdfParagraph)> Join(List<PdfParagraph> paragraphs)
    {
        var breaks = new HashSet<(PdfParagraph, PdfParagraph)>();
        var segments = new List<SegmentData>();
        var owner = new List<int>();
        for (int p = 0; p < paragraphs.Count; p++)
            foreach (var line in paragraphs[p].Lines)
                foreach (var segment in line.Segments)
                {
                    if (Math.Abs(segment.RotationDegrees) > float.Epsilon || PdfMathSentinels.In(segment.Text)) return breaks;
                    segments.Add(segment);
                    owner.Add(p);
                }
        if (segments.Count < 2) return breaks;

        var parents = Parents(segments);
        var children = new Dictionary<int, List<int>>();
        for (int i = 0; i < parents.Length; i++)
            if (parents[i] >= 0)
            {
                if (!children.TryGetValue(parents[i], out var list)) children[parents[i]] = list = new();
                list.Add(i);
            }
        foreach (var (parent, scripts) in children)
        {
            float line = segments[parent].UprightBaseline();
            // A raised script reads before a lowered one that starts at the same place.
            var ordered = scripts.OrderBy(i => segments[i].UprightAdvanceExtent().Start)
                .ThenBy(i => segments[i].UprightBaseline() <= line).ToList();
            scripts.Clear();
            scripts.AddRange(ordered);
        }

        var inserted = new Dictionary<SegmentData, List<SegmentData>>(ReferenceEqualityComparer.Instance);
        var moved = new HashSet<SegmentData>(ReferenceEqualityComparer.Instance);
        var touched = new HashSet<int>();
        var marked = new Dictionary<int, HashSet<SegmentData>>();
        foreach (int root in children.Keys.Where(i => parents[i] < 0).Order())
        {
            // The parent of a script is always the larger run, so this walk ends.
            var members = new List<int>();
            var open = new Stack<int>(Enumerable.Reverse(children[root]));
            while (open.TryPop(out int member))
            {
                members.Add(member);
                if (children.TryGetValue(member, out var nested))
                    foreach (int n in Enumerable.Reverse(nested)) open.Push(n);
            }
            if (members.TrueForAll(m => owner[m] == owner[root]) && members.Exists(m => MarkedInPlace(m))) continue;
            inserted[segments[root]] = members.ConvertAll(m => segments[m]);
            touched.Add(owner[root]);
            foreach (int m in members) { moved.Add(segments[m]); touched.Add(owner[m]); }
        }
        if (inserted.Count > 0) Rebuild(paragraphs, moved, inserted, touched, breaks);
        return breaks;

        bool MarkedInPlace(int index)
        {
            int p = owner[index];
            if (!marked.TryGetValue(p, out var scripts))
            {
                var own = paragraphs[p].Lines.SelectMany(l => l.Segments).ToList();
                var kinds = PdfScripts.Of(own);
                marked[p] = scripts = new(ReferenceEqualityComparer.Instance);
                for (int i = 0; i < own.Count; i++) if (kinds[i].Kind != PdfScripts.Kind.None) scripts.Add(own[i]);
            }
            return scripts.Contains(segments[index]);
        }
    }

    // ── which run a script belongs to ───────────────────────────────────────────

    private static int[] Parents(List<SegmentData> segments)
    {
        var parents = new int[segments.Count];
        Array.Fill(parents, -1);
        float largest = 0;
        foreach (var segment in segments) if (float.IsFinite(segment.FontSize)) largest = Math.Max(largest, segment.FontSize);
        var stacked = Stacked(segments);
        var ends = Sorted(segments, s => s.UprightInkExtent().End, stacked);
        var lines = Sorted(segments, s => s.UprightBaseline());
        foreach (var unit in Units(segments, largest, stacked))
        {
            Cancel.ThrowIfRequested();
            int parent = BaseOf(segments, ends, lines, largest, unit);
            if (parent >= 0) foreach (int member in unit) parents[member] = parent;
        }
        return parents;
    }

    /// <summary>The bases and members of nested stacks, or null when there are none.</summary>
    private static bool[]? Stacked(List<SegmentData> segments)
    {
        bool[]? stacked = null;
        for (int i = 0; i < segments.Count; i++)
        {
            if (PdfScriptStack.MembersAt(segments, i) is not { } members) continue;
            stacked ??= new bool[segments.Count];
            stacked[i] = true;
            foreach (int member in members) stacked[member] = true;
        }
        return stacked;
    }

    private static (float At, int Index)[] Sorted(
        List<SegmentData> segments, Func<SegmentData, float> at, bool[]? without = null)
    {
        var sorted = new List<(float At, int Index)>(segments.Count);
        for (int i = 0; i < segments.Count; i++)
            if (without?[i] != true && at(segments[i]) is var value && float.IsFinite(value)) sorted.Add((value, i));
        sorted.Sort();
        return sorted.ToArray();
    }

    private static IEnumerable<int> Within((float At, int Index)[] sorted, float low, float high)
    {
        int lo = 0, hi = sorted.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (sorted[mid].At < low) lo = mid + 1;
            else hi = mid;
        }
        for (; lo < sorted.Length && sorted[lo].At <= high; lo++) yield return sorted[lo].Index;
    }

    /// <summary>
    /// Runs at one size on one line, each starting where the one before ends. A unit that touches
    /// two runs on one side is left out whole.
    /// </summary>
    private static List<List<int>> Units(List<SegmentData> segments, float largest, bool[]? stacked)
    {
        var starts = Sorted(segments, s => s.UprightAdvanceExtent().Start, stacked);
        var next = new int[segments.Count];
        Array.Fill(next, -1);
        var joins = new int[segments.Count];
        var forked = new bool[segments.Count];
        foreach (var (_, index) in starts)
        {
            Cancel.Every(index, 0xFF);
            float end = segments[index].UprightAdvanceExtent().End;
            foreach (int other in Within(starts, end - largest * PdfScripts.PieceMaxOverlapEm, end + largest * PdfScripts.PieceMaxGapEm))
            {
                if (other == index || !PdfScripts.Abuts(segments[index], segments[other])) continue;
                if (next[index] < 0) next[index] = other;
                else { forked[index] = true; break; }
            }
            if (forked[index]) next[index] = -1;
            else if (next[index] >= 0) joins[next[index]]++;
        }
        var units = new List<List<int>>();
        foreach (var (_, first) in starts)
        {
            if (joins[first] != 0) continue;
            var unit = new List<int> { first };
            bool whole = !forked[first];
            while (whole && next[unit[^1]] is var following and >= 0)
            {
                whole = unit.Count < PdfScripts.UnitMaxRuns && !unit.Contains(following)
                    && joins[following] == 1 && !forked[following];
                unit.Add(following);
            }
            if (whole) units.Add(unit);
        }
        return units;
    }

    /// <summary>
    /// The run whose right edge lies nearest the unit's start, of those it is sized and shifted to
    /// belong to; -1 when that is ambiguous or when other text of that line lies in between.
    /// </summary>
    private static int BaseOf(
        List<SegmentData> segments, (float At, int Index)[] ends, (float At, int Index)[] lines, float largest, List<int> unit)
    {
        var head = segments[unit[0]];
        float start = head.UprightAdvanceExtent().Start;
        if (!float.IsFinite(start)) return -1;
        float reach = largest * PdfScripts.EdgeMaxOffsetEm;
        int parent = -1;
        float nearest = float.MaxValue, second = float.MaxValue;
        foreach (int candidate in Within(ends, start - reach, start + reach))
        {
            var run = segments[candidate];
            if (!(run.FontSize > head.FontSize) || unit.Contains(candidate) || !PdfScripts.IsSizedAndShifted(run, head)) continue;
            float distance = Math.Abs(start - run.UprightInkExtent().End);
            if (distance < nearest) (second, nearest, parent) = (nearest, distance, candidate);
            else second = Math.Min(second, distance);
        }
        if (parent < 0) return -1;
        var carrier = segments[parent];
        float size = carrier.FontSize;
        if (second - nearest <= size * NearestBaseTieEm || nearest > size * PdfScripts.EdgeMaxOffsetEm
            || !PdfScripts.IsUnitOf(carrier, unit.ConvertAll(m => segments[m]))) return -1;

        var last = segments[unit[^1]];
        var (carrierStart, carrierEnd) = carrier.UprightAdvanceExtent();
        var (inkStart, inkEnd) = carrier.UprightInkExtent();
        float unitEnd = last.UprightAdvanceExtent().End, line = carrier.UprightBaseline();
        float margin = size * PdfScripts.EdgeMaxOffsetEm, touch = size * PdfScripts.EdgeMinShiftEm;
        bool lone = carrier.Text.Count(c => !char.IsWhiteSpace(c)) == 1;
        bool onOwnLine = false, displaced = false;
        float band = lone ? Math.Max(largest, size * DisplacedMaxOffsetEm) : largest;
        foreach (int index in Within(lines, line - band, line + band))
        {
            var run = segments[index];
            if (ReferenceEquals(run, carrier)) continue;
            if (PdfScripts.OpensStack(carrier, last, run)) return -1;
            var (left, right) = run.UprightAdvanceExtent();
            float offset = Math.Abs(run.UprightBaseline() - line);
            if (run.FontSize > head.FontSize && offset <= touch)
            {
                bool spans = left < start - margin && right > start + margin
                    && Math.Min(right, inkEnd) - Math.Max(left, inkStart) <= margin;
                bool interposed = left > inkStart + touch && left < start - touch;
                bool crossed = left > start + touch && left < unitEnd - touch;
                if (spans || interposed || crossed) return -1;
            }
            if (!lone || Math.Abs(run.FontSize - size) > size * PdfScripts.PieceTolerance
                || !(left < carrierEnd + size * BesideGlyphGapEm && right > carrierStart - size * BesideGlyphGapEm)) continue;
            string text = run.Text.Trim();
            bool touchingLetter = text.Length == 1 && char.IsLetter(text[0]) && right > carrierStart - touch && left < carrierEnd + touch;
            onOwnLine |= offset <= touch && !touchingLetter;
            displaced |= (right <= carrierStart || left >= carrierEnd)
                && offset > size * DisplacedMinOffsetEm && offset <= size * DisplacedMaxOffsetEm;
        }
        // One glyph set off the line of the text beside it (an integral) carries limits, not scripts.
        return lone && displaced && !onOwnLine ? -1 : parent;
    }

    // ── paragraphs ──────────────────────────────────────────────────────────────

    private static void Rebuild(
        List<PdfParagraph> paragraphs, HashSet<SegmentData> moved,
        Dictionary<SegmentData, List<SegmentData>> inserted, HashSet<int> touched,
        HashSet<(PdfParagraph, PdfParagraph)> breaks)
    {
        var joined = new List<PdfParagraph>(paragraphs.Count);
        bool emptied = false;
        for (int p = 0; p < paragraphs.Count; p++)
        {
            var paragraph = paragraphs[p];
            if (touched.Contains(p))
            {
                foreach (var line in paragraph.Lines)
                {
                    var kept = new List<SegmentData>(line.Segments.Count);
                    foreach (var segment in line.Segments)
                    {
                        if (moved.Contains(segment)) continue;
                        kept.Add(segment);
                        if (inserted.TryGetValue(segment, out var scripts)) kept.AddRange(scripts);
                    }
                    line.Segments = kept;
                }
                paragraph.Lines.RemoveAll(line => line.Segments.Count == 0);
                if (paragraph.Lines.Count == 0) { emptied = true; continue; }
                Refresh(paragraph);
            }
            if (emptied && joined.Count > 0)
            {
                var previous = joined[^1];
                emptied = false;
                if (ContinuesRow(previous, paragraph))
                {
                    previous.Lines[^1].Segments.AddRange(paragraph.Lines[0].Segments);
                    previous.Lines.AddRange(paragraph.Lines.Skip(1));
                    Refresh(previous);
                    continue;
                }
                float before = DominantSize(previous), after = DominantSize(paragraph);
                if (before > 0 && after > 0 && Math.Min(before, after) > Math.Max(before, after) * ScriptRowSizeRatio)
                    breaks.Add((previous, paragraph));
            }
            emptied = false;
            joined.Add(paragraph);
        }
        paragraphs.Clear();
        paragraphs.AddRange(joined);
    }

    internal static void Refresh(PdfParagraph paragraph)
    {
        paragraph.Text = "";
        paragraph.WordCount = PdfStructure.ComputeWordCount("", paragraph.Lines);
        if (paragraph.BlockBbox is not null) paragraph.BlockBbox = PdfStructure.ParagraphGeometryBbox(paragraph);
    }

    private static float DominantSize(PdfParagraph paragraph)
    {
        var sizes = new Dictionary<float, int>();
        foreach (var segment in paragraph.Lines.SelectMany(line => line.Segments))
        {
            int count = segment.Text.Count(c => !char.IsWhiteSpace(c));
            if (count > 0 && float.IsFinite(segment.FontSize))
                sizes[segment.FontSize] = sizes.GetValueOrDefault(segment.FontSize) + count;
        }
        return sizes.Count == 0 ? 0 : sizes.MaxBy(s => (s.Value, s.Key)).Key;
    }

    /// <summary>Whether a paragraph opens on the row the one before ends on, in the same type.</summary>
    private static bool ContinuesRow(PdfParagraph previous, PdfParagraph next)
    {
        var first = next.Lines[0].Segments[0];
        var row = previous.Lines[^1].Segments;
        float line = first.UprightBaseline();
        SegmentData? last = null;
        float end = float.MinValue;
        foreach (var segment in row)
        {
            float right = segment.UprightAdvanceExtent().End;
            end = Math.Max(end, right);
            if (Math.Abs(segment.UprightBaseline() - line) <= RowBaselineTolerance
                && (last is null || right >= last.UprightAdvanceExtent().End)) last = segment;
        }
        float start = first.UprightAdvanceExtent().Start;
        return last is not null
            && previous.HeadingLevel == next.HeadingLevel && !next.IsListItem && previous.IsCodeBlock == next.IsCodeBlock
            && last.AssignedRole == first.AssignedRole && last.IsBold == first.IsBold && last.IsMonospace == first.IsMonospace
            && Math.Abs(last.FontSize - first.FontSize) <= RowFontTolerancePts
            && float.IsFinite(start) && float.IsFinite(end) && start >= end - first.FontSize * RowMaxOverlapEm;
    }
}
