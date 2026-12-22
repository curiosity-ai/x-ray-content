using System.Text;
using XRay.Content.Types;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// Which runs of a paragraph are superscripts or subscripts.
/// Ported from <c>xberg/src/pdf/structure/assembly.rs</c> (<c>segment_script</c>,
/// <c>merge_adjacent_scripts</c>, <c>scripts_as_tex</c>) and the predicates of <c>pipeline.rs</c>
/// (<c>is_edge_placed</c>, <c>is_script_unit_of</c>, <c>is_oversized_bracket_base</c>). Nested
/// stacks are <see cref="PdfScriptStack"/>'s. Scripts proved from the page's spans are <see cref="PdfScriptEvidence"/>'s.
/// </summary>
internal static class PdfScripts
{
    private const float InlineStyleBaselineTolerance = 0.5f;
    private const float EdgeMinSizeRatio = 0.5f;
    private const float EdgeMaxSizeRatio = 0.8f;
    internal const float EdgeMinShiftEm = 0.1f;
    private const float EdgeMaxRaiseEm = 0.6f;
    private const float EdgeMaxDropEm = 0.35f;
    internal const float EdgeMaxOffsetEm = 0.25f;
    private const int MinWordLetters = 3;
    private const float BaseMaxHeightFactor = 1.5f;
    internal const float PieceTolerance = 0.1f;
    internal const float PieceMaxGapEm = 0.25f;
    internal const float PieceMaxOverlapEm = 0.1f;
    internal const int UnitMaxRuns = 6;
    private const int UnitMaxGlyphs = 8;
    private const float BracketOverBodySize = 1.05f;
    private const float RowMaxBaselineFontFactor = 0.5f;
    private const float DominantSizeTolerance = 0.1f;

    /// <summary>Runs on each side of a bracket whose sizes say what the body size of its row is.</summary>
    private const int RowWindow = 128;

    public enum Kind { None, Superscript, Subscript }

    /// <param name="Annotate">False for a run that joins like a script but is only a change of style.</param>
    public readonly record struct Script(Kind Kind, bool Annotate);

    public static AnnotationKind Annotation(Kind kind) =>
        new() { Which = kind == Kind.Superscript ? AnnotationKind.Tag.Superscript : AnnotationKind.Tag.Subscript };

    /// <summary>The script each run is, or <see cref="Kind.None"/>.</summary>
    public static Script[] Of(IReadOnlyList<SegmentData> segments)
    {
        var scripts = new Script[segments.Count];
        // The nested stacks by the index of their base; null, as on most lines, when there is none.
        List<int>?[]? stacks = null;
        for (int i = 0; i < scripts.Length; i++)
            if (PdfScriptStack.MembersAt(segments, i) is { } members)
                (stacks ??= new List<int>?[scripts.Length])[i] = members;
        for (int i = 0; i < scripts.Length; i++)
        {
            Cancel.Every(i, 0xFF);
            scripts[i] = Of(segments, i, stacks);
        }
        return scripts;
    }

    private static Script Of(IReadOnlyList<SegmentData> segments, int index, List<int>?[]? stacks)
    {
        if (IsFullSizeAfterBracket(segments, index)) return default;
        if (PdfScriptPart.IsAttached(segments[index])) return new Script(Kind.Superscript, true);
        var (script, _) = Based(segments, index, stacks);
        return script.Kind != Kind.None ? script : InUnit(segments, index, stacks);
    }

    private static Kind KindOfShift(float shift) => shift > 0f ? Kind.Superscript : Kind.Subscript;

