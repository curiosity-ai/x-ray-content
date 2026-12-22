using System.Text;

namespace XRay.Content.Internal.Pdf;

using Piece = PdfMathPiece;

/// <summary>
/// Spells a formula's pieces as LaTeX from their layout: the axis row, scripts hung on their bases,
/// numerators over denominators, limits, accents and radicals.
/// Ported from <c>xberg/src/pdf/native/math_latex/layout.rs</c>.
/// </summary>
internal static class PdfMathLayout
{
    /// <summary>A glyph below this fraction of the formula's largest size is a script or limit.</summary>
    public const float ScriptSizeRatio = 0.85f;
    /// <summary>Baseline offset within which two pieces share a row or one scripts the other.</summary>
    public const float SameRowEm = 0.6f;
    /// <summary>Largest baseline offset of a fraction part from its axis.</summary>
    public const float StackEm = 1.1f;
    /// <summary>Largest baseline offset of a big operator's limit from the axis.</summary>
    public const float LimitEm = 1.6f;
    public const float RowToleranceEm = 0.12f;
    /// <summary>Overlap at which a piece covers an axis glyph.</summary>
    public const float AxisOverlapEm = 0.1f;
    public const float OffAxisEm = 0.05f;
    public const float FractionOffsetEm = 0.3f;
    /// <summary>TeX's null delimiter space keeps a fraction this far from the glyph before it.</summary>
    private const float FractionLeftGapEm = 0.08f;
    private const float LimitOffsetEm = 0.8f;
    /// <summary>Largest gap between the pieces of one script or fraction part.</summary>
    public const float ClusterGapEm = 0.35f;
    /// <summary>Wider than the thin space TeX sets, as wide as most of a text font's word space.</summary>
    private const float WordSpaceEm = 0.2f;
    /// <summary>Largest gap between a script and its base.</summary>
    public const float ScriptReachEm = 0.6f;
    /// <summary>How far a script may start left of its base's left edge.</summary>
    public const float BaseReachEm = 0.15f;
    /// <summary>Baseline offset that counts as a script or stacked part.</summary>
    public const float StructureOffsetEm = 0.1f;
    /// <summary>Share of the narrower part a numerator and denominator overlap by.</summary>
    public const float StackShare = 0.5f;
    private const float AccentShare = 0.5f;
    private const float LimitShare = 0.3f;
    private const float CollisionShare = 0.5f;
    /// <summary>Nesting depth past which a group is spelled flat.</summary>
    private const int MaxDepth = 6;

    /// <summary>A LaTeX writer that separates a command word from a following letter.</summary>
    private sealed class Tex
    {
        public readonly StringBuilder Out = new();
        public bool AfterCommand;

        public void Push(string tex, bool command)
        {
            if (tex.Length == 0) return;
            if (AfterCommand && char.IsAsciiLetter(tex[0])) Out.Append(' ');
            Out.Append(tex);
            AfterCommand = command;
        }

        public void Raw(string tex)
        {
            Out.Append(tex);
            AfterCommand = false;
        }
    }

