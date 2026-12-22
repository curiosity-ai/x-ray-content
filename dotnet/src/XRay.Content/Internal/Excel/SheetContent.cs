using System.Text;
using XRay.Content.Core;
using XRay.Content.Internal.Ooxml;
using XRay.Content.Internal.Tables;
using XRay.Content.Types;

namespace XRay.Content.Internal.Excel;

/// <summary>A link on a cell or a shape. An internal one points at a place in the workbook.</summary>
internal sealed record SheetLink(string Url, string? Label, string? Cell, bool Internal);

/// <summary>A note, comment or reply on a cell.</summary>
internal sealed record SheetComment(string Cell, string? Author, string Text)
{
    /// <summary>
    /// A note as Excel stores one. A new note opens with its author's name, which the author field
    /// repeats, so it is taken off the text.
    /// </summary>
    public static SheetComment Note(string cell, string? author, string text)
    {
        author = string.IsNullOrWhiteSpace(author) ? null : author.Trim();
        if (author is not null && text.StartsWith(author + ":", StringComparison.Ordinal)
            && text.Length > author.Length + 1)
            text = text[(author.Length + 1)..].TrimStart();
        return new SheetComment(cell, author, text);
    }
}

/// <summary>One data series of a chart, with the values the chart itself stores.</summary>
internal sealed class ChartSeries
{
    public string Name = "";
    public SortedDictionary<long, string> Categories = new();
    public SortedDictionary<long, string> Values = new();

    /// <summary>
    /// Whether the stored values are nowhere else in the workbook. The usual series is a cached
    /// copy of cells, which are extracted as cells.
    /// </summary>
    public bool OnlyInChart;
}

/// <summary>The words of a chart, and its numbers where no cell holds them.</summary>
internal sealed class SheetChart
{
    public string Title = "";
    public List<string> AxisTitles = new();
    public List<string> Labels = new();
    public List<ChartSeries> Series = new();

    /// <summary>The chart's text as one paragraph, or null when it has none.</summary>
    public string? Describe()
    {
        var lines = new List<string>();
        if (Title.Length > 0) lines.Add("Chart: " + Title);
        var axes = AxisTitles.Where(a => a.Length > 0).Distinct().ToList();
        if (axes.Count > 0) lines.Add("Axes: " + string.Join("; ", axes));
        var names = Series.Select(s => s.Name).Where(n => n.Length > 0).Distinct().ToList();
        if (names.Count > 0) lines.Add("Series: " + string.Join("; ", names));
        if (Labels.Count > 0) lines.Add("Labels: " + string.Join("; ", Labels));
        if (lines.Count == 0) return null;
        if (Title.Length == 0) lines.Insert(0, "Chart");
        return string.Join("\n", lines);
    }

    /// <summary>The data no cell holds, one column per series; null when there is none.</summary>
    public List<List<string>>? DataTable()
    {
        var own = Series.Where(s => s.OnlyInChart && s.Values.Count > 0).ToList();
        if (own.Count == 0) return null;

        var points = new SortedSet<long>();
        var categories = new Dictionary<long, string>();
        foreach (var series in own)
        {
            points.UnionWith(series.Values.Keys);
            foreach (var (at, text) in series.Categories) categories.TryAdd(at, text);
        }
        // Rows times series is what the table costs, and neither factor is bounded by the size of
        // the part on its own: a thousand one-point series at a thousand places is a million cells.
        const long MaxCells = 100_000;
        int columns = (int)Math.Min(own.Count, 256);
        if (columns < own.Count) NoteCut();

        var table = new List<List<string>> { new() { "" } };
        for (int c = 0; c < columns; c++) table[0].Add(own[c].Name);
        foreach (long at in points)
        {
            if ((long)table.Count * columns > MaxCells) { NoteCut(); break; }
            var row = new List<string>(columns + 1) { categories.GetValueOrDefault(at, "") };
            for (int c = 0; c < columns; c++) row.Add(own[c].Values.GetValueOrDefault(at, ""));
            table.Add(row);
        }
        return table;

        static void NoteCut() =>
            LimitWarnings.Note("max_chart_cells", "excel",
                $"The data of a chart was cut at {LimitWarnings.Number(MaxCells)} values or 256 series.");
    }
}

/// <summary>What a sheet carries besides its cells.</summary>
internal sealed class SheetExtras
{
    public List<SheetLink> Links { get; } = new();
    public List<SheetComment> Comments { get; } = new();

