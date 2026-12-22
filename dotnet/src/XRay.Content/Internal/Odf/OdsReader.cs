// Ported from calamine 0.35's `ods.rs` (`read_table` / `read_row` / `get_range` / `get_datatype`),
// reading the sheets as a stream instead of a tree.

using System.Globalization;
using XRay.Content.Internal.Archive;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using XRay.Content.Core;
using XRay.Content.Internal.Excel;
using XRay.Content.Internal.Ooxml;
using XRay.Content.Internal.Tables;
using XRay.Content.Types;

namespace XRay.Content.Internal.Odf;

/// <summary>Reads the sheets of an OpenDocument spreadsheet.</summary>
/// <remarks>
/// <para>
/// Cells come out as calamine has them, with these differences. White space follows OpenDocument's
/// rule, so the line breaks and indentation of a pretty-printed <c>content.xml</c> are not text. A
/// formula error reads as the error the cell shows (<c>#DIV/0!</c>), not as nothing. A cell's
/// annotation and the shapes anchored to it are kept apart from its value: calamine drops the
/// first and mixes the second into the text of string cells only. A formula saved without a result
/// reads as the formula.
/// </para>
/// <para>
/// A cell or row may say it repeats, and a count larger than a sheet is read as one that fills it. Repeats of a blank only move the
/// position on; repeats of a value are written out, each one charged to the table-cell limit.
/// </para>
/// </remarks>
internal static class OdsReader
{
    /// <summary>How deep markup may nest inside one cell.</summary>
    internal const int MaxDepth = 256;

    /// <summary>The largest embedded object that is read, whose tree is held whole.</summary>
    private const long MaxObjectBytes = 64L << 20;

    private const int MaxRows = 1_048_576, MaxColumns = 16_384;

