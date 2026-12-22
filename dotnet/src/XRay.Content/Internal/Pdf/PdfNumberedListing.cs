using System.Linq;
using System.Text;
using XRay.Content.Core;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// Line-numbered code listings: a gutter of consecutive integers beside monospace code. The gutter is set in another
/// face than the code, so the paragraph builder would join the listing into running text. Ports
/// <c>structure/pipeline/numbered_listing.rs</c>.
/// </summary>
internal static class PdfNumberedListing
{
    /// <summary>Fewest numbered lines that need no strong code token to be a listing.</summary>
    private const int MIN_WEAKLY_PROVEN_LINES = 3;
    private const int MIN_PROSE_WORDS = 5;
    private const float WORD_GAP_IN_ADVANCES = 0.25f;
    private const float ROW_TOLERANCE_IN_EM = 0.3f;
    private const float WRAP_GAP_IN_EM = 2.0f;
    /// <summary>Room for a double-spaced listing, not for the gap between two excerpts.</summary>
    private const float NUMBERED_GAP_IN_EM = 3.0f;
    /// <summary>Widest column a run is padded to, however narrow its glyphs are scaled.</summary>
    private const int MAX_COLUMN = 512;
    private const float GUTTER_TOLERANCE = 2.0f;
    /// <summary>Rows of candidate listings one page may have read; numbered rows that are no code are read again from each start.</summary>
    private const int MAX_ROW_VISITS = 100_000;

    private readonly record struct Row(int Start, int End);
    private readonly record struct Gutter(uint Number, float Right);

    /// <summary>The runs of a page in order, each listing as a paragraph of its own.</summary>
    public static List<(List<SegmentData>? Prose, PdfParagraph? Listing)> Split(List<SegmentData> segments)
    {
        var chunks = new List<(List<SegmentData>?, PdfParagraph?)>();
        if (!segments.Exists(s => s.IsMonospace))
        {
            chunks.Add((segments, null));
            return chunks;
        }
        var rows = Rows(segments);
        int consumed = 0, visits = 0;
        for (int i = 0; i < rows.Count;)
        {
            Cancel.Every(i, 0xFF);
            if (ListingEnd(segments, rows, i, ref visits) is not { } end) { i++; continue; }
            if (rows[i].Start > consumed) chunks.Add((segments.GetRange(consumed, rows[i].Start - consumed), null));
            chunks.Add((null, Paragraph(segments, rows.GetRange(i, end - i))));
            consumed = rows[end - 1].End;
            i = end;
        }
        if (consumed == 0) chunks.Add((segments, null));
        else if (consumed < segments.Count) chunks.Add((segments.GetRange(consumed, segments.Count - consumed), null));
        return chunks;
    }

