using System.Text;
using XRay.Content.Core;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Layout;

namespace XRay.Content.Internal.Pdf;

using Piece = PdfMathPiece;

/// <summary>One rewritten formula: the runs it replaces and the run it is written in place of.</summary>
internal sealed class PdfMathFormula
{
    public required List<Piece> Members { get; init; }
    public required int Anchor { get; init; }
    public required bool Display { get; init; }
    public required string Tex { get; set; }
    public required float X0 { get; set; }
    public required float X1 { get; set; }
    public required float Base { get; init; }
    public required float Size { get; init; }
    /// <summary>A prose run that opens with the closing brackets this formula lacks.</summary>
    public (int Span, int Count)? Closers { get; init; }
    /// <summary>A prose run that ends with the opening brackets this formula lacks.</summary>
    public (int Span, int Count)? Openers { get; init; }
}

/// <summary>
/// LaTeX for the math of a native PDF page. TeX sets math in dedicated font families, so glyphs in
/// those fonts, with the digits, brackets and operators of the text font between them, form a formula.
/// Read as prose its scripts and fraction parts scatter into single letters; this pass rebuilds each
/// formula from glyph geometry and replaces its runs with one run holding LaTeX. A page without a
/// math font is untouched, and a group whose geometry cannot be spelled keeps its source text.
/// Ported from <c>xberg/src/pdf/native/math_latex.rs</c> and <c>math_latex/evidence.rs</c>.
/// </summary>
internal static class PdfMathLatex
{
    /// <summary>Largest baseline offset of two fraction parts stretched by tall delimiters.</summary>
    private const float FractionStackEm = 1.45f;
    /// <summary>Largest horizontal gap linking two pieces of one formula row.</summary>
    public const float RowGapEm = 1.2f;
    private const float StackGapEm = 0.6f;
    /// <summary>A prose run nearer than this on the formula's line makes the formula inline.</summary>
    private const float ProseDistanceEm = 1.5f;
    private const float ProseAdjacentEm = 0.5f;
    private const float AxisMemberEm = 0.2f;
    private const float LabelGapEm = 0.15f;
    /// <summary>Wider than any space TeX sets between two glyphs of one row.</summary>
    public const float WordGapEm = 2f;
    private const float ProseBandEm = 3f;
    /// <summary>No formula has this many runs, and the row split is cubic at worst.</summary>
    private const int MaxComponentPieces = 256;
    private const int MaxNumericRuns = 3;
    private const float OverdrawEm = 0.1f;
    /// <summary>Piece comparisons one page may cost.</summary>
    private const long PageBudget = 40_000_000;

    /// <summary>The page's runs with each formula as one run of LaTeX between sentinels; the runs given when nothing changes.</summary>
    public static List<OxTextSpan> Rewrite(List<OxTextSpan> spans) => Rewrite(spans, null, sentinels: true);

    /// <summary>
    /// <see cref="Rewrite(List{OxTextSpan})"/> for plain text: a formula stands between <c>$</c> or <c>$$</c>, and a
    /// script the page's reading moved onto its base's line is placed where it was drawn (Rust <c>rewrite_page_math</c>).
    /// </summary>
    public static List<OxTextSpan> RewriteForPlainText(
        List<OxTextSpan> spans, Dictionary<(float X, float Y, float Size), float>? scriptBaselines) =>
        Rewrite(spans, scriptBaselines, sentinels: false);

    private static List<OxTextSpan> Rewrite(
        List<OxTextSpan> spans, Dictionary<(float X, float Y, float Size), float>? scriptBaselines, bool sentinels)
    {
        if (!spans.Exists(s => PdfMathGlyphs.FontOf(s.FontName) != PdfMathFont.None)) return spans;
        try
        {
            return new Page(spans, scriptBaselines, sentinels).Rewrite();
        }
        catch (PdfMathBudgetException)
        {
            return spans;
        }
    }

    private static bool IsDigits(ReadOnlySpan<char> text) => text.Length > 0 && !text.ContainsAnyExceptInRange('0', '9');

    /// <summary><c>(4)</c>, <c>(2.13)</c>, <c>(A.1)</c>, <c>(3b)</c>: a display equation's number.</summary>
    internal static bool IsEquationNumber(string text)
    {
        var inner = text.AsSpan().Trim();
        if (inner.Length < 3 || inner[0] != '(' || inner[^1] != ')') return false;
        inner = inner[1..^1].Trim();
        if (inner.Length > 0 && char.IsAsciiLetterUpper(inner[0]))
        {
            inner = inner[1..];
            if (inner is ['.', ..]) inner = inner[1..];
        }
        if (inner.Length > 0 && char.IsAsciiLetterLower(inner[^1])) inner = inner[..^1];
        while (inner.IndexOf('.') is >= 0 and var dot)
        {
            if (!IsDigits(inner[..dot])) return false;
            inner = inner[(dot + 1)..];
        }
        return IsDigits(inner);
    }

    /// <summary>A problem or equation label, no part of the formula it stands by.</summary>
    internal static bool IsProblemLabel(string text) => IsEquationNumber(text) || IsDottedNumber(text.AsSpan().Trim());

    private static bool IsDottedNumber(ReadOnlySpan<char> text) => text is [.., '.'] && IsDigits(text[..^1]);

    private static bool IsLabelPunctuation(string text) => text.AsSpan().Trim() is ['.' or ',' or ';'];

    /// <summary>A row of only a problem label and closing punctuation, set level with the bar of the fraction beside it.</summary>
    internal static bool IsLabelLine(List<Piece> row) => row.Exists(p => IsProblemLabel(p.Text))
        && row.TrueForAll(p => p.Class == PdfMathClass.Neutral && (IsProblemLabel(p.Text) || IsLabelPunctuation(p.Text)));

