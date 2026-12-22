// Where the pen is and what it drew: the part of the show-text path that decides whether two pieces of a line are one
// word, from xberg-native-pdf 2.0.0:
//   extractors/text/mod.rs               TjBuffer
//   extractors/text/adaptive_spacing.rs  the pull of a negative Tc, fixed-pitch letter spacing
//   extractors/text/advance.rs           a Tm that continues a run, a stretched Tm
//   extractors/text/tj_arrays.rs         the pen set back over drawn text, column tracking
//   extractors/text/redraw.rs            a run drawn over itself
using System;
using System.Collections.Generic;
using System.Text;
using XRay.Content.Internal.PdfOxide.Content;
using XRay.Content.Internal.PdfOxide.Fonts;

namespace XRay.Content.Internal.PdfOxide.Text;

internal sealed partial class OxTjBuffer
{
    /// <summary>Indexes in <see cref="Unicode"/> of spaces no glyph shows, ascending.</summary>
    internal List<int> InferredSpaceOffsets = new();
    /// <summary>A Type 3 font that names no character: each of its glyphs reads as <c>?</c>.</summary>
    internal bool UnmappedType3;
    internal bool Sheared;
    internal bool Mirrored;
    /// <summary>White on what may be white paper, see <see cref="OxTextExtractor.PaintsInvisibleText"/>.</summary>
    internal bool Invisible;
    /// <summary>How far TJ offsets moved the pen back into the ligature drawn last, in text space.</summary>
    internal float Pullback;
    /// <summary>The last glyph decoded to several letters.</summary>
    internal bool LigatureTail;
    /// <summary>The run starts where a TJ array left the pen, after a Td with no vertical move.</summary>
    internal bool PenContinuation;
    /// <summary>Length of <see cref="Unicode"/> when it was one glyph spelling a ligature, else 0.</summary>
    internal int LigatureLength;
    /// <summary>Set when the width was extended to a Tm that continues the run and nothing was drawn there yet.</summary>
    internal (int TextLength, float WidthBefore)? TmExtension;
    internal int TmJumps;
    internal float TmGapSum;
    internal List<OxDrawMark>? Draws;
    internal bool DrawsRuledOut;

    private InkState _ink;
    private float _inkStart, _inkEnd;

    private enum InkState { Blank, Spans, Unknown }

    /// <summary>The share of a space that has to lie on the glyph before it for the space to be no gap.</summary>
    private const float RoomlessSpaceOverlap = 0.9f;

    internal void NoteInk(float pen, float glyphWidth)
    {
        float end = pen + MathF.Max(glyphWidth, 0.0f);
        switch (_ink)
        {
            case InkState.Blank:
                (_ink, _inkStart, _inkEnd) = (InkState.Spans, pen, end);
                break;
            case InkState.Spans:
                _inkStart = MathF.Min(_inkStart, pen);
                _inkEnd = MathF.Max(_inkEnd, end);
                break;
        }
    }

    internal void InkUnknown() => _ink = InkState.Unknown;

    internal (float Start, float End)? UserInkRange() => _ink == InkState.Spans
        ? (UserPosX + _inkStart * UserHScale, UserPosX + _inkEnd * UserHScale)
        : null;

    /// <summary>
    /// A space the pen was moved back for separates nothing: some producers draw a ligature, move back over it and
    /// show a space on top. Its advance goes to the ligature and the character is dropped.
    /// </summary>
    internal bool AbsorbRoomlessSpace(float width)
    {
        if (!LigatureTail || Pullback < width * RoomlessSpaceOverlap || CharWidths.Count == 0) return false;
        CharWidths[^1] += width;
        Pullback = MathF.Max(Pullback - width, 0.0f);
        return true;
    }

    /// <summary>Whether text shown under <paramref name="state"/> would look the same as what the run holds.</summary>
    internal bool ContinuesUnder(OxGraphicsState state)
    {
        float textRise = state.FontSize > 0.0f ? state.TextRise / state.FontSize : 0.0f;
        return FillColorRgb == state.FillColorRgb
            && CharSpace == state.CharSpace
            && WordSpace == state.WordSpace
            && HorizontalScaling == state.HorizontalScaling
            && RenderMode == state.RenderMode
            && Invisible == OxTextExtractor.PaintsInvisibleText(state)
            && TextRise == textRise;
    }

    /// <summary>One glyph's advance, shared by the letters it decodes to.</summary>
    internal void PushLetterWidths(int letters, float width)
    {
        for (int i = 0; i < letters; i++) CharWidths.Add(width / letters);
    }

    internal void RecordDecode(int lengthBefore, bool singleCode)
    {
        if (lengthBefore == 0 && singleCode && OxTextHelpers.IsLigatureExpansion(Unicode)) LigatureLength = Unicode.Length;
    }

    internal bool IsLoneLigature => LigatureLength != 0 && LigatureLength == Unicode.Length;

    internal void PushActualText(string actualText)
    {
        int before = Unicode.Length;
        Unicode.Append(actualText);
        RecordDecode(before, true);
    }

