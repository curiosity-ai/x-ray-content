namespace XRay.Content.Internal.Pdf;

/// <summary>
/// Whether a line continues the numbered heading above it.
/// Ported from <c>xberg/src/pdf/structure/pipeline.rs</c> (<c>heading_wraps_onto</c>,
/// <c>heading_continuation_is_hanging_indent</c>, <c>heading_continuation_at_margin</c>).
/// </summary>
public static partial class PdfStructure
{
    private const float HEADING_WRAP_RIGHT_EDGE_TOLERANCE_FONT_FACTOR = 2.0f;
    private const float HEADING_HANGING_INDENT_LEFT_EDGE_TOLERANCE_FONT_FACTOR = 0.5f;
    private const float HEADING_CONTINUATION_FONT_SIZE_TOLERANCE_PT = 1.5f;
    private const float HEADING_WRAP_INTERWORD_SPACE_FONT_FACTOR = 0.25f;
    private const float HEADING_CONTINUATION_RUN_PITCH_TOLERANCE_FACTOR = 0.25f;

    /// <summary>Lines read below a heading to find the column under it.</summary>
    private const int MAX_HEADING_RUN_LINES = 64;

    /// <summary>
    /// Whether <paramref name="line"/> is the next physical line of a heading that
    /// <paramref name="prev"/> began: both lines end near the same right edge.
    /// </summary>
    private static bool HeadingWrapsOnto(SegmentData prev, SegmentData line)
    {
        if (!prev.HasSameRotation(line)) return false;
        if (!float.IsFinite(prev.FontSize) || !float.IsFinite(line.FontSize)) return false;

        float prevEnd = prev.UprightAdvanceExtent().End;
        float lineEnd = line.UprightAdvanceExtent().End;
        if (!float.IsFinite(prevEnd) || !float.IsFinite(lineEnd)) return false;

        float tolerance = HEADING_WRAP_RIGHT_EDGE_TOLERANCE_FONT_FACTOR
                          * Math.Max(Math.Max(prev.FontSize, line.FontSize), 1.0f);
        return Math.Abs(prevEnd - lineEnd) <= tolerance;
    }

    /// <summary>A heading that hangs from its number continues at the title's left edge, when the
    /// line before it ran out of room.</summary>
    private static bool HeadingContinuationIsHangingIndent(
        SegmentData headingStart, SegmentData prev, SegmentData line)
    {
        if (!prev.HasSameRotation(line) || !prev.HasSameRotation(headingStart)) return false;
        if (!float.IsFinite(prev.FontSize) || !float.IsFinite(line.FontSize)) return false;
        float headingLeft = headingStart.UprightAdvanceExtent().Start;
        float prevLeft = prev.UprightAdvanceExtent().Start;
        var (lineLeft, lineEnd) = line.UprightAdvanceExtent();
        if (!float.IsFinite(headingLeft) || !float.IsFinite(prevLeft) || !float.IsFinite(lineLeft)) return false;
        float tolerance = LeftEdgeTolerance(prev, line);
        if (prevLeft - headingLeft <= tolerance || Math.Abs(prevLeft - lineLeft) > tolerance) return false;
        return float.IsFinite(lineEnd) && HeadingFillsColumn(prev, lineEnd);
    }

    private static float LeftEdgeTolerance(SegmentData a, SegmentData b) =>
        HEADING_HANGING_INDENT_LEFT_EDGE_TOLERANCE_FONT_FACTOR
        * Math.Max(Math.Max(a.FontSize, b.FontSize), 1.0f);

    /// <summary>Whether a heading's line reaches the right edge of what is under it.</summary>
    private static bool HeadingFillsColumn(SegmentData prev, float nextRightEdge)
    {
        if (!float.IsFinite(prev.FontSize) || !float.IsFinite(nextRightEdge)) return false;
        float prevEnd = prev.UprightAdvanceExtent().End;
        return float.IsFinite(prevEnd)
            && prevEnd >= nextRightEdge
                - HEADING_WRAP_RIGHT_EDGE_TOLERANCE_FONT_FACTOR * Math.Max(prev.FontSize, 1.0f);
    }

    /// <summary>Whether the first word of the next line would not have fitted on this one.</summary>
    private static bool HeadingLineRanOutOfRoom(SegmentData prev, SegmentData continuation, float columnRightEdge)
    {
        if (HeadingFillsColumn(prev, columnRightEdge)) return true;
        if (!float.IsFinite(columnRightEdge) || !float.IsFinite(prev.FontSize)) return false;
        float prevEnd = prev.UprightAdvanceExtent().End;
        if (EstimatedLeadingWordWidth(continuation) is not { } wordWidth || !float.IsFinite(prevEnd)) return false;
        float wordSpace = HEADING_WRAP_INTERWORD_SPACE_FONT_FACTOR * Math.Max(prev.FontSize, 1.0f);
        return prevEnd + wordSpace + wordWidth > columnRightEdge;
    }

    private static float? EstimatedLeadingWordWidth(SegmentData segment)
    {
        if (!float.IsFinite(segment.Width) || segment.Width <= 0f || segment.Text.Length == 0) return null;
        string word = FirstWhitespaceSeparatedWord(segment.Text);
        return word.Length == 0 ? null : segment.Width / segment.Text.Length * word.Length;
    }

