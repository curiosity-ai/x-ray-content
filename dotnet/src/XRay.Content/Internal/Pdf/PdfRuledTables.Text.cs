// Tables whose columns only their text shows, between the horizontal rules that bound them. Port of
// `structure/spatial_table_detector.rs`: `detect_tables_from_spans`, `detect_tables_from_horizontal_rules`
// and `tables_from_leftover_rules`.
using System;
using System.Collections.Generic;
using System.Linq;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Layout;

namespace XRay.Content.Internal.Pdf;

/// <summary>A run of coordinates that make one column or one row.</summary>
internal sealed class TextBand
{
    public float Center, Low, High;
    public readonly List<int> Words = new();

    public TextBand(float at) { Center = Low = High = at; }

    public void Add(float at, int word)
    {
        Words.Add(word);
        Low = MathF.Min(Low, at);
        High = MathF.Max(High, at);
        float n = Words.Count;
        Center = Center * ((n - 1f) / n) + at / n;
    }
}

internal sealed partial class PdfRuledTables
{
    private const float MinRuleWidth = 100.0f;
    private const float RuleSnap = 4.0f;
    private const float RuleFamilyCoherence = 0.85f;
    private const int MinLatticeColumns = 5;

    /// <summary>`column_merge_threshold` of the two configurations.</summary>
    private float ColumnMergeThreshold => _config.MinTableColumns >= 3 ? 10.0f : 12.0f;

    // ── Rules no table took ──────────────────────────────────────────────────

    /// <summary>
    /// The tables of the rules that lie clear of every table found: one ruled above, below and under its header only
    /// is read beside a gridded one. A page none of whose tables is known goes to the tier without rules instead.
    /// </summary>
    private List<RuledGrid> LeftoverRules(List<RuledPath> lines, List<RuledGrid> found)
    {
        var none = new List<RuledGrid>();
        if (found.Count == 0 || found.Exists(static t => t.Bbox is null)) return none;
        bool Free(OxRect box) => !found.Exists(t => t.Bbox!.Value.Intersects(box));

        var free = new List<RuledPath>();
        foreach (var line in lines)
        {
            _work.Spend(found.Count);
            if (!Free(line.Drawn)) continue;
            // A box is a sign of columns, which the grid tiers have already looked for.
            if (line.IsRectangle && !line.IsHorizontal(LineAxisTol) && !line.IsVertical(LineAxisTol)) return none;
            free.Add(line);
        }
        if (free.Count < 2) return none;

        var tables = BetweenRules(free);
        tables.RemoveAll(t => !IsValidTable(t) || t.Bbox is not { } box || !Free(box));
        return tables;
    }

    private List<RuledGrid> BetweenRules(List<RuledPath> lines)
    {
        var h = ExtractEdges(lines).H;
        if (h.Count == 0 || lines.Exists(l => IsColumnRule(l, h))) return new List<RuledGrid>();
        SnapAndMerge(h);
        var tables = FromHorizontalRules(h);
        // A table with a rule between groups of its rows comes in one piece per group, about a row apart.
        tables = JoinFragments(tables, 2.0f, MathF.Max(MedianRowHeight(tables) * 1.5f, 3.0f));
        // Two rows are more often prose between two decorative rules.
        tables.RemoveAll(static t => t.Rows.Count < 3);
        return tables;
    }

    /// <summary>A vertical rule that crosses two horizontal ones, as a column's rule does and a tick or dash does not.</summary>
    private bool IsColumnRule(RuledPath path, List<Edge> h)
    {
        if (path.IsHorizontal(LineAxisTol) || !path.IsVertical(LineAxisTol)) return false;
        _work.Spend(h.Count);
        var at = path.Drawn;
        float low = float.PositiveInfinity, high = float.NegativeInfinity;
        foreach (var rule in h)
        {
            if (!(at.Top <= rule.Coord) || !(at.Bottom >= rule.Coord) || !(at.Right >= rule.Start) || !(at.Left <= rule.End)) continue;
            low = MathF.Min(low, rule.Coord);
            high = MathF.Max(high, rule.Coord);
        }
        return high - low > LineAxisTol;
    }