    private static (Script Script, int Base) Based(
        IReadOnlyList<SegmentData> segments, int index, List<int>?[]? stacks)
    {
        var script = segments[index];
        if (stacks is not null && PdfScriptStack.OuterSignParent(segments, index) is { } parent)
            return (new Script(script.UprightBaseline() > parent.UprightBaseline() ? Kind.Superscript : Kind.Subscript, true), -1);
        // A member of a stack may follow its base by more runs than a single script does.
        int lookback = stacks is null ? PdfScriptRun.BaseLookback : PdfScriptStack.Window;
        for (int b = index - 1; b >= 0 && b >= index - lookback; b--)
        {
            var candidate = segments[b];
            if (!(script.FontSize < candidate.FontSize)) continue;
            bool placed = b >= index - PdfScriptRun.BaseLookback
                && (PdfScriptRun.IsScriptRunOf(candidate, script)
                    || (IsEdgePlaced(candidate, script)
                        && !(index + 1 < segments.Count && OpensStack(candidate, script, segments[index + 1]))
                        && IsUnitOf(segments, candidate, index)))
                && !IsOversizedBracketBase(segments, b, index);
            if (!placed && !(stacks?[b] is { } members && members.Contains(index))) continue;

            float shift = script.UprightBaseline() - candidate.UprightBaseline();
            // A smaller font of the same measured height with ordinary baseline drift is a style.
            bool sameRowStyle = Math.Abs(shift) <= InlineStyleBaselineTolerance
                && float.IsFinite(candidate.Height) && candidate.Height > 0f
                && candidate.Height == script.Height;
            return (new Script(KindOfShift(shift), !sameRowStyle), b);
        }
        return (default, -1);
    }

    /// <summary>A run without a base of its own that belongs to a neighbour's script (`i` of `−i`).</summary>
    private static Script InUnit(IReadOnlyList<SegmentData> segments, int index, List<int>?[]? stacks)
    {
        if (UnitAround(segments, index) is not { } unit || unit.Start == unit.End) return default;
        for (int member = unit.Start; member <= unit.End; member++)
        {
            if (member == index) continue;
            var (script, b) = Based(segments, member, stacks);
            if (b < 0) continue;
            return IsUnitOf(segments, segments[b], index) ? script : default;
        }
        return default;
    }

    private static (int Start, int End)? UnitAround(IReadOnlyList<SegmentData> segments, int index)
    {
        int start = index;
        while (start > 0 && Abuts(segments[start - 1], segments[start]))
        {
            start--;
            if (index - start >= UnitMaxRuns) return null;
        }
        int end = index;
        while (end + 1 < segments.Count && Abuts(segments[end], segments[end + 1]))
        {
            end++;
            if (end - start >= UnitMaxRuns) return null;
        }
        return (start, end);
    }

    private static bool IsUnitOf(IReadOnlyList<SegmentData> segments, SegmentData script, int index)
    {
        if (UnitAround(segments, index) is not { } unit) return false;
        var runs = new List<SegmentData>();
        for (int i = unit.Start; i <= unit.End; i++) runs.Add(segments[i]);
        return IsUnitOf(script, runs);
    }

    /// <summary>Whether the runs together are one short script of <paramref name="script"/>.</summary>
    public static bool IsUnitOf(SegmentData script, List<SegmentData> unit) =>
        unit.Count <= UnitMaxRuns && IsScriptBase(script)
        && unit.TrueForAll(run => IsSizedAndShifted(script, run))
        && IsUnitText(string.Concat(unit.Select(run => run.Text)));

    private static bool IsUnitText(string text)
    {
        int glyphs = 0, letters = 0;
        bool anyAlphanumeric = false;
        foreach (var rune in text.Trim().EnumerateRunes())
        {
            // Two words are no script.
            if (Rune.IsWhiteSpace(rune) || ++glyphs > UnitMaxGlyphs) return false;
            bool alphanumeric = Rune.IsLetterOrDigit(rune);
            if (!alphanumeric && !(rune.Value is '+' or '\u2212' or '-' or '(' or ')' or '[' or ']' or '.' or ','))
                return false;
            anyAlphanumeric |= alphanumeric;
            if (Rune.IsLetter(rune)) letters++;
        }
        return anyAlphanumeric && letters < MinWordLetters;
    }

    /// <summary>A run after a stretched bracket is smaller than the bracket and is not a script of it.</summary>
    private static bool IsFullSizeAfterBracket(IReadOnlyList<SegmentData> segments, int index)
    {
        if (index == 0 || index + 1 >= segments.Count) return false;
        var run = segments[index];
        string bracket = segments[index - 1].Text.Trim();
        if (bracket.Length == 0 || bracket.Any(c => c is not ('(' or ')' or '[' or ']' or '{' or '}'))) return false;
        return segments[index - 1].FontSize > run.FontSize
            && IsEdgePlaced(run, segments[index + 1]) && IsUnitOf(segments, run, index + 1);
    }

    private static bool IsLoneBracket(SegmentData segment) =>
        segment.Text.Trim() is "(" or ")" or "[" or "]" or "{" or "}";

