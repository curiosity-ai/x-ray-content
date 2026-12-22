using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using XRay.Content.Core;
using XRay.Content.Extractors;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>GPX, KMZ, GML and shapefiles.</summary>
public class MarkupGeoTests
{
    private const string Gpx = """
        <?xml version="1.0"?>
        <gpx version="1.1" creator="unit" xmlns="http://www.topografix.com/GPX/1/1">
          <metadata><name>Day out</name><desc>By the lake</desc><author><name>A. Walker</name></author><time>2024-05-01T08:00:00Z</time></metadata>
          <wpt lat="47.5" lon="8.25"><ele>410.5</ele><name>Start</name><sym>Flag</sym></wpt>
          <wpt lat="97.5" lon="8.25"><name>Nowhere</name></wpt>
          <trk><name>Loop</name>
            <trkseg><trkpt lat="0" lon="0"><ele>1</ele></trkpt><trkpt lat="0" lon="1"><ele>3</ele></trkpt></trkseg>
            <trkseg><trkpt lat="0" lon="50"/><trkpt lat="0" lon="51"/></trkseg>
          </trk>
        </gpx>
        """;

    private static ExtractedDocument Extract(byte[] bytes, string mime, OutputFormat? format = null, ExtractionConfig? config = null)
    {
        config ??= new ExtractionConfig();
        config.OutputFormat = format ?? OutputFormat.Markdown;
        var result = new Extractor().Extract(ExtractInput.FromBytes(bytes, mime), config);
        Assert.Empty(result.Errors);
        return result.Results[0];
    }