    /// <summary>
    /// Move the end of the run to where a continuing Tm put the pen. Until something is drawn there the run still ends
    /// where it did.
    /// </summary>
    internal void ExtendToContinuingTm(float advance, int textLength)
    {
        float before = EndsAtContinuingTm() ?? AccumulatedWidth;
        AccumulatedWidth = advance;
        TmExtension = advance > before ? (textLength, before) : null;
    }

    internal void AddWidth(float width)
    {
        AccumulatedWidth += width;
        if (width != 0.0f) TmExtension = null;
    }

    /// <summary>Set when a positioning operator moved the pen between the glyphs one /ActualText stands for.</summary>
    internal bool ReplacementMoved;

    internal float? EndsAtContinuingTm() =>
        TmExtension is { } mark && mark.TextLength == Unicode.Length ? mark.WidthBefore : null;

    internal void PushInferredSpace()
    {
        InferredSpaceOffsets.Add(Unicode.Length);
        Unicode.Append(' ');
    }

    internal bool EndsWithWhitespace => Unicode.Length > 0 && char.IsWhiteSpace(Unicode[^1]);

    /// <summary>
    /// Restate the run in the units of a Tm that stretches or squeezes it (<c>restate_run_under_stretched_tm</c>): the
    /// widths stay where they are on the page.
    /// </summary>
    internal void RestateUnderStretchedTm(float a, float e)
    {
        float ratio = StartMatrix.A / a;
        for (int i = 0; i < CharWidths.Count; i++) CharWidths[i] *= ratio;
        UserHScale /= ratio;
        StartMatrix = StartMatrix with { A = a };
        AccumulatedWidth = OxTextExtractor.TextSpaceAdvance(StartMatrix, 0, e, StartMatrix.F);
        _inkStart *= ratio;
        _inkEnd *= ratio;
        if (TmExtension is { } mark) TmExtension = (mark.TextLength, mark.WidthBefore * ratio);
        LigatureTail = false;
    }

    /// <summary>Remember that a Tm restarted the drawing inside this run (redraw.rs, <c>mark_draw</c>).</summary>
    internal void MarkDraw(float e, float f, float pen)
    {
        OxMatrix m = StartMatrix;
        float axis = OxMatrix.Hypot(m.A, m.B);
        float ctmScale = MathF.Abs(UserHScale) / axis;
        float across = 0.0f;
        if (axis > 0.0f && float.IsFinite(ctmScale)) across = ((f - m.F) * m.A - (e - m.E) * m.B) / axis * ctmScale;
        else DrawsRuledOut = true;
        (Draws ??= new()).Add(new OxDrawMark(CharWidths.Count, pen, across));
    }

    /// <summary>How far back a second copy of a glyph is looked for.</summary>
    private const int MaxTwinDistance = 1024;

    /// <summary>
    /// Drop the pieces of the run that were drawn over an earlier piece, glyph on glyph: a producer that fakes bold
    /// weight or paints fill and outline apart shows the same letters twice under one Tm after another
    /// (redraw.rs, <c>drop_redrawn_draws</c>).
    /// </summary>
    internal void DropRedrawnDraws()
    {
        if (Draws is not { Count: > 0 } draws || DrawsRuledOut || Wmode != 0 || Mirrored || RotationDegrees % 90.0f != 0.0f)
        {
            return;
        }

        var runes = new List<Rune>(CharWidths.Count);
        var starts = new List<int>(CharWidths.Count);
        int at = 0;
        foreach (Rune r in Unicode.ToString().EnumerateRunes())
        {
            runes.Add(r);
            starts.Add(at);
            at += r.Utf16SequenceLength;
        }
        if (runes.Count != CharWidths.Count) return;

        bool vertical = MathF.Abs(RotationDegrees) == 90.0f;
        float origin = vertical ? UserPosX : UserPosY;
        float sign = vertical ? -MathF.CopySign(1.0f, StartMatrix.B) : MathF.CopySign(1.0f, StartMatrix.A);
        var pens = new float[runes.Count];
        var lines = new int[runes.Count];
        float pen = 0.0f;
        int line = RoundToInt(origin);
        for (int i = 0, next = 0; i < runes.Count; i++)
        {
            for (; next < draws.Count && draws[next].Glyph <= i; next++)
            {
                pen = draws[next].Pen;
                line = RoundToInt(origin + sign * draws[next].Across);
            }
            (pens[i], lines[i]) = (pen, line);
            pen += CharWidths[i];
        }

        // The glyphs drawn so far, by letter and line, so a run of thousands of pieces costs no pairwise scan.
        var drawn = new Dictionary<(int Rune, int Line), List<int>>();
        float scale = MathF.Abs(UserHScale);
        var gone = new bool[runes.Count];
        int dropped = 0;
        int indexed = 0;
        for (int k = 0; k < draws.Count; k++)
        {
            int first = draws[k].Glyph;
            int end = k + 1 < draws.Count ? draws[k + 1].Glyph : runes.Count;
            for (; indexed < first; indexed++)
            {
                var key = (runes[indexed].Value, lines[indexed]);
                if (!drawn.TryGetValue(key, out List<int>? places)) drawn[key] = places = new List<int>();
                places.Add(indexed);
            }

            bool covered = true;
            for (int i = first; i < end && covered; i++) covered = LiesOnEarlier(i);
            if (!covered) continue;
            for (int i = first; i < end; i++) gone[i] = true;
            dropped += end - first;
        }
        if (dropped == 0) return;

        var text = new StringBuilder(Unicode.Length);
        var widths = new List<float>(CharWidths.Count);
        var inferred = new List<int>();
        int mark = 0;
        for (int i = 0; i < runes.Count; i++)
        {
            while (mark < InferredSpaceOffsets.Count && InferredSpaceOffsets[mark] < starts[i]) mark++;
            if (gone[i]) continue;
            if (mark < InferredSpaceOffsets.Count && InferredSpaceOffsets[mark] == starts[i]) inferred.Add(text.Length);
            text.Append(runes[i].ToString());
            widths.Add(CharWidths[i]);
        }
        (Unicode, CharWidths, InferredSpaceOffsets) = (text, widths, inferred);

        bool LiesOnEarlier(int i)
        {
            if (!drawn.TryGetValue((runes[i].Value, lines[i]), out List<int>? places)) return false;
            float advance = CharWidths[i] * scale;
            for (int p = places.Count - 1; p >= 0 && i - places[p] <= MaxTwinDistance; p--)
            {
                if (OxTextExtractor.OverlapsAsOneGlyph(advance, (pens[places[p]] - pens[i]) * scale)) return true;
            }
            return false;
        }
    }

