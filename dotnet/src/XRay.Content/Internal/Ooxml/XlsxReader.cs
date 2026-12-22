using System.Globalization;
using System.Text;
using System.Xml.Linq;
using XRay.Content.Core;
using XRay.Content.Internal.Biff;
using XRay.Content.Internal.Excel;
using XRay.Content.Types;

namespace XRay.Content.Internal.Ooxml;

/// <summary>One worksheet: name, dense cell grid (null when empty), and pre-rendered markdown.</summary>
public sealed class ExcelSheet
{
    public string Name = "";
    public string Markdown = "";
    public List<List<string>>? TableCells;

    /// <summary>The workbook hides the sheet.</summary>
    internal bool Hidden;

    /// <summary>An Excel table that starts at the grid's first cell declares its first row as the header.</summary>
    internal bool FirstRowIsHeader;
}

/// <summary>A parsed workbook: ordered sheets + a flat string metadata map.</summary>
public sealed class ExcelWorkbook
{
    public List<ExcelSheet> Sheets { get; } = new();
    public Dictionary<string, string> Metadata { get; } = new();
    internal List<ProcessingWarning> Warnings { get; set; } = new();
}

/// <summary>
/// Pure-managed XLSX/XLSM/XLTM/XLAM reader — ports the calamine-backed behaviour in
/// <c>extraction/excel.rs</c> (dense used-range grid, cell-to-string formatting,
/// markdown table generation) over an OOXML ZIP package. Binary formats (.xls/.xlsb) and
/// ODS are out of scope.
/// </summary>
public static class XlsxReader
{
    /// <summary>Reads a workbook's sheets and metadata.</summary>
    /// <param name="content">The OOXML package.</param>
    /// <param name="officeMetadata">Collect the package's document properties.</param>
    /// <param name="numberFormats">
    /// Render numeric cells through <c>styles.xml</c>, so a cell reads the way Excel shows it.
    /// False keeps the bare value calamine hands the Rust original — see "Deviation: formatted
    /// Excel cells" in <c>CLAUDE.md</c>.
    /// </param>
    public static ExcelWorkbook Read(ReadOnlySpan<byte> content, bool officeMetadata, bool numberFormats = true) =>
        Read(content, officeMetadata, numberFormats, null);

    internal static ExcelWorkbook Read(ReadOnlySpan<byte> content, bool officeMetadata, bool numberFormats, SecurityLimits? limits, bool visibleOnly = false)
    {
        using var pkg = new OoxmlPackage(content, limits);
        var budget = new WorkbookBudget(limits);
        var wb = new ExcelWorkbook { Warnings = budget.Warnings };

        var sheetNames = ReadSheetOrder(pkg, out bool date1904);
        var shared = ReadSharedStrings(pkg);
        var formats = ReadCellFormats(pkg, numberFormats);
        formats.Date1904 = date1904;

        int tableParts = 0;
        foreach (var (name, target, isHidden) in sheetNames)
        {
            Cancel.ThrowIfRequested();
            if (target.Length == 0 || pkg.ReadXml(target) is not { Root: { } root })
            {
                budget.Warn($"Sheet '{name}' could not be processed and was skipped (its part '{target}' is missing or unreadable)");
                continue;
            }
            var sheet = ProcessSheet(root, name, shared, formats, budget, visibleOnly, out var formulas, out var origin);
            sheet.Hidden = isHidden;
            sheet.FirstRowIsHeader = sheet.TableCells is { } cells && DeclaresHeader(pkg, target, origin, cells[0], ref tableParts);
            if (!visibleOnly || !isHidden) wb.Sheets.Add(sheet);
            if (FormulaEntries(formulas) is { } entries) wb.Metadata[$"formulas_{name}"] = entries;
        }

        if (ReadDefinedNames(pkg) is { } definedNames) wb.Metadata["defined_names"] = definedNames;

        ExtractMetadata(pkg, wb, sheetNames.Select(s => s.Name).ToList(), officeMetadata);

        var hidden = sheetNames.Where(s => s.Hidden).Select(s => s.Name).ToList();
        if (hidden.Count > 0) wb.Metadata["hidden_sheets"] = string.Join(", ", hidden);
        return wb;
    }

