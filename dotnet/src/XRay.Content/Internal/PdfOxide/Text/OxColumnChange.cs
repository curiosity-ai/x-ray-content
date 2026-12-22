using System;
using System.Collections.Generic;
using XRay.Content.Internal.PdfOxide.Layout;

namespace XRay.Content.Internal.PdfOxide.Text;

/// <summary>
/// Whether the step from the foot of one column to the head of the next stays inside a paragraph.
/// Ports <c>crates/xberg/src/pdf/native/text/column_change.rs</c>.
/// </summary>
internal static class OxColumnChange
{
    private const float LargerTypeFactor = 1.1f;

    internal readonly record struct LineType(float Size, OxFontWeight Weight);

    /// <summary>The page's median type size and weight.</summary>
    public static LineType BodyOf(List<OxTextSpan> spans)
    {
        if (spans.Count == 0) return new LineType(0f, OxFontWeight.Normal);
        var sizes = new List<float>(spans.Count);
        var weights = new List<OxFontWeight>(spans.Count);
        foreach (var span in spans)
        {
            sizes.Add(TypeSize(span));
            weights.Add(span.FontWeight);
        }
        sizes.Sort();
        weights.Sort();
        return new LineType(sizes[sizes.Count / 2], weights[weights.Count / 2]);
    }

    /// <summary>
    /// <paramref name="span"/> stands higher than <paramref name="previous"/> and beside it, the
    /// text before it ends no sentence, and it is not set as a heading.
    /// </summary>
    public static bool Continues(OxTextSpan previous, OxTextSpan span, LineType body)
    {
        var (previousStart, previousEnd) = OxPageAssembler.UprightAdvanceExtent(previous);
        var (spanStart, spanEnd) = OxPageAssembler.UprightAdvanceExtent(span);
        bool columnChange = OxPageAssembler.UprightCrossExtent(span).Low > OxPageAssembler.UprightCrossExtent(previous).Low
            && (spanStart >= previousEnd || spanEnd <= previousStart);
        if (!columnChange || EndsSentence(previous.Text)) return false;
        return !(TypeSize(span) > body.Size * LargerTypeFactor || span.FontWeight > body.Weight);
    }

    private static bool EndsSentence(string text)
    {
        var trimmed = text.AsSpan().TrimEnd();
        return trimmed.Length > 0 && trimmed[^1] is ('.' or '?' or '!' or ':' or ';' or '\u3002' or '\uFF1F' or '\uFF01');
    }

    private static float TypeSize(OxTextSpan span)
    {
        float size = float.IsFinite(span.FontSize) && span.FontSize > 0f ? span.FontSize : span.Bbox.Height;
        return float.IsFinite(size) ? MathF.Max(size, 0f) : 0f;
    }
}