    private List<RuledGrid> FromHorizontalRules(List<Edge> edges)
    {
        var tables = new List<RuledGrid>();
        var wide = edges.FindAll(static e => e.End - e.Start >= MinRuleWidth);
        if (wide.Count < 2) return tables;

        foreach (var family in RuleFamilies(wide))
        {
            var ys = new List<float>();
            foreach (var e in family)
                if (!ys.Exists(y => MathF.Abs(e.Coord - y) <= RuleSnap)) ys.Add(e.Coord);
            OxSpanCompare.SortStable(ys, static (a, b) => OxSpanCompare.SafeFloatCmp(b, a));

            (float Left, float Right) Reach(float y)
            {
                float left = float.MaxValue, right = float.MinValue;
                foreach (var e in family)
                    if (MathF.Abs(e.Coord - y) <= RuleSnap) (left, right) = (MathF.Min(left, e.Start), MathF.Max(right, e.End));
                return (left, right);
            }

            // A band of one line is no table yet: it goes with the band under it.
            (float Top, float Bottom, float Left, float Right)? run = null;
            void Flush()
            {
                if (run is { } r && RuleBand(r.Top, r.Bottom, r.Left, r.Right) is { } words && FromText(words) is { } table)
                    tables.Add(table);
                run = null;
            }
            for (int i = 0; i + 1 < ys.Count; i++)
            {
                _work.Spend(family.Count * 2);
                var (above, below) = (Reach(ys[i]), Reach(ys[i + 1]));
                float left = MathF.Max(above.Left, below.Left), right = MathF.Min(above.Right, below.Right);
                if (right - left < MinRuleWidth || RuleBand(ys[i], ys[i + 1], left, right) is not { } band)
                {
                    Flush();
                    continue;
                }
                var joined = run is { } open
                    ? (open.Top, Bottom: ys[i + 1], MathF.Min(open.Left, left), MathF.Max(open.Right, right))
                    : (Top: ys[i], Bottom: ys[i + 1], left, right);
                if (IsOneTextLine(band))
                {
                    run = joined;
                    continue;
                }
                var before = run;
                run = null;
                var table = RuleBand(joined.Item1, joined.Item2, joined.Item3, joined.Item4) is { } all ? FromText(all) : null;
                if (table is null && before is not null)
                {
                    run = (joined.Item1, ys[i], joined.Item3, joined.Item4);
                    Flush();
                    table = FromText(band);
                }
                if (table is not null) tables.Add(table);
            }
            Flush();
        }
        return KeepTighter(tables);
    }

    /// <summary>
    /// Rules that share their extent and so may bound one table. The fraction bars of a page and a dashed frame around
    /// a table each stay apart from its rules.
    /// </summary>
    private List<List<Edge>> RuleFamilies(List<Edge> wide)
    {
        _work.Spend((long)wide.Count * wide.Count / 2);
        var sets = new RuledUnionFind(wide.Count);
        for (int i = 0; i < wide.Count; i++)
            for (int j = i + 1; j < wide.Count; j++)
            {
                Edge a = wide[i], b = wide[j];
                float overlap = MathF.Min(a.End, b.End) - MathF.Max(a.Start, b.Start);
                float union = MathF.Max(a.End, b.End) - MathF.Min(a.Start, b.Start);
                if (union > 0f && overlap / union >= RuleFamilyCoherence) sets.Union(i, j);
            }
        var families = sets.Groups().ConvertAll(g => g.ConvertAll(i => wide[i]));
        OxSpanCompare.SortStable(families, static (a, b) => OxSpanCompare.SafeFloatCmp(a[0].Coord, b[0].Coord));
        return families;
    }