    /// <summary>
    /// Whether two parts stand as one fraction's right of a label: overlapping across half the narrower
    /// one and centred on each other.
    /// </summary>
    internal static bool StacksBesideLabel(float labelEnd, (float X0, float X1) below, (float X0, float X1) above)
    {
        float narrower = Math.Min(below.X1 - below.X0, above.X1 - above.X0);
        return Math.Min(below.X0, above.X0) >= labelEnd
            && Math.Min(below.X1, above.X1) - Math.Max(below.X0, above.X0) >= narrower * PdfMathLayout.StackShare
            && Math.Abs(below.X0 + below.X1 - above.X0 - above.X1) / 2f <= narrower * PdfMathLayout.StackShare;
    }

    /// <summary>Pieces as rows of one baseline, bottom to top, each left to right.</summary>
    internal static List<List<Piece>> Rows(IEnumerable<Piece> pieces, float size)
    {
        var rows = new List<List<Piece>>();
        foreach (var piece in pieces.OrderBy(p => p.Base))
        {
            if (rows.Count > 0 && Math.Abs(rows[^1][0].Base - piece.Base) <= size * PdfMathLayout.RowToleranceEm) rows[^1].Add(piece);
            else rows.Add([piece]);
        }
        return rows.ConvertAll(row => row.OrderBy(p => p.X0).ToList());
    }

    /// <summary>The row a formula is built around: one holding a relation, else one joining fractions, else the widest.</summary>
    internal static List<Piece>? AxisRow(IReadOnlyList<Piece> pieces)
    {
        float size = 0f;
        foreach (var piece in pieces) if (!piece.IsBlank && !piece.Radical) size = Math.Max(size, piece.Size);
        var lines = Rows(pieces.Where(p => !p.IsBlank && !p.Radical && p.Size >= size * PdfMathLayout.ScriptSizeRatio), size);
        List<Piece>? best = null;
        (bool, bool, float) bestRank = default;
        for (int i = 0; i < lines.Count; i++)
        {
            var rank = RowRank(lines, i, size);
            if (best is null || rank.CompareTo(bestRank) >= 0) (best, bestRank) = (lines[i], rank);
        }
        return best;
    }

    private static (bool Relation, bool JoinsFractions, float Width) RowRank(List<List<Piece>> lines, int index, float size)
    {
        var row = lines[index];
        var (x0, x1) = PdfMathLayout.Extent(row);
        var below = index > 0 ? lines[index - 1] : null;
        var above = index + 1 < lines.Count ? lines[index + 1] : null;
        bool Neighbour(List<Piece>? other) => other is not null
            && Math.Abs(other[0].Base - row[0].Base) <= size * PdfMathLayout.LimitEm && other.Exists(p => p.Overlap(x0, x1) > 0f);
        bool joins = Neighbour(below) && Neighbour(above)
            && (row.Exists(p => p.Text.Trim() is { Length: > 0 } text && text.All(c => c is '\u00D7' or '\u00F7'))
                || IsOperatorLine(row)
                || IsLabelLine(row) && StacksBesideLabel(row.Min(p => p.X1), PdfMathLayout.Extent(below!), PdfMathLayout.Extent(above!)));
        return (row.Exists(p => p.Accent is null && p.HasRelation), joins, row.Sum(p => p.Width));
    }

    /// <summary>
    /// A row of operators and punctuation led by an exercise label (<c>1.  +  +  .</c>): the bar line of
    /// an exercise that sums fractions.
    /// </summary>
    private static bool IsOperatorLine(List<Piece> row) => IsDottedNumber(row[0].Text.AsSpan().Trim())
        && row.Skip(1).All(p => p.Text.Trim() is { Length: > 0 } text
            && text.All(c => PdfMathGlyphs.IsOperator(c) || c is '.' or ',' or ';'))
        && row.Skip(1).Any(p => p.HasOperator);

    // ── evidence ────────────────────────────────────────────────────────────────────

    /// <summary>A raised script-size number right after sentence punctuation: a footnote mark, not an exponent.</summary>
    private static bool IsTrailingNoteMark(List<Piece> members)
    {
        if (members.Count < 2) return false;
        var (before, last) = (members[^2], members[^1]);
        float size = members.Max(p => p.Size);
        return IsDigits(last.Text.AsSpan().Trim()) && last.Size < size * PdfMathLayout.ScriptSizeRatio
            && last.Base > before.Base + size * PdfMathLayout.StructureOffsetEm
            && before.Text.AsSpan().TrimEnd() is [.., '.' or ',' or ';' or ':'];
    }

    /// <summary>A math-font glyph that is more than a footnote or list mark.</summary>
    private static bool HasMathEvidence(List<Piece> members) => members.Exists(p => p.IsMath && p.Text.Any(c =>
        !char.IsWhiteSpace(c) && !PdfMathGlyphs.IsUnmapped(c) && !PdfMathGlyphs.IsMark(c)
        && (char.IsLetterOrDigit(c) || PdfMathGlyphs.GreekCommand(c) is not null || PdfMathGlyphs.SymbolCommand(c) is not null
            || PdfMathGlyphs.IsRelation(c) || PdfMathGlyphs.IsOperator(c))));

    /// <summary>Scripts, stacked parts or accents: what prose assembly breaks apart.</summary>
    private static bool HasStructure(List<Piece> members, float size) => members.Exists(p =>
        Math.Abs(p.Base - members[0].Base) > size * PdfMathLayout.StructureOffsetEm
        || p.Size < size * PdfMathLayout.ScriptSizeRatio || p.Accent is not null);

