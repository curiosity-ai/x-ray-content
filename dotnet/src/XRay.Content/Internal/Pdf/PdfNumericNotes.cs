using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Layout;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// The numbered notes at the foot of a page, which tell a raised number after a digit (the note
/// mark in <c>in 2019³</c>) from a power. Ported from <c>numeric_notes</c> and
/// <c>needs_numeric_script_boundary</c> (<c>xberg/src/pdf/native/text.rs</c>).
/// </summary>
internal sealed class PdfNumericNotes
{
    private readonly Dictionary<string, OxTextSpan> _notes = new(StringComparer.Ordinal);

    private static bool IsUprightLtr(OxTextSpan span) =>
        span.Wmode == 0 && !span.RtlDrawLogical && Math.Abs(span.RotationDegrees) <= float.Epsilon;

    private static bool IsNumber(string text) => text.Length is > 0 and <= 3 && text.All(char.IsAsciiDigit);

    public static PdfNumericNotes Collect(List<OxTextSpan> spans)
    {
        var result = new PdfNumericNotes();
        for (int i = 0; i < spans.Count; i++)
        {
            var marker = spans[i];
            string number = marker.Text.Trim();
            if (!IsNumber(number) || !IsUprightLtr(marker)) continue;
            OxTextSpan? body = null;
            for (int k = i + 1; k <= i + 4 && k < spans.Count && body is null; k++)
                if (!string.IsNullOrWhiteSpace(spans[k].Text)) body = spans[k];
            if (body is null || !IsUprightLtr(body)) continue;
            string text = body.Text.TrimStart();
            float gap = body.Bbox.X - (marker.Bbox.X + marker.Bbox.Width);
            if (!char.IsLetter(text[0]) || !text.TrimEnd().Any(char.IsWhiteSpace)
                || marker.FontSize > body.FontSize || gap < -0.1f * body.FontSize || gap > body.FontSize
                || Math.Abs(marker.Bbox.Y - body.Bbox.Y) > body.FontSize * 0.75f) continue;
            if (!result._notes.TryGetValue(number, out var known) || body.Bbox.Y < known.Bbox.Y)
                result._notes[number] = body;
        }
        return result;
    }

    /// <summary>Whether a raised number is the mark of a note and stands apart from the digits before it.</summary>
    public bool NeedsBoundary(OxTextSpan baseSpan, OxTextSpan script, OxTextSpan? following)
    {
        if (!_notes.TryGetValue(script.Text, out var note)) return false;
        string text = baseSpan.Text.TrimEnd();
        int space = text.Length - 1;
        while (space >= 0 && !char.IsWhiteSpace(text[space])) space--;
        float size = baseSpan.FontSize;
        if (space < 0 || text.Length != baseSpan.Text.Length
            || !text.AsSpan(space + 1).ToString().All(char.IsAsciiDigit) || !text[..space].Any(char.IsLetter)
            || !IsUprightLtr(baseSpan) || !IsUprightLtr(script)
            || note.FontSize >= size * 0.9f || baseSpan.Bbox.Y - note.Bbox.Y < size * 1.5f
            || (script.FontSize >= size * 0.8f && Math.Abs(script.TextRise) < 0.10f)) return false;
        // An operator after the number is evidence of an expression.
        if (following?.Text.TrimStart() is { Length: > 0 } next
            && next[0] is '+' or '-' or '\u2212' or '\u00D7' or '\u00F7' or '=' or '^'
            && Math.Abs(following!.Bbox.Y - baseSpan.Bbox.Y) <= size * 0.5f
            && Math.Abs(following.Bbox.X - (script.Bbox.X + script.Bbox.Width)) <= size) return false;
        float gap = script.Bbox.X - (baseSpan.Bbox.X + baseSpan.Bbox.Width);
        return gap >= -0.1f * size && gap <= 0.25f * size
            && Math.Abs(baseSpan.Bbox.Y - script.Bbox.Y) <= size * 0.5f;
    }
}