    /// <summary>
    /// The words between two rules, or null where they are no table's: a third of the text runs past the rules, or
    /// most words are single characters, as in a spaced-out listing.
    /// </summary>
    private List<TableSpan>? RuleBand(float top, float bottom, float left, float right)
    {
        const float pad = 2.0f;
        _work.Spend(_spans.Count);
        var inside = new List<TableSpan>();
        float outsideWidth = 0f, insideWidth = 0f;
        for (int i = 0; i < _spans.Count; i++)
        {
            var at = _textCenters[i];
            if (at.Y > top + pad || at.Y < bottom - pad) continue;
            float width = MathF.Max((float)_spans[i].Bbox.Width, 0f);
            if (at.X >= left - pad && at.X <= right + pad)
            {
                insideWidth += width;
                inside.Add(_spans[i]);
            }
            else outsideWidth += width;
        }
        if (inside.Count == 0 || outsideWidth > (outsideWidth + insideWidth) * 0.3f) return null;

        int single = 0, letters = 0;
        foreach (var word in inside)
        {
            var text = word.Text.AsSpan().Trim();
            if (text.Length != 1 && !(text.Length == 2 && char.IsSurrogatePair(text[0], text[1]))) continue;
            single++;
            if (text.Length == 1 && char.IsLetter(text[0])) letters++;
        }
        return letters * 3 >= inside.Count || single * 2 >= inside.Count ? null : inside;
    }

    private static bool IsOneTextLine(List<TableSpan> words)
    {
        float height = 0f, low = float.MaxValue, high = float.MinValue;
        foreach (var word in words)
        {
            var box = word.Box;
            height = MathF.Max(height, box.Height);
            low = MathF.Min(low, box.Center.Y);
            high = MathF.Max(high, box.Center.Y);
        }
        return high - low <= height * 0.5f;
    }

    /// <summary>Two rule families may bracket the same rows; the looser reading holds the lines around the table too.</summary>
    private List<RuledGrid> KeepTighter(List<RuledGrid> tables)
    {
        _work.Spend((long)tables.Count * tables.Count / 2);
        var dropped = new bool[tables.Count];
        for (int i = 0; i < tables.Count; i++)
            for (int j = i + 1; j < tables.Count; j++)
            {
                if (dropped[i] || dropped[j] || tables[i].Bbox is not { } a || tables[j].Bbox is not { } b
                    || a.Intersection(b) is not { } shared)
                    continue;
                float first = a.Width * a.Height, second = b.Width * b.Height, least = MathF.Min(first, second);
                if (least > 0f && shared.Width * shared.Height / least > 0.5f) dropped[first >= second ? i : j] = true;
            }
        int at = 0;
        tables.RemoveAll(_ => dropped[at++]);
        return tables;
    }

    private static float MedianRowHeight(List<RuledGrid> tables)
    {
        var heights = new List<float>();
        foreach (var table in tables)
            if (table.Bbox is { Height: > 0f } box && table.Rows.Count > 0) heights.Add(box.Height / table.Rows.Count);
        if (heights.Count == 0) return 0f;
        OxSpanCompare.SortStable(heights, OxSpanCompare.SafeFloatCmp);
        return heights[heights.Count / 2];
    }

    /// <summary>`consolidate_adjacent_table_fragments_with_tol`: pieces of one width and column count, one under the other.</summary>
    internal static List<RuledGrid> JoinFragments(List<RuledGrid> tables, float acrossTolerance, float downTolerance)
    {
        if (tables.Count < 2) return tables;
        OxSpanCompare.SortStable(tables, static (a, b) => OxSpanCompare.SafeFloatCmp(
            b.Bbox?.Bottom ?? float.NegativeInfinity, a.Bbox?.Bottom ?? float.NegativeInfinity));
        var joined = new List<RuledGrid>();
        foreach (var table in tables)
        {
            if (joined.Count > 0 && joined[^1] is { Bbox: { } upper } last && table.Bbox is { } lower
                && last.ColCount == table.ColCount && table.ColCount > 0
                && !(MathF.Abs(upper.X - lower.X) > acrossTolerance) && !(MathF.Abs(upper.Width - lower.Width) > acrossTolerance)
                && upper.Y - lower.Bottom is var gap && !(gap > downTolerance) && !(-gap > MathF.Min(upper.Height, lower.Height) * 0.5f))
            {
                last.Bbox = upper.Union(lower);
                last.Rows.AddRange(table.Rows);
            }
            else joined.Add(table);
        }
        return joined;
    }

    // ── Columns from text (`detect_tables_from_spans`) ───────────────────────