    private static int RoundToInt(float value) => (int)Math.Clamp(MathF.Round(value, MidpointRounding.AwayFromZero), -1e9f, 1e9f);
}

/// <summary>Where a Tm restarted the drawing: the next glyph's index, the pen in text space, the offset across the line.</summary>
internal readonly record struct OxDrawMark(int Glyph, float Pen, float Across);

internal sealed partial class OxTextExtractor
{
    // ---- the pen -------------------------------------------------------------------

    private enum PenSeam { None, TjArrayEnd, ContinuesPen }

    /// <summary>What the operator before this one left for the next to know; every operator but Td/TD drops it.</summary>
    private PenSeam _penSeam;
    /// <summary>The text matrix the last positioning operator set, while nothing was drawn from it.</summary>
    private OxMatrix? _positionedPen;
    /// <summary>The text matrix at the end of what was drawn before that.</summary>
    private OxMatrix? _drawnEnd;
    private float? _leadThreshold;

    /// <summary>The Tc and font size under which the last array took the pull of a negative Tc back.</summary>
    private (float CharSpace, float FontSize)? _tjPullCarry;
    /// <summary>The pen and Tc after an operator that ended with a glyph.</summary>
    private (OxMatrix TextMatrix, float CharSpace)? _glyphPen;

    /// <summary>Set Tlm and Tm, remembering where the drawing had got to.</summary>
    private void PositionPen(OxMatrix lineMatrix)
    {
        _drawnEnd = CurrentDrawnEnd();
        OxGraphicsState state = StateStack.Current;
        state.TextLineMatrix = lineMatrix;
        state.TextMatrix = lineMatrix;
        _positionedPen = lineMatrix;
    }

    private OxMatrix? CurrentDrawnEnd()
    {
        OxMatrix pen = StateStack.Current.TextMatrix;
        return _positionedPen is null || _positionedPen == pen ? _drawnEnd : pen;
    }

    private void ForgetDrawnEnd()
    {
        _positionedPen = null;
        _drawnEnd = null;
    }

    /// <summary>
    /// Whether a move to the given place stays on the line of a replacement whose glyphs are still being drawn. Thai and
    /// Lao syllables are drawn glyph by glyph under one /ActualText; a run ended by the first move was as wide as the
    /// first glyph, and the rest of the syllable read as a gap.
    /// </summary>
    private bool MovesWithinReplacement(float e, float f)
    {
        if (TjSpanBuffer is not { Wmode: 0 } buffer || !PeekCurrentActualText().AlreadyEmitted) return false;
        OxMatrix start = buffer.StartMatrix;
        if (!RunContinuesAlong(start, 0, e, f, StateStack.Current.FontSize, buffer.AccumulatedWidth)) return false;
        buffer.ReplacementMoved = true;
        return true;
    }

    /// <summary>The replacement reaches as far as its glyphs do; without a move between them that is their advances.</summary>
    private void AddReplacementWidth(float width)
    {
        if (TjSpanBuffer is not { } buffer) return;
        if (!buffer.ReplacementMoved) { buffer.AddWidth(width); return; }
        OxMatrix pen = StateStack.Current.TextMatrix;
        float reach = TextSpaceAdvance(buffer.StartMatrix, 0, pen.E, pen.F);
        if (reach > buffer.AccumulatedWidth) buffer.AddWidth(reach - buffer.AccumulatedWidth);
    }

