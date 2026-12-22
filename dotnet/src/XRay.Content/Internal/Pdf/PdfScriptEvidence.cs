using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Fonts;
using XRay.Content.Internal.PdfOxide.Layout;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// What a run's page proved it to be: a raised script of <see cref="Base"/>, or the base of one. A copy of
/// the run shares it, and an edit of the run's text makes it void.
/// </summary>
internal sealed class PdfScriptPart(string text)
{
    public PdfScriptPart? Base { get; set; }

    /// <summary>All runs of the script this one is part of, left to right.</summary>
    public List<PdfScriptPart> Run { get; set; } = [];

    /// <summary>Set once the run stands behind its base, which makes it a superscript without a further test.</summary>
    public bool Attached { get; set; }

    public bool Describes(SegmentData segment) => segment.Text == text;

    /// <summary>Whether <paramref name="next"/> is an attached script that <paramref name="previous"/> leads up to.</summary>
    public static bool Joins(SegmentData previous, SegmentData next) =>
        IsAttached(next) && previous.ScriptPart is { } before
        && (ReferenceEquals(before, next.ScriptPart!.Base) || next.ScriptPart.Run.Contains(before));

    public static bool IsAttached(SegmentData segment) =>
        segment.ScriptPart is { Attached: true } part && part.Describes(segment);
}

/// <summary>
/// Raised runs with exactly one possible base on the page, joined to it once the paragraphs are final.
/// Ported from <c>xberg/src/pdf/native/hierarchy/script_evidence.rs</c> (which run) and
/// <c>structure/pipeline/script_evidence.rs</c> (the move). It reaches what
/// <see cref="PdfStrayScripts"/> leaves alone: a script on a displaced or doubtful row whose spans still
/// admit a single reading. Not ported: a prime drawn between two operands (<c>literal_prime.rs</c>) and a
/// power whose decimal point is drawn on its own (<c>decimal_power.rs</c>).
/// </summary>
internal static class PdfScriptEvidence
{
    private const int MaxChars = 4;
    private const int MaxRuns = 8;
    private const int MaxCandidateEdges = 64;
    private const float MinFontRatio = 0.5f;
    private const float MaxFontRatio = 0.8f;
    private const float MaxGapEm = 0.12f;
    /// <summary>How far a number may start inside the box of the run it was shown directly after.</summary>
    private const float NumberOverhangEm = 0.005f;
    private const float MinShiftEm = 0.35f;
    private const float MaxShiftEm = 0.5f;

    private static float Baseline(OxTextSpan span) => span.Bbox.Y + span.TextRise * span.FontSize;

    private static float Right(OxTextSpan span) => span.Bbox.X + span.Bbox.Width;

    private static bool HasGeometry(OxTextSpan span) =>
        float.IsFinite(span.Bbox.X) && float.IsFinite(span.Bbox.Y) && float.IsFinite(span.FontSize)
        && float.IsFinite(span.Bbox.Width) && float.IsFinite(span.Bbox.Height)
        && span.Bbox.Width > 0f && span.Bbox.Height > 0f && span.FontSize > 0f;

    private static bool IsUsable(OxTextSpan span) =>
        HasGeometry(span) && float.IsFinite(Right(span)) && float.IsFinite(Baseline(span))
        && Math.Abs(span.RotationDegrees) <= float.Epsilon && span.Wmode == 0 && !span.RtlDrawLogical
        && !span.Mirrored && !span.IsMonospace && span.ArtifactType is null;

    private static bool SameContext(OxTextSpan a, OxTextSpan b) =>
        a.HeadingLevel == b.HeadingLevel && Nullable.Equals(a.McidScope, b.McidScope);

    private static bool IsMarker(OxTextSpan span)
    {
        if (span.Text.Length is 0 or > MaxChars) return false;
        foreach (char c in span.Text)
            if (!char.IsLetterOrDigit(c) && c is not (',' or '*' or '\u2020' or '\u2021' or '+' or '-' or '\u2212')) return false;
        return IsUsable(span);
    }

    private static bool IsRaised(OxTextSpan @base, OxTextSpan span)
    {
        float shift = Baseline(span) - Baseline(@base);
        return shift > @base.FontSize * MinShiftEm && shift <= @base.FontSize * MaxShiftEm;
    }

