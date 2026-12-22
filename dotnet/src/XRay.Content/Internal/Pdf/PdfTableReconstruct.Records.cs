using XRay.Content.Internal.PdfOxide.Text;
namespace XRay.Content.Internal.Pdf;

/// <summary>
/// The parts of `pdf/table_reconstruct.rs` that tell a table from prose, a bulleted list, a bibliography or a
/// program listing, and that find the header rows of a table whose records wrap over several lines.
/// </summary>
internal static partial class PdfTableReconstruct
{
    private const int MaxMergedHeaderRows = 2;
    private const int MaxRecordTableHeaderRows = 4;
    private const int MaxLabelHeaderRows = 5;
    private const int BodyShapeMinRepeats = 3;

    private const int MinHorizontalRulesForAdmission = 2;
    private const int BulletedListMinRows = 3;
    private const int BulletColumnMinLines = 3;
    private const int ReferenceListMinEntryRows = 3;
    private const int ReferenceListMinEntryRowPercent = 25;
    private const int MinRowsForProseFlowTests = 4;
    private const int LabelHeaderMaxWords = 3;
    private const int LabelHeaderMaxChars = 30;
    private const int ExclusiveValuePairMinValues = 2;

    private const int MinColumnWrapsForProse = 2;
    private const int MinWrappedLineWords = 3;
    private const int MaxUnitTailChars = 24;
    private const int MaxUnitTailWords = 4;
    private const int MinReturningLineWords = 6;

    private const int MaxRecordKeyWords = 8;
    private const int MaxRecordKeyChars = 96;
    private const int MinRecordKeyDigits = 3;
    private const int MinRecordKeyRows = 2;

    private const int RecurringNumericMinTracks = 3;
    private const int RecurringNumericMinTrackRows = 6;
    private const int RecurringNumericMinCoincidentPercent = 30;

    private const int MaxHeaderFragmentSupportDenominator = 10;
    private const int MinHeaderFragmentDataRows = 8;

    /// <summary>The trimmed text of a cell, or nothing where the row is too short to have one.</summary>
    private static string CellAt(List<string> row, int column) => column < row.Count ? row[column].Trim() : "";

    private static bool Filled(string cell) => !string.IsNullOrWhiteSpace(cell);

    private static int EmptyCells(List<List<string>> table, int column)
    {
        int empty = 0;
        for (int r = 1; r < table.Count; r++) if (CellAt(table[r], column).Length == 0) empty++;
        return empty;
    }

    // ── Where the data starts ───────────────────────────────────────────────

    private static bool StartsWithLabelRow(List<List<string>> table) =>
        table.Count > 0 && table[0].Count(Filled) >= 2 && DigitCellCount(table[0]) == 0;

    private static bool StartsWithCompleteLabelRow(List<List<string>> table) =>
        table.Count > 0 && table[0].Count > 0 && table[0].All(Filled) && DigitCellCount(table[0]) == 0;

    /// <summary>
    /// A row above the first fully numeric one that fills all but one of its digit columns is data already: a
    /// record whose last value is blank does not belong to the header.
    /// </summary>
    private static int EarliestDataRowBefore(List<List<string>> table, int firstNumericRow)
    {
        if (firstNumericRow <= MaxMergedHeaderRows) return firstNumericRow;
        var anchor = table[firstNumericRow];
        var digitColumns = Enumerable.Range(0, anchor.Count).Where(c => anchor[c].Any(char.IsAsciiDigit)).ToList();
        int required = Math.Max(digitColumns.Count - 1, 2);
        for (int r = 0; r < firstNumericRow; r++)
            if (digitColumns.Count(c => CellAt(table[r], c).Any(char.IsAsciiDigit)) >= required) return r;
        return firstNumericRow;
    }

    /// <summary>
    /// Whether the row under a label row is a record rather than a second header line: it has figures, leaves a
    /// labelled column blank, and the rows below it repeat its shape.
    /// </summary>
    private static bool SecondRowIsBodyShaped(List<List<string>> table)
    {
        if (table.Count < 2) return false;
        List<string> first = table[0], second = table[1];
        bool SameShape(List<string> row) =>
            row.Count == second.Count && row.Zip(second, (a, b) => Filled(a) == Filled(b)).All(same => same);

        return DigitCellCount(second) > 0
            && first.Zip(second, (label, cell) => Filled(label) && !Filled(cell)).Any(blank => blank)
            && !DigitCellsAreBareYears(second)
            && !LooksLikeMultilineNumericHeader(first, table.GetRange(1, 1))
            && table.Skip(2).Where(SameShape).Take(BodyShapeMinRepeats).Count() == BodyShapeMinRepeats;
    }