    private void CarryPenSeam(PenSeam seam, float ty)
    {
        if (ty == 0.0f && seam == PenSeam.TjArrayEnd) _penSeam = PenSeam.ContinuesPen;
    }

    private bool CurrentFontGivesWidths() =>
        CachedCurrentFont is { } font && (font.HasExplicitWidths() || font.HasStandardFontMetrics());

    /// <summary>
    /// How far the pen stands back inside the text drawn before it, in text space; null when it does not. An
    /// overprinted run (a line drawn again from its start) sits there, and its gaps are not the gaps of the line.
    /// </summary>
    private float? PenSetBackDepth()
    {
        if (CurrentDrawnEnd() is not { } end) return null;
        (float along, float across, float scale) = BaselineReach(StateStack.Current.TextMatrix, end);
        float em = StateStack.Current.FontSize * scale;
        return along > 0.25f * em && across < 0.5f * em ? along / scale : null;
    }

    /// <summary>How far <paramref name="to"/> lies from <paramref name="from"/> along and across its baseline, on the page.</summary>
    private (float Along, float Across, float Scale) BaselineReach(OxMatrix from, OxMatrix to)
    {
        OxMatrix ctm = StateStack.Current.Ctm;
        OxPoint User(in OxMatrix m, float x)
        {
            OxPoint p = m.TransformPoint(x, 0.0f);
            return ctm.TransformPoint(p.X, p.Y);
        }
        OxPoint origin = User(from, 0.0f), unit = User(from, 1.0f), end = User(to, 0.0f);
        float dx = unit.X - origin.X, dy = unit.Y - origin.Y;
        float scale = OxMatrix.Hypot(dx, dy);
        float ex = end.X - origin.X, ey = end.Y - origin.Y;
        return ((ex * dx + ey * dy) / scale, MathF.Abs(ey * dx - ex * dy) / scale, scale);
    }

    /// <summary>A word gap inside an overprinted run counts only for what reaches past the drawn text.</summary>
    private void InsertSpacePastDrawnRun(float offset, float depth, bool closesLtrRun)
    {
        float pastEnd = TjOffsetAdvance(offset) - depth;
        if (CurrentDrawnEnd() is not { } end || !(pastEnd > TjOffsetAdvance(CalculateAdaptiveTjThreshold()))) return;

        OxMatrix pen = StateStack.Current.TextMatrix;
        StateStack.Current.TextMatrix = end;
        InsertSpaceAsSpan(closesLtrRun);
        StateStack.Current.TextMatrix = pen;
    }

    /// <summary>
    /// A TJ array whose first element is a word gap ends the open run. Its threshold is taken before the run is flushed,
    /// and a run that was drawn over earlier text ends where that text did.
    /// </summary>
    private void PrepareTjLead(IReadOnlyList<OxTextElement> array)
    {
        if (array.Count == 0 || array[0] is not OxTextElement.Offset lead) return;

        float threshold = ShowingContext.CalculateAdaptiveTjThreshold();
        _leadThreshold = threshold;
        if (!(lead.Value < threshold) || TjSpanBuffer is not { } run) return;

        if (PenSetBackDepth() is not null && CurrentDrawnEnd() is { } end && run.UserHScale > 0.0f)
        {
            (float along, _, float scale) = BaselineReach(run.StartMatrix, end);
            float width = along / run.UserHScale;
            if (scale > 0.0f && float.IsFinite(width)) run.AccumulatedWidth = width;
        }
        run.TmExtension = null;
    }

    internal float TjOffsetAdvance(float offset)
    {
        OxGraphicsState state = StateStack.Current;
        return state.TextWMode == 0
            ? -offset / 1000.0f * state.FontSize * state.HorizontalScaling / 100.0f
            : -offset / 1000.0f * state.FontSize;
    }

    // ---- a negative Tc taken back by TJ offsets (adaptive_spacing.rs) ----------------

    private const int MinCompensatedBoundaries = 3;
    /// <summary>A gap below half a cell in a fixed-pitch font is letter spacing.</summary>
    private const float MonospaceWordGapCells = 0.5f;

    /// <summary>What to add to an offset before it is measured against the word gap.</summary>
    private readonly record struct TjPull(float Glyph, float Lead, int LeadIndex);