    private static bool IsOversizedBracketBase(IReadOnlyList<SegmentData> segments, int bracketIndex, int index)
    {
        var bracket = segments[bracketIndex];
        if (!IsLoneBracket(bracket)) return false;
        float line = bracket.UprightBaseline(), reach = bracket.FontSize * RowMaxBaselineFontFactor;
        var sizes = new List<(float Size, int Count)>();
        int last = Math.Min(segments.Count, bracketIndex + RowWindow);
        for (int i = Math.Max(0, bracketIndex - RowWindow); i < last; i++)
        {
            var segment = segments[i];
            if (IsLoneBracket(segment) || (i == index && ShiftFits(bracket, segment))
                || Math.Abs(segment.UprightBaseline() - line) > reach)
                continue;
            int count = segment.Text.Count(c => !char.IsWhiteSpace(c));
            if (count == 0) continue;
            int known = sizes.FindIndex(s => Math.Abs(s.Size - segment.FontSize) <= DominantSizeTolerance);
            if (known >= 0) sizes[known] = (sizes[known].Size, sizes[known].Count + count);
            else sizes.Add((segment.FontSize, count));
        }
        if (sizes.Count == 0) return false;
        float body = sizes.MaxBy(s => (s.Count, s.Size)).Size;
        return bracket.FontSize > body * BracketOverBodySize && segments[index].FontSize >= body;
    }

    private static bool IsScriptBase(SegmentData segment)
    {
        string text = segment.Text.TrimEnd();
        if (text.Length == 0 || segment.IsMonospace) return false;
        bool stretched = float.IsFinite(segment.Height) && float.IsFinite(segment.FontSize)
            && segment.Height > segment.FontSize * BaseMaxHeightFactor;
        if (stretched) return false;
        return (Rune.DecodeLastFromUtf16(text, out var last, out _) == System.Buffers.OperationStatus.Done
                && Rune.IsLetterOrDigit(last))
            || (text[^1] is ')' or ']' or '}' && text.Count(c => !char.IsWhiteSpace(c)) > 1);
    }

    private static bool ShiftFits(SegmentData script, SegmentData run)
    {
        float size = script.FontSize, rise = run.UprightBaseline() - script.UprightBaseline();
        return (rise > size * EdgeMinShiftEm && rise <= size * EdgeMaxRaiseEm)
            || (-rise > size * EdgeMinShiftEm && -rise <= size * EdgeMaxDropEm);
    }

    internal static bool IsSizedAndShifted(SegmentData script, SegmentData run)
    {
        float ratio = run.FontSize / script.FontSize;
        return !run.IsMonospace && script.AssignedRole == run.AssignedRole && script.HasSameRotation(run)
            && script.FontSize > 0f && run.FontSize > 0f
            && ratio is >= EdgeMinSizeRatio and <= EdgeMaxSizeRatio
            && ShiftFits(script, run);
    }

    /// <summary>Whether <paramref name="run"/> starts at the end of <paramref name="script"/>, raised or lowered.</summary>
    public static bool IsEdgePlaced(SegmentData script, SegmentData run)
    {
        float offset = run.UprightAdvanceExtent().Start - script.UprightInkExtent().End;
        return Math.Abs(offset) <= script.FontSize * EdgeMaxOffsetEm
            && IsScriptBase(script) && IsSizedAndShifted(script, run);
    }

    internal static bool OpensStack(SegmentData script, SegmentData run, SegmentData next)
    {
        float line = script.UprightBaseline();
        return (run.UprightBaseline() - line) * (next.UprightBaseline() - line) > 0f
            && next.HasSameRotation(run)
            && ShiftFits(script, next)
            && next.FontSize < script.FontSize
            && Math.Abs(next.FontSize - run.FontSize) > run.FontSize * PieceTolerance
            && Math.Abs(next.UprightAdvanceExtent().Start - run.UprightAdvanceExtent().End)
                <= script.FontSize * EdgeMaxOffsetEm;
    }

    internal static bool Abuts(SegmentData run, SegmentData next)
    {
        if (run.IsMonospace || next.IsMonospace || run.AssignedRole != next.AssignedRole || !run.HasSameRotation(next))
            return false;
        float size = run.FontSize;
        float gap = next.UprightAdvanceExtent().Start - run.UprightAdvanceExtent().End;
        return size > 0f
            && Math.Abs(next.FontSize - size) <= size * PieceTolerance
            && Math.Abs(next.UprightBaseline() - run.UprightBaseline()) <= size * PieceTolerance
            && gap >= -size * PieceMaxOverlapEm && gap <= size * PieceMaxGapEm;
    }

