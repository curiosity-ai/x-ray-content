using System;
using System.Collections.Generic;
using XRay.Content.Internal.PdfOxide.Layout;

namespace XRay.Content.Internal.PdfOxide.Text;

/// <summary>
/// The numbered notes at the foot of a page, and whether a number raised after a number refers to
/// one of them: "in 2019" with note 3 reads "2019 3", never "20193".
/// </summary>
/// <remarks>
/// Ports <c>numeric_notes</c> and <c>needs_numeric_script_boundary</c> of
/// <c>crates/xberg/src/pdf/native/text.rs</c>.
/// </remarks>
internal sealed class OxNumericNotes
{
    private const int BodyLookahead = 4;

    private readonly Dictionary<string, OxTextSpan> _notes = new(StringComparer.Ordinal);

    public static OxNumericNotes Of(List<OxTextSpan> spans)
    {
        var result = new OxNumericNotes();
        for (int index = 0; index < spans.Count; index++)
        {
            var marker = spans[index];
            string number = marker.Text.Trim();
            if (number.Length is 0 or > 3 || !IsDigits(number)
                || !OxPageAssembler.IsUnrotated(marker) || !OxPageAssembler.IsLtrWritingMode(marker))
                continue;

            OxTextSpan? body = null;
            for (int next = index + 1; next < spans.Count && next <= index + BodyLookahead && body is null; next++)
                if (!string.IsNullOrWhiteSpace(spans[next].Text)) body = spans[next];
            if (body is null || !IsNoteBody(marker, body)) continue;

            // The lowest one on the page is the note; a numbered line above it is a list.
            if (!result._notes.TryGetValue(number, out var known) || body.Bbox.Y < known.Bbox.Y)
                result._notes[number] = body;
        }
        return result;
    }

    private static bool IsNoteBody(OxTextSpan marker, OxTextSpan body)
    {
        float gap = body.Bbox.X - (marker.Bbox.X + marker.Bbox.Width);
        var text = body.Text.AsSpan().Trim();
        return OxPageAssembler.IsUnrotated(body)
            && OxPageAssembler.IsLtrWritingMode(body)
            && char.IsLetter(text[0])
            && LastWhiteSpace(text) > 0
            && !(marker.FontSize > body.FontSize)
            && !(gap < -0.1f * body.FontSize)
            && !(gap > body.FontSize)
            && !(MathF.Abs(marker.Bbox.Y - body.Bbox.Y) > body.FontSize * 0.75f);
    }

    /// <summary>Whether <paramref name="script"/> is a note reference after a number that ends
    /// <paramref name="base"/>, and so needs a space before it.</summary>
    public bool NeedsBoundary(OxTextSpan @base, OxTextSpan script, OxTextSpan? following)
    {
        if (_notes.Count == 0 || !_notes.TryGetValue(script.Text, out var note)) return false;

        var text = @base.Text.AsSpan();
        if (text.Length == 0 || char.IsWhiteSpace(text[^1])) return false;
        int split = LastWhiteSpace(text);
        if (split < 0 || !IsDigits(text[(split + 1)..]) || !HasLetter(text[..split])) return false;

        if (!OxPageAssembler.IsUnrotated(@base) || !OxPageAssembler.IsUnrotated(script)
            || !OxPageAssembler.IsLtrWritingMode(@base) || !OxPageAssembler.IsLtrWritingMode(script)
            || note.FontSize >= @base.FontSize * 0.9f
            || @base.Bbox.Y - note.Bbox.Y < @base.FontSize * 1.5f
            || (script.FontSize >= @base.FontSize * 0.8f && MathF.Abs(script.TextRise) < 0.10f))
            return false;

        // An operator right after it makes it an exponent.
        if (following is not null && StartsWithOperator(following.Text)
            && MathF.Abs(following.Bbox.Y - @base.Bbox.Y) <= @base.FontSize * 0.5f
            && MathF.Abs(following.Bbox.X - (script.Bbox.X + script.Bbox.Width)) <= @base.FontSize)
            return false;

        float gap = script.Bbox.X - (@base.Bbox.X + @base.Bbox.Width);
        return gap >= -0.1f * @base.FontSize
            && gap <= 0.25f * @base.FontSize
            && MathF.Abs(@base.Bbox.Y - script.Bbox.Y) <= @base.FontSize * 0.5f;
    }

    private static bool StartsWithOperator(string text)
    {
        var trimmed = text.AsSpan().TrimStart();
        return trimmed.Length > 0 && trimmed[0] is ('+' or '-' or '\u2212' or '×' or '÷' or '=' or '^');
    }

    private static bool IsDigits(ReadOnlySpan<char> text)
    {
        foreach (char c in text) if (!char.IsAsciiDigit(c)) return false;
        return true;
    }

    private static bool HasLetter(ReadOnlySpan<char> text)
    {
        foreach (char c in text) if (char.IsLetter(c)) return true;
        return false;
    }

    private static int LastWhiteSpace(ReadOnlySpan<char> text)
    {
        int index = text.Length - 1;
        while (index >= 0 && !char.IsWhiteSpace(text[index])) index--;
        return index;
    }
}
