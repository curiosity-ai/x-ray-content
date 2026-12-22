namespace XRay.Content.Internal.Pdf;

/// <summary>
/// Display formulas as blocks of their own. The math rebuild leaves a display formula as one segment,
/// and paragraph building may have flowed it into the prose around it: each becomes a formula paragraph
/// between the prose before it and the prose after it.
/// Ported from <c>xberg/src/pdf/structure/display_math.rs</c>.
/// </summary>
internal static class PdfDisplayMath
{
    public static void Split(List<List<PdfParagraph>> pages)
    {
        foreach (var paragraphs in pages)
        {
            if (!paragraphs.Exists(HoldsDisplayFormula)) continue;
            var source = paragraphs.ToArray();
            paragraphs.Clear();
            foreach (var paragraph in source)
            {
                if (HoldsDisplayFormula(paragraph)) Split(paragraph, paragraphs);
                else paragraphs.Add(paragraph);
            }
        }
    }

    private static bool IsDisplayFormula(SegmentData segment) =>
        segment.Text.AsSpan().TrimStart() is [PdfMathSentinels.DisplayOpen, ..];

    private static bool HoldsDisplayFormula(PdfParagraph paragraph) =>
        paragraph is { IsFormula: false, IsListItem: false, IsCodeBlock: false, HeadingLevel: null }
        && paragraph.Lines.Exists(line => line.Segments.Exists(IsDisplayFormula));

    private static void Split(PdfParagraph source, List<PdfParagraph> into)
    {
        var pending = new List<PdfLine>();
        foreach (var line in source.Lines)
        {
            var part = new List<SegmentData>();
            void EndPart()
            {
                if (part.Count == 0) return;
                pending.Add(new PdfLine
                {
                    Segments = part, BaselineY = line.BaselineY, DominantFontSize = line.DominantFontSize,
                    IsBold = line.IsBold, IsMonospace = line.IsMonospace,
                });
                part = new List<SegmentData>();
            }
            foreach (var segment in line.Segments)
            {
                if (!IsDisplayFormula(segment)) { part.Add(segment); continue; }
                EndPart();
                Flush(formula: false);
                part.Add(segment);
                EndPart();
                Flush(formula: true);
            }
            EndPart();
        }
        Flush(formula: false);

        void Flush(bool formula)
        {
            if (pending.Count == 0) return;
            var segments = pending.SelectMany(l => l.Segments).ToList();
            into.Add(new PdfParagraph
            {
                Lines = pending,
                DominantFontSize = source.DominantFontSize,
                IsBold = source.IsBold && !formula,
                IsFormula = formula,
                IsPageFurniture = source.IsPageFurniture,
                WordCount = segments.Sum(s => s.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length),
                BlockBbox = source.BlockBbox is null ? null
                    : (segments.Min(s => s.X), segments.Min(s => s.Y),
                        segments.Max(s => s.X + s.Width), segments.Max(s => s.Y + s.Height)),
            });
            pending = new List<PdfLine>();
        }
    }
}