    private static bool OnlyOperatorGlyphs(List<Piece> members) => members.TrueForAll(p => !p.IsMath
        || p.Text.All(c => char.IsWhiteSpace(c) || PdfMathGlyphs.IsUnmapped(c) || PdfMathGlyphs.IsOperator(c)));

    /// <summary>Several text runs that are all signed numbers: table cells, not a formula.</summary>
    private static bool ReadsAsNumericRow(List<Piece> members)
    {
        var neutral = members.FindAll(p => p.Class == PdfMathClass.Neutral);
        return neutral.Count > MaxNumericRuns && neutral.TrueForAll(p => p.Text.Any(char.IsAsciiDigit) && p.Text.All(c =>
            char.IsAsciiDigit(c) || char.IsWhiteSpace(c) || c is '.' or ',' or '%' or '\u2212' or '-' or '+'));
    }

    /// <summary>
    /// Whether the TeX of a formula with a radical can be trusted: no script without a base, no sign left
    /// bare or empty, and every degree written as one.
    /// </summary>
    private static bool RadicalTexIsSound(string tex, List<Piece> members)
    {
        if (tex.Contains("{}_", StringComparison.Ordinal) || tex.Contains("{}^", StringComparison.Ordinal)
            || tex.Contains("\\sqrt{}", StringComparison.Ordinal)) return false;
        int degrees = 0;
        for (int at = tex.IndexOf("\\sqrt", StringComparison.Ordinal); at >= 0; at = tex.IndexOf("\\sqrt", at + 5, StringComparison.Ordinal))
        {
            if (at + 5 >= tex.Length || tex[at + 5] is not ('{' or '[')) return false;
            if (tex[at + 5] == '[') degrees++;
        }
        return degrees >= members.Count(sign => sign.Radical && members.Exists(p => !p.Radical
            && p.Size <= sign.Size * PdfMathLayout.ScriptSizeRatio && p.X1 > sign.X0 && p.X0 < sign.Centre
            && Math.Abs(p.Base - sign.Base) <= sign.Size * PdfMathLayout.SameRowEm * 2f));
    }

    /// <summary>A full-size label line set above or below an expression: no script is as large as its base.</summary>
    private static bool HangsALabelLine(List<Piece> members, List<Piece> axis, float size)
    {
        var lines = new List<List<Piece>>();
        foreach (var piece in members.Where(p => !p.IsBlank && p.Accent is null && !p.Radical
                     && p.Size > size * PdfMathLayout.ScriptSizeRatio && Math.Abs(p.Base - axis[0].Base) > size * PdfMathLayout.OffAxisEm)
                 .OrderBy(p => p.Base).ThenBy(p => p.X0))
        {
            if (lines.Count > 0 && Math.Abs(piece.Base - lines[^1][0].Base) <= size * PdfMathLayout.RowToleranceEm
                && piece.Gap(lines[^1][^1]) <= size * PdfMathLayout.ClusterGapEm) lines[^1].Add(piece);
            else lines.Add([piece]);
        }
        return lines.Exists(line => line.Sum(p => p.Text.AsSpan().Trim().Length) >= 2 && IsLabelLine(line));
    }

    private static bool SpellsAnOperand(Piece piece) => piece.Text.Any(c => !PdfMathGlyphs.IsUnmapped(c)
        && !PdfMathGlyphs.IsMark(c) && (char.IsLetterOrDigit(c) || PdfMathGlyphs.GreekCommand(c) is not null));

    /// <summary>A space after a leading problem label, which would otherwise read as part of the formula.</summary>
    private static string ApartFromLabel(string tex, List<Piece> members)
    {
        if (members.Count < 2) return tex;
        var (first, next) = (members[0], members[1]);
        string label = first.Text.Trim();
        return next.X0 - first.X1 >= first.Size * LabelGapEm && IsDottedNumber(label)
            && tex.Length > label.Length && tex.StartsWith(label, StringComparison.Ordinal)
            ? $"{label}\\ {tex[label.Length..]}"
            : tex;
    }

    // ── bracket lenders ─────────────────────────────────────────────────────────────

    /// <summary>A run without its last characters, its right edge moved to the glyph before them.</summary>
    private static OxTextSpan? TrimTrailing(OxTextSpan span, int count)
    {
        int kept = span.Text.TrimEnd().Length - count;
        if (kept < 0) return null;
        var trimmed = span.Clone();
        trimmed.Text = span.Text[..kept];
        trimmed.CharWidths.Clear();
        trimmed.CharXOffsets.Clear();
        if (kept == 0) { trimmed.Bbox = new OxRect(span.Bbox.X, span.Bbox.Y, 0f, span.Bbox.Height); return trimmed; }
        var chars = OxWordExtraction.ToChars(span);
        if (chars.Count != span.Text.Length) return null;
        trimmed.Bbox = new OxRect(span.Bbox.X, span.Bbox.Y,
            Math.Max(0f, chars[kept - 1].Bbox.X + chars[kept - 1].Bbox.Width - span.Bbox.X), span.Bbox.Height);
        if (span.CharWidths.Count == span.Text.Length) trimmed.CharWidths.AddRange(span.CharWidths.Take(kept));
        if (span.CharXOffsets.Count == span.Text.Length) trimmed.CharXOffsets.AddRange(span.CharXOffsets.Take(kept));
        return trimmed;
    }

    /// <summary>A run without its first characters, its left edge moved to the next glyph.</summary>
    private static OxTextSpan? TrimLeading(OxTextSpan span, int count)
    {
        var chars = OxWordExtraction.ToChars(span);
        if (chars.Count != span.Text.Length || count >= chars.Count) return null;
        var trimmed = span.Clone();
        trimmed.Text = span.Text[count..];
        float left = chars[count].Bbox.X;
        trimmed.Bbox = new OxRect(left, span.Bbox.Y, Math.Max(0f, span.Bbox.X + span.Bbox.Width - left), span.Bbox.Height);
        trimmed.CharWidths.Clear();
        trimmed.CharXOffsets.Clear();
        if (span.CharWidths.Count == span.Text.Length) trimmed.CharWidths.AddRange(span.CharWidths.Skip(count));
        if (span.CharXOffsets.Count == span.Text.Length) trimmed.CharXOffsets.AddRange(span.CharXOffsets.Skip(count));
        return trimmed;
    }

