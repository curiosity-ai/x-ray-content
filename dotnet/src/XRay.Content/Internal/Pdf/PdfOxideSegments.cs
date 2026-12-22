// The structure pipeline's own span producer: a port of
//   crates/xberg/src/pdf/oxide/hierarchy.rs :: extract_segments_from_page_inner
// together with the reading-order selection and inline-script rejoining it calls.
//
// This is deliberately NOT the plain-text path. Upstream runs two different span
// pipelines over the same page: `extract_page_text_column_aware` asks pdf_oxide for
// `ReadingOrder::ColumnAware` spans and assembles them into lines of text, while the
// structure pipeline asks for `ReadingOrder::TopToBottom`, repairs the order itself, and
// keeps every span whole. The difference matters because a `SegmentData` is one span, not
// one assembled line: that is what lets a heading, a bold lead-in and the prose after it
// live in the same paragraph and still come out as separate styled runs.
using System;
using System.Collections.Generic;
using System.Linq;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Layout;
using XRay.Content.Internal.PdfOxide.Text;

namespace XRay.Content.Internal.Pdf;

internal static class PdfOxideSegments
{
    // rejoin_inline_scripts gates (hierarchy.rs).
    private const int INLINE_SCRIPT_LOOKBACK = 8;
    private const float INLINE_SCRIPT_MIN_FONT_RATIO = 0.5f;
    private const float INLINE_SCRIPT_MAX_FONT_RATIO = 0.8f;
    private const float INLINE_SCRIPT_MIN_BASELINE_SHIFT_EM = 0.08f;
    private const float INLINE_SCRIPT_MAX_BASELINE_SHIFT_EM = 0.35f;
    private const float INLINE_SCRIPT_MAX_SUFFIX_GAP_EM = 0.12f;
    private const float INLINE_SCRIPT_MIN_SUFFIX_OVERLAP_EM = 0.001f;
    private const float INLINE_SCRIPT_MAX_SUFFIX_OVERLAP_EM = 0.1f;
    private const float INLINE_SCRIPT_SAME_BASELINE_TOLERANCE_EM = 0.02f;
    private const int INLINE_SCRIPT_MAX_CHARS = 4;
    private const float INLINE_SCRIPT_MIN_WIDTH_COVERAGE = 0.7f;
    private const float INLINE_SCRIPT_MAX_WIDTH_COVERAGE = 1.3f;

