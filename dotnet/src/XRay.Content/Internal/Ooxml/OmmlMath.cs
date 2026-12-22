using System.Text;
using System.Xml.Linq;
using XRay.Content.Internal.MathMarkup;

namespace XRay.Content.Internal.Ooxml;

/// <summary>
/// OMML (Office Math Markup Language) → LaTeX converter. Faithful port of
/// <c>extraction/docx/math/</c>. Operates on the already-parsed <see cref="XElement"/> subtree, whose
/// size and depth the caller has bounded.
/// </summary>
internal static class OmmlMath
{
    // ── MathNode tree ──────────────────────────────────────────────────────
    private enum FracType { Bar, NoBar, Linear, Skewed }

    private abstract record MathNode;
    private sealed record Run(string Text) : MathNode;
    private sealed record SSup(List<MathNode> Base, List<MathNode> Sup) : MathNode;
    private sealed record SSub(List<MathNode> Base, List<MathNode> Sub) : MathNode;
    private sealed record SSubSup(List<MathNode> Base, List<MathNode> Sub, List<MathNode> Sup) : MathNode;
    private sealed record Frac(List<MathNode> Num, List<MathNode> Den, FracType Type) : MathNode;
    private sealed record Rad(List<MathNode> Deg, List<MathNode> Body, bool DegHide) : MathNode;
    private sealed record Nary(string Chr, List<MathNode> Sub, List<MathNode> Sup, List<MathNode> Body, bool SubHide, bool SupHide, bool Stacked) : MathNode;
    private sealed record Delim(string BeginChr, string EndChr, string SepChr, List<List<MathNode>> Elements) : MathNode;
    private sealed record Func(List<MathNode> Name, List<MathNode> Body) : MathNode;
    private sealed record Acc(string Chr, List<MathNode> Body) : MathNode;
    private sealed record EqArr(List<List<MathNode>> Rows) : MathNode;
    private sealed record LimLow(List<MathNode> Body, List<MathNode> Lim) : MathNode;
    private sealed record LimUpp(List<MathNode> Body, List<MathNode> Lim) : MathNode;
    private sealed record Bar(List<MathNode> Body, bool Top) : MathNode;
    private sealed record GroupChr(string Chr, bool Top, List<MathNode> Body) : MathNode;
    private sealed record BorderBox(List<MathNode> Body) : MathNode;
    private sealed record Matrix(List<List<List<MathNode>>> Rows) : MathNode;
    private sealed record Group(List<MathNode> Children) : MathNode;
    private sealed record SPre(List<MathNode> Base, List<MathNode> Sub, List<MathNode> Sup) : MathNode;

    // ── Public entry points ─────────────────────────────────────────────────

    /// <summary>
    /// How deep formula containers may nest. Collecting and rendering recurse once per level, so this
    /// bounds the stack; a deeper formula is dropped whole. Rust: <c>MAX_MATH_NESTING</c>.
    /// </summary>
    private const int MaxNesting = 64;

    /// <summary>Convert an <c>m:oMath</c> element to LaTeX (inline math).</summary>
    public static string ConvertOMath(XElement oMath) =>
        Collect(oMath) is { } nodes ? RenderNodes(nodes).Trim() : "";

    /// <summary>Convert an <c>m:oMathPara</c> element to LaTeX (display math).</summary>
    public static string ConvertOMathPara(XElement oMathPara)
    {
        if (Collect(oMathPara) is not { } children) return "";
        var parts = new List<string>();
        foreach (var child in children)
            if (child is Group g)
            {
                string rendered = RenderNodes(g.Children).Trim();
                if (rendered.Length != 0) parts.Add(rendered);
            }
        return parts.Count == 0 ? RenderNodes(children).Trim() : string.Join(" \\\\ ", parts);
    }

    // ── Tree builder ─────────────────────────────────────────────────────────
    /// <summary>The formula's nodes, or <c>null</c> when it nests deeper than <see cref="MaxNesting"/>.</summary>
    private static List<MathNode>? Collect(XElement formula)
    {
        var collector = new Collector();
        var nodes = collector.CollectChildren(formula);
        return collector.TooDeep ? null : nodes;
    }

    private sealed class Collector
    {
        private int _depth;
        public bool TooDeep { get; private set; }

        public List<MathNode> CollectChildren(XElement parent)
        {
            if (_depth >= MaxNesting) TooDeep = true;
            if (TooDeep) return new();
            _depth++;
            try { return CollectNodes(parent); }
            finally { _depth--; }
        }