    /// <summary>One page's rewriting, with the work it may cost.</summary>
    private sealed class Page
    {
        private readonly List<OxTextSpan> _spans;
        private readonly PdfMathBudget _budget = new(PageBudget);
        private readonly List<Piece> _pieces;
        /// <summary>A run drawn again at the same place, as fake bold does, by the run it copies.</summary>
        private readonly Dictionary<int, List<int>> _overdraws = [];
        private readonly PdfMathBaselines _all, _prose;
        private readonly float _bodySize;
        private readonly bool _sentinels;

        public Page(List<OxTextSpan> spans, Dictionary<(float X, float Y, float Size), float>? drawn, bool sentinels)
        {
            _spans = spans;
            _sentinels = sentinels;
            _pieces = WithoutOverdraws(spans.Select((s, i) => Piece.Of(i, s,
                drawn is not null && drawn.TryGetValue((s.Bbox.X, s.Bbox.Y, s.FontSize), out float y) ? y : null)).OfType<Piece>().ToList());
            _all = new PdfMathBaselines(_pieces, _budget);
            TakeTextScripts();
            var prose = _pieces.FindAll(p => p.Class == PdfMathClass.Prose);
            _prose = new PdfMathBaselines(prose, _budget);
            // The most common text size, not the largest, which is a title's.
            _bodySize = prose.GroupBy(p => p.Size).OrderByDescending(g => g.Count()).ThenByDescending(g => g.Key)
                .Select(g => g.Key).FirstOrDefault();
        }

        public List<OxTextSpan> Rewrite()
        {
            var formulas = new List<PdfMathFormula>();
            var refused = new List<Piece>();
            FindFormulas(formulas, refused);
            var replacement = new OxTextSpan?[_spans.Count];
            var removed = new bool[_spans.Count];
            OxTextSpan? Lender(int index) => replacement[index] ?? (removed[index] ? null : _spans[index]);
            foreach (var formula in formulas)
            {
                // One prose run can lend a bracket to the formula on either side of it.
                if (formula.Openers is var (before, opening) && Lender(before) is { } opener && TrimTrailing(opener, opening) is { } head)
                {
                    formula.Tex = opener.Text.TrimEnd()[^opening..] + formula.Tex;
                    formula.X0 = Math.Min(formula.X0, head.Bbox.X + head.Bbox.Width);
                    (replacement[before], removed[before]) = (string.IsNullOrWhiteSpace(head.Text) ? null : head, true);
                }
                if (formula.Closers is var (after, closing) && Lender(after) is { } closer && TrimLeading(closer, closing) is { } tail)
                {
                    formula.Tex += closer.Text[..closing];
                    formula.X1 = Math.Max(formula.X1, tail.Bbox.X);
                    (replacement[after], removed[after]) = (string.IsNullOrWhiteSpace(tail.Text) ? null : tail, true);
                }
                foreach (var piece in formula.Members)
                {
                    removed[piece.Span] = true;
                    if (_overdraws.TryGetValue(piece.Span, out var copies))
                        foreach (int copy in copies) removed[copy] = true;
                }
                replacement[formula.Anchor] = Written(formula, _spans[formula.Anchor]);
            }
            foreach (var piece in refused)
                if (replacement[piece.Span] is null && !removed[piece.Span]) replacement[piece.Span] = SetApart(piece);
            bool changed = formulas.Count > 0;
            var rewritten = new List<OxTextSpan>(_spans.Count);
            for (int i = 0; i < _spans.Count; i++)
            {
                var kept = Lender(i);
                if (kept is null) continue;
                if (!removed[i] && PdfMathGlyphs.IsRadicalGlyph(_spans[i].FontName, _spans[i].Text))
                {
                    // A sign no formula took is still a radical, not the letter of its slot.
                    if (ReferenceEquals(kept, _spans[i])) kept = kept.Clone();
                    kept.Text = kept.Text.Replace(kept.Text.Trim(), Piece.RadicalSign, StringComparison.Ordinal);
                }
                changed |= !ReferenceEquals(kept, _spans[i]);
                rewritten.Add(kept);
            }
            return changed ? rewritten : _spans;
        }

        private OxTextSpan Written(PdfMathFormula formula, OxTextSpan anchor)
        {
            var span = anchor.Clone();
            string dollars = formula.Display ? "$$" : "$";
            span.Text = _sentinels ? PdfMathSentinels.Wrap(formula.Tex, formula.Display) : dollars + formula.Tex + dollars;
            span.Bbox = new OxRect(formula.X0, formula.Base, formula.X1 - formula.X0, Math.Max(span.Bbox.Height, formula.Size));
            span.FontSize = formula.Size;
            span.TextRise = 0f;
            span.CharWidths.Clear();
            span.CharXOffsets.Clear();
            return span;
        }

