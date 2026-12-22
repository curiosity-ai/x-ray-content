using System.Text;
using System.Text.Json.Nodes;
using XRay.Content.Internal.Imaging;

namespace XRay.Content.Internal.Geo;

/// <summary>
/// GeoTIFF georeferencing read from the first directory of a TIFF: coordinate systems, citation, pixel scale,
/// tiepoints and the extent they give the raster (OGC GeoTIFF 1.1). Port of <c>extraction/geotiff.rs</c>.
/// </summary>
/// <remarks>A tag that is malformed, oversized or of the wrong type is skipped, never an error.</remarks>
internal static class GeoTiff
{
    private const int MaxGeoKeys = 512, MaxAsciiParams = 64 * 1024, MaxCitation = 512, MaxTiepoints = 16;

    /// <summary>The summary, or null for a TIFF with no readable GeoTIFF tag.</summary>
    public static JsonObject? Read(TiffFile tiff)
    {
        var directory = tiff.Directory(tiff.FirstDirectory);
        var keys = ReadKeys(tiff, directory);
        double[]? scale = Doubles(tiff, directory, 33550, 3), matrix = Doubles(tiff, directory, 34264, 16);
        bool hasTiepoints = directory.TryGetValue(33922, out var tiepoints) && tiepoints.Type == 12 && tiepoints.Count % 6 == 0;
        if (keys is null && scale is null && matrix is null && !hasTiepoints) return null;
        keys ??= new Keys();

        var summary = new JsonObject();
        void Add(string name, JsonNode? value) { if (value is not null) summary[name] = value; }
        Add("model_type", keys.Model switch { 1 => "projected", 2 => "geographic", 3 => "geocentric", _ => null });
        Add("raster_type", keys.Raster switch { 1 => "pixel_is_area", 2 => "pixel_is_point", _ => null });
        int? projected = Epsg(keys.Projected), geographic = Epsg(keys.Geographic);
        Add("crs_epsg", projected ?? geographic);
        Add("projected_crs_epsg", projected);
        Add("geographic_crs_epsg", geographic);
        Add("vertical_crs_epsg", Epsg(keys.Vertical));
        Add("citation", keys.Citation);
        Add("pixel_scale", scale is null ? null : Array(scale));

        double[]? only = null;
        if (hasTiepoints)
        {
            int count = tiepoints.Count / 6;
            var listed = new JsonArray();
            for (int i = 0; i < Math.Min(count, MaxTiepoints); i++)
            {
                double[] point = Enumerable.Range(i * 6, 6).Select(n => Double(tiff, tiepoints, n)).ToArray();
                if (count == 1) only = point;
                listed.Add(Array(point));
            }
            summary["tiepoint_count"] = count;
            summary["tiepoints"] = listed;
        }
        Add("transformation", matrix is null ? null : Array(matrix));

        if (tiff.Scalar(directory, 256) is > 0 and var width && tiff.Scalar(directory, 257) is > 0 and var height)
        {
            Func<double, double, (double, double)>? toModel =
                scale is not null && only is not null ? (i, j) => (only[3] + (i - only[0]) * scale[0], only[4] - (j - only[1]) * scale[1])
                : matrix is not null ? (i, j) => (matrix[0] * i + matrix[1] * j + matrix[3], matrix[4] * i + matrix[5] * j + matrix[7])
                : null;
            // With pixel-is-point, (0, 0) is the centre of the first pixel, half a pixel from its outer edge.
            if (toModel is not null) Add("bounds", Bounds(width, height, keys.Raster == 2 ? -0.5 : 0, toModel));
        }
        return summary.Count == 0 ? null : summary;
    }

    private sealed class Keys
    {
        public int? Model, Raster, Geographic, Projected, Vertical;
        public string? Citation;
    }

    private static Keys? ReadKeys(TiffFile tiff, SortedDictionary<ushort, TiffFile.Entry> directory)
    {
        if (!directory.TryGetValue(34735, out var entry) || entry.Type != 3 || entry.Count < 4) return null;
        int Short(int index) => (int)(tiff.Unsigned(entry, index) ?? 0);
        int count = Short(3);
        if (Short(0) != 1 || count > MaxGeoKeys || count * 4 + 4 > entry.Count) return null;

        var keys = new Keys();
        for (int key = 0; key < count; key++)
        {
            int at = 4 + key * 4, id = Short(at), location = Short(at + 1), length = Short(at + 2), value = Short(at + 3);
            if (location == 0)
            {
                switch (id)
                {
                    case 1024: keys.Model ??= value; break;
                    case 1025: keys.Raster ??= value; break;
                    case 2048: keys.Geographic ??= value; break;
                    case 3072: keys.Projected ??= value; break;
                    case 4096: keys.Vertical ??= value; break;
                }
            }
            else if (location == 34737 && id == 1026) keys.Citation ??= Ascii(tiff, directory, value, length);
        }
        return keys;
    }

    private static string? Ascii(TiffFile tiff, SortedDictionary<ushort, TiffFile.Entry> directory, int offset, int count)
    {
        if (!directory.TryGetValue(34737, out var entry) || entry.Type != 2 || entry.Count > MaxAsciiParams
            || offset + count > entry.Count) return null;
        string text = Encoding.UTF8.GetString(tiff.Slice(entry.Data + offset, count)).TrimEnd('|', '\0').Trim();
        return text.Length == 0 ? null : string.Concat(text.EnumerateRunes().Take(MaxCitation));
    }

    private static int? Epsg(int? code) => code is >= 1 and <= 32766 ? code : null;

    private static double Double(TiffFile tiff, TiffFile.Entry entry, int index) =>
        BitConverter.UInt64BitsToDouble(tiff.Unsigned(entry, index) ?? 0);

    private static double[]? Doubles(TiffFile tiff, SortedDictionary<ushort, TiffFile.Entry> directory, ushort tag, int count) =>
        directory.TryGetValue(tag, out var entry) && entry.Type == 12 && entry.Count == count
            ? Enumerable.Range(0, count).Select(i => Double(tiff, entry, i)).ToArray()
            : null;

    /// <summary>JSON has no infinity or NaN: such a value is written as null, as upstream's serializer does.</summary>
    private static JsonArray Array(double[] values) =>
        new(values.Select(v => double.IsFinite(v) ? (JsonNode?)JsonValue.Create(v) : null).ToArray());

    private static JsonObject? Bounds(ulong width, ulong height, double edge, Func<double, double, (double X, double Y)> toModel)
    {
        double right = width + edge, bottom = height + edge;
        var corners = new[] { toModel(edge, edge), toModel(right, edge), toModel(edge, bottom), toModel(right, bottom) };
        if (corners.Any(c => !double.IsFinite(c.X) || !double.IsFinite(c.Y))) return null;
        return new JsonObject
        {
            ["min_x"] = corners.Min(c => c.X), ["min_y"] = corners.Min(c => c.Y),
            ["max_x"] = corners.Max(c => c.X), ["max_y"] = corners.Max(c => c.Y),
        };
    }
}
