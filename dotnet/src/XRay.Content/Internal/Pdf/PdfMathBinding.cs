namespace XRay.Content.Internal.Pdf;

using Piece = PdfMathPiece;

/// <summary>The work a page's math may cost; past it the page keeps its plain reading.</summary>
internal sealed class PdfMathBudget(long steps)
{
    private long _left = steps;

    public void Spend(int steps)
    {
        if ((_left -= steps) < 0) throw new PdfMathBudgetException();
    }
}

internal sealed class PdfMathBudgetException : Exception;

/// <summary>Pieces sorted by baseline, read by baseline range.</summary>
internal sealed class PdfMathBaselines(IEnumerable<PdfMathPiece> pieces, PdfMathBudget budget)
{
    private readonly PdfMathPiece[] _pieces = pieces.OrderBy(p => p.Base).ToArray();

    public ReadOnlySpan<PdfMathPiece> Near(float low, float high)
    {
        int start = Partition(low, false), end = Math.Max(start, Partition(high, true));
        budget.Spend(end - start + 1);
        return _pieces.AsSpan(start, end - start);
    }

    private int Partition(float value, bool inclusive)
    {
        int low = 0, high = _pieces.Length;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (_pieces[middle].Base < value || inclusive && _pieces[middle].Base == value) low = middle + 1;
            else high = middle;
        }
        return low;
    }
}

/// <summary>
/// Which row a script belongs to: the baseline, size and extent of the full-size row glyph it hangs on.
/// In a column of worked lines a row's exponent sits close enough below the row above to pass as that
/// row's lower limit; such a script leaves its own row only across an axis the two rows share.
/// Ported from <c>xberg/src/pdf/native/math_latex/binding.rs</c>.
/// </summary>
internal readonly record struct PdfMathRowBinding(float Base, float Size, float X0, float X1)
{
    private const float AxisReachEm = 2f, ProseAxisReachEm = 1f;

    private static bool HasSign(Piece piece) => piece.HasRelation || piece.HasOperator;

    /// <summary>The full-size glyph whose right edge a piece hugs as a script on its own row.</summary>
    public static Piece? ScriptedBase(Piece piece, PdfMathBaselines byBase, PdfMathBaselines? prose, float largest)
    {
        float reach = Math.Max(largest, piece.Size) * PdfMathLayout.SameRowEm;
        return Find(byBase) ?? (prose is null ? null : Find(prose));

        Piece? Find(PdfMathBaselines pieces)
        {
            foreach (var at in pieces.Near(piece.Base - reach, piece.Base + reach))
            {
                float rise = Math.Abs(piece.Base - at.Base);
                if (!at.IsBlank && piece.Size <= at.Size * PdfMathLayout.ScriptSizeRatio
                    && rise > at.Size * PdfMathLayout.StructureOffsetEm && rise <= at.Size * PdfMathLayout.SameRowEm
                    && piece.X0 >= at.X1 - at.Size * PdfMathLayout.BaseReachEm
                    && piece.X0 - at.X1 <= at.Size * PdfMathLayout.ScriptReachEm) return at;
            }
            return null;
        }
    }

    public static PdfMathRowBinding? Of(Piece piece, PdfMathBaselines byBase, PdfMathBaselines prose, float largest)
    {
        if (ScriptedBase(piece, byBase, prose, largest) is not { Extension: false } root) return null;
        // Each step reaches a larger glyph, so the walk ends.
        while (ScriptedBase(root, byBase, prose, largest) is { } outer) root = outer;
        var (x0, x1) = RowExtent(root, byBase);
        return new PdfMathRowBinding(root.Base, root.Size, x0, x1);
    }

    /// <summary>
    /// Whether another piece is within this row's stacking reach, or on the far side of an axis the two
    /// rows share: a relation or operator beside them, or the prose an inline fraction sits in.
    /// </summary>
    public bool Reaches(Piece other, PdfMathBaselines byBase, PdfMathBaselines prose)
    {
        if (Math.Abs(other.Base - Base) <= Size * PdfMathLayout.StackEm) return true;
        float margin = Size * PdfMathLayout.FractionOffsetEm;
        float low = Math.Min(Base, other.Base) + margin, high = Math.Max(Base, other.Base) - margin;
        var (otherX0, otherX1) = RowExtent(other, byBase);
        return Shared(byBase.Near(low, high), this) || Shared(prose.Near(low, high), this);

        bool Shared(ReadOnlySpan<Piece> pieces, PdfMathRowBinding row)
        {
            foreach (var axis in pieces)
            {
                if (axis.IsBlank || axis.Size < row.Size * PdfMathLayout.ScriptSizeRatio) continue;
                if (PdfMathLatex.IsProblemLabel(axis.Text))
                {
                    if (PdfMathLatex.StacksBesideLabel(axis.X1, (row.X0, row.X1), (otherX0, otherX1))) return true;
                    continue;
                }
                float reach = HasSign(axis) ? AxisReachEm : axis.Class == PdfMathClass.Prose ? ProseAxisReachEm : -1f;
                if (reach > 0f && Math.Max(axis.X0, Math.Min(row.X0, otherX0)) - Math.Min(axis.X1, Math.Max(row.X1, otherX1))
                    <= row.Size * reach) return true;
            }
            return false;
        }
    }

    /// <summary>The horizontal extent of the pieces on a piece's row that chain to it within a row gap.</summary>
    private static (float, float) RowExtent(Piece piece, PdfMathBaselines byBase)
    {
        float tolerance = piece.Size * PdfMathLayout.SameRowEm, reach = piece.Size * PdfMathLatex.RowGapEm;
        var row = byBase.Near(piece.Base - tolerance, piece.Base + tolerance).ToArray();
        Array.Sort(row, (a, b) => a.X0.CompareTo(b.X0));
        float x0 = piece.X0, x1 = piece.X1;
        foreach (var other in row)
        {
            if (other.IsBlank || other.X0 < piece.X0) continue;
            if (other.X0 - x1 > reach) break;
            x1 = Math.Max(x1, other.X1);
        }
        for (int i = row.Length - 1; i >= 0; i--)
        {
            if (row[i].IsBlank || row[i].X0 >= piece.X0) continue;
            if (x0 - row[i].X1 > reach) break;
            x0 = Math.Min(x0, row[i].X0);
        }
        return (x0, x1);
    }

    /// <summary>
    /// Whether two pieces are a numerator and its denominator: stacked past a fraction part's reach of
    /// each other, sharing most of the narrower one's width, with an operator between their baselines
    /// beside them.
    /// </summary>
    public static bool StackedAcrossOperator(Piece a, Piece b, PdfMathBaselines byBase)
    {
        float size = Math.Max(a.Size, b.Size);
        var (low, high) = a.Base < b.Base ? (a, b) : (b, a);
        float rise = high.Base - low.Base;
        if (Math.Min(a.Size, b.Size) <= size * PdfMathLayout.ScriptSizeRatio || rise <= size * PdfMathLayout.StackEm
            || rise > size * PdfMathLayout.LimitEm || a.IsBlank || b.IsBlank
            || a.Overlap(b.X0, b.X1) <= PdfMathLayout.StackShare * Math.Min(a.Width, b.Width)) return false;
        float margin = size * PdfMathLayout.FractionOffsetEm, x0 = Math.Min(a.X0, b.X0), x1 = Math.Max(a.X1, b.X1);
        foreach (var axis in byBase.Near(low.Base + margin, high.Base - margin))
            if (!axis.IsBlank && axis.Size >= size * PdfMathLayout.ScriptSizeRatio && HasSign(axis)
                && Math.Max(axis.X0, x0) - Math.Min(axis.X1, x1) <= size * AxisReachEm) return true;
        return false;
    }
}

