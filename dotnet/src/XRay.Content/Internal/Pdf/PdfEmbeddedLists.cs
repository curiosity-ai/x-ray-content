using System;
using System.Collections.Generic;
using System.Text;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// Breaks a body paragraph that swallowed a whole bullet list into its items. Ports
/// <c>split_embedded_list_items_with_sources</c> and the helpers around it from
/// <c>crates/xberg/src/pdf/structure/paragraphs.rs</c>.
/// </summary>
/// <remarks>
/// A producer that draws its bullets as ordinary glyphs inside the running text leaves the line
/// grouper nothing to break on, so a five-item list arrives as one paragraph with five bullet
/// characters in it. A middle dot is as often a multiplication sign, a decimal point, a unit
/// separator or part of an ellipsis, and those must stay in the prose; two separators that
/// survive every such test are what makes a list.
/// </remarks>
internal static class PdfEmbeddedLists
{
    private const char Bullet = '\u2022';
    private const char MiddleDot = '\u00B7';

    /// <summary>
    /// How much text on either side of a dot is read to decide what the dot is. Bounded so a
    /// paragraph of nothing but dots costs time in proportion to its length.
    /// </summary>
    private const int ContextChars = 512;

    /// <summary>
    /// The bullet characters each paragraph draws, in order, read before text repair turns a
    /// bullet into a middle dot. The split needs to know which of the two the source drew.
    /// </summary>
    public static List<string> SourceBulletGlyphs(List<PdfParagraph> paragraphs)
    {
        var glyphs = new List<string>(paragraphs.Count);
        foreach (var para in paragraphs)
        {
            StringBuilder? found = null;
            foreach (var line in para.Lines)
                foreach (var segment in line.Segments)
                    foreach (char c in segment.Text)
                        if (c is Bullet or MiddleDot) (found ??= new StringBuilder()).Append(c);
            glyphs.Add(found?.ToString() ?? "");
        }
        return glyphs;
    }

    public static void Split(List<PdfParagraph> paragraphs, List<string> sourceGlyphs)
    {
        var old = new List<PdfParagraph>(paragraphs);
        paragraphs.Clear();
        for (int index = 0; index < old.Count; index++)
        {
            var para = old[index];
            if (para.HeadingLevel is not null || para.IsListItem || para.IsCodeBlock || para.IsFormula
                || !HasBullet(para))
            {
                paragraphs.Add(para);
                continue;
            }

            string text = JoinedText(para);
            var separators = EmbeddedBulletPositions(text);
            if (index < sourceGlyphs.Count) DropMiddleDotsInsideRows(separators, text, para, sourceGlyphs[index]);
            if (NumericListRowMarkers(para, text) is { } rowMarkers)
                separators = new List<int>(new SortedSet<int>([.. separators, .. rowMarkers]));
            if (separators.Count < 2) { paragraphs.Add(para); continue; }

            // A UTF-8 bullet mis-decoded as Latin-1 leaves its lead byte stranded beside the
            // marker; strip it where it lands rather than letting it open a list item.
            string before = text[..separators[0]].Trim().TrimEnd('\u00C2').Trim();
            if (before.Length > 0) paragraphs.Add(ToParagraph(before, para, isListItem: false));
            for (int i = 0; i < separators.Count; i++)
            {
                int end = i + 1 < separators.Count ? separators[i + 1] : text.Length;
                string item = text[(separators[i] + 1)..end].Trim().Trim('\u00C2').Trim();
                if (item.Length > 0) paragraphs.Add(ToParagraph(item, para, isListItem: true));
            }
        }
    }