        private List<Piece> WithoutOverdraws(List<Piece> pieces)
        {
            var order = pieces.OrderBy(p => p.Base).ThenBy(p => p.X0).ToList();
            var copies = new HashSet<int>();
            for (int i = 0; i < order.Count; i++)
            {
                var piece = order[i];
                if (copies.Contains(piece.Span)) continue;
                float reach = piece.Size * OverdrawEm;
                for (int j = i + 1; j < order.Count && order[j].Base - piece.Base <= reach; j++)
                {
                    _budget.Spend(1);
                    if (Math.Abs(order[j].X0 - piece.X0) > reach || order[j].Size != piece.Size
                        || !order[j].Text.AsSpan().Trim().SequenceEqual(piece.Text.AsSpan().Trim()) || !copies.Add(order[j].Span)) continue;
                    if (!_overdraws.TryGetValue(piece.Span, out var list)) _overdraws[piece.Span] = list = [];
                    list.Add(order[j].Span);
                }
            }
            return copies.Count == 0 ? pieces : pieces.FindAll(p => !copies.Contains(p.Span));
        }

        /// <summary>
        /// Takes each prose piece set as a script of a math glyph into the math (<c>des</c> of
        /// <c>H^{(g),\mathrm{des}}</c>). A lone letter of prose keeps its text script as markup.
        /// </summary>
        private void TakeTextScripts()
        {
            float largest = _pieces.Count == 0 ? 0f : _pieces.Max(p => p.Size);
            static bool ScriptsOf(Piece piece, Piece at)
            {
                float rise = Math.Abs(piece.Base - at.Base);
                return piece.Size <= at.Size * PdfMathLayout.ScriptSizeRatio && rise > at.Size * PdfMathLayout.RowToleranceEm
                    && rise <= at.Size * PdfMathLayout.SameRowEm && piece.X0 >= at.X0;
            }
            bool Reached(Piece piece)
            {
                float reach = largest * PdfMathLayout.SameRowEm;
                foreach (var at in _all.Near(piece.Base - reach, piece.Base + reach))
                {
                    if (!at.IsMath || at.IsBlank || !ScriptsOf(piece, at)) continue;
                    float rowReach = at.Size * PdfMathLayout.SameRowEm;
                    var chain = new List<Piece>();
                    foreach (var other in _all.Near(at.Base - rowReach, at.Base + rowReach))
                        if (other.Class != PdfMathClass.Prose && other.X0 < piece.X0 && ScriptsOf(other, at)) chain.Add(other);
                    float frontier = at.X1 + at.Size * (PdfMathLayout.ScriptReachEm - PdfMathLayout.ClusterGapEm);
                    bool chained = false;
                    foreach (var link in chain.OrderBy(p => p.X0))
                        if (link.X0 - frontier <= at.Size * PdfMathLayout.ClusterGapEm) (frontier, chained) = (Math.Max(frontier, link.X1), true);
                    if (piece.X0 - frontier <= at.Size * PdfMathLayout.ClusterGapEm && (chained || InMathRow(at))) return true;
                }
                return false;
            }
            foreach (var piece in _pieces.FindAll(p => p.Class == PdfMathClass.Prose && Piece.SpellsInMath(p.Text) && Reached(p)))
                piece.TakeIntoMath();
        }

        private bool InMathRow(Piece at)
        {
            float reach = at.Size * PdfMathLayout.RowToleranceEm;
            foreach (var other in _all.Near(at.Base - reach, at.Base + reach))
                if (other.Span != at.Span && other.Class != PdfMathClass.Prose && !other.IsBlank && other.Gap(at) <= at.Size * RowGapEm) return true;
            return false;
        }

        /// <summary>
        /// A refused math glyph with a space on each side where prose reaches it, so it is never read as
        /// part of the word beside it; null when no side needs one.
        /// </summary>
        private OxTextSpan? SetApart(Piece piece)
        {
            bool before = false, after = false;
            float reach = piece.Size * PdfMathLayout.SameRowEm;
            foreach (var other in _prose.Near(piece.Base - reach, piece.Base + reach))
            {
                if (other.Size <= piece.Size * PdfMathLayout.ScriptSizeRatio
                    && Math.Abs(other.Base - piece.Base) > piece.Size * PdfMathLayout.RowToleranceEm) continue;
                before |= other.X0 < piece.X0 && other.X1 > piece.X0;
                after |= other.X1 > piece.X1 && other.X0 < piece.X1;
            }
            var span = _spans[piece.Span];
            before &= !char.IsWhiteSpace(span.Text[0]);
            after &= !char.IsWhiteSpace(span.Text[^1]);
            if (!before && !after) return null;
            var apart = span.Clone();
            apart.Text = $"{(before ? " " : "")}{span.Text}{(after ? " " : "")}";
            apart.CharWidths.Clear();
            apart.CharXOffsets.Clear();
            return apart;
        }

        /// <summary>
        /// The formulas, and the math glyphs of each group whose rebuild was refused, which stay as the
        /// source's plain reading.
        /// </summary>
        private void FindFormulas(List<PdfMathFormula> formulas, List<Piece> refused)
        {
            foreach (var component in Components(_pieces.FindAll(p => p.Class != PdfMathClass.Prose)))
            {
                Cancel.ThrowIfRequested();
                var units = new Stack<List<Piece>>(SplitRows(component));
                while (units.TryPop(out var unit))
                {
                    _budget.Spend(unit.Count * unit.Count);
                    if (PdfMathLayout.SplitStrayRows(unit) is { } parts)
                    {
                        foreach (var part in parts) units.Push(part);
                        continue;
                    }
                    foreach (var group in SplitAtProse(unit))
                    {
                        var (formula, refuse) = Build(group);
                        if (formula is not null && PdfMathReliability.HoldsEveryGlyphInside(formula, _all)
                            && !PdfMathReliability.JuxtaposesApartGlyphs(formula)) formulas.Add(formula);
                        else if (formula is not null || refuse) refused.AddRange(group.FindAll(p => p.IsMath));
                    }
                }
            }
        }

