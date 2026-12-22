using System.Text;
using System.Text.RegularExpressions;
using XRay.Content.Core;
using XRay.Content.Internal.Commonmark;
using XRay.Content.Internal.MathMarkup;
using XRay.Content.Rendering;

namespace XRay.Content.Internal.Html;

/// <summary>
/// The equations of an HTML page. Markdown output gets them as <c>$...$</c> where they stand: the
/// conversion flattens a <c>&lt;math&gt;</c> and would escape LaTeX, so equations go through it as
/// placeholders and are written back after. Port of <c>extractors/html/math_markdown.rs</c>.
/// </summary>
internal sealed class HtmlMath
{
    private readonly record struct Equation(string Latex, bool Display);

    private readonly List<Equation> _equations = new();
    private readonly string _prefix;

    private HtmlMath(string prefix) => _prefix = prefix;

    /// <summary>Each equation's LaTeX, in document order.</summary>
    public IEnumerable<string> Formulas => _equations.Select(e => e.Latex);

    /// <summary>
    /// The elements named <paramref name="tag"/> in a page's source, each up to its first end tag. One
    /// forward scan: an element that is never closed ends it.
    /// </summary>
    public static IEnumerable<(int Start, int Body, int End)> Elements(string html, string tag)
    {
        string open = "<" + tag, close = "</" + tag;
        int at = 0;
        while ((at = html.IndexOf(open, at, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            Cancel.ThrowIfRequested();
            int after = at + open.Length;
            if (after < html.Length && (char.IsLetterOrDigit(html[after]) || html[after] == '_')) { at = after; continue; }
            int body = html.IndexOf('>', after);
            int end = body < 0 ? -1 : html.IndexOf(close, body, StringComparison.OrdinalIgnoreCase);
            int stop = end < 0 ? -1 : html.IndexOf('>', end);
            if (stop < 0) yield break;
            yield return (at, body + 1, stop + 1);
            at = stop + 1;
        }
    }

    /// <summary>Replaces the page's MathML with placeholders; null when it holds no equation.</summary>
    public static HtmlMath? Mask(ref string html)
    {
        HtmlMath? math = null;
        StringBuilder? masked = null;
        int copied = 0;
        using var drawings = Elements(html, "svg").GetEnumerator();
        bool more = drawings.MoveNext();
        foreach (var (start, _, end) in Elements(html, "math"))
        {
            // A drawing goes into its image as it stands, its equations too.
            while (more && drawings.Current.End <= start) more = drawings.MoveNext();
            if (more && drawings.Current.Start < start) continue;
            string element = html[start..end];
            string latex = Latex(element);
            if (TexText.JoinLines(latex).Length == 0) continue;
            math ??= new HtmlMath("XRAYXMATH" + System.Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(html)), 0, 8) + "N");
            masked ??= new StringBuilder(html.Length);
            masked.Append(html, copied, start - copied).Append(math._prefix).Append(math._equations.Count).Append('X');
            math._equations.Add(new(latex, IsDisplay(StartTag(element))));
            copied = end;
        }
        if (masked is not null) html = masked.Append(html, copied, html.Length - copied).ToString();
        return math;
    }

    /// <summary>The trimmed LaTeX of a <c>&lt;math&gt;</c> element as an HTML page writes it, with HTML's named entities.</summary>
    public static string Latex(string element) =>
        MathMl.ConvertMathmlStrToLatex(NamedEntityRe.Replace(element, m =>
        {
            if (m.Value is "&lt;" or "&gt;" or "&amp;" or "&quot;" or "&apos;") return m.Value;
            string decoded = HtmlWalker.DecodeEntitiesFull(m.Value);
            return decoded == m.Value ? "&amp;" + m.Value[1..] : decoded;
        })).Trim();

    private static readonly Regex NamedEntityRe = new(@"&[A-Za-z][A-Za-z0-9]*;", RegexOptions.CultureInvariant);

    /// <summary>The start tag of an element; a quoted value may hold <c>&gt;</c>, as LaTeXML's <c>alttext</c> does.</summary>
    private static string StartTag(string element)
    {
        char quote = '\0', previous = '\0';
        for (int i = 0; i < element.Length; i++)
        {
            char c = element[i];
            if (quote != '\0') { if (c == quote) quote = '\0'; }
            else if (c == '>') return element[..i];
            else if (previous == '=' && c is '"' or '\'') quote = c;
            if (!char.IsWhiteSpace(c)) previous = c;
        }
        return element;
    }

