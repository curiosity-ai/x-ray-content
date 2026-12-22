using System.Text;

namespace XRay.Content.Internal.Pdf;

using Piece = PdfMathPiece;

/// <summary>
/// Whether rebuilt TeX is fit to publish in place of the plain reading of its source: wrong math is
/// worse than plain prose, so a formula the layout could not structure keeps its source text.
/// Ported from <c>xberg/src/pdf/native/math_latex/reliability.rs</c>.
/// </summary>
internal static class PdfMathReliability
{
    /// <summary>
    /// One <c>_{...}</c> or <c>^{...}</c> group: its content, extent, and whether it hangs on an empty
    /// base or on nothing.
    /// </summary>
    private readonly record struct Script(string Content, bool BaseLess, int At, int End);

    /// <summary>
    /// The TeX as it is published, or null when it is not reliable. Chains of fragments are judged
    /// before punctuation scripts are written back as punctuation, because nothing links the scripts
    /// left on either side afterwards.
    /// </summary>
    public static string? Publishable(string tex)
    {
        if (FragmentsANumber(tex) || ChainsFragments(tex, ScriptGroups(tex))) return null;
        tex = WithoutPunctuationScripts(tex);
        return IsReliable(tex) ? tex : null;
    }

    internal static bool IsReliable(string tex)
    {
        if (FragmentsANumber(tex)) return false;
        for (int at = tex.IndexOf("{}", StringComparison.Ordinal); at >= 0; at = tex.IndexOf("{}", at + 2, StringComparison.Ordinal))
            if (at + 2 >= tex.Length || tex[at + 2] is not ('^' or '_')) return false;
        var scripts = ScriptGroups(tex);
        if (scripts.Exists(IsStray) || ChainsFragments(tex, scripts)) return false;
        int depth = 0;
        for (int i = 0; i < tex.Length; i++)
        {
            if (tex[i] == '{') depth++;
            else if (tex[i] == '}' && --depth < 0) return false;
            else if (tex[i] is '^' or '_' && (i == 0 || tex[i - 1] is '=' or '+' or '-' or ',' or ';' or '(' or '[')) return false;
        }
        return depth == 0;
    }

    private static bool IsPunctuation(string text) => text.All(c => c is '.' or ',' or ';' or ':');

    private static bool IsDigits(ReadOnlySpan<char> text) => text.Length > 0 && !text.ContainsAnyExceptInRange('0', '9');

    /// <summary>Whether two lone points or digits hang on no base, one right after the other.</summary>
    private static bool FragmentsANumber(string tex)
    {
        // Two consecutive `{}_{c}` links of six characters each.
        bool Link(int at) => at + 6 <= tex.Length && tex[at] == '{' && tex[at + 1] == '}' && tex[at + 2] is '_' or '^'
            && tex[at + 3] == '{' && (tex[at + 4] == '.' || char.IsAsciiDigit(tex[at + 4])) && tex[at + 5] == '}';
        for (int at = 0; at + 12 <= tex.Length; at++) if (Link(at) && Link(at + 6)) return true;
        return false;
    }

    private static List<Script> ScriptGroups(string tex)
    {
        var groups = new List<Script>();
        var open = new Stack<int>();
        for (int i = 0; i < tex.Length; i++)
        {
            if (tex[i] == '{') open.Push(i);
            else if (tex[i] == '}' && open.TryPop(out int start) && start > 0 && tex[start - 1] is '_' or '^')
            {
                int at = start - 1;
                groups.Add(new Script(tex[(start + 1)..i], at == 0 || at >= 2 && tex[at - 1] == '}' && tex[at - 2] == '{', at, i + 1));
            }
        }
        groups.Sort((a, b) => a.At.CompareTo(b.At));
        return groups;
    }

    /// <summary>
    /// Only punctuation, or an operator or list label on no base: <c>K^{\times}</c> and <c>f^{(3)}</c> are
    /// exponents of the glyph before them.
    /// </summary>
    private static bool IsStray(Script script)
    {
        string content = script.Content.Trim();
        return IsPunctuation(content)
            || script.BaseLess && (content is "\\times" or "\\div" or "\\pm" or "\\mp" or "\\cdot" or "="
                || IsDigits(Number(content)) && (content[^1] is '.' or ')' || content[0] == '('));
    }

    private static ReadOnlySpan<char> Number(string content) => content.AsSpan().TrimStart('(').TrimEnd(").");

    /// <summary>
    /// Whether base-less scripts stand one after another and two or more are pieces of a number or a
    /// label. A script nested in the one before it is part of that group.
    /// </summary>
    private static bool ChainsFragments(string tex, List<Script> scripts)
    {
        int end = -1, fragments = 0;
        foreach (var script in scripts)
        {
            if (!script.BaseLess || end > script.At) continue;
            if (end < 0 || script.At != end && !(script.At == end + 2 && tex[end] == '{' && tex[end + 1] == '}')) fragments = 0;
            end = script.End;
            string content = script.Content.Trim();
            var number = Number(content);
            if (IsDigits(number) && number.Length <= 2
                && content.All(c => char.IsAsciiDigit(c) || c is '.' or ',' or ';' or ':' or '(' or ')')) fragments++;
            if (fragments >= 2) return true;
        }
        return false;
    }