    /// <summary>
    /// How much of the TJ offsets of <paramref name="array"/> only cancels a negative Tc.
    /// </summary>
    /// <remarks>
    /// A producer that tracks text with <c>-0.03 Tc</c> and writes the letters one by one adds the 30 units back in
    /// every offset (or most of them), so the glyphs stand where the font puts them while each offset alone looks like
    /// a small gap. Taking the pull back leaves the gap that is really on the page.
    /// </remarks>
    private TjPull TjCompensatedPull(IReadOnlyList<OxTextElement> array)
    {
        OxGraphicsState state = StateStack.Current;
        var key = (state.CharSpace, state.FontSize);
        float pull = -state.CharSpace * 1000.0f / state.FontSize;
        if (state.CharSpace >= 0.0f || state.FontSize <= 0.0f || !float.IsFinite(pull))
        {
            _tjPullCarry = null;
            return new TjPull(0.0f, 0.0f, -1);
        }

        bool carried = _tjPullCarry == key;
        float lead = carried && _glyphPen is { } glyphPen
            && glyphPen.TextMatrix == state.TextMatrix && glyphPen.CharSpace == state.CharSpace
                ? pull : 0.0f;
        int leadIndex = -1;
        for (int i = 0; i < array.Count; i++)
        {
            if (array[i] is OxTextElement.Str { Bytes.Length: > 0 }) break;
            if (array[i] is OxTextElement.Offset { Value: not 0.0f }) { leadIndex = i; break; }
        }

        if (state.FontName is not { } name || !Fonts.TryGetValue(name, out OxFontInfo? font) || font.Subtype == "Type0")
        {
            _tjPullCarry = null;
            return new TjPull(0.0f, lead, leadIndex);
        }

        int boundaries = 0, compensated = 0, cancelling = 0;
        int glyphs = 0;   // bytes of the string right before the offset, 0 when an offset stands between
        foreach (OxTextElement element in array)
        {
            switch (element)
            {
                case OxTextElement.Str { Bytes.Length: > 0 } text:
                    boundaries += text.Bytes.Length - 1;
                    glyphs = text.Bytes.Length;
                    break;
                case OxTextElement.Offset { Value: not 0.0f } offset:
                    if (glyphs == 0) break;
                    boundaries++;
                    if (glyphs == 1 && float.IsFinite(offset.Value))
                    {
                        compensated++;
                        if (offset.Value >= -1.5f * pull && offset.Value <= -0.5f * pull) cancelling++;
                    }
                    glyphs = 0;
                    break;
            }
        }

        bool enough = compensated >= MinCompensatedBoundaries && (long)compensated * 2 >= boundaries;
        bool allCarried = carried && compensated > 0 && compensated == boundaries;
        bool accepted = (enough || allCarried) && (long)cancelling * 3 >= compensated;
        if (boundaries > 0) _tjPullCarry = accepted ? key : null;
        return new TjPull(accepted ? pull : 0.0f, lead, leadIndex);
    }

    /// <param name="glyphBefore">A glyph and no other offset stands right before this one.</param>
    private static float TjOffsetGlyphGap(int index, float offset, bool glyphBefore, in TjPull pull)
    {
        if (pull.Glyph > 0.0f && offset != 0.0f && glyphBefore) return offset + pull.Glyph;
        if (pull.Lead > 0.0f && pull.LeadIndex == index) return offset + pull.Lead;
        return offset;
    }

    private void NoteShowEnd(bool endsWithGlyph)
    {
        OxGraphicsState state = StateStack.Current;
        _glyphPen = endsWithGlyph ? (state.TextMatrix, state.CharSpace) : null;
    }

    private void NoteTjEnd(byte[] text)
    {
        if (text.Length > 1) _tjPullCarry = null;
        NoteShowEnd(text.Length > 0);
    }

    private static bool TjEndsWithGlyph(IReadOnlyList<OxTextElement> array)
    {
        for (int i = array.Count - 1; i >= 0; i--)
        {
            if (array[i] is OxTextElement.Str { Bytes.Length: > 0 }) return true;
            if (array[i] is OxTextElement.Offset { Value: not 0.0f }) return false;
        }
        return false;
    }

    /// <summary>
    /// Whether an offset after a glyph of a fixed-pitch font only spaces the letters: less than half a cell is no word
    /// gap, since a word gap there is a whole cell.
    /// </summary>
    private bool IsMonospaceLetterSpacing(IReadOnlyList<OxTextElement> array, int index, float offset)
    {
        OxGraphicsState state = StateStack.Current;
        if (state.RenderMode is 3 or 7) return false;
        if (state.FontName is not { } name || !Fonts.TryGetValue(name, out OxFontInfo? font)) return false;
        if (font.Subtype is "Type0" or "Type3") return false;
        if (index == 0 || array[index - 1] is not OxTextElement.Str { Bytes.Length: > 0 } previous) return false;

        float cell = font.GetGlyphWidth(previous.Bytes[^1]);
        if (!float.IsFinite(cell) || cell <= 0.0f || -offset >= cell * MonospaceWordGapCells) return false;
        if (font.IsGlyphless) return false;
        return (font.Flags is { } flags && (flags & 1) != 0) || font.HasMonospaceName || font.HasOneGlyphAdvance;
    }

    // ---- a Tm that continues the open run (advance.rs) -------------------------------

    /// <summary>The gap a Tm has to leave, as a share of the font's space, to part two words.</summary>
    private const float TmWordGapOfSpace = 0.85f;
    /// <summary>The same before the run's own letter spacing is taken off.</summary>
    private const float TmLeastWordGapOfSpace = 0.8f;
    /// <summary>The narrowest space assumed: a font that declares less spaces its words wider than that.</summary>
    private const float TmWordSpaceFloor = 278.0f;
    /// <summary>A single letter may be the initial of a word set in small caps.</summary>
    private const float TmLoneLetterGapOfSpace = 1.5f;
    /// <summary>Share of an em between two words of an invisible OCR layer (span_merging.rs).</summary>
    internal const float OcrLayerMinWordGapEm = 0.015f;

