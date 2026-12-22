// Port of `xberg/src/pdf/native/table/source_members.rs` with `source_members/projection.rs`, and of
// `reconcile_certified_table_paragraphs` (`pdf/structure/assembly.rs`).
using System;
using System.Collections.Generic;
using System.Linq;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Types;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// Which drawn runs a ruled table prints, by their exact place. A glyph of a table's word that stayed behind in the text
/// (the `%` that stands out of a painted cell, a digit joined with the tick label of a figure beside the table)
/// is removed on that proof alone; a run of the same text drawn anywhere else is not.
/// </summary>
/// <remarks>
/// The reference projects every cell and then looks for what is left. Here the paragraphs that could hold such a
/// glyph are found first, and only their runs are looked up, so that a page without one costs a scan of its paragraphs.
/// Lines recovered from wide tables and spans moved between decimal columns are not covered.
/// </remarks>
internal static class PdfTableSources
{
    /// <summary>How far two sums of the same glyph widths may differ.</summary>
    private const float Rounding = 0.01f;
    private const int MaxRuns = 4096;
    private const int MaxPageSegments = 16_384;
    private const int MaxRunSegments = 64;

    /// <summary>One word of a cell: its text, its box, and whether it stands out of the paint of its cell.</summary>
    internal readonly record struct Run(string Text, OxRect Box, float FontSize, bool IsBold, bool Overhangs, int Cell, string CellText);

    /// <summary>The words of a table's unmerged cells that lie inside their cells, or stand out of a painted one.</summary>
    public static List<Run>? Capture(RuledGrid table)
    {
        List<Run>? runs = null;
        int index = 0;
        foreach (var row in table.Rows)
        {
            foreach (var cell in row.Cells)
            {
                index++;
                if (cell.Rowspan != 1 || cell.Colspan != 1 || cell.Spans.Count == 0 || cell.Bbox is not { } box
                    || !cell.Spans.TrueForAll(s => IsRun(s) && (cell.OverhangsPaint || Contains(box, s.Box))))
                    continue;
                string text = PdfRuledTables.TextInReadingOrder(cell);
                foreach (var span in cell.Spans)
                    (runs ??= new List<Run>()).Add(
                        new Run(span.Text.Trim(), span.Box, (float)span.FontSize, span.IsBold, cell.OverhangsPaint, index, text));
                if (runs!.Count > MaxRuns) return null;
            }
        }
        return runs;
    }

    private static bool IsRun(TableSpan span) => span.Box.Width > 0f && span.Box.Height > 0f && span.FontSize > 0
        && span.Text.AsSpan().Trim() is { Length: > 0 } text && !text.ContainsAny(" \t\r\n\u00A0");

    /// <summary>Takes the leftover glyphs of the tables' words out of the paragraphs of their pages.</summary>
    public static void Reconcile(List<List<PdfParagraph>> pages, List<List<SegmentData>> segments, List<List<Table>> tables)
    {
        for (int i = 0; i < pages.Count; i++)
        {
            if (tables[i] is [{ SourceRuns: { } runs, BoundingBox: { } box } table]) Reconcile(pages[i], segments[i], table, runs, box);
            foreach (var used in tables[i]) used.SourceRuns = null;
        }
    }

    private static void Reconcile(List<PdfParagraph> page, List<SegmentData> segments, Table table, List<Run> runs, BoundingBox box)
    {
        if (segments.Count > MaxPageSegments) return;
        PdfTableCoverage.Tokens? tokens = null;
        int orphan = -1, orphans = 0;
        for (int i = 0; i < page.Count; i++)
        {
            var paragraph = page[i];
            if (paragraph.Lines is [{ Segments: [var glyph] }] && glyph.Text.Length == 1 && !char.IsWhiteSpace(glyph.Text[0]))
            {
                if (!IsLeftover(glyph, page, segments, table, runs, box, overhang: true)) continue;
                orphans++;
                if (IsPlain(paragraph) && paragraph.BlockBbox == (glyph.X, glyph.Y, glyph.X + glyph.Width, glyph.Y + glyph.Height)) orphan = i;
            }
            else if (paragraph.Lines is [var outside, { Segments: [var owned] }] && IsPlain(paragraph)
                && TickBounds(outside, box) is { } bounds && paragraph.BlockBbox is { } block
                && PdfStructure.IsCoveredByBox(block, box) && IsLeftover(owned, page, segments, table, runs, box, overhang: false))
            {
                // The label is the table's own text as far as its words go, or it would not have been read with it.
                string label = string.Concat(outside.Segments.Select(static s => s.Text));
                if (label != string.Join(" ", outside.Segments.Select(static s => s.Text)).Trim()
                    || !(tokens ??= new PdfTableCoverage.Tokens(table)).HoldsEvery(label))
                    continue;
                paragraph.Lines.RemoveAt(1);
                paragraph.BlockBbox = bounds;
                paragraph.WordCount = label.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
            }
        }
        if (orphans == 1 && orphan >= 0 && !page.Exists(static p => p.IsListItem)) page.RemoveAt(orphan);
    }

