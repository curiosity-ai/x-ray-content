using System.Globalization;
using System.Text;
using XRay.Content.Types;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// What a table prints, so that the page's own copy of it is taken out of the text and nothing
/// else is: a run inside a table's box that no cell carries stays in the text.
/// Ported from <c>TableCoverage</c> and <c>filter_segments_by_table_bboxes</c>
/// (<c>xberg/src/pdf/structure/pipeline/tables.rs</c>).
/// </summary>
internal sealed partial class PdfTableCoverage
{
    /// <summary>A shorter run occurs in cells by accident, so it must be whole words of one.</summary>
    private const int MinCrossCellRunGlyphs = 8;
    private const float SameLineEm = 0.3f;
    private const float TouchEm = 0.1f;
    private const float MaxKernOverlapEm = 0.3f;

    /// <summary>
    /// Characters of row text one page may search for runs that cross cells. Past it a run is kept,
    /// which repeats text rather than losing it.
    /// </summary>
    private const long MaxSearchedCharacters = 200_000_000;

    private readonly record struct TextRun(string Separator, string Run);

    private readonly BoundingBox _box;
    private readonly List<string> _rows = new();
    private readonly List<HashSet<string>> _rowWords = new();
    private readonly Dictionary<string, List<int>> _wordRows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _wordCounts = new(StringComparer.Ordinal);
    private readonly List<List<TextRun>> _cellRuns = new();
    private readonly List<(int Start, int End)> _rowCells = new();
    private readonly List<int> _cellRow = new();
    private readonly Dictionary<string, List<(int Cell, int Position)>> _runIndex = new(StringComparer.Ordinal);
    private long _rowCharacters;

    private PdfTableCoverage(BoundingBox box, IEnumerable<IReadOnlyList<string>> rows)
    {
        _box = box;
        foreach (var row in rows)
        {
            int first = _cellRuns.Count, index = _rows.Count;
            var words = new HashSet<string>(StringComparer.Ordinal);
            var text = new StringBuilder();
            foreach (string cell in row)
            {
                Normalize(cell, text);
                foreach (string word in Words(cell))
                {
                    _wordCounts[word] = _wordCounts.GetValueOrDefault(word) + 1;
                    if (words.Add(word)) Listed(_wordRows, word).Add(index);
                }
                var runs = Runs(cell);
                if (runs.Count == 0) continue;
                for (int i = 0; i < runs.Count; i++) Listed(_runIndex, runs[i].Run).Add((_cellRuns.Count, i));
                _cellRuns.Add(runs);
                _cellRow.Add(index);
            }
            foreach (string word in words)
            {
                var glyphRows = Listed(_glyphRows, Normalize(word));
                if (glyphRows.Count == 0 || glyphRows[^1] != index) glyphRows.Add(index);
            }
            _grid.Add(row.Select(cell => AsciiRuns(Runs(cell))).ToList());
            _rows.Add(text.ToString());
            _rowWords.Add(words);
            _rowCells.Add((first, _cellRuns.Count));
            _rowCharacters += text.Length;
        }
    }

    public static List<PdfTableCoverage> Of(IEnumerable<Table> tables) =>
        tables.Where(t => t.BoundingBox is not null).Select(t => new PdfTableCoverage(t.BoundingBox!, RowsOf(t))).ToList();

    /// <summary>A table's rows, read from its markdown when it carries no cells.</summary>
    public static IEnumerable<IReadOnlyList<string>> RowsOf(Table table) =>
        table.Cells.Any(row => row.Count > 0)
            ? table.Cells
            : table.Markdown.Split('\n').Select(line => (IReadOnlyList<string>)line.Split('|'));

    private static List<T> Listed<T>(Dictionary<string, List<T>> index, string key)
    {
        if (!index.TryGetValue(key, out var list)) index[key] = list = new();
        return list;
    }

    /// <summary>The runs of a page that no table carries.</summary>
    public static List<SegmentData> Uncarried(List<SegmentData> segments, List<PdfTableCoverage> tables)
    {
        if (tables.Count == 0) return segments;
        long budget = MaxSearchedCharacters;
        var carried = new bool[segments.Count];
        MarkSplitNumbers(segments, tables, carried, ref budget);
        MarkSplitWords(segments, tables, carried, ref budget);
        MarkCarriedWherePrinted(segments, tables, carried, ref budget);
        return segments.Where((_, i) => !carried[i]).ToList();
    }

