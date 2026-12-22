// Ported from Rust `crates/xberg/src/extractors/gml.rs`.

using System.Xml.Linq;
using XRay.Content.Core;
using XRay.Content.Types;
using static XRay.Content.Internal.Geo.SummaryText;

namespace XRay.Content.Extractors;

/// <summary>
/// GML 2, 3.1 and 3.2, WFS responses included: reference systems, envelope, counts of feature and geometry types and a
/// table of features, then the text of the whole file as the XML extractor reads it. Coordinates are not listed.
/// </summary>
public sealed class GmlExtractor : IExtractor
{
    private const string Source = "gml";
    private const int MaxFeatures = 1000, MaxTypes = 1000, MaxReferenceSystems = 100, MaxProperties = 20;

    private static readonly HashSet<string> Geometries =
    [
        "Point", "LineString", "LinearRing", "Polygon", "Curve", "Surface", "MultiPoint", "MultiLineString", "MultiPolygon",
        "MultiCurve", "MultiSurface", "MultiGeometry", "Box",
    ];

    public IEnumerable<string> SupportedMimeTypes => [Mime.GmlMimeType];

    public int Priority => 60;

    private static bool IsGmlNamespace(string name) => name is "http://www.opengis.net/gml" or "http://www.opengis.net/gml/3.2";
    private static bool IsGml(XElement node) => IsGmlNamespace(node.Name.NamespaceName);
    private static bool IsGeometry(XElement node) => IsGml(node) && Geometries.Contains(node.Name.LocalName);

    private static string? ClippedText(XElement? node) =>
        node is not null && GpxExtractor.OwnText(node) is { } text && Clip(text) is { Length: > 0 } clipped ? clipped : null;

    private static string? GmlText(XElement node, string name) =>
        ClippedText(node.Elements().FirstOrDefault(e => IsGml(e) && e.Name.LocalName == name));

    private static string Id(XElement node) =>
        node.Attributes().FirstOrDefault(a => a.Name.LocalName == "id" && (a.Name.NamespaceName.Length == 0 || IsGmlNamespace(a.Name.NamespaceName)))
            is { } id ? Clip(id.Value) : "";

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        // The streaming reader applies the limits before the document is built as a tree.
        var fullText = new XmlExtractor().Extract(content, "application/xml", config);
        var root = XmlLimits.Parse(SourceText.DecodeXml(content).Text, LoadOptions.PreserveWhitespace, config.SecurityLimits).Root!;

        bool found = false;
        int visited = 0;
        var systems = new SortedSet<string>(StringComparer.Ordinal);
        var geometryCounts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        XElement? envelope = null;
        foreach (var node in root.DescendantsAndSelf())
        {
            Cancel.Every(visited++, 0xFFF);
            if (node.Attribute("srsName") is { } system && systems.Count < MaxReferenceSystems) systems.Add(Clip(system.Value));
            if (!IsGml(node)) continue;
            found = true;
            if (IsGeometry(node)) Count(geometryCounts, node.Name.LocalName);
            if (node.Name.LocalName is "Envelope" or "Box") envelope ??= node;
        }
        if (!found) throw new InvalidDataException($"Not a GML document: no element of the GML namespace under root `{root.Name.LocalName}`");

