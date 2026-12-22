// Ported from crates/xberg/src/pdf/structure/pipeline/tables.rs — `TableCoverage`,
// `filter_segments_by_table_bboxes` and their text helpers. Not ported: `carried_where_printed`
// (which copy of a repeated short number a cell stands for), split numbers and formulas.
using System.Text;
using XRay.Content.Types;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// A table's footprint on a page together with the text its cells hold. Leaving a table's own text out
/// of the prose needs both: a reconstructed grid need not hold every run printed inside its box, and
/// text dropped on geometry alone was then nowhere in the document.
/// </summary>
internal sealed class PdfTableCoverage
{
    /// <summary>
    /// Length at which a run is matched against one row instead of the whole table. A shorter one is
    /// carried only by whole cell words: its digits occur by accident across two numeric cells. A
    /// longer one only by one row: each word of a sentence can occur somewhere in a table that does
    /// not hold the sentence.
    /// </summary>
    private const int MinCrossCellRunGlyphs = 8;

    private readonly BoundingBox _box;

    /// <summary>Where each row's glyphs end in <see cref="CellText"/>.</summary>
    private readonly List<int> _rowEnds = new();
    private readonly List<HashSet<string>> _rowWords = new();

    /// <summary>The rows each word occurs in, so that a run is compared with those and not with all of them.</summary>
    private readonly Dictionary<string, List<int>> _wordRows = new(StringComparer.Ordinal);
    private readonly HashSet<string> _runSequences = new(StringComparer.Ordinal);

    /// <summary>Every cell's letters and digits, in row order.</summary>
    public string CellText { get; }

    private PdfTableCoverage(BoundingBox box, IEnumerable<IReadOnlyList<string>> rows)
    {
        _box = box;
        var text = new StringBuilder();
        foreach (var row in rows)
        {
            var words = new HashSet<string>(StringComparer.Ordinal);
            foreach (string cell in row)
            {
                text.Append(Glyphs(cell));
                words.UnionWith(Words(cell));
                AddRunSequences(cell);
            }
            foreach (string word in words)
            {
                if (!_wordRows.TryGetValue(word, out var found)) _wordRows[word] = found = new List<int>();
                found.Add(_rowWords.Count);
            }
            _rowEnds.Add(text.Length);
            _rowWords.Add(words);
        }
        CellText = text.ToString();
    }

    public static List<PdfTableCoverage> Of(IEnumerable<Table> tables) =>
        tables.Where(t => t.BoundingBox is not null)
            .Select(t => new PdfTableCoverage(t.BoundingBox!, t.Cells.Count > 0
                ? t.Cells
                : t.Markdown.Split('\n').Select(line => (IReadOnlyList<string>)line.Split('|'))))
            .ToList();

    /// <summary>The segments no table both covers and holds, in their order.</summary>
    public static List<SegmentData> Uncarried(List<SegmentData> segments, List<PdfTableCoverage> tables)
    {
        if (tables.Count == 0) return segments;
        var carried = new bool[segments.Count];
        for (int i = 0; i < segments.Count; i++)
        {
            Cancel.Every(i, 0xFF);
            carried[i] = IsCarried(segments[i], tables);
        }

        // A kerning pair can split a word into two runs, neither of which is a word of the cell.
        for (int i = 0; i + 1 < segments.Count; i++)
        {
            if (carried[i] && carried[i + 1]) continue;
            SegmentData left = segments[i], right = segments[i + 1];
            if (left.Text.Length == 0 || right.Text.Length == 0
                || !char.IsLetter(left.Text[^1]) || !char.IsLetter(right.Text[0])
                || right.Text.AsSpan().Trim().ContainsAny(' ', '\t')) continue;
            float size = Math.Max(Math.Max(left.FontSize, right.FontSize), 1f);
            float gap = right.X - (left.X + left.Width);
            if (Math.Abs(left.BaselineY - right.BaselineY) > size * 0.1f || gap > size * 0.1f || gap < -size * 0.3f) continue;
            float width = right.X + right.Width - left.X;
            foreach (var table in tables)
                if (table.Covers(left.X, left.Y, width, left.Height) && table.Carries(left.Text + right.Text))
                {
                    carried[i] = carried[i + 1] = true;
                    break;
                }
        }

        var kept = new List<SegmentData>(segments.Count);
        for (int i = 0; i < segments.Count; i++)
            if (!carried[i]) kept.Add(segments[i]);
        return kept;
    }

