using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using XRay.Content.Core;
using XRay.Content.Internal.Markup;
using XRay.Content.Types;

namespace XRay.Content.Extractors;

/// <summary>
/// LaTeX extractor. Ported from Rust `extractors/latex/`. Builds the InternalDocument from a
/// line-based parser with inline-command stripping and annotation tracking; metadata comes from
/// preamble \title/\author/\date commands.
/// </summary>
public sealed class LatexExtractor : IExtractor
{
    public IEnumerable<string> SupportedMimeTypes => new[] { "application/x-latex", "text/x-tex" };
    public int Priority => 50;

    private static readonly Dictionary<string, byte> HeadingWithChapters = new()
    {
        ["chapter"] = 1, ["chapter*"] = 1, ["section"] = 2, ["section*"] = 2, ["subsection"] = 3, ["subsection*"] = 3,
        ["subsubsection"] = 4, ["subsubsection*"] = 4, ["paragraph"] = 5, ["paragraph*"] = 5,
    };
    private static readonly Dictionary<string, byte> HeadingNoChapters = new()
    {
        ["section"] = 1, ["section*"] = 1, ["subsection"] = 2, ["subsection*"] = 2,
        ["subsubsection"] = 3, ["subsubsection*"] = 3, ["paragraph"] = 4, ["paragraph*"] = 4,
    };

