// Port of `xberg/src/pdf/native/table/source_members.rs` with `source_members/projection.rs`, and of
// `reconcile_certified_table_paragraphs` (`pdf/structure/assembly.rs`).
using System;
using System.Collections.Generic;
using System.Linq;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Layout;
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
/// </remarks>
internal static class PdfTableSources
{
    /// <summary>How far two sums of the same glyph widths may differ.</summary>
    private const float Rounding = 0.01f;
    private const int MaxRuns = 4096;
    private const int MaxPageSegments = 16_384;
    private const int MaxRunSegments = 64;
    /// <summary>How far the ends of a word may lie from those of the segments it was drawn as (`DECIMAL_ROW_TOLERANCE`).</summary>
    private const float MovedTolerance = 0.5f;

    /// <summary>One word of a cell: its text, its box, and whether it stands out of the paint of its cell.</summary>
    internal readonly record struct Run(string Text, OxRect Box, float FontSize, bool IsBold, bool Overhangs, int Cell, string CellText);

    /// <summary>What a table's cells were read from where the page's own text is cut another way.</summary>
    internal sealed class Reread
    {
        /// <summary>Words of the page that hold the texts of several cells (`redistributed`).</summary>
        public List<Moved> Moved = new();
        /// <summary>The lines of the cells of a recovered table (`recovered_lines`).</summary>
        public List<Run> Lines = new();
        /// <summary>The labelled columns under a first row that leaves every other one empty (`recovered_tracks`).</summary>
        public List<(float Left, float Right)> Tracks = new();
        /// <summary>Whether no reading without the paint finds a table on the page (`replaces_empty_ruled_route`).</summary>
        public bool IsNewRoute;
    }

    /// <summary>A text of the page that became several cells; <c>IsOneRun</c> where it has to be one segment in exactly this place.</summary>
    internal readonly record struct Moved(string Text, OxRect Box, List<string> Parts, bool IsOneRun);

    /// <summary>The words shared out among cells and the lines of a recovered table; null where there are none.</summary>
    public static Reread? CaptureReread(RuledGrid table)
    {
        var read = new Reread();
        if (table.Moved is { } moved)
            foreach (var (word, parts) in moved) read.Moved.Add(new Moved(word.Text.Trim(), word.Box, parts, false));
        if (!table.IsRecovered) CaptureJoinedDecimals(table, read.Moved);
        else
        {
            int index = 0;
            foreach (var cell in table.AllCells)
                if (cell.Rowspan == 1 && cell.Colspan == 1 && LinesOf(cell, ++index) is { } lines) read.Lines.AddRange(lines);
            read.Tracks = TracksOf(table);
        }
        return read.Moved.Count + read.Lines.Count is > 0 and <= MaxRuns ? read : null;
    }

    /// <summary>
    /// Neighbouring cells of one decimal each that the page may have drawn as one text (`joined_decimal_source_keys`).
    /// </summary>
    private static void CaptureJoinedDecimals(RuledGrid table, List<Moved> moved)
    {
        foreach (var row in table.Rows)
            for (int start = 0; start < row.Cells.Count;)
            {
                int end = start;
                while (end < row.Cells.Count && DecimalOf(row.Cells[end]) is { } word
                    && (end == start || DecimalOf(row.Cells[end - 1]) is { } left && left.Box.Right < word.Box.Left
                        && left.Box.Y == word.Box.Y && left.Box.Height == word.Box.Height && left.FontSize == word.FontSize && left.IsBold == word.IsBold))
                    end++;
                if (end - start >= 2)
                {
                    var words = row.Cells.GetRange(start, end - start).ConvertAll(static c => c.Spans[0]);
                    var parts = words.ConvertAll(static w => w.Text.Trim());
                    moved.Add(new Moved(string.Concat(parts), words[0].Box.Union(words[^1].Box), parts, true));
                }
                start = Math.Max(end, start + 1);
            }
    }

