using System.Text;

namespace XRay.Content.Internal.Hwp;

/// <summary>
/// The equation editor script of HWP and HWPX as LaTeX. Ports <c>extraction/hwp/equation.rs</c>, with the
/// larger keyword table the HWPX side of upstream uses (the MIT-licensed <c>unhwp</c> crate,
/// <c>equation.rs</c>), so both formats read an equation the same way.
/// </summary>
internal static class HwpEquation
{
    /// <summary>Groups nested deeper than this are flattened.</summary>
    private const int MaxDepth = 64;

    /// <summary>The HWP record counts its script with 16 bits; a longer one in a package is kept as written.</summary>
    private const int MaxScript = ushort.MaxValue;

    private enum Kind { Word, Open, Close, Symbol }

    private readonly record struct Token(Kind Kind, string Text);

    public static string ToLatex(string script)
    {
        if (script.Length > MaxScript) return script;
        var tokens = Tokenize(script);
        int pos = 0;
        var sb = new StringBuilder();
        // A closing brace with no opening one ends a group that was never begun; what follows still counts.
        while (pos < tokens.Count)
        {
            Append(sb, Group(tokens, ref pos, 0));
            if (pos < tokens.Count) pos++;
        }
        return sb.ToString().Trim();
    }

    /// <summary>A command takes every letter after it, so two atoms that meet with letters need a space.</summary>
    private static void Append(StringBuilder sb, string atom)
    {
        if (atom.Length == 0) return;
        if (sb.Length > 0 && char.IsAsciiLetter(sb[^1]) && char.IsAsciiLetter(atom[0])) sb.Append(' ');
        sb.Append(atom);
    }

    private static List<Token> Tokenize(string script)
    {
        var tokens = new List<Token>();
        for (int i = 0; i < script.Length; i++)
        {
            char c = script[i];
            if (char.IsWhiteSpace(c)) continue;
            char next = i + 1 < script.Length ? script[i + 1] : '\0';
            if (c == '{') tokens.Add(new(Kind.Open, "{"));
            else if (c == '}') tokens.Add(new(Kind.Close, "}"));
            else if (char.IsAsciiLetter(c))
            {
                int start = i;
                while (i + 1 < script.Length && char.IsAsciiLetter(script[i + 1])) i++;
                tokens.Add(new(Kind.Word, script[start..(i + 1)]));
            }
            else if (c == '+' && next == '-') { tokens.Add(new(Kind.Symbol, "\\pm")); i++; }
            else if (c == '-' && next == '+') { tokens.Add(new(Kind.Symbol, "\\mp")); i++; }
            // The editor's narrow space.
            else if (c == '`') tokens.Add(new(Kind.Symbol, "\\,"));
            else if (char.IsHighSurrogate(c) && char.IsLowSurrogate(next)) { tokens.Add(new(Kind.Symbol, script.Substring(i, 2))); i++; }
            else tokens.Add(new(Kind.Symbol, c.ToString()));
        }
        return tokens;
    }

    /// <summary>The atoms up to the brace that closes this group, with <c>a OVER b</c> as a fraction.</summary>
    private static string Group(List<Token> tokens, ref int pos, int depth)
    {
        var sb = new StringBuilder();
        while (pos < tokens.Count && tokens[pos].Kind != Kind.Close)
        {
            string atom = One(tokens, ref pos, depth, braced: true);
            while (pos < tokens.Count && tokens[pos].Kind == Kind.Word && Fraction(tokens[pos].Text) is { } command)
            {
                pos++;
                atom = $"{command}{{{Unbraced(atom)}}}{{{Argument(tokens, ref pos, depth)}}}";
            }
            Append(sb, atom);
        }
        return sb.ToString();
    }

    private static string? Fraction(string word) => word.ToUpperInvariant() switch
    {
        "OVER" => "\\frac",
        "DOVER" or "CFRAC" => "\\dfrac",
        "TFRAC" => "\\tfrac",
        _ => null,
    };

    private static string Unbraced(string atom) => atom.Length > 1 && atom[0] == '{' && atom[^1] == '}' ? atom[1..^1] : atom;

    private static string Argument(List<Token> tokens, ref int pos, int depth) =>
        pos < tokens.Count && tokens[pos].Kind != Kind.Close ? One(tokens, ref pos, depth, braced: false) : "";

