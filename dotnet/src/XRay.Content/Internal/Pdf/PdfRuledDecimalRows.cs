// Port of `restore_ruled_decimal_rows` (`xberg/src/pdf/native/table.rs`).
using System;
using System.Collections.Generic;
using System.Linq;
using XRay.Content.Internal.PdfOxide;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// Decimals of neighbouring ruled columns that were read as one word, `0.2160.338`, because hardly any space lies
/// between them. Where the glyphs of each column make up a decimal, and a rule is drawn between every two, each column
/// gets its own back.
/// </summary>
internal static class PdfRuledDecimalRows
{
    private const float Tolerance = 0.5f;

    /// <summary>Parts the joined decimals of a table, whose words are then noted in <see cref="RuledGrid.Moved"/>.</summary>
    public static void Restore(RuledGrid table, Func<List<OxTextChar>> glyphs, List<PdfPath> paths)
    {
        foreach (var row in table.Rows)
        {
            if (row.IsHeader) continue;
            int index = row.Cells.FindIndex(static c => IsJoined(c.Text) && IsJoined(PdfRuledTables.TextInReadingOrder(c)));
            if (index < 0) continue;
            int start = index, end = index + 1;
            while (start > 0 && row.Cells[start - 1].IsBlank) start--;
            while (end < row.Cells.Count && row.Cells[end].IsBlank) end++;
            var cells = row.Cells.GetRange(start, end - start);
            if (cells.Count < 2 || cells.Exists(static c => c.Colspan != 1 || c.Rowspan != 1 || c.IsHeader)
                || Split(cells, index - start, glyphs(), paths) is not { } words)
                continue;
            (table.Moved ??= new()).Add((cells[index - start].Spans[0], words.ConvertAll(static w => w.Text)));
            for (int i = 0; i < cells.Count; i++)
            {
                cells[i].Text = words[i].Text;
                cells[i].Spans = new List<TableSpan> { words[i] };
            }
        }
    }

    /// <summary>Whether a text is digits with two points or more.</summary>
    internal static bool IsJoined(string text)
    {
        var value = text.AsSpan().Trim();
        return value.Count('.') >= 2 && value.IndexOfAnyExcept("0123456789.") < 0;
    }

    /// <summary>The decimal of each cell, or null where the glyphs or the rules do not show one for every cell.</summary>
    internal static List<TableSpan>? Split(List<RuledCell> cells, int index, List<OxTextChar> glyphs, List<PdfPath> paths)
    {
        if (cells[index].Spans is not [var original] || cells.Exists(static c => c.Bbox is null)) return null;
        var groups = cells.ConvertAll(static _ => new List<OxTextChar>());
        foreach (var glyph in glyphs)
        {
            if (char.IsWhiteSpace(glyph.Char)) continue;
            for (int i = 0; i < cells.Count; i++)
                if (cells[i].Bbox is { } box && glyph.OriginX > box.X && glyph.OriginX < box.Right
                    && glyph.OriginY > box.Y && glyph.OriginY < box.Y + box.Height)
                    groups[i].Add(glyph);
        }
        if (groups[0].Count == 0) return null;
        var words = new List<TableSpan>(cells.Count);
        float baseline = 0f;
        OxTextChar? first = null, last = null;
        foreach (var group in groups)
        {
            group.Sort(static (a, b) => a.OriginX.CompareTo(b.OriginX));
            for (int i = 0; i < group.Count; i++)
            {
                if (first is null) (first, baseline) = (group[i], group[i].OriginY);
                if ((i > 0 && group[i - 1].OriginX >= group[i].OriginX) || group[i].RotationDegrees != 0f || group[i].Mcid != first.Mcid
                    || !(MathF.Abs(group[i].OriginY - baseline) <= Tolerance))
                    return null;
                last = group[i];
            }
            string text = string.Concat(group.Select(static g => g.Char));
            if (!PdfDecimalRoles.IsPlainDecimal(text)) return null;
            words.Add(new TableSpan
            {
                Text = text, FontSize = original.FontSize, IsBold = original.IsBold, Font = original.Font, IsMarked = original.IsMarked,
                Bbox = new PathRect(group[0].OriginX, original.Bbox.Y, group[^1].Bbox.Right - group[0].OriginX, original.Bbox.Height),
            });
        }
        string whole = original.Text.Trim();
        var box0 = original.Box;
        return (string.Concat(words.Select(static w => w.Text)) == whole || string.Join('.', words.Select(static w => w.Text)) == whole)
            && MathF.Abs(first!.OriginX - box0.X) <= Tolerance && MathF.Abs(last!.Bbox.Right - box0.Right) <= Tolerance
            && MathF.Abs(baseline - box0.Y) <= Tolerance && HasDividers(cells, paths, baseline)
                ? words : null;
    }

    /// <summary>Whether a vertical rule is drawn through the line between every two cells.</summary>
    private static bool HasDividers(List<RuledCell> cells, List<PdfPath> paths, float baseline)
    {
        for (int i = 1; i < cells.Count; i++)
        {
            float x = cells[i - 1].Bbox!.Value.Right;
            if (!(MathF.Abs(x - cells[i].Bbox!.Value.X) <= Tolerance)
                || !paths.Exists(p => p.Stroked && new RuledPath(p) is var rule && rule.IsVertical(Tolerance)
                    && MathF.Abs(rule.Drawn.Center.X - x) <= Tolerance && rule.Drawn.Y < baseline && baseline < rule.Drawn.Y + rule.Drawn.Height))
                return false;
        }
        return true;
    }
}