    private static void MarkCarriedWherePrinted(
        List<SegmentData> segments, List<PdfTableCoverage> tables, bool[] carried, ref long budget)
    {
        var printed = new bool[segments.Count];
        int[] byBaseline = Enumerable.Range(0, segments.Count).OrderBy(i => segments[i].BaselineY).ToArray();
        float[] baselines = byBaseline.Select(i => segments[i].BaselineY).ToArray();
        float reach = segments.Aggregate(1f, (max, s) => Math.Max(max, s.FontSize)) * SameLineEm;
        foreach (var table in tables)
        {
            var unplaced = new List<(int Index, List<string> Words)>();
            var taken = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < segments.Count; i++)
            {
                Cancel.Every(i, 0xFF);
                var segment = segments[i];
                if (printed[i] || !table.CoversAndCarries(segment, ref budget)) continue;
                string text = segment.Text.Trim();
                var words = Words(text).ToList();
                bool placeable = segment.IsUnrotated && words.Count > 0 && !PdfMathSentinels.In(text)
                    && Normalize(text).Length < MinCrossCellRunGlyphs && words.All(table._wordCounts.ContainsKey);
                bool? placed = placeable ? table.RowPlaces(words, Runs(text), Beside(i, table, words)) : null;
                if (placed == false) { unplaced.Add((i, words)); continue; }
                // Only a copy printed in its row is known to be a cell's print; a lone one may be a
                // stray, which must not use up the cell a misplaced copy of the body stands for.
                if (placed == true)
                    foreach (string word in words) taken[word] = taken.GetValueOrDefault(word) + 1;
                printed[i] = true;
            }
            foreach (var (i, words) in unplaced)
                printed[i] = words.All(w => taken.GetValueOrDefault(w) < table._wordCounts.GetValueOrDefault(w));
        }
        for (int i = 0; i < carried.Length; i++) carried[i] |= printed[i];

