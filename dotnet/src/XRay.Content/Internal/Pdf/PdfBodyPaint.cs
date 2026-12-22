// Port of `document/tables/body_paint.rs`.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using XRay.Content.Core;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Content;
using XRay.Content.Internal.PdfOxide.Text;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// The rows of a table whose rules run only between its columns, so that the grid reads its whole body as one row.
/// Such a page draws each record as one text object followed by the pieces of the column rules beside it, and that
/// order gives the rows back, with the open first and last columns. The result stands only where it holds exactly the
/// words the grid had, and no other text lies on it.
/// </summary>
internal static class PdfBodyPaint
{
    private const float Tolerance = 0.3f;
    private const int MaxContentBytes = 128 * 1024;
    private const int MaxOperators = 8192;
    private const int MaxDividers = 15;
    private const int MaxAttempts = 32;
    /// <summary>The glyphs of one cell are compared with each other.</summary>
    private const int MaxCellGlyphs = 512;

    /// <summary>A stroked line, in the direction it was drawn.</summary>
    internal readonly record struct Rule(OxPoint Start, OxPoint End);

    /// <summary>A glyph and the number of the run it was shown in: the pen was moved between two runs.</summary>
    internal readonly record struct Glyph(OxTextChar Char, int Run);

    /// <summary>One thing the page paints: a text object, a single line, or (with neither) anything else.</summary>
    internal readonly record struct Paint(List<Glyph>? Text, Rule? Line);

    /// <summary>Whether a grid could be a table whose body collapsed: a row of labels over one row of stacked lines.</summary>
    public static bool MayBeCollapsed(RuledGrid table)
    {
        if (table.Rows.Count != 2 || table.ColCount < 2 || table.Bbox is null) return false;
        foreach (var row in table.Rows)
            if (row.Cells.Count != table.ColCount || row.Cells.Exists(static c => c.Colspan != 1 || c.Rowspan != 1)) return false;
        return table.Rows[1].Cells.TrueForAll(static c => LineCount(c.Text) >= 3);
    }

    private static int LineCount(string text)
    {
        int count = text.AsSpan().Count('\n');
        return text.Length == 0 || text[^1] == '\n' ? count : count + 1;
    }

    /// <summary>The table a collapsed grid was drawn as, or null where the paint does not show it (`replace_collapsed`).</summary>
    public static RuledGrid? ReplaceCollapsed(PdfDocument doc, int page, TableDetectionConfig config, RuledGrid ordinary) =>
        MayBeCollapsed(ordinary) && ReadPage(doc, page) is { } events ? Replacement(events, config, ordinary) : null;

    // ── What the page paints ─────────────────────────────────────────────────

    internal static List<Paint>? ReadPage(PdfDocument doc, int page)
    {
        if (page < 0 || page >= doc.Pages.Count || OxCharXOffsets.GetPageRotation(doc, page) != 0) return null;
        byte[] content = doc.GetPageContent(page);
        if (content.Length > MaxContentBytes || doc.Pages[page].Get("Resources") is not { } resources) return null;
        var operators = OxContentParser.ParseContentStream(content);
        if (operators.Count > MaxOperators || !HasOnlyPlainStates(doc, resources, operators)) return null;
        return OxPageExtractor.NewGlyphExtractor(doc, page, resources) is { } extractor ? Events(operators, extractor) : null;
    }

    /// <summary>Whether no graphics state the page uses can change what is seen: only overprint and rendering hints.</summary>
    private static bool HasOnlyPlainStates(PdfDocument doc, PdfObject resources, List<OxOperator> operators)
    {
        PdfDict? states = null;
        HashSet<string>? passed = null;
        foreach (var op in operators)
        {
            if (op is not OxOperator.SetExtGState { DictName: var name } || passed?.Contains(name) == true) continue;
            states ??= doc.Resolve(doc.Resolve(resources).AsDict()?.Get("ExtGState")).AsDict();
            if (doc.Resolve(states?.Get(name)).AsDict() is not { } state) return false;
            foreach (string key in state.Map.Keys)
                if (key is not ("Type" or "BG2" or "OP" or "op" or "OPM" or "SA" or "SM" or "UCR2")) return false;
            (passed ??= new HashSet<string>()).Add(name);
        }
        return true;
    }