    private static bool DigitCellsAreBareYears(List<string> row)
    {
        var years = new List<int>();
        foreach (var cell in row.Select(c => c.Trim()).Where(c => c.Any(char.IsAsciiDigit)))
        {
            if (cell.Length != 4 || !cell.All(char.IsAsciiDigit)
                || !cell.StartsWith("19", StringComparison.Ordinal) && !cell.StartsWith("20", StringComparison.Ordinal))
                return false;
            years.Add(int.Parse(cell, System.Globalization.CultureInfo.InvariantCulture));
        }
        years.Sort();
        return years.Count >= 2 && years.Zip(years.Skip(1), (a, b) => b - a <= 1).All(ok => ok);
    }

    // ── Folding columns ─────────────────────────────────────────────────────

    private static void RemoveColumn(List<List<string>> table, int column, List<uint>? columnPositions)
    {
        foreach (var row in table) if (column < row.Count) row.RemoveAt(column);
        if (columnPositions is not null && column < columnPositions.Count) columnPositions.RemoveAt(column);
    }

    /// <summary>A labelled column that at most one data row in ten fills is a piece of its neighbour's header.</summary>
    private static bool ColumnIsAHeaderFragment(
        string headerText, int column, int columnCount, int emptyCount, int dataRowCount) =>
        headerText.Length > 0 && column > 0 && columnCount > 2 && dataRowCount >= MinHeaderFragmentDataRows
        && (dataRowCount - emptyCount) * MaxHeaderFragmentSupportDenominator <= dataRowCount;

    /// <summary>Move a column's text into the column to its left (to its right for the first column).</summary>
    private static void FoldColumnIntoNeighbour(List<List<string>> table, int column, List<uint>? columnPositions)
    {
        if (table[0].Count < 2) return;
        int target = column > 0 ? column - 1 : 1;
        foreach (var row in table)
        {
            string moved = CellAt(row, column);
            if (moved.Length > 0 && target < row.Count)
                row[target] = Filled(row[target]) ? row[target] + " " + moved : moved;
        }
        RemoveColumn(table, column, columnPositions);
    }

    /// <summary>
    /// Fold a headerless interior column to its left when it holds closing marks (`%`, `)`) of the numbers there, or
    /// a stray value that sits closer to the left column than to the right one.
    /// </summary>
    private static void FoldCoincidentFragmentColumnsLeft(List<List<string>> table, List<uint>? columnPositions)
    {
        if (table.Count < 2 || table[0].Count < 3) return;
        int dataRowCount = table.Count - 1;
        int column = 1;
        while (column + 1 < table[0].Count)
        {
            int populated = dataRowCount - EmptyCells(table, column);
            bool sparse = populated > 0 && populated * 10 <= dataRowCount;
            bool tuckedLeft = columnPositions is not null && column + 1 < columnPositions.Count
                && (ulong)AbsDiff(columnPositions[column], columnPositions[column - 1]) * 4
                   < (ulong)AbsDiff(columnPositions[column + 1], columnPositions[column]) * 3;
            int closing = 0;
            for (int r = 1; r < table.Count; r++)
            {
                string cell = CellAt(table[r], column);
                if (cell.Length > 0 && cell.All(c => c is '%' or ')' or ']' or '}')
                    && CellAt(table[r], column - 1).Any(char.IsAsciiDigit)) closing++;
            }
            bool mostlyClosing = populated > 0 && closing * 4 >= populated * 3;
            if (!Filled(table[0][column]) && (sparse && tuckedLeft || mostlyClosing))
                FoldColumnIntoNeighbour(table, column, columnPositions);
            else column++;
        }
    }

    // ── Tables whose records wrap ───────────────────────────────────────────

    /// <summary>
    /// The column that keys a table's records, or -1. Each record has its key on its first line only, so the key
    /// column is mostly blank; at least one key carries an identifier.
    /// </summary>
    private static int RecordKeyColumn(List<List<string>> dataRows, int columns)
    {
        if (columns == 0) return -1;
        var filled = dataRows.Select(row => CellAt(row, 0)).Where(cell => cell.Length > 0).ToList();
        if (filled.Count < MinRecordKeyRows || filled.Count * 2 >= dataRows.Count) return -1;
        if (ColumnWrapRows(dataRows, 0).Count > 0) return -1;
        bool keys = filled.Any(CarriesIdentifier)
            && filled.All(cell => cell.Any(char.IsLetter) && WordCount(cell) <= MaxRecordKeyWords
                                  && CharCount(cell) <= MaxRecordKeyChars);
        return keys ? 0 : -1;
    }