    /// <summary>
    /// The text-space width the run has when the pen stands at (<paramref name="e"/>, <paramref name="f"/>).
    /// </summary>
    internal static float TextSpaceAdvance(in OxMatrix start, byte wmode, float e, float f)
    {
        float dx = e - start.E;
        if (wmode != 0) return dx;
        if (start.B == 0.0f && start.A > 0.0f) return dx / start.A;
        float axis = start.A * start.A + start.B * start.B;
        return axis == 0.0f ? dx : (dx * start.A + (f - start.F) * start.B) / axis;
    }

    /// <summary>Whether the pen stays on the run's line and lands at most three ems (30 pt at least) past its end.</summary>
    private static bool RunContinuesAlong(in OxMatrix start, byte wmode, float e, float f, float fontSize, float accumulated)
    {
        float dx = e - start.E, dy = f - start.F;
        if (wmode != 0)
        {
            return MathF.Abs(dy) <= MathF.Max(MathF.Abs(fontSize * start.D) * 0.5f, 0.5f) && e >= start.E;
        }

        float axis = MathF.Sqrt(start.A * start.A + start.B * start.B);
        (float ux, float uy) = axis > 0.0f ? (start.A / axis, start.B / axis) : (1.0f, 0.0f);
        float along = ux * dx + uy * dy;
        float across = -uy * dx + ux * dy;
        float lineScale = MathF.Sqrt(start.C * start.C + start.D * start.D);
        float tolerance = MathF.Max(MathF.Abs(fontSize * lineScale) * 0.5f, 0.5f);
        if (!(MathF.Abs(across) <= tolerance && along >= 0.0f)) return false;
        return along - accumulated <= MathF.Max(MathF.Abs(fontSize * axis * 3.0f), 30.0f);
    }

    /// <summary>
    /// Whether the open run goes on after <paramref name="tm"/>; when it does, the run is extended to the new pen.
    /// </summary>
    /// <remarks>
    /// Producers that place every glyph with its own Tm would give thousands of one-letter spans, so a Tm that stays on
    /// the line keeps the run. It does not when the gap is a word gap, which only the run knows: its letters' own
    /// spacing and the font's space decide.
    /// </remarks>
    private bool ContinuesUnderTm(OxOperator.Tm tm)
    {
        if (!MergingConfig.MergeTmTjRuns || TjSpanBuffer is not { } buffer) return false;

        OxMatrix start = buffer.StartMatrix;
        float fontSize = StateStack.Current.FontSize;
        if (!(MathF.Abs(tm.F - start.F) <= MathF.Max(MathF.Abs(fontSize * start.D) * 0.5f, 0.5f))
            || tm.B != start.B || tm.C != start.C || tm.D != start.D)
        {
            return false;
        }

        float axis = OxMatrix.Hypot(start.A, start.B);
        float reach = axis > 0.0f ? buffer.AccumulatedWidth * axis : buffer.AccumulatedWidth;
        if (!buffer.IsEmpty && tm.A == start.A && tm.E >= start.E
            && RunContinuesAlong(start, buffer.Wmode, tm.E, tm.F, fontSize, reach)
            && !(XObjectDepth == 0 && TmPartsOcrLayerWords(buffer, tm.E))
            && !TmPartsWords(buffer, tm.E, fontSize))
        {
            float advance = TextSpaceAdvance(start, buffer.Wmode, tm.E, tm.F);
            float gap = advance - buffer.AccumulatedWidth;
            int textLength = buffer.Unicode.Length;
            if (buffer.Wmode == 0 && buffer.IsMonospace && !buffer.EndsWithWhitespace && buffer.CachedFont is { } font)
            {
                float cell = font.GetSpaceGlyphWidth() / 1000.0f * fontSize;
                if (cell > 0.0f && gap > cell * 0.5f)
                {
                    buffer.PushInferredSpace();
                    buffer.CharWidths.Add(gap);
                }
            }

            buffer.TmJumps++;
            buffer.TmGapSum += gap;
            buffer.MarkDraw(tm.E, tm.F, advance);
            buffer.ExtendToContinuingTm(advance, textLength);
            buffer.LigatureTail = false;
            return true;
        }

        if (StretchedTmStartsAtThePen(buffer, tm.A, tm.E, MergingConfig.SevereOverlapThresholdPt))
        {
            buffer.RestateUnderStretchedTm(tm.A, tm.E);
            buffer.DrawsRuledOut = true;
            return true;
        }
        return false;
    }

