using System.Globalization;
using System.Text;
using System.Xml.Linq;
using XRay.Content.Core;
using XRay.Content.Internal.Biff;
using XRay.Content.Internal.Excel;
using XRay.Content.Internal.Tables;

namespace XRay.Content.Internal.Ooxml;

/// <summary>
/// Reads the parts a worksheet points at: comments, threaded comments, and the drawing with its
/// shapes, diagrams and charts. Shared by the XLSX and XLSB readers, whose drawings are the same XML.
/// </summary>
internal sealed class SheetParts
{
    /// <summary>
    /// A hyperlink as the sheet states it: a relationship and/or a place in the workbook, or a
    /// ready address when it came from a formula.
    /// </summary>
    internal sealed record RawLink(string Cell, string? RelationshipId, string? Location, string? Label, string? Url);

    /// <summary>The largest drawing, chart or comments part that is read. Their trees are held whole.</summary>
    private const long MaxPartBytes = 64L << 20;

    /// <summary>How deep groups of shapes may nest.</summary>
    private const int MaxGroupDepth = 64;

    private readonly OoxmlPackage _pkg;
    private readonly HashSet<string> _sheetNames;
    private readonly string _workbookPart;
    private Dictionary<string, string>? _people;

    public SheetParts(OoxmlPackage pkg, IEnumerable<string> sheetNames, string workbookPart = "xl/workbook.xml")
    {
        _pkg = pkg;
        _workbookPart = workbookPart;
        _sheetNames = new HashSet<string>(sheetNames, StringComparer.OrdinalIgnoreCase);
    }

    public SheetExtras Read(string sheetPart, List<RawLink> links, SheetCells cells)
    {
        var extras = new SheetExtras();
        if (sheetPart.Length == 0) return extras;
        var rels = _pkg.Relationships(sheetPart);

        ResolveLinks(links, rels, cells, extras);
        ReadComments(rels, extras);
        foreach (var rel in rels.Values.Where(r => !r.External && r.Is("drawing")))
        {
            Cancel.ThrowIfRequested();
            ReadDrawing(rel.Target, extras);
        }
        return extras;
    }

    // ── links ───────────────────────────────────────────────────────────────────

    private static void ResolveLinks(
        List<RawLink> links, Dictionary<string, OoxmlRelationship> rels, SheetCells cells, SheetExtras extras)
    {
        if (links.Count == 0) return;
        var wanted = new Dictionary<(int, int), string>();
        foreach (var link in links)
            if (CellReference.TryParse(link.Cell, out int row, out int col)) wanted[(row, col)] = "";
        foreach (var cell in cells.Cells)
            if (wanted.ContainsKey((cell.Row, cell.Col))) wanted[(cell.Row, cell.Col)] = cell.Text;

        foreach (var link in links)
        {
            string? url = link.Url;
            if (url is null)
            {
                string address = link.RelationshipId is { } id && rels.TryGetValue(id, out var rel) ? rel.Target : "";
                url = string.IsNullOrEmpty(link.Location) ? address : $"{address}#{link.Location}";
            }
            if (url.Length == 0) continue;
            string text = CellReference.TryParse(link.Cell, out int row, out int col) ? wanted[(row, col)] : "";
            extras.Links.Add(SheetLinks.Create(url, text.Length > 0 ? text : link.Label, link.Cell));
        }
    }

    // ── comments ────────────────────────────────────────────────────────────────

    private void ReadComments(Dictionary<string, OoxmlRelationship> rels, SheetExtras extras)
    {
        // A threaded comment is written twice: as itself, and as a note for older versions whose
        // text starts with a notice about upgrading. The note counts only where no thread does.
        var threaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rel in rels.Values.Where(r => !r.External && r.Is("threadedComment")))
        {
            foreach (var c in Descendants(_pkg.ReadXml(rel.Target, MaxPartBytes), "threadedComment"))
            {
                string cell = Attr(c, "ref") ?? "";
                string text = Clean(c.Elements().FirstOrDefault(e => e.Name.LocalName == "text")?.Value);
                threaded.Add(cell);
                if (text.Length > 0) extras.Comments.Add(new SheetComment(cell, Person(Attr(c, "personId")), text));
            }
        }