    /// <summary>
    /// A paragraph built from text alone. One segment rather than one per word: zero-geometry
    /// word segments on a shared baseline read as touching and would be joined without spaces.
    /// </summary>
    private static PdfParagraph ToParagraph(string text, PdfParagraph source, bool isListItem)
    {
        var lines = new List<PdfLine>
        {
            new()
            {
                Segments = new List<SegmentData>
                {
                    new() { Text = text, FontSize = source.DominantFontSize, IsBold = source.IsBold },
                },
                DominantFontSize = source.DominantFontSize,
                IsBold = source.IsBold,
            },
        };
        return new PdfParagraph
        {
            Text = "",
            Lines = lines,
            DominantFontSize = source.DominantFontSize,
            IsBold = source.IsBold,
            IsListItem = isListItem,
            WordCount = PdfStructure.ComputeWordCount("", lines),
        };
    }

    private static bool HasBullet(PdfParagraph para)
    {
        foreach (var line in para.Lines)
            foreach (var segment in line.Segments)
                if (segment.Text.AsSpan().IndexOfAny(Bullet, MiddleDot) >= 0) return true;
        return false;
    }

    private static string JoinedText(PdfParagraph para)
    {
        var text = new StringBuilder();
        bool first = true;
        foreach (var line in para.Lines)
            foreach (var segment in line.Segments)
            {
                if (!first) text.Append(' ');
                first = false;
                text.Append(segment.Text);
            }
        return text.ToString();
    }

    /// <summary>A glyph the source drew as a middle dot separates items only where it opens a line.</summary>
    private static void DropMiddleDotsInsideRows(List<int> separators, string text, PdfParagraph para, string sourceGlyphs)
    {
        var glyphPositions = new List<int>();
        for (int i = 0; i < text.Length; i++) if (text[i] is Bullet or MiddleDot) glyphPositions.Add(i);
        // Text repair can delete a glyph, and then the two lists no longer line up.
        if (glyphPositions.Count != sourceGlyphs.Length) return;

        var rowOpenings = new HashSet<int>();
        int lineStart = 0;
        foreach (var line in para.Lines)
        {
            if (line.Segments.Count == 0) continue;
            int rowLength = RowLength(line);
            int opening = lineStart;
            while (opening < lineStart + rowLength && char.IsWhiteSpace(text[opening])) opening++;
            rowOpenings.Add(opening);
            lineStart += rowLength + 1;
        }

        separators.RemoveAll(position =>
        {
            int ordinal = glyphPositions.BinarySearch(position);
            return ordinal >= 0 && sourceGlyphs[ordinal] == MiddleDot && !rowOpenings.Contains(position);
        });
    }

    private static int RowLength(PdfLine line)
    {
        int length = line.Segments.Count - 1;
        foreach (var segment in line.Segments) length += segment.Text.Length;
        return length;
    }

    private static List<int> EmbeddedBulletPositions(string text)
    {
        var positions = new List<int>();
        var groups = new List<(char Closer, int Start)>();
        char previous = '\0', previousNonSpace = '\0';
        int productEnd = 0, itemStart = -1;
        bool precedingListMarker = false;

        for (int position = 0; position < text.Length; position++)
        {
            char character = text[position];
            TrackGroup(groups, position, character);
            int right = position + 1;
            int from = Math.Max(0, position - ContextChars);
            var before = text.AsSpan(from, position - from);
            var after = text.AsSpan(right, Math.Min(ContextChars, text.Length - right));
            if ((character is Bullet or MiddleDot) && !PdfListMarker.IsMiddleDotEllipsis(character, before, after))
            {
                char next = after.Length > 0 ? after[0] : '\0';
                bool glued = char.IsLetterOrDigit(previous) && char.IsLetterOrDigit(next);
                bool gluedProduct = character == MiddleDot && char.IsAsciiDigit(previous) && char.IsAsciiDigit(next);
                bool leftOperand = char.IsAsciiDigit(previousNonSpace) || previousNonSpace is ')' or ']' or '}';
                bool continuesProduct = productEnd != 0 && productEnd <= position && productEnd >= from
                    && text.AsSpan(productEnd, position - productEnd).IsWhiteSpace();
                bool followsNumericItem = itemStart >= from
                    && IsNumericItem(text.AsSpan(itemStart, position - itemStart).Trim());

                int? numberEnd = null;
                if (leftOperand && (gluedProduct || (!glued && !followsNumericItem)))
                {
                    bool groupedProduct = groups.Count > 0
                        && (continuesProduct
                            || (groups[^1].Start >= from
                                && EndsWithNumericExpression(text.AsSpan(groups[^1].Start, position - groups[^1].Start))));
                    numberEnd = NumericMultiplierEnd(
                        before, character, after, continuesProduct || gluedProduct, groupedProduct, precedingListMarker);
                }

                if (numberEnd is { } length) productEnd = right + length;
                else if (!glued && !(character == MiddleDot && OpensSymbolicOperand(after)))
                {
                    positions.Add(position);
                    itemStart = right;
                    precedingListMarker = IsExplicitListMarker(before, character, after);
                }
            }
            previous = character;
            if (!char.IsWhiteSpace(character)) previousNonSpace = character;
        }
        return positions;
    }