    public static ExcelWorkbook Read(byte[] bytes, SecurityLimits? limits, SecurityBudget budget)
    {
        using var archive = new ZipPackage(bytes, limits);
        var entry = archive.GetEntry("content.xml")
            ?? throw new InvalidDataException("ODS archive missing content.xml");

        var workbook = new ExcelWorkbook();
        var sheets = workbook.Sheets;
        // Whether a sheet is shown is a property of its style, and the styles come before the sheets.
        var hiddenStyles = new HashSet<string>(StringComparer.Ordinal);
        string? style = null;
        // The settings XDocument.Load uses.
        using var xml = XmlReader.Create(entry.Open(), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Parse,
            XmlResolver = null,
            MaxCharactersFromEntities = 10_000_000,
            CloseInput = true,
        });
        try
        {
            while (xml.Read())
            {
                if (xml.NodeType != XmlNodeType.Element) continue;
                if (xml.LocalName == "style") style = Attribute(xml, "name");
                else if (xml.LocalName == "table-properties" && style is not null && Attribute(xml, "display") == "false")
                    hiddenStyles.Add(style);
                if (xml.LocalName != "table" || !xml.NamespaceURI.Contains("table", StringComparison.Ordinal)) continue;
                bool hidden = Attribute(xml, "style-name") is { } own && hiddenStyles.Contains(own);
                var table = new SheetReader(archive, Attribute(xml, "name") ?? "", budget);
                try { table.Read(xml); }
                finally { sheets.Add(table.Finish(hidden, workbook.Warnings)); }
            }
        }
        catch (XmlException e) when (sheets.Any(s => s.TableCells is { Count: > 0 }))
        {
            workbook.Warnings.Add(new ProcessingWarning
            {
                Source = "excel",
                Message = $"content.xml is not well-formed; the cells before the error were kept: {e.Message}",
            });
        }
        // Over the unpacked size the cells before it are kept too; the warning is recorded already.
        catch (SecurityException) when (sheets.Any(s => s.TableCells is { Count: > 0 })) { }
        return workbook;
    }

    /// <summary>Equal cells side by side: their value, or the formula of cells saved without one.</summary>
    private readonly record struct Run(string? Text, string? Formula, int Count);

    private sealed class SheetReader(ZipPackage archive, string name, SecurityBudget budget)
    {
        private readonly SheetCells _cells = new(budget, name);
        private readonly SheetExtras _extras = new();

        public void Read(XmlReader xml)
        {
            if (xml.IsEmptyElement) return;
            int depth = xml.Depth;
            long row = 0;
            // Rows also sit in header-row and outline-group elements, to any depth.
            while (xml.Read() && xml.Depth > depth)
            {
                Cancel.ThrowIfRequested();
                if (xml.NodeType != XmlNodeType.Element) continue;
                if (_cells.Truncated) continue;
                if (xml.LocalName == "table-row") ReadRow(xml, ref row);
                else if (xml.LocalName == "shapes" && XNode.ReadFrom(xml) is XElement shapes)
                {
                    WalkDrawing(shapes, 0);
                    // ReadFrom moved on to the next node, which Read above would skip.
                    if (xml.Depth <= depth) break;
                    if (xml.NodeType == XmlNodeType.Element && xml.LocalName == "table-row") ReadRow(xml, ref row);
                }
            }
        }

        public ExcelSheet Finish(bool hidden, List<ProcessingWarning> warnings)
        {
            var sheet = new ExcelSheet { Name = name, Hidden = hidden, LeftOut = _cells.LeftOut };
            if (!_cells.LeftOut) sheet.Extras = _extras;
            sheet.TableCells = _cells.ToGrid(warnings);
            return sheet;
        }

        private void ReadRow(XmlReader xml, ref long row)
        {
            long repeat = Repeat(Attribute(xml, "number-rows-repeated"), MaxRows);
            var runs = new List<Run>();
            if (!xml.IsEmptyElement)
            {
                int depth = xml.Depth;
                long col = 0;
                xml.Read();
                while (xml.Depth > depth)
                {
                    if (xml.NodeType == XmlNodeType.None) break;
                    if (xml.NodeType != XmlNodeType.Element || xml.LocalName is not ("table-cell" or "covered-table-cell"))
                    {
                        // Cells may sit in column-group elements; step into those.
                        if (!xml.Read()) break;
                        continue;
                    }
                    int count = Repeat(Attribute(xml, "number-columns-repeated"), MaxColumns);
                    string? text = null, formula = null;
                    if (xml.IsEmptyElement && !xml.HasAttributes) xml.Read();
                    else if (XNode.ReadFrom(xml) is XElement cell)
                        text = ReadCell(cell, (int)Math.Min(row, int.MaxValue), (int)Math.Min(col, int.MaxValue), out formula);
                    runs.Add(new Run(text, formula, count));
                    col += count;
                }
            }

            if (runs.Any(r => r.Text is not null || r.Formula is not null)) PlaceRepeated(row, repeat, runs);
            row = Math.Min(row + repeat, int.MaxValue);
        }

        /// <summary>
        /// Writes a row as often as it is repeated. Only filled cells count towards a limit, so the
        /// others must not cost anything per repetition: a short file can repeat a row of thousands of
        /// empty ones a million times, over and over.
        /// </summary>
        private void PlaceRepeated(long row, long repeat, List<Run> runs)
        {
            var filled = new List<(long Col, Run Run)>();
            long firstBlank = -1, lastBlank = -1, col = 0;
            foreach (var run in runs)
            {
                if (run.Text is { Length: 0 })
                {
                    if (firstBlank < 0) firstBlank = col;
                    lastBlank = col + run.Count - 1;
                }
                else if (run.Text is not null || run.Formula is not null) filled.Add((col, run));
                col += run.Count;
            }

            long end = Math.Min(row + repeat, int.MaxValue);
            bool widens = firstBlank >= 0 && end > row;
            // An empty string is a cell to calamine: it widens the used range.
            if (widens) _cells.Add((int)row, (int)Math.Min(firstBlank, int.MaxValue), "");
            if (filled.Count > 0)
                for (long r = row; r < end; r++)
                    if (!Place((int)r, filled)) return;
            if (widens) _cells.Add((int)(end - 1), (int)Math.Min(lastBlank, int.MaxValue), "");
        }

        private bool Place(int row, List<(long Col, Run Run)> filled)
        {
            Cancel.ThrowIfRequested();
            foreach (var (col, run) in filled)
                for (long c = 0; c < run.Count && col + c < int.MaxValue; c++)
                    if (!(run.Text is { } text
                            ? _cells.Add(row, (int)(col + c), text)
                            : _cells.AddFormulaWithoutResult(row, (int)(col + c), run.Formula!))) return false;
            return true;
        }

        // ── one cell ────────────────────────────────────────────────────────────

        /// <summary>
        /// A cell's value, null when it has none (calamine's <c>Data::Empty</c>). Its annotation,
        /// links and shapes go to the sheet. <paramref name="unsaved"/> is the formula of a cell that
        /// holds no result.
        /// </summary>
        private string? ReadCell(XElement cell, int row, int col, out string? unsaved)
        {
            string? value = null, type = null, formula = null;
            bool error = false;
            foreach (var a in cell.Attributes())
            {
                if (a.Name.NamespaceName.Length == 0 || a.IsNamespaceDeclaration) continue;
                switch (a.Name.LocalName)
                {
                    case "value":
                        value ??= double.TryParse(a.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)
                            ? ExcelNumberFormat.General(d) : a.Value;
                        break;
                    case "string-value" or "date-value":
                        value ??= a.Value;
                        break;
                    case "time-value":
                        value ??= "DURATION: " + a.Value;
                        break;
                    case "boolean-value":
                        value ??= a.Value is "TRUE" or "true" ? "true" : "false";
                        break;
                    case "value-type":
                        // calcext repeats the type, and is the one that knows about errors.
                        if (a.Value == "error") error = true;
                        else type ??= a.Value;
                        break;
                    case "formula":
                        formula = a.Value;
                        break;
                }
            }

            var links = new List<(string Url, string Text)>();
            string shown = cell.HasElements ? CellText(cell, row, col, links) : "";
            if (value is null && type == "string") value = shown;
            // LibreOffice writes a failed formula as an empty string whose paragraph is the error.
            else if (shown.Length > 0 && (error || value is { Length: 0 } || (value is null && formula is not null))) value = shown;
            unsaved = value is null && formula is { Length: > 0 } ? formula : null;

            string at = CellReference.Format(row, col);
            foreach (var (url, text) in links) _extras.Links.Add(SheetLinks.Create(url, text, at));
            // The formula's own prefix ("of:") comes before its equals sign.
            if (formula is not null && formula.IndexOf('=') is >= 0 and var eq
                && SheetLinks.FromFormula(formula[eq..]) is { } target)
                _extras.Links.Add(SheetLinks.Create(target, value, at));
            return value;
        }

        private string CellText(XElement cell, int row, int col, List<(string, string)> links)
        {
            var paragraphs = new List<string>();
            CollectParagraphs(cell, paragraphs, links, row, col, 0);
            return string.Join("\n", paragraphs);
        }

        private void CollectParagraphs(
            XElement node, List<string> paragraphs, List<(string, string)> links, int row, int col, int depth)
        {
            if (depth > MaxDepth)
            {
                if (node.HasElements) OdsText.NoteTooDeep();
                return;
            }
            foreach (var child in node.Elements())
            {
                if (child.Name.LocalName is "p" or "h") paragraphs.Add(OdsText.Paragraph(child, links));
                else if (child.Name.LocalName == "annotation") ReadAnnotation(child, row, col);
                else if (IsDrawing(child)) WalkDrawingNode(child, 0);
                else CollectParagraphs(child, paragraphs, links, row, col, depth + 1);
            }
        }

        private void ReadAnnotation(XElement annotation, int row, int col)
        {
            string text = string.Join("\n", annotation.Descendants()
                .Where(e => e.Name.LocalName is "p" or "h")
                .Select(p => OdsText.Paragraph(p, null))).Trim();
            string? author = annotation.Elements().FirstOrDefault(e => e.Name.LocalName == "creator")?.Value.Trim();
            if (text.Length > 0) _extras.Comments.Add(new SheetComment(CellReference.Format(row, col), author, text));
        }

        // ── shapes ──────────────────────────────────────────────────────────────

        private static bool IsDrawing(XElement e) =>
            e.Name.NamespaceName.Contains(":drawing:", StringComparison.Ordinal)
            || e.Name.NamespaceName.Contains(":dr3d:", StringComparison.Ordinal);

        private void WalkDrawing(XElement parent, int depth)
        {
            if (depth > MaxDepth)
            {
                if (parent.HasElements) OdsText.NoteTooDeep();
                return;
            }
            foreach (var child in parent.Elements().Where(IsDrawing)) WalkDrawingNode(child, depth);
        }

        private void WalkDrawingNode(XElement shape, int depth)
        {
            Cancel.ThrowIfRequested();
            if (shape.Name.LocalName == "object")
            {
                ReadObject(shape.Attributes().FirstOrDefault(a => a.Name.LocalName == "href")?.Value);
                return;
            }
            var links = new List<(string Url, string Text)>();
            string text = string.Join("\n", shape.Elements().Where(e => e.Name.LocalName is "p" or "h" or "list")
                .SelectMany(e => e.Name.LocalName == "list" ? e.Descendants().Where(p => p.Name.LocalName is "p" or "h") : [e])
                .Select(p => OdsText.Paragraph(p, links))).Trim();
            if (text.Length > 0) _extras.Shapes.Add(text);
            foreach (var (url, label) in links) _extras.Links.Add(SheetLinks.Create(url, label, null));
            WalkDrawing(shape, depth + 1);
        }

        /// <summary>An embedded chart, for its titles. Its numbers are the sheet's own.</summary>
        private void ReadObject(string? href)
        {
            if (string.IsNullOrEmpty(href)) return;
            string part = (href.StartsWith("./", StringComparison.Ordinal) ? href[2..] : href).TrimEnd('/') + "/content.xml";
            if (archive.GetEntry(part) is not { } entry) return;
            XDocument xml;
            try
            {
                using var input = entry.Open();
                using var buffer = new MemoryStream();
                if (!Cancel.CopyBounded(input, buffer, MaxObjectBytes))
                {
                    LimitWarnings.NoteItem("max_part_size", "excel",
                        $"Charts and drawings larger than {LimitWarnings.Number(MaxObjectBytes)} bytes were not read", part);
                    return;
                }
                buffer.Position = 0;
                xml = XDocument.Load(buffer, LoadOptions.PreserveWhitespace);
            }
            catch (Exception e) when (e is InvalidDataException or XmlException or SecurityException && Cancel.NotCancelling) { return; }

            var chart = xml.Descendants().FirstOrDefault(e =>
                e.Name.LocalName == "chart" && e.Name.NamespaceName.Contains(":chart:", StringComparison.Ordinal));
            if (chart is null) return;
            string Title(XElement parent, string kind) => string.Join(" ", parent.Elements()
                .Where(e => e.Name.LocalName == kind).Elements()
                .Where(e => e.Name.LocalName == "p").Select(p => OdsText.Paragraph(p, null))).Trim();
            var found = new SheetChart { Title = Title(chart, "title") };
            if (Title(chart, "subtitle") is { Length: > 0 } subtitle)
                found.Title = found.Title.Length == 0 ? subtitle : $"{found.Title}: {subtitle}";
            foreach (var axis in chart.Descendants().Where(e => e.Name.LocalName == "axis"))
                found.AxisTitles.Add(Title(axis, "title"));
            _extras.Charts.Add(found);
        }
    }

    private static int Repeat(string? value, int max) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) && n > 0 ? (int)Math.Min(n, max) : 1;

    private static string? Attribute(XmlReader xml, string localName)
    {
        string? value = null;
        if (xml.MoveToFirstAttribute())
        {
            do
            {
                if (xml.LocalName == localName && xml.Prefix != "xmlns") { value = xml.Value; break; }
            }
            while (xml.MoveToNextAttribute());
            xml.MoveToElement();
        }
        return value;
    }
}