    /// <summary>Whether the cell's first word holds a run of three digits or more.</summary>
    private static bool CarriesIdentifier(string cell)
    {
        int run = 0;
        foreach (char c in cell.TrimStart())
        {
            if (char.IsWhiteSpace(c)) break;
            run = char.IsAsciiDigit(c) ? run + 1 : 0;
            if (run >= MinRecordKeyDigits) return true;
        }
        return false;
    }

    private static int RecordTableHeaderRows(List<List<string>> table, int column) => table.TakeWhile(row =>
    {
        int populated = row.Count(Filled);
        bool outsideKeyLabel = populated == 1 && RowReadsAsLabels(row)
            && row.Where((cell, index) => index != column && Filled(cell) && WordCount(cell) <= 2).Any();
        return (populated >= 2 || outsideKeyLabel) && !CarriesIdentifier(CellAt(row, column));
    }).Count();

    private static int HeaderRowsSpanColumns(List<List<string>> rows, int columnCount) =>
        Enumerable.Range(0, columnCount).Count(column => rows.Any(row => CellAt(row, column).Length > 0));

    private static bool RowReadsAsLabels(List<string> row)
    {
        int labels = 0, bare = 0;
        foreach (var cell in row.Where(Filled)) if (cell.Any(char.IsLetter)) labels++; else bare++;
        return labels > 0 && bare <= 1;
    }

    // ── Prose in columns ────────────────────────────────────────────────────

    /// <summary>The rows whose cell in this column runs on into the cell below it.</summary>
    private static List<int> ColumnWrapRows(List<List<string>> dataRows, int column)
    {
        var rows = new List<int>();
        for (int r = 0; r + 1 < dataRows.Count; r++)
        {
            string below = CellAt(dataRows[r + 1], column);
            if (below.Length == 0 || !char.IsLower(below[0])) continue;
            string above = CellAt(dataRows[r], column);
            if (WordCount(above) >= MinWrappedLineWords && above[^1] is not ('.' or '?' or '!' or ':' or ';')
                && !EndsWithUnitTail(above)) rows.Add(r);
        }
        return rows;
    }

    /// <summary>A label ending in its unit, `Net sales (millions of dollars)`, is complete.</summary>
    private static bool EndsWithUnitTail(string cell)
    {
        char open = cell[^1] switch { ')' => '(', ']' => '[', _ => '\0' };
        int start = open == '\0' ? -1 : cell.LastIndexOf(open);
        if (start < 0) return false;
        string inner = cell[(start + 1)..^1];

        int digits = 0;
        foreach (char c in inner)
        {
            digits = char.IsAsciiDigit(c) ? digits + 1 : 0;
            if (digits == 4) return false;
        }
        return CharCount(inner) <= MaxUnitTailChars && WordCount(inner) <= MaxUnitTailWords
            && inner.Any(c => char.IsLetter(c) || c == '%') && !inner.Contains('.')
            && !inner.StartsWith("see ", StringComparison.Ordinal) && !inner.StartsWith("cf ", StringComparison.Ordinal);
    }

    /// <summary>
    /// How many columns wrap line by line on their own. Columns of a record that wrap together on one row and stop
    /// there are a table's second line, not prose.
    /// </summary>
    private static int IndependentWrappingColumns(List<List<string>> dataRows, int columns)
    {
        var wraps = Enumerable.Range(0, columns).Select(c => ColumnWrapRows(dataRows, c).ToHashSet()).ToList();
        var sharers = new int[dataRows.Count + 1];
        var continues = new bool[dataRows.Count + 1];
        foreach (var rows in wraps)
            foreach (int row in rows)
            {
                sharers[row]++;
                if (rows.Contains(row + 1)) continues[row] = true;
            }
        return wraps.Count(rows =>
            rows.Count >= MinColumnWrapsForProse && rows.Any(row => sharers[row] < 2 || continues[row]));
    }

    /// <summary>A line that reaches the last filled column and goes on at the start of the next row.</summary>
    private static bool LineReturnsToRowStart(List<string> above, List<string> below)
    {
        int last = above.FindLastIndex(Filled), first = below.FindIndex(Filled);
        if (last < 0 || first < 0 || first >= last) return false;
        string broken = above[last].Trim();
        return !below.Skip(last).Any(Filled) && WordCount(broken) >= MinReturningLineWords
            && char.IsLower(broken[^1]) && char.IsLower(below[first].Trim()[0]);
    }