    private static byte[] Zip(params (string Name, byte[] Data)[] members)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, data) in members)
                using (var entry = zip.CreateEntry(name).Open()) entry.Write(data);
        return stream.ToArray();
    }

    [Fact]
    public void AGpxFileListsItsWaypointsAndSummarisesItsTracks()
    {
        var doc = Extract(Encoding.UTF8.GetBytes(Gpx), Mime.GpxMimeType);

        Assert.Contains("# Day out", doc.Content);
        Assert.Contains("## Waypoints (1)", doc.Content);
        Assert.Contains("| Start | 47.500000 | 8.250000 | 410.5 |  |  | Flag |", doc.Content);
        // One degree of the equator twice; the gap between the segments is not travelled.
        Assert.Contains("2 segments; 4 points; from 0.000000, 0.000000 to 0.000000, 51.000000; length 222.39 km; elevation 1.0 to 3.0 m",
            doc.Content);
        Assert.Contains("## Full text", doc.Content);
        Assert.Contains(doc.ProcessingWarnings, w => w.Source == "gpx" && w.Message.StartsWith("1 points with a missing", StringComparison.Ordinal));
        var summary = doc.Metadata.Additional["gpx_summary"];
        Assert.Equal(5, summary.GetProperty("position_count").GetInt32());
        Assert.Equal(51, summary.GetProperty("bounds")[2].GetDouble());
        Assert.Equal("A. Walker", Assert.Single(doc.Metadata.Authors!));
    }

    [Fact]
    public void AKmzIsReadAsItsMainDocument()
    {
        byte[] kml = "<kml xmlns=\"http://www.opengis.net/kml/2.2\"><Placemark><name>Harbour</name></Placemark></kml>"u8.ToArray();
        var doc = Extract(Zip(("files/other.kml", "<kml><name>No</name></kml>"u8.ToArray()), ("Places.KML", kml)), Mime.KmzMimeType);

        Assert.Contains("Harbour", doc.Content);
        Assert.Equal("Places.KML", doc.Metadata.Additional["kmz_main_document"].GetString());
        Assert.Throws<InvalidDataException>(() => new KmzExtractor().Extract(Zip(("a/doc.kml", kml)), Mime.KmzMimeType, new()));
    }

    [Fact]
    public void AGmlFileCountsItsFeaturesAndListsTheirProperties()
    {
        const string gml = """
            <FeatureCollection xmlns="http://www.opengis.net/wfs" xmlns:gml="http://www.opengis.net/gml" xmlns:t="urn:t">
              <gml:boundedBy><gml:Envelope srsName="EPSG:4326"><gml:lowerCorner>1 2</gml:lowerCorner><gml:upperCorner>3 4</gml:upperCorner></gml:Envelope></gml:boundedBy>
              <gml:featureMember><t:Road gml:id="r1"><gml:name>A1</gml:name><t:lanes>4</t:lanes><t:geom><gml:Point><gml:pos>1 2</gml:pos></gml:Point></t:geom></t:Road></gml:featureMember>
              <gml:featureMember><t:Road gml:id="r2"><t:lanes>2</t:lanes></t:Road></gml:featureMember>
            </FeatureCollection>
            """;
        var doc = Extract(Encoding.UTF8.GetBytes(gml), Mime.GmlMimeType);

        Assert.Contains("# GML document", doc.Content);
        Assert.Contains("**Envelope**: 1 2 to 3 4", doc.Content);
        Assert.Contains("| Road | 2 |", doc.Content);
        Assert.Contains("| Road | r1 | A1 |  | Point | lanes=4 |", doc.Content);
        var summary = doc.Metadata.Additional["gml_summary"];
        Assert.Equal("EPSG:4326", summary.GetProperty("reference_systems")[0].GetString());
        Assert.Equal(1, summary.GetProperty("geometry_types").GetProperty("Point").GetInt32());
    }

    private static byte[] Shp(int type, params byte[][] records)
    {
        using var body = new MemoryStream();
        for (int i = 0; i < records.Length; i++)
        {
            byte[] header = new byte[8];
            BinaryPrimitives.WriteInt32BigEndian(header, i + 1);
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), records[i].Length / 2);
            body.Write(header);
            body.Write(records[i]);
        }
        byte[] file = new byte[100 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(file, 9994);
        BinaryPrimitives.WriteInt32BigEndian(file.AsSpan(24), file.Length / 2);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(28), 1000);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(32), type);
        BinaryPrimitives.WriteDoubleLittleEndian(file.AsSpan(52), 2.5);
        body.ToArray().CopyTo(file, 100);
        return file;
    }

    private static byte[] Point(double x, double y)
    {
        byte[] record = new byte[20];
        record[0] = 1;
        BinaryPrimitives.WriteDoubleLittleEndian(record.AsSpan(4), x);
        BinaryPrimitives.WriteDoubleLittleEndian(record.AsSpan(12), y);
        return record;
    }

    private static byte[] Dbf(params string[] names)
    {
        byte[] file = new byte[65 + names.Length * 6];
        file[4] = (byte)names.Length;
        file[8] = 65;
        file[10] = 6;
        "name"u8.CopyTo(file.AsSpan(32));
        file[43] = (byte)'C';
        file[48] = 5;
        file[64] = 0x0D;
        for (int i = 0; i < names.Length; i++) Encoding.Latin1.GetBytes(names[i].PadRight(6)).CopyTo(file, 65 + i * 6);
        return file;
    }

    [Fact]
    public void AShapefileListsItsFeatures()
    {
        var doc = Extract(Shp(1, Point(1, 2), new byte[4], Point(2.5, 0)), Mime.ShpMimeType);

        Assert.Contains("**Bounding box**: X 0 to 2.5, Y 0 to 0", doc.Content);
        Assert.Contains("| 3 | Point |  | 1 | 2.5 | 0 | 2.5 | 0 |", doc.Content);
        var geometry = doc.Metadata.Additional["shapefile_summary"].GetProperty("geometry");
        Assert.Equal(1, geometry.GetProperty("null_feature_count").GetInt32());
    }

    [Fact]
    public void FeaturesPastTheCellLimitAreCountedAndNotListed()
    {
        var config = new ExtractionConfig { SecurityLimits = new SecurityLimits { MaxTableCells = 24 } };
        var doc = Extract(Shp(1, Point(1, 1), Point(2, 2), Point(3, 3)), Mime.ShpMimeType, config: config);

        Assert.Contains("**Features**: 3", doc.Content);
        Assert.Contains(doc.ProcessingWarnings, w => w.Message.StartsWith("Listed 2 of 3 features", StringComparison.Ordinal));
    }

    [Fact]
    public void ARecordWithAnImpossiblePointCountStopsTheWalk()
    {
        byte[] line = new byte[44];
        line[0] = 3;
        BinaryPrimitives.WriteInt32LittleEndian(line.AsSpan(36), int.MaxValue);
        BinaryPrimitives.WriteInt32LittleEndian(line.AsSpan(40), int.MaxValue);
        var doc = Extract(Shp(3, new byte[4], line), Mime.ShpMimeType);

        Assert.Contains(doc.ProcessingWarnings, w => w.Message.Contains("record content is malformed", StringComparison.Ordinal));
        Assert.Throws<InvalidDataException>(() => new ShapefileExtractor().Extract(Shp(3, line), Mime.ShpMimeType, new()));
    }

    [Fact]
    public void AZippedShapefileJoinsEachLayerWithItsTableAndReferenceSystem()
    {
        byte[] zip = Zip(
            ("roads.shp", Shp(1, Point(1, 2))), ("Roads.DBF", Dbf(" M\u00fcn", "*gone")),
            ("roads.prj", "GEOGCS[\"WGS 84\",DATUM[\"D\",AUTHORITY[\"EPSG\",\"6326\"]],AUTHORITY[\"EPSG\",\"4326\"]]"u8.ToArray()),
            ("roads.shx", [1, 2, 3]), ("broken.shp", [1, 2, 3]), ("readme.txt", "About these roads"u8.ToArray()));
        var doc = Extract(zip, Mime.ShapefileZipMimeType);

        Assert.Contains("## roads.shp", doc.Content);
        Assert.Contains("**CRS**: WGS 84 (EPSG:4326)", doc.Content);
        Assert.Contains("| M\u00fcn |", doc.Content);
        Assert.DoesNotContain("gone", doc.Content);
        Assert.Contains("About these roads", doc.Content);
        Assert.Contains(doc.Children!, c => c.Path == "readme.txt");
        Assert.DoesNotContain(doc.Children!, c => c.Path == "roads.shx");
        Assert.Contains(doc.ProcessingWarnings, w => w.Message.StartsWith("Skipped shapefile layer `broken.shp`", StringComparison.Ordinal));
        Assert.Contains(doc.ProcessingWarnings, w => w.Message.Contains("ISO-8859-1", StringComparison.Ordinal));
        Assert.Equal(4326, doc.Metadata.Additional["shapefile_summary"].GetProperty("layers")[0].GetProperty("crs").GetProperty("epsg").GetInt32());
    }
}
