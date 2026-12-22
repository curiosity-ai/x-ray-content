using System.Text;
using XRay.Content.Core;
using XRay.Content.Internal.Ooxml;
using XRay.Content.Types;

namespace XRay.Content.Internal.Excel;

/// <summary>
/// The document of a workbook, whichever container it came from: a heading and a table per sheet, and
/// a page per sheet. Port of <c>ExcelExtractor::build_internal_document</c> (<c>extractors/excel.rs</c>).
/// </summary>
internal static class WorkbookDocument
{
    public static InternalDocument Build(ExcelWorkbook workbook, OutputFormat format)
    {
        var builder = new InternalDocumentBuilder("excel");
        var pages = new List<PageContent>(workbook.Sheets.Count);
        bool plain = format.Which == OutputFormat.Kind.Plain;

        foreach (var sheet in workbook.Sheets)
        {
            Cancel.ThrowIfRequested();
            uint number = (uint)pages.Count + 1;
            string heading = sheet.Name + (sheet.Hidden ? " (hidden)" : "");
            var page = new PageContent
            {
                PageNumber = number,
                IsBlank = sheet.TableCells is not { Count: > 0 },
                SheetName = sheet.Name.Length == 0 ? null : sheet.Name,
            };
            pages.Add(page);
            string markdown = sheet.Name.Length == 0
                ? ""
                : $"## {EscapeHeading(sheet.Name)}{(sheet.Hidden ? " (hidden)" : "")}\n\n";

            if (sheet.TableCells is { Count: > 0 } cells)
            {
                if (sheet.Name.Length > 0) builder.PushHeading(2, heading, number, null);
                builder.PushTableFromCells(cells, sheet.FirstRowIsHeader ? new List<string>(cells[0]) : null, number, null);
                // The plain text of a page is rendered with the document's.
                if (!plain)
                {
                    var text = new StringBuilder(markdown);
                    XlsxReader.AppendMarkdownTable(text, cells);
                    page.Content = text.ToString();
                }
            }
            else
            {
                page.Content = plain ? heading : markdown;
            }
        }

        var doc = builder.Build();
        foreach (var table in doc.Tables) pages[(int)table.PageNumber - 1].Tables = new List<Table> { table };
        doc.PrebuiltPages = pages;
        doc.RenderPrebuiltPages = true;
        doc.ProcessingWarnings.AddRange(workbook.Warnings);
        doc.ProcessingWarnings.AddRange(ExternalFormulaWarnings(workbook));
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

    private static readonly char[] InlineMetachars = { '\\', '`', '*', '_', '[', ']', '<', '>', '!' };

    private static string EscapeHeading(string name)
    {
        name = name.TrimStart();
        var sb = new StringBuilder(name.Length + 8);
        for (int i = 0; i < name.Length; i++)
        {
            char ch = name[i];
            if ((i == 0 && ch is '#' or '>' or '-' or '*' or '+' or '~') || Array.IndexOf(InlineMetachars, ch) >= 0) sb.Append('\\');
            sb.Append(ch);
        }
        return sb.ToString();
    }
}