    /// <summary>
    /// One page's spans as the structure pipeline's segments.
    /// </summary>
    /// <param name="spans">The page's spans as the extractor produced them.</param>
    /// <param name="pageWidth">MediaBox width, used only by the two-column tests.</param>
    /// <param name="pageHeight">MediaBox height, likewise.</param>
    /// <param name="view">The page's visible box and rotation.</param>
    /// <param name="preserveScripts">
    /// Keep a raised or lowered run on its own baseline, as a segment of its own, so that the
    /// structure pipeline can mark it (<c>ScriptGeometry::Preserve</c>). Tables read their words
    /// with scripts folded into the base line.
    /// </param>
    /// <param name="headingRoles">The heading levels the page's marked content declares (<see cref="PdfTaggedHeadings"/>).</param>
    /// <param name="ordered">The spans already have their reading order, from the structure tree.</param>
    public static List<SegmentData> FromPage(
        IReadOnlyList<OxTextSpan> spans, float pageWidth, float pageHeight, PdfPageView? view = null,
        bool preserveScripts = false, Dictionary<int, byte>? headingRoles = null, bool ordered = false)
    {
        if (spans.Count == 0) return new List<SegmentData>();

        var work = new List<OxTextSpan>(spans.Count);
        foreach (var s in spans) work.Add(s.Clone());
        void Order(List<OxTextSpan> list) => OxTextFlowOrder.OrderForStructure(list, pageWidth, pageHeight);
        if (!ordered)
        {
            OxSpanCompare.SortSpansByVisualRows(work);
            if (preserveScripts) PdfScriptOrder.OrderOnBaseLines(work, Order);
            else Order(work);
            OxKeyValueRows.Reorder(work);
        }
        PdfArtifactTyping.ResolveUntypedPagination(work, view ?? PdfPageView.Upright(pageWidth, pageHeight));
        // Formulas are rebuilt before scripts are folded, while each run still has its own baseline.
        if (preserveScripts) work = PdfMathLatex.Rewrite(work);
        work = RejoinInlineScripts(work, preserveScripts);

        var segments = new List<SegmentData>(work.Count);
        var projected = preserveScripts ? new SegmentData?[work.Count] : null;
        for (int i = 0; i < work.Count; i++)
        {
            var span = work[i];
            if (span.ArtifactType is not null) continue;
            if (span.Text.Trim().Length == 0) continue;
            // Text set with a rise is drawn above its box's own baseline.
            float baseline = preserveScripts ? span.Bbox.Y + span.TextRise * span.FontSize : span.Bbox.Y;
            segments.Add(new SegmentData
            {
                Text = span.Text,
                X = span.Bbox.X,
                Y = baseline,
                Width = span.Bbox.Width,
                Height = span.Bbox.Height,
                FontSize = span.FontSize,
                // The producer only ever grades a run Bold or Normal, which is the exact test
                // upstream makes here (`span.font_weight == FontWeight::Bold`).
                IsBold = span.FontWeight == OxFontWeight.Bold,
                IsItalic = span.IsItalic,
                IsMonospace = span.IsMonospace,
                BaselineY = baseline,
                InferredSpaces = PdfTextRepair.InferredSpacesOf(span.Text, span.InferredSpaceOffsets),
                RotationDegrees = span.RotationDegrees,
                AssignedRole = span.Mcid is { } mcid && headingRoles is not null
                    && headingRoles.TryGetValue(mcid, out byte level) ? level : null,
                InkXRange = span.InkXRange is { } ink ? (ink.Start, ink.End, span.Bbox.X, span.Bbox.Width) : null,
            });
            if (projected is not null) projected[i] = segments[^1];
        }
        if (projected is not null) PdfScriptEvidence.Collect(work, projected);
        return PdfStructure.DedupeRedrawnSegments(WithoutObliqueWatermarks(segments));
    }

    /// <summary>
    /// The least ratio of an oblique run's size to the page's median upright size for it to read
    /// as a watermark. A diagonal column label is set in the body size.
    /// </summary>
    private const float WATERMARK_MIN_FONT_RATIO = 1.5f;

    /// <summary>
    /// The page's runs without a watermark that carries no <c>/Artifact</c> tag: large diagonal
    /// text over upright text (<c>without_oblique_watermarks</c>). A page whose oblique text
    /// outweighs the rest keeps everything, because there the oblique text is the page.
    /// </summary>
    internal static List<SegmentData> WithoutObliqueWatermarks(List<SegmentData> segments)
    {
        if (!HasObliqueOverlay(segments)) return segments;
        var sizes = segments.Where(s => !s.IsOblique && s.FontSize > 0f).Select(s => s.FontSize).ToList();
        if (sizes.Count == 0) return segments;
        sizes.Sort();
        float bodySize = sizes[sizes.Count / 2];
        return segments.FindAll(s =>
            s.AssignedRole is not null || !s.IsOblique || !(s.FontSize >= bodySize * WATERMARK_MIN_FONT_RATIO));
    }

    /// <summary>Whether diagonal text lies over a page whose other text outweighs it (<c>has_oblique_overlay</c>).</summary>
    internal static bool HasObliqueOverlay(List<SegmentData> segments)
    {
        int oblique = 0, other = 0;
        foreach (var segment in segments)
        {
            int chars = segment.Text.Count(c => !char.IsWhiteSpace(c));
            if (segment.IsOblique) oblique += chars;
            else other += chars;
        }
        return oblique > 0 && oblique < other;
    }

    // ── inline scripts ──────────────────────────────────────────────────────────────

    private readonly record struct ScriptAttachment(int ScriptIndex, int InsertionIndex, bool SeparateNote);

