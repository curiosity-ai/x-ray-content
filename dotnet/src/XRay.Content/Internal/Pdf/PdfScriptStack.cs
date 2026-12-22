using System.Text;
using XRay.Content.Internal.PdfOxide;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// Nested script stacks: which runs around a base are scripts on scripts (<c>e^{-c_1 τ}</c>), which of
/// them each one hangs from, and the order they read in.
/// Ported from <c>xberg-native-pdf/src/extractors/text/script_stack.rs</c>, <c>ordering_script_stacks</c>
/// (<c>ordering_snap.rs</c>) and <c>place_script_stacks_after_bases</c>, <c>script_stack_members</c> and
/// <c>adjacent_outer_sign_parent</c> (<c>xberg/src/pdf/structure/pipeline.rs</c>).
/// </summary>
internal static class PdfScriptStack
{
    private const float MaxShiftEm = 0.5f;
    private const float MaxGapEm = 0.25f;
    private const float MinBaseSizeFactor = 1.15f;
    private const float MinDisplacementEm = 0.1f;
    private const float MinSizeStep = 0.1f;
    private const int MaxMembers = 8;
    private const float MinFractionOverlap = 0.5f;
    private const float MinFractionSeparationEm = 0.5f;
    private const float MaxParentOverlapEm = 0.1f;
    private const float MaxFractionPartShiftEm = 1.0f;
    /// <summary>The reach of a single mark (<c>SnapReach::ORDERING</c>).</summary>
    private const float SingleMarkShiftEm = 0.35f;
    private const float RowMaxBaselineFontFactor = 0.5f;

    /// <summary>One more than the longest stack, so that a longer one is refused and not cut short.</summary>
    public const int Window = MaxMembers + 1;

    /// <summary>One run as the stack rule sees it.</summary>
    public readonly record struct Span(string Text, float X, float Baseline, float Width, float FontSize)
    {
        public float End => X + Width;

        public static Span Of(SegmentData segment)
        {
            var (start, end) = segment.UprightAdvanceExtent();
            return new Span(segment.Text, start, segment.UprightBaseline(), end - start, segment.FontSize);
        }
    }

    // ── the rule ────────────────────────────────────────────────────────────────

    /// <summary>
    /// The candidates (sorted by x) that are members of the stack on <paramref name="root"/>, or none.
    /// A stack is two to eight compact runs of at least two sizes, each beside the one before, one of
    /// them further off the line than a single mark goes; a fraction in an exponent is no stack.
    /// </summary>
    public static List<int> MembersOf(in Span root, ReadOnlySpan<Span> candidates)
    {
        var members = new List<int>();
        float size = root.FontSize;
        if (!(size > 0f) || !CarriesScript(root.Text)) return members;

        float edge = root.End;
        int first = FirstFrom(candidates, edge - size * MaxGapEm);
        float smallest = float.MaxValue, largest = 0f;
        bool outOfReach = false;
        for (int i = first; i < candidates.Length; i++)
        {
            ref readonly var c = ref candidates[i];
            if (c.X > edge + size * MaxGapEm) break;
            float shift = Math.Abs(c.Baseline - root.Baseline);
            if (!(size >= c.FontSize * MinBaseSizeFactor) || !(shift > size * MinDisplacementEm)
                || !(shift <= size * MaxShiftEm) || !IsCompact(c)) continue;
            members.Add(i);
            edge = Math.Max(edge, c.End);
            smallest = Math.Min(smallest, c.FontSize);
            largest = Math.Max(largest, c.FontSize);
            outOfReach |= shift > size * SingleMarkShiftEm;
        }
        if (members.Count is < 2 or > MaxMembers || !outOfReach || largest - smallest <= largest * MinSizeStep)
        {
            members.Clear();
            return members;
        }
        int end = FirstFrom(candidates, edge);
        if (HoldsFraction(root, candidates, members, first, end))
        {
            members.Clear();
            return members;
        }
        IncludeOuterSigns(root, candidates, first, end, members);
        return members;
    }