    private static List<Row> Rows(List<SegmentData> segments)
    {
        var rows = new List<Row>();
        for (int i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];
            if (rows.Count > 0 && segment.IsUnrotated && segments[rows[^1].Start] is { IsUnrotated: true } first
                && MathF.Abs(first.BaselineY - segment.BaselineY) <= segment.FontSize * ROW_TOLERANCE_IN_EM)
                rows[^1] = rows[^1] with { End = i + 1 };
            else rows.Add(new Row(i, i + 1));
        }
        return rows;
    }

    private static bool IsDigits(ReadOnlySpan<char> text)
    {
        foreach (char c in text) if (!char.IsAsciiDigit(c)) return false;
        return text.Length > 0;
    }

    private static bool IsCode(List<SegmentData> segments, int start, int end)
    {
        for (int i = start; i < end; i++) if (!segments[i].IsUnrotated || !segments[i].IsMonospace) return false;
        return true;
    }

    /// <summary>The line number that opens the row, when only monospace code follows it.</summary>
    private static Gutter? GutterOf(List<SegmentData> segments, Row row)
    {
        var first = segments[row.Start];
        var text = first.Text.AsSpan().Trim();
        if (!first.IsUnrotated || !IsDigits(text) || !uint.TryParse(text, out uint number)) return null;
        float right = first.X + first.Width;
        if (row.End > row.Start + 1 && segments[row.Start + 1].X <= right) return null;
        return IsCode(segments, row.Start + 1, row.End) ? new Gutter(number, right) : null;
    }

    /// <summary>The row's line number, when it ends in the column of the first one. A wrapped line of digits starts right of it.</summary>
    private static Gutter? NumberedAt(List<SegmentData> segments, Row row, Gutter first) =>
        segments[row.Start].X <= first.Right && GutterOf(segments, row) is { } next
            && MathF.Abs(next.Right - first.Right) <= GUTTER_TOLERANCE ? next : null;

    private static bool Follows(SegmentData above, float baseline, float fontSize, float gapInEm) =>
        above.BaselineY - baseline is var gap && gap >= 0f && gap <= fontSize * gapInEm;

    /// <summary>
    /// The end of the listing that starts at this row. A line without a number belongs to it when it is code right of
    /// the gutter, directly under the line above.
    /// </summary>
    private static int? ListingEnd(List<SegmentData> segments, List<Row> rows, int start, ref int visits)
    {
        if (visits > MAX_ROW_VISITS || GutterOf(segments, rows[start]) is not { } first) return null;
        uint number = first.Number;
        int numbered = 1, end = start + 1;
        SegmentData? CodeOf(Row row) => row.End > row.Start + 1 ? segments[row.Start + 1] : null;
        float? codeFontSize = CodeOf(rows[start])?.FontSize;
        for (; end < rows.Count; end++, visits++)
        {
            var row = rows[end];
            var above = segments[row.Start - 1];
            if (NumberedAt(segments, row, first) is { } next && next.Number == number + 1 && number != uint.MaxValue)
            {
                var code = CodeOf(row);
                var anchor = code ?? segments[row.Start];
                if (Follows(above, anchor.BaselineY, code?.FontSize ?? codeFontSize ?? anchor.FontSize, NUMBERED_GAP_IN_EM))
                {
                    number = next.Number;
                    numbered++;
                    codeFontSize ??= code?.FontSize;
                    continue;
                }
            }
            var opening = segments[row.Start];
            if (!IsCode(segments, row.Start, row.End) || opening.X <= first.Right
                || !Follows(above, opening.BaselineY, opening.FontSize, WRAP_GAP_IN_EM)) break;
        }
        return ReadsAsCode(segments, rows, start, end, first, numbered) ? end : null;
    }

    /// <summary>
    /// Whether the numbered rows hold code, not bare numbers (axis labels) or line-numbered prose in a monospace face
    /// (a legislative bill).
    /// </summary>
    private static bool ReadsAsCode(List<SegmentData> segments, List<Row> rows, int start, int end, Gutter first, int numbered)
    {
        int filled = 0, prose = 0;
        bool strong = false, weak = false;
        for (int i = start; i < end; i++)
        {
            if (NumberedAt(segments, rows[i], first) is null) continue;
            string code = string.Join(" ", segments.GetRange(rows[i].Start + 1, rows[i].End - rows[i].Start - 1).Select(s => s.Text));
            if (string.IsNullOrWhiteSpace(code)) continue;
            filled++;
            strong = strong || PdfTableReconstruct.HasCodeToken(code, strongOnly: true);
            weak = weak || PdfTableReconstruct.HasCodeToken(code, strongOnly: false);
            if (IsProseLine(code)) prose++;
        }
        if (numbered < MIN_WEAKLY_PROVEN_LINES) return first.Number == 1 && strong;
        return filled * 2 >= numbered && (strong || (weak && prose * 2 <= filled));
    }

    private static readonly char[] WordEdges = "()[]\"'.,;:?!".ToCharArray();

    private static bool IsProseLine(string line)
    {
        var words = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        int plain = words.Count(w => w.Trim(WordEdges) is { Length: > 0 } word && word.All(c => char.IsLetter(c) || c is '-' or '\''));
        return words.Length >= MIN_PROSE_WORDS && plain * 5 >= words.Length * 4;
    }

    private static PdfParagraph Paragraph(List<SegmentData> segments, List<Row> rows)
    {
        var first = GutterOf(segments, rows[0])!.Value;
        var lines = new List<(string Number, List<SegmentData> Code)>();
        foreach (var row in rows)
            lines.Add(NumberedAt(segments, row, first) is not null
                ? (segments[row.Start].Text.Trim(), segments.GetRange(row.Start + 1, row.End - row.Start - 1))
                : ("", segments.GetRange(row.Start, row.End - row.Start)));
        string text = Text(lines);
        return new PdfParagraph
        {
            Text = text,
            Lines = rows.ConvertAll(r => PdfStructure.FinishPdfLine(segments.GetRange(r.Start, r.End - r.Start), segments[r.Start].BaselineY)),
            DominantFontSize = (lines.SelectMany(l => l.Code).FirstOrDefault() ?? segments[rows[0].Start]).FontSize,
            IsCodeBlock = true,
            WordCount = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length,
        };
    }

    /// <summary>One printed line per line, each segment in its character column.</summary>
    private static string Text(List<(string Number, List<SegmentData> Code)> lines)
    {
        float left = float.PositiveInfinity, advance = 0f;
        int longest = 0;
        foreach (var segment in lines.SelectMany(l => l.Code))
        {
            left = MathF.Min(left, segment.X);
            // The longest segment gives the steadiest measure of the face's one advance width.
            int length = segment.Text.EnumerateRunes().Count();
            if (length >= longest) (longest, advance) = (length, segment.Width / Math.Max(length, 1));
        }
        int numberWidth = lines.Max(l => l.Number.Length);

        var text = new StringBuilder();
        foreach (var (number, code) in lines)
        {
            var line = new StringBuilder();
            float? previousRight = null;
            foreach (var segment in code)
            {
                float column = advance > 0f ? MathF.Round((segment.X - left) / advance, MidpointRounding.AwayFromZero) : 0f;
                int padding = Math.Max((column > 0f ? (int)MathF.Min(column, MAX_COLUMN) : 0) - line.Length, 0);
                if (padding == 0 && previousRight is { } right && MathF.Abs(segment.X - right) > advance * WORD_GAP_IN_ADVANCES
                    && !(line.Length > 0 && line[^1] == ' ') && !segment.Text.StartsWith(' ')) padding = 1;
                line.Append(' ', padding).Append(segment.Text.AsSpan().TrimEnd());
                previousRight = segment.X + segment.Width;
            }
            if (text.Length > 0) text.Append('\n');
            text.Append((number.PadLeft(numberWidth) + " " + line).TrimEnd());
        }
        return text.ToString();
    }

    /// <summary>
    /// Reads a monospace run that shares its printed line with another face as inline text, so a code word inside a
    /// sentence does not split the paragraph. A single character keeps its flag: a Courier <c>o</c> is a list bullet.
    /// </summary>
    public static void DemoteInlineMonospace(List<SegmentData> segments)
    {
        if (!segments.Exists(s => s.IsMonospace)) return;
        var rows = Rows(segments);
        var demote = new List<int>();
        var spaced = new List<int>();
        static bool Demoted(SegmentData s) => s.Text.AsSpan().Trim().Length > 1;
        static bool FlagAfter(SegmentData s) => s.IsMonospace && !Demoted(s);
        static bool ChangesFace(SegmentData a, SegmentData b) => a.IsMonospace != b.IsMonospace && FlagAfter(a) == FlagAfter(b);
        for (int r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            bool mixed = false;
            for (int i = row.Start; i < row.End && !mixed; i++) mixed = !segments[i].IsMonospace && !string.IsNullOrWhiteSpace(segments[i].Text);
            if (mixed)
                for (int i = row.Start; i < row.End; i++)
                {
                    // The change of face separates the words around a code word, and demoting removes it.
                    if (i > row.Start && ChangesFace(segments[i - 1], segments[i])
                        && (IsNoteNumber(segments[i - 1], segments[i]) || NeedSpace(segments[i - 1], segments[i]))) spaced.Add(i - 1);
                    if (Demoted(segments[i])) demote.Add(i);
                }
            if (r == 0) continue;
            var (previous, next) = (segments[row.Start - 1], segments[row.Start]);
            if (previous.IsUnrotated && next.IsUnrotated && ChangesFace(previous, next) && IsNoteNumber(previous, next)
                && next.X > previous.X + previous.Width) spaced.Add(row.Start - 1);
        }
        foreach (int i in demote) segments[i].IsMonospace = false;
        foreach (int i in spaced)
            if (segments[i].Text is not [.., var last] || !char.IsWhiteSpace(last)) segments[i].Text += " ";
    }

    private static bool NeedSpace(SegmentData previous, SegmentData next)
    {
        string last = PdfStructure.LastWhitespaceSeparatedWord(previous.Text), first = PdfStructure.FirstWhitespaceSeparatedWord(next.Text);
        return last.Length > 0 && first.Length > 0 && PdfSegmentSpacing.SegmentsNeedSpace(previous, last, next, first);
    }

    /// <summary>A note number set against the monospace text it numbers: words of their own, though no gap is drawn.</summary>
    private static bool IsNoteNumber(SegmentData previous, SegmentData next) =>
        !previous.IsMonospace && next.IsMonospace && IsDigits(previous.Text.AsSpan().Trim());
}