    /// <summary>
    /// Fold a super- or subscript run back into the word it belongs to.
    /// </summary>
    /// <remarks>
    /// A footnote marker or a chemical subscript arrives as its own span at a smaller size and
    /// a shifted baseline. Left alone it becomes its own segment, which splits the word around
    /// it into three and defeats every downstream test that reads whole words. Ports Rust
    /// <c>rejoin_inline_scripts</c>.
    /// </remarks>
    private static List<OxTextSpan> RejoinInlineScripts(List<OxTextSpan> spans, bool preserveScripts)
    {
        var notes = PdfNumericNotes.Collect(spans);
        var byBase = new Dictionary<int, List<ScriptAttachment>>();
        var attached = new bool[spans.Count];
        for (int scriptIndex = 0; scriptIndex < spans.Count; scriptIndex++)
        {
            if (byBase.ContainsKey(scriptIndex)) continue;
            if (FindInlineScriptBase(spans, attached, scriptIndex, preserveScripts) is not var (baseIndex, insertionIndex)) continue;
            attached[scriptIndex] = true;
            if (!byBase.TryGetValue(baseIndex, out var list)) byBase[baseIndex] = list = new List<ScriptAttachment>();
            list.Add(new ScriptAttachment(scriptIndex, insertionIndex, notes.NeedsBoundary(
                spans[baseIndex], spans[scriptIndex], scriptIndex + 1 < spans.Count ? spans[scriptIndex + 1] : null)));
        }

        if (byBase.Count == 0) return spans;

        var repaired = new List<OxTextSpan>(spans.Count);
        for (int index = 0; index < spans.Count; index++)
        {
            if (attached[index]) continue;
            if (byBase.TryGetValue(index, out var scripts))
            {
                byBase.Remove(index);
                EmitBaseWithScripts(spans[index], scripts, spans, repaired, preserveScripts);
            }
            else repaired.Add(spans[index]);
        }
        return repaired;
    }

    private static (int BaseIndex, int InsertionIndex)? FindInlineScriptBase(
        List<OxTextSpan> spans, bool[] attached, int scriptIndex, bool preserveScripts)
    {
        if (scriptIndex < 0 || scriptIndex >= spans.Count) return null;
        var script = spans[scriptIndex];
        if (!IsCompactHorizontalAsciiSpan(script)) return null;

        int start = Math.Max(0, scriptIndex - INLINE_SCRIPT_LOOKBACK);
        (int baseIndex, int insertion, float shift, float distance, int lag)? best = null;
        int end = preserveScripts ? Math.Min(spans.Count, scriptIndex + INLINE_SCRIPT_LOOKBACK + 1) : scriptIndex;
        for (int baseIndex = start; baseIndex < end; baseIndex++)
        {
            if (attached[baseIndex] || baseIndex == scriptIndex) continue;
            var baseSpan = spans[baseIndex];
            if (baseIndex > scriptIndex && !IsDisplacedScript(baseSpan, script)) continue;
            if (InlineScriptInsertion(baseSpan, script, baseIndex + 1 == scriptIndex, preserveScripts) is not int insertion)
                continue;
            var candidate = (baseIndex, insertion,
                Math.Abs(script.Bbox.Y - baseSpan.Bbox.Y),
                HorizontalAttachmentDistance(baseSpan, script),
                Math.Abs(scriptIndex - baseIndex));
            if (best is not { } b
                || candidate.Item3 < b.shift
                || (candidate.Item3 == b.shift && candidate.Item4 < b.distance)
                || (candidate.Item3 == b.shift && candidate.Item4 == b.distance && candidate.Item5 < b.lag))
                best = candidate;
        }
        return best is { } chosen ? (chosen.baseIndex, chosen.insertion) : null;
    }