    private static void SpellText(Tex tex, string text, PdfMathFont font)
    {
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < words.Length; i++)
        {
            if (i > 0 && !tex.AfterCommand && SeparatesWords(
                    i > 1 ? words[i - 2] : null, words[i - 1], words[i], i + 1 < words.Length ? words[i + 1] : null, tex.Out))
                tex.Raw("\\ ");
            SpellRun(tex, words[i], font);
        }
    }

    private static void SpellRun(Tex tex, string text, PdfMathFont font)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (font != PdfMathFont.None || !char.IsAsciiLetter(text[i]))
            {
                var (spelled, command) = PdfMathGlyphs.Spell(text[i], font);
                tex.Push(spelled, command);
                continue;
            }
            int end = i + 1;
            while (end < text.Length && char.IsAsciiLetter(text[end])) end++;
            string word = text[i..end];
            if (PdfMathGlyphs.OperatorNames.Contains(word)) tex.Push("\\" + word, true);
            else tex.Push(word.Length > 1 ? $"\\mathrm{{{word}}}" : word, false);
            i = end - 1;
        }
    }

    private static (string Tex, bool Command) SpellPiece(Piece piece)
    {
        var tex = new Tex();
        SpellText(tex, piece.Text, piece.Font);
        return (tex.Out.ToString(), tex.AfterCommand);
    }

    private enum Kind
    {
        Base,
        Fraction,
        Limits,
        /// <summary>The empty base of a script cluster no glyph of the row is near enough to carry.</summary>
        Orphan,
    }

    /// <summary>One element of a formula row with the scripts it carries.</summary>
    private sealed class Item(float x0, float x1, Kind kind)
    {
        public readonly float X0 = x0, X1 = x1;
        public readonly Kind Kind = kind;
        public Piece? Piece;
        public List<Piece> Upper = [], Lower = [];
        public List<string> Accents = [];
        public List<Piece> Subscripts = [], Superscripts = [];

        public bool IsBigOperator => Piece?.Text.TrimEnd() is { Length: > 0 } text
            && text[^1] is '\u2211' or '\u220F' or '\u222B' or '\u22C3' or '\u22C2' or '\u2210' or '\u222E';
    }

    /// <summary>
    /// A group of pieces as one LaTeX expression, or null when axis glyphs are drawn over each other
    /// (two rows mixed into one) or a problem label would hang on nothing. A script cluster with no
    /// base in reach is written on an empty base where it stands.
    /// </summary>
    public static string? GroupTex(IReadOnlyList<Piece> pieces, int depth) =>
        Arrange(pieces, depth, out string? tex, out var items, out float size, out _) ? WriteItems(items!, depth, size) : tex;

    /// <summary>
    /// Lays a group out as items. False when it reduces to <paramref name="tex"/> without a layout, or
    /// (with a null <paramref name="tex"/>) cannot be spelled.
    /// </summary>
    private static bool Arrange(
        IReadOnlyList<Piece> pieces, int depth, out string? tex, out List<Item>? items, out float size,
        out List<Piece> glyphs)
    {
        (tex, items, size, glyphs) = ("", null, 0f, []);
        var visible = pieces.Where(p => !p.IsBlank).ToList();
        if (visible.Count == 0) return false;
        if (depth >= MaxDepth) { tex = FlatTex(visible); return false; }
        size = visible.Max(p => p.Size);
        (var accents, glyphs) = SplitAccents(visible, size);
        if (PdfMathLatex.AxisRow(glyphs) is not { } axis) { tex = FlatTex(visible); return false; }
        if (AxisGlyphsCollide(axis)) { tex = null; return false; }

        float at = axis[0].Base, em = size;
        var onRow = new HashSet<Piece>(axis, ReferenceEqualityComparer.Instance);
        var rest = glyphs.FindAll(p => !onRow.Contains(p));
        items = axis.ConvertAll(p => new Item(p.X0, p.X1, Kind.Base) { Piece = p });
        List<Piece> above = [], below = [];
        foreach (var piece in rest)
        {
            bool? side = NestedScriptSide(piece, rest, axis, at, em);
            if (side is null && (Math.Abs(piece.Base - at) <= em * OffAxisEm
                    || (piece.Radical && CoversAxisRadicand(piece, axis, glyphs, em))))
                items.Add(new Item(piece.X0, piece.X1, Kind.Base) { Piece = piece });
            else (side ?? piece.Base > at ? above : below).Add(piece);
        }
        foreach (var item in items)
            item.Accents = accents.Where(a => ReferenceEquals(a.Target, item.Piece)).Select(a => a.Command).ToList();

        var (upper, lower) = PairStacks(ref items, Clusters(above, axis, em), Clusters(below, axis, em), axis, at, em);
        if (AttachScripts(ref items, upper, lower, em)) return true;
        tex = null;
        return false;
    }

    /// <summary>
    /// The unit split into the rows it would write as scripts of nothing and the rest, each to be read
    /// on its own; null when it has none or is nothing else. Such a script holds a full-size glyph; an
    /// extension-font glyph, a label and punctuation stay with the formula.
    /// </summary>
    public static List<List<Piece>>? SplitStrayRows(List<Piece> unit)
    {
        if (!Arrange(unit, 0, out _, out var items, out float size, out var members)
            || members.Exists(p => p.Accent is null && p.HasRelation)) return null;
        var groups = new List<(float X1, List<Piece> Pieces)>();
        var marks = new List<Item>();
        foreach (var item in items!)
        {
            if (item.Kind != Kind.Orphan) continue;
            var scripts = item.Subscripts.Concat(item.Superscripts).ToList();
            if (scripts.Exists(p => !p.Extension && !p.IsBlank && p.Size >= size * ScriptSizeRatio
                    && (p.HasOperator || p.Text.Any(char.IsLetterOrDigit)) && !PdfMathLatex.IsProblemLabel(p.Text)))
                groups.Add((item.X1, scripts));
            else marks.Add(item);
        }
        foreach (var item in marks)
        {
            int at = groups.FindIndex(g => item.X0 >= g.X1 - size * BaseReachEm && item.X0 - g.X1 <= size * ScriptReachEm);
            if (at >= 0) groups[at].Pieces.AddRange(item.Subscripts.Concat(item.Superscripts));
        }
        var stray = new HashSet<int>(groups.SelectMany(g => g.Pieces).Select(p => p.Span));
        if (groups.Count == 0 || unit.TrueForAll(p => stray.Contains(p.Span))) return null;
        var parts = groups.ConvertAll(g =>
        {
            var spans = new HashSet<int>(g.Pieces.Select(p => p.Span));
            return unit.FindAll(p => spans.Contains(p.Span));
        });
        parts.Add(unit.FindAll(p => !stray.Contains(p.Span)));
        return parts;
    }

    /// <summary>
    /// The side of the axis (true above) of the script a sign on the axis band scripts in turn: TeX
    /// raises the <c>+</c> of <c>c_{K^{+}}</c> from its lowered index to about the axis baseline, where
    /// it would read as an operator after the subscript.
    /// </summary>
    private static bool? NestedScriptSide(Piece piece, List<Piece> rest, List<Piece> axis, float at, float size)
    {
        if (piece.Size > size * ScriptSizeRatio || piece.Radical
            || piece.Text.Trim() is not ("+" or "\u2212" or "-" or "\u00B1" or "\u2213")
            || Math.Abs(piece.Base - at) > size * OffAxisEm) return null;
        Piece? best = null;
        foreach (var parent in rest)
        {
            float parentRise = parent.Base - at, rise = piece.Base - parent.Base;
            if (ReferenceEquals(parent, piece) || parent.Size > size * ScriptSizeRatio || piece.Size > parent.Size
                || Math.Abs(parentRise) <= size * OffAxisEm || piece.X0 < parent.X1 - size * AxisOverlapEm
                || piece.X0 - parent.X1 > size * ClusterGapEm || Math.Abs(rise) <= parent.Size * StructureOffsetEm
                || rise > 0f == parentRise > 0f || Math.Abs(piece.Base - at) >= Math.Abs(parentRise)
                || best is not null && piece.X0 - parent.X1 >= piece.X0 - best.X1) continue;
            bool between = axis.Concat(rest.Where(g => Math.Abs(g.Base - at) <= size * OffAxisEm))
                .Any(g => g.Overlap(parent.X1, piece.X0) > size * AxisOverlapEm);
            if (!between) best = parent;
        }
        return best is null ? null : best.Base > at;
    }

    /// <summary>
    /// Whether the axis row carries the radicand of a radical sign drawn off the axis: a glyph of the
    /// row, or another radical sign that has it in turn, starts right after it.
    /// </summary>
    private static bool CoversAxisRadicand(Piece radical, List<Piece> axis, List<Piece> glyphs, float size)
    {
        bool Reaches(Piece from, Piece to) =>
            to.X0 >= from.X1 - size * AxisOverlapEm && to.X0 - from.X1 <= size * ClusterGapEm;
        Piece? current = radical;
        for (int i = 0; i < MaxDepth && current is not null; i++)
        {
            var from = current;
            if (axis.Exists(glyph => Reaches(from, glyph))) return true;
            current = glyphs.Find(next => next.Radical && !ReferenceEquals(next, from) && Reaches(from, next));
        }
        return false;
    }

    /// <summary>Two axis glyphs sharing most of their width: one row drawn over another, not a formula.</summary>
    private static bool AxisGlyphsCollide(List<Piece> axis)
    {
        for (int i = 1; i < axis.Count; i++)
        {
            float narrower = Math.Min(axis[i - 1].Width, axis[i].Width);
            if (narrower > 0f && axis[i - 1].Overlap(axis[i].X0, axis[i].X1) > narrower * CollisionShare) return true;
        }
        return false;
    }

    private static string FlatTex(List<Piece> pieces)
    {
        var tex = new Tex();
        foreach (var piece in pieces.OrderBy(p => p.X0)) SpellText(tex, piece.Text, piece.Font);
        return tex.Out.ToString();
    }

    private static (List<(Piece Target, string Command)>, List<Piece>) SplitAccents(List<Piece> pieces, float size)
    {
        var accents = new List<(Piece, string)>();
        var glyphs = new List<Piece>();
        foreach (var piece in pieces)
        {
            var target = piece.Accent is null ? null : pieces.Where(other => other.Accent is null
                    && other.Overlap(piece.X0, piece.X1) >= piece.Width * AccentShare
                    && piece.Base >= other.Base - size * StructureOffsetEm && piece.Base <= other.Base + size)
                .MinBy(other => piece.Base - other.Base);
            if (target is null) glyphs.Add(piece);
            else accents.Add((target, piece.Accent!));
        }
        return (accents, glyphs);
    }

    public static (float X0, float X1) Extent(IEnumerable<Piece> pieces)
    {
        float x0 = float.PositiveInfinity, x1 = float.NegativeInfinity;
        foreach (var piece in pieces) (x0, x1) = (Math.Min(x0, piece.X0), Math.Max(x1, piece.X1));
        return (x0, x1);
    }

    /// <summary>
    /// Off-axis pieces as runs of one baseline (a script, a numerator, a limit). A run that opens with
    /// a script of an axis glyph takes no full-size glyph set off its baseline: a numerator can start
    /// right after the exponent before it.
    /// </summary>
    private static List<List<Piece>> Clusters(List<Piece> pieces, List<Piece> axis, float size)
    {
        bool FullSize(Piece piece) => piece.Size >= size * ScriptSizeRatio;
        var clusters = new List<List<Piece>>();
        float end = 0f;
        bool scriptsOnly = false;
        foreach (var piece in pieces.OrderBy(p => p.X0))
        {
            if (clusters.Count > 0 && piece.X0 - end <= size * ClusterGapEm
                && Math.Abs(piece.Base - clusters[^1][0].Base) <= size * SameRowEm
                && !(scriptsOnly && FullSize(piece)
                    && Math.Abs(piece.Base - clusters[^1][0].Base) > size * StructureOffsetEm))
            {
                clusters[^1].Add(piece);
                end = Math.Max(end, piece.X1);
                scriptsOnly &= !FullSize(piece);
                continue;
            }
            clusters.Add([piece]);
            end = piece.X1;
            scriptsOnly = !FullSize(piece) && axis.Exists(glyph =>
                piece.X0 >= glyph.X1 - size * BaseReachEm && piece.X0 - glyph.X1 <= size * ScriptReachEm);
        }
        return clusters;
    }

    /// <summary>
    /// Pairs numerators with denominators, and upper with lower limits, that stand in a gap of the
    /// axis. Returns the clusters left unpaired.
    /// </summary>
    private static (List<List<Piece>>, List<List<Piece>>) PairStacks(
        ref List<Item> items, List<List<Piece>> above, List<List<Piece>> below, List<Piece> axis, float at, float size)
    {
        var unpaired = new List<List<Piece>>();
        foreach (var upper in above)
        {
            float lowest = upper.Min(p => p.Base);
            var known = items;
            int partner = lowest >= at + size * FractionOffsetEm
                ? below.FindIndex(lower => StacksWith(upper, lower, axis, known, at, size))
                : -1;
            if (partner < 0) { unpaired.Add(upper); continue; }
            var lower = below[partner];
            below.RemoveAt(partner);
            bool small = upper.Concat(lower).All(p => p.Size <= size * ScriptSizeRatio);
            bool far = lowest > at + size * LimitOffsetEm && lower.Max(p => p.Base) < at - size * LimitOffsetEm;
            var (x0, x1) = Extent(upper.Concat(lower));
            items.Add(new Item(x0, x1, small && far ? Kind.Limits : Kind.Fraction) { Upper = upper, Lower = lower });
        }
        items = items.OrderBy(i => i.X0).ToList();
        return (unpaired, below);
    }

    private static bool StacksWith(
        List<Piece> upper, List<Piece> lower, List<Piece> axis, List<Item> items, float at, float size)
    {
        // A run of nothing but operators is no fraction part: under a table value it is the next row's dash.
        static bool LoneOperator(List<Piece> part) =>
            part.TrueForAll(p => p.Text.All(c => char.IsWhiteSpace(c) || PdfMathGlyphs.IsOperator(c)));
        if (lower.Max(p => p.Base) > at - size * FractionOffsetEm || LoneOperator(upper) || LoneOperator(lower)) return false;
        var (ux0, ux1) = Extent(upper);
        var (lx0, lx1) = Extent(lower);
        if (Math.Min(ux1, lx1) - Math.Max(ux0, lx0) <= StackShare * Math.Min(ux1 - ux0, lx1 - lx0)) return false;
        float x0 = Math.Min(ux0, lx0), x1 = Math.Max(ux1, lx1);
        if (axis.Exists(glyph => glyph.Overlap(x0, x1) > size * AxisOverlapEm)) return false;
        // A script stack hugs its base; a fraction keeps the null delimiter space from it.
        float left = float.NegativeInfinity;
        foreach (var item in items)
            if (item.Kind == Kind.Base && item.X1 <= x0 + size * AxisOverlapEm) left = Math.Max(left, item.X1);
        return x0 - left >= size * FractionLeftGapEm;
    }

    /// <summary>
    /// Hangs each unpaired cluster on the item it scripts, or on an empty base at its own position.
    /// False when such a cluster is a full-size problem label: the group cannot be spelled.
    /// </summary>
    private static bool AttachScripts(ref List<Item> items, List<List<Piece>> above, List<List<Piece>> below, float size)
    {
        var orphans = new List<Item>();
        foreach (var (cluster, superscript) in above.Select(c => (c, true)).Concat(below.Select(c => (c, false))))
        {
            var (x0, x1) = Extent(cluster);
            int target = items.FindIndex(i =>
                i.IsBigOperator && Math.Min(x1, i.X1) - Math.Max(x0, i.X0) > LimitShare * (x1 - x0));
            if (target < 0) target = items.FindLastIndex(i => i.X0 <= x0 + size * BaseReachEm);
            Item item;
            if (target >= 0 && x0 - items[target].X1 <= size * ScriptReachEm) item = items[target];
            else
            {
                if (cluster.TrueForAll(p => p.Size > size * ScriptSizeRatio) && PdfMathLatex.IsLabelLine(cluster)) return false;
                orphans.Add(item = new Item(x0, x1, Kind.Orphan));
            }
            (superscript ? item.Superscripts : item.Subscripts).AddRange(cluster);
        }
        if (orphans.Count > 0) items = items.Concat(orphans).OrderBy(i => i.X0).ToList();
        return true;
    }

    /// <summary>The pieces of one script, or the two rows of a fraction set where a script goes.</summary>
    private static string? GroupScripts(List<Piece> pieces, int depth)
    {
        if (StackedScriptRows(pieces) is not { } rows) return GroupTex(pieces, depth + 1);
        return GroupTex(rows.Upper, depth + 2) is { } numerator && GroupTex(rows.Lower, depth + 2) is { } denominator
            ? $"\\frac{{{numerator}}}{{{denominator}}}"
            : null;
    }

    private static (List<Piece> Upper, List<Piece> Lower)? StackedScriptRows(List<Piece> pieces)
    {
        if (pieces.Count < 2) return null;
        float size = pieces.Max(p => p.Size);
        if (pieces.Exists(p => Math.Abs(p.Size - size) > size * 0.01f || p.HasRelation)) return null;
        var rows = PdfMathLatex.Rows(pieces, size);
        if (rows.Count != 2) return null;
        var (lower, upper) = (rows[0], rows[1]);
        float rise = upper[0].Base - lower[0].Base;
        if (rise < FractionOffsetEm * size || rise > StackEm * size) return null;
        var (lx0, lx1) = Extent(lower);
        var (ux0, ux1) = Extent(upper);
        float narrower = Math.Min(lx1 - lx0, ux1 - ux0);
        if (narrower <= 0f || Math.Min(lx1, ux1) - Math.Max(lx0, ux0) < narrower * StackShare
            || Math.Abs(lx0 + lx1 - (ux0 + ux1)) / 2f > narrower * StackShare) return null;
        return (upper, lower);
    }

    /// <summary>
    /// Each item with its scripts. Two numbers a wide gap apart on one row are two quantities, so a
    /// thin space keeps them apart; two words a word space apart keep a control space.
    /// </summary>
    private static string? WriteItems(List<Item> items, int depth, float size)
    {
        var tex = new Tex();
        var radicals = new Radicals();
        float previousX1 = float.NegativeInfinity;
        Piece? BaseAt(int index) => index >= 0 && index < items.Count ? items[index].Piece : null;
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            float gap = item.X0 - previousX1;
            previousX1 = item.X1;
            if (GroupScripts(item.Subscripts, depth) is not { } subscript
                || GroupScripts(item.Superscripts, depth) is not { } superscript
                || !RadicalContextIsReadable(items, i)
                || SpellItem(item, subscript, superscript, depth, out string? sign) is not { } body) return null;
            if (sign is not null) { radicals.Sign(tex, sign, items, i); continue; }
            if (gap > size * ClusterGapEm && item.Kind == Kind.Base
                && tex.Out.Length > 0 && char.IsAsciiDigit(tex.Out[^1])
                && body.Out.Length > 0 && char.IsAsciiDigit(body.Out[0])) tex.Raw("\\;");
            else if (!tex.AfterCommand && radicals.Open == 0 && BaseAt(i - 1) is { } before && BaseAt(i) is { } next
                && gap >= Math.Min(before.Size, next.Size) * WordSpaceEm
                && SeparatesWords(BaseAt(i - 2)?.Text, before.Text, next.Text, BaseAt(i + 1)?.Text, tex.Out)) tex.Raw("\\ ");
            radicals.Body(tex, body, i);
        }
        radicals.Finish(tex);
        return tex.Out.ToString();
    }

    /// <summary>
    /// Whether a control space goes between two source runs, given the runs before and after them and
    /// what is written so far. Both must read as words, and a number is followed only by a word of
    /// letters: a lone letter is a variable of the formula and a number before it its coefficient.
    /// </summary>
    private static bool SeparatesWords(string? prior, string before, string next, string? after, StringBuilder written)
    {
        static bool LetterWord(string? run) => run?.Trim() is { Length: > 1 } word && word.All(char.IsLetter);
        static bool ReadsAsWord(string run, string? beyond) => run.Trim().Length > 1 || LetterWord(beyond);
        string last = before.Trim(), first = next.Trim();
        return last.Length > 0 && first.Length > 0 && char.IsLetterOrDigit(first[0]) && EndsWithAWord(written)
            && ReadsAsWord(before, prior) && ReadsAsWord(next, after)
            && (char.IsLetter(last[^1]) || (char.IsAsciiDigit(last[^1]) && LetterWord(next)));
    }

    /// <summary>Whether what is written ends with a letter, a digit or an upright word.</summary>
    private static bool EndsWithAWord(StringBuilder written)
    {
        if (written.Length == 0) return false;
        if (written[^1] != '}') return char.IsLetterOrDigit(written[^1]);
        int at = written.Length - 2;
        while (at >= 0 && char.IsAsciiLetter(written[at])) at--;
        const string Open = "\\mathrm{";
        return at < written.Length - 2 && at + 1 >= Open.Length
            && written.ToString(at + 1 - Open.Length, Open.Length) == Open;
    }

    /// <summary>
    /// Radical signs whose argument is still to come: each takes the item after it, the innermost last,
    /// so the braces of all of them close after that item. A sign with a degree takes the run of items
    /// up to the relation that ends it.
    /// </summary>
    private sealed class Radicals
    {
        public int Open;
        /// <summary>The last item the innermost argument covers, when it covers more than one.</summary>
        private int? _closeAfter;

        public void Sign(Tex tex, string sign, List<Item> items, int index)
        {
            if (Open > 0) tex.Raw("{");
            tex.Push(sign, false);
            if (++Open != 1) return;
            var (start, end) = RadicalArgument(items, index);
            if (end - start <= 1) return;
            tex.Raw("{");
            _closeAfter = end - 1;
        }

        public void Body(Tex tex, Tex body, int index)
        {
            if (Open == 0) tex.Push(body.Out.ToString(), body.AfterCommand);
            else if (index <= _closeAfter)
            {
                tex.Push(body.Out.ToString(), body.AfterCommand);
                if (index != _closeAfter) return;
                tex.Raw(new string('}', Open));
                (Open, _closeAfter) = (0, null);
            }
            else
            {
                tex.Raw($"{{{body.Out}}}{new string('}', Open - 1)}");
                Open = 0;
            }
        }

        public void Finish(Tex tex)
        {
            if (Open > 0) tex.Raw("{}" + new string('}', Open - 1));
        }
    }

    /// <summary>One item's body, and the command of a radical sign still awaiting its argument.</summary>
    private static Tex? SpellItem(Item item, string subscript, string superscript, int depth, out string? sign)
    {
        sign = null;
        var body = new Tex();
        switch (item.Kind)
        {
            case Kind.Base:
                var (spelled, command) = SpellPiece(item.Piece!);
                foreach (string accent in item.Accents) spelled = $"\\{accent}{{{spelled}}}";
                bool radical = item.Accents.Count == 0 && spelled.EndsWith("\\sqrt", StringComparison.Ordinal);
                if (radical && HasDegree(item))
                {
                    if (subscript.Length > 0) return null;
                    sign = $"{spelled}[{superscript}]";
                }
                else if (radical && subscript.Length + superscript.Length > 0) body.Raw($"{spelled}{{{subscript}{superscript}}}");
                else if (radical) sign = spelled;
                else
                {
                    body.Push(spelled, command && item.Accents.Count == 0);
                    WriteScripts(body, subscript, superscript);
                }
                return body;
            case Kind.Orphan:
                body.Raw("{}");
                break;
            default:
                if (GroupTex(item.Upper, depth + 1) is not { } upper || GroupTex(item.Lower, depth + 1) is not { } lower) return null;
                body.Raw(item.Kind == Kind.Fraction ? $"\\frac{{{upper}}}{{{lower}}}" : $"{{}}_{{{lower}}}^{{{upper}}}");
                break;
        }
        WriteScripts(body, subscript, superscript);
        return body;
    }

    private static bool IsRadicalAt(List<Item> items, int index) => index < items.Count && items[index].Piece?.Radical == true;

    private static char? FirstChar(List<Item> items, int index) =>
        index < items.Count && items[index].Piece?.Text.Trim() is { Length: > 0 } text ? text[0] : null;

    /// <summary>
    /// Whether the radical sign at an index can be read. A tall sign covers a fraction; one with a
    /// degree covers the items up to a relation; a small sign without a degree is read only where the
    /// item after it ends the formula or something that ends a radicand follows it, since the radicand
    /// is not drawn.
    /// </summary>
    private static bool RadicalContextIsReadable(List<Item> items, int index)
    {
        var item = items[index];
        if (item.Piece is not { Radical: true } sign) return true;
        int radicand = index + 1;
        while (IsRadicalAt(items, radicand)) radicand++;
        if (sign.Tall)
            return item.Superscripts.Count == 0 && item.Subscripts.Count == 0
                && radicand < items.Count && items[radicand].Kind == Kind.Fraction;
        if (HasDegree(item)) return RadicalArgument(items, index) is var (start, end) && end > start;
        if (radicand + 1 >= items.Count) return true;
        return FirstChar(items, radicand + 1) is { } after
            && (after is '.' or ','
                // A decimal point or comma arrives as a run of its own between two digit runs.
                ? !(FirstChar(items, radicand + 2) is { } digit && char.IsAsciiDigit(digit))
                : EndsARadicand(after));
    }

    private static (int Start, int End) RadicalArgument(List<Item> items, int index)
    {
        int start = index + 1;
        while (IsRadicalAt(items, start)) start++;
        var single = (Math.Min(start, items.Count), Math.Min(start + 1, items.Count));
        if (!HasDegree(items[index])) return single;
        int end = start;
        for (; end < items.Count; end++)
        {
            if (items[end].Kind != Kind.Base) continue;
            if (IsRadicalAt(items, end)) break;
            char? first = FirstChar(items, end);
            bool number = first is '.' or ',' && FirstChar(items, end + 1) is { } digit && char.IsAsciiDigit(digit);
            if (first is { } c && EndsARadicand(c) && !number) break;
        }
        return end <= start ? single : (start, end);
    }

    private static bool EndsARadicand(char c) =>
        PdfMathGlyphs.IsRelation(c) || c is ')' or ']' or '}' or '.' or ',' or ';' or ':' or '\u27E9';

    /// <summary>Whether a superscript starts over the radical sign, as its degree does.</summary>
    private static bool HasDegree(Item item) =>
        item.Superscripts.Count > 0 && Extent(item.Superscripts).X0 < (item.X0 + item.X1) / 2f;

    private static void WriteScripts(Tex tex, string subscript, string superscript)
    {
        if (subscript.Length > 0) tex.Raw($"_{{{subscript}}}");
        if (superscript.Length == 0) return;
        tex.Raw(superscript.All(c => c == '\'') ? superscript : $"^{{{superscript}}}");
    }
}
