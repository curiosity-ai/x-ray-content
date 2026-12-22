using System.Text;
using XRay.Content.Core;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// The formulas written with ordinary characters inside a line of prose (<c>x = 8</c>). Ports
/// <c>xberg/src/pdf/structure/math_inline.rs</c>: a run qualifies only when it carries a relation or a
/// superscript and every token in it reads as mathematics. An arithmetic sign alone is not enough,
/// since <c>C++</c>, <c>a+b</c> and <c>well-known</c> are ordinary prose.
/// </summary>
internal static class PdfInlineMath
{
    /// <summary>The longest run of tokens accepted as one formula.</summary>
    private const int MAX_RUN_TOKENS = 12;

    /// <summary>Names of several letters that are operands or functions rather than prose.</summary>
    private static readonly HashSet<string> MathNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "sin", "cos", "tan", "cot", "sec", "csc", "log", "ln", "lim", "exp", "max", "min", "sup", "inf", "det", "arcsin",
        "arccos", "arctan", "sinh", "cosh", "tanh", "pi", "sqrt", "cbrt", "abs", "gcd", "lcm", "mod", "sgn", "deg", "arg",
        "dim", "ker", "erf",
    };

    /// <summary>Words that declare the variable an assignment of source code sets. <c>let</c> and
    /// <c>string</c> are left out: prose opens an equation with them.</summary>
    private static readonly HashSet<string> DeclarationWords = new(StringComparer.Ordinal)
    {
        "int", "long", "short", "char", "float", "double", "bool", "boolean", "byte", "auto", "const", "var", "val",
        "unsigned", "signed", "mut", "String",
    };

    private static readonly char[] SentenceEnd = { '.', ',', ';', ':', '!', '?' };

    /// <summary>One token that may be math: an operand carries a value, anything else only operators.</summary>
    private readonly record struct Token(int Start, int End, bool Operand, bool Relation, bool Superscript, bool Separator);

    /// <summary>The runs of <paramref name="text"/> that read as math, in order and without overlap,
    /// without the sentence punctuation after them.</summary>
    public static List<(int Start, int End)> Spans(string text)
    {
        var spans = new List<(int, int)>();
        // A run needs a relation or a caret; most paragraphs hold neither.
        if (!text.AsSpan().ContainsAny(Triggers)) return spans;

        var run = new List<Token>();
        var citations = Citations(text);
        int citation = 0, tokens = 0;
        foreach (var next in Tokenize(text))
        {
            Cancel.Every(tokens++, 0xFFF);
            if (next is not { } token) { Flush(text, run, spans); continue; }
            while (citation < citations.Count && citations[citation].End < token.End) citation++;
            if (citation < citations.Count && token.Start >= citations[citation].Start
                && IsCitationToken(text, citations[citation].Start, run))
                Flush(text, run, spans);
            else run.Add(token);
        }
        Flush(text, run, spans);
        return spans;
    }

    /// <summary>A bracket that pairs with no other is prose: it cuts the run, and each side is judged
    /// as a run of its own.</summary>
    private static void Flush(string text, List<Token> run, List<(int, int)> spans)
    {
        if (run.Count == 0) return;
        foreach (var piece in SplitAtBrackets(text, run, UnpairedBrackets(text, run))) Emit(text, piece, spans);
        run.Clear();
    }

    /// <summary>A leading operator is dropped unless it opens a group, a trailing one unless it closes one.</summary>
    private static void Emit(string text, List<Token> piece, List<(int, int)> spans)
    {
        int from = 0, to = piece.Count;
        while (from < to && !piece[from].Operand && text[piece[from].Start] is not ('(' or '[' or '{' or ']')) from++;
        while (to > from && !piece[to - 1].Operand && text[piece[to - 1].End - 1] is not (')' or ']' or '}' or '[')) to--;
        if (from == to || to - from > MAX_RUN_TOKENS) return;

        var kept = piece.GetRange(from, to - from);
        int start = kept[0].Start, end = kept[^1].End;
        bool math = kept.Count == 1
            ? kept[0].Superscript || (kept[0].Relation && RelationsReadAsMath(text[start..end], false))
            : kept.Exists(t => t.Relation) && RelationsReadAsMath(text[start..end], false);
        if (math && !EndsStatement(text, start, end) && !HasStrayNumber(text, kept) && !JuxtaposesRelations(kept))
            spans.Add((start, end));
    }

    // ── assignments of source code ──────────────────────────────────────────────

    /// <summary>
    /// Whether the piece is an assignment of source code that a semicolon closes. A semicolon closes
    /// an equation of prose as well, so it also takes a cue of code: an equals sign with no space
    /// around it, a declaration before it, or another such statement beside it on its line.
    /// </summary>
    private static bool EndsStatement(string text, int start, int end)
    {
        if (end >= text.Length || text[end] != ';') return false;
        string body = text[start..end];
        if (!body.Contains('=') || body.Any(c => c != '=' && IsRelation(c))) return false;
        return Words(body).Any(w => w.Contains('=') && w[0] != '=' && w[^1] != '=')
            || FollowsDeclaration(text, start)
            || OpensWithDeclaration(body)
            || BesideStatement(text, start, end + 1);
    }

    private static bool FollowsDeclaration(string text, int start)
    {
        int end = start;
        while (end > 0 && char.IsWhiteSpace(text[end - 1])) end--;
        int from = end;
        while (from > 0 && !char.IsWhiteSpace(text[from - 1])) from--;
        return IsDeclarationWord(text[from..end].TrimStart('(', '{', '['));
    }

    /// <summary>A type that reads as an operand joins the run: <c>uint32_t n = 0;</c> is one piece.</summary>
    private static bool OpensWithDeclaration(string body)
    {
        var words = Words(body);
        return words.Length > 1 && IsDeclarationWord(words[0])
            && (char.IsLetter(words[1][0]) || words[1][0] is '_' or '*' or '&');
    }

    private static bool IsDeclarationWord(string word)
    {
        if (word.Contains("::", StringComparison.Ordinal) || DeclarationWords.Contains(word)) return true;
        string name = word.EndsWith("_t", StringComparison.Ordinal) ? word[..^2] : word;
        if (name.Length >= 2 && name.Length < word.Length && name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c)))
            return true;
        // `int8` to `uint64` and `i8` to `u128`; `u1` is a variable whose subscript was flattened.
        foreach (string prefix in (ReadOnlySpan<string>)["uint", "int", "u", "i"])
            if (name.StartsWith(prefix, StringComparison.Ordinal) && name[prefix.Length..] is "8" or "16" or "32" or "64" or "128")
                return true;
        return false;
    }

    /// <summary>Whether a statement closed by a semicolon sits right before or right after, on the same line.</summary>
    private static bool BesideStatement(string text, int before, int after)
    {
        while (before > 0 && text[before - 1] is ' ' or '\t') before--;
        if (before > 0 && text[before - 1] == ';')
        {
            int from = --before;
            while (from > 0 && text[from - 1] is not (';' or '\n')) from--;
            if (ReadsAsStatement(text[from..before])) return true;
        }
        int end = after;
        while (end < text.Length && text[end] is not (';' or '\n')) end++;
        return end < text.Length && text[end] == ';' && ReadsAsStatement(text[after..end]);
    }

    private static bool ReadsAsStatement(string clause) =>
        clause.Contains('=') && !clause.Contains('[')
        && Words(clause).All(w => w.Length < 2 || !w.All(char.IsLetter) || IsDeclarationWord(w));

    // ── brackets ────────────────────────────────────────────────────────────────

    /// <summary>Whether two brackets bound one group. A round and a square one pair when exactly one
    /// comma separates the endpoints: <c>[0, 1)</c>, and the reversed <c>]0, 1[</c>.</summary>
    private static bool Pair(char first, char second, int commas) => (first, second) switch
    {
        ('(', ')') or ('[', ']') or ('{', '}') => true,
        ('(', ']') or ('[', ')') or (']', '[') => commas == 1,
        _ => false,
    };

    /// <summary>
    /// The brackets of a run that pair with no other, in order. A closer that does not pair leaves
    /// every bracket still open unpaired, so a later closer cannot reach across it; a <c>]</c> that
    /// does not pair may open a reversed interval.
    /// </summary>
    private static List<int> UnpairedBrackets(string text, List<Token> run)
    {
        var open = new List<(char Ch, int At, int Commas)>();
        var unpaired = new List<int>();
        void Drain()
        {
            foreach (var bracket in open) unpaired.Add(bracket.At);
            open.Clear();
        }
        for (int at = run[0].Start; at < run[^1].End; at++)
        {
            char c = text[at];
            if (c == ',')
            {
                if (open.Count > 0) open[^1] = open[^1] with { Commas = open[^1].Commas + 1 };
            }
            else if (!IsBracket(c)) continue;
            else if (open.Count > 0 && Pair(open[^1].Ch, c, open[^1].Commas)) open.RemoveAt(open.Count - 1);
            else if (c is '(' or '[' or '{' or ']')
            {
                if (c == ']') Drain();
                open.Add((c, at, 0));
            }
            else
            {
                Drain();
                unpaired.Add(at);
            }
        }
        Drain();
        return unpaired;
    }

    /// <summary>The pieces of a run between its unpaired brackets. A token that holds one is cut, and
    /// each part is classified again.</summary>
    private static List<List<Token>> SplitAtBrackets(string text, List<Token> run, List<int> unpaired)
    {
        var pieces = new List<List<Token>> { new() };
        void Part(int from, int to)
        {
            if (from >= to) return;
            if (Classify(text, from, to) is { } token) pieces[^1].Add(token);
            else pieces.Add(new());
        }
        int next = 0;
        foreach (var token in run)
        {
            if (next >= unpaired.Count || unpaired[next] >= token.End) { pieces[^1].Add(token); continue; }
            int from = token.Start;
            for (; next < unpaired.Count && unpaired[next] < token.End; next++)
            {
                Part(from, unpaired[next]);
                pieces.Add(new());
                from = unpaired[next] + 1;
            }
            Part(from, token.End);
        }
        return pieces;
    }

    // ── citations ───────────────────────────────────────────────────────────────

    /// <summary>Bracketed reference lists: <c>[45, 48]</c>, <c>[3-5]</c>.</summary>
    private static List<(int Start, int End)> Citations(string text)
    {
        var ranges = new List<(int, int)>();
        for (int open = text.IndexOf('['); open >= 0; open = text.IndexOf('[', open + 1))
        {
            int at = open + 1;
            bool digit = false;
            for (; at < text.Length; at++)
            {
                if (char.IsAsciiDigit(text[at])) digit = true;
                else if (!char.IsWhiteSpace(text[at]) && text[at] is not (',' or '-' or '\u2013')) break;
            }
            if (digit && at < text.Length && text[at] == ']') ranges.Add((open, at + 1));
        }
        return ranges;
    }

    /// <summary>Whether no unfinished operator or relation governs the reference list a token is in: an
    /// interval after a relation (<c>x ∈ [0, 1]</c>) is math, the same brackets after a word are not.</summary>
    private static bool IsCitationToken(string text, int listStart, List<Token> run)
    {
        if (run.Count == 0) return true;
        var previous = run[^1];
        if (previous.Start >= listStart) return false;
        return previous.Operand && !(previous.Relation && IsRelation(text[previous.End - 1]));
    }

    // ── relations beside each other ─────────────────────────────────────────────

    /// <summary>Whether two relations sit side by side with no operator between them, as the labels
    /// <c>L = 4 L = 200</c> do and the chain <c>a = b = c</c> does not.</summary>
    private static bool JuxtaposesRelations(List<Token> run)
    {
        bool? previousCompact = null;
        int operands = 0;
        bool joined = false;
        foreach (var token in run)
        {
            if (token.Relation)
            {
                if (previousCompact is { } previous && !joined
                    && operands + (previous ? 1 : 0) + (token.Operand ? 1 : 0) >= 2) return true;
                previousCompact = token.Operand;
                operands = 0;
                joined = false;
            }
            else if (!token.Operand) joined = true;
            else operands++;
            joined |= token.Separator;
        }
        return false;
    }

    /// <summary>
    /// Whether a line sets spaced relations side by side, as a row of labelled values does:
    /// <c>w0 = 2b7e1516 w1 = 28aed2a6</c> holds two operands with no operator or separator between its
    /// relations. A bracketed group is one operand, and none when it follows an operand it applies to.
    /// </summary>
    public static bool RelationsSideBySide(string text)
    {
        foreach (string line in text.Split('\n'))
        {
            var terms = new SideBySideTerms();
            bool afterRelation = false;
            char? previousRelation = null;
            foreach (string raw in Words(line))
            {
                string body = raw.TrimEnd(SentenceEnd);
                int relation = 0;
                while (relation < body.Length && !IsRelation(body[relation])) relation++;
                if (relation < body.Length)
                {
                    string prefix = body[..relation];
                    bool followsMembership = previousRelation is '\u2208' or '\u2209';
                    if (prefix.Length > 0 && (!followsMembership || IsBareIdentifier(prefix))) terms.CountLeftSide(prefix);
                    else
                    {
                        // A prefix that is not counted still opens and closes groups (`x)=`).
                        terms.TrackBrackets(prefix);
                        terms.CloseGroup();
                    }
                    // After a big operator's range (`∑ x∈ S`) comes its summand, not an operand of its own.
                    bool summand = followsMembership && terms.BoundBigOperator is not null;
                    if (afterRelation && !summand && !terms.Joined && terms.Operands >= 2) return true;
                    afterRelation = true;
                    previousRelation = body[relation];
                    terms.BoundBigOperator = terms.BigOperator;
                    terms.BigOperator = null;
                    terms.StartRelation(body[relation..]);
                }
                else terms.Count(body);
                terms.Joined |= terms.Depth == 0 && raw.AsSpan(body.Length).IndexOfAny(',', ';', ':') >= 0;
            }
        }
        return false;
    }

    /// <summary>The terms counted since the last relation of a line.</summary>
    private sealed class SideBySideTerms
    {
        public int Operands;
        /// <summary>Whether an operator or a separator joins the terms.</summary>
        public bool Joined;
        /// <summary>Open brackets around the current term.</summary>
        public int Depth;
        /// <summary>The depth of the last big operator since the relation, until a group around it closes.</summary>
        public int? BigOperator;
        /// <summary>The depth of the big operator the last relation bounds, likewise.</summary>
        public int? BoundBigOperator;
        // The open group already counted, or applies to the operand before it.
        private bool _groupCounted;
        private bool _previousOperand;
        // The open or last group opened a term and applies to nothing before it: `( b )`, not `f( x )`.
        private bool _groupWhole;
        // A whole group closed with at most binary operators after it: `(a)(b)`, `(b)+(c)`.
        private bool _afterWholeGroup;
        // The open or last group holds only numbers and arithmetic, as an equation label does.
        private bool _groupNumeric;
        // The last term closed a group that is not numeric, so an operand right after it is its factor.
        private bool _factorGroup;

        public void Count(string term)
        {
            bool factor = _factorGroup;
            _factorGroup = false;
            int before = Depth;
            var (joins, joinsGroup) = TrackBrackets(term);
            bool closesGroup = Depth == 0 && term.Length > 0 && term[^1] is ')' or ']' or '}' && _groupWhole;
            _factorGroup = closesGroup && !_groupNumeric;
            if (term.Length > 0 && term.All(IsBracket))
            {
                if (before == 0 && Depth > 0) _groupCounted = _previousOperand;
                _previousOperand |= Depth == 0;
                CloseGroup();
                return;
            }
            if (!term.Any(c => IsAlphanumeric(c) || IsOperandSymbol(c))
                || IsBinaryOperator(term[0]) || IsBinaryOperator(term[^1]))
            {
                Joined |= joins;
                _previousOperand = false;
            }
            else
            {
                if (before == 0 ? !factor : !_groupCounted) Operands++;
                Joined |= joinsGroup;
                _groupCounted |= Depth > 0;
                _previousOperand = true;
            }
            CloseGroup();
        }

        /// <summary>The left side of a compact relation (<c>y=3</c>) belongs to it even right after a group.</summary>
        public void CountLeftSide(string term)
        {
            _factorGroup = false;
            Count(term);
        }

        /// <summary>Starts the terms after a relation, keeping only the brackets its token leaves open.</summary>
        public void StartRelation(string relation)
        {
            Operands = 0;
            Joined = _groupCounted = _previousOperand = _factorGroup = _afterWholeGroup = false;
            int from = 0;
            while (from < relation.Length && IsRelation(relation[from])) from++;
            TrackBrackets(relation[from..]);
            CloseGroup();
        }

        /// <summary>
        /// Follows the brackets of a term. Returns whether it holds a joining character outside every
        /// group, and whether a binary operator there is written against a group that another term
        /// opens or closes (<c>)+c</c>, <c>c+(</c>), unlike one inside an operand (<c>f(x)+1</c>).
        /// </summary>
        public (bool Joins, bool JoinsGroup) TrackBrackets(string text)
        {
            bool joins = false, joinsGroup = false, closedElsewhere = false;
            char? previous = null;
            int openHere = 0;
            int? openedAfterOperator = null;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (Depth == 0)
                {
                    joinsGroup |= IsBinaryOperator(c) && closedElsewhere;
                    if (c is '(' or '[' or '{' && previous is { } p && IsBinaryOperator(p)) openedAfterOperator = openHere + 1;
                }
                previous = c;
                closedElsewhere = false;
                bool afterWholeGroup = _afterWholeGroup;
                _afterWholeGroup = false;
                if (c is '(' or '[' or '{')
                {
                    if (Depth == 0)
                    {
                        // A group that continues a whole operand keeps its status: `(a)(2)` reads like `(a)(b)`.
                        _groupNumeric |= !afterWholeGroup;
                        _groupWhole = (i == 0 && !_previousOperand) || afterWholeGroup;
                    }
                    Depth++;
                    openHere++;
                }
                else if (c is ')' or ']' or '}')
                {
                    if (openHere > 0)
                    {
                        openHere--;
                        if (openHere < openedAfterOperator) openedAfterOperator = null;
                    }
                    else closedElsewhere = true;
                    _afterWholeGroup = Depth == 1 && _groupWhole;
                    Depth = Math.Max(0, Depth - 1);
                    if (Depth < BigOperator) BigOperator = null;
                    if (Depth < BoundBigOperator) BoundBigOperator = null;
                }
                else if (IsBigOperator(c))
                {
                    BigOperator = Depth;
                    if (Depth > 0) _groupNumeric = false;
                    else joins = true;
                }
                else if (Depth == 0 && IsBinaryOperator(c))
                {
                    _afterWholeGroup = afterWholeGroup;
                    joins = true;
                }
                else if (Depth > 0) _groupNumeric &= char.IsAsciiDigit(c) || c is '.' or '^' || IsBinaryOperator(c);
                else joins |= !IsAlphanumeric(c) && !IsOperandSymbol(c);
            }
            return (joins, joinsGroup || openedAfterOperator is not null);
        }

        public void CloseGroup()
        {
            if (Depth == 0) _groupCounted = false;
        }
    }

    // ── tokens ──────────────────────────────────────────────────────────────────

    /// <summary>Whether a bare number has no relation, operator or operand beside it, as a tick label or
    /// a table value has not. A whole number may be the coefficient of the term after it.</summary>
    private static bool HasStrayNumber(string text, List<Token> run)
    {
        bool Bare(Token t)
        {
            var body = text.AsSpan(t.Start, t.End - t.Start);
            return body.ContainsAnyInRange('0', '9') && !body.ContainsAnyExcept("0123456789.");
        }
        static bool Binds(Token t) => t.Relation || !t.Operand;
        for (int i = 0; i < run.Count; i++)
        {
            if (!Bare(run[i]) || (i > 0 && Binds(run[i - 1]))) continue;
            if (i + 1 < run.Count && (Binds(run[i + 1])
                || (!text.AsSpan(run[i].Start, run[i].End - run[i].Start).Contains('.') && !Bare(run[i + 1])))) continue;
            return true;
        }
        return false;
    }

    /// <summary>Every word of the text; null is prose or a line break, and ends a run.</summary>
    private static IEnumerable<Token?> Tokenize(string text)
    {
        int at = 0;
        bool any = false;
        while (at < text.Length)
        {
            bool lineBreak = false;
            for (; at < text.Length && char.IsWhiteSpace(text[at]); at++) lineBreak |= text[at] == '\n';
            if (at >= text.Length) break;
            if (lineBreak && any) yield return null;
            int start = at;
            while (at < text.Length && !char.IsWhiteSpace(text[at])) at++;
            any = true;
            yield return Classify(text, start, at);
        }
    }

    /// <summary>What a word is without its sentence punctuation; null is prose.</summary>
    private static Token? Classify(string text, int start, int end)
    {
        string body = text[start..end].TrimEnd(SentenceEnd);
        bool separator = text.AsSpan(start + body.Length, end - start - body.Length).IndexOfAny(',', ';') >= 0;
        end = start + body.Length;
        if (body.Length == 0 || HasStrayUnderscore(body) || HasCompoundAssignment(body)) return null;

        int letters = 0, numeric = 0, word = 0, longest = 0;
        bool relation = false, superscript = false, symbol = false;
        foreach (var rune in body.EnumerateRunes())
        {
            if (Rune.IsLetter(rune))
            {
                letters++;
                longest = Math.Max(longest, ++word);
                continue;
            }
            word = 0;
            char c = rune.IsBmp ? (char)rune.Value : '\0';
            if (Rune.IsNumber(rune)) numeric++;
            else if (IsRelation(c)) relation = true;
            else if (c == '^') superscript = true;
            else if (c != '_' && !IsPunctuation(c)) return null;
            symbol |= IsOperandSymbol(c);
        }

        if (letters == 0 && numeric == 0) return new Token(start, end, symbol, relation, superscript, separator);
        // A compact equation is judged by its operands: `revenue=growth` stays two English words.
        if (relation) return MayJoinRelation(body) ? new Token(start, end, true, true, superscript, separator) : null;
        // A word is prose unless it names a function or carries a digit or a superscript.
        if (letters > 1 && numeric == 0 && !superscript && longest > 1 && !IsMathName(body)) return null;
        return new Token(start, end, true, false, superscript, separator);
    }

    /// <summary>Whether an underscore scripts nothing: a subscript follows an operand and opens its script.</summary>
    private static bool HasStrayUnderscore(string body)
    {
        for (int i = body.IndexOf('_'); i >= 0; i = body.IndexOf('_', i + 1))
            if (i == 0 || !(IsAlphanumeric(body[i - 1]) || body[i - 1] is ')' or ']' or '}')
                || i + 1 == body.Length || !(IsAlphanumeric(body[i + 1]) || body[i + 1] == '{')) return true;
        return false;
    }

    /// <summary>Whether an equals sign is glued to an operator (<c>-=</c>), as in source code only.</summary>
    private static bool HasCompoundAssignment(string body)
    {
        for (int i = 1; i < body.Length; i++)
            if (body[i] == '=' && body[i - 1] is '+' or '-' or '\u2212' or '*' or '/') return true;
        return false;
    }

    public static bool IsMathName(string word) => MathNames.Contains(word);

    // ── operands ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Whether a standalone line holds a relation with an operand on both sides of each. It may use
    /// two-letter variables (<c>xy = z</c>), which a word inside prose may not.
    /// </summary>
    public static bool RelationsJoinOperands(string text) => RelationsReadAsMath(text, true);

    private static bool RelationsReadAsMath(string run, bool shortWords)
    {
        var sides = RelationSides(run);
        return sides.Count > 1 && sides.TrueForAll(side => SideOperands(side, shortWords) > 0);
    }

    /// <summary>One side may be empty, since a neighbouring token supplies it (<c>x= 5</c>).</summary>
    private static bool MayJoinRelation(string body)
    {
        var counts = RelationSides(body).ConvertAll(side => SideOperands(side, false));
        return counts.Count > 1 && !counts.Contains(null) && counts.Sum() > 0;
    }

    /// <summary>The sides of the relations, a run of relation characters (<c>&lt;=</c>) being one.</summary>
    private static List<string> RelationSides(string body)
    {
        var sides = new List<string>();
        int start = 0;
        for (int i = 0; i < body.Length; i++)
        {
            if (!IsRelation(body[i])) continue;
            sides.Add(body[start..i]);
            while (i + 1 < body.Length && IsRelation(body[i + 1])) i++;
            start = i + 1;
        }
        sides.Add(body[start..]);
        return sides;
    }

    /// <summary>The operands on one side of a relation, or null when a piece of it is prose.</summary>
    private static int? SideOperands(string side, bool shortWords)
    {
        int operands = 0, start = 0;
        for (int i = 0; i <= side.Length; i++)
        {
            if (i < side.Length && !(char.IsWhiteSpace(side[i]) || side[i] == '_'
                || (IsPunctuation(side[i]) && !IsOperandSymbol(side[i])))) continue;
            if (i > start)
            {
                if (!ReadsAsOperand(side[start..i], shortWords)) return null;
                operands++;
            }
            start = i + 1;
        }
        return operands;
    }

    private static bool ReadsAsOperand(string piece, bool shortWords)
    {
        if (piece.Any(IsOperandSymbol)) return true;
        int letters = 0, digits = 0;
        foreach (var rune in piece.EnumerateRunes())
        {
            if (Rune.IsLetter(rune)) letters++;
            else if (Rune.IsNumber(rune)) digits++;
        }
        if (letters == 0) return digits > 0;
        return letters <= (shortWords ? 2 : 1) || digits > 0 || piece.Contains('^') || IsMathName(piece);
    }

    // ── characters ──────────────────────────────────────────────────────────────

    private const string Relations =
        "=!<>\u2264\u2265\u2260\u2248\u2261\u2192\u2190\u2194\u21D2\u21D0\u2208\u2209\u221D\u223C";

    private static readonly System.Buffers.SearchValues<char> RelationSet = System.Buffers.SearchValues.Create(Relations);
    private static readonly System.Buffers.SearchValues<char> Triggers = System.Buffers.SearchValues.Create(Relations + "^");
    /// <summary>Operators and brackets. U+2010 and U+2011 read as a minus, which the element text pass
    /// writes them as later.</summary>
    private static readonly System.Buffers.SearchValues<char> PunctuationSet = System.Buffers.SearchValues.Create(
        "()[]{}+-\u2010\u2011*/|.,\u2212\u00B1\u00D7\u00F7\u22C5\u2211\u220F\u222B\u221A\u221E\u2205\u222A\u2229\u2216");

    private static bool IsRelation(char c) => RelationSet.Contains(c);
    private static bool IsPunctuation(char c) => PunctuationSet.Contains(c);
    private static bool IsOperandSymbol(char c) => c is '\u221E' or '\u2205';
    private static bool IsBracket(char c) => c is '(' or ')' or '[' or ']' or '{' or '}';
    private static bool IsBigOperator(char c) =>
        c is '\u2211' or '\u220F' or '\u2210' or '\u22C0' or '\u22C1' or '\u22C2' or '\u22C3' or '\u222B';
    private static bool IsBinaryOperator(char c) =>
        c is '+' or '-' or '\u2010' or '\u2011' or '*' or '/' or '\u2212' or '\u00B1' or '\u00D7' or '\u00F7' or '\u00B7'
            or '\u22C5' or '\u222A' or '\u2229' or '\u2216';

    /// <summary>A letter or number; half of a surrogate pair is one of a mathematical alphabet here.</summary>
    private static bool IsAlphanumeric(char c) => char.IsLetter(c) || char.IsNumber(c) || char.IsSurrogate(c);

    private static bool IsBareIdentifier(string term) => term.All(c => IsAlphanumeric(c) || c is '_' or '\'' or '\u2032');

    private static string[] Words(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
}
