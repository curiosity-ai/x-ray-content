namespace XRay.Content.Internal.Pdf;

/// <summary>
/// Shared parsing for ordered-list marker syntax (ports <c>pdf/structure/list_marker.rs</c>).
/// </summary>
/// <remarks>
/// The digit and roman-numeral caps are what keep a year or a figure number from reading as a
/// list marker: <c>2023. A total of 3 trucks…</c> is prose, and only the three-digit limit
/// distinguishes it from <c>12. Second item</c>.
/// </remarks>
internal static class PdfListMarker
{
    private const int MaxNumericMarkerDigits = 3;
    private const int MaxRomanMarkerChars = 4;

    internal readonly record struct OrderedListMarker(
        int ContentStart, bool HasContent, bool HasSeparator, int? NumericValue);

    /// <summary>The ordered-list marker <paramref name="text"/> opens with, if any.</summary>
    public static OrderedListMarker? Parse(string text)
    {
        string trimmed = text.TrimStart();
        if (trimmed.Length == 0 || OpensWithDayAndMonth(trimmed)) return null;
        int leadingWhitespace = text.Length - trimmed.Length;

        var parsed = ParseBracketedNumericMarker(trimmed)
            ?? ParseParenthesizedMarker(trimmed)
            ?? ParseSuffixedMarker(trimmed);
        if (parsed is not { } m) return null;

        return FinishMarker(text, leadingWhitespace + m.MarkerLength, m.NumericValue);
    }

    private static (int MarkerLength, int? NumericValue)? ParseBracketedNumericMarker(string text)
    {
        if (!text.StartsWith('[')) return null;
        int closing = text.IndexOf(']', 1);
        if (closing < 0) return null;
        int? value = NumericMarkerValue(text[1..closing]);
        return value is null ? null : (closing + 1, value);
    }

    private static (int MarkerLength, int? NumericValue)? ParseParenthesizedMarker(string text)
    {
        if (!text.StartsWith('(')) return null;
        int closing = text.IndexOf(')', 1);
        if (closing < 0) return null;
        string marker = text[1..closing];
        if (!IsParenthesizedEnumerator(marker)) return null;
        return (closing + 1, NumericMarkerValue(marker));
    }

    private static (int MarkerLength, int? NumericValue)? ParseSuffixedMarker(string text)
    {
        int delimiter = text.IndexOfAny(['.', ')']);
        if (delimiter < 0) return null;
        string marker = text[..delimiter];
        int? value = NumericMarkerValue(marker);
        bool valid = value is not null
            || (marker.Length == 1 && char.IsLetterOrDigit(marker[0]))
            || IsRomanMarker(marker);
        return valid ? (delimiter + 1, value) : null;
    }

    /// <summary>
    /// What a pair of parentheses at the start of a line may enumerate with: up to three digits,
    /// one letter, a roman numeral, or a doubled letter (`(aa)`). A bracketed word such as
    /// `(see)` or `(continued)` is prose (Rust <c>is_parenthesized_enumerator</c>).
    /// </summary>
    internal static bool IsParenthesizedEnumerator(string marker)
    {
        if (marker.Length == 0) return false;
        if (NumericMarkerValue(marker) is not null) return true;
        if (!char.IsLetter(marker[0])) return false;
        return marker.Length == 1
            || (IsRomanMarker(marker) && (marker.All(char.IsLower) || PdfStructure.IsValidRoman(marker)))
            || (marker.Length == 2 && marker[1] == marker[0]);
    }

    private static readonly HashSet<string> DayPeriodMonths = new(StringComparer.Ordinal)
    {
        "Januar", "Jänner", "Februar", "März", "April", "Mai", "Juni", "Juli", "August", "September",
        "Oktober", "November", "Dezember", "Jan", "Feb", "Mär", "Mrz", "Apr", "Jun", "Jul", "Aug",
        "Sep", "Sept", "Okt", "Nov", "Dez",
    };