    /// <summary>Each script that is only punctuation written as that punctuation: a full stop is no subscript.</summary>
    internal static string WithoutPunctuationScripts(string tex)
    {
        var result = new StringBuilder(tex.Length);
        for (int i = 0; i < tex.Length; i++)
        {
            if (tex[i] is '_' or '^' && i + 2 < tex.Length && tex[i + 1] == '{')
            {
                int end = i + 2;
                while (end < tex.Length && tex[end] is '.' or ',' or ';' or ':') end++;
                if (end > i + 2 && end < tex.Length && tex[end] == '}')
                {
                    if (result.Length >= 2 && result[^1] == '}' && result[^2] == '{') result.Length -= 2;
                    result.Append(tex, i + 2, end - i - 2);
                    i = end;
                    continue;
                }
            }
            result.Append(tex[i]);
        }
        return result.ToString();
    }

    /// <summary>
    /// Whether a formula keeps every glyph of its rows that belongs with it: no digit going on with a
    /// script's number, no math glyph touching a script left out, no prose word inside its axis and no
    /// text-font script of a member dropped. Only the number test judges a formula that already hangs a
    /// script on no base.
    /// </summary>
    public static bool HoldsEveryGlyphInside(PdfMathFormula formula, PdfMathBaselines pieces)
    {
        float tolerance = formula.Size * PdfMathLayout.RowToleranceEm, script = formula.Size * PdfMathLayout.ScriptSizeRatio;
        bool judges = !formula.Tex.Contains("{}", StringComparison.Ordinal);
        float low = formula.Members.Min(m => m.Base), high = formula.Members.Max(m => m.Base);
        float reach = formula.Size * PdfMathLayout.SameRowEm;
        var members = formula.Members.Select(m => m.Span).ToHashSet();
        foreach (var piece in pieces.Near(Math.Min(low - tolerance, formula.Base - reach), Math.Max(high + tolerance, formula.Base + reach)))
        {
            if (piece.IsBlank || piece.Accent is not null || piece.X0 > formula.X1 + formula.Size || piece.X1 < formula.X0 - formula.Size
                || members.Contains(piece.Span)) continue;
            float centre = piece.Centre, rise = Math.Abs(piece.Base - formula.Base);
            bool within = centre > formula.X0 && centre < formula.X1;
            if (judges && within && piece.Class == PdfMathClass.Prose && piece.Size <= script && rise > tolerance && rise <= reach
                && formula.Members.Exists(m => piece.Gap(m) <= formula.Size * PdfMathLayout.ClusterGapEm)) return false;
            if (piece.Base < low - tolerance || piece.Base > high + tolerance) continue;
            var row = formula.Members.FindAll(m => Math.Abs(m.Base - piece.Base) <= tolerance);
            if (row.Count == 0) continue;
            if (judges && within && piece.Class == PdfMathClass.Prose && rise <= tolerance) return false;
            if (piece.Class != PdfMathClass.Prose && piece.Size <= script && row.Exists(m => m.Size <= script
                    && piece.Gap(m) <= formula.Size * PdfMathLayout.ClusterGapEm
                    && (judges && piece.IsMath || piece.X0 >= m.X0 && ContinuesNumber(m.Text, piece.Text)
                        || piece.X1 <= m.X1 && ContinuesNumber(piece.Text, m.Text)))) return false;
        }
        return true;
    }

    private static bool ContinuesNumber(string member, string next)
    {
        string left = member.TrimEnd(), right = next.TrimStart();
        return left.Length > 0 && char.IsAsciiDigit(left[^1]) && right.Length > 0
            && (char.IsAsciiDigit(right[0]) || right[0] is '.' or ',' && (right.Length == 1 || char.IsAsciiDigit(right[1])));
    }

    /// <summary>
    /// Whether two glyphs on a formula's axis stand further apart than TeX sets two array columns, with
    /// nothing between them and no operator, relation or punctuation on either side.
    /// </summary>
    public static bool JuxtaposesApartGlyphs(PdfMathFormula formula)
    {
        float tolerance = formula.Size * PdfMathLayout.RowToleranceEm;
        var axis = formula.Members.Where(m => m.Size > formula.Size * PdfMathLayout.ScriptSizeRatio
            && Math.Abs(m.Base - formula.Base) <= tolerance).OrderBy(m => m.X0).ToList();
        static bool Joins(ReadOnlySpan<char> text, bool end) => text.Length > 0 && (end ? text[^1] : text[0]) is var c
            && (PdfMathGlyphs.IsOperator(c) || PdfMathGlyphs.IsRelation(c) || ",;.:()[]".Contains(c));
        for (int i = 1; i < axis.Count; i++)
        {
            var (left, right) = (axis[i - 1], axis[i]);
            if (right.X0 - left.X1 > formula.Size * PdfMathLatex.WordGapEm
                && !formula.Members.Exists(m => m.X0 < right.X0 && m.X1 > left.X1 && !ReferenceEquals(m, left) && !ReferenceEquals(m, right))
                && !Joins(left.Text.AsSpan().TrimEnd(), true) && !Joins(right.Text.AsSpan().TrimStart(), false)) return true;
        }
        return false;
    }
}
