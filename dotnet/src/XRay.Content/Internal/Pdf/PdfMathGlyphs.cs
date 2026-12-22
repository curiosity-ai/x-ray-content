namespace XRay.Content.Internal.Pdf;

/// <summary>What a math font's letter slots draw, which decides how an ASCII letter is spelled.</summary>
internal enum PdfMathFont
{
    /// <summary>A text font.</summary>
    None,
    /// <summary>Italic letters, digits and operators (CMMI, the OpenType <c>*Math</c> fonts).</summary>
    Italic,
    /// <summary>Symbols whose uppercase slots are calligraphic capitals (CMSY).</summary>
    Symbol,
    /// <summary>Blackboard-bold capitals (AMS MSBM).</summary>
    Blackboard,
    /// <summary>Fraktur letters (AMS EUFM).</summary>
    Fraktur,
    /// <summary>Script capitals (RSFS).</summary>
    Script,
}

/// <summary>
/// The font families that mark a math run, and the LaTeX spelling of each math glyph.
/// Ported from <c>xberg/src/pdf/native/math_latex/glyphs.rs</c>.
/// </summary>
internal static class PdfMathGlyphs
{
    private static readonly string[] ItalicFamilies =
    [
        "CMMI", "CMEX", "MSAM", "EUEX", "EURM", "EURB", "ESINT", "STMARY", "TXMI", "TXEX", "PXMI", "PXEX", "NTXMI",
        "NTXEX", "NEWTXMI", "NEWPXMI", "ZXMI", "ZPXMI", "MTMI", "MTEX", "LMMATH", "LMMI", "LMEX", "RTXMI",
    ];
    private static readonly string[] SymbolFamilies = ["CMSY", "CMBSY", "TXSY", "PXSY", "NTXSY", "LMSY", "MTSY"];
    private static readonly string[] BlackboardFamilies = ["MSBM"];
    private static readonly string[] FrakturFamilies = ["EUFM", "EUFB"];
    private static readonly string[] ScriptFamilies = ["RSFS", "EUSM", "EUSB"];
    private static readonly string[] ExtensionFamilies =
        ["CMEX", "EUEX", "TXEX", "PXEX", "NTXEX", "MTEX", "LMEX", "LMMATHEXTENSION"];
    private static readonly string[] RadicalFamilies = ["CMEX", "LMMATHEXTENSION"];

    /// <summary>Upright operator names TeX sets in roman type (<c>\sin</c>, <c>\max</c>).</summary>
    public static readonly HashSet<string> OperatorNames = new(
        "arccos arcsin arctan arg cos cosh cot coth csc deg det dim exp gcd hom inf ker lg lim liminf limsup ln log max min Pr sec sin sinh sup tan tanh".Split(' '),
        StringComparer.Ordinal);

    /// <summary>Other upright words a math run may hold.</summary>
    public static readonly HashSet<string> RomanMathWords = new(
        "mod tr Tr diag rank sgn sign var Var Cov argmin argmax erf".Split(' '), StringComparer.Ordinal);

    private static readonly Dictionary<char, string> Greek = new()
    {
        ['α'] = "alpha", ['β'] = "beta", ['γ'] = "gamma", ['δ'] = "delta", ['ε'] = "varepsilon",
        ['ϵ'] = "epsilon", ['ζ'] = "zeta", ['η'] = "eta", ['θ'] = "theta", ['ϑ'] = "vartheta",
        ['ι'] = "iota", ['κ'] = "kappa", ['ϰ'] = "varkappa", ['λ'] = "lambda", ['μ'] = "mu",
        ['µ'] = "mu", ['ν'] = "nu", ['ξ'] = "xi", ['π'] = "pi", ['ϖ'] = "varpi",
        ['ρ'] = "rho", ['ϱ'] = "varrho", ['σ'] = "sigma", ['ς'] = "varsigma", ['τ'] = "tau",
        ['υ'] = "upsilon", ['φ'] = "varphi", ['ϕ'] = "phi", ['χ'] = "chi", ['ψ'] = "psi",
        ['ω'] = "omega", ['Γ'] = "Gamma", ['Δ'] = "Delta", ['Θ'] = "Theta", ['Λ'] = "Lambda",
        ['Ξ'] = "Xi", ['Π'] = "Pi", ['Σ'] = "Sigma", ['Υ'] = "Upsilon", ['Φ'] = "Phi",
        ['Ψ'] = "Psi", ['Ω'] = "Omega",
    };

