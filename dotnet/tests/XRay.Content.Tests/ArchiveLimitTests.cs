using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using XRay.Content.Core;
using XRay.Content.Internal.Archive;
using XRay.Content.Types;
using Xunit;
using static XRay.Content.Tests.SyntheticSheets;

namespace XRay.Content.Tests;

/// <summary>
/// An archive over a limit loses the entries that are over it and no others, with a warning naming them.
/// </summary>
public class ArchiveLimitTests
{
    private const string ZipMime = "application/zip";

    private static ExtractedDocument Extract(byte[] bytes, string mime, SecurityLimits? limits = null)
    {
        var result = new Extractor().Extract(ExtractInput.FromBytes(bytes, mime), new ExtractionConfig { SecurityLimits = limits });
        Assert.Empty(result.Errors);
        return Assert.Single(result.Results);
    }

    private static string[] Paths(ExtractedDocument doc) => (doc.Children ?? []).Select(c => c.Path).ToArray();

    private static byte[] Noise(int length, int seed)
    {
        var random = new Random(seed);
        return Utf8(string.Concat(Enumerable.Range(0, length).Select(_ => (char)('a' + random.Next(26)))));
    }

    private static byte[] Gzip(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true)) gz.Write(data);
        return ms.ToArray();
    }

    private static byte[] Tar(params (string Name, byte[] Data)[] parts)
    {
        using var ms = new MemoryStream();
        using (var tar = new TarWriter(ms, TarEntryFormat.Ustar, leaveOpen: true))
            foreach (var (name, data) in parts)
                tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(data) });
        return ms.ToArray();
    }

    [Fact]
    public void TheDefaultsAreAHundredThousandFilesAndTwoGibibytes()
    {
        var limits = new SecurityLimits();
        Assert.Equal(100_000, limits.MaxFilesInArchive);
        Assert.Equal(2L << 30, limits.MaxArchiveSize);
    }

    /// <summary>Two million bytes of one letter among ordinary files costs that entry alone.</summary>
    [Fact]
    public void OnlyTheSuspiciousEntryIsSkipped()
    {
        var doc = Extract(Zip(("a.txt", Utf8("alpha")), ("bomb.txt", Utf8(new string('A', 40_000_000))), ("z.txt", Utf8("omega"))), ZipMime);
        Assert.Equal(new[] { "a.txt", "z.txt" }, Paths(doc));
        Assert.Contains("alpha", doc.Content);
        Assert.Contains("omega", doc.Content);
        Assert.DoesNotContain("AAAAAAAA", doc.Content);
        string message = Assert.Single(doc.ProcessingWarnings).Message;
        Assert.Contains("max_compression_ratio", message);
        Assert.Contains("bomb.txt", message);
        // The listing still shows that it is there.
        Assert.Contains("bomb.txt", doc.Content);
    }

    [Fact]
    public void ManySuspiciousEntriesMakeOneWarning()
    {
        byte[] bomb = Utf8(new string('A', 34_000_000));
        var parts = Enumerable.Range(0, 30).Select(i => ($"b{i:00}.txt", bomb)).Append(("ok.txt", Utf8("fine"))).ToArray();
        var doc = Extract(Zip(parts), ZipMime);
        Assert.Equal(new[] { "ok.txt" }, Paths(doc));
        string message = Assert.Single(doc.ProcessingWarnings).Message;
        Assert.Contains("b00.txt", message);
        Assert.Contains("and 10 more", message);
    }

    [Fact]
    public void AnEntryThatDoesNotFitIsLeftOutAndALaterOneThatDoesIsRead()
    {
        var doc = Extract(Zip(("a.txt", Noise(400, 1)), ("big.txt", Noise(900, 2)), ("c.txt", Noise(400, 3))), ZipMime,
            new SecurityLimits { MaxArchiveSize = 1000 });
        Assert.Equal(new[] { "a.txt", "c.txt" }, Paths(doc));
        string message = Assert.Single(doc.ProcessingWarnings).Message;
        Assert.Contains("max_archive_size", message);
        Assert.Contains("big.txt", message);
        Assert.DoesNotContain("a.txt", message);
    }

    [Fact]
    public void EntriesPastTheFileLimitAreLeftOutAndCounted()
    {
        var doc = Extract(Zip(Enumerable.Range(0, 12).Select(i => ($"f{i:00}.txt", Utf8($"text{i:00}"))).ToArray()), ZipMime,
            new SecurityLimits { MaxFilesInArchive = 5 });
        Assert.Equal(5, Paths(doc).Length);
        string message = Assert.Single(doc.ProcessingWarnings).Message;
        Assert.Contains("max_files_in_archive", message);
        Assert.Contains("12 entries", message);
    }

    /// <summary>An archive in an archive draws on the same allowance, or each level would multiply it.</summary>
    [Fact]
    public void NestedArchivesShareTheAllowance()
    {
        byte[] inner = Zip(("x.txt", Noise(600, 4)), ("y.txt", Noise(600, 5)));
        long limit = inner.Length + 700;
        var doc = Extract(Zip(("inner.zip", inner)), ZipMime, new SecurityLimits { MaxArchiveSize = limit });
        var nested = Assert.Single(doc.Children!).Result;
        Assert.Equal(new[] { "x.txt" }, Paths(nested));
        Assert.Contains(nested.ProcessingWarnings, w => w.Message.Contains("max_archive_size") && w.Message.Contains("y.txt"));
        Assert.Contains(doc.ProcessingWarnings, w => w.Message.Contains("max_archive_size") && w.Message.Contains("inner.zip"));
    }

    /// <summary>Every document made from an archive stays in memory, so their text has a limit together.</summary>
    [Fact]
    public void FilesPastTheTextOneArchiveMayHoldAreNamed()
    {
        byte[] archive = Zip(("a.txt", Utf8("first")), ("b.txt", Utf8("second")));
        using var scope = ArchiveBudget.Enter(null);
        scope.Budget.ChargeText(ArchiveBudget.MinTextAllowance - 1);
        var doc = Extract(archive, ZipMime);
        Assert.Equal(new[] { "a.txt" }, Paths(doc));
        string message = Assert.Single(doc.ProcessingWarnings).Message;
        Assert.Contains("524,288,000 characters", message);
        Assert.Contains("b.txt", message);
    }

    [Fact]
    public void FilesNestedTooDeepAreNamed()
    {
        byte[] bytes = Zip(("deep.txt", Utf8("bottom")));
        for (int level = 4; level >= 1; level--) bytes = Zip(($"level{level}.zip", bytes));
        var doc = Extract(bytes, ZipMime);
        Assert.Contains(doc.ProcessingWarnings, w => w.Message.Contains("max_archive_depth") && w.Message.Contains("level1.zip"));
        var last = doc;
        while (last.Children is { Count: > 0 } children) last = children[0].Result;
        Assert.Contains(last.ProcessingWarnings, w => w.Message.Contains("max_archive_depth") && w.Message.Contains("level4.zip"));
    }

    [Fact]
    public void ATarLosesTheEntryThatDoesNotFit()
    {
        var doc = Extract(Tar(("a.txt", Noise(400, 1)), ("big.txt", Noise(900, 2)), ("c.txt", Noise(400, 3))), "application/x-tar",
            new SecurityLimits { MaxArchiveSize = 1000 });
        Assert.Equal(new[] { "a.txt", "c.txt" }, Paths(doc));
        Assert.Contains("big.txt", Assert.Single(doc.ProcessingWarnings).Message);
    }

    [Fact]
    public void ATarPastTheFileLimitKeepsTheFirstOnes()
    {
        var doc = Extract(Tar(Enumerable.Range(0, 8).Select(i => ($"f{i}.txt", Utf8($"t{i}"))).ToArray()), "application/x-tar",
            new SecurityLimits { MaxFilesInArchive = 3 });
        Assert.Equal(new[] { "f0.txt", "f1.txt", "f2.txt" }, Paths(doc));
        Assert.Contains("max_files_in_archive", Assert.Single(doc.ProcessingWarnings).Message);
    }

    /// <summary>The start of a gzip is kept, and a character the limit falls in goes rather than the text.</summary>
    [Theory]
    [InlineData(1000)]
    [InlineData(1001)]
    [InlineData(1002)]
    [InlineData(1003)]
    public void AGzipKeepsItsStart(int limit)
    {
        string text = "start " + string.Concat(Enumerable.Repeat("\U0001F642", 2000)) + " end";
        var doc = Extract(Gzip(Utf8(text)), "application/gzip", new SecurityLimits { MaxArchiveSize = limit });
        Assert.Contains("start \U0001F642", doc.Content);
        Assert.DoesNotContain(" end", doc.Content);
        Assert.DoesNotContain('\uFFFD', doc.Content);
        Assert.Contains(doc.ProcessingWarnings, w => w.Message.Contains("max_archive_size"));
    }

    /// <summary>A 7z whose one folder stores its files uncompressed, one after another.</summary>
    private static byte[] SevenZip(params (string Name, byte[] Data)[] files)
    {
        static byte[] Number(int v) => v < 128 ? [(byte)v] : [(byte)(0x80 | v >> 8), (byte)v]; // below 16384
        byte[] packed = files.SelectMany(f => f.Data).ToArray();
        byte[] names = [0, .. files.SelectMany(f => Encoding.Unicode.GetBytes(f.Name + "\0"))];
        byte[] header =
        [
            0x01, 0x04,
            0x06, 0x00, 0x01, 0x09, .. Number(packed.Length), 0x00,                    // one packed stream
            0x07, 0x0B, 0x01, 0x00, 0x01, 0x01, 0x00, 0x0C, .. Number(packed.Length), 0x00, // one folder, one copy coder
            0x08, 0x0D, .. Number(files.Length), 0x09, .. files.SkipLast(1).SelectMany(f => Number(f.Data.Length)), 0x00,
            0x00,
            0x05, .. Number(files.Length), 0x11, .. Number(names.Length), .. names, 0x00,
            0x00,
        ];
        return
        [
            0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0, 4, 0, 0, 0, 0,
            .. BitConverter.GetBytes((long)packed.Length), .. BitConverter.GetBytes((long)header.Length), 0, 0, 0, 0,
            .. packed, .. header,
        ];
    }

    /// <summary>A folder is one stream, so what is behind the limit in it is out of reach.</summary>
    [Fact]
    public void A7zKeepsTheFilesBeforeTheLimit()
    {
        const string mime = "application/x-7z-compressed";
        byte[] archive = SevenZip(("a.txt", Noise(400, 1)), ("b.txt", Noise(400, 2)), ("c.txt", Noise(400, 3)));
        Assert.Equal(new[] { "a.txt", "b.txt", "c.txt" }, Paths(Extract(archive, mime)));

        var doc = Extract(archive, mime, new SecurityLimits { MaxArchiveSize = 1000 });
        Assert.Equal(new[] { "a.txt", "b.txt" }, Paths(doc));
        string message = Assert.Single(doc.ProcessingWarnings).Message;
        Assert.Contains("max_archive_size", message);
        Assert.Contains("c.txt", message);

        doc = Extract(archive, mime, new SecurityLimits { MaxFilesInArchive = 1 });
        Assert.Equal(new[] { "a.txt" }, Paths(doc));
        Assert.Contains("max_files_in_archive", Assert.Single(doc.ProcessingWarnings).Message);
    }

    // ── Office files ────────────────────────────────────────────────────────

    private const string DocxMime = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

    private static byte[] Docx(string body, params (string Name, byte[] Data)[] parts) => Zip(
    [
        ("word/document.xml", Utf8("<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body>"
            + $"<w:p><w:r><w:t>{body}</w:t></w:r></w:p></w:body></w:document>")),
        .. parts,
    ]);

    /// <summary>Without its body there is no document, and a warning on an empty one would read as an empty file.</summary>
    [Theory]
    [InlineData("docx")]
    [InlineData("xlsx")]
    [InlineData("ods")]
    [InlineData("odt")]
    [InlineData("epub")]
    public void AnOfficeFileWhoseBodyIsOverTheCeilingIsRefusedByName(string format)
    {
        string filler = Encoding.UTF8.GetString(Noise(5000, 6));
        var (bytes, mime, part) = format switch
        {
            "docx" => (Docx(filler), DocxMime, "word/document.xml"),
            "xlsx" => (Xlsx([("S", SheetData(1, 1, "a"))], ("xl/workbook.xml", $"<workbook><!--{filler}--></workbook>")), XlsxMime, "xl/workbook.xml"),
            "ods" => (Ods([("S", $"<!--{filler}-->")]), OdsMime, "content.xml"),
            "odt" => (Zip(("content.xml", Utf8($"<x>{filler}</x>"))), "application/vnd.oasis.opendocument.text", "content.xml"),
            _ => (Zip(("mimetype", Utf8("application/epub+zip")), ("META-INF/container.xml", Utf8($"<container><!--{filler}--></container>"))), "application/epub+zip", "META-INF/container.xml"),
        };
        var result = new Extractor().Extract(ExtractInput.FromBytes(bytes, mime),
            new ExtractionConfig { SecurityLimits = new SecurityLimits { MaxArchiveSize = 3000 } });
        var error = Assert.Single(result.Errors);
        Assert.Equal("security", error.ErrorType);
        Assert.Contains(part, error.Message);
    }

    /// <summary>A part that is not the body costs itself.</summary>
    [Fact]
    public void AnOfficePartOverTheCeilingIsSkippedByName()
    {
        byte[] styles = [.. Utf8("<styles><!--"), .. Noise(20_000, 7), .. Utf8("--></styles>")];
        var doc = Extract(Docx("body text", ("word/styles.xml", styles)), DocxMime, new SecurityLimits { MaxArchiveSize = 10_000 });
        Assert.Contains("body text", doc.Content);
        string message = Assert.Single(doc.ProcessingWarnings).Message;
        Assert.Contains("word/styles.xml", message);
        Assert.Contains("max_archive_size", message);
    }

    /// <summary>Sheets are read as they unpack, so one that runs over the ceiling keeps the cells before it.</summary>
    [Fact]
    public void AWorkbookPastTheCeilingKeepsTheSheetsBeforeIt()
    {
        var doc = Extract(Xlsx([("One", SheetData(5, 4, "p")), ("Two", SheetData(400, 4, "q"))]), XlsxMime,
            new SecurityLimits { MaxArchiveSize = 6000 });
        Assert.Contains("p5d", doc.Content);
        Assert.DoesNotContain("q400d", doc.Content);
        Assert.Contains(doc.ProcessingWarnings, w => w.Message.Contains("max_archive_size") && w.Message.Contains("xl/worksheets/sheet2.xml"));
    }

    /// <summary>
    /// The most repetitive sheet anyone writes: a million equal cells with no references, up to 480:1. An
    /// archive entry like it is a bomb; a worksheet is a worksheet.
    /// </summary>
    [Fact]
    public void ARepetitiveSheetOfAMillionCellsIsRead()
    {
        string row = "<row>" + string.Concat(Enumerable.Repeat("<c><v>1</v></c>", 1000)) + "</row>";
        var sb = new StringBuilder("<sheetData>");
        for (int r = 0; r < 1_000; r++) sb.Append(row);
        byte[] bytes = Xlsx([("S", sb.Append("</sheetData>").ToString())]);
        Assert.True(bytes.Length * 110L < sb.Length, $"the fixture has to be over the archive ratio, and is {sb.Length / bytes.Length}:1");
        var doc = Extract(bytes, XlsxMime);
        Assert.Empty(doc.ProcessingWarnings);
        Assert.Equal(1_000_000, Assert.Single(doc.Tables).Cells.Sum(r => r.Count));
    }
}
