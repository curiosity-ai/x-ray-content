// Ported from Rust `crates/xberg/src/extractors/gpx.rs`.

using System.Xml.Linq;
using XRay.Content.Core;
using XRay.Content.Types;
using static XRay.Content.Internal.Geo.SummaryText;

namespace XRay.Content.Extractors;

/// <summary>
/// GPX 1.0 and 1.1: a table of waypoints, a summary of each route and track (points, ends, length, elevation, time),
/// then the text of the whole file as the XML extractor reads it.
/// </summary>
public sealed class GpxExtractor : IExtractor
{
    private const string Source = "gpx";
    private const int MaxListed = 1000;

    public IEnumerable<string> SupportedMimeTypes => [Mime.GpxMimeType];

    public int Priority => 60;

    private sealed record Point(double Latitude, double Longitude, double? Elevation, string? Time, XElement Node);

    private sealed class Totals
    {
        public int Waypoints, Segments, Positions, Invalid;
        public double[]? Bounds;

        public void Extend(Point p)
        {
            Positions++;
            Bounds ??= [p.Longitude, p.Latitude, p.Longitude, p.Latitude];
            Bounds[0] = Math.Min(Bounds[0], p.Longitude);
            Bounds[1] = Math.Min(Bounds[1], p.Latitude);
            Bounds[2] = Math.Max(Bounds[2], p.Longitude);
            Bounds[3] = Math.Max(Bounds[3], p.Latitude);
        }
    }

    private sealed class PathStats
    {
        private int _points;
        private double _meters;
        private double? _low, _high;
        private string? _start, _end;
        private Point? _first, _last;

        /// <summary>A gap in the recording: the distance over it was not travelled.</summary>
        public void Break() => _last = null;

        public void Add(Point p)
        {
            _points++;
            if (_last is { } from) _meters += Haversine(from, p);
            _first ??= p;
            _last = p;
            if (p.Elevation is { } elevation)
            {
                _low = Math.Min(_low ?? elevation, elevation);
                _high = Math.Max(_high ?? elevation, elevation);
            }
            _start ??= p.Time;
            _end = p.Time ?? _end;
        }

        /// <summary>The end is the last point read since the last break, so a path that ends in an empty segment has none.</summary>
        public string Describe()
        {
            var parts = new List<string> { $"{_points} points" };
            if (_first is { } a && _last is { } b)
                parts.Add($"from {Fixed(a.Latitude, 6)}, {Fixed(a.Longitude, 6)} to {Fixed(b.Latitude, 6)}, {Fixed(b.Longitude, 6)}");
            if (_points > 1) parts.Add($"length {Fixed(_meters / 1000, 2)} km");
            if (_low is { } low && _high is { } high) parts.Add($"elevation {Fixed(low, 1)} to {Fixed(high, 1)} m");
            if (_start is not null) parts.Add($"time {_start} to {_end}");
            return string.Join("; ", parts);
        }

        private static double Haversine(Point from, Point to)
        {
            double lat1 = double.DegreesToRadians(from.Latitude), lat2 = double.DegreesToRadians(to.Latitude);
            double dLat = Math.Sin((lat2 - lat1) / 2);
            double dLon = Math.Sin((double.DegreesToRadians(to.Longitude) - double.DegreesToRadians(from.Longitude)) / 2);
            double a = dLat * dLat + Math.Cos(lat1) * Math.Cos(lat2) * dLon * dLon;
            return 2.0 * 6_371_008.8 * Math.Asin(Math.Min(Math.Sqrt(a), 1.0));
        }
    }

    private static IEnumerable<XElement> Children(XElement node, string name) => node.Elements().Where(e => e.Name.LocalName == name);

    /// <summary>The text an element starts with.</summary>
    internal static string? OwnText(XElement node)
    {
        string? text = null;
        for (var child = node.FirstNode; child is not XElement and not null; child = child.NextNode)
            if (child is XText run) text += run.Value;
        return text;
    }

    private static string? ChildText(XElement node, string name) =>
        Children(node, name).Select(OwnText).FirstOrDefault(t => t is not null) is { } text && Clip(text) is { Length: > 0 } clipped ? clipped : null;

    private static Point? ReadPoint(XElement node)
    {
        if (Number(node.Attribute("lat")?.Value) is not { } lat || Number(node.Attribute("lon")?.Value) is not { } lon
            || Math.Abs(lat) > 90 || Math.Abs(lon) > 180) return null;
        return new Point(lat, lon, Number(ChildText(node, "ele")), ChildText(node, "time"), node);
    }

    private static void Feed(IEnumerable<XElement> nodes, PathStats stats, Totals totals)
    {
        int visited = 0;
        foreach (var node in nodes)
        {
            Cancel.Every(visited++, 0xFFF);
            if (ReadPoint(node) is { } point) { stats.Add(point); totals.Extend(point); }
            else totals.Invalid++;
        }
    }

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        // The streaming reader applies the limits before the document is built as a tree.
        var fullText = new XmlExtractor().Extract(content, "application/xml", config);
        var decoded = SourceText.DecodeXml(content);
        var root = XmlLimits.Parse(decoded.Text, LoadOptions.PreserveWhitespace, config.SecurityLimits).Root!;
        if (root.Name.LocalName != "gpx") throw new InvalidDataException($"Not a GPX document: root element is `{root.Name.LocalName}`");

