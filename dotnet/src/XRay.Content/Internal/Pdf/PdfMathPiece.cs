using XRay.Content.Core;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Layout;

namespace XRay.Content.Internal.Pdf;

/// <summary>What a run is to a formula.</summary>
internal enum PdfMathClass
{
    /// <summary>Set in a math font.</summary>
    Math,
    /// <summary>Text-font glyphs a formula may hold: digits, brackets, operators, operator names.</summary>
    Neutral,
    Prose,
}

/// <summary>
/// One upright run with its ink extent and baseline in page space (y grows upward).
/// Ported from <c>Piece</c> in <c>xberg/src/pdf/native/math_latex.rs</c>.
/// </summary>
internal sealed class PdfMathPiece
{
    /// <summary>The text a radical sign of a TeX extension font is read as.</summary>
    public const string RadicalSign = "\u221A";

    private const string NeutralPunctuation = "()[]{}+\u2212-=<>,.;:!/|'\u2032\u2033*\u00B7\u00D7\u00F7\u00B1\u2213\u2264\u2265\u2026\u22EF\u27E8\u27E9\u2217";

    public int Span { get; private init; }
    public string Text { get; private init; } = "";
    public float X0 { get; private init; }
    public float X1 { get; private init; }
    public float Base { get; private init; }
    public float Size { get; private init; }
    public PdfMathClass Class { get; private set; }
    public PdfMathFont Font { get; private init; }
    /// <summary>A radical sign of a TeX extension font, drawn off the axis of the radicand it covers.</summary>
    public bool Radical { get; private init; }
    /// <summary>A tall radical sign, which covers a fraction.</summary>
    public bool Tall { get; private init; }
    /// <summary>Drawn in a TeX extension font: a big delimiter, radical, sum or integral.</summary>
    public bool Extension { get; private init; }
    /// <summary>A glyph that decoded to nothing.</summary>
    public bool IsBlank { get; private init; }
    /// <summary>The accent this glyph draws over its base, if it is one.</summary>
    public string? Accent { get; private init; }
    public bool HasRelation { get; private init; }
    public bool HasOperator { get; private init; }
    private string _sourceText = "";

    public static PdfMathPiece? Of(int index, OxTextSpan source, float? drawnBaseline = null)
    {
        if (source.RotationDegrees != 0f || source.Wmode != 0 || source.RtlDrawLogical
            || !float.IsFinite(source.FontSize) || source.FontSize <= 0f || !float.IsFinite(source.Bbox.X)
            || !float.IsFinite(source.Bbox.Y) || !float.IsFinite(source.Bbox.Width)
            || string.IsNullOrWhiteSpace(source.Text)) return null;
        bool radical = PdfMathGlyphs.IsRadicalGlyph(source.FontName, source.Text);
        var (x0, x1) = InkExtent(source);
        float baseline = (drawnBaseline ?? source.Bbox.Y) + source.TextRise * source.FontSize;
        if (!float.IsFinite(baseline)) return null;
        return Create(index, radical ? RadicalSign : source.Text, source.Text, x0, x1, baseline, source.FontSize,
            PdfMathGlyphs.FontOf(source.FontName), radical, PdfMathGlyphs.IsExtensionFont(source.FontName));
    }

    private static PdfMathPiece Create(
        int span, string text, string sourceText, float x0, float x1, float baseline, float size, PdfMathFont font,
        bool radical, bool extension)
    {
        var trimmed = text.AsSpan().Trim();
        bool blank = true, relation = false, op = false;
        foreach (char c in trimmed)
        {
            blank &= PdfMathGlyphs.IsUnmapped(c);
            relation |= PdfMathGlyphs.IsRelation(c);
            op |= PdfMathGlyphs.IsOperator(c);
        }
        return new PdfMathPiece
        {
            Span = span, Text = text, _sourceText = sourceText, X0 = x0, X1 = x1, Base = baseline, Size = size,
            Class = font != PdfMathFont.None ? PdfMathClass.Math : IsNeutral(text) ? PdfMathClass.Neutral : PdfMathClass.Prose,
            Font = font, Radical = radical, Tall = radical && PdfMathGlyphs.IsTallRadicalSlot(sourceText),
            Extension = extension, IsBlank = blank, HasRelation = relation, HasOperator = op,
            Accent = trimmed.Length == 1 ? PdfMathGlyphs.AccentCommand(trimmed[0]) : null,
        };
    }

    public bool IsMath => Class == PdfMathClass.Math;
    public float Top => Base + Size * 0.75f;
    public float Bottom => Base - Size * 0.25f;
    public float Width => X1 - X0;
    public float Centre => (X0 + X1) / 2f;

    /// <summary>The horizontal gap to another piece; negative when they overlap.</summary>
    public float Gap(PdfMathPiece other) => Math.Max(X0, other.X0) - Math.Min(X1, other.X1);

    public float Overlap(float x0, float x1) => Math.Min(X1, x1) - Math.Max(X0, x0);

    /// <summary>Takes a text-font script of a math glyph into the math.</summary>
    public void TakeIntoMath() => Class = PdfMathClass.Neutral;

    /// <summary>The piece with a radical sign read as the letter of its slot.</summary>
    public PdfMathPiece WithoutRadical() => !Radical
        ? this
        : Create(Span, _sourceText, _sourceText, X0, X1, Base, Size, Font, false, Extension);

    /// <summary>The horizontal extent of a run's visible glyphs, without edge whitespace.</summary>
    private static (float, float) InkExtent(OxTextSpan span)
    {
        var full = (span.Bbox.X, span.Bbox.X + span.Bbox.Width);
        if (!char.IsWhiteSpace(span.Text[0]) && !char.IsWhiteSpace(span.Text[^1])) return full;
        int leading = span.Text.TakeWhile(char.IsWhiteSpace).Count();
        int trailing = span.Text.Reverse().TakeWhile(char.IsWhiteSpace).Count();
        int count = span.Text.EnumerateRunes().Count();
        if (span.CharWidths.Count != count || leading + trailing >= count) return full;
        float start = span.Bbox.X, end;
        for (int i = 0; i < leading; i++) start += span.CharWidths[i];
        end = start;
        for (int i = leading; i < count - trailing; i++) end += span.CharWidths[i];
        return float.IsFinite(start) && float.IsFinite(end) ? (start, end) : full;
    }

    /// <summary>Text-font content that reads as math: no word except an operator name.</summary>
    private static bool IsNeutral(string text)
    {
        if (!SpellsInMath(text)) return false;
        for (int i = 0; i < text.Length; i++)
        {
            int start = i;
            while (i < text.Length && char.IsAsciiLetter(text[i])) i++;
            if (i - start < 2) continue;
            string word = text[start..i];
            if (!PdfMathGlyphs.OperatorNames.Contains(word) && !PdfMathGlyphs.RomanMathWords.Contains(word)) return false;
        }
        return true;
    }

    /// <summary>
    /// Text-font content a formula can spell: digits, ASCII words, Greek letters, brackets, operators
    /// and punctuation.
    /// </summary>
    public static bool SpellsInMath(string text)
    {
        foreach (char c in text)
            if (!char.IsAsciiLetterOrDigit(c) && !char.IsWhiteSpace(c) && !NeutralPunctuation.Contains(c)
                && PdfMathGlyphs.GreekCommand(c) is null) return false;
        return true;
    }
}
