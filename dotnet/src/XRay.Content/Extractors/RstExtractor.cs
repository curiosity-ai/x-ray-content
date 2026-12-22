using System.Text;
using System.Text.Json;
using XRay.Content.Core;
using XRay.Content.Internal.Markup;
using XRay.Content.Types;

namespace XRay.Content.Extractors;

/// <summary>
/// reStructuredText (RST) extractor. Ported from Rust `extractors/rst.rs`.
/// Builds the InternalDocument via a line-based parser and derives field-list metadata.
/// </summary>
public sealed class RstExtractor : IExtractor
{
    public IEnumerable<string> SupportedMimeTypes => new[] { "text/x-rst", "text/prs.fallenstein.rst" };
    public int Priority => 50;

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        // Upstream charges the input's own size against `max_content_size` before parsing, and
        // refuses a file over it. Here the text up to the limit is read, with a warning.
        content = SecurityBudget.FromConfig(config).FitInput(content);
        // Its own counter: what the text refers to is written out as often as it is named.
        var budget = SecurityBudget.FromConfig(config);
        var decoded = SourceText.Decode(content);
        string text = decoded.Text;
        bool injectPlaceholders = true;

        var metadata = ExtractMetadata(text);

        // Tables are parsed in place inside BuildInternalDocument, which produces table elements
        // positioned where the table actually sits. A second pass raw-pushing the same tables
        // added an unreferenced — and for grid tables less accurate — duplicate of every one of
        // them without contributing anything to the rendered output.
        var doc = BuildInternalDocument(text, injectPlaceholders, budget);
        doc.MimeType = mimeType;
        doc.Metadata = metadata;
        SourceText.WarnIfLossy(doc.ProcessingWarnings, decoded, "rst", "reStructuredText source");
        return doc;
    }

    // ── metadata ──────────────────────────────────────────────────────────

    private static Metadata ExtractMetadata(string content)
    {
        var additional = new Dictionary<string, string>();
        ExtractTextFromRst(content, additional);

        var meta = new Metadata();
        if (additional.Remove("title", out var title)) meta.Title = title;
        if (additional.Remove("author", out var author)) meta.Authors = new List<string> { author };
        if (additional.Remove("date", out var date)) meta.CreatedAt = date;

        foreach (var (k, v) in additional)
            meta.Additional[k] = JsonSerializer.SerializeToElement(v, Json.Options);
        return meta;
    }

    private static void AddMetadataField(string key, string value, Dictionary<string, string> meta)
    {
        string kl = key.ToLowerInvariant();
        switch (kl)
        {
            case "author":
            case "authors": meta["author"] = value; break;
            case "date": meta["date"] = value; break;
            case "version":
            case "revision": meta["version"] = value; break;
            case "title": meta["title"] = value; break;
            default: meta[$"field_{kl}"] = value; break;
        }
    }

    // Ported from extract_text_from_rst; only the metadata side effects are consumed.
    private static void ExtractTextFromRst(string content, Dictionary<string, string> meta)
    {
        var lines = MarkupHelpers.Lines(content);
        int i = 0;
        while (i < lines.Count)
        {
            Cancel.ThrowIfRequested();
            string line = lines[i];
            string trimmed = line.Trim();

            if (trimmed.StartsWith(':') && line.Contains(':') && ParseFieldListLine(line) is var (key, value) && key is not null)
            {
                var fullValue = new StringBuilder(value);
                while (i + 1 < lines.Count)
                {
                    string next = lines[i + 1];
                    if (next.Length != 0 && (next.StartsWith("   ") || next.StartsWith("\t")))
                    {
                        fullValue.Append('\n').Append(next);
                        i++;
                    }
                    else break;
                }
                AddMetadataField(key!, fullValue.ToString(), meta);
                i++;
                continue;
            }

            if (IsSectionUnderline(line.Trim()) && i + 2 < lines.Count && lines[i + 1].Trim().Length != 0 && IsSectionUnderline(lines[i + 2]))
            {
                char oc = FirstOr(line.Trim(), '=');
                char uc = FirstOr(lines[i + 2].Trim(), '=');
                if (oc == uc) { i += 3; continue; }
            }

            if (i + 1 < lines.Count && IsSectionUnderline(lines[i + 1]) && line.Trim().Length != 0)
            { i += 2; continue; }

            if (trimmed.StartsWith(".. code-block::") || trimmed.StartsWith(".. code::"))
            {
                i++;
                while (i < lines.Count && lines[i].Trim().Length == 0) i++;
                while (i < lines.Count && (lines[i].StartsWith("   ") || lines[i].Length == 0)) i++;
                continue;
            }

            if (trimmed.StartsWith(".. highlight::")) { i++; continue; }

            if (trimmed.EndsWith("::") && !trimmed.StartsWith(".. "))
            {
                i++;
                while (i < lines.Count && (lines[i].StartsWith("    ") || lines[i].Length == 0)) i++;
                continue;
            }

            if (IsListItem(line)) { i++; continue; }

            if (trimmed.StartsWith(".. ") || trimmed == "..")
            {
                string directive = trimmed == ".." ? "" : trimmed.Substring(3);
                if (directive.StartsWith("image::")) { i++; continue; }
                if (StartsWithAny(directive, "note::", "warning::", "important::", "caution::", "hint::", "tip::"))
                {
                    i++;
                    while (i < lines.Count && (lines[i].StartsWith("   ") || lines[i].Length == 0)) i++;
                    continue;
                }
                if (directive.StartsWith("math::"))
                {
                    // Upstream's text path emits the block as `$$…$$` here (it used to write a
                    // literal `math: ` prose marker). Only this pass's metadata side effects are
                    // consumed, so the block is still just skipped; the formula itself is built
                    // on the builder path below, which does carry the `aligned` wrapper.
                    i++;
                    while (i < lines.Count && (lines[i].StartsWith("   ") || lines[i].Length == 0)) i++;
                    continue;
                }
                i++;
                while (i < lines.Count && (lines[i].StartsWith("   ") || lines[i].Length == 0)) i++;
                continue;
            }

            i++;
        }
    }

    /// <summary>
    /// Wrap a <c>.. math::</c> block that uses alignment columns in an <c>aligned</c>
    /// environment. Sphinx renders such a block inside an align environment, so a bare
    /// <c>E &amp;= mc^2 \\ F &amp;= \pi E</c> is only valid LaTeX with the wrapper.
    /// </summary>
    internal static string WrapAlignedMath(string content)
    {
        bool hasAlignment = content.Contains('&') && !content.Contains("\\&");
        return hasAlignment && !content.Contains("\\begin{")
            ? $"\\begin{{aligned}}{content}\\end{{aligned}}"
            : content;
    }

    private static (string? key, string? value) ParseFieldListLine(string line)
    {
        string trimmed = line.Trim();
        if (!trimmed.StartsWith(':')) return (null, null);
        string rest = trimmed.Substring(1);
        int end = rest.IndexOf(':');
        if (end < 0) return (null, null);
        string key = rest.Substring(0, end);
        if (key.Length == 0) return (null, null);
        string value = rest.Substring(end + 1).Trim();
        return (key, value);
    }

    // ── predicates ────────────────────────────────────────────────────────

    private static bool IsSectionUnderline(string line)
    {
        string t = line.Trim();
        if (t.Length < 3) return false;
        char first = t[0];
        return "=-~+^\"`#*".IndexOf(first) >= 0 && t.All(c => c == first);
    }

    private static bool IsListItem(string line)
    {
        string t = line.TrimStart();
        if (t.StartsWith("* ") || t.StartsWith("+ ") || t.StartsWith("- ")
            || t.StartsWith("*\t") || t.StartsWith("+\t") || t.StartsWith("-\t")) return true;
        if (t.StartsWith("#. ") || t.StartsWith("#.\t") || t.StartsWith("(#) ") || t.StartsWith("(#)\t")) return true;
        if (t.StartsWith("("))
        {
            int close = t.IndexOf(')');
            if (close > 1 && close < 6)
            {
                string inner = t.Substring(1, close - 1);
                string after = t.Substring(close + 1);
                if ((after.StartsWith(" ") || after.StartsWith("\t")) && (inner.All(char.IsLetterOrDigit) || inner == "#"))
                    return true;
            }
        }
        int sep = t.IndexOfAny(new[] { ' ', '\t' });
        if (sep > 0 && sep < 6)
        {
            string prefix = t.Substring(0, sep);
            if (prefix.EndsWith('.') || prefix.EndsWith(')'))
            {
                string body = prefix.Substring(0, prefix.Length - 1);
                if (body.Length > 0 && body.All(c => c is >= '0' and <= '9')) return true;
                if (body.Length is > 0 and <= 3 && body.All(c => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'))) return true;
            }
        }
        return false;
    }

    private static bool IsMarkupLine(string line)
    {
        string t = line.Trim();
        if (t.Length < 3) return false;
        char first = t[0];
        return t.All(c => c == first) && "=-~+^\"`#*/".IndexOf(first) >= 0;
    }

    // ── tables ────────────────────────────────────────────────────────────

    private static bool IsSimpleTableSeparator(string line)
    {
        string t = line.Trim();
        if (t.Length < 3) return false;
        if (!t.All(c => c == '=' || c == ' ')) return false;
        return t.Contains('=');
    }

    private static List<List<string>> ParseSimpleTableCells(List<string> lines)
    {
        if (lines.Count == 0) return new();
        string separator = lines[0];
        var starts = Enumerable.Range(0, separator.Length)
            .Where(at => separator[at] == '=' && (at == 0 || separator[at - 1] != '=')).ToList();
        if (starts.Count == 0) return new();

        // The separator marks display columns, so rows are measured in them too. A column runs up to the start of the
        // next, and the last one has no end: docutils lets its text run past the separator.
        var cells = new List<List<string>>();
        foreach (string line in lines)
        {
            if (IsSimpleTableSeparator(line)) continue;
            var row = starts.ConvertAll(_ => new StringBuilder());
            int column = 0, displayed = 0;
            foreach (var rune in line.EnumerateRunes())
            {
                while (column + 1 < starts.Count && starts[column + 1] <= displayed) column++;
                row[column].Append(rune.ToString());
                displayed += MarkupHelpers.DisplayWidth(rune);
            }
            var texts = row.ConvertAll(cell => cell.ToString().Trim());
            if (texts.Any(text => text.Length != 0)) cells.Add(texts);
        }
        return cells;
    }

    private static List<List<string>> ParseGridTableCells(List<string> lines)
    {
        var cells = new List<List<string>>();
        foreach (var line in lines)
        {
            string content = line.Trim().Trim('|');
            if (content.Length == 0) continue;
            if (content.All(c => c is '-' or '=' or '+' or '|' or ' ')) continue;
            var row = content.Split('|').Select(s => s.Trim()).Where(s => s.Length != 0).ToList();
            if (row.Count > 0) cells.Add(row);
        }
        return cells;
    }

    // ── references ────────────────────────────────────────────────────────

    /// <summary>
    /// Hyperlink targets (<c>.. _name: url</c>) and <c>replace::</c> substitutions, which a reference may use before
    /// the definition appears (Rust <c>RstReferences</c>).
    /// </summary>
    private sealed class References
    {
        public static readonly References None = new();

        private readonly Dictionary<string, string> _targets = new(), _substitutions = new();
        private SecurityBudget? _budget;

        /// <summary>Names match case-insensitively and with whitespace collapsed, as in docutils.</summary>
        private static string Normalize(string name) =>
            string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

        public string? Target(string name) => _targets.Count == 0 ? null : _targets.GetValueOrDefault(Normalize(name));

        /// <summary>The text of a substitution, charged against the content limit, since a few bytes can stand for many.</summary>
        public string? Substitution(string name)
        {
            if (_substitutions.Count == 0 || name.Length == 0 || name.Trim() != name
                || !_substitutions.TryGetValue(Normalize(name), out string? text)) return null;
            return _budget?.Fit(text) ?? text;
        }

        /// <summary>
        /// A comment: <c>..</c> alone, or followed by text that is not a directive, target, substitution, footnote or
        /// citation.
        /// </summary>
        private static bool IsComment(string trimmed)
        {
            if (!trimmed.StartsWith("..", StringComparison.Ordinal)) return false;
            if (trimmed.Length == 2) return true;
            if (trimmed[2] != ' ') return false;
            string rest = trimmed[3..].TrimStart();
            int marker = rest.IndexOf("::", StringComparison.Ordinal);
            bool directive = marker > 0 && !rest[..marker].Any(char.IsWhiteSpace);
            return !(directive || (rest.Length != 0 && rest[0] is '_' or '|' or '['));
        }

        /// <summary>Whether the indented block after a line is not markup: literal text, code, or a comment.</summary>
        private static bool OpensInactiveBlock(string trimmed) =>
            (trimmed.EndsWith("::", StringComparison.Ordinal) && !trimmed.StartsWith("..", StringComparison.Ordinal))
            || StartsWithAny(trimmed, ".. code::", ".. code-block::", ".. sourcecode::", ".. raw::", ".. math::")
            || IsComment(trimmed);

        public static References Collect(List<string> lines, SecurityBudget budget)
        {
            var references = new References { _budget = budget };
            // Lines indented deeper than the one that opened a literal, code or comment block belong to it, and a
            // definition shown there is not in effect.
            int? inactiveIndent = null;
            for (int i = 0; i < lines.Count; i++)
            {
                Cancel.Every(i, 0xFF);
                string trimmed = lines[i].Trim();
                int indent = Indent(lines[i]);
                if (inactiveIndent is { } block)
                {
                    if (trimmed.Length == 0 || indent > block) continue;
                    inactiveIndent = null;
                }
                if (OpensInactiveBlock(trimmed)) inactiveIndent = indent;

                if (trimmed.StartsWith(".. _", StringComparison.Ordinal))
                {
                    // `.. _name: url`, or `.. _`name: with a colon`: url`. A URL ending in `_` names another target.
                    bool quoted = trimmed.Length > 4 && trimmed[4] == '`';
                    string rest = trimmed[(quoted ? 5 : 4)..], separator = quoted ? "`:" : ": ";
                    int end = rest.IndexOf(separator, StringComparison.Ordinal);
                    if (end > 0 && rest[(end + 2)..].Trim() is { Length: > 0 } url && !url.EndsWith('_'))
                        references._targets[Normalize(rest[..end])] = url;
                }
                else if (trimmed.StartsWith(".. |", StringComparison.Ordinal) && trimmed.IndexOf('|', 4) is var close and > 0
                    && trimmed[(close + 1)..].TrimStart() is var directive && directive.StartsWith("replace::", StringComparison.Ordinal))
                {
                    // The definition continues on the lines indented deeper than it is.
                    var text = new StringBuilder(directive["replace::".Length..].Trim());
                    while (i + 1 < lines.Count && lines[i + 1].Trim() is { Length: > 0 } next && Indent(lines[i + 1]) > indent)
                    {
                        text.Append(' ').Append(next);
                        i++;
                    }
                    references._substitutions[Normalize(trimmed[4..close])] = text.ToString();
                }
            }
            return references;
        }

        private static int Indent(string line) => line.Length - line.TrimStart().Length;
    }

    // ── inline markup ─────────────────────────────────────────────────────

    private static (string, List<TextAnnotation>) ParseInlineMarkup(string raw, References references)
    {
        var output = new Utf8Buf();
        var anns = new List<TextAnnotation>();
        MarkupHelpers.ForwardSearch strong = new(raw, "**"), emphasis = new(raw, "*"), literal = new(raw, "``"),
            backtick = new(from => FindClosingSingleBacktick(raw, from)), bracket = new(raw, "]"), bar = new(raw, "|");
        int i = 0;

        bool At(int index, char c) => index < raw.Length && raw[index] == c;

        void Annotate(uint start, AnnotationKind kind)
        {
            if (start < output.Len) anns.Add(MarkupHelpers.Annotation(start, output.Len, kind));
        }

        void Emit(string text, AnnotationKind? kind)
        {
            uint start = output.Len;
            output.Append(text);
            if (kind is { } k) Annotate(start, k);
        }

        // `__` ends an anonymous reference.
        int AfterReference(int underscore) => At(underscore + 1, '_') ? underscore + 2 : underscore + 1;

        while (i < raw.Length)
        {
            Cancel.Every(i, 0xFFFF);
            char c = raw[i];
            if (c == '*' && At(i + 1, '*') && strong.At(i + 2) is var strongEnd and >= 0)
            {
                Emit(raw[(i + 2)..strongEnd], MarkupHelpers.Bold);
                i = strongEnd + 2;
                continue;
            }
            if (c == '*' && !At(i + 1, '*') && emphasis.At(i + 1) is var emphasisEnd and >= 0 && !At(emphasisEnd + 1, '*'))
            {
                Emit(raw[(i + 1)..emphasisEnd], MarkupHelpers.Italic);
                i = emphasisEnd + 1;
                continue;
            }
            if (c == '`' && At(i + 1, '`') && literal.At(i + 2) is var literalEnd and >= 0)
            {
                Emit(raw[(i + 2)..literalEnd], MarkupHelpers.Code);
                i = literalEnd + 2;
                continue;
            }
            if (c == '`' && !At(i + 1, '`') && backtick.At(i + 1) is var end and >= 0)
            {
                string inner = raw[(i + 1)..end];
                if (!At(end + 1, '_'))
                {
                    Emit(inner, MarkupHelpers.Code);
                    i = end + 1;
                    continue;
                }
                int open = inner.LastIndexOf('<'), shut = inner.LastIndexOf('>');
                if (open >= 0 && shut > open)
                    Emit(inner[..open].Trim(), MarkupHelpers.Link(inner[(open + 1)..shut].Trim(), null));
                else // A named reference reads as its text, linked to the target of that name.
                    Emit(inner, references.Target(inner) is { } named ? MarkupHelpers.Link(named, null) : null);
                i = AfterReference(end + 1);
                continue;
            }
            if (c == '[' && bracket.At(i + 1) is var labelEnd and >= 0 && At(labelEnd + 1, '_'))
            {
                Emit(raw[i..(labelEnd + 1)], null);
                i = labelEnd + 2;
                continue;
            }
            // `|name|` is replaced by its `replace::` text; `|name|_` also links it to the target `name`.
            if (c == '|' && bar.At(i + 1) is var barEnd and >= 0 && references.Substitution(raw[(i + 1)..barEnd]) is { } replacement)
            {
                uint start = output.Len;
                var (text, inner) = ParseInlineMarkup(replacement, References.None);
                output.Append(text);
                anns.AddRange(inner.Select(a => MarkupHelpers.Annotation(a.Start + start, a.End + start, a.Kind)));
                string name = raw[(i + 1)..barEnd];
                i = barEnd + 1;
                if (At(i, '_'))
                {
                    if (references.Target(name) is { } url) Annotate(start, MarkupHelpers.Link(url, null));
                    i = AfterReference(i);
                }
                continue;
            }
            // `name_` refers to the target `name`. Only a defined target counts, so `value_` in prose keeps its underscore.
            if (c == '_' && !(i + 1 < raw.Length && (raw[i + 1] == '_' || char.IsLetterOrDigit(raw[i + 1])))
                && SimpleReferenceName(raw, i) is { Length: > 0 } simple && references.Target(simple) is { } target
                && output.EndsWith(simple))
            {
                Annotate(output.Len - (uint)Encoding.UTF8.GetByteCount(simple), MarkupHelpers.Link(target, null));
                i++;
                continue;
            }
            int length = char.IsHighSurrogate(c) && i + 1 < raw.Length ? 2 : 1;
            output.Append(raw.Substring(i, length));
            i += length;
        }
        return (output.ToString(), anns);
    }

    /// <summary>
    /// The simple reference name ending at <paramref name="end"/>: words joined by single <c>- _ . : +</c>. Two adjacent
    /// marks end it, as in docutils.
    /// </summary>
    private static string SimpleReferenceName(string raw, int end)
    {
        int start = end;
        while (start > 0)
        {
            if (char.IsLetterOrDigit(raw[start - 1])) start--;
            else if (start < end && start > 1 && raw[start - 1] is '-' or '_' or '.' or ':' or '+'
                && char.IsLetterOrDigit(raw[start]) && char.IsLetterOrDigit(raw[start - 2])) start--;
            else break;
        }
        return raw[start..end];
    }

    private static int FindClosingSingleBacktick(string raw, int from)
    {
        for (int j = from; j < raw.Length; j++)
        {
            if (raw[j] != '`') continue;
            if (j + 1 >= raw.Length || raw[j + 1] != '`') return j;
            j++;
        }
        return -1;
    }

    /// <summary>The labels of footnote references: <c>1</c> from <c>[1]_</c>, <c>#</c> from <c>[#]_</c>.</summary>
    private static List<string> FindFootnoteReferences(string line)
    {
        var refs = new List<string>();
        for (int open = line.IndexOf('['); open >= 0; open = line.IndexOf('[', open + 1))
        {
            // A label holds no bracket, so the search for its end stops at the next one.
            int close = line.AsSpan(open + 1).IndexOfAny('[', ']');
            if (close < 1) continue;
            close += open + 1;
            if (line[close] != ']' || close + 1 >= line.Length || line[close + 1] != '_') continue;
            string label = line[(open + 1)..close];
            if (label[0] == '#' || label.All(char.IsAsciiDigit)) refs.Add(label);
        }
        return refs;
    }

    /// <summary>
    /// Push an image (or figure) URI and, where configured, a placeholder paragraph for it.
    /// Shared by the <c>.. image::</c> and <c>.. figure::</c> handlers so a figure builds on the
    /// same emission logic (`push_image_directive`).
    /// </summary>
    private static void PushImageDirective(InternalDocumentBuilder b, string uri,
                                           Dictionary<string, string> opts, bool injectPlaceholders)
    {
        opts.TryGetValue("alt", out var alt);
        string desc = alt ?? uri;
        if (uri.Length != 0) b.PushUri(MarkupHelpers.Image(uri, alt));
        if (injectPlaceholders)
        {
            uint idx = b.PushParagraph($"[image: {desc}]", new(), null, null);
            if (uri.Length != 0) b.SetAttributes(idx, new Dictionary<string, string> { ["src"] = uri });
        }
    }

    /// <summary>
    /// Parse the row and cell structure of a <c>.. list-table::</c> body. A row is a top-level
    /// bullet (<c>* - cell</c>) and each further cell is a nested bullet (<c>- cell</c>) indented
    /// deeper than the row marker.
    /// </summary>
    private static List<List<string>> ParseListTableRows(List<string> lines, ref int start)
    {
        var rows = new List<List<string>>();
        while (start < lines.Count)
        {
            string line = lines[start];
            if (line.Trim().Length == 0) break;
            int leading = line.Length - line.TrimStart().Length;
            string trimmed = line.TrimStart();
            if (!trimmed.StartsWith("* ", StringComparison.Ordinal)) break;
            string afterStar = trimmed[2..];
            if (!afterStar.StartsWith("- ", StringComparison.Ordinal)) break;

            var row = new List<string> { afterStar[2..].Trim() };
            start++;
            while (start < lines.Count)
            {
                string cellLine = lines[start];
                if (cellLine.Trim().Length == 0) break;
                int cellLeading = cellLine.Length - cellLine.TrimStart().Length;
                string cellTrimmed = cellLine.TrimStart();
                if (cellLeading > leading && cellTrimmed.StartsWith("- ", StringComparison.Ordinal))
                {
                    row.Add(cellTrimmed[2..].Trim());
                    start++;
                }
                else break;
            }
            rows.Add(row);
        }
        return rows;
    }

    /// <summary>
    /// Split one CSV line into fields, honouring double-quoted fields with embedded commas and
    /// <c>""</c>-escaped quotes (RFC 4180-style), as <c>.. csv-table::</c> uses.
    /// </summary>
    private static List<string> ParseCsvLine(string line)
    {
        var fields = new List<string>();
        var current = new StringBuilder();
        bool inQuotes = false;
        for (int idx = 0; idx < line.Length; idx++)
        {
            char ch = line[idx];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (idx + 1 < line.Length && line[idx + 1] == '"') { current.Append('"'); idx++; continue; }
                    inQuotes = false;
                    continue;
                }
                current.Append(ch);
                continue;
            }
            if (ch == '"') { inQuotes = true; continue; }
            if (ch == ',') { fields.Add(current.ToString().Trim()); current.Clear(); continue; }
            current.Append(ch);
        }
        fields.Add(current.ToString().Trim());
        return fields;
    }

    private static Dictionary<string, string> ParseImageOptions(List<string> lines, ref int start)
    {
        var opts = new Dictionary<string, string>();
        while (start < lines.Count)
        {
            string line = lines[start];
            if (!line.StartsWith("   ") && !line.StartsWith("\t")) break;
            string trimmed = line.Trim();
            if (trimmed.Length == 0) { start++; break; }
            if (trimmed.StartsWith(':'))
            {
                int colon2 = trimmed.Substring(1).IndexOf(':');
                if (colon2 >= 0)
                {
                    string key = trimmed.Substring(1, colon2);
                    string value = trimmed.Substring(2 + colon2).Trim();
                    opts[key] = value;
                }
            }
            start++;
        }
        return opts;
    }

    // ── build internal document ─────────────────────────────────────────────

    private static InternalDocument BuildInternalDocument(string content, bool injectPlaceholders, SecurityBudget budget)
    {
        var b = new InternalDocumentBuilder("rst");
        var lines = MarkupHelpers.Lines(content);
        var references = References.Collect(lines, budget);
        var headingCharOrder = new List<char>();
        bool hasOverline = false;
        string? highlightLang = null;
        int i = 0;

        while (i < lines.Count)
        {
            Cancel.ThrowIfRequested();
            string line = lines[i];
            string trimmed = line.Trim();

            if (trimmed.StartsWith(':') && trimmed.Length > 1 && ParseFieldListLine(trimmed) is var (fk, fv) && fk is not null)
            {
                var fullValue = new StringBuilder(fv);
                while (i + 1 < lines.Count)
                {
                    string next = lines[i + 1];
                    if (next.Length != 0 && (next.StartsWith("   ") || next.StartsWith("\t")))
                    {
                        if (fullValue.Length != 0) fullValue.Append(' ');
                        fullValue.Append(next.Trim());
                        i++;
                    }
                    else break;
                }
                b.PushMetadataBlock(new[] { (fk!, fullValue.ToString()) }, null);
                i++;
                continue;
            }

            if (IsSectionUnderline(trimmed) && i + 2 < lines.Count && lines[i + 1].Trim().Length != 0 && IsSectionUnderline(lines[i + 2]))
            {
                char oc = FirstOr(trimmed, '=');
                char uc = FirstOr(lines[i + 2].Trim(), '=');
                if (oc == uc)
                {
                    hasOverline = true;
                    b.PushHeading(1, lines[i + 1].Trim(), null, null);
                    i += 3; continue;
                }
            }

            if (i + 1 < lines.Count && trimmed.Length != 0 && IsSectionUnderline(lines[i + 1]))
            {
                char uc = FirstOr(lines[i + 1].Trim(), '=');
                if (!headingCharOrder.Contains(uc)) headingCharOrder.Add(uc);
                int base_ = hasOverline ? 2 : 1;
                int pos = headingCharOrder.IndexOf(uc);
                int level = pos >= 0 ? pos + base_ : base_;
                b.PushHeading((byte)level, trimmed, null, null);
                i += 2; continue;
            }

            if (trimmed.StartsWith(".. code-block::") || trimmed.StartsWith(".. code::"))
            {
                string? language = null;
                if (trimmed.StartsWith(".. code-block::"))
                {
                    string lang = trimmed.Substring(".. code-block::".Length).Trim();
                    language = lang.Length == 0 ? null : lang;
                }
                else
                {
                    string lang = trimmed.Substring(".. code::".Length).Trim();
                    language = lang.Length == 0 ? null : lang;
                }
                i++;
                while (i < lines.Count && lines[i].Trim().Length == 0) i++;
                var code = new StringBuilder();
                while (i < lines.Count && (lines[i].StartsWith("   ") || lines[i].Length == 0))
                {
                    if (code.Length != 0) code.Append('\n');
                    if (lines[i].StartsWith("   ")) code.Append(lines[i].Substring(3));
                    i++;
                }
                b.PushCode(TrimEnd(code.ToString()), language, null, null);
                continue;
            }

            if (StartsWithAny(trimmed, ".. note::", ".. warning::", ".. important::", ".. caution::", ".. hint::", ".. tip::"))
            {
                // The body may start on the directive line itself: `.. note:: Text`.
                int kindEnd = trimmed.IndexOf("::", StringComparison.Ordinal);
                string kind = trimmed[3..kindEnd];
                uint idx = b.PushAdmonition(kind, null, null);
                i++;
                var body = new StringBuilder(trimmed[(kindEnd + 2)..].Trim());
                while (i < lines.Count && (lines[i].StartsWith("   ") || lines[i].Length == 0))
                {
                    if (lines[i].Length != 0)
                    {
                        if (body.Length != 0) body.Append(' ');
                        body.Append(lines[i].Trim());
                    }
                    i++;
                }
                b.SetAdmonitionBody(idx, body.ToString());
                continue;
            }

            if (trimmed.StartsWith(".. image::"))
            {
                string uri = trimmed.Substring(".. image::".Length).Trim();
                i++;
                var opts = ParseImageOptions(lines, ref i);
                PushImageDirective(b, uri, opts, injectPlaceholders);
                continue;
            }

            if (trimmed.StartsWith(".. figure::"))
            {
                string uri = trimmed.Substring(".. figure::".Length).Trim();
                i++;
                var opts = ParseImageOptions(lines, ref i);
                PushImageDirective(b, uri, opts, injectPlaceholders);

                // The figure body — an indented paragraph after the option block — is the
                // figure's caption, and is emitted as a regular paragraph so the text survives.
                var caption = new StringBuilder();
                while (i < lines.Count)
                {
                    Cancel.ThrowIfRequested();
                    if (lines[i].Length == 0)
                    {
                        if (caption.Length != 0) break;
                        i++;
                        continue;
                    }
                    if (!lines[i].StartsWith("   ", StringComparison.Ordinal)
                        && !lines[i].StartsWith("\t", StringComparison.Ordinal)) break;
                    if (caption.Length != 0) caption.Append(' ');
                    caption.Append(lines[i].Trim());
                    i++;
                }
                if (caption.Length != 0)
                {
                    var (stripped, annotations) = ParseInlineMarkup(caption.ToString(), references);
                    b.PushParagraph(stripped, annotations, null, null);
                }
                continue;
            }

            if (trimmed.StartsWith(".. list-table::"))
            {
                i++;
                ParseImageOptions(lines, ref i);
                // `ParseImageOptions` only eats the blank line after the option block when there
                // were options, so any left over are skipped here or the row parser sees a blank
                // first line and stops immediately.
                while (i < lines.Count && lines[i].Trim().Length == 0) i++;
                var cells = ParseListTableRows(lines, ref i);
                if (cells.Count != 0) b.PushTableFromCells(cells, null, null);
                continue;
            }

            if (trimmed.StartsWith(".. csv-table::"))
            {
                i++;
                var tableOpts = ParseImageOptions(lines, ref i);
                while (i < lines.Count && lines[i].Trim().Length == 0) i++;
                var csvCells = new List<List<string>>();
                if (tableOpts.TryGetValue("header", out var headerLine))
                    csvCells.Add(ParseCsvLine(headerLine));
                while (i < lines.Count)
                {
                    Cancel.ThrowIfRequested();
                    string l = lines[i];
                    if (l.Trim().Length == 0
                        || !(l.StartsWith("   ", StringComparison.Ordinal) || l.StartsWith("\t", StringComparison.Ordinal)))
                        break;
                    csvCells.Add(ParseCsvLine(l.Trim()));
                    i++;
                }
                if (csvCells.Count != 0) b.PushTableFromCells(csvCells, null, null);
                continue;
            }

            if (trimmed.StartsWith(".. math::"))
            {
                string inlineMath = trimmed.Substring(".. math::".Length).Trim();
                i++;
                while (i < lines.Count)
                {
                    Cancel.ThrowIfRequested();
                    string l = lines[i].Trim();
                    if ((l.StartsWith(':') && l.EndsWith(':')) || (l.StartsWith(':') && l.Contains(": ")))
                    {
                        if (lines[i].StartsWith("   ") || lines[i].StartsWith("\t")) { i++; continue; }
                    }
                    break;
                }
                var mathContent = new StringBuilder(inlineMath);
                while (i < lines.Count && (lines[i].StartsWith("   ") || lines[i].Length == 0))
                {
                    if (lines[i].Length == 0)
                    {
                        if (mathContent.Length != 0) { b.PushFormula(WrapAlignedMath(mathContent.ToString()), null, null); mathContent.Clear(); }
                    }
                    else
                    {
                        if (mathContent.Length != 0) mathContent.Append('\n');
                        mathContent.Append(lines[i].Trim());
                    }
                    i++;
                }
                if (mathContent.Length != 0) b.PushFormula(WrapAlignedMath(mathContent.ToString()), null, null);
                continue;
            }

            if (trimmed.StartsWith(".. ["))
            {
                int close = trimmed.IndexOf(']');
                if (close > 4)
                {
                    string label = trimmed.Substring(4, close - 4);
                    string footnoteText = trimmed.Substring(close + 1).Trim();
                    var fullText = new StringBuilder(footnoteText);
                    i++;
                    while (i < lines.Count && (lines[i].StartsWith("   ") || lines[i].StartsWith("\t")))
                    {
                        if (fullText.Length != 0) fullText.Append(' ');
                        fullText.Append(lines[i].Trim());
                        i++;
                    }
                    bool isCitation = label.All(c => char.IsLetterOrDigit(c) || c == '_' || c == '-')
                        && !label.All(c => c is >= '0' and <= '9') && !label.StartsWith('#');
                    if (isCitation) b.PushCitation(fullText.ToString(), label, null);
                    else b.PushFootnoteDefinition(fullText.ToString(), label, null);
                    continue;
                }
            }

            if (trimmed.StartsWith(".. _"))
            {
                int colonPos = trimmed.Substring(4).IndexOf(": ");
                if (colonPos >= 0)
                {
                    string label = trimmed.Substring(4, colonPos);
                    string url = trimmed.Substring(4 + colonPos + 2).Trim();
                    if (url.Length != 0 && label.Length != 0)
                    {
                        uint labelBytes = (uint)Encoding.UTF8.GetByteCount(label);
                        b.PushParagraph(label, new List<TextAnnotation>
                        {
                            MarkupHelpers.Annotation(0, labelBytes, MarkupHelpers.Link(url, null)),
                        }, null, null);
                    }
                    i++;
                    continue;
                }
            }

            if (trimmed.StartsWith(".. highlight::"))
            {
                string lang = trimmed.Substring(".. highlight::".Length).Trim();
                highlightLang = lang.Length == 0 ? null : lang;
                i++;
                while (i < lines.Count && (lines[i].StartsWith("   ") || lines[i].Length == 0)) i++;
                continue;
            }

            // The included file is not read by a parser that sees one document.
            if (trimmed.StartsWith(".. include::", StringComparison.Ordinal))
            {
                b.AddWarning(new ProcessingWarning
                {
                    Source = "rst",
                    Message = $"'.. include:: {trimmed[".. include::".Length..].Trim()}' references an external file that was not read; its content is missing from the extracted text",
                });
                i++;
                while (i < lines.Count && (lines[i].StartsWith("   ", StringComparison.Ordinal) || lines[i].Length == 0)) i++;
                continue;
            }

            if (trimmed.StartsWith(".. contents::"))
            {
                string title = trimmed.Substring(".. contents::".Length).Trim();
                if (title.Length != 0) b.PushParagraph(title, new(), null, null);
                i++;
                while (i < lines.Count && (lines[i].StartsWith("   ") || lines[i].Length == 0)) i++;
                continue;
            }

            if (trimmed.StartsWith(".. ") || trimmed == "..")
            {
                // A directive this parser does not handle still has a body, and that body is
                // document text. A comment's body is not. The two look alike, so they are told
                // apart by shape: a directive's name is a single word immediately followed by
                // `::`, which `.. some comment text` never is.
                string afterDots = trimmed.StartsWith(".. ") ? trimmed[3..] : "";
                int marker = afterDots.IndexOf("::", StringComparison.Ordinal);
                bool isDirective = trimmed != ".." && marker > 0
                    && !afterDots[..marker].Any(char.IsWhiteSpace);

                i++;
                var bodyText = new StringBuilder();
                while (i < lines.Count)
                {
                    Cancel.ThrowIfRequested();
                    string l = lines[i];
                    if (l.Length == 0)
                    {
                        // A blank line ends the body once there is one; before that it is just
                        // the gap between the directive line and its content.
                        if (bodyText.Length > 0) break;
                        i++;
                        continue;
                    }
                    if (!l.StartsWith("   ") && !l.StartsWith("\t")) break;
                    if (bodyText.Length > 0) bodyText.Append(' ');
                    bodyText.Append(l.Trim());
                    i++;
                }
                if (isDirective && bodyText.Length > 0)
                {
                    var (stripped, annotations) = ParseInlineMarkup(bodyText.ToString(), references);
                    b.PushParagraph(stripped, annotations, null, null);
                }
                continue;
            }

            if (IsSimpleTableSeparator(trimmed))
            {
                var tableLines = new List<string>();
                while (i < lines.Count)
                {
                    Cancel.ThrowIfRequested();
                    string tl = lines[i].Trim();
                    if (tl.Length == 0) break;
                    tableLines.Add(lines[i]);
                    i++;
                }
                var cells = ParseSimpleTableCells(tableLines);
                if (cells.Count > 0) b.PushTableFromCells(cells, null, null);
                continue;
            }

            if (trimmed.StartsWith('+') && trimmed.EndsWith('+') && trimmed.Contains('-'))
            {
                var tableLines = new List<string>();
                while (i < lines.Count && (lines[i].Trim().StartsWith('+') || lines[i].Trim().StartsWith('|')))
                {
                    tableLines.Add(lines[i]);
                    i++;
                }
                var cells = ParseGridTableCells(tableLines);
                if (cells.Count > 0) b.PushTableFromCells(cells, null, null);
                continue;
            }

            if (IsListItem(line))
            {
                bool isOrdered;
                {
                    string t = trimmed.TrimStart();
                    if (t.StartsWith("#. ") || t.StartsWith("#.\t")) isOrdered = true;
                    else
                    {
                        int sp = t.IndexOfAny(new[] { ' ', '\t' });
                        if (sp >= 0) { string prefix = t.Substring(0, sp); isOrdered = prefix.EndsWith('.') || prefix.EndsWith(')'); }
                        else isOrdered = false;
                    }
                }
                b.PushList(isOrdered);
                while (i < lines.Count && IsListItem(lines[i]))
                {
                    string itemTrimmed = lines[i].Trim();
                    string text = StripListPrefix(itemTrimmed);
                    var fullText = new StringBuilder(text);
                    i++;
                    while (i < lines.Count && lines[i].Trim().Length != 0
                        && (lines[i].StartsWith("   ") || lines[i].StartsWith("\t")) && !IsListItem(lines[i]))
                    {
                        fullText.Append(' ').Append(lines[i].Trim());
                        i++;
                    }
                    var (parsed, itemAnns) = ParseInlineMarkup(fullText.ToString(), references);
                    b.PushListItem(parsed, isOrdered, itemAnns, null, null);
                }
                b.EndList();
                continue;
            }

            if (trimmed.EndsWith("::") && !trimmed.StartsWith(".. "))
            {
                string displayText = TrimEndStr(trimmed, "::");
                if (displayText.Length != 0)
                {
                    // docutils keeps one colon of `Text::`, and none of `Text ::`.
                    displayText = char.IsWhiteSpace(displayText[^1]) ? displayText.TrimEnd() : displayText + ":";
                    var (stripped, anns) = ParseInlineMarkup(displayText, references);
                    b.PushParagraph(stripped, anns, null, null);
                }
                i++;
                while (i < lines.Count && lines[i].Trim().Length == 0) i++;
                int indent = 3;
                {
                    int j = i;
                    while (j < lines.Count)
                    {
                        string l = lines[j];
                        if (l.Trim().Length != 0)
                        {
                            indent = l.Length - l.TrimStart().Length;
                            if (indent == 0) indent = 3;
                            break;
                        }
                        j++;
                    }
                }
                var codeContent = new StringBuilder();
                while (i < lines.Count)
                {
                    Cancel.ThrowIfRequested();
                    string l = lines[i];
                    byte[] lb = Encoding.UTF8.GetBytes(l);
                    bool isIndented = l.StartsWith("\t") || (lb.Length >= indent && AllSpaces(lb, indent));
                    if (!isIndented && l.Length != 0) break;
                    if (codeContent.Length != 0) codeContent.Append('\n');
                    if (l.StartsWith("\t")) codeContent.Append(l.Substring(1));
                    else if (isIndented && l.Length != 0) codeContent.Append(SubstringByBytes(l, indent));
                    i++;
                }
                if (codeContent.Length != 0) b.PushCode(TrimEnd(codeContent.ToString()), highlightLang, null, null);
                continue;
            }

            // A line block keeps its line breaks. Each line starts with `| `, and one indented past the bar continues
            // the line above.
            if (trimmed == "|" || trimmed.StartsWith("| ", StringComparison.Ordinal))
            {
                int blockIndent = line.Length - line.TrimStart().Length;
                var block = new StringBuilder();
                for (; i < lines.Count; i++)
                {
                    string l = lines[i].Trim();
                    if (l == "|" || l.StartsWith("| ", StringComparison.Ordinal)) block.Append('\n').Append(l[1..].Trim());
                    else if (l.Length != 0 && lines[i].Length - lines[i].TrimStart().Length > blockIndent) block.Append(' ').Append(l);
                    else break;
                }
                string blockText = block.ToString(1, block.Length - 1);
                var (stripped, anns) = ParseInlineMarkup(blockText.Trim('\n'), references);
                if (stripped.Length != 0)
                {
                    uint idx = b.PushParagraph(stripped, anns, null, null);
                    foreach (var fref in FindFootnoteReferences(blockText)) b.PushFootnoteRef($"[{fref}]", fref, null);
                    ExtractRstCrossRefs(blockText, idx, b);
                }
                continue;
            }

            if (trimmed.Length != 0 && !IsMarkupLine(line))
            {
                var paragraph = new StringBuilder(trimmed);
                while (i + 1 < lines.Count)
                {
                    string next = lines[i + 1];
                    string nt = next.Trim();
                    if (nt.Length == 0) break;
                    if (next.StartsWith(" ") || next.StartsWith("\t")) break;
                    if (IsSectionUnderline(nt)) break;
                    if (IsMarkupLine(next)) break;
                    if (nt.StartsWith(".. ") || nt == "..") break;
                    if (IsListItem(next)) break;
                    if (nt.StartsWith(':') && nt.Length > 1 && ParseFieldListLine(nt).key is not null) break;
                    if (IsSimpleTableSeparator(nt)) break;
                    if (nt.StartsWith('+') && nt.EndsWith('+') && nt.Contains('-')) break;
                    paragraph.Append(' ').Append(nt);
                    i++;
                }
                string paraText = paragraph.ToString();
                var footnoteRefs = FindFootnoteReferences(paraText);
                var (stripped2, anns2) = ParseInlineMarkup(paraText, references);
                uint idx2 = b.PushParagraph(stripped2, anns2, null, null);
                foreach (var fref in footnoteRefs) b.PushFootnoteRef($"[{fref}]", fref, null);
                ExtractRstCrossRefs(paraText, idx2, b);
            }

            i++;
        }
        return b.Build();
    }

    private static void ExtractRstCrossRefs(string line, uint sourceIdx, InternalDocumentBuilder b)
    {
        string[] roles = { ":ref:", ":doc:", ":numref:" };
        foreach (var role in roles)
        {
            var ticks = new MarkupHelpers.ForwardSearch(line, "`");
            for (int pos = line.IndexOf(role, StringComparison.Ordinal); pos >= 0;)
            {
                int next = pos + role.Length;
                if (next < line.Length && line[next] == '`' && ticks.At(next + 1) is var close and >= 0)
                {
                    string key = line[(next + 1)..close];
                    if (key.IndexOf('<') is var open and >= 0)
                        key = key[(open + 1)..(key.IndexOf('>', open) is var end and >= 0 ? end : key.Length)];
                    if (key.Length != 0)
                        b.PushRelationship(sourceIdx, RelationshipTarget.FromKey(key), RelationshipKind.CrossReference);
                    next = close + 1;
                }
                pos = line.IndexOf(role, next, StringComparison.Ordinal);
            }
        }
    }

    // ── small helpers ─────────────────────────────────────────────────────

    private static string StripListPrefix(string itemTrimmed)
    {
        foreach (var p in new[] { "* ", "*\t", "+ ", "+\t", "- ", "-\t", "#. ", "#.\t" })
            if (itemTrimmed.StartsWith(p)) return itemTrimmed.Substring(p.Length);
        int sp = itemTrimmed.IndexOfAny(new[] { ' ', '\t' });
        if (sp >= 0) return itemTrimmed.Substring(sp + 1);
        return itemTrimmed;
    }

    private static char FirstOr(string s, char fallback) => s.Length > 0 ? s[0] : fallback;
    private static bool StartsWithAny(string s, params string[] prefixes) => prefixes.Any(p => s.StartsWith(p, StringComparison.Ordinal));
    private static string TrimEndStr(string s, string suffix) => s.EndsWith(suffix, StringComparison.Ordinal) ? s.Substring(0, s.Length - suffix.Length) : s;
    private static string TrimEnd(string s) => s.TrimEnd();
    private static bool AllSpaces(byte[] b, int n) { for (int k = 0; k < n; k++) if (b[k] != (byte)' ') return false; return true; }
    private static string SubstringByBytes(string s, int startByte)
    {
        byte[] b = Encoding.UTF8.GetBytes(s);
        return Encoding.UTF8.GetString(b, startByte, b.Length - startByte);
    }
}