/// <summary>Text of an OpenDocument paragraph under the format's white space rules.</summary>
internal static class OdsText
{
    internal static void NoteTooDeep() =>
        LimitWarnings.Note("max_cell_depth", "excel",
            $"Content nested more than {OdsReader.MaxDepth} levels deep inside a cell was not read.");

    /// <summary>
    /// White space in the file collapses to one space and none at the start; the spaces, tabs and
    /// breaks an author typed are elements. Links met on the way are added to <paramref name="links"/>.
    /// </summary>
    public static string Paragraph(XElement p, List<(string Url, string Text)>? links)
    {
        var sb = new StringBuilder();
        bool space = true;
        Walk(p, sb, ref space, links, 0);
        return sb.ToString();
    }

    private static void Walk(
        XElement node, StringBuilder sb, ref bool afterSpace, List<(string, string)>? links, int depth)
    {
        if (depth > OdsReader.MaxDepth)
        {
            if (!node.IsEmpty) NoteTooDeep();
            return;
        }
        foreach (var child in node.Nodes())
        {
            if (child is XText text)
            {
                foreach (char c in text.Value)
                {
                    if (c is ' ' or '\t' or '\r' or '\n')
                    {
                        if (!afterSpace) sb.Append(' ');
                        afterSpace = true;
                    }
                    else
                    {
                        sb.Append(c);
                        afterSpace = false;
                    }
                }
                continue;
            }
            if (child is not XElement e) continue;
            switch (e.Name.LocalName)
            {
                case "s":
                {
                    string? count = e.Attributes().FirstOrDefault(a => a.Name.LocalName == "c")?.Value;
                    sb.Append(' ', int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out int n)
                        ? Math.Clamp(n, 0, 4096) : 1);
                    afterSpace = false;
                    break;
                }
                case "tab":
                    sb.Append('\t');
                    afterSpace = false;
                    break;
                case "line-break":
                    sb.Append('\n');
                    afterSpace = true;
                    break;
                case "annotation":
                    break;
                case "a":
                {
                    int start = sb.Length;
                    Walk(e, sb, ref afterSpace, links, depth + 1);
                    string? url = e.Attributes().FirstOrDefault(a => a.Name.LocalName == "href")?.Value;
                    if (!string.IsNullOrEmpty(url)) links?.Add((url, sb.ToString(start, sb.Length - start)));
                    break;
                }
                default:
                    Walk(e, sb, ref afterSpace, links, depth + 1);
                    break;
            }
        }
    }
}