        foreach (var rel in rels.Values.Where(r => !r.External && r.Is("comments")))
        {
            var notes = rel.Target.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)
                ? XlsbReader.ReadComments(_pkg.ReadBytes(rel.Target))
                : ReadNotes(_pkg.ReadXml(rel.Target, MaxPartBytes));
            foreach (var (cell, author, raw) in notes)
            {
                if (threaded.Contains(cell)) continue;
                string? by = author is null || author.StartsWith("tc={", StringComparison.Ordinal) ? null : author;
                string text = Clean(raw);
                if (text.Length > 0) extras.Comments.Add(SheetComment.Note(cell, by, text));
            }
        }
    }

    private static IEnumerable<(string Cell, string? Author, string Text)> ReadNotes(XDocument? xml)
    {
        var authors = Descendants(xml, "author").Select(a => a.Value).ToList();
        foreach (var c in Descendants(xml, "comment"))
        {
            string? author = int.TryParse(Attr(c, "authorId"), NumberStyles.None, CultureInfo.InvariantCulture, out int i)
                && i < authors.Count ? authors[i] : null;
            var text = new StringBuilder();
            foreach (var t in c.Descendants().Where(e => e.Name.LocalName == "t"))
                if (!t.Ancestors().TakeWhile(a => a != c).Any(a => a.Name.LocalName == "rPh")) text.Append(t.Value);
            yield return (Attr(c, "ref") ?? "", author, text.ToString());
        }
    }

    private string? Person(string? id)
    {
        if (id is null) return null;
        if (_people is null)
        {
            _people = new(StringComparer.OrdinalIgnoreCase);
            foreach (var rel in _pkg.Relationships(_workbookPart).Values.Where(r => !r.External && r.Is("person")))
                foreach (var p in Descendants(_pkg.ReadXml(rel.Target, MaxPartBytes), "person"))
                    if (Attr(p, "id") is { } key && Attr(p, "displayName") is { Length: > 0 } name) _people[key] = name;
        }
        return _people.GetValueOrDefault(id);
    }

    // ── drawings ────────────────────────────────────────────────────────────────

    private void ReadDrawing(string part, SheetExtras extras)
    {
        if (_pkg.ReadXml(part, MaxPartBytes)?.Root is not { } root) return;
        WalkShapes(root, _pkg.Relationships(part), extras, 0);
    }

    private void WalkShapes(XElement parent, Dictionary<string, OoxmlRelationship> rels, SheetExtras extras, int depth)
    {
        if (depth > MaxGroupDepth)
        {
            if (parent.HasElements)
                LimitWarnings.Note("max_shape_depth", "excel",
                    $"Shapes grouped more than {MaxGroupDepth} levels deep were not read.");
            return;
        }
        foreach (var node in parent.Elements())
        {
            Cancel.ThrowIfRequested();
            switch (node.Name.LocalName)
            {
                case "sp" or "cxnSp":
                    ReadShape(node, rels, extras);
                    break;
                case "pic":
                    AddShapeLink(node, null, rels, extras);
                    break;
                case "graphicFrame":
                    AddShapeLink(node, null, rels, extras);
                    ReadGraphic(node, rels, extras);
                    break;
                case "AlternateContent":
                    // The fallback is the same object again for an older reader, or a notice that
                    // it cannot be shown.
                    var choice = Child(node, "Choice") ?? node.Elements().FirstOrDefault();
                    if (choice is not null) WalkShapes(choice, rels, extras, depth + 1);
                    break;
                case "twoCellAnchor" or "oneCellAnchor" or "absoluteAnchor" or "relSizeAnchor" or "absSizeAnchor" or "grpSp":
                    WalkShapes(node, rels, extras, depth + 1);
                    break;
            }
        }
    }

    private void ReadShape(XElement shape, Dictionary<string, OoxmlRelationship> rels, SheetExtras extras)
    {
        string text = ShapeText(shape.Elements().FirstOrDefault(e => e.Name.LocalName == "txBody"));
        AddShapeLink(shape, text, rels, extras);
        // A shape that shows a cell's value repeats a cell that is extracted as one.
        if (text.Length > 0 && !IsWorkbookCell(Attr(shape, "textlink"))) extras.Shapes.Add(text);
    }

    private static void AddShapeLink(
        XElement shape, string? text, Dictionary<string, OoxmlRelationship> rels, SheetExtras extras)
    {
        var properties = shape.Elements().FirstOrDefault(e => e.Name.LocalName.StartsWith("nv", StringComparison.Ordinal))
            ?.Elements().FirstOrDefault(e => e.Name.LocalName == "cNvPr");
        var click = properties?.Elements().FirstOrDefault(e => e.Name.LocalName == "hlinkClick");
        if (click is null || Attr(click, "id") is not { } id || !rels.TryGetValue(id, out var rel)) return;
        // Without TargetMode="External" only a place in this workbook makes sense.
        if (rel.Target.Length == 0 || (!rel.External && !rel.Target.Contains('#'))) return;
        string url = rel.External ? rel.Target : rel.Target[rel.Target.IndexOf('#')..];
        string? label = string.IsNullOrEmpty(text) ? Attr(properties!, "descr") : text;
        extras.Links.Add(SheetLinks.Create(url, label, null));
    }

    private void ReadGraphic(XElement frame, Dictionary<string, OoxmlRelationship> rels, SheetExtras extras)
    {
        var data = frame.Descendants().FirstOrDefault(e => e.Name.LocalName == "graphicData");
        foreach (var node in data?.Elements() ?? Enumerable.Empty<XElement>())
        {
            if (node.Name.LocalName == "chart" && Attr(node, "id") is { } id
                && rels.TryGetValue(id, out var chart) && !chart.External)
            {
                ReadChart(chart.Target, extras);
            }
            else if (node.Name.LocalName == "relIds" && Attr(node, "dm") is { } dm
                && rels.TryGetValue(dm, out var diagram) && !diagram.External)
            {
                // The points of a diagram's data model; the ones that are only layout hold no text.
                var lines = Descendants(_pkg.ReadXml(diagram.Target, MaxPartBytes), "t")
                    .Where(t => t.Parent?.Name.LocalName == "pt" && Attr(t.Parent, "type") is not "pres")
                    .Select(ShapeText).Where(t => t.Length > 0);
                string text = string.Join("\n", lines);
                if (text.Length > 0) extras.Shapes.Add(text);
            }
        }
    }

    /// <summary>The paragraphs of a DrawingML text body, one per line.</summary>
    private static string ShapeText(XElement? body)
    {
        if (body is null) return "";
        var sb = new StringBuilder();
        foreach (var p in body.Elements().Where(e => e.Name.LocalName == "p"))
        {
            if (sb.Length > 0) sb.Append('\n');
            foreach (var run in p.Elements())
            {
                if (run.Name.LocalName == "br") sb.Append('\n');
                else if (run.Name.LocalName is "r" or "fld")
                    foreach (var t in run.Elements().Where(e => e.Name.LocalName == "t")) sb.Append(t.Value);
            }
        }
        return Clean(sb.ToString());
    }

    // ── charts ──────────────────────────────────────────────────────────────────

    private void ReadChart(string part, SheetExtras extras)
    {
        if (_pkg.ReadXml(part, MaxPartBytes)?.Root is not { } root) return;
        extras.Charts.Add(root.Name.NamespaceName.Contains("chartex", StringComparison.OrdinalIgnoreCase)
            ? ReadExtendedChart(root)
            : ReadClassicChart(root));

        // Text boxes drawn inside the chart are a drawing part of their own.
        var rels = _pkg.Relationships(part);
        foreach (var rel in rels.Values.Where(r => !r.External && r.Is("chartUserShapes")))
            ReadDrawing(rel.Target, extras);
    }

    private SheetChart ReadClassicChart(XElement root)
    {
        var chart = new SheetChart();
        bool date1904 = Child(root, "date1904") is { } flag && Attr(flag, "val") is not ("0" or "false");
        if (Child(root, "chart") is not { } body) return chart;
        chart.Title = ChartText(Child(body, "title"));
        if (Child(body, "plotArea") is not { } plot) return chart;

        foreach (var group in plot.Elements())
        {
            Cancel.ThrowIfRequested();
            if (group.Name.LocalName.EndsWith("Ax", StringComparison.Ordinal))
            {
                chart.AxisTitles.Add(ChartText(Child(group, "title")));
                continue;
            }
            foreach (var ser in group.Elements().Where(e => e.Name.LocalName == "ser"))
            {
                var values = Child(ser, "val") ?? Child(ser, "yVal");
                var series = new ChartSeries { Name = ChartText(Child(ser, "tx")) };
                if (values is not null)
                {
                    ReadPoints(values, series.Values, date1904);
                    series.OnlyInChart = !IsWorkbookCell(values.Descendants().FirstOrDefault(e => e.Name.LocalName == "f")?.Value);
                }
                if ((Child(ser, "cat") ?? Child(ser, "xVal")) is { } categories)
                    ReadPoints(categories, series.Categories, date1904);
                chart.Series.Add(series);

                foreach (var label in ser.Elements().Where(e => e.Name.LocalName == "dLbls")
                             .Elements().Where(e => e.Name.LocalName == "dLbl"))
                {
                    if (Child(label, "tx") is not { } tx) continue;
                    // A field in a label is a place holder ("[CELLRANGE]") for text from the cells.
                    tx.Descendants().Where(e => e.Name.LocalName == "fld").Remove();
                    if (ChartText(tx) is { Length: > 0 } text) chart.Labels.Add(text);
                }
            }
        }
        return chart;
    }

    /// <summary>The cached points under a category or value source, formatted as the chart shows them.</summary>
    private static void ReadPoints(XElement source, SortedDictionary<long, string> points, bool date1904)
    {
        // A multi-level category lists its innermost level first; outer ones are put in front.
        foreach (var cache in source.Descendants().Where(e =>
                     e.Name.LocalName is "strCache" or "numCache" or "strLit" or "numLit" or "lvl"))
        {
            string? code = Child(cache, "formatCode")?.Value;
            foreach (var pt in cache.Elements().Where(e => e.Name.LocalName == "pt"))
            {
                if (!long.TryParse(Attr(pt, "idx"), NumberStyles.None, CultureInfo.InvariantCulture, out long at)) continue;
                string raw = Child(pt, "v")?.Value ?? "";
                if (cache.Name.LocalName.StartsWith("num", StringComparison.Ordinal)
                    && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double number))
                    raw = ExcelNumberFormat.Apply(Attr(pt, "formatCode") ?? code, number, date1904)
                        ?? ExcelNumberFormat.General(number);
                points[at] = points.TryGetValue(at, out var inner) ? $"{raw} {inner}" : raw;
            }
        }
    }

    /// <summary>A title or series name: rich text, or the cached text of the cell it shows.</summary>
    private static string ChartText(XElement? source)
    {
        if (source is null) return "";
        var rich = source.DescendantsAndSelf().FirstOrDefault(e => e.Name.LocalName == "rich");
        if (rich is not null) return OneLine(ShapeText(rich));
        var cache = source.Descendants().FirstOrDefault(e => e.Name.LocalName is "strCache" or "numCache");
        if (cache is not null)
            return OneLine(string.Join(" ", cache.Descendants().Where(e => e.Name.LocalName == "v").Select(v => v.Value)));
        return OneLine(Child(source, "v")?.Value ?? "");
    }

    /// <summary>The chart kinds added since Excel 2016 (waterfall, sunburst, ...), whose XML is its own.</summary>
    private SheetChart ReadExtendedChart(XElement root)
    {
        var chart = new SheetChart();
        var data = new Dictionary<string, XElement>();
        foreach (var d in Child(root, "chartData")?.Elements().Where(e => e.Name.LocalName == "data") ?? Enumerable.Empty<XElement>())
            data[Attr(d, "id") ?? ""] = d;

        if (Child(root, "chart") is not { } body) return chart;
        chart.Title = ExtendedText(Child(body, "title"));
        foreach (var axis in body.Descendants().Where(e => e.Name.LocalName == "axis"))
            chart.AxisTitles.Add(ExtendedText(Child(axis, "title")));
        foreach (var ser in body.Descendants().Where(e => e.Name.LocalName == "series"))
        {
            var series = new ChartSeries { Name = ExtendedText(Child(ser, "tx")) };
            if (Child(ser, "dataId") is { } id && data.TryGetValue(Attr(id, "val") ?? "", out var source))
            {
                foreach (var dim in source.Elements())
                {
                    bool numeric = dim.Name.LocalName == "numDim";
                    if (!numeric && dim.Name.LocalName != "strDim") continue;
                    if (numeric) series.OnlyInChart = !IsWorkbookCell(Child(dim, "f")?.Value);
                    foreach (var pt in dim.Descendants().Where(e => e.Name.LocalName == "pt"))
                    {
                        if (!long.TryParse(Attr(pt, "idx"), NumberStyles.None, CultureInfo.InvariantCulture, out long at)) continue;
                        (numeric ? series.Values : series.Categories)[at] = pt.Value;
                    }
                }
            }
            chart.Series.Add(series);
        }
        return chart;
    }

    private static string ExtendedText(XElement? source)
    {
        if (source is null) return "";
        var rich = source.Descendants().FirstOrDefault(e => e.Name.LocalName == "rich");
        string text = rich is null ? "" : ShapeText(rich);
        if (text.Length == 0) text = source.Descendants().FirstOrDefault(e => e.Name.LocalName == "v")?.Value ?? "";
        return OneLine(text);
    }

    // ── helpers ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Whether a formula names cells of this workbook, which are extracted as cells. A reference
    /// into another file (<c>[1]Sheet1!A1</c>), to a deleted range, or to nothing at all does not.
    /// </summary>
    private bool IsWorkbookCell(string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference)) return false;
        string r = reference.Trim().TrimStart('=', '(').Replace("[0]", "", StringComparison.Ordinal);
        if (r.Contains('[') || r.Contains("#REF!", StringComparison.OrdinalIgnoreCase)) return false;
        string sheet;
        if (r.StartsWith('\''))
        {
            int close = 1;
            while (close < r.Length && (r[close] != '\'' || (close + 1 < r.Length && r[close + 1] == '\'')))
                close += r[close] == '\'' ? 2 : 1;
            if (close >= r.Length) return false;
            sheet = r[1..close].Replace("''", "'", StringComparison.Ordinal);
        }
        else
        {
            int bang = r.IndexOf('!');
            // No sheet: the drawing's own sheet, or a defined name.
            if (bang < 0) return true;
            sheet = r[..bang];
        }
        // The file's own name stands before a defined name: 'Book1.xlsx'!Sales.
        return sheet.Length == 0 || _sheetNames.Contains(sheet) || sheet.Contains(".xl", StringComparison.OrdinalIgnoreCase);
    }

    private static XElement? Child(XElement parent, string name) =>
        parent.Elements().FirstOrDefault(e => e.Name.LocalName == name);

    private static IEnumerable<XElement> Descendants(XDocument? xml, string name) =>
        xml?.Root?.Descendants().Where(e => e.Name.LocalName == name) ?? Enumerable.Empty<XElement>();

    private static string? Attr(XElement e, string name) =>
        e.Attributes().FirstOrDefault(a => a.Name.LocalName == name && !a.IsNamespaceDeclaration)?.Value;

    private static string Clean(string? text) =>
        (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Replace("_x000D_", "").Trim();

    private static string OneLine(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