    private static int? InlineScriptInsertion(
        OxTextSpan baseSpan, OxTextSpan script, bool immediatelyFollows, bool preserveScripts)
    {
        if (baseSpan.ArtifactType is not null || script.ArtifactType is not null
            || !IsHorizontalLtr(baseSpan)
            || !IsAscii(baseSpan.Text)
            || (!baseSpan.Text.Any(char.IsAsciiLetter) && !(preserveScripts && IsDisplacedScript(baseSpan, script)))
            || !HasValidSpanGeometry(baseSpan)
            || !HasValidSpanGeometry(script))
            return null;

        float fontRatio = script.FontSize / baseSpan.FontSize;
        if (fontRatio < INLINE_SCRIPT_MIN_FONT_RATIO || fontRatio > INLINE_SCRIPT_MAX_FONT_RATIO) return null;

        float baseRight = baseSpan.Bbox.X + baseSpan.Bbox.Width;
        float gap = script.Bbox.X - baseRight;
        float baselineShift = Math.Abs(script.Bbox.Y - baseSpan.Bbox.Y);
        if (baselineShift > baseSpan.FontSize * INLINE_SCRIPT_MAX_BASELINE_SHIFT_EM) return null;

        bool sameBaselineSuffix = immediatelyFollows
            && gap >= -baseSpan.FontSize * INLINE_SCRIPT_MAX_SUFFIX_OVERLAP_EM
            && (gap >= 0f || -gap >= baseSpan.FontSize * INLINE_SCRIPT_MIN_SUFFIX_OVERLAP_EM)
            && gap <= baseSpan.FontSize * INLINE_SCRIPT_MAX_SUFFIX_GAP_EM
            && baselineShift <= baseSpan.FontSize * INLINE_SCRIPT_SAME_BASELINE_TOLERANCE_EM;
        bool shiftedScript = baselineShift >= baseSpan.FontSize * INLINE_SCRIPT_MIN_BASELINE_SHIFT_EM
            && baselineShift <= baseSpan.FontSize * INLINE_SCRIPT_MAX_BASELINE_SHIFT_EM;
        float normalizedRise = Math.Abs(script.TextRise) * script.FontSize / baseSpan.FontSize;
        bool explicitRise = float.IsFinite(normalizedRise)
            && normalizedRise >= INLINE_SCRIPT_MIN_BASELINE_SHIFT_EM
            && normalizedRise <= INLINE_SCRIPT_MAX_BASELINE_SHIFT_EM;
        if (!sameBaselineSuffix && !shiftedScript && !explicitRise) return null;
        if (script.Bbox.X < baseSpan.Bbox.X || gap > baseSpan.FontSize * INLINE_SCRIPT_MAX_SUFFIX_GAP_EM) return null;

        int charCount = baseSpan.Text.Length;
        if (script.Bbox.X >= baseRight || baseRight - script.Bbox.X <= baseSpan.FontSize * 0.05f) return charCount;
        var origins = CharacterOrigins(baseSpan);
        if (origins is null) return null;
        int partition = 0;
        while (partition < origins.Count && origins[partition] < script.Bbox.X) partition++;
        return partition;
    }

    /// <summary>Raised or lowered against its base (<c>has_displaced_script_geometry</c>).</summary>
    private static bool IsDisplacedScript(OxTextSpan baseSpan, OxTextSpan script)
    {
        if (baseSpan.IsMonospace || script.IsMonospace || baseSpan.FontSize <= 0f) return false;
        float shift = Math.Abs(script.Bbox.Y + script.TextRise * script.FontSize
            - (baseSpan.Bbox.Y + baseSpan.TextRise * baseSpan.FontSize)) / baseSpan.FontSize;
        return shift is >= INLINE_SCRIPT_MIN_BASELINE_SHIFT_EM and <= INLINE_SCRIPT_MAX_BASELINE_SHIFT_EM;
    }

