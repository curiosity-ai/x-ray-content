namespace XRay.Content.Internal.Pdf;

/// <summary>
/// Whether a smaller run is a superscript or subscript of the run before it, measured from size,
/// baseline offset and the gap between them.
/// Ported from <c>xberg/src/script_run.rs</c> and the predicates of
/// <c>xberg/src/pdf/structure/pipeline.rs</c> (<c>is_script_run_of</c>, <c>ParagraphVisualRow</c>).
/// </summary>
internal static class PdfScriptRun
{
    private const float MaxBaselineFontFactor = 0.35f;
    private const float RowMaxBaselineFontFactor = 0.5f;
    private const float MaxFontSizeRatio = 0.85f;
    private const float MaxForwardGapFontFactor = 0.25f;
    private const float MinWideWidthEm = 0.6f;
    private const float MaxWideWidthEm = 3.0f;

    /// <summary>How many runs back a late script may find the run it belongs to.</summary>
    public const int BaseLookback = 4;

    private static bool OffsetFits(SegmentData previous, SegmentData next, float baselineDelta, float fontSize)
    {
        // The raised run is the smaller one, whichever side of the pair the page put it on. A wide
        // run (`th`) reaches further than a lone mark; one wide glyph (a minus) is a lone mark.
        var raised = previous.FontSize <= next.FontSize ? previous : next;
        int glyphs = 0;
        foreach (char c in raised.Text) if (!char.IsWhiteSpace(c)) glyphs++;
        float width = glyphs > 1 ? raised.Width : 0f;
        float reach = width > raised.FontSize * MinWideWidthEm && width <= raised.FontSize * MaxWideWidthEm
            ? RowMaxBaselineFontFactor
            : MaxBaselineFontFactor;
        return baselineDelta > 0f && baselineDelta <= fontSize * reach
            && raised.FontSize <= fontSize * MaxFontSizeRatio;
    }

    private static bool ForwardGapFits(float previousStart, float previousEnd, float nextStart, float fontSize) =>
        nextStart >= previousStart && nextStart - previousEnd <= fontSize * MaxForwardGapFontFactor;

    private static bool HasUsableGeometry(SegmentData segment) =>
        float.IsFinite(segment.FontSize) && segment.FontSize > 0f
        && float.IsFinite(segment.UprightBaseline())
        && float.IsFinite(segment.X) && float.IsFinite(segment.Width) && segment.Width >= 0f;

    /// <summary>Whether one of the pair is a script of the other (Rust <c>is_script_run_of</c>).</summary>
    public static bool IsScriptRunOf(SegmentData previous, SegmentData next)
    {
        if (previous.IsMonospace || next.IsMonospace || previous.AssignedRole != next.AssignedRole
            || !previous.HasSameRotation(next)
            || !HasUsableGeometry(previous) || !HasUsableGeometry(next))
            return false;
        float fontSize = Math.Max(previous.FontSize, next.FontSize);
        float delta = Math.Abs(next.UprightBaseline() - previous.UprightBaseline());
        var (start, end) = previous.UprightAdvanceExtent();
        return OffsetFits(previous, next, delta, fontSize)
            && ForwardGapFits(start, end, next.UprightAdvanceExtent().Start, fontSize);
    }

    /// <summary>
    /// The printed row a paragraph is on: its largest run and how far it reaches. A script may
    /// follow more runs than <see cref="BaseLookback"/>, and this keeps it with its row.
    /// </summary>
    public sealed class VisualRow
    {
        public SegmentData Anchor { get; private set; }
        private float _left, _right;

        public VisualRow(SegmentData anchor)
        {
            Anchor = anchor;
            (_left, _right) = anchor.UprightAdvanceExtent();
        }

        /// <param name="script">The run in question.</param>
        /// <param name="stacked">
        /// The run is a member of a nested stack, which goes further off the line than a single mark.
        /// </param>
        public bool CarriesScript(SegmentData script, bool stacked = false)
        {
            var row = Anchor;
            string text = row.Text.Trim();
            // A bullet's neighbour is the item's body, never a script of the glyph.
            if (text.Length == 1 && PdfListMarker.IsBulletGlyph(text[0])) return false;
            if (row.IsMonospace || script.IsMonospace || row.AssignedRole != script.AssignedRole
                || !row.HasSameRotation(script) || row.FontSize <= script.FontSize
                || !HasUsableGeometry(row) || !HasUsableGeometry(script)
                || !float.IsFinite(_left) || !float.IsFinite(_right))
                return false;
            float delta = Math.Abs(row.UprightBaseline() - script.UprightBaseline());
            bool offsetFits = stacked
                ? delta > 0f && delta <= row.FontSize * RowMaxBaselineFontFactor
                    && script.FontSize <= row.FontSize * MaxFontSizeRatio
                : OffsetFits(row, script, delta, row.FontSize);
            return offsetFits
                && ForwardGapFits(_left, _right, script.UprightAdvanceExtent().Start, row.FontSize);
        }

        public void Include(SegmentData segment)
        {
            var (left, right) = segment.UprightAdvanceExtent();
            _left = Math.Min(_left, left);
            _right = Math.Max(_right, right);
            if (segment.FontSize > Anchor.FontSize) Anchor = segment;
        }
    }
}