    private static TableSpan? DecimalOf(RuledCell cell) =>
        cell is { Rowspan: 1, Colspan: 1, Spans: [{ IsMarked: false } word], Bbox: { } box }
        && PdfDecimalRoles.IsPlainDecimal(word.Text) && word.Box.Width > 0f && word.Box.Height > 0f && Contains(box, word.Box) ? word : null;

    /// <summary>The lines of a cell, each of one size and weight; null where they are not all of its text (`recovered_cell_lines`).</summary>
    internal static List<Run>? LinesOf(RuledCell cell, int index)
    {
        if (cell.Spans.Count == 0 || cell.Bbox is not { } bounds) return null;
        string text = PdfRuledTables.TextInReadingOrder(cell);
        var lines = new List<Run>();
        TableSpan? previous = null;
        foreach (var word in PdfRuledTables.InReadingOrder(cell))
        {
            if (!IsRun(word)) return null;
            if (previous is not null && previous.Box.Y == word.Box.Y)
            {
                var line = lines[^1];
                if (line.FontSize != (float)word.FontSize || line.IsBold != word.IsBold) return null;
                lines[^1] = line with { Text = line.Text + word.Text, Box = line.Box.Union(word.Box) };
            }
            else lines.Add(new Run(word.Text, word.Box, (float)word.FontSize, word.IsBold, false, index, text));
            previous = word;
        }
        for (int i = 0; i < lines.Count; i++)
        {
            if (!Contains(bounds, lines[i].Box)) return null;
            lines[i] = lines[i] with { Text = OneSpace(lines[i].Text) };
        }
        return string.Join(' ', lines.Select(static l => l.Text)) == text ? lines : null;
    }