    private static bool IsNumericItem(ReadOnlySpan<char> item)
    {
        bool digitsOnly = true;
        foreach (char c in item) if (!char.IsAsciiDigit(c) && c != '.') { digitsOnly = false; break; }
        return digitsOnly || (AfterNumericOperand(item, out var rest) && rest.Length == 0);
    }

    /// <summary>`N·m`, `· α`, `· ∇`: a dot before a symbol is a product, not a bullet.</summary>
    private static bool OpensSymbolicOperand(ReadOnlySpan<char> rest)
    {
        rest = rest.TrimStart();
        int end = 0;
        while (end < rest.Length && !char.IsWhiteSpace(rest[end])) end++;
        if (end == 0) return false;
        char first = rest[0];
        bool greek = first is (>= '\u0370' and <= '\u03FF') or '\u00B5';
        bool math = first is (>= '\u2200' and <= '\u22FF') or '\u00B1' or '\u00D7' or '\u00F7';
        return greek || math || (end == 1 && char.IsLetter(first));
    }

    /// <summary>
    /// The marker of every row of a list whose items are bare numbers, when the rows are indented
    /// under an introduction and aligned. The flattened text alone reads like a product.
    /// </summary>
    private static List<int>? NumericListRowMarkers(PdfParagraph para, string text)
    {
        if (para.Lines.Count < 3) return null;
        var intro = para.Lines[0];
        if (intro.Segments.Count == 0 || para.Lines[1].Segments.Count == 0) return null;
        float markerX = para.Lines[1].Segments[0].X;
        float tolerance = para.DominantFontSize / 4.0f;
        if (!(intro.Segments[0].Width > 0f && tolerance > 0f && markerX - intro.Segments[0].X >= 2.0f * tolerance))
            return null;

        int lineStart = 0;
        float previousBaseline = intro.BaselineY;
        var markers = new List<int>();
        foreach (var line in para.Lines)
        {
            if (line.Segments.Count == 0) return null;
            int rowLength = RowLength(line);
            if (lineStart == 0)
            {
                if (EndsWithNumericExpression(text.AsSpan(0, rowLength))) return null;
            }
            else
            {
                var first = line.Segments[0];
                string row = text.Substring(lineStart, rowLength);
                var tokens = row.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (!(first.Width > 0f
                      && Math.Abs(first.X - markerX) <= tolerance
                      && line.BaselineY < previousBaseline
                      && tokens.Length == 2
                      && tokens[0] is "\u2022" or "\u00B7"
                      && AllAsciiDigits(tokens[1])))
                    return null;
                markers.Add(lineStart + row.Length - row.TrimStart().Length);
                previousBaseline = line.BaselineY;
            }
            lineStart += rowLength + 1;
        }
        return markers;
    }

    private static bool AllAsciiDigits(string text)
    {
        foreach (char c in text) if (!char.IsAsciiDigit(c)) return false;
        return true;
    }