    private static bool StretchedTmStartsAtThePen(OxTjBuffer buffer, float a, float e, float severeOverlapPt)
    {
        OxMatrix start = buffer.StartMatrix;
        if (buffer.IsEmpty || buffer.Wmode != 0 || start.B != 0.0f || start.A <= 0.0f || a <= 0.0f || a == start.A || e < start.E)
        {
            return false;
        }
        float gap = (TextSpaceAdvance(start, 0, e, start.F) - buffer.AccumulatedWidth) * buffer.UserHScale;
        return gap >= severeOverlapPt && gap <= OxTextHelpers.EdgeRoundingError(e);
    }

    private static bool TmPartsOcrLayerWords(OxTjBuffer buffer, float e)
    {
        OxMatrix start = buffer.StartMatrix;
        if (buffer.RenderMode != 3 || buffer.Wmode != 0 || start.B != 0.0f || start.A <= 0.0f) return false;
        float end = buffer.EndsAtContinuingTm() ?? buffer.AccumulatedWidth;
        float gap = (TextSpaceAdvance(start, 0, e, start.F) - end) * buffer.UserHScale;
        return gap >= OcrLayerMinWordGapEm * buffer.EffectiveFontSize;
    }

    private static bool TmPartsWords(OxTjBuffer buffer, float e, float fontSize)
    {
        OxMatrix start = buffer.StartMatrix;
        if (buffer.Wmode != 0 || buffer.IsMonospace || start.B != 0.0f || start.A <= 0.0f || buffer.EndsWithWhitespace
            || buffer.CachedFont is not { } font)
        {
            return false;
        }

        float gap = TextSpaceAdvance(start, 0, e, start.F) - buffer.AccumulatedWidth;
        float declared = font.Subtype == "Type3" ? font.GetGlyphWidth(0x20) * font.FontMatrixA / 0.001f : font.GetSpaceGlyphWidth();
        float space = MathF.Max(declared, TmWordSpaceFloor) / 1000.0f * fontSize * buffer.HorizontalScaling / 100.0f;
        if (!(gap >= TmLeastWordGapOfSpace * space)) return false;

        int letters = buffer.CharWidths.Count;
        if (letters < 2 && gap < TmLoneLetterGapOfSpace * space) return false;
        // Letters placed one by one may be tracked: their usual distance is no word gap.
        float placement = buffer.TmJumps > 0 && 2L * buffer.TmJumps + 1 >= letters ? buffer.TmGapSum / buffer.TmJumps : 0.0f;
        return gap - placement >= TmWordGapOfSpace * space && !OxTextHelpers.HasSpacelessScript(buffer.Unicode);
    }

    // ---- column tracking (tj_arrays.rs) ----------------------------------------------

    private const float ColumnTrackingEm = 2.0f;

    /// <summary>
    /// Append a string of a TJ array. A Tc of two ems or more spreads single letters over columns ("A" and "B" of a
    /// form's boxes), so each becomes a word of its own.
    /// </summary>
    private void AppendTjString(OxTjBuffer buffer, byte[] text)
    {
        OxGraphicsState state = StateStack.Current;
        float tracking = state.CharSpace * (state.HorizontalScaling / 100.0f);
        bool split = state.FontSize > 0.0f
            && state.CharSpace >= state.FontSize * ColumnTrackingEm
            && float.IsFinite(tracking) && tracking > 0.0f
            && buffer.Wmode == 0 && buffer.RotationDegrees == 0.0f && !buffer.Mirrored && buffer.RenderMode == 0
            && text.Length <= 32_767
            && HasLiteralAsciiDecoding(text);

        int unicodeStart = buffer.Unicode.Length;
        int widthsStart = buffer.CharWidths.Count;
        AppendAdvanceBuffer(buffer, text);
        if (!split || buffer.Unicode.Length - unicodeStart != text.Length || buffer.CharWidths.Count - widthsStart != text.Length)
        {
            return;
        }

        List<float> widths = buffer.CharWidths.GetRange(widthsStart, text.Length);
        buffer.CharWidths.RemoveRange(widthsStart, text.Length);
        buffer.Unicode.Length = unicodeStart;
        for (int i = 0; i < text.Length; i++)
        {
            buffer.Unicode.Append((char)text[i]);
            float width = widths[i];
            if (float.IsFinite(width) && width > tracking && i + 1 < text.Length
                && char.IsAsciiLetterOrDigit((char)text[i]) && char.IsAsciiLetterOrDigit((char)text[i + 1]))
            {
                buffer.PushInferredSpace();
                buffer.CharWidths.Add(width - tracking);
                buffer.CharWidths.Add(tracking);
            }
            else
            {
                buffer.CharWidths.Add(width);
            }
        }
    }

    private bool HasLiteralAsciiDecoding(byte[] text)
    {
        if (CachedCurrentFont is not { Subtype: "Type1" or "TrueType" } font) return false;
        char[] table = font.GetByteToCharTable();
        foreach (byte b in text)
        {
            if (b >= 0x80 || table[b] != b) return false;
        }
        return true;
    }

    // ---- drawn twice -----------------------------------------------------------------

    /// <summary>Whether two copies of a glyph this far apart are one glyph drawn twice.</summary>
    internal static bool OverlapsAsOneGlyph(float advance, float dx) =>
        MathF.Abs(dx) < MathF.Min(advance * DedupOverlapRatio, DedupOverlapCapPt);