        /// <summary>Pieces that sit on one formula row or stack into one formula, holding a math glyph.</summary>
        private List<List<Piece>> Components(List<Piece> candidates)
        {
            candidates = candidates.OrderBy(p => p.Base).ToList();
            var byBase = new PdfMathBaselines(candidates, _budget);
            float largest = _pieces.Count == 0 ? 0f : _pieces.Max(p => p.Size);
            var labels = new PdfMathBaselines(candidates.Where(p => IsEquationNumber(p.Text) || IsLabelPunctuation(p.Text)), _budget);
            var adjacent = candidates.ConvertAll(IsProseAdjacent);
            var bindings = candidates.ConvertAll(p => PdfMathRowBinding.Of(p, byBase, _prose, largest));
            // A pair links only within a limit's reach of the larger one, so a scan ends where the rise
            // passes that reach for every piece still ahead.
            var ahead = new float[candidates.Count + 1];
            for (int i = candidates.Count - 1; i >= 0; i--) ahead[i] = Math.Max(ahead[i + 1], candidates[i].Size);
            var parent = Enumerable.Range(0, candidates.Count).ToArray();
            int Find(int i)
            {
                while (parent[i] != i) i = parent[i] = parent[parent[i]];
                return i;
            }
            for (int i = 0; i < candidates.Count; i++)
            {
                Cancel.Every(i, 0xFF);
                var a = candidates[i];
                for (int j = i + 1; j < candidates.Count; j++)
                {
                    var b = candidates[j];
                    if (b.Base - a.Base > Math.Max(a.Size, ahead[j]) * PdfMathLayout.LimitEm) break;
                    _budget.Spend(1);
                    if (Find(i) == Find(j)) continue;
                    bool RowBound() => adjacent[i] || adjacent[j]
                        || bindings[i] is { } one && !one.Reaches(b, byBase, _prose)
                        || bindings[j] is { } two && !two.Reaches(a, byBase, _prose);
                    if (Linked(a, b, RowBound, labels) || PdfMathRowBinding.StackedAcrossOperator(a, b, byBase)) parent[Find(i)] = Find(j);
                }
            }
            return Enumerable.Range(0, candidates.Count).GroupBy(Find)
                .Select(g => g.Select(i => candidates[i]).ToList())
                .Where(g => g.Count <= MaxComponentPieces && g.Exists(p => p.IsMath)).ToList();
        }

        private bool IsProseAdjacent(Piece piece)
        {
            float reach = piece.Size * PdfMathLayout.SameRowEm / 2f;
            foreach (var other in _prose.Near(piece.Base - reach, piece.Base + reach))
                if (piece.Gap(other) <= piece.Size * ProseAdjacentEm) return true;
            return false;
        }

        private bool Linked(Piece a, Piece b, Func<bool> rowBound, PdfMathBaselines labels)
        {
            float size = Math.Max(a.Size, b.Size), rise = Math.Abs(a.Base - b.Base), gap = a.Gap(b);
            if (rise <= size * PdfMathLayout.SameRowEm) return gap <= size * RowGapEm && !ProseBetween(a, b);
            if (rise <= size * PdfMathLayout.StackEm) return gap <= size * RowGapEm && !rowBound();
            if (rise <= size * FractionStackEm && StacksAsOneFraction(a, b) && StraddlesALabel(a, b, labels)) return !rowBound();
            return rise <= size * PdfMathLayout.LimitEm && Math.Min(a.Size, b.Size) <= size * PdfMathLayout.ScriptSizeRatio
                && gap <= size * StackGapEm && !rowBound();
        }

        private static bool StacksAsOneFraction(Piece a, Piece b)
        {
            float narrower = Math.Min(a.Width, b.Width);
            return narrower > 0f && a.Overlap(b.X0, b.X1) >= narrower * PdfMathLayout.StackShare
                && Math.Abs(a.Centre - b.Centre) <= narrower * PdfMathLayout.StackShare;
        }

        /// <summary>
        /// Whether a problem label sits left of and level with the bar between two fraction parts, which
        /// proves that they are one fraction and not two rows of a display.
        /// </summary>
        private static bool StraddlesALabel(Piece a, Piece b, PdfMathBaselines labels)
        {
            float middle = (a.Base + b.Base) / 2f, tolerance = Math.Max(a.Size, b.Size) * PdfMathLayout.RowToleranceEm;
            foreach (var label in labels.Near(middle - tolerance, middle + tolerance))
                if (label.X1 <= Math.Min(a.X0, b.X0)) return true;
            return false;
        }

        private bool ProseBetween(Piece a, Piece b)
        {
            if (a.Gap(b) <= 0f) return false;
            float left = Math.Min(a.X1, b.X1), right = Math.Max(a.X0, b.X0), reach = Math.Max(a.Size, b.Size) * ProseBandEm;
            foreach (var other in _prose.Near(Math.Min(a.Base, b.Base) - reach, Math.Max(a.Base, b.Base) + reach))
                if (other.Overlap(left, right) > 0f && Math.Max(a.Bottom, b.Bottom) < other.Top
                    && Math.Min(a.Top, b.Top) > other.Bottom) return true;
            return false;
        }

        // ── rows of a component ─────────────────────────────────────────────────────

