using System.Text;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// Whether a table prints a formula that the page's math rebuild wrote as TeX. No cell spells TeX, so
/// the formula is compared by the words, names and operators it prints. Ported from the formula rules
/// of <c>xberg/src/pdf/structure/pipeline/tables.rs</c>.
/// </summary>
internal sealed partial class PdfTableCoverage
{
    /// <summary>A formula of one or two glyph runs occurs inside many cells by accident.</summary>
    private const int MinFormulaCellRuns = 3;

    private static readonly Dictionary<string, char> TexOperatorGlyphs = new(StringComparer.Ordinal)
    {
        ["times"] = '\u00D7', ["div"] = '\u00F7', ["cdot"] = '\u00B7', ["pm"] = '\u00B1',
        ["mp"] = '\u2213', ["leq"] = '\u2264', ["geq"] = '\u2265', ["neq"] = '\u2260',
    };

    private static readonly HashSet<string> TexFunctionNames = new(StringComparer.Ordinal)
        { "sin", "cos", "tan", "cot", "sec", "csc", "log", "ln", "exp", "lim", "max" };

    private readonly Dictionary<string, List<int>> _glyphRows = new(StringComparer.Ordinal);
    private readonly List<List<List<string>>> _grid = new();

    private bool CarriesFormula(string tex, ref long budget)
    {
        string spelled = TexAsCellText(tex, joinScripts: false);
        if (CarriesSpelled(spelled, ref budget)) return true;
        // A fraction rebuilt from only part of the cells that hold it is a broken copy of what the grid
        // prints and is dropped; one the grid holds whole is not this grid's copy.
        var runs = AsciiRuns(Runs(spelled));
        if (tex.Contains("\\frac", StringComparison.Ordinal) && runs.Count >= MinFormulaCellRuns
            && HoldsMoreThan(runs, ref budget)) return true;
        string joined = TexAsCellText(tex, joinScripts: true);
        var joinedRuns = Runs(joined);
        return joinedRuns.Count >= MinFormulaCellRuns && !DropsACommand(tex) && EndsInSentencePunctuationOnly(joined)
            && _runIndex.TryGetValue(joinedRuns[0].Run, out var places)
            && places.Any(place => MatchesSpacedApart(_cellRuns[place.Cell], place.Position, joinedRuns));
    }

    private bool CarriesSpelled(string spelled, ref long budget)
    {
        string glyphs = Normalize(spelled);
        if (glyphs.Length == 0) return true;
        var words = spelled.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(Normalize).Where(w => w.Length > 0).ToList();
        if (glyphs.Length < MinCrossCellRunGlyphs) return words.All(_glyphRows.ContainsKey) || CellSpells(Runs(spelled));
        List<int>? shortest = null;
        bool known = true;
        foreach (string word in words)
        {
            if (!_glyphRows.TryGetValue(word, out var rows)) { known = false; break; }
            if (shortest is null || rows.Count < shortest.Count) shortest = rows;
        }
        if (known && shortest is not null
            && shortest.Any(row => words.All(word => _glyphRows[word].BinarySearch(row) >= 0))) return true;
        budget -= _rowCharacters;
        return budget > 0 && _rows.Any(row => row.Contains(glyphs, StringComparison.Ordinal));
    }