    private static bool IsNumber(ReadOnlySpan<char> text)
    {
        foreach (char c in text) if (!char.IsAsciiDigit(c)) return false;
        return text.Length > 0;
    }

    /// <summary>Whether the file itself maps the text of both and shows them in one piece of marked content.</summary>
    private static bool SameSource(OxTextSpan left, OxTextSpan right, bool allowOffset = false)
    {
        static bool Plain(OxTextSpan span) => span.Provenance == OxMappingProvenance.ToUnicode
            && !span.SplitBoundaryBefore && span.CharXOffsets.Count == 0;
        return left.McidScope is not null && left.McidScope.Equals(right.McidScope) && left.Mcid == right.Mcid
            && (allowOffset || !left.OffsetSemantic) && !right.OffsetSemantic && Plain(left) && Plain(right);
    }

    private static bool Follows(OxTextSpan left, OxTextSpan right) =>
        left.Sequence + 1 == right.Sequence && SameSource(left, right);

    /// <summary><c>has_adjacent_numeric_source</c>: a number shown directly after what it is raised over.</summary>
    private static bool IsNumberShownAfter(OxTextSpan @base, OxTextSpan script, HashSet<int> sequences)
    {
        bool numeric = IsNumber(@base.Text);
        bool signed = script.Text[0] == '\u2212';
        if (signed ? !numeric || !(script.Text.Length == 1 || IsNumber(script.Text.AsSpan(1))) : !IsNumber(script.Text)) return false;
        bool simple = numeric || (@base.Text.Length == 1 && char.IsAsciiLetter(@base.Text[0]));
        bool bracket = @base.Text[^1] is ')' or ']' && !signed;
        if ((simple || bracket) && Follows(@base, script)) return true;
        return @base.Sequence + 2 == script.Sequence && !sequences.Contains(script.Sequence - 1)
            && ((simple && SameSource(@base, script)) || IsIndentedVariable(@base, script));
    }

    private static bool IsIndentedVariable(OxTextSpan @base, OxTextSpan script) =>
        @base.Text is [' ', var variable] && char.IsAsciiLetter(variable) && @base.OffsetSemantic
        && IsNumber(script.Text) && SameSource(@base, script, allowOffset: true);

    /// <summary>
    /// <c>has_indented_exponent_context</c>: a number inside the box of an indented variable is a power only
    /// within a numbered expression, not beside a list's letter.
    /// </summary>
    private static bool HasExpressionAround(List<OxTextSpan> spans, OxTextSpan @base, OxTextSpan script)
    {
        if (!IsIndentedVariable(@base, script) || script.Bbox.X >= Right(@base)) return true;
        OxTextSpan? label = null, sign = null;
        foreach (var span in spans)
        {
            if (span.Sequence == @base.Sequence - 1) { if (label is not null) return false; label = span; }
            else if (span.Sequence == script.Sequence + 1) { if (sign is not null) return false; sign = span; }
        }
        return label is not null && sign is not null && IsUsable(label) && IsUsable(sign)
            && SameContext(@base, label) && SameContext(@base, sign) && Follows(script, sign)
            && label.Text.EndsWith('.') && IsNumber(label.Text.AsSpan(0, label.Text.Length - 1))
            && sign.Text is "\u2212" or "+" or "\u00D7" or "\u00F7" or "="
            && Baseline(label) == Baseline(@base) && Baseline(sign) == Baseline(@base) && Right(label) == @base.Bbox.X
            && sign.Bbox.X >= Right(script) && sign.Bbox.X - Right(script) <= @base.FontSize * MaxShiftEm;
    }

    /// <summary><c>has_adjacent_ordinal_source</c>: the <c>st</c> of <c>1st</c>.</summary>
    private static bool IsOrdinalOf(OxTextSpan @base, OxTextSpan suffix)
    {
        string number = @base.Text;
        if (!IsNumber(number) || !Follows(@base, suffix)) return false;
        bool teen = number.Length > 1 && number[^2] == '1';
        return suffix.Text == (teen ? "th" : number[^1] switch { '1' => "st", '2' => "nd", '3' => "rd", _ => "th" });
    }