    /// <summary>
    /// The text objects and lines of a page in the order they are painted; null where an image, a form, a clip or a
    /// text render mode could hide or replace a part of them.
    /// </summary>
    internal static List<Paint>? Events(List<OxOperator> operators, OxTextExtractor extractor)
    {
        var events = new List<Paint>();
        var saved = new Stack<OxMatrix>();
        var ctm = OxMatrix.Identity;
        var path = new List<OxPoint>();
        var restarts = new List<int>();
        bool inText = false;
        extractor.TakeChars();
        foreach (var op in operators)
        {
            switch (op)
            {
                case OxOperator.BeginText when !inText: inText = true; break;
                case OxOperator.EndText when inText:
                    events.Add(new Paint(InRuns(extractor.TakeChars(), restarts), null));
                    restarts.Clear();
                    inText = false;
                    break;
                case OxOperator.BeginText or OxOperator.EndText or OxOperator.Do or OxOperator.InlineImage or OxOperator.Tr
                    or OxOperator.ClipNonZero or OxOperator.ClipEvenOdd or OxOperator.BeginMarkedContentDict:
                    return null;
                case OxOperator.SaveState: saved.Push(ctm); break;
                case OxOperator.RestoreState:
                    if (!saved.TryPop(out ctm)) return null;
                    break;
                case OxOperator.Cm m: ctm = new OxMatrix(m.A, m.B, m.C, m.D, m.E, m.F).Multiply(ctm); break;
                case OxOperator.MoveTo m: path.Add(ctm.TransformPoint(m.X, m.Y)); break;
                case OxOperator.LineTo l: path.Add(ctm.TransformPoint(l.X, l.Y)); break;
                case OxOperator.Stroke:
                    events.Add(new Paint(null, path.Count == 2 ? new Rule(path[0], path[1]) : null));
                    path.Clear();
                    break;
                case OxOperator.EndPath: path.Clear(); break;
                case OxOperator.Tf or OxOperator.Tm or OxOperator.Td or OxOperator.TD or OxOperator.Tj or OxOperator.TJ or OxOperator.Tw
                    or OxOperator.Tc or OxOperator.TL or OxOperator.TStar or OxOperator.Quote or OxOperator.DoubleQuote or OxOperator.Ts
                    or OxOperator.Tz or OxOperator.SetLineWidth or OxOperator.SetExtGState:
                    break;
                default:
                    events.Add(default);
                    path.Clear();
                    break;
            }
            if (inText && op is OxOperator.Tm or OxOperator.Td or OxOperator.TD or OxOperator.TStar or OxOperator.Quote
                or OxOperator.DoubleQuote or OxOperator.Ts or OxOperator.Cm or OxOperator.RestoreState)
                restarts.Add(extractor.CharCount());
            extractor.PaintRestarts = inText ? restarts : null;
            extractor.ExecuteOperatorPublic(op);
        }
        return !inText && saved.Count == 0 ? events : null;
    }

    private static List<Glyph> InRuns(List<OxTextChar> chars, List<int> restarts)
    {
        var glyphs = new List<Glyph>(chars.Count);
        int run = 0;
        for (int i = 0; i < chars.Count; i++)
        {
            while (run < restarts.Count && restarts[run] <= i) run++;
            glyphs.Add(new Glyph(chars[i], run));
        }
        return glyphs;
    }

    // ── The table in it ──────────────────────────────────────────────────────

    internal static RuledGrid? Replacement(List<Paint> events, TableDetectionConfig config, RuledGrid ordinary)
    {
        if (LocateBody(events) is not var (body, start) || !Fits(body, config) || body.ColCount != ordinary.ColCount + 2
            || RecoverHeader(events, start, body) is not var (header, top) || ordinary.Bbox is not { } box)
            return null;
        var bounds = body.Bbox!.Value;
        if (!Near(box.Left, bounds.Left) || !Near(box.Right, bounds.Right) || !Near(box.Top, bounds.Top) || !Near(box.Bottom, top)
            || !HeaderMatches(ordinary.Rows[0], header) || !BodyMatches(ordinary.Rows[1], body))
            return null;
        body.Rows.Insert(0, header);
        body.HasHeader = true;
        body.Bbox = box;
        return body;
    }