    private static readonly Dictionary<char, string> Symbols = new()
    {
        ['≤'] = "leq", ['≥'] = "geq", ['≠'] = "neq", ['≡'] = "equiv", ['≈'] = "approx",
        ['∼'] = "sim", ['≃'] = "simeq", ['≅'] = "cong", ['∝'] = "propto", ['≪'] = "ll",
        ['≫'] = "gg", ['≺'] = "prec", ['≻'] = "succ", ['⪯'] = "preceq", ['⪰'] = "succeq",
        ['⊂'] = "subset", ['⊃'] = "supset", ['⊆'] = "subseteq", ['⊇'] = "supseteq", ['⊊'] = "subsetneq",
        ['⊋'] = "supsetneq", ['∈'] = "in", ['∉'] = "notin", ['∋'] = "ni", ['⊥'] = "perp",
        ['∥'] = "parallel", ['∣'] = "mid", ['→'] = "rightarrow", ['←'] = "leftarrow", ['↔'] = "leftrightarrow",
        ['⇒'] = "Rightarrow", ['⇐'] = "Leftarrow", ['⇔'] = "Leftrightarrow", ['↦'] = "mapsto", ['↑'] = "uparrow",
        ['↓'] = "downarrow", ['↪'] = "hookrightarrow", ['⟶'] = "longrightarrow", ['⟹'] = "Longrightarrow", ['⟺'] = "Longleftrightarrow",
        ['⊢'] = "vdash", ['⊨'] = "models", ['≲'] = "lesssim", ['≳'] = "gtrsim", ['⩽'] = "leqslant",
        ['⩾'] = "geqslant", ['≜'] = "triangleq", ['±'] = "pm", ['∓'] = "mp", ['×'] = "times",
        ['÷'] = "div", ['·'] = "cdot", ['⋅'] = "cdot", ['∘'] = "circ", ['◦'] = "circ",
        ['⋆'] = "star", ['⊕'] = "oplus", ['⊗'] = "otimes", ['⊖'] = "ominus", ['⊙'] = "odot",
        ['∪'] = "cup", ['∩'] = "cap", ['∧'] = "wedge", ['∨'] = "vee", ['∖'] = "setminus",
        ['⊎'] = "uplus", ['⊓'] = "sqcap", ['⊔'] = "sqcup", ['†'] = "dagger", ['‡'] = "ddagger",
        ['∑'] = "sum", ['∏'] = "prod", ['∐'] = "coprod", ['∫'] = "int", ['⋃'] = "bigcup",
        ['⋂'] = "bigcap", ['∞'] = "infty", ['∂'] = "partial", ['∇'] = "nabla", ['∀'] = "forall",
        ['∃'] = "exists", ['∄'] = "nexists", ['∅'] = "emptyset", ['¬'] = "neg", ['ℓ'] = "ell",
        ['ℏ'] = "hbar", ['ℜ'] = "Re", ['ℑ'] = "Im", ['ℵ'] = "aleph", ['℘'] = "wp",
        ['⟨'] = "langle", ['⟩'] = "rangle", ['⌊'] = "lfloor", ['⌋'] = "rfloor", ['⌈'] = "lceil",
        ['⌉'] = "rceil", ['…'] = "ldots", ['⋯'] = "cdots", ['⋮'] = "vdots", ['⋱'] = "ddots",
        ['√'] = "sqrt", ['♯'] = "sharp", ['♭'] = "flat", ['△'] = "triangle", ['□'] = "square",
        ['•'] = "bullet", ['⋄'] = "diamond", ['∠'] = "angle",
    };

    /// <summary>The family of a PDF font name: without its subset tag and its style suffix.</summary>
    private static ReadOnlySpan<char> Family(string fontName)
    {
        var name = fontName.AsSpan();
        if (name.Length > 6 && name[6] == '+' && !name[..6].ContainsAnyExceptInRange('A', 'Z')) name = name[7..];
        int style = name.IndexOfAny('-', ',');
        return (style < 0 ? name : name[..style]).Trim();
    }

