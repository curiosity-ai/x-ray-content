// Ported from Rust `crates/xberg/src/extractors/excel.rs` + `extraction/excel.rs` (the ODS
// branch) and calamine 0.35's `ods.rs` (`read_table` / `read_row` / `get_range` /
// `get_datatype`). Self-contained: reads the ODF spreadsheet ZIP with System.IO.Compression
// and turns each table into a heading + Table, mirroring the XLSX extractor's document shape.

using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using XRay.Content.Core;
using XRay.Content.Core.Ocr;
using XRay.Content.Types;
using XRay.Content.Internal.Biff;
using XRay.Content.Internal.Excel;
using XRay.Content.Internal.Odf;
using XRay.Content.Internal.Ooxml;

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
        using var stream = new MemoryStream(bytes, writable: false);
        using var archive = ZipBombValidator.OpenValidated(stream, config.SecurityLimits);
        var workbook = ReadSheets(archive, config.SecurityLimits);
        var sheets = workbook.Sheets;

        var props = ReadOfficeProperties(archive);

        var doc = WorkbookDocument.Build(workbook, config.OutputFormat);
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

        if (sheets.Any(s => s.Hidden))
            additional["hidden_sheets"] = JsonSerializer.SerializeToElement(string.Join(", ", sheets.Where(s => s.Hidden).Select(s => s.Name)));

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
    private static OdtProperties? ReadOfficeProperties(ZipArchive archive)
    {
        try
        {
            return XRay.Content.Internal.Odf.OdfMetadata.Extract(archive);
        }
        catch (Exception) when (Cancel.NotCancelling)
        {
            // A spreadsheet whose meta.xml is absent or malformed still has its sheets.
            return null;
        }
    }

    // ── ODS content.xml parsing (calamine ods.rs) ──────────────────────────────

    /// <summary>A cell value; <see cref="IsEmpty"/> marks calamine's <c>Data::Empty</c> default.</summary>
    private readonly record struct OdsCell(bool IsEmpty, string Value)
    {
        public static readonly OdsCell Empty = new(true, "");
    }

    private const int MaxRows = 1_048_576, MaxCols = 16_384;

    private static ExcelWorkbook ReadSheets(ZipArchive archive, SecurityLimits? limits)
    {
        var budget = new WorkbookBudget(limits);
        var entry = archive.GetEntry("content.xml")
            ?? throw new InvalidDataException("ODS archive missing content.xml");

        XDocument content;
        using (var s = new MemoryStream(ZipBombValidator.ReadBounded(entry, budget.Limits.MaxArchiveSize)))
            content = XDocument.Load(Cancel.Poll(s), LoadOptions.PreserveWhitespace);

        // Whether a sheet is shown is a property of its style.
        var hiddenStyles = content.Descendants().Where(e => e.Name.LocalName == "table-properties"
                && e.Attributes().Any(a => a.Name.LocalName == "display" && a.Value == "false"))
            .Select(e => e.Parent!.Attributes().FirstOrDefault(a => a.Name.LocalName == "name")?.Value).ToHashSet();

        var workbook = new ExcelWorkbook { Warnings = budget.Warnings };
        foreach (var table in content.Descendants().Where(e => e.Name.LocalName == "table"
                                                               && e.Name.NamespaceName.Contains("table")))
        {
            Cancel.ThrowIfRequested();
            string name = table.Attributes().FirstOrDefault(a => a.Name.LocalName == "name")?.Value ?? "";
            string? style = table.Attributes().FirstOrDefault(a => a.Name.LocalName == "style-name")?.Value;
            workbook.Sheets.Add(new ExcelSheet
            {
                Name = name,
                TableCells = ReadTable(table, name, budget),
                Hidden = style is not null && hiddenStyles.Contains(style),
            });
        }
        return workbook;
    }

    /// <summary>
    /// Read a table:table into the grid calamine's <c>Range</c> would yield. A repeat count is only a
    /// number in the file, so repeated cells are taken one at a time until the grid is full, and
    /// repeated empty cells only move the position.
    /// </summary>
    private static List<List<string>>? ReadTable(XElement table, string name, WorkbookBudget budget)
    {
        var grid = new SheetGrid(budget, name);
        long rowIndex = 0;
        foreach (var row in RowsOf(table))
        {
            Cancel.ThrowIfRequested();
            int rowRepeats = Repeats(row, "number-rows-repeated", MaxRows);
            var cells = new List<(int Col, int Repeats, OdsCell Value, string? Formula)>();
            long col = 0;
            foreach (var c in row.Elements().Where(e => e.Name.LocalName is "table-cell" or "covered-table-cell"))
            {
                int repeats = (int)Math.Min(Repeats(c, "number-columns-repeated", MaxCols), MaxCols - col);
                if (repeats <= 0) break;
                var value = GetDatatype(c);
                string? formula = value.IsEmpty ? c.Attributes().FirstOrDefault(a => a.Name.LocalName == "formula")?.Value : null;
                if (!value.IsEmpty || !string.IsNullOrEmpty(formula)) cells.Add(((int)col, repeats, value, formula));
                col += repeats;
            }

            for (long r = rowIndex; cells.Count > 0 && r < Math.Min(rowIndex + rowRepeats, MaxRows) && !grid.IsFull; r++)
                foreach (var (first, repeats, value, formula) in cells)
                    for (int i = 0; i < repeats && !grid.IsFull; i++)
                    {
                        if (value.IsEmpty) grid.AddFormulaWithoutResult((int)r, first + i, formula!);
                        else grid.Add((int)r, first + i, value.Value);
                    }
            rowIndex += rowRepeats;
            if (rowIndex >= MaxRows || grid.IsFull) break;
        }
        return grid.Build();
    }

    /// <summary>The rows of a table, the grouped and the header ones too, but not those of a table inside a cell.</summary>
    private static IEnumerable<XElement> RowsOf(XElement container, int depth = 0)
    {
        foreach (var e in container.Elements())
        {
            if (e.Name.LocalName == "table-row") yield return e;
            else if (e.Name.LocalName is "table-header-rows" or "table-rows" or "table-row-group" && depth < 32)
                foreach (var row in RowsOf(e, depth + 1)) yield return row;
        }
    }

    private static int Repeats(XElement e, string attribute, int max) => Math.Clamp(GetIntAttr(e, attribute) ?? 1, 1, max);

    /// <summary>Ports calamine `get_datatype` (formulas ignored — see PORT_NOTES).</summary>
    private static OdsCell GetDatatype(XElement c)
    {
        bool isString = false, isValueSet = false;
        OdsCell val = OdsCell.Empty;

        foreach (var a in c.Attributes())
        {
            if (a.Name.NamespaceName.Length == 0) continue;
            switch (a.Name.LocalName)
            {
                case "value" when !isValueSet:
                    if (double.TryParse(a.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                        val = new OdsCell(false, BiffReader.FormatNumber(d));
                    else
                        val = new OdsCell(false, a.Value);
                    isValueSet = true;
                    break;
                case "string-value" when !isValueSet:
                    val = new OdsCell(false, a.Value);
                    isValueSet = true;
                    break;
                case "date-value" when !isValueSet:
                    val = new OdsCell(false, a.Value);
                    isValueSet = true;
                    break;
                case "time-value" when !isValueSet:
                    val = new OdsCell(false, "DURATION: " + a.Value);
                    isValueSet = true;
                    break;
                case "boolean-value" when !isValueSet:
                    val = new OdsCell(false, a.Value is "TRUE" or "true" ? "true" : "false");
                    isValueSet = true;
                    break;
                case "value-type" when !isValueSet:
                    isString = a.Value == "string";
                    break;
            }
        }

        if (!isValueSet && isString)
            return new OdsCell(false, ReadStringContent(c));
        return val;
    }

    /// <summary>Read a string cell's text content: paragraphs joined with '\n', text:s → spaces.</summary>
    private static string ReadStringContent(XElement cell)
    {
        var sb = new StringBuilder();
        bool firstParagraph = true;
        WalkText(cell, sb, ref firstParagraph);
        return sb.ToString();
    }

    private static void WalkText(XElement node, StringBuilder sb, ref bool firstParagraph)
    {
        foreach (var n in node.Nodes())
        {
            switch (n)
            {
                // Text between the cell's paragraphs is the indentation of the file.
                case XText when node.Name.LocalName is "table-cell" or "covered-table-cell":
                    break;
                case XText t:
                    sb.Append(t.Value);
                    break;
                case XElement e when e.Name.LocalName == "annotation":
                    break; // skip office:annotation
                case XElement e when e.Name.LocalName == "p":
                    if (firstParagraph) firstParagraph = false; else sb.Append('\n');
                    WalkText(e, sb, ref firstParagraph);
                    break;
                case XElement e when e.Name.LocalName == "s":
                    int count = GetIntAttr(e, "c") ?? 1;
                    sb.Append(' ', Math.Clamp(count, 0, 4096));
                    break;
                case XElement e:
                    WalkText(e, sb, ref firstParagraph);
                    break;
            }
        }
    }

    private static int? GetIntAttr(XElement e, string localName)
    {
        var attr = e.Attributes().FirstOrDefault(a => a.Name.LocalName == localName && a.Name.NamespaceName.Length > 0)
                   ?? e.Attributes().FirstOrDefault(a => a.Name.LocalName == localName);
        return attr is not null && int.TryParse(attr.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;
    }
}