    private static bool Fits(RuledGrid table, TableDetectionConfig config) =>
        table.ColCount >= config.MinTableColumns && table.ColCount <= config.MaxTableColumns
        && table.Rows.Count * table.ColCount >= config.MinTableCells;

    private static bool Near(float a, float b) => MathF.Abs(a - b) <= Tolerance;

    private static string Compact(string text) => string.Concat(text.Where(static c => !char.IsWhiteSpace(c)));

    private static bool HeaderMatches(RuledRow ordinary, RuledRow recovered)
    {
        for (int i = 0; i < ordinary.Cells.Count; i++)
            if (Compact(ordinary.Cells[i].Text) != Compact(recovered.Cells[i + 1].Text)) return false;
        return true;
    }

    /// <summary>Whether each stacked line of a collapsed cell is the cell of its row, no line left over.</summary>
    private static bool BodyMatches(RuledRow ordinary, RuledGrid recovered)
    {
        for (int column = 0; column < ordinary.Cells.Count; column++)
        {
            var old = ordinary.Cells[column];
            if (old.Spans.Count == 0)
            {
                string[] lines = old.Text.TrimEnd('\n').Split('\n');
                if (lines.Length != recovered.Rows.Count) return false;
                for (int r = 0; r < lines.Length; r++)
                    if (Compact(lines[r]) != Compact(recovered.Rows[r].Cells[column + 1].Text)) return false;
                continue;
            }
            var remaining = new List<TableSpan>(old.Spans);
            foreach (var row in recovered.Rows)
            {
                var bounds = row.Cells[column + 1].Bbox!.Value;
                bool InRow(TableSpan s) => s.Box.Center.Y >= bounds.Top - Tolerance && s.Box.Center.Y <= bounds.Bottom + Tolerance;
                string text = string.Concat(remaining.Where(InRow).OrderBy(static s => s.Box.X).Select(static s => s.Text));
                remaining.RemoveAll(InRow);
                if (Compact(text) != Compact(row.Cells[column + 1].Text)) return false;
            }
            if (remaining.Count > 0) return false;
        }
        return true;
    }

    private static bool IsVertical(Rule rule) => Near(rule.Start.X, rule.End.X) && rule.End.Y - rule.Start.Y > Tolerance;

    private static bool Spans(Rule rule, OxRect bounds) =>
        Near(rule.Start.Y, rule.End.Y) && Near(rule.Start.X, bounds.Left) && Near(rule.End.X, bounds.Right);

    /// <summary>The page's one body: rows that each follow the last, closed above and below by a rule as wide as the table.</summary>
    internal static (RuledGrid Body, int Start)? LocateBody(List<Paint> events)
    {
        (RuledGrid Body, int Start)? found = null;
        int skip = 0, attempts = 0;
        for (int i = 0; i + 1 < events.Count; i++)
        {
            if (i < skip || events[i].Text is null || events[i + 1].Line is not { } next || !IsVertical(next)) continue;
            if (++attempts > MaxAttempts) return null;
            Cancel.ThrowIfRequested();
            if (BodyAt(events, i) is not { } table) continue;
            var bounds = table.Bbox!.Value;
            int before = i - 1;
            while (before >= 0 && events[before].Line is { } rule && IsVertical(rule)) before--;
            if (before < 0 || events[before].Line is not { } above || !Spans(above, bounds) || !Near(above.Start.Y, bounds.Bottom)) continue;
            if (found is not null) return null;
            skip = i + table.Rows.Count * table.ColCount;
            found = (table, i);
        }
        return found;
    }

    /// <summary>The places of the column rules drawn from an event on.</summary>
    private static List<float>? Axes(List<Paint> events, int at)
    {
        var axes = new List<float>();
        for (int i = at; i < events.Count && axes.Count <= MaxDividers && events[i].Line is { } rule && IsVertical(rule); i++)
            axes.Add(rule.Start.X);
        if (axes.Count is < 2 or > MaxDividers) return null;
        for (int i = 1; i < axes.Count; i++)
            if (!(axes[i] - axes[i - 1] > Tolerance)) return null;
        return axes;
    }