    private static bool HasRecurringNumericTracks(List<List<string>> grid)
    {
        int dataRows = grid.Count - 1;
        if (dataRows < RecurringNumericMinTrackRows) return false;
        int support = Math.Max(
            (dataRows * RecurringNumericMinCoincidentPercent + 99) / 100, RecurringNumericMinTrackRows);
        bool Numeric(int row, int column) => IsNumericValueCell(CellAt(grid[row], column));

        var recurring = Enumerable.Range(0, grid[0].Count)
            .Where(column => Enumerable.Range(1, dataRows).Count(row => Numeric(row, column)) >= support).ToList();
        return recurring.Count >= RecurringNumericMinTracks
            && Enumerable.Range(1, dataRows).Count(row =>
                recurring.Count(column => Numeric(row, column)) >= RecurringNumericMinTracks) >= support;
    }

    /// <summary>Two columns, labels on the left and mostly figures on the right.</summary>
    private static bool IsLabelValueTable(List<List<string>> grid)
    {
        if (grid.Count < 4 || grid[0].Count != 2) return false;
        int paired = 0, numeric = 0;
        foreach (var row in grid.Skip(1))
        {
            string value = CellAt(row, 1);
            if (value.Length == 0 || !CellAt(row, 0).Any(char.IsLetter)) continue;
            paired++;
            if (IsNumericValueCell(value)) numeric++;
        }
        return paired >= 3 && numeric * 100 >= paired * 60;
    }

    // ── Lists ───────────────────────────────────────────────────────────────

    private static bool IsListMarkerContent(string text) =>
        Filled(text) && SplitWhitespace(text).All(token =>
        {
            if (token.Length == 1) return token[0] is '-' or '–' or '*' || OxSideBySide.IsMarker(token[0]);
            if (token[^1] is not ('.' or ')')) return false;
            string label = token[..^1];
            return label.All(char.IsAsciiDigit) || label.Length == 1 && char.IsAsciiLetterLower(label[0]);
        });

    private static bool LooksLikeBulletedList(List<List<string>> grid)
    {
        var rows = grid.Where(row => row.Any(Filled)).ToList();
        return rows.Count >= BulletedListMinRows
            && rows.All(row => OxSideBySide.OpensBulletedItem(row.First(Filled).Trim()))
            && !rows.Any(row => row.Any(cell => cell.Any(char.IsAsciiDigit)));
    }

    /// <summary>Two or more columns that are each a bulleted list, on a slide for example.</summary>
    private static bool LooksLikeSideBySideBulletColumns(List<List<string>> grid)
    {
        var rows = grid.Where(row => row.Any(Filled)).ToList();
        if (rows.Count < BulletedListMinRows) return false;
        int bulletColumns = 0;
        for (int column = 0; column < rows.Max(row => row.Count); column++)
        {
            var cells = rows.Select(row => CellAt(row, column)).Where(Filled).ToList();
            int bullets = cells.Count(OxSideBySide.OpensBulletedItem);
            if (bullets >= BulletColumnMinLines && bullets * 2 >= cells.Count) bulletColumns++;
        }
        return bulletColumns >= 2 && !rows.Any(row => row.Any(cell => IsNumericValueCell(cell.Trim())));
    }

    private static bool LooksLikeNumberedReferenceList(List<List<string>> grid)
    {
        int entries = grid.Count(row => row.Any(OpensNumberedReference));
        return entries >= ReferenceListMinEntryRows
            && entries * 100 >= grid.Count * ReferenceListMinEntryRowPercent;
    }

    /// <summary>`[12] Knuth, D.`: a bracketed number and at least two words.</summary>
    private static bool OpensNumberedReference(string cell)
    {
        string text = cell.TrimStart();
        int close = text.IndexOf(']');
        if (close is < 2 or > 4 || text[0] != '[' || !text[1..close].All(char.IsAsciiDigit)) return false;
        string rest = text[(close + 1)..];
        string entry = rest.TrimStart();
        return entry.Length > 0 && entry.Length < rest.Length && char.IsLetter(entry[0]) && WordCount(entry) >= 2;
    }

    // ── Evidence for a table ────────────────────────────────────────────────

    /// <summary>
    /// A grid of two or three rows is too short for the prose tests to say anything, so it has to look like a table:
    /// mostly figures, or a first row of short labels in every column.
    /// </summary>
    private static bool ShortGridHasPositiveTableEvidence(List<List<string>> grid) =>
        grid.Count >= MinRowsForProseFlowTests
        || IsPredominantlyNumericShortGrid(grid)
        || grid[0].All(cell => Filled(cell) && WordCount(cell) <= LabelHeaderMaxWords
                               && CharCount(cell.Trim()) <= LabelHeaderMaxChars);

