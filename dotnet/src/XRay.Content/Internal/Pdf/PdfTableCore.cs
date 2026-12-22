// Ported from crates/xberg/src/table_core.rs, table_core/overlap.rs and table_core/word_spacing.rs:
// rows, columns and cells of a grid from the boxes of its words. The parts only upstream's OCR
// backends call are left out.
using System.Runtime.InteropServices;
using System.Text;
using XRay.Content.Core;

namespace XRay.Content.Internal.Pdf;

/// <summary>A run of words of one row that reads as one cell: the merged box and text, and the words.</summary>
internal readonly struct CellToken
{
    public CellToken(HocrWord word, List<int> members) { Word = word; Members = members; }

    public readonly HocrWord Word;

    /// <summary>Indices into the words the grid is built from, left to right.</summary>
    public readonly List<int> Members;
}

internal static class PdfTableCore
{
    /// <summary>Most cells a grid may have; a region of scattered words asks for a grid as wide as it is
    /// tall, which no table is.</summary>
    private const long MaxGridCells = 4_000_000;

    private const double NumericContinuationGapHeightRatio = 0.15;
    private const uint NumericContinuationRoundingTolerance = 1;

    private const string CellSymbols = "-\u2010\u2011\u2012\u2013\u2014\u2212()[]{}$\u00a2\u00a3\u00a5\u20ac%*";

    /// <summary>Whether a cell holds one symbol that stands for a value: a dash, a bracket, a currency sign.</summary>
    internal static bool IsLoneCellSymbol(string text) => text.Length == 1 && CellSymbols.Contains(text[0]);