    private static string One(List<Token> tokens, ref int pos, int depth, bool braced)
    {
        var token = tokens[pos++];
        if (token.Kind == Kind.Symbol || token.Kind == Kind.Close) return token.Text;
        if (token.Kind == Kind.Open)
        {
            if (depth >= MaxDepth) return "";
            string inner = Group(tokens, ref pos, depth + 1);
            if (pos < tokens.Count) pos++;
            return braced ? "{" + inner + "}" : inner;
        }
        // Counts toward the depth: "SQRT SQRT SQRT x" nests as deep as braces do.
        if (depth >= MaxDepth) return token.Text;

        string upper = token.Text.ToUpperInvariant();
        switch (upper)
        {
            case "SQRT":
                return $"\\sqrt{{{Argument(tokens, ref pos, depth + 1)}}}";
            case "FRAC":
                string numerator = Argument(tokens, ref pos, depth + 1);
                return $"\\frac{{{numerator}}}{{{Argument(tokens, ref pos, depth + 1)}}}";
            case "ROOT":
                string index = Argument(tokens, ref pos, depth + 1);
                if (pos < tokens.Count && tokens[pos] is { Kind: Kind.Word } of && of.Text.Equals("OF", StringComparison.OrdinalIgnoreCase)) pos++;
                return $"\\sqrt[{index}]{{{Argument(tokens, ref pos, depth + 1)}}}";
            case "BAR" or "HAT" or "OVERLINE" or "VEC" or "DOT" or "DDOT" or "TILDE" or "WIDETILDE" or "WIDEHAT":
                return $"\\{upper.ToLowerInvariant()}{{{Argument(tokens, ref pos, depth + 1)}}}";
            case "MATRIX" or "PMATRIX" or "BMATRIX" or "DMATRIX" or "VMATRIX" or "CASES"
                when pos < tokens.Count && tokens[pos].Kind == Kind.Open:
                string name = upper switch { "MATRIX" => "matrix", "DMATRIX" => "vmatrix", _ => upper.ToLowerInvariant() };
                // Rows are separated by #, columns by &, which LaTeX uses too.
                return $"\\begin{{{name}}} {Argument(tokens, ref pos, depth + 1).Replace("#", " \\\\ ").Replace("&", " & ")} \\end{{{name}}}";
            // Upright and italic switches style the text, they are not part of it.
            case "RM" or "IT":
                return "";
        }
        return Keywords.TryGetValue(upper, out string? latex) ? latex : token.Text;
    }

    private static readonly Dictionary<string, string> Keywords = CreateKeywords();

    private static Dictionary<string, string> CreateKeywords()
    {
        // Keywords whose LaTeX command is the lower-case word.
        const string same =
            "LEQ GEQ NEQ APPROX INFTY TIMES CDOT DIV PM MP SUM PROD INT IINT IIINT OINT OIINT PARTIAL NABLA "
            + "LIM LIMSUP LIMINF SIN COS TAN COT SEC CSC SINH COSH TANH COTH ARCSIN ARCCOS ARCTAN LOG LN EXP LEFT RIGHT "
            + "ALPHA BETA GAMMA DELTA EPSILON VAREPSILON ZETA ETA THETA VARTHETA IOTA KAPPA LAMBDA MU NU XI PI VARPI RHO "
            + "VARRHO SIGMA VARSIGMA TAU UPSILON PHI VARPHI CHI PSI OMEGA "
            + "EQUIV SIM SIMEQ CONG PROPTO SUBSET SUPSET SUBSETEQ SUPSETEQ IN NI NOTIN EMPTYSET CUP CAP SETMINUS BIGCUP BIGCAP "
            + "LAND LOR LNOT FORALL EXISTS NEXISTS IFF LEFTARROW UPARROW DOWNARROW MAPSTO LANGLE RANGLE LFLOOR RFLOOR LCEIL RCEIL "
            + "VDOTS DDOTS CDOTS LDOTS ANGLE PERP PARALLEL DET DIM GCD HOM KER MAX MIN MOD";
        var map = same.Split(' ').ToDictionary(w => w, w => "\\" + w.ToLowerInvariant(), StringComparer.Ordinal);
        foreach (string pair in (
            "INFINITY=\\infty INF=\\infty DIVIDE=\\div PLUSMINUS=\\pm MINUSPLUS=\\mp LE=\\leq GE=\\geq NE=\\neq OWNS=\\ni "
            + "OMICRON=o UNION=\\cup INTER=\\cap INTERSECTION=\\cap AND=\\land OR=\\lor NOT=\\lnot "
            + "IMPLIES=\\Rightarrow RIGHTARROW=\\Rightarrow LEFTRIGHTARROW=\\Leftrightarrow LARROW=\\leftarrow RARROW=\\rightarrow "
            + "LRARROW=\\leftrightarrow LBRACE=\\{ RBRACE=\\} VERT=| DVERT=\\| DBAR=\\| DOTS=\\cdots PRIME=' DPRIME='' "
            + "DEGREE=^\\circ SUP=^ SUB=_ UGAMMA=\\Gamma UDELTA=\\Delta UTHETA=\\Theta ULAMBDA=\\Lambda UXI=\\Xi UPI=\\Pi "
            + "USIGMA=\\Sigma UUPSILON=\\Upsilon UPHI=\\Phi UPSI=\\Psi UOMEGA=\\Omega").Split(' '))
        {
            int at = pair.IndexOf('=');
            map[pair[..at]] = pair[(at + 1)..];
        }
        return map;
    }
}
