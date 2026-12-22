// Ported from Rust `crates/xberg/src/extractors/shapefile.rs` and `shapefile/bundle.rs`.

using XRay.Content.Core;
using XRay.Content.Internal.Archive;
using XRay.Content.Internal.Geo;
using XRay.Content.Types;
using static XRay.Content.Internal.Geo.SummaryText;

namespace XRay.Content.Extractors;

/// <summary>
/// ESRI shapefiles. A <c>.shp</c> gives its geometry type, bounding box and a table of its features. A ZIP of them gives
/// that for each layer at its root, with the layer's attribute table and reference system, and the other members as an
/// archive would; index files are left out.
/// </summary>
public sealed class ShapefileExtractor : IExtractor
{
    private static readonly HashSet<string> IndexExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".shx", ".sbn", ".sbx", ".qix", ".fbn", ".fbx", ".ain", ".aih", ".atx", ".ixs", ".mxs",
    };

    public IEnumerable<string> SupportedMimeTypes => [Mime.ShpMimeType, Mime.ShapefileZipMimeType];

    public int Priority => 60;

    private sealed record Layer(string Shp, string? Dbf, ShapeFile Geometry, AttributeTable? Attributes, CoordinateSystem? Crs);

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        if (mimeType == Mime.ShapefileZipMimeType)
            return ArchiveDocument.WithBudget(content, config, (bytes, budget) => ExtractBundle(bytes, budget, mimeType, config));

        var shape = ShapeFile.Parse(content, SecurityBudget.FromConfig(config));
        var builder = NewDocument(mimeType);
        shape.Push(builder, null, 2);
        return Finish(builder, new Dictionary<string, object?> { ["geometry"] = shape.Metadata() });
    }

    private static InternalDocumentBuilder NewDocument(string mimeType)
    {
        var builder = new InternalDocumentBuilder("shapefile");
        builder.SetMimeType(mimeType);
        builder.PushTitle("Shapefile", null, null);
        return builder;
    }

    private static InternalDocument Finish(InternalDocumentBuilder builder, Dictionary<string, object?> summary)
    {
        var metadata = new Metadata();
        metadata.Additional["shapefile_summary"] = Json(summary);
        builder.SetMetadata(metadata);
        return builder.Build();
    }

    private static InternalDocument ExtractBundle(byte[] content, ArchiveBudget budget, string mimeType, ExtractionConfig config)
    {
        var archive = ZipReader.Read(content, budget);
        var names = archive.Info.FileList.Where(f => !f.IsDir).Select(f => f.Path).ToList();
        var members = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (name, bytes) in archive.FileBytes) members.TryAdd(name, bytes);

        var warnings = new List<ProcessingWarning>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        var layers = ReadLayers(names, members, used, SecurityBudget.FromConfig(config), warnings);
        archive.FileBytes.RemoveAll(m => used.Contains(m.Key) || IndexExtensions.Contains(Path.GetExtension(m.Key)));
        archive.TextContents.RemoveAll(m => used.Contains(m.Key));
        var children = ArchiveDocument.ExtractChildren(archive, config, budget, warnings);

        var builder = NewDocument(mimeType);
        foreach (var warning in warnings) builder.AddWarning(warning);
        var summaries = new List<Dictionary<string, object?>>();
        foreach (var layer in layers)
        {
            builder.PushHeading(2, layer.Shp, null, null);
            layer.Geometry.Push(builder, layer.Crs, 3);
            var summary = new Dictionary<string, object?>
            {
                ["shp"] = layer.Shp, ["dbf"] = layer.Dbf, ["geometry"] = layer.Geometry.Metadata(),
            };
            if (layer.Crs is not null) summary["crs"] = layer.Crs.Metadata();
            if (layer.Attributes is not null)
            {
                layer.Attributes.Push(builder, 3);
                summary["attributes"] = layer.Attributes.Metadata();
            }
            summaries.Add(summary);
        }
        foreach (var (name, text) in archive.TextContents)
        {
            builder.PushHeading(2, name, null, null);
            builder.PushParagraph(text, new(), null, null);
        }
        var doc = Finish(builder, new Dictionary<string, object?> { ["layers"] = summaries });
        doc.Children = children.Count == 0 ? null : children;
        return doc;
    }

    /// <summary>
    /// Every layer that can be read. One whose <c>.shp</c> cannot, or a <c>.dbf</c> or <c>.prj</c> that cannot, is named in
    /// a warning. A <c>.prj</c> stays a member of the archive as well.
    /// </summary>
    private static List<Layer> ReadLayers(
        List<string> names, Dictionary<string, byte[]> members, HashSet<string> used, SecurityBudget budget, List<ProcessingWarning> warnings)
    {
        var shapes = RootMembers(names, ".shp");
        var shapeStems = shapes.Select(s => Path.GetFileNameWithoutExtension(s)).ToHashSet(StringComparer.Ordinal);
        var tables = new Sidecars(RootMembers(names, ".dbf"), shapeStems);
        var projections = new Sidecars(RootMembers(names, ".prj"), shapeStems);
        var layers = new List<Layer>();
        InvalidDataException? first = null;

        T? Read<T>(string? name, string what, Func<byte[], T> parse) where T : class
        {
            if (name is null) return null;
            try
            {
                return parse(members.GetValueOrDefault(name) ?? throw new InvalidDataException($"Shapefile member `{name}` could not be read"));
            }
            catch (InvalidDataException e)
            {
                first ??= e;
                warnings.Add(new ProcessingWarning { Source = "shapefile", Message = $"Skipped {what} `{name}`: {e.Message}" });
                return null;
            }
        }

        foreach (string shp in shapes)
        {
            Cancel.ThrowIfRequested();
            string? dbf = tables.For(shp), prj = projections.For(shp);
            used.Add(shp);
            if (dbf is not null) used.Add(dbf);
            if (Read(shp, "shapefile layer", bytes => ShapeFile.Parse(bytes, budget)) is not { } geometry) continue;
            layers.Add(new Layer(shp, dbf, geometry,
                Read(dbf, "attribute table", bytes => AttributeTable.Parse(bytes, budget)),
                Read(prj, "projection file", CoordinateSystem.Parse)));
        }
        if (layers.Count == 0) throw first ?? new InvalidDataException("Shapefile archive contains no root-level `.shp` file");
        return layers;
    }

    private static List<string> RootMembers(List<string> names, string extension) => names
        .Where(n => n.AsSpan().IndexOfAny('/', '\\') < 0 && n.EndsWith(extension, StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>
    /// The files that belong to a layer by name: an exact match wins, then the first that differs only in case, unless
    /// another layer matches it exactly.
    /// </summary>
    private sealed class Sidecars
    {
        private readonly Dictionary<string, string> _exact = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _anyCase = new(StringComparer.OrdinalIgnoreCase);

        public Sidecars(List<string> names, HashSet<string> shapeStems)
        {
            foreach (string name in names)
            {
                string stem = Path.GetFileNameWithoutExtension(name);
                _exact.TryAdd(stem, name);
                if (!shapeStems.Contains(stem)) _anyCase.TryAdd(stem, name);
            }
        }

        public string? For(string shp)
        {
            string stem = Path.GetFileNameWithoutExtension(shp);
            return _exact.GetValueOrDefault(stem) ?? _anyCase.GetValueOrDefault(stem);
        }
    }
}
