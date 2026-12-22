using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json.Nodes;
using XRay.Content.Core;

namespace XRay.Content.Internal.Markup;

/// <summary>
/// MyST, the Markdown of Sphinx and Jupyter Book. Directives (<c>:::{note}</c>, <c>```{figure}</c>), roles
/// (<c>{ref}`x`</c>) and targets (<c>(x)=</c>) are rewritten to CommonMark before parsing, and a file with a
/// <c>kernelspec</c> and <c>{code-cell}</c> blocks is read as a notebook. Ported from Rust <c>extractors/myst.rs</c>.
/// </summary>
internal sealed class MystMarkdown
{
    /// <summary>Directives nested deeper than this are kept as they are written.</summary>
    private const int MaxDepth = 64;

    // An admonition's kind and title travel through the Markdown parser as letters and digits between two private-use
    // characters. Upstream writes the title itself, which the parser may cut at an apostrophe or an asterisk.
    private const string AdmonitionPrefix = "\uE000myst";
    private const char AdmonitionEnd = '\uE001';
    private const string TargetPrefix = "<!--xberg-myst-target:";
    private const string TargetSuffix = "-->";

    private readonly SecurityBudget _budget;

    private MystMarkdown(SecurityBudget budget) => _budget = budget;

    private readonly record struct Directive(int Fence, string Kind, string Argument);

    /// <summary>The source with its MyST syntax rewritten, or the source itself when it has none.</summary>
    public static string Preprocess(string content, SecurityBudget budget)
    {
        if (!content.Contains(":::{", StringComparison.Ordinal) && !content.Contains("```{", StringComparison.Ordinal)
            && !content.Contains("{ref}`", StringComparison.Ordinal) && !content.Contains("{cite}`", StringComparison.Ordinal)
            && !content.Contains(")=", StringComparison.Ordinal)) return content;
        var output = new StringBuilder(content.Length);
        var myst = new MystMarkdown(budget);
        budget.Keep(() => myst.Render(SplitLines(content), 0, output));
        return output.ToString();
    }

    private static ArraySegment<string> SplitLines(string content) => MarkupHelpers.Lines(content).ToArray();

