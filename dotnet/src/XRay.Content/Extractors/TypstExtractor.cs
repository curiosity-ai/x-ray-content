using System.Text;
using System.Text.RegularExpressions;
using XRay.Content.Core;
using XRay.Content.Internal.Markup;
using XRay.Content.Internal.MathMarkup;
using XRay.Content.Types;

namespace XRay.Content.Extractors;

/// <summary>
/// Typst document extractor. Ported from Rust `extractors/typst.rs`. The InternalDocument is
/// built by a line-based parser; metadata (title/author/date/subject/keywords) is derived by
/// regex over `#set document(...)`.
/// </summary>
public sealed partial class TypstExtractor : IExtractor
{
    public IEnumerable<string> SupportedMimeTypes => new[] { "text/vnd.typst", "application/x-typst", "text/x-typst" };
    public int Priority => 50;

    // The hash is optional: inside `#figure(...)` the call is written bare, as `image("…")`.
    [GeneratedRegex(@"#?image\(""([^""]*)""")] private static partial Regex ImageRe();
    [GeneratedRegex(@"columns:\s*(\d+)")] private static partial Regex ColumnsRe();
    [GeneratedRegex(@"(^|[\s(])@([A-Za-z][A-Za-z0-9_:.-]*)")] private static partial Regex AtCiteRe();
    // Linear in the text whatever it repeats: each of these can run to the end looking for its closer.
    private static readonly Regex CiteRe = new(@"#cite\(<([^>]+)>\)", RegexOptions.NonBacktracking);
    private static readonly Regex KeywordsRe = new(@"keywords:\s*(?:""([^""]*)""|(\([^)]*\)))", RegexOptions.NonBacktracking);
    [GeneratedRegex(@"""([^""]*)""")] private static partial Regex QuotedItemRe();

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        var decoded = SourceText.Decode(content);
        string text = decoded.Text;
        var metadata = ExtractMetadata(text);
        var doc = BuildInternalDocument(text);
        doc.MimeType = mimeType;
        doc.Metadata = metadata;
        SourceText.WarnIfLossy(doc.ProcessingWarnings, decoded, "typst", "Typst source");
        return doc;
    }

    private static Metadata ExtractMetadata(string content)
    {
        var meta = new Metadata();
        string? title = ExtractQuoted(content, "title"); if (title is not null) meta.Title = title;
        string? author = ExtractQuoted(content, "author"); if (author is not null) meta.Authors = new List<string> { author };
        string? date = ExtractQuoted(content, "date"); if (date is not null) meta.CreatedAt = date;
        string? subject = ExtractQuoted(content, "subject"); if (subject is not null) meta.Subject = subject;
        var keywords = ExtractKeywords(content); if (keywords is not null) meta.Keywords = keywords;
        return meta;
    }

    private static string? ExtractQuoted(string content, string field)
    {
        var re = new Regex($@"{Regex.Escape(field)}:\s*""([^""]*)""");
        var m = re.Match(content);
        return m.Success ? m.Groups[1].Value : null;
    }

    private static List<string>? ExtractKeywords(string content)
    {
        var m = KeywordsRe.Match(content);
        if (!m.Success) return null;
        if (m.Groups[1].Success)
        {
            var kws = m.Groups[1].Value.Split(',').Select(s => s.Trim()).Where(s => s.Length != 0).ToList();
            if (kws.Count > 0) return kws;
        }
        if (m.Groups[2].Success)
        {
            var kws = new List<string>();
            foreach (Match im in QuotedItemRe().Matches(m.Groups[2].Value)) kws.Add(im.Groups[1].Value);
            if (kws.Count > 0) return kws;
        }
        return null;
    }

    private static InternalDocument BuildInternalDocument(string content)
    {
        var builder = new InternalDocumentBuilder("typst");
        bool inCodeBlock = false;
        var codeText = new StringBuilder();
        string? codeLang = null;
        bool inSetDocument = false;
        int parenDepth = 0;
        var paragraphBuf = new StringBuilder();
        bool inTable = false;
        var tableBuf = new StringBuilder();
        int tableParen = 0, tableBracket = 0;
        int footnoteCounter = 0;
        bool? activeList = null;
        bool inDisplayMath = false;
        var mathBuf = new StringBuilder();

        var lines = MarkupHelpers.Lines(TypstComments.Strip(content));
        int lineIdx = 0;

        while (lineIdx < lines.Count)
        {
            Cancel.ThrowIfRequested();
            string trimmed = lines[lineIdx].Trim();
            lineIdx++;

            if (inTable)
            {
                tableBuf.Append('\n').Append(trimmed);
                foreach (char ch in trimmed) CountBrackets(ch, ref tableParen, ref tableBracket);
                if (tableParen <= 0 && tableBracket <= 0)
                {
                    inTable = false;
                    EmitTable(tableBuf.ToString(), builder);
                    tableBuf.Clear();
                }
                continue;
            }

            if (inSetDocument)
            {
                foreach (char ch in trimmed) { if (ch == '(') parenDepth++; else if (ch == ')') parenDepth--; }
                if (parenDepth <= 0) { inSetDocument = false; parenDepth = 0; }
                continue;
            }

            // A `$` that opens a block runs until the next one, however many lines later, so the
            // body has to be accumulated rather than matched on a single line.
            if (inDisplayMath)
            {
                int closeIdx = trimmed.IndexOf('$');
                if (closeIdx >= 0)
                {
                    string beforeClose = trimmed.Substring(0, closeIdx).Trim();
                    if (beforeClose.Length != 0)
                    {
                        if (mathBuf.Length != 0) mathBuf.Append('\n');
                        mathBuf.Append(beforeClose);
                    }
                    inDisplayMath = false;
                    string mathText = mathBuf.ToString().Trim();
                    mathBuf.Clear();
                    if (mathText.Length != 0) builder.PushFormula(TypstMath.ConvertToLatex(mathText), null, null);
                }
                else
                {
                    if (mathBuf.Length != 0) mathBuf.Append('\n');
                    mathBuf.Append(trimmed);
                }
                continue;
            }

            if (trimmed.StartsWith("```"))
            {
                if (inCodeBlock)
                {
                    if (trimmed == "```")
                    {
                        inCodeBlock = false;
                        string t = codeText.ToString().TrimEnd();
                        if (t.Length != 0) builder.PushCode(t, codeLang, null, null);
                        codeText.Clear(); codeLang = null;
                        continue;
                    }
                }
                else
                {
                    FlushParagraph(paragraphBuf, builder);
                    inCodeBlock = true;
                    codeText.Clear();
                    string lang = trimmed.Substring(3).Trim();
                    codeLang = lang.Length == 0 ? null : lang;
                    continue;
                }
            }

            if (inCodeBlock)
            {
                codeText.Append(lines[lineIdx - 1]).Append('\n');
                continue;
            }

            if (trimmed.StartsWith("#set document("))
            {
                FlushParagraph(paragraphBuf, builder);
                parenDepth = 0;
                foreach (char ch in trimmed) { if (ch == '(') parenDepth++; else if (ch == ')') parenDepth--; }
                if (parenDepth > 0) inSetDocument = true;
                continue;
            }

            // An included file is not read by a parser that sees one document. An import only brings names into scope.
            if (trimmed.StartsWith("#include ", StringComparison.Ordinal))
            {
                builder.AddWarning(new ProcessingWarning
                {
                    Source = "typst",
                    Message = $"#include {trimmed["#include ".Length..].Trim()} references an external file that was not read; its content is missing from the extracted text",
                });
                continue;
            }

            if (trimmed.StartsWith("#set ") || trimmed.StartsWith("#let ") || trimmed.StartsWith("#import ")
                || trimmed.StartsWith("#pagebreak") || trimmed.StartsWith("#colbreak")
                || trimmed.StartsWith("#v(") || trimmed.StartsWith("#h(") || trimmed.StartsWith("#bibliography("))
                continue;

            if (trimmed.StartsWith("/ "))
            {
                FlushParagraph(paragraphBuf, builder);
                string rest = trimmed.Substring(2).Trim();
                int colonIdx = rest.IndexOf(':');
                if (colonIdx >= 0)
                {
                    string term = rest.Substring(0, colonIdx).Trim();
                    string definition = rest.Substring(colonIdx + 1).Trim();
                    if (term.Length != 0)
                    {
                        builder.PushDefinitionTerm(term, null);
                        builder.PushDefinitionDescription(definition, null);
                    }
                }
                continue;
            }

            if ((trimmed.StartsWith('+') || trimmed.StartsWith('-')) && trimmed.Length > 1
                && !char.IsLetterOrDigit(trimmed[1]))
            {
                FlushParagraph(paragraphBuf, builder);
                bool ordered = trimmed.StartsWith('+');
                if (!(activeList is bool prev && prev == ordered))
                {
                    if (activeList is not null) builder.EndList();
                    builder.PushList(ordered);
                    activeList = ordered;
                }
                builder.PushListItem(trimmed.Substring(1).Trim(), ordered, new(), null, null);
                continue;
            }

            if (activeList is not null) { builder.EndList(); activeList = null; }

            if (trimmed.StartsWith('='))
            {
                int level = trimmed.TakeWhile(c => c == '=').Count();
                string headingText = trimmed.Substring(level).Trim();
                if (headingText.Length != 0)
                {
                    FlushParagraph(paragraphBuf, builder);
                    // The marker run is the level and nothing else; it must not survive into the
                    // heading's text, or every renderer repeats it after its own marker.
                    builder.PushHeading((byte)Math.Min(level, 255), headingText, null, null);
                }
                continue;
            }

            if (trimmed == "$")
            {
                FlushParagraph(paragraphBuf, builder);
                inDisplayMath = true;
                mathBuf.Clear();
                continue;
            }

            if (trimmed.StartsWith('$') && trimmed.Length > 1)
            {
                FlushParagraph(paragraphBuf, builder);
                string rest = trimmed.Substring(1);
                int close = rest.IndexOf('$');
                if (close >= 0)
                {
                    // The line closes its own math. Whatever follows the closing `$` is ordinary
                    // text — a trailing comma inside a table call, a code span, prose. Treating
                    // such a line as the start of a block swallowed all of it up to the next `$`
                    // somewhere further down the document.
                    string math = rest[..close].Trim();
                    if (math.Length != 0) builder.PushFormula(TypstMath.ConvertToLatex(math), null, null);
                    string after = rest[(close + 1)..].Trim();
                    if (after.Length != 0) paragraphBuf.Append(after).Append(' ');
                }
                else
                {
                    inDisplayMath = true;
                    mathBuf.Clear();
                    string openingContent = rest.Trim();
                    if (openingContent.Length != 0) mathBuf.Append(openingContent);
                }
                continue;
            }

            if (trimmed.Length == 0) { FlushParagraph(paragraphBuf, builder); continue; }

            if (trimmed.StartsWith("#table("))
            {
                FlushParagraph(paragraphBuf, builder);
                tableBuf.Clear();
                tableBuf.Append(trimmed);
                tableParen = 0; tableBracket = 0;
                foreach (char ch in trimmed) CountBrackets(ch, ref tableParen, ref tableBracket);
                if (tableParen > 0 || tableBracket > 0) inTable = true;
                else { EmitTable(tableBuf.ToString(), builder); tableBuf.Clear(); }
                continue;
            }

            if (trimmed.StartsWith("#quote["))
            {
                FlushParagraph(paragraphBuf, builder);
                string? quoted = ExtractBracketContent(trimmed, "#quote[");
                if (quoted is not null)
                {
                    builder.PushQuoteStart();
                    builder.PushParagraph(quoted, new(), null, null);
                    builder.PushQuoteEnd();
                }
                continue;
            }

            // A figure's arguments run until its parentheses balance, which is usually several
            // lines below. Consuming only the first line leaves the rest to be read as prose.
            if (trimmed.StartsWith("#figure("))
            {
                FlushParagraph(paragraphBuf, builder);
                var figureBuf = new StringBuilder(trimmed);
                int figureParen = 0;
                foreach (char ch in trimmed) { if (ch == '(') figureParen++; else if (ch == ')') figureParen--; }
                while (figureParen > 0 && lineIdx < lines.Count)
                {
                    string nextLine = lines[lineIdx].Trim();
                    lineIdx++;
                    figureBuf.Append('\n').Append(nextLine);
                    foreach (char ch in nextLine) { if (ch == '(') figureParen++; else if (ch == ')') figureParen--; }
                }

                string figureSource = figureBuf.ToString();
                int table = figureSource.IndexOf("#table", StringComparison.Ordinal) + 1;
                if (table > 0 && CallOpenAt(figureSource, table, "table") is { } open
                    && MatchingTypstParenthesis(figureSource, open) is { } close)
                    EmitTable(figureSource[table..(close + 1)], builder);

                var fm = ImageRe().Match(figureSource);
                string? imagePath = fm.Success ? fm.Groups[1].Value : null;
                string? caption = ExtractFigureCaption(figureSource);

                if (imagePath is not null)
                {
                    builder.PushUri(MarkupHelpers.Image(imagePath, caption));
                    builder.PushParagraph($"[Image: {imagePath}]", new(), null, null);
                }
                if (caption is not null) builder.PushParagraph(caption, new(), null, null);
                continue;
            }

            if (trimmed.StartsWith("#footnote["))
            {
                FlushParagraph(paragraphBuf, builder);
                string? t = ExtractBracketContent(trimmed, "#footnote[");
                if (t is not null)
                {
                    footnoteCounter++;
                    builder.PushFootnoteDefinition(t, $"fn-{footnoteCounter}", null);
                }
                continue;
            }

            if (trimmed.StartsWith("#image("))
            {
                FlushParagraph(paragraphBuf, builder);
                var m = ImageRe().Match(trimmed);
                string? path = m.Success ? m.Groups[1].Value : null;
                if (path is not null) builder.PushUri(MarkupHelpers.Image(path, null));
                string descText = path is not null ? $"[Image: {path}]" : "[Image]";
                builder.PushParagraph(descText, new(), null, null);
                continue;
            }

            if (paragraphBuf.Length != 0) paragraphBuf.Append(' ');
            paragraphBuf.Append(trimmed);
        }

        // An unterminated block still carries its content; drop the delimiter, not the formula.
        if (inDisplayMath)
        {
            string trailingMath = mathBuf.ToString().Trim();
            if (trailingMath.Length != 0) builder.PushFormula(TypstMath.ConvertToLatex(trailingMath), null, null);
        }

        if (activeList is not null) builder.EndList();
        FlushParagraph(paragraphBuf, builder);
        return builder.Build();
    }

    /// <summary>The bracketed argument of a figure's <c>caption:</c>, if it has one.</summary>
    private static string? ExtractFigureCaption(string figureSource)
    {
        int idx = figureSource.IndexOf("caption:", StringComparison.Ordinal);
        if (idx < 0) return null;
        string after = figureSource.Substring(idx + "caption:".Length);
        int start = after.IndexOf('[');
        if (start < 0) return null;

        int depth = 0;
        for (int i = start; i < after.Length; i++)
        {
            char ch = after[i];
            if (ch == '[') depth++;
            else if (ch == ']')
            {
                depth--;
                if (depth == 0) return after.Substring(start + 1, i - start - 1).Trim();
            }
        }
        return null;
    }

    private static void CountBrackets(char ch, ref int paren, ref int bracket)
    {
        switch (ch) { case '(': paren++; break; case ')': paren--; break; case '[': bracket++; break; case ']': bracket--; break; }
    }

    private static void FlushParagraph(StringBuilder buf, InternalDocumentBuilder builder)
    {
        if (buf.Length == 0) return;
        var (resolved, citationKeys) = ExtractCitations(buf.ToString().Trim());
        var (text, annotations) = ParseInlineAnnotations(resolved);
        byte[] tb = Encoding.UTF8.GetBytes(text);
        foreach (var ann in annotations)
        {
            if (ann.Kind.Which != AnnotationKind.Tag.Link) continue;
            string url = ann.Kind.Url ?? "";
            if (url.Length == 0) continue;
            string? label = null;
            if (ann.End <= (uint)tb.Length && ann.Start <= ann.End)
                label = Encoding.UTF8.GetString(tb, (int)ann.Start, (int)(ann.End - ann.Start));
            builder.PushUri(MarkupHelpers.Hyperlink(url, label));
        }
        builder.PushParagraph(text, annotations, null, null);
        // Each citation follows the paragraph that made it, so the prose keeps its marker and the
        // reference is still addressable on its own.
        foreach (string key in citationKeys) builder.PushCitation(key, key, null);
        buf.Clear();
    }

    /// <summary>
    /// Replace Typst's citation forms with a readable <c>[key]</c> marker and return the keys.
    /// </summary>
    /// <remarks>
    /// A reference is written <c>#cite(&lt;key&gt;)</c> or, far more often, <c>@key</c>. Leaving
    /// the raw form in the text puts Typst source into the prose; dropping it loses the
    /// reference. The <c>@</c> form must be preceded by the start of the text, whitespace or an
    /// opening parenthesis, so an email address is not read as a citation.
    /// </remarks>
    private static (string Text, List<string> Keys) ExtractCitations(string raw)
    {
        var keys = new List<string>();
        string afterCite = CiteRe.Replace(raw, m =>
        {
            keys.Add(m.Groups[1].Value);
            return $"[{m.Groups[1].Value}]";
        });
        string afterAt = AtCiteRe().Replace(afterCite, m =>
        {
            keys.Add(m.Groups[2].Value);
            return $"{m.Groups[1].Value}[{m.Groups[2].Value}]";
        });
        return (afterAt, keys);
    }

    private static void EmitTable(string tableStr, InternalDocumentBuilder builder)
    {
        int numCols = 0;
        var cm = ColumnsRe().Match(tableStr);
        if (cm.Success && int.TryParse(cm.Groups[1].Value, out var nc)) numCols = nc;

        var cells = new List<(string Text, int Offset)>();
        bool inBracket = false;
        int cellStart = 0;
        var cell = new StringBuilder();
        for (int i = 0; i < tableStr.Length; i++)
        {
            char ch = tableStr[i];
            if (ch == '[') { inBracket = true; cellStart = i; cell.Clear(); }
            else if (ch == ']' && inBracket) { cells.Add((cell.ToString().Trim(), cellStart)); inBracket = false; cell.Clear(); }
            else if (inBracket) cell.Append(ch);
        }
        if (cells.Count == 0) return;

        int effCols = numCols > 0 ? numCols : cells.Count;
        var header = ExplicitTableHeaderRange(tableStr);
        int headerRow = -1;
        var rows = new List<List<string>>();
        for (int i = 0; i < cells.Count; i += effCols)
        {
            var row = cells.GetRange(i, Math.Min(effCols, cells.Count - i));
            if (headerRow < 0 && header is var (from, to) && row.Count == effCols
                && row.TrueForAll(c => c.Offset >= from && c.Offset < to))
            {
                headerRow = rows.Count;
            }
            rows.Add(row.ConvertAll(c => c.Text));
        }

        // The header may be written after body cells; it is the first row all the same.
        List<string>? columns = null;
        if (headerRow >= 0)
        {
            columns = new List<string>(rows[headerRow]);
            rows.Insert(0, rows[headerRow]);
            rows.RemoveAt(headerRow + 1);
        }
        builder.PushTable(new Table
        {
            Cells = rows,
            Columns = columns,
            HasHeader = columns is not null,
            Markdown = Rendering.RenderCommon.RenderTableMarkdown(rows, columns is not null),
        }, null, null);
    }

    /// <summary>
    /// The arguments of <c>table.header(...)</c>, or of its imported <c>header(...)</c> alias, outside
    /// cell content, strings and comments; <c>null</c> when the table declares no header. Port of
    /// <c>explicit_table_header_range</c>.
    /// </summary>
    private static (int From, int To)? ExplicitTableHeaderRange(string s)
    {
        int brackets = 0;
        for (int i = 0; i < s.Length;)
        {
            Cancel.Every(i, 0xFFF);
            if (s[i] == '"') { i = SkipTypstString(s, i); continue; }
            if (brackets == 0 && SkipTypstComment(s, i) is { } next) { i = next; continue; }

            if (s[i] == '[') brackets++;
            else if (s[i] == ']') brackets = Math.Max(0, brackets - 1);
            else if (brackets == 0 && (CallOpenAt(s, i, "table.header") ?? CallOpenAt(s, i, "header")) is { } open)
                return MatchingTypstParenthesis(s, open) is { } close ? (open + 1, close) : null;
            i++;
        }
        return null;
    }

    /// <summary>The index after the string literal that opens at <paramref name="open"/>.</summary>
    private static int SkipTypstString(string s, int open)
    {
        int i = open + 1;
        while (i < s.Length && s[i] != '"') i += s[i] == '\\' ? 2 : 1;
        return Math.Min(i + 1, s.Length);
    }

    /// <summary>The index after a line comment or a nested block comment at <paramref name="i"/>, or
    /// <c>null</c> when none starts there.</summary>
    private static int? SkipTypstComment(string s, int i)
    {
        if (string.CompareOrdinal(s, i, "//", 0, 2) == 0)
        {
            int newline = s.IndexOf('\n', i);
            return newline < 0 ? s.Length : newline + 1;
        }
        if (string.CompareOrdinal(s, i, "/*", 0, 2) != 0) return null;

        int depth = 1;
        i += 2;
        while (i < s.Length && depth > 0)
        {
            if (string.CompareOrdinal(s, i, "/*", 0, 2) == 0) { depth++; i += 2; }
            else if (string.CompareOrdinal(s, i, "*/", 0, 2) == 0) { depth--; i += 2; }
            else i++;
        }
        return i;
    }

    /// <summary>The opening parenthesis of a call to <paramref name="name"/> at <paramref name="i"/>.</summary>
    private static int? CallOpenAt(string s, int i, string name)
    {
        if (string.CompareOrdinal(s, i, name, 0, name.Length) != 0 || (i > 0 && IsTypstIdentifierChar(s[i - 1]))) return null;

        int next = i + name.Length;
        while (next < s.Length && char.IsWhiteSpace(s[next])) next++;
        return next < s.Length && s[next] == '(' ? next : null;
    }

    private static int? MatchingTypstParenthesis(string s, int open)
    {
        int parentheses = 1, brackets = 0;
        for (int i = open + 1; i < s.Length;)
        {
            Cancel.Every(i, 0xFFF);
            if (s[i] == '"') { i = SkipTypstString(s, i); continue; }
            if (SkipTypstComment(s, i) is { } next) { i = next; continue; }

            if (s[i] == '[') brackets++;
            else if (s[i] == ']') brackets = Math.Max(0, brackets - 1);
            else if (brackets == 0 && s[i] == '(') parentheses++;
            else if (brackets == 0 && s[i] == ')' && --parentheses == 0) return i;
            i++;
        }
        return null;
    }

    private static bool IsTypstIdentifierChar(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' || c > '\x7F';

    // ── inline annotations ──────────────────────────────────────────────────

    /// <summary>Text without its markers, with annotations for <c>*bold*</c>, <c>_italic_</c>, code and links.</summary>
    private static (string, List<TextAnnotation>) ParseInlineAnnotations(string raw)
    {
        var output = new Utf8Buf();
        var anns = new List<TextAnnotation>();
        MarkupHelpers.ForwardSearch stars = new(raw, "*"), underscores = new(raw, "_"), ticks = new(raw, "`"),
            urls = new(raw, "\")["), brackets = new(raw, "]");
        const string link = "#link(\"";
        int i = 0;

        void Emit(string text, AnnotationKind kind)
        {
            uint start = output.Len;
            output.Append(text);
            if (output.Len > start) anns.Add(MarkupHelpers.Annotation(start, output.Len, kind));
        }

        while (i < raw.Length)
        {
            Cancel.Every(i, 0xFFFF);
            char c = raw[i];
            if (c == '#' && string.CompareOrdinal(raw, i, link, 0, link.Length) == 0
                && urls.At(i + link.Length) is var urlEnd and >= 0 && raw.IndexOf('"', i + link.Length) == urlEnd
                && brackets.At(urlEnd + 3) is var labelEnd and >= 0)
            {
                Emit(raw[(urlEnd + 3)..labelEnd], MarkupHelpers.Link(raw[(i + link.Length)..urlEnd], null));
                i = labelEnd + 1;
                continue;
            }
            if (c == '\\' && ParseEscape(raw, i) is var (escaped, length))
            {
                output.Append(escaped);
                i += length;
                continue;
            }
            var (closers, kind) = c switch
            {
                '*' => (stars, MarkupHelpers.Bold),
                '_' => (underscores, MarkupHelpers.Italic),
                '`' => (ticks, MarkupHelpers.Code),
                _ => (null, default(AnnotationKind)!),
            };
            if (closers?.At(i + 1) is { } close and >= 0)
            {
                Emit(raw[(i + 1)..close], kind);
                i = close + 1;
                continue;
            }
            int size = char.IsHighSurrogate(c) && i + 1 < raw.Length ? 2 : 1;
            output.Append(raw.Substring(i, size));
            i += size;
        }
        return (output.ToString(), anns);
    }

    /// <summary>
    /// What an escape stands for and its length: a backslash and an ASCII punctuation character, or <c>\u{...}</c>
    /// with a hexadecimal code point.
    /// </summary>
    private static (string Text, int Length)? ParseEscape(string s, int at)
    {
        if (at + 1 >= s.Length) return null;
        if (string.CompareOrdinal(s, at + 1, "u{", 0, 2) == 0)
        {
            int end = at + 3;
            while (end < s.Length && end < at + 11 && char.IsAsciiHexDigit(s[end])) end++;
            return end > at + 3 && end < s.Length && s[end] == '}'
                && Rune.TryCreate(Convert.ToUInt32(s[(at + 3)..end], 16), out var rune)
                ? (rune.ToString(), end + 1 - at) : null;
        }
        return char.IsAscii(s[at + 1]) && (char.IsPunctuation(s[at + 1]) || char.IsSymbol(s[at + 1])) ? (s.Substring(at + 1, 1), 2) : null;
    }

    private static string? ExtractBracketContent(string s, string prefix)
    {
        if (!s.StartsWith(prefix, StringComparison.Ordinal)) return null;
        string after = s.Substring(prefix.Length);
        int end = after.IndexOf(']');
        if (end < 0) return null;
        return after.Substring(0, end);
    }
}