    // ── workbook.xml: ordered (sheet name → worksheet part path) ───────────────
    private static List<(string Name, string Target, bool Hidden)> ReadSheetOrder(OoxmlPackage pkg, out bool date1904)
    {
        date1904 = false;
        var result = new List<(string, string, bool)>();
        var wbXml = pkg.ReadXml("xl/workbook.xml");
        if (wbXml?.Root is null) return result;
        date1904 = wbXml.Root.Elements().FirstOrDefault(e => e.Name.LocalName == "workbookPr")
            ?.Attribute("date1904")?.Value is "1" or "true" or "on";

        // rId → target (relative to xl/)
        var rels = new Dictionary<string, string>(StringComparer.Ordinal);
        var relsXml = pkg.ReadXml("xl/_rels/workbook.xml.rels");
        if (relsXml?.Root is not null)
            foreach (var r in relsXml.Root.Elements().Where(e => e.Name.LocalName == "Relationship"))
            {
                var id = r.Attribute("Id")?.Value;
                var tgt = r.Attribute("Target")?.Value;
                if (id is not null && tgt is not null) rels[id] = tgt;
            }

        var sheetsEl = wbXml.Root.Elements().FirstOrDefault(e => e.Name.LocalName == "sheets");
        if (sheetsEl is null) return result;
        foreach (var s in sheetsEl.Elements().Where(e => e.Name.LocalName == "sheet"))
        {
            var name = s.Attributes().FirstOrDefault(a => a.Name.LocalName == "name")?.Value ?? "";
            var rid = s.Attributes().FirstOrDefault(a => a.Name.LocalName == "id")?.Value; // r:id
            string target = "";
            if (rid is not null && rels.TryGetValue(rid, out var t))
                target = ResolveXlPath(t);
            // A sheet's own content says nothing about its visibility; only the workbook's
            // sheet list does, through `state`.
            string state = s.Attributes().FirstOrDefault(a => a.Name.LocalName == "state")?.Value ?? "visible";
            result.Add((name, target, !string.Equals(state, "visible", StringComparison.OrdinalIgnoreCase)));
        }
        return result;
    }

    private static string ResolveXlPath(string target)
    {
        if (target.StartsWith('/')) return target[1..];
        if (target.StartsWith("xl/", StringComparison.Ordinal)) return target;
        return "xl/" + target;
    }

    // ── sharedStrings.xml ──────────────────────────────────────────────────────
    private static List<string> ReadSharedStrings(OoxmlPackage pkg)
    {
        var list = new List<string>();
        var xml = pkg.ReadXml("xl/sharedStrings.xml");
        if (xml?.Root is null) return list;
        foreach (var si in xml.Root.Elements().Where(e => e.Name.LocalName == "si"))
        {
            Cancel.Every(list.Count, 0x3FF);
            list.Add(ConcatText(si));
        }
        return list;
    }

    /// <summary>Concatenate all descendant &lt;t&gt; text in document order.</summary>
    private static string ConcatText(XElement element)
    {
        var sb = new StringBuilder();
        foreach (var t in element.Descendants().Where(e => e.Name.LocalName == "t"))
            sb.Append(t.Value);
        return sb.ToString();
    }

    // ── worksheet → ExcelSheet ─────────────────────────────────────────────────
    /// <summary>Entries a single sheet contributes to workbook metadata before it is truncated.</summary>
    private const int MaxMetadataEntriesPerSheet = 200;

    /// <summary>
    /// A sheet's formulas as <c>cell=formula</c> entries.
    /// </summary>
    /// <remarks>
    /// The cell reference is relative to the top-left of the block of cells that carry formulas,
    /// not to the sheet: a lone formula anywhere on a sheet is reported as <c>A1</c>. That is
    /// what the reference implementation's formula range gives, and the entries are a summary of
    /// what the sheet computes rather than a map of where.
    /// </remarks>
    private static string? FormulaEntries(List<(int Row, int Col, string Formula)> found)
    {
        if (found.Count == 0) return null;

        int rowOrigin = found.Min(e => e.Row);
        int colOrigin = found.Min(e => e.Col);
        var entries = found
            .Take(MaxMetadataEntriesPerSheet)
            .Select(e => $"{CellReference(e.Row - rowOrigin, e.Col - colOrigin)}={e.Formula}");
        return string.Join("; ", entries);
    }