    private static int FirstFrom(ReadOnlySpan<Span> sorted, float x)
    {
        int lo = 0, hi = sorted.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (sorted[mid].X < x) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    /// <summary>A large operator is followed by its body, not by scripts.</summary>
    private static bool CarriesScript(string text)
    {
        var trimmed = text.AsSpan().TrimEnd();
        return trimmed.Length > 0
            && (trimmed[^1] is ')' or ']' or '}'
                || (Rune.DecodeLastFromUtf16(trimmed, out var last, out _) == System.Buffers.OperationStatus.Done
                    && Rune.IsLetterOrDigit(last)));
    }

    private static bool IsCompact(in Span run) =>
        run.FontSize > 0f && !string.IsNullOrWhiteSpace(run.Text)
        && !PdfScriptOrder.IsListMarker(run.Text) && !PdfScriptOrder.IsPhrase(run.Text)
        && !HasLargeDelimiterPiece(run.Text);

    /// <summary>A piece of a stretched bracket, an integral extension or an under- or overbracket spans its line.</summary>
    private static bool HasLargeDelimiterPiece(string text)
    {
        foreach (char c in text)
            if (c is '\u2320' or '\u2321' or (>= '\u239B' and <= '\u23B6') or (>= '\u23DC' and <= '\u23E1')) return true;
        return false;
    }

    /// <summary>
    /// Whether a member and another run of its size share an x range at two heights without the base's
    /// line between them: a numerator over its denominator.
    /// </summary>
    private static bool HoldsFraction(in Span root, ReadOnlySpan<Span> candidates, List<int> members, int first, int end)
    {
        float size = root.FontSize;
        foreach (int m in members)
        {
            ref readonly var member = ref candidates[m];
            for (int p = first; p < end; p++)
            {
                if (p == m) continue;
                ref readonly var partner = ref candidates[p];
                float shift = partner.Baseline - root.Baseline;
                float overlap = Math.Min(member.End, partner.End) - Math.Max(member.X, partner.X);
                if (size >= partner.FontSize * MinBaseSizeFactor
                    && Math.Abs(shift) <= size * MaxFractionPartShiftEm
                    && (Math.Abs(shift) <= size * MinDisplacementEm || shift * (member.Baseline - root.Baseline) > 0f)
                    && Math.Abs(member.FontSize - partner.FontSize) <= Math.Max(member.FontSize, partner.FontSize) * MinSizeStep
                    && overlap > Math.Min(member.Width, partner.Width) * MinFractionOverlap
                    && Math.Abs(member.Baseline - partner.Baseline)
                        > Math.Min(member.FontSize, partner.FontSize) * MinFractionSeparationEm
                    && IsCompact(partner))
                    return true;
            }
        }
        return false;
    }

    private static bool IsSign(string text) => text.AsSpan().Trim() is "+" or "\u2212";

    /// <summary>
    /// A sign too far off the base's line that abuts its own parent, when its counterpart on the other
    /// side of the line is a member.
    /// </summary>
    private static void IncludeOuterSigns(in Span root, ReadOnlySpan<Span> candidates, int first, int end, List<int> members)
    {
        int roots = members.Count;
        for (int i = first; i < end && members.Count < MaxMembers; i++)
        {
            ref readonly var sign = ref candidates[i];
            if (!(sign.FontSize > 0f) || Math.Abs(sign.Baseline - root.Baseline) <= root.FontSize * MaxShiftEm
                || !IsSign(sign.Text)) continue;
            bool paired = false, hangs = false;
            for (int r = 0; r < roots; r++)
            {
                ref readonly var other = ref candidates[members[r]];
                paired |= IsSign(other.Text)
                    && (other.Baseline - root.Baseline) * (sign.Baseline - root.Baseline) < 0f
                    && Math.Abs(other.X - sign.X) <= sign.FontSize * MaxParentOverlapEm
                    && Math.Abs(other.FontSize - sign.FontSize) <= sign.FontSize * MinSizeStep;
                float rise = sign.Baseline - other.Baseline;
                hangs |= other.FontSize >= sign.FontSize * MinBaseSizeFactor
                    && rise * (other.Baseline - root.Baseline) > 0f
                    && Math.Abs(rise) > other.FontSize * MinDisplacementEm
                    && Math.Abs(rise) <= other.FontSize * MaxShiftEm
                    && other.X < sign.X
                    && Math.Abs(sign.X - other.End) <= other.FontSize * MaxParentOverlapEm
                    && EndsAlphanumeric(other.Text);
            }
            if (paired && hangs) members.Add(i);
        }
        members.Sort();
    }

    private static bool EndsAlphanumeric(string text) =>
        Rune.DecodeLastFromUtf16(text.AsSpan().Trim(), out var last, out _) == System.Buffers.OperationStatus.Done
        && Rune.IsLetterOrDigit(last);

    /// <summary>
    /// For each member (sorted by x) the larger member on its side of the base's line that ends where it
    /// starts, or -1 for a script of the base itself.
    /// </summary>
    public static int[] ParentsOf(in Span root, ReadOnlySpan<Span> members)
    {
        float reach = root.FontSize * MaxGapEm, overlap = root.FontSize * MaxParentOverlapEm;
        var parents = new int[members.Length];
        for (int i = 0; i < parents.Length; i++)
        {
            ref readonly var member = ref members[i];
            parents[i] = -1;
            float nearest = float.PositiveInfinity;
            for (int p = 0; p < members.Length; p++)
            {
                ref readonly var parent = ref members[p];
                float gap = member.X - parent.End;
                if (parent.FontSize >= member.FontSize * MinBaseSizeFactor && parent.X < member.X
                    && gap >= -overlap && gap <= reach && Math.Abs(gap) < nearest
                    && (parent.Baseline - root.Baseline) * (member.Baseline - root.Baseline) > 0f)
                    (parents[i], nearest) = (p, Math.Abs(gap));
            }
        }
        return parents;
    }

    /// <summary>
    /// The order a stack reads in. Without a script of a script, the raised runs are one group and the
    /// lowered ones another, and the one that starts first comes first. With one, the scripts below the
    /// line and what hangs on them come first, unless that joins more neighbouring groups into one run
    /// of markup than the other order does.
    /// </summary>
    public static List<int> ReadingOrder(in Span root, ReadOnlySpan<Span> members)
    {
        var parents = ParentsOf(root, members);
        float line = root.Baseline;
        var raised = new List<int>();
        var lowered = new List<int>();
        bool nested = false;
        for (int i = 0; i < parents.Length; i++)
        {
            nested |= parents[i] >= 0;
            if (parents[i] < 0) (members[i].Baseline > line ? raised : lowered).Add(i);
        }
        if (!nested)
        {
            bool loweredStartsFirst = raised.Count > 0 && lowered.Count > 0 && members[lowered[0]].X < members[raised[0]].X;
            var (one, other) = loweredStartsFirst ? (lowered, raised) : (raised, lowered);
            one.AddRange(other);
            return one;
        }

        var isRaised = new bool[parents.Length];
        for (int i = 0; i < parents.Length; i++)
            isRaised[i] = members[i].Baseline > (parents[i] >= 0 ? members[parents[i]].Baseline : line);
        var raisedFirst = Grouped(raised, lowered);
        var loweredFirst = Grouped(lowered, raised);
        int raisedFused = Fused(raisedFirst), loweredFused = Fused(loweredFirst);
        var chosen = raisedFused < loweredFused || (raisedFused == loweredFused && loweredFused > 0) ? raisedFirst : loweredFirst;
        var order = new List<int>(parents.Length);
        foreach (var group in chosen) order.AddRange(group);
        return order;

        List<List<int>> Grouped(List<int> one, List<int> other)
        {
            var groups = new List<List<int>>(one.Count + other.Count);
            foreach (int index in one) groups.Add(Visit(index, new List<int>()));
            foreach (int index in other) groups.Add(Visit(index, new List<int>()));
            return groups;
        }

        // A parent is always the larger run, so this recursion is at most one level per member.
        List<int> Visit(int index, List<int> group)
        {
            group.Add(index);
            for (int child = 0; child < parents.Length; child++)
                if (parents[child] == index) Visit(child, group);
            return group;
        }

        int Fused(List<List<int>> groups)
        {
            int fused = 0;
            for (int g = 1; g < groups.Count; g++)
                if (groups[g - 1].Count > 1 && isRaised[groups[g - 1][^1]] == isRaised[groups[g][0]]) fused++;
            return fused;
        }
    }

    // ── on a page ───────────────────────────────────────────────────────────────

    /// <summary>
    /// The stacks among the runs of a page: each base with its members in x order. The largest base
    /// claims its members first. A run that is itself a single mark of another carries no stack.
    /// </summary>
    public static List<(int Base, List<int> Members)> StacksOf(IReadOnlyList<SegmentData> segments)
    {
        var stacks = new List<(int, List<int>)>();
        int n = segments.Count;
        float largest = 0f;
        for (int i = 0; i < n; i++) largest = Math.Max(largest, segments[i].FontSize);

        // Most pages hold no two sizes of short runs below their largest one, and end here.
        float smallest = float.MaxValue, second = 0f;
        int count = 0;
        for (int i = 0; i < n; i++)
        {
            if (!IsMemberSized(segments[i], largest)) continue;
            smallest = Math.Min(smallest, segments[i].FontSize);
            second = Math.Max(second, segments[i].FontSize);
            count++;
        }
        if (count < 2 || second - smallest <= second * MinSizeStep) return stacks;

        var spans = new Span[n];
        var order = new int[count];
        for (int i = 0, at = 0; i < n; i++)
        {
            spans[i] = Span.Of(segments[i]);
            if (IsMemberSized(segments[i], largest)) order[at++] = i;
        }
        Array.Sort(order, (a, b) => spans[a].X.CompareTo(spans[b].X) is var c and not 0 ? c : a.CompareTo(b));
        var candidates = Array.ConvertAll(order, i => spans[i]);

        var bases = new List<int>();
        for (int i = 0; i < n; i++)
            if (spans[i].FontSize >= smallest * MinBaseSizeFactor && CarriesScript(spans[i].Text)) bases.Add(i);
        bases.Sort((a, b) => spans[b].FontSize.CompareTo(spans[a].FontSize) is var c and not 0 ? c : a.CompareTo(b));

        (float Y, int Index)?[]? marks = null;
        var claimed = new bool[n];
        for (int b = 0; b < bases.Count; b++)
        {
            Cancel.Every(b, 0xFF);
            int root = bases[b];
            if (claimed[root]) continue;
            var members = MembersOf(spans[root], candidates);
            if (members.Count == 0) continue;
            for (int m = 0; m < members.Count; m++) members[m] = order[members[m]];
            if (members.Exists(m => claimed[m])) continue;
            marks ??= PdfScriptOrder.Bases(Array.ConvertAll(spans, s => new OxTextSpan
            {
                Text = s.Text, Bbox = new OxRect(s.X, s.Baseline, s.Width, s.FontSize), FontSize = s.FontSize,
            }).ToList());
            if (marks[root] is not null) continue;
            foreach (int m in members) claimed[m] = true;
            stacks.Add((root, members));
        }
        return stacks;

        static bool IsMemberSized(SegmentData segment, float largest) =>
            segment.FontSize > 0f && largest >= segment.FontSize * MinBaseSizeFactor
            && segment.Text.Length <= 16 && IsCompact(new Span(segment.Text, 0f, 0f, 0f, segment.FontSize));
    }

    /// <summary>
    /// Puts the members of each stack right behind their base, in reading order: on their own
    /// baselines reading order leaves them among the neighbouring rows. A page with a turned run
    /// stays as it is.
    /// </summary>
    public static List<SegmentData> PlaceAfterBases(List<SegmentData> segments)
    {
        foreach (var segment in segments) if (!segment.IsUnrotated) return segments;
        var stacks = StacksOf(segments);
        if (stacks.Count == 0) return segments;

        var afterBase = new Dictionary<int, List<int>>(stacks.Count);
        var moved = new bool[segments.Count];
        foreach (var (root, members) in stacks)
        {
            var spans = members.ConvertAll(m => Span.Of(segments[m])).ToArray();
            afterBase[root] = ReadingOrder(Span.Of(segments[root]), spans).ConvertAll(i => members[i]);
            foreach (int m in members) moved[m] = true;
        }
        foreach (var (root, members) in stacks.OrderBy(s => s.Base))
        {
            if (root < 2 || afterBase.ContainsKey(root - 1)
                || !afterBase[root].Exists(m => ExceedsRowReach(segments[root], segments[m]))) continue;
            int sign = PrecedingScriptSign(segments, moved, root);
            if (sign < 0) continue;
            moved[sign] = true;
            afterBase[root - 1] = new List<int> { sign };
        }

        var placed = new List<SegmentData>(segments.Count);
        for (int i = 0; i < segments.Count; i++)
        {
            if (moved[i]) continue;
            placed.Add(segments[i]);
            if (afterBase.Remove(i, out var members)) foreach (int m in members) placed.Add(segments[m]);
        }
        // Members whose base is itself a member of another stack.
        foreach (int m in afterBase.Values.SelectMany(members => members).Order()) placed.Add(segments[m]);
        return placed;
    }

    public static bool ExceedsRowReach(SegmentData root, SegmentData member) =>
        Math.Abs(member.UprightBaseline() - root.UprightBaseline()) > root.FontSize * RowMaxBaselineFontFactor;

    /// <summary>
    /// The one sign after a stack that belongs to the script before the stack's base, sorted there
    /// because it sits below the row; -1 when there is none or more than one.
    /// </summary>
    private static int PrecedingScriptSign(List<SegmentData> segments, bool[] moved, int root)
    {
        var parent = segments[root - 1];
        if (moved[root - 1] || !PdfScriptRun.IsScriptRunOf(segments[root - 2], parent)) return -1;
        float start = segments[root].UprightAdvanceExtent().Start;
        int found = -1;
        for (int i = root + 1; i < segments.Count && i <= root + Window; i++)
        {
            var sign = segments[i];
            if (moved[i] || !IsSign(sign.Text) || !(sign.UprightAdvanceExtent().End <= start)
                || !PdfScriptRun.IsScriptRunOf(parent, sign)) continue;
            if (found >= 0) return -1;
            found = i;
        }
        return found;
    }

    // ── in a run of segments ────────────────────────────────────────────────────

    /// <summary>
    /// The members of the stack on <paramref name="root"/> among the runs right after it, by index in x
    /// order, or null.
    /// </summary>
    public static List<int>? MembersAt(IReadOnlyList<SegmentData> segments, int root) =>
        MembersAt(segments, root, keepOuterSigns: false);

    private static List<int>? MembersAt(IReadOnlyList<SegmentData> segments, int root, bool keepOuterSigns)
    {
        var carrier = segments[root];
        int end = Math.Min(segments.Count, root + 1 + Window);
        float limit = carrier.FontSize / MinBaseSizeFactor, smallest = float.MaxValue, largest = 0f;
        int smaller = 0;
        for (int i = root + 1; i < end; i++)
        {
            float size = segments[i].FontSize;
            if (!(size > 0f) || size > limit * 1.001f) continue;
            smaller++;
            smallest = Math.Min(smallest, size);
            largest = Math.Max(largest, size);
        }
        if (smaller < 2 || largest - smallest <= largest * MinSizeStep) return null;

        var order = new int[end - root - 1];
        for (int i = 0; i < order.Length; i++) order[i] = root + 1 + i;
        var starts = Array.ConvertAll(order, i => segments[i].UprightAdvanceExtent().Start);
        Array.Sort(order, (a, b) => starts[a - root - 1].CompareTo(starts[b - root - 1]) is var c and not 0 ? c : a.CompareTo(b));
        var members = MembersOf(Span.Of(carrier), Array.ConvertAll(order, i => Span.Of(segments[i])));
        if (members.Count == 0) return null;
        for (int m = 0; m < members.Count; m++) members[m] = order[members[m]];
        // Signs beyond the row are evidence only once the whole stack stands next to its base.
        int whole = root + 1 + members.Count;
        if (!keepOuterSigns && members.Exists(m => m >= whole)) members.RemoveAll(m => ExceedsRowReach(carrier, segments[m]));
        return members;
    }

    /// <summary>
    /// The run before a sign that lies beyond its row when both are in a stack on the run before that
    /// and the sign hangs from it.
    /// </summary>
    public static SegmentData? OuterSignParent(IReadOnlyList<SegmentData> segments, int sign)
    {
        if (sign < 2) return null;
        SegmentData root = segments[sign - 2], preceding = segments[sign - 1], mark = segments[sign];
        if (!(mark.FontSize < root.FontSize) || !IsSign(mark.Text) || !ExceedsRowReach(root, mark)
            || !root.HasSameRotation(preceding) || !preceding.HasSameRotation(mark)
            || root.AssignedRole != preceding.AssignedRole || preceding.AssignedRole != mark.AssignedRole
            || MembersAt(segments, sign - 2, keepOuterSigns: true) is not { } members) return null;
        int index = members.IndexOf(sign);
        if (index < 0) return null;
        int parent = ParentsOf(Span.Of(root), members.ConvertAll(m => Span.Of(segments[m])).ToArray())[index];
        return parent >= 0 && members[parent] == sign - 1 ? preceding : null;
    }
}