    private static string OneSpace(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static List<(float, float)> TracksOf(RuledGrid table)
    {
        var tracks = new List<(float, float)>();
        var cells = table.Rows[0].Cells;
        if (cells.Count != table.ColCount) return tracks;
        for (int i = 0; i < cells.Count; i++)
        {
            if (cells[i].Spans.Count == 0) continue;
            if (cells[i] is not { Colspan: 1, Bbox: { } box } || !(box.Left < box.Right) || (i > 0 && cells[i - 1].Spans.Count > 0))
                return new List<(float, float)>();
            tracks.Add((box.Left, box.Right));
        }
        return tracks;
    }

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
            if (RecoveredTable(tables[i]) is { SourceReread: { } reread, BoundingBox: { } bounds } recovered && segments[i].Count <= MaxPageSegments)
            {
                RemoveRecoveredLines(pages[i], segments[i], recovered, reread.Lines, bounds);
                if (tables[i].Count == 1) OrderHeaderBand(pages[i], segments[i], recovered, reread, bounds);
            }
            foreach (var used in tables[i]) (used.SourceRuns, used.SourceReread) = (null, null);
        }
    }

    // ── Texts shared out among cells ─────────────────────────────────────────

    /// <summary>
    /// The pages' segments without those whose text a table shared out among its cells, which no cell holds as it
    /// stands (`collect_redistributed_claims`). A segment that two tables could have taken stays.
    /// </summary>
    public static List<List<SegmentData>> WithoutMoved(List<List<SegmentData>> pages, List<List<Table>> tables)
    {
        List<List<SegmentData>>? result = null;
        for (int i = 0; i < pages.Count; i++)
        {
            if (!tables[i].Exists(static t => t.SourceReread is { Moved.Count: > 0 }) || pages[i].Count > MaxPageSegments
                || !pages[i].Exists(static s => PdfRuledDecimalRows.IsJoined(s.Text))
                    && !tables[i].Exists(static t => t.SourceReread is { } r && r.Moved.Exists(static m => !m.IsOneRun)))
                continue;
            Dictionary<SegmentData, Table?>? owners = null;
            var groups = new List<(Table Owner, List<SegmentData> Pieces)>();
            var byLine = new List<SegmentData>(pages[i]);
            byLine.Sort(static (a, b) => a.Y.CompareTo(b.Y));
            foreach (var table in tables[i])
            {
                if (table.SourceReread is not { } reread) continue;
                foreach (var moved in reread.Moved)
                {
                    if (!table.Cells.Exists(row => moved.Parts.TrueForAll(row.Contains)) || SourceOf(moved, byLine) is not { } pieces) continue;
                    groups.Add((table, pieces));
                    owners ??= new Dictionary<SegmentData, Table?>(ReferenceEqualityComparer.Instance);
                    foreach (var piece in pieces)
                        owners[piece] = !owners.TryGetValue(piece, out var owner) || owner == table ? table : null;
                }
            }
            if (owners is null) continue;
            var taken = new HashSet<SegmentData>(ReferenceEqualityComparer.Instance);
            foreach (var (owner, pieces) in groups)
                if (pieces.TrueForAll(p => owners[p] == owner && !tables[i].Exists(t => t != owner && Prints(t, p)))) taken.UnionWith(pieces);
            if (taken.Count > 0) (result ??= new List<List<SegmentData>>(pages))[i] = pages[i].FindAll(s => !taken.Contains(s));
        }
        return result ?? pages;
    }

    private static bool Prints(Table table, SegmentData segment) =>
        table.SourceRuns?.Exists(run => Contains(run.Box, Box(segment)) && run.Text.Contains(segment.Text, StringComparison.Ordinal)) == true;

    /// <summary>The segments, left to right, that are exactly a text in its place; null for none or for two that lie on each other.</summary>
    private static List<SegmentData>? SourceOf(Moved moved, List<SegmentData> byLine)
    {
        float tolerance = moved.IsOneRun ? Rounding : MovedTolerance;
        int low = 0, high = byLine.Count;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (byLine[middle].Y < moved.Box.Y - tolerance) low = middle + 1; else high = middle;
        }
        var pieces = new List<SegmentData>();
        for (int i = low; i < byLine.Count && byLine[i].Y <= moved.Box.Y + tolerance; i++)
        {
            var segment = byLine[i];
            if (segment.X < moved.Box.Left - tolerance || segment.X + segment.Width > moved.Box.Right + tolerance || segment.Text.Length == 0) continue;
            if (!segment.IsUnrotated || pieces.Count >= MaxRunSegments) return null;
            pieces.Add(segment);
        }
        if (pieces.Count == 0 || (moved.IsOneRun && pieces.Count != 1)) return null;
        pieces.Sort(static (a, b) => a.X.CompareTo(b.X));
        for (int i = 1; i < pieces.Count; i++) if (pieces[i - 1].X >= pieces[i].X) return null;
        return MathF.Abs(pieces[0].X - moved.Box.Left) <= tolerance && MathF.Abs(pieces[^1].X + pieces[^1].Width - moved.Box.Right) <= tolerance
            && string.Concat(pieces.Select(static s => s.Text)).AsSpan().Trim().SequenceEqual(moved.Text) ? pieces : null;
    }

    // ── Lines of recovered tables ────────────────────────────────────────────

    /// <summary>
    /// The recovered table whose lines may be taken out of the text: the page's only one, or the one that fills a page
    /// without other ruled tables and lies clear of a second (`certified_cleanup_target`).
    /// </summary>
    internal static Table? RecoveredTable(List<Table> tables)
    {
        static bool Bounded(Table t) => t.BoundingBox is { } b && double.IsFinite(b.X0 + b.Y0 + b.X1 + b.Y1) && b.X0 < b.X1 && b.Y0 < b.Y1;
        static bool IsTarget(Table table, Table other) =>
            table.SourceReread is { Lines.Count: > 0, IsNewRoute: true } && other is { SourceRuns: null, SourceReread: null }
            && Bounded(table) && Bounded(other) && table.BoundingBox is { } a && other.BoundingBox is { } b
            && (a.X1 < b.X0 || b.X1 < a.X0 || a.Y1 < b.Y0 || b.Y1 < a.Y0);
        return tables switch
        {
            [{ SourceReread.Lines.Count: > 0 } only] => only,
            [var first, var second] => IsTarget(first, second) ? first : IsTarget(second, first) ? second : null,
            _ => null,
        };
    }

    /// <summary>Takes the lines that a recovered table prints off the end of plain paragraphs (`remove_recovered_table_lines`).</summary>
    private static void RemoveRecoveredLines(
        List<PdfParagraph> page, List<SegmentData> segments, Table table, List<Run> lines, BoundingBox box)
    {
        Dictionary<int, List<SegmentData>?>? found = null;
        bool IsPrinted(SegmentData segment)
        {
            if (!Within(box, segment)) return false;
            for (int i = 0; i < lines.Count; i++)
            {
                if (!Contains(lines[i].Box, Box(segment))) continue;
                found ??= new Dictionary<int, List<SegmentData>?>();
                if (!found.TryGetValue(i, out var pieces))
                    found[i] = pieces = table.Cells.Exists(row => row.Contains(lines[i].CellText)) ? PiecesOf(lines[i], segments, wholeLine: true) : null;
                return pieces is not null && pieces.Exists(p => SamePlace(p, segment)) && IsShownOnce(page, segment);
            }
            return false;
        }

        for (int i = page.Count - 1; i >= 0; i--)
        {
            var paragraph = page[i];
            int kept = paragraph.Lines.Count;
            if (kept == 0 || !IsPlain(paragraph)) continue;
            while (kept > 0 && paragraph.Lines[kept - 1].Segments is { Count: > 0 } last && last.TrueForAll(IsPrinted)) kept--;
            if (kept == paragraph.Lines.Count) continue;
            if (kept == 0) { page.RemoveAt(i); continue; }
            // A word broken over the two parts belongs to both.
            string rest = string.Join(" ", paragraph.Lines.Take(kept).SelectMany(static l => l.Segments).Select(static s => s.Text)).Trim();
            if (rest.Length == 0 || rest[^1] is '-' or '\u00AD' or '\u2010') continue;
            paragraph.Lines.RemoveRange(kept, paragraph.Lines.Count - kept);
            var union = paragraph.Lines.SelectMany(static l => l.Segments).Select(Box).Aggregate(static (all, s) => all.Union(s));
            paragraph.BlockBbox = (union.Left, union.Top, union.Right, union.Bottom);
            paragraph.WordCount = rest.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        }
    }

    private static bool IsShownOnce(List<PdfParagraph> page, SegmentData segment)
    {
        int count = 0;
        foreach (var paragraph in page)
            foreach (var line in paragraph.Lines)
                foreach (var other in line.Segments)
                    if (SamePlace(other, segment) && ++count > 1) return false;
        return count == 1;
    }

    private static bool Within(BoundingBox box, SegmentData s) =>
        s.X >= box.X0 - Rounding && s.Y >= box.Y0 - Rounding && s.X + s.Width <= box.X1 + Rounding && s.Y + s.Height <= box.Y1 + Rounding;

    /// <summary>
    /// Puts the line that introduces a recovered table before the bold labels of its columns, where the text above the
    /// table is nothing else (`recovered_headers.rs`).
    /// </summary>
    private static void OrderHeaderBand(
        List<PdfParagraph> page, List<SegmentData> segments, Table table, Reread reread, BoundingBox box)
    {
        if (IsHeaderBand(page, reread.Tracks, box)
            && reread.Lines.Exists(l => table.Cells.Exists(row => row.Contains(l.CellText)) && PiecesOf(l, segments, wholeLine: true) is not null))
            OxSpanCompare.SortStable(page, static (a, b) =>
            {
                int order = b.Lines[0].BaselineY.CompareTo(a.Lines[0].BaselineY);
                return order != 0 ? order : a.Lines[0].Segments[0].X.CompareTo(b.Lines[0].Segments[0].X);
            });
    }

    /// <summary>Whether a page's text is one introducing line over one bold label in each column of the table below.</summary>
    internal static bool IsHeaderBand(List<PdfParagraph> page, List<(float Left, float Right)> tracks, BoundingBox table)
    {
        if (tracks.Count < 3 || page.Count < 2 || page.Count > tracks.Count + 1) return false;
        for (int i = 0; i < tracks.Count; i++)
            if (!(tracks[i].Left < tracks[i].Right) || (i > 0 && !(tracks[i - 1].Right < tracks[i].Left))) return false;
        var labelled = new bool[tracks.Count];
        (float Y, float Height, float FontSize)? label = null;
        float? intro = null;
        foreach (var paragraph in page)
        {
            if (paragraph is not { Lines: [{ Segments: { Count: > 0 } line } only], Text.Length: 0, IsListItem: false, IsCodeBlock: false,
                    IsFormula: false, IsPageFurniture: false })
                return false;
            for (int i = 0; i < line.Count; i++)
            {
                var s = line[i];
                if (s.RotationDegrees != 0f || s.AssignedRole is not null || s.Y != only.BaselineY || s.BaselineY != s.Y || !(s.Width > 0f)
                    || !(s.Height > 0f) || !(s.FontSize > 0f) || string.IsNullOrWhiteSpace(s.Text) || !(s.X >= table.X0)
                    || !(s.X + s.Width <= table.X1) || !(s.Y > table.Y1) || (i > 0 && !(line[i - 1].X < s.X)))
                    return false;
            }
            var first = line[0];
            if (line.TrueForAll(static s => s.IsBold))
            {
                label ??= (first.Y, first.Height, first.FontSize);
                if (first.Y - table.Y1 > first.FontSize) return false;
                foreach (var s in line)
                {
                    int track = tracks.FindIndex(t => s.X >= t.Left && s.X + s.Width <= t.Right);
                    if ((s.Y, s.Height, s.FontSize) != label || s.IsItalic || s.IsMonospace || track < 0 || labelled[track]) return false;
                    labelled[track] = true;
                }
            }
            else
            {
                float right = line[^1].X + line[^1].Width;
                if (intro is not null || line.Exists(static s => s.IsBold) || !line[^1].Text.AsSpan().TrimEnd().EndsWith(":")
                    || tracks.Count(t => first.X < t.Right && right > t.Left) < 2)
                    return false;
                intro = first.Y;
            }
        }
        return label is { } l && intro > l.Y + l.Height && Array.TrueForAll(labelled, static x => x);
    }

    // ── Single glyphs ────────────────────────────────────────────────────────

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
    private static List<SegmentData>? PiecesOf(Run run, List<SegmentData> segments, bool wholeLine = false)
    {
        var pieces = new List<SegmentData>();
        foreach (var segment in segments)
        {
            var box = Box(segment);
            if (segment.Text.Length == 0 || box.Left >= run.Box.Right - Rounding || box.Right <= run.Box.Left + Rounding
                || box.Top >= run.Box.Bottom - Rounding || box.Bottom <= run.Box.Top + Rounding)
                continue;
            if (!Contains(run.Box, box) || !segment.IsUnrotated || segment.FontSize != run.FontSize || segment.IsBold != run.IsBold
                || MathF.Abs(segment.Y - run.Box.Y) > Rounding || segment.BaselineY != segment.Y
                || (wholeLine ? segment.AssignedRole is not null || segment.IsItalic || segment.IsMonospace : segment.Text.Any(char.IsWhiteSpace))
                || pieces.Count >= MaxRunSegments)
                return null;
            pieces.Add(segment);
        }
        if (pieces.Count == 0) return null;
        pieces.Sort(static (a, b) => a.X.CompareTo(b.X));
        if (wholeLine)
            for (int i = 1; i < pieces.Count; i++) if (pieces[i - 1].X >= pieces[i].X) return null;
        var union = pieces.Skip(1).Aggregate(Box(pieces[0]), static (all, s) => all.Union(Box(s)));
        string text = string.Concat(pieces.Select(static s => s.Text));
        return Contains(union, run.Box) && (wholeLine ? OneSpace(text) : text) == run.Text ? pieces : null;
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
