using System.Linq;
using XRay.Content.Types;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// A short numeric note at the foot of a page, confirmed by the rule above it and one superscript that refers to it.
/// Ports <c>structure/pipeline/linked_footnote.rs</c>.
/// </summary>
public static partial class PdfStructure
{
    private const float MAX_MARKER_FONT_RATIO = 0.85f;
    private const float MIN_MARKER_RISE_EM = 0.1f;
    private const float MAX_MARKER_RISE_EM = 0.75f;
    private const float MAX_MARKER_GAP_EM = 0.5f;
    private const float MAX_RULE_GAP_EM = 2.0f;
    private const float MAX_NOTE_HEIGHT_EM = 2.0f;
    private const float SAME_TEXT_ROW_EM = 0.2f;

    private readonly record struct Note(int Index, string Marker, (float L, float B, float R, float T) Bounds, float Em);

    internal static void ClassifyLinkedFootnote(
        List<PdfParagraph> paragraphs, uint pageNumber, List<Table>? tables, Func<PdfFootnoteRule?> pageRule, PdfTextRepairWitnesses witnesses)
    {
        List<Note>? notes = null;
        for (int i = 0; i < paragraphs.Count; i++)
            if (CompactNote(paragraphs[i], i) is { } candidate) (notes ??= new()).Add(candidate);
        if (notes is null || pageRule() is not { } evidence) return;

        var rule = evidence.Rule;
        float ruleTop = rule.Y + rule.Height;
        bool Meets((float L, float B, float R, float T) a, (float L, float B, float R, float T) b) =>
            a.L < b.R && a.R > b.L && a.B < b.T && a.T > b.B;
        bool OnTable(Note note) => tables is not null && tables.Exists(t => t.PageNumber == pageNumber && t.BoundingBox is { } box
            && Meets(note.Bounds, ((float)box.X0, (float)box.Y0, (float)box.X1, (float)box.Y1)));

        int at = notes.FindIndex(n => MathF.Abs(n.Bounds.L - rule.X) <= n.Em * SAME_TEXT_ROW_EM
            && n.Bounds.R <= rule.X + rule.Width
            && n.Bounds.T - n.Bounds.B is var height && height >= 0f && height <= n.Em * MAX_NOTE_HEIGHT_EM
            && rule.Y - n.Bounds.T is var gap && gap >= 0f && gap <= n.Em * MAX_RULE_GAP_EM
            && !OnTable(n));
        if (at < 0) return;
        var found = notes[at];
        for (int i = 0; i < paragraphs.Count; i++)
        {
            var other = paragraphs[i];
            if (i == found.Index || other.IsPageFurniture || ParagraphPlainText(other).Trim().Length == 0) continue;
            if (ParagraphGeometryBbox(other) is not { } box || box.B < ruleTop) return;
        }
        if (!HasOneReferenceAbove(paragraphs, found.Marker, ruleTop, witnesses)
            || evidence.Images.Exists(image => Meets(found.Bounds, (image.X, image.Y, image.X + image.Width, image.Y + image.Height)))) return;

        long total = paragraphs.Sum(p => (long)ParagraphAlphanumLen(p));
        long furniture = paragraphs.Where((p, i) => i == found.Index || p.IsPageFurniture).Sum(p => (long)ParagraphAlphanumLen(p));
        if (furniture * 100 > total * 30) return;
        paragraphs[found.Index].IsPageFurniture = paragraphs[found.Index].IsFootnote = true;
    }

    private static Note? CompactNote(PdfParagraph paragraph, int index)
    {
        if (paragraph.IsPageFurniture || paragraph.HeadingLevel is not null || paragraph.IsListItem || paragraph.IsCodeBlock || paragraph.IsFormula)
            return null;
        using var segments = paragraph.Lines.SelectMany(l => l.Segments).GetEnumerator();
        if (!segments.MoveNext()) return null;
        var marker = segments.Current;
        string text = marker.Text.Trim();
        if (text.Length is 0 or > 3 || !text.All(char.IsAsciiDigit) || !marker.IsUnrotated || !segments.MoveNext()) return null;
        var body = segments.Current;
        float em = body.FontSize, gap = body.X - (marker.X + marker.Width), rise = marker.BaselineY - body.BaselineY;
        if (!body.IsUnrotated || string.IsNullOrWhiteSpace(body.Text)
            || !(gap >= 0f && gap <= em * MAX_MARKER_GAP_EM)
            || !(rise >= em * MIN_MARKER_RISE_EM && rise <= em * MAX_MARKER_RISE_EM)
            || !(marker.FontSize >= 0f && marker.FontSize <= em * MAX_MARKER_FONT_RATIO)) return null;
        while (segments.MoveNext())
            if (!segments.Current.IsUnrotated || MathF.Abs(segments.Current.BaselineY - body.BaselineY) > em * SAME_TEXT_ROW_EM) return null;
        return ParagraphGeometryBbox(paragraph) is { } bounds ? new Note(index, text, bounds, em) : null;
    }

    private static bool HasOneReferenceAbove(List<PdfParagraph> paragraphs, string marker, float ruleY, PdfTextRepairWitnesses witnesses)
    {
        int count = 0;
        foreach (var paragraph in paragraphs)
        {
            if (paragraph.IsPageFurniture || paragraph.IsFormula || ParagraphGeometryBbox(paragraph) is not { } box || box.B <= ruleY) continue;
            bool above = false, elsewhere = false;
            foreach (var segment in paragraph.Lines.SelectMany(l => l.Segments))
            {
                if (segment.Text.AsSpan().Trim() is var run && !run.SequenceEqual(marker)) continue;
                if (segment.IsUnrotated && segment.BaselineY > ruleY) above = true;
                else elsewhere = true;
            }
            if (!above) continue;
            var (text, annotations) = ExtractTextAndAnnotations(new ParagraphRuns(paragraph), witnesses);
            byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(text);
            int references = annotations.Count(a => a.Kind.Which is AnnotationKind.Tag.Superscript && a.Start > 0 && a.End <= utf8.Length && a.Start < a.End
                && System.Text.Encoding.UTF8.GetString(utf8, (int)a.Start, (int)(a.End - a.Start)) == marker
                && System.Text.Rune.DecodeLastFromUtf8(utf8.AsSpan(0, (int)a.Start), out var before, out _) == System.Buffers.OperationStatus.Done
                && System.Text.Rune.IsLetterOrDigit(before));
            if (references > 0 && elsewhere) return false;
            if ((count += references) > 1) return false;
        }
        return count == 1;
    }
}
