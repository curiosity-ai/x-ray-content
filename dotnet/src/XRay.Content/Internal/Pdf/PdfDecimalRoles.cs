// Ported from xberg-native-pdf `document/tables/tagged_decimal_roles.rs`.
using System;
using System.Collections.Generic;
using System.Linq;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Layout;
using XRay.Content.Internal.PdfOxide.Structure;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// Which rows of a ruled table with decimals under its first row are headers, where the structure tree says it.
/// Decimals alone do not tell version numbers from values, so only a declared table that is the same grid, cell by
/// cell, decides, and only when it is the only one.
/// </summary>
internal static class PdfDecimalRoles
{
    private const int MaxTables = 16;
    private const int MaxSpans = 4096;
    private const float GlyphBoxRounding = 0.01f;

    /// <summary>A declared table: each cell the one span under its mark, and whether it is a header.</summary>
    internal sealed record Witness(int Columns, List<List<(OxTextSpan Span, bool IsHeader)>> Rows, List<bool> HeadRows);

    /// <summary>The declared tables of a page that can settle a ruled one, or null for none.</summary>
    public static List<Witness>? Of(List<List<PdfTaggedTables.Row>>? declared, int pageIndex, List<OxTextSpan> spans)
    {
        if (declared is not { Count: > 0 and <= MaxTables } || spans.Count > MaxSpans) return null;
        // A mark that a form on the page uses again, or that covers several spans, does not name one word.
        Dictionary<int, OxTextSpan?>? marks = null;
        List<Witness>? result = null;
        foreach (var rows in declared)
        {
            if (rows.Count < 3) continue;
            if (marks is null)
            {
                marks = new();
                foreach (var span in spans)
                    if (span.Mcid is { } id)
                        marks[id] = !marks.ContainsKey(id) && span.McidScope is { } scope && scope.Equals(OxMcidScope.Page(pageIndex)) ? span : null;
            }
            if (Read(rows, pageIndex, marks) is { } witness) (result ??= new()).Add(witness);
        }
        return result;
    }

    private static Witness? Read(List<PdfTaggedTables.Row> rows, int pageIndex, Dictionary<int, OxTextSpan?> marks)
    {
        var read = new Witness(0, new(rows.Count), new(rows.Count));
        var claimed = new HashSet<int>();
        foreach (var (element, inHead) in rows)
        {
            var cells = new List<(OxTextSpan, bool)>();
            foreach (var child in element.Children)
            {
                if (child is not OxStructChild.Elem { Value: { Role: "TH" or "TD" } cell }) continue;
                if (OnlyMark(cell, 0) is not { } mark || mark.Page != pageIndex || !claimed.Add(mark.Mcid)
                    || marks.GetValueOrDefault(mark.Mcid) is not { } span)
                    return null;
                cells.Add((span, cell.Role == "TH"));
            }
            read.Rows.Add(cells);
            read.HeadRows.Add(inHead);
        }
        int columns = read.Rows[0].Count;
        if (!HasDecimalLeaves(read.Rows.Count, columns, read.Rows[1].Select(static c => c.Item1.Text))
            || !read.Rows[1].TrueForAll(static c => c.Item2))
            return null;
        for (int r = 2; r < read.Rows.Count; r++)
            if (read.HeadRows[r] || read.Rows[r].Exists(static c => c.Item2)) return null;
        return read with { Columns = columns };
    }

    /// <summary>The one marked content under an element, or null where it has none or several.</summary>
    private static OxStructChild.Mcr? OnlyMark(OxStructElem element, int depth)
    {
        if (depth > OxStructTree.MaxDepth) return null;
        OxStructChild.Mcr? only = null;
        foreach (var child in element.Children)
        {
            var mark = child is OxStructChild.Mcr own ? own
                : child is OxStructChild.Elem { Value: var nested } ? OnlyMark(nested, depth + 1) : null;
            if (mark is null || only is not null) return null;
            only = mark;
        }
        return only;
    }

    /// <summary>Takes the header roles of <paramref name="table"/> from the one declared table that is the same grid.</summary>
    public static void Retain(RuledGrid table, List<Witness> witnesses)
    {
        if (table.Rows.Count < 3 || !HasDecimalLeaves(table.Rows.Count, table.ColCount, table.Rows[1].Cells.Select(static c => c.Text)))
            return;
        Witness? match = null;
        foreach (var witness in witnesses)
        {
            if (!IsSameGrid(table, witness)) continue;
            if (match is not null) return;
            match = witness;
        }
        if (match is null) return;
        table.HasHeader = true;
        for (int r = 0; r < table.Rows.Count; r++)
        {
            table.Rows[r].IsHeader = match.HeadRows[r];
            for (int c = 0; c < table.Rows[r].Cells.Count; c++) table.Rows[r].Cells[c].IsHeader = match.Rows[r][c].IsHeader;
        }
    }

    private static bool IsSameGrid(RuledGrid table, Witness witness)
    {
        if (table.ColCount != witness.Columns || table.Rows.Count != witness.Rows.Count) return false;
        for (int r = 0; r < table.Rows.Count; r++)
        {
            var cells = table.Rows[r].Cells;
            if (cells.Count != witness.Rows[r].Count) return false;
            for (int c = 0; c < cells.Count; c++)
            {
                // A cell of several words is one span under its mark and several here: the reference refuses it too.
                if (cells[c] is not { Colspan: 1, Rowspan: 1, Spans: [var word] }) return false;
                var span = witness.Rows[r][c].Span;
                OxRect a = word.Box, b = span.Bbox;
                if (word.Text.Trim() != span.Text.Trim()
                    || !(MathF.Abs(a.X - b.X) <= GlyphBoxRounding && MathF.Abs(a.X + a.Width - b.X - b.Width) <= GlyphBoxRounding
                        && MathF.Abs(a.Y - b.Y) <= GlyphBoxRounding && MathF.Abs(a.Height - b.Height) <= GlyphBoxRounding))
                    return false;
            }
        }
        return true;
    }

    /// <summary>Whether more than half of the second of at least three rows are plain decimals.</summary>
    private static bool HasDecimalLeaves(int rows, int columns, IEnumerable<string> second) =>
        rows >= 3 && second.Count(IsPlainDecimal) > columns / 2;

    internal static bool IsPlainDecimal(string text)
    {
        var value = text.AsSpan().Trim();
        int dot = value.IndexOf('.');
        return dot > 0 && dot < value.Length - 1
            && !value[..dot].ContainsAnyExceptInRange('0', '9') && !value[(dot + 1)..].ContainsAnyExceptInRange('0', '9');
    }
}