    /// <summary>A heading without a hanging indent continues at its own margin when the line
    /// above filled the column measured from the text beneath.</summary>
    private static bool HeadingContinuationAtMargin(
        SegmentData headingStart, SegmentData prev, SegmentData line, List<SegmentData> lines, int lineIdx)
    {
        if (!prev.HasSameRotation(line) || !prev.HasSameRotation(headingStart)) return false;
        if (!float.IsFinite(prev.FontSize) || !float.IsFinite(line.FontSize)) return false;
        if (Math.Abs(line.FontSize - prev.FontSize) > HEADING_CONTINUATION_FONT_SIZE_TOLERANCE_PT
            || line.IsBold != prev.IsBold)
            return false;
        float headingLeft = headingStart.UprightAdvanceExtent().Start;
        var (lineLeft, lineEnd) = line.UprightAdvanceExtent();
        if (!float.IsFinite(headingLeft) || !float.IsFinite(lineLeft) || !float.IsFinite(lineEnd)) return false;
        float tolerance = LeftEdgeTolerance(prev, line);
        if (Math.Abs(lineLeft - headingLeft) > tolerance) return false;

        float pitch = Math.Abs(prev.UprightBaseline() - line.UprightBaseline());
        if (NextVisualLineRightEdge(lines, lineIdx, pitch) is not var (beneathEdge, beneath)) return false;
        // A line beneath that is narrower than the heading says nothing about the column.
        float prevEnd = prev.UprightAdvanceExtent().End;
        float columnRightEdge = float.IsFinite(prevEnd) ? Math.Max(beneathEdge, prevEnd) : beneathEdge;
        if (lineEnd > columnRightEdge + tolerance) return false;

        if (TextStartsLowercase(line.Text)) return HeadingLineRanOutOfRoom(prev, line, columnRightEdge);
        // An opening capital continues the heading only while the heading's own slant carries on
        // over upright text.
        string prevText = prev.Text.TrimEnd();
        return line.IsItalic == prev.IsItalic && beneath.IsItalic != prev.IsItalic
            && !(prevText.Length > 0 && prevText[^1] is '.' or '?' or '!' or '。' or '？' or '！')
            && HeadingFillsColumn(prev, columnRightEdge);
    }

    /// <summary>Right edge of the first visual line under <paramref name="afterIdx"/> that is not
    /// itself more of the heading.</summary>
    private static (float Edge, SegmentData Leader)? NextVisualLineRightEdge(
        List<SegmentData> lines, int afterIdx, float headingPitch)
    {
        var anchor = lines[afterIdx];
        float anchorLeft = anchor.UprightAdvanceExtent().Start;
        int start = EndOfVisualLine(lines, afterIdx);
        float previousBaseline = anchor.UprightBaseline();
        (float, SegmentData)? lastSkipped = null;
        for (int read = 0; read < MAX_HEADING_RUN_LINES && start < lines.Count; read++)
        {
            var leader = lines[start];
            int end = EndOfVisualLine(lines, start);
            float left = float.PositiveInfinity, right = float.NegativeInfinity;
            for (int i = start; i < end; i++)
            {
                var (from, to) = lines[i].UprightAdvanceExtent();
                if (float.IsFinite(from)) left = Math.Min(left, from);
                if (float.IsFinite(to)) right = Math.Max(right, to);
            }
            (float, SegmentData)? measured = float.IsFinite(right) ? (right, leader) : null;
            if (!ContinuesHeadingRun(anchor, anchorLeft, leader, left, previousBaseline, headingPitch))
                return measured;
            lastSkipped = measured ?? lastSkipped;
            previousBaseline = leader.UprightBaseline();
            start = end;
        }
        return lastSkipped;
    }

    private static int EndOfVisualLine(List<SegmentData> lines, int start)
    {
        int end = start + 1;
        while (end < lines.Count && OnOneBaseline(lines[start], lines[end])) end++;
        return end;
    }

    private static bool OnOneBaseline(SegmentData a, SegmentData b) =>
        a.HasSameRotation(b)
        && Math.Abs(a.UprightBaseline() - b.UprightBaseline()) <= INLINE_STYLE_BASELINE_TOLERANCE;

    private static bool ContinuesHeadingRun(
        SegmentData anchor, float anchorLeft, SegmentData candidate, float candidateLeft,
        float previousBaseline, float headingPitch)
    {
        if (!anchor.HasSameRotation(candidate) || candidate.IsBold != anchor.IsBold
            || candidate.IsItalic != anchor.IsItalic
            || !float.IsFinite(anchor.FontSize) || !float.IsFinite(candidate.FontSize)
            || Math.Abs(candidate.FontSize - anchor.FontSize) > HEADING_CONTINUATION_FONT_SIZE_TOLERANCE_PT
            || !float.IsFinite(anchorLeft) || !float.IsFinite(candidateLeft)
            || Math.Abs(candidateLeft - anchorLeft) > LeftEdgeTolerance(anchor, candidate)
            || !float.IsFinite(headingPitch) || headingPitch <= 0f)
            return false;
        float advance = Math.Abs(previousBaseline - candidate.UprightBaseline());
        return Math.Abs(advance - headingPitch) <= HEADING_CONTINUATION_RUN_PITCH_TOLERANCE_FACTOR * headingPitch;
    }

    private static bool TextStartsLowercase(string text)
    {
        var t = text.AsSpan().TrimStart();
        return t.Length > 0 && char.IsLower(t[0]);
    }

    private static bool TextStartsUppercase(string text)
    {
        var t = text.AsSpan().TrimStart();
        return t.Length > 0 && char.IsUpper(t[0]);
    }

    private static bool TextEndsSentence(string text)
    {
        var t = text.AsSpan().TrimEnd();
        return t.Length > 0 && t[^1] is '.' or '?' or '!' or ':' or ';' or '。' or '？' or '！';
    }
}