    private static bool EndsWithNumericExpression(ReadOnlySpan<char> text)
    {
        if (AfterNumericOperand(text, out var rest) && rest.IsWhiteSpace()) return true;
        // An arithmetic expression can wrap with its operators aligned at the left edge.
        int split = text.LastIndexOfAny("+-\u2212*\u00D7/\u00F7=\u00B7\u2022");
        if (split < 0) return false;
        var left = text[..split];
        var trimmed = left.TrimEnd();
        return trimmed.Length > 0
            && (char.IsAsciiDigit(trimmed[^1]) || trimmed[^1] is ')' or ']' or '}')
            && AfterNumericOperand(text[(split + 1)..], out rest)
            && ClosesExpressionGroups(left, rest);
    }

    private static char GroupCloser(char c) => c switch { '(' => ')', '[' => ']', '{' => '}', _ => '\0' };

    private static void TrackGroup(List<(char Closer, int Start)> groups, int position, char character)
    {
        char closer = GroupCloser(character);
        if (closer != '\0') { groups.Add((closer, position + 1)); return; }
        if (character is not (')' or ']' or '}') || groups.Count == 0) return;
        bool matches = groups[^1].Closer == character;
        groups.RemoveAt(groups.Count - 1);
        if (!matches) groups.Clear();
    }

    /// <summary>What follows a leading number, the brackets around it closed; false when there is none.</summary>
    private static bool AfterNumericOperand(ReadOnlySpan<char> text, out ReadOnlySpan<char> rest)
    {
        rest = default;
        var operand = text.TrimStart();
        while (operand.Length > 0 && GroupCloser(operand[0]) != '\0') operand = operand[1..].TrimStart();
        if (operand.Length == 0 || !char.IsAsciiDigit(operand[0])) return false;
        var after = operand;
        while (after.Length > 0 && (char.IsAsciiDigit(after[0]) || after[0] == '.')) after = after[1..];

        var openers = text[..(text.Length - operand.Length)];
        for (int i = openers.Length - 1; i >= 0; i--)
        {
            char closer = GroupCloser(openers[i]);
            if (closer == '\0') continue;
            after = after.TrimStart();
            if (after.Length == 0 || after[0] != closer) return false;
            after = after[1..];
        }
        rest = after;
        return true;
    }

    private static bool ClosesExpressionGroups(ReadOnlySpan<char> left, ReadOnlySpan<char> rest)
    {
        rest = rest.TrimStart();
        if (rest.Length == 0) return true;
        if (rest[0] is not (')' or ']' or '}')) return false;
        var groups = new List<(char Closer, int Start)>();
        for (int i = 0; i < left.Length; i++) TrackGroup(groups, i, left[i]);
        foreach (char c in rest)
        {
            if (char.IsWhiteSpace(c)) continue;
            if (groups.Count == 0 || groups[^1].Closer != c) return false;
            groups.RemoveAt(groups.Count - 1);
        }
        return true;
    }

    private static bool IsExplicitListMarker(ReadOnlySpan<char> left, char glyph, ReadOnlySpan<char> right) =>
        !PdfListMarker.IsMiddleDotEllipsis(glyph, left, right)
        && (glyph == Bullet || (glyph == MiddleDot && left.Length > 0 && char.IsWhiteSpace(left[^1])))
        && right.Length > 0 && char.IsWhiteSpace(right[0]);

    private static bool AfterLengthUnit(ReadOnlySpan<char> text, out ReadOnlySpan<char> rest)
    {
        int end = 0;
        while (end < text.Length && char.IsLetter(text[end])) end++;
        rest = text[end..];
        return text[..end] is "mm" or "cm" or "m" or "km" or "in" or "ft" or "yd" or "inch" or "inches"
            && !(rest.Length > 0 && char.IsLetterOrDigit(rest[0]));
    }

    /// <summary>What follows `mm × 30-mm × …`; the text itself when it is a single dimension.</summary>
    private static ReadOnlySpan<char> AfterUnitDimensions(ReadOnlySpan<char> suffix)
    {
        if (!AfterLengthUnit(suffix, out var initial)) return suffix;
        var rest = initial;
        while (true)
        {
            var next = rest.TrimStart();
            if (next.Length == 0 || next[0] != '\u00D7'
                || !AfterNumericOperand(next[1..], out var unit)
                || unit.Length == 0 || unit[0] != '-'
                || !AfterLengthUnit(unit[1..], out var after))
                break;
            rest = after;
        }
        return rest.Length == initial.Length ? suffix : rest;
    }