    /// <summary>Text boxes, shapes and diagrams, one entry each, in drawing order.</summary>
    public List<string> Shapes { get; } = new();
    public List<SheetChart> Charts { get; } = new();

    /// <summary>Whether the sheet shows anything that is not a cell.</summary>
    public bool HasText =>
        Shapes.Count > 0 || Comments.Count > 0 || Charts.Any(c => c.Describe() is not null || c.DataTable() is not null);

    /// <summary>Take out the comments and links of cells that <paramref name="visibility"/> hides.</summary>
    public void RemoveHidden(SheetVisibility visibility)
    {
        bool Hides(string? cell) =>
            cell is not null && CellReference.TryParse(cell, out int row, out int col) && visibility.Hides(row, col);
        Comments.RemoveAll(c => Hides(c.Cell));
        Links.RemoveAll(l => Hides(l.Cell));
    }
}

/// <summary>
/// Turns the sheets any spreadsheet reader produced into a document: a heading and a table per
/// sheet, then the text of its shapes and charts, its comments, and its links as URIs.
/// </summary>
/// <remarks>
/// <para>
/// The heading and table are upstream's (<c>ExcelExtractor::build_internal_document</c> in
/// <c>extractors/excel.rs</c>). The rest is this library's:
/// upstream puts hyperlinks and comments into a metadata string and does not read drawings, which
/// leaves a note, a text box or a chart title out of the extracted text altogether.
/// </para>
/// <para>
/// Comments use the kind DOCX comments use, a <see cref="ElementKind.CommentDefinition"/> in the
/// footnote layer, so every renderer lists them after the body and a consumer can tell a remark
/// from cell content. Each one names its cell, there being no mark in the grid that could.
/// </para>
/// </remarks>
internal static class SheetDocument
{
    public static InternalDocument Build(ExcelWorkbook workbook, OutputFormat format, SecurityBudget budget)
    {
        var sheets = workbook.Sheets;
        bool plain = format.Which == OutputFormat.Kind.Plain;
        var builder = new InternalDocumentBuilder("excel");
        var pages = new List<PageContent>(sheets.Count);
        var comments = new List<(string Text, uint Page)>();

        for (int i = 0; i < sheets.Count; i++)
        {
            Cancel.ThrowIfRequested();
            var sheet = sheets[i];
            uint page = (uint)(i + 1);
            bool named = sheet.Name.Length > 0;
            var extras = sheet.Extras;
            bool hasTable = sheet.TableCells is { Count: > 0 };

            string mark = sheet.Hidden ? " (hidden)" : "";

            if (named && (hasTable || extras.HasText)) builder.PushHeading(2, sheet.Name + mark, page, null);

            var content = new StringBuilder();
            if (named) content.Append("## ").Append(EscapeSheetName(sheet.Name)).Append(mark).Append("\n\n");
            var tables = new List<Table>();

            if (hasTable)
            {
                var cells = sheet.TableCells!;
                // The page shares the document's table, as the pages of every other format do; a
                // second copy of a million cells is only memory.
                tables.Add(PushTable(builder, cells, page, sheet.FirstRowIsHeader));
                // The plain text of a page is rendered with the document's.
                if (!plain) XlsxReader.AppendMarkdownTable(content, cells);
            }

            foreach (string shape in extras.Shapes)
            {
                if (!budget.TryFit(shape, out string kept)) break;
                builder.PushParagraph(kept, new(), page, null);
                AppendBlock(content, kept);
            }
            foreach (var chart in extras.Charts)
            {
                Cancel.ThrowIfRequested();
                if (budget.Stopped) break;
                if (chart.Describe() is { } described && budget.TryFit(described, out string words))
                {
                    builder.PushParagraph(words, new(), page, null);
                    AppendBlock(content, words);
                }
                if (chart.DataTable() is not { } data) continue;
                data = budget.Cells.Fit(data, $"a chart on sheet \"{sheet.Name}\"");
                if (data.Count == 0) continue;
                var table = PushTable(builder, data, page);
                AppendBlock(content, table.Markdown);
                tables.Add(table);
            }
            foreach (var comment in extras.Comments)
            {
                string where = named ? $"{sheet.Name}!{comment.Cell}" : comment.Cell;
                string text = comment.Author is { Length: > 0 } author
                    ? $"{where} ({author}): {comment.Text}"
                    : $"{where}: {comment.Text}";
                if (!budget.TryFit(text, out text)) break;
                comments.Add((text, page));
                AppendBlock(content, text);
            }
            foreach (var link in extras.Links)
            {
                builder.PushUri(new ExtractedUri
                {
                    Url = link.Url,
                    Label = string.IsNullOrWhiteSpace(link.Label) ? null : link.Label.Trim(),
                    Page = page,
                    Kind = link.Internal ? UriKind.Anchor
                        : link.Url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ? UriKind.Email
                        : UriKind.Hyperlink,
                });
            }

            pages.Add(new PageContent
            {
                PageNumber = page,
                // Left empty, a plain page is rendered from its elements, and a sheet without any
                // still has its name.
                Content = !plain ? content.ToString() : hasTable || extras.HasText ? "" : sheet.Name + mark,
                Tables = tables,
                // A sheet the cell limit kept out is not blank; the warning says where it went.
                IsBlank = !hasTable && !extras.HasText && !sheet.LeftOut,
                SheetName = named ? sheet.Name : null,
            });
        }

        for (int i = 0; i < comments.Count; i++)
        {
            uint at = builder.PushCommentDefinition(comments[i].Text, $"cmt{i + 1}", comments[i].Page);
            builder.SetLayer(at, ContentLayer.Footnote);
        }

        var doc = builder.Build();
        doc.PrebuiltPages = pages;
        doc.RenderPrebuiltPages = true;
        doc.ProcessingWarnings.AddRange(workbook.Warnings);
        doc.ProcessingWarnings.AddRange(ExternalFormulaWarnings(workbook));
        budget.Cells.Report(doc.ProcessingWarnings, "excel");
        return doc;
    }