        /// <summary>
        /// A component as formulas: an axis row and the scripts and stacked parts that hang off it. A piece
        /// covering an axis glyph belongs to another row, and a script joins only the formula of the glyph
        /// it scripts. An extension-font glyph joins through its limits, so they do not wait for it.
        /// </summary>
        private List<List<Piece>> SplitRows(List<Piece> component)
        {
            var byBase = new PdfMathBaselines(component, _budget);
            float largest = component.Max(p => p.Size);
            var ownBase = new Dictionary<int, int>();
            foreach (var piece in component)
                if (PdfMathRowBinding.ScriptedBase(piece, byBase, null, largest) is { Extension: false } at) ownBase[piece.Span] = at.Span;
            var runs = new PdfMathRuns(component, _budget);
            var units = new List<List<Piece>>();
            var remaining = component;
            while (remaining.Exists(p => p.IsMath && !p.IsBlank) && AxisRow(remaining) is { } axis)
            {
                float size = axis.Max(p => p.Size), at = axis[0].Base;
                var unit = new List<Piece>(axis);
                var members = unit.Select(p => p.Span).ToHashSet();
                var pending = remaining.ToDictionary(p => p.Span);
                bool CoversAxis(Piece piece) => piece.Accent is null && !piece.Radical
                    && axis.Exists(glyph => piece.Overlap(glyph.X0, glyph.X1) > size * PdfMathLayout.AxisOverlapEm);
                bool Elsewhere(Piece piece) => ownBase.TryGetValue(piece.Span, out int other) && pending.ContainsKey(other) && !members.Contains(other);
                for (bool changed = true; changed;)
                {
                    changed = false;
                    var others = ScriptsOfOtherRows(remaining, members, size);
                    foreach (var piece in remaining)
                    {
                        _budget.Spend(axis.Count + unit.Count);
                        if (members.Contains(piece.Span) || CoversAxis(piece) || Elsewhere(piece) || others.Contains(piece.Span)
                            || runs.Holds(piece, pending, members.Contains, p => CoversAxis(p) || Elsewhere(p))
                            || !HangsOff(piece, unit, remaining, at, size)) continue;
                        members.Add(piece.Span);
                        unit.Add(piece);
                        changed = true;
                    }
                }
                remaining = remaining.FindAll(p => !members.Contains(p.Span));
                units.Add(unit);
            }
            return units;
        }

        /// <summary>
        /// The script-size pieces that script a full-size glyph of another row, with every script chained
        /// after one of them, unless they stand closer to a member of the unit being built.
        /// </summary>
        private HashSet<int> ScriptsOfOtherRows(List<Piece> remaining, HashSet<int> members, float size)
        {
            var found = new HashSet<int>();
            var scripts = remaining.FindAll(p => p.Size <= size * PdfMathLayout.ScriptSizeRatio && !members.Contains(p.Span));
            if (scripts.Count == 0) return found;
            float UnitReach(Piece piece)
            {
                _budget.Spend(remaining.Count);
                float reach = float.PositiveInfinity;
                foreach (var member in remaining)
                    if (members.Contains(member.Span) && !member.IsBlank
                        && Math.Abs(piece.Base - member.Base) <= member.Size * PdfMathLayout.SameRowEm) reach = Math.Min(reach, piece.Gap(member));
                return reach;
            }
            var queue = new Stack<Piece>();
            foreach (var piece in scripts)
            {
                _budget.Spend(remaining.Count);
                float gap = float.PositiveInfinity;
                bool scriptsOther = false;
                foreach (var other in remaining)
                {
                    if (members.Contains(other.Span) || other.IsBlank || other.Size < size * PdfMathLayout.ScriptSizeRatio
                        || piece.Base <= other.Base + size * PdfMathLayout.StructureOffsetEm
                        || piece.Base - other.Base > other.Size * PdfMathLayout.SameRowEm || piece.X0 < other.X0) continue;
                    gap = Math.Min(gap, piece.Gap(other));
                    scriptsOther |= piece.X0 - other.X1 <= size * PdfMathLayout.ScriptReachEm;
                }
                if (scriptsOther && UnitReach(piece) >= gap && found.Add(piece.Span)) queue.Push(piece);
            }
            while (queue.TryPop(out var anchor))
            {
                _budget.Spend(scripts.Count);
                foreach (var piece in scripts)
                    if (!found.Contains(piece.Span) && piece.X0 >= anchor.X0
                        && Math.Abs(piece.Base - anchor.Base) <= size * PdfMathLayout.RowToleranceEm
                        && piece.Gap(anchor) is var gap && gap <= size * PdfMathLayout.ClusterGapEm && UnitReach(piece) >= gap)
                    {
                        found.Add(piece.Span);
                        queue.Push(piece);
                    }
            }
            return found;
        }

        private static bool HangsOff(Piece piece, List<Piece> unit, List<Piece> remaining, float at, float size)
        {
            float rise = Math.Abs(piece.Base - at);
            bool Near(float reach) => unit.Exists(member => piece.Gap(member) <= size * reach);
            if (piece.IsBlank) return rise <= size * PdfMathLayout.LimitEm && Near(PdfMathLayout.LimitEm);
            if (rise <= size * PdfMathLayout.StackEm) return Near(PdfMathLayout.LimitEm);
            if (unit.Exists(member => !member.IsBlank && Math.Abs(piece.Base - member.Base) <= member.Size * PdfMathLayout.SameRowEm
                    && piece.Gap(member) <= size * PdfMathLayout.ScriptReachEm)) return true;
            // A script beside a full-size glyph on its own row belongs to that row, not to this unit's limits.
            return piece.Size <= size * PdfMathLayout.ScriptSizeRatio && rise <= size * PdfMathLayout.LimitEm
                && unit.Exists(member => Math.Abs(member.Base - at) <= size * AxisMemberEm && piece.Gap(member) <= size * StackGapEm)
                && !remaining.Exists(other => other.Span != piece.Span && other.Size > size * PdfMathLayout.ScriptSizeRatio
                    && Math.Abs(other.Base - piece.Base) <= piece.Size * PdfMathLayout.SameRowEm
                    && piece.Gap(other) <= size * PdfMathLayout.ClusterGapEm);
        }

