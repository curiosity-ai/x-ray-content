// Ported from Rust `crates/xberg/src/extractors/excel.rs` + `extraction/excel.rs` (the ODS
// branch). The sheets themselves are read by Internal/Odf/OdsReader.cs.

using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using XRay.Content.Core;
using XRay.Content.Core.Ocr;
using XRay.Content.Types;
using XRay.Content.Internal.Excel;
using XRay.Content.Internal.Odf;

namespace XRay.Content.Extractors;

/// <summary>OpenDocument Spreadsheet (.ods) extractor.</summary>
public sealed class OdsExtractor : IExtractor
{
    public IEnumerable<string> SupportedMimeTypes => new[] { "application/vnd.oasis.opendocument.spreadsheet" };

    // Higher than XlsxExtractor's 50 so the ODS-specific reader wins the shared MIME type.
    public int Priority => 60;

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        byte[] bytes = content.ToArray();
        var budget = SecurityBudget.FromConfig(config);
        var warnings = new List<ProcessingWarning>();
        var sheets = OdsReader.Read(bytes, budget, warnings);

        var props = ReadOfficeProperties(bytes);

        var doc = SheetDocument.Build(sheets, NoHiddenSheets, budget);
        doc.ProcessingWarnings.AddRange(warnings);
        budget.Cells.Report(doc.ProcessingWarnings, "excel");
        doc.MimeType = mimeType;

        var sheetNames = sheets.Select(s => s.Name).ToList();
        var excelMeta = new ExcelMetadata { SheetCount = (uint)sheets.Count, SheetNames = sheetNames };

        // Metadata dict (calamine `extract_metadata`): sheet_count + sheet_names.
        string namesStr;
        if (sheetNames.Count <= 5)
            namesStr = string.Join(", ", sheetNames);
        else
        {
            var sb = new StringBuilder();
            for (int i = 0; i < 5; i++) { if (i > 0) sb.Append(", "); sb.Append(sheetNames[i]); }
            sb.Append(", ... (").Append(sheetNames.Count).Append(" total)");
            namesStr = sb.ToString();
        }

        var additional = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["sheet_count"] = JsonSerializer.SerializeToElement(sheets.Count.ToString(CultureInfo.InvariantCulture)),
            ["sheet_names"] = JsonSerializer.SerializeToElement(namesStr),
        };

        foreach (var sheet in sheets)
            if (SheetLinks.Describe(sheet.Extras.Links) is { } links)
                additional[$"hyperlinks_{sheet.Name}"] = JsonSerializer.SerializeToElement(links);

        // ODF splits authorship the other way round from OOXML: `meta:initial-creator` is who
        // created the document and `dc:creator` is who last touched it, where OOXML's
        // `dc:creator` is the original author. Map by role, and fall back to `dc:creator` for
        // the author when a producer omits `meta:initial-creator`.
        string? author = !string.IsNullOrEmpty(props?.InitialCreator) ? props!.InitialCreator : props?.Creator;

        doc.Metadata = new Metadata
        {
            Format = FormatMetadata.Excel(excelMeta),
            Title = Blank(props?.Title),
            Subject = Blank(props?.Subject),
            Language = Blank(props?.Language),
            CreatedAt = Blank(props?.CreationDate),
            ModifiedAt = Blank(props?.Date),
            CreatedBy = Blank(author),
            ModifiedBy = Blank(props?.Creator),
            Authors = Blank(author) is { } a ? new List<string> { a } : null,
            Additional = additional,
        };
        OcrImageSource.AddPicturesFromZip(doc, bytes, config, "Pictures/");
        return doc;
    }

    private static string? Blank(string? v) => string.IsNullOrEmpty(v) ? null : v;

    /// <summary>
    /// An `.ods` is an ODF package, not an OOXML one: its document properties live in
    /// `meta.xml`, which the OOXML reader does not look at, so without this every ODS came
    /// back with no title, author or dates.
    /// </summary>
    private static OdtProperties? ReadOfficeProperties(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
            return XRay.Content.Internal.Odf.OdfMetadata.Extract(archive);
        }
        catch (Exception) when (Cancel.NotCancelling)
        {
            // A spreadsheet whose meta.xml is absent or malformed still has its sheets.
            return null;
        }
    }

    private static readonly HashSet<string> NoHiddenSheets = new();
}