    private static bool IsCompactHorizontalAsciiSpan(OxTextSpan span)
    {
        int charCount = span.Text.Length;
        if (charCount == 0 || charCount > INLINE_SCRIPT_MAX_CHARS) return false;
        if (span.ArtifactType is not null || !IsAscii(span.Text)) return false;
        foreach (char c in span.Text)
        {
            if (char.IsWhiteSpace(c)) return false;
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('+' or '-' or '=' or '(' or ')' or ',' or '.')) return false;
        }
        return IsHorizontalLtr(span);
    }

    private static bool IsAscii(string text)
    {
        foreach (char c in text) if (c > 0x7F) return false;
        return true;
    }

    /// <summary>Horizontal left-to-right text painted on the page axis (Rust
    /// <c>is_horizontal_ltr</c>): the inline-script arithmetic is in raw page coordinates.</summary>
    private static bool IsHorizontalLtr(OxTextSpan span) =>
        span.Wmode == 0 && !span.RtlDrawLogical && Math.Abs(span.RotationDegrees) <= float.Epsilon;

    private static bool HasValidSpanGeometry(OxTextSpan span) =>
        float.IsFinite(span.Bbox.X) && float.IsFinite(span.Bbox.Y)
        && float.IsFinite(span.Bbox.Width) && float.IsFinite(span.Bbox.Height)
        && float.IsFinite(span.FontSize)
        && span.Bbox.Width > 0f && span.Bbox.Height > 0f && span.FontSize > 0f;

    /// <summary>Per-character left edges, from the producer's own offsets where they are
    /// trustworthy and from the advance widths, rescaled onto the bbox, where they are not.</summary>
    /// <summary>The text of <paramref name="baseSpan"/> ahead of a script drawn into or after it; empty when that is unknown.</summary>
    internal static string TextBefore(OxTextSpan baseSpan, OxTextSpan script)
    {
        if (baseSpan.RotationDegrees != 0f || script.Bbox.X >= baseSpan.Bbox.X + baseSpan.Bbox.Width - baseSpan.FontSize * INLINE_SCRIPT_MAX_SUFFIX_OVERLAP_EM)
            return baseSpan.Text;
        if (CharacterOrigins(baseSpan) is not { } origins) return "";
        int partition = 0;
        while (partition < origins.Count && origins[partition] < script.Bbox.X) partition++;
        return baseSpan.Text[..partition];
    }

    private static List<float>? CharacterOrigins(OxTextSpan span)
    {
        int charCount = span.Text.Length;
        float bboxRight = span.Bbox.X + span.Bbox.Width;
        if (span.CharXOffsets.Count == charCount
            && span.CharXOffsets.All(float.IsFinite)
            && StrictlyIncreasing(span.CharXOffsets)
            && span.CharXOffsets.Count > 0
            && span.CharXOffsets[0] >= span.Bbox.X
            && span.CharXOffsets[^1] <= bboxRight)
            return new List<float>(span.CharXOffsets);

        float widthSum = 0f;
        foreach (float w in span.CharWidths) widthSum += w;
        float coverage = widthSum / span.Bbox.Width;
        if (span.CharWidths.Count != charCount
            || !span.CharWidths.All(w => float.IsFinite(w) && w > 0f)
            || !float.IsFinite(widthSum) || widthSum <= 0f
            || coverage < INLINE_SCRIPT_MIN_WIDTH_COVERAGE || coverage > INLINE_SCRIPT_MAX_WIDTH_COVERAGE)
            return null;

        float scale = span.Bbox.Width / widthSum;
        float x = span.Bbox.X;
        var origins = new List<float>(charCount);
        foreach (float w in span.CharWidths)
        {
            origins.Add(x);
            x += w * scale;
        }
        return origins;
    }

    private static bool StrictlyIncreasing(List<float> values)
    {
        for (int i = 0; i + 1 < values.Count; i++) if (!(values[i] < values[i + 1])) return false;
        return true;
    }

    private static float HorizontalAttachmentDistance(OxTextSpan baseSpan, OxTextSpan script)
    {
        float baseRight = baseSpan.Bbox.X + baseSpan.Bbox.Width;
        return script.Bbox.X <= baseRight ? 0f : script.Bbox.X - baseRight;
    }

    private static void EmitBaseWithScripts(
        OxTextSpan baseSpan, List<ScriptAttachment> scripts, List<OxTextSpan> spans, List<OxTextSpan> output,
        bool preserveScripts)
    {
        scripts.Sort((left, right) =>
        {
            int byIndex = left.InsertionIndex.CompareTo(right.InsertionIndex);
            return byIndex != 0 ? byIndex : spans[left.ScriptIndex].Bbox.X.CompareTo(spans[right.ScriptIndex].Bbox.X);
        });

        int rangeStart = 0;
        int charCount = baseSpan.Text.Length;
        foreach (var script in scripts)
        {
            var fragment = script.InsertionIndex > rangeStart
                ? SplitSpan(baseSpan, rangeStart, script.InsertionIndex) : null;
            var original = spans[script.ScriptIndex];
            if (preserveScripts && !script.SeparateNote && IsDisplacedScript(baseSpan, original))
            {
                if (fragment is not null) output.Add(fragment);
                output.Add(original);
                rangeStart = script.InsertionIndex;
                continue;
            }
            var normalized = NormalizeScriptSpan(original, baseSpan);
            // The join loses the size and rise that tell a note's number from the digits before it.
            if (script.SeparateNote) normalized.Text = " " + normalized.Text;
            if (script.InsertionIndex == charCount)
            {
                if (fragment is not null)
                {
                    AppendSpanText(fragment, normalized);
                    output.Add(fragment);
                }
                else if (output.Count > 0) AppendSpanText(output[^1], normalized);
            }
            else
            {
                if (fragment is not null) output.Add(fragment);
                output.Add(normalized);
            }
            rangeStart = script.InsertionIndex;
        }
        if (SplitSpan(baseSpan, rangeStart, charCount) is { } tail) output.Add(tail);
    }

    private static void AppendSpanText(OxTextSpan target, OxTextSpan suffix)
    {
        target.Text += suffix.Text;
        float targetRight = target.Bbox.X + target.Bbox.Width;
        float suffixRight = suffix.Bbox.X + suffix.Bbox.Width;
        target.Bbox = new OxRect(target.Bbox.X, target.Bbox.Y,
            Math.Max(targetRight, suffixRight) - target.Bbox.X, target.Bbox.Height);
        target.CharXOffsets.Clear();
        target.CharWidths.Clear();
    }

    private static OxTextSpan? SplitSpan(OxTextSpan span, int start, int end)
    {
        if (start >= end) return null;
        int charCount = span.Text.Length;
        if (start == 0 && end == charCount) return span.Clone();
        var origins = CharacterOrigins(span);
        if (origins is null) return null;

        var fragment = span.Clone();
        fragment.Text = span.Text.Substring(start, end - start);
        float x = origins[start];
        float endX = end < origins.Count ? origins[end] : span.Bbox.X + span.Bbox.Width;
        fragment.Bbox = new OxRect(x, span.Bbox.Y, Math.Max(endX - x, 0f), span.Bbox.Height);
        fragment.CharXOffsets = origins.GetRange(start, end - start);
        fragment.CharWidths = span.CharWidths.Count == charCount
            ? span.CharWidths.GetRange(start, end - start)
            : new List<float>();
        return fragment;
    }

    /// <summary>The script run wearing its base's typography, so the two read as one word.</summary>
    private static OxTextSpan NormalizeScriptSpan(OxTextSpan script, OxTextSpan baseSpan)
    {
        var normalized = script.Clone();
        normalized.Bbox = new OxRect(script.Bbox.X, baseSpan.Bbox.Y, script.Bbox.Width, baseSpan.Bbox.Height);
        normalized.FontName = baseSpan.FontName;
        normalized.FontSize = baseSpan.FontSize;
        normalized.FontWeight = baseSpan.FontWeight;
        normalized.IsItalic = baseSpan.IsItalic;
        normalized.IsMonospace = baseSpan.IsMonospace;
        normalized.Mcid = baseSpan.Mcid;
        normalized.McidScope = baseSpan.McidScope;
        normalized.HeadingLevel = baseSpan.HeadingLevel;
        normalized.TextRise = 0f;
        return normalized;
    }
}