    /// <summary>Name the cells that show a formula reaching outside the workbook, which is what one without
    /// a saved result looks like. Rust: <c>scan_for_dde_warnings</c>.</summary>
    private static IEnumerable<ProcessingWarning> ExternalFormulaWarnings(ExcelWorkbook workbook)
    {
        const int MaxWarnings = 100;
        return workbook.Sheets
            .Where(sheet => sheet.TableCells is not null)
            .SelectMany(sheet => sheet.TableCells!.SelectMany((row, r) => row
                .Select((cell, c) => (Kind: ExternalFormulaKind(cell), Column: c))
                .Where(cell => cell.Kind is not null)
                .Select(cell => new ProcessingWarning
                {
                    Source = "excel_dde_scan",
                    Message = $"Cell [{sheet.Name}!R{r + 1}C{cell.Column + 1}] contains a {cell.Kind} formula that may reference external resources",
                })))
            .Take(MaxWarnings);
    }

    private static string? ExternalFormulaKind(string cell)
    {
        if (cell.Length == 0 || cell[0] != '=') return null;
        if (cell.StartsWith("=DDE(", StringComparison.OrdinalIgnoreCase)) return "DDE";
        if (cell.StartsWith("=WEBSERVICE(", StringComparison.OrdinalIgnoreCase)) return "WEBSERVICE";
        if (cell.StartsWith("=HYPERLINK(", StringComparison.OrdinalIgnoreCase)) return "HYPERLINK";
        return cell.StartsWith("=cmd|", StringComparison.OrdinalIgnoreCase) ? "ExternalCall" : null;
    }

    private static Table PushTable(
        InternalDocumentBuilder builder, List<List<string>> cells, uint page, bool firstRowIsHeader = false)
    {
        var table = new Table
        {
            Cells = cells,
            Markdown = InternalDocumentBuilder.CellsToMarkdown(cells),
            PageNumber = page,
            Columns = firstRowIsHeader ? new List<string>(cells[0]) : null,
        };
        builder.PushTable(table, page, null);
        return table;
    }

    private static void AppendBlock(StringBuilder content, string text)
    {
        if (content.Length > 0 && content[^1] != '\n') content.Append("\n\n");
        else if (content.Length > 1 && content[^2] != '\n') content.Append('\n');
        content.Append(text);
    }

    private static readonly char[] InlineMetachars = { '\\', '`', '*', '_', '[', ']', '<', '>', '!' };

    /// <summary>Escape a sheet name for the Markdown heading a page's content opens with.</summary>
    private static string EscapeSheetName(string name)
    {
        name = name.TrimStart();
        var sb = new StringBuilder(name.Length + 8);
        for (int i = 0; i < name.Length; i++)
        {
            char ch = name[i];
            bool needsEscape = (i == 0 && ch is '#' or '>' or '-' or '*' or '+' or '~')
                || Array.IndexOf(InlineMetachars, ch) >= 0;
            if (needsEscape) sb.Append('\\');
            sb.Append(ch);
        }
        return sb.ToString();
    }
}
