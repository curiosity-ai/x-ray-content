using System;
using System.Collections.Generic;
using XRay.Content.Internal.PdfOxide.Layout;

namespace XRay.Content.Internal.PdfOxide.Text;

/// <summary>Right-to-left pages read in the order of their structure tree.</summary>
internal static class OxRtlOrder
{
    private const float WordGapEm = 0.15f;

    /// <summary>
    /// Writes the space the page shows between two runs of a right-to-left line, whose order alone would join them
    /// (Rust <c>preserve_rtl_structure_boundaries</c>, <c>native/hierarchy.rs</c>). Upright runs only.
    /// </summary>
    internal static void KeepWordBoundaries(List<OxTextSpan> spans)
    {
        for (int i = 1; i < spans.Count; i++)
        {
            OxTextSpan previous = spans[i - 1], current = spans[i];
            if (string.IsNullOrWhiteSpace(current.Text))
            {
                if (previous.Text.Length == 0 || !char.IsWhiteSpace(previous.Text[^1])) previous.Text += " ";
                continue;
            }
            if (previous.RotationDegrees != 0f || current.RotationDegrees != 0f
                || (previous.Text.Length > 0 && char.IsWhiteSpace(previous.Text[^1])) || char.IsWhiteSpace(current.Text[0])
                || !(OxWordExtraction.LooksRtl(previous.Text) || OxWordExtraction.LooksRtl(current.Text)))
                continue;
            float height = MathF.Max(MathF.Max(previous.Bbox.Height, current.Bbox.Height), current.FontSize * 0.5f);
            if (MathF.Abs(previous.Bbox.Y - current.Bbox.Y) >= height * 0.5f) continue;
            if (previous.Bbox.X - (current.Bbox.X + current.Bbox.Width) > current.FontSize * WordGapEm) previous.Text += " ";
        }
    }
}
