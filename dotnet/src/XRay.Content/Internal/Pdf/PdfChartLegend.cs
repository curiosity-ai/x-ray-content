namespace XRay.Content.Internal.Pdf;

/// <summary>
/// Joins a raised letter to the chart legend row it marks, when the rows above and below are numbered legend rows with
/// markers of their own. Ports <c>structure/paragraphs/legend_rows.rs</c>.
/// </summary>
internal static class PdfChartLegend
{
    private const int MAX_WITNESS_ROWS = 12;

    private enum Marker { None, Symbol, Letter }

    public static void ReattachMarkers(List<PdfParagraph> paragraphs)
    {
        List<int>? markers = null;
        for (int i = 0; i + 3 < paragraphs.Count; i++)
            if (IsPair(paragraphs[i], paragraphs[i + 1], paragraphs[i + 2], paragraphs[i + 3])) (markers ??= new()).Add(i + 1);
        if (markers is null) return;
        var consumed = new HashSet<PdfParagraph>();
        foreach (int index in markers)
        {
            var (marker, label) = (paragraphs[index], paragraphs[index + 1]);
            label.Lines[0].Segments.Insert(0, marker.Lines[0].Segments[0]);
            label.BlockBbox = PdfStructure.UnionBlockBbox(marker.BlockBbox, label.BlockBbox);
            label.Text = "";
            label.WordCount = PdfStructure.ComputeWordCount("", label.Lines);
            consumed.Add(marker);
        }
        paragraphs.RemoveAll(consumed.Contains);
    }

    private static bool IsPair(PdfParagraph before, PdfParagraph marker, PdfParagraph label, PdfParagraph after)
    {
        if (PlainRun(marker) is not { } mark || PlainRun(label) is not { } text) return false;
        if (mark.Text.AsSpan().Trim() is not { Length: 1 } letter || !char.IsAsciiLetterUpper(letter[0])
            || text.Text.Length == 0 || !char.IsWhiteSpace(text.Text[0])
            || LabelNumber(text.Text.TrimStart()) is not { Suffix: null } number || !IsRaised(mark, text)) return false;
        return Witness(before, mark, text, above: true) is { Suffix: null } previous && previous.Number + 1 == number.Number
            && Witness(after, mark, text, above: false) is { Suffix: 'a' } next && next.Number == number.Number;
    }

    private static bool Ordinary(PdfParagraph p) => !p.IsFormula && !p.IsCodeBlock && !p.IsPageFurniture && p.HeadingLevel is null;

    private static SegmentData? SingleRun(PdfLine line) =>
        line.Segments is [{ AssignedRole: null, IsUnrotated: true, Width: > 0, Height: > 0, FontSize: > 0 } run]
            && float.IsFinite(run.BaselineY) && float.IsFinite(run.X + run.Width) && float.IsFinite(run.Y + run.Height)
            && float.IsFinite(2f * run.FontSize) ? run : null;

    private static SegmentData? PlainRun(PdfParagraph p) =>
        !p.IsListItem && Ordinary(p) && p.Lines is [var line] ? SingleRun(line) : null;

    /// <summary>The number of a legend row such as <c>12a, North coast</c>.</summary>
    private static (int Number, char? Suffix)? LabelNumber(string text)
    {
        int comma = text.IndexOf(',');
        if (comma <= 0) return null;
        int words = 0;
        foreach (string word in text[(comma + 1)..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            bool letters = false;
            foreach (char c in word)
            {
                letters |= char.IsLetter(c);
                if (!char.IsLetter(c) && c is not ('/' or '-')) return null;
            }
            if (!letters || ++words > 4) return null;
        }
        if (words == 0) return null;
        char? suffix = char.IsAsciiLetterLower(text[comma - 1]) ? text[comma - 1] : null;
        var digits = text.AsSpan(0, suffix is null ? comma : comma - 1);
        foreach (char c in digits) if (!char.IsAsciiDigit(c)) return null;
        return ushort.TryParse(digits, out ushort number) ? (number, suffix) : null;
    }

    private static bool IsRaised(SegmentData marker, SegmentData label)
    {
        float size = label.FontSize, rise = marker.BaselineY - label.BaselineY;
        return marker.FontSize < size * 0.8f && rise >= size * 0.25f && rise <= size * 0.55f
            && MathF.Abs(label.X - (marker.X + marker.Width)) <= size * 0.05f
            && MathF.Min(marker.Y + marker.Height, label.Y + label.Height) - MathF.Max(marker.Y, label.Y) >= marker.Height * 0.5f;
    }

    /// <summary>The number of the row next to the label, when the block is evenly set legend rows in order.</summary>
    private static (int Number, char? Suffix)? Witness(PdfParagraph block, SegmentData marker, SegmentData label, bool above)
    {
        if (!block.IsListItem || !Ordinary(block) || block.Lines.Count is < 2 or > MAX_WITNESS_ROWS) return null;
        float size = label.FontSize;
        bool Pitch(float gap) => gap >= size && gap <= size * 2f;
        float? previousY = above ? null : label.BaselineY;
        (int Number, char? Suffix)? edge = null, previous = null;
        for (int i = 0; i < block.Lines.Count; i++)
        {
            if (SingleRun(block.Lines[i]) is not { } row || (previousY is { } y && !Pitch(y - row.BaselineY))) return null;
            previousY = row.BaselineY;
            if (WitnessRow(row, marker, label) is not { } read) return null;
            if (previous is { } p && (read.Code.Number, read.Code.Suffix ?? '\0').CompareTo((p.Number, p.Suffix ?? '\0')) < 0) return null;
            previous = read.Code;
            if (i != (above ? block.Lines.Count - 1 : 0)) continue;
            if (read.Kind != Marker.Symbol || (above && !Pitch(row.BaselineY - label.BaselineY))) return null;
            edge = read.Code;
        }
        return edge;
    }

    private static ((int Number, char? Suffix) Code, Marker Kind)? WitnessRow(SegmentData row, SegmentData marker, SegmentData label)
    {
        float size = label.FontSize, dx = row.X - marker.X;
        if (MathF.Abs(row.FontSize - size) > size * 0.1f || row.X + row.Width > label.X + label.Width + size) return null;
        string text = row.Text.TrimStart();
        if (text.Length > 1 && char.IsWhiteSpace(text[1]))
        {
            var kind = text[0] is '*' or '•' or '·' ? Marker.Symbol : char.IsAsciiLetterUpper(text[0]) ? Marker.Letter : Marker.None;
            if (kind != Marker.None)
                return MathF.Abs(dx) <= size * 0.2f && LabelNumber(text[2..].TrimStart()) is { } marked ? (marked, kind) : null;
        }
        return dx >= size * 0.75f && dx <= size * 2f && LabelNumber(text) is { } code ? (code, Marker.None) : null;
    }
}