        var features = Features(root);
        var typeCounts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var feature in features) Count(typeCounts, feature.Name.LocalName);

        var budget = SecurityBudget.FromConfig(config);
        var builder = new InternalDocumentBuilder("gml");
        builder.SetMimeType(mimeType);
        string? name = GmlText(root, "name"), description = GmlText(root, "description");
        var (lower, upper) = Corners(envelope);

        builder.PushTitle(name ?? "GML document", null, null);
        if (description is not null) builder.PushParagraph(description, new(), null, null);
        var entries = new List<(string, string)> { ("Root element", root.Name.LocalName) };
        if (systems.Count > 0) entries.Add(("Reference system", systems.Min!));
        if (lower is not null && upper is not null) entries.Add(("Envelope", $"{lower} to {upper}"));
        entries.Add(("Features", features.Count.ToString()));
        builder.PushMetadataBlock(entries, null);
        PushCounts(builder, "Feature types", typeCounts);
        PushCounts(builder, "Geometry types", geometryCounts);
        if (features.Count > 0)
        {
            builder.PushHeading(2, $"Features ({Math.Min(features.Count, MaxFeatures)} of {features.Count})", null, null);
            var rows = new List<List<string>> { new() { "Type", "Id", "Name", "Description", "Geometry", "Properties" } };
            foreach (var feature in features.Take(MaxFeatures))
            {
                Cancel.ThrowIfRequested();
                rows.Add(
                [
                    feature.Name.LocalName, Id(feature), GmlText(feature, "name") ?? "", GmlText(feature, "description") ?? "",
                    feature.DescendantsAndSelf().FirstOrDefault(IsGeometry)?.Name.LocalName ?? "", Properties(feature),
                ]);
            }
            PushTable(builder, budget, rows);
            WarnTruncated(builder, Source, "features", features.Count, MaxFeatures);
        }

        var metadata = new Metadata { Title = name, Subject = description };
        metadata.Additional["gml_summary"] = Json(new Dictionary<string, object?>
        {
            ["root_element"] = root.Name.LocalName,
            ["reference_systems"] = systems,
            ["envelope_reference_system"] = envelope?.Attribute("srsName") is { } srs ? Clip(srs.Value) : null,
            ["bounds"] = Corner(lower) is { } low && Corner(upper) is { } high ? new[] { low.X, low.Y, high.X, high.Y } : null,
            ["feature_count"] = features.Count,
            ["feature_types"] = typeCounts,
            ["geometry_types"] = geometryCounts,
        });
        builder.SetMetadata(metadata);
        PushFullText(builder, fullText);
        return builder.Build();
    }

    /// <summary>
    /// The children of a collection's member elements. A root that is no GML element and has no members is itself the
    /// one feature.
    /// </summary>
    private static List<XElement> Features(XElement root)
    {
        var features = root.Elements()
            .Where(e => e.Name.LocalName is "featureMember" or "featureMembers" or "member")
            .SelectMany(member => member.Elements())
            .Where(e => !(IsGml(e) && e.Name.LocalName is ("boundedBy" or "name" or "description" or "descriptionReference"
                or "identifier" or "metaDataProperty")))
            .ToList();
        if (features.Count == 0 && !IsGml(root)) features.Add(root);
        return features;
    }

    private static string Properties(XElement feature) => string.Join("; ", feature.Elements()
        .Where(e => !IsGml(e) && !e.HasElements)
        .Select(e => (e.Name.LocalName, Value: ClippedText(e)))
        .Where(p => p.Value is not null)
        .Take(MaxProperties)
        .Select(p => $"{p.LocalName}={p.Value}"));

    private static void Count(SortedDictionary<string, int> counts, string name)
    {
        if (!counts.ContainsKey(name) && counts.Count >= MaxTypes) name = "(other)";
        counts[name] = counts.GetValueOrDefault(name) + 1;
    }

    private static void PushCounts(InternalDocumentBuilder builder, string heading, SortedDictionary<string, int> counts)
    {
        if (counts.Count == 0) return;
        builder.PushHeading(2, heading, null, null);
        var rows = new List<List<string>> { new() { "Type", "Count" } };
        rows.AddRange(counts.Select(c => new List<string> { c.Key, c.Value.ToString() }));
        builder.PushTableFromCells(rows, null, null);
    }

    /// <summary>The corners of an envelope; GML 2's <c>Box</c> has one <c>coordinates</c> element holding both.</summary>
    private static (string? Lower, string? Upper) Corners(XElement? envelope)
    {
        if (envelope is null) return default;
        if (GmlText(envelope, "lowerCorner") is { } lower && GmlText(envelope, "upperCorner") is { } upper) return (lower, upper);
        string[] tuples = (GmlText(envelope, "coordinates") ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return (tuples.ElementAtOrDefault(0), tuples.ElementAtOrDefault(1));
    }

    private static (double X, double Y)? Corner(string? text)
    {
        string[] numbers = (text ?? "").Split([' ', '\t', '\n', '\r', ','], StringSplitOptions.RemoveEmptyEntries);
        return numbers.Length >= 2 && Number(numbers[0]) is { } x && Number(numbers[1]) is { } y ? (x, y) : null;
    }
}