    private static readonly HashSet<string> SkipCommands = new()
    {
        "maketitle", "tableofcontents", "listoffigures", "listoftables", "setcounter", "addtocounter", "newpage",
        "clearpage", "cleardoublepage", "pagestyle", "thispagestyle", "pagenumbering", "setlength", "addtolength",
        "newcommand", "renewcommand", "def", "let", "input", "include", "bibliography", "bibliographystyle",
        "graphicspath", "geometry", "hypersetup", "usepackage", "documentclass", "doublespacing", "singlespacing",
        "onehalfspacing", "VerbatimFootnotes",
    };

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        // Upstream's one-line growth guard: the input's own size is charged against
        // `max_content_size` before parsing, so a document too large to render is refused
        // rather than rendered and then found to be too large.
        SecurityBudget.FromConfig(config).AccountText(content.Length);
        var decoded = SourceText.Decode(content);
        string source = decoded.Text;
        bool inject = true;
        var metadata = ExtractMetadata(source);
        var doc = BuildInternalDocument(source, inject);
        doc.MimeType = mimeType;
        doc.Metadata = metadata;
        SourceText.WarnIfLossy(doc.ProcessingWarnings, decoded, "latex", "LaTeX source");
        return doc;
    }

    // ── metadata ──────────────────────────────────────────────────────────

    private static Metadata ExtractMetadata(string source)
    {
        var meta = new Metadata();
        var additional = new Dictionary<string, string>();
        bool isPlainTex = source.Contains("\\bye") && !source.Contains("\\begin{document}");
        bool inDocument = isPlainTex;
        foreach (var line in MarkupHelpers.Lines(source))
        {
            string trimmed = line.Trim();
            if (isPlainTex && trimmed.Contains("\\bye")) break;
            if (!inDocument && !isPlainTex) ExtractMetadataFromLine(trimmed, meta, additional);
            if (!isPlainTex && trimmed.Contains("\\begin{document}")) { inDocument = true; if (trimmed.Contains("\\end{document}")) break; continue; }
            if (!isPlainTex && trimmed.Contains("\\end{document}")) break;
        }
        foreach (var (k, v) in additional) meta.Additional[k] = JsonSerializer.SerializeToElement(v, Json.Options);
        return meta;
    }

    private static void ExtractMetadataFromLine(string line, Metadata meta, Dictionary<string, string> additional)
    {
        string? Read(string command) =>
            LatexText.Argument(line, command) is { } raw && LatexText.Metadata(raw) is { Length: > 0 } value ? value : null;

        if (line.StartsWith("\\title{", StringComparison.Ordinal))
        {
            if (meta.Title is null && Read("title") is { } title) meta.Title = additional["title"] = title;
        }
        else if (line.StartsWith("\\author{", StringComparison.Ordinal))
        {
            if (meta.CreatedBy is null && Read("author") is { } author) meta.CreatedBy = additional["author"] = author;
        }
        else if (line.StartsWith("\\date{", StringComparison.Ordinal))
        {
            if (meta.CreatedAt is null && Read("date") is { } date) meta.CreatedAt = additional["date"] = date;
        }
    }

    private static string? ExtractIncludegraphicsPath(string line)
    {
        const string prefix = "\\includegraphics";
        int start = line.IndexOf(prefix, StringComparison.Ordinal);
        if (start < 0) return null;
        string after = line.Substring(start + prefix.Length);
        string rest;
        if (after.StartsWith('['))
        {
            int be = after.IndexOf(']');
            if (be < 0) return null;
            rest = after.Substring(be + 1);
        }
        else rest = after;
        if (!rest.StartsWith('{')) return null;
        string inner = rest.Substring(1);
        int end = inner.IndexOf('}');
        if (end < 0) return null;
        string path = inner.Substring(0, end).Trim();
        return path.Length == 0 ? null : path;
    }

    private static string? ExtractCaption(string content) => LatexText.Argument(content, "caption");

    // ── build ───────────────────────────────────────────────────────────────

    private static InternalDocument BuildInternalDocument(string source, bool inject)
    {
        var b = new InternalDocumentBuilder("latex");
        var lines = MarkupHelpers.Lines(source);
        bool isPlainTex = source.Contains("\\bye") && !source.Contains("\\begin{document}");
        bool inDocument = isPlainTex;
        bool hasChapters = source.Contains("\\chapter{") || source.Contains("\\chapter*{");
        var headingMap = hasChapters ? HeadingWithChapters : HeadingNoChapters;

        var metaEntries = new List<(string, string)>();
        foreach (var cmd in new[] { "title", "author", "date" })
        {
            if (LatexText.Argument(source, cmd) is { } raw && LatexText.Metadata(raw) is { Length: > 0 } value) metaEntries.Add((cmd, value));
        }
        if (metaEntries.Count > 0) b.PushMetadataBlock(metaEntries, null);

        int i = 0;
        while (i < lines.Count)
        {
            string trimmed = lines[i].Trim();
            if (isPlainTex && trimmed.Contains("\\bye")) break;
            if (!isPlainTex && trimmed.Contains("\\begin{document}")) { inDocument = true; i++; continue; }
            if (!isPlainTex && trimmed.Contains("\\end{document}")) break;
            if (!inDocument) { i++; continue; }

            if ((trimmed.Contains("\\begin{") || trimmed.Contains("\\begin {")) && ExtractEnvName(trimmed) is string envName)
            {
                HandleEnvironment(b, lines, ref i, trimmed, envName, headingMap, inject, 0);
                continue;
            }

            ProcessContentLine(trimmed, lines, ref i, b, headingMap, inject);
            i++;
        }
        return b.Build();
    }

    private static void HandleEnvironment(InternalDocumentBuilder b, List<string> lines, ref int i, string trimmed,
        string envName, Dictionary<string, byte> headingMap, bool inject, int depth)
    {
        switch (envName)
        {
            case "itemize": case "enumerate": case "description":
            {
                bool ordered = envName == "enumerate";
                var (envContent, newI) = CollectEnvironment(lines, i, envName);
                b.PushList(ordered);
                BuildListItems(b, envContent, ordered, 0);
                b.EndList();
                i = newI; return;
            }
            // `longtable`, `tabularx` and `tabulary` hold the same `&`-separated cells as
            // `tabular`; only their preamble differs, and that is dropped either way.
            case "tabular": case "longtable": case "tabularx": case "tabulary":
            {
                var (envContent, newI) = CollectEnvironment(lines, i, envName);
                var cells = ParseTabularCells(envContent);
                if (cells.Count > 0)
                {
                    var caption = ExtractCaption(envContent);
                    var label = ExtractLabel(envContent);
                    uint idx = b.PushTableFromCells(cells, null, null);
                    if (label is not null) b.SetAnchor(idx, label);
                    if (caption is not null)
                    {
                        uint capIdx = b.PushParagraph(caption, new(), null, null);
                        b.PushRelationship(capIdx, RelationshipTarget.FromIndex(idx), RelationshipKind.Caption);
                    }
                }
                i = newI; return;
            }
            case "table" when depth == 0:
            {
                var (envContent, newI) = CollectEnvironment(lines, i, "table");
                var caption = ExtractCaption(envContent);
                var label = ExtractLabel(envContent);
                const string endTag = "\\end{tabular}";
                if (envContent.Contains("\\begin{tabular}"))
                {
                    int start = envContent.IndexOf("\\begin{tabular}", StringComparison.Ordinal);
                    int end = envContent.IndexOf(endTag, StringComparison.Ordinal);
                    if (start >= 0 && end >= 0)
                    {
                        string tabularContent = envContent.Substring(start, end + endTag.Length - start);
                        var innerLines = MarkupHelpers.Lines(tabularContent);
                        var (innerContent, _) = CollectEnvironment(innerLines, 0, "tabular");
                        var cells = ParseTabularCells(innerContent);
                        if (cells.Count > 0)
                        {
                            uint idx = b.PushTableFromCells(cells, null, null);
                            if (label is not null) b.SetAnchor(idx, label);
                            if (caption is not null)
                            {
                                uint capIdx = b.PushParagraph(caption, new(), null, null);
                                b.PushRelationship(capIdx, RelationshipTarget.FromIndex(idx), RelationshipKind.Caption);
                            }
                        }
                    }
                }
                i = newI; return;
            }
            case "figure" when depth == 0:
            {
                var (envContent, newI) = CollectEnvironment(lines, i, "figure");
                var caption = ExtractCaption(envContent);
                var label = ExtractLabel(envContent);
                var path = ExtractIncludegraphicsPath(envContent);
                if (path is not null)
                {
                    b.PushUri(MarkupHelpers.Image(path, caption));
                    if (inject)
                    {
                        uint idx = b.PushParagraph($"[image: {path}]", new(), null, null);
                        if (label is not null) b.SetAnchor(idx, label);
                        if (caption is not null)
                        {
                            uint capIdx = b.PushParagraph(caption, new(), null, null);
                            b.PushRelationship(capIdx, RelationshipTarget.FromIndex(idx), RelationshipKind.Caption);
                        }
                    }
                }
                else
                    b.AddWarning(Warning("A figure environment without \\includegraphics was skipped; "
                        + "its body and caption are missing from the extracted text"));
                i = newI; return;
            }
            case "equation": case "equation*": case "align": case "align*": case "gather": case "gather*":
            case "multline": case "multline*": case "eqnarray": case "eqnarray*": case "math": case "displaymath":
            case "flalign": case "flalign*": case "cases":
            {
                var (envContent, newI) = CollectEnvironment(lines, i, envName);
                string formula = $"\\begin{{{envName}}}\n{envContent}\\end{{{envName}}}";
                uint idx = b.PushFormula(formula, null, null);
                var lbl = ExtractLabel(envContent);
                if (lbl is not null) b.SetAnchor(idx, lbl);
                i = newI; return;
            }
            case "lstlisting": case "verbatim": case "minted": case "Verbatim":
            {
                var (envContent, newI) = CollectEnvironment(lines, i, envName);
                string? language = (envName == "lstlisting" || envName == "minted") ? ExtractCodeLanguage(trimmed) : null;
                b.PushCode(envContent.Trim(), language, null, null);
                i = newI; return;
            }
            case "quote": case "quotation":
            {
                var (envContent, newI) = CollectEnvironment(lines, i, envName);
                b.PushQuoteStart();
                BuildBody(b, MarkupHelpers.Lines(envContent), headingMap, inject, depth + 1);
                b.PushQuoteEnd();
                i = newI; return;
            }
            case "obeylines" when depth == 0:
            {
                var (envContent, newI) = CollectEnvironment(lines, i, envName);
                foreach (var line in MarkupHelpers.Lines(envContent))
                {
                    string lt = line.Trim();
                    if (lt.Length != 0)
                    {
                        var (text, annotations) = LatexText.Strip(lt);
                        if (text.Length != 0) b.PushParagraph(text, annotations, null, null);
                    }
                }
                i = newI; return;
            }
            case "center":
            {
                var (envContent, newI) = CollectEnvironment(lines, i, "center");
                string ct = envContent.Trim();
                if (ct.StartsWith("\\rule{") || ct.StartsWith("\\rule ")) b.PushParagraph("---", new(), null, null);
                else BuildBody(b, MarkupHelpers.Lines(envContent), headingMap, inject, depth + 1);
                i = newI; return;
            }
            default:
            {
                var (envContent, newI) = CollectEnvironment(lines, i, envName);
                BuildBody(b, MarkupHelpers.Lines(envContent), headingMap, inject, depth + 1);
                i = newI; return;
            }
        }
    }

    /// <summary>How deep environments nest; the markers of deeper ones are passed over and their lines kept.</summary>
    private const int MaxEnvironmentDepth = 50;

    private static void BuildBody(InternalDocumentBuilder b, List<string> lines, Dictionary<string, byte> headingMap, bool inject, int depth)
    {
        int i = 0;
        while (i < lines.Count)
        {
            string trimmed = lines[i].Trim();
            if ((trimmed.Contains("\\begin{") || trimmed.Contains("\\begin {")) && ExtractEnvName(trimmed) is { } envName)
            {
                if (depth < MaxEnvironmentDepth) HandleEnvironment(b, lines, ref i, trimmed, envName, headingMap, inject, depth);
                else i++;
                continue;
            }
            if (depth < MaxEnvironmentDepth || !trimmed.StartsWith("\\end{", StringComparison.Ordinal))
                ProcessContentLine(trimmed, lines, ref i, b, headingMap, inject);
            i++;
        }
    }

    private static bool IsSkipCommand(string trimmed)
    {
        if (!trimmed.StartsWith('\\')) return false;
        string after = trimmed.Substring(1);
        int cmdEnd = 0;
        while (cmdEnd < after.Length && char.IsLetter(after[cmdEnd])) cmdEnd++;
        return SkipCommands.Contains(after.Substring(0, cmdEnd));
    }

    /// <summary>How many lines a heading's title may run over.</summary>
    private const int MaxHeadingLines = 100;

    /// <summary>A heading's source, over as many lines as its braces stay open, and its last line.</summary>
    private static (string Source, int End)? CollectHeading(string first, List<string> lines, int start, string command)
    {
        int opening = first.IndexOf("\\" + command, StringComparison.Ordinal) + 1 + command.Length;
        if (opening < first.Length && first[opening] == '[')
        {
            int bracket = first.IndexOf(']', opening);
            if (bracket < 0) return null;
            opening = bracket + 1;
        }
        if (opening >= first.Length || first[opening] != '{') return null;

        var source = new StringBuilder(first);
        int depth = 0;
        string part = first[opening..];
        for (int line = start; ;)
        {
            foreach (char c in part)
                if (c == '{') depth++;
                else if (c == '}' && --depth <= 0) return (source.ToString(), line);
            if (++line >= lines.Count || line - start > MaxHeadingLines) return null;
            part = lines[line].Trim();
            source.Append(' ').Append(part);
        }
    }

    /// <summary>
    /// A paragraph: source lines up to a blank one, or one that opens a block, are one paragraph, and a comment
    /// takes its line break with it (<c>join_paragraph_lines</c>).
    /// </summary>
    private static string JoinParagraph(string first, List<string> lines, ref int i, Dictionary<string, byte> headingMap)
    {
        var text = new StringBuilder();
        var comments = new LatexText.Comments();
        bool glued = comments.Append(text, first);
        while (i + 1 < lines.Count)
        {
            string next = lines[i + 1].Trim();
            if (next.StartsWith('%')) { i++; continue; }
            if (next.Length == 0 || next.Contains("\\bye") || next.Contains("\\end{document}") || StartsBlock(next, headingMap)) break;
            if (!glued) text.Append(' ');
            glued = comments.Append(text, next);
            i++;
        }
        return text.ToString();
    }

    private static bool StartsBlock(string line, Dictionary<string, byte> headingMap)
    {
        if (line.StartsWith("\\[", StringComparison.Ordinal) || line.StartsWith("$$", StringComparison.Ordinal) || IsSkipCommand(line)) return true;
        if (!line.StartsWith('\\')) return false;
        int end = 1;
        while (end < line.Length && (char.IsAsciiLetter(line[end]) || line[end] == '*')) end++;
        string command = line[1..end].TrimEnd('*');
        return command is "begin" or "end" or "item" or "includegraphics" or "par" || headingMap.ContainsKey(command);
    }

    private static readonly Regex InputRe = new(@"^\\(input|include)(?!\p{L})\s*(?:\{([^}]*)|(.*))", RegexOptions.CultureInvariant);

    private static ProcessingWarning Warning(string message) => new() { Source = "latex", Message = message };

    private static void PushLinks(InternalDocumentBuilder b, string text, List<TextAnnotation> annotations)
    {
        byte[]? bytes = null;
        foreach (var annotation in annotations)
        {
            if (annotation.Kind.Which != AnnotationKind.Tag.Link || string.IsNullOrEmpty(annotation.Kind.Url)) continue;
            bytes ??= Encoding.UTF8.GetBytes(text);
            string? label = annotation.End <= (uint)bytes.Length && annotation.Start <= annotation.End
                ? Encoding.UTF8.GetString(bytes, (int)annotation.Start, (int)(annotation.End - annotation.Start)) : null;
            b.PushUri(MarkupHelpers.Hyperlink(annotation.Kind.Url!, label));
        }
    }

    private static void ProcessContentLine(string trimmed, List<string> lines, ref int i, InternalDocumentBuilder b,
        Dictionary<string, byte> headingMap, bool inject)
    {
        if (trimmed.Length == 0 || trimmed.StartsWith('%')) return;

        if (InputRe.Match(trimmed) is { Success: true } input && (input.Groups[2].Value + input.Groups[3].Value).Trim() is { Length: > 0 } target)
        {
            b.AddWarning(Warning($"\\{input.Groups[1].Value}{{{target}}} references an external file that was not read; "
                + "its content is missing from the extracted text"));
            return;
        }
        if (IsSkipCommand(trimmed)) return;

        if (trimmed.StartsWith('\\'))
        {
            int nameEnd = 1;
            while (nameEnd < trimmed.Length && trimmed[nameEnd] is not ('{' or '[') && !char.IsWhiteSpace(trimmed[nameEnd])) nameEnd++;
            string command = trimmed[1..nameEnd];
            if (headingMap.TryGetValue(command, out byte level)
                && trimmed.AsSpan(nameEnd).TrimStart() is { Length: > 0 } rest && rest[0] is '{' or '['
                && CollectHeading(trimmed, lines, i, command) is { } heading)
            {
                if (ExtractHeadingTitle(heading.Source, command) is { } title)
                {
                    var (titleText, titleAnnotations) = LatexText.Strip(title);
                    uint headingIndex = b.PushHeading(level, titleText, null, null);
                    PushLinks(b, titleText, titleAnnotations);
                    if (ExtractLabel(heading.Source) is { } headingLabel) b.SetAnchor(headingIndex, headingLabel);
                    i = heading.End;
                }
                return;
            }
        }

        if (trimmed.Contains("\\includegraphics") && ExtractIncludegraphicsPath(trimmed) is { } path)
        {
            b.PushUri(MarkupHelpers.Image(path, null));
            if (inject) b.PushParagraph($"[image: {path}]", new(), null, null);
            return;
        }

        if (trimmed.StartsWith("\\[", StringComparison.Ordinal))
        {
            var math = new StringBuilder(trimmed);
            if (!trimmed.Contains("\\]"))
            {
                i++;
                while (i < lines.Count)
                {
                    math.Append('\n').Append(lines[i]);
                    if (lines[i].Contains("\\]")) break;
                    i++;
                }
            }
            string formula = TrimEndStr(TrimStartStr(math.ToString(), "\\["), "\\]").Trim();
            if (formula.Length != 0) ExtractRefs(math.ToString(), b.PushFormula(formula, null, null), b);
            return;
        }

        string line = JoinParagraph(trimmed, lines, ref i, headingMap);

        // Notes follow their paragraph: a reference is written at the end of the block before it.
        var notes = new List<(string Text, string Key, string Source)>();
        var body = new StringBuilder();
        int from = 0;
        while (line.IndexOf(FootnoteCommand, from, StringComparison.Ordinal) is var at and >= 0)
        {
            int start = at + FootnoteCommand.Length, end = LatexText.ClosingBrace(line, start);
            if (end < 0) break;
            string source = line[start..end], note = LatexText.Clean(source);
            if (note.Length != 0) notes.Add((note, "fn:" + string.Concat(note.EnumerateRunes().Take(20)), source));
            body.Append(line, from, at - from);
            from = end + 1;
        }
        line = body.Append(line, from, line.Length - from).ToString().Trim();

        if (line.Length != 0)
        {
            var (text, annotations) = LatexText.Strip(line);
            text = text.Trim();
            if (text.Length != 0)
            {
                PushLinks(b, text, annotations);
                uint idx = b.PushParagraph(text, annotations, null, null);
                if (ExtractLabel(line) is { } label) b.SetAnchor(idx, label);
                ExtractRefs(line, idx, b);
            }
        }

        foreach (var (note, key, source) in notes)
        {
            b.PushFootnoteRef(note, key, null);
            ExtractRefs(source, b.PushFootnoteDefinition(note, key, null), b);
        }
    }

    private const string FootnoteCommand = "\\footnote{";

    private static string? ExtractLabel(string text) => LatexText.Argument(text, "label");

    /// <summary>Relates an element to every <c>\ref</c> and <c>\cite</c> key in its source.</summary>
    private static void ExtractRefs(string text, uint source, InternalDocumentBuilder b)
    {
        foreach (var (prefix, kind) in ReferenceCommands)
        {
            int from = 0;
            while (text.IndexOf(prefix, from, StringComparison.Ordinal) is var pos and >= 0)
            {
                int start = pos + prefix.Length, end = LatexText.ClosingBrace(text, start);
                if (end < 0) break;
                foreach (string key in text[start..end].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                    b.PushRelationship(source, RelationshipTarget.FromKey(key), kind);
                from = end + 1;
            }
        }
    }

    private static readonly (string, RelationshipKind)[] ReferenceCommands =
    {
        ("\\ref{", RelationshipKind.CrossReference), ("\\cite{", RelationshipKind.CitationReference),
    };

    private static void BuildListItems(InternalDocumentBuilder b, string content, bool ordered, int depth)
    {
        var allLines = MarkupHelpers.Lines(content);
        int i = 0;
        while (i < allLines.Count)
        {
            string trimmed = allLines[i].Trim();
            if ((trimmed.Contains("\\begin{itemize}") || trimmed.Contains("\\begin{enumerate}") || trimmed.Contains("\\begin{description}"))
                && depth < MaxEnvironmentDepth && ExtractEnvName(trimmed) is string envName)
            {
                bool nestedOrdered = envName == "enumerate";
                var (envContent, newI) = CollectEnvironment(allLines, i, envName);
                b.PushList(nestedOrdered);
                BuildListItems(b, envContent, nestedOrdered, depth + 1);
                b.EndList();
                i = newI; continue;
            }
            if (trimmed.StartsWith("\\item"))
            {
                string after = trimmed.Substring("\\item".Length).Trim();
                var itemParts = new List<string>();
                string firstPart;
                if (after.StartsWith('['))
                {
                    int be = after.IndexOf(']');
                    if (be >= 0)
                    {
                        string label = after.Substring(1, be - 1);
                        string rest = after.Substring(be + 1).Trim();
                        firstPart = rest.Length == 0 ? $"{label}:" : $"{label}: {rest}";
                    }
                    else firstPart = after;
                }
                else firstPart = after;
                if (firstPart.Length != 0) itemParts.Add(firstPart);

                i++;
                while (i < allLines.Count)
                {
                    string next = allLines[i].Trim();
                    if (next.Length == 0 || next.StartsWith("\\item") || next.StartsWith("\\begin{") || next.StartsWith("\\end{") || next.StartsWith("\\setcounter")) break;
                    itemParts.Add(next);
                    i++;
                }
                string text = string.Join(" ", itemParts);
                if (text.Length != 0)
                {
                    var (stripped, annotations) = LatexText.Strip(text);
                    stripped = stripped.Trim();
                    if (stripped.Length != 0) b.PushListItem(stripped, ordered, annotations, null, null);
                }
                continue;
            }
            i++;
        }
    }

    /// <summary>
    /// Whether a line inside a table environment is scaffolding rather than a row
    /// (`latex/utilities.rs::is_table_structural_line`) — a rule, one of longtable's
    /// page-break markers, a caption, a label, or a nested environment's delimiter.
    /// </summary>
    private static bool IsTableStructuralLine(string trimmed) =>
        trimmed.Length == 0
        || trimmed.StartsWith("\\hline", StringComparison.Ordinal)
        || trimmed.StartsWith("\\toprule", StringComparison.Ordinal)
        || trimmed.StartsWith("\\midrule", StringComparison.Ordinal)
        || trimmed.StartsWith("\\bottomrule", StringComparison.Ordinal)
        || trimmed.StartsWith("\\endhead", StringComparison.Ordinal)
        || trimmed.StartsWith("\\endfirsthead", StringComparison.Ordinal)
        || trimmed.StartsWith("\\endfoot", StringComparison.Ordinal)
        || trimmed.StartsWith("\\endlastfoot", StringComparison.Ordinal)
        || trimmed.StartsWith("\\caption", StringComparison.Ordinal)
        || trimmed.StartsWith("\\label", StringComparison.Ordinal)
        || trimmed.StartsWith("\\begin{", StringComparison.Ordinal)
        || trimmed.StartsWith("\\end{", StringComparison.Ordinal);

    private static List<List<string>> ParseTabularCells(string content)
    {
        var rows = new List<List<string>>();
        foreach (var line in MarkupHelpers.Lines(content))
        {
            string trimmed = line.Trim();
            if (IsTableStructuralLine(trimmed)) continue;
            string rowStr = trimmed.Replace("\\\\", "").Replace("\\hline", "");
            var cells = rowStr.Split('&').Select(s => s.Trim()).Where(s => s.Length != 0).ToList();
            if (cells.Count > 0) rows.Add(cells);
        }
        return rows;
    }

    private static string? ExtractCodeLanguage(string beginLine)
    {
        int langPos = beginLine.IndexOf("language=", StringComparison.Ordinal);
        if (langPos >= 0)
        {
            string after = beginLine.Substring(langPos + 9);
            int end = after.IndexOfAny(new[] { ',', ']', '}' });
            if (end < 0) end = after.Length;
            string lang = after.Substring(0, end).Trim();
            if (lang.Length != 0) return lang;
        }
        if (beginLine.Contains("minted"))
        {
            int braceStart = beginLine.LastIndexOf('{');
            if (braceStart >= 0)
            {
                string after = beginLine.Substring(braceStart + 1);
                int be = after.IndexOf('}');
                if (be >= 0)
                {
                    string lang = after.Substring(0, be).Trim();
                    if (lang.Length != 0 && lang != "minted") return lang;
                }
            }
        }
        return null;
    }

    // ── utilities (from latex/utilities.rs) ─────────────────────────────────

    private static string? ExtractEnvName(string line)
    {
        int start = line.IndexOf("\\begin{", StringComparison.Ordinal);
        if (start < 0) start = line.IndexOf("\\begin {", StringComparison.Ordinal);
        if (start < 0) return null;
        int bracePos = line.Substring(start).IndexOf('{');
        if (bracePos < 0) return null;
        string after = line.Substring(start + bracePos + 1);
        int end = after.IndexOf('}');
        if (end < 0) return null;
        return after.Substring(0, end);
    }

    private static (string, int) CollectEnvironment(List<string> lines, int startIdx, string envName)
    {
        string endMarker = $"\\end{{{envName}}}";
        string beginMarker = $"\\begin{{{envName}}}";
        string startLine = lines[startIdx];
        int beginPos = startLine.IndexOf(beginMarker, StringComparison.Ordinal);
        if (beginPos >= 0)
        {
            string afterBegin = startLine.Substring(beginPos + beginMarker.Length);
            int endPos = afterBegin.IndexOf(endMarker, StringComparison.Ordinal);
            if (endPos >= 0) return (afterBegin.Substring(0, endPos), startIdx + 1);
        }
        string endMarkerSpace = $"\\end {{{envName}}}";
        string beginMarkerSpace = $"\\begin {{{envName}}}";
        var content = new StringBuilder();
        int i = startIdx + 1;
        int depth = 1;
        while (i < lines.Count)
        {
            string line = lines[i];
            string trimmed = line.Trim();
            depth += CountOccurrences(trimmed, beginMarker);
            depth += CountOccurrences(trimmed, beginMarkerSpace);
            depth -= CountOccurrences(trimmed, endMarker);
            depth -= CountOccurrences(trimmed, endMarkerSpace);
            if (depth <= 0) return (content.ToString(), i + 1);
            content.Append(line).Append('\n');
            i++;
        }
        return (content.ToString(), i);
    }

    private static int CountOccurrences(string s, string sub)
    {
        if (sub.Length == 0) return 0;
        int count = 0, idx = 0;
        while ((idx = s.IndexOf(sub, idx, StringComparison.Ordinal)) >= 0) { count++; idx += sub.Length; }
        return count;
    }

    private static string? ExtractHeadingTitle(string line, string command)
    {
        string prefix = $"\\{command}";
        int start = line.IndexOf(prefix, StringComparison.Ordinal);
        if (start < 0) return null;
        string after = line.Substring(start + prefix.Length);
        string rest;
        if (after.StartsWith('['))
        {
            int be = after.IndexOf(']');
            if (be < 0) return null;
            rest = after.Substring(be + 1);
        }
        else rest = after;
        if (!rest.StartsWith('{')) return null;
        string content = rest.Substring(1);
        int depth = 1;
        var result = new StringBuilder();
        foreach (char ch in content)
        {
            if (ch == '{') { depth++; result.Append(ch); }
            else if (ch == '}') { depth--; if (depth == 0) return LatexText.Clean(result.ToString()); result.Append(ch); }
            else result.Append(ch);
        }
        return null;
    }

    // ── string helpers ──────────────────────────────────────────────────────

    private static string TrimStartStr(string s, string prefix)
    {
        while (s.StartsWith(prefix, StringComparison.Ordinal)) s = s.Substring(prefix.Length);
        return s;
    }
    private static string TrimEndStr(string s, string suffix)
    {
        while (s.EndsWith(suffix, StringComparison.Ordinal)) s = s.Substring(0, s.Length - suffix.Length);
        return s;
    }
}
