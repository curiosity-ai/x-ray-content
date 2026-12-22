using System.Globalization;
using System.Text;

namespace XRay.Content.Internal.Excel;

/// <summary>
/// Moves a shared formula from the cell that defines it to one that repeats it: every relative A1
/// reference shifts with the cell. Counterpart of calamine's <c>expand_shared_formula</c>.
/// </summary>
internal static class SharedFormula
{
    public static string Move(string formula, int rows, int cols)
    {
        var sb = new StringBuilder(formula.Length + 8);
        int i = 0;
        while (i < formula.Length)
        {
            char c = formula[i];
            if (c is '"' or '\'')
            {
                // A string, or a quoted sheet name.
                int close = formula.IndexOf(c, i + 1);
                int end = close < 0 ? formula.Length : close + 1;
                sb.Append(formula, i, end - i);
                i = end;
            }
            else if (IsNameCharacter(c))
            {
                int end = i + 1;
                while (end < formula.Length && IsNameCharacter(formula[end])) end++;
                var word = formula.AsSpan(i, end - i);
                // A name before `(` is a function, before `!` a sheet.
                if ((end < formula.Length && formula[end] is '(' or '!') || !TryMove(word, rows, cols, sb)) sb.Append(word);
                i = end;
            }
            else
            {
                sb.Append(c);
                i++;
            }
        }
        return sb.ToString();
    }

    private static bool IsNameCharacter(char c) => char.IsLetterOrDigit(c) || c is '$' or '_' or '.';

    private static bool TryMove(ReadOnlySpan<char> word, int rows, int cols, StringBuilder sb)
    {
        int at = 0;
        bool fixedCol = word[0] == '$';
        if (fixedCol) at++;
        int col = 0, letters = at;
        while (at < word.Length && char.IsAsciiLetter(word[at]) && at - letters < 4) col = col * 26 + (word[at++] | 0x20) - 'a' + 1;
        if (at == letters || at - letters > 3) return false;
        bool fixedRow = at < word.Length && word[at] == '$';
        if (fixedRow) at++;
        if (at == word.Length || !int.TryParse(word[at..], NumberStyles.None, CultureInfo.InvariantCulture, out int row) || row == 0) return false;

        long newCol = fixedCol ? col : (long)col + cols, newRow = fixedRow ? row : (long)row + rows;
        if (newCol < 1 || newCol > 16_384 || newRow < 1 || newRow > 1_048_576)
        {
            sb.Append("#REF!");
            return true;
        }
        if (fixedCol) sb.Append('$');
        Span<char> name = stackalloc char[3];
        int length = 0;
        for (long n = newCol; n > 0; n = (n - 1) / 26) name[length++] = (char)('A' + (n - 1) % 26);
        while (length > 0) sb.Append(name[--length]);
        if (fixedRow) sb.Append('$');
        sb.Append(newRow.ToString(CultureInfo.InvariantCulture));
        return true;
    }
}