/// <summary>
/// The runs of a component. A run arrives split at font changes (<c>+3.7</c> as <c>+3</c>, a math-font
/// point and <c>7</c>), and only one of its pieces may show where it belongs.
/// Ported from <c>Runs</c> in <c>xberg/src/pdf/native/math_latex/binding.rs</c>.
/// </summary>
internal sealed class PdfMathRuns
{
    private readonly Dictionary<int, int> _before = [];
    private readonly Dictionary<int, List<int>> _after = [];

    public PdfMathRuns(List<Piece> component, PdfMathBudget budget)
    {
        var byX = component.OrderBy(p => p.X0).ToList();
        for (int i = 1; i < byX.Count; i++)
        {
            var piece = byX[i];
            budget.Spend(i);
            int at = byX.FindLastIndex(i - 1, before => before.Size == piece.Size
                && Math.Abs(before.Base - piece.Base) <= piece.Size * PdfMathLayout.RowToleranceEm
                && piece.X0 >= before.X1 - piece.Size * PdfMathLayout.AxisOverlapEm
                && piece.X0 - before.X1 <= piece.Size * PdfMathLayout.ClusterGapEm);
            if (at < 0) continue;
            _before[piece.Span] = byX[at].Span;
            if (!_after.TryGetValue(byX[at].Span, out var list)) _after[byX[at].Span] = list = [];
            list.Add(piece.Span);
        }
    }

    /// <summary>
    /// Whether a run kept out of a formula holds a piece out with it: a piece of its run on either side,
    /// up to one that joined, is blocked. A comma or semicolon ends the term.
    /// </summary>
    public bool Holds(Piece piece, Dictionary<int, Piece> bySpan, Predicate<int> joined, Predicate<Piece> blocked)
    {
        static bool Separated(Piece left, Piece right) =>
            left.Text.AsSpan().TrimEnd() is [.., ',' or ';'] || right.Text.AsSpan().TrimStart() is [',' or ';', ..];
        for (var after = piece; _before.TryGetValue(after.Span, out int span) && bySpan.TryGetValue(span, out var before); after = before)
        {
            if (Separated(before, after) || joined(before.Span)) break;
            if (blocked(before)) return true;
        }
        var ahead = new Stack<Piece>([piece]);
        while (ahead.TryPop(out var current))
        {
            if (!_after.TryGetValue(current.Span, out var spans)) continue;
            foreach (int span in spans)
            {
                if (!bySpan.TryGetValue(span, out var next) || Separated(current, next) || joined(span)) continue;
                if (blocked(next)) return true;
                ahead.Push(next);
            }
        }
        return false;
    }
}