        /// <summary>
        /// A unit split where a word of the page's prose stands inside its row with a relation on each side
        /// of it, so each half is a statement of its own.
        /// </summary>
        private List<List<Piece>> SplitAtProse(List<Piece> unit)
        {
            if (AxisRow(unit) is not { } axis) return [unit];
            float size = unit.Max(p => p.Size), tolerance = size * PdfMathLayout.RowToleranceEm;
            var (left, right) = PdfMathLayout.Extent(unit);
            var boundaries = new List<float>();
            foreach (var word in _prose.Near(axis[0].Base - tolerance, axis[0].Base + tolerance))
            {
                float centre = word.Centre;
                if (centre > left && centre < right && word.Text.Count(char.IsLetter) >= 2
                    && axis.Exists(p => p.X1 <= centre && p.HasRelation) && axis.Exists(p => p.X0 >= centre && p.HasRelation)) boundaries.Add(centre);
            }
            return boundaries.Count == 0 ? [unit]
                : unit.GroupBy(p => boundaries.Count(b => b < p.Centre)).OrderBy(g => g.Key).Select(g => g.ToList()).ToList();
        }

        // ── one formula ─────────────────────────────────────────────────────────────

        /// <summary>
        /// A group as a formula; neither a formula nor refused when it is no math. A group whose radical
        /// cannot be read is read again with the sign as the letter of its slot.
        /// </summary>
        private (PdfMathFormula? Formula, bool Refused) Build(List<Piece> members)
        {
            var built = BuildOnce(members);
            return built.Refused && members.Exists(p => p.Radical) ? BuildOnce(members.ConvertAll(p => p.WithoutRadical())) : built;
        }

        private (PdfMathFormula? Formula, bool Refused) BuildOnce(List<Piece> source)
        {
            var members = source.OrderBy(p => p.X0).ToList();
            while (members.Count > 0 && members[^1] is { Class: PdfMathClass.Neutral } last && IsEquationNumber(last.Text)) members.RemoveAt(members.Count - 1);
            while (IsTrailingNoteMark(members)) members.RemoveAt(members.Count - 1);
            if (!HasMathEvidence(members)) return (null, false);
            float size = members.Max(p => p.Size);
            var (x0, x1) = PdfMathLayout.Extent(members);
            float top = members.Max(p => p.Top), bottom = members.Min(p => p.Bottom), band = size * ProseBandEm;
            bool display = true;
            foreach (var other in _prose.Near(bottom - band, top + band))
                if (other.Bottom < top && other.Top > bottom && Math.Max(other.X0, x0) - Math.Min(other.X1, x1) < size * ProseDistanceEm) { display = false; break; }
            bool structured = HasStructure(members, size), related = members.Exists(p => p.HasRelation);
            if (!structured && !(display && (related || members.Exists(p => p.HasOperator)))
                || !structured && !related && (OnlyOperatorGlyphs(members) || ReadsAsNumericRow(members))
                || AxisRow(members) is not { } axis) return (null, false);
            if (PdfMathLayout.GroupTex(members, 0) is not { } tex) return (null, true);
            tex = ApartFromLabel(tex, members);
            // A group of script-size cell fragments around a lone sign would invent a formula from scraps.
            if (HangsALabelLine(members, axis, size)
                || size <= _bodySize * PdfMathLayout.ScriptSizeRatio && !axis.Exists(SpellsAnOperand)
                    && !(tex.Contains("\\frac", StringComparison.Ordinal) && members.Exists(SpellsAnOperand))
                || PdfMathReliability.Publishable(tex) is not { } published
                || members.Exists(p => p.Radical) && !RadicalTexIsSound(published, members)) return (null, true);
            if (published.Length == 0) return (null, false);
            var anchor = axis.MinBy(p => p.X0)!;
            return (new PdfMathFormula
            {
                Members = members, Anchor = anchor.Span, Base = anchor.Base, Display = display, Tex = published,
                X0 = x0, X1 = x1, Size = size,
                Closers = display ? null : Lent(members, x1, anchor.Base, size, true),
                Openers = display ? null : Lent(members, x0, anchor.Base, size, false),
            }, false);
        }

        /// <summary>
        /// The prose run beside an inline formula that holds the brackets the formula is missing, and how
        /// many of them it lends: <c>Therefore (</c> before <c>x+3y)^{2}</c> lends its <c>(</c>.
        /// </summary>
        private (int, int)? Lent(List<Piece> members, float edge, float at, float size, bool closing)
        {
            int parens = 0, brackets = 0;
            foreach (var piece in members)
                foreach (char c in piece.Text)
                {
                    parens += c == '(' ? 1 : c == ')' ? -1 : 0;
                    brackets += c == '[' ? 1 : c == ']' ? -1 : 0;
                }
            if (!closing) (parens, brackets) = (-parens, -brackets);
            if (parens <= 0 && brackets <= 0) return null;
            float reach = size * PdfMathLayout.StructureOffsetEm;
            Piece? beside = null;
            foreach (var piece in _prose.Near(at - reach, at + reach))
            {
                float gap = closing ? piece.X0 - edge : edge - piece.X1;
                if (gap >= -size * PdfMathLayout.AxisOverlapEm && gap <= size * PdfMathLayout.ClusterGapEm
                    && (beside is null || (closing ? piece.X0 < beside.X0 : piece.X1 >= beside.X1))) beside = piece;
            }
            if (beside is null) return null;
            string text = closing ? beside.Text : beside.Text.TrimEnd();
            int count = 0;
            for (; count < text.Length; count++)
            {
                char c = closing ? text[count] : text[^(count + 1)];
                if (c == (closing ? ')' : '(') && parens > 0) parens--;
                else if (c == (closing ? ']' : '[') && brackets > 0) brackets--;
                else break;
            }
            return count > 0 ? (beside.Span, count) : null;
        }
    }
}