    /// <summary>`• 40-inch panel • ...`: a number bound to a word opens an item, it is not a factor.</summary>
    private static bool IsCorroboratedHyphenatedItem(ReadOnlySpan<char> afterNumber, bool precedingListMarker)
    {
        if (afterNumber.Length == 0 || afterNumber[0] != '-') return false;
        var suffix = afterNumber[1..];
        var body = AfterUnitDimensions(suffix);
        int bodyStart = suffix.Length - body.Length;
        if (bodyStart == 0 && !(suffix.Length >= 2 && char.IsLetter(suffix[0]) && char.IsLetter(suffix[1])))
            return false;

        var groups = new List<(char Closer, int Start)>();
        for (int position = bodyStart; position < suffix.Length; position++)
        {
            char c = suffix[position];
            if ((c is ')' or ']' or '}') && (groups.Count == 0 || groups[^1].Closer != c)) return false;
            if (groups.Count == 0
                && (c is '+' or '\u2212' or '*' or '\u00D7' or '/' or '\u00F7' or '=')
                && AfterNumericOperand(suffix[(position + 1)..], out _))
                return false;
            if (c is Bullet or MiddleDot)
                return groups.Count == 0 && IsExplicitListMarker(suffix[..position], c, suffix[(position + 1)..]);
            TrackGroup(groups, position, c);
        }
        return precedingListMarker;
    }

    /// <summary>
    /// Where the number after a dot ends when the dot multiplies it by what is on the left;
    /// <c>null</c> when the dot is not a multiplication.
    /// </summary>
    private static int? NumericMultiplierEnd(
        ReadOnlySpan<char> left,
        char glyph,
        ReadOnlySpan<char> text,
        bool continuesProduct,
        bool groupedProduct,
        bool precedingListMarker)
    {
        var operand = text.TrimStart();
        if (!AfterNumericOperand(operand, out var afterNumber)) return null;
        var trimmedAfter = afterNumber.TrimStart();
        bool numericDotChain = glyph == MiddleDot
            && trimmedAfter.Length > 1 && trimmedAfter[0] == MiddleDot && char.IsWhiteSpace(trimmedAfter[1])
            && AfterNumericOperand(trimmedAfter[1..], out _);
        bool nextBullet = trimmedAfter.Length > 1 && trimmedAfter[0] == Bullet && char.IsWhiteSpace(trimmedAfter[1]);
        bool nextBulletNumeric = nextBullet && AfterNumericOperand(trimmedAfter[1..], out _);
        bool groupedOperand = operand.Length > 0 && GroupCloser(operand[0]) != '\0';
        bool numericBulletChain = glyph == Bullet && groupedOperand && nextBulletNumeric
            && (continuesProduct || EndsWithNumericExpression(left));

        if (groupedOperand && !(groupedProduct || continuesProduct || numericDotChain || numericBulletChain)) return null;
        if (IsExplicitListMarker(left, glyph, text)
            && IsCorroboratedHyphenatedItem(afterNumber, precedingListMarker && !groupedProduct))
            return null;
        if (glyph == Bullet && !numericBulletChain && nextBullet && (!groupedProduct || !nextBulletNumeric)) return null;
        // Right-attached dots can be decimal points in tables. Require evidence of a product chain.
        if (operand.Length == text.Length && !(numericDotChain || (glyph == MiddleDot && continuesProduct))) return null;
        // A count followed by a word can open an item ("2 options"). A multiplication chain already
        // establishes that its last number is a multiplier.
        if (trimmedAfter.Length > 0 && char.IsLetter(trimmedAfter[0])
            && !(continuesProduct && char.IsWhiteSpace(afterNumber[0])))
            return null;
        return text.Length - afterNumber.Length;
    }
}