    /// <summary>Whether a text holds a digit and no letter.</summary>
    internal static bool TextIsValue(ReadOnlySpan<char> text)
    {
        bool hasDigit = false;
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsLetter(rune)) return false;
            hasDigit |= rune.Value is >= '0' and <= '9';
        }
        return hasDigit;
    }

    internal static bool IsCellValueText(string text)
    {
        string trimmed = text.Trim();
        return TextIsValue(trimmed) || IsLoneCellSymbol(trimmed);
    }

    private static uint AbsDiff(uint a, uint b) => a > b ? a - b : b - a;
    private static uint Sub(uint a, uint b) => a > b ? a - b : 0u;
    private static uint Add(uint a, uint b) => a > uint.MaxValue - b ? uint.MaxValue : a + b;

    internal static uint MedianOf(List<uint> values)
    {
        if (values.Count == 0) return 0;
        values.Sort();
        return values[values.Count / 2];
    }

    internal static uint MedianWordHeight(List<HocrWord> words)
    {
        var heights = new List<uint>(words.Count);
        foreach (var word in words) heights.Add(word.Height);
        return MedianOf(heights);
    }

    // ── Rows ─────────────────────────────────────────────────────────────────

    /// <summary>Port of `detect_rows`. A word taller than one and a half line heights seeds a row only when
    /// no row runs through it: a brace or a drop capital spans rows, it does not make one.</summary>
    internal static List<uint> DetectRows(List<HocrWord> words, double rowThresholdRatio)
    {
        var rows = new List<uint>();
        if (words.Count == 0) return rows;

        uint medianHeight = MedianWordHeight(words);
        double threshold = (uint)(medianHeight * rowThresholdRatio);
        uint maximumSeedHeight = Add(medianHeight, medianHeight / 2);
        var seeds = new List<HocrWord>(words.Count);
        var tall = new List<HocrWord>();
        foreach (var word in words) (word.Height <= maximumSeedHeight ? seeds : tall).Add(word);
        if (seeds.Count == 0) (seeds, tall) = (tall, seeds);

        // Each word joins the earliest-created group whose first position is within the threshold.
        var groups = new List<List<double>>();
        var firsts = new List<(double First, int Group)>();
        for (int i = 0; i < seeds.Count; i++)
        {
            Cancel.Every(i, 0xFFF);
            double y = seeds[i].YCenter;
            int earliest = int.MaxValue;
            for (int k = Lower(firsts, y - threshold - 1.0); k < firsts.Count && firsts[k].First <= y + threshold + 1.0; k++)
                if (Math.Abs(y - firsts[k].First) <= threshold) earliest = Math.Min(earliest, firsts[k].Group);
            if (earliest != int.MaxValue)
            {
                groups[earliest].Add(y);
                continue;
            }
            firsts.Insert(Lower(firsts, y), (y, groups.Count));
            groups.Add(new List<double> { y });
        }

        foreach (var group in groups)
        {
            group.Sort();
            rows.Add((uint)group[group.Count / 2]);
        }

        uint half = medianHeight / 2;
        foreach (var word in tall)
        {
            uint bottom = Add(word.Top, word.Height);
            bool overlaps = rows.Exists(row => Sub(Math.Min(bottom, Add(row, half)), Math.Max(word.Top, Sub(row, half))) > 0);
            if (!overlaps) rows.Add((uint)word.YCenter);
        }
        rows.Sort();
        return rows;

        static int Lower(List<(double First, int Group)> list, double value)
        {
            int low = 0, high = list.Count;
            while (low < high)
            {
                int mid = (low + high) / 2;
                if (list[mid].First < value) low = mid + 1; else high = mid;
            }
            return low;
        }
    }

    /// <summary>The first index whose row fails <paramref name="before"/>; the rows ascend.</summary>
    private static int Partition(List<uint> rows, Func<uint, bool> before)
    {
        int low = 0, high = rows.Count;
        while (low < high)
        {
            int mid = (low + high) / 2;
            if (before(rows[mid])) low = mid + 1; else high = mid;
        }
        return low;
    }

    /// <summary>The row nearest to the word's centre, the upper one on a tie; -1 when there is none.</summary>
    internal static int FindRowIndex(List<uint> rowPositions, in HocrWord word)
    {
        if (rowPositions.Count == 0) return -1;
        uint y = (uint)word.YCenter;
        int at = Partition(rowPositions, row => row < y);
        if (at == 0) return 0;
        uint nearest = rowPositions[at - 1];
        int below = Partition(rowPositions, row => row < nearest);
        return at < rowPositions.Count && AbsDiff(rowPositions[at], y) < AbsDiff(nearest, y) ? at : below;
    }

    /// <summary>The row whose line band the word covers most of, or the nearest one when it covers none.</summary>
    private static int FindRowIndexByOverlap(List<uint> rowPositions, in HocrWord word, uint medianHeight)
    {
        uint half = medianHeight / 2, top = word.Top, bottom = Add(word.Top, word.Height), center = (uint)word.YCenter;
        if (half > 0 && bottom > top)
        {
            // Runs once a word and table candidate, so the two bounds are searched without a delegate.
            int first = 0, end = 0;
            for (int high = rowPositions.Count; first < high;)
            {
                int mid = (first + high) / 2;
                if (Add(rowPositions[mid], half) <= top) first = mid + 1; else high = mid;
            }
            for (int high = rowPositions.Count; end < high;)
            {
                int mid = (end + high) / 2;
                if (Sub(rowPositions[mid], half) < bottom) end = mid + 1; else high = mid;
            }
            int best = -1;
            uint bestOverlap = 0, bestDistance = 0;
            for (int i = first; i < end; i++)
            {
                uint overlap = Sub(Math.Min(bottom, Add(rowPositions[i], half)), Math.Max(top, Sub(rowPositions[i], half)));
                uint distance = AbsDiff(rowPositions[i], center);
                if (best >= 0 && (overlap < bestOverlap || (overlap == bestOverlap && distance >= bestDistance))) continue;
                (best, bestOverlap, bestDistance) = (i, overlap, distance);
            }
            if (best >= 0) return best;
        }
        return FindRowIndex(rowPositions, word);
    }

    // ── Stacked header bands (table_core/overlap.rs) ─────────────────────────

    private const int StackedBandMinRows = 3;
    private const int StackedBandMinRowWords = 2;
    private const int StackedBandMinStackedColumns = 2;
    private const float StackedBandMaxRowStep = 1.0f;

    internal static List<uint> TableRowPositions(List<HocrWord> words, double rowThresholdRatio, uint medianHeight) =>
        CollapseStackedHeaderBand(words, DetectRows(words, rowThresholdRatio), medianHeight).Rows;

    /// <summary>
    /// Port of `collapse_stacked_header_band`: a header whose cells stack a different number of centred
    /// label lines interleaves them into rows closer together than a line of text. They are one row.
    /// </summary>
    private static (List<uint> Rows, bool Collapsed) CollapseStackedHeaderBand(
        List<HocrWord> words, List<uint> rowPositions, uint medianHeight)
    {
        int band = StackedHeaderBandRows(words, rowPositions, medianHeight);
        if (band < StackedBandMinRows) return (rowPositions, false);
        rowPositions.RemoveRange(0, band - 1);
        return (rowPositions, true);
    }

    private static int StackedHeaderBandRows(List<HocrWord> words, List<uint> rowPositions, uint medianHeight)
    {
        if (medianHeight == 0 || rowPositions.Count <= StackedBandMinRows) return 0;
        var rows = new List<HocrWord>[rowPositions.Count];
        for (int i = 0; i < rows.Length; i++) rows[i] = new List<HocrWord>();
        foreach (var word in words)
            if (FindRowIndexByOverlap(rowPositions, word, medianHeight) is var row and >= 0) rows[row].Add(word);

        static bool IsLabelRow(List<HocrWord> row) =>
            row.Count >= StackedBandMinRowWords && row.TrueForAll(word => !TextIsValue(word.Text.AsSpan().Trim()));

        if (!IsLabelRow(rows[0])) return 0;
        int band = 1;
        while (band < rows.Length && IsLabelRow(rows[band])
            && AbsDiff(rowPositions[band], rowPositions[band - 1]) < StackedBandMaxRowStep * medianHeight
            && RowsInterleave(rows[band - 1], rows[band]))
            band++;
        return band >= StackedBandMinRows && band < rows.Length
            && StackedColumnCount(rows, band) >= StackedBandMinStackedColumns ? band : 0;
    }

    private static bool RowsInterleave(List<HocrWord> upper, List<HocrWord> lower)
    {
        if (upper.Min(w => w.Left) >= lower.Max(w => w.Right) || lower.Min(w => w.Left) >= upper.Max(w => w.Right)) return false;
        // Sorted by left edge, two rows overlap only when an extent starts inside the reach of the ones before it.
        var extents = upper.Select(w => (w.Left, w.Right, Row: 0)).Concat(lower.Select(w => (w.Left, w.Right, Row: 1)))
            .Where(e => e.Right > e.Left).OrderBy(e => e.Left).ToList();
        uint[] reach = { 0, 0 };
        foreach (var (left, right, row) in extents)
        {
            if (left < reach[1 - row]) return false;
            reach[row] = Math.Max(reach[row], right);
        }
        return true;
    }

    private static int StackedColumnCount(List<HocrWord>[] rows, int band)
    {
        var extents = new List<(uint Left, uint Right, int Row)>();
        for (int row = 0; row < band; row++)
            foreach (var word in rows[row]) extents.Add((word.Left, word.Right, row));
        int count = 0, first = -1;
        uint reach = 0;
        bool stacked = false;
        foreach (var (left, right, row) in extents.OrderBy(e => e.Left))
        {
            if (first >= 0 && left < reach)
            {
                reach = Math.Max(reach, right);
                if (row != first && !stacked) { stacked = true; count++; }
                continue;
            }
            (first, reach, stacked) = (row, right, false);
        }
        return count;
    }

    // ── Cell tokens ──────────────────────────────────────────────────────────

    /// <summary>Largest gap, as a share of the median word height, inside a cell.</summary>
    private const double CellMergeGapHeightRatio = 0.6;
    private const double PunctuationGlueGapMultiplier = 2.0;

    /// <summary>Fewest rows whose words share a left edge for that edge to be a column no merge crosses.</summary>
    private const int ColumnEdgeMinRows = 8;

    /// <summary>Share of the blank after a capitalised word that its box takes in a ledger.</summary>
    private const double InterWordSpaceShare = 0.5;

    private static bool IsPurePunctuation(string text)
    {
        var trimmed = text.AsSpan().Trim();
        foreach (char c in trimmed)
            if (!char.IsAscii(c) || !(char.IsPunctuation(c) || char.IsSymbol(c))) return false;
        return trimmed.Length > 0;
    }

    /// <summary>Port of `cell_token_rows_with_mode`: the words of each row, merged into cells.</summary>
    private static List<List<CellToken>> CellTokenRows(
        List<HocrWord> words, List<uint> rowPositions, bool narrativeLedger = false, bool turnedPage = false)
    {
        uint medianHeight = MedianWordHeight(words);
        double mergeGap = medianHeight * CellMergeGapHeightRatio;

        var rows = new List<List<int>>(rowPositions.Count);
        for (int i = 0; i < rowPositions.Count; i++) rows.Add(new List<int>());
        for (int i = 0; i < words.Count; i++)
            if (FindRowIndexByOverlap(rowPositions, words[i], medianHeight) is var row and >= 0) rows[row].Add(i);

        AdoptSmallRowNeighbours(words, rows, medianHeight, mergeGap);
        for (int i = 0; i < rows.Count; i++) rows[i] = rows[i].OrderBy(index => words[index].Left).ToList();

        var edges = RepeatedColumnEdgeWords(words, rows, medianHeight, narrativeLedger || turnedPage);
        var tokens = new List<List<CellToken>>(rows.Count);
        foreach (var row in rows)
        {
            Cancel.ThrowIfRequested();
            tokens.Add(MergeRowIntoCellTokens(words, row, mergeGap, edges, narrativeLedger));
        }
        return tokens;
    }

    /// <summary>Port of `adopt_small_row_neighbours`: a superscript set as a row of its own joins the row of
    /// the word it follows.</summary>
    private static void AdoptSmallRowNeighbours(List<HocrWord> words, List<List<int>> rows, uint medianHeight, double mergeGap)
    {
        if (medianHeight == 0) return;
        uint smallLimit = medianHeight > uint.MaxValue / 4 ? uint.MaxValue / 5 : medianHeight * 4 / 5;

        // The words a small one may follow, by centre, so each looks only at its own lines.
        List<(double Y, int Word, int Row)>? bases = null;
        var moves = new List<(int Word, int From, int To)>();
        long looked = 0;
        for (int from = 0; from < rows.Count; from++)
        {
            foreach (int index in rows[from])
            {
                var word = words[index];
                if (word.Height == 0 || word.Height > smallLimit) continue;
                if (bases is null)
                {
                    bases = new List<(double, int, int)>(words.Count);
                    for (int row = 0; row < rows.Count; row++)
                        foreach (int other in rows[row])
                        {
                            string text = words[other].Text.TrimEnd();
                            if (text.Length > 0 && Rune.DecodeLastFromUtf16(text, out var last, out _) == System.Buffers.OperationStatus.Done
                                && Rune.IsLetter(last))
                                bases.Add((words[other].YCenter, other, row));
                        }
                    bases.Sort((a, b) => a.Y != b.Y ? a.Y.CompareTo(b.Y) : a.Word.CompareTo(b.Word));
                }

                double y = word.YCenter;
                int low = 0, high = bases.Count;
                while (low < high)
                {
                    int mid = (low + high) / 2;
                    if (bases[mid].Y < y - medianHeight) low = mid + 1; else high = mid;
                }
                (int Row, uint Left)? best = null;
                for (; low < bases.Count && bases[low].Y <= y + medianHeight; low++)
                {
                    // A page has a few hundred words to a line and few superscripts; past this it is not a table.
                    if (++looked > 20_000_000) return;
                    Cancel.Every(looked, 0xFFFF);
                    var (_, other, row) = bases[low];
                    if (row == from) continue;
                    var candidate = words[other];
                    if (candidate.Height <= word.Height || candidate.Left > word.Left) continue;
                    if (Sub(word.Left, Add(candidate.Left, candidate.Width)) > mergeGap) continue;
                    if (best is not { } held || candidate.Left > held.Left || (candidate.Left == held.Left && row < held.Row))
                        best = (row, candidate.Left);
                }
                if (best is { } found) moves.Add((index, from, found.Row));
            }
        }
        foreach (var (word, from, to) in moves)
            if (rows[from].Remove(word)) rows[to].Add(word);
    }

    /// <summary>Port of `repeated_column_edge_words`: the words that start at an edge eight or more rows share
    /// with different words on both sides, which is a column boundary however narrow the gap before it is.</summary>
    private static HashSet<int> RepeatedColumnEdgeWords(
        List<HocrWord> words, List<List<int>> rows, uint medianHeight, bool rejectCrossedEdges)
    {
        uint tolerance = medianHeight / 5;
        var candidates = new List<(uint Left, int Row, int Previous, int Word)>();
        for (int row = 0; row < rows.Count; row++)
            for (int i = 1; i < rows[row].Count; i++)
            {
                int previous = rows[row][i - 1], word = rows[row][i];
                if (!IsPurePunctuation(words[word].Text) && !IsPurePunctuation(words[previous].Text))
                    candidates.Add((words[word].Left, row, previous, word));
            }
        var blocked = new HashSet<int>();
        // An edge needs its rows, and the rows' words number the texts once instead of hashing them in every window.
        if (rows.Count(row => row.Count > 1) < ColumnEdgeMinRows) return blocked;
        candidates = candidates.OrderBy(c => c.Left).ToList();
        var numbers = new Dictionary<string, int>(StringComparer.Ordinal);
        var textOf = new int[words.Count];
        foreach (var (_, _, previous, word) in candidates)
        {
            textOf[previous] = NumberOf(numbers, words[previous].Text);
            textOf[word] = NumberOf(numbers, words[word].Text);
        }

        var rowsSeen = new Tally(rows.Count);
        var wordsSeen = new Tally(numbers.Count);
        var neighboursSeen = new Tally(numbers.Count);
        int start = 0, end = 0;
        while (start < candidates.Count)
        {
            Cancel.ThrowIfRequested();
            for (; end < candidates.Count && candidates[end].Left - candidates[start].Left <= tolerance; end++)
            {
                rowsSeen.Add(candidates[end].Row, 1);
                wordsSeen.Add(textOf[candidates[end].Word], 1);
                neighboursSeen.Add(textOf[candidates[end].Previous], 1);
            }
            int window = end - start;
            bool isColumnEdge = rowsSeen.Distinct >= ColumnEdgeMinRows && wordsSeen.Distinct * 2 >= window
                && neighboursSeen.Distinct * 2 >= window
                && (!rejectCrossedEdges || RowsCrossingEdge(words, rows, candidates[start].Left, candidates[end - 1].Left, tolerance) * 2 < rowsSeen.Distinct);
            int next = start;
            if (isColumnEdge)
            {
                for (; next < end; next++) blocked.Add(candidates[next].Word);
            }
            else
            {
                while (next < candidates.Count && candidates[next].Left == candidates[start].Left) next++;
            }
            for (int i = start; i < next; i++)
            {
                rowsSeen.Add(candidates[i].Row, -1);
                wordsSeen.Add(textOf[candidates[i].Word], -1);
                neighboursSeen.Add(textOf[candidates[i].Previous], -1);
            }
            start = next;
        }
        return blocked;

        static int NumberOf(Dictionary<string, int> numbers, string text)
        {
            if (!numbers.TryGetValue(text, out int number)) numbers[text] = number = numbers.Count;
            return number;
        }
    }

    /// <summary>How often each number is in a sliding window, and how many different ones are.</summary>
    private sealed class Tally(int size)
    {
        private readonly int[] _counts = new int[size];

        public int Distinct { get; private set; }

        public void Add(int number, int by)
        {
            int before = _counts[number], after = before + by;
            _counts[number] = after;
            if (before == 0) Distinct++;
            else if (after == 0) Distinct--;
        }
    }

    private static int RowsCrossingEdge(List<HocrWord> words, List<List<int>> rows, uint low, uint high, uint tolerance) =>
        rows.Count(row => row.Count > 1 && row.Exists(index =>
        {
            var word = words[index];
            return word.Left + tolerance < low && word.Right > high + tolerance
                && word.Text.Any(char.IsLetterOrDigit) && !TextIsValue(word.Text);
        }));

    private static List<CellToken> MergeRowIntoCellTokens(
        List<HocrWord> words, List<int> row, double mergeGap, HashSet<int> columnEdges, bool narrativeLedger)
    {
        var groups = new List<CellToken>();
        if (row.Count == 0) return groups;

        var token = words[row[0]];
        var members = new List<int> { row[0] };
        StringBuilder? text = null;
        bool previousWasConnector = false;
        for (int i = 1; i < row.Count; i++)
        {
            var word = words[row[i]];
            double share = narrativeLedger ? SpaceShare(words[members[^1]]) : 0.0;
            double gap = (double)word.Left - (token.Left + token.Width) - share;
            double allowed = mergeGap;
            bool isConnector = false;
            if (IsPurePunctuation(word.Text))
            {
                isConnector = i + 1 < row.Count
                    && (double)words[row[i + 1]].Left - (word.Left + word.Width) <= mergeGap * PunctuationGlueGapMultiplier;
                if (isConnector) allowed = mergeGap * PunctuationGlueGapMultiplier;
            }
            else if (previousWasConnector) allowed = mergeGap * PunctuationGlueGapMultiplier;

            if (gap <= allowed && !columnEdges.Contains(row[i]))
            {
                text ??= new StringBuilder(token.Text);
                // Only the token's last letter decides, and it is the last member's.
                if (!JoinWithoutSpace(words[members[^1]].Text, token, word)) text.Append(' ');
                uint right = Math.Max(word.Left + word.Width, token.Left + token.Width);
                uint bottom = Math.Max(word.Top + word.Height, token.Top + token.Height);
                token.Top = Math.Min(token.Top, word.Top);
                token.Width = Sub(right, token.Left);
                token.Height = Sub(bottom, token.Top);
                text.Append(word.Text);
                members.Add(row[i]);
                previousWasConnector = isConnector;
                continue;
            }
            Close();
            token = word;
            members = new List<int> { row[i] };
            previousWasConnector = false;
        }
        Close();
        return groups;

        void Close()
        {
            if (text is not null) token.Text = text.ToString();
            text = null;
            groups.Add(new CellToken(token, members));
        }

        static double SpaceShare(in HocrWord word)
        {
            bool upper = false;
            foreach (char c in word.Text)
            {
                if (char.IsLower(c) || char.IsAsciiDigit(c)) return 0.0;
                upper |= char.IsUpper(c);
            }
            if (!upper || word.Text.Contains("..", StringComparison.Ordinal)) return 0.0;
            return (double)word.Width / Math.Max(Encoding.UTF8.GetByteCount(word.Text), 1) * InterWordSpaceShare;
        }
    }

    /// <summary>Port of `multi_cell_token_rows`: the rows that split into two or more cells.</summary>
    internal static List<List<CellToken>> MultiCellTokenRows(List<HocrWord> words, double rowThresholdRatio)
    {
        if (words.Count <= 1) return new List<List<CellToken>>();
        var rows = CellTokenRows(words, TableRowPositions(words, rowThresholdRatio, MedianWordHeight(words)));
        rows.RemoveAll(row => row.Count < 2);
        return rows;
    }

    /// <summary>Port of `text_row_count`: every row that holds a cell.</summary>
    internal static int TextRowCount(List<HocrWord> words, double rowThresholdRatio) => words.Count == 0 ? 0
        : CellTokenRows(words, TableRowPositions(words, rowThresholdRatio, MedianWordHeight(words))).Count(row => row.Count > 0);

    // ── Columns ──────────────────────────────────────────────────────────────

    /// <summary>Port of `ColumnTrack`: one column's edges, and the rows its numbers and labels are on.</summary>
    private sealed class ColumnTrack
    {
        public uint Left, Right;
        public bool RightAligned, HasData;
        public List<int> LabelRows = new();
        public List<uint> Lefts = new();
        public HashSet<int> NumberRows = new();

        public uint DistanceTo(in HocrWord word)
        {
            uint best = uint.MaxValue;
            foreach (uint left in Lefts) best = Math.Min(best, AbsDiff(left, word.Left));
            return Lefts.Count == 0 ? AbsDiff(Left, word.Left) : best;
        }
    }

    /// <summary>
    /// Port of `detect_columns`: the tokens grouped by left edge; a group two of whose tokens share a row is
    /// two columns told apart by their right edges, and neighbouring tracks of numbers that end at one right
    /// edge are one right-aligned column.
    /// </summary>
    private static List<ColumnTrack> DetectColumns(List<HocrWord> tokens, List<uint> rowPositions, uint columnThreshold)
    {
        if (tokens.Count == 0) return new List<ColumnTrack>();

        var rowOf = new int[tokens.Count];
        var indices = new List<int>(tokens.Count);
        for (int i = 0; i < tokens.Count; i++) { rowOf[i] = FindRowIndex(rowPositions, tokens[i]); indices.Add(i); }

        var numbers = NumberRows(indices);
        int headerRows = Math.Max(numbers.Count > 0 ? numbers.Min() : 1, 1);

        var columns = new List<ColumnTrack>();
        foreach (var group in ClusterByEdge(indices, i => tokens[i].Left))
        {
            var parts = SharesARow(group) ? SplitByRightEdge(group) : null;
            if (parts is null) columns.Add(Track(group));
            else foreach (var part in parts) columns.Add(Track(part));
        }
        columns = columns.OrderBy(column => column.Left).ToList();
        FoldRightAlignedTracks(columns, columnThreshold);
        return columns;

        List<List<int>> ClusterByEdge(List<int> members, Func<int, uint> edge)
        {
            // A token joins the first group whose first edge is within the threshold; the firsts lie further
            // apart than that, so the sorted neighbours of an edge are the only candidates.
            var groups = new List<List<int>>();
            var firsts = new List<(uint Edge, int Group)>();
            foreach (int member in members)
            {
                uint value = edge(member);
                int low = 0, high = firsts.Count;
                while (low < high)
                {
                    int mid = (low + high) / 2;
                    if (firsts[mid].Edge < value) low = mid + 1; else high = mid;
                }
                int found = int.MaxValue;
                if (low < firsts.Count && firsts[low].Edge - value <= columnThreshold) found = firsts[low].Group;
                if (low > 0 && value - firsts[low - 1].Edge <= columnThreshold) found = Math.Min(found, firsts[low - 1].Group);
                if (found != int.MaxValue) { groups[found].Add(member); continue; }
                firsts.Insert(low, (value, groups.Count));
                groups.Add(new List<int> { member });
            }
            return groups;
        }

        bool SharesARow(List<int> group)
        {
            var seen = new HashSet<int>();
            return group.Exists(i => rowOf[i] >= 0 && !seen.Add(rowOf[i]));
        }

        List<List<int>>? SplitByRightEdge(List<int> group)
        {
            var parts = ClusterByEdge(group.FindAll(i => rowOf[i] is not 0), i => tokens[i].Right);
            if (parts.Count != 2) return null;
            uint first = MedianOf(parts[0].ConvertAll(i => tokens[i].Left)), second = MedianOf(parts[1].ConvertAll(i => tokens[i].Left));
            foreach (int i in group)
                if (rowOf[i] == 0) parts[AbsDiff(second, tokens[i].Left) < AbsDiff(first, tokens[i].Left) ? 1 : 0].Add(i);
            return parts.Exists(part => part.Count < 2 || SharesARow(part)) ? null : parts;
        }

        HashSet<int> NumberRows(List<int> group)
        {
            var rows = new HashSet<int>();
            foreach (int i in group)
                if (rowOf[i] >= 0 && TextIsValue(tokens[i].Text.AsSpan().Trim())) rows.Add(rowOf[i]);
            return rows;
        }

        ColumnTrack Track(List<int> group)
        {
            var header = group.FindAll(i => rowOf[i] >= 0 && rowOf[i] < headerRows);
            var data = group.FindAll(i => !(rowOf[i] >= 0 && rowOf[i] < headerRows));
            var read = data.Count == 0 ? header : data;
            uint left = MedianOf(group.ConvertAll(i => tokens[i].Left));
            return new ColumnTrack
            {
                Left = left,
                Right = MedianOf(group.ConvertAll(i => tokens[i].Right)),
                RightAligned = read.Count(i => IsCellValueText(tokens[i].Text)) * 2 > read.Count,
                HasData = data.Count > 0,
                LabelRows = header.ConvertAll(i => rowOf[i]),
                Lefts = { left },
                NumberRows = NumberRows(group),
            };
        }
    }

    private static void FoldRightAlignedTracks(List<ColumnTrack> columns, uint columnThreshold)
    {
        for (int index = 0; index + 1 < columns.Count;)
        {
            ColumnTrack current = columns[index], next = columns[index + 1];
            bool foldable = ((current.RightAligned && next.RightAligned)
                    || (((!current.HasData && next.RightAligned) || (current.RightAligned && !next.HasData))
                        && !current.LabelRows.Exists(next.LabelRows.Contains)))
                && AbsDiff(current.Right, next.Right) <= columnThreshold
                && !current.NumberRows.Overlaps(next.NumberRows);
            if (!foldable) { index++; continue; }

            columns.RemoveAt(index + 1);
            // The folded column is the kind of the track that holds its data, and sits where that data sits.
            (current.Left, current.RightAligned) = (current.HasData, next.HasData) switch
            {
                (true, true) => (Math.Min(current.Left, next.Left), current.RightAligned),
                (true, false) => (current.Left, current.RightAligned),
                (false, true) => (next.Left, next.RightAligned),
                _ => (Math.Min(current.Left, next.Left), current.RightAligned || next.RightAligned),
            };
            current.Right = Math.Max(current.Right, next.Right);
            current.HasData |= next.HasData;
            current.LabelRows.AddRange(next.LabelRows);
            current.Lefts.AddRange(next.Lefts);
            current.NumberRows.UnionWith(next.NumberRows);
        }
    }

    private static int FindColumnIndex(List<ColumnTrack> columns, in HocrWord word)
    {
        int best = -1;
        uint distance = uint.MaxValue;
        for (int i = 0; i < columns.Count; i++)
        {
            uint d = columns[i].DistanceTo(word);
            if (best < 0 || d < distance) (best, distance) = (i, d);
        }
        return best;
    }

    // ── The grid ─────────────────────────────────────────────────────────────

    /// <summary>Port of `reconstruct_table_with_columns_mode`. <c>ColumnPositions[i]</c> is the left edge of
    /// column <c>i</c> of the returned grid.</summary>
    internal static (List<List<string>> Grid, List<uint> ColumnPositions) Reconstruct(
        List<HocrWord> words, uint columnThreshold, double rowThresholdRatio, bool narrativeLedger = false, bool turnedPage = false)
    {
        if (words.Count == 0) return (new(), new());
        uint medianHeight = MedianWordHeight(words);
        var (rowPositions, stackedHeader) = CollapseStackedHeaderBand(words, DetectRows(words, rowThresholdRatio), medianHeight);
        var groups = GroupWords(words, rowPositions, narrativeLedger, turnedPage);
        var columns = DetectColumns(groups.ConvertAll(group => group.Word), rowPositions, columnThreshold);
        if (columns.Count == 0 || rowPositions.Count == 0 || (long)columns.Count * rowPositions.Count > MaxGridCells)
            return (new(), new());

        var grid = AssignGroupedWords(words, groups, rowPositions, medianHeight, columns, stackedHeader);
        var positions = columns.ConvertAll(column => column.Left);
        MergeHeaderFragmentsByGeometry(grid, positions);
        return DropEmpty(grid, positions);
    }

    /// <summary>Port of `reconstruct_table_with_fixed_columns`: the grid over columns the caller knows.</summary>
    internal static (List<List<string>> Grid, List<uint> ColumnPositions) ReconstructWithFixedColumns(
        List<HocrWord> words, List<uint> columns, double rowThresholdRatio)
    {
        if (words.Count == 0 || columns.Count == 0) return (new(), new());
        uint medianHeight = MedianWordHeight(words);
        var (rowPositions, stackedHeader) = CollapseStackedHeaderBand(words, DetectRows(words, rowThresholdRatio), medianHeight);
        if ((long)columns.Count * rowPositions.Count > MaxGridCells) return (new(), new());
        var groups = GroupWords(words, rowPositions, false, false);
        var tracks = columns.ConvertAll(left => new ColumnTrack { Left = left, Right = left, HasData = true, Lefts = { left } });
        return DropEmpty(AssignGroupedWords(words, groups, rowPositions, medianHeight, tracks, stackedHeader), columns);
    }

    private static List<CellToken> GroupWords(List<HocrWord> words, List<uint> rowPositions, bool narrativeLedger, bool turnedPage)
    {
        var groups = new List<CellToken>(words.Count);
        if (words.Count <= 1 || rowPositions.Count == 0)
        {
            for (int i = 0; i < words.Count; i++) groups.Add(new CellToken(words[i], new List<int> { i }));
            return groups;
        }
        foreach (var row in CellTokenRows(words, rowPositions, narrativeLedger, turnedPage)) groups.AddRange(row);
        return groups;
    }

    private static (List<List<string>> Grid, List<uint> ColumnPositions) DropEmpty(List<List<string>> grid, List<uint> positions)
    {
        var mask = new bool[grid.Count == 0 ? 0 : grid[0].Count];
        foreach (var row in grid)
            for (int c = 0; c < row.Count; c++) mask[c] |= !string.IsNullOrWhiteSpace(row[c]);
        var kept = new List<uint>();
        for (int c = 0; c < mask.Length && c < positions.Count; c++)
            if (mask[c]) kept.Add(positions[c]);
        var rows = new List<List<string>>(grid.Count);
        foreach (var row in grid)
            if (row.Exists(cell => !string.IsNullOrWhiteSpace(cell))) rows.Add(row.Where((_, c) => mask[c]).ToList());
        return (rows, kept);
    }

    /// <summary>
    /// Port of `assign_grouped_words_to_cells`. A token goes to one column whole. In the header row that holds
    /// only when the token's column has data below it; a header-only token can span toward the column it
    /// labels, so its words are placed one by one.
    /// </summary>
    private static List<List<string>> AssignGroupedWords(
        List<HocrWord> words, List<CellToken> groups, List<uint> rowPositions, uint medianHeight,
        List<ColumnTrack> columns, bool stackedHeader)
    {
        var cells = new Dictionary<int, List<int>>[rowPositions.Count];
        for (int r = 0; r < cells.Length; r++) cells[r] = new Dictionary<int, List<int>>();
        var supported = new bool[columns.Count];
        var labelled = new bool[columns.Count];
        var placed = new (int Row, int Column)[groups.Count];
        for (int i = 0; i < groups.Count; i++)
        {
            Cancel.Every(i, 0xFF);
            var token = groups[i].Word;
            placed[i] = (FindRowIndexByOverlap(rowPositions, token, medianHeight), FindColumnIndex(columns, token));
            (placed[i].Row == 0 ? labelled : supported)[placed[i].Column] = true;
        }

        for (int i = 0; i < groups.Count; i++)
        {
            var (row, column) = placed[i];
            var members = groups[i].Members;
            if (row != 0) { Cell(row, column).AddRange(members); continue; }
            if (!supported[column])
            {
                foreach (int member in members) Cell(0, FindColumnIndex(columns, words[member])).Add(member);
                continue;
            }
            var token = groups[i].Word;
            var targets = new List<int> { column };
            if (stackedHeader)
                for (int c = 0; c < columns.Count; c++)
                    if (c != column && supported[c] && !labelled[c] && columns[c].Left > token.Left && columns[c].Left < token.Right)
                        targets.Add(c);
            foreach (int member in members)
            {
                ulong center = (ulong)words[member].Left * 2 + words[member].Width;
                Cell(0, targets.MinBy(c => Distance((ulong)columns[c].Left + columns[c].Right, center))).Add(member);
            }
        }

        var grid = new List<List<string>>(cells.Length);
        foreach (var row in cells)
        {
            var texts = new List<string>(columns.Count);
            for (int c = 0; c < columns.Count; c++)
                texts.Add(row.TryGetValue(c, out var members) ? JoinCellWords(OrderInReadingOrder(members.ConvertAll(m => words[m]))) : "");
            grid.Add(texts);
        }
        return grid;

        List<int> Cell(int row, int column)
        {
            ref var cell = ref CollectionsMarshal.GetValueRefOrAddDefault(cells[row], column, out _);
            return cell ??= new List<int>();
        }

        static ulong Distance(ulong a, ulong b) => a > b ? a - b : b - a;
    }

    // ── Split invoice headers ────────────────────────────────────────────────

    /// <summary>Port of `merge_header_fragments_by_geometry`: `UNIT PRICE` and `LINE TOTAL` set wide enough to
    /// make a column of their first word are rejoined over the column that holds their data.</summary>
    private static void MergeHeaderFragmentsByGeometry(List<List<string>> table, List<uint> positions)
    {
        int columnCount = table.Count == 0 ? 0 : table[0].Count;
        if (table.Count < 3 || columnCount < 3 || positions.Count != columnCount) return;
        var header = table[0];
        bool Has(string expected) => header.Exists(cell => cell.Trim().Equals(expected, StringComparison.OrdinalIgnoreCase));
        if (!(Has("QTY") && ((Has("UNIT") && Has("PRICE")) || (Has("LINE") && Has("TOTAL"))))) return;

        var support = new int[columnCount];
        for (int r = 1; r < table.Count; r++)
            for (int c = 0; c < columnCount; c++)
                if (!string.IsNullOrWhiteSpace(table[r][c])) support[c]++;

        var targets = new int[columnCount];
        int left = -1;
        for (int c = 0; c < columnCount; c++) { targets[c] = left; if (support[c] >= 2) left = c; }
        int right = -1;
        for (int c = columnCount - 1; c >= 0; c--)
        {
            if (support[c] >= 2) { targets[c] = -1; right = c; continue; }
            if (targets[c] < 0 || right < 0) continue;
            uint span = AbsDiff(positions[right], positions[targets[c]]), distance = AbsDiff(positions[c], positions[right]);
            targets[c] = support[c] == 0 && IsFragment(header[c].Trim(), header[right].Trim()) && (ulong)distance * 3 < span ? right : -1;
        }
        if (Array.TrueForAll(targets, target => target < 0)) return;

        for (int c = columnCount - 1; c >= 0; c--)
            if (targets[c] >= 0) header[targets[c]] = $"{header[c].Trim()} {header[targets[c]].Trim()}".Trim();
        for (int c = columnCount - 1; c >= 0; c--)
        {
            if (targets[c] < 0) continue;
            foreach (var row in table) row.RemoveAt(c);
            positions.RemoveAt(c);
        }

        static bool IsFragment(string fragment, string destination) =>
            (fragment.Equals("UNIT", StringComparison.OrdinalIgnoreCase) && destination.Equals("PRICE", StringComparison.OrdinalIgnoreCase))
            || (fragment.Equals("LINE", StringComparison.OrdinalIgnoreCase) && destination.Equals("TOTAL", StringComparison.OrdinalIgnoreCase));
    }

    // ── Cell text ────────────────────────────────────────────────────────────

    /// <summary>Port of `order_cell_words_in_reading_order`: lines top to bottom, each in its script's direction.</summary>
    private static List<HocrWord> OrderInReadingOrder(List<HocrWord> cell)
    {
        if (cell.Count <= 1) return cell;
        double lineGap = MedianWordHeight(cell) * 0.5;
        var ordered = new List<HocrWord>(cell.Count);
        var line = new List<HocrWord>();
        double sum = 0;
        foreach (var word in cell.OrderBy(w => w.YCenter).ThenBy(w => w.Left))
        {
            if (line.Count > 0 && Math.Abs(word.YCenter - sum / line.Count) > lineGap) Flush();
            line.Add(word);
            sum += word.YCenter;
        }
        Flush();
        return ordered;

        void Flush()
        {
            ordered.AddRange(WordsAreRtl(line) ? line.OrderByDescending(w => w.Left) : line.OrderBy(w => w.Left));
            line.Clear();
            sum = 0;
        }
    }

    /// <summary>Port of `hocr_words_are_rtl`: most words are right to left, or, on a tie, those are the ones to the right.</summary>
    internal static bool WordsAreRtl(List<HocrWord> words)
    {
        ulong rtlCount = 0, ltrCount = 0, rtlX = 0, ltrX = 0;
        foreach (var word in words)
        {
            int vote = DirectionVote(word.Text);
            if (vote > 0) { rtlCount++; rtlX += word.Left; }
            else if (vote < 0) { ltrCount++; ltrX += word.Left; }
        }
        if (rtlCount != ltrCount) return rtlCount > ltrCount;
        return rtlCount > 0 && rtlX * ltrCount > ltrX * rtlCount;
    }

    /// <summary>1 for a right-to-left word, -1 for a Latin one, 0 for a number, an identifier or an address.</summary>
    private static int DirectionVote(string text)
    {
        int latin = 0;
        bool allUpper = true, digit = false, space = false;
        foreach (char c in text)
        {
            if (char.IsLetter(c) && c is (>= '\u0590' and <= '\u08ff') or (>= '\ufb1d' and <= '\ufdff') or (>= '\ufe70' and <= '\ufeff')) return 1;
            if (char.IsAsciiLetter(c)) { latin++; allUpper &= char.IsAsciiLetterUpper(c); }
            digit |= char.IsAsciiDigit(c);
            space |= char.IsWhiteSpace(c);
        }
        if (latin == 0) return 0;
        bool identifier = digit || text.AsSpan().IndexOfAny("/\\@_") >= 0
            || text.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
            || (!space && text.Length > 20) || (latin > 1 && allUpper);
        return identifier ? 0 : -1;
    }

    /// <summary>Port of `join_cell_words`: words separated by one space, except the pieces of one number and CJK runs.</summary>
    private static string JoinCellWords(List<HocrWord> words)
    {
        var text = new StringBuilder();
        HocrWord? previous = null;
        bool previousWasSeparator = false;
        for (int i = 0; i < words.Count; i++)
        {
            var word = words[i];
            string normalized = string.Join(' ', word.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (normalized.Length == 0) { previous = null; previousWasSeparator = false; continue; }
            bool isSeparator = false, glued = previousWasSeparator;
            if (previous is { } held)
            {
                isSeparator = i + 1 < words.Count && IsBridgingDecimalSeparator(held, word, words[i + 1]);
                glued |= isSeparator || IsTouchingNumericContinuation(held, word) || JoinWithoutSpace(held.Text, held, word);
            }
            if (text.Length > 0 && !glued) text.Append(' ');
            text.Append(normalized);
            previous = word;
            previousWasSeparator = isSeparator;
        }
        return text.ToString();
    }

    private static bool IsNumericPrefix(ReadOnlySpan<char> text) =>
        text.Length > 0 && char.IsAsciiDigit(text[^1]) && text.IndexOfAnyExcept("0123456789.,([+-\u2212") < 0;

    private static double NumericGapTolerance(in HocrWord previous, in HocrWord next) =>
        Math.Max(Math.Max(previous.Height, next.Height) * NumericContinuationGapHeightRatio, NumericContinuationRoundingTolerance);

    private static double HorizontalGap(in HocrWord previous, in HocrWord next) => (double)next.Left - previous.Left - previous.Width;

    private static bool IsBridgingDecimalSeparator(in HocrWord previous, in HocrWord separator, in HocrWord next)
    {
        var suffix = next.Text.AsSpan().TrimEnd().TrimEnd(")]%");
        if (separator.Text.AsSpan().Trim() is not ("." or ",") || !IsNumericPrefix(previous.Text.AsSpan().TrimEnd())
            || suffix.Length == 0 || !char.IsAsciiDigit(suffix[0]) || suffix.IndexOfAnyExcept("0123456789.,") >= 0)
            return false;
        const uint rounding = NumericContinuationRoundingTolerance;
        double tolerance = NumericGapTolerance(previous, next);
        return AbsDiff(previous.Top, next.Top) <= rounding && AbsDiff(previous.Height, next.Height) <= rounding
            && separator.Top >= Sub(previous.Top, rounding)
            && separator.Top + separator.Height <= previous.Top + previous.Height + rounding
            && Math.Abs(HorizontalGap(previous, separator)) <= tolerance && Math.Abs(HorizontalGap(separator, next)) <= tolerance;
    }

    private static bool IsTouchingNumericContinuation(in HocrWord previous, in HocrWord next)
    {
        var suffix = next.Text.AsSpan().TrimEnd().TrimEnd(")]%");
        if (!IsNumericPrefix(previous.Text) || suffix.Length < 2 || suffix[0] is not ('.' or ',')
            || !char.IsAsciiDigit(suffix[1]) || suffix.IndexOfAnyExcept("0123456789.,") >= 0)
            return false;
        return AbsDiff(previous.Top, next.Top) <= NumericContinuationRoundingTolerance
            && AbsDiff(previous.Height, next.Height) <= NumericContinuationRoundingTolerance
            && Math.Abs(HorizontalGap(previous, next)) <= NumericGapTolerance(previous, next);
    }

    // ── table_core/word_spacing.rs ───────────────────────────────────────────

    /// <summary>Whether a character is of a script written without spaces between words. Hangul is not.</summary>
    internal static bool IsUnspacedScriptChar(Rune rune) => rune.Value is (>= 0x2E80 and <= 0x2FDF) or (>= 0x3000 and <= 0x303F)
        or (>= 0x3040 and <= 0x30FF) or (>= 0x3100 and <= 0x312F) or (>= 0x31A0 and <= 0x31FF) or (>= 0x3400 and <= 0x4DBF)
        or (>= 0x4E00 and <= 0x9FFF) or (>= 0xF900 and <= 0xFAFF) or (>= 0xFE10 and <= 0xFE1F) or (>= 0xFE30 and <= 0xFE4F)
        or (>= 0xFF00 and <= 0xFFEF) or (>= 0x20000 and <= 0x323AF);

    /// <summary>Port of `joins_without_space`: two Chinese or Japanese words less than a glyph height apart.</summary>
    private static bool JoinWithoutSpace(string previousText, in HocrWord previous, in HocrWord next)
    {
        var before = previousText.AsSpan().TrimEnd();
        var after = next.Text.AsSpan().TrimStart();
        if (before.Length == 0 || after.Length == 0) return false;
        Rune.DecodeLastFromUtf16(before, out var last, out _);
        Rune.DecodeFromUtf16(after, out var first, out _);
        if (!IsUnspacedScriptChar(last) || !IsUnspacedScriptChar(first)) return false;
        double height = Math.Max(previous.Height, next.Height);
        return height <= 0.0 || HorizontalGap(previous, next) < height;
    }
}