    private static bool HasFamily(ReadOnlySpan<char> family, string[] families)
    {
        foreach (string prefix in families)
            if (family.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>
    /// The math font a PDF font name says, or <see cref="PdfMathFont.None"/>. Text fonts of the same
    /// families (CMR, CMTI, CMBX) are text fonts.
    /// </summary>
    public static PdfMathFont FontOf(string fontName)
    {
        var family = Family(fontName);
        if (HasFamily(family, BlackboardFamilies)) return PdfMathFont.Blackboard;
        if (HasFamily(family, FrakturFamilies)) return PdfMathFont.Fraktur;
        if (HasFamily(family, ScriptFamilies)) return PdfMathFont.Script;
        if (HasFamily(family, SymbolFamilies)) return PdfMathFont.Symbol;
        return HasFamily(family, ItalicFamilies) || family.EndsWith("MATH", StringComparison.OrdinalIgnoreCase)
            ? PdfMathFont.Italic
            : PdfMathFont.None;
    }

    /// <summary>
    /// Whether a font is a TeX extension font, which draws big delimiters, radicals, sums and
    /// integrals taller than its font size says.
    /// </summary>
    public static bool IsExtensionFont(string fontName) => HasFamily(Family(fontName), ExtensionFamilies);

    /// <summary>
    /// Whether a glyph is a radical sign: the extension fonts hold no ToUnicode entry for it, so it
    /// reads as the letter of its slot.
    /// </summary>
    public static bool IsRadicalGlyph(string fontName, string text)
    {
        var trimmed = text.AsSpan().Trim();
        return trimmed.Length == 1 && trimmed[0] is >= 'p' and <= 's' && HasFamily(Family(fontName), RadicalFamilies);
    }

    /// <summary>Whether a radical sign is one of the two tallest, which cover a fraction.</summary>
    public static bool IsTallRadicalSlot(string text)
    {
        var trimmed = text.AsSpan().Trim();
        return trimmed.Length == 1 && trimmed[0] is 'r' or 's';
    }

    public static string? GreekCommand(char c) => Greek.GetValueOrDefault(c);

    public static string? SymbolCommand(char c) => Symbols.GetValueOrDefault(c);

    /// <summary>The accent command a spacing accent glyph draws over its base.</summary>
    public static string? AccentCommand(char c) => c switch
    {
        '\u02C6' or '^' => "hat",
        '\u02DC' or '~' => "tilde",
        '\u00AF' or '\u203E' => "bar",
        '\u02D9' => "dot",
        '\u00A8' => "ddot",
        '\u20D7' => "vec",
        '\u02C7' => "check",
        '\u02D8' => "breve",
        '\u00B4' => "acute",
        '`' => "grave",
        _ => null,
    };

    /// <summary>Whether a glyph carries no recoverable character.</summary>
    public static bool IsUnmapped(char c) => c is '\uFFFD' or (>= '\uE000' and <= '\uF8FF');

    /// <summary>Footnote and list marks a math font also supplies; on their own they are not math.</summary>
    public static bool IsMark(char c) => "†‡§¶✓✗★∗*•◦⋆".Contains(c);

    /// <summary>Relations, the glyphs a display equation is built around.</summary>
    public static bool IsRelation(char c) =>
        "=<>≤≥≠≡≈∼≃≅∝≪≫⊂⊃⊆⊇∈∉→←↔⇒⇐⇔↦≺≻⪯⪰⊢⊨≲≳⩽⩾≜".Contains(c);

    /// <summary>Binary operators.</summary>
    public static bool IsOperator(char c) => "+−-±∓×÷·⋅∘⊕⊗∪∩∧∨/".Contains(c);

    /// <summary>
    /// One glyph's LaTeX spelling, and whether it ends in a command word, after which a letter needs a
    /// separating space. An unmapped glyph and whitespace spell as nothing.
    /// </summary>
    public static (string Tex, bool Command) Spell(char c, PdfMathFont font)
    {
        if (IsUnmapped(c) || char.IsWhiteSpace(c)) return ("", false);
        if (char.IsAsciiLetter(c))
        {
            string? alphabet = font switch
            {
                PdfMathFont.Blackboard => "mathbb",
                PdfMathFont.Fraktur => "mathfrak",
                PdfMathFont.Script when char.IsAsciiLetterUpper(c) => "mathscr",
                PdfMathFont.Symbol when char.IsAsciiLetterUpper(c) => "mathcal",
                _ => null,
            };
            return (alphabet is null ? c.ToString() : $"\\{alphabet}{{{c}}}", false);
        }
        int struck = "ℝℕℤℚℂℙℍ".IndexOf(c);
        if (struck >= 0) return ($"\\mathbb{{{"RNZQCPH"[struck]}}}", false);
        // The CMMI `grave` slot draws the script l; an accent is split off before it is spelled.
        if (c == '`' && font == PdfMathFont.Italic) return ("\\ell", true);
        if ((GreekCommand(c) ?? SymbolCommand(c)) is { } name) return ("\\" + name, true);
        return (c switch
        {
            '\u2212' or '\u2013' => "-",
            '\u2032' => "'",
            '\u2033' => "''",
            '\u2217' => "*",
            '\u2236' => ":",
            '\u2044' => "/",
            '{' or '}' or '%' or '#' or '&' or '$' or '_' => "\\" + c,
            '^' => "\\hat{}",
            '~' => "\\sim",
            '\\' => "\\backslash",
            _ => c.ToString(),
        }, false);
    }
}