        private List<MathNode> CollectNodes(XElement parent)
        {
            var nodes = new List<MathNode>();
            foreach (var e in parent.Elements())
            {
                switch (e.Name.LocalName)
                {
                    case "r": nodes.Add(CollectRun(e)); break;
                    case "sSup": nodes.Add(new SSup(Child(e, "e"), Child(e, "sup"))); break;
                    case "sSub": nodes.Add(new SSub(Child(e, "e"), Child(e, "sub"))); break;
                    case "sSubSup": nodes.Add(new SSubSup(Child(e, "e"), Child(e, "sub"), Child(e, "sup"))); break;
                    case "f": nodes.Add(CollectFrac(e)); break;
                    case "rad": nodes.Add(CollectRad(e)); break;
                    case "nary": nodes.Add(CollectNary(e)); break;
                    case "d": nodes.Add(CollectDelim(e)); break;
                    case "func": nodes.Add(new Func(Child(e, "fName"), Child(e, "e"))); break;
                    case "acc": nodes.Add(CollectAcc(e)); break;
                    case "eqArr": nodes.Add(new EqArr(ChildrenList(e, "e"))); break;
                    case "limLow": nodes.Add(new LimLow(Child(e, "e"), Child(e, "lim"))); break;
                    case "limUpp": nodes.Add(new LimUpp(Child(e, "e"), Child(e, "lim"))); break;
                    case "bar": nodes.Add(CollectBar(e)); break;
                    case "groupChr": nodes.Add(CollectGroupChr(e)); break;
                    case "borderBox": nodes.Add(new BorderBox(Child(e, "e"))); break;
                    case "m": nodes.Add(CollectMatrix(e)); break;
                    case "box":
                    case "phant": nodes.Add(new Group(CollectElementBody(e))); break;
                    case "sPre": nodes.Add(new SPre(Child(e, "e"), Child(e, "sub"), Child(e, "sup"))); break;
                    case "oMath": nodes.Add(new Group(CollectChildren(e))); break;
                    // Unknown element: skipped entirely (matches Rust `skip_to_end`).
                }
            }
            return nodes;
        }

        private List<MathNode> Child(XElement parent, string localName)
        {
            var el = parent.Elements().FirstOrDefault(e => e.Name.LocalName == localName);
            return el is null ? new List<MathNode>() : CollectChildren(el);
        }

        private List<List<MathNode>> ChildrenList(XElement parent, string localName)
        {
            var list = new List<List<MathNode>>();
            foreach (var el in parent.Elements().Where(e => e.Name.LocalName == localName))
                list.Add(CollectChildren(el));
            return list;
        }

        private MathNode CollectRun(XElement r)
        {
            var text = new StringBuilder();
            foreach (var t in r.Elements().Where(e => e.Name.LocalName == "t"))
                text.Append(t.Value);
            // A newline in math text is a space: kept, it would split the equation in a table cell.
            return new Run(text.ToString().Replace('\r', ' ').Replace('\n', ' '));
        }

        private MathNode CollectFrac(XElement f)
        {
            var type = FracType.Bar;
            var fPr = f.Elements().FirstOrDefault(e => e.Name.LocalName == "fPr");
            if (fPr is not null)
            {
                var val = MVal(fPr.Elements().FirstOrDefault(e => e.Name.LocalName == "type"));
                type = val switch { "noBar" => FracType.NoBar, "lin" => FracType.Linear, "skw" => FracType.Skewed, _ => FracType.Bar };
            }
            return new Frac(Child(f, "num"), Child(f, "den"), type);
        }

        private MathNode CollectRad(XElement rad)
        {
            // An absent m:radPr or m:degHide is off, so the degree shows.
            bool degHide = false;
            var radPr = rad.Elements().FirstOrDefault(e => e.Name.LocalName == "radPr");
            if (radPr is not null)
            {
                var dh = radPr.Elements().FirstOrDefault(e => e.Name.LocalName == "degHide");
                if (dh is not null) degHide = MVal(dh) is not ("0" or "false" or "off");
            }
            return new Rad(Child(rad, "deg"), Child(rad, "e"), degHide);
        }

