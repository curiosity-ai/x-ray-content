using System.Globalization;
using System.Xml.Linq;

namespace XRay.Content.Internal.Ooxml;

/// <summary>
/// What Word and PowerPoint files share: relationships between parts, and the text of the drawings that live in a
/// part of their own (charts, SmartArt).
/// </summary>
internal static class OoxmlParts
{
    public const string ChartNamespace = "http://schemas.openxmlformats.org/drawingml/2006/chart";
    public const string DiagramNamespace = "http://schemas.openxmlformats.org/drawingml/2006/diagram";
    public const string DrawingMlNamespace = "http://schemas.openxmlformats.org/drawingml/2006/main";
    public const string RelationshipsNamespace = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    // The ISO Strict transitional pair of each namespace differs only in its prefix.
    private const string StrictPrefix = "http://purl.oclc.org/ooxml/";
    private const string TransitionalPrefix = "http://schemas.openxmlformats.org/";

    /// <summary>
    /// One relationship of a part. <c>Target</c> is a part name unless the relationship is <c>External</c>;
    /// <c>Declared</c> is the target as the file writes it.
    /// </summary>
    public readonly record struct Relationship(string Id, string Type, string Target, string Declared, bool External);

    /// <summary>The relationships a part declares, in file order, their targets resolved to part names.</summary>
    public static List<Relationship> RelationshipsOf(OoxmlPackage pkg, string part)
    {
        var result = new List<Relationship>();
        int slash = part.LastIndexOf('/');
        var root = pkg.ReadXml($"{part[..(slash + 1)]}_rels/{part[(slash + 1)..]}.rels")?.Root;
        if (root is null) return result;
        foreach (var r in root.Elements().Where(e => e.Name.LocalName == "Relationship"))
        {
            string? id = r.Attribute("Id")?.Value, target = r.Attribute("Target")?.Value;
            if (id is null || target is null) continue;
            bool external = r.Attribute("TargetMode")?.Value == "External";
            result.Add(new Relationship(
                id, r.Attribute("Type")?.Value ?? "", external ? target : ResolveTarget(part, target), target, external));
        }
        return result;
    }

    /// <summary>
    /// The part a relationship target names. ISO 29500-2 makes it a URI reference resolved against the part that
    /// declares it, so it may be absolute (<c>/ppt/charts/chart1.xml</c>) or climb any number of folders.
    /// </summary>
    public static string ResolveTarget(string part, string target)
    {
        int cut = target.IndexOfAny(['#', '?']);
        if (cut >= 0) target = target[..cut];
        target = target.Replace('\\', '/');

        var path = new List<string>();
        if (!target.StartsWith('/')) path.AddRange(part.Split('/')[..^1]);
        foreach (var segment in target.Split('/'))
        {
            if (segment is "" or ".") continue;
            if (segment != "..") path.Add(segment);
            else if (path.Count > 0) path.RemoveAt(path.Count - 1);
        }
        return string.Join('/', path);
    }

    /// <summary>
    /// The relationship id of the chart or SmartArt data a drawing shows, or null when it shows neither.
    /// </summary>
    public static (string RelId, bool IsChart)? DrawnPart(XElement drawing)
    {
        foreach (var data in drawing.Descendants().Where(n => n.Name.LocalName == "graphicData"))
        {
            foreach (var child in data.Elements())
            {
                bool isChart = child.Name.LocalName == "chart" && Is(child.Name.NamespaceName, ChartNamespace);
                bool isDiagram = child.Name.LocalName == "relIds" && Is(child.Name.NamespaceName, DiagramNamespace);
                if (!isChart && !isDiagram) continue;
                string wanted = isChart ? "id" : "dm";
                string? relId = child.Attributes().FirstOrDefault(a =>
                    a.Name.LocalName == wanted && Is(a.Name.NamespaceName, RelationshipsNamespace))?.Value;
                if (relId is not null) return (relId, isChart);
            }
        }
        return null;
    }

    private static bool Is(string actual, string transitional) =>
        actual == transitional
        || (actual.StartsWith(StrictPrefix, StringComparison.Ordinal)
            && actual[StrictPrefix.Length..] == transitional[TransitionalPrefix.Length..].Replace("/2006/", "/"));

    /// <summary>
    /// A chart part's title followed by every cached value, which together are the only text a
    /// chart carries — the plotted geometry itself is not text.
    /// </summary>
    public static string? ChartText(XDocument chart)
    {
        var parts = new List<string>();

        var titleNode = chart.Descendants()
            .FirstOrDefault(n => n.Name.LocalName == "title" && Is(n.Name.NamespaceName, ChartNamespace));
        if (titleNode is not null)
        {
            string title = string.Concat(titleNode.Descendants()
                .Where(n => n.Name.LocalName == "t" && Is(n.Name.NamespaceName, DrawingMlNamespace))
                .Select(n => n.Value));
            if (title.Trim().Length != 0) parts.Add(title);
        }

        var values = chart.Descendants()
            .Where(n => n.Name.LocalName == "v" && Is(n.Name.NamespaceName, ChartNamespace))
            .Select(ChartValue)
            .Where(v => v.Length != 0)
            .ToList();
        if (values.Count != 0) parts.Add(string.Join(", ", values));

        return parts.Count == 0 ? null : string.Join("\n", parts);
    }

    /// <summary>A cached value without the digits binary storage adds to a number. Categories and series
    /// names stay as written. Rust: <c>chart_numbers::value_text</c>.</summary>
    private static string ChartValue(XElement value)
    {
        string text = value.Value.Trim();
        bool numeric = false;
        foreach (var ancestor in value.Ancestors().Where(a => Is(a.Name.NamespaceName, ChartNamespace)))
        {
            if (ancestor.Name.LocalName is "cat" or "tx") return text;
            numeric |= ancestor.Name.LocalName is "numCache" or "numLit";
        }
        return numeric && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double number)
            && double.IsFinite(number) && NumberText.RoundTo15Digits(number) is var rounded && double.IsFinite(rounded)
            ? NumberText.Shortest(rounded)
            : text;
    }

    /// <summary>Every diagram node's text; each lives in a normal DrawingML run body.</summary>
    public static string? DiagramText(XDocument diagram)
    {
        var texts = diagram.Descendants()
            .Where(n => n.Name.LocalName == "t" && Is(n.Name.NamespaceName, DrawingMlNamespace))
            .Select(n => n.Value.Trim())
            .Where(t => t.Length != 0)
            .ToList();
        return texts.Count == 0 ? null : string.Join("\n", texts);
    }
}