    /// <summary>The one table the words line up as, or null where they read as prose or a list.</summary>
    private RuledGrid? FromText(List<TableSpan> words)
    {
        int least = Math.Max(_config.MinTableColumns, 2), most = _config.MaxTableColumns;
        var columns = TextColumns(words);
        if (columns.Count > most)
        {
            var recurring = RecurringColumns(words);
            if (recurring.Count >= least && recurring.Count < columns.Count) columns = recurring;
        }

        List<TextBand>? rows = null;
        if (columns.Count <= most && words.Count(static w => IsNumericCell(w.Text.Trim())) >= 10)
        {
            // Short numbers on a narrow pitch: the finer columns are taken where they still make a table.
            var lattice = RecurringColumns(words);
            if (lattice.Count > columns.Count && lattice.Count >= MinLatticeColumns && lattice.Count <= most && IsEvenlySpaced(lattice))
            {
                rows = TextRows(words);
                if (rows.Count >= 2 && Grid(words, lattice, rows) is { } fine
                    && IsValidTable(fine) && HoldsMoreThanWords(fine) && !ReadsAsParagraph(fine))
                    columns = lattice;
            }
        }
        if (columns.Count < least || columns.Count > most) return null;
        rows ??= TextRows(words);
        if (rows.Count < 2 || Grid(words, columns, rows) is not { } table || !IsTextTable(table)) return null;
        if (rows.Count < 3) return table;

        // A column only one or two rows fill is a word set apart inside a cell.
        var filled = CoveredColumns(words, columns, rows);
        if (filled.Count < least) return null;
        if (filled.Count == columns.Count) return table;
        return Grid(words, filled, rows) is { } cleaned && IsTextTable(cleaned) ? cleaned : null;
    }

    private RuledGrid? Grid(List<TableSpan> words, List<TextBand> columns, List<TextBand> rows)
    {
        _work.Spend((long)words.Count * (columns.Count + rows.Count));
        return PdfSpatialTables.TableOfBands(words, columns, rows, _config) is { } table ? FromCluster(table, words) : null;
    }

    private List<TextBand> TextColumns(List<TableSpan> words)
    {
        float tolerance = (float)_config.ColumnTolerance;
        var bands = Bands(words, static w => w.Box.Left, tolerance);

        // A dense table's pitch is under the fixed threshold, which would fuse its columns.
        float merge = ColumnMergeThreshold;
        if (bands.Count >= 3)
        {
            var gaps = new List<float>();
            for (int i = 1; i < bands.Count; i++)
                if (bands[i].Center - bands[i - 1].Center is > 0f and var gap) gaps.Add(gap);
            if (gaps.Count > 0)
            {
                OxSpanCompare.SortStable(gaps, OxSpanCompare.SafeFloatCmp);
                merge = MathF.Min(merge, gaps[gaps.Count / 2] * 0.6f);
            }
        }

        var merged = new List<TextBand>();
        foreach (var band in bands)
        {
            if (merged.Count == 0 || !(MathF.Abs(band.Center - merged[^1].Center) < merge || band.Low <= merged[^1].High))
            {
                merged.Add(band);
                continue;
            }
            var last = merged[^1];
            float total = (float)last.Words.Count + band.Words.Count;
            last.Center = last.Center * (last.Words.Count / total) + band.Center * (band.Words.Count / total);
            last.Low = MathF.Min(last.Low, band.Low);
            last.High = MathF.Max(last.High, band.High);
            last.Words.AddRange(band.Words);
        }
        OxSpanCompare.SortStable(merged, static (a, b) => OxSpanCompare.SafeFloatCmp(a.Center, b.Center));
        return merged;
    }

    private List<TextBand> TextRows(List<TableSpan> words)
    {
        var rows = Bands(words, static w => w.Box.Center.Y, (float)_config.RowTolerance);
        OxSpanCompare.SortStable(rows, static (a, b) => OxSpanCompare.SafeFloatCmp(b.Center, a.Center));
        return rows;
    }

