// Ported from xberg `extractors/pdf/unmapped_glyphs.rs`.
using System;
using System.Collections.Generic;
using System.Text;
using XRay.Content.Types;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// Glyphs without a Unicode value. The extractor keeps one U+FFFD for each such glyph of a Type0 font, which is what
/// keeps the characters around it apart; the finished text replaces each run of them with one space between the
/// characters that survive, so <c>1</c>, a lost glyph and <c>2</c> do not become <c>12</c>.
/// </summary>
internal static class PdfLostGlyphs
{
    private const char Marker = '\uFFFD';

    internal const string Warning =
        "Some glyphs in this PDF have no Unicode value, so their characters are missing from the text. "
        + "Set `Ocr` to read scanned pages with OCR.";

    internal static string Strip(string text, ref int removed) => Strip(text, ref removed, null);

    /// <summary>Clean the elements, moving their annotations with the text, and the tables of a document.</summary>
    internal static int Strip(InternalDocument doc)
    {
        int removed = 0;
        foreach (var element in doc.Elements)
        {
            if (!element.Text.Contains(Marker)) continue;
            var runs = new List<Run>();
            element.Text = Strip(element.Text, ref removed, runs);
            if (element.Annotations is null) continue;
            foreach (var annotation in element.Annotations)
            {
                annotation.Start = Map(runs, annotation.Start);
                annotation.End = Map(runs, annotation.End);
            }
        }
        foreach (var table in doc.Tables)
        {
            foreach (var row in table.Cells) StripAll(row, ref removed);
            if (table.Columns is not null) StripAll(table.Columns, ref removed);
            table.Markdown = Strip(table.Markdown, ref removed, null);
        }
        return removed;
    }

    private static void StripAll(List<string> cells, ref int removed)
    {
        for (int i = 0; i < cells.Count; i++) cells[i] = Strip(cells[i], ref removed, null);
    }

    /// <summary>A run of markers: where it stood, in UTF-8 bytes, and how many bytes the text lost up to its end.</summary>
    private readonly record struct Run(uint Start, uint End, uint StartAfter, uint RemovedAfter);

    private static string Strip(string text, ref int removed, List<Run>? runs)
    {
        int at = text.IndexOf(Marker);
        if (at < 0) return text;

        var kept = new StringBuilder(text.Length);
        int from = 0;
        uint bytes = 0, lost = 0;
        while (at >= 0)
        {
            int end = at;
            while (end < text.Length && text[end] == Marker) end++;
            removed += end - at;
            kept.Append(text, from, at - from);
            bool space = at > 0 && !char.IsWhiteSpace(text[at - 1]) && end < text.Length && !char.IsWhiteSpace(text[end]);
            if (space) kept.Append(' ');
            if (runs is not null)
            {
                uint start = bytes + (uint)Encoding.UTF8.GetByteCount(text.AsSpan(from, at - from));
                bytes = start + 3u * (uint)(end - at);
                uint startAfter = start - lost;
                lost += bytes - start - (space ? 1u : 0u);
                runs.Add(new Run(start, bytes, startAfter, lost));
            }
            from = end;
            at = text.IndexOf(Marker, end);
        }
        return kept.Append(text, from, text.Length - from).ToString();
    }

    private static uint Map(List<Run> runs, uint offset)
    {
        int low = 0, high = runs.Count;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (runs[middle].End <= offset) low = middle + 1;
            else high = middle;
        }
        if (low < runs.Count && offset > runs[low].Start) return runs[low].StartAfter;
        return offset - (low > 0 ? runs[low - 1].RemovedAfter : 0);
    }
}
