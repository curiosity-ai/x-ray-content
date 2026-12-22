using XRay.Content.Internal.Pdf;
using XRay.Content.Internal.PdfOxide.Layout;

namespace XRay.Content.Internal.PdfOxide.Text;

/// <summary>
/// Which of a page's spans a reader can see: crates/xberg-native-pdf/src/document/pages.rs
/// (`get_page_visible_box`), document/span_postprocess.rs (`offpage_span_bounds`) and, for the
/// baseline test, crates/xberg/src/pdf/native/text.rs (`span_is_inside_page_margins`).
/// </summary>
internal static class OxPageBounds
{
    /// <summary>
    /// The CropBox of a page reduced to its MediaBox. A CropBox that is missing, malformed, empty or outside
    /// the MediaBox gives the MediaBox, so it never blanks a page.
    /// </summary>
    internal static (double Llx, double Lly, double Urx, double Ury) VisibleBox(PdfDocument doc, int pageIndex)
    {
        var media = doc.GetPageMediaBox(pageIndex);
        if (pageIndex < 0 || pageIndex >= doc.PageCount
            || doc.Resolve(doc.Pages[pageIndex].Get("CropBox")).AsArray() is not { Items.Count: >= 4 } crop) return media;
        if (doc.Resolve(crop.Items[0]).AsNumber() is not { } a || doc.Resolve(crop.Items[1]).AsNumber() is not { } b
            || doc.Resolve(crop.Items[2]).AsNumber() is not { } c || doc.Resolve(crop.Items[3]).AsNumber() is not { } d) return media;

        double llx = Math.Max(Math.Min(a, c), media.llx), lly = Math.Max(Math.Min(b, d), media.lly);
        double urx = Math.Min(Math.Max(a, c), media.urx), ury = Math.Min(Math.Max(b, d), media.ury);
        return urx > llx && ury > lly ? (llx, lly, urx, ury) : media;
    }

    /// <summary>Drops the spans that lie wholly outside the page's visible box.</summary>
    internal static void DropOutside(PdfDocument doc, int pageIndex, List<OxTextSpan> spans)
    {
        if (spans.Count == 0) return;
        var (llx, lly, urx, ury) = VisibleBox(doc, pageIndex);
        OxReadingOrder.DropOffpageSpans(spans, (float)llx, (float)lly, (float)urx, (float)ury);
    }

    /// <summary>
    /// Drops the spans whose baseline is above or below the MediaBox; for a turned span, the middle of its
    /// extent along the page's y stands for the baseline.
    /// </summary>
    internal static void DropBaselinesOutside(PdfDocument doc, int pageIndex, List<OxTextSpan> spans)
    {
        var (_, lly, _, ury) = doc.GetPageMediaBox(pageIndex);
        float bottom = (float)lly, top = (float)ury;
        if (!(top - bottom > 0f) || !float.IsFinite(top - bottom)) return;
        spans.RemoveAll(span =>
        {
            float y = span.Bbox.Y;
            if (MathF.Abs(span.RotationDegrees) > float.Epsilon)
            {
                // The middle of the four corners is half of both sides away from the origin.
                var (sin, cos) = MathF.SinCos(span.RotationDegrees * (MathF.PI / 180f));
                y += (span.Bbox.Width * sin + span.Bbox.Height * cos) / 2f;
            }
            return !(y >= bottom && y <= top);
        });
    }
}