    private static bool IsBase(OxTextSpan @base, OxTextSpan script, HashSet<int> sequences)
    {
        float ratio = script.FontSize / @base.FontSize, gap = script.Bbox.X - Right(@base);
        string text = @base.Text;
        return ratio is >= MinFontRatio and <= MaxFontRatio && IsRaised(@base, script)
            && gap >= -@base.FontSize * NumberOverhangEm && gap <= @base.FontSize * MaxGapEm
            && text.Length > 0 && !char.IsWhiteSpace(text[^1])
            && (text[^1] is ')' or ']' || text.Any(char.IsLetterOrDigit))
            && SameContext(@base, script)
            && ((gap >= 0f && script.Text[0] != '\u2212') || IsNumberShownAfter(@base, script, sequences) || IsOrdinalOf(@base, script));
    }

    /// <summary>
    /// Records on each raised run its base. <paramref name="projected"/> holds the segment of each span, or
    /// null where the span makes none.
    /// </summary>
    public static void Collect(List<OxTextSpan> spans, SegmentData?[] projected)
    {
        var markers = new List<int>();
        for (int i = 0; i < spans.Count; i++)
            if (projected[i] is not null && IsMarker(spans[i])) markers.Add(i);
        if (markers.Count == 0) return;

        var sequences = new HashSet<int>(spans.Count);
        foreach (var span in spans) sequences.Add(span.Sequence);
        var edges = new List<(float At, int Index)>(spans.Count);
        float largest = 0f;
        for (int i = 0; i < spans.Count; i++)
        {
            if (!IsUsable(spans[i])) continue;
            edges.Add((Right(spans[i]), i));
            largest = Math.Max(largest, spans[i].FontSize);
        }
        edges.Sort();

        List<(float At, int Index)>? rows = null;
        PdfNumericNotes? notes = null;
        var claimed = new HashSet<int>();

        var found = new List<(int Base, List<int> Run)>();
        foreach (int first in markers)
        {
            Cancel.ThrowIfRequested();
            if (claimed.Contains(first) || SingleBase(spans, edges, first, largest, sequences) is not { } b) continue;
            if (projected[b] is not { } baseSegment || !HasExpressionAround(spans, spans[b], spans[first])) continue;
            rows ??= Rows(spans);
            if (RunFrom(spans, rows, b, first, sequences) is not { } run || HasNeighbourOffLine(spans, rows, b, run)) continue;
            notes ??= PdfNumericNotes.Collect(spans);
            if (run.Exists(m => projected[m] is not { } segment || segment.AssignedRole != baseSegment.AssignedRole
                    || claimed.Contains(m) || notes.NeedsBoundary(spans[b], spans[m], null)
                    || !OnlyBase(spans, edges, m, largest, sequences, b))) continue;
            claimed.UnionWith(run);

            found.Add((b, run));
        }
        foreach (var (b, run) in found)
        {
            // A script of a script is not proved by this.
            if (claimed.Contains(b)) continue;
            var @base = projected[b]!.ScriptPart ??= new(spans[b].Text);
            var members = run.ConvertAll(m => projected[m]!.ScriptPart = new(spans[m].Text) { Base = @base });
            foreach (var member in members) member.Run = members;
        }
    }

    private static List<(float At, int Index)> Rows(List<OxTextSpan> spans)
    {
        var rows = new List<(float At, int Index)>(spans.Count);
        for (int i = 0; i < spans.Count; i++)
            if (HasGeometry(spans[i]) && float.IsFinite(Baseline(spans[i]))) rows.Add((Baseline(spans[i]), i));
        rows.Sort();
        return rows;
    }

