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

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        // The name says .xls and the bytes a zip: a modern workbook under the old extension, which
        // Excel opens after a warning.
        if (content.StartsWith("PK\u0003\u0004"u8) && ZipWorkbookMime(content) is { } actual)
            return actual == OdsMime
                ? new OdsExtractor().Extract(content, actual, config)
                : new XlsxExtractor().Extract(content, actual, config);

        var comp = CompoundFile.Open(content);
        var budget = SecurityBudget.FromConfig(config);
        bool visibleOnly = config.Options.ExcelVisibleCellsOnly;
        var workbook = new ExcelWorkbook();
        var sheets = BiffReader.ReadSheets(comp, config.Options.ExcelNumberFormats, budget, workbook.Warnings, visibleOnly);
        workbook.Sheets.AddRange(sheets.Where(s => !s.Hidden || !visibleOnly).Select(s => new ExcelSheet
        {
            Name = s.Name,
            TableCells = s.Cells,
            Extras = s.Extras,
            LeftOut = s.LeftOut,
            Hidden = s.Hidden,
        }));
        var doc = SheetDocument.Build(workbook, config.OutputFormat, budget);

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
            if (sheet.Formulas.Describe() is { } formulas) additional[$"formulas_{sheet.Name}"] = JsonStr(formulas);
        }

        doc.Metadata = new Metadata
        {
            Format = FormatMetadata.Excel(excelMeta),
            Additional = additional,
        };
        doc.MimeType = mimeType;
        return doc;
    }

    private const string OdsMime = "application/vnd.oasis.opendocument.spreadsheet";

    /// <summary>The kind of workbook a zip holds, or null when it holds none.</summary>
    private static string? ZipWorkbookMime(ReadOnlySpan<byte> content)
    {
        try
        {
            using var stream = new MemoryStream(content.ToArray(), writable: false);
            using var zip = new System.IO.Compression.ZipArchive(stream);
            if (zip.GetEntry("xl/workbook.bin") is not null)
                return "application/vnd.ms-excel.sheet.binary.macroEnabled.12";
            if (zip.GetEntry("xl/workbook.xml") is not null)
                return "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
            return zip.GetEntry("content.xml") is not null ? OdsMime : null;
        }
        catch (InvalidDataException) { return null; }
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