    /// <summary>
    /// Whether the smallest block of cells that holds every glyph run of a formula also holds runs the
    /// formula lacks.
    /// </summary>
    private bool HoldsMoreThan(List<string> formula, ref long budget)
    {
        var wanted = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string run in formula) wanted[run] = wanted.GetValueOrDefault(run) + 1;
        var totals = new Dictionary<string, int>(StringComparer.Ordinal);
        int columns = 0;
        foreach (var row in _grid)
        {
            columns = Math.Max(columns, row.Count);
            foreach (var cell in row) foreach (string run in cell) totals[run] = totals.GetValueOrDefault(run) + 1;
        }
        budget -= _rowCharacters;
        if (wanted.Any(w => totals.GetValueOrDefault(w.Key) < w.Value)) return false;
        bool Owned(int row, int column) => row < _grid.Count && column < _grid[row].Count && _grid[row][column].Exists(wanted.ContainsKey);
        (int Area, bool More)? best = null;
        for (int top = 0; top < _grid.Count; top++)
            for (int left = 0; left < columns; left++)
                for (int right = left; right < columns; right++)
                {
                    if (budget <= 0) return false;
                    var held = new Dictionary<string, int>(StringComparer.Ordinal);
                    int bottom = -1;
                    for (int row = top; row < _grid.Count; row++)
                    {
                        if (best is { } smallest && (row - top + 1) * (right - left + 1) > smallest.Area) break;
                        budget -= right - left + 1 + wanted.Count;
                        if (budget <= 0) return false;
                        for (int column = left; column <= right && column < _grid[row].Count; column++)
                            foreach (string run in _grid[row][column]) held[run] = held.GetValueOrDefault(run) + 1;
                        if (wanted.All(w => held.GetValueOrDefault(w.Key) >= w.Value)) { bottom = row; break; }
                    }
                    if (bottom < 0) continue;
                    // A cell without a run of the formula belongs to it only between cells that have one:
                    // a tall operator the formula lost sits in its own row of the same column.
                    int width = right - left + 1, area = (bottom - top + 1) * width, total = 0;
                    budget -= 2L * area;
                    var (firstInColumn, lastInColumn) = (new int[width], new int[width]);
                    Array.Fill(firstInColumn, int.MaxValue);
                    Array.Fill(lastInColumn, -1);
                    for (int row = top; row <= bottom; row++)
                        for (int column = left; column <= right; column++)
                            if (Owned(row, column))
                            {
                                firstInColumn[column - left] = Math.Min(firstInColumn[column - left], row);
                                lastInColumn[column - left] = row;
                            }
                    for (int row = top; row <= bottom; row++)
                    {
                        int first = int.MaxValue, last = -1;
                        for (int column = left; column <= right; column++)
                            if (Owned(row, column)) (first, last) = (Math.Min(first, column), column);
                        for (int column = left; column <= right && column < _grid[row].Count; column++)
                            if (column >= first && column <= last
                                || row >= firstInColumn[column - left] && row <= lastInColumn[column - left]) total += _grid[row][column].Count;
                    }
                    bool more = total > formula.Count;
                    if (best is not { } current || area < current.Area || area == current.Area && current.More && !more) best = (area, more);
                }
        return best?.More == true;
    }

    /// <summary>
    /// A cell's runs against a formula's, the spaces of each separator ignored: TeX sets none around a
    /// relation where the cell prints one. The separator before the first run counts, because a leading
    /// sign must be the cell's.
    /// </summary>
    private static bool MatchesSpacedApart(List<TextRun> cell, int position, List<TextRun> piece)
    {
        static string Bare(string separator) => string.Concat(separator.Where(c => !char.IsWhiteSpace(c))).Replace('\u2212', '-');
        if (cell.Count - position < piece.Count) return false;
        for (int i = 0; i < piece.Count; i++)
            if (cell[position + i].Run != piece[i].Run || Bare(cell[position + i].Separator) != Bare(piece[i].Separator)) return false;
        return true;
    }

    /// <summary>TeX spells a Greek letter as a command and a cell prints it, so only ASCII runs compare.</summary>
    private static List<string> AsciiRuns(List<TextRun> runs) =>
        runs.Where(r => r.Run.All(char.IsAsciiLetterOrDigit)).Select(r => r.Run).ToList();

    /// <summary>Whether the TeX holds a command its spelling leaves out (<c>\sqrt</c>, a Greek letter).</summary>
    private static bool DropsACommand(string tex) => tex.Split('\\').Skip(1).Any(rest =>
    {
        string name = string.Concat(rest.TakeWhile(char.IsAsciiLetter));
        return name.Length > 0 && !TexFunctionNames.Contains(name) && !TexOperatorGlyphs.ContainsKey(name);
    });

    private static bool EndsInSentencePunctuationOnly(string spelled)
    {
        for (int i = spelled.Length - 1; i >= 0 && !char.IsLetterOrDigit(spelled[i]); i--)
            if (!char.IsWhiteSpace(spelled[i]) && spelled[i] is not ('.' or ',' or ';')) return false;
        return true;
    }

    /// <summary>
    /// A formula as the words a cell would spell: sentinels, commands other than function names and
    /// operators, and script and group marks removed. With <paramref name="joinScripts"/> a script joins
    /// its base (<c>60x^{2}</c> spells <c>60x2</c>); otherwise it is a word apart.
    /// </summary>
    internal static string TexAsCellText(string text, bool joinScripts)
    {
        var result = new StringBuilder(text.Length);
        var groups = new Stack<bool>();
        bool afterScriptMark = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            bool opensScript = afterScriptMark;
            afterScriptMark = false;
            if (c == '{')
            {
                groups.Push(opensScript);
                if (!opensScript) result.Append(' ');
            }
            else if (c == '}')
            {
                if (!(groups.TryPop(out bool script) && script)) result.Append(' ');
            }
            else if (c is '^' or '_')
            {
                afterScriptMark = joinScripts;
                if (!joinScripts) result.Append(' ');
            }
            else if (PdfMathSentinels.IsSentinel(c)) result.Append(' ');
            else if (c == '\\')
            {
                int end = i + 1;
                while (end < text.Length && char.IsAsciiLetter(text[end])) end++;
                string name = text[(i + 1)..end];
                if (TexFunctionNames.Contains(name)) result.Append(name);
                else if (TexOperatorGlyphs.TryGetValue(name, out char glyph)) result.Append(' ').Append(glyph);
                result.Append(' ');
                i = end - 1;
            }
            else result.Append(c);
        }
        return result.ToString();
    }
}