    /// <summary>The height of a row whose column rules are drawn next, all from one line to another.</summary>
    private static (float Low, float High)? DividerBand(List<Paint> events, int at, List<float> axes)
    {
        if (at + axes.Count > events.Count || events[at].Line is not { } first) return null;
        for (int i = 0; i < axes.Count; i++)
            if (events[at + i].Line is not { } rule || !IsVertical(rule) || !Near(rule.Start.X, axes[i])
                || !Near(rule.Start.Y, first.Start.Y) || !Near(rule.End.Y, first.End.Y))
                return null;
        return (first.Start.Y, first.End.Y);
    }

    private static RuledGrid? BodyAt(List<Paint> events, int start)
    {
        if (Axes(events, start + 1) is not { } axes) return null;
        var rows = new List<RuledRow>();
        float top = 0f, bottom = 0f;
        int at = start;
        for (; at < events.Count && events[at].Text is { } text && DividerBand(events, at + 1, axes) is var (low, high); at += axes.Count + 1)
        {
            if ((rows.Count > 0 && !Near(bottom, high)) || RowFrom(text, axes, low, high) is not { } row) return null;
            if (rows.Count == 0) top = high;
            bottom = low;
            rows.Add(row);
        }
        if (rows.Count < 3 || at >= events.Count || events[at].Line is not { } end || !Near(end.Start.Y, end.End.Y)
            || !(end.Start.X < axes[0]) || !(end.End.X > axes[^1]) || !(end.Start.Y < bottom) || bottom - end.Start.Y > 5f
            || DividerBand(events, at + 1, axes) is not var (closeLow, closeHigh)
            || !Near(closeLow, end.Start.Y) || !Near(closeHigh, bottom))
            return null;
        var bounds = new OxRect(end.Start.X, end.Start.Y, end.End.X - end.Start.X, top - end.Start.Y);
        foreach (var row in rows)
            foreach (var cell in row.Cells)
                if (cell.Bbox is not { } box || box.Left < bounds.Left - Tolerance || box.Right > bounds.Right + 3f) return null;

        var boundaries = new double[axes.Count + 2];
        boundaries[0] = bounds.Left;
        for (int i = 0; i < axes.Count; i++) boundaries[i + 1] = axes[i];
        boundaries[^1] = bounds.Right;
        return new RuledGrid { Rows = rows, ColCount = axes.Count + 1, Bbox = bounds, ColumnBoundaries = boundaries };
    }

    /// <summary>
    /// The labels, drawn before the body as one text object, two rules and the column rules between them, and the top of
    /// the table. Null where any other text is shown on the table.
    /// </summary>
    private static (RuledRow Header, float Top)? RecoverHeader(List<Paint> events, int start, RuledGrid body)
    {
        int first = start - (body.ColCount + 2);
        var bounds = body.Bbox!.Value;
        if (first < 0 || events[first].Text is not { } labels || events[first + 1].Line is not { } top || events[first + 2].Line is not { } bottom
            || !Spans(top, bounds) || !Spans(bottom, bounds) || !Near(bottom.Start.Y, bounds.Bottom) || !(top.Start.Y > bottom.Start.Y)
            || Axes(events, start + 1) is not { } axes || DividerBand(events, first + 3, axes) is not var (low, high)
            || !Near(low, bottom.Start.Y) || !Near(high, top.Start.Y))
            return null;
        int bodyEnd = start + body.Rows.Count * body.ColCount;
        for (int i = 0; i < events.Count; i++)
        {
            if (i == first || (i >= start && i < bodyEnd) || events[i].Text is not { } other) continue;
            foreach (var (glyph, _) in other)
                if (!char.IsWhiteSpace(glyph.Char) && glyph.OriginX >= bounds.Left && glyph.OriginX <= bounds.Right
                    && glyph.OriginY >= bounds.Top && glyph.OriginY < top.Start.Y)
                    return null;
        }
        var inHeader = labels.FindAll(g => g.Char.OriginY >= bottom.Start.Y && g.Char.OriginY < top.Start.Y);
        if (RowFrom(inHeader, axes, bottom.Start.Y, top.Start.Y) is not { } header) return null;
        header.MarkHeader();
        return (header, top.Start.Y);
    }