    /// <summary>Where an ideographic glyph's baseline lies from the middle of its column, in ems.</summary>
    private const float ColumnBaselineEm = 0.38f;

    /// <summary>
    /// Restate a run of a vertical font as a line turned a quarter clockwise. The two are laid out alike, reading down
    /// with the next line to the left, and everything after this reads turned lines in their own frame.
    /// </summary>
    /// <remarks>
    /// Upstream writes the column's length as the box's width, to the left of the pen: a long column then lies outside
    /// the page and is dropped, and the rest sort by its far end.
    /// </remarks>
    private static void TurnColumn(OxTextSpan span, float penX, float penY, float advance)
    {
        float turned = span.RotationDegrees - 90.0f;
        if (turned <= -180.0f) turned += 360.0f;
        // The pen of a vertical font runs through the middle of the column, its baseline beside it.
        (float sin, float cos) = MathF.SinCos(turned * (MathF.PI / 180.0f));
        float drop = ColumnBaselineEm * span.FontSize;
        span.Bbox = new OxRect(penX + drop * sin, penY - drop * cos, MathF.Abs(advance), span.FontSize);
        span.RotationDegrees = turned;
        span.Wmode = 0;
        span.InkXRange = null;
        for (int i = 0; i < span.CharWidths.Count; i++) span.CharWidths[i] = MathF.Abs(span.CharWidths[i]);
    }

    /// <summary>Add a finished span unless marked content hides it.</summary>
    /// <param name="invisible">It paints white, so it counts only where something was painted under it.</param>
    private void PushSpan(OxTextSpan span, bool invisible, byte renderMode)
    {
        if (ShowingContext.IsContentSuppressed()) return;
        span.PaintsWhite = invisible;
        span.InPlacedPdf = InsidePlacedPdf;
        span.OcrLayer = renderMode == 3 && XObjectDepth == 0;
        Spans.Add(span);
    }

    // ---- white text ------------------------------------------------------------------

    /// <summary>
    /// Whether the fill paints white where the page may be white: DeviceCMYK with no ink, or a resolved colour space
    /// at full value (extractors/text/mod.rs, <c>paints_invisible_text</c>). Whether it is invisible depends on what
    /// was painted under it.
    /// </summary>
    internal static bool PaintsInvisibleText(OxGraphicsState state)
    {
        if (state.RenderMode is not (0 or 4)) return false;
        switch (state.FillColorSpace)
        {
            case "DeviceCMYK":
                return state.FillColorCmyk is { } cmyk
                    && cmyk.C <= 0.001f && cmyk.M <= 0.001f && cmyk.Y <= 0.001f && cmyk.K <= 0.001f;
            case "DeviceGray" or "DeviceRGB" or "CalGray" or "CalRGB":
                (float r, float g, float b) = state.FillColorRgb;
                return r >= WhitePaintMin && g >= WhitePaintMin && b >= WhitePaintMin;
            default:
                return false;
        }
    }

    /// <summary>
    /// What the page paints that is not white, read only once a white run asks; it answers
    /// <c>null</c> to keep them all. Unset keeps them too.
    /// </summary>
    internal Func<List<OxRect>?>? PaintedRegions;

    /// <summary>How many white spans the page lost.</summary>
    internal int DroppedWhiteSpans { get; private set; }

    /// <summary>
    /// Drop white text over which nothing else is painted: hidden duplicate headers, blanked
    /// cells, stamps. A white label on a dark box or a photo stays. Ports
    /// <c>drop_unpainted_invisible_text</c> (extractors/text/marked_content.rs).
    /// </summary>
    private void DropUnpaintedWhiteText()
    {
        if (!Spans.Exists(span => span.PaintsWhite) || PaintedRegions?.Invoke() is not { } painted) return;
        long budget = MaxRegionComparisons;
        DroppedWhiteSpans = Spans.RemoveAll(span => span.PaintsWhite && IsUnpainted(span.Bbox, painted, ref budget));
    }

    /// <summary>The same for the glyph pass, glyph by glyph.</summary>
    private void DropUnpaintedWhiteChars()
    {
        if (!Chars.Exists(glyph => glyph.PaintsWhite) || PaintedRegions?.Invoke() is not { } painted) return;
        long budget = MaxRegionComparisons;
        Chars.RemoveAll(glyph => glyph.PaintsWhite && IsUnpainted(glyph.Bbox, painted, ref budget));
    }

    /// <summary>Region tests one page may take; text past them is kept.</summary>
    private const long MaxRegionComparisons = 50_000_000;

    private static bool IsUnpainted(in OxRect box, List<OxRect> painted, ref long budget)
    {
        foreach (var region in painted)
        {
            if (--budget < 0 || region.Intersects(box)) return false;
            Cancel.Every((int)(budget & 0x7FFFFFFF), 0xFFFF);
        }
        return true;
    }

    /// <summary>The least value of every channel that still prints as white.</summary>
    internal const float WhitePaintMin = 0.999f;
}