    private static bool IsDisplay(string startTag)
    {
        var (_, attrs) = HtmlWalker.SplitTagName(startTag[1..]);
        return string.Equals(HtmlWalker.ExtractAttr(attrs, "display")?.Trim(), "block", StringComparison.OrdinalIgnoreCase)
            || string.Equals(HtmlWalker.ExtractAttr(attrs, "mode")?.Trim(), "display", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Puts the equations back into the Markdown. A literal <c>$</c> would pair with the new delimiters, so
    /// the prose of every leaf block that holds an equation has its own escaped.
    /// </summary>
    public string Write(string markdown)
    {
        var output = new StringBuilder(markdown.Length + 16 * _equations.Count);
        var block = new List<string>();
        (char, int)? fence = null;
        void Flush()
        {
            if (block.Count == 0) return;
            string text = string.Join('\n', block);
            block.Clear();
            output.Append(text.Contains(_prefix, StringComparison.Ordinal) ? WriteBlock(text) : text).Append('\n');
        }
        foreach (string line in markdown.Split('\n'))
        {
            if (HtmlToMarkdown.AdvanceFence(ref fence, line))
            {
                Flush();
                output.Append(line.Contains(_prefix, StringComparison.Ordinal) ? Replace(line, tableRow: false) : line).Append('\n');
            }
            else
            {
                // A blank line, a list item, a heading and a table row each start a block of their own.
                if (line.Length == 0 || LeafStartRe.IsMatch(line)) Flush();
                block.Add(line);
            }
        }
        Flush();
        output.Length--;
        return output.ToString();
    }

    private static readonly Regex LeafStartRe = new(@"^[ >]*(?:[-*+] |\d+[.)] |#{1,6} |\|)", RegexOptions.CultureInvariant);

    private string WriteBlock(string text)
    {
        bool tableRow = text.StartsWith('|');
        if (!tableRow) return Replace(EscapeDollars(text), false);
        // Each cell is a block, so only the cells holding an equation have their dollars escaped.
        var cells = new StringBuilder(text.Length);
        int start = 0;
        for (int i = 0; i <= text.Length; i++)
        {
            if (i < text.Length && (text[i] != '|' || (i > 0 && text[i - 1] == '\\'))) continue;
            string cell = text[start..i];
            cells.Append(cell.Contains(_prefix, StringComparison.Ordinal) ? Replace(EscapeDollars(cell), true) : cell);
            if (i < text.Length) cells.Append('|');
            start = i + 1;
        }
        return cells.ToString();
    }

    private string Replace(string text, bool tableRow)
    {
        var output = new StringBuilder(text.Length);
        int copied = 0, previousEnd = -1, at = 0;
        while ((at = text.IndexOf(_prefix, at, StringComparison.Ordinal)) >= 0)
        {
            int digits = at + _prefix.Length, end = digits;
            while (end < text.Length && char.IsAsciiDigit(text[end])) end++;
            if (end >= text.Length || text[end] != 'X' || !int.TryParse(text.AsSpan(digits, end - digits), out int index)
                || index >= _equations.Count) { at = digits; continue; }
            end++;
            output.Append(text, copied, at - copied);
            if (previousEnd == at) output.Append(' ');
            var (latex, display) = _equations[index];
            char next = end < text.Length ? text[end] : '\0';
            // Single dollars cannot close before a digit or after a backslash.
            display |= char.IsAsciiDigit(next) || TexText.JoinLines(latex).EndsWith('\\');
            string written = MarkdownPrepare.EscapedMathText(latex, display);
            output.Append(tableRow ? written.Replace("|", "\\|") : written);
            copied = previousEnd = at = end;
        }
        return output.Append(text, copied, text.Length - copied).ToString();
    }

    /// <summary>Escapes the bare dollars of a block's prose: not in a code span, a link's destination or an autolink.</summary>
    private static string EscapeDollars(string text)
    {
        if (!text.Contains('$')) return text;
        var output = new StringBuilder(text.Length + 4);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            int skipTo = c switch
            {
                '\\' => i + 2,
                '`' => CodeSpanEnd(text, i),
                '<' => AutolinkEnd(text, i),
                '(' when i > 0 && text[i - 1] == ']' => text.IndexOf(')', i) + 1,
                _ => 0,
            };
            if (skipTo > i)
            {
                skipTo = System.Math.Min(skipTo, text.Length);
                output.Append(text, i, skipTo - i);
                i = skipTo - 1;
                continue;
            }
            if (c == '$') output.Append('\\');
            output.Append(c);
        }
        return output.ToString();
    }

    private static int CodeSpanEnd(string text, int at)
    {
        int run = at;
        while (run < text.Length && text[run] == '`') run++;
        int length = run - at;
        for (int i = run; i < text.Length;)
        {
            if (text[i] != '`') { i++; continue; }
            int stop = i;
            while (stop < text.Length && text[stop] == '`') stop++;
            if (stop - i == length) return stop;
            i = stop;
        }
        return run;
    }

    private static int AutolinkEnd(string text, int at)
    {
        for (int i = at + 1; i < text.Length; i++)
        {
            if (text[i] == '>') return i + 1;
            if (char.IsWhiteSpace(text[i]) || text[i] == '<') break;
        }
        return 0;
    }
}
