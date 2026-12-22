using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using XRay.Content.Core;
using XRay.Content.Internal.Excel;
using XRay.Content.Internal.Tables;
using XRay.Content.Types;

namespace XRay.Content.Internal.Ooxml;

/// <summary>One worksheet: name, dense cell grid (null when empty), and pre-rendered markdown.</summary>
public sealed class ExcelSheet
{
    public string Name = "";
    public string Markdown = "";
    public List<List<string>>? TableCells;

    /// <summary>The sheet's shapes, charts, comments and links.</summary>
    internal SheetExtras Extras = new();

    /// <summary>Whether the table-cell limit let none of the sheet's cells in.</summary>
    internal bool LeftOut;
}

/// <summary>A parsed workbook: ordered sheets + a flat string metadata map.</summary>
public sealed class ExcelWorkbook
{
    public List<ExcelSheet> Sheets { get; } = new();
    public Dictionary<string, string> Metadata { get; } = new();
    internal List<ProcessingWarning> Warnings { get; } = new();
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
        Read(content, officeMetadata, numberFormats, SecurityBudget.Default());

    internal static ExcelWorkbook Read(
        ReadOnlySpan<byte> content, bool officeMetadata, bool numberFormats, SecurityBudget budget)
    {
        using var pkg = new OoxmlPackage(content, budget.Limits);
        var wb = new ExcelWorkbook();

        var sheetNames = ReadSheetOrder(pkg);
        var shared = ReadSharedStrings(pkg);
        var formats = numberFormats ? ReadCellFormats(pkg) : ExcelCellFormats.Empty;

        var sheetParts = new SheetParts(pkg, sheetNames.Select(s => s.Name));

        foreach (var (name, target, _) in sheetNames)
        {
            Cancel.ThrowIfRequested();
            var formulas = new FormulaSummary();
            var sheet = ProcessSheet(wb, pkg, name, target, shared, formats, formulas, sheetParts, budget);
            wb.Sheets.Add(sheet);
            if (formulas.Describe() is { } list) wb.Metadata[$"formulas_{name}"] = list;
            if (SheetLinks.Describe(sheet.Extras.Links) is { } links) wb.Metadata[$"hyperlinks_{name}"] = links;
        }

        if (ReadDefinedNames(pkg) is { } definedNames) wb.Metadata["defined_names"] = definedNames;

        ExtractMetadata(pkg, wb, sheetNames.Select(s => s.Name).ToList(), officeMetadata);

        var hidden = sheetNames.Where(s => s.Hidden).Select(s => s.Name).ToList();
        if (hidden.Count > 0) wb.Metadata["hidden_sheets"] = string.Join(", ", hidden);
        return wb;
    }

    // ── workbook.xml: ordered (sheet name → worksheet part path) ───────────────
    private static List<(string Name, string Target, bool Hidden)> ReadSheetOrder(OoxmlPackage pkg)
    {
        var result = new List<(string, string, bool)>();
        var wbXml = pkg.ReadMainXml("xl/workbook.xml");
        if (wbXml?.Root is null) return result;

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
        try
        {
            using var xml = pkg.OpenXml("xl/sharedStrings.xml");
            if (xml is null) return list;
            while (xml.Read())
                if (xml.NodeType == XmlNodeType.Element && xml.LocalName == "si") list.Add(ReadRichText(xml));
        }
        catch (XmlException)
        {
            // The strings before the damage are good, and cells cite them by position.
        }
        catch (SecurityException)
        {
            // Over a limit, which a warning says already. The same goes for the strings before it.
        }
        return list;
    }

    /// <summary>
    /// The text of a string item the reader stands on, runs joined; leaves the reader on its end.
    /// </summary>
    /// <remarks>
    /// A phonetic run (<c>rPh</c>) is the reading of the text beside it, shown as ruby if at all, so
    /// it is not part of the string, as calamine has it too.
    /// </remarks>
    private static string ReadRichText(XmlReader xml)
    {
        if (xml.IsEmptyElement) return "";
        int depth = xml.Depth;
        string? only = null;
        StringBuilder? joined = null;
        bool inText = false;
        int phonetic = -1;
        while (xml.Read() && xml.Depth > depth)
        {
            switch (xml.NodeType)
            {
                case XmlNodeType.Element when xml.LocalName == "t":
                    inText = phonetic < 0 && !xml.IsEmptyElement;
                    break;
                case XmlNodeType.Element when xml.LocalName == "rPh" && phonetic < 0 && !xml.IsEmptyElement:
                    phonetic = xml.Depth;
                    break;
                case XmlNodeType.EndElement:
                    if (xml.LocalName == "t") inText = false;
                    else if (xml.Depth == phonetic) phonetic = -1;
                    break;
                case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace
                    when inText:
                    if (only is null) only = xml.Value;
                    else (joined ??= new StringBuilder(only)).Append(xml.Value);
                    break;
            }
        }
        return joined?.ToString() ?? only ?? "";
    }