    /// <summary>The workbook's defined names as <c>name=formula</c> entries.</summary>
    private static string? ReadDefinedNames(OoxmlPackage pkg)
    {
        var wbXml = pkg.ReadXml("xl/workbook.xml");
        var block = wbXml?.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "definedNames");
        if (block is null) return null;

        var entries = block.Elements()
            .Where(e => e.Name.LocalName == "definedName")
            .Select(e => (Name: e.Attribute("name")?.Value ?? "", Formula: e.Value))
            .Where(e => e.Name.Length != 0)
            .Select(e => $"{e.Name}={e.Formula}")
            .ToList();
        return entries.Count == 0 ? null : string.Join("; ", entries);
    }

    /// <summary>A zero-based row and column as a spreadsheet cell reference, "A1".</summary>
    private static string CellReference(int row, int col) => ColumnLetters(col) + (row + 1).ToString(CultureInfo.InvariantCulture);

    private static string ColumnLetters(int col)
    {
        var letters = new StringBuilder();
        int n = col;
        while (true)
        {
            letters.Insert(0, (char)('A' + n % 26));
            n = n / 26 - 1;
            if (n < 0) break;
        }
        return letters.ToString();
    }

    private static ExcelSheet ProcessSheet(
        XElement worksheet, string name, List<string> shared, ExcelCellFormats formats, WorkbookBudget budget, bool visibleOnly,
        out List<(int Row, int Col, string Formula)> formulas, out (int Row, int Col) origin)
    {
        formulas = new();
        var sharedFormulas = new Dictionary<string, (int Row, int Col, string Formula)>(StringComparer.Ordinal);
        var grid = new SheetGrid(budget, name, keepLeadingRows: true) { Visibility = visibleOnly ? ReadVisibility(worksheet) : null };

        int autoRow = 0;
        foreach (var row in worksheet.Elements().Where(e => e.Name.LocalName == "sheetData")
                     .Take(1).Elements().Where(e => e.Name.LocalName == "row"))
        {
            Cancel.ThrowIfRequested();
            int rowIdx = ParseRowIndex(row) ?? autoRow;
            autoRow = rowIdx + 1;
            int autoCol = 0, formulasBefore = formulas.Count;
            foreach (var c in row.Elements().Where(e => e.Name.LocalName == "c"))
            {
                int colIdx = ParseColIndex(c) ?? autoCol;
                autoCol = colIdx + 1;
                string formula = ReadFormula(c, rowIdx, colIdx, sharedFormulas);
                if (formula.Length > 0) formulas.Add((rowIdx, colIdx, formula));

                if (TryCellValue(c, shared, formats, out var value)) grid.Add(rowIdx, colIdx, value);
                else grid.AddFormulaWithoutResult(rowIdx, colIdx, formula);
            }
            if (!grid.IsFull) continue;
            formulas.RemoveRange(formulasBefore, formulas.Count - formulasBefore);
            break;
        }

        var cells = grid.Build();
        origin = grid.Origin;
        return new ExcelSheet
        {
            Name = name,
            Markdown = cells is null ? $"## {name}\n\n*Empty sheet*" : GenerateMarkdown(name, cells),
            TableCells = cells,
        };
    }

    private static SheetVisibility ReadVisibility(XElement worksheet)
    {
        static bool Hidden(XElement e, string size) =>
            e.Attribute("hidden")?.Value is "1" or "true"
            || (double.TryParse(e.Attribute(size)?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double length) && length == 0);

        var visibility = new SheetVisibility();
        int row = 0;
        foreach (var e in worksheet.Elements().Elements())
        {
            Cancel.Every(row, 0x3FF);
            switch (e.Name.LocalName)
            {
                case "row":
                    int index = ParseRowIndex(e) ?? row;
                    row = index + 1;
                    if (Hidden(e, "ht")) visibility.HiddenRows.Add(index);
                    break;
                case "col" when Hidden(e, "width")
                    && int.TryParse(e.Attribute("min")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int first)
                    && int.TryParse(e.Attribute("max")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int last):
                    visibility.HiddenColumns.Add((first - 1, last - 1));
                    break;
                case "mergeCell" when e.Attribute("ref")?.Value.Split(':') is [var from, var to] && Position(from) is { } a && Position(to) is { } b:
                    visibility.Merged.Add((a.Row, a.Col, b.Row, b.Col));
                    break;
            }
        }
        return visibility;
    }

    /// <summary>The zero-based row and column of a cell reference.</summary>
    private static (int Row, int Col)? Position(string reference)
    {
        int digits = reference.AsSpan().IndexOfAnyInRange('0', '9');
        return digits > 0 && ColumnIndex(reference) is { } col
            && int.TryParse(reference.AsSpan(digits), NumberStyles.None, CultureInfo.InvariantCulture, out int row)
            ? (row - 1, col)
            : null;
    }

    /// <summary>A cell's formula, and for one that repeats a shared formula the shared one moved to it.</summary>
    private static string ReadFormula(
        XElement cell, int row, int col, Dictionary<string, (int Row, int Col, string Formula)> sharedFormulas)
    {
        if (cell.Elements().FirstOrDefault(e => e.Name.LocalName == "f") is not { } f) return "";
        string formula = f.Value;
        if (f.Attribute("t")?.Value != "shared" || f.Attribute("si")?.Value is not { } index) return formula;
        if (formula.Length > 0) sharedFormulas[index] = (row, col, formula);
        else if (sharedFormulas.TryGetValue(index, out var from)) formula = SharedFormula.Move(from.Formula, row - from.Row, col - from.Col);
        return formula;
    }

    /// <summary>
    /// Whether an Excel table on the sheet declares the grid's first row as its header: the table starts
    /// where the grid does and names its columns as the row reads. Port of
    /// <c>extraction/excel/table_headers.rs</c>.
    /// </summary>
    private static bool DeclaresHeader(OoxmlPackage pkg, string sheet, (int Row, int Col) origin, List<string> firstRow, ref int tableParts)
    {
        const int MaxTableParts = 256;
        int slash = sheet.LastIndexOf('/');
        string folder = slash >= 0 ? sheet[..slash] : "";
        if (pkg.ReadXml($"{folder}/_rels/{sheet[(slash + 1)..]}.rels")?.Root is not { } rels) return false;

        foreach (var rel in rels.Elements().Where(e => e.Name.LocalName == "Relationship"
                     && (e.Attribute("Type")?.Value.EndsWith("/relationships/table", StringComparison.Ordinal) ?? false)))
        {
            if (++tableParts > MaxTableParts) return false;
            if (rel.Attribute("Target")?.Value is not { } target || PathSafety.ResolveContainerEntry(folder, target) is not { } part
                || pkg.ReadXml(part)?.Root is not { } table || table.Name.LocalName != "table") continue;
            if ((table.Attribute("headerRowCount")?.Value ?? "1") == "0" || table.Attribute("ref")?.Value.Split(':')[0] is not { } corner) continue;

            if (Position(corner) != origin) continue;
            var names = table.Descendants().Where(e => e.Name.LocalName == "tableColumn").Select(e => e.Attribute("name")?.Value.Trim());
            if (names.SequenceEqual(firstRow.Select(cell => cell.Trim()))) return true;
        }
        return false;
    }

    private static int? ParseRowIndex(XElement row)
    {
        var r = row.Attribute("r")?.Value;
        if (r is not null && int.TryParse(r, NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v is > 0 and <= 1_048_576) return v - 1;
        return null;
    }

    private static int? ParseColIndex(XElement cell)
    {
        var r = cell.Attribute("r")?.Value;
        return r is null ? null : ColumnIndex(r);
    }

    /// <summary>The zero-based column of a cell reference, or <c>null</c> without one.</summary>
    private static int? ColumnIndex(string r)
    {
        int col = 0; bool any = false;
        foreach (var ch in r)
        {
            if (ch is >= 'A' and <= 'Z') { col = col * 26 + (ch - 'A' + 1); any = true; }
            else if (ch is >= 'a' and <= 'z') { col = col * 26 + (ch - 'a' + 1); any = true; }
            else break;
            if (col > 16_384) return null;
        }
        return any ? col - 1 : null;
    }

    /// <summary>Format a cell's value like calamine's <c>format_cell_to_string</c>. Returns false for empty cells.</summary>
    private static bool TryCellValue(
        XElement c, List<string> shared, ExcelCellFormats formats, out string value)
    {
        value = "";
        string? type = c.Attribute("t")?.Value;

        if (type == "inlineStr")
        {
            var isEl = c.Elements().FirstOrDefault(e => e.Name.LocalName == "is");
            if (isEl is null) return false;
            value = ConcatText(isEl);
            return true;
        }

        var vEl = c.Elements().FirstOrDefault(e => e.Name.LocalName == "v");
        if (vEl is null) return false;
        string raw = vEl.Value;
        // A formula's empty result is only a result when it is an empty string.
        if (raw.Length == 0 && type is null or "n" && c.Elements().Any(e => e.Name.LocalName == "f")) return false;

        switch (type)
        {
            case "s":
                if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx)
                    && idx >= 0 && idx < shared.Count)
                    value = shared[idx];
                else value = "";
                return true;
            case "str":
                value = raw;
                return true;
            case "b":
                value = raw.Trim() == "1" ? "true" : "false";
                return true;
            case "e":
                value = "#ERR: " + raw;
                return true;
            case "d":
                value = raw;
                return true;
            default:
                // Numeric (t absent or "n"): the cell's own format where it has one, and
                // otherwise the value itself.
                if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                {
                    value = formats.Render(CellFormatIndex(c), d) ?? BiffReader.FormatNumber(d);
                }
                else
                {
                    value = raw;
                }
                return true;
        }
    }

    /// <summary>The cell's <c>s</c> attribute: its index into <c>cellXfs</c>, defaulting to the
    /// first entry the way a cell with no style does.</summary>
    private static int CellFormatIndex(XElement c) =>
        int.TryParse(c.Attribute("s")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int s)
            ? s
            : 0;

    // ── styles.xml: numFmts + cellXfs ─────────────────────────────────────────
    /// <summary>
    /// The workbook's number formats and the cell formats that cite them. <c>cellXfs</c> is
    /// positional — a cell's <c>s</c> attribute indexes it — so the order is the file's.
    /// </summary>
    private static ExcelCellFormats ReadCellFormats(OoxmlPackage pkg, bool showAsFormatted)
    {
        var formats = new ExcelCellFormats { ShowAsFormatted = showAsFormatted };
        var xml = pkg.ReadXml("xl/styles.xml");
        if (xml?.Root is null) return formats;

        var numFmts = xml.Root.Elements().FirstOrDefault(e => e.Name.LocalName == "numFmts");
        if (numFmts is not null)
        {
            foreach (var f in numFmts.Elements().Where(e => e.Name.LocalName == "numFmt"))
            {
                if (int.TryParse(f.Attribute("numFmtId")?.Value, NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out int id)
                    && f.Attribute("formatCode")?.Value is { } code)
                    formats.AddCode(id, code);
            }
        }

        var cellXfs = xml.Root.Elements().FirstOrDefault(e => e.Name.LocalName == "cellXfs");
        if (cellXfs is not null)
        {
            foreach (var xf in cellXfs.Elements().Where(e => e.Name.LocalName == "xf"))
            {
                formats.AddCellFormat(
                    int.TryParse(xf.Attribute("numFmtId")?.Value, NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out int id)
                        ? id
                        : 0);
            }
        }

        return formats;
    }

    // ── markdown table (faithful to generate_markdown_and_cells) ───────────────
    internal static string GenerateMarkdown(string name, List<List<string>> cells)
    {
        var sb = new StringBuilder();
        sb.Append("## ").Append(name).Append("\n\n");
        AppendMarkdownTable(sb, cells);
        return sb.ToString();
    }

    internal static void AppendMarkdownTable(StringBuilder sb, List<List<string>> cells)
    {
        if (cells.Count == 0) return;

        int headerLen = cells[0].Count;
        // Header row
        sb.Append("| ");
        for (int i = 0; i < headerLen; i++)
        {
            if (i > 0) sb.Append(" | ");
            AppendCell(sb, cells[0][i]);
        }
        sb.Append(" |\n");
        // Separator
        sb.Append("| ");
        for (int i = 0; i < headerLen; i++)
        {
            if (i > 0) sb.Append(" | ");
            sb.Append("---");
        }
        sb.Append(" |\n");
        // Body
        for (int r = 1; r < cells.Count; r++)
        {
            sb.Append("| ");
            for (int i = 0; i < headerLen; i++)
            {
                if (i > 0) sb.Append(" | ");
                AppendCell(sb, i < cells[r].Count ? cells[r][i] : "");
            }
            sb.Append(" |\n");
        }
    }

    /// <summary>A cell stays on its row: a pipe is escaped and a line break written as one.</summary>
    private static void AppendCell(StringBuilder sb, string cell)
    {
        if (cell.AsSpan().IndexOfAny("|\\\n\r") < 0)
        {
            sb.Append(cell);
            return;
        }
        for (int i = 0; i < cell.Length; i++)
        {
            switch (cell[i])
            {
                case '|': sb.Append("\\|"); break;
                case '\\': sb.Append("\\\\"); break;
                case '\r' when i + 1 < cell.Length && cell[i + 1] == '\n': break;
                case '\r' or '\n': sb.Append("<br>"); break;
                default: sb.Append(cell[i]); break;
            }
        }
    }

    // ── metadata (extract_metadata + office metadata merge) ────────────────────
    private static void ExtractMetadata(OoxmlPackage pkg, ExcelWorkbook wb, List<string> sheetNames, bool officeMetadata)
    {
        int sheetCount = sheetNames.Count;
        wb.Metadata["sheet_count"] = sheetCount.ToString(CultureInfo.InvariantCulture);

        string namesStr;
        if (sheetCount <= 5)
            namesStr = string.Join(", ", sheetNames);
        else
            namesStr = string.Join(", ", sheetNames.Take(5)) + $", ... ({sheetCount} total)";
        wb.Metadata["sheet_names"] = namesStr;

        if (!officeMetadata) return;

        var core = OfficeMetadata.ExtractCore(pkg);
        if (core.Title is not null) wb.Metadata["title"] = core.Title;
        if (core.Creator is not null) { wb.Metadata["creator"] = core.Creator; wb.Metadata["created_by"] = core.Creator; }
        if (core.Subject is not null) wb.Metadata["subject"] = core.Subject;
        if (core.Keywords is not null) wb.Metadata["keywords"] = core.Keywords;
        if (core.Description is not null) wb.Metadata["description"] = core.Description;
        if (core.LastModifiedBy is not null) wb.Metadata["modified_by"] = core.LastModifiedBy;
        if (core.Created is not null) wb.Metadata["created_at"] = core.Created;
        if (core.Modified is not null) wb.Metadata["modified_at"] = core.Modified;
        if (core.Revision is not null) wb.Metadata["revision"] = core.Revision;
        if (core.Category is not null) wb.Metadata["category"] = core.Category;
        if (core.ContentStatus is not null) wb.Metadata["content_status"] = core.ContentStatus;
        if (core.Language is not null) wb.Metadata["language"] = core.Language;

        var app = OfficeMetadata.ExtractApp(pkg);
        var worksheetNames = app.TitlesForHeading("worksheet");
        if (worksheetNames.Count > 0) wb.Metadata["worksheet_names"] = string.Join(", ", worksheetNames);
        if (app.Company is not null) wb.Metadata["organization"] = app.Company;
        if (app.Application is not null) wb.Metadata["application"] = app.Application;
        if (app.AppVersion is not null) wb.Metadata["application_version"] = app.AppVersion;
        // #230: surface the raw DocSecurity integer plus its decoded ECMA-376 flags —
        // XlsxAppProperties never reaches the format metadata, so without this the workbook's
        // protection state is discarded entirely.
        if (app.DocSecurity is { } docSecurity)
        {
            wb.Metadata[OfficeMetadata.DocSecurityKey] = docSecurity.ToString(CultureInfo.InvariantCulture);
            foreach (var (key, value) in OfficeMetadata.DecodeDocSecurityFlags(docSecurity))
                wb.Metadata[key] = value ? "true" : "false";
        }

        foreach (var (k, v) in OfficeMetadata.ExtractCustom(pkg))
            wb.Metadata["custom_" + k] = v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() ?? "" : v.GetRawText();
    }
}