        private MathNode CollectNary(XElement nary)
        {
            string chr = "∫"; // integral default
            bool subHide = false, supHide = false, stacked = false;
            var naryPr = nary.Elements().FirstOrDefault(e => e.Name.LocalName == "naryPr");
            if (naryPr is not null)
                foreach (var p in naryPr.Elements())
                    switch (p.Name.LocalName)
                    {
                        case "chr": { var v = MVal(p); if (v is not null) chr = v; break; }
                        case "subHide": subHide = MVal(p) != "0"; break;
                        case "supHide": supHide = MVal(p) != "0"; break;
                        case "limLoc": stacked = MVal(p) == "undOvr"; break;
                    }
            return new Nary(chr, Child(nary, "sub"), Child(nary, "sup"), Child(nary, "e"), subHide, supHide, stacked);
        }

        private MathNode CollectDelim(XElement d)
        {
            string beginChr = "(", endChr = ")", sepChr = "|";
            var dPr = d.Elements().FirstOrDefault(e => e.Name.LocalName == "dPr");
            if (dPr is not null)
                foreach (var p in dPr.Elements())
                    switch (p.Name.LocalName)
                    {
                        case "begChr": { var v = MVal(p); if (v is not null) beginChr = v; break; }
                        case "endChr": { var v = MVal(p); if (v is not null) endChr = v; break; }
                        case "sepChr": { var v = MVal(p); if (v is not null) sepChr = v; break; }
                    }
            return new Delim(beginChr, endChr, sepChr, ChildrenList(d, "e"));
        }

        private MathNode CollectAcc(XElement acc)
        {
            string chr = "̂"; // combining circumflex (hat) default
            var accPr = acc.Elements().FirstOrDefault(e => e.Name.LocalName == "accPr");
            if (accPr is not null)
            {
                var v = MVal(accPr.Elements().FirstOrDefault(e => e.Name.LocalName == "chr"));
                if (v is not null) chr = v;
            }
            return new Acc(chr, Child(acc, "e"));
        }

        private MathNode CollectBar(XElement bar)
        {
            bool top = true;
            var barPr = bar.Elements().FirstOrDefault(e => e.Name.LocalName == "barPr");
            if (barPr is not null)
            {
                var v = MVal(barPr.Elements().FirstOrDefault(e => e.Name.LocalName == "pos"));
                if (v is not null) top = v != "bot";
            }
            return new Bar(Child(bar, "e"), top);
        }

        private MathNode CollectGroupChr(XElement groupChr)
        {
            string chr = "\u23DF"; // bottom brace
            bool top = false;
            foreach (var p in groupChr.Elements().Where(e => e.Name.LocalName == "groupChrPr").Elements())
            {
                if (p.Name.LocalName == "chr") chr = MVal(p) ?? chr;
                if (p.Name.LocalName == "pos" && MVal(p) is { } position) top = position == "top";
            }
            return new GroupChr(chr, top, Child(groupChr, "e"));
        }

        private MathNode CollectMatrix(XElement m)
        {
            var rows = new List<List<List<MathNode>>>();
            foreach (var mr in m.Elements().Where(e => e.Name.LocalName == "mr"))
                rows.Add(ChildrenList(mr, "e"));
            return new Matrix(rows);
        }

        private List<MathNode> CollectElementBody(XElement el)
        {
            var children = new List<MathNode>();
            foreach (var e in el.Elements())
                if (e.Name.LocalName == "e") children.AddRange(CollectChildren(e));
            return children;
        }

        private static string? MVal(XElement? e) =>
            e?.Attributes().FirstOrDefault(a => a.Name.LocalName == "val")?.Value;
    }

    // ── LaTeX renderer ─────────────────────────────────────────────────────
    private static string RenderNodes(List<MathNode> nodes)
    {
        var sb = new StringBuilder();
        foreach (var n in nodes) RenderNode(n, sb);
        return sb.ToString();
    }