    /// <summary>The text inside the element the reader stands on; leaves the reader on its end.</summary>
    private static string ReadText(XmlReader xml)
    {
        if (xml.IsEmptyElement) return "";
        int depth = xml.Depth;
        string text = "";
        while (xml.Read() && xml.Depth > depth)
        {
            if (xml.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace
                or XmlNodeType.Whitespace)
                text = text.Length == 0 ? xml.Value : text + xml.Value;
        }
        return text;
    }

    // ── worksheet → ExcelSheet ─────────────────────────────────────────────────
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

    private static ExcelSheet ProcessSheet(
        ExcelWorkbook wb, OoxmlPackage pkg, string name, string target, List<string> shared,
        ExcelCellFormats formats, FormulaSummary formulas, SheetParts parts, SecurityBudget budget)
    {
        var cells = new SheetCells(budget, name);
        var links = new List<SheetParts.RawLink>();
        try
        {
            using var xml = target.Length > 0 ? pkg.OpenXml(target) : null;
            while (xml is not null && !cells.Truncated && xml.Read())
            {
                if (xml.NodeType != XmlNodeType.Element) continue;
                if (xml.LocalName == "sheetData") ReadCells(xml, shared, formats, formulas, cells, links);
                else if (xml.LocalName == "hyperlink") links.Add(new SheetParts.RawLink(
                    xml.GetAttribute("ref") ?? "", Attribute(xml, "id"),
                    xml.GetAttribute("location"), xml.GetAttribute("display"), null));
            }
        }
        catch (XmlException e)
        {
            // Everything above the damage was read in full, and it is what the reader wants.
            wb.Warnings.Add(new ProcessingWarning
            {
                Source = "excel",
                Message = $"Sheet \"{name}\" is not well-formed XML; the cells before the error were kept: {e.Message}",
            });
        }
        catch (SecurityException)
        {
            // The part is over a limit, which a warning says already, and the cells before it are kept.
        }

        var sheet = new ExcelSheet { Name = name, LeftOut = cells.LeftOut };
        // A sheet the limit kept out altogether is not half shown by its comments.
        if (!cells.LeftOut) sheet.Extras = parts.Read(target, links, cells);
        sheet.TableCells = cells.ToGrid();
        sheet.Markdown = sheet.TableCells is { Count: > 0 } grid
            ? GenerateMarkdown(name, grid)
            : $"## {name}\n\n*Empty sheet*";
        return sheet;
    }

    /// <summary>
    /// Read the rows of a sheet as they stream past, stopping at the cell limit.
    /// </summary>
    /// <remarks>
    /// Streamed because a sheet at the limit is a part of some fifty megabytes, whose element tree
    /// would take twenty times that.
    /// </remarks>
    private static void ReadCells(
        XmlReader xml, List<string> shared, ExcelCellFormats formats, FormulaSummary formulas,
        SheetCells cells, List<SheetParts.RawLink> links)
    {
        if (xml.IsEmptyElement) return;
        int depth = xml.Depth;
        int row = -1, col = -1;
        while (xml.Read() && xml.Depth > depth)
        {
            if (xml.NodeType != XmlNodeType.Element) continue;
            if (xml.LocalName == "row")
            {
                row = RowIndex(xml.GetAttribute("r")) ?? Next(row);
                col = -1;
            }
            else if (xml.LocalName == "c")
            {
                col = ColumnIndex(xml.GetAttribute("r")) ?? Next(col);
                if (!ReadCell(xml, Math.Max(row, 0), col, shared, formats, formulas, cells, links)) return;
            }
        }
    }

    private static int Next(int index) => index == int.MaxValue ? index : index + 1;