    private static int LowerBound(List<(float At, int Index)> sorted, float value)
    {
        int low = 0, high = sorted.Count;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (sorted[middle].At < value) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    /// <summary>The spans a marker can belong to; null when too many end near it to tell.</summary>
    private static List<int>? Candidates(
        List<OxTextSpan> spans, List<(float At, int Index)> edges, int script, float largest, HashSet<int> sequences)
    {
        float x = spans[script].Bbox.X;
        var result = new List<int>();
        int start = LowerBound(edges, x - largest * MaxGapEm);
        for (int i = start; i < edges.Count && edges[i].At <= x + largest * NumberOverhangEm; i++)
        {
            if (i - start >= MaxCandidateEdges) return null;
            int candidate = edges[i].Index;
            if (candidate != script && IsBase(spans[candidate], spans[script], sequences)) result.Add(candidate);
        }
        return result;
    }

    private static int? SingleBase(
        List<OxTextSpan> spans, List<(float At, int Index)> edges, int script, float largest, HashSet<int> sequences) =>
        Candidates(spans, edges, script, largest, sequences) is [var only] ? only : null;

    /// <summary>Whether a later run of a script has no base of its own but <paramref name="base"/>.</summary>
    private static bool OnlyBase(
        List<OxTextSpan> spans, List<(float At, int Index)> edges, int member, float largest, HashSet<int> sequences, int @base) =>
        Candidates(spans, edges, member, largest, sequences) is { } found && found.TrueForAll(c => c == @base);

    /// <summary>The runs that continue <paramref name="first"/> on its baseline at its size; null when one of them is no script.</summary>
    private static List<int>? RunFrom(
        List<OxTextSpan> spans, List<(float At, int Index)> rows, int @base, int first, HashSet<int> sequences)
    {
        var head = spans[first];
        float line = Baseline(head);
        var row = new List<int>();
        for (int i = LowerBound(rows, line); i < rows.Count && rows[i].At == line; i++)
            if (spans[rows[i].Index] is var span && span.FontSize == head.FontSize && span.Bbox.X >= head.Bbox.X) row.Add(rows[i].Index);
        row.Sort((a, b) => spans[a].Bbox.X.CompareTo(spans[b].Bbox.X));

        var members = new List<int>();
        float right = head.Bbox.X;
        foreach (int index in row)
        {
            var span = spans[index];
            if (span.Bbox.X - right > spans[@base].FontSize * MaxGapEm) break;
            if (!IsMarker(span) || !SameContext(spans[@base], span) || members.Count == MaxRuns
                || span.Bbox.X < right) return null;
            members.Add(index);
            right = Right(span);
        }
        if (members.Count == 0 || members[0] != first) return null;
        bool doubtful = head.Bbox.X < Right(spans[@base]) || members.Exists(m => spans[m].Text.Contains('\u2212'));
        if (!doubtful || (members.Count == 1 && IsOrdinalOf(spans[@base], head))) return members;
        // Signed, or inside the box of its base: only an unbroken number is certain.
        if (!IsNumberShownAfter(spans[@base], head, sequences) || (head.Text == "\u2212" && members.Count == 1)) return null;
        for (int i = 1; i < members.Count; i++)
            if (!IsNumber(spans[members[i]].Text) || !Follows(spans[members[i - 1]], spans[members[i]])) return null;
        return members;
    }

    /// <summary>
    /// Whether a lowered run lies under the script, which makes the pair a fraction, or another raised one
    /// touches it, which leaves the script incomplete.
    /// </summary>
    private static bool HasNeighbourOffLine(
        List<OxTextSpan> spans, List<(float At, int Index)> rows, int @base, List<int> run)
    {
        var origin = spans[@base];
        float size = origin.FontSize, line = Baseline(origin), reach = size * MaxShiftEm, gap = size * MaxGapEm;
        float left = spans[run[0]].Bbox.X - gap, right = Right(spans[run[^1]]) + gap;
        for (int i = LowerBound(rows, line - reach); i < rows.Count && rows[i].At <= line + reach; i++)
        {
            int index = rows[i].Index;
            var span = spans[index];
            if (Math.Abs(span.RotationDegrees - origin.RotationDegrees) > float.Epsilon) continue;
            if (rows[i].At < line)
            {
                if (span.FontSize / size is >= MinFontRatio and <= MaxFontRatio
                    && run.Exists(m => span.Bbox.X < Right(spans[m]) && Right(span) > spans[m].Bbox.X)) return true;
            }
            else if (IsRaised(origin, span) && span.Bbox.X <= right && Right(span) >= left && !run.Contains(index)) return true;
        }
        return false;
    }

    // ── the move ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Moves each proved script behind its base. Nothing on the page moves when that would change what
    /// another run of its paragraph is read as.
    /// </summary>
    public static void Attach(List<PdfParagraph> paragraphs)
    {
        Dictionary<PdfScriptPart, (SegmentData Segment, int Paragraph)>? at = null;
        for (int p = 0; p < paragraphs.Count; p++)
            foreach (var line in paragraphs[p].Lines)
                foreach (var segment in line.Segments)
                    if (segment.ScriptPart is { } part && !(at ??= []).TryAdd(part, (segment, p))) return;
        if (at is null) return;

        var inserted = new Dictionary<SegmentData, List<SegmentData>>(ReferenceEqualityComparer.Instance);
        var moved = new HashSet<SegmentData>(ReferenceEqualityComparer.Instance);
        var touched = new SortedSet<int>();
        foreach (var (part, (segment, p)) in at)
        {
            if (part.Base is null || !at.TryGetValue(part.Base, out var b) || !part.Base.Describes(b.Segment)) continue;
            var target = paragraphs[b.Paragraph];
            if (!part.Run.TrueForAll(m => at.TryGetValue(m, out var member) && m.Describes(member.Segment)
                    && paragraphs[member.Paragraph].IsPageFurniture == target.IsPageFurniture
                    && paragraphs[member.Paragraph].IsFootnote == target.IsFootnote)) continue;
            if (!inserted.TryGetValue(b.Segment, out var list)) inserted[b.Segment] = list = new();
            list.Add(segment);
            moved.Add(segment);
            touched.Add(p);
            touched.Add(b.Paragraph);
        }
        if (moved.Count == 0) return;
        foreach (var list in inserted.Values) list.Sort((a, b) => a.X.CompareTo(b.X));
        foreach (int p in touched) if (!KeepsOtherScripts(paragraphs[p], moved, inserted)) return;

        foreach (int p in touched)
        {
            var paragraph = paragraphs[p];
            foreach (var line in paragraph.Lines) line.Segments = Placed(line.Segments, moved, inserted);
            paragraph.Lines.RemoveAll(line => line.Segments.Count == 0);
            if (paragraph.Lines.Count > 0) PdfStrayScripts.Refresh(paragraph);
        }
        foreach (var segment in moved) segment.ScriptPart!.Attached = true;
        paragraphs.RemoveAll(p => p.Lines.Count == 0 && p.Text.Length == 0);
    }

    private static List<SegmentData> Placed(
        IEnumerable<SegmentData> segments, HashSet<SegmentData> moved, Dictionary<SegmentData, List<SegmentData>> inserted)
    {
        var result = new List<SegmentData>();
        foreach (var segment in segments)
        {
            if (moved.Contains(segment)) continue;
            result.Add(segment);
            if (inserted.TryGetValue(segment, out var scripts)) result.AddRange(scripts);
        }
        return result;
    }

    /// <summary>Rust <c>preserves_existing_scripts</c>.</summary>
    private static bool KeepsOtherScripts(
        PdfParagraph paragraph, HashSet<SegmentData> moved, Dictionary<SegmentData, List<SegmentData>> inserted)
    {
        var before = new List<SegmentData>();
        foreach (var line in paragraph.Lines) before.AddRange(line.Segments);
        var after = Placed(before, moved, inserted);
        var old = PdfScripts.Of(before);
        var scripts = new Dictionary<SegmentData, PdfScripts.Script>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < before.Count; i++)
        {
            if (!moved.Contains(before[i])) scripts[before[i]] = old[i];
            // One that is read as a script already only stays where the move would put it.
            else if (old[i].Kind != PdfScripts.Kind.None)
            {
                int at = after.IndexOf(before[i]), rank = 0;
                if (at < 0 || at > i) return false;
                while (moved.Contains(after[at - rank])) rank++;
                for (int k = 0; k <= rank; k++) if (!ReferenceEquals(before[i - k], after[at - k])) return false;
            }
        }
        var now = PdfScripts.Of(after);
        for (int i = 0; i < after.Count; i++)
            if (scripts.TryGetValue(after[i], out var script) && script != now[i]) return false;
        return true;
    }
}
