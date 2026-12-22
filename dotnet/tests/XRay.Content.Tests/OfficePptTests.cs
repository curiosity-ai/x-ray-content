using System.IO.Compression;
using System.Text;
using XRay.Content.Core;
using XRay.Content.Extractors;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>PowerPoint 97-2003 decks: which slides are current, titles, notes, tables, pictures and embedded documents.</summary>
public sealed class OfficePptTests
{
    private const string Mime = "application/vnd.ms-powerpoint";
    private const uint Title = 0, Body = 1;
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];

    private static byte[] Container(int type, params byte[][] content) => DocBuilder.Record(15, 0, type, content);
    private static byte[] Atom(int type, params uint[] values) => DocBuilder.Record(0, 0, type, DocBuilder.Longs32(values));
    private static byte[] Text(string text) => DocBuilder.Record(0, 0, 0x0FA0, Encoding.Unicode.GetBytes(text));
    private static byte[] Slide(params byte[][] content) => Container(0x03EE, content);
    private static byte[] Notes(uint slide, string text) => Container(0x03F0, Atom(0x03F1, slide, 0), Text(text));

    /// <summary>A deck of persistent objects, numbered from 1, whose first is the document. The slides of the list
    /// name their object and have 256 plus its number as their id.</summary>
    private static byte[] Deck(byte[][] objects, byte[]? pictures = null, byte[]? before = null, bool chain = true)
    {
        var stream = new List<byte>(before ?? []);
        var offsets = new List<uint>();
        foreach (byte[] o in objects)
        {
            offsets.Add((uint)stream.Count);
            stream.AddRange(o);
        }
        uint directory = (uint)stream.Count;
        stream.AddRange(Atom(0x1772, [(uint)objects.Length << 20 | 1, .. offsets]));
        uint edit = (uint)stream.Count;
        stream.AddRange(Atom(0x0FF5, 0, 0, 0, directory, 1, 0, 0));
        byte[] user = DocBuilder.Longs32(0, 0, 0, 0, chain ? edit : 0xFFFFFF);
        return CfbBuilder.Build(("PowerPoint Document", stream.ToArray()), ("Current User", user), ("Pictures", pictures ?? []));
    }

    /// <summary>The document container, with one outline entry per slide.</summary>
    private static byte[] Document(params (uint Object, byte[][] Outline)[] slides) => Container(0x03E8, Outline(slides));

    private static byte[] Outline(params (uint Object, byte[][] Outline)[] slides) => Container(0x0FF0,
        slides.SelectMany(s => (byte[][])[Atom(0x03F3, s.Object, 0, 0, 256 + s.Object, 0), .. s.Outline]).ToArray());

    private static byte[][] Typed(uint type, string text) => [Atom(0x0F9F, type), Text(text)];

    private static InternalDocument Read(byte[] deck, bool images = false) =>
        new PptExtractor().Extract(deck, Mime, new ExtractionConfig { ExtractImages = images });

    private static List<string> SlideTitles(InternalDocument doc) =>
        doc.Elements.Where(e => e.Kind.Tag == ElementKindTag.Slide).Select(e => $"{e.Kind.Number}:{e.Text}").ToList();

    [Fact]
    public void OnlySlidesOfTheSlideListAreRead()
    {
        var doc = Read(Deck(
            [Document((3, []), (2, [])), Slide(Text("Second\rtwo")), Slide(Text("First\rone"))],
            before: Slide(Text("Deleted\rslide"))));

        Assert.Equal(["1:First", "2:Second"], SlideTitles(doc));
        Assert.DoesNotContain(doc.Elements, e => e.Text.Contains("slide", StringComparison.Ordinal));
        Assert.Equal(2u, doc.Metadata.Pages!.TotalCount);
    }

    [Fact]
    public void WithoutAPersistChainSlidesAreInStreamOrder()
    {
        var doc = Read(Deck([Document((3, []), (2, [])), Slide(Text("A\r1")), Slide(Text("B\r2"))], chain: false));

        Assert.Equal(["1:A", "2:B"], SlideTitles(doc));
    }

    [Fact]
    public void TheOutlineStatesTheTitle()
    {
        var doc = Read(Deck(
            [
                Document((2, [.. Typed(Body, "Point"), .. Typed(Title, "Special:\rReactions")]), (3, Typed(Title, "Drawn"))),
                Slide(Text("Canvas")), Slide(Text("Drawn\rBelow")),
            ]));

        Assert.Equal(["1:Special: Reactions", "2:Drawn"], SlideTitles(doc));
        Assert.Single(doc.Elements, e => e.Text == "Below");
        Assert.Contains(doc.Elements, e => e.Text.Contains("Canvas", StringComparison.Ordinal));
        Assert.Contains(doc.Elements, e => e.Text.Contains("Point", StringComparison.Ordinal));
    }

    [Fact]
    public void NotesBelongToTheSlideTheyName()
    {
        byte[] deck = Deck(
        [
            Document((2, []), (3, [])), Slide(Text("One\ra")), Slide(Text("Two\rb")),
            Notes(0x8000_0000, "Click to edit"), Notes(256 + 3, "Say this"), Notes(999, "Stale"),
        ]);

        var doc = Read(deck);
        string plain = OfficeTestFiles.Extract(deck, Mime, OutputFormat.Plain).Content;
        string markdown = OfficeTestFiles.Extract(deck, Mime, OutputFormat.Markdown).Content;

        var definition = Assert.Single(doc.Elements, e => e.Kind.Tag == ElementKindTag.FootnoteDefinition);
        Assert.Equal(("Say this", "slide-2-notes"), (definition.Text, definition.Anchor));
        Assert.DoesNotContain("Click to edit", plain, StringComparison.Ordinal);
        Assert.DoesNotContain("Stale", plain, StringComparison.Ordinal);
        Assert.Contains("b[^1]\n\n[^1]:\n    Say this", markdown, StringComparison.Ordinal);
    }

    private static byte[] CellShape(int left, int top, string text, int kind = 1) => Container(0xF004,
        DocBuilder.Record(2, kind, 0xF00A, DocBuilder.Longs32(1, 0)),
        Atom(0xF00F, (uint)left, (uint)top, (uint)left + 10, (uint)top + 10), Container(0xF00D, Text(text)));

    private static byte[] GroupShape(int property) => Container(0xF004,
        DocBuilder.Record(1, 0, 0xF009, new byte[16]),
        DocBuilder.Record(3, 1, 0xF122, [(byte)property, (byte)(property >> 8)], DocBuilder.Longs32(1)));

    [Fact]
    public void ATableIsReadByThePositionsOfItsCells()
    {
        byte[] table = Container(0xF003, GroupShape(0x039F),
            CellShape(20, 10, "d"), CellShape(0, 10, "c"), CellShape(20, 0, "b"), CellShape(0, 0, "a"),
            CellShape(12, 0, ""), CellShape(0, 20, "border", kind: 20));
        byte[] group = Container(0xF003, GroupShape(0x0100), CellShape(0, 0, "loose"));

        var doc = Read(Deck([Document((2, [])), Slide(Text("Title"), table, group)]));

        Assert.Equal([["a", "b"], ["c", "d"]], Assert.Single(doc.Tables).Cells);
        Assert.Equal(1u, doc.Tables[0].PageNumber);
        Assert.Equal(["1:Title"], SlideTitles(doc));
        Assert.Contains(doc.Elements, e => e.Text == "loose");
    }

    [Fact]
    public void APictureIsOnTheSlideThatShowsIt()
    {
        byte[] first = DocBuilder.Record(0, 0x6E0, 0xF01E, new byte[17], Png), metafile = DocBuilder.Record(0, 0x3D4, 0xF01A, new byte[60]);
        var block = new byte[36];
        BitConverter.TryWriteBytes(block.AsSpan(28), first.Length + metafile.Length);
        byte[] store = Container(0x040B, Container(0xF000, Container(0xF001, DocBuilder.Record(2, 6, 0xF007, block))));
        byte[] shape = Container(0xF004, DocBuilder.Record(3, 1, 0xF00B, [0x04, 0x41], DocBuilder.Longs32(1)));
        byte[] deck = Deck(
            [Container(0x03E8, store, Outline((2, []), (3, []))), Slide(Text("One\ra")), Slide(Text("Two\rb"), shape)],
            pictures: [.. first, .. metafile, .. first]);

        var doc = Read(deck, images: true);

        Assert.Equal([null, 2u], doc.Images.OrderBy(i => i.ImageIndex).Select(i => i.PageNumber));
        Assert.All(doc.Images, i => Assert.Equal(Png, i.Data));
        Assert.Empty(Read(deck).Images);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnEmbeddedDocumentIsAChild(bool compressed)
    {
        byte[] word = new DocBuilder { Body = "Inside\r" }.Build();
        byte[] payload = word;
        if (compressed)
        {
            using var packed = new MemoryStream();
            using (var zlib = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true)) zlib.Write(word);
            payload = [.. DocBuilder.Longs32((uint)word.Length), .. packed.ToArray()];
        }
        byte[] objects = Container(0x0409,
            Container(0x0FCC, Atom(0x0FC3, 1, 0, 7, 0, 3, 0)), Container(0x0FCC, Atom(0x0FC3, 1, 1, 8, 0, 3, 0)));
        byte[] deck = Deck(
        [
            Container(0x03E8, objects, Outline((2, []))), Slide(Text("One\ra"), Atom(0x0BC1, 7)),
            DocBuilder.Record(0, compressed ? 1 : 0, 0x1011, payload),
        ]);

        var child = Assert.Single(OfficeTestFiles.Extract(deck, Mime, OutputFormat.Plain).Children!);
        var limited = OfficeTestFiles.Extract(deck, Mime, OutputFormat.Plain, new SecurityLimits { MaxArchiveSize = 1000 });

        Assert.Equal(("slide1/oleObject7.bin", "application/msword"), (child.Path, child.MimeType));
        Assert.Equal("Inside", child.Result.Content.Trim());
        Assert.Null(limited.Children);
        Assert.Contains(limited.ProcessingWarnings, w => w.Message.Contains("exceeds the limit", StringComparison.Ordinal));
    }

    [Fact]
    public void ADamagedDeckDoesNotEscapeItsErrors()
    {
        byte[] deck = Deck([Document((2, Typed(Title, "T"))), Slide(Text("One\ra"), Container(0xF003, GroupShape(0x039F), CellShape(0, 0, "a"))), Notes(258, "n")]);
        for (int at = 0; at < deck.Length; at += 41)
        {
            OfficeTestFiles.Run(deck[..at], Mime, OutputFormat.Markdown);
            byte[] changed = (byte[])deck.Clone();
            changed[at] ^= 0xFF;
            OfficeTestFiles.Run(changed, Mime, OutputFormat.Markdown);
        }
    }
}