    private static void RenderNode(MathNode node, StringBuilder o)
    {
        switch (node)
        {
            case Run run: MathSymbols.RenderRunText(run.Text, o); break;
            case SSup s:
                RenderGroup(s.Base, o); o.Append("^{"); o.Append(RenderNodes(s.Sup)); o.Append('}');
                break;
            case SSub s:
                RenderGroup(s.Base, o); o.Append("_{"); o.Append(RenderNodes(s.Sub)); o.Append('}');
                break;
            case SSubSup s:
                RenderGroup(s.Base, o); o.Append("_{"); o.Append(RenderNodes(s.Sub));
                o.Append("}^{"); o.Append(RenderNodes(s.Sup)); o.Append('}');
                break;
            case Frac f:
                switch (f.Type)
                {
                    case FracType.Bar:
                        o.Append("\\frac{"); o.Append(RenderNodes(f.Num)); o.Append("}{"); o.Append(RenderNodes(f.Den)); o.Append('}');
                        break;
                    case FracType.NoBar:
                        o.Append("\\binom{"); o.Append(RenderNodes(f.Num)); o.Append("}{"); o.Append(RenderNodes(f.Den)); o.Append('}');
                        break;
                    default: // Linear | Skewed
                        string numS = RenderNodes(f.Num), denS = RenderNodes(f.Den);
                        if (Utf8Len(numS) > 1) { o.Append('{'); o.Append(numS); o.Append('}'); } else o.Append(numS);
                        o.Append('/');
                        if (Utf8Len(denS) > 1) { o.Append('{'); o.Append(denS); o.Append('}'); } else o.Append(denS);
                        break;
                }
                break;
            case Rad r:
                o.Append("\\sqrt");
                if (!r.DegHide && r.Deg.Count != 0)
                {
                    string degS = RenderNodes(r.Deg);
                    if (degS.Length != 0) { o.Append('['); o.Append(degS); o.Append(']'); }
                }
                o.Append('{'); o.Append(RenderNodes(r.Body)); o.Append('}');
                break;
            case Nary n:
                bool showsLimits = (!n.SubHide && n.Sub.Count != 0) || (!n.SupHide && n.Sup.Count != 0);
                o.Append(NaryOperator(n.Chr, n.Stacked && showsLimits));
                if (!n.SubHide && n.Sub.Count != 0) { o.Append("_{"); o.Append(RenderNodes(n.Sub)); o.Append('}'); }
                if (!n.SupHide && n.Sup.Count != 0) { o.Append("^{"); o.Append(RenderNodes(n.Sup)); o.Append('}'); }
                if (n.Body.Count != 0) { o.Append('{'); o.Append(RenderNodes(n.Body)); o.Append('}'); }
                break;
            case Delim d:
                o.Append("\\left"); o.Append(DelimChrToLatex(d.BeginChr));
                for (int i = 0; i < d.Elements.Count; i++)
                {
                    if (i > 0) o.Append(DelimSepToLatex(d.SepChr));
                    o.Append(RenderNodes(d.Elements[i]));
                }
                o.Append("\\right"); o.Append(DelimChrToLatex(d.EndChr));
                break;
            case Func fn:
                string funcName = RenderNodes(fn.Name);
                if (MathSymbols.OperatorNameToLatex(funcName.Trim()) is { } known) o.Append(known.Latex);
                else if (IsLimitName(fn.Name)) o.Append(funcName);
                else { o.Append("\\mathrm{"); o.Append(funcName); o.Append('}'); }
                o.Append('{'); o.Append(RenderNodes(fn.Body)); o.Append('}');
                break;
            case Acc a:
                o.Append(AccentChrToLatex(a.Chr)); o.Append('{'); o.Append(RenderNodes(a.Body)); o.Append('}');
                break;
            case EqArr eq:
                o.Append("\\begin{aligned}");
                for (int i = 0; i < eq.Rows.Count; i++)
                {
                    if (i > 0) o.Append(" \\\\ ");
                    o.Append(RenderNodes(eq.Rows[i]));
                }
                o.Append("\\end{aligned}");
                break;
            case LimLow l when LimitsBase(l.Body) is { } lower:
                o.Append(lower).Append("_{").Append(RenderNodes(l.Lim)).Append('}');
                break;
            case LimUpp l when LimitsBase(l.Body) is { } upper:
                o.Append(upper).Append("^{").Append(RenderNodes(l.Lim)).Append('}');
                break;
            case GroupChr { Chr: "\u23DE" or "\u23DF" } brace:
                o.Append(brace.Top ? "\\overbrace{" : "\\underbrace{").Append(RenderNodes(brace.Body)).Append('}');
                break;
            case GroupChr g:
                o.Append(g.Top ? "\\overset{" : "\\underset{");
                MathSymbols.RenderRunText(g.Chr, o);
                o.Append("}{").Append(RenderNodes(g.Body)).Append('}');
                break;
            case LimLow l:
                o.Append("\\underset{"); o.Append(RenderNodes(l.Lim)); o.Append("}{"); o.Append(RenderNodes(l.Body)); o.Append('}');
                break;
            case LimUpp l:
                o.Append("\\overset{"); o.Append(RenderNodes(l.Lim)); o.Append("}{"); o.Append(RenderNodes(l.Body)); o.Append('}');
                break;
            case Bar b:
                o.Append(b.Top ? "\\overline{" : "\\underline{"); o.Append(RenderNodes(b.Body)); o.Append('}');
                break;
            case BorderBox bb:
                o.Append("\\boxed{"); o.Append(RenderNodes(bb.Body)); o.Append('}');
                break;
            case Matrix mx:
                o.Append("\\begin{matrix}");
                for (int i = 0; i < mx.Rows.Count; i++)
                {
                    if (i > 0) o.Append(" \\\\ ");
                    var row = mx.Rows[i];
                    for (int j = 0; j < row.Count; j++)
                    {
                        if (j > 0) o.Append(" & ");
                        o.Append(RenderNodes(row[j]));
                    }
                }
                o.Append("\\end{matrix}");
                break;
            case Group g: o.Append(RenderNodes(g.Children)); break;
            case SPre sp:
                o.Append("{}_{"); o.Append(RenderNodes(sp.Sub)); o.Append("}^{"); o.Append(RenderNodes(sp.Sup)); o.Append('}');
                RenderGroup(sp.Base, o);
                break;
        }
    }