        var budget = SecurityBudget.FromConfig(config);
        var builder = new InternalDocumentBuilder("gpx");
        builder.SetMimeType(mimeType);

        var info = Children(root, "metadata").FirstOrDefault() ?? root;
        string? name = ChildText(info, "name"), description = ChildText(info, "desc"), time = ChildText(info, "time");
        string? author = Children(info, "author")
            .Select(a => ChildText(a, "name") ?? (OwnText(a) is { } text ? Clip(text) : null)).FirstOrDefault(a => a is not null);
        if (author is { Length: 0 }) author = null;
        string? version = root.Attribute("version")?.Value, creator = root.Attribute("creator")?.Value is { } c ? Clip(c) : null;

        if (name is not null) builder.PushTitle(name, null, null);
        if (description is not null) builder.PushParagraph(description, new(), null, null);
        var entries = new (string Key, string? Value)[]
        {
            ("version", version is null ? null : Clip(version)), ("creator", creator), ("author", author), ("time", time),
            ("keywords", ChildText(info, "keywords")),
        }.Where(e => !string.IsNullOrEmpty(e.Value)).Select(e => (e.Key, e.Value!)).ToList();
        if (entries.Count > 0) builder.PushMetadataBlock(entries, null);

        var totals = new Totals();
        PushWaypoints(root, builder, budget, totals);
        int routes = PushPaths(root, builder, "rte", "Route", route =>
        {
            var stats = new PathStats();
            Feed(Children(route, "rtept"), stats, totals);
            return stats.Describe();
        });
        int tracks = PushPaths(root, builder, "trk", "Track", track =>
        {
            var stats = new PathStats();
            int segments = 0;
            foreach (var segment in Children(track, "trkseg"))
            {
                segments++;
                stats.Break();
                Feed(Children(segment, "trkpt"), stats, totals);
            }
            totals.Segments += segments;
            return $"{segments} segments; {stats.Describe()}";
        });

        if (totals.Invalid > 0)
            Warn(builder, Source, $"{totals.Invalid} points with a missing, non-numeric or out-of-range `lat`/`lon` were skipped");

        var metadata = new Metadata
        {
            Title = name, Subject = description, Authors = author is null ? null : [author], CreatedAt = time,
        };
        metadata.Additional["gpx_summary"] = Json(new Dictionary<string, object?>
        {
            ["version"] = version,
            ["creator"] = creator,
            ["waypoint_count"] = totals.Waypoints,
            ["route_count"] = routes,
            ["track_count"] = tracks,
            ["track_segment_count"] = totals.Segments,
            ["position_count"] = totals.Positions,
            ["invalid_point_count"] = totals.Invalid,
            ["bounds"] = totals.Bounds,
        });
        builder.SetMetadata(metadata);
        PushFullText(builder, fullText);
        return builder.Build();
    }

    private static void PushWaypoints(XElement root, InternalDocumentBuilder builder, SecurityBudget budget, Totals totals)
    {
        var rows = new List<List<string>> { new() { "Name", "Latitude", "Longitude", "Elevation (m)", "Time", "Description", "Symbol" } };
        foreach (var node in Children(root, "wpt"))
        {
            Cancel.Every(totals.Waypoints, 0xFFF);
            if (ReadPoint(node) is not { } point) { totals.Invalid++; continue; }
            totals.Waypoints++;
            totals.Extend(point);
            if (rows.Count <= MaxListed)
                rows.Add(
                [
                    ChildText(node, "name") ?? "", Fixed(point.Latitude, 6), Fixed(point.Longitude, 6),
                    point.Elevation is { } elevation ? Fixed(elevation, 1) : "", point.Time ?? "",
                    ChildText(node, "desc") ?? ChildText(node, "cmt") ?? "", ChildText(node, "sym") ?? "",
                ]);
        }
        if (totals.Waypoints == 0) return;
        builder.PushHeading(2, $"Waypoints ({totals.Waypoints})", null, null);
        PushTable(builder, budget, rows);
        WarnTruncated(builder, Source, "waypoints", totals.Waypoints, MaxListed);
    }

    private static int PushPaths(
        XElement root, InternalDocumentBuilder builder, string element, string label, Func<XElement, string> describe)
    {
        var paths = Children(root, element).ToList();
        if (paths.Count == 0) return 0;
        builder.PushHeading(2, $"{label}s ({paths.Count})", null, null);
        for (int i = 0; i < paths.Count; i++)
        {
            string summary = describe(paths[i]);
            if (i >= MaxListed) continue;
            builder.PushHeading(3, ChildText(paths[i], "name") ?? $"{label} {i + 1}", null, null);
            builder.PushParagraph(summary, new(), null, null);
        }
        WarnTruncated(builder, Source, label.ToLowerInvariant() + "s", paths.Count, MaxListed);
        return paths.Count;
    }
}