    /// <summary>A small raised number before a sentence, with a word's gap after it: a note's marker.</summary>
    public static bool RaisedNumberHasWordGap(SegmentData marker, SegmentData body)
    {
        string number = marker.Text.Trim();
        return marker.FontSize < body.FontSize
            && marker.UprightBaseline() > body.UprightBaseline()
            && number.Length is >= 1 and <= 3 && number.All(char.IsAsciiDigit)
            && body.Text.TrimStart() is { Length: > 0 } text && char.IsLetter(text[0]) && text.Any(char.IsWhiteSpace)
            && text.Trim().Any(char.IsWhiteSpace)
            && body.UprightAdvanceExtent().Start - marker.UprightAdvanceExtent().End
                > body.FontSize * PdfSegmentSpacing.SEGMENT_GAP_SPACE_RATIO;
    }

    /// <summary>
    /// Joins neighbouring scripts of one kind when the first says nothing on its own: `−` and `m`
    /// of `2^(−m)` are one exponent.
    /// </summary>
    public static void MergeAdjacent(string text, List<TextAnnotation> annotations)
    {
        var scripts = annotations.Where(IsScript).OrderBy(a => a.Start).ToList();
        if (scripts.Count < 2) return;
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        string Slice(uint from, uint to) => Encoding.UTF8.GetString(utf8, (int)from, (int)(to - from));
        var current = scripts[0];
        foreach (var next in scripts.Skip(1))
        {
            if (current.Kind.Which == next.Kind.Which && current.End <= next.Start
                && string.IsNullOrWhiteSpace(Slice(current.End, next.Start))
                && !Slice(current.Start, current.End).Any(char.IsLetterOrDigit))
            {
                current.End = next.End;
                annotations.Remove(next);
            }
            else current = next;
        }
    }

    private static bool IsScript(TextAnnotation annotation) =>
        annotation.Kind.Which is AnnotationKind.Tag.Superscript or AnnotationKind.Tag.Subscript;

    /// <summary>
    /// Writes a formula's scripts as `^{…}` and `_{…}`, or returns null when one has no base before it.
    /// </summary>
    public static string? AsTex(string text, List<TextAnnotation> annotations)
    {
        var scripts = annotations.Where(IsScript).OrderBy(a => a.Start).ToList();
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        string Slice(uint from, uint to) => Encoding.UTF8.GetString(utf8, (int)from, (int)(to - from));
        var output = new StringBuilder();
        void Copy(uint from, uint to)
        {
            foreach (char c in Slice(from, to))
            {
                if (c is '{' or '}') output.Append('\\');
                output.Append(c);
            }
        }

        uint cursor = 0;
        for (int i = 0; i < scripts.Count;)
        {
            int first = i++;
            if (scripts[first].Start < cursor || scripts[first].Start == 0
                || utf8[scripts[first].Start - 1] is <= (byte)' ') return null;
            // Scripts that touch carry no base between them: one stack on the run before them.
            while (i < scripts.Count && scripts[i].Start == scripts[i - 1].End) i++;
            Copy(cursor, scripts[first].Start);
            var open = new List<AnnotationKind.Tag>();
            for (int s = first; s < i; s++)
            {
                var script = scripts[s];
                if (script.End <= script.Start || !Slice(script.Start, script.End).Any(char.IsLetterOrDigit)) return null;
                bool repeats = i - first > 2 || (i - first == 2 && scripts[first].Kind.Which == scripts[first + 1].Kind.Which);
                int level = open.LastIndexOf(script.Kind.Which);
                // Without a repeated kind each script closes before the next opens (`x_{1}^{2}`).
                int keep = level >= 0 ? level + 1 : repeats ? open.Count : 0;
                while (open.Count > keep) { output.Append('}'); open.RemoveAt(open.Count - 1); }
                if (level < 0)
                {
                    output.Append(script.Kind.Which == AnnotationKind.Tag.Superscript ? "^{" : "_{");
                    open.Add(script.Kind.Which);
                }
                Copy(script.Start, script.End);
            }
            output.Append('}', open.Count);
            cursor = scripts[i - 1].End;
        }
        Copy(cursor, (uint)utf8.Length);
        return output.ToString();
    }
}
