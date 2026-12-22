using System.Text;
using Xunit;
using XRay.Content.Core;
using XRay.Content.Types;

namespace XRay.Content.Tests;

/// <summary>TIFF frames and GeoTIFF tags (<c>extractors/image_tiff_frames.rs</c>, <c>extraction/geotiff.rs</c>).</summary>
public class MarkupImageTests
{
    private sealed record Tag(ushort Id, ushort Type, byte[] Data, int Count);

    private static Tag Shorts(ushort id, params ushort[] v) => new(id, 3, v.SelectMany(BitConverter.GetBytes).ToArray(), v.Length);
    private static Tag Doubles(ushort id, params double[] v) => new(id, 12, v.SelectMany(BitConverter.GetBytes).ToArray(), v.Length);

    /// <summary>A little-endian TIFF, one uncompressed 8-bit frame of width x 1 pixels per row of <paramref name="frames"/>.</summary>
    private static byte[] Tiff(byte[][] frames, uint lastLink = 0, params Tag[] extra)
    {
        var file = new List<byte> { (byte)'I', (byte)'I', 42, 0, 8, 0, 0, 0 };
        for (int f = 0; f < frames.Length; f++)
        {
            var tags = new List<Tag>
            {
                Shorts(256, (ushort)frames[f].Length), Shorts(257, 1), Shorts(258, 8), Shorts(259, 1), Shorts(262, 1),
                new(273, 4, new byte[4], 1), Shorts(278, 1), new(279, 4, BitConverter.GetBytes(frames[f].Length), 1),
            };
            if (f == 0) tags.AddRange(extra);
            int data = file.Count + 2 + tags.Count * 12 + 4;
            var tail = new List<byte>(frames[f]);
            tags[5] = new(273, 4, BitConverter.GetBytes(data), 1);
            file.AddRange(BitConverter.GetBytes((ushort)tags.Count));
            foreach (var tag in tags)
            {
                file.AddRange(BitConverter.GetBytes(tag.Id));
                file.AddRange(BitConverter.GetBytes(tag.Type));
                file.AddRange(BitConverter.GetBytes(tag.Count));
                if (tag.Data.Length <= 4) file.AddRange([.. tag.Data, .. new byte[4 - tag.Data.Length]]);
                else { file.AddRange(BitConverter.GetBytes(data + tail.Count)); tail.AddRange(tag.Data); }
            }
            file.AddRange(BitConverter.GetBytes(f + 1 < frames.Length ? (uint)(data + tail.Count) : lastLink));
            file.AddRange(tail);
        }
        return file.ToArray();
    }

    private static ExtractedDocument Extract(byte[] tiff, bool images) =>
        new Extractor().Extract(ExtractInput.FromBytes(tiff, "image/tiff"), new ExtractionConfig { ExtractImages = images }).Results[0];

    [Fact]
    public void EveryTiffFrameIsAnImageOfItsPage()
    {
        byte[][] pixels = [[1, 2, 3, 4, 5], [9, 8]];
        var doc = Extract(Tiff(pixels), images: true);

        Assert.Equal(new uint?[] { 1, 2 }, doc.Images!.Select(i => i.PageNumber));
        Assert.Equal(new uint?[] { 5, 2 }, doc.Images!.Select(i => i.Width));
        Assert.Equal(2u, doc.Metadata.Pages!.TotalCount);
        for (int i = 0; i < 2; i++)
        {
            var frame = Extract(doc.Images![i].Data.ToArray(), images: false);
            Assert.Null(frame.Metadata.Pages);
            Assert.Equal(pixels[i], doc.Images[i].Data.ToArray()[^pixels[i].Length..]);
        }
    }

    [Fact]
    public void AFrameChainThatLoopsReadsTheFramesOnceAndSaysSo()
    {
        var doc = Extract(Tiff([[1], [2]], lastLink: 8), images: true);
        Assert.Equal(2, doc.Images!.Count);
        Assert.Contains(doc.ProcessingWarnings, w => w.Source == "tiff_frames" && w.Message.Contains("cycle"));
    }

    [Fact]
    public void ASingleFrameKeepsTheFilesOwnBytes()
    {
        byte[] file = Tiff([[1, 2, 3]]);
        var image = Assert.Single(Extract(file, images: true).Images!);
        Assert.Equal(file, image.Data.ToArray());
    }

    [Fact]
    public void GeoTiffTagsAreSummarised()
    {
        byte[] citation = Encoding.ASCII.GetBytes("WGS 84 / UTM zone 32N|\0");
        byte[] file = Tiff([new byte[10]], 0,
            Doubles(33550, 2, 3, 0), Doubles(33922, 0, 0, 0, 500, 1000, 0),
            Shorts(34735, 1, 1, 0, 4, 1024, 0, 1, 1, 1025, 0, 1, 1, 3072, 0, 1, 32632, 1026, 34737, 22, 0),
            new(34737, 2, citation, citation.Length));
        var geo = Extract(file, images: false).Metadata.Additional["geotiff_summary"];

        Assert.Equal("projected", geo.GetProperty("model_type").GetString());
        Assert.Equal(32632, geo.GetProperty("crs_epsg").GetInt32());
        Assert.Equal("WGS 84 / UTM zone 32N", geo.GetProperty("citation").GetString());
        Assert.Equal(520, geo.GetProperty("bounds").GetProperty("max_x").GetDouble());
        Assert.Equal(997, geo.GetProperty("bounds").GetProperty("min_y").GetDouble());
    }
}