    /// <summary>`14. März`: German writes the day of a date with a period, which is not a list marker.</summary>
    private static bool OpensWithDayAndMonth(string text)
    {
        int dot = text.IndexOf('.');
        if (dot is < 1 or > 2 || dot + 1 >= text.Length || !char.IsWhiteSpace(text[dot + 1])) return false;
        if (!int.TryParse(text.AsSpan(0, dot), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int day) || day is < 1 or > 31)
            return false;
        int start = dot + 1;
        while (start < text.Length && char.IsWhiteSpace(text[start])) start++;
        int end = start;
        while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
        return DayPeriodMonths.Contains(text[start..end].TrimEnd('.', ',', ':', ';'));
    }

    /// <summary>The glyphs that open an unordered list item (Rust <c>BULLET_GLYPHS</c>).</summary>
    public static bool IsBulletGlyph(char c) =>
        c is '\u2022' or '\u00B7' or '\u25E6' or '\u25AA' or '\u2023' or '\u27A2' or '\u27A4'
            or '\u25BA' or '\u25B6' or '\u25CB' or '\u25CF';

    /// <summary>`· · ·`: middle dots in a row are an ellipsis, none of them a bullet.</summary>
    public static bool IsMiddleDotEllipsis(char glyph, ReadOnlySpan<char> left, ReadOnlySpan<char> right)
    {
        if (glyph != '\u00B7') return false;
        left = left.TrimEnd();
        right = right.TrimStart();
        return (left.Length > 0 && left[^1] == '\u00B7') || (right.Length > 0 && right[0] == '\u00B7');
    }

    public static bool OpensMiddleDotEllipsis(string text)
    {
        var trimmed = text.AsSpan().TrimStart();
        return trimmed.Length > 0 && trimmed[0] == '\u00B7' && IsMiddleDotEllipsis('\u00B7', default, trimmed[1..]);
    }

    private static OrderedListMarker FinishMarker(string text, int markerEnd, int? numericValue)
    {
        if (markerEnd >= text.Length)
            return new OrderedListMarker(markerEnd, false, false, numericValue);

        if (char.IsWhiteSpace(text[markerEnd]))
        {
            string content = text[markerEnd..].TrimStart();
            return new OrderedListMarker(text.Length - content.Length, content.Length != 0, true, numericValue);
        }

        return new OrderedListMarker(markerEnd, true, false, numericValue);
    }

    private static int? NumericMarkerValue(string marker)
    {
        if (marker.Length is < 1 or > MaxNumericMarkerDigits) return null;
        if (!marker.All(char.IsAsciiDigit)) return null;
        return int.TryParse(marker, out int v) ? v : null;
    }

    private static bool IsRomanMarker(string marker) =>
        marker.Length is >= 1 and <= MaxRomanMarkerChars
        && marker.All(c => char.ToLowerInvariant(c) is 'i' or 'v' or 'x' or 'l' or 'c' or 'd' or 'm');

    /// <summary>
    /// Whether a single-capital marker is more likely an author's first initial. The comma plus a
    /// second compact initial (or a journal-style slash) is the evidence; a bare
    /// <c>A. First item</c> stays a list.
    /// </summary>
    public static bool IsProbableAuthorByline(string text)
    {
        if (text.Length < 2 || !char.IsAsciiLetterUpper(text[0]) || text[1] != '.') return false;
        string remainder = text[2..].TrimStart();
        int space = remainder.IndexOfAny([' ', '\t', '\n', '\r', '\f', '\v']);
        if (space < 0) return false;
        string surname = remainder[..space];
        return surname.EndsWith(',') && StartsWithAuthorInitialOrSlash(remainder[(space + 1)..].TrimStart());
    }

    private static bool StartsWithAuthorInitialOrSlash(string text)
    {
        if (text.StartsWith('/')) return true;
        int i = 0, initials = 0;
        while (i < text.Length && char.IsAsciiLetterUpper(text[i]))
        {
            i++;
            if (i >= text.Length || text[i] != '.') return false;
            i++;
            initials++;
        }
        return initials > 0 && i < text.Length && char.IsWhiteSpace(text[i]);
    }
}