    private static bool IsCarried(SegmentData segment, List<PdfTableCoverage> tables)
    {
        if (segment.Text.AsSpan().IsWhiteSpace()) return false;
        foreach (var table in tables)
            if (table.Covers(segment.X, segment.Y, segment.Width, segment.Height) && table.Carries(segment.Text)) return true;
        return false;
    }

    /// <summary>Whether at least half of a box lies inside the table's.</summary>
    public bool Covers(float x, float y, float width, float height)
    {
        float area = width * height;
        if (!(area > 0f)) return false;
        float left = Math.Max(x, (float)_box.X0);
        float right = Math.Min(x + width, (float)_box.X1);
        float bottom = Math.Max(y, (float)_box.Y0);
        float top = Math.Min(y + height, (float)_box.Y1);
        return left < right && bottom < top && (right - left) * (top - bottom) / area >= 0.5f;
    }

    /// <summary>Port of `carries_with`: whether the cells hold this text.</summary>
    public bool Carries(string text)
    {
        string glyphs = Glyphs(text);
        if (glyphs.Length == 0) return true;
        var words = Words(text).ToList();
        if (glyphs.Length < MinCrossCellRunGlyphs)
            return words.TrueForAll(_wordRows.ContainsKey) || _runSequences.Contains(string.Join(' ', Runs(text)));
        return IsWithinOneRow(glyphs) || AreInOneRow(words);
    }

    private bool IsWithinOneRow(string glyphs)
    {
        for (int at = 0; (at = CellText.IndexOf(glyphs, at, StringComparison.Ordinal)) >= 0; at++)
        {
            int row = _rowEnds.BinarySearch(at + 1); // the first row that ends past where the match starts
            if (at + glyphs.Length <= _rowEnds[row < 0 ? ~row : row]) return true;
        }
        return false;
    }

    private bool AreInOneRow(List<string> words)
    {
        List<int>? fewest = null;
        foreach (string word in words)
        {
            if (!_wordRows.TryGetValue(word, out var rows)) return false;
            if (fewest is null || rows.Count < fewest.Count) fewest = rows;
        }
        return fewest is not null && fewest.Exists(r => words.TrueForAll(_rowWords[r].Contains));
    }

    /// <summary>
    /// A marker or a sign can split one printed cell into pieces that are no cell words, so the runs
    /// of letters or digits a short piece may consist of are kept as well.
    /// </summary>
    private void AddRunSequences(string cell)
    {
        var runs = Runs(cell);
        for (int i = 0; i < runs.Count; i++)
        {
            string sequence = runs[i];
            for (int j = i; sequence.Length < 2 * MinCrossCellRunGlyphs; sequence += " " + runs[j])
            {
                _runSequences.Add(sequence);
                if (++j >= runs.Count) break;
            }
        }
    }

    private static List<string> Runs(string text)
    {
        var runs = new List<string>();
        int start = -1;
        for (int i = 0; i <= text.Length; i++)
        {
            bool inRun = i < text.Length && char.IsLetterOrDigit(text[i]);
            // A decimal point or a thousands mark joins the digits around it into one number.
            if (!inRun && start >= 0 && i + 1 < text.Length && text[i] is '.' or ','
                && char.IsDigit(text[i - 1]) && char.IsDigit(text[i + 1])) continue;
            if (start >= 0 && (!inRun || (text[i - 1] is not ('.' or ',') && char.IsDigit(text[i]) != char.IsDigit(text[i - 1]))))
            {
                runs.Add(text[start..i].ToLowerInvariant());
                start = -1;
            }
            if (inRun && start < 0) start = i;
        }
        return runs;
    }

    /// <summary>
    /// Port of `normalize_for_table_coverage`: letters and digits only. Cells do not keep a printed
    /// run's boundaries, and a wrapped cell has blanks the run does not.
    /// </summary>
    internal static string Glyphs(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    /// <summary>
    /// Port of `table_coverage_word`: each word's glyphs, with what stands between two digits kept,
    /// so that <c>2:42</c> does not stand in for <c>242</c>.
    /// </summary>
    private static IEnumerable<string> Words(string text)
    {
        foreach (string word in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var sb = new StringBuilder(word.Length);
            int between = -1;
            for (int i = 0; i < word.Length; i++)
            {
                char c = word[i];
                if (!char.IsLetterOrDigit(c)) { if (between < 0) between = i; continue; }
                if (between >= 0 && sb.Length > 0 && char.IsDigit(c) && char.IsDigit(sb[^1])) sb.Append(word, between, i - between);
                between = -1;
                sb.Append(char.ToLowerInvariant(c));
            }
            if (sb.Length > 0) yield return sb.ToString();
        }
    }
}
