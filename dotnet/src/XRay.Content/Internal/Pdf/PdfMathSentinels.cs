using System.Text;
using XRay.Content.Types;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// Private delimiters that carry a formula from the page's spans to the document's elements. Line
/// and paragraph building reflows text and Markdown escapes a literal <c>$</c>, so a formula travels
/// between Unicode noncharacters, which no PDF text decodes to, until paragraph assembly turns them
/// into math annotations. Ported from <c>xberg/src/pdf/native/math_latex/sentinels.rs</c>.
/// </summary>
internal static class PdfMathSentinels
{
    public const char InlineOpen = '\uFDD0', InlineClose = '\uFDD1', DisplayOpen = '\uFDD2', DisplayClose = '\uFDD3';

    public static bool IsSentinel(char c) => c is >= InlineOpen and <= DisplayClose;

    public static bool In(string text) => text.AsSpan().ContainsAnyInRange(InlineOpen, DisplayClose);

    public static string Wrap(string tex, bool display) =>
        display ? $"{DisplayOpen}{tex}{DisplayClose}" : $"{InlineOpen}{tex}{InlineClose}";

    /// <summary>The text without sentinels: a formula's TeX source.</summary>
    public static string Strip(string text) => In(text) ? string.Concat(text.Where(c => !IsSentinel(c))) : text;

    /// <summary>
    /// Each matched pair as <c>$</c> or <c>$$</c> with a math annotation over it, delimiters included;
    /// a lone sentinel is removed, because a lone <c>$</c> would open math that runs on. Emphasis that
    /// reaches into a formula goes: the italic of its font is not emphasis.
    /// </summary>
    public static (string Text, List<TextAnnotation> Annotations) Resolve(string text, List<TextAnnotation> annotations)
    {
        var at = new List<int>();
        for (int i = 0; i < text.Length; i++) if (IsSentinel(text[i])) at.Add(i);
        var result = new StringBuilder(text.Length);
        var math = new List<TextAnnotation>();
        // Byte offsets behind each sentinel, before and after the replacement.
        var moves = new List<(int Source, int Shift)>();
        int copied = 0, source = 0, target = 0, shift = 0, open = -1;
        for (int k = 0; k < at.Count; k++)
        {
            char c = text[at[k]];
            var before = text.AsSpan(copied, at[k] - copied);
            int bytes = Encoding.UTF8.GetByteCount(before);
            result.Append(before);
            source += bytes;
            target += bytes;
            copied = at[k] + 1;
            bool opener = c is InlineOpen or DisplayOpen, display = c is DisplayOpen or DisplayClose;
            bool matched = opener
                ? k + 1 < at.Count && text[at[k + 1]] is InlineClose or DisplayClose
                : k > 0 && text[at[k - 1]] is InlineOpen or DisplayOpen;
            string delimiter = !matched ? "" : display ? "$$" : "$";
            if (opener && matched) open = target;
            result.Append(delimiter);
            source += 3;
            target += delimiter.Length;
            shift += delimiter.Length - 3;
            moves.Add((source, shift));
            if (opener || !matched || open < 0) continue;
            math.Add(new TextAnnotation { Start = (uint)open, End = (uint)target, Kind = AnnotationKind.Math(display) });
            open = -1;
        }
        result.Append(text, copied, text.Length - copied);

        uint Remap(uint offset)
        {
            int low = 0, high = moves.Count;
            while (low < high)
            {
                int middle = (low + high) / 2;
                if (moves[middle].Source <= offset) low = middle + 1;
                else high = middle;
            }
            return (uint)Math.Max(0, offset + (low == 0 ? 0 : moves[low - 1].Shift));
        }
        var kept = new List<TextAnnotation>(annotations.Count + math.Count);
        foreach (var annotation in annotations)
        {
            annotation.Start = Remap(annotation.Start);
            annotation.End = Remap(annotation.End);
            if (annotation.Start < annotation.End
                && !math.Exists(m => annotation.Start < m.End && m.Start < annotation.End)) kept.Add(annotation);
        }
        kept.AddRange(math);
        return (result.ToString(), kept.OrderBy(a => a.Start).ThenByDescending(a => a.End).ToList());
    }

    /// <summary>Removes every sentinel still in the document's elements and tables.</summary>
    public static void StripDocument(InternalDocument document)
    {
        foreach (var element in document.Elements)
        {
            if (!In(element.Text)) continue;
            string source = element.Text;
            foreach (var annotation in element.Annotations)
            {
                annotation.Start = Behind(source, annotation.Start);
                annotation.End = Behind(source, annotation.End);
            }
            element.Annotations.RemoveAll(a => a.Start >= a.End);
            element.Text = Strip(source);
        }
        foreach (var table in document.Tables)
            foreach (var row in table.Cells)
                for (int c = 0; c < row.Count; c++) row[c] = Strip(row[c]);
    }

    private static uint Behind(string text, uint offset)
    {
        uint read = 0, dropped = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (read >= offset) break;
            read += (uint)rune.Utf8SequenceLength;
            if (rune.IsBmp && IsSentinel((char)rune.Value)) dropped += 3;
        }
        return Math.Min(offset, read) - Math.Min(dropped, offset);
    }
}