    /// <summary>
    /// The values in pairs of neighbouring labelled columns of which each row fills one, such as Debit and Credit. The
    /// blank half of such a pair is not a hole in the table.
    /// </summary>
    internal static int ExclusiveValuePairFills(List<string> header, List<List<string>> dataRows, int columns)
    {
        int fills = 0, column = 1;
        while (column + 1 < columns)
        {
            string leftLabel = CellAt(header, column), rightLabel = CellAt(header, column + 1);
            int left = 0, right = 0;
            bool pair = leftLabel.Length > 0 && rightLabel.Length > 0 && leftLabel != rightLabel;
            foreach (var row in dataRows)
            {
                if (!pair) break;
                string a = CellAt(row, column), b = CellAt(row, column + 1);
                pair = (a.Length == 0 || b.Length == 0)
                    && (a.Length == 0 || PdfTableCore.TextIsValue(a)) && (b.Length == 0 || PdfTableCore.TextIsValue(b));
                if (a.Length > 0) left++;
                if (b.Length > 0) right++;
            }
            if (pair && left >= ExclusiveValuePairMinValues && right >= ExclusiveValuePairMinValues)
            {
                fills += left + right;
                column += 2;
            }
            else column++;
        }
        return fills;
    }

    // ── Program listings ────────────────────────────────────────────────────

    /// <summary>Rows numbered 1, 2, 3, ... of which at least half hold code.</summary>
    private static bool LooksLikeLineNumberedListing(List<List<string>> grid)
    {
        var printed = grid.Where(row => row.Any(Filled)).ToList();
        if (printed.Count == 0) return false;
        int gutter = printed[0].FindIndex(Filled);
        int wrapped = 0, codeRows = 0;
        bool strong = false;
        var numbers = new List<uint>();
        foreach (var row in printed)
        {
            if (CellAt(row, gutter).Length == 0)
            {
                if (row.Count(Filled) != 1) return false;
                wrapped++;
                continue;
            }
            string text = string.Join(" ", row.Where(Filled).Select(cell => cell.Trim()));
            int space = text.IndexOf(' ');
            string number = space < 0 ? text : text[..space], code = space < 0 ? "" : text[(space + 1)..];
            if (!uint.TryParse(number, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out uint line)) return false;
            if (numbers.Count > 0 && line != numbers[^1] + 1) return false;
            numbers.Add(line);
            if (HasCodeToken(code, strongOnly: false)) codeRows++;
            strong |= HasCodeToken(code, strongOnly: true);
        }
        return numbers.Count >= 3 && codeRows * 2 >= numbers.Count && strong;
    }

    /// <summary>Whether a line of text has something only code has; <paramref name="strongOnly"/> leaves out what prose
    /// and tables use too (`=`, `end`, `return`, a parenthesis).</summary>
    internal static bool HasCodeToken(string text, bool strongOnly)
    {
        var words = SplitWhitespace(text).ToList();
        bool keyword = words.Any(word => word is "end" or "do" or "class" or "return" or "import" or "self" or "nil");
        bool strong = text.Contains("::", StringComparison.Ordinal) || text.Contains("=>", StringComparison.Ordinal)
            || text.Contains("->", StringComparison.Ordinal) || HasLineCommentSlashes(text);
        for (int i = 0; i < words.Count && !strong; i++)
        {
            string word = words[i];
            strong = word == "def"
                || word.Length > 1 && word[0] == ':' && char.IsLetter(word[1])
                || IsSnakeCaseWord(word)
                   && (keyword || word.AsSpan().ContainsAny('(', '=', ';') || IsMemberAccess(word)
                       || i + 1 < words.Count && words[i + 1][0] == '=');
        }
        return strong || !strongOnly
            && (keyword || text.AsSpan().ContainsAny("=<>(;") || words.Any(word => word[0] == '#' || IsMemberAccess(word)));
    }

    private static bool HasLineCommentSlashes(string text)
    {
        for (int i = text.IndexOf("//", StringComparison.Ordinal); i >= 0;
             i = text.IndexOf("//", i + 2, StringComparison.Ordinal))
            if (i == 0 || text[i - 1] != ':') return true;
        return false;
    }

    private static bool IsSnakeCaseWord(string word) =>
        !word.Contains('/') && word.Split('_').Count(part => part.Length > 0 && char.IsLetter(part[0])) >= 2;

    private static bool IsMemberAccess(string word)
    {
        word = word.TrimEnd(',', ';');
        return !word.Contains('/') && word.Contains('.')
            && word.Split('.').All(part => part.Length > 0 && char.IsLetter(part[0])
                && part.All(c => char.IsLetterOrDigit(c) || c is '_' or '(' or ')'));
    }
}