    /// <summary>Coordinates gathered in ascending order, each into the first band whose running mean is near it.</summary>
    private List<TextBand> Bands(List<TableSpan> words, Func<TableSpan, float> at, float tolerance)
    {
        var order = new List<(float At, int Word)>(words.Count);
        for (int i = 0; i < words.Count; i++) order.Add((at(words[i]), i));
        OxSpanCompare.SortStable(order, static (a, b) => OxSpanCompare.SafeFloatCmp(a.At, b.At));
        var bands = new List<TextBand>();
        foreach (var (x, word) in order)
        {
            _work.Spend(bands.Count + 1);
            var band = bands.Find(b => MathF.Abs(x - b.Center) < tolerance);
            if (band is null) bands.Add(band = new TextBand(x));
            band.Add(x, word);
        }
        OxSpanCompare.SortStable(bands, static (a, b) => OxSpanCompare.SafeFloatCmp(a.Center, b.Center));
        return bands;
    }

    /// <summary>`detect_text_edge_columns`: the left and right edges at least three rows share.</summary>
    private List<TextBand> RecurringColumns(List<TableSpan> words)
    {
        float tolerance = (float)_config.ColumnTolerance;
        var rowCentres = new List<float>();
        var edges = new List<(float X, int Row)>(words.Count * 2);
        foreach (var word in words)
        {
            _work.Spend(rowCentres.Count + 1);
            float y = word.Box.Center.Y;
            int row = rowCentres.FindIndex(r => MathF.Abs(y - r) < (float)_config.RowTolerance);
            if (row < 0) { row = rowCentres.Count; rowCentres.Add(y); }
            edges.Add((word.Box.Left, row));
            edges.Add((word.Box.Right, row));
        }
        OxSpanCompare.SortStable(edges, static (a, b) => OxSpanCompare.SafeFloatCmp(a.X, b.X));

        var clusters = new List<TextBand>();
        foreach (var (x, row) in edges)
        {
            _work.Spend(clusters.Count + 1);
            var cluster = clusters.Find(c => MathF.Abs(x - c.Center) < tolerance);
            if (cluster is null) clusters.Add(cluster = new TextBand(x));
            cluster.Add(x, row);
        }
        var centres = new List<float>();
        foreach (var cluster in clusters)
            if (cluster.Words.Distinct().Skip(2).Any()) centres.Add(cluster.Center);
        OxSpanCompare.SortStable(centres, OxSpanCompare.SafeFloatCmp);

        var columns = new List<TextBand>();
        foreach (float x in centres)
        {
            if (columns.Count > 0 && MathF.Abs(x - columns[^1].Center) < tolerance)
                columns[^1] = new TextBand((columns[^1].Center + x) / 2f);
            else columns.Add(new TextBand(x));
        }
        if (columns.Count == 0) return columns;
        for (int i = 0; i < words.Count; i++)
        {
            _work.Spend(columns.Count);
            float x = words[i].Box.Left;
            var nearest = columns[PdfSpatialTables.NearestBand(columns, x)];
            nearest.Words.Add(i);
            nearest.Low = MathF.Min(nearest.Low, x);
            nearest.High = MathF.Max(nearest.High, x);
        }
        columns.RemoveAll(static c => c.Words.Count == 0);
        return columns;
    }

    /// <summary>`is_regular_lattice`: columns on one pitch, but for two gaps such as a label column's.</summary>
    private static bool IsEvenlySpaced(List<TextBand> columns)
    {
        var gaps = new List<float>(columns.Count - 1);
        for (int i = 1; i < columns.Count; i++) gaps.Add(columns[i].Center - columns[i - 1].Center);
        var sorted = new List<float>(gaps);
        OxSpanCompare.SortStable(sorted, OxSpanCompare.SafeFloatCmp);
        float median = sorted[sorted.Count / 2];
        return median > 0f && gaps.Count(g => g >= median * 0.6f && g <= median * 1.6f) + 2 >= gaps.Count;
    }

    /// <summary>`filter_columns_by_row_coverage`: the columns filled in three rows of five; all of them where fewer than two are.</summary>
    private List<TextBand> CoveredColumns(List<TableSpan> words, List<TextBand> columns, List<TextBand> rows)
    {
        int least = Math.Max((int)MathF.Ceiling(rows.Count * 0.6f), 2);
        var rowOf = new int[words.Count];
        for (int i = 0; i < words.Count; i++)
        {
            _work.Spend(rows.Count);
            float y = words[i].Box.Center.Y;
            rowOf[i] = rows.FindIndex(r => y <= r.High && y >= r.Low);
        }
        var kept = columns.FindAll(c => c.Words.Select(w => rowOf[w]).Where(static r => r >= 0).Distinct().Count() >= least);
        return kept.Count >= 2 ? kept : columns;
    }