    private void Render(ArraySegment<string> lines, int depth, StringBuilder output)
    {
        for (int i = 0; i < lines.Count;)
        {
            _budget.Step();
            string line = lines[i], trimmed = line.Trim();
            if (depth <= MaxDepth && ParseDirective(trimmed) is { } directive && IsSupported(directive.Kind))
            {
                int end = directive.Fence > 0 ? DirectiveEnd(lines, i + 1, directive.Fence) : ClosingLine(lines, i + 1, "```");
                var (options, body) = ParseOptions(lines, i + 1, end);
                RenderDirective(lines[body..end], directive, options, depth, output);
                i = end + 1;
            }
            else if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                int end = Math.Min(ClosingLine(lines, i + 1, trimmed[..3]), lines.Count - 1);
                for (; i <= end; i++) Append(output, lines[i], "\n");
            }
            else if (trimmed.StartsWith('(') && trimmed.EndsWith(")=", StringComparison.Ordinal)
                && trimmed[1..^2].Trim() is var target && IsTarget(target))
            {
                AppendTarget(output, target);
                i++;
            }
            else
            {
                Append(output, ReplaceRoles(line), "\n");
                i++;
            }
        }
    }

    private void Append(StringBuilder output, params ReadOnlySpan<string> parts)
    {
        foreach (string part in parts)
        {
            _budget.AccountText(part.Length);
            output.Append(part);
        }
    }

    /// <summary>A <c>:::{kind} argument</c> opener (with its number of colons) or a <c>```{kind} argument</c> one (0).</summary>
    private static Directive? ParseDirective(string line)
    {
        int colons = 0;
        while (colons < line.Length && line[colons] == ':') colons++;
        int at = colons;
        if (colons < 3)
        {
            if (!line.StartsWith("```", StringComparison.Ordinal)) return null;
            (colons, at) = (0, 3);
        }
        if (at >= line.Length || line[at] != '{') return null;
        int close = line.IndexOf('}', at);
        return close < 0 ? null : new Directive(colons, line[(at + 1)..close].Trim(), line[(close + 1)..].Trim());
    }

    private static bool IsSupported(string kind) => IsAdmonition(kind)
        || kind is "math" or "code-cell" or "code-block" or "image" or "figure" or "table";

    private static bool IsAdmonition(string kind) => kind is "admonition" or "attention" or "caution" or "danger" or "error"
        or "hint" or "important" or "note" or "seealso" or "tip" or "warning";

    private int DirectiveEnd(ArraySegment<string> lines, int start, int fence)
    {
        int depth = 1;
        for (int i = start; i < lines.Count; i++)
        {
            _budget.Step();
            string line = lines[i].Trim();
            if (ParseDirective(line) is { } inner && inner.Fence == fence) depth++;
            else if (line.Length == fence && line.AsSpan().IndexOfAnyExcept(':') < 0 && --depth == 0) return i;
        }
        return lines.Count;
    }

    private int ClosingLine(ArraySegment<string> lines, int start, string delimiter)
    {
        for (int i = start; i < lines.Count; i++)
        {
            _budget.Step();
            if (lines[i].AsSpan().Trim().SequenceEqual(delimiter)) return i;
        }
        return lines.Count;
    }

    /// <summary>The <c>:name: value</c> lines a directive starts with, and the line its body starts at.</summary>
    private (Dictionary<string, string> Options, int Body) ParseOptions(ArraySegment<string> lines, int start, int end)
    {
        var options = new Dictionary<string, string>();
        int i = Math.Min(start, end);
        for (; i < end; i++)
        {
            _budget.Step();
            string line = lines[i].Trim();
            int colon = line.StartsWith(':') ? line.IndexOf(':', 1) : -1;
            if (colon < 0) break;
            string name = line[1..colon].Trim();
            if (name.Length == 0 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) break;
            options[name] = line[(colon + 1)..].Trim();
        }
        return (options, i);
    }

    private static string? Option(Dictionary<string, string> options, params ReadOnlySpan<string> names)
    {
        foreach (string name in names)
            if (options.TryGetValue(name, out var value) && value.Length > 0) return value;
        return null;
    }

    private void RenderDirective(
        ArraySegment<string> lines, Directive directive, Dictionary<string, string> options, int depth, StringBuilder output)
    {
        var (_, kind, argument) = directive;
        switch (kind)
        {
            case "math":
                AppendTarget(output, Option(options, "label", "name"));
                Append(output, "$$", string.Join('\n', lines.AsSpan()), "$$\n\n");
                break;
            case "code-cell" or "code-block":
                if (Option(options, "caption") is { } caption) Append(output, caption, "\n\n");
                AppendTarget(output, Option(options, "name", "label"));
                Append(output, "```", argument, "\n");
                foreach (string line in lines) Append(output, line, "\n");
                Append(output, "```\n\n");
                break;
            case "image" or "figure":
                AppendTarget(output, Option(options, "name"));
                Append(output, "![", Option(options, "alt") ?? argument, "](", argument, ")\n\n");
                if (kind == "figure" && lines.Count > 0) { Render(lines, depth + 1, output); Append(output, "\n"); }
                break;
            case "table":
                if (argument.Length > 0) Append(output, argument, "\n\n");
                AppendTarget(output, Option(options, "name"));
                Render(lines, depth + 1, output);
                Append(output, "\n");
                break;
            default:
                RenderAdmonition(lines, directive, options, depth, output);
                break;
        }
    }

    private void RenderAdmonition(
        ArraySegment<string> lines, Directive directive, Dictionary<string, string> options, int depth, StringBuilder output)
    {
        string kind = directive.Kind == "admonition" ? "note" : directive.Kind;
        string title = Option(options, "title") ?? directive.Argument;
        if (title.Length == 0) title = kind == "seealso" ? "See also" : char.ToUpperInvariant(kind[0]) + kind[1..];
        string alert = kind switch
        {
            "tip" or "hint" => "TIP",
            "important" => "IMPORTANT",
            "warning" => "WARNING",
            "caution" or "danger" or "error" => "CAUTION",
            _ => "NOTE",
        };
        AppendTarget(output, Option(options, "name", "label"));
        Append(output, "> [!", alert, "]\n> ", AdmonitionPrefix, kind, "0", Convert.ToHexString(Encoding.UTF8.GetBytes(title)),
            AdmonitionEnd.ToString(), "\n>\n");
        var body = new StringBuilder();
        Render(lines, depth + 1, body);
        foreach (string line in MarkupHelpers.Lines(body.ToString())) Append(output, "> ", line, "\n");
        Append(output, "\n");
    }

    /// <summary>The kind and title an admonition's first text carries, and what follows them.</summary>
    public static bool TryReadAdmonition(
        string text, [NotNullWhen(true)] out string? kind, out string title, out string rest)
    {
        (kind, title, rest) = (null, "", text);
        if (!text.StartsWith(AdmonitionPrefix, StringComparison.Ordinal)) return false;
        int end = text.IndexOf(AdmonitionEnd), split = text.IndexOf('0');
        if (split < 0 || split > end || !IsAdmonition(text[AdmonitionPrefix.Length..split])) return false;
        string hex = text[(split + 1)..end];
        if (hex.Length % 2 != 0 || !hex.All(char.IsAsciiHexDigit)) return false;
        (kind, title, rest) = (text[AdmonitionPrefix.Length..split], Encoding.UTF8.GetString(Convert.FromHexString(hex)), text[(end + 1)..]);
        return true;
    }

    private void AppendTarget(StringBuilder output, string? target)
    {
        if (target is not null && IsTarget(target)) Append(output, TargetPrefix, target, TargetSuffix, "\n\n");
    }

    /// <summary>The target an HTML comment written by <see cref="Preprocess"/> names.</summary>
    public static string? ReadTarget(string html)
    {
        html = html.Trim();
        return html.StartsWith(TargetPrefix, StringComparison.Ordinal) && html.EndsWith(TargetSuffix, StringComparison.Ordinal)
            && html[TargetPrefix.Length..^TargetSuffix.Length] is var target && IsTarget(target) ? target : null;
    }

    private static bool IsTarget(string target) =>
        target.Length > 0 && target.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':');

    /// <summary><c>{ref}`label &lt;target&gt;`</c> and <c>{cite}`key`</c> as links.</summary>
    private static string ReplaceRoles(string line)
    {
        if (!line.Contains("{ref}`", StringComparison.Ordinal) && !line.Contains("{cite}`", StringComparison.Ordinal)) return line;
        var output = new StringBuilder(line.Length);
        int at = 0;
        while (true)
        {
            int brace = line.IndexOf('{', at);
            if (brace < 0) break;
            bool reference = string.CompareOrdinal(line, brace, "{ref}`", 0, 6) == 0;
            if (!reference && string.CompareOrdinal(line, brace, "{cite}`", 0, 7) != 0)
            {
                output.Append(line, at, brace + 1 - at);
                at = brace + 1;
                continue;
            }
            int start = brace + (reference ? 6 : 7), end = line.IndexOf('`', start);
            if (end < 0) break;
            string label = line[start..end].Trim(), target = label;
            if (label.EndsWith('>') && label.LastIndexOf('<') is >= 0 and var open)
                (label, target) = (label[..open].Trim(), label[(open + 1)..^1].Trim());
            output.Append(line, at, brace - at).Append('[').Append(label).Append("](").Append(reference ? "#" : "cite:")
                .Append(target).Append(')');
            at = end + 1;
        }
        return output.Append(line, at, line.Length - at).ToString();
    }

    // ── text notebooks ──────────────────────────────────────────────────────

    /// <summary>
    /// A Markdown file that is a notebook, in the shape of an <c>.ipynb</c>: its front matter has a <c>kernelspec</c>
    /// and its body has <c>{code-cell}</c> directives. <c>null</c> for any other file.
    /// </summary>
    public static JsonObject? ParseNotebook(JsonNode? frontMatter, string content, SecurityBudget budget)
    {
        if (frontMatter is not JsonObject metadata || metadata["kernelspec"] is not JsonObject
            || !content.Contains("```{code-cell}", StringComparison.Ordinal)) return null;

        var myst = new MystMarkdown(budget);
        ArraySegment<string> lines = SplitLines(content);
        var cells = new JsonArray();
        int markdown = 0;
        bool hasCode = false;

        void PushMarkdown(int end)
        {
            string source = string.Join('\n', lines[markdown..end].AsSpan());
            if (string.IsNullOrWhiteSpace(source)) return;
            cells.Add(new JsonObject { ["cell_type"] = "markdown", ["metadata"] = new JsonObject(), ["source"] = source });
        }

        budget.Keep(() =>
        {
            for (int i = 0; i < lines.Count;)
            {
                budget.Step();
                if (ParseDirective(lines[i].Trim()) is not { Fence: 0, Kind: "code-cell" } directive) { i++; continue; }
                hasCode = true;
                PushMarkdown(i);
                int end = myst.ClosingLine(lines, i + 1, "```");
                var (options, body) = myst.ParseOptions(lines, i + 1, end);
                var cell = new JsonObject();
                var tags = options.GetValueOrDefault("tags", "").TrimStart('[').TrimEnd(']').Split(',')
                    .Select(tag => tag.Trim().Trim('\'', '"')).Where(tag => tag.Length > 0).Select(tag => (JsonNode)tag).ToArray();
                if (tags.Length > 0) cell["tags"] = new JsonArray(tags);
                if (directive.Argument.Length > 0) cell["language"] = directive.Argument;
                cells.Add(new JsonObject
                {
                    ["cell_type"] = "code",
                    ["metadata"] = cell,
                    ["source"] = string.Join('\n', lines[body..end].AsSpan()),
                    ["execution_count"] = null,
                    ["outputs"] = new JsonArray(),
            });
            i = markdown = Math.Min(end + 1, lines.Count);
        }
        });
        if (!hasCode) return null;
        if (!budget.Stopped) PushMarkdown(lines.Count);
        return new JsonObject { ["cells"] = cells, ["metadata"] = metadata.DeepClone(), ["nbformat"] = 4, ["nbformat_minor"] = 5 };
    }
}
