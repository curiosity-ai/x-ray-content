using System.Text;
using System.Text.RegularExpressions;
using XRay.Content.Rendering;

namespace XRay.Content.Internal.Commonmark;

/// <summary>
/// The rewrites a tree gets before it is written as Markdown, so that code, math, a list's spacing and
/// inline HTML read back as what they are. Port of <c>prepare_ast</c> in
/// <c>crates/xberg/src/rendering/markdown.rs</c> with <c>keep_code_literal</c> and
/// <c>keep_underscore_lines_as_text</c> of <c>rendering/comrak_bridge.rs</c>. The HTML writer escapes all
/// of this itself.
/// </summary>
internal static class MarkdownPrepare
{
    public static void Prepare(MdNode root)
    {
        foreach (var node in root.Descendants())
            if (node.Type == NodeType.Text && node.Literal.Contains('\t')) node.Literal = node.Literal.Replace('\t', ' ');

        StripArxivStamp(root);
        KeepUnderscoreLinesAsText(root);
        KeepCodeLiteral(root);
        LowerInlineHtml(root);
        KeepEmphasisAsterisks(root);
    }

    // ---- arXiv margin stamp ----------------------------------------------

    /// <summary>The longest tail of a paragraph that can hold a stamp (<c>rendering/arxiv_stamp.rs</c>).</summary>
    private const int MaxStampTail = 160;

    /// <summary>How much of the document's text is searched for the stamp, which is on its first page.</summary>
    private const int StampSearchLimit = 6000;