    /// <summary>Read the cell the reader stands on. False once the cell limit is reached.</summary>
    private static bool ReadCell(
        XmlReader xml, int row, int col, List<string> shared, ExcelCellFormats formats,
        FormulaSummary formulas, SheetCells cells, List<SheetParts.RawLink> links)
    {
        if (xml.IsEmptyElement) return true;
        string? type = xml.GetAttribute("t");
        string? style = xml.GetAttribute("s");
        string? raw = null, inline = null, link = null;

        int depth = xml.Depth;
        while (xml.Read() && xml.Depth > depth)
        {
            if (xml.NodeType != XmlNodeType.Element) continue;
            switch (xml.LocalName)
            {
                case "v":
                    raw ??= ReadText(xml);
                    break;
                case "is":
                    inline ??= ReadRichText(xml);
                    break;
                case "f":
                {
                    string formula = ReadText(xml);
                    // A shared formula's other cells carry no text and are not formula cells here.
                    if (formula.Length == 0) break;
                    formulas.Add(row, col, formula);
                    link = SheetLinks.FromFormula(formula);
                    break;
                }
            }
        }

        string? value = type == "inlineStr" ? inline : raw is null ? null : CellText(type, raw, style, shared, formats);
        if (value is not null && !cells.Add(row, col, value)) return false;
        if (link is not null)
            links.Add(new SheetParts.RawLink(CellReference.Format(row, col), null, null, value, link));
        return true;
    }

    private static int? RowIndex(string? r) =>
        int.TryParse(r, NumberStyles.None, CultureInfo.InvariantCulture, out int v) && v > 0 ? v - 1 : null;

    private static int? ColumnIndex(string? reference)
    {
        if (reference is null) return null;
        long col = 0;
        foreach (char ch in reference)
        {
            if (!char.IsAsciiLetter(ch)) break;
            col = col * 26 + (char.ToUpperInvariant(ch) - 'A' + 1);
            if (col > int.MaxValue) return null;
        }
        return col == 0 ? null : (int)(col - 1);
    }

    /// <summary>An attribute by its local name, for the ones written in the relationships namespace.</summary>
    private static string? Attribute(XmlReader xml, string localName)
    {
        string? value = null;
        if (xml.MoveToFirstAttribute())
        {
            do
            {
                if (xml.LocalName == localName) { value = xml.Value; break; }
            }
            while (xml.MoveToNextAttribute());
            xml.MoveToElement();
        }
        return value;
    }

    /// <summary>A cell's stored value as text, the way calamine's <c>format_cell_to_string</c> has
    /// it, except that a number goes through its format and an error is the one Excel shows.</summary>
    private static string CellText(
        string? type, string raw, string? style, List<string> shared, ExcelCellFormats formats)
    {
        switch (type)
        {
            case "s":
                return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index)
                    && index >= 0 && index < shared.Count ? shared[index] : "";
            case "b":
                return raw.Trim() == "1" ? "true" : "false";
            case "str" or "e" or "d":
                return raw;
            default:
                // Numeric (t absent or "n"): the cell's own format where it has one.
                if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double number)) return raw;
                // A cell with no style takes the first cell format.
                int xf = int.TryParse(style, NumberStyles.Integer, CultureInfo.InvariantCulture, out int s) ? s : 0;
                return formats.Render(xf, number) ?? ExcelNumberFormat.General(number);
        }
    }

    // ── styles.xml: numFmts + cellXfs ─────────────────────────────────────────
    /// <summary>
    /// The workbook's number formats and the cell formats that cite them. <c>cellXfs</c> is
    /// positional — a cell's <c>s</c> attribute indexes it — so the order is the file's.
    /// </summary>
    private static ExcelCellFormats ReadCellFormats(OoxmlPackage pkg)
    {
        var formats = new ExcelCellFormats();
        var xml = pkg.ReadXml("xl/styles.xml");
        if (xml?.Root is null) return formats;
        formats.Date1904 = UsesDate1904(pkg);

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

    /// <summary>Whether <c>workbookPr</c> selects the 1904 date system.</summary>
    private static bool UsesDate1904(OoxmlPackage pkg) =>
        pkg.ReadXml("xl/workbook.xml")?.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "workbookPr")
            ?.Attribute("date1904")?.Value is "1" or "true" or "on";

    // ── markdown table (faithful to generate_markdown_and_cells) ───────────────
    internal static string GenerateMarkdown(string name, List<List<string>> cells)
    {
        var sb = new StringBuilder();
        sb.Append("## ").Append(name).Append("\n\n");
        if (cells.Count == 0) return sb.ToString();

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
        return sb.ToString();
    }

    private static void AppendCell(StringBuilder sb, string cell)
    {
        if (cell.Contains('|') || cell.Contains('\\'))
        {
            foreach (var ch in cell)
            {
                if (ch == '|') sb.Append("\\|");
                else if (ch == '\\') sb.Append("\\\\");
                else sb.Append(ch);
            }
        }
        else sb.Append(cell);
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