    private static bool IsTextTable(RuledGrid table) => IsValidTable(table) && HoldsMoreThanWords(table)
        && !ReadsAsParagraph(table) && !table.AllCells.Any(static c => IsListItem(c.Text.AsSpan().Trim()) || HoldsCjkRun(c.Text));

    /// <summary>`passes_spatial_quality_gate`: five columns of single words are prose, unless most are numbers.</summary>
    private static bool HoldsMoreThanWords(RuledGrid table)
    {
        if (table.ColCount < 5) return true;
        int filled = 0, values = 0, words = 0;
        foreach (var cell in table.AllCells)
        {
            string text = cell.Text.Trim();
            if (text.Length == 0) continue;
            filled++;
            if (IsDataValue(text)) values++;
            if (!text.Any(char.IsWhiteSpace)) words++;
        }
        return filled == 0 || values * 2 >= filled || (float)words / filled <= 0.7f;
    }

    /// <summary>`looks_like_prose_paragraph`: a row holds the end of one sentence and the start of the next.</summary>
    internal static bool ReadsAsParagraph(RuledGrid table)
    {
        foreach (var row in table.Rows)
        {
            var texts = row.Cells.ConvertAll(static c => c.Text.Trim());
            texts.RemoveAll(static t => t.Length == 0);
            if (HoldsSentenceBreak(string.Join(' ', texts))) return true;
            if (texts.Count >= 2 && texts.Count(static t => char.IsLower(t[0])) * 2 > texts.Count) return true;
            // One letter to a line is a label drawn sideways.
            foreach (var cell in row.Cells)
            {
                if (!cell.Text.Contains('\n')) continue;
                var lines = cell.Text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length >= 3 && lines.Count(static l => l.Length == 1) * 2 > lines.Length) return true;
            }
        }
        return false;
    }

    private static bool HoldsSentenceBreak(string text)
    {
        for (int i = 1; i < text.Length; i++)
        {
            if (text[i] is '.' or '!' or '?' && i + 3 < text.Length
                && (char.IsAsciiLetterLower(text[i - 1]) || char.IsAsciiDigit(text[i - 1]))
                && text[i + 1] == ' ' && char.IsAsciiLetterUpper(text[i + 2]) && char.IsAsciiLetterLower(text[i + 3]))
                return true;
            if (text[i] is not ('\u0964' or '\u0965')) continue;
            var before = text.AsSpan(0, i).TrimEnd(' ');
            var after = text.AsSpan(i + 1).TrimStart(' ');
            // Danda: the letter before it may end in a vowel sign, which is alphabetic there.
            if (before.Length > 0 && after.Length > 0 && IsAlphabetic(after[0]) && (IsAlphabetic(before[^1]) || char.IsNumber(before[^1])))
                return true;
        }
        return false;
    }

    private static bool IsAlphabetic(char c) => char.IsLetter(c)
        || char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.SpacingCombiningMark
            or System.Globalization.UnicodeCategory.NonSpacingMark && c is not ('\u094D' or '\u093C');

    private static bool IsListItem(ReadOnlySpan<char> text) => text.Length > 0
        && (text[0] is '\u2022' or '\u2023' or '\u2043' or '\u2219' or '\u25AA' or '\u25CF' or '\u25E6' or '\u00B7' or '\u2024'
                or '\u27A2' or '\u27A4' or '\u25BA' or '\u25B6' or '\u25CB'
            || (text[0] == '*' && text.Length == 1));

    /// <summary>`looks_like_cjk_prose`: twelve ideographs in a row make a sentence, not a value.</summary>
    private static bool HoldsCjkRun(string text)
    {
        int run = 0;
        foreach (char c in text)
        {
            if (IsProseCjk(c)) { if (++run >= 12) return true; }
            else if (!char.IsWhiteSpace(c)) run = 0;
        }
        return false;
    }
}