    private static readonly Regex Stamp = new(
        @"arXiv:[0-9]{4}\.[0-9]{4,5}v[0-9]+\s*\[[A-Za-z][A-Za-z0-9._-]*\]\s*[0-9]{1,2}\s+[A-Z][a-z]{2,8}\s+[0-9]{4}\s*\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    /// <summary>
    /// Drops the arXiv margin stamp: the identifier with its version, the category and the date, at the
    /// end of a block. A citation never carries the date after the category, so it stays.
    /// </summary>
    private static void StripArxivStamp(MdNode root)
    {
        int searched = 0;
        foreach (var node in root.Descendants())
        {
            if (searched >= StampSearchLimit) return;
            if (node.Type != NodeType.Text) continue;
            searched += Encoding.UTF8.GetByteCount(node.Literal);
            if (!EndsItsBlock(node) || StampStart(node.Literal) is not { } start) continue;
            node.Literal = node.Literal[..start].TrimEnd();
            return;
        }
    }

    internal static int? StampStart(string text)
    {
        int from = Math.Max(0, text.Length - MaxStampTail);
        var match = Stamp.Match(text, from);
        if (!match.Success) return null;
        return match.Index == 0 || char.IsWhiteSpace(text[match.Index - 1]) ? match.Index : null;
    }

    private static bool EndsItsBlock(MdNode node)
    {
        for (var inner = node; inner.Next is null; inner = inner.Parent)
            if (inner.Parent is null || inner.Parent.IsBlock) return true;
        return false;
    }

    // ---- lines of underscores --------------------------------------------

    /// <summary>
    /// Writes the first underscore run of a line that holds nothing else as literal ones:
    /// CommonMark reads such a line back as a thematic break and drops its text.
    /// </summary>
    private static void KeepUnderscoreLinesAsText(MdNode root)
    {
        foreach (var paragraph in root.Descendants().Where(n => n.Type == NodeType.Paragraph).ToList())
        {
            var line = new List<MdNode>();
            foreach (var child in paragraph.Children().ToList())
            {
                if (child.Type is not (NodeType.LineBreak or NodeType.SoftBreak))
                {
                    line.Add(child);
                    continue;
                }
                if (ReadsAsRule(line)) EscapeFirstUnderscoreRun(line);
                line.Clear();
            }
            if (ReadsAsRule(line)) EscapeFirstUnderscoreRun(line);
        }
    }

    private static bool ReadsAsRule(List<MdNode> line)
    {
        if (line.Count == 0 || line.Exists(n => n.Type != NodeType.Text)) return false;
        string text = line.Count == 1 ? line[0].Literal : string.Concat(line.Select(n => n.Literal));
        var rest = WithoutContainerMarkers(text);
        return rest.IndexOfAnyExcept("_ \t") < 0 && rest.Count('_') >= 3;
    }

    private static ReadOnlySpan<char> WithoutContainerMarkers(ReadOnlySpan<char> line)
    {
        while (true)
        {
            var trimmed = line.TrimStart(" \t");
            if (trimmed.IsEmpty) return line;
            int digits = 0;
            while (digits < 10 && digits < trimmed.Length && char.IsAsciiDigit(trimmed[digits])) digits++;
            int marker;
            if (trimmed[0] is '*' or '+' or '-' or '>') marker = 1;
            else if (digits is >= 1 and <= 9 && digits < trimmed.Length && trimmed[digits] is '.' or ')') marker = digits + 1;
            else return line;

            if (marker >= trimmed.Length || trimmed[marker] is not (' ' or '\t')) return line;
            line = trimmed[(marker + 1)..];
        }
    }

    private static void EscapeFirstUnderscoreRun(List<MdNode> line)
    {
        foreach (var node in line)
        {
            string text = node.Literal;
            int start = text.IndexOf('_');
            if (start < 0) continue;

            int end = start;
            while (end < text.Length && text[end] == '_') end++;
            if (start > 0) node.InsertBefore(Text(text[..start]));
            for (int i = start; i < end; i++) node.InsertBefore(MdNode.LiteralUnderscore());
            if (end < text.Length) node.Literal = text[end..];
            else node.Detach();
            return;
        }
    }

    // ---- code and math ---------------------------------------------------

    /// <summary>
    /// Text in code spans, code blocks and math must not turn into markup. Math becomes dollar math:
    /// <c>$$</c> lines for display math alone in a paragraph, <c>$tex$</c> or <c>$$tex$$</c> otherwise.
    /// Math whose TeX holds a backtick, or that shares a block with code holding a <c>$</c>, is written as
    /// code instead.
    /// </summary>
    private static void KeepCodeLiteral(MdNode root)
    {
        foreach (var node in root.Descendants().ToList())
        {
            ClearSpanMarkers(node);
            switch (node.Type)
            {
                case NodeType.CodeBlock:
                    node.CodeBlock.Literal = UnixLines(node.CodeBlock.Literal);
                    node.CodeBlock.Info = node.CodeBlock.Info.ReplaceLineEndingsWithSpace();
                    break;
                case NodeType.Code when node.Code.Literal.Length == 0:
                    node.Detach();
                    break;
                case NodeType.Math:
                    if (node.Math.Literal.AsSpan().IsWhiteSpace()) node.Detach();
                    else if (node.Math.Literal.Contains('`'))
                        WriteMathAsCode(node, node.Math.DisplayMath && AloneIn(node) is not null);
                    break;
            }
        }

        foreach (var node in root.Descendants().ToList())
        {
            if (node.Type != NodeType.Paragraph) continue;
            TrimParagraphStart(node);
            // An empty paragraph writes nothing, but it would open its item with a blank line.
            if (node.FirstChild is null) node.Detach();
        }

        foreach (var node in root.Descendants())
            if (node.Type == NodeType.List) node.List.Tight = IsTight(node);

        foreach (var block in BlocksWithDollars(root))
        {
            bool codeHoldsDollar = block.Descendants().Any(n => n.Type == NodeType.Code && n.Code.Literal.Contains('$'));
            foreach (var node in block.Descendants().ToList())
            {
                if (node.Type == NodeType.Text) EscapeDollars(node);
                else if (node.Type == NodeType.Math && codeHoldsDollar) WriteMathAsCode(node, alone: false);
            }
        }

        foreach (var node in root.Descendants().ToList())
            if (node.Type == NodeType.Math) WriteDollarMath(node);

        // The writer gives a Strong inside a Strong no marks of its own, so code spans on either side of one
        // would touch. Flattening it first lets the merge below see them.
        foreach (var node in root.Descendants().ToList())
        {
            if (node is not { Type: NodeType.Strong, Parent.Type: NodeType.Strong }) continue;
            while (node.FirstChild is { } child) node.InsertBefore(child);
            node.Detach();
        }

        foreach (var node in root.Descendants().ToList())
            if (node.Type == NodeType.Code && node.Parent is not null) MergeFollowingCode(node);

        foreach (var node in root.Descendants().ToList())
        {
            if (node.Type == NodeType.CodeBlock)
            {
                node.CodeBlock.Literal = LiteralSpan.Mark(node.CodeBlock.Literal);
            }
            else if (node.Type == NodeType.Code)
            {
                // Marked from outside: inside, the marker would change the fence the writer picks.
                node.InsertBefore(Raw(LiteralSpan.Open.ToString()));
                node.InsertAfter(Raw(LiteralSpan.Close.ToString()));
            }
        }
    }

    private static void ClearSpanMarkers(MdNode node)
    {
        switch (node.Type)
        {
            case NodeType.Text or NodeType.HtmlInline or NodeType.HtmlBlock:
                node.Literal = LiteralSpan.WithoutMarkers(node.Literal);
                break;
            case NodeType.Raw when !node.IsLiteralSpan:
                node.Literal = LiteralSpan.WithoutMarkers(node.Literal);
                break;
            case NodeType.Code: node.Code.Literal = LiteralSpan.WithoutMarkers(node.Code.Literal); break;
            case NodeType.CodeBlock:
                node.CodeBlock.Literal = LiteralSpan.WithoutMarkers(node.CodeBlock.Literal);
                node.CodeBlock.Info = LiteralSpan.WithoutMarkers(node.CodeBlock.Info);
                break;
            case NodeType.Math: node.Math.Literal = LiteralSpan.WithoutMarkers(node.Math.Literal); break;
            case NodeType.Link or NodeType.Image:
                node.Link.Url = LiteralSpan.WithoutMarkers(node.Link.Url);
                node.Link.Title = LiteralSpan.WithoutMarkers(node.Link.Title);
                break;
            case NodeType.FootnoteReference:
                node.FootnoteReference.Name = LiteralSpan.WithoutMarkers(node.FootnoteReference.Name);
                break;
            case NodeType.FootnoteDefinition:
                node.FootnoteDefinition.Name = LiteralSpan.WithoutMarkers(node.FootnoteDefinition.Name);
                break;
            case NodeType.Alert when node.Alert.Title is { } title:
                node.Alert.Title = LiteralSpan.WithoutMarkers(title);
                break;
        }
    }

    /// <summary>A lone <c>\r</c> ends a CommonMark line too, but the writer re-adds a prefix only after <c>\n</c>.</summary>
    internal static string UnixLines(string text) =>
        !text.Contains('\r') ? text : string.Create(text.Length, text, static (span, source) =>
        {
            for (int i = 0; i < source.Length; i++)
                span[i] = source[i] == '\r' && !(i + 1 < source.Length && source[i + 1] == '\n') ? '\n' : source[i];
        });

    private static string ReplaceLineEndingsWithSpace(this string text) =>
        text.AsSpan().IndexOfAny('\r', '\n') < 0 ? text : text.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ');

    /// <summary>A reader strips a paragraph's leading blanks, but after a list marker they move the item's
    /// content column away from where the writer indents the item's other blocks.</summary>
    private static void TrimParagraphStart(MdNode paragraph)
    {
        while (paragraph.FirstChild is { Type: NodeType.Text } child)
        {
            child.Literal = child.Literal.TrimStart(' ', '\t', '\r', '\n');
            if (child.Literal.Length > 0) return;
            child.Detach();
        }
    }

    /// <summary>
    /// Whether the items of a list read back when written one newline apart: each is one paragraph,
    /// optionally followed by a list that can interrupt it, which a list whose first item is empty, or an
    /// ordered one that does not start at 1, cannot.
    /// </summary>
    private static bool IsTight(MdNode list)
    {
        foreach (var item in list.Children())
        {
            if (item.FirstChild is not { } first || !OpensWithText(first)) return false;
            if (first.Next is not { } second) continue;
            if (second.Next is not null || second.Type != NodeType.List) return false;
            if (second.List.ListType != ListType.Bullet && second.List.Start != 1) return false;
            if (second.FirstChild?.FirstChild is not { } nested || !OpensWithText(nested)) return false;
        }
        return true;
    }

    private static bool OpensWithText(MdNode paragraph) =>
        paragraph is { Type: NodeType.Paragraph, FirstChild: { } child } && child.Type switch
        {
            NodeType.Text => child.Literal.Length > 0,
            NodeType.SoftBreak or NodeType.LineBreak => false,
            _ => true,
        };

    /// <summary>
    /// The outermost blocks in which a reader could pair a <c>$</c> of the prose with one of a formula or a
    /// code span. Readers pair across the paragraphs of a tight item, which are one newline apart.
    /// </summary>
    private static List<MdNode> BlocksWithDollars(MdNode root)
    {
        var blocks = new List<MdNode>();
        var seen = new HashSet<MdNode>(ReferenceEqualityComparer.Instance);
        foreach (var node in root.Descendants())
        {
            if (node.Type != NodeType.Math && !(node.Type == NodeType.Code && node.Code.Literal.Contains('$'))) continue;
            var block = node;
            while (!block.IsBlock) block = block.Parent!;
            for (var ancestor = block; ancestor is not null; ancestor = ancestor.Parent)
                if (InTightItem(ancestor)) block = ancestor;
            if (seen.Add(block)) blocks.Add(block);
        }
        return blocks.FindAll(block =>
        {
            for (var ancestor = block.Parent; ancestor is not null; ancestor = ancestor.Parent)
                if (seen.Contains(ancestor)) return false;
            return true;
        });
    }

    private static bool InTightItem(MdNode node) =>
        node.Type is NodeType.Item or NodeType.TaskItem && node.Parent is { Type: NodeType.List, List.Tight: true };

    private static void EscapeDollars(MdNode node)
    {
        if (!node.Literal.Contains('$')) return;
        string[] pieces = node.Literal.Split('$');
        for (int i = 0; i < pieces.Length - 1; i++)
        {
            if (pieces[i].Length > 0) node.InsertBefore(Text(pieces[i]));
            node.InsertBefore(Raw("\\$"));
        }
        node.Literal = pieces[^1];
    }

    private static void MergeFollowingCode(MdNode node)
    {
        StringBuilder? merged = null;
        while (node.Next is { } next)
        {
            if (next.Type == NodeType.Code) (merged ??= new StringBuilder(node.Code.Literal)).Append(next.Code.Literal);
            else if (next.Type != NodeType.Text || next.Literal.Length > 0) break;
            next.Detach();
        }
        if (merged is not null) node.Code.Literal = merged.ToString();
    }

    /// <summary>The paragraph that holds nothing but <paramref name="node"/> and blanks.</summary>
    private static MdNode? AloneIn(MdNode node)
    {
        if (node.Parent is not { Type: NodeType.Paragraph } paragraph) return null;
        for (var child = paragraph.FirstChild; child is not null; child = child.Next)
        {
            bool blank = ReferenceEquals(child, node)
                || child.Type is NodeType.SoftBreak or NodeType.LineBreak
                || (child.Type == NodeType.Text && child.Literal.AsSpan().IsWhiteSpace());
            if (!blank) return null;
        }
        return paragraph;
    }

    private static void WriteMathAsCode(MdNode node, bool alone)
    {
        string tex = node.Math.Literal;
        if (alone && node.Parent is { } paragraph)
        {
            while (paragraph.FirstChild is { } child) child.Detach();
            paragraph.Type = NodeType.CodeBlock;
            paragraph.CodeBlock = new NodeCodeBlock
            {
                Fenced = true, FenceChar = (byte)'`', FenceLength = 3, Info = "math", Literal = UnixLines(tex), Closed = true,
            };
            return;
        }
        node.Type = NodeType.Code;
        node.Code = new NodeCode { NumBackticks = 1, Literal = TexText.JoinLines(tex) };
    }

    /// <summary>
    /// Writes a formula between its dollars. A reader applies the CommonMark escapes to the TeX before it
    /// looks for math, so inline and one-line math is escaped text; only math between <c>$$</c> lines is
    /// read as it is.
    /// </summary>
    private static void WriteDollarMath(MdNode node)
    {
        string tex = node.Math.Literal;
        bool display = node.Math.DisplayMath;
        string delimiter = display ? "$$" : "$";
        var paragraph = AloneIn(node);
        if (!display || paragraph is null)
        {
            if (ClosesTooEarlyOrLate(node)) WriteMathAsCode(node, alone: false);
            else BecomeRaw(node, DelimitedMath(delimiter, InlineTex(tex)));
            return;
        }

        bool oneLine = paragraph.Parent is not { Type: NodeType.Document };
        bool comment = TexText.HasComment(tex);
        tex = EscapeMathDollars(UnixLines(tex));
        var lines = RenderCommon.SplitLines(tex).ToList();
        oneLine |= lines.Exists(OpensBlock);
        if (oneLine && comment)
        {
            WriteMathAsCode(node, alone: true);
        }
        else if (oneLine)
        {
            string joined = string.Join(' ', lines.Select(l => l.Trim()).Where(l => l.Length > 0));
            BecomeRaw(node, DelimitedMath("$$", GuardTrailingBackslash(joined)));
        }
        else
        {
            var kept = RenderCommon.SplitLines(NeutralizeMarkup(tex)).Select(l => l.TrimEnd()).Where(l => l.Length > 0);
            BecomeRaw(node, LiteralSpan.Mark("$$\n" + string.Join('\n', kept) + "\n$$"));
        }
    }

    private static void BecomeRaw(MdNode node, string literal)
    {
        node.Type = NodeType.Raw;
        node.Literal = literal;
    }

    private static bool ClosesTooEarlyOrLate(MdNode node)
    {
        // The next formula is still a math node here: formulas are written in document order.
        if (node.Next is { Type: NodeType.Math }) return true;
        if (node.Math.DisplayMath) return false;
        bool digitFollows = node.Next is { Type: NodeType.Text, Literal.Length: > 0 } next && char.IsAsciiDigit(next.Literal[0]);
        return digitFollows || TexText.JoinLines(node.Math.Literal).EndsWith('\\');
    }

    /// <summary>A formula as text between its dollars, as this writer puts one in prose.</summary>
    internal static string EscapedMathText(string tex, bool display) => DelimitedMath(display ? "$$" : "$", InlineTex(tex));

    private static string InlineTex(string tex) => GuardTrailingBackslash(EscapeMathDollars(TexText.JoinLines(tex)));

    private static string GuardTrailingBackslash(string tex) => tex.EndsWith('\\') ? tex + " " : tex;

    private static string DelimitedMath(string delimiter, string tex) =>
        delimiter + EscapeTex(tex) + (delimiter == "$$" && tex.EndsWith('$') ? " " : "") + delimiter;

    /// <summary>TeX as Markdown text that a reader applying the CommonMark escapes turns back into it.</summary>
    private static string EscapeTex(string tex)
    {
        var sb = new StringBuilder(tex.Length + 8);
        for (int i = 0; i < tex.Length; i++)
        {
            char c = tex[i];
            char next = i + 1 < tex.Length ? tex[i + 1] : '\0';
            switch (c)
            {
                case '\\' when char.IsAscii(next) && Ctype.IsPunctChar(next):
                    // The renderer's last pass drops a backslash before these, so it is a reference there.
                    sb.Append("_[]()*=-#".Contains(next) ? "&#92;" : @"\\");
                    break;
                case '$': sb.Append(@"\$"); break;
                case '*' or '[' or ']' or '`': sb.Append("&#").Append((int)c).Append(';'); break;
                // Not `\_`: a reader that leaves math alone would take that for TeX's own escape.
                case '_' when i == 0 || !char.IsLetterOrDigit(tex[i - 1]): sb.Append("&#95;"); break;
                case '~': sb.Append(@"\~"); break;
                case '<' when char.IsAsciiLetter(next) || next is '/' or '!' or '?': sb.Append(@"\<"); break;
                case '&' when char.IsAsciiLetterOrDigit(next) || next == '#': sb.Append(@"\&"); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    private static string EscapeMathDollars(string tex)
    {
        if (!tex.Contains('$')) return tex;
        var sb = new StringBuilder(tex.Length + 4);
        int backslashes = 0;
        foreach (char c in tex)
        {
            if (c == '$' && backslashes % 2 == 0) sb.Append('\\');
            backslashes = c == '\\' ? backslashes + 1 : 0;
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static bool OpensBlock(string line)
    {
        var text = line.AsSpan().TrimStart();
        if (text.IsEmpty) return false;
        if (">#-+*=_~`|:[".Contains(text[0])) return true;
        int digits = 0;
        while (digits < text.Length && char.IsAsciiDigit(text[digits])) digits++;
        return digits > 0 && digits < text.Length && text[digits] is '.' or ')';
    }

    /// <summary>
    /// A space after a <c>&lt;</c> that could open a tag or an autolink; it changes nothing in TeX.
    /// </summary>
    private static string NeutralizeMarkup(string tex)
    {
        if (!tex.Contains('<')) return tex;
        int lastCloser = tex.LastIndexOf('>');
        var sb = new StringBuilder(tex.Length + 8);
        bool lineStart = true;
        for (int i = 0; i < tex.Length; i++)
        {
            char c = tex[i];
            sb.Append(c);
            if (c != '<')
            {
                lineStart = c == '\n' || (lineStart && char.IsWhiteSpace(c));
                continue;
            }
            char next = i + 1 < tex.Length ? tex[i + 1] : '\0';
            if ((lastCloser > i || lineStart) && (char.IsAsciiLetter(next) || next is '/' or '!' or '?')) sb.Append(' ');
            lineStart = false;
        }
        return sb.ToString();
    }

    // ---- inline HTML and emphasis ----------------------------------------

    /// <summary>Superscripts, subscripts and underlines have no CommonMark markup, so they are HTML tags.</summary>
    private static void LowerInlineHtml(MdNode root)
    {
        foreach (var node in root.Descendants().ToList())
        {
            string? tag = node.Type switch
            {
                NodeType.Superscript => "sup",
                NodeType.Subscript => "sub",
                NodeType.Underline => "u",
                _ => null,
            };
            if (tag is null) continue;
            node.InsertBefore(new MdNode(NodeType.HtmlInline) { Literal = $"<{tag}>" });
            while (node.FirstChild is { } child) node.InsertBefore(child);
            node.InsertBefore(new MdNode(NodeType.HtmlInline) { Literal = $"</{tag}>" });
            node.Detach();
        }
    }

    /// <summary>
    /// The writer picks <c>_</c> for an emphasis next to, or alone inside, another, which does not close
    /// before a letter. An empty text beside it keeps the writer on <c>*</c>.
    /// </summary>
    private static void KeepEmphasisAsterisks(MdNode root)
    {
        static bool IsEmphasis(MdNode? node) => node is { Type: NodeType.Emph or NodeType.Strong };

        foreach (var node in root.Descendants().ToList())
        {
            if (!IsEmphasis(node)) continue;
            if (IsEmphasis(node.Prev)) node.InsertBefore(Text(""));
            else if (node.Prev is null && node.Next is null && IsEmphasis(node.Parent)) node.InsertAfter(Text(""));
        }
    }

    private static MdNode Text(string literal) => new(NodeType.Text) { Literal = literal };

    private static MdNode Raw(string literal) => new(NodeType.Raw) { Literal = literal };
}