        HashSet<string> Beside(int index, PdfTableCoverage table, List<string> own)
        {
            var segment = segments[index];
            var words = new HashSet<string>(StringComparer.Ordinal);
            int start = Array.BinarySearch(baselines, segment.BaselineY - reach);
            if (start < 0) start = ~start;
            while (start > 0 && baselines[start - 1] >= segment.BaselineY - reach) start--;
            // A row's neighbours are enough to place a run; the cap keeps a page of one line linear.
            for (int at = start, seen = 0; at < baselines.Length && baselines[at] <= segment.BaselineY + reach && seen < 512; at++)
            {
                int other = byBaseline[at];
                var neighbour = segments[other];
                if (other == index || !neighbour.IsUnrotated
                    || Math.Abs(neighbour.BaselineY - segment.BaselineY)
                        > Math.Max(Math.Max(neighbour.FontSize, segment.FontSize), 1f) * SameLineEm
                    || !table.Covers(neighbour))
                    continue;
                seen++;
                foreach (string word in Words(neighbour.Text)) if (!own.Contains(word)) words.Add(word);
            }
            return words;
        }
    }

    /// <summary>A word drawn in two touching runs is carried when the grid holds it whole.</summary>
    private static void MarkSplitWords(
        List<SegmentData> segments, List<PdfTableCoverage> tables, bool[] carried, ref long budget)
    {
        for (int i = 0; i + 1 < segments.Count; i++)
        {
            SegmentData left = segments[i], right = segments[i + 1];
            if (left.Text.Length == 0 || right.Text.Length == 0
                || !char.IsLetter(left.Text[^1]) || !char.IsLetter(right.Text[0])
                || right.Text.Trim().Any(char.IsWhiteSpace) || !left.IsUnrotated || !right.IsUnrotated) continue;
            float size = Math.Max(Math.Max(left.FontSize, right.FontSize), 1f), gap = right.X - (left.X + left.Width);
            if (Math.Abs(left.BaselineY - right.BaselineY) > size * TouchEm
                || gap < -size * MaxKernOverlapEm || gap > size * TouchEm) continue;
            var joined = left.Clone();
            joined.Text = left.Text + right.Text;
            joined.Width = right.X + right.Width - left.X;
            foreach (var table in tables)
                if (table.CoversAndCarries(joined, ref budget)) { carried[i] = carried[i + 1] = true; break; }
        }
    }

    /// <summary>A number whose decimal point is a run of its own.</summary>
    private static void MarkSplitNumbers(
        List<SegmentData> segments, List<PdfTableCoverage> tables, bool[] carried, ref long budget)
    {
        for (int i = 0; i + 2 < segments.Count; i++)
        {
            SegmentData whole = segments[i], point = segments[i + 1], fraction = segments[i + 2];
            if (point.Text.Trim() is not ("." or ",") || !whole.IsUnrotated || !point.IsUnrotated || !fraction.IsUnrotated)
                continue;
            string left = whole.Text.Trim(), right = fraction.Text.Trim();
            float size = Math.Max(Math.Max(whole.FontSize, fraction.FontSize), 1f), touch = size * TouchEm;
            if (left.Length == 0 || right.Length == 0 || !char.IsAsciiDigit(left[^1]) || !char.IsAsciiDigit(right[0])
                || left.Any(char.IsWhiteSpace) || right.Any(char.IsWhiteSpace)
                || Math.Abs(whole.BaselineY - fraction.BaselineY) > touch
                || point.Y + point.Height < whole.Y - touch || point.Y > whole.Y + whole.Height + touch
                || Math.Abs(point.X - (whole.X + whole.Width)) > touch
                || Math.Abs(fraction.X - (point.X + point.Width)) > touch) continue;
            var joined = whole.Clone();
            joined.Text = left + point.Text.Trim() + right;
            joined.Width = fraction.X + fraction.Width - whole.X;
            foreach (var table in tables)
                if (table.CoversAndCarries(joined, ref budget))
                {
                    carried[i] = carried[i + 1] = carried[i + 2] = true;
                    break;
                }
        }
    }

    /// <summary>The share of a run's box that lies in <paramref name="box"/>.</summary>
    public static float CoveredFraction(SegmentData segment, BoundingBox box)
    {
        if (!(segment.Height > 0f)) return 0f;
        var (left, bottom, right, top) = segment.PageRect();
        float height = (Math.Min(top, (float)box.Y1) - Math.Max(bottom, (float)box.Y0)) / (top - bottom);
        if (segment.Width == 0f && segment.IsUnrotated)
            return segment.X >= (float)box.X0 && segment.X <= (float)box.X1 ? height : 0f;
        float from = Math.Max(left, (float)box.X0), to = Math.Min(right, (float)box.X1);
        return segment.Width <= 0f || from >= to ? 0f : (to - from) / (right - left) * height;
    }

    private bool Covers(SegmentData segment) =>
        !string.IsNullOrWhiteSpace(segment.Text) && CoveredFraction(segment, _box) >= 0.5f;

    private bool CoversAndCarries(SegmentData segment, ref long budget)
    {
        if (!Covers(segment)) return false;
        if (PdfMathSentinels.In(segment.Text)) return CarriesFormula(segment.Text.Trim(), ref budget);
        string text = segment.Text.Trim(), glyphs = Normalize(text);
        // A run without a letter or digit has nothing a cell could be checked for. One without a
        // width either (a marker) is no part of the grid.
        if (glyphs.Length == 0) return segment.Width != 0f;
        var words = Words(text).ToList();
        if (glyphs.Length < MinCrossCellRunGlyphs)
            return words.All(_wordRows.ContainsKey) || CellSpells(Runs(text));
        if (OneRowHoldsEveryWord(words)) return true;
        budget -= _rowCharacters;
        return budget > 0 && _rows.Any(row => row.Contains(glyphs, StringComparison.Ordinal));
    }

    private bool OneRowHoldsEveryWord(List<string> words)
    {
        List<int>? shortest = null;
        foreach (string word in words)
        {
            if (!_wordRows.TryGetValue(word, out var rows)) return false;
            if (shortest is null || rows.Count < shortest.Count) shortest = rows;
        }
        return shortest is not null && shortest.Any(row => words.All(_rowWords[row].Contains));
    }

    /// <summary>Whether a piece is whole runs of one cell, in order.</summary>
    private bool CellSpells(List<TextRun> piece) =>
        piece.Count > 0 && _runIndex.TryGetValue(piece[0].Run, out var places)
        && places.Any(place => Matches(_cellRuns[place.Cell], place.Position, piece, separators: true));

    private static bool Matches(List<TextRun> cell, int position, List<TextRun> piece, bool separators)
    {
        if (cell.Count - position < piece.Count) return false;
        for (int i = 0; i < piece.Count; i++)
            if (cell[position + i].Run != piece[i].Run
                || (separators && i > 0 && cell[position + i].Separator != piece[i].Separator)) return false;
        return true;
    }

    /// <summary>Whether a run is printed beside words of a row that holds it; null when that cannot be told.</summary>
    private bool? RowPlaces(List<string> words, List<TextRun> piece, HashSet<string> beside)
    {
        if (beside.Count == 0 || !OneRowHoldsEveryWord(words)) return null;

        // Two ways to the same answer: from the rows holding a word beside the run, or from the rows holding the run.
        // A word or a value repeated down the table is in most rows, so the way with fewer rows is taken.
        var besideRows = beside.Select(word => _wordRows.GetValueOrDefault(word) ?? []).OrderBy(rows => rows.Count).ToList();
        var holding = words.Select(word => _wordRows[word]).MinBy(rows => rows.Count)!;
        var places = piece.Count > 0 && _runIndex.TryGetValue(piece[0].Run, out var found) ? found : [];
        if (holding.Count + places.Count < besideRows.Sum(rows => (long)rows.Count))
        {
            return holding.Exists(row => _rowWords[row].Overlaps(beside) && words.All(_rowWords[row].Contains))
                || places.Exists(place => Matches(_cellRuns[place.Cell], place.Position, piece, separators: false)
                    && _rowWords[_cellRow[place.Cell]].Overlaps(beside));
        }
        var seen = new HashSet<int>();
        foreach (var rows in besideRows)
            foreach (int row in rows)
            {
                if (!seen.Add(row)) continue;
                if (words.All(_rowWords[row].Contains)) return true;
                if (piece.Count == 0) continue;
                for (int cell = _rowCells[row].Start; cell < _rowCells[row].End; cell++)
                    for (int at = 0; at < _cellRuns[cell].Count; at++)
                        if (Matches(_cellRuns[cell], at, piece, separators: false)) return true;
            }
        return false;
    }

    private static IEnumerable<string> Words(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(Word).Where(w => w.Length > 0);

    /// <summary>A word's letters and digits; what stands between two digits stays (`4.5` is not `45`).</summary>
    private static string Word(string word)
    {
        var normalized = new StringBuilder(word.Length);
        int between = -1;
        for (int i = 0; i < word.Length; i++)
        {
            char c = word[i];
            if (!char.IsLetterOrDigit(c)) { if (between < 0) between = i; continue; }
            if (between >= 0 && char.IsNumber(c) && normalized.Length > 0 && char.IsNumber(normalized[^1]))
                normalized.Append(word, between, i - between);
            between = -1;
            normalized.Append(char.ToLowerInvariant(c));
        }
        return normalized.ToString();
    }

    private static string Normalize(string text) => Normalize(text, new StringBuilder(text.Length)).ToString();

    private static StringBuilder Normalize(string text, StringBuilder into)
    {
        foreach (char c in text) if (char.IsLetterOrDigit(c)) into.Append(char.ToLowerInvariant(c));
        return into;
    }

    /// <summary>Runs of letters or of digits, each with what stands before it.</summary>
    private static List<TextRun> Runs(string text)
    {
        var runs = new List<TextRun>();
        var separator = new StringBuilder();
        var run = new StringBuilder();
        string before = "";
        bool? digit = null;
        void Close()
        {
            if (run.Length > 0) runs.Add(new TextRun(before, run.ToString()));
            run.Clear();
        }
        foreach (char c in text)
        {
            if (!char.IsLetterOrDigit(c))
            {
                bool space = char.IsWhiteSpace(c);
                if (!(space && separator.Length > 0 && separator[^1] == ' ')) separator.Append(space ? ' ' : c);
                digit = null;
                continue;
            }
            bool isDigit = char.IsNumber(c);
            // A decimal point or a thousands mark joins the digits around it into one number.
            bool continuesNumber = isDigit && separator.Length == 1 && separator[0] is '.' or ','
                && run.Length > 0 && char.IsNumber(run[^1]) && separator.Length == 1;
            if (continuesNumber) run.Append(separator);
            else if (digit != isDigit || run.Length == 0)
            {
                Close();
                before = separator.ToString();
            }
            run.Append(char.ToLowerInvariant(c));
            separator.Clear();
            digit = isDigit;
        }
        Close();
        return runs;
    }

    // ── paragraphs at assembly (assembly.rs, TableTokenCoverage) ────────────────

    /// <summary>The tokens a table's cells hold, by row, to tell a second copy of its text from other text.</summary>
    public sealed class Tokens
    {
        private readonly Table _table;
        private readonly Dictionary<string, int> _all = new(StringComparer.Ordinal);
        private readonly List<Dictionary<string, int>> _rows = new();
        private readonly Dictionary<string, List<int>> _rowsOf = new(StringComparer.Ordinal);

        public Tokens(Table table)
        {
            _table = table;
            foreach (var row in RowsOf(table))
            {
                var counts = Count(row);
                if (counts.Count == 0) continue;
                foreach (var (token, count) in counts)
                {
                    _all[token] = _all.GetValueOrDefault(token) + count;
                    Listed(_rowsOf, token).Add(_rows.Count);
                }
                _rows.Add(counts);
            }
        }

        /// <summary>
        /// Whether the table's box covers the paragraph, its cells hold every token of it, and each
        /// of its lines is one row's text or that of consecutive rows.
        /// </summary>
        public bool CoversAndCarries(PdfParagraph paragraph, string text, Func<PdfLine, string> lineText)
        {
            text = text.Trim();
            if (text.Length == 0 || _table.BoundingBox is not { } box || paragraph.BlockBbox is not { } bounds
                || !PdfStructure.IsCoveredByBox((bounds.L, bounds.B, bounds.R, bounds.T), box)
                || !Within(Count([text]), _all)) return false;
            return paragraph.Lines.Count == 0
                ? RowsCarry(text)
                : paragraph.Lines.All(line => RowsCarry(lineText(line)));
        }

        /// <summary>Whether a text has a token and the table holds all of them, as often as the text does.</summary>
        public bool HoldsEvery(string text) => Count([text]) is { Count: > 0 } wanted && Within(wanted, _all);

        private bool RowsCarry(string line)
        {
            var wanted = Count([line]);
            if (wanted.Count == 0) return true;
            var starts = new HashSet<int>();
            foreach (string token in wanted.Keys)
                if (_rowsOf.TryGetValue(token, out var rows)) starts.UnionWith(rows);
            foreach (int start in starts)
            {
                if (Within(wanted, _rows[start])) return true;
                var joined = new Dictionary<string, int>(StringComparer.Ordinal);
                for (int row = start; row < _rows.Count; row++)
                {
                    foreach (var (token, count) in _rows[row])
                        joined[token] = joined.GetValueOrDefault(token) + count;
                    if (!Within(joined, wanted)) break;
                    if (joined.Count == wanted.Count && Within(wanted, joined)) return true;
                }
            }
            return false;
        }

        private static bool Within(Dictionary<string, int> inner, Dictionary<string, int> outer) =>
            inner.All(token => outer.GetValueOrDefault(token.Key) >= token.Value);

        private static Dictionary<string, int> Count(IEnumerable<string> texts)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string text in texts)
                foreach (string token in Split(text)) counts[token] = counts.GetValueOrDefault(token) + 1;
            return counts;
        }

        /// <summary>Lowercased words without accents; a decimal or a grouped number is one token.</summary>
        internal static List<string> Split(string text)
        {
            var tokens = new List<string>();
            var token = new StringBuilder();
            var plain = new StringBuilder(text.Length);
            foreach (char c in text.Normalize(NormalizationForm.FormD))
                if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) plain.Append(c);
            for (int i = 0; i < plain.Length; i++)
            {
                char c = plain[i];
                bool afterDigit = i > 0 && char.IsAsciiDigit(plain[i - 1]);
                bool joins = afterDigit && (c == '.'
                    ? i + 1 < plain.Length && char.IsAsciiDigit(plain[i + 1])
                    : c == ',' && i + 3 < plain.Length && char.IsAsciiDigit(plain[i + 1])
                        && char.IsAsciiDigit(plain[i + 2]) && char.IsAsciiDigit(plain[i + 3])
                        && !(i + 4 < plain.Length && char.IsAsciiDigit(plain[i + 4])));
                if (char.IsLetterOrDigit(c) || joins) { token.Append(char.ToLowerInvariant(c)); continue; }
                if (token.Length > 0) tokens.Add(token.ToString());
                token.Clear();
            }
            if (token.Length > 0) tokens.Add(token.ToString());
            return tokens;
        }
    }
}
