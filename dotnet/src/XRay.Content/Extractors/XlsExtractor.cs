using System.Text;
using System.Text.Json;
using XRay.Content.Core;
using XRay.Content.Internal.Biff;
using XRay.Content.Internal.Cfb;
using XRay.Content.Internal.Excel;
using XRay.Content.Internal.Ooxml;
using XRay.Content.Types;

namespace XRay.Content.Extractors;

/// <summary>
/// Legacy Excel 97-2003 binary (.xls) extractor. Ports the OLE branch of
/// <c>extraction/excel.rs</c> (calamine's <c>Xls</c> path): reads the BIFF workbook from the CFB
/// container via <see cref="BiffReader"/> and builds the same per-sheet heading + table document
/// the XLSX path produces, with matching <c>excel</c> metadata (sheet_count / sheet_names).
///
/// Advertises <c>application/vnd.ms-excel</c> at a higher priority than the ZIP-only XLSX extractor
/// so .xls files (which are not ZIP containers) route here.
/// </summary>
public sealed class XlsExtractor : IExtractor
{
    public IEnumerable<string> SupportedMimeTypes => new[] { "application/vnd.ms-excel" };
    public int Priority => 60;

    private static readonly HashSet<string> StandardKeys = new()
    {
        "title", "subject", "created_by", "creator", "modified_by",
        "created_at", "modified_at", "keywords", "language",
    };

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        var comp = CompoundFile.Open(content);
        var budget = new WorkbookBudget(config.SecurityLimits);
        var sheets = BiffReader.ReadSheets(comp, config.Options.ExcelNumberFormats, budget, config.Options.ExcelVisibleCellsOnly);

        var workbook = new ExcelWorkbook { Warnings = budget.Warnings };
        workbook.Sheets.AddRange(sheets.Where(s => !s.Hidden || !config.Options.ExcelVisibleCellsOnly).Select(s => new ExcelSheet { Name = s.Name, TableCells = s.Cells, Hidden = s.Hidden }));
        var doc = WorkbookDocument.Build(workbook, config.OutputFormat);

        var sheetNames = sheets.Select(s => s.Name).ToList();
        var excelMeta = new ExcelMetadata
        {
            SheetCount = (uint)sheets.Count,
            SheetNames = sheetNames,
        };

        // Rust extract_metadata puts sheet_count + a (possibly truncated) sheet_names string into
        // the workbook metadata map, which the extractor surfaces in `additional`.
        var additional = new Dictionary<string, JsonElement>
        {
            ["sheet_count"] = JsonStr(sheets.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ["sheet_names"] = JsonStr(FormatSheetNames(sheetNames)),
        };

        if (sheets.Any(s => s.Hidden))
            additional["hidden_sheets"] = JsonStr(string.Join(", ", sheets.Where(s => s.Hidden).Select(s => s.Name)));

        foreach (var sheet in sheets)
        {
            if (BiffFormula.CollectSheetFormulas(sheet.Formulas) is { } formulas)
                additional[$"formulas_{sheet.Name}"] = JsonStr(formulas);
        }

        doc.Metadata = new Metadata
        {
            Format = FormatMetadata.Excel(excelMeta),
            Additional = additional,
        };
        doc.MimeType = mimeType;
        return doc;
    }

    private static string FormatSheetNames(List<string> names)
    {
        if (names.Count <= 5) return string.Join(", ", names);
        var sb = new StringBuilder(100);
        for (int i = 0; i < 5; i++) { if (i > 0) sb.Append(", "); sb.Append(names[i]); }
        sb.Append($", ... ({names.Count} total)");
        return sb.ToString();
    }

    private static JsonElement JsonStr(string s) =>
        JsonDocument.Parse(JsonSerializer.Serialize(s)).RootElement.Clone();
}
