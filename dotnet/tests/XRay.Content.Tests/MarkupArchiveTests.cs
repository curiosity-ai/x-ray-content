using System.IO.Compression;
using System.Text;
using XRay.Content.Core;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>Archives against <c>extractors/archive.rs</c> and <c>extraction/archive/</c>.</summary>
public class MarkupArchiveTests
{
    private static byte[] Zip(params (string Name, byte[] Data)[] members)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, data) in members)
            {
                using var entry = zip.CreateEntry(name).Open();
                entry.Write(data);
            }
        return stream.ToArray();
    }

    private static byte[] Gzip(byte[] data)
    {
        using var stream = new MemoryStream();
        using (var gzip = new GZipStream(stream, CompressionLevel.Optimal, leaveOpen: true)) gzip.Write(data);
        return stream.ToArray();
    }

    /// <summary>Tar entries: name, type flag, data and the declared size when it differs.</summary>
    private static byte[] Tar(params (string Name, char Type, byte[] Data, long? Size)[] members)
    {
        using var stream = new MemoryStream();
        foreach (var (name, type, data, size) in members)
        {
            var header = new byte[512];
            Encoding.ASCII.GetBytes(name).CopyTo(header, 0);
            Encoding.ASCII.GetBytes(System.Convert.ToString(size ?? data.Length, 8).PadLeft(11, '0')).CopyTo(header, 124);
            header[156] = (byte)type;
            "ustar\0"u8.CopyTo(header.AsSpan(257));
            header.AsSpan(148, 8).Fill((byte)' ');
            int sum = 0;
            foreach (byte b in header) sum += b;
            Encoding.ASCII.GetBytes(System.Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ").CopyTo(header, 148);
            stream.Write(header);
            stream.Write(data);
            stream.Write(new byte[(512 - data.Length % 512) % 512]);
        }
        stream.Write(new byte[1024]);
        return stream.ToArray();
    }

    private static ExtractionResult Run(byte[] data, string mime, SecurityLimits? limits = null) =>
        new Extractor().Extract(ExtractInput.FromBytes(data, mime), new ExtractionConfig { SecurityLimits = limits });

    private static ExtractedDocument Extract(byte[] data, string mime, SecurityLimits? limits = null)
    {
        var result = Run(data, mime, limits);
        Assert.Empty(result.Errors);
        return Assert.Single(result.Results);
    }

    private static byte[] Text(string text) => Encoding.UTF8.GetBytes(text);

    [Fact]
    public void NestedArchivesShareOneSizeBudget()
    {
        var random = new byte[40_000];
        new Random(1).NextBytes(random);
        byte[] inner = Zip(("data.txt", Text(System.Convert.ToBase64String(random))));
        byte[] outer = Zip(("a.zip", inner), ("b.zip", inner), ("c.zip", inner));

        // Three members of 40 kB, each holding 53 kB: the first fits after them, the others do not.
        // Upstream leaves the two archives out; here they are listed, without the member that does not fit.
        var doc = Extract(outer, "application/zip", new SecurityLimits { MaxArchiveSize = inner.Length * 3 + 60_000 });
        Assert.Equal(new[] { 1, 0, 0 }, doc.Children!.Select(c => c.Result.Children?.Count ?? 0));
        Assert.Contains(doc.ProcessingWarnings, w => w.Message.Contains("max_archive_size"));

        Assert.Equal(3, Extract(outer, "application/zip").Children!.Count);
    }

    [Fact]
    public void TheBudgetIsNewForEveryExtraction()
    {
        byte[] zip = Zip(("a.txt", Text(new string('a', 900))));
        var limits = new SecurityLimits { MaxArchiveSize = 1000 };
        for (int i = 0; i < 3; i++) Assert.Single(Extract(zip, "application/zip", limits).Children!);
    }

    [Fact]
    public void TheContentLimitAppliesToEachMember()
    {
        byte[] zip = Zip(("a.org", Text(new string('a', 300))), ("b.org", Text(new string('b', 300))));
        var doc = Extract(zip, "application/zip", new SecurityLimits { MaxContentSize = 500 });
        // Upstream counts the members together and leaves b.org out. Here the limit is on each document, and the
        // text of an archive as a whole has a ceiling of its own (ArchiveBudget).
        Assert.Equal(new[] { 300, 300 }, doc.Children!.Select(c => c.Result.Content.Length));
    }

    [Fact]
    public void AnUnreadableZipMemberDoesNotFailTheOthers()
    {
        byte[] zip = Zip(("bad.txt", Text("lost lost lost lost")), ("good.txt", Text("kept")));
        // Break the first member's deflate stream, right behind its local header.
        for (int i = 0; i < 8; i++) zip[30 + "bad.txt".Length + i] = 0xFF;
        var doc = Extract(zip, "application/zip");
        Assert.Contains("kept", doc.Content);
        Assert.Contains(doc.ProcessingWarnings, w => w.Message == "Skipped 1 archive entry that could not be read: bad.txt");
    }

    [Fact]
    public void BookkeepingFilesAreNotChildren()
    {
        var doc = Extract(Zip(("a.txt", Text("text")), ("__MACOSX/._a.txt", Text("x")), (".DS_Store", Text("x"))), "application/zip");
        Assert.Equal("a.txt", Assert.Single(doc.Children!).Path);
        Assert.Contains(doc.ProcessingWarnings, w => w.Message.EndsWith(": .DS_Store, __MACOSX/._a.txt"));
    }

    [Fact]
    public void ATextMemberIsExtractedAsItsNameSays()
    {
        var doc = Extract(Zip(("a.md", Text("# Title\n"))), "application/zip");
        Assert.Equal("text/markdown", Assert.Single(doc.Children!).MimeType);
        Assert.Contains("=== a.md ===", doc.Content);
    }

    [Fact]
    public void ATarMemberPastTheEndOfTheArchiveIsNamed()
    {
        var doc = Extract(Tar(("a.txt", '0', Text("text"), null), ("cut.txt", '0', Text("x"), 1L << 30)), "application/x-tar",
            new SecurityLimits { MaxArchiveSize = 1L << 31 });
        Assert.Contains("text", doc.Content);
        Assert.Contains(doc.ProcessingWarnings, w => w.Message.EndsWith("could not be read: cut.txt"));
    }

    [Fact]
    public void ATarOverTheSizeLimitIsReadUpToItWithAWarning()
    {
        var result = Run(Tar(("a.txt", '0', Text("x"), 1L << 30)), "application/x-tar");
        Assert.Empty(result.Errors);
        Assert.NotEmpty(Assert.Single(result.Results).ProcessingWarnings);
    }

    [Fact]
    public void APaxHeaderNamesTheMemberAfterIt()
    {
        string name = string.Join('/', Enumerable.Repeat("directory", 20)) + "/é.txt";
        string record = $" path={name}\n";
        int length = Encoding.UTF8.GetByteCount(record) + 3;
        var doc = Extract(Tar(("pax", 'x', Text(length + record), null), ("short", '0', Text("text"), null)), "application/x-tar");
        Assert.Contains(name, doc.Content);
        Assert.DoesNotContain("short", doc.Content);
    }

    [Fact]
    public void AnOfficeFileWithACompressibleDrawingIsNotRefused()
    {
        using var stream = new MemoryStream(Zip(("word/media/image1.emf", new byte[5_000_000])));
        using var archive = ZipBombValidator.OpenValidated(stream, null);
        Assert.Single(archive.Entries);

        using var large = new MemoryStream(Zip(("word/media/image1.emf", new byte[40_000_000])));
        Assert.Throws<SecurityException>(() => ZipBombValidator.OpenValidated(large, null));
    }
}