    private static void RenderGroup(List<MathNode> nodes, StringBuilder o)
    {
        string rendered = RenderNodes(nodes);
        bool needsBraces = RuneCount(rendered) > 1 && !rendered.StartsWith('\\') && !rendered.StartsWith('{');
        if (needsBraces) { o.Append('{'); o.Append(rendered); o.Append('}'); }
        else o.Append(rendered);
    }

    /// <summary>
    /// The LaTeX of a limit's base that takes the limit as a script (<c>\lim_{n}</c>, <c>\sum_{i}</c>),
    /// as MathML's <c>munder</c> and <c>mover</c> do.
    /// </summary>
    private static string? LimitsBase(List<MathNode> nodes) => nodes switch
    {
        [Run run] => MathSymbols.LimitsOperatorToLatex(run.Text.Trim()),
        [Group group] => LimitsBase(group.Children),
        _ => null,
    };

    /// <summary>Whether a function name is a name that takes limits with its limit, which is how Word
    /// writes <c>lim</c>.</summary>
    private static bool IsLimitName(List<MathNode> name) => name switch
    {
        [LimLow limit] => LimitsBase(limit.Body) is not null,
        [LimUpp limit] => LimitsBase(limit.Body) is not null,
        [Group group] => IsLimitName(group.Children),
        _ => false,
    };

    /// <summary>The n-ary operator, with <c>\limits</c> on an integral whose limits are <paramref
    /// name="stacked"/> under and over it.</summary>
    private static string NaryOperator(string chr, bool stacked)
    {
        if (stacked && MathSymbols.LimitsOperatorToLatex(chr) is { } withLimits) return withLimits;
        return Rune.TryGetRuneAt(chr, 0, out var rune) && MathSymbols.BigOperatorToLatex(rune) is { } latex
            ? latex.TrimEnd() : chr;
    }

    private static int RuneCount(string s)
    {
        int n = 0;
        foreach (var _ in s.EnumerateRunes()) n++;
        return n;
    }

    private static int Utf8Len(string s) => Encoding.UTF8.GetByteCount(s);

    // ── Character mapping tables ─────────────────────────────────────────────
    private static string DelimChrToLatex(string chr) => chr switch
    {
        "(" or ")" or "[" or "]" => chr,
        "{" => "\\{",
        "}" => "\\}",
        "|" => "|",
        "‖" => "\\|",
        "〈" or "⟨" => "\\langle",
        "〉" or "⟩" => "\\rangle",
        "⌊" => "\\lfloor",
        "⌋" => "\\rfloor",
        "⌈" => "\\lceil",
        "⌉" => "\\rceil",
        "" => ".",
        _ => chr,
    };

    private static string DelimSepToLatex(string sep) => sep == "|" ? " \\mid " : sep;

    private static string AccentChrToLatex(string chr)
    {
        if (chr.Length > 0)
            switch (chr[0])
            {
                case '̂': case '^': return "\\hat";
                case '̃': case '~': return "\\tilde";
                case '̄': case '̅': return "\\bar";
                case '⃗': case '→': return "\\vec";
                case '̇': return "\\dot";
                case '̈': return "\\ddot";
                case '̌': return "\\check";
                case '̆': return "\\breve";
                case '́': return "\\acute";
                case '̀': return "\\grave";
            }
        return "\\hat";
    }
}