    /// <summary>A row out of the glyphs of a text object; null unless every column has a cell and each cell holds together.</summary>
    internal static RuledRow? RowFrom(List<Glyph> glyphs, List<float> axes, float low, float high)
    {
        var columns = new List<Glyph>[axes.Count + 1];
        for (int i = 0; i < columns.Length; i++) columns[i] = new List<Glyph>();
        foreach (var glyph in glyphs)
        {
            var c = glyph.Char;
            if (char.IsWhiteSpace(c.Char)) continue;
            if (c.RotationDegrees != 0f || !float.IsFinite(c.OriginX) || !(c.OriginY >= low - Tolerance && c.OriginY < high)) return null;
            int column = 0;
            while (column < axes.Count && axes[column] <= c.OriginX) column++;
            if (columns[column].Count >= MaxCellGlyphs) return null;
            columns[column].Add(glyph);
        }
        var row = new RuledRow(false);
        foreach (var cell in columns)
        {
            if (cell.Count == 0 || IsDisconnected(cell)) return null;
            var first = cell[0].Char;
            var box = first.Bbox;
            var text = new StringBuilder();
            OxTextChar? previous = null;
            foreach (var (c, _) in cell)
            {
                if (previous is { } p && (MathF.Abs(p.OriginY - c.OriginY) > 0.5f || c.OriginX - p.Bbox.Right > c.FontSize * 0.15f)) text.Append(' ');
                text.Append(c.Char);
                box = box.Union(c.Bbox);
                previous = c;
            }
            row.Cells.Add(new RuledCell(text.ToString(), false)
            {
                Bbox = box,
                Spans =
                {
                    new TableSpan
                    {
                        Text = text.ToString(), Bbox = new PathRect(box.X, box.Y, box.Width, box.Height), FontSize = first.FontSize, Font = first.FontName,
                    },
                },
            });
        }
        return row;
    }

    /// <summary>
    /// Whether a glyph of a cell stands apart from the rest, as a callout set beside the table's text does. A glyph on a
    /// baseline of its own has to follow in the same run or touch the cell's first line.
    /// </summary>
    private static bool IsDisconnected(List<Glyph> glyphs)
    {
        for (int i = 1; i < glyphs.Count; i++)
        {
            var glyph = glyphs[i].Char;
            int at = i - 1;
            while (at >= 0 && !(MathF.Abs(glyphs[at].Char.OriginY - glyph.OriginY) <= 0.5f)) at--;
            if (at < 0)
            {
                if (!TouchesFirstLine(glyphs, i)) return true;
                continue;
            }
            var prior = glyphs[at].Char;
            float em = MathF.Max(glyph.FontSize, prior.FontSize);
            if (MathF.Abs(glyph.OriginY - glyphs[0].Char.OriginY) > 0.5f)
            {
                bool follows = glyphs[i].Run == glyphs[at].Run && MathF.Abs(glyph.OriginX - (prior.OriginX + prior.RenderedAdvance)) <= 0.5f * em;
                if (!follows && !TouchesFirstLine(glyphs, i)) return true;
                continue;
            }
            // Glyphs drawn between the two bridge a gap only where they carry the run on.
            float allowance = em * 1.5f, end = prior.Bbox.Right;
            for (int b = at + 1; b < i; b++)
                if (glyphs[b].Char.OriginX >= prior.OriginX && glyphs[b].Char.OriginX <= end + allowance)
                    end = MathF.Max(end, glyphs[b].Char.Bbox.Right);
            if (glyph.OriginX - end > allowance || glyph.OriginX - prior.Bbox.Right < -glyph.FontSize) return true;
        }
        return false;
    }

    /// <summary>Whether a raised or lowered glyph is set against one on the cell's first baseline.</summary>
    private static bool TouchesFirstLine(List<Glyph> glyphs, int index)
    {
        var glyph = glyphs[index].Char;
        for (int i = index - 1; i >= 0; i--)
        {
            var prior = glyphs[i].Char;
            if (MathF.Abs(prior.OriginY - glyphs[0].Char.OriginY) > 0.5f) continue;
            float em = MathF.Max(glyph.FontSize, prior.FontSize);
            float gap = MathF.Max(glyph.OriginX - prior.Bbox.Right, prior.OriginX - glyph.Bbox.Right), rise = prior.OriginY - glyph.OriginY;
            if (MathF.Abs(rise) <= (rise > 0f && glyph.FontSize == prior.FontSize ? 2f : 1.5f) * em && gap <= 1.5f * em) return true;
        }
        return false;
    }
}