    /// <summary>
    /// Whether a segment is the one piece left in the text of a word the table prints: the word's pieces on the page make
    /// up exactly its box and its text, and the others are gone.
    /// </summary>
    private static bool IsLeftover(
        SegmentData glyph, List<PdfParagraph> page, List<SegmentData> segments, Table table, List<Run> runs, BoundingBox box, bool overhang)
    {
        if (string.IsNullOrWhiteSpace(glyph.Text) || !glyph.IsUnrotated) return false;
        var place = Box(glyph);
        int found = -1;
        for (int i = 0; i < runs.Count; i++)
        {
            if (runs[i].Overhangs != overhang || !Contains(runs[i].Box, place)) continue;
            if (found >= 0) return false;
            found = i;
        }
        if (found < 0 || !table.Cells.Exists(row => row.Contains(runs[found].CellText))) return false;
        // Every word of the cell has to be found, or the cell is not the one that was drawn there.
        List<SegmentData>? pieces = null;
        foreach (var run in runs)
        {
            if (run.Cell != runs[found].Cell) continue;
            if (!Contains(new OxRect((float)box.X0, (float)box.Y0, (float)(box.X1 - box.X0), (float)(box.Y1 - box.Y0)), run.Box)
                || PiecesOf(run, segments) is not { } drawn)
                return false;
            if (run == runs[found]) pieces = drawn;
        }
        if (pieces is not { Count: > 1 }) return false;
        int left = 0;
        foreach (var paragraph in page)
            foreach (var line in paragraph.Lines)
                foreach (var segment in line.Segments)
                    if (pieces.Exists(p => SamePlace(p, segment)) && ++left > 1) return false;
        return left == 1;
    }

    /// <summary>The page's segments that together are a word, left to right; null where they are not exactly it.</summary>
    private static List<SegmentData>? PiecesOf(Run run, List<SegmentData> segments)
    {
        var pieces = new List<SegmentData>();
        foreach (var segment in segments)
        {
            var box = Box(segment);
            if (segment.Text.Length == 0 || box.Left >= run.Box.Right - Rounding || box.Right <= run.Box.Left + Rounding
                || box.Top >= run.Box.Bottom - Rounding || box.Bottom <= run.Box.Top + Rounding)
                continue;
            if (!Contains(run.Box, box) || !segment.IsUnrotated || segment.FontSize != run.FontSize || segment.IsBold != run.IsBold
                || MathF.Abs(segment.Y - run.Box.Y) > Rounding || segment.BaselineY != segment.Y || segment.Text.Any(char.IsWhiteSpace)
                || pieces.Count >= MaxRunSegments)
                return null;
            pieces.Add(segment);
        }
        if (pieces.Count == 0) return null;
        pieces.Sort(static (a, b) => a.X.CompareTo(b.X));
        var union = pieces.Skip(1).Aggregate(Box(pieces[0]), static (all, s) => all.Union(Box(s)));
        return Contains(union, run.Box) && string.Concat(pieces.Select(static s => s.Text)) == run.Text ? pieces : null;
    }

    private static OxRect Box(SegmentData segment) => new(segment.X, segment.Y, segment.Width, segment.Height);

    private static bool SamePlace(SegmentData a, SegmentData b) =>
        a.Text == b.Text && a.X == b.X && a.Y == b.Y && a.Width == b.Width && a.Height == b.Height;

    private static bool Contains(OxRect outer, OxRect inner) =>
        outer.Left <= inner.Left + Rounding && outer.Right >= inner.Right - Rounding
        && outer.Top <= inner.Top + Rounding && outer.Bottom >= inner.Bottom - Rounding;

    private static bool IsPlain(PdfParagraph p) =>
        p.Text.Length == 0 && p.HeadingLevel is null && !p.IsBold && !p.IsListItem && !p.IsCodeBlock && !p.IsFormula && !p.IsPageFurniture
        && p.Lines.TrueForAll(static l => l.Segments.TrueForAll(static s =>
            s.IsUnrotated && s.AssignedRole is null && !s.IsBold && !s.IsItalic && !s.IsMonospace));

    /// <summary>The box of a line that ends left of the table.</summary>
    private static (float L, float B, float R, float T)? TickBounds(PdfLine line, BoundingBox table)
    {
        (float L, float B, float R, float T)? bounds = null;
        foreach (var s in line.Segments)
        {
            float right = s.X + s.Width, top = s.Y + s.Height;
            if (!(s.X < right) || !(s.Y < top) || !float.IsFinite(right) || !float.IsFinite(top) || right >= table.X0) return null;
            bounds = bounds is { } b
                ? (MathF.Min(b.L, s.X), MathF.Min(b.B, s.Y), MathF.Max(b.R, right), MathF.Max(b.T, top))
                : (s.X, s.Y, right, top);
        }
        return bounds;
    }
}
