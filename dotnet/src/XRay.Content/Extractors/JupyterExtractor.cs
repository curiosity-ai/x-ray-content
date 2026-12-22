using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using XRay.Content.Internal;
using XRay.Content.Core;
using XRay.Content.Internal.Markup;
using XRay.Content.Internal.MathMarkup;
using XRay.Content.Types;

namespace XRay.Content.Extractors;

/// <summary>
/// Jupyter Notebook (.ipynb) extractor. Ported from Rust `extractors/jupyter.rs`. Markdown cells
/// become headings/paragraphs, code cells become code blocks with their outputs after them. Output images and
/// attachments keep their bytes, like every image embedded in a document.
/// </summary>
public sealed class JupyterExtractor : IExtractor
{
    public IEnumerable<string> SupportedMimeTypes => new[] { "application/x-ipynb+json" };
    public int Priority => 50;

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        // Upstream's one-line growth guard: the input's own size is charged against
        // `max_content_size` before parsing, so a document too large to render is refused
        // rather than rendered and then found to be too large.
        var budget = SecurityBudget.FromConfig(config);
        budget.AccountText(content.Length);
        var node = JsonNode.Parse(SourceText.Decode(content).Text) ?? throw new JsonException("invalid notebook");
        return Render(node as JsonObject ?? new JsonObject(), mimeType, config, budget);
    }

    /// <summary>
    /// A Markdown file that <see cref="MystMarkdown.ParseNotebook"/> read as a notebook. Its front matter is the
    /// document's metadata, beside what a notebook reports.
    /// </summary>
    internal static InternalDocument RenderTextNotebook(JsonObject notebook, string mimeType, ExtractionConfig config, SecurityBudget budget)
    {
        var all = (JsonObject)notebook["metadata"]!;
        var kept = new JsonObject();
        foreach (var key in new[] { "kernelspec", "language_info" })
            if (all[key] is { } value) kept[key] = value.DeepClone();
        notebook["metadata"] = kept;
        var doc = Render(notebook, mimeType, config, budget);
        foreach (var (key, value) in all) doc.Metadata.Additional[key] = JsonSerializer.SerializeToElement(value, Json.Options);
        return doc;
    }

    private static InternalDocument Render(JsonObject notebook, string mimeType, ExtractionConfig config, SecurityBudget budget)
    {
        // Plain output takes an output's text/plain repr and nothing else. The richer representations are markup, and
        // rendering them into a plain document would put HTML tags in it.
        bool plain = config.OutputFormat.Which is OutputFormat.Kind.Plain or OutputFormat.Kind.Structured;
        foreach (var cell in notebook["cells"] as JsonArray ?? [])
        {
            budget.Step();
            if (cell is not JsonObject c) continue;
            if (config.ApplyNotebookCellTags) ApplyVisibilityTags(c);
            if (Text(c["cell_type"]) == "markdown" && ExtractSource(c["source"]) is { Length: > 0 } source)
                c["source"] = MystMarkdown.Preprocess(ResolveSavedExpressions(c, source, plain, budget), budget);
        }

        var additional = new Dictionary<string, JsonNode?>();
        string? languageName = null;

        var nbMeta = notebook["metadata"] as JsonObject;
        if (nbMeta is not null)
        {
            if (nbMeta.TryGetPropertyValue("kernelspec", out var ks) && ks is not null)
                additional["kernelspec"] = ks.DeepClone();
            if (nbMeta.TryGetPropertyValue("language_info", out var li) && li is not null)
            {
                additional["language_info"] = li.DeepClone();
                if (li is JsonObject lio)
                {
                    if (lio.TryGetPropertyValue("name", out var n) && n is not null) { additional["language_name"] = n.DeepClone(); languageName = (n as JsonValue)?.ToString(); }
                    if (lio.TryGetPropertyValue("version", out var v) && v is not null) additional["language_version"] = v.DeepClone();
                    if (lio.TryGetPropertyValue("mimetype", out var mt) && mt is not null) additional["language_mimetype"] = mt.DeepClone();
                }
            }
        }
        if (notebook.TryGetPropertyValue("nbformat", out var nf) && nf is not null) additional["nbformat"] = nf.DeepClone();
        if (notebook.TryGetPropertyValue("nbformat_minor", out var nfm) && nfm is not null) additional["nbformat_minor"] = nfm.DeepClone();

        var cells = notebook["cells"] as JsonArray;
        if (cells is not null)
        {
            additional["cell_count"] = JsonValue.Create(cells.Count);
            var cellsMeta = new JsonArray();
            for (int idx = 0; idx < cells.Count; idx++)
            {
                var cell = cells[idx] as JsonObject;
                string cellType = (cell?["cell_type"] as JsonValue)?.ToString() ?? "unknown";
                var entry = new JsonObject { ["index"] = idx, ["cell_type"] = cellType };
                // Whatever the cell carries of these, whatever its type — a markdown cell has an
                // id too, and reporting it only for code cells lost it for most of a notebook.
                foreach (var key in new[] { "id", "execution_count" })
                    if (cell is not null && cell.TryGetPropertyValue(key, out var value))
                        entry[key] = value?.DeepClone();
                var tags = (cell?["metadata"] as JsonObject)?["tags"] as JsonArray;
                if (tags is not null && tags.Count > 0)
                    entry["tags"] = tags.DeepClone();
                if ((cell?["metadata"] as JsonObject)?["user_expressions"] is JsonArray { Count: > 0 } expressions)
                    entry["user_expressions"] = expressions.DeepClone();
                if (CellLanguage(cell) is { } language) entry["language"] = language;
                if (cell?["outputs"] as JsonArray is { Count: > 0 } cellOutputs)
                {
                    var outputsMeta = new JsonArray();
                    for (int oi = 0; oi < cellOutputs.Count; oi++)
                        outputsMeta.Add(OutputMetadata(cellOutputs[oi] as JsonObject, oi));
                    entry["outputs"] = outputsMeta;
                }
                cellsMeta.Add(entry);
            }
            additional["cells"] = cellsMeta;
        }

        var doc = BuildInternalDocument(notebook, plain, config, budget);
        doc.MimeType = mimeType;
        doc.Metadata = new Metadata { Language = languageName };
        foreach (var (k, v) in additional)
            doc.Metadata.Additional[k] = JsonSerializer.SerializeToElement(v, Json.Options);
        return doc;
    }

    private static InternalDocument BuildInternalDocument(JsonObject notebook, bool plain, ExtractionConfig config, SecurityBudget budget)
    {
        var builder = new InternalDocumentBuilder("jupyter");
        var cells = notebook["cells"] as JsonArray;
        if (cells is null) return builder.Build();

        string? kernelLang =
            (((notebook["metadata"] as JsonObject)?["kernelspec"] as JsonObject)?["language"] as JsonValue)?.ToString()
            ?? (((notebook["metadata"] as JsonObject)?["language_info"] as JsonObject)?["name"] as JsonValue)?.ToString();

        bool withSource = config.JupyterCellRendering != JupyterCellRendering.Outputs;
        bool withOutputs = config.JupyterCellRendering != JupyterCellRendering.Source;
        for (int cellIndex = 0; cellIndex < cells.Count; cellIndex++)
        {
            budget.Step();
            if (cells[cellIndex] is not JsonObject cell) continue;
            var images = new CellImages(cellIndex, builder, budget);
            string cellType = (cell["cell_type"] as JsonValue)?.ToString() ?? "unknown";
            string sourceText = ExtractSource(cell["source"]);
            string trimmed = sourceText.Trim();

            // A cell's id, tags and execution count are metadata: they are recorded on the
            // element and in the document's metadata, and are not content. Emitting them as
            // paragraphs put `[cell_id: 0ad1fbe7-…]` into the extracted text of every notebook.
            var tags = (cell["metadata"] as JsonObject)?["tags"] as JsonArray;

            // A cell is only empty if it has nothing else to contribute either: a code cell's
            // source may have been stripped while its saved outputs still carry real content.
            var cellOutputs = cell["outputs"] as JsonArray;
            bool hasOutputs = cellType == "code" && cellOutputs is { Count: > 0 };
            bool hasAttachments = cell["attachments"] is JsonObject att && att.Count > 0;
            if (trimmed.Length == 0 && !hasOutputs && !hasAttachments) continue;

            switch (cellType)
            {
                case "markdown":
                {
                    // Parsed by the markdown parser proper, not an ad-hoc line scan: a cell is
                    // markdown, so it gets the same treatment a .md file would — smart
                    // punctuation, emphasis, lists and all.
                    budget.AccountText(trimmed.Length);
                    var cellDocument = MarkdownExtractor.BuildInternalDocument(Internal.Commonmark.MarkdownParser.Parse(trimmed), null);
                    AttachImages(cellDocument, images.Attachments(cell["attachments"] as JsonObject));
                    builder.AppendDocument(cellDocument);
                    break;
                }
                case "code":
                {
                    // A code cell with no source contributes only its outputs. An empty code
                    // element for it leaves a blank block between the cell before it and that
                    // output. The outputs still belong to the document, so this guards the code
                    // element alone rather than the whole cell.
                    if (withSource && trimmed.Length != 0)
                    {
                        budget.AccountText(trimmed.Length);
                        string? language = CellLanguage(cell) ?? kernelLang;
                        uint idx = builder.PushCode(trimmed, language, null, null);
                        var attrs = new Dictionary<string, string>();
                        if (language is not null) attrs["language"] = language;
                        if (cell.TryGetPropertyValue("execution_count", out var ec))
                        {
                            if (ec is JsonValue ecv && ecv.GetValueKind() == JsonValueKind.Number) attrs["execution_count"] = ecv.ToJsonString();
                            else if (ec is null || ec.GetValueKind() == JsonValueKind.Null) attrs["execution_count"] = "null";
                        }
                        if (tags is not null && tags.Count > 0)
                        {
                            var tagStrs = tags.Select(t => (t as JsonValue)?.ToString()).Where(s => s is not null).Select(s => s!).ToList();
                            attrs["tags"] = string.Join(",", tagStrs);
                        }
                        if (attrs.Count > 0) builder.SetAttributes(idx, attrs);
                    }

                    // Each output contributes the richest representation it carries.
                    var outputs = cell["outputs"] as JsonArray;
                    if (outputs is not null && withOutputs)
                    {
                        foreach (var outNode in outputs)
                        {
                            budget.Step();
                            if (outNode is JsonObject output) PushOutputElement(builder, output, plain, budget);
                        }
                        foreach (var outNode in outputs)
                            foreach (var image in images.Output(outNode as JsonObject))
                                builder.PushImage(image.Description, image, image.PageNumber, null);
                    }
                    break;
                }
                default:
                    if (trimmed.Length != 0) builder.PushParagraph(trimmed, new(), null, null);
                    if (cellType == "raw") images.Attachments(cell["attachments"] as JsonObject);
                    break;
            }
        }

        var doc = builder.Build();
        for (int i = 0; i < doc.Images.Count; i++) doc.Images[i].ImageIndex = (uint)i;
        return doc;
    }

    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    private static string? CellLanguage(JsonObject? cell) => Text((cell?["metadata"] as JsonObject)?["language"]);

    /// <summary>
    /// What a cell's tags hide, as Jupyter Book and MyST-NB read them (<c>hide-input</c>, <c>remove-cell</c>, ...).
    /// </summary>
    private static void ApplyVisibilityTags(JsonObject cell)
    {
        bool hideInput = false, hideOutput = false;
        foreach (var tag in (cell["metadata"] as JsonObject)?["tags"] as JsonArray ?? [])
        {
            switch (Text(tag)?.Replace('_', '-'))
            {
                case "remove-cell" or "hide-cell": hideInput = hideOutput = true; break;
                case "remove-input" or "hide-input": hideInput = true; break;
                case "remove-output" or "hide-output": hideOutput = true; break;
            }
        }
        if (!hideInput && !hideOutput) return;

        if (hideInput)
        {
            cell["source"] = new JsonArray();
            cell.Remove("attachments");
        }
        if (hideOutput) cell["outputs"] = new JsonArray();

        // The saved values of a hidden cell are hidden with it.
        if ((cell["metadata"] as JsonObject)?["user_expressions"] is not JsonArray expressions) return;
        for (int i = 0; i < expressions.Count; i++)
        {
            var redacted = new JsonObject();
            var expression = expressions[i] as JsonObject;
            if (!hideInput && expression?["expression"] is { } name) redacted["expression"] = name.DeepClone();
            if ((expression?["result"] as JsonObject)?["status"] is { } status) redacted["result"] = new JsonObject { ["status"] = status.DeepClone() };
            expressions[i] = redacted;
        }
    }

    /// <summary>Replaces <c>{eval}`name`</c> by the value the notebook saved for that expression.</summary>
    private static string ResolveSavedExpressions(JsonObject cell, string source, bool plain, SecurityBudget budget)
    {
        const string prefix = "{eval}`";
        if (!source.Contains(prefix, StringComparison.Ordinal)
            || (cell["metadata"] as JsonObject)?["user_expressions"] is not JsonArray expressions) return source;

        var saved = new Dictionary<string, string>();
        foreach (var node in expressions)
            if (node is JsonObject expression && Text(expression["expression"]) is { } name
                && SavedValue(expression["result"] as JsonObject, plain) is { Length: > 0 } value) saved[name] = value;

        var output = new StringBuilder(source.Length);
        int at = 0;
        while (source.IndexOf(prefix, at, StringComparison.Ordinal) is >= 0 and var start
            && source.IndexOf('`', start + prefix.Length) is >= 0 and var end)
        {
            output.Append(source, at, start - at);
            string text = saved.GetValueOrDefault(source[(start + prefix.Length)..end]) ?? source[start..(end + 1)];
            budget.AccountText(text.Length);
            output.Append(text);
            at = end + 1;
        }
        return output.Append(source, at, source.Length - at).ToString();
    }

    private static string? SavedValue(JsonObject? result, bool plain)
    {
        if (Text(result?["status"]) is not (null or "ok") || result?["data"] is not JsonObject data) return null;
        if (!plain)
            foreach (var mime in new[] { "text/markdown", "text/latex" })
                if (ExtractSource(data[mime]) is { Length: > 0 } text) return text;
        return TerminalText.Render(ExtractSource(data["text/plain"]));
    }

    /// <summary>
    /// Puts a Markdown cell's attachments where its text refers to them (<c>![x](attachment:name)</c>), and the rest after it.
    /// </summary>
    private static void AttachImages(InternalDocument doc, List<(string Name, ExtractedImage Image)> attachments)
    {
        if (attachments.Count == 0) return;
        var labels = new Dictionary<string, string?>();
        foreach (var uri in doc.Uris)
            if (uri.Kind == UriKind.Image) labels.TryAdd(uri.Url, uri.Label);
        var paragraphs = new Dictionary<string, InternalElement>();
        foreach (var element in doc.Elements)
            if (element.Kind.Tag == ElementKindTag.Paragraph) paragraphs.TryAdd(element.Text, element);

        foreach (var (name, image) in attachments)
        {
            string url = "attachment:" + name;
            uint index = doc.PushImage(image);
            if (labels.TryGetValue(url, out var label)
                && paragraphs.Remove(label is null ? $"[Image: {url}]" : $"[Image: {label} ({url})]", out var placeholder))
            {
                placeholder.Kind = ElementKind.Image(index);
                placeholder.Text = image.Description!;
            }
            else doc.PushElement(InternalElement.TextElement(ElementKind.Image(index), image.Description!, 0));
        }
    }

    /// <summary>The images one cell carries, in its outputs and as attachments.</summary>
    private sealed class CellImages(int cell, InternalDocumentBuilder builder, SecurityBudget budget)
    {
        private static readonly string[] Types = ["image/png", "image/jpeg", "image/gif", "image/webp", "image/svg+xml"];

        public List<(string Name, ExtractedImage Image)> Attachments(JsonObject? attachments)
        {
            var images = new List<(string, ExtractedImage)>();
            foreach (var (name, value) in attachments ?? [])
            {
                budget.Step();
                if (value is not JsonObject byType) continue;
                string? type = Types.FirstOrDefault(byType.ContainsKey);
                if (type is null) Warn(name, "has no supported image MIME type");
                else if (Decode(ExtractSource(byType[type])) is { } data) images.Add((name, Image(type, data, $"attachment: {name}")));
                else Warn(name, "could not be base64-decoded");
            }
            return images;
        }

        public IEnumerable<ExtractedImage> Output(JsonObject? output)
        {
            if (Text(output?["output_type"]) is not ("execute_result" or "display_data" or "update_display_data")
                || output!["data"] is not JsonObject byType) yield break;
            foreach (string type in Types)
            {
                string source = ExtractSource(byType[type]);
                if (source.Length == 0) continue;
                // An SVG output is stored as its markup.
                var data = type == "image/svg+xml" ? Encoding.UTF8.GetBytes(source) : Decode(source);
                if (data is not null) yield return Image(type, data, "output");
            }
        }

        private byte[]? Decode(string base64)
        {
            budget.AccountText(base64.Length / 4 * 3);
            try { return Base64Text.Decode(base64); }
            catch (FormatException) { return null; }
        }

        private ExtractedImage Image(string type, byte[] data, string what) => new()
        {
            Data = data,
            Format = type == "image/svg+xml" ? "svg" : type["image/".Length..],
            PageNumber = (uint)cell + 1,
            Description = $"Notebook cell {cell} {what}",
        };

        private void Warn(string name, string problem) => builder.AddWarning(new ProcessingWarning
        {
            Source = "jupyter",
            Message = $"Cell {cell} attachment '{name}' {problem}; skipped",
        });
    }

    /// <summary>What an output records about itself, as distinct from the text it carries.</summary>
    private static JsonObject OutputMetadata(JsonObject? output, int index)
    {
        var entry = new JsonObject { ["index"] = index };
        if (output is null) return entry;

        if (output.TryGetPropertyValue("output_type", out var outputType))
            entry["output_type"] = outputType?.DeepClone();
        foreach (var key in new[] { "name", "execution_count", "ename", "evalue" })
            if (output.TryGetPropertyValue(key, out var value))
                entry[key] = value?.DeepClone();
        if (output["data"] as JsonObject is JsonObject data)
        {
            var mimeTypes = new JsonArray();
            foreach (var mime in data.Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal))
                mimeTypes.Add(mime);
            entry["mime_types"] = mimeTypes;
        }
        return entry;
    }

    private static string ExtractSource(JsonNode? source)
    {
        if (source is JsonValue v && v.TryGetValue(out string? s)) return s ?? "";
        if (source is JsonArray arr)
        {
            var sb = new StringBuilder();
            foreach (var item in arr) if (item is JsonValue iv && iv.TryGetValue(out string? str)) sb.Append(str);
            return sb.ToString();
        }
        return "";
    }

    /// <summary>
    /// Emit one output as whichever of its representations says the most.
    /// </summary>
    /// <remarks>
    /// An output ships the same result under several MIME types, and the text/plain one is often
    /// a placeholder for an object — "&lt;IPython.core.display.HTML object&gt;" — where the
    /// text/html one is the output as its author meant it to be seen.
    /// </remarks>
    private static void PushOutputElement(InternalDocumentBuilder builder, JsonObject output, bool plain, SecurityBudget budget)
    {
        string outputType = (output["output_type"] as JsonValue)?.ToString() ?? "";
        switch (outputType)
        {
            case "stream":
            {
                string text = TerminalText.Render(ExtractSource(output["text"])).Trim();
                if (text.Length != 0) builder.PushParagraph(text, new(), null, null);
                break;
            }
            case "execute_result":
            case "display_data":
            case "update_display_data":
            {
                if (output["data"] is not JsonObject data) break;
                if (!plain)
                {
                    // A tool that ships `text/latex` has already decided the output is math, and
                    // the LaTeX states the equation exactly — nothing richer can be recovered
                    // from the HTML or the repr of the same result. `text/latex` arrives
                    // delimited; the formula element holds bare LaTeX and the renderers put the
                    // delimiters back.
                    if (data.TryGetPropertyValue("text/latex", out var latex))
                    {
                        string text = ExtractSource(latex);
                        if (text.Trim().Length != 0)
                        {
                            string bare = MathMl.StripMathDelimiters(text);
                            if (bare.Length != 0) { builder.PushFormula(bare, null, null); break; }
                        }
                    }
                    if (data.TryGetPropertyValue("text/html", out var html))
                    {
                        string text = ExtractSource(html).Trim();
                        if (text.Length != 0) { builder.PushRawBlock("html", text, null); break; }
                    }
                    if (data.TryGetPropertyValue("text/markdown", out var md))
                    {
                        string text = ExtractSource(md).Trim();
                        if (text.Length != 0) { builder.PushParagraph(text, new(), null, null); break; }
                    }
                }
                if (data.TryGetPropertyValue("text/plain", out var p))
                {
                    string text = TerminalText.Render(ExtractSource(p)).Trim();
                    if (text.Length != 0) builder.PushParagraph(text, new(), null, null);
                }
                break;
            }
            case "error":
            {
                string text = ErrorText(output, budget).Trim();
                if (text.Length != 0) builder.PushParagraph(text, new(), null, null);
                break;
            }
        }
    }

    /// <summary>The traceback is the useful part of an error and belongs with it.</summary>
    private static string ErrorText(JsonObject output, SecurityBudget budget)
    {
        var text = new StringBuilder($"Error ({Text(output["ename"]) ?? "Unknown"}): {TerminalText.Render(Text(output["evalue"]) ?? "")}");
        if (output["traceback"] is JsonArray traceback)
        {
            text.Append("\nTraceback:");
            foreach (var line in traceback)
            {
                budget.Step();
                if (Text(line) is { } s) text.Append('\n').Append(TerminalText.Render(s));
            }
        }
        return text.ToString();
    }
}
